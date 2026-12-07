using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private static Expr? TryGetCounterScale(Expr value, string counter)
    {
        if (value is not Expr.Binary { Operator.Type: TokenType.STAR } product)
            return null;
        var scale = product.Left is Expr.Variable left && left.Name.Lexeme == counter ? product.Right
            : product.Right is Expr.Variable right && right.Name.Lexeme == counter ? product.Left : null;
        return scale is Expr.Literal { Value: double }
            or Expr.Unary { Operator.Type: TokenType.MINUS, Right: Expr.Literal { Value: double } }
            ? scale : null;
    }

    private Label? EmitPackedPrefixSum(Stmt.For loop, string? counter)
    {
        if (counter == null || _ctx.Runtime == null || _ctx.RuntimeFeatures is not
                { UsesDynamicPropertyDescriptors: false, UsesArrayPrototypeMutation: false }
            || loop.Initializer is not Stmt.Var { IsVar: false, Initializer: Expr.Literal { Value: 0d } }
            || loop.Increment is not Expr.PostfixIncrement
                { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable step } || step.Name.Lexeme != counter
            || loop.Condition is not Expr.Binary
                { Operator.Type: TokenType.LESS, Left: Expr.Variable test, Right: Expr.Variable bound }
            || test.Name.Lexeme != counter || bound.Name.Lexeme == counter
            || !IsNumericType(_ctx.TypeMap?.Get(bound))
            || !IsPrimitiveNumericStorage(bound.Name.Lexeme) || HasRawNumericValue(bound))
            return null;

        Stmt body = loop.Body is Stmt.Block { Statements: [var only] } ? only : loop.Body;
        if (body is not Stmt.Expression { Expr: Expr.Assign { Name: var destination, Value: Expr.Binary
                { Left: Expr.Variable sum, Operator.Type: TokenType.PLUS, Right: Expr.GetIndex
                    { Optional: false, Object: Expr.Variable receiver, Index: Expr.Variable index } } } }
            || destination.Lexeme != sum.Name.Lexeme || index.Name.Lexeme != counter
            || destination.Lexeme == bound.Name.Lexeme || destination.Lexeme == counter
            || !IsPrimitiveNumericStorage(destination.Lexeme) || HasRawNumericValue(sum)
            || _ctx.ClosureAnalyzer?.IsVariableCaptured(destination.Lexeme) == true
            || _ctx.TryGetParameter(destination.Lexeme, out _)
            || _ctx.Locals.GetLocal(destination.Lexeme) is not { } accumulator || accumulator.LocalType != _ctx.Types.Double
            || _ctx.TryGetHoistedArray(receiver.Name.Lexeme) is not { Descriptor.Kind: ArrayElementsKind.Double } packed)
            return null;

        var fallback = _ctx.ILBuilder.DefineLabel("ordinary_prefix_sum");
        var complete = _ctx.ILBuilder.DefineLabel("packed_prefix_sum_complete");
        IL.Emit(OpCodes.Ldloc, packed.TypedLocal);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, packed.TypedLocal);
        EmitExpressionAsDouble(bound);
        IL.Emit(OpCodes.Ldloca, accumulator);
        IL.Emit(OpCodes.Callvirt, _ctx.Runtime.ArrayStorage.TrySumDoublePrefix);
        IL.Emit(OpCodes.Brtrue, complete);
        _ctx.ILBuilder.MarkLabel(fallback);
        SetStackUnknown();
        return complete;
    }
}
