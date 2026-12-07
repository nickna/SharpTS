using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed partial class RawCallStorageAnalysis
{
    private sealed record SourceCallable(object Owner, IReadOnlyList<Stmt.Parameter> Parameters);
    private sealed record ArgumentSite(Expr? Callee, IReadOnlyList<Expr> Arguments);
    private sealed class PossibleProducers
    {
        internal HashSet<SourceCallable> Values { get; } = new(ReferenceEqualityComparer.Instance);
        internal bool Unknown { get; set; }
        internal bool Union(PossibleProducers other)
        {
            bool changed = false;
            foreach (var value in other.Values) changed |= Values.Add(value);
            if (other.Unknown && !Unknown) { Unknown = true; changed = true; }
            return changed;
        }
    }

    private readonly Dictionary<object, SourceCallable> _sourceCallables = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Stmt.Parameter> _sourceParameters = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Stmt.Parameter, TypeInfo> _sourceParameterTypes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<BindingSymbol, PossibleProducers> _possibleProducers = new(ReferenceEqualityComparer.Instance);
    private readonly List<ArgumentSite> _argumentSites = [];
    private readonly List<(Expr Result, Expr Operand)> _numericOperations = [];
    private readonly List<Expr.Variable> _references = [];
    private bool _hasIndirectBindings;
    private readonly Dictionary<BindingSymbol, SourceCallable> _directFunctions = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Stmt.Parameter> _directParameters = new(ReferenceEqualityComparer.Instance);

    // Named imports share the declaration's checker binding. A stable binding used
    // exclusively as a direct callee cannot be reached by an unrelated indirect
    // call, setter or callback. Keep the general rule for escaped and unseen bodies.
    private void IdentifyDirectCalls()
    {
        if (_hasIndirectBindings || _references.Any(v => v.Name.Lexeme is
            "eval" or "globalThis" or "Function" or "require" or "arguments")) return;

        var stable = new HashSet<Stmt.Function>(ReferenceEqualityComparer.Instance);
        foreach (var module in Modules) StableFunctionBindingAnalyzer.Analyze(module, stable);
        var callees = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
        foreach (var call in Calls)
        {
            if (call.Optional || call.Callee is not Expr.Variable variable ||
                _map.GetValueBinding(variable.Name) is not { } binding ||
                call.Arguments.Any(a => a is Expr.Spread)) continue;
            if (_possibleProducers.TryGetValue(binding, out var producers) && producers.Values.Count == 1 &&
                producers.Values.Single() is { Owner: Stmt.Function function } target && stable.Contains(function) &&
                function.Decorators is not { Count: > 0 })
                _directFunctions[binding] = target;
            else if (_map.GetConstInitializer(variable.Name) is Expr.ArrowFunction { Name: null } arrow &&
                _sourceCallables.TryGetValue(arrow, out var closure))
                _directFunctions[binding] = closure;
            else continue;
            callees.Add(variable);
        }
        foreach (var reference in _references)
            if (!callees.Contains(reference) && _map.GetValueBinding(reference.Name) is { } binding)
                _directFunctions.Remove(binding);
        foreach (var function in _directFunctions.Values)
            _directParameters.UnionWith(function.Parameters);
    }

    private SourceCallable? DirectCallable(Expr? callee) =>
        callee is Expr.Variable variable && _map.GetValueBinding(variable.Name) is { } binding
            ? _directFunctions.GetValueOrDefault(binding) : null;

    internal object? DirectTarget(Expr.Call call) => DirectCallable(call.Callee)?.Owner;

    // Reading the Date constructor itself sets the static-mutation flag. For
    // instance methods, check the lifetime of this particular fresh receiver.
    internal bool IsLocalDateReceiver(Expr.Variable date)
    {
        if (_map.GetValueBinding(date.Name) is not { } binding) return false;
        var receivers = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
        foreach (var call in Calls)
            if (call.Callee is Expr.Get { Name.Lexeme: "getTime" or "setTime" } method)
                receivers.Add(method.Object);
        return _references.All(reference => !ReferenceEquals(_map.GetValueBinding(reference.Name), binding)
            || receivers.Contains(reference));
    }

    private bool _hasNumericProducer;
    internal bool HasNumericProducer => _hasNumericProducer;

    private void RegisterCallable(object owner, IReadOnlyList<Stmt.Parameter> parameters, Token? name)
    {
        var callable = new SourceCallable(owner, Array.AsReadOnly(parameters.ToArray()));
        _sourceCallables[owner] = callable;
        var implementation = owner is Stmt.Function function
            ? _map.GetClassMethodImplementation(function) : null;
        for (int index = 0; index < parameters.Count; index++)
        {
            var parameter = parameters[index];
            _sourceParameters.Add(parameter);
            // Class parameters do not necessarily have a lexical value-binding snapshot.
            // Their existing checked implementation owns the semantic destination shape.
            if (implementation is not null && index < implementation.ParamTypes.Count)
                _sourceParameterTypes[parameter] = implementation.ParamTypes[index];
        }
        if (name is not null && _map.GetValueBinding(name) is { } binding)
            ProducerBinding(binding).Values.Add(callable);
    }

    private PossibleProducers ProducerBinding(BindingSymbol binding)
    {
        if (!_possibleProducers.TryGetValue(binding, out var producers))
            _possibleProducers[binding] = producers = new() { Unknown = !_map.IsConstBinding(binding) };
        return producers;
    }

    private bool PropagateCallableValues()
    {
        // These are possible source values, never a stable/native callee proof.
        // Predeclare actual destinations so forward const aliases converge by identity.
        foreach (var flow in _flows)
            if (_map.GetValueBinding(flow.Target) is { } binding) _ = ProducerBinding(binding);
        bool changed = false;
        foreach (var flow in _flows)
            if (_map.GetValueBinding(flow.Target) is { } binding)
                changed |= ProducerBinding(binding).Union(Producers(flow.Value));
        return changed;
    }

    private PossibleProducers Producers(Expr expression)
    {
        if (_sourceCallables.TryGetValue(expression, out var callable))
        {
            var result = new PossibleProducers(); result.Values.Add(callable); return result;
        }
        switch (expression)
        {
            case Expr.Variable variable when _map.GetValueBinding(variable.Name) is { } binding:
                return _possibleProducers.GetValueOrDefault(binding) ?? new() { Unknown = true };
            case Expr.Grouping grouping: return Producers(grouping.Expression);
            case Expr.TypeAssertion assertion: return Producers(assertion.Expression);
            case Expr.NonNullAssertion assertion: return Producers(assertion.Expression);
            case Expr.Satisfies satisfies: return Producers(satisfies.Expression);
            case Expr.Comma comma: return Producers(comma.Right);
            case Expr.Ternary conditional:
                var branches = new PossibleProducers();
                branches.Union(Producers(conditional.ThenBranch)); branches.Union(Producers(conditional.ElseBranch));
                return branches;
            default: return new() { Unknown = true };
        }
    }

    private bool SeedNumericOperations()
    {
        bool changed = false;
        foreach (var (result, operand) in _numericOperations)
        {
            bool possibleBigInt = result is Expr.Unary
                ? UnaryMayProduceBigInt(_map.Get(operand))
                    || UnaryMayProduceBigInt(_map.Get(ExpressionUnwrapper.Unwrap(operand)))
                : MayContainBigInt(_map.Get(operand));
            if (possibleBigInt || operand switch
                {
                    Expr.Variable variable => IsRawBinding(variable.Name, Evidence.Any)
                        || _map.IsAssertedAssignmentStorage(variable.Name),
                    Expr.Get member => PrimitiveFieldValueAnalysis.IsPrimitiveField(member, _map)
                        || PrimitiveFieldValueAnalysis.IsErasedGenericField(member, _map),
                    Expr.GetIndex member => PrimitiveFieldValueAnalysis.IsErasedGenericField(member, _map)
                        || member.Object is Expr.Variable array && IsRawBinding(array.Name, Evidence.Numeric),
                    _ => false
                })
                foreach (var expression in EquivalentExpressions(result))
                    changed |= _map.MarkRawNumericResult(expression);
        }
        if (!_hasNumericProducer && _numericOperations.Any(operation => _map.IsRawNumericResult(operation.Result)))
        {
            _hasNumericProducer = true;
            changed = true;
        }
        return changed;
    }

    private static bool MayContainBigInt(TypeInfo? type) => type switch
    {
        TypeInfo.Any or TypeInfo.Unknown or TypeInfo.Inferred or TypeInfo.BigInt or TypeInfo.BigIntLiteral => true,
        TypeInfo.Union union => union.FlattenedTypes.Any(MayContainBigInt),
        TypeInfo.TypeParameter { Constraint: { } constraint } => MayContainBigInt(constraint),
        _ => false
    };

    // Object operands can produce BigInt through ToPrimitive, including behind
    // a numeric assertion. Only primitive kinds exclude that runtime result.
    private static bool UnaryMayProduceBigInt(TypeInfo? type) => type switch
    {
        TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER or TokenType.TYPE_STRING or TokenType.TYPE_BOOLEAN }
            or TypeInfo.NumberLiteral or TypeInfo.String or TypeInfo.StringLiteral or TypeInfo.TemplateLiteralType
            or TypeInfo.BooleanLiteral or TypeInfo.Null or TypeInfo.Undefined or TypeInfo.Symbol
            or TypeInfo.UniqueSymbol or TypeInfo.Never => false,
        TypeInfo.Union union => union.FlattenedTypes.Any(UnaryMayProduceBigInt),
        TypeInfo.TypeParameter { Constraint: { } constraint } => UnaryMayProduceBigInt(constraint),
        _ => true
    };

    private bool PropagateArguments(Func<Expr, Evidence, bool> passesRawValue)
    {
        if (!HasNumericProducer) return false;
        bool changed = false;
        foreach (var site in _argumentSites)
        {
            if (!site.Arguments.Any(argument => passesRawValue(argument, Evidence.Numeric))) continue;
            IEnumerable<SourceCallable> targets;
            if (DirectCallable(site.Callee) is { } direct)
                targets = [direct];
            else if (site.Callee is Expr.Variable variable && _map.IsConstBinding(variable.Name) &&
                Producers(variable) is { Unknown: false, Values.Count: > 0 } producers &&
                !site.Arguments.Any(argument => argument is Expr.Spread))
                targets = producers.Values;
            else
            {
                // Indirect calls can still reach every escaping source parameter.
                bool callRaw = site.Arguments.Any(argument => passesRawValue(argument, Evidence.Call));
                foreach (var parameter in _sourceParameters)
                    if (!_directParameters.Contains(parameter))
                        changed |= MarkRawFlow(parameter.Name, parameter, true, callRaw, true);
                continue;
            }
            foreach (var producer in targets)
                for (int index = 0; index < producer.Parameters.Count; index++)
                {
                    var parameter = producer.Parameters[index];
                    var values = parameter.IsRest ? site.Arguments.Skip(index)
                        : site.Arguments.Skip(index).Take(1);
                    var arguments = values.ToArray();
                    if (!arguments.Any(argument => passesRawValue(argument, Evidence.Numeric))) continue;
                    changed |= MarkRawFlow(parameter.Name, parameter, true,
                        arguments.Any(argument => passesRawValue(argument, Evidence.Call)), true);
                }
        }
        return changed;
    }
}
