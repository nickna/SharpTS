using System.Collections.Frozen;
using SharpTS.Parsing;
using SharpTS.TypeSystem.Exceptions;

namespace SharpTS.TypeSystem;

public partial class TypeChecker
{
    // The array overloads in lib.esnext.iterator preserve positions, including in
    // a fresh array literal. The outer tuple is mutable even for readonly inputs.
    // The iterable overload (e.g. a Set or non-array padding) has no fixed keys.
    private TypeInfo CheckIteratorZip(Expr.Call call, bool keyed)
    {
        // A spread tuple contains call arguments, not input columns. Reuse the
        // overload checker's expansion and contextualize fresh literals once.
        var slots = call.Arguments.Any(argument => argument is Expr.Spread)
            ? GenericTupleCallArguments(call, call.Arguments.Select(argument => CheckExpr(argument)).ToList())
            : null;
        if (slots?.Any(slot => slot.Spread) == true)
            throw new TypeCheckException("A spread argument must either have a tuple type or be passed to a rest parameter.",
                call.Paren.Line, tsCode: "TS2556");
        int count = slots?.Count ?? call.Arguments.Count;
        if (count is < 1 or > 2)
            throw new TypeCheckException($"Expected 1-2 arguments, but got {count}.",
                call.Paren.Line, tsCode: "TS2554");
        if (call.TypeArgs is { Count: > 2 })
            throw new TypeCheckException($"Expected 2 type arguments, but got {call.TypeArgs.Count}.",
                call.Paren.Line, tsCode: "TS2558");

        var tupleContext = new TypeInfo.Tuple([], 0, TypeInfo.Unknown.Shared);
        var (source, input) = Argument(0, keyed ? null : tupleContext);
        if (input is TypeInfo.Tuple tuple && source is Expr.ArrayLiteral array &&
            array.Elements.Count == tuple.Elements.Count && !array.Elements.Any(e => e is Expr.Spread))
        {
            var widened = WidenFreshArrayTuple(array, tuple);
            // An empty array contributes no values at this position.
            for (int i = 0; i < array.Elements.Count; i++)
                if (array.Elements[i] is Expr.ArrayLiteral { Elements.Count: 0 })
                    widened.Elements[i] = widened.Elements[i] with { Type = new TypeInfo.Array(TypeInfo.Never.Shared) };
            input = widened;
        }
        bool iterableOverload = false;
        if (call.TypeArgs is { Count: > 0 } typeArgs)
        {
            var target = ResolveTypeArg(typeArgs, call.TypeArgNodes, 0);
            // T describes the object/tuple itself for the mapped overloads,
            // but each inner iterator in the iterable overload.
            if (keyed ? !IsZipObject(target) : ZipElement(target, allowIterator: true) is null)
                throw new TypeCheckException($"Type '{target}' does not satisfy the zip input constraint.",
                    call.Paren.Line, tsCode: "TS2344");
            if ((keyed || target is TypeInfo.Array or TypeInfo.Tuple) && IsCompatible(target, input))
                input = target;
            else if (!keyed && ZipElement(input) is { } item && IsCompatible(target, item))
            {
                iterableOverload = true;
                input = new TypeInfo.Array(target);
            }
            else
                throw Invalid($"Argument of type '{input}' is not compatible with the requested zip inputs.");
        }

        var declaredPadding = call.TypeArgs is { Count: 2 } arguments
            ? ResolveTypeArg(arguments, call.TypeArgNodes, 1) : null;
        bool longest = false, partial = false;
        List<TypeInfo> paddings = [];
        if (count == 2)
        {
            var context = new TypeInfo.Record(new Dictionary<string, TypeInfo>
            {
                ["mode"] = new TypeInfo.Union([new TypeInfo.StringLiteral("shortest"),
                    new TypeInfo.StringLiteral("strict"), new TypeInfo.StringLiteral("longest")]),
                ["padding"] = declaredPadding is not null && !iterableOverload
                    ? declaredPadding : keyed ? TypeInfo.Object.Shared : tupleContext,
            }.ToFrozenDictionary());
            var (options, actual) = Argument(1, context);
            var literal = options as Expr.ObjectLiteral;
            if (literal is not null && literal.Properties.Any(property =>
                    FreshCallPropertyName(property.Key) is { } name && name is not ("mode" or "padding")))
                throw Invalid("Unknown zip option.");
            // Reading only common union fields would lose padding supplied
            // exclusively by a longest-mode alternative.
            partial = actual is TypeInfo.Union || slots?[1].Optional == true;
            foreach (var alternative in Alternatives(actual))
            {
                if (alternative is TypeInfo.Undefined or TypeInfo.Any) continue;
                if (!IsZipObject(alternative))
                    throw Invalid("Options must be an object.");
                var fields = ExtractPropertiesWithTypes(alternative);
                bool allowsPadding = false;
                if (fields.TryGetValue("mode", out var mode))
                {
                    if (mode is not TypeInfo.Any && !IsCompatible(CreateUnion(context.Fields["mode"], TypeInfo.Undefined.Shared), mode))
                        throw Invalid("Expected mode 'shortest', 'strict' or 'longest'.");
                    allowsPadding = Alternatives(mode).Any(t => t is TypeInfo.StringLiteral { Value: "longest" });
                    longest |= allowsPadding;
                    partial |= mode is TypeInfo.Union;
                }
                if (!fields.TryGetValue("padding", out var pad)) continue;
                if (!allowsPadding && mode is not TypeInfo.Any && (literal is not null || !fields.ContainsKey("mode")))
                    throw Invalid("Padding requires longest mode.");
                if (!allowsPadding) continue;
                // An explicit undefined by itself leaves the inferred array
                // padding unconstrained. A union with undefined can omit it.
                if (!keyed && input is TypeInfo.Array or TypeInfo.Tuple &&
                    pad is TypeInfo.Undefined && call.TypeArgs is not { Count: > 0 })
                    paddings.Add(new TypeInfo.Array(TypeInfo.Unknown.Shared));
                partial |= ExtractOptionalProperties(alternative).Contains("padding");
                foreach (var supplied in Alternatives(pad))
                {
                    if (supplied is TypeInfo.Undefined) { partial = true; continue; }
                    var candidate = supplied;
                    if (declaredPadding is null && supplied is TypeInfo.Tuple values && literal?.Properties.LastOrDefault(p =>
                            FreshCallPropertyName(p.Key) == "padding")?.Value is Expr.ArrayLiteral items)
                        candidate = WidenFreshArrayTuple(items, values);
                    if (keyed ? !IsZipObject(candidate) : ZipElement(candidate) is null)
                        throw Invalid(keyed ? "Expected a padding object." : "Expected iterable object padding.");
                    paddings.Add(candidate);
                }
            }
        }

        TypeInfo? padding = paddings.Count == 0 ? null : CollapseOrCreateUnion(paddings);
        if (declaredPadding is not null)
        {
            // The iterable overload takes the padding element type. The mapped
            // overloads use the declared tuple or object, even when the supplied
            // value is narrower, and Partial<TPadding> when padding is omitted.
            if (padding is not null &&
                !IsCompatible(declaredPadding, iterableOverload ? ZipElement(padding)! : padding))
                throw Invalid("Incompatible padding type.");
            partial |= padding is null;
            padding = iterableOverload ? new TypeInfo.Array(declaredPadding) : declaredPadding;
        }
        bool includePadding = longest || declaredPadding is not null;
        if (keyed)
        {
            if (!IsZipObject(input))
                throw Invalid("Expected an object of iterator inputs.");
            var literal = call.TypeArgs is { Count: > 0 } ? null : source as Expr.ObjectLiteral;
            return new TypeInfo.Iterator(ZipKeyedResult(input, includePadding, padding, partial, literal));
        }

        if (input is TypeInfo.Tuple { Elements.Count: 0, RestElementType: null })
            return new TypeInfo.Iterator(TypeInfo.Never.Shared);
        if (input is TypeInfo.Tuple positions && (padding is null ||
            Alternatives(padding).All(p => p is TypeInfo.Tuple or TypeInfo.Array)))
        {
            var elements = positions.Elements.Select((slot, index) =>
            {
                var type = Yield(slot.Type);
                if (includePadding)
                {
                    TypeInfo? extra = null;
                    bool required = !partial && padding is not null;
                    if (padding is not null)
                    {
                        foreach (var alternative in Alternatives(padding))
                        {
                            var value = alternative switch
                            {
                                TypeInfo.Tuple p => index < p.Elements.Count ? p.Elements[index].Type : p.RestElementType,
                                TypeInfo.Array p => p.ElementType,
                                _ => null
                            };
                            required &= alternative is TypeInfo.Tuple t && index < t.RequiredCount;
                            if (value is not null) extra = extra is null ? value : CreateUnion(extra, value);
                        }
                    }
                    type = WithZipPadding(type, extra, required);
                }
                return slot with { Type = type };
            }).ToList();
            return new TypeInfo.Iterator(positions with
            {
                Elements = elements,
                RestElementType = positions.RestElementType is { } rest ? ArrayValue(rest) : null,
                IsReadonly = false
            });
        }
        var itemsType = ZipElement(input) ?? throw Invalid("Expected an iterable object.");
        return new TypeInfo.Iterator(new TypeInfo.Array(ArrayValue(itemsType)));

        (Expr? Syntax, TypeInfo Type) Argument(int index, TypeInfo? context)
        {
            var expression = slots is null ? call.Arguments[index] : slots[index].Expression;
            var type = slots is null ? CheckExprWithContext(expression!, context)
                : expression is null || context is null ? slots[index].Type
                : ContextualFreshCallArgument(expression, slots[index].Type, context, isConst: false, publish: true);
            return (expression is null ? null : UnwrapTransparentForWidening(expression), type);
        }
        static IReadOnlyList<TypeInfo> Alternatives(TypeInfo type) =>
            type is TypeInfo.Union union ? union.FlattenedTypes : [type];
        TypeInfo Yield(TypeInfo item) => ZipElement(item, allowIterator: true) ??
            throw Invalid($"Type '{item}' is not an iterator or iterable object.");
        TypeInfo ArrayValue(TypeInfo item) => includePadding
            ? WithZipPadding(Yield(item), padding is null ? null : ZipElement(padding), false)
            : Yield(item);
        TypeCheckException Invalid(string detail) => new($"No overload matches this call. {detail}",
            call.Paren.Line, tsCode: "TS2769");
    }

    private bool IsZipObject(TypeInfo value) =>
        value is not TypeInfo.Unknown && IsCompatible(TypeInfo.Object.Shared, value);

    private static TypeInfo WithZipPadding(TypeInfo element, TypeInfo? padding, bool required)
    {
        if (padding is TypeInfo.Unknown && element is not TypeInfo.Any) return TypeInfo.Unknown.Shared;
        if (padding is not null) element = CreateUnion(element, padding);
        return required ? element : CreateUnion(element, TypeInfo.Undefined.Shared);
    }

    // Both outer iterables and inner inputs must be objects. Only an inner
    // input may supply next() without a corresponding [Symbol.iterator]().
    private TypeInfo? ZipElement(TypeInfo input, bool allowIterator = false)
    {
        if (input is TypeInfo.TypeParameter parameter && ApparentTypeOf(parameter) is { } constraint)
            input = constraint;
        if (input is TypeInfo.Union union)
        {
            TypeInfo result = TypeInfo.Never.Shared;
            foreach (var part in union.FlattenedTypes)
            {
                if (ZipElement(part, allowIterator) is not { } value) return null;
                result = CreateUnion(result, value);
            }
            return result;
        }
        if (input is TypeInfo.Never) return input;
        if (input is TypeInfo.String or TypeInfo.StringLiteral) return null;
        if (input is TypeInfo.Tuple tuple)
            return tuple.ElementTypes.Aggregate(tuple.RestElementType ?? TypeInfo.Never.Shared, CreateUnion);
        if (input is TypeInfo.InstantiatedGeneric generic && FlattenInstantiatedInterface(generic) is { } flattened)
            input = flattened;
        if (TryGetIterableElementType(input, out var element)) return element;
        if (allowIterator && GetCallableReturnType(GetMemberType(input, "next")) is { } next &&
            (next is TypeInfo.Any or TypeInfo.Union || GetMemberType(next, "value") is not null))
            return ExtractIteratorResultValue(next);
        return null;
    }

    // zipKeyed skips undefined inputs and emits optional properties for keys
    // whose iterators may be absent. An arbitrary object may have inherited or
    // non-enumerable properties, so the final lib overload yields unknown values.
    private TypeInfo ZipKeyedResult(TypeInfo input, bool longest, TypeInfo? padding, bool partial,
        Expr.ObjectLiteral? literal = null)
    {
        if (input is TypeInfo.Union union)
            return CollapseOrCreateUnion(union.FlattenedTypes.Select(t => ZipKeyedResult(t, longest, padding, partial)).ToList());
        if (padding is TypeInfo.Union padsUnion)
            return CollapseOrCreateUnion(padsUnion.FlattenedTypes.Select(p =>
                ZipKeyedResult(input, longest, p, partial, literal)).ToList());
        var fields = ExtractPropertiesWithTypes(input);
        var optional = ExtractOptionalProperties(input);
        var pads = padding is null ? null : ExtractPropertiesWithTypes(padding);
        var optionalPads = padding is null ? null : ExtractOptionalProperties(padding);
        var symbols = Symbols(input);
        var padSymbols = Symbols(padding);
        // Like tuple positions, a fresh empty array contributes never. Keep
        // this local to the overload so other array inference is unaffected.
        if (literal is not null && !literal.Properties.Any(p => p.IsSpread))
        {
            foreach (var property in literal.Properties)
            {
                if (property.Value is not Expr.ArrayLiteral { Elements.Count: 0 }) continue;
                var empty = new TypeInfo.Array(TypeInfo.Never.Shared);
                if (FreshCallPropertyName(property.Key) is { } name)
                    fields[name] = empty;
                else if (property.Key is Expr.ComputedKey key && _typeMap.Get(key.Expression) is { } keyType &&
                    GetSymbolKeyBinding((key.Expression as Expr.Variable)?.Name, keyType) is { } symbol)
                    symbols[symbol] = empty;
            }
        }
        var stringIndex = StringIndexOf(input);
        var numberIndex = NumberIndexOf(input);
        var symbolIndex = SymbolIndex(input);
        if (fields.Count == 0 && symbols.Count == 0 && stringIndex is null && numberIndex is null && symbolIndex is null)
            return UnknownRecord();
        foreach (var (key, value) in fields)
        {
            if (value is TypeInfo.Undefined) { fields.Remove(key); continue; }
            if (value is TypeInfo.Union { ContainsUndefined: true }) optional.Add(key);
            TypeInfo? pad = pads?.GetValueOrDefault(key);
            bool required = pad is not null && optionalPads?.Contains(key) == false;
            if (pad is null && padding is not null) pad = UtilityPropertyIndexType(padding, key);
            if (MapValue(value, pad, required) is not { } result) return UnknownRecord();
            fields[key] = result;
        }
        foreach (var (key, value) in symbols)
        {
            if (value is TypeInfo.Undefined) { symbols.Remove(key); continue; }
            var pad = padSymbols.GetValueOrDefault(key);
            if (MapValue(value, pad, pad is not null) is not { } result) return UnknownRecord();
            symbols[key] = value is TypeInfo.Union { ContainsUndefined: true }
                ? CreateUnion(result, TypeInfo.Undefined.Shared) : result;
        }
        if (fields.Count == 0 && symbols.Count == 0 && stringIndex is null && numberIndex is null && symbolIndex is null)
            return TypeInfo.Never.Shared;
        return new TypeInfo.Record(fields.ToFrozenDictionary(),
            MapIndex(stringIndex, padding is null ? null : StringIndexOf(padding)),
            MapIndex(numberIndex, padding is null ? null : NumberIndexOf(padding)),
            MapIndex(symbolIndex, SymbolIndex(padding)), OptionalFields: optional.ToFrozenSet())
        {
            SymbolFields = symbols.Count == 0 ? null : symbols.ToFrozenDictionary()
        };

        TypeInfo? MapIndex(TypeInfo? index, TypeInfo? pad) =>
            index is null ? null : MapValue(index, pad, false) ?? TypeInfo.Unknown.Shared;
        TypeInfo? MapValue(TypeInfo value, TypeInfo? pad, bool required)
        {
            if (value is TypeInfo.Union { ContainsUndefined: true } values)
                value = CollapseOrCreateUnion(values.FlattenedTypes.Where(v => v is not TypeInfo.Undefined).ToList());
            var element = ZipElement(value, allowIterator: true);
            return longest && element is not null ? WithZipPadding(element, pad, required && !partial) : element;
        }

        static TypeInfo UnknownRecord() => new TypeInfo.Record(FrozenDictionary<string, TypeInfo>.Empty,
            TypeInfo.Unknown.Shared, TypeInfo.Unknown.Shared, TypeInfo.Unknown.Shared);
        static TypeInfo? SymbolIndex(TypeInfo? type) => type switch
        {
            TypeInfo.Record rec => rec.SymbolIndexType,
            TypeInfo.Interface iface => iface.SymbolIndexType,
            _ => null
        };
        Dictionary<BindingSymbol, TypeInfo> Symbols(TypeInfo? type) => type switch
        {
            TypeInfo.Record { SymbolFields: { } s } => s.ToDictionary(),
            TypeInfo.Interface iface when iface.SymbolMemberNames?.Count > 0 =>
                InterfaceSymbolMembers(iface).Where(p => iface.Members.ContainsKey(p.Value))
                    .ToDictionary(p => p.Key, p => iface.Members[p.Value]),
            _ => []
        };
    }
}
