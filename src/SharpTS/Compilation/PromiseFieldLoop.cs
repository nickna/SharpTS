using SharpTS.Parsing;

namespace SharpTS.Compilation;

// The field proof and emitter agree on which operation is repeated. A loop
// can count matches, keep one or all reads, or just replace the field.
internal readonly record struct PromiseFieldLoop(
    Expr.Set? Store, Expr.Binary? Comparison, Expr.Variable? Count, Expr.Assign? Copy = null,
    Expr.SetIndex? Snapshot = null, Expr.Call? Observer = null)
{
    internal Expr Operation => Comparison?.Left ?? Copy?.Value ?? Snapshot?.Value ?? Observer?.Arguments[0] ?? Store!;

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

        if (test is Stmt.Expression { Expr: Expr.SetIndex { Object: Expr.Variable, Index: Expr.Variable,
                Value: Expr.Get or Expr.Call { Callee: Expr.Get } } snapshot })
            return new(write, null, null, Snapshot: snapshot);

        if (test is Stmt.Expression { Expr: Expr.Call { Callee: Expr.Variable, Optional: false,
                IsCapturedIntrinsicEval: false, PreparedEvalStatements: null,
                Arguments: [Expr.Get or Expr.Call { Callee: Expr.Get }] } call })
            return new(write, null, null, Observer: call);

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
