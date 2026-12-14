using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Resolves exact call nodes to stable declarations. Local aliases are admitted
/// only in the caller's leading lexical scope, after initialization, and with a
/// unique declaration in that caller. Nested scopes with a conflicting name
/// conservatively disable that alias. No alias proof crosses a callable boundary.
/// </summary>
internal static class NumericRestCallBindingAnalyzer
{
    public static Dictionary<Stmt.Function, List<Expr.Call>> Analyze(
        IReadOnlyList<Stmt> statements, IReadOnlyList<Stmt.Function> functions,
        IReadOnlySet<Stmt.Function> stableFunctions, TypeMap? types = null, RuntimeFeatureSet? features = null,
        Dictionary<Expr.Call, Stmt.For>? offsetLoops = null)
    {
        var globals = functions.Where(stableFunctions.Contains)
            .GroupBy(f => f.Name.Lexeme).Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.Single(), StringComparer.Ordinal);
        var result = new Dictionary<Stmt.Function, List<Expr.Call>>(ReferenceEqualityComparer.Instance);
        var moduleNames = new Declarations();
        foreach (var statement in statements) moduleNames.Visit(statement);
        if (moduleNames.HasUnresolvedBindingPattern) return result;
        // The function declaration itself contributes one. Any other declaration
        // of the name in the module prevents direct binding resolution.
        foreach (string name in globals.Keys.ToArray())
            if (moduleNames.Counts.GetValueOrDefault(name) != 1) globals.Remove(name);

        var spreads = types != null && features is
            { UsesArrayPrototypeMutation: false, UsesDynamicPropertyDescriptors: false,
              UsesWithEnvironment: false, UsesAliasedGlobalEvaluator: false }
            ? new LiteralSpreads(types) : null;
        new Calls(globals, moduleNames, result, allowAliases: false, offsetLoops: offsetLoops).VisitStatements(statements);
        foreach (var function in functions)
        {
            if (function.Body == null) continue;
            var names = new Declarations();
            foreach (var parameter in function.Parameters) names.Add(parameter.Name.Lexeme);
            foreach (var statement in function.Body) names.Visit(statement);
            if (names.HasUnresolvedBindingPattern) continue;
            new Calls(globals, names, result, allowAliases: true, spreads, offsetLoops).VisitStatements(function.Body);
        }
        spreads?.Publish(features!);
        return result;
    }

    // A const alone does not protect array contents. Require every source use of
    // the binding to be a trailing spread after initialization, in the same
    // function. This also excludes writes through aliases and captured uses.
    private sealed class LiteralSpreads(TypeMap types)
    {
        private sealed record Tail(List<Expr> Elements)
        {
            public HashSet<Token> Uses { get; } = new(ReferenceEqualityComparer.Instance);
            public List<Expr.Call> Calls { get; } = [];
        }
        private readonly Dictionary<BindingSymbol, Tail> _tails = new(ReferenceEqualityComparer.Instance);

        public void Declare(Stmt.Const declaration)
        {
            if (declaration.Initializer is Expr.ArrayLiteral { Elements: var elements, HoleIndices: null or { Count: 0 } }
                && elements.Count <= StableNumericRestFunctionAnalyzer.MaximumRestArity
                && elements.All(value => value is Expr.Literal { Value: double })
                && types.GetValueBinding(declaration.Name) is { } binding)
            {
                var tail = new Tail(elements);
                tail.Uses.Add(declaration.Name);
                _tails[binding] = tail;
            }
        }

        public void Record(Expr.Call call, Stmt.Function target)
        {
            if (call.Arguments is not [.., Expr.Spread { IsMaterializedArguments: false, Expression: Expr.Variable source }]
                || types.GetValueBinding(source.Name) is not { } binding
                || !_tails.TryGetValue(binding, out var tail)
                || call.Arguments.Take(call.Arguments.Count - 1).Any(arg => arg is not (Expr.Literal { Value: double } or Expr.Variable)))
                return;
            int arity = call.Arguments.Count - 1 + tail.Elements.Count;
            if (arity > StableNumericRestFunctionAnalyzer.MaximumRestArity
                || !StableNumericRestFunctionAnalyzer.ReturnsNumberForArity(target, arity)) return;
            tail.Uses.Add(source.Name);
            tail.Calls.Add(call);
        }

        public void Publish(RuntimeFeatureSet features)
        {
            types.RemoveBindingsWithUntrackedUses(_tails, tail => tail.Uses);
            foreach (var tail in _tails.Values)
                foreach (var call in tail.Calls)
                    features.NumericRestSpreadArguments[call] = [.. call.Arguments.Take(call.Arguments.Count - 1), .. tail.Elements];
        }
    }

    private sealed class Declarations : AstVisitorBase
    {
        public Dictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);
        public bool HasUnresolvedBindingPattern { get; private set; }
        public void Add(string name) => Counts[name] = Counts.GetValueOrDefault(name) + 1;
        protected override void VisitVar(Stmt.Var stmt) { Add(stmt.Name.Lexeme); base.VisitVar(stmt); }
        protected override void VisitConst(Stmt.Const stmt) { Add(stmt.Name.Lexeme); base.VisitConst(stmt); }
        protected override void VisitFunction(Stmt.Function stmt) => Add(stmt.Name.Lexeme);
        protected override void VisitClass(Stmt.Class stmt) => Add(stmt.Name.Lexeme);
        protected override void VisitEnum(Stmt.Enum stmt) => Add(stmt.Name.Lexeme);
        protected override void VisitArrowFunction(Expr.ArrowFunction expr) { }
        protected override void VisitClassExpr(Expr.ClassExpr expr) { }
        protected override void VisitForOf(Stmt.ForOf stmt) { Add(stmt.Variable.Lexeme); base.VisitForOf(stmt); }
        protected override void VisitForIn(Stmt.ForIn stmt) { Add(stmt.Variable.Lexeme); base.VisitForIn(stmt); }
        protected override void VisitTryCatch(Stmt.TryCatch stmt)
        {
            if (stmt.CatchParam != null) Add(stmt.CatchParam.Lexeme);
            base.VisitTryCatch(stmt);
        }

        protected override void VisitUsing(Stmt.Using stmt)
        {
            foreach (var binding in stmt.Bindings)
            {
                if (binding.Name != null) Add(binding.Name.Lexeme);
                else HasUnresolvedBindingPattern = true;
            }
            base.VisitUsing(stmt);
        }
    }

    private sealed class Calls(Dictionary<string, Stmt.Function> globals, Declarations names,
        Dictionary<Stmt.Function, List<Expr.Call>> result, bool allowAliases, LiteralSpreads? spreads = null,
        Dictionary<Expr.Call, Stmt.For>? offsetLoops = null) : AstVisitorBase
    {
        // The declaration node is retained to make the binding identity explicit.
        private readonly Dictionary<string, (Stmt.Const Binding, Stmt.Function Target)> _aliases = [];
        private Stmt.For? _loop;

        protected override void VisitFor(Stmt.For stmt)
        {
            var outer = _loop;
            _loop = stmt;
            base.VisitFor(stmt);
            _loop = outer;
        }

        public void VisitStatements(IEnumerable<Stmt> statements)
        {
            foreach (var statement in statements)
            {
                if (allowAliases && statement is Stmt.Const declaration
                    && names.Counts.GetValueOrDefault(declaration.Name.Lexeme) == 1
                    && declaration.Initializer is Expr.Variable source)
                {
                    Visit(declaration.Initializer);
                    if (Resolve(source.Name.Lexeme) is { } target)
                        _aliases[declaration.Name.Lexeme] = (declaration, target);
                }
                else Visit(statement);
                if (statement is Stmt.Const local && names.Counts.GetValueOrDefault(local.Name.Lexeme) == 1)
                    spreads?.Declare(local);
            }
        }

        private Stmt.Function? Resolve(string name)
        {
            if (_aliases.TryGetValue(name, out var alias)) return alias.Target;
            // At module level, the sole function declaration is the global.
            if (names.Counts.ContainsKey(name) && allowAliases) return null;
            return globals.GetValueOrDefault(name);
        }

        protected override void VisitCall(Expr.Call call)
        {
            if (!call.Optional && call.Callee is Expr.Variable variable
                && Resolve(variable.Name.Lexeme) is { } target)
            {
                if (!result.TryGetValue(target, out var calls)) result[target] = calls = [];
                calls.Add(call);
                if (offsetLoops != null && _loop != null &&
                    call.Arguments is [Expr.Binary { Operator.Type: TokenType.PERCENT }, ..])
                    offsetLoops[call] = _loop;
                spreads?.Record(call, target);
            }
            base.VisitCall(call);
        }

        // Do not inherit proofs into closures, defaults, methods, or class fields.
        protected override void VisitFunction(Stmt.Function stmt) { }
        protected override void VisitArrowFunction(Expr.ArrowFunction expr) { }
        protected override void VisitClass(Stmt.Class stmt) { }
        protected override void VisitClassExpr(Expr.ClassExpr expr) { }
    }
}
