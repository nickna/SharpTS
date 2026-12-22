using System.Collections.Frozen;
using SharpTS.TypeSystem.Exceptions;

namespace SharpTS.TypeSystem;

/// <summary>
/// KeyOf evaluation, mapped type expansion, and indexed access resolution.
/// </summary>
/// <remarks>
/// Contains methods: EvaluateKeyOf, ExtractKeys, ExpandInstantiatedGenericForKeyOf,
/// ExpandMappedType, ApplyKeyRemapping, EvaluateStringManipulationType,
/// ResolveIndexedAccessTypes, ResolveIndexedAccess, GetPropertyType,
/// GetPropertyTypeFromInstantiatedGeneric.
/// </remarks>
public partial class TypeChecker
{
    /// <summary>
    /// Evaluates keyof T to produce a union of string literal types representing the keys.
    /// </summary>
    private TypeInfo EvaluateKeyOf(TypeInfo sourceType)
    {
        if (sourceType is TypeInfo.MappedType { AsClause: null } mapped)
            return mapped.Constraint is TypeInfo.KeyOf keyOf
                ? EvaluateKeyOf(keyOf.SourceType) : mapped.Constraint;
        var keys = ExtractKeys(sourceType);

        if (keys.Count == 0)
            return TypeInfo.Never.Shared;

        if (keys.Count == 1)
            return keys[0];

        return new TypeInfo.Union(keys);
    }

    /// <summary>
    /// Extracts property keys from a type as a list of TypeInfo (StringLiteral, NumberLiteral, or primitives for index sigs).
    /// </summary>
    private List<TypeInfo> ExtractKeys(TypeInfo type)
    {
        List<TypeInfo> keys = [];

        switch (type)
        {
            case TypeInfo.Interface itf:
                // Add explicit member keys as string literals
                foreach (var key in itf.Members.Keys)
                    keys.Add(new TypeInfo.StringLiteral(key));
                // Add index signature key types
                if (itf.StringIndexType != null)
                    keys.Add(TypeInfo.String.Shared);
                if (itf.NumberIndexType != null)
                    keys.Add(new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER));
                if (itf.SymbolIndexType != null)
                    keys.Add(TypeInfo.Symbol.Shared);
                break;

            case TypeInfo.Record rec:
                foreach (var key in rec.Fields.Keys)
                    keys.Add(new TypeInfo.StringLiteral(key));
                if (rec.StringIndexType != null)
                    keys.Add(TypeInfo.String.Shared);
                if (rec.NumberIndexType != null)
                    keys.Add(new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER));
                if (rec.SymbolIndexType != null)
                    keys.Add(TypeInfo.Symbol.Shared);
                break;

            case TypeInfo.Class cls:
                if (cls.Core.ComputedConstructorMethodType is not null &&
                    cls.Core.ComputedConstructorMethodAccess == Parsing.AccessModifier.Public)
                    keys.Add(new TypeInfo.StringLiteral("constructor"));
                // Public methods
                foreach (var key in cls.Methods.Keys)
                {
                    if (key != "constructor" &&
                        cls.MethodAccess.GetValueOrDefault(key, Parsing.AccessModifier.Public) == Parsing.AccessModifier.Public)
                        keys.Add(new TypeInfo.StringLiteral(key));
                }
                // Public fields
                foreach (var key in cls.FieldTypes.Keys)
                {
                    if (cls.FieldAccess.GetValueOrDefault(key, Parsing.AccessModifier.Public) == Parsing.AccessModifier.Public)
                        keys.Add(new TypeInfo.StringLiteral(key));
                }
                // Public getters
                foreach (var key in cls.Getters.Keys)
                    keys.Add(new TypeInfo.StringLiteral(key));
                break;

            case TypeInfo.Instance inst:
                keys.AddRange(ExtractKeys(inst.ClassType));
                break;

            // Index-signature built-ins (string, Array, Tuple). Unlike the dedicated records handled
            // by the GetInstanceMemberNames fallback below, these carry a numeric index signature that
            // keyof must surface as a `number` key, alongside their prototype member names (#527).
            case TypeInfo.String:
                // keyof string = number | "length" | "charAt" | … (the index signature plus members).
                keys.Add(new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER));
                foreach (var name in Runtime.BuiltIns.BuiltInTypes.StringApparentMemberNames)
                    keys.Add(new TypeInfo.StringLiteral(name));
                break;

            case TypeInfo.Array:
                // keyof T[] = number | "length" | "push" | … (element type is irrelevant to the keys).
                keys.Add(new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER));
                foreach (var name in Runtime.BuiltIns.BuiltInTypes.ArrayApparentMemberNames)
                    keys.Add(new TypeInfo.StringLiteral(name));
                break;

            case TypeInfo.Tuple tup:
                // A tuple is an Array subtype, so keyof yields the literal element indices ("0" | "1" | …)
                // on top of the array members and the `number` index signature — the same composition the
                // tsc idiom `Exclude<keyof T, keyof any[]>` relies on to isolate just those indices (#527).
                for (int i = 0; i < tup.Elements.Count; i++)
                {
                    if (tup.Elements[i].IsSpread) break; // positions after a variadic spread aren't fixed
                    keys.Add(new TypeInfo.StringLiteral(i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }
                keys.Add(new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER));
                foreach (var name in Runtime.BuiltIns.BuiltInTypes.ArrayApparentMemberNames)
                    keys.Add(new TypeInfo.StringLiteral(name));
                break;

            case TypeInfo.InstantiatedGeneric ig:
                // Expand the instantiated generic and extract from that
                var expanded = ExpandInstantiatedGenericForKeyOf(ig);
                keys.AddRange(ExtractKeys(expanded));
                break;

            case TypeInfo.GenericInterface gi:
                // For uninstantiated generic interface, extract keys with type parameters
                foreach (var key in gi.Members.Keys)
                    keys.Add(new TypeInfo.StringLiteral(key));
                break;

            case TypeInfo.GenericClass gc:
                if (gc.Core.ComputedConstructorMethodType is not null &&
                    gc.Core.ComputedConstructorMethodAccess == Parsing.AccessModifier.Public)
                    keys.Add(new TypeInfo.StringLiteral("constructor"));
                foreach (var key in gc.Methods.Keys)
                {
                    if (key != "constructor" &&
                        gc.MethodAccess.GetValueOrDefault(key, Parsing.AccessModifier.Public) == Parsing.AccessModifier.Public)
                        keys.Add(new TypeInfo.StringLiteral(key));
                }
                foreach (var key in gc.FieldTypes.Keys)
                {
                    if (gc.FieldAccess.GetValueOrDefault(key, Parsing.AccessModifier.Public) == Parsing.AccessModifier.Public)
                        keys.Add(new TypeInfo.StringLiteral(key));
                }
                break;

            case TypeInfo.Union union:
                // keyof (A | B) = (keyof A) & (keyof B) - intersection of keys (common keys)
                if (union.FlattenedTypes.Count > 0)
                {
                    var allKeysSets = union.FlattenedTypes
                        .Select(t => ExtractKeys(t).Select(k => k.ToString()).ToHashSet())
                        .ToList();
                    var commonKeys = allKeysSets.Aggregate((a, b) => { a.IntersectWith(b); return a; });
                    // Convert back to TypeInfo
                    foreach (var keyStr in commonKeys)
                    {
                        if (keyStr.StartsWith("\"") && keyStr.EndsWith("\""))
                            keys.Add(new TypeInfo.StringLiteral(keyStr[1..^1]));
                        else if (keyStr == "string")
                            keys.Add(TypeInfo.String.Shared);
                        else if (keyStr == "number")
                            keys.Add(new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER));
                        else if (keyStr == "symbol")
                            keys.Add(TypeInfo.Symbol.Shared);
                    }
                }
                break;

            case TypeInfo.Intersection intersection:
                // keyof (A & B) = (keyof A) | (keyof B) - union of keys (all keys)
                foreach (var t in intersection.FlattenedTypes)
                    keys.AddRange(ExtractKeys(t));
                break;

            case TypeInfo.TypeParameter tp:
                // Return keyof T as-is for unresolved type parameters
                keys.Add(new TypeInfo.KeyOf(tp));
                break;

            case TypeInfo.Any:
                // keyof any = string | number | symbol
                keys.Add(TypeInfo.String.Shared);
                keys.Add(new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER));
                keys.Add(TypeInfo.Symbol.Shared);
                break;
        }

        // Structurally-decomposable built-in object types (Date, RegExp, Map, Set, the weak/iterator
        // variants, Promise, …) have no dedicated case above, so they reach here with no keys. Surface
        // their apparent members as a key union, matching tsc's `keyof Date` etc. (#512).
        if (Runtime.BuiltIns.BuiltInTypes.GetInstanceMemberNames(type) is { } builtInMemberNames)
            foreach (var memberName in builtInMemberNames)
                keys.Add(new TypeInfo.StringLiteral(memberName));
        if (HasEsNextIteratorHelpers && type is TypeInfo.Iterator { IsProtocolOnly: false } or TypeInfo.Generator)
        {
            keys.Add(new TypeInfo.StringLiteral("chunks"));
            keys.Add(new TypeInfo.StringLiteral("join"));
            keys.Add(new TypeInfo.StringLiteral("includes"));
        }

        return keys.Distinct(TypeInfoEqualityComparer.Instance).ToList();
    }

    /// <summary>
    /// Expands an InstantiatedGeneric to a concrete type for keyof evaluation.
    /// </summary>
    private TypeInfo ExpandInstantiatedGenericForKeyOf(TypeInfo.InstantiatedGeneric ig)
    {
        Dictionary<string, TypeInfo> subs = [];

        switch (ig.GenericDefinition)
        {
            case TypeInfo.GenericInterface:
                return FlattenInstantiatedInterface(ig)!;

            case TypeInfo.GenericClass gc:
                for (int i = 0; i < gc.TypeParams.Count && i < ig.TypeArguments.Count; i++)
                    subs[gc.TypeParams[i].Name] = ig.TypeArguments[i];

                var substitutedCore = gc.Core with
                {
                    Methods = gc.Methods.ToDictionary(kvp => kvp.Key, kvp => Substitute(kvp.Value, subs)).ToFrozenDictionary(),
                    Getters = gc.Getters.ToDictionary(kvp => kvp.Key, kvp => Substitute(kvp.Value, subs)).ToFrozenDictionary(),
                    Setters = gc.Setters.ToDictionary(kvp => kvp.Key, kvp => Substitute(kvp.Value, subs)).ToFrozenDictionary(),
                    FieldTypes = gc.FieldTypes.ToDictionary(kvp => kvp.Key, kvp => Substitute(kvp.Value, subs)).ToFrozenDictionary()
                };
                return new TypeInfo.Class(substitutedCore);
        }

        return ig;
    }

    /// <summary>
    /// Expands a mapped type to a concrete Record/Interface type.
    /// Called lazily when the mapped type is used in compatibility checks or property access.
    /// </summary>
    private TypeInfo ExpandMappedType(TypeInfo.MappedType mapped, Dictionary<string, TypeInfo>? outerSubstitutions = null)
    {
        outerSubstitutions ??= [];

        // Get the keys from the constraint
        TypeInfo constraint = Substitute(mapped.Constraint, outerSubstitutions);

        // Evaluate keyof if present. A homomorphic mapped type preserves optionality unless
        // it explicitly adds/removes `?` (Readonly<T> is the common case).
        HashSet<string>? homomorphicOptional = null;
        HashSet<string>? homomorphicReadonly = null;
        if (constraint is TypeInfo.KeyOf keyOf)
        {
            TypeInfo sourceType = Substitute(keyOf.SourceType, outerSubstitutions);
            // A homomorphic identity projection over a tuple/array preserves its container.
            // Readonly<A> in Reflect.apply must remain a readonly argument tuple, rather than
            // becoming an object made from array member names and a numeric index signature.
            if (mapped.AsClause is null &&
                !mapped.Modifiers.HasFlag(MappedTypeModifiers.AddOptional) &&
                !mapped.Modifiers.HasFlag(MappedTypeModifiers.RemoveOptional) &&
                mapped.ValueType is TypeInfo.IndexedAccess { IndexType: TypeInfo.TypeParameter index } projection &&
                index.Name == mapped.ParameterName &&
                TypeInfoEqualityComparer.Instance.Equals(
                    Substitute(projection.ObjectType, outerSubstitutions), sourceType))
            {
                bool Readonly(bool original) => mapped.Modifiers.HasFlag(MappedTypeModifiers.AddReadonly) ||
                    (original && !mapped.Modifiers.HasFlag(MappedTypeModifiers.RemoveReadonly));
                if (sourceType is TypeInfo.Tuple tuple)
                    return tuple with { IsReadonly = Readonly(tuple.IsReadonly) };
                if (sourceType is TypeInfo.Array array)
                    return array with { IsReadonly = Readonly(array.IsReadonly) };
            }
            homomorphicOptional = ExtractOptionalProperties(sourceType).ToHashSet(StringComparer.Ordinal);
            homomorphicReadonly = ExtractReadonlyProperties(sourceType);
            constraint = EvaluateKeyOf(sourceType);
        }

        // Key-filtering aliases (NonFunctionPropertyNames<T> = { ... }[keyof T]) leave an
        // indexed access as the constraint — resolve it to its union of keys (#185).
        if (constraint is TypeInfo.IndexedAccess constraintIa)
        {
            constraint = ResolveIndexedAccess(constraintIa, outerSubstitutions);
        }

        // Extract individual keys
        List<TypeInfo> keys = constraint switch
        {
            TypeInfo.Union union => union.FlattenedTypes,
            TypeInfo.StringLiteral => [constraint],
            TypeInfo.NumberLiteral => [constraint],
            TypeInfo.Never => [],
            _ => [constraint]
        };

        // Build the resulting object type
        Dictionary<string, TypeInfo> fields = [];
        HashSet<string> optionalFields = [];
        HashSet<string> readonlyFields = [];
        TypeInfo? stringIndexType = null;
        TypeInfo? numberIndexType = null;
        TypeInfo? symbolIndexType = null;
        bool addsReadonly = mapped.Modifiers.HasFlag(MappedTypeModifiers.AddReadonly);

        foreach (var key in keys)
        {
            string? keyName = key switch
            {
                TypeInfo.StringLiteral sl => sl.Value,
                TypeInfo.NumberLiteral nl => nl.Value.ToString(),
                _ => null
            };

            if (keyName == null && mapped.AsClause != null) continue;

            // Apply as clause for key remapping if present
            string? finalKeyName = keyName;
            if (mapped.AsClause != null && keyName is not null)
            {
                var remappedKey = ApplyKeyRemapping(keyName, mapped.AsClause, mapped.ParameterName, outerSubstitutions);
                if (remappedKey == null) continue; // Key was filtered out (returned never)
                finalKeyName = remappedKey;
            }

            // Substitute K with the current key in the value type. The key-filter idiom
            // `{ [K in keyof T]: T[K] extends Function ? K : never }` carries a conditional in the
            // value position whose check is itself a `T[K]` indexed access. Substituting with eager
            // conditional evaluation collapses it on an UNRESOLVED check (the access still reads
            // `Part[K]`), so the extends-test against `Function` fails and every key survives. So
            // substitute WITHOUT conditional eval, resolve the indexed accesses (including the one
            // in the check), then evaluate — the `never` arms now drop the filtered keys (#337 item 2).
            var localSubs = new Dictionary<string, TypeInfo>(outerSubstitutions)
            {
                [mapped.ParameterName] = key
            };
            TypeInfo valueType = SubstituteWithoutConditionalEval(mapped.ValueType, localSubs);
            // Handle indexed access in value type (e.g., T[K])
            valueType = ResolveIndexedAccessTypes(valueType, localSubs);

            if (valueType is TypeInfo.ConditionalType valueCond && !ContainsOpenTypeVariable(valueCond))
            {
                var resolvedCheck = ResolveIndexedAccessTypes(valueCond.CheckType, localSubs);
                var resolvedExtends = ResolveIndexedAccessTypes(valueCond.ExtendsType, localSubs);
                valueType = EvaluateConditionalType(valueCond with
                {
                    CheckType = resolvedCheck,
                    ExtendsType = resolvedExtends,
                });
            }
            // A keyof domain can include primitive string/number/symbol keys for index
            // signatures. They are not named fields, but the mapped value still defines the
            // corresponding index result (for example Boxified<Foo>[string]).
            if (finalKeyName is null)
            {
                switch (key)
                {
                    case TypeInfo.String: stringIndexType = valueType; break;
                    case TypeInfo.Primitive { Type: Parsing.TokenType.TYPE_NUMBER }:
                        numberIndexType = valueType;
                        break;
                    case TypeInfo.Symbol: symbolIndexType = valueType; break;
                }
                continue;
            }

            fields[finalKeyName] = valueType;

            // Apply modifiers
            if (mapped.Modifiers.HasFlag(MappedTypeModifiers.AddOptional) ||
                (!mapped.Modifiers.HasFlag(MappedTypeModifiers.RemoveOptional) &&
                 homomorphicOptional?.Contains(finalKeyName) == true))
            {
                optionalFields.Add(finalKeyName);
            }
            // For -?, we don't add to optionalFields (making it required)
            if (addsReadonly || (!mapped.Modifiers.HasFlag(MappedTypeModifiers.RemoveReadonly) &&
                keyName is not null && homomorphicReadonly?.Contains(keyName) == true))
            {
                readonlyFields.Add(finalKeyName);
            }
        }

        // Return as Interface to preserve optional / readonly info (a Record can carry neither).
        TypeInfo result = optionalFields.Count > 0 || readonlyFields.Count > 0
            ? new TypeInfo.Interface("", fields.ToFrozenDictionary(), optionalFields.ToFrozenSet(),
                StringIndexType: stringIndexType,
                NumberIndexType: numberIndexType,
                SymbolIndexType: symbolIndexType,
                ReadonlyMembers: readonlyFields.Count > 0 ? readonlyFields.ToFrozenSet() : null)
            : new TypeInfo.Record(fields.ToFrozenDictionary(),
                StringIndexType: stringIndexType,
                NumberIndexType: numberIndexType,
                SymbolIndexType: symbolIndexType);
        return DeferredTypeAliasPresentation.TransferMapped(mapped, result);
    }

    /// <summary>
    /// Applies key remapping via the as clause (e.g., as Uppercase&lt;K&gt;).
    /// Returns null if the key should be filtered out (as clause evaluates to never).
    /// </summary>
    private string? ApplyKeyRemapping(string key, TypeInfo asClause, string paramName, Dictionary<string, TypeInfo> subs)
    {
        // Substitute the parameter with the current key
        var localSubs = new Dictionary<string, TypeInfo>(subs)
        {
            [paramName] = new TypeInfo.StringLiteral(key)
        };

        TypeInfo remapped = Substitute(asClause, localSubs);

        // Handle built-in string manipulation types (Uppercase, Lowercase, Capitalize, Uncapitalize)
        remapped = EvaluateStringManipulationType(remapped, key);

        return remapped switch
        {
            TypeInfo.StringLiteral sl => sl.Value,
            TypeInfo.Never => null, // Filter out this key
            _ => key // Default: keep original key
        };
    }

    /// <summary>
    /// Evaluates built-in string manipulation utility types.
    /// </summary>
    private TypeInfo EvaluateStringManipulationType(TypeInfo type, string input)
    {
        // Handle intrinsic string manipulation types
        if (type is TypeInfo.InstantiatedGeneric ig)
        {
            string name = ig.GenericDefinition switch
            {
                TypeInfo.GenericInterface gi => gi.Name,
                _ => ""
            };

            return name switch
            {
                "Uppercase" => new TypeInfo.StringLiteral(input.ToUpperInvariant()),
                "Lowercase" => new TypeInfo.StringLiteral(input.ToLowerInvariant()),
                "Capitalize" when input.Length > 0 => new TypeInfo.StringLiteral(char.ToUpperInvariant(input[0]) + input[1..]),
                "Uncapitalize" when input.Length > 0 => new TypeInfo.StringLiteral(char.ToLowerInvariant(input[0]) + input[1..]),
                _ => type
            };
        }
        return type;
    }

    /// <summary>
    /// Resolves IndexedAccess types within a type structure.
    /// </summary>
    private TypeInfo ResolveIndexedAccessTypes(TypeInfo type, Dictionary<string, TypeInfo> subs)
    {
        return type switch
        {
            TypeInfo.IndexedAccess ia => ResolveIndexedAccess(ia, subs),
            TypeInfo.Array arr => new TypeInfo.Array(ResolveIndexedAccessTypes(arr.ElementType, subs)),
            TypeInfo.Union union => new TypeInfo.Union(union.Types.Select(t => ResolveIndexedAccessTypes(t, subs)).ToList()),
            // A deferred generic alias reference (#185) carries its arguments unresolved —
            // resolve T[K] inside them so the eventual expansion sees concrete arguments.
            TypeInfo.RecursiveTypeAlias rta when rta.TypeArguments is { Count: > 0 } =>
                ResolveMappedAliasValue(rta, subs),
            TypeInfo.Function func => new TypeInfo.Function(
                func.ParamTypes.Select(p => ResolveIndexedAccessTypes(p, subs)).ToList(),
                ResolveIndexedAccessTypes(func.ReturnType, subs),
                func.RequiredParams,
                func.HasRestParam),
            _ => type
        };
    }

    private TypeInfo ResolveMappedAliasValue(TypeInfo.RecursiveTypeAlias alias, Dictionary<string, TypeInfo> substitutions)
    {
        var arguments = alias.TypeArguments!.Select(argument =>
        {
            TypeInfo resolvedArgument = ResolveIndexedAccessTypes(argument, substitutions);
            HashSet<TypeInfo> visited = new(ReferenceEqualityComparer.Instance);
            while (resolvedArgument is TypeInfo.RecursiveTypeAlias { TypeArguments: null or { Count: 0 } } reference &&
                _typeAliasExpansionStack?.Contains(reference.AliasName) != true && visited.Add(reference))
                resolvedArgument = ExpandRecursiveTypeAlias(reference, cacheExpansion: false);
            return resolvedArgument;
        }).ToList();
        var resolved = alias with { TypeArguments = arguments };
        // A recursive mapped value starts as an alias placeholder while its key is open.
        // Once that key has selected a concrete member, evaluate the alias's conditional
        // head. An active instantiation remains lazy so recursive object edges do not unroll.
        string key = $"{alias.AliasName}<{string.Join(",", arguments.Select(TypeInfoToString))}>";
        return arguments.Any(ContainsOpenTypeVariable) || _typeAliasExpansionStack?.Contains(key) == true
            ? resolved : ExpandRecursiveTypeAlias(resolved, cacheExpansion: false);
    }

    /// <summary>
    /// Resolves T[K] to the actual property type.
    /// </summary>
    private TypeInfo ResolveIndexedAccess(TypeInfo.IndexedAccess ia, Dictionary<string, TypeInfo> subs)
    {
        TypeInfo objectType = Substitute(ia.ObjectType, subs);
        TypeInfo indexType = Substitute(ia.IndexType, subs);

        // If object type is still a type parameter, check substitutions
        if (objectType is TypeInfo.TypeParameter tp && subs.TryGetValue(tp.Name, out var subObj))
        {
            objectType = subObj;
        }
        if (objectType is TypeInfo.TypeParameter)
            return new TypeInfo.IndexedAccess(objectType, indexType);

        // keyof in index position resolves to the union of keys, and a concrete mapped
        // object expands so per-key property lookup sees real fields (#185).
        if (indexType is TypeInfo.KeyOf kof)
        {
            indexType = EvaluateKeyOf(Substitute(kof.SourceType, subs));
        }

        // Indexing a homomorphic mapped type by a generic key domain that can't be enumerated
        // to concrete keys — `{ [K in keyof T]: F(K) }[keyof T]` with T still a bare type
        // parameter. EvaluateKeyOf leaves the index as `keyof T`, so expanding the mapped type
        // would produce an empty object (no concrete fields) and the access would collapse to
        // `any`, making the key-filter aliases FunctionPropertyNames<T> / NonFunctionPropertyNames<T>
        // compare vacuously. tsc instead substitutes the mapped parameter K with the index
        // domain into the value template, so the access resolves to the deferred
        // `T[keyof T] extends Function ? keyof T : never`, which the deferred-conditional
        // relation rules then compare structurally (#337 item 1). The remaining concrete cases
        // fall through to enumeration/expansion below.
        if (objectType is TypeInfo.MappedType genMapped &&
            indexType is TypeInfo.KeyOf or TypeInfo.TypeParameter)
        {
            var valueSubs = new Dictionary<string, TypeInfo>(subs)
            {
                [genMapped.ParameterName] = indexType
            };
            return ResolveIndexedAccessTypes(Substitute(genMapped.ValueType, valueSubs), valueSubs);
        }

        if (objectType is TypeInfo.MappedType objMapped && !ContainsOpenTypeVariable(objMapped))
        {
            objectType = ExpandMappedType(objMapped, subs);
        }

        // Get the property type for the given key
        if (indexType is TypeInfo.StringLiteral sl)
        {
            TypeInfo? property = GetPropertyType(objectType, sl.Value);
            if (property is null && objectType is TypeInfo.Interface { Name: "typeof globalThis" })
                throw new TypeCheckException(
                    $"Property '{sl.Value}' does not exist on type 'typeof globalThis'.",
                    tsCode: "TS2339");
            return property ?? TypeInfo.Any.Shared;
        }

        if (indexType is TypeInfo.NumberLiteral numericKey &&
            GetPropertyType(objectType, Compilation.RuntimeTypes.FormatNumber(numericKey.Value)) is { } numericProperty)
            return numericProperty;

        // For union of keys, return union of property types
        if (indexType is TypeInfo.Union union)
        {
            var types = union.FlattenedTypes
                .Select(key => ResolveIndexedAccess(new TypeInfo.IndexedAccess(objectType, key), subs))
                .Distinct(TypeInfoEqualityComparer.Instance)
                .ToList();

            if (types.Count == 0) return TypeInfo.Any.Shared;
            if (types.Count == 1) return types[0];
            return new TypeInfo.Union(types);
        }

        // For string index type, return the index signature type
        if (indexType is TypeInfo.String)
        {
            return objectType switch
            {
                TypeInfo.Interface itf when itf.StringIndexType != null => itf.StringIndexType,
                TypeInfo.Record rec when rec.StringIndexType != null => rec.StringIndexType,
                _ => TypeInfo.Any.Shared
            };
        }

        // Numeric indexed access — `T[number]` over an array/tuple yields the element type.
        // Without this, `DeepReadonlyArray<T[number]>` over `Part[]` would collapse the element
        // to `any` and lose the recursive shape (#365).
        if (IsNumber(indexType) || indexType is TypeInfo.NumberLiteral)
        {
            switch (objectType)
            {
                case TypeInfo.Array arr:
                    return arr.ElementType;
                case TypeInfo.Tuple tup when indexType is TypeInfo.NumberLiteral { Value: var n }
                    && (int)n >= 0 && (int)n < tup.ElementTypes.Count:
                    return tup.ElementTypes[(int)n];
                case TypeInfo.Tuple tup:
                    return ComputeTupleElementUnion(tup);
            }
        }

        if (indexType is TypeInfo.Symbol or TypeInfo.UniqueSymbol)
            return objectType switch
            {
                TypeInfo.Record { SymbolIndexType: { } symbolIndex } => symbolIndex,
                TypeInfo.Interface { SymbolIndexType: { } symbolIndex } => symbolIndex,
                _ => TypeInfo.Any.Shared,
            };

        return TypeInfo.Any.Shared;
    }

    /// <summary>
    /// Gets the type of a property on an object type.
    /// </summary>
    private TypeInfo? GetPropertyType(TypeInfo objectType, string propertyName)
    {
        return objectType switch
        {
            TypeInfo.Interface itf => itf.GetAllMembers()
                .Where(member => member.Key == propertyName)
                .Select(member => member.Value)
                .FirstOrDefault(),
            TypeInfo.Record rec => rec.Fields.GetValueOrDefault(propertyName),
            TypeInfo.Class cls => (propertyName == "constructor" ? cls.Core.ComputedConstructorMethodType : null)
                               ?? cls.Methods.GetValueOrDefault(propertyName)
                               ?? cls.FieldTypes.GetValueOrDefault(propertyName)
                               ?? cls.Getters.GetValueOrDefault(propertyName),
            TypeInfo.Instance inst => GetPropertyType(inst.ClassType, propertyName),
            TypeInfo.InstantiatedGeneric ig => GetPropertyTypeFromInstantiatedGeneric(ig, propertyName),
            _ => null
        };
    }

    /// <summary>
    /// Gets a property type from an instantiated generic, applying substitutions.
    /// </summary>
    private TypeInfo? GetPropertyTypeFromInstantiatedGeneric(TypeInfo.InstantiatedGeneric ig, string propertyName)
    {
        Dictionary<string, TypeInfo> subs = [];

        switch (ig.GenericDefinition)
        {
            case TypeInfo.GenericInterface gi:
                for (int i = 0; i < gi.TypeParams.Count && i < ig.TypeArguments.Count; i++)
                    subs[gi.TypeParams[i].Name] = ig.TypeArguments[i];
                if (gi.Members.TryGetValue(propertyName, out var memberType))
                    return Substitute(memberType, subs);
                break;

            case TypeInfo.GenericClass gc:
                for (int i = 0; i < gc.TypeParams.Count && i < ig.TypeArguments.Count; i++)
                    subs[gc.TypeParams[i].Name] = ig.TypeArguments[i];
                if (propertyName == "constructor" && gc.Core.ComputedConstructorMethodType is { } constructorMethod)
                    return Substitute(constructorMethod, subs);
                if (gc.Methods.TryGetValue(propertyName, out var methodType))
                    return Substitute(methodType, subs);
                if (gc.FieldTypes.TryGetValue(propertyName, out var fieldType))
                    return Substitute(fieldType, subs);
                if (gc.Getters.TryGetValue(propertyName, out var getterType))
                    return Substitute(getterType, subs);
                break;
        }

        return null;
    }
}
