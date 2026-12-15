using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // A pair of private numeric updates has no exceptional or abrupt completion
    // to dispatch. In particular, there are no calls or polls between them.
    private bool TryEmitNumericFinally(Stmt.TryCatch statement)
    {
        if (statement.CatchBlock != null || _ctx.TypeMap is not { } types ||
            _ctx.RuntimeFeatures is not { UsesWithEnvironment: false } ||
            _ctx.Locals.SymbolSink != null || _staticEvalCompletionCapture != null ||
            _ctx.StaticDirectEvalStatements is { Count: > 0 } ||
            !TryGetUpdate(statement.TryBlock, out var first, out var term) ||
            !TryGetUpdate(statement.FinallyBlock!, out var last, out var cleanup) ||
            types.GetValueBinding(first.Name) != types.GetValueBinding(last.Name) ||
            !IsSimpleNumber(term) || !IsSimpleNumber(cleanup))
            return false;

        EmitOrdinaryHandlerStatements(statement.TryBlock);
        // IEEE addition can produce -0 only from two -0 inputs. The first
        // addend on the right is a literal other than -0 or comes from an
        // integer conversion. Its sum therefore needs no +0 normalization.
        if (Ungroup(cleanup) is not Expr.Literal { Value: 0d })
            EmitOrdinaryHandlerStatements(statement.FinallyBlock!);
        return true;

        bool TryGetUpdate(List<Stmt> body, out Expr.Variable local, out Expr addend)
        {
            local = null!;
            addend = null!;
            if (body is not [Stmt.Expression { Expr: Expr.Assign
                {
                    IsLexicalInitialization: false, IsVarRedeclaration: false,
                    Name: var target, Value: Expr.Binary
                    {
                        Operator.Type: TokenType.PLUS, Left: Expr.Variable previous, Right: var right
                    }
                }}] ||
                types.GetValueBinding(target) is not { } binding || types.IsConstBinding(target) ||
                types.GetValueBinding(previous.Name) != binding ||
                !IsPrimitiveNumericStorage(target.Lexeme) ||
                GetPrivateLoopLocal(previous)?.LocalType != _ctx.Types.Double ||
                _ctx.LexicalInitializerTdzName == target.Lexeme ||
                TryGetClassDefinitionCaptureSlot(target.Lexeme, out _) ||
                (InCjsContext && target.Lexeme == "exports"))
                return false;
            local = previous;
            addend = right;
            return true;
        }

        // A type assertion can affect CLR overload resolution.
        static Expr Ungroup(Expr expression)
        {
            while (expression is Expr.Grouping group) expression = group.Expression;
            return expression;
        }

        // Restrict conditions and values alike. Even a number annotation
        // cannot rule out a guest conversion or a throwing property read.
        bool IsSimpleNumber(Expr expression) => Ungroup(expression) switch
        {
            Expr.Literal { Value: double value } => value != 0 || !double.IsNegative(value),
            Expr.Variable index => _integerCounterLoop?.Initializer is Stmt.Var counter &&
                types.GetValueBinding(counter.Name) is { } binding && types.GetValueBinding(index.Name) == binding &&
                IsIntegerCounterLocal(index.Name.Lexeme) && IsPrimitiveNumericStorage(index.Name.Lexeme),
            Expr.Binary mask => ReferenceEquals(mask, _counterMask?.Expression),
            Expr.Ternary conditional => Ungroup(conditional.Condition) is Expr.Binary
                { Operator.Type: TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL } test &&
                IsSimpleNumber(test.Left) && IsSimpleNumber(test.Right) &&
                IsSimpleNumber(conditional.ThenBranch) && IsSimpleNumber(conditional.ElseBranch),
            _ => false
        };
    }
}
