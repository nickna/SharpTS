using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // Version a counted scalar reduction only when every selected callback has
    // a four-Number entry and the seed is a Number. A miss must take the ordinary
    // loop from its beginning: JavaScript + can start concatenating on any call.
    private Label? EmitGuardedNumericRestReduction(Stmt.For loop, string? counterName)
    {
        if (counterName is null || _ctx.ExceptionBlockDepth != 0 || _ctx.TypeMap is not { } types ||
            _ctx.ClosureAnalyzer is not { } closures || _ctx.Runtime is not { } runtime ||
            loop.Initializer is not Stmt.Var { IsVar: false, Initializer: Expr.Literal { Value: 0d } } induction ||
            loop.Increment is not Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable step } ||
            loop.Condition is not Expr.Binary { Operator.Type: TokenType.LESS, Left: Expr.Variable index, Right: Expr.Variable bound } ||
            types.GetValueBinding(induction.Name) is not { } counterBinding || types.GetValueBinding(index.Name) != counterBinding ||
            types.GetValueBinding(step.Name) != counterBinding || induction.Name.Lexeme != counterName ||
            _ctx.Locals.GetLocal(counterName) is not { } counter || counter.LocalType != _ctx.Types.Int64 ||
            !IsPlainParameter(bound, _ctx.Types.Double, out int boundArg))
            return null;

        List<Stmt> body = loop.Body is Stmt.Block block ? block.Statements : [loop.Body];
        if (body.Count is not (1 or 2) ||
            body[^1] is not Stmt.Expression { Expr: Expr.Assign { Name: var dest, Value: Expr.Binary
                { Operator.Type: TokenType.PLUS, Left: Expr.Variable previous, Right: Expr.Call
                { Optional: false, Callee: Expr.Variable op, Arguments.Count: 4 } call } } } ||
            types.GetValueBinding(dest) is not { } accumulatorBinding || types.GetValueBinding(previous.Name) != accumulatorBinding ||
            !closures.IsUncapturedFunctionBinding(previous, accumulatorBinding, types) ||
            _ctx.Locals.GetLocal(dest.Lexeme) is not { } accumulator || accumulator.LocalType != _ctx.Types.Object ||
            _ctx.HasLoopBodyBindingAccess(dest.Lexeme) || call.Arguments.Any(arg => !IsCounterNumber(arg)))
            return null;

        int firstArg, secondArg = -1;
        Expr? selection = null;
        if (body.Count == 1)
        {
            if (!IsPlainParameter(op, _ctx.Types.Object, out firstArg)) return null;
        }
        else
        {
            if (body[0] is not Stmt.Const { Name: var name, Initializer: Expr.Ternary
                    { ThenBranch: Expr.Variable first, ElseBranch: Expr.Variable second, Condition: Expr.Binary test } } ||
                types.GetValueBinding(name) is not { } choice || types.GetValueBinding(op.Name) != choice ||
                name.Lexeme == first.Name.Lexeme || name.Lexeme == second.Name.Lexeme ||
                test.Operator.Type is not (TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL or
                    TokenType.BANG_EQUAL_EQUAL or TokenType.LESS or TokenType.LESS_EQUAL or TokenType.GREATER or TokenType.GREATER_EQUAL) ||
                !IsCounterNumber(test.Left) || !IsCounterNumber(test.Right) ||
                !IsPlainParameter(first, _ctx.Types.Object, out firstArg) || !IsPlainParameter(second, _ctx.Types.Object, out secondArg))
                return null;
            selection = test;
        }

        var fallback = IL.DefineLabel();
        var complete = _ctx.ILBuilder.DefineLabel("rest_reduction_complete");
        var start = IL.DefineLabel();
        var finish = IL.DefineLabel();
        var sum = IL.DeclareLocal(_ctx.Types.Double);
        var entryType = typeof(Func<double, double, double, double, double>);
        // Above the safe integer limit JavaScript's counter can stop advancing.
        IL.Emit(OpCodes.Ldarg, boundArg);
        IL.Emit(OpCodes.Ldc_R8, (double)MaxSafeInteger);
        IL.Emit(OpCodes.Bgt_Un, fallback);
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
        IL.Emit(OpCodes.Brfalse, fallback);
        var firstEntry = GuardEntry(firstArg);
        var secondEntry = selection is null ? null : GuardEntry(secondArg);
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, sum);
        IL.MarkLabel(start);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Ldarg, boundArg);
        IL.Emit(OpCodes.Bge_Un, finish);
        IL.Emit(OpCodes.Ldloc, sum);
        if (selection is null)
            IL.Emit(OpCodes.Ldloc, firstEntry);
        else
        {
            var alternate = IL.DefineLabel();
            var selected = IL.DefineLabel();
            EmitConditionCheck(selection);
            IL.Emit(OpCodes.Brfalse, alternate);
            IL.Emit(OpCodes.Ldloc, firstEntry);
            IL.Emit(OpCodes.Br, selected);
            IL.MarkLabel(alternate);
            IL.Emit(OpCodes.Ldloc, secondEntry!);
            IL.MarkLabel(selected);
        }
        foreach (var argument in call.Arguments) EmitExpressionAsDouble(argument);
        IL.Emit(OpCodes.Callvirt, entryType.GetMethod("Invoke")!);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, sum);
        IL.Emit(OpCodes.Ldloc, counter);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, counter);
        IL.Emit(OpCodes.Br, start);
        IL.MarkLabel(finish);
        IL.Emit(OpCodes.Ldloc, sum);
        IL.Emit(OpCodes.Box, _ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, accumulator);
        IL.Emit(OpCodes.Br, complete);
        IL.MarkLabel(fallback);
        SetStackUnknown();
        return complete;

        bool IsPlainParameter(Expr.Variable variable, Type parameterType, out int slot)
        {
            slot = -1;
            return !_ctx.Locals.HasLocal(variable.Name.Lexeme) &&
                !_ctx.CellBindingLocals.ContainsKey(variable.Name.Lexeme) &&
                _ctx.TryGetParameter(variable.Name.Lexeme, out slot) &&
                _ctx.TryGetParameterType(variable.Name.Lexeme, out var actual) && actual == parameterType &&
                _ctx.TypeMap?.GetValueBinding(variable.Name) is { } symbol &&
                _ctx.ClosureAnalyzer?.IsUncapturedFunctionBinding(variable, symbol, _ctx.TypeMap) == true;
        }

        bool IsCounterNumber(Expr expr) => expr switch
        {
            Expr.Literal { Value: double } => true,
            Expr.Variable variable => types.GetValueBinding(variable.Name) == counterBinding,
            Expr.Grouping group => IsCounterNumber(group.Expression),
            Expr.Binary b when b.Operator.Type is TokenType.PLUS or TokenType.MINUS or TokenType.STAR or
                TokenType.SLASH or TokenType.PERCENT => IsCounterNumber(b.Left) && IsCounterNumber(b.Right),
            _ => false
        };

        LocalBuilder GuardEntry(int parameter)
        {
            var entry = IL.DeclareLocal(entryType);
            var wrapper = IL.DeclareLocal(runtime.FunctionValues.Type);
            IL.Emit(OpCodes.Ldarg, parameter);
            IL.Emit(OpCodes.Isinst, runtime.FunctionValues.Type);
            IL.Emit(OpCodes.Stloc, wrapper);
            IL.Emit(OpCodes.Ldloc, wrapper);
            IL.Emit(OpCodes.Brfalse, fallback);
            IL.Emit(OpCodes.Ldloc, wrapper);
            IL.Emit(OpCodes.Ldfld, runtime.FunctionValues.NumericRest4Field);
            IL.Emit(OpCodes.Stloc, entry);
            IL.Emit(OpCodes.Ldloc, entry);
            IL.Emit(OpCodes.Brfalse, fallback);
            return entry;
        }
    }
}
