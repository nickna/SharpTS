using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

// Scalar replacement across a sequential fill and an identity-only traversal.
// The array can outlive the function. Every use of its binding must belong to a
// verified pair, so no caller can see a row before the next dominating fill.
internal sealed class PromiseLiteralProjection(Expr.Variable array, Expr bound, int length, Expr condition)
{
    internal Expr.Variable Array => array;
    internal Expr Bound => bound;
    internal int Length => length;
    internal Expr Condition => condition;
    internal List<Expr.Variable> Captures { get; } = [];
    internal readonly record struct Operand(Expr Source, int Offset);
    internal Dictionary<Expr.Binary, (Operand Left, Operand Right)> Comparisons { get; } =
        new(ReferenceEqualityComparer.Instance);

    internal static void Register(List<Stmt> statements, TypeMap types, RuntimeFeatureSet features,
        Func<Stmt.Const, bool> isPrivate)
    {
        var candidates = new Dictionary<BindingSymbol, HashSet<Token>>(ReferenceEqualityComparer.Instance);
        foreach (var statement in statements)
            if (statement is Stmt.Const { Initializer: Expr.ArrayLiteral { Elements.Count: 0 } } list &&
                isPrivate(list) && types.GetValueBinding(list.Name) is { } symbol)
                candidates[symbol] = new(ReferenceEqualityComparer.Instance) { list.Name };
        if (candidates.Count == 0) return;

        var visitor = new Uses(types, candidates);
        foreach (var statement in statements) visitor.Visit(statement);
        types.RemoveBindingsWithUntrackedUses(candidates, tokens => tokens);
        foreach (var (symbol, fill, plan) in visitor.Plans)
            if (candidates.ContainsKey(symbol) && !visitor.ExposedNames.Contains(symbol.Name))
                features.PromiseLiteralFills[fill] = plan;
    }

    private sealed class Uses(TypeMap types, Dictionary<BindingSymbol, HashSet<Token>> candidates) : AstVisitorBase
    {
        internal List<(BindingSymbol, Stmt.For, PromiseLiteralProjection)> Plans { get; } = [];
        internal HashSet<string> ExposedNames { get; } = new(StringComparer.Ordinal);

        // Some runtime expressions, notably computed class member names, may
        // have neither a value binding nor a visit in the ordinary AST walk.
        protected override void VisitClass(Stmt.Class stmt) => candidates.Clear();
        protected override void VisitClassExpr(Expr.ClassExpr expr) => candidates.Clear();

        protected override void VisitVariable(Expr.Variable expr)
        {
            if (types.GetValueBinding(expr.Name) == null) ExposedNames.Add(expr.Name.Lexeme);
        }

        protected override void VisitExport(Stmt.Export stmt)
        {
            if (stmt is { FromModulePath: null, NamedExports: { } names })
                foreach (var specifier in names) ExposedNames.Add(specifier.LocalName.Lexeme);
            base.VisitExport(stmt);
        }

        protected override void VisitFunction(Stmt.Function stmt)
        {
            if (!stmt.IsAsync && !stmt.IsGenerator && stmt.Body != null) Inspect(stmt.Body);
            base.VisitFunction(stmt);
        }

        protected override void VisitArrowFunction(Expr.ArrowFunction expr)
        {
            if (!expr.IsAsync && !expr.IsGenerator && expr.BlockBody != null) Inspect(expr.BlockBody);
            base.VisitArrowFunction(expr);
        }

        private static Stmt Single(Stmt statement) =>
            statement is Stmt.Block { Statements: [var only] } ? only : statement;

        private void Inspect(List<Stmt> body)
        {
            // A local numeric update cannot run guest code. Calls, coercible
            // accumulators or a write to the induction variable could reenter
            // the producer or invalidate the bounds proof.
            for (int i = 0; i + 2 < body.Count; i++)
            {
                if (body[i] is not Stmt.For fill ||
                    Single(fill.Body) is not Stmt.Expression { Expr: Expr.SetIndex
                        { Object: Expr.Variable target, Index: Expr.Variable index } write } ||
                    types.GetValueBinding(target.Name) is not { } symbol ||
                    !candidates.TryGetValue(symbol, out var tokens) ||
                    !Range(fill, out var induction, out var from, out var length) || from != 0 ||
                    types.GetValueBinding(index.Name) != induction ||
                    body[i + 1] is not Stmt.Var { IsVar: false, IsSourceConst: false, IsDeclare: false,
                        Initializer: Expr.Literal { Value: double } } accumulator ||
                    body[i + 2] is not Stmt.For scan ||
                    !Range(scan, out var counter, out var start, out var limit) || limit > length ||
                    Single(scan.Body) is not Stmt.If { ElseBranch: null } branch ||
                    Single(branch.ThenBranch) is not Stmt.Expression { Expr: Expr.PostfixIncrement
                        { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable total } } ||
                    types.GetValueBinding(total.Name) is not { } sum || types.GetValueBinding(accumulator.Name) != sum)
                    continue;

                var plan = new PromiseLiteralProjection(target, ((Expr.Binary)fill.Condition!).Right, length, branch.Condition);
                var reads = new List<Token>();
                if (!Validate(plan, symbol, induction, write.Value, counter, start, reads) || reads.Count == 0)
                    continue;

                tokens.Add(target.Name);
                tokens.UnionWith(reads);
                Plans.Add((symbol, fill, plan));
            }
        }

        // Only exact, bounded integer ranges. An arbitrary numeric expression
        // could invoke guest code between a store and its use.
        private bool Range(Stmt.For loop, out BindingSymbol counter, out int from, out int limit)
        {
            counter = null!;
            from = limit = 0;
            if (loop.Initializer is not Stmt.Var { IsVar: false, IsSourceConst: false, IsDeclare: false,
                    Initializer: Expr.Literal { Value: double initial } } local ||
                types.GetValueBinding(local.Name) is not { } binding ||
                loop.Condition is not Expr.Binary { Left: Expr.Variable test, Operator.Type: TokenType.LESS } condition ||
                types.GetValueBinding(test.Name) != binding ||
                loop.Increment is not Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS,
                    Operand: Expr.Variable increment } || types.GetValueBinding(increment.Name) != binding)
                return false;

            var bound = condition.Right is Expr.Variable v ? types.GetConstInitializer(v.Name) : condition.Right;
            if (bound is not Expr.Literal { Value: double n } || n is <= 0 or > int.MaxValue ||
                n != (int)n || initial < 0 || initial >= n || initial != (int)initial)
                return false;
            counter = binding;
            from = (int)initial;
            limit = (int)n;
            return true;
        }

        private bool Validate(PromiseLiteralProjection plan, BindingSymbol symbol, BindingSymbol induction,
            Expr row, BindingSymbol counter, int start, List<Token> reads)
        {
            var fields = new Dictionary<string, Expr>(StringComparer.Ordinal);
            if (row is Expr.ArrayLiteral { Elements.Count: > 0, HoleIndices: null } tuple)
            {
                foreach (var element in tuple.Elements)
                    if (!ValidSource(element)) return false;
            }
            else if (row is Expr.ObjectLiteral record)
            {
                foreach (var property in record.Properties)
                    if (property is not { Kind: Expr.ObjectPropertyKind.Value, Key: Expr.IdentifierKey key,
                            IsSpread: false, IsPrototypeSetter: false } ||
                        !fields.TryAdd(key.Name.Lexeme, property.Value) || !ValidSource(property.Value))
                        return false;
            }
            else return false;
            return Predicate(plan.Condition, start);

            bool ValidSource(Expr source)
            {
                if (source is Expr.Variable capture && IsShared(capture))
                {
                    plan.Captures.Add(capture);
                    return true;
                }
                // No assimilation, executor, rejection or reaction can be
                // observed when the intrinsic resolves a primitive number.
                return source is Expr.Call { Optional: false, Arguments: [var value],
                    Callee: Expr.Get { Optional: false, Object: Expr.Variable promise, Name.Lexeme: "resolve" } } &&
                    StablePrimitivePromiseThenAnalyzer.IsGlobalPromise(promise, types) &&
                    (value is Expr.Literal { Value: double } ||
                        value is Expr.Variable v && types.GetValueBinding(v.Name) == induction);
            }

            bool IsShared(Expr.Variable v) => types.Get(v) is TypeInfo.Promise && types.GetConstInitializer(v.Name) != null;
            bool IsCounter(Expr expr) => expr is Expr.Variable v && types.GetValueBinding(v.Name) == counter;
            bool IsFirst(Expr expr) => expr is Expr.Binary { Operator.Type: TokenType.EQUAL_EQUAL_EQUAL,
                Left: var index, Right: Expr.Literal { Value: 0d } } && IsCounter(index);

            bool Predicate(Expr expr, int minimum)
            {
                if (expr is Expr.Grouping group) return Predicate(group.Expression, minimum);
                if (expr is Expr.Logical logical)
                {
                    if (logical.Operator.Type == TokenType.OR_OR && IsFirst(logical.Left))
                        return Predicate(logical.Right, Math.Max(1, minimum));
                    return logical.Operator.Type is TokenType.AND_AND or TokenType.OR_OR &&
                        Predicate(logical.Left, minimum) && Predicate(logical.Right, minimum);
                }
                if (expr is not Expr.Binary { Operator.Type: TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL } test ||
                    Read(test.Left, minimum) is not { } left || Read(test.Right, minimum) is not { } right)
                    return false;
                plan.Comparisons[test] = (left, right);
                return true;
            }

            Operand? Read(Expr expr, int minimum)
            {
                if (expr is Expr.Variable v && IsShared(v)) return new(v, 0);
                Expr source;
                Expr receiver;
                if (expr is Expr.GetIndex { Optional: false, Index: Expr.Literal { Value: double slot } } item &&
                    row is Expr.ArrayLiteral array && slot >= 0 && slot < array.Elements.Count && slot == (int)slot)
                {
                    receiver = item.Object;
                    source = array.Elements[(int)slot];
                }
                else if (expr is Expr.Get { Optional: false, Defaulted: false } get &&
                    fields.TryGetValue(get.Name.Lexeme, out var field))
                {
                    receiver = get.Object;
                    source = field;
                }
                else return null;

                if (receiver is not Expr.GetIndex { Optional: false, Object: Expr.Variable list } access ||
                    types.GetValueBinding(list.Name) != symbol) return null;
                reads.Add(list.Name);
                if (IsCounter(access.Index)) return new(source, 0);
                if (access.Index is Expr.Binary { Operator.Type: TokenType.MINUS, Left: var index,
                    Right: Expr.Literal { Value: double delta } } && IsCounter(index) &&
                    delta >= 0 && delta <= minimum && delta == (int)delta)
                    return new(source, (int)delta);
                return null;
            }
        }
    }
}
