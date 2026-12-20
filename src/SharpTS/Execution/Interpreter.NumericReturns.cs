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

    // Cache only the decoded syntax for this resolver. A function can escape
    // its original script, and either recursive name can be assigned later.
    private sealed record NumericReturnPlan(NumericRecurrence Recurrence, string Self, string? Alias);
    private ConditionalWeakTable<SharpTSFunction, NumericReturnPlan>? _numericReturns;

    internal bool TryReuseNumericReturn(SharpTSFunction function, RuntimeEnvironment closure,
        double argument, out RuntimeValue result)
    {
        result = default;
        if (_numericReturns is null || !_numericReturns.TryGetValue(function, out var plan)
            || !IsSelfBinding(closure, plan.Self, function)
            || (plan.Alias is { } alias && !IsSelfBinding(closure, alias, function)))
            return false;
        result = RuntimeValue.FromNumber(plan.Recurrence.Evaluate(argument));
        return true;
    }

    private static bool IsSelfBinding(RuntimeEnvironment closure, string name, SharpTSFunction function)
        => closure.TryReadPlainLocal(name, out var binding) && binding.IsObject
            && ReferenceEquals(binding.AsObjectUnsafe<object>(), function);

    // An anonymous, parameterless arrow would add one empty scope. Resolve
    // against its closure, including any intervening bindings added by eval.
    internal bool TryReadArrowCapture(RuntimeEnvironment closure, Expr.Variable variable, out RuntimeValue value)
    {
        value = default;
        string name = variable.Name.Lexeme;
        if (variable.Name.IsGeneratedTemporary || name is "this" or "arguments" or "eval") return false;
        RuntimeEnvironment? owner = _locals.TryGetValue(variable, out int distance)
            ? distance > 0 ? closure.ResolveEvalBinding(name, distance - 1) : null
            : closure.FindBinding(name);
        return owner is not null && owner.TryReadPlainLocal(name, out value);
    }

    internal bool TryEvaluateNumericReturn(Expr expression, string parameter, double argument,
        NumericReturnGuard? guard, RuntimeEnvironment closure, SharpTSFunction function, out RuntimeValue result,
        string? secondParameter = null, double secondArgument = 0)
    {
        // Check the whole expression before executing any of it. Only numeric
        // operations and calls back to this very function are admitted. There
        // is no guest code that can change a binding between recursive calls.
        if (!IsNumeric(expression, 0))
        {
            result = default;
            return false;
        }

        // Still evaluate every self-call, in order, using Number arithmetic.
        if (guard is { } test && expression is Expr.Binary binary
            && TryGetRecursiveOffset(binary.Left, out double? left, out string? leftName)
            && TryGetRecursiveOffset(binary.Right, out double? right, out string? rightName)
            && (left.HasValue || right.HasValue))
        {
            var recurrence = new NumericRecurrence(test, binary.Operator.Type, left, right);
            string self = leftName ?? rightName!;
            (_numericReturns ??= new()).AddOrUpdate(function,
                new(recurrence, self, rightName == self ? null : rightName));
            result = RuntimeValue.FromNumber(recurrence.Evaluate(argument));
        }
        else
            result = RuntimeValue.FromNumber(Evaluate(expression, argument, 1));
        return true;

        bool IsNumeric(Expr node, int depth)
        {
            // Leave deeply nested syntax to normal expression dispatch.
            if (depth > 16) return false;
            return node switch
            {
                Expr.Literal { Value: double } => true,
                Expr.Variable v => !v.Name.IsGeneratedTemporary
                    && (v.Name.Lexeme == parameter || v.Name.Lexeme == secondParameter)
                    && (!_locals.TryGetValue(v, out int slot) || slot == 0),
                Expr.Grouping g => IsNumeric(g.Expression, depth + 1),
                Expr.Binary b => b.Operator.Type is TokenType.PLUS or TokenType.MINUS
                        or TokenType.STAR or TokenType.SLASH or TokenType.PERCENT
                    && IsNumeric(b.Left, depth + 1) && IsNumeric(b.Right, depth + 1),
                Expr.Call { Callee: Expr.Variable target, Arguments: [var input],
                    Optional: false, EvalObjectEnvironments: null } => guard.HasValue && secondParameter is null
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
                && IsSelfBinding(closure, name, function);
        }

        double Evaluate(Expr node, double input, int callDepth)
        {
            switch (node)
            {
                case Expr.Variable variable:
                    return secondParameter is not null && variable.Name.Lexeme == secondParameter
                        ? secondArgument : input;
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
                    CheckNumericCallDepth(callDepth);
                    var test = guard!.Value;
                    if (EvaluateComparison(test.Test, next, test.Bound))
                        return test.Constant ?? next;
                    return Evaluate(expression, next, callDepth + 1);
                default:
                    throw new System.Diagnostics.UnreachableException();
            }
        }
    }

    // IsNumeric has already checked each variable and the live self binding.
    // Null means use the input unchanged, including the sign of zero.
    private static bool TryGetRecursiveOffset(Expr operand, out double? offset, out string? name)
    {
        if (operand is Expr.Call { Callee: Expr.Variable target, Arguments: [Expr.Binary
            {
                Left: Expr.Variable, Operator.Type: TokenType.PLUS or TokenType.MINUS,
                Right: Expr.Literal { Value: double shift }
            } input] })
        {
            name = target.Name.Lexeme;
            offset = input.Operator.Type == TokenType.MINUS ? -shift : shift;
            return true;
        }
        name = null;
        offset = null;
        return operand is Expr.Variable;
    }

    private readonly record struct NumericRecurrence(
        NumericReturnGuard Guard, TokenType Operator, double? LeftOffset, double? RightOffset)
    {
        // The comparison is fixed for the whole tree. Dispatch once and let
        // the JIT fold the operator switch at both recursive call sites.
        private interface IComparison { static abstract TokenType Test { get; } }
        private readonly struct Less : IComparison { public static TokenType Test => TokenType.LESS; }
        private readonly struct LessEqual : IComparison { public static TokenType Test => TokenType.LESS_EQUAL; }
        private readonly struct Greater : IComparison { public static TokenType Test => TokenType.GREATER; }
        private readonly struct GreaterEqual : IComparison { public static TokenType Test => TokenType.GREATER_EQUAL; }

        internal double Evaluate(double input) => Guard.Test switch
        {
            TokenType.LESS => Evaluate<Less>(input, 1),
            TokenType.LESS_EQUAL => Evaluate<LessEqual>(input, 1),
            TokenType.GREATER => Evaluate<Greater>(input, 1),
            TokenType.GREATER_EQUAL => Evaluate<GreaterEqual>(input, 1),
            _ => throw new System.Diagnostics.UnreachableException()
        };

        // Let each operand check the base case before entering another recursive frame.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private double Evaluate<T>(double input, int depth) where T : struct, IComparison
        {
            if (EvaluateComparison(T.Test, input, Guard.Bound))
                return Guard.Constant ?? input;

            return EvaluateBody<T>(input, depth);
        }

        // One guest call can visit thousands of nodes before tier promotion.
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private double EvaluateBody<T>(double input, int depth) where T : struct, IComparison
        {
            // Both calls are made from the same frame at the same depth.
            CheckNumericCallDepth(depth);
            double left = LeftOffset is double l ? Evaluate<T>(input + l, depth + 1) : input;
            double right = RightOffset is double r ? Evaluate<T>(input + r, depth + 1) : input;
            return Operator == TokenType.PLUS ? left + right : EvaluateArithmetic(Operator, left, right);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CheckNumericCallDepth(int depth)
    {
        // The optimizing JIT can turn a tail call into a jump. Bound guest
        // depth even when the native stack stops growing.
        const int maxCallDepth = 8192;
        if (depth >= maxCallDepth || !RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new ThrowException(new SharpTSRangeError("Maximum call stack size exceeded"));
    }
}
