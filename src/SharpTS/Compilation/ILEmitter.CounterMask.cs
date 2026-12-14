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
        if (operand is not Expr.Variable parameter || !NativeParameter(parameter, out int slot) ||
            ForLoopAnalyzer.CounterMutatedInBody(loop.Body, parameter.Name.Lexeme))
            return null;

        // FixedLimit proves a nonempty loop. For a dynamic bound, leave the
        // conversion untouched on zero trips (including unordered comparisons).
        var skip = IL.DefineLabel();
        if (range.FixedLimit == null)
        {
            if (range.Bound is not Expr.Variable bound || !NativeParameter(bound, out int limit))
                return null;
            IL.Emit(OpCodes.Ldc_R8, (double)range.From);
            IL.Emit(OpCodes.Ldarg, limit);
            IL.Emit(OpCodes.Bge_Un, skip);
        }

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

        // IsPlainParameter checks the declaration identity. An unrelated
        // captured module binding can have the same spelling as this parameter.
        bool NativeParameter(Expr.Variable variable, out int argument) =>
            IsPlainParameter(variable, _ctx.Types.Double, out argument) &&
            !_ctx.HasLoopBodyBindingAccess(variable.Name.Lexeme) &&
            !_ctx.ParameterCaptureCells.ContainsKey(variable.Name.Lexeme) &&
            !_evalVarBindings.ContainsKey(variable.Name.Lexeme);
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
