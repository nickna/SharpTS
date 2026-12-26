using SharpTS.Parsing;

namespace SharpTS.Compilation;

// The field proof and emitter agree on which operation is repeated. A loop
// can count matches, keep the last read in a local, or just replace the field.
internal readonly record struct PromiseFieldLoop(
    Expr.Set? Store, Expr.Binary? Comparison, Expr.Variable? Count, Expr.Assign? Copy = null)
{
    internal Expr Operation => Comparison?.Left ?? Copy?.Value ?? Store!;

    internal static PromiseFieldLoop? Match(Stmt.For loop)
    {
        static Stmt Single(Stmt body) => body is Stmt.Block { Statements: [var only] } ? only : body;
        Stmt test = Single(loop.Body);
        if (test is Stmt.Expression { Expr: Expr.Set store })
            return new(store, null, null);
        if (test is Stmt.Expression { Expr: Expr.Assign { IsVarRedeclaration: false, IsLexicalInitialization: false,
                Value: Expr.Get or Expr.Call { Callee: Expr.Get } } copy })
            return new(null, null, null, copy);

        Expr.Set? write = null;
        if (test is Stmt.Block { Statements: [Stmt.Expression { Expr: Expr.Set first }, var last] })
            (write, test) = (first, last);

        if (test is not Stmt.If { Condition: Expr.Binary comparison, ElseBranch: null } branch ||
            comparison.Operator.Type is not (TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL) ||
            comparison.Left is not (Expr.Get or Expr.Call { Callee: Expr.Get }) ||
            comparison.Right is not Expr.Variable || Single(branch.ThenBranch) is not Stmt.Expression action)
            return null;

        return action.Expr switch
        {
            Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable sum } =>
                new(write, comparison, sum),
            Expr.PrefixIncrement { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable sum } =>
                new(write, comparison, sum),
            _ => null
        };
    }
}
