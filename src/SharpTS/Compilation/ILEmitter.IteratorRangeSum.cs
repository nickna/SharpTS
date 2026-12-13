using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // Acquisition, including the receiver and captured next target, has already run.
    // A range yielding its old counter and a local Number addition have no guest
    // effects between steps. Keep the counter in a register until the loop exits.
    private bool TryEmitIteratorRangeSum(Stmt.ForOf loop, Expr.ArrowFunction next, LocalBuilder target)
    {
        if (_ctx.DebugScope != null || _ctx.TypeMap is not { } types ||
            GetIteratorSumLocal(loop) is not { } sum || sum.LocalType != _ctx.Types.Double)
            return false;

        // The stable-iterator proof already checked property keys and order.
        // Require a pure terminal result as well as a pure successful step.
        if (next.BlockBody is not [Stmt.If
            {
                Condition: Expr.Binary { Left: Expr.Variable counter, Operator.Type: var comparison, Right: Expr.Variable bound },
                ThenBranch: Stmt.Block { Statements: [var snapshot, var advance, var result] }, ElseBranch: null
            }, Stmt.Return { Value: Expr.ObjectLiteral { Properties:
                [{ Value: Expr.Literal { Value: double } }, { Value: Expr.Literal { Value: true } }] } }] ||
            comparison is not (TokenType.LESS or TokenType.LESS_EQUAL or TokenType.GREATER or TokenType.GREATER_EQUAL))
            return false;

        if (snapshot is not Stmt.Const { Name: var saved, Initializer: Expr.Variable original } ||
            advance is not Stmt.Expression { Expr: Expr.Assign
            {
                IsVarRedeclaration: false, IsLexicalInitialization: false, Name: var destination,
                Value: Expr.Binary { Left: Expr.Variable old, Operator.Type: TokenType.PLUS or TokenType.MINUS,
                    Right: Expr.Literal { Value: double step } } update
            } } ||
            result is not Stmt.Return { Value: Expr.ObjectLiteral { Properties:
                [{ Value: Expr.Variable value }, { Value: Expr.Literal { Value: false } }] } })
            return false;

        if (types.GetValueBinding(saved) is not { } snapshotBinding || types.GetValueBinding(value.Name) != snapshotBinding ||
            types.GetValueBinding(counter.Name) is not { } binding || types.IsConstCaptureBinding(binding) ||
            types.GetValueBinding(destination) != binding || types.GetValueBinding(original.Name) != binding ||
            types.GetValueBinding(old.Name) != binding ||
            !types.IsStableNumericCaptureBinding(counter.Name) || !types.IsStableNumericCaptureBinding(bound.Name))
            return false;

        if (_ctx.ArrowFunctionDCFields is not { } captureFields || !captureFields.TryGetValue(next, out var captures) ||
            captures.DeclaringType != target.LocalType || captures.FieldType != _ctx.FunctionDisplayClassLocal?.LocalType ||
            _ctx.FunctionDisplayClassFields is not { } fields ||
            !fields.TryGetValue(counter.Name.Lexeme, out var currentField) || currentField.FieldType != _ctx.Types.Double ||
            !fields.TryGetValue(bound.Name.Lexeme, out var boundField) || boundField.FieldType != _ctx.Types.Double ||
            currentField == boundField)
            return false;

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
        EmitCancellationCheck(PublishCounter);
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
        IL.Emit(update.Operator.Type == TokenType.PLUS ? OpCodes.Add : OpCodes.Sub);
        IL.Emit(OpCodes.Stloc, current);
        IL.Emit(OpCodes.Br, start);
        IL.MarkLabel(done);

        PublishCounter();
        SetStackUnknown();
        return true;

        // Cancellation precedes next, so no IteratorClose is due. An explicit
        // cold-path store avoids spilling the counter for a CLR finally block.
        void PublishCounter()
        {
            IL.Emit(OpCodes.Ldloc, owner);
            IL.Emit(OpCodes.Ldloc, current);
            IL.Emit(OpCodes.Stfld, currentField);
        }
    }
}
