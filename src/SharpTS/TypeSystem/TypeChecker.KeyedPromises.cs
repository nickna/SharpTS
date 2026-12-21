using System.Collections.Frozen;

namespace SharpTS.TypeSystem;

public partial class TypeChecker
{
    private TypeInfo? _promiseAllKeyed;
    private TypeInfo? _promiseAllSettledKeyed;
    private TypeInfo? _promiseResolve;

    private void CaptureKeyedPromiseDeclarations(TypeEnvironment environment)
    {
        // Track the selected declarations by identity. Aliases retain their
        // signature, while unrelated objects with these method names do not.
        var constructor = environment.GetTypeBinding("PromiseConstructor") as TypeInfo.Interface;
        _promiseAllKeyed = constructor?.Members.GetValueOrDefault("allKeyed");
        _promiseAllSettledKeyed = constructor?.Members.GetValueOrDefault("allSettledKeyed");
        _promiseResolve = constructor?.Members.GetValueOrDefault("resolve");
    }

    private TypeInfo.Function CompleteKeyedPromiseSignature(TypeInfo.Function signature, bool settled)
    {
        // The generic call checker has already inferred T and checked the
        // object constraint. Evaluate Awaited<T[P]> after choosing each key.
        TypeInfo input = signature.ParamTypes[0];
        if (IsAbstractTypeReference(input))
            return signature;
        return signature with { ReturnType = new TypeInfo.Promise(MapInput(input)) };

        TypeInfo MapInput(TypeInfo type)
        {
            if (type is TypeInfo.Union union)
                return CollapseOrCreateUnion(union.FlattenedTypes.Select(MapInput).ToList());
            if (type is TypeInfo.Array array)
                return new TypeInfo.Array(MapValue(array.ElementType));
            if (type is TypeInfo.Tuple tuple)
                return tuple with
                {
                    IsReadonly = false,
                    Elements = tuple.Elements.Select(e => e with { Type = MapValue(e.Type) }).ToList(),
                    RestElementType = MapIndex(tuple.RestElementType)
                };
            if (type is TypeInfo.InstantiatedGeneric generic)
                type = ExpandInstantiatedGenericForKeyOf(generic);
            if (type is TypeInfo.MappedType mapped)
                type = ExpandMappedType(mapped);
            if (type is TypeInfo.Any or TypeInfo.Never or TypeInfo.TypeParameter)
                return type;

            var fields = ExtractPropertiesWithTypes(type);
            var optional = ExtractOptionalProperties(type);
            foreach (var (name, field) in fields)
            {
                var value = settled && optional.Contains(name) ? CreateUnion(field, TypeInfo.Undefined.Shared) : field;
                fields[name] = MapValue(value);
            }
            var symbols = type switch
            {
                TypeInfo.Interface itf => itf.SymbolIndexType,
                TypeInfo.Record record => record.SymbolIndexType,
                _ => null
            };
            var symbolFields = type switch
            {
                TypeInfo.Record record => record.SymbolFields?.ToFrozenDictionary(p => p.Key, p => MapValue(p.Value)),
                TypeInfo.Interface itf when itf.SymbolMemberNames?.Count > 0 =>
                    InterfaceSymbolMembers(itf).Where(p => fields.ContainsKey(p.Value)).ToFrozenDictionary(
                        p => p.Key, p => WithOptionalPropertyUndefined(fields[p.Value], optional.Contains(p.Value))),
                _ => null
            };
            return new TypeInfo.Record(fields.ToFrozenDictionary(),
                MapIndex(StringIndexOf(type)), MapIndex(NumberIndexOf(type)), MapIndex(symbols),
                OptionalFields: optional.ToFrozenSet()) { SymbolFields = symbolFields };
        }

        TypeInfo? MapIndex(TypeInfo? value) => value is null ? null : MapValue(value);

        TypeInfo MapValue(TypeInfo value)
        {
            TypeInfo awaited = AwaitKeyedValue(value);
            if (!settled) return awaited;
            var result = ResolveGenericType("PromiseSettledResult", [awaited]);
            // Make the substituted "fulfilled" discriminant visible to guards.
            return result is TypeInfo.Union union
                ? CollapseOrCreateUnion(union.FlattenedTypes.Select(t => t is TypeInfo.InstantiatedGeneric generic
                    ? ExpandInstantiatedGenericForKeyOf(generic) : t).ToList())
                : result;
        }
    }

    private TypeInfo AwaitKeyedValue(TypeInfo value, int depth = 0)
    {
        // Structural thenables can name their own type in the resolver.
        if (depth >= 64) return TypeInfo.Never.Shared;
        if (value is TypeInfo.Union union)
            return CollapseOrCreateUnion(union.FlattenedTypes.Select(t => AwaitKeyedValue(t, depth + 1)).ToList());
        if (value is TypeInfo.Promise promise)
            return AwaitKeyedValue(promise.ValueType, depth + 1);
        if (value is TypeInfo.InstantiatedGeneric
            { GenericDefinition: TypeInfo.GenericInterface { Name: "PromiseLike" }, TypeArguments: [var inner] })
            return AwaitKeyedValue(inner, depth + 1);

        // Awaited<T> inspects the first parameter of then's first callback.
        if (value is TypeInfo.Record or TypeInfo.Interface or TypeInfo.Instance or TypeInfo.InstantiatedGeneric &&
            ExtractInferMatchProperties(value).GetValueOrDefault("then") is TypeInfo.Function then)
        {
            if (then.ParamTypes.FirstOrDefault() is not TypeInfo.Function resolver)
                return TypeInfo.Never.Shared;
            return AwaitKeyedValue(resolver.ParamTypes.FirstOrDefault() ?? TypeInfo.Unknown.Shared, depth + 1);
        }
        return value;
    }
}
