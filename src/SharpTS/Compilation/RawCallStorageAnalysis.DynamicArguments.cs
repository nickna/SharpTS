using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed partial class RawCallStorageAnalysis
{
    internal bool HasDynamicNumericArgumentProducer { get; private set; }

    private readonly List<Expr> _recordWrites = [];
    private readonly List<Expr.Get> _recordReads = [];
    private readonly List<(Expr.Get Read, List<Expr> Values)> _recordReadSources = [];

    // A checked numeric field (direct or destructured) can receive a string or object
    // through an any alias. Follow const aliases to the same source binding,
    // then use the existing raw-value flow for the affected property only.
    private void CollectRecordReadSources()
    {
        if (_recordReads.Count == 0 || (_recordWrites.Count == 0 && Calls.Count == 0)) return;
        var sources = new Dictionary<Token, BindingSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var slot in _slots)
            if (slot.Declaration is Stmt.Var { DestructuringSource: DestructuringSourceKind.Object } &&
                slot.Initializer != null && ResolveRecord(slot.Initializer) is { } source)
                sources[slot.Name] = source;

        var writes = new Dictionary<(BindingSymbol, string?), List<Expr>>();
        // A dynamic key can reach any property on the same record.
        string? KnownKey(Expr expression)
        {
            var key = ExpressionUnwrapper.Unwrap(expression);
            if (key is Expr.Variable name && _map.GetConstInitializer(name.Name) is { } initializer)
                key = ExpressionUnwrapper.Unwrap(initializer);
            return (key as Expr.Literal)?.Value as string;
        }

        void AddWrite(BindingSymbol record, string? key, Expr value)
        {
            if (!writes.TryGetValue((record, key), out var values))
                writes[(record, key)] = values = [];
            values.Add(value);
        }
        foreach (var write in _recordWrites)
        {
            // A logical assignment can store its RHS verbatim. For += it is
            // the result of addition that may have become a string.
            var (receiver, key, value) = write switch
            {
                Expr.Set set => (set.Object, set.Name.Lexeme, set.Value),
                Expr.SetIndex set => (set.Object, KnownKey(set.Index), set.Value),
                Expr.LogicalSet set => (set.Object, set.Name.Lexeme, set.Value),
                Expr.LogicalSetIndex set => (set.Object, KnownKey(set.Index), set.Value),
                Expr.CompoundSet set => (set.Object, set.Name.Lexeme, write),
                Expr.CompoundSetIndex set => (set.Object, KnownKey(set.Index), write),
                _ => throw new InvalidOperationException("Unexpected record write.")
            };
            if (ResolveRecord(receiver) is { } target)
                AddWrite(target, key, value);
        }

        // A descriptor may install an arbitrary value or an observable getter.
        // Even the ordinary slow path must keep its result boxed until JS '+'.
        var definitions = new HashSet<(BindingSymbol, string?)>();
        foreach (var call in Calls)
        {
            if (call.Callee is not Expr.Get { Object: Expr.Variable { Name.Lexeme: "Object" or "Reflect" },
                    Name.Lexeme: "defineProperty" or "defineProperties" } method ||
                call.Arguments.Count < 2 || ResolveRecord(call.Arguments[0]) is not { } target)
                continue;
            definitions.Add((target, method.Name.Lexeme == "defineProperty" ? KnownKey(call.Arguments[1]) : null));
        }

        if (writes.Count == 0 && definitions.Count == 0) return;
        foreach (var get in _recordReads)
        {
            if (get.Object is not Expr.Variable receiver) continue;
            var source = sources.GetValueOrDefault(receiver.Name) ?? ResolveRecord(receiver);
            if (source is null) continue;
            if (definitions.Contains((source, get.Name.Lexeme)) || definitions.Contains((source, null)))
            {
                MarkDynamicNumericArgument(get);
                continue;
            }
            if (writes.TryGetValue((source, get.Name.Lexeme), out var direct))
                _recordReadSources.Add((get, direct));
            if (writes.TryGetValue((source, null), out var unknown))
                _recordReadSources.Add((get, unknown));
        }

        BindingSymbol? ResolveRecord(Expr expression)
        {
            var seen = new HashSet<BindingSymbol>(ReferenceEqualityComparer.Instance);
            while (ExpressionUnwrapper.Unwrap(expression) is Expr.Variable variable &&
                _map.GetValueBinding(variable.Name) is { } binding && seen.Add(binding) &&
                _map.GetConstInitializer(variable.Name) is { } initializer)
            {
                expression = initializer;
                if (ExpressionUnwrapper.Unwrap(initializer) is Expr.ObjectLiteral) return binding;
            }
            return null;
        }
    }

    private bool SeedDynamicNumericArguments()
    {
        bool changed = false;
        // A parameter or call with a number annotation can become raw only
        // after its callers have been analyzed. Recheck the matching stores
        // each pass without rebuilding the alias graph.
        foreach (var (read, values) in _recordReadSources)
            if (!_map.IsRawNumericResult(read) && values.Exists(value => !IsProvenNumericArgument(value)))
                changed |= MarkDynamicNumericArgument(read);
        foreach (var flow in _flows)
            if (IsNumericDestination(_map.GetDeclaredValueType(flow.Target))
                && !HasUnclassifiedNumericOperation(flow.Value)
                && !IsProvenNumericArgument(flow.Value))
            {
                changed |= MarkRawFlow(flow.Target, flow.Declaration, true, false, true);
                changed |= MarkDynamicNumericArgument(flow.Value);
            }
        foreach (var site in _argumentSites)
        {
            if (site.Callee is null) continue;
            var producers = Producers(site.Callee);
            // An indirect rest callback can receive raw elements without a
            // direct call to the declaration. Seed the existing argument flow
            // so escaping public methods retain their guest values.
            if (producers.Values.Count == 0 && site.Callee is Expr.Variable &&
                _map.Get(site.Callee) is TypeInfo.Function
                    { HasRestParam: true, ParamTypes: [TypeInfo.Array { ElementType: var elementType }] } &&
                IsNumericDestination(elementType))
            {
                foreach (var argument in site.Arguments)
                    if (!IsProvenNumericArgument(argument))
                        changed |= MarkDynamicNumericArgument(argument);
            }
            foreach (var producer in producers.Values)
            {
                if (site.Arguments.Any(argument => argument is Expr.Spread))
                {
                    if (!producer.Parameters.Any(parameter => IsNumericDestination(_map.GetDeclaredValueType(parameter.Name))))
                        continue;
                    // A shared tuple/array can contain values written through
                    // any. Unknown spread positions use the existing conservative
                    // source-parameter fallback, rather than assuming checked slots.
                    foreach (var argument in site.Arguments)
                        if (!(argument is Expr.Spread spread
                            ? IsFreshNumericSpread(spread.Expression)
                            : IsProvenNumericArgument(argument)))
                            changed |= MarkDynamicNumericArgument(argument);
                    continue;
                }
                for (int index = 0; index < Math.Min(producer.Parameters.Count, site.Arguments.Count); index++)
                {
                    var parameter = producer.Parameters[index];
                    var argument = site.Arguments[index];
                    if (parameter.IsRest && _map.GetDeclaredValueType(parameter.Name) is TypeInfo.Array array
                        && IsNumericDestination(array.ElementType))
                    {
                        // An assertion on any rest element can hide a non-number.
                        // Widen the public array and disqualify just that call from
                        // the private double companion, including positions past
                        // the last declared parameter.
                        foreach (var element in site.Arguments.Skip(index))
                            if (!IsProvenNumericArgument(element))
                                changed |= MarkDynamicNumericArgument(element);
                    }
                    if (IsNumericDestination(_map.GetDeclaredValueType(parameter.Name))
                        && !IsProvenNumericArgument(argument))
                        changed |= MarkDynamicNumericArgument(argument);
                }
            }
        }
        return changed;
    }

    private static bool IsNumericDestination(TypeInfo? type)
        => type is TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral;

    private bool HasUnclassifiedNumericOperation(Expr expression)
    {
        var actual = ExpressionUnwrapper.Unwrap(expression);
        // Existing operation/iterator analyses own an operator's result kind.
        // Missing checked detail alone must not erase their numeric proof;
        // actual raw-operation evidence still takes precedence.
        return actual is Expr.Binary or Expr.Unary
            && _map.Get(actual) is TypeInfo.Any or TypeInfo.Unknown or TypeInfo.Inferred
            && !_map.IsRawNumericResult(actual) && !_map.IsUndefinedReachableReturn(actual);
    }

    private bool IsProvenNumericArgument(Expr expression)
    {
        var actual = ExpressionUnwrapper.Unwrap(expression);
        return IsNumericDestination(_map.Get(actual))
            && !_map.IsRawNumericResult(actual) && !_map.IsUndefinedReachableReturn(actual)
            && (actual is not Expr.Variable variable
                || !IsRawBinding(variable.Name, Evidence.Any) && !_map.IsRawNumericStorage(variable.Name));
    }

    private bool IsFreshNumericSpread(Expr expression)
        => ExpressionUnwrapper.Unwrap(expression) is Expr.ArrayLiteral array
            && array.Elements.All(element => element is not Expr.Spread && IsProvenNumericArgument(element));

    private bool MarkDynamicNumericArgument(Expr argument)
    {
        // Negative representation evidence only; this never grants native CALL proof.
        bool changed = !HasDynamicNumericArgumentProducer;
        _hasNumericProducer = true;
        HasDynamicNumericArgumentProducer = true;
        foreach (var expression in EquivalentExpressions(argument))
            changed |= _map.MarkRawNumericResult(expression);
        return changed;
    }
}
