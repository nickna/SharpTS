using SharpTS.Compilation;
using SharpTS.Parsing;

namespace SharpTS.Runtime.Types;

/// <summary>A suspended numeric loop with no guest code between its yields.</summary>
internal sealed class NumericGeneratorRange(Stmt.For loop, double start, double bound, double step, TokenType comparison)
{
    internal Stmt.For Loop => loop;
    internal double Current { get; private set; } = start;

    internal bool MoveNext(bool resumed)
    {
        if (resumed) Current += step;
        return comparison switch
        {
            TokenType.LESS => Current < bound,
            TokenType.LESS_EQUAL => Current <= bound,
            TokenType.GREATER => Current > bound,
            _ => Current >= bound,
        };
    }

    internal static NumericGeneratorRange? TryCreate(List<Stmt> body, object declaration, RuntimeEnvironment environment)
    {
        if (body is not [Stmt.For
            {
                Initializer: Stmt.Var { IsVar: false, IsDeclare: false, IsSourceConst: false } counter,
                Condition: Expr.Binary { Left: Expr.Variable left } condition
            } loop] || left.Name.Lexeme != counter.Name.Lexeme
            || condition.Operator.Type is not (TokenType.LESS or TokenType.LESS_EQUAL or TokenType.GREATER or TokenType.GREATER_EQUAL))
            return null;

        var statement = loop.Body is Stmt.Block { Statements: [var only] } ? only : loop.Body;
        if (statement is not Stmt.Expression { Expr: Expr.Yield { IsDelegating: false, Value: Expr.Variable yielded } }
            || yielded.Name.Lexeme != counter.Name.Lexeme)
            return null;
        var increment = loop.Increment switch
        {
            Expr.PostfixIncrement { Operand: Expr.Variable v } post when v.Name.Lexeme == counter.Name.Lexeme => post.Operator,
            Expr.PrefixIncrement { Operand: Expr.Variable v } pre when v.Name.Lexeme == counter.Name.Lexeme => pre.Operator,
            _ => null,
        };
        if (increment?.Type is not (TokenType.PLUS_PLUS or TokenType.MINUS_MINUS)) return null;

        var parameters = declaration switch
        {
            Stmt.Function f => f.Parameters,
            Expr.ArrowFunction f => f.Parameters,
            _ => null,
        };
        if (parameters is null) return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in parameters)
        {
            // An initializer could publish a closure over the parameter, changing
            // its bound after a yield. An outer lexical binding can change too.
            if (p.DefaultValue is not null || p.IsRest || p.DestructuredProperties is not null
                || p.HasBindingExpressions || !names.Add(p.Name.Lexeme) || p.Name.Lexeme == counter.Name.Lexeme)
                return null;
        }
        if (!TryOperand(counter.Initializer, out var start) || !TryOperand(condition.Right, out var bound))
            return null;
        return new(loop, start, bound, increment.Type == TokenType.PLUS_PLUS ? 1 : -1, condition.Operator.Type);

        bool TryOperand(Expr? expr, out double number)
        {
            if (ForLoopAnalyzer.TryGetNumericLiteral(expr, out number)) return true;
            if (expr is not Expr.Variable v || !names.Contains(v.Name.Lexeme) || !environment.IsDefinedLocally(v.Name.Lexeme))
                return false;
            var value = environment.GetAt(0, v.Name.Lexeme);
            if (!value.IsNumber) return false;
            number = value.AsNumber();
            return true;
        }
    }
}
