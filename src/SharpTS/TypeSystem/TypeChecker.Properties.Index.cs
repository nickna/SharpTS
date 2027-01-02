using SharpTS.TypeSystem.Exceptions;
using SharpTS.Parsing;

namespace SharpTS.TypeSystem;

/// <summary>
/// Index access type checking - bracket notation for arrays, tuples, objects.
/// </summary>
/// <remarks>
/// Contains handlers for index operations:
/// CheckGetIndex, CheckSetIndex.
/// </remarks>
public partial class TypeChecker
{
    private static bool HasBigIntElements(TypeInfo.TypedArray array) =>
        array.ElementType is "BigInt64" or "BigUint64";

    private static TypeInfo TypedArrayElementType(TypeInfo.TypedArray array) =>
        HasBigIntElements(array) ? TypeInfo.BigInt.Shared : new TypeInfo.Primitive(TokenType.TYPE_NUMBER);

    private bool IsTypedArrayElementValue(TypeInfo.TypedArray array, TypeInfo value) =>
        HasBigIntElements(array) ? IsBigInt(value) : IsNumber(value);

    /// <summary>
    /// noUncheckedIndexedAccess adds undefined to reads whose key is not known to
    /// designate an existing property/tuple element.
    /// </summary>
    private TypeInfo WithUncheckedUndefined(TypeInfo type)
    {
        if (!_noUncheckedIndexedAccess || !_strictNullChecks ||
            type is TypeInfo.Any or TypeInfo.Unknown or TypeInfo.Undefined ||
            type is TypeInfo.Union { ContainsUndefined: true })
        {
            return type;
        }
        return CreateUnion(type, TypeInfo.Undefined.Shared);
    }

    private TypeInfo WithOptionalPropertyUndefined(TypeInfo type, bool optional) =>
        optional && _strictNullChecks ? CreateUnion(type, TypeInfo.Undefined.Shared) : type;

    private TypeInfo? ReadArrayStringKeys(TypeInfo.Array array, TypeInfo indexType)
    {
        if (!TryGetStringLiteralKeys(indexType, out var keys)) return null;
        List<TypeInfo> members = [];
        foreach (string key in keys)
        {
            if (Runtime.Types.PropertySemantics.TryGetArrayIndex(key, out _))
                members.Add(WithUncheckedUndefined(array.ElementType));
            else
            {
                if (array.IsReadonly && key is "push" or "pop" or "shift" or "unshift"
                    or "splice" or "reverse" or "sort" or "fill" or "copyWithin") return null;
                if (GetMemberType(array, key) is not { } member) return null;
                members.Add(member);
            }
        }
        var unique = members.Distinct(TypeInfoEqualityComparer.Instance).ToList();
        return unique.Count == 1 ? unique[0] : new TypeInfo.Union(unique);
    }

    private TypeInfo CheckGetIndex(Expr.GetIndex getIndex)
    {
        // Validate the ordinary indexed read before applying a stable path refinement.
        TypeInfo result = CheckGetIndexCore(getIndex);
        ObserveDeclaredTypedArrayRead(getIndex, _typeMap.Get(getIndex.Object), result);
        var path = ExtractNarrowingPath(getIndex);
        return path is not null && Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path)
            ? GetNarrowing(path) ?? result
            : result;
    }

    private TypeInfo CheckGetIndexCore(Expr.GetIndex getIndex)
    {
        if (getIndex.Object is Expr.Super { Method: null } super)
            return CheckComputedSuperIndex(super, getIndex.Index);

        TypeInfo objType = DeclaredTypedArrayReceiver(WidenFreshArrayReceiver(getIndex.Object, CheckExpr(getIndex.Object)));
        TypeInfo indexType = CheckExpr(getIndex.Index);
        if (indexType is TypeInfo.StringLiteral literalName &&
            TypedArrayConversionMember(getIndex.Object, objType, literalName.Value, TryGetExprLine(getIndex.Index)) is { } conversion)
            return conversion;
        if (_fieldGetterScope is not null)
        {
            if (getIndex.Index is Expr.Literal { Value: string dependencyName })
                ObservePendingGetterIndexRead(objType, dependencyName);
            else if (TryGetStringLiteralKeys(indexType, out var dependencyNames))
                foreach (string name in dependencyNames)
                    ObservePendingGetterIndexRead(objType, name);
            else if (indexType is TypeInfo.Symbol or TypeInfo.UniqueSymbol &&
                TryGetWellKnownSymbolMemberName(getIndex.Index) is { } symbolName)
                ObservePendingGetterIndexRead(objType, symbolName);
        }
        if (_hasDefaultLibraries &&
            getIndex.Index is Expr.Literal { Value: string directGlobalProperty } &&
            (getIndex.Object is Expr.Variable { Name.Lexeme: "globalThis" } ||
             getIndex.Object is Expr.This && _currentClass is null))
        {
            if (TryGetGlobalThisMember(directGlobalProperty, out TypeInfo? directMember))
                return directMember;
            if (_globalObjectLexicalNames.Contains(directGlobalProperty))
                throw new TypeCheckException(
                    $"Property '{directGlobalProperty}' does not exist on type 'typeof globalThis'.",
                    TryGetExprLine(getIndex.Object),
                    tsCode: "TS2339");
            if (!_noImplicitAny)
                return TypeInfo.Any.Shared;
            throw new TypeCheckException(
                $"Element implicitly has an 'any' type because expression can't be used to index type 'typeof globalThis'.",
                TryGetExprLine(getIndex.Object),
                tsCode: "TS7053");
        }

        if (_hasDefaultLibraries &&
            getIndex.Index is Expr.Literal { Value: string globalProperty } &&
            ContainsGlobalThisType(objType) &&
            !TryGetGlobalThisMember(globalProperty, out TypeInfo? globalMember))
        {
            bool direct = getIndex.Object is Expr.Variable { Name.Lexeme: "globalThis" } ||
                getIndex.Object is Expr.This && _currentClass is null;
            if (!_noImplicitAny)
                return TypeInfo.Any.Shared;
            throw new TypeCheckException(
                $"Property '{globalProperty}' is not available through the global object.",
                TryGetExprLine(getIndex.Object),
                tsCode: direct ? "TS7053" : "TS7015");
        }
        if (_hasDefaultLibraries &&
            getIndex.Index is Expr.Literal { Value: string knownGlobalProperty } &&
            ContainsGlobalThisType(objType) &&
            TryGetGlobalThisMember(knownGlobalProperty, out TypeInfo? knownGlobalMember))
            return knownGlobalMember;

        // An enum-typed index (`x[E.A]` — enum member accesses type as the enum) participates
        // as its underlying key kind: numeric enums hit number index signatures, string enums
        // hit string ones.
        if (indexType is TypeInfo.Enum indexEnum)
        {
            indexType = indexEnum.Kind == EnumKind.String
                ? TypeInfo.String.Shared
                : TypeInfo.Primitive.Number;
        }

        // Allow indexing on 'any' type (returns 'any')
        if (objType is TypeInfo.Any)
        {
            return TypeInfo.Any.Shared;
        }

        // TS2538: a value whose type can't be a property key — e.g. a function type such as
        // `Symbol.for` (the method, not a call) — cannot be used as an index. This is distinct from
        // the implicit-any TS7053 emitted below for a valid-but-unmodeled key.
        if (indexType is TypeInfo.Function or TypeInfo.OverloadedFunction)
        {
            throw new TypeCheckException($" Type '{indexType}' cannot be used as an index type.",
                line: TryGetExprLine(getIndex.Index), tsCode: "TS2538");
        }

        // Indexing a method's inferred-return-type placeholder (still being resolved during
        // body checking, e.g. calling a sibling static method from a ternary). Treat as any.
        if (objType is TypeInfo.Inferred)
        {
            return TypeInfo.Any.Shared;
        }

        // A deferred recursive alias (`part.subparts: DeepReadonly<Part[]>`) is resolved one
        // level so the array shape underneath it becomes indexable. ExpandRecursiveTypeAlias is
        // identity-cached, so re-entering the self-referential `DeepReadonly → DeepReadonlyObject
        // → DeepReadonly<Part[]> → …` chain reuses the cached node instead of recursing forever;
        // the resulting element type stays a deferred alias and only expands when a member of
        // `part.subparts[0]` is actually touched (#365).
        if (objType is TypeInfo.RecursiveTypeAlias rtaObj)
            objType = ExpandRecursiveTypeAlias(rtaObj);

        // Concrete mapped aliases are ordinary object/indexable types once their key domain is
        // known. Property access already performs this materialization; bracket access must do the
        // same so mapped string/number/symbol index signatures are visible.
        objType = ResolveMappedTypeForAccess(objType);

        // A mapped type whose generic key domain cannot yet be enumerated is still indexable by a
        // key from that domain. Resolve its projected value directly instead of falling through to
        // TS7053 (`obj[k]` for obj: { [P in K]: T }, k: K / keyof T).
        if (objType is TypeInfo.MappedType deferredMapped &&
            (TypeInfoEqualityComparer.Instance.Equals(indexType, deferredMapped.Constraint) ||
             IsCompatible(deferredMapped.Constraint, indexType)))
        {
            var mappedSubs = new Dictionary<string, TypeInfo>
            {
                [deferredMapped.ParameterName] = indexType,
            };
            return ResolveIndexedAccessTypes(
                Substitute(deferredMapped.ValueType, mappedSubs),
                mappedSubs);
        }

        // An instantiated generic interface flattens so its numeric index signature (substituted)
        // is reachable. The element type may itself be a still-deferred recursive alias (the
        // `DeepReadonly<Part>` element of `DeepReadonlyArray<Part>`) — that is intentionally kept
        // deferred and surfaced as the index result, not force-expanded here.
        if (objType is TypeInfo.InstantiatedGeneric igObj && !ContainsOpenTypeVariable(igObj)
            && FlattenInstantiatedInterface(igObj) is { } flatObj
            && (flatObj.NumberIndexType is not null || flatObj.StringIndexType is not null || flatObj.SymbolIndexType is not null))
            objType = flatObj;

        // A deferred conditional is indexed through its constraint — `x[0]` where
        // `x: T extends (infer U)[] ? U[] : never` reads through `unknown[]`
        // (conditionalTypes1 f22/f23). Evaluate first: a concrete check resolves to a branch.
        if (objType is TypeInfo.ConditionalType condObj)
        {
            var evaluated = EvaluateConditionalType(condObj);
            if (evaluated is TypeInfo.ConditionalType stillDeferred)
            {
                foreach (var constraint in GetConditionalConstraints(stillDeferred))
                {
                    if (CheckGetIndexOnType(constraint, indexType, getIndex) is { } viaConstraint)
                        return viaConstraint;
                }
                return TypeInfo.Any.Shared;
            }
            return CheckGetIndexOnType(evaluated, indexType, getIndex)
                ?? throw new TypeCheckException($" Index type '{indexType}' is not valid for indexing '{evaluated}'.", tsCode: "TS7053");
        }

        // Optional bracket access: strip null/undefined from object type
        if (getIndex.Optional && objType is TypeInfo.Union optUnion)
        {
            var nonNullish = optUnion.FlattenedTypes
                .Where(t => t is not (TypeInfo.Null or TypeInfo.Undefined))
                .ToList();
            if (nonNullish.Count == 0)
            {
                return TypeInfo.Undefined.Shared;
            }
            objType = nonNullish.Count == 1 ? nonNullish[0] : new TypeInfo.Union(nonNullish);
        }

        // A value of intersection type has every constituent's members. Generic keyof domains
        // over those constituents are therefore readable even when no single constituent alone
        // represents the complete key set.
        if (objType is TypeInfo.Intersection && ContainsKeyOfDomain(indexType))
            return TypeInfo.Any.Shared;

        if (objType is TypeInfo.Intersection objectIntersection)
        {
            if (ReadLiteralIntersectionIndex(objectIntersection, indexType, getIndex) is { } literalResult)
                return literalResult;
            List<TypeInfo> intersectionResults = [];
            foreach (TypeInfo member in objectIntersection.FlattenedTypes)
            {
                if (CheckGetIndexOnType(member, indexType, getIndex) is { } memberResult)
                    intersectionResults.Add(memberResult);
            }
            if (intersectionResults.Count > 0)
                return intersectionResults.Distinct(TypeInfoEqualityComparer.Instance).Aggregate(CreateUnion);
        }

        // Handle Union types - distribute index access across all union members
        if (objType is TypeInfo.Union union)
        {
            ValidateConstructorBracketUnionMembers(union, indexType, getIndex);
            if (IndexDomainIsKnownForUnion(indexType, union))
                return TypeInfo.Any.Shared;

            bool isArrayReceiverUnion = union.FlattenedTypes.All(candidate => candidate is TypeInfo.Array ||
                candidate is TypeInfo.Instance arrayInstance &&
                TryGetBuiltInArraySubclassElement(arrayInstance, out _));
            bool isArrayStringKeyUnion = isArrayReceiverUnion && indexType is TypeInfo.Union &&
                TryGetStringLiteralKeys(indexType, out _);
            List<TypeInfo> memberTypes = [];
            foreach (var member in union.FlattenedTypes)
            {
                if (member is TypeInfo.Null or TypeInfo.Undefined)
                {
                    if (getIndex.Optional)
                    {
                        memberTypes.Add(TypeInfo.Undefined.Shared);
                        continue;
                    }

                    var nullableError = NullableIndexAccessError(union, getIndex.Object);
                    if (!_recoveryMode)
                        throw nullableError;
                    RecordTypeError(nullableError);
                    continue;
                }

                try
                {
                    var memberType = CheckGetIndexOnType(member, indexType, getIndex);
                    if (memberType != null)
                    {
                        memberTypes.Add(memberType);
                    }
                    else
                    {
                        if (isArrayStringKeyUnion)
                            throw new TypeCheckException(
                                "Element implicitly has an 'any' type because index expression is not of type 'number'.",
                                TryGetExprLine(getIndex.Index), tsCode: "TS7015");
                        throw new TypeCheckException($" Index type '{indexType}' is not valid for indexing member '{member}' of union type.", tsCode: "TS7053");
                    }
                }
                catch (TypeCheckException error) when (error.Diagnostic.TsCode != "TS7015" || !isArrayReceiverUnion)
                {
                    string code = union.FlattenedTypes.Any(member => member is TypeInfo.TypeParameter) &&
                        ContainsKeyOfDomain(indexType)
                            ? "TS2536"
                            : "TS7053";
                    throw new TypeCheckException(
                        $" Index type '{indexType}' is not valid for indexing all members of union type '{union}'.",
                        TryGetExprLine(getIndex.Index),
                        tsCode: code);
                }
            }
            // Return union of all member types
            if (memberTypes.Count == 0)
                return TypeInfo.Any.Shared;
            var unique = memberTypes.Distinct(TypeInfoEqualityComparer.Instance).ToList();
            return unique.Count == 1 ? unique[0] : new TypeInfo.Union(unique);
        }

        // Handle TypeParameter with constraint - delegate to constraint for indexing
        if (objType is TypeInfo.TypeParameter objTp)
        {
            if (IndexDomainReferencesTypeParameter(indexType, objTp))
            {
                if (ApparentTypeOf(objTp) is { } apparentObject)
                {
                    if (StringIndexOf(apparentObject) is { } apparentStringIndex &&
                        IsPropertyKeyDomain(indexType))
                        return apparentStringIndex;
                    if (apparentObject is TypeInfo.Array apparentArray)
                        return apparentArray.ElementType;
                }
                return new TypeInfo.IndexedAccess(objTp, indexType);
            }

            // If index is a TypeParameter with keyof constraint matching this type param, allow it
            if (indexType is TypeInfo.TypeParameter indexTp && indexTp.Constraint is TypeInfo.KeyOf keyOf)
            {
                // keyof T where T is the same type parameter we're indexing - return the indexed access type
                if (keyOf.SourceType is TypeInfo.TypeParameter keyOfTp && keyOfTp.Name == objTp.Name)
                {
                    // Return IndexedAccess type that will be resolved when concrete types are provided
                    // For now, return Any since we can't know the exact property type until instantiation
                    return new TypeInfo.IndexedAccess(objTp, indexType);
                }
            }

            // Delegate to constraint type if available
            if (objTp.Constraint != null)
            {
                var constrainedResult = CheckGetIndexOnType(objTp.Constraint, indexType, getIndex);
                if (constrainedResult != null)
                    return indexType is TypeInfo.TypeParameter && IsPropertyKeyDomain(indexType)
                        ? new TypeInfo.IndexedAccess(objTp, indexType)
                        : constrainedResult;
            }

            // Check if the index type has a keyof constraint on this type parameter
            // This handles cases like T[K] where K extends keyof T, and T is unconstrained
            if (indexType is TypeInfo.TypeParameter indexTp2 && indexTp2.Constraint is TypeInfo.KeyOf keyOf2)
            {
                if (keyOf2.SourceType is TypeInfo.TypeParameter keyOfTp2 && keyOfTp2.Name == objTp.Name)
                {
                    // K extends keyof T and we're indexing T with K - allow it
                    return new TypeInfo.IndexedAccess(objTp, indexType);
                }
            }

            // If index is a string/number type, return Any for generic flexibility
            if (IsString(indexType) || IsNumber(indexType))
            {
                return TypeInfo.Any.Shared;
            }

            // A generic key whose constraint is key-like (K extends string | number | symbol)
            // indexes a generic object the same way a plain string key does — T[K] can only be
            // judged at instantiation (inferTypes1 invoker: obj[key] with obj: T, key: K).
            if (indexType is TypeInfo.TypeParameter genericKeyForTp &&
                ApparentTypeOf(genericKeyForTp) is { } keyLikeApparent &&
                IsCompatible(KeyLikeUnion, keyLikeApparent))
            {
                return new TypeInfo.IndexedAccess(objTp, indexType);
            }

            // Unconstrained type parameter can't be indexed with arbitrary types
            throw new TypeCheckException($" Cannot index type parameter '{objTp.Name}' with type '{indexType}'.", tsCode: "TS7053");
        }

        // Handle TypeParameter index type with keyof constraint
        if (indexType is TypeInfo.TypeParameter indexTpOnly && indexTpOnly.Constraint is TypeInfo.KeyOf keyOfConstraint)
        {
            // Check if the keyof constraint's source type is compatible with objType
            var keyOfSourceType = keyOfConstraint.SourceType;
            if (keyOfSourceType is TypeInfo.TypeParameter)
            {
                // The keyof is on a type parameter - in generic context, allow it
                return TypeInfo.Any.Shared;
            }
            // If we can verify the keyof source matches objType, allow it
            if (IsCompatible(keyOfSourceType, objType))
            {
                return TypeInfo.Any.Shared;
            }

            TypeInfo evaluatedKeyDomain = EvaluateKeyOf(keyOfSourceType);
            if (CheckGetIndexOnType(objType, evaluatedKeyDomain, getIndex) is { } evaluatedResult)
                return evaluatedResult;
        }

        // Allow indexing with 'any' type key (returns 'any')
        if (indexType is TypeInfo.Any)
        {
            return TypeInfo.Any.Shared;
        }

        // A generic key (K extends string | number | symbol) reaching an object with an index
        // signature resolves to the signature's value type — `obj[key]` where
        // `obj: Record<K, V>` is V (inferTypes1 invoker).
        if (indexType is TypeInfo.TypeParameter genericKey &&
            ApparentTypeOf(genericKey) is { } keyApparent && IsCompatible(KeyLikeUnion, keyApparent))
        {
            if (objType is TypeInfo.Record { StringIndexType: { } recIdxType }) return WithUncheckedUndefined(recIdxType);
            if (objType is TypeInfo.Interface { StringIndexType: { } itfIdxType }) return WithUncheckedUndefined(itfIdxType);
        }

        if (TryReadKnownIndexedConstructorMember(objType, indexType, getIndex) is { } knownConstructorMember)
            return knownConstructorMember;

        if (TryReadKnownIndexedInstanceMember(objType, indexType, getIndex) is { } knownInstanceMember)
            return knownInstanceMember;

        if (TryReadKnownIndexedRecordMember(objType, indexType) is { } knownRecordMember)
            return knownRecordMember;

        if (getIndex.Index is Expr.Literal { Value: string functionMemberName } &&
            ResolveFunctionShapeMember(objType, functionMemberName) is { } apparentNamedMember)
            return apparentNamedMember;

        if (IsNumericConstructorIndex(indexType) &&
            GetConstructorIndexType(objType, TokenType.TYPE_NUMBER) is { } constructorNumberIndex)
            return WithUncheckedUndefined(constructorNumberIndex);

        if (ReadArraySubclassIndex(objType, indexType, getIndex) is { } arraySubclassElement)
            return arraySubclassElement;

        // Exclude<keyof T, symbol> remains a deferred conditional while T is open, but every
        // possible result is a string-or-number property key. Such a domain can safely read a
        // string index signature without inventing an implicit-any TS7053.
        if (IsStringOrNumberIndexDomain(indexType) && ReadStringIndexOf(objType) is { } domainIndex)
        {
            if (objType is TypeInfo.Class or TypeInfo.GenericClass or TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass } &&
                getIndex.Index is Expr.Literal { Value: string staticMemberName })
                return CheckGetOnClass(objType, new Token(TokenType.IDENTIFIER, staticMemberName, null,
                    TryGetExprLine(getIndex.Object) ?? _currentStatementLine ?? 0));
            return WithUncheckedUndefined(domainIndex);
        }

        // Numeric string literal keys use String's number index signature.
        if ((objType is TypeInfo.String or TypeInfo.StringLiteral) &&
            (indexType is TypeInfo.StringLiteral && IsNumericConstructorIndex(indexType) ||
             indexType is TypeInfo.Union numericStringKeyUnion &&
                numericStringKeyUnion.FlattenedTypes.Count > 0 &&
                numericStringKeyUnion.FlattenedTypes.All(key =>
                    key is TypeInfo.StringLiteral && IsNumericConstructorIndex(key))))
            return WithUncheckedUndefined(TypeInfo.String.Shared);

        if (objType is TypeInfo.Array stringIndexedArray &&
            ReadArrayStringKeys(stringIndexedArray, indexType) is { } arrayStringMember)
            return arrayStringMember;

        if (objType is TypeInfo.Enum enumType && ReadEnumIndex(enumType, indexType, getIndex.Index) is { } enumIndex)
            return enumIndex;

        // Handle string index on objects/interfaces
        if (IsString(indexType) || indexType is TypeInfo.StringLiteral)
        {
            // String literal index - look up specific property
            if (getIndex.Index is Expr.Literal { Value: string propName })
            {
                if (objType is TypeInfo.Namespace namespaceType && !namespaceType.IsTypeOnlyExport(propName))
                {
                    if (namespaceType.Values.TryGetValue(propName, out TypeInfo? namespaceValue))
                        return namespaceValue;
                    if (namespaceType.Types.TryGetValue(propName, out TypeInfo? namespaceMemberType))
                        return namespaceMemberType;
                    if (propName == namespaceType.Name)
                        return namespaceType;
                }
                if (objType is TypeInfo.Record rec && rec.Fields.TryGetValue(propName, out var fieldType))
                    return WithOptionalPropertyUndefined(fieldType, rec.IsFieldOptional(propName));
                if (objType is TypeInfo.Interface itf && itf.Members.TryGetValue(propName, out var memberType))
                    return WithOptionalPropertyUndefined(memberType, itf.GetAllOptionalMembers().Contains(propName));
            }

            // Dynamic string index - use index signature if available
            if (objType is TypeInfo.Record rec2 && rec2.StringIndexType != null)
                return WithUncheckedUndefined(rec2.StringIndexType);
            if (objType is TypeInfo.Interface itf2 && itf2.StringIndexType != null)
                return WithUncheckedUndefined(itf2.StringIndexType);
            if ((objType is TypeInfo.Class or TypeInfo.GenericClass or TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass }
                    ? GetConstructorStringIndexType(objType) : GetClassIndexType(objType, TokenType.TYPE_STRING)) is { } clsStr)
                return WithUncheckedUndefined(clsStr);

            // A missing literal member on a selected library interface must
            // not become an implicit any through bracket access. This also
            // handles aliases such as const P = Promise; P["allKeyed"](...).
            if (_noImplicitAny && _hasDefaultLibraries &&
                indexType is TypeInfo.StringLiteral key && objType is TypeInfo.Interface declared &&
                ReferenceEquals(_globalDeclarationEnvironment?.GetTypeBinding(declared.Name), declared))
            {
                if ((ResolveNamedInterfaceMember(declared, key.Value) ?? ResolveObjectPrototypeMember(key.Value)) is { } member)
                    return member;
                throw new TypeCheckException(
                    $"Property '{key.Value}' does not exist on type '{declared.Name}'.",
                    TryGetExprLine(getIndex.Index), tsCode: "TS7053");
            }

            // Keep permissive access for other object shapes and dynamic keys.
            if (objType is TypeInfo.Record or TypeInfo.Interface or TypeInfo.Instance)
                return TypeInfo.Any.Shared;

            // `typeof x === 'object'` narrows x to TypeInfo.Object. Indexing such
            // a narrowed value by string is valid JS and must return Any — not
            // throwing here is important for code like `Object.keys(obj).forEach(k => obj[k])`.
            if (objType is TypeInfo.Object)
                return TypeInfo.Any.Shared;
        }

        // Handle number index
        if (IsNumber(indexType) || indexType is TypeInfo.NumberLiteral)
        {
            // Tuple indexing with position-based types
            if (objType is TypeInfo.Tuple tupleType)
            {
                // Literal index -> exact element type
                if (getIndex.Index is Expr.Literal { Value: double idx })
                {
                    int i = (int)idx;
                    if (i >= 0 && i < tupleType.ElementTypes.Count)
                        return tupleType.ElementTypes[i];
                    if (tupleType.RestElementType != null && i >= tupleType.ElementTypes.Count)
                        return tupleType.RestElementType;
                    if (i < 0 || (tupleType.MaxLength != null && i >= tupleType.MaxLength))
                        throw new TypeCheckException($" Tuple index {i} is out of bounds.", tsCode: "TS2493");
                }
                // Dynamic index -> union of all possible types
                return WithUncheckedUndefined(ComputeTupleElementUnion(tupleType));
            }

            if (objType is TypeInfo.Array arrayType)
            {
                return WithUncheckedUndefined(arrayType.ElementType);
            }

            // String indexed by number returns a string (single character, or undefined at runtime).
            if (objType is TypeInfo.String or TypeInfo.StringLiteral)
            {
                return WithUncheckedUndefined(TypeInfo.String.Shared);
            }

            // Numeric and BigInt typed arrays retain their respective element kinds.
            if (objType is TypeInfo.TypedArray typedArray)
            {
                // The checked element kind does not prove a present runtime index.
                // Keep this negative representation fact available to argument flow.
                _typeMap.MarkUndefinedReachableReturn(getIndex);
                // A checked BigInt element can still be the missing-index sentinel.
                if (HasBigIntElements(typedArray)) _typeMap.MarkRawNumericResult(getIndex);
                return WithUncheckedUndefined(TypedArrayElementType(typedArray));
            }

            // Buffer index access returns number (Buffer is a Uint8Array subclass)
            if (objType is TypeInfo.Buffer)
            {
                return WithUncheckedUndefined(new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER));
            }

            // Number index signature on interface/record
            if (objType is TypeInfo.Interface itf3 && itf3.NumberIndexType != null)
                return WithUncheckedUndefined(itf3.NumberIndexType);
            if (objType is TypeInfo.Interface itfNumString && itfNumString.StringIndexType != null)
                return WithUncheckedUndefined(itfNumString.StringIndexType);
            if (objType is TypeInfo.Record rec3 && rec3.NumberIndexType != null)
                return WithUncheckedUndefined(rec3.NumberIndexType);
            if (objType is TypeInfo.Record recNumString && recNumString.StringIndexType != null)
                return WithUncheckedUndefined(recNumString.StringIndexType);
            // A class with only a string index signature still accepts numeric keys (number keys
            // are a subset of string keys), matching TypeScript.
            if (GetClassIndexType(objType, TokenType.TYPE_NUMBER) is { } clsNum)
                return WithUncheckedUndefined(clsNum);
            if (GetClassIndexType(objType, TokenType.TYPE_STRING) is { } clsNumStr)
                return WithUncheckedUndefined(clsNumStr);
        }

        // Handle symbol index (Symbol and UniqueSymbol both qualify)
        if (indexType is TypeInfo.Symbol or TypeInfo.UniqueSymbol)
        {
            if (GetBoundSymbolMember(objType, getIndex.Index, indexType) is { } field)
                return field;

            string? wellKnownName = TryGetWellKnownSymbolMemberName(getIndex.Index);
            if (wellKnownName == "@@hasInstance" &&
                GetFunctionHasInstanceReadType(objType, getIndex.Index) is { } inheritedFunctionMember)
                return inheritedFunctionMember;

            // A well-known symbol (`Symbol.iterator`, ...) that the object type models as a distinct
            // named member (canonical "@@name" — see CheckObject/TryGetWellKnownSymbolMemberName)
            // resolves to THAT member's own type, not the merged symbol index signature — which
            // would lose per-symbol precision when an object defines several distinct well-known
            // symbol members (#99 Cluster B).
            if (wellKnownName is not null &&
                GetSymbolIndexedMemberType(objType, wellKnownName) is { } wellKnownType)
                return wellKnownType;

            if (objType is TypeInfo.Interface itf4 && itf4.SymbolIndexType != null)
                return WithUncheckedUndefined(itf4.SymbolIndexType);
            if (objType is TypeInfo.Record rec4 && rec4.SymbolIndexType != null)
                return WithUncheckedUndefined(rec4.SymbolIndexType);
            if (GetClassIndexType(objType, TokenType.TYPE_SYMBOL) is { } clsSym)
                return WithUncheckedUndefined(clsSym);

            // A class instance does not inherit the Function prototype's intrinsic.
            // Actual instance members and explicit Symbol index signatures still win.
            if (wellKnownName == "@@hasInstance" && objType is TypeInfo.Instance)
                throw new TypeCheckException($" Index type '{indexType}' is not valid for indexing '{objType}'.", tsCode: "TS7053");

            // Well-known symbols (Symbol.iterator/species/toStringTag/match/...) are
            // present on essentially every object type. SharpTS models them loosely,
            // so a symbol index on any object-like value resolves to `any` — this
            // already covered Record/Interface/Instance; extend it to the built-in
            // reference types (SharedArrayBuffer[Symbol.species], typed arrays, Map,
            // Promise, ...) which otherwise fell through to a spurious TS7053.
            if (IsSymbolIndexableObject(objType))
                return TypeInfo.Any.Shared;
        }

        // Valid canonical string keys have already retained the array element
        // type above. Other string keys remain rejected with the array diagnostic.
        if (objType is TypeInfo.Array && IsString(indexType))
            throw new TypeCheckException(
                "Element implicitly has an 'any' type because index expression is not of type 'number'.",
                TryGetExprLine(getIndex.Index) ?? TryGetExprLine(getIndex.Object), tsCode: "TS7015");

        throw new TypeCheckException($" Index type '{indexType}' is not valid for indexing '{objType}'.", tsCode: "TS7053");
    }

    private BindingSymbol? GetSymbolKeyBinding(Token? name, TypeInfo type) => type switch
    {
        TypeInfo.UniqueSymbol unique => unique.DeclarationBinding,
        TypeInfo.Symbol when name != null &&
            _environment.GetValueBinding(name.Lexeme) is { } binding && _typeMap.IsConstBinding(binding) => binding,
        _ => null
    };

    private TypeInfo? GetBoundSymbolMember(TypeInfo receiver, Expr syntax, TypeInfo index) =>
        receiver is TypeInfo.Record { SymbolFields: { } symbols } &&
        GetSymbolKeyBinding((syntax as Expr.Variable)?.Name, index) is { } binding
            ? symbols.GetValueOrDefault(binding) : null;

    private TypeInfo? GetSymbolIndexedMemberType(TypeInfo receiver, string name)
    {
        if (receiver is not (TypeInfo.Class or TypeInfo.GenericClass or
            TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass }))
            return GetMemberType(receiver, name);

        TypeInfo? current = receiver;
        for (int depth = 0; current is not null && depth < 256; depth++, current = GetSuperclass(current))
            if ((GetStaticMethods(current)?.GetValueOrDefault(name)
                ?? GetStaticProperties(current)?.GetValueOrDefault(name)) is { } member)
                return member;
        return null;
    }

    private TypeInfo? ReadArraySubclassIndex(TypeInfo receiver, TypeInfo index, Expr.GetIndex syntax)
    {
        var keys = (index as TypeInfo.Union)?.FlattenedTypes;
        if (receiver is not TypeInfo.Instance instance ||
            (keys is null && !IsNumericConstructorIndex(index)) ||
            !TryGetBuiltInArraySubclassElement(instance, out var elementType))
            return null;

        TypeInfo indexedElement = WithUncheckedUndefined(GetClassIndexType(instance, TokenType.TYPE_NUMBER)
            ?? GetClassIndexType(instance, TokenType.TYPE_STRING) ?? elementType);
        if (keys is null) return indexedElement;

        List<TypeInfo> members = [];
        foreach (var key in keys)
        {
            if (TryReadKnownIndexedInstanceMember(instance, key, syntax) is { } member)
                members.Add(member);
            else if (IsNumericConstructorIndex(key))
                members.Add(indexedElement);
            else if (key is TypeInfo.StringLiteral text &&
                GetMemberType(new TypeInfo.Array(elementType), text.Value) is { } arrayMember)
                members.Add(arrayMember);
            else if (IsStringOrNumberIndexDomain(key) && ReadStringIndexOf(instance) is { } stringIndex)
                members.Add(WithUncheckedUndefined(stringIndex));
            else if (IsString(key))
                throw new TypeCheckException(
                    "Element implicitly has an 'any' type because index expression is not of type 'number'.",
                    TryGetExprLine(syntax.Index) ?? TryGetExprLine(syntax.Object), tsCode: "TS7015");
            else
                return null;
        }
        return members.Count == 0 ? null : CollapseOrCreateUnion(members
            .Distinct(TypeInfoEqualityComparer.Instance).ToList());
    }

    private bool TryGetBuiltInArraySubclassElement(
        TypeInfo.Instance instance, out TypeInfo elementType)
    {
        TypeInfo? current = instance.ResolvedClassType;
        Dictionary<string, TypeInfo> substitutions = [];
        for (int guard = 0; current is not null && guard < 64; guard++)
        {
            substitutions = ComposeInheritedFieldSubstitutions(current, substitutions);
            if (current is TypeInfo.MutableClass { IsBuiltInArraySuperclass: true } arrayBase)
            {
                elementType = SubstituteConstructorMember(GetArrayPlaceholderElement(arrayBase), substitutions);
                return true;
            }
            current = GetSuperclass(current);
        }
        elementType = null!;
        return false;
    }

    private static TypeInfo GetArrayPlaceholderElement(TypeInfo.MutableClass arrayBase) =>
        arrayBase.Methods.GetValueOrDefault("@@iterator") is
            TypeInfo.Function { ReturnType: TypeInfo.Iterator iterator }
            ? iterator.ElementType : TypeInfo.Any.Shared;

    private static bool ContainsGlobalThisType(TypeInfo type) =>
        type is TypeInfo.Interface { IsGlobalThisObject: true } ||
        type is TypeInfo.Intersection intersection &&
            intersection.FlattenedTypes.Any(ContainsGlobalThisType);

    /// <summary>
    /// Object-like types on which a well-known-symbol index (<c>x[Symbol.iterator]</c>,
    /// <c>x[Symbol.species]</c>, ...) is permitted and resolves to <c>any</c>. Covers the
    /// structural object types plus the built-in reference types; excludes primitives,
    /// <c>null</c>/<c>undefined</c>, and unmodeled types (which keep their TS7053).
    /// </summary>
    private static bool IsSymbolIndexableObject(TypeInfo t) => t is
        TypeInfo.Record or TypeInfo.Interface or TypeInfo.Instance or TypeInfo.Object or
        TypeInfo.Array or TypeInfo.Tuple or TypeInfo.Function or TypeInfo.RegExp or
        TypeInfo.Map or TypeInfo.Set or TypeInfo.WeakMap or TypeInfo.WeakSet or
        TypeInfo.Promise or TypeInfo.Date or TypeInfo.Error or TypeInfo.Buffer or
        TypeInfo.SharedArrayBuffer or TypeInfo.ArrayBuffer or TypeInfo.DataView or
        TypeInfo.TypedArray;

    /// <summary>
    /// Returns the value type of a class's index signature for the given key type, or null if the
    /// type is not a class (or has no such index signature). Constructor types use the
    /// static facet; a <see cref="TypeInfo.Instance"/> uses its instance facet.
    /// </summary>
    private TypeInfo? GetClassIndexType(TypeInfo objType, TokenType keyType)
    {
        if (objType is TypeInfo.Class or TypeInfo.GenericClass or
            TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass })
            return GetConstructorIndexType(objType, keyType);
        if (objType is not TypeInfo.Instance instance) return null;
        TryGetOrdinaryConstructorHierarchy(instance.ResolvedClassType, out var levels);
        foreach (var level in levels)
        {
            var index = keyType switch
            {
                TokenType.TYPE_STRING => level.Core.StringIndexType,
                TokenType.TYPE_NUMBER => level.Core.NumberIndexType,
                TokenType.TYPE_SYMBOL => level.Core.SymbolIndexType,
                _ => null
            };
            if (index is not null) return SubstituteConstructorMember(index, level.Substitutions);
        }
        return null;
    }

    private static TypeInfo? GetConstructorIndexType(TypeInfo constructor, TokenType keyType)
    {
        if (constructor is not (TypeInfo.Class or TypeInfo.GenericClass or
            TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass }))
            return null;

        static TypeInfo? ReadIndex(ClassMetadataCore core, TokenType keyType) => keyType switch
        {
            TokenType.TYPE_STRING => core.StaticStringIndexType,
            TokenType.TYPE_NUMBER => core.StaticNumberIndexType,
            TokenType.TYPE_SYMBOL => core.StaticSymbolIndexType,
            _ => null,
        };
        TypeInfo? current = constructor;
        for (int depth = 0; current is not null && depth < 256; depth++, current = GetSuperclass(current))
            if (ClassInfoAccessor.Get(current, c => ReadIndex(c.Core, keyType),
                    gc => ReadIndex(gc.Core, keyType)) is { } indexType)
                return indexType;
        return null;
    }

    private bool IsNumericConstructorIndex(TypeInfo indexType) =>
        IsNumber(indexType) || indexType is TypeInfo.NumberLiteral ||
        indexType is TypeInfo.StringLiteral literal &&
        Runtime.PropertyKeyConverter.TryParseCanonicalNumericKey(literal.Value, out _);

    private TypeInfo? ReadEnumIndex(TypeInfo.Enum enumType, TypeInfo indexType, Expr index)
    {
        if (indexType is TypeInfo.Union union)
        {
            List<TypeInfo> memberTypes = [];
            foreach (var key in union.FlattenedTypes)
            {
                if (ReadEnumIndex(enumType, key, index) is not { } member) return null;
                memberTypes.Add(member);
            }
            return CollapseOrCreateUnion(memberTypes);
        }

        if (indexType is TypeInfo.StringLiteral text)
        {
            if (enumType.IsConst && index is not Expr.Literal { Value: string }) return null;
            if (GetEnumMemberType(enumType, text.Value) is { } member) return member;
            // Numeric reverse entries have the exact spelling of the number's
            // property key, including negative and fractional values.
            return !enumType.IsConst && !enumType.IsScalar && enumType.Kind != EnumKind.String && IsNumericConstructorIndex(indexType)
                ? WithUncheckedUndefined(TypeInfo.String.Shared) : null;
        }
        if (!IsNumber(indexType) && indexType is not TypeInfo.NumberLiteral) return null;
        if (enumType.IsConst)
            throw new TypeCheckException($" A const enum member can only be accessed using its name, not by index. Cannot use reverse mapping on const enum '{enumType.Name}'.", tsCode: "TS2476");
        if (enumType.Kind == EnumKind.String)
            throw new TypeCheckException($" Reverse mapping is not supported for string enum '{enumType.Name}'.", tsCode: "TS2476");
        return WithUncheckedUndefined(TypeInfo.String.Shared);
    }

    private bool TryEvaluateConcreteKeyOfDomain(TypeInfo.KeyOf keyOf, out TypeInfo domain)
    {
        domain = EvaluateKeyOf(keyOf.SourceType);
        // An open domain can contain both keyof T and known keys. Neither form
        // proves a finite selection while the original parameter stays symbolic.
        return !ContainsKeyOfDomain(domain);
    }

    private void EnsureWritableInterfaceIndex(TypeInfo receiver, TypeInfo index, Expr syntax)
    {
        receiver = DeclaredTypedArrayReceiver(receiver);
        if (receiver is TypeInfo.InstantiatedGeneric generic && FlattenInstantiatedInterface(generic) is { } flattened)
            receiver = flattened;
        if (receiver is TypeInfo.Union union)
        {
            foreach (var member in union.FlattenedTypes) EnsureWritableInterfaceIndex(member, index, syntax);
            return;
        }
        // A named symbol member can be readonly without a readonly index
        // signature, as in AbstractModuleSource[Symbol.toStringTag].
        if (receiver is not TypeInfo.Interface itf ||
            !(itf.ReadonlyNumberIndex || itf.ReadonlyStringIndex || itf.ReadonlySymbolIndex ||
              index is TypeInfo.Symbol or TypeInfo.UniqueSymbol)) return;
        // Generic numeric/symbol and composite domains retain TypeScript's admission
        // behavior. A string-only signature also governs a string/number generic key.
        if (index is TypeInfo.TypeParameter parameter)
        {
            if (itf.ReadonlyStringIndex && parameter.Constraint is { } constraint &&
                (IsString(constraint) || constraint is TypeInfo.StringLiteral ||
                 itf.NumberIndexType is null && (IsNumber(constraint) || constraint is TypeInfo.NumberLiteral)))
                EnsureWritableInterfaceIndex(itf, constraint, syntax);
            return;
        }
        if (index is TypeInfo.Union keys)
        {
            foreach (var key in keys.FlattenedTypes) EnsureWritableInterfaceIndex(itf, key, syntax);
            return;
        }
        if (index is TypeInfo.KeyOf keyOf)
        {
            if (TryEvaluateConcreteKeyOfDomain(keyOf, out var evaluated))
                EnsureWritableInterfaceIndex(itf, evaluated, syntax);
            return;
        }
        // A concrete named declaration takes precedence over an index signature and
        // carries its own readonly modifier, independently of the remaining numeric slots.
        if (TryGetLiteralPropertyKeys(index, out var names) && GetMemberType(itf, names[0]) is not null) return;
        string? symbolName = index is TypeInfo.UniqueSymbol { DeclarationBinding: { } declaration }
            ? InterfaceSymbolMembers(itf).GetValueOrDefault(declaration) : null;
        symbolName ??= TryGetWellKnownSymbolMemberName(syntax);
        if (symbolName is not null && GetMemberType(itf, symbolName) is not null)
        {
            if (itf.IsMemberReadonly(symbolName))
                throw new TypeCheckException($"Cannot assign to '{symbolName}' because it is a read-only property.",
                    TryGetExprLine(syntax), tsCode: "TS2540");
            return;
        }
        bool readOnly = index is TypeInfo.Any ? itf.ReadonlyStringIndex || itf.ReadonlySymbolIndex
            : index is TypeInfo.Symbol or TypeInfo.UniqueSymbol ? itf.ReadonlySymbolIndex
            : IsNumericConstructorIndex(index) ? itf.NumberIndexType is not null
                ? itf.ReadonlyNumberIndex : itf.ReadonlyStringIndex
            : IsString(index) || index is TypeInfo.StringLiteral ? itf.ReadonlyStringIndex
            : false;
        if (!readOnly) return;
        throw new TypeCheckException($" Index signature in type '{itf}' only permits reading.",
            TryGetExprLine(syntax), tsCode: "TS2542");
    }

    private void EnsureWritableClassIndex(TypeInfo receiver, TypeInfo index, Expr syntax)
    {
        if (receiver is TypeInfo.Union union)
        {
            foreach (var member in union.FlattenedTypes) EnsureWritableClassIndex(member, index, syntax);
            return;
        }
        if (receiver is TypeInfo.TypeParameter { Constraint: { } constraint })
        {
            EnsureWritableClassIndex(constraint, index, syntax);
            return;
        }
        if (index is TypeInfo.Union keyUnion && TryGetLiteralPropertyKeys(index, out _))
        {
            foreach (var key in keyUnion.FlattenedTypes) EnsureWritableClassIndex(receiver, key, syntax);
            return;
        }
        // Both dot and bracket writes (including updates) pass through here.
        if (receiver is TypeInfo.Array { IsReadonly: true } or TypeInfo.Tuple { IsReadonly: true } && IsArrayLengthKey(index))
            throw new TypeCheckException("Cannot assign to 'length' because it is a read-only property.",
                TryGetExprLine(syntax) ?? _currentStatementLine, tsCode: "TS2540");
        if (receiver is not TypeInfo.Instance && receiver is not (TypeInfo.Class or TypeInfo.GenericClass or
            TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass })) return;
        bool isStatic = receiver is not TypeInfo.Instance;
        TypeInfo owner = receiver is TypeInfo.Instance instance ? instance.ResolvedClassType : receiver;
        string? name = GetLiteralPropertyKey(index);
        List<ClassMetadataCore> levels = [];
        HashSet<TypeInfo> visited = new(ReferenceEqualityComparer.Instance);
        for (TypeInfo? current = owner; current is not null && visited.Add(current); current = GetSuperclass(current))
        {
            if (current is TypeInfo.MutableClass mutable) current = mutable.Freeze();
            if (ClassInfoAccessor.Get(current, c => c.Core, gc => gc.Core) is not { } core) break;
            levels.Add(core);
            if (name is not null && (isStatic
                ? core.StaticMethods.ContainsKey(name) || core.StaticProperties.ContainsKey(name)
                : core.Methods.ContainsKey(name) || core.FieldTypes.ContainsKey(name) || core.Getters.ContainsKey(name) || core.Setters.ContainsKey(name)))
            {
                if (isStatic && core.StaticReadonlyFields?.Contains(name) == true)
                    throw new TypeCheckException($"Cannot assign to '{name}' because it is a read-only property.",
                        TryGetExprLine(syntax), tsCode: "TS2540");
                return;
            }
        }
        TokenType[] kinds = index is TypeInfo.Symbol or TypeInfo.UniqueSymbol ? [TokenType.TYPE_SYMBOL]
            : IsNumber(index) || index is TypeInfo.NumberLiteral || IsNumericConstructorIndex(index)
                ? [TokenType.TYPE_NUMBER, TokenType.TYPE_STRING] : [TokenType.TYPE_STRING];
        foreach (var kind in kinds)
            foreach (var core in levels)
            {
                TypeInfo? value = (isStatic, kind) switch
                {
                    (true, TokenType.TYPE_STRING) => core.StaticStringIndexType,
                    (true, TokenType.TYPE_NUMBER) => core.StaticNumberIndexType,
                    (true, _) => core.StaticSymbolIndexType,
                    (false, TokenType.TYPE_STRING) => core.StringIndexType,
                    (false, TokenType.TYPE_NUMBER) => core.NumberIndexType,
                    _ => core.SymbolIndexType
                };
                if (value is null) continue;
                if (core.ReadonlyIndexes?.Contains((isStatic, kind)) == true)
                    throw new TypeCheckException($"Index signature in type '{receiver}' only permits reading.",
                        TryGetExprLine(syntax) ?? _currentStatementLine, tsCode: "TS2542");
                return;
            }
    }

    private static bool IsArrayLengthKey(TypeInfo key) =>
        key is TypeInfo.StringLiteral { Value: "length" } or
            TypeInfo.TypeParameter { Constraint: TypeInfo.StringLiteral { Value: "length" } };

    private TypeInfo CheckArrayLengthValue(TypeInfo valueType)
    {
        if (!IsCompatible(TypeInfo.Primitive.Number, valueType))
            throw new TypeCheckException($" Cannot assign '{valueType}' to array 'length' (expected number).", tsCode: "TS2322");
        return valueType;
    }

    // A single known property on a union accepts the union of its write
    // types. Every constituent must still expose a writable property.
    private bool TryCheckArrayLengthAliasWrite(TypeInfo receiver, TypeInfo value, Expr.SetIndex write)
    {
        static TypeInfo Constraint(TypeInfo type) =>
            type is TypeInfo.TypeParameter parameter ? ApparentTypeOf(parameter) ?? type : type;

        receiver = Constraint(receiver);
        if (receiver is TypeInfo.Array)
        {
            CheckArrayLengthValue(value);
            return true;
        }
        if (receiver is not TypeInfo.Union union ||
            !union.FlattenedTypes.Any(member => Constraint(member) is TypeInfo.Array))
            return false;

        var name = new Token(TokenType.IDENTIFIER, "length", null, TryGetExprLine(write.Index) ?? _currentStatementLine ?? 0);
        TypeInfo target = TypeInfo.Primitive.Number;
        foreach (var member in union.FlattenedTypes)
        {
            var type = Constraint(member);
            // Array readonly checks ran in EnsureWritableClassIndex. Tuple
            // lengths already fit the number contributed by the array.
            if (type is TypeInfo.Array or TypeInfo.Tuple) continue;
            var slot = IntersectionWriteMemberOf(type, name, enforceAccessibility: false,
                new HashSet<TypeInfo>(ReferenceEqualityComparer.Instance));
            if (slot == null)
                throw new TypeCheckException($" Property 'length' does not exist on type '{member}'.", name.Line, tsCode: "TS7053");
            if (slot.Readonly)
                throw new TypeCheckException("Cannot assign to 'length' because it is a read-only property.", name.Line, tsCode: "TS2540");
            target = CreateUnion(target, slot.Type);
        }
        if (!IsCompatible(target, value))
            throw new TypeCheckException($" Cannot assign '{value}' to property 'length' of type '{target}'.",
                TryGetExprLine(write.Value), tsCode: "TS2322");
        return true;
    }

    // Return the read type for logical assignments. Plain assignments keep the RHS type.
    private TypeInfo? CheckArrayLengthIndexWrite(TypeInfo receiver, TypeInfo key, TypeInfo value)
    {
        if (receiver is not TypeInfo.Array array) return null;
        if (IsArrayLengthKey(key))
        {
            CheckArrayLengthValue(value);
            return TypeInfo.Primitive.Number;
        }
        // A key such as "length" | "0" can write either slot. Its value
        // must be valid for both, even if the element type accepts it.
        if (key is not TypeInfo.Union || !TryGetLiteralPropertyKeys(key, out var keys) || !keys.Contains("length"))
            return null;
        if (keys.Any(k => k != "length" && !Runtime.Types.PropertySemantics.TryGetArrayIndex(k, out _)))
            throw new TypeCheckException($" Index type '{key}' is not valid for assigning to '{array}'.", tsCode: "TS7015");
        CheckArrayLengthValue(value);
        if (!IsCompatible(array.ElementType, value))
            throw new TypeCheckException($" Cannot assign '{value}' through index type '{key}'.", tsCode: "TS2322");
        return CreateUnion(TypeInfo.Primitive.Number, WithUncheckedUndefined(array.ElementType));
    }

    private TypeInfo CheckSetIndex(Expr.SetIndex setIndex)
    {
        TypeInfo objType = DeclaredTypedArrayReceiver(CheckExpr(setIndex.Object));
        TypeInfo indexType = CheckExpr(setIndex.Index);
        if (objType is TypeInfo.Class or TypeInfo.GenericClass or
                TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass } &&
            TryGetLiteralPropertyKeys(indexType, out var staticKeys) && staticKeys.Count == 1 &&
            GetSymbolIndexedMemberType(objType, staticKeys[0]) is not null)
        {
            var name = new Token(TokenType.IDENTIFIER, staticKeys[0], null,
                TryGetExprLine(setIndex.Index) ?? _currentStatementLine ?? 0);
            TypeInfo staticWriteType = CheckSetCore(new Expr.Set(setIndex.Object, name, setIndex.Value), objType, isLiteralIndex: true);
            // Numeric reads use element paths, while CheckSetCore invalidates
            // property paths. Keep the old narrowing available to the RHS first.
            if (ExtractNarrowingPath(new Expr.GetIndex(setIndex.Object, setIndex.Index)) is Narrowing.NarrowingPath.ElementAccess element)
                InvalidateNarrowingsFor(element);
            return staticWriteType;
        }

        TypeInfo? intersectionWriteContext = null;
        if (objType is TypeInfo.Intersection intersection && TryGetLiteralPropertyKeys(indexType, out var writeKeys))
        {
            var target = IntersectionWriteTarget(intersection, writeKeys,
                TryGetExprLine(setIndex.Index) ?? TryGetExprLine(setIndex.Object) ?? _currentStatementLine ?? 0,
                enforceAccessibility: false, missingCode: "TS7053");
            objType = target;
            intersectionWriteContext = SimplifyIntersection(target.Fields.Values.Distinct(TypeInfoEqualityComparer.Instance).ToList());
        }
        TypeInfo valueType = intersectionWriteContext is null
            ? CheckExpr(setIndex.Value) : CheckExprWithContext(setIndex.Value, intersectionWriteContext);

        // Same enum-index widening as CheckGetIndex: `x[E.A] = v` uses the enum's key kind.
        if (indexType is TypeInfo.Enum indexEnum)
        {
            indexType = indexEnum.Kind == EnumKind.String
                ? TypeInfo.String.Shared
                : TypeInfo.Primitive.Number;
        }

        // Invalidate any narrowings affected by this index assignment
        var basePath = ExtractNarrowingPath(setIndex.Object);
        if (basePath != null)
        {
            Narrowing.NarrowingPath? assignedPath = null;

            // For numeric literal index (tuple/array access), create ElementAccess path
            if (setIndex.Index is Expr.Literal { Value: double d } && d == Math.Floor(d) && d >= 0)
            {
                assignedPath = new Narrowing.NarrowingPath.ElementAccess(basePath, (int)d);
            }
            // For string literal index, treat as property access
            else if (setIndex.Index is Expr.Literal { Value: string propName })
            {
                assignedPath = new Narrowing.NarrowingPath.PropertyAccess(basePath, propName);
            }
            else
            {
                // For computed index, conservatively invalidate the entire object's narrowings
                assignedPath = basePath;
            }

            InvalidateNarrowingsFor(assignedPath);
        }

        // Allow setting on 'any' type
        if (objType is TypeInfo.Any)
        {
            return valueType;
        }

        // Follow recursive aliases and resolved conditional branches until the writable
        // container shape is exposed. DeepReadonly<T> commonly expands alias -> conditional ->
        // alias before reaching ReadonlyArray<T>; stopping after the first alias silently made
        // those writes permissive while the matching read path could see the array shape.
        for (int guard = 0; guard < 16; guard++)
        {
            TypeInfo next = objType switch
            {
                TypeInfo.RecursiveTypeAlias recursive => ExpandRecursiveTypeAlias(recursive),
                TypeInfo.ConditionalType conditional => EvaluateConditionalType(conditional),
                _ => objType,
            };
            if (ReferenceEquals(next, objType) || TypeInfoEqualityComparer.Instance.Equals(next, objType))
                break;
            objType = next;
        }
        objType = ResolveMappedTypeForAccess(objType);
        EnsureWritableClassIndex(objType, indexType, setIndex.Index);


        // A deferred mapped type is writable by a key from its mapped domain. Project the
        // corresponding value slot directly, just as CheckGetIndex does for reads.
        if (objType is TypeInfo.MappedType deferredMapped &&
            (TypeInfoEqualityComparer.Instance.Equals(indexType, deferredMapped.Constraint) ||
             IsCompatible(deferredMapped.Constraint, indexType)))
        {
            if (deferredMapped.Modifiers.HasFlag(MappedTypeModifiers.AddReadonly))
                throw new TypeCheckException(
                    $" Index signature in type '{objType}' only permits reading.",
                    TryGetExprLine(setIndex.Index),
                    tsCode: "TS2542");

            var mappedSubs = new Dictionary<string, TypeInfo>
            {
                [deferredMapped.ParameterName] = indexType,
            };
            TypeInfo mappedValue = ResolveIndexedAccessTypes(
                Substitute(deferredMapped.ValueType, mappedSubs),
                mappedSubs);
            if (!IsCompatible(mappedValue, valueType))
                throw new TypeCheckException(
                    $" Cannot assign '{valueType}' to mapped property type '{mappedValue}'.",
                    TryGetExprLine(setIndex.Value),
                    tsCode: "TS2322");
            return valueType;
        }

        if (objType is TypeInfo.InstantiatedGeneric igSet &&
            FlattenInstantiatedInterface(igSet) is { } flatSet)
        {
            objType = flatSet;
        }

        // Reject a readonly slot before the generic index-signature write helper can
        // accept its value type. Read and write signatures share the same value type; mutability
        // is independent metadata and therefore must be checked first.
        EnsureWritableInterfaceIndex(objType, indexType, setIndex.Index);

        if (objType is TypeInfo.TypeParameter or TypeInfo.Union && IsArrayLengthKey(indexType) &&
            TryCheckArrayLengthAliasWrite(objType, valueType, setIndex))
            return valueType;

        // Writes through a type parameter are deliberately stricter than reads. Even when the
        // constraint makes a key readable, an instantiation can narrow the selected property's
        // type. TypeScript reports TS2322 for a key tied to T, TS2862 for a generic-only-read
        // readonly constraint, and TS7053 only when the key is not in the constraint's domain.
        if (objType is TypeInfo.TypeParameter writeTp)
        {
            if (valueType is TypeInfo.IndexedAccess sourceAccess &&
                sourceAccess.ObjectType is TypeInfo.TypeParameter sourceObject &&
                sourceObject.Name == writeTp.Name)
            {
                return valueType;
            }

            bool tiedToObject = IndexDomainReferencesTypeParameter(indexType, writeTp);
            TypeInfo? apparent = writeTp.Constraint is { } rawConstraint
                ? ResolveMappedTypeForAccess(rawConstraint)
                : null;
            bool validForConstraint = tiedToObject ||
                apparent is not null && CanIndexType(apparent, indexType);

            bool readonlyConstraint = apparent switch
            {
                TypeInfo.Record { IsReadonly: true } => true,
                TypeInfo.Array { IsReadonly: true } => true,
                TypeInfo.Tuple { IsReadonly: true } => true,
                TypeInfo.Interface i when i.ReadonlyNumberIndex || i.ReadonlyStringIndex || i.ReadonlySymbolIndex ||
                    i.GetAllMembers().Any(member => i.IsMemberReadonly(member.Key)) => true,
                _ => writeTp.Constraint is TypeInfo.MappedType m &&
                    m.Modifiers.HasFlag(MappedTypeModifiers.AddReadonly),
            };

            if (readonlyConstraint && !tiedToObject && IsPropertyKeyDomain(indexType))
                throw new TypeCheckException(
                    $" Type '{writeTp.Name}' is generic and can only be indexed for reading.",
                    TryGetExprLine(setIndex.Index),
                    tsCode: "TS2862");

            if (!validForConstraint)
                throw new TypeCheckException(
                    $" Type '{indexType}' cannot be used to index type '{writeTp.Name}'.",
                    TryGetExprLine(setIndex.Index),
                    tsCode: "TS7053");

            string code = readonlyConstraint && !tiedToObject ? "TS2862" : "TS2322";
            throw new TypeCheckException(
                $" Type '{valueType}' is not assignable through generic index '{indexType}'.",
                TryGetExprLine(setIndex.Value),
                tsCode: code);
        }

        if (indexType is TypeInfo.TypeParameter {
                Constraint: TypeInfo.KeyOf keyOfSource } &&
            (valueType is TypeInfo.Any ||
             valueType is TypeInfo.IndexedAccess sourceSlot &&
             TypeInfoEqualityComparer.Instance.Equals(sourceSlot.IndexType, indexType)) &&
            (keyOfSource.SourceType is TypeInfo.TypeParameter { Name: "this" } ||
             TypeInfoEqualityComparer.Instance.Equals(keyOfSource.SourceType, objType) ||
             IsCompatible(keyOfSource.SourceType, objType) ||
             IsCompatible(objType, keyOfSource.SourceType)))
            return valueType;

        // A write through a known literal-key domain must be valid for every property that the
        // key may select. Reads use a union of the property types; writes use their intersection,
        // represented here by checking the assigned value against each candidate slot.
        if (TryGetLiteralPropertyKeys(indexType, out var literalKeys) &&
            objType is TypeInfo.Record or TypeInfo.Interface)
        {
            List<TypeInfo> propertyTypes = [];
            foreach (string key in literalKeys)
            {
                if (objType is TypeInfo.Record recordTarget && recordTarget.IsFieldReadonly(key))
                    throw new TypeCheckException($"Cannot assign to '{key}' because it is a read-only property.",
                        TryGetExprLine(setIndex.Index), tsCode: "TS2540");
                if (objType is TypeInfo.Interface interfaceTarget && interfaceTarget.IsMemberReadonly(key))
                    throw new TypeCheckException($"Cannot assign to '{key}' because it is a read-only property.",
                        TryGetExprLine(setIndex.Index), tsCode: "TS2540");
                if (GetMemberType(objType, key) is not { } propertyType)
                {
                    propertyTypes.Clear();
                    break;
                }
                propertyTypes.Add(OptionalPropertyWriteType(propertyType,
                    GetMemberTypeWithOptionality(objType, key)?.IsOptional == true));
            }
            if (propertyTypes.Count > 0)
            {
                if (!propertyTypes.All(propertyType => IsCompatible(propertyType, valueType)))
                    throw new TypeCheckException(
                        $" Cannot assign '{valueType}' through index type '{indexType}'.",
                        TryGetExprLine(setIndex.Value),
                        tsCode: "TS2322");
                return valueType;
            }
        }

        if (GetBoundSymbolMember(objType, setIndex.Index, indexType) is { } symbolType)
        {
            if (objType is TypeInfo.Record { IsReadonly: true })
                throw new TypeCheckException("Cannot assign to a read-only property.",
                    TryGetExprLine(setIndex.Index), tsCode: "TS2540");
            if (!IsCompatible(symbolType, valueType))
                throw new TypeCheckException($" Cannot assign '{valueType}' to symbol property of type '{symbolType}'.",
                    line: TryGetExprLine(setIndex.Value), tsCode: "TS2322");
            return valueType;
        }

        // Index-signature objects also accept composite key domains such as `keyof Dict` and a
        // type parameter constrained to that domain. Validate every possible key kind against
        // the corresponding signature and every resulting slot against the assigned value.
        if (TryGetIndexSignatureWriteTypes(objType, indexType, out var signatureTypes))
        {
            if (!signatureTypes.All(signatureType => IsCompatible(signatureType, valueType)))
                throw new TypeCheckException(
                    $" Cannot assign '{valueType}' through index type '{indexType}'.",
                    TryGetExprLine(setIndex.Value),
                    tsCode: "TS2322");
            return valueType;
        }

        // Handle Union types - verify assignment is valid for all union members
        if (objType is TypeInfo.Union union)
        {
            // Typed-array unions expose the union of their numeric element
            // types, as in TypeScript's number | bigint index signature.
            if (IsNumericConstructorIndex(indexType)
                && union.FlattenedTypes.Count > 0
                && union.FlattenedTypes.All(member => member is TypeInfo.TypedArray))
            {
                bool acceptsNumber = union.FlattenedTypes.Any(member => !HasBigIntElements((TypeInfo.TypedArray)member));
                bool acceptsBigInt = union.FlattenedTypes.Any(member => HasBigIntElements((TypeInfo.TypedArray)member));
                if (!IsTypeOfKind(valueType, type =>
                    (acceptsNumber && (type is TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral))
                    || (acceptsBigInt && (type is TypeInfo.BigInt or TypeInfo.BigIntLiteral))))
                    throw new TypeCheckException($" Cannot assign '{valueType}' to indexed union '{objType}'.", tsCode: "TS2322");
                return valueType;
            }

            foreach (var member in union.FlattenedTypes)
            {
                // Verify the index is valid for each member
                var memberIndexResult = CheckSetIndexOnType(member, indexType, valueType, setIndex);
                if (memberIndexResult == null)
                {
                    throw new TypeCheckException($" Index type '{indexType}' is not valid for assigning to member '{member}' of union type.", tsCode: "TS7053");
                }
            }
            return valueType;
        }

        // Allow setting with 'any' type key
        if (indexType is TypeInfo.Any)
        {
            return valueType;
        }

        if (IsNumericConstructorIndex(indexType) &&
            GetConstructorIndexType(objType, TokenType.TYPE_NUMBER) is { } constructorNumberIndex)
        {
            if (!IsCompatible(constructorNumberIndex, valueType))
                throw new TypeCheckException($" Cannot assign '{valueType}' to number index signature type '{constructorNumberIndex}'.", tsCode: "TS2322");
            return valueType;
        }

        if (CheckArrayLengthIndexWrite(objType, indexType, valueType) is not null ||
            TryCheckArraySubclassIndexWrite(objType, indexType, valueType, setIndex))
            return valueType;

        // Handle string index on objects/interfaces
        if (IsString(indexType) || indexType is TypeInfo.StringLiteral)
        {
            // Check if value is compatible with string index signature
            if (objType is TypeInfo.Interface itf && itf.StringIndexType != null)
            {
                if (!IsCompatible(itf.StringIndexType, valueType))
                    throw new TypeCheckException($" Cannot assign '{valueType}' to index signature type '{itf.StringIndexType}'.", tsCode: "TS2322");
                return valueType;
            }
            if (objType is TypeInfo.Record rec && rec.StringIndexType != null)
            {
                if (!IsCompatible(rec.StringIndexType, valueType))
                    throw new TypeCheckException($" Cannot assign '{valueType}' to index signature type '{rec.StringIndexType}'.", tsCode: "TS2322");
                return valueType;
            }
            if (GetClassIndexType(objType, TokenType.TYPE_STRING) is { } classStringIndex)
            {
                if (!IsCompatible(classStringIndex, valueType))
                    throw new TypeCheckException(
                        $" Cannot assign '{valueType}' to index signature type '{classStringIndex}'.",
                        tsCode: "TS2322");
                return valueType;
            }

            // Allow bracket assignment on any object/interface
            if (objType is TypeInfo.Record or TypeInfo.Interface or TypeInfo.Instance)
                return valueType;
        }

        // Handle number index
        if (IsNumber(indexType) || indexType is TypeInfo.NumberLiteral)
        {
            // Tuple index assignment
            if (objType is TypeInfo.Tuple tupleType)
            {
                // A readonly tuple (`[1, 2] as const`, `readonly [number, number]`) permits reading
                // only — reject the write before the element-type checks so a same-type write is
                // TS2542 ("only permits reading") rather than slipping through, and a wrong-type
                // write is TS2542 rather than TS2322 (#509). Keys off the tuple's own IsReadonly,
                // not its element types: `[{ n: 1 } as const]` has a writable array/tuple with a
                // readonly element, and that element-only readonly must not reject the slot write.
                if (tupleType.IsReadonly)
                    throw new TypeCheckException($" Index signature in type '{objType}' only permits reading.", tsCode: "TS2542");

                // Literal index -> check against specific element type
                if (setIndex.Index is Expr.Literal { Value: double idx })
                {
                    int i = (int)idx;
                    if (i >= 0 && i < tupleType.ElementTypes.Count)
                    {
                        if (!IsCompatible(tupleType.ElementTypes[i], valueType))
                            throw new TypeCheckException($" Cannot assign '{valueType}' to tuple element of type '{tupleType.ElementTypes[i]}'.", tsCode: "TS2322");
                        return valueType;
                    }
                    if (tupleType.RestElementType != null && i >= tupleType.ElementTypes.Count)
                    {
                        if (!IsCompatible(tupleType.RestElementType, valueType))
                            throw new TypeCheckException($" Cannot assign '{valueType}' to tuple rest element of type '{tupleType.RestElementType}'.", tsCode: "TS2322");
                        return valueType;
                    }
                    throw new TypeCheckException($" Tuple index {i} is out of bounds.", tsCode: "TS2493");
                }
                // Dynamic index -> value must be compatible with all possible element types
                var allTypes = tupleType.ElementTypes.ToList();
                if (tupleType.RestElementType != null)
                    allTypes.Add(tupleType.RestElementType);
                if (!allTypes.All(t => IsCompatible(t, valueType)))
                    throw new TypeCheckException($" Cannot assign '{valueType}' to tuple with mixed element types.", tsCode: "TS2322");
                return valueType;
            }

            if (objType is TypeInfo.Array arrayType)
            {
                // A readonly array (`readonly number[]`, `as const` array) permits reading only —
                // reject every numeric-index write with TS2542, ahead of (and regardless of) the
                // ECMA array-index range carve-out below, since a readonly index signature has no
                // writable slot at any key. ReadonlyArray<T> already routes through the interface
                // ReadonlyNumberIndex guard above; this covers the `readonly T[]` array form (#509).
                if (arrayType.IsReadonly)
                    throw new TypeCheckException($" Index signature in type '{objType}' only permits reading.", tsCode: "TS2542");

                // ECMA-262 array indices are integers in [0, 2^32 - 2]. Numeric
                // literals outside that range (e.g. 4294967295, -1) are regular
                // property assignments, not array-element writes — element-type
                // compatibility doesn't apply.
                if (IsArrayIndexInRange(setIndex.Index)
                    && !IsCompatible(arrayType.ElementType, valueType))
                {
                    throw new TypeCheckException($" Cannot assign '{valueType}' to array of '{arrayType.ElementType}'.", tsCode: "TS2322");
                }
                return valueType;
            }
        }

        // String-keyed assignment on arrays. ECMA-262 array indices are
        // canonical numeric-string keys: \`a["0"] = v\` is equivalent to
        // \`a[0] = v\`. Type checker accepts both.
        if ((IsString(indexType) || indexType is TypeInfo.StringLiteral)
            && objType is TypeInfo.Array arrayWithStringIndex)
        {
            // A canonical numeric-string key (`a["0"] = v`) is an element write too, so a readonly
            // array rejects it with TS2542 just like the numeric-index form above (#509).
            if (arrayWithStringIndex.IsReadonly)
                throw new TypeCheckException($" Index signature in type '{objType}' only permits reading.", tsCode: "TS2542");
            if (!IsCompatible(arrayWithStringIndex.ElementType, valueType))
                throw new TypeCheckException($" Cannot assign '{valueType}' to array of '{arrayWithStringIndex.ElementType}'.", tsCode: "TS2322");
            return valueType;
        }

        if (IsNumber(indexType) || indexType is TypeInfo.NumberLiteral)
        {
            // TypedArray index assignment
            if (objType is TypeInfo.TypedArray typedArrayType)
            {
                if (!IsTypedArrayElementValue(typedArrayType, valueType))
                {
                    throw new TypeCheckException($" Cannot assign '{valueType}' to {typedArrayType.ElementType}Array.", tsCode: "TS2322");
                }
                return valueType;
            }

            // Buffer index assignment (Buffer is a Uint8Array subclass)
            if (objType is TypeInfo.Buffer)
            {
                // Buffer accepts number values
                if (!IsNumber(valueType) && valueType is not TypeInfo.Any)
                {
                    throw new TypeCheckException($" Cannot assign '{valueType}' to Buffer.", tsCode: "TS2322");
                }
                return valueType;
            }

            // Number index signature on interface/record
            if (objType is TypeInfo.Interface itf2 && itf2.NumberIndexType != null)
            {
                if (!IsCompatible(itf2.NumberIndexType, valueType))
                    throw new TypeCheckException($" Cannot assign '{valueType}' to number index signature type '{itf2.NumberIndexType}'.", tsCode: "TS2322");
                return valueType;
            }
            if (objType is TypeInfo.Record rec2 && rec2.NumberIndexType != null)
            {
                if (!IsCompatible(rec2.NumberIndexType, valueType))
                    throw new TypeCheckException($" Cannot assign '{valueType}' to number index signature type '{rec2.NumberIndexType}'.", tsCode: "TS2322");
                return valueType;
            }
            var classNumberIndex = GetClassIndexType(objType, TokenType.TYPE_NUMBER)
                                   ?? GetClassIndexType(objType, TokenType.TYPE_STRING);
            if (classNumberIndex != null)
            {
                if (!IsCompatible(classNumberIndex, valueType))
                    throw new TypeCheckException(
                        $" Cannot assign '{valueType}' to number index signature type '{classNumberIndex}'.",
                        tsCode: "TS2322");
                return valueType;
            }

            // Allow numeric index assignment on records/interfaces/instances
            // without an explicit number-index signature. JS allows arbitrary
            // numeric-key assignment on plain objects (`var o = {}; o[0] = 1`).
            if (objType is TypeInfo.Record or TypeInfo.Interface or TypeInfo.Instance)
                return valueType;
        }

        // JS treats built-in objects (Date, RegExp, Map, Set, Promise, Function,
        // Error) as ordinary objects — `obj[0] = 1` is legal at runtime. Mirror
        // TypeChecker.Properties' permissiveness for property-set on these types.
        if (objType is TypeInfo.Date or TypeInfo.RegExp or TypeInfo.Map or TypeInfo.Set
            or TypeInfo.WeakMap or TypeInfo.WeakSet or TypeInfo.Promise or TypeInfo.Function
            or TypeInfo.Error)
        {
            return valueType;
        }

        // Handle symbol index (Symbol and UniqueSymbol both qualify)
        if (indexType is TypeInfo.Symbol or TypeInfo.UniqueSymbol)
        {
            // A well-known symbol (`Symbol.iterator`, ...) that the object type models as a distinct
            // named member (canonical "@@name") is validated against THAT member's own type, not the
            // merged symbol index signature — mirrors the read path in CheckGetIndex (#99 Cluster B).
            if (TryGetWellKnownSymbolMemberName(setIndex.Index) is { } wellKnownName &&
                GetMemberType(objType, wellKnownName) is { } wellKnownType)
            {
                if (!IsCompatible(wellKnownType, valueType))
                    throw new TypeCheckException(
                        $" Cannot assign '{valueType}' to symbol index signature type '{wellKnownType}'.",
                        line: TryGetExprLine(setIndex.Value), tsCode: "TS2322");
                // Arrays require an iterable iterator result. The general
                // Iterator<T> relation also accepts next-only objects.
                if (wellKnownName == "@@iterator" && objType is TypeInfo.Array or TypeInfo.Tuple &&
                    GetCallableReturnType(valueType) is { } iteratorResult &&
                    !IsArrayIteratorFactoryResult(iteratorResult))
                    throw new TypeCheckException(
                        " Array Symbol.iterator must return a synchronous iterable iterator.",
                        line: TryGetExprLine(setIndex.Value), tsCode: "TS2322");
                return valueType;
            }

            if (objType is TypeInfo.Interface itf3 && itf3.SymbolIndexType != null)
            {
                if (!IsCompatible(itf3.SymbolIndexType, valueType))
                    throw new TypeCheckException($" Cannot assign '{valueType}' to symbol index signature type '{itf3.SymbolIndexType}'.", tsCode: "TS2322");
                return valueType;
            }
            if (objType is TypeInfo.Record rec3 && rec3.SymbolIndexType != null)
            {
                if (!IsCompatible(rec3.SymbolIndexType, valueType))
                    throw new TypeCheckException($" Cannot assign '{valueType}' to symbol index signature type '{rec3.SymbolIndexType}'.", tsCode: "TS2322");
                return valueType;
            }
            if (GetClassIndexType(objType, TokenType.TYPE_SYMBOL) is { } classSymbolIndex)
            {
                if (!IsCompatible(classSymbolIndex, valueType))
                    throw new TypeCheckException($" Cannot assign '{valueType}' to symbol index signature type '{classSymbolIndex}'.", tsCode: "TS2322");
                return valueType;
            }

            // Allow symbol bracket assignment on any object
            if (objType is TypeInfo.Record or TypeInfo.Interface or TypeInfo.Instance)
                return valueType;
        }

        throw new TypeCheckException($" Index type '{indexType}' is not valid for assigning to '{objType}'.", tsCode: "TS7053");
    }

    private bool IsArrayIteratorFactoryResult(TypeInfo result) => result switch
    {
        // Nullish values are already checked by the assignment relation under
        // the configured strictNullChecks policy.
        TypeInfo.Any or TypeInfo.Null or TypeInfo.Undefined or TypeInfo.Iterator or TypeInfo.Generator => true,
        TypeInfo.Union union => union.Types.All(IsArrayIteratorFactoryResult),
        _ => TryGetStructuralIteratorElement(result, out _) &&
            TryGetStructuralIterableElement(result, out _)
    };

    private TypeInfo CheckComputedSuperIndex(Expr.Super super, Expr index)
    {
        CaptureEditorSuperReceiver(super);
        if (_currentClass == null)
            throw new TypeCheckException("Cannot use 'super' outside of a class.", tsCode: "TS2335");
        if (_currentClass.Superclass == null)
            throw new TypeCheckException($" Class '{_currentClass.Name}' does not have a superclass.", tsCode: "TS2335");

        // Check the key once, without checking the marker as a super() call.
        TypeInfo indexType = CheckExpr(index);
        List<string> keys;
        if (index is Expr.Literal { Value: string name })
            keys = [name];
        else if (!TryGetStringLiteralKeys(indexType, out keys))
        {
            if (indexType is TypeInfo.Function or TypeInfo.OverloadedFunction)
                throw new TypeCheckException($" Type '{indexType}' cannot be used as an index type.",
                    line: TryGetExprLine(index), tsCode: "TS2538");
            // Retain the existing permissive recovery for an unknown key domain.
            return TypeInfo.Any.Shared;
        }

        // Reuse named-super selection for every known key, including generic
        // substitution and access checks, instead of losing its type to Any.
        int line = TryGetExprLine(index) ?? super.Keyword.Line;
        return keys.Select(key => CheckSuperCore(new Expr.Super(super.Keyword,
                new Token(TokenType.IDENTIFIER, key, null, line))))
            .Aggregate(CreateUnion);
    }

    private static bool TryGetStringLiteralKeys(TypeInfo indexType, out List<string> keys)
    {
        keys = [];
        if (indexType is TypeInfo.StringLiteral literal)
        {
            keys.Add(literal.Value);
            return true;
        }
        if (indexType is not TypeInfo.Union union)
            return false;
        foreach (TypeInfo member in union.FlattenedTypes)
        {
            if (member is not TypeInfo.StringLiteral memberLiteral)
            {
                keys.Clear();
                return false;
            }
            keys.Add(memberLiteral.Value);
        }
        return keys.Count > 0;
    }

    private static string? GetLiteralPropertyKey(TypeInfo index) => index switch
    {
        TypeInfo.StringLiteral text => text.Value,
        TypeInfo.NumberLiteral number => Compilation.RuntimeTypes.FormatNumber(number.Value),
        _ => null
    };

    private static bool TryGetLiteralPropertyKeys(TypeInfo indexType, out List<string> keys)
    {
        keys = [];
        IEnumerable<TypeInfo> candidates = indexType is TypeInfo.Union union
            ? union.FlattenedTypes : [indexType];
        foreach (TypeInfo candidate in candidates)
        {
            string? key = GetLiteralPropertyKey(candidate);
            if (key is null)
            {
                keys.Clear();
                return false;
            }
            keys.Add(key);
        }
        return keys.Count > 0;
    }

    private TypeInfo? TryReadKnownIndexedRecordMember(TypeInfo receiver, TypeInfo index)
    {
        if (receiver is TypeInfo.InstantiatedGeneric instantiated &&
            FlattenInstantiatedInterface(instantiated) is { } flattened)
            receiver = flattened;
        if (receiver is not (TypeInfo.Record or TypeInfo.Interface) ||
            !TryGetLiteralPropertyKeys(index, out var names))
            return null;
        List<TypeInfo> members = [];
        foreach (string name in names)
        {
            if (GetMemberTypeWithOptionality(receiver, name) is not { } member)
                return null;
            members.Add(WithOptionalPropertyUndefined(member.Type, member.IsOptional));
        }
        return members.Aggregate(CreateUnion);
    }

    private bool TryGetIndexSignatureWriteTypes(
        TypeInfo objectType, TypeInfo indexType, out List<TypeInfo> signatureTypes)
    {
        List<TypeInfo> collected = [];
        TypeInfo? stringIndex = objectType switch
        {
            TypeInfo.Record r => r.StringIndexType,
            TypeInfo.Interface i => i.StringIndexType,
            _ => null,
        };
        TypeInfo? numberIndex = objectType switch
        {
            TypeInfo.Record r => r.NumberIndexType ?? r.StringIndexType,
            TypeInfo.Interface i => i.NumberIndexType ?? i.StringIndexType,
            _ => null,
        };
        TypeInfo? symbolIndex = objectType switch
        {
            TypeInfo.Record r => r.SymbolIndexType,
            TypeInfo.Interface i => i.SymbolIndexType,
            _ => null,
        };

        bool Collect(TypeInfo key)
        {
            if (key is TypeInfo.KeyOf keyOf)
                return Collect(TryEvaluateConcreteKeyOfDomain(keyOf, out var domain) ? domain : KeyLikeUnion);
            if (key is TypeInfo.TypeParameter keyParameter && keyParameter.Constraint is { } keyConstraint)
                return Collect(keyConstraint);
            if (key is TypeInfo.Union union)
                return union.FlattenedTypes.All(Collect);
            if (IsString(key) || key is TypeInfo.StringLiteral)
            {
                if (stringIndex is null) return false;
                collected.Add(stringIndex);
                return true;
            }
            if (IsNumber(key) || key is TypeInfo.NumberLiteral)
            {
                if (numberIndex is null) return false;
                collected.Add(numberIndex);
                return true;
            }
            if (key is TypeInfo.Symbol or TypeInfo.UniqueSymbol)
            {
                if (symbolIndex is null) return false;
                collected.Add(symbolIndex);
                return true;
            }
            return false;
        }

        bool result = Collect(indexType) && collected.Count > 0;
        signatureTypes = collected;
        return result;
    }

    private bool CanIndexType(TypeInfo objectType, TypeInfo indexType)
    {
        if (indexType is TypeInfo.KeyOf keyOf)
        {
            return TypeInfoEqualityComparer.Instance.Equals(keyOf.SourceType, objectType) ||
                CanIndexType(objectType, TryEvaluateConcreteKeyOfDomain(keyOf, out var domain) ? domain : KeyLikeUnion);
        }
        if (indexType is TypeInfo.TypeParameter keyParameter && keyParameter.Constraint is { } constraint)
            return CanIndexType(objectType, constraint);
        if (indexType is TypeInfo.Union union)
            return union.FlattenedTypes.All(member => CanIndexType(objectType, member));
        if (indexType is TypeInfo.StringLiteral literal)
            return GetMemberType(objectType, literal.Value) is not null ||
                objectType is TypeInfo.Record { StringIndexType: not null } or
                    TypeInfo.Interface { StringIndexType: not null };
        if (IsString(indexType))
            return objectType is TypeInfo.Record { StringIndexType: not null } or
                TypeInfo.Interface { StringIndexType: not null };
        if (IsNumber(indexType) || indexType is TypeInfo.NumberLiteral)
            return objectType is TypeInfo.Array or TypeInfo.Tuple or
                TypeInfo.Record { NumberIndexType: not null } or
                TypeInfo.Record { StringIndexType: not null } or
                TypeInfo.Interface { NumberIndexType: not null } or
                TypeInfo.Interface { StringIndexType: not null };
        if (indexType is TypeInfo.Symbol or TypeInfo.UniqueSymbol)
            return objectType is TypeInfo.Record { SymbolIndexType: not null } or
                TypeInfo.Interface { SymbolIndexType: not null };
        return false;
    }

    private static bool IndexDomainReferencesTypeParameter(
        TypeInfo indexType, TypeInfo.TypeParameter objectParameter) => indexType switch
    {
        TypeInfo.KeyOf { SourceType: TypeInfo.TypeParameter source } =>
            source.Name == objectParameter.Name,
        TypeInfo.TypeParameter { Constraint: TypeInfo.KeyOf { SourceType: TypeInfo.TypeParameter source } } =>
            source.Name == objectParameter.Name,
        _ => false,
    };

    private static bool IsPropertyKeyDomain(TypeInfo type) => type switch
    {
        TypeInfo.String or TypeInfo.StringLiteral or TypeInfo.NumberLiteral or
            TypeInfo.Symbol or TypeInfo.UniqueSymbol => true,
        TypeInfo.Primitive { Type: Parsing.TokenType.TYPE_NUMBER } => true,
        TypeInfo.KeyOf => true,
        TypeInfo.TypeParameter { Constraint: { } constraint } => IsPropertyKeyDomain(constraint),
        TypeInfo.Union union => union.FlattenedTypes.All(IsPropertyKeyDomain),
        _ => false,
    };

    private static bool ContainsKeyOfDomain(TypeInfo type) => type switch
    {
        TypeInfo.KeyOf => true,
        TypeInfo.TypeParameter { Constraint: { } constraint } => ContainsKeyOfDomain(constraint),
        TypeInfo.Union union => union.FlattenedTypes.Any(ContainsKeyOfDomain),
        TypeInfo.Intersection intersection => intersection.FlattenedTypes.Any(ContainsKeyOfDomain),
        _ => false,
    };

    private bool IsStringOrNumberIndexDomain(TypeInfo type)
    {
        if (type is TypeInfo.IndexedAccess indexed)
        {
            if (indexed.ObjectType is TypeInfo.TypeParameter { Constraint: { } objectConstraint } &&
                indexed.IndexType is TypeInfo.StringLiteral propertyKey &&
                GetPropertyType(objectConstraint, propertyKey.Value) is { } constrainedProperty)
                return IsStringOrNumberIndexDomain(constrainedProperty);
            TypeInfo resolved = ResolveIndexedAccess(indexed, new Dictionary<string, TypeInfo>());
            return resolved is not TypeInfo.IndexedAccess && IsStringOrNumberIndexDomain(resolved);
        }
        return type switch
        {
            TypeInfo.String or TypeInfo.StringLiteral or TypeInfo.NumberLiteral => true,
            TypeInfo.Primitive { Type: Parsing.TokenType.TYPE_NUMBER } => true,
            TypeInfo.TypeParameter { Constraint: { } constraint } => IsStringOrNumberIndexDomain(constraint),
            TypeInfo.Union union => union.FlattenedTypes.All(IsStringOrNumberIndexDomain),
            TypeInfo.ConditionalType {
                ExtendsType: TypeInfo.Symbol,
                TrueType: TypeInfo.Never,
                FalseType: TypeInfo.KeyOf
            } => true,
            _ => false,
        };
    }

    private static bool IndexDomainIsKnownForUnion(TypeInfo indexType, TypeInfo.Union objectUnion)
    {
        if (indexType is TypeInfo.KeyOf keyOf &&
            TypeInfoEqualityComparer.Instance.Equals(keyOf.SourceType, objectUnion))
            return true;

        if (indexType is not TypeInfo.Intersection intersection)
            return false;
        var keyedSources = intersection.FlattenedTypes
            .OfType<TypeInfo.KeyOf>()
            .Select(key => key.SourceType)
            .ToList();
        return keyedSources.Count == objectUnion.FlattenedTypes.Count &&
            objectUnion.FlattenedTypes.All(member =>
                keyedSources.Any(source => TypeInfoEqualityComparer.Instance.Equals(source, member)));
    }

    /// <summary>
    /// Checks index access on a given type (used for delegating from TypeParameter constraints).
    /// Returns null if the index type is not valid for the object type.
    /// </summary>
    private TypeInfo? CheckGetIndexOnType(TypeInfo objType, TypeInfo indexType, Expr.GetIndex getIndex)
    {
        objType = DeclaredTypedArrayReceiver(ResolveMappedTypeForAccess(objType));
        if (objType is TypeInfo.MappedType mapped &&
            (TypeInfoEqualityComparer.Instance.Equals(indexType, mapped.Constraint) ||
             IsCompatible(mapped.Constraint, indexType)))
        {
            var substitutions = new Dictionary<string, TypeInfo>
            {
                [mapped.ParameterName] = indexType,
            };
            return ResolveIndexedAccessTypes(
                Substitute(mapped.ValueType, substitutions), substitutions);
        }

        if (objType is TypeInfo.Intersection intersection)
        {
            if (ReadLiteralIntersectionIndex(intersection, indexType, getIndex) is { } literalResult)
                return literalResult;
            foreach (TypeInfo member in intersection.FlattenedTypes)
                if (CheckGetIndexOnType(member, indexType, getIndex) is { } result)
                    return result;
            return null;
        }

        // Recursive case for nested type parameters
        if (objType is TypeInfo.TypeParameter tp && tp.Constraint != null)
        {
            return CheckGetIndexOnType(tp.Constraint, indexType, getIndex);
        }

        if (indexType is TypeInfo.Any)
            return TypeInfo.Any.Shared;

        if ((indexType is TypeInfo.Symbol or TypeInfo.UniqueSymbol) &&
            TryGetWellKnownSymbolMemberName(getIndex.Index) == "@@hasInstance")
            return GetFunctionHasInstanceReadType(objType, getIndex.Index)
                ?? GetMemberType(objType, "@@hasInstance");

        if (TryReadKnownIndexedConstructorMember(objType, indexType, getIndex) is { } knownConstructorMember)
            return knownConstructorMember;

        if (TryReadKnownIndexedInstanceMember(objType, indexType, getIndex) is { } knownInstanceMember)
            return knownInstanceMember;

        if (TryReadKnownIndexedRecordMember(objType, indexType) is { } knownRecordMember)
            return knownRecordMember;

        if (getIndex.Index is Expr.Literal { Value: string functionMemberName } &&
            ResolveFunctionShapeMember(objType, functionMemberName) is { } apparentNamedMember)
            return apparentNamedMember;
        if (IsNumericConstructorIndex(indexType) &&
            (GetConstructorIndexType(objType, TokenType.TYPE_NUMBER) ??
             GetConstructorIndexType(objType, TokenType.TYPE_STRING)) is { } constructorNumberIndex)
            return WithUncheckedUndefined(constructorNumberIndex);
        if (indexType is TypeInfo.Symbol or TypeInfo.UniqueSymbol &&
            GetConstructorIndexType(objType, TokenType.TYPE_SYMBOL) is { } constructorSymbolIndex)
            return WithUncheckedUndefined(constructorSymbolIndex);
        if (ReadArraySubclassIndex(objType, indexType, getIndex) is { } arraySubclassElement)
            return arraySubclassElement;
        if (IsStringOrNumberIndexDomain(indexType) && ReadStringIndexOf(objType) is { } domainIndex)
        {
            if (objType is TypeInfo.Class or TypeInfo.GenericClass or TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass } &&
                getIndex.Index is Expr.Literal { Value: string staticMemberName })
                return CheckGetOnClass(objType, new Token(TokenType.IDENTIFIER, staticMemberName, null,
                    TryGetExprLine(getIndex.Object) ?? _currentStatementLine ?? 0));
            return WithUncheckedUndefined(domainIndex);
        }

        // Numeric string literal keys use String's number index signature.
        if ((objType is TypeInfo.String or TypeInfo.StringLiteral) &&
            (indexType is TypeInfo.StringLiteral && IsNumericConstructorIndex(indexType) ||
             indexType is TypeInfo.Union numericStringKeyUnion &&
                numericStringKeyUnion.FlattenedTypes.Count > 0 &&
                numericStringKeyUnion.FlattenedTypes.All(key =>
                    key is TypeInfo.StringLiteral && IsNumericConstructorIndex(key))))
            return WithUncheckedUndefined(TypeInfo.String.Shared);

        if (objType is TypeInfo.Array stringIndexedArray &&
            ReadArrayStringKeys(stringIndexedArray, indexType) is { } arrayStringMember)
            return arrayStringMember;

        if (objType is TypeInfo.Enum enumType && ReadEnumIndex(enumType, indexType, getIndex.Index) is { } enumIndex)
            return enumIndex;

        // Handle string index
        if (IsString(indexType) || indexType is TypeInfo.StringLiteral)
        {
            if (getIndex.Index is Expr.Literal { Value: string propName })
            {
                if (objType is TypeInfo.Record rec && rec.Fields.TryGetValue(propName, out var fieldType))
                    return WithOptionalPropertyUndefined(fieldType, rec.IsFieldOptional(propName));
                if (objType is TypeInfo.Interface itf && itf.Members.TryGetValue(propName, out var memberType))
                    return WithOptionalPropertyUndefined(memberType, itf.GetAllOptionalMembers().Contains(propName));
            }
            if (objType is TypeInfo.Record rec2 && rec2.StringIndexType != null)
                return WithUncheckedUndefined(rec2.StringIndexType);
            if (objType is TypeInfo.Interface itf2 && itf2.StringIndexType != null)
                return WithUncheckedUndefined(itf2.StringIndexType);
            if (objType is TypeInfo.Record or TypeInfo.Interface or TypeInfo.Instance)
                return TypeInfo.Any.Shared;
        }

        // Handle number index
        if (IsNumber(indexType) || indexType is TypeInfo.NumberLiteral)
        {
            // Tuple indexing — mirrors the main CheckGetIndex path so that a union of
            // tuples (e.g. `["a", number] | ["c", string]`) distributes `m[0]` over each
            // constituent and unions the element types. A literal index yields the exact
            // element; a dynamic index yields the union of all element types.
            if (objType is TypeInfo.Tuple tupleType)
            {
                if (getIndex.Index is Expr.Literal { Value: double idx })
                {
                    int i = (int)idx;
                    if (i >= 0 && i < tupleType.ElementTypes.Count)
                        return tupleType.ElementTypes[i];
                    if (tupleType.RestElementType != null && i >= tupleType.ElementTypes.Count)
                        return tupleType.RestElementType;
                    // Out of bounds for this constituent — signal failure so the union
                    // path reports the index as invalid across the whole union.
                    return null;
                }
                return WithUncheckedUndefined(ComputeTupleElementUnion(tupleType));
            }
            if (objType is TypeInfo.Array arrayType)
                return WithUncheckedUndefined(arrayType.ElementType);
            if (objType is TypeInfo.TypedArray typedArray)
            {
                _typeMap.MarkUndefinedReachableReturn(getIndex);
                if (HasBigIntElements(typedArray)) _typeMap.MarkRawNumericResult(getIndex);
                return WithUncheckedUndefined(TypedArrayElementType(typedArray));
            }
            // Buffer index access returns number (Buffer is a Uint8Array subclass)
            if (objType is TypeInfo.Buffer)
                return WithUncheckedUndefined(new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER));
            // String indexed by number yields a single-character string.
            if (objType is TypeInfo.String or TypeInfo.StringLiteral)
                return WithUncheckedUndefined(TypeInfo.String.Shared);
            if (objType is TypeInfo.Interface itf3 && itf3.NumberIndexType != null)
                return WithUncheckedUndefined(itf3.NumberIndexType);
            if (objType is TypeInfo.Interface itfNumString && itfNumString.StringIndexType != null)
                return WithUncheckedUndefined(itfNumString.StringIndexType);
            if (objType is TypeInfo.Record rec3 && rec3.NumberIndexType != null)
                return WithUncheckedUndefined(rec3.NumberIndexType);
            if (objType is TypeInfo.Record recNumString && recNumString.StringIndexType != null)
                return WithUncheckedUndefined(recNumString.StringIndexType);
        }

        return null;
    }

    private TypeInfo? TryReadKnownIndexedConstructorMember(TypeInfo receiver, TypeInfo index, Expr.GetIndex syntax)
    {
        if (receiver is not (TypeInfo.Class or TypeInfo.GenericClass or
            TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass }) ||
            !TryGetLiteralPropertyKeys(index, out var names) ||
            names.Any(name => name != "prototype" && !HasKnownConstructorMember(receiver, name)))
            return null;

        return names.Select(name => CheckGetOnClass(receiver,
            new Token(TokenType.IDENTIFIER, name, null, TryGetExprLine(syntax.Index) ?? 0),
            enforceAccessibility: false))
            .Aggregate(CreateUnion);
    }

    private bool HasKnownConstructorMember(TypeInfo receiver, string name)
    {
        HashSet<TypeInfo> visited = new(ReferenceEqualityComparer.Instance);
        for (TypeInfo? owner = receiver; owner is not null && visited.Add(owner); owner = GetSuperclass(owner))
            if (GetStaticMethods(owner)?.ContainsKey(name) == true || GetStaticProperties(owner)?.ContainsKey(name) == true)
                return true;
        return false;
    }

    private void ValidateConstructorBracketUnionMembers(TypeInfo.Union receiver, TypeInfo index, Expr.GetIndex syntax)
    {
        if (!TryGetLiteralPropertyKeys(index, out var names)) return;
        foreach (string name in names)
        {
            var members = receiver.FlattenedTypes.Where(type => type is not (TypeInfo.Null or TypeInfo.Undefined))
                .Select(type => FindStaticMember(type, name)).ToList();
            var restricted = members.FirstOrDefault(member => member is { Access: not AccessModifier.Public });
            if (restricted is null) continue;
            int ownerId = SelectedSourceClassId(restricted.Value.Owner);
            if (members.Any(member => member is null || member.Value.Access == AccessModifier.Public ||
                !IsSameAccessorSource(ownerId, SelectedSourceClassId(member.Value.Owner))))
                throw new TypeCheckException(
                    $"Property '{name}' does not exist on all members of type '{receiver}'.",
                    TryGetExprLine(syntax.Index), tsCode: "TS7053");
        }

        (TypeInfo Owner, AccessModifier Access)? FindStaticMember(TypeInfo type, string name)
        {
            HashSet<TypeInfo> visited = new(ReferenceEqualityComparer.Instance);
            for (TypeInfo? owner = type; owner is not null && visited.Add(owner); owner = GetSuperclass(owner))
            {
                if (GetStaticMethods(owner)?.ContainsKey(name) == true)
                    return (owner, GetStaticMethodAccess(owner)?.GetValueOrDefault(name) ?? AccessModifier.Public);
                if (GetStaticProperties(owner)?.ContainsKey(name) == true)
                    return (owner, GetStaticFieldAccess(owner)?.GetValueOrDefault(name) ?? AccessModifier.Public);
            }
            return null;
        }
    }

    private TypeInfo? TryReadKnownIndexedInstanceMember(TypeInfo receiver, TypeInfo index, Expr.GetIndex syntax)
    {
        string? name = GetLiteralPropertyKey(index);
        if (name is null) return null;
        if (receiver is TypeInfo.Interface itf && IteratorPrototypeMember(itf, name) is { } prototype)
            return prototype;
        if (receiver is TypeInfo.Map or TypeInfo.WeakMap)
            return ResolveMapMember(receiver, name);
        if (receiver is TypeInfo.Iterator or TypeInfo.Generator)
        {
            if (ResolveBuiltInMemberType(TypeCategoryResolver.Classify(receiver), receiver, name) is { } method)
                return method;
            if (_noImplicitAny && name is "chunks" or "join" or "includes")
                throw new TypeCheckException($"Property '{name}' does not exist on type '{receiver}'.",
                    TryGetExprLine(syntax.Index), tsCode: "TS7053");
        }
        if (receiver is TypeInfo.TypedArray typedArray && index is TypeInfo.StringLiteral)
        {
            TypeInfo? declared = _globalDeclarationEnvironment?.GetTypeBinding($"{typedArray.ElementType}Array");
            // The intrinsic receiver has no concrete buffer type argument.
            // Preserve the declaration's constrained parameters in its member view.
            if (declared is TypeInfo.GenericInterface generic)
                declared = new TypeInfo.InstantiatedGeneric(generic, generic.TypeParams.Cast<TypeInfo>().ToList());
            if (declared is TypeInfo.InstantiatedGeneric instantiated &&
                FlattenInstantiatedInterface(instantiated) is { } flattened)
                declared = flattened;
            if (declared is TypeInfo.Interface @interface)
                return ResolveNamedInterfaceMember(@interface, name);

            // Intrinsic numeric properties remain available to the existing
            // library-free compatibility profile; unknown names stay rejected.
            if (!Options.RespectLoadedLibraries &&
                name is "length" or "byteLength" or "byteOffset" or "BYTES_PER_ELEMENT")
                return TypeInfo.Primitive.Number;
            return null;
        }
        if (receiver is TypeInfo.Date)
            return ResolveBuiltInMemberType(TypeCategory.Date, receiver, name);
        if (receiver is not TypeInfo.Instance instance) return null;
        HashSet<TypeInfo> visited = new(ReferenceEqualityComparer.Instance);
        for (TypeInfo? owner = instance.ResolvedClassType; owner is not null && visited.Add(owner); owner = GetSuperclass(owner))
        {
            if (GetFieldTypes(owner)?.ContainsKey(name) != true &&
                GetMethods(owner)?.ContainsKey(name) != true &&
                GetGetters(owner)?.ContainsKey(name) != true && GetSetters(owner)?.ContainsKey(name) != true)
                continue;
            var token = new Token(TokenType.IDENTIFIER, name, null, TryGetExprLine(syntax.Index) ?? 0);
            TypeInfo type = CheckGetOnInstance(instance, token, enforceAccessibility: false);
            bool optional = ClassInfoAccessor.Get(owner, c => c.Core.OrdinaryOptionalMembers,
                gc => gc.Core.OrdinaryOptionalMembers)?.Contains((false, name)) == true;
            return WithOptionalPropertyUndefined(type, optional);
        }
        return null;
    }

    private TypeInfo? ReadStringIndexOf(TypeInfo receiver) =>
        receiver is TypeInfo.Class or TypeInfo.GenericClass or TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass }
            ? GetConstructorStringIndexType(receiver)
            : StringIndexOf(receiver);

    /// <summary>
    /// Checks index assignment on a given type (used for delegating from Union types).
    /// Returns the value type if assignment is valid, null when the index is structurally invalid
    /// for the type (the union caller turns null into TS7053). A write to a <b>readonly</b> array or
    /// tuple member throws TS2542 directly — mirroring the direct-write guard in
    /// <see cref="CheckSetIndex"/> — so a readonly member of a surviving union makes the whole
    /// index write TS2542 (#594).
    /// </summary>
    private TypeInfo? CheckSetIndexOnType(TypeInfo objType, TypeInfo indexType, TypeInfo valueType, Expr.SetIndex setIndex)
    {
        objType = DeclaredTypedArrayReceiver(objType);
        EnsureWritableClassIndex(objType, indexType, setIndex.Index);
        EnsureWritableInterfaceIndex(objType, indexType, setIndex.Index);
        // Recursive case for nested type parameters
        if (objType is TypeInfo.TypeParameter tp && tp.Constraint != null)
        {
            return CheckSetIndexOnType(tp.Constraint, indexType, valueType, setIndex);
        }

        if (indexType is TypeInfo.Any)
            return valueType;

        TypeInfo? constructorIndex = IsNumericConstructorIndex(indexType)
            ? GetConstructorIndexType(objType, TokenType.TYPE_NUMBER) ?? GetConstructorIndexType(objType, TokenType.TYPE_STRING)
            : indexType is TypeInfo.Symbol or TypeInfo.UniqueSymbol
                ? GetConstructorIndexType(objType, TokenType.TYPE_SYMBOL)
                : null;
        if (constructorIndex is not null)
        {
            if (!IsCompatible(constructorIndex, valueType))
                throw new TypeCheckException($" Cannot assign '{valueType}' to index signature type '{constructorIndex}'.", tsCode: "TS2322");
            return valueType;
        }

        if (TryCheckArraySubclassIndexWrite(objType, indexType, valueType, setIndex))
            return valueType;

        // Handle string index
        if (IsString(indexType) || indexType is TypeInfo.StringLiteral)
        {
            if (objType is TypeInfo.Interface itf && itf.StringIndexType != null)
            {
                if (IsCompatible(itf.StringIndexType, valueType))
                    return valueType;
                return null;
            }
            if (objType is TypeInfo.Record rec && rec.StringIndexType != null)
            {
                if (IsCompatible(rec.StringIndexType, valueType))
                    return valueType;
                return null;
            }
            if (objType is TypeInfo.Record or TypeInfo.Interface or TypeInfo.Instance)
                return valueType;
        }

        // Handle number index
        if (IsNumber(indexType) || indexType is TypeInfo.NumberLiteral)
        {
            // Tuple member (the main CheckSetIndex path handles tuples; this helper previously did
            // not, so a union with a tuple member rejected every numeric write). A readonly tuple
            // rejects the write (TS2542); otherwise the value must match the addressed element. (#594)
            if (objType is TypeInfo.Tuple tupleType)
            {
                if (tupleType.IsReadonly)
                    throw new TypeCheckException($" Index signature in type '{objType}' only permits reading.", tsCode: "TS2542");
                if (setIndex.Index is Expr.Literal { Value: double tIdx })
                {
                    int i = (int)tIdx;
                    if (i >= 0 && i < tupleType.ElementTypes.Count)
                        return IsCompatible(tupleType.ElementTypes[i], valueType) ? valueType : null;
                    if (tupleType.RestElementType != null && i >= tupleType.ElementTypes.Count)
                        return IsCompatible(tupleType.RestElementType, valueType) ? valueType : null;
                    return null; // out of bounds for this constituent
                }
                var allTypes = tupleType.ElementTypes.ToList();
                if (tupleType.RestElementType != null) allTypes.Add(tupleType.RestElementType);
                return allTypes.All(t => IsCompatible(t, valueType)) ? valueType : null;
            }
            if (objType is TypeInfo.Array arrayType)
            {
                // A readonly array member permits reading only — reject the write with TS2542,
                // mirroring the direct-write guard in CheckSetIndex (#594).
                if (arrayType.IsReadonly)
                    throw new TypeCheckException($" Index signature in type '{objType}' only permits reading.", tsCode: "TS2542");
                // Same out-of-range carve-out as CheckSetIndex above.
                if (!IsArrayIndexInRange(setIndex.Index))
                    return valueType;
                if (IsCompatible(arrayType.ElementType, valueType))
                    return valueType;
                return null;
            }
            // TypedArray index assignment
            if (objType is TypeInfo.TypedArray typedArray)
            {
                if (IsTypedArrayElementValue(typedArray, valueType))
                    return valueType;
                return null;
            }
            // Buffer index assignment
            if (objType is TypeInfo.Buffer)
            {
                if (IsNumber(valueType) || valueType is TypeInfo.Any)
                    return valueType;
                return null;
            }
            if (objType is TypeInfo.Interface itf2 && itf2.NumberIndexType != null)
            {
                if (IsCompatible(itf2.NumberIndexType, valueType))
                    return valueType;
                return null;
            }
            if (objType is TypeInfo.Record rec2 && rec2.NumberIndexType != null)
            {
                if (IsCompatible(rec2.NumberIndexType, valueType))
                    return valueType;
                return null;
            }
        }

        return null;
    }

    private bool TryCheckArraySubclassIndexWrite(TypeInfo receiver, TypeInfo index, TypeInfo value, Expr.SetIndex syntax)
    {
        if (!IsNumericConstructorIndex(index) || receiver is not TypeInfo.Instance instance ||
            !TryGetBuiltInArraySubclassElement(instance, out var elementType))
            return false;

        var target = GetClassIndexType(instance, TokenType.TYPE_NUMBER)
            ?? GetClassIndexType(instance, TokenType.TYPE_STRING) ?? elementType;
        if (!IsCompatible(target, value))
            throw new TypeCheckException($" Cannot assign '{value}' to array element type '{target}'.",
                TryGetExprLine(syntax.Value), tsCode: "TS2322");
        return true;
    }

    /// <summary>
    /// Returns true if the index expression is either non-literal (so the
    /// strict element-type check should still apply) or is a numeric literal
    /// that falls in the ECMA-262 array-index range [0, 2^32 - 2]. Numeric
    /// literals outside that range are spec-equivalent to ordinary property
    /// assignments and do not write into an array element slot.
    /// </summary>
    private static bool IsArrayIndexInRange(Expr indexExpr)
    {
        if (TryGetNumericLiteral(indexExpr) is not double n) return true;
        return n >= 0 && n < (double)uint.MaxValue && n == Math.Floor(n);
    }

    private static double? TryGetNumericLiteral(Expr e)
    {
        if (e is Expr.Literal { Value: double d }) return d;
        if (e is Expr.Unary u && u.Operator.Type == TokenType.MINUS
            && u.Right is Expr.Literal { Value: double d2 }) return -d2;
        return null;
    }
}
