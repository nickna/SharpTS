using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed partial class RawCallStorageAnalysis
{
    internal bool HasDynamicNumericArgumentProducer { get; private set; }

    private readonly List<Expr> _recordWrites = [];

    // A checked numeric destructuring binding can receive a string or object
    // through an any alias. Follow const aliases to the same source binding,
    // then use the existing raw-value flow for the affected property only.
    private void SeedDynamicRecordBindings()
    {
        if (_recordWrites.Count == 0) return;
        var sources = new Dictionary<Token, BindingSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var slot in _slots)
            if (slot.Declaration is Stmt.Var { DestructuringSource: DestructuringSourceKind.Object } &&
                slot.Initializer != null && ResolveRecord(slot.Initializer) is { } source)
                sources[slot.Name] = source;
        if (sources.Count == 0) return;

        var writes = new HashSet<(BindingSymbol, string?)>();
        foreach (var write in _recordWrites)
        {
            if (write is Expr.Set set && !IsProvenNumericArgument(set.Value) &&
                ResolveRecord(set.Object) is { } target)
                writes.Add((target, set.Name.Lexeme));
            if (write is Expr.SetIndex index && !IsProvenNumericArgument(index.Value) &&
                ResolveRecord(index.Object) is { } indexed)
            {
                var key = ExpressionUnwrapper.Unwrap(index.Index);
                if (key is Expr.Variable name && _map.GetConstInitializer(name.Name) is { } initializer)
                    key = ExpressionUnwrapper.Unwrap(initializer);
                // An unknown key can reach any property on this record.
                writes.Add((indexed, (key as Expr.Literal)?.Value as string));
            }
        }

        foreach (var slot in _slots)
            if (slot.Initializer is Expr.Get { Object: Expr.Variable temp } get &&
                sources.TryGetValue(temp.Name, out var source) &&
                (writes.Contains((source, get.Name.Lexeme)) || writes.Contains((source, null))) &&
                IsNumericDestination(_map.Get(get)))
                MarkDynamicNumericArgument(get);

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
            foreach (var producer in Producers(site.Callee).Values)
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
