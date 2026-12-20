using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private sealed record CounterMask(Expr.Binary Expression, LocalBuilder Counter, LocalBuilder Bits);
    private CounterMask? _counterMask;

    // Only hoist a native Number parameter (optionally minus a constant)
    // whose value cannot change between the first test and the last use.
    private CounterMask? EmitCounterMaskPreamble(Stmt.For loop, AscendingIntegerLoop range, Expr.Binary mask)
    {
        if (_ctx.RuntimeFeatures is not { UsesWithEnvironment: false } || _ctx.Locals.SymbolSink != null ||
            _staticEvalCompletionCapture != null || _ctx.TypeMap is not { } types ||
            loop.Initializer is not Stmt.Var declaration || mask.Left is not Expr.Variable index ||
            types.GetValueBinding(index.Name) != types.GetValueBinding(declaration.Name) ||
            !IsStaticallyNumericBitwise(mask) || HasRawNumericValue(mask.Right))
            return null;

        var operand = ExpressionUnwrapper.Unwrap(mask.Right);
        double? offset = null;
        if (operand is Expr.Binary { Operator.Type: TokenType.MINUS, Right: Expr.Literal { Value: double delta } } sub)
        {
            operand = sub.Left;
            offset = delta;
        }
        if (operand is not Expr.Variable parameter || !IsPlainLoopNumberParameter(parameter, out int slot) ||
            ForLoopAnalyzer.CounterMutatedInBody(loop.Body, parameter.Name.Lexeme) ||
            !TryEmitSkipEmptyLoop(range, out var skip))
            return null;

        var bits = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Ldarg, slot);
        if (offset is { } value)
        {
            IL.Emit(OpCodes.Ldc_R8, value);
            IL.Emit(OpCodes.Sub);
        }
        IL.Emit(OpCodes.Call, _ctx.Runtime!.NumericCoercion.JsNumberToInt32);
        IL.Emit(OpCodes.Stloc, bits);
        IL.MarkLabel(skip);
        return new(mask, range.Counter, bits);
    }

    // IsPlainParameter checks declaration identity and rejects mapped arguments.
    // A captured module binding may have the same spelling as this parameter.
    private bool IsPlainLoopNumberParameter(Expr.Variable variable, out int argument) =>
        IsPlainLoopParameter(variable, _ctx.Types.Double, out argument);

    private bool IsPlainLoopParameter(Expr.Variable variable, Type type, out int argument) =>
        IsPlainParameter(variable, type, out argument) &&
        !_ctx.HasLoopBodyBindingAccess(variable.Name.Lexeme) &&
        !_ctx.ParameterCaptureCells.ContainsKey(variable.Name.Lexeme) &&
        !_evalVarBindings.ContainsKey(variable.Name.Lexeme);

    // FixedLimit proves a nonempty loop. For a dynamic bound, skip the
    // preamble on zero trips, including unordered comparisons.
    private bool TryEmitSkipEmptyLoop(AscendingIntegerLoop range, out Label skip)
    {
        skip = IL.DefineLabel();
        if (range.FixedLimit != null) return true;
        if (range.Bound is not Expr.Variable bound || !IsPlainLoopNumberParameter(bound, out int limit))
            return false;
        IL.Emit(OpCodes.Ldc_R8, (double)range.From);
        IL.Emit(OpCodes.Ldarg, limit);
        IL.Emit(OpCodes.Bge_Un, skip);
        return true;
    }

    private bool TryEmitCounterMask(Expr expression)
    {
        if (_counterMask is not { } mask || !ReferenceEquals(mask.Expression, expression))
            return false;

        // The integer counter is exact through ±2^53. Truncating the Int64
        // directly gives precisely the low 32 bits required by ToInt32.
        IL.Emit(OpCodes.Ldloc, mask.Counter);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Ldloc, mask.Bits);
        IL.Emit(OpCodes.And);
        return true;
    }
}
