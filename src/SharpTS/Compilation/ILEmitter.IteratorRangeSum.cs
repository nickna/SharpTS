using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private sealed record IteratorRange(FieldBuilder Captures, FieldBuilder Current, FieldBuilder Bound,
        TokenType Comparison, TokenType Update, double Step);

    // An escaped literal is only a hint. Check the actual captured next and
    // its target before taking a step. A miss uses the existing iterator record.
    private void EmitGuardedIteratorRangeSum(Stmt.ForOf loop, LocalBuilder iterable, LocalBuilder iterator,
        LocalBuilder nextMethod, IteratorAddition addition, Label complete)
    {
        if (_ctx.TypeMap is not { } types ||
            StableCustomIteratorAnalyzer.GetNextCandidate(loop, types) is not { } next ||
            !_ctx.ArrowMethods.TryGetValue(next, out var expected) ||
            !_ctx.DisplayClasses.TryGetValue(next, out var displayClass) ||
            PlanIteratorRange(next, displayClass) is not { } range)
            return;

        var functions = _ctx.Runtime!.FunctionValues;
        var fallback = IL.DefineLabel();
        var function = IL.DeclareLocal(functions.Type);
        var target = IL.DeclareLocal(displayClass);
        IL.Emit(OpCodes.Ldloc, iterator);
        IL.Emit(OpCodes.Ldloc, iterable);
        IL.Emit(OpCodes.Bne_Un, fallback);
        IL.Emit(OpCodes.Ldloc, nextMethod);
        IL.Emit(OpCodes.Isinst, functions.Type);
        IL.Emit(OpCodes.Stloc, function);
        IL.Emit(OpCodes.Ldloc, function);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, function);
        IL.Emit(OpCodes.Call, functions.GetMethodInfo);
        _ctx.Types.EmitLoadMethodInfoViaHandle(IL, expected);
        IL.Emit(OpCodes.Bne_Un, fallback);
        IL.Emit(OpCodes.Ldloc, function);
        IL.Emit(OpCodes.Call, functions.GetTarget);
        IL.Emit(OpCodes.Isinst, displayClass);
        IL.Emit(OpCodes.Stloc, target);
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, addition.Accumulator);
        IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, addition.Accumulator);
        IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, addition.Sum);

        EmitIteratorRangeSum(range, target, addition.Sum, addition.Accumulator);
        IL.Emit(OpCodes.Br, complete);
        IL.MarkLabel(fallback);
        SetStackUnknown();
    }

    // Acquisition, including the receiver and captured next target, has already run.
    // A range yielding its old counter and a local Number addition have no guest
    // effects between steps. Keep the counter in a register until the loop exits.
    private bool TryEmitIteratorRangeSum(Stmt.ForOf loop, Expr.ArrowFunction next, LocalBuilder target)
    {
        if (GetIteratorSumLocal(loop) is not { } sum || sum.LocalType != _ctx.Types.Double ||
            PlanIteratorRange(next, target.LocalType) is not { } range)
            return false;

        EmitIteratorRangeSum(range, target, sum);
        return true;
    }

    private IteratorRange? PlanIteratorRange(Expr.ArrowFunction next, Type targetType)
    {
        // Both results must be fresh, ordinary data literals. The guarded
        // path has no static proof about the rest of the iterator object.
        if (_ctx.DebugScope != null || _ctx.TypeMap is not { } types)
            return null;
        if (next.BlockBody is not [Stmt.If
            {
                Condition: Expr.Binary { Left: Expr.Variable counter, Operator.Type: var comparison, Right: Expr.Variable bound },
                ThenBranch: Stmt.Block { Statements: [var snapshot, var advance, var result] }, ElseBranch: null
            }, Stmt.Return { Value: Expr.ObjectLiteral { Properties:
                [{ Value: Expr.Literal { Value: double } } last, { Value: Expr.Literal { Value: true } } done] } }] ||
            !StableCustomIteratorAnalyzer.IsDataField(last, "value") ||
            !StableCustomIteratorAnalyzer.IsDataField(done, "done") ||
            comparison is not (TokenType.LESS or TokenType.LESS_EQUAL or TokenType.GREATER or TokenType.GREATER_EQUAL))
            return null;

        if (snapshot is not Stmt.Const { Name: var saved, Initializer: Expr.Variable original } ||
            advance is not Stmt.Expression { Expr: Expr.Assign
            {
                IsVarRedeclaration: false, IsLexicalInitialization: false, Name: var destination,
                Value: Expr.Binary { Left: Expr.Variable old, Operator.Type: TokenType.PLUS or TokenType.MINUS,
                    Right: Expr.Literal { Value: double step } } update
            } } ||
            result is not Stmt.Return { Value: Expr.ObjectLiteral { Properties:
                [{ Value: Expr.Variable value } item, { Value: Expr.Literal { Value: false } } more] } } ||
            !StableCustomIteratorAnalyzer.IsDataField(item, "value") ||
            !StableCustomIteratorAnalyzer.IsDataField(more, "done"))
            return null;

        if (types.GetValueBinding(saved) is not { } snapshotBinding || types.GetValueBinding(value.Name) != snapshotBinding ||
            types.GetValueBinding(counter.Name) is not { } binding || types.IsConstCaptureBinding(binding) ||
            types.GetValueBinding(destination) != binding || types.GetValueBinding(original.Name) != binding ||
            types.GetValueBinding(old.Name) != binding ||
            !types.IsStableNumericCaptureBinding(counter.Name) || !types.IsStableNumericCaptureBinding(bound.Name))
            return null;

        if (_ctx.ArrowFunctionDCFields is not { } captureFields || !captureFields.TryGetValue(next, out var captures) ||
            captures.DeclaringType != targetType || captures.FieldType != _ctx.FunctionDisplayClassLocal?.LocalType ||
            _ctx.FunctionDisplayClassFields is not { } fields ||
            !fields.TryGetValue(counter.Name.Lexeme, out var currentField) || currentField.FieldType != _ctx.Types.Double ||
            !fields.TryGetValue(bound.Name.Lexeme, out var boundField) || boundField.FieldType != _ctx.Types.Double ||
            currentField == boundField)
            return null;

        return new IteratorRange(captures, currentField, boundField, comparison, update.Operator.Type, step);
    }

    private void EmitIteratorRangeSum(IteratorRange range, LocalBuilder target, LocalBuilder sum,
        LocalBuilder? boxedAccumulator = null)
    {
        var (captures, currentField, boundField, comparison, update, step) = range;

        var owner = IL.DeclareLocal(captures.FieldType);
        var current = IL.DeclareLocal(_ctx.Types.Double);
        var limit = IL.DeclareLocal(_ctx.Types.Double);
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Ldfld, captures);
        IL.Emit(OpCodes.Stloc, owner);
        IL.Emit(OpCodes.Ldloc, owner);
        IL.Emit(OpCodes.Ldfld, currentField);
        IL.Emit(OpCodes.Stloc, current);
        IL.Emit(OpCodes.Ldloc, owner);
        IL.Emit(OpCodes.Ldfld, boundField);
        IL.Emit(OpCodes.Stloc, limit);

        var start = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.MarkLabel(start);
        EmitCancellationCheck(Publish);
        IL.Emit(OpCodes.Ldloc, current);
        IL.Emit(OpCodes.Ldloc, limit);
        IL.Emit(comparison switch
        {
            TokenType.LESS => OpCodes.Bge_Un,
            TokenType.LESS_EQUAL => OpCodes.Bgt_Un,
            TokenType.GREATER => OpCodes.Ble_Un,
            _ => OpCodes.Blt_Un
        }, done);
        IL.Emit(OpCodes.Ldloc, sum);
        IL.Emit(OpCodes.Ldloc, current);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, sum);
        IL.Emit(OpCodes.Ldloc, current);
        IL.Emit(OpCodes.Ldc_R8, step);
        IL.Emit(update == TokenType.PLUS ? OpCodes.Add : OpCodes.Sub);
        IL.Emit(OpCodes.Stloc, current);
        IL.Emit(OpCodes.Br, start);
        IL.MarkLabel(done);

        Publish();
        SetStackUnknown();

        // Cancellation precedes next, so no IteratorClose is due. An explicit
        // cold-path store avoids spilling the counter for a CLR finally block.
        void Publish()
        {
            IL.Emit(OpCodes.Ldloc, owner);
            IL.Emit(OpCodes.Ldloc, current);
            IL.Emit(OpCodes.Stfld, currentField);
            if (boxedAccumulator is not null)
            {
                IL.Emit(OpCodes.Ldloc, sum);
                IL.Emit(OpCodes.Box, _ctx.Types.Double);
                IL.Emit(OpCodes.Stloc, boxedAccumulator);
            }
        }
    }
}
