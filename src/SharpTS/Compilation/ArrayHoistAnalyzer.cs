using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Analyzes loop bodies to identify array variables whose isinst type check
/// can be hoisted out of the loop. A variable is hoistable when:
/// - It appears as the receiver of GetIndex, SetIndex, or .length access
/// - It is not reassigned within the loop body
/// - It has a known array type in the TypeMap
/// </summary>
public static class ArrayHoistAnalyzer
{
    /// <summary>
    /// Analyzes a loop body and returns the set of array variables that can be hoisted.
    /// </summary>
    public static Dictionary<string, ArrayElementsDescriptor> Analyze(Stmt body, TypeMap? typeMap) =>
        AnalyzeFor(body, null, null, typeMap);

    /// <summary>
    /// Analyzes a loop body and condition/increment for hoistable arrays.
    /// Used for for-loops where the condition and increment are separate from the body.
    /// </summary>
    public static Dictionary<string, ArrayElementsDescriptor> AnalyzeFor(
        Stmt body, Expr? condition, Expr? increment, TypeMap? typeMap)
        => FindCandidates(body, condition, increment, typeMap)
            .ToDictionary(entry => entry.Key, entry => entry.Value.Descriptor);

    internal static Dictionary<string, (ArrayElementsDescriptor Descriptor, Expr.Variable? IndexedRead)> FindCandidates(
        Stmt body, Expr? condition, Expr? increment, TypeMap? typeMap)
    {
        if (typeMap == null) return new();

        var visitor = new ArrayAccessVisitor(typeMap);
        visitor.Visit(body);
        if (condition != null) visitor.VisitExpr(condition);
        if (increment != null) visitor.VisitExpr(increment);

        if (visitor.CannotHoist)
            return new();

        foreach (var reassigned in visitor.ReassignedVariables)
            visitor.ArrayVariables.Remove(reassigned);

        return visitor.ArrayVariables;
    }

    internal static bool IsSimpleListIndex(Expr index) =>
        index is Expr.Variable or Expr.Binary { Operator.Type: TokenType.PERCENT, Left: Expr.Variable }
        || index is Expr.Binary { Operator.Type: TokenType.PLUS or TokenType.MINUS,
            Left: Expr.Variable, Right: Expr.Literal { Value: double offset } }
            && offset is >= int.MinValue and <= int.MaxValue && offset == Math.Truncate(offset)
        || index is Expr.Literal { Value: double n } && n is >= 0 and <= int.MaxValue && n == Math.Truncate(n);

    private sealed class ArrayAccessVisitor : VariableWriteVisitor
    {
        private readonly TypeMap _typeMap;

        /// <summary>Array variables found with their descriptors.</summary>
        public Dictionary<string, (ArrayElementsDescriptor Descriptor, Expr.Variable? IndexedRead)> ArrayVariables { get; } = new();

        /// <summary>Variables that are reassigned within the loop body.</summary>
        public HashSet<string> ReassignedVariables { get; } = new();

        public bool CannotHoist { get; private set; }

        public ArrayAccessVisitor(TypeMap typeMap) => _typeMap = typeMap;

        public void VisitExpr(Expr expr) => Visit(expr);

        protected override void VisitGetIndex(Expr.GetIndex expr)
        {
            TryRegisterArrayVariable(expr.Object, indexedRead: !expr.Optional && IsSimpleListIndex(expr.Index));
            base.VisitGetIndex(expr);
        }

        protected override void VisitSetIndex(Expr.SetIndex expr)
        {
            TryRegisterArrayVariable(expr.Object);
            base.VisitSetIndex(expr);
        }

        protected override void VisitGet(Expr.Get expr)
        {
            // Detect .length access on arrays
            if (expr.Name.Lexeme == "length")
                TryRegisterArrayVariable(expr.Object);
            base.VisitGet(expr);
        }

        protected override void OnVariableWrite(Token name) => ReassignedVariables.Add(name.Lexeme);

        protected override void VisitCall(Expr.Call expr)
        {
            if (expr.Callee is Expr.Variable { Name.Lexeme: "eval" })
                CannotHoist = true;
            base.VisitCall(expr);
        }

        public override void Visit(Stmt stmt)
        {
            // A preamble outside an inner declaration cannot resolve its binding.
            // for-of/in without a declaration instead writes the existing binding.
            Token? declared = stmt switch
            {
                Stmt.Var variable => variable.Name,
                Stmt.Const constant => constant.Name,
                Stmt.ForOf forOf => forOf.Variable,
                Stmt.ForIn forIn => forIn.Variable,
                Stmt.TryCatch handler => handler.CatchParam,
                Stmt.Function function => function.Name,
                _ => null
            };
            if (declared != null) OnVariableWrite(declared);
            if (stmt is Stmt.Class or Stmt.Enum or Stmt.Namespace or Stmt.Using)
                CannotHoist = true;
            base.Visit(stmt);
        }

        private void TryRegisterArrayVariable(Expr receiver, bool indexedRead = false)
        {
            if (receiver is not Expr.Variable v) return;
            if (ArrayVariables.TryGetValue(v.Name.Lexeme, out var existing))
            {
                if (indexedRead && existing.IndexedRead == null)
                    ArrayVariables[v.Name.Lexeme] = (existing.Descriptor, v);
                return;
            }

            var typeInfo = _typeMap.Get(receiver);
            var desc = ArrayElements.Resolve(typeInfo);
            if (desc != null)
                ArrayVariables[v.Name.Lexeme] = (desc, indexedRead ? v : null);
        }
    }
}
