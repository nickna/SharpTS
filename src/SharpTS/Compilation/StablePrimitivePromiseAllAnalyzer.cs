using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Proves the narrow end-to-end primitive Promise.all shape used by the
/// unboxed result fast path. Both the promise array and the fulfilled-value
/// array are function-local, single-use bindings: the former is populated
/// only by intrinsic Promise.resolve(number), and the latter is observed only
/// through numeric index reads and length.
/// </summary>
internal static class StablePrimitivePromiseAllAnalyzer
{
    public static void Analyze(
        List<Stmt> program,
        TypeMap? typeMap,
        ClosureAnalyzer? closures,
        RuntimeFeatureSet? features,
        bool hasObservablePromiseMutation)
    {
        if (typeMap is null
            || features?.UsesArrayPrototypeMutation == true
            || features?.UsesPromisePrototypeMutation == true
            || features?.UsesWithEnvironment == true
            || features?.UsesDynamicPropertyDescriptors == true)
            return;

        if (hasObservablePromiseMutation)
            return;

        var visitor = new BindingVisitor(typeMap);
        foreach (var statement in program)
            visitor.Visit(statement);

        foreach (var (resultKey, candidate) in visitor.Results)
        {
            var inputKey = candidate.InputKey;
            if (!visitor.InputInitializers.TryGetValue(inputKey, out var input)
                || visitor.UnsafeScopes.Contains(inputKey.Scope)
                || visitor.Disqualified.Contains(resultKey)
                || visitor.Disqualified.Contains(inputKey)
                || visitor.DeclarationCounts.GetValueOrDefault(resultKey) != 1
                || visitor.DeclarationCounts.GetValueOrDefault(inputKey) != 1
                || visitor.TerminalCounts.GetValueOrDefault(inputKey) != 1
                || visitor.InputSeeds.GetValueOrDefault(inputKey, []).Any(seed =>
                    !visitor.IsProvablyPrimitiveNumber(seed, inputKey.Scope))
                || closures?.IsVariableCaptured(resultKey.Name) == true
                || closures?.IsVariableCaptured(inputKey.Name) == true)
            {
                continue;
            }

            var pushes = visitor.InputPushReceivers.GetValueOrDefault(inputKey, []);
            // A block-local array may shadow a same-named function parameter.
            // Only the binding initialized here owns a private numeric list.
            if (typeMap.GetValueBinding(input.Name) is not { } binding
                || typeMap.GetValueBinding(candidate.Iterable.Name) != binding
                || pushes.Exists(receiver => typeMap.GetValueBinding(receiver.Name) != binding))
                continue;

            // A declaration directly in the function body executes at most once.
            // All earlier producers have finished, even when one is a loop. Keep
            // a snapshot for a terminal inside a loop, or any later push.
            bool transfer = candidate.DirectDeclaration && candidate.EarlierPushes == pushes.Count
                && ReferenceEquals(typeMap.GetConstInitializer(candidate.Iterable.Name), input.Initializer)
                && closures?.IsUncapturedFunctionBinding(candidate.Iterable, binding, typeMap) == true;

            typeMap.MarkStablePrimitivePromiseAllIterable(candidate.Iterable, transfer);
            typeMap.MarkStablePrimitivePromiseAllInputInitializer(input.Initializer);
            foreach (var receiver in pushes)
                typeMap.MarkStablePrimitivePromiseAllPushReceiver(receiver);
            foreach (var seed in visitor.InputSeeds.GetValueOrDefault(inputKey, []))
                typeMap.MarkStablePrimitivePromiseAllSeedValue(seed);
            foreach (var use in visitor.ResultUses.GetValueOrDefault(resultKey, []))
                typeMap.MarkStablePrimitivePromiseAllResultUse(use);
        }
    }

    private static bool IsNumber(TypeInfo? type) => type is
        TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral;

    private static bool TryGetIntrinsicNumberResolve(
        Expr expression,
        TypeMap typeMap,
        out Expr value)
    {
        value = null!;
        expression = ExpressionUnwrapper.Unwrap(expression);
        if (expression is not Expr.Call
        {
            Optional: false,
            Callee: Expr.Get
            {
                Optional: false,
                Object: Expr.Variable promise,
                Name.Lexeme: "resolve"
            },
            Arguments: [var resolvedValue]
        } || !StablePrimitivePromiseThenAnalyzer.IsGlobalPromise(promise, typeMap)
            || !IsNumber(typeMap.Get(resolvedValue)))
        {
            return false;
        }

        value = resolvedValue;
        return true;
    }

    private static bool TryGetIntrinsicAll(
        Expr? expression,
        TypeMap typeMap,
        out Expr.Variable iterable)
    {
        iterable = null!;
        if (expression is null)
            return false;

        expression = ExpressionUnwrapper.Unwrap(expression);
        if (expression is not Expr.Await awaitExpression)
            return false;

        Expr awaited = ExpressionUnwrapper.Unwrap(awaitExpression.Expression);
        if (awaited is not Expr.Call
            {
                Optional: false,
                Callee: Expr.Get
                {
                    Optional: false,
                    Object: Expr.Variable promise,
                    Name.Lexeme: "all"
                },
                Arguments: [Expr.Variable source]
            } || !StablePrimitivePromiseThenAnalyzer.IsGlobalPromise(promise, typeMap))
        {
            return false;
        }

        iterable = source;
        return true;
    }

    private sealed class BindingVisitor(TypeMap typeMap) : AstVisitorBase
    {
        private readonly TypeMap _typeMap = typeMap;
        private int _scope;
        private int _nextScope;
        private List<Stmt>? _functionBody;
        private readonly Stack<int> _enclosingScopes = [];

        public Dictionary<(int Scope, string Name), int> DeclarationCounts { get; } = [];
        public Dictionary<(int Scope, string Name), int> TerminalCounts { get; } = [];
        public HashSet<int> UnsafeScopes { get; } = [];
        public Dictionary<(int Scope, string Name), (Token Name, Expr.ArrayLiteral Initializer)> InputInitializers { get; } = [];
        public Dictionary<(int Scope, string Name), List<Expr.Variable>> InputPushReceivers { get; } = [];
        public Dictionary<(int Scope, string Name), ResultCandidate> Results { get; } = [];
        public Dictionary<(int Scope, string Name), List<Expr.Variable>> ResultUses { get; } = [];
        public Dictionary<(int Scope, string Name), List<Expr>> InputSeeds { get; } = [];
        public HashSet<(int Scope, string Name)> StableNumericLocals { get; } = [];
        public Dictionary<(int Scope, string Name), int> StableNumericDeclarationCounts { get; } = [];
        public HashSet<(int Scope, string Name)> MutatedNumericLocals { get; } = [];
        public HashSet<(int Scope, string Name)> PotentiallyCapturedLocals { get; } = [];
        public HashSet<(int Scope, string Name)> Disqualified { get; } = [];

        protected override void VisitFunction(Stmt.Function statement) =>
            InScope(statement.Body, () => base.VisitFunction(statement));

        protected override void VisitArrowFunction(Expr.ArrowFunction expression) =>
            InScope(expression.BlockBody, () => base.VisitArrowFunction(expression));

        private void InScope(List<Stmt>? body, Action visit)
        {
            int saved = _scope;
            var previous = _functionBody;
            _functionBody = body;
            if (saved != 0)
                _enclosingScopes.Push(saved);
            _scope = ++_nextScope;
            try
            {
                visit();
            }
            finally
            {
                _functionBody = previous;
                _scope = saved;
                if (saved != 0)
                    _enclosingScopes.Pop();
            }
        }

        protected override void VisitVar(Stmt.Var statement) =>
            HandleDeclaration(statement, statement.Name, statement.TypeAnnotation, statement.Initializer);

        protected override void VisitConst(Stmt.Const statement) =>
            HandleDeclaration(statement, statement.Name, statement.TypeAnnotation, statement.Initializer);

        private void HandleDeclaration(Stmt declaration, Token name, string? annotation, Expr? initializer)
        {
            var key = (_scope, name.Lexeme);
            DeclarationCounts[key] = DeclarationCounts.GetValueOrDefault(key) + 1;

            if (annotation == "number"
                && initializer is Expr.Literal { Value: double })
            {
                StableNumericLocals.Add(key);
                StableNumericDeclarationCounts[key] =
                    StableNumericDeclarationCounts.GetValueOrDefault(key) + 1;
            }

            if (_scope != 0
                && annotation?.Replace(" ", "", StringComparison.Ordinal) == "Promise<number>[]"
                && initializer is Expr.ArrayLiteral { Elements.Count: 0 } emptyArray)
            {
                InputInitializers[key] = (name, emptyArray);
            }

            if (_scope != 0
                && annotation?.Replace(" ", "", StringComparison.Ordinal) == "number[]"
                && TryGetIntrinsicAll(initializer, _typeMap, out var iterable))
            {
                var inputKey = (_scope, iterable.Name.Lexeme);
                Results[key] = new ResultCandidate(inputKey, iterable,
                    _functionBody?.Exists(s => ReferenceEquals(s, declaration)) == true,
                    InputPushReceivers.GetValueOrDefault(inputKey)?.Count ?? 0);
                TerminalCounts[inputKey] = TerminalCounts.GetValueOrDefault(inputKey) + 1;
                return;
            }

            if (initializer is not null)
                Visit(initializer);
        }

        // Constructor evaluation and class initializers can observe an alias.
        // The base visitor skips the callee and some class evaluation sites.
        protected override void VisitNew(Expr.New expression)
        {
            Visit(expression.Callee);
            base.VisitNew(expression);
        }

        protected override void VisitClass(Stmt.Class statement)
        {
            ExcludeVisibleScopes();
            base.VisitClass(statement);
        }

        protected override void VisitClassExpr(Expr.ClassExpr expression)
        {
            ExcludeVisibleScopes();
            base.VisitClassExpr(expression);
        }

        private void ExcludeVisibleScopes()
        {
            UnsafeScopes.Add(_scope);
            UnsafeScopes.UnionWith(_enclosingScopes);
        }

        protected override void VisitCall(Expr.Call expression)
        {
            if (ExpressionUnwrapper.Unwrap(expression.Callee) is Expr.Variable { Name.Lexeme: "eval" })
                ExcludeVisibleScopes();

            if (!expression.Optional
                && expression.Callee is Expr.Get
                {
                    Optional: false,
                    Object: Expr.Variable receiver,
                    Name.Lexeme: "push"
                })
            {
                var key = (_scope, receiver.Name.Lexeme);
                if (InputInitializers.ContainsKey(key)
                    && expression.Arguments is [var argument]
                    && TryGetIntrinsicNumberResolve(argument, _typeMap, out var value))
                {
                    if (!InputSeeds.TryGetValue(key, out var seeds))
                        InputSeeds[key] = seeds = [];
                    seeds.Add(value);
                    if (!InputPushReceivers.TryGetValue(key, out var receivers))
                        InputPushReceivers[key] = receivers = [];
                    receivers.Add(receiver);
                    Visit(argument);
                    return;
                }
            }

            base.VisitCall(expression);
        }

        protected override void VisitGet(Expr.Get expression)
        {
            if (!expression.Optional
                && expression.Name.Lexeme == "length"
                && expression.Object is Expr.Variable receiver
                && Results.ContainsKey((_scope, receiver.Name.Lexeme)))
            {
                RecordResultUse(receiver);
                return;
            }

            base.VisitGet(expression);
        }

        protected override void VisitGetIndex(Expr.GetIndex expression)
        {
            if (!expression.Optional
                && expression.Object is Expr.Variable receiver
                && Results.ContainsKey((_scope, receiver.Name.Lexeme))
                && IsNumber(_typeMap.Get(expression.Index)))
            {
                RecordResultUse(receiver);
                Visit(expression.Index);
                return;
            }

            base.VisitGetIndex(expression);
        }

        private void RecordResultUse(Expr.Variable variable)
        {
            var key = (_scope, variable.Name.Lexeme);
            if (!ResultUses.TryGetValue(key, out var uses))
                ResultUses[key] = uses = [];
            uses.Add(variable);
        }

        protected override void VisitVariable(Expr.Variable expression)
        {
            MarkPotentialCapture(expression.Name.Lexeme);
            var key = (_scope, expression.Name.Lexeme);
            if (InputInitializers.ContainsKey(key) || Results.ContainsKey(key))
                Disqualified.Add(key);
        }

        private void RecordWrite(Token target)
        {
            MarkPotentialCapture(target.Lexeme);
            MutatedNumericLocals.Add((_scope, target.Lexeme));
            Disqualified.Add((_scope, target.Lexeme));
        }

        // Iteration targets are tokens, so the ordinary variable visitor
        // misses them. A loop can replace the input, a seed or the result.
        // A shadow with the same spelling also defeats this name-based proof.
        protected override void VisitForOf(Stmt.ForOf statement)
        {
            RecordWrite(statement.Variable);
            base.VisitForOf(statement);
        }

        protected override void VisitForIn(Stmt.ForIn statement)
        {
            RecordWrite(statement.Variable);
            base.VisitForIn(statement);
        }

        protected override void VisitAssign(Expr.Assign expression)
        {
            RecordWrite(expression.Name);
            base.VisitAssign(expression);
        }

        protected override void VisitCompoundAssign(Expr.CompoundAssign expression)
        {
            RecordWrite(expression.Name);
            base.VisitCompoundAssign(expression);
        }

        protected override void VisitLogicalAssign(Expr.LogicalAssign expression)
        {
            RecordWrite(expression.Name);
            base.VisitLogicalAssign(expression);
        }

        public bool IsProvablyPrimitiveNumber(
            Expr expression,
            int scope)
        {
            expression = ExpressionUnwrapper.Unwrap(expression);
            if (expression is Expr.Literal { Value: double })
                return true;

            if (expression is not Expr.Variable variable)
                return false;

            var key = (scope, variable.Name.Lexeme);
            return StableNumericLocals.Contains(key)
                && !MutatedNumericLocals.Contains(key)
                && StableNumericDeclarationCounts.GetValueOrDefault(key)
                    == DeclarationCounts.GetValueOrDefault(key)
                && !PotentiallyCapturedLocals.Contains(key);
        }

        private void MarkPotentialCapture(string name)
        {
            foreach (int scope in _enclosingScopes)
                PotentiallyCapturedLocals.Add((scope, name));
        }

        public sealed record ResultCandidate(
            (int Scope, string Name) InputKey,
            Expr.Variable Iterable,
            bool DirectDeclaration,
            int EarlierPushes);
    }
}
