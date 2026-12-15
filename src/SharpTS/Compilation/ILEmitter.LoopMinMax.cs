using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private sealed record LoopMinMaxSuffix(Expr.Call Call, MethodInfo? RemainingFold, LocalBuilder Value);
    private LoopMinMaxSuffix? _loopMinMaxSuffix;

    // Accept one local update with an optional varying first operand and a
    // stable suffix. No other statement, call, property read or write can
    // change a parameter between loop entry and the last comparison.
    private LoopMinMaxSuffix? EmitLoopMinMaxPreamble(Stmt.For loop, AscendingIntegerLoop range)
    {
        var body = loop.Body is Stmt.Block { Statements: [var single] } ? single : loop.Body;
        if (body is not Stmt.Expression statement ||
            _ctx.RuntimeFeatures is not { UsesMathMutation: false, UsesWithEnvironment: false } ||
            _ctx.Locals.SymbolSink != null || _staticEvalCompletionCapture != null ||
            _ctx.TypeMap is not { } types || loop.Initializer is not Stmt.Var induction)
            return null;

        Token target;
        Expr term;
        Expr.Variable? previous = null;
        switch (statement.Expr)
        {
            case Expr.Assign { IsVarRedeclaration: false, IsLexicalInitialization: false } assignment:
                target = assignment.Name;
                term = ExpressionUnwrapper.Unwrap(assignment.Value);
                if (term is Expr.Binary { Operator.Type: TokenType.PLUS, Left: Expr.Variable sum } addition)
                {
                    previous = sum;
                    term = ExpressionUnwrapper.Unwrap(addition.Right);
                }
                break;
            case Expr.CompoundAssign { Operator.Type: TokenType.PLUS_EQUAL } compound:
                target = compound.Name;
                term = ExpressionUnwrapper.Unwrap(compound.Value);
                break;
            default:
                return null;
        }
        if (term is not Expr.Call { Optional: false, Arguments.Count: >= 2,
                Callee: Expr.Get { Optional: false, Object: Expr.Variable { Name.Lexeme: "Math" } math,
                    Name.Lexeme: "min" or "max" } method } call ||
            types.GetValueBinding(math.Name) is { Declarations.Count: > 0 } ||
            Resolver.HasVariable("Math") || _ctx.HasVisibleValueBinding("Math") || _ctx.HasLoopBodyBindingAccess("Math") ||
            types.GetValueBinding(target) is not { } destination || types.IsConstBinding(target) ||
            _ctx.TryGetParameter(target.Lexeme, out _) || !IsPrimitiveNumericStorage(target.Lexeme) ||
            _evalVarBindings.ContainsKey(target.Lexeme) || _ctx.Locals.GetLocal(target.Lexeme)?.LocalType != _ctx.Types.Double ||
            previous != null && (types.GetValueBinding(previous.Name) != destination || GetPrivateLoopLocal(previous) == null) ||
            types.GetValueBinding(induction.Name) is not { } counter)
            return null;

        bool varies = false;
        if (!PureNumber(call.Arguments[0])) return null;
        int start = varies ? 1 : 0;
        if (call.Arguments.Count - start < 2) return null;
        var values = new (int Slot, double Literal)[call.Arguments.Count - start];
        for (int i = 0; i < values.Length; i++)
        {
            var argument = ExpressionUnwrapper.Unwrap(call.Arguments[i + start]);
            if (ForLoopAnalyzer.TryGetNumericLiteral(argument, out double number))
            {
                values[i] = (-1, number);
                continue;
            }
            if (argument is not Expr.Variable parameter ||
                types.GetValueBinding(parameter.Name) == destination ||
                !IsPlainLoopNumberParameter(parameter, out values[i].Slot))
                return null;
        }
        if (!TryEmitSkipEmptyLoop(range, out var skip)) return null;

        // Keep Math's NaN propagation and signed-zero tie breaking in both
        // halves of the reduction. Only the comparisons are regrouped.
        var fold = _ctx.Types.GetMethod(_ctx.Types.Math, method.Name.Lexeme == "min" ? "Min" : "Max",
            _ctx.Types.Double, _ctx.Types.Double);
        var value = IL.DeclareLocal(_ctx.Types.Double);
        for (int i = 0; i < values.Length; i++)
        {
            if (values[i].Slot < 0)
                IL.Emit(OpCodes.Ldc_R8, values[i].Literal);
            else
                IL.Emit(OpCodes.Ldarg, values[i].Slot);
            if (i != 0) IL.Emit(OpCodes.Call, fold);
        }
        IL.Emit(OpCodes.Stloc, value);
        IL.MarkLabel(skip);
        return new(call, varies ? fold : null, value);

        bool PureNumber(Expr operand)
        {
            switch (ExpressionUnwrapper.Unwrap(operand))
            {
                case Expr.Literal { Value: double }:
                case Expr.Unary { Operator.Type: TokenType.MINUS, Right: Expr.Literal { Value: double } }:
                    return true;
                case Expr.Variable variable when types.GetValueBinding(variable.Name) == counter:
                    varies = true;
                    return true;
                case Expr.Variable variable:
                    return IsPlainLoopNumberParameter(variable, out _);
                case Expr.Binary { Operator.Type: TokenType.PLUS or TokenType.MINUS or
                        TokenType.STAR or TokenType.SLASH or TokenType.PERCENT } arithmetic:
                    return PureNumber(arithmetic.Left) && PureNumber(arithmetic.Right);
                default:
                    return false;
            }
        }
    }

    // Called only by the resolved fixed-arity intrinsic. Identity keeps the
    // saved suffix private to its original call site.
    internal bool TryEmitLoopMinMaxSuffix(string methodName, IReadOnlyList<Expr> arguments)
    {
        if (_loopMinMaxSuffix is not { } suffix || !ReferenceEquals(suffix.Call.Arguments, arguments) ||
            suffix.Call.Callee is not Expr.Get method || method.Name.Lexeme != methodName)
            return false;

        if (suffix.RemainingFold != null)
            EmitExpressionAsDouble(arguments[0]);
        IL.Emit(OpCodes.Ldloc, suffix.Value);
        if (suffix.RemainingFold != null)
            IL.Emit(OpCodes.Call, suffix.RemainingFold);
        SetStackType(StackType.Double);
        return true;
    }
}
