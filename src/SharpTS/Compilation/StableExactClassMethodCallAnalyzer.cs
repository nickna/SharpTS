using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Records deliberately narrow exact-instance method calls. A local candidate must
/// be a uniquely declared <c>const</c> initialized directly with <c>new C(...)</c> in
/// the same function/arrow scope as the call, and its static receiver type must still
/// be that same class. Nested functions get independent scopes, so captured aliases
/// and shadowed names stay on the public virtual method path.
/// </summary>
internal static class StableExactClassMethodCallAnalyzer
{
    public static void Analyze(
        List<Stmt> program,
        TypeMap? typeMap,
        RuntimeFeatureSet? features,
        TypeMapper typeMapper)
    {
        if (typeMap is null
            || features?.UsesDynamicPropertyDescriptors != false
            || features.UsesObjectIntegrityMutation
            || features.UsesClassPrototypeMutation)
            return;

        var visitor = new Visitor(typeMap);
        var sources = new ClassSources(typeMap);
        foreach (var statement in program)
        {
            visitor.Visit(statement);
            sources.Visit(statement);
        }

        sources.CheckConstructorBindings(program);
        Dictionary<BindingSymbol, (Expr.New Construction, PrivateLoopReceiverInfo Receiver,
            HashSet<Token> AllowedUses)> privateReceivers = new(ReferenceEqualityComparer.Instance);
        bool stableConstructors = !features.UsesWithEnvironment && !sources.MayWriteUnknownBinding
            && !sources.Classes.Keys.Any(sources.Names.Contains);
        foreach (var (key, candidate) in visitor.Candidates)
        {
            if (visitor.DeclarationCounts.GetValueOrDefault(key) != 1
                || visitor.DisqualifiedCandidates.Contains(key)
                || !visitor.Calls.TryGetValue(key, out var calls))
                continue;

            var targets = NativeFieldTargets(candidate.Construction, calls, sources, typeMap, out var baseClass);
            bool privateLoop = key.Scope != 0 && stableConstructors && !sources.Names.Contains(key.Name)
                && targets != null && calls.Any(visitor.LoopCalls.Contains)
                && typeMapper.HeldClassConstructions?.RequiresValueConstruction(candidate.Construction) == false;
            Dictionary<Expr.Get, ObjectConsumerInfo>? loopMethods = privateLoop ? new(ReferenceEqualityComparer.Instance) : null;
            foreach (var method in calls)
            {
                // A loop binding can shadow the const within the same function
                // and even have the same class while referring to an escaped object.
                if (method.Object is Expr.Variable receiver
                    && ReferenceEquals(typeMap.GetValueBinding(receiver.Name), candidate.Binding)
                    && !typeMapper.IsDynamicClassInstance(typeMap.Get(method.Object))
                    && TryGetInstanceClassName(typeMap.Get(method.Object), out string? receiverClass)
                    && receiverClass == candidate.ClassName)
                {
                    typeMap.MarkStableExactPrimitiveMethodCall(method);
                    if (targets?.TryGetValue(method, out var target) == true)
                    {
                        typeMap.MarkNativePrimitiveFieldMethodCall(method, target.Depth);
                        if (loopMethods != null && !visitor.CallsWithArguments.Contains(method)
                            && target.Method.Parameters.Count == 0
                            && StableObjectConsumerAnalyzer.TrySummarizeBody(target.Method, null, out var summary))
                            loopMethods[method] = summary;
                    }
                }
            }
            // Keep all fields in sync across the entire local lifetime. One call
            // with unknown behavior requires ordinary storage at every call.
            if (loopMethods != null && loopMethods.Count == calls.Count)
            {
                HashSet<Token> uses = new(ReferenceEqualityComparer.Instance) { candidate.Declaration };
                foreach (var method in calls) uses.Add(((Expr.Variable)method.Object).Name);
                var values = baseClass == null ? null :
                    StableClassLocalScalarReplacementAnalyzer.GetNumericConstructorValues(baseClass, candidate.Construction);
                privateReceivers[candidate.Binding] = (candidate.Construction, new(loopMethods, values), uses);
            }
        }

        typeMap.RemoveBindingsWithUntrackedUses(privateReceivers, plan => plan.AllowedUses);
        foreach (var plan in privateReceivers.Values)
            typeMap.MarkPrivateLoopReceiver(plan.Construction, plan.Receiver);

        foreach (var method in visitor.ImmediateCalls)
        {
            if (typeMapper.IsDynamicClassInstance(typeMap.Get(method.Object))) continue;
            typeMap.MarkStableExactPrimitiveMethodCall(method);
            if (method.Object is Expr.New construction &&
                NativeFieldTargets(construction, [method], sources, typeMap, out _) is { } targets)
                typeMap.MarkNativePrimitiveFieldMethodCall(method, targets[method].Depth);
        }
    }

    private sealed class ClassSources(TypeMap map) : StableFunctionBindingAnalyzer.WrittenNameCollector
    {
        internal Dictionary<string, Stmt.Class?> Classes { get; } = new(StringComparer.Ordinal);
        private readonly Dictionary<BindingSymbol, HashSet<Token>> _constructorUses = new(ReferenceEqualityComparer.Instance);

        // Limit constructor elision to top-level declarations whose only value
        // uses are direct construction and simple heritage references. In
        // particular an alias may expose the constructor or its prototype.
        internal void CheckConstructorBindings(List<Stmt> program)
        {
            Dictionary<BindingSymbol, BindingSymbol> parents = new(ReferenceEqualityComparer.Instance);
            foreach (var declaration in program.OfType<Stmt.Class>())
            {
                if (Track(declaration.Name) is { } child &&
                    declaration.SuperclassExpr is Expr.Variable parent && Track(parent.Name) is { } ancestor)
                    parents[child] = ancestor;
            }
            map.RemoveBindingsWithUntrackedUses(_constructorUses, uses => uses);

            // An escaped subclass exposes its parent constructor through its
            // prototype chain. Remove each ancestor at most once, even in a cycle.
            foreach (var child in parents.Keys)
            {
                if (_constructorUses.ContainsKey(child)) continue;
                var current = child;
                while (parents.TryGetValue(current, out var parent) && _constructorUses.Remove(parent))
                    current = parent;
            }
        }

        private BindingSymbol? Track(Token name)
        {
            if (map.GetValueBinding(name) is not { } binding) return null;
            if (!_constructorUses.TryGetValue(binding, out var uses))
                _constructorUses[binding] = uses = new(ReferenceEqualityComparer.Instance);
            uses.Add(name);
            return binding;
        }

        protected override void VisitNew(Expr.New expression)
        {
            if (expression.Callee is Expr.Variable name) Track(name.Name);
            base.VisitNew(expression);
        }

        internal bool HasPrivateConstructor(Stmt.Class declaration) =>
            map.GetValueBinding(declaration.Name) is { } binding &&
            _constructorUses.TryGetValue(binding, out var uses) && uses.Contains(declaration.Name) &&
            declaration.StaticInitializers is not { Count: > 0 } && !declaration.IsAbstract &&
            declaration.Methods.All(m => !m.IsStatic && !m.IsPrivate &&
                m.Parameters.All(p => p.Decorators is not { Count: > 0 } && p.DestructuredProperties is null));

        protected override void VisitClass(Stmt.Class statement)
        {
            if (!Classes.TryAdd(statement.Name.Lexeme, statement)) Classes[statement.Name.Lexeme] = null;
            base.VisitClass(statement);
        }
    }

    private static Dictionary<Expr.Get, (int Depth, Stmt.Function Method)>? NativeFieldTargets(Expr.New construction, IReadOnlyList<Expr.Get> calls,
        ClassSources sources, TypeMap map, out Stmt.Class? privateBase)
    {
        privateBase = null;
        var classes = sources.Classes;
        if (construction.Callee is not Expr.Variable name ||
            !classes.TryGetValue(name.Name.Lexeme, out var source) || source is null ||
            map.Get(construction) is not TypeInfo.Instance receiver ||
            map.GetClassType(source) is not { } exact ||
            DeclarationId(receiver.ResolvedClassType) != exact.Core.DeclarationId ||
            construction.Arguments.Any(argument => argument is Expr.Spread))
            return null;

        // Only an implicit derived constructor forwards these exact arguments.
        // A derived field, initializer or accessor can replace the base storage
        // or expose the receiver before the first apparently private call.
        List<Stmt.Class> chain = [];
        while (true)
        {
            if (source.IsDeclare || source.Decorators is { Count: > 0 } ||
                source.TypeParams is { Count: > 0 } || source.AutoAccessors is { Count: > 0 } ||
                source.Accessors is { Count: > 0 } ||
                source.Methods.Any(m => m.ComputedKey is not null || m.Decorators is { Count: > 0 }))
                return null;
            chain.Add(source);
            if (source.SuperclassExpr is null) break;
            if (chain.Count > classes.Count || source.SuperclassExpr is not Expr.Variable parent ||
                source.Fields.Count != 0 || source.Methods.Any(m => m.Name.Lexeme == "constructor") ||
                !classes.TryGetValue(parent.Name.Lexeme, out var next) || next is null ||
                map.GetClassType(next) is not { } resolved ||
                DeclarationId(map.GetClassType(source)?.Superclass) != resolved.Core.DeclarationId)
                return null;
            source = next;
        }
        if (!InitializesNativeFields(source, construction, map)) return null;
        if (chain.All(sources.HasPrivateConstructor)) privateBase = source;

        Dictionary<Expr.Get, (int Depth, Stmt.Function Method)> targets = new(ReferenceEqualityComparer.Instance);
        foreach (var call in calls)
        {
            for (int depth = 0; depth < chain.Count; depth++)
            {
                var methods = chain[depth].Methods.Where(m => !m.IsStatic && m.Name.Lexeme == call.Name.Lexeme).ToArray();
                if (methods.Length == 0) continue;
                if (methods.Length != 1) return null;
                var method = methods[0];
                if (method.IsAsync || method.IsGenerator || method.IsPrivate || method.IsAbstract ||
                    method.TypeParams is { Count: > 0 }) return null;
                if (method.Parameters.Count == 0 && method.Body is
                    [Stmt.Return { Value: Expr.Call { Optional: false, Callee: Expr.Super { Method: { } forwarded }, Arguments.Count: 0 } }]
                    && forwarded.Lexeme == call.Name.Lexeme)
                    continue;
                if (!PrimitiveFieldValueAnalysis.NativeMethodPreservesFields(method, map) ||
                    chain.Count > 1 && !PrimitiveFieldValueAnalysis.OnlyUsesNumericFields(method, map))
                    return null;
                targets[call] = (depth, method);
                break;
            }
            if (!targets.ContainsKey(call)) return null;
        }
        return targets;
    }

    private static int? DeclarationId(TypeInfo? type) => type is TypeInfo.MutableClass mutable
        ? mutable.FreezeCore().DeclarationId
        : ClassInfoAccessor.Get(type, c => c.Core, c => c.Core)?.DeclarationId;

    private static bool InitializesNativeFields(Stmt.Class source, Expr.New construction, TypeMap map)
    {
        if (source.Fields.Any(field => field.ComputedKey is not null || field.IsDeclare ||
                field.Decorators is { Count: > 0 } ||
                (!field.IsStatic && field.Initializer is not null && field.Initializer is not Expr.Literal)))
            return false;

        var fieldTypes = map.GetClassType(source)?.FieldTypes;
        if (fieldTypes is null) return false;
        Dictionary<string, TokenType> primitiveFields = new(StringComparer.Ordinal);
        foreach (var field in source.Fields.Where(field => !field.IsStatic && !field.IsPrivate))
            if (fieldTypes.GetValueOrDefault(field.Name.Lexeme) is TypeInfo.Primitive
                { Type: TokenType.TYPE_NUMBER or TokenType.TYPE_BOOLEAN } primitive)
                primitiveFields[field.Name.Lexeme] = primitive.Type;

        bool NativeLiteral(Expr? value, TokenType kind) => kind == TokenType.TYPE_NUMBER
            ? value is Expr.Literal { Value: double }
            : value is Expr.Literal { Value: bool };
        HashSet<string> initialized = new(StringComparer.Ordinal);
        foreach (var field in source.Fields)
            if (!field.IsStatic && !field.IsPrivate &&
                primitiveFields.TryGetValue(field.Name.Lexeme, out var kind) && NativeLiteral(field.Initializer, kind))
                initialized.Add(field.Name.Lexeme);

        var constructor = source.Methods.FirstOrDefault(method => method.Name.Lexeme == "constructor");
        if (constructor is not null)
        {
            // Parameter initializers can leak this before the apparently harmless
            // body runs, invalidating the candidate's closed lifetime.
            if (constructor.Body is null || constructor.Parameters.Any(parameter =>
                    parameter.IsRest || parameter.IsOptional || parameter.DefaultValue is not null ||
                    parameter.IsParameterProperty || parameter.HasBindingExpressions)) return false;
            foreach (var statement in constructor.Body)
            {
                if (statement is not Stmt.Expression { Expr: Expr.Set { Object: Expr.This } set } ||
                    !primitiveFields.TryGetValue(set.Name.Lexeme, out var kind)) return false;
                Expr? supplied = set.Value;
                if (supplied is Expr.Variable parameter)
                {
                    int index = constructor.Parameters.FindIndex(candidate => candidate.Name.Lexeme == parameter.Name.Lexeme);
                    if (index < 0) return false;
                    supplied = index < construction.Arguments.Count ? construction.Arguments[index] : constructor.Parameters[index].DefaultValue;
                }
                if (!NativeLiteral(supplied, kind)) return false;
                initialized.Add(set.Name.Lexeme);
            }
        }
        return initialized.Count == primitiveFields.Count;
    }

    private static bool TryGetInstanceClassName(TypeInfo? type, out string? className)
    {
        className = type is TypeInfo.Instance instance
            ? instance.ResolvedClassType switch
            {
                TypeInfo.Class c => c.Name,
                TypeInfo.MutableClass c => c.Name,
                _ => null
            }
            : null;
        return className is not null;
    }

    private sealed class Visitor(TypeMap typeMap) : AstVisitorBase
    {
        private readonly TypeMap _typeMap = typeMap;
        private int _scope;
        private int _nextScope;
        private readonly Dictionary<int, int> _scopeParents = [];

        public Dictionary<(int Scope, string Name), (string ClassName, BindingSymbol Binding, Token Declaration, Expr.New Construction)> Candidates { get; } = [];
        public Dictionary<(int Scope, string Name), int> DeclarationCounts { get; } = [];
        public Dictionary<(int Scope, string Name), List<Expr.Get>> Calls { get; } = [];
        public HashSet<(int Scope, string Name)> DisqualifiedCandidates { get; } = [];
        public HashSet<Expr.Get> LoopCalls { get; } = new(ReferenceEqualityComparer.Instance);
        public HashSet<Expr.Get> CallsWithArguments { get; } = new(ReferenceEqualityComparer.Instance);
        private bool _inLoop;

        public override void Visit(Stmt statement)
        {
            bool previous = _inLoop;
            _inLoop |= statement is Stmt.For or Stmt.While or Stmt.DoWhile or Stmt.ForIn or Stmt.ForOf;
            base.Visit(statement);
            _inLoop = previous;
        }

        public HashSet<Expr.Get> ImmediateCalls { get; } = new(ReferenceEqualityComparer.Instance);

        protected override void VisitFunction(Stmt.Function statement) =>
            InScope(() => base.VisitFunction(statement));

        protected override void VisitArrowFunction(Expr.ArrowFunction expression) =>
            InScope(() => base.VisitArrowFunction(expression));

        private void InScope(Action visit)
        {
            int saved = _scope;
            bool previousLoop = _inLoop;
            _inLoop = false;
            _scope = ++_nextScope;
            _scopeParents[_scope] = saved;
            visit();
            _scope = saved;
            _inLoop = previousLoop;
        }

        protected override void VisitVar(Stmt.Var statement)
        {
            RecordDeclaration(statement.Name);
            if (statement.Initializer is not null)
                Visit(statement.Initializer);
        }

        protected override void VisitConst(Stmt.Const statement)
        {
            var key = RecordDeclaration(statement.Name);
            if (TryGetDirectNewClass(statement.Initializer, out string? className)
                && TryGetInstanceClassName(_typeMap.Get(statement.Initializer), out string? resolved)
                && resolved == className
                && _typeMap.GetValueBinding(statement.Name) is { } binding)
            {
                Candidates[key] = (className!, binding, statement.Name, (Expr.New)Unwrap(statement.Initializer));
            }
            Visit(statement.Initializer);
        }

        protected override void VisitTryCatch(Stmt.TryCatch statement)
        {
            // A catch binding has block scope. Treating it as a same-function
            // redeclaration is deliberately more conservative: an outer exact
            // candidate with the same name is then never selected inside the catch.
            if (statement.CatchParam is not null)
                RecordDeclaration(statement.CatchParam);
            base.VisitTryCatch(statement);
        }

        private (int Scope, string Name) RecordDeclaration(Token name)
        {
            var key = (_scope, name.Lexeme);
            DeclarationCounts[key] = DeclarationCounts.GetValueOrDefault(key) + 1;
            return key;
        }

        protected override void VisitCall(Expr.Call expression)
        {
            if (!expression.Optional && expression.Callee is Expr.Get { Optional: false } method)
            {
                if (method.Object is Expr.Variable receiver)
                {
                    var key = (_scope, receiver.Name.Lexeme);
                    RecordAncestorUse(receiver.Name.Lexeme);
                    if (!Calls.TryGetValue(key, out var calls))
                        Calls[key] = calls = [];
                    calls.Add(method);
                    if (_inLoop) LoopCalls.Add(method);
                    if (expression.Arguments.Count != 0) CallsWithArguments.Add(method);
                    foreach (var argument in expression.Arguments)
                        Visit(argument);
                    return;
                }

                if (TryGetDirectNewClass(method.Object, out string? newClass)
                    && TryGetInstanceClassName(_typeMap.Get(method.Object), out string? receiverClass)
                    && receiverClass == newClass)
                    ImmediateCalls.Add(method);
            }

            base.VisitCall(expression);
        }

        protected override void VisitVariable(Expr.Variable expression)
        {
            DisqualifiedCandidates.Add((_scope, expression.Name.Lexeme));
            RecordAncestorUse(expression.Name.Lexeme);
        }

        private void RecordAncestorUse(string name)
        {
            int scope = _scope;
            while (_scopeParents.TryGetValue(scope, out int parent))
            {
                DisqualifiedCandidates.Add((parent, name));
                scope = parent;
            }
        }

        private static bool TryGetDirectNewClass(Expr expression, out string? className)
        {
            expression = Unwrap(expression);
            className = expression is Expr.New { Callee: Expr.Variable variable }
                ? variable.Name.Lexeme
                : null;
            return className is not null;
        }

        private static Expr Unwrap(Expr expression)
        {
            while (true)
            {
                expression = expression switch
                {
                    Expr.Grouping grouping => grouping.Expression,
                    Expr.TypeAssertion assertion => assertion.Expression,
                    Expr.Satisfies satisfies => satisfies.Expression,
                    Expr.NonNullAssertion nonNull => nonNull.Expression,
                    _ => expression
                };
                if (expression is not (Expr.Grouping or Expr.TypeAssertion
                    or Expr.Satisfies or Expr.NonNullAssertion))
                    return expression;
            }
        }
    }
}
