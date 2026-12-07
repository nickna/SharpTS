using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

/// <summary>
/// A packed sort or a closed numeric pipeline supplies actual doubles even when
/// the ordinary arrow must accept raw JS values. Keep that arrow for fallback.
/// Only specialize expressions whose result and lack of side effects follow
/// from the supplied operands, independently of source annotations.
/// </summary>
internal sealed class NumericArrayCallback
{
    private readonly Dictionary<MethodBuilder, MethodBuilder> _methods = new(ReferenceEqualityComparer.Instance);

    public bool TryGet(Expr.ArrowFunction arrow, MethodBuilder original,
        Type result, Type[] inputs, out MethodBuilder method)
    {
        method = original;
        if (original.ReturnType == result &&
            original.GetParameters().Select(p => p.ParameterType).SequenceEqual(inputs))
            return true;

        if (original.DeclaringType is not TypeBuilder owner || !original.IsStatic ||
            arrow.ExpressionBody is not { } body || arrow.Parameters.Count != inputs.Length ||
            arrow.Parameters.Any(p => p.IsRest || p.IsOptional || p.DefaultValue != null) ||
            arrow.Parameters.Select(p => p.Name.Lexeme).Distinct().Count() != inputs.Length)
            return false;

        // Validate the entire expression before defining a method. The second
        // walk emits exactly the operators admitted by the first.
        if (Lower(body, null) != result)
            return false;
        if (_methods.TryGetValue(original, out var existing))
        {
            method = existing;
            return true;
        }
        method = owner.DefineMethod(original.Name + "$numeric", MethodAttributes.Assembly |
            MethodAttributes.Static, result, inputs);
        var il = method.GetILGenerator();
        Lower(body, il);
        il.Emit(OpCodes.Ret);
        _methods.Add(original, method);
        return true;

        Type? Lower(Expr expression, ILGenerator? target)
        {
            switch (expression)
            {
                case Expr.Grouping grouping:
                    return Lower(grouping.Expression, target);
                case Expr.Literal { Value: double value }:
                    target?.Emit(OpCodes.Ldc_R8, value);
                    return typeof(double);
                case Expr.Variable variable:
                    int index = arrow.Parameters.FindIndex(p => p.Name.Lexeme == variable.Name.Lexeme);
                    if (index < 0) return null;
                    target?.Emit(OpCodes.Ldarg, (short)index);
                    return inputs[index];
                case Expr.Binary binary when Lower(binary.Left, target) == typeof(double) &&
                                             Lower(binary.Right, target) == typeof(double):
                    switch (binary.Operator.Type)
                    {
                        case TokenType.PLUS: target?.Emit(OpCodes.Add); break;
                        case TokenType.MINUS: target?.Emit(OpCodes.Sub); break;
                        case TokenType.STAR: target?.Emit(OpCodes.Mul); break;
                        case TokenType.SLASH: target?.Emit(OpCodes.Div); break;
                        case TokenType.PERCENT: target?.Emit(OpCodes.Rem); break;
                        case TokenType.EQUAL_EQUAL_EQUAL:
                            target?.Emit(OpCodes.Ceq);
                            return typeof(bool);
                        default: return null;
                    }
                    return typeof(double);
                default:
                    return null;
            }
        }
    }
}
