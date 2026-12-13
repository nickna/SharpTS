using System.Runtime.CompilerServices;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    // A null constant means the early return reads the parameter itself.
    internal readonly record struct NumericReturnGuard(TokenType Test, double Bound, double? Constant);

    internal bool TryEvaluateNumericReturn(Expr expression, string parameter, double argument,
        NumericReturnGuard? guard, RuntimeEnvironment closure, SharpTSFunction function, out RuntimeValue result)
    {
        // Check the whole expression before executing any of it. Only numeric
        // operations and calls back to this very function are admitted. There
        // is no guest code that can change a binding between recursive calls.
        if (!IsNumeric(expression, 0))
        {
            result = default;
            return false;
        }

        result = RuntimeValue.FromNumber(Evaluate(expression, argument, 1));
        return true;

        bool IsNumeric(Expr node, int depth)
        {
            // Leave deeply nested syntax to normal expression dispatch.
            if (depth > 16) return false;
            return node switch
            {
                Expr.Literal { Value: double } => true,
                Expr.Variable v => !v.Name.IsGeneratedTemporary && v.Name.Lexeme == parameter
                    && (!_locals.TryGetValue(v, out int slot) || slot == 0),
                Expr.Grouping g => IsNumeric(g.Expression, depth + 1),
                Expr.Binary b => b.Operator.Type is TokenType.PLUS or TokenType.MINUS
                        or TokenType.STAR or TokenType.SLASH or TokenType.PERCENT
                    && IsNumeric(b.Left, depth + 1) && IsNumeric(b.Right, depth + 1),
                Expr.Call { Callee: Expr.Variable target, Arguments: [var input],
                    Optional: false, EvalObjectEnvironments: null } => guard.HasValue
                    && IsSelfReference(target) && IsNumeric(input, depth + 1),
                _ => false
            };
        }

        bool IsSelfReference(Expr.Variable target)
        {
            // Resolve only a plain data slot immediately outside the call.
            // Reading a global accessor here could run it twice on fallback.
            string name = target.Name.Lexeme;
            return !target.Name.IsGeneratedTemporary && name != parameter && name is not ("arguments" or "this" or "eval")
                && (!_locals.TryGetValue(target, out int distance) || distance == 1)
                && closure.VmLexicalBindings is null && !closure.HasObjectBinding(name)
                && !closure.IsUninitializedLocally(name)
                && ReferenceEquals(closure.GetAt(0, name).ToObject(), function);
        }

        double Evaluate(Expr node, double input, int callDepth)
        {
            switch (node)
            {
                case Expr.Variable:
                    return input;
                case Expr.Literal literal:
                    return (double)literal.Value!;
                case Expr.Grouping group:
                    return Evaluate(group.Expression, input, callDepth);
                case Expr.Binary binary:
                    double left = Evaluate(binary.Left, input, callDepth);
                    double right = Evaluate(binary.Right, input, callDepth);
                    return binary.Operator.Type == TokenType.PLUS
                        ? left + right : EvaluateArithmetic(binary.Operator.Type, left, right);
                case Expr.Call call:
                    double next = Evaluate(call.Arguments[0], input, callDepth);
                    // The optimizing JIT can turn a tail call into a jump. Bound
                    // guest depth even when the native stack stops growing.
                    const int maxCallDepth = 8192;
                    if (callDepth >= maxCallDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
                        throw new ThrowException(new SharpTSRangeError("Maximum call stack size exceeded"));
                    var test = guard!.Value;
                    if (EvaluateComparison(test.Test, next, test.Bound))
                        return test.Constant ?? next;
                    return Evaluate(expression, next, callDepth + 1);
                default:
                    throw new System.Diagnostics.UnreachableException();
            }
        }
    }
}
