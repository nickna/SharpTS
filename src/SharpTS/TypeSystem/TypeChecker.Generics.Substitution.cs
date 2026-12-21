using System.Collections.Frozen;

namespace SharpTS.TypeSystem;

/// <summary>
/// Type parameter substitution and tuple flattening operations.
/// </summary>
/// <remarks>
/// Contains methods: Substitute, SubstituteTupleWithFlattening, ValidateSpreadConstraints,
/// IsArrayLikeType, FlattenTupleSpreads.
/// </remarks>
public partial class TypeChecker
{
    /// <summary>
    /// Parameter positions whose declared type is a bare type parameter replaced while a signature
    /// is instantiated — tsc's <c>isInstantiatedGenericParameter</c>, which
    /// inspects the corresponding parameter on the uninstantiated target signature and gates the
    /// callback comparison rule (TypeScript #51620). A nested shape such as
    /// <c>(value: T) =&gt; void</c> is deliberately not marked: it remains subject to callback variance.
    /// Alpha-renaming uses the non-evaluating substitution path and therefore does not mark;
    /// existing marks survive re-substitution.
    /// </summary>
    private static FrozenSet<int>? MarkInstantiatedParamPositions(
        TypeInfo.Function func,
        Dictionary<string, TypeInfo> substitutions)
    {
        HashSet<int>? marks = null;
        for (int i = 0; i < func.ParamTypes.Count; i++)
        {
            bool marked = func.IsInstantiatedTypeParamPosition(i) ||
                (func.ParamTypes[i] is TypeInfo.TypeParameter tp &&
                 substitutions.ContainsKey(tp.Name));
            if (marked) (marks ??= []).Add(i);
        }
        return marks?.ToFrozenSet();
    }

    private static TypeInfo CollapseSubstitutedIntersection(List<TypeInfo> members)
    {
        var intersection = new TypeInfo.Intersection(members);
        // Collapse identity/absorbing constituents after substitution without merging
        // object members: each intersected property contract remains observable to JSX.
        return intersection.FlattenedTypes is [var only] ? only : intersection;
    }

    /// <summary>
    /// Substitutes type parameters with concrete types, evaluating any conditional types reached.
    /// </summary>
    private TypeInfo Substitute(TypeInfo type, Dictionary<string, TypeInfo> substitutions)
        => Substitute(type, substitutions, evalConditionals: true);

    /// <summary>
    /// Single recursive substitution switch shared by <see cref="Substitute(TypeInfo, Dictionary{string, TypeInfo})"/>
    /// and <see cref="SubstituteWithoutConditionalEval"/>. The <paramref name="evalConditionals"/> flag is the ONLY
    /// behavioural axis between the two callers:
    /// <list type="bullet">
    ///   <item>conditional types: evaluate now (<c>true</c>) vs. recurse into their parts without evaluating
    ///         (<c>false</c>, the recursion-safe form used while a conditional is mid-evaluation);</item>
    ///   <item>function parameter positions: marked as instantiated (<c>true</c>, gates the callback comparison
    ///         rule) vs. left unmarked (<c>false</c>);</item>
    ///   <item>records: fields/index preserving (<c>true</c> — see the NOTE) vs. additionally signature preserving
    ///         (<c>false</c>, which #316 needs so <c>T extends new (...) =&gt; infer U</c> can bind U);</item>
    ///   <item>indexed access: concrete accesses collapsed to the member type (<c>true</c>) vs. left as a
    ///         deferred node (<c>false</c>; the conditional machinery resolves these itself).</item>
    /// </list>
    /// Keeping ONE switch means a newly added <see cref="TypeInfo"/> variant is substituted on both paths —
    /// the conditional copy previously fell through <c>SpreadType</c>/<c>MappedType</c>/<c>RecursiveTypeAlias</c>
    /// to <c>_ =&gt; type</c>, silently returning a type parameter inside any of them un-substituted (#1106).
    /// </summary>
    private TypeInfo Substitute(TypeInfo type, Dictionary<string, TypeInfo> substitutions, bool evalConditionals)
    {
        TypeInfo Sub(TypeInfo t) => Substitute(t, substitutions, evalConditionals);
        TypeInfo result = type switch
        {
            TypeInfo.TypeParameter tp =>
                substitutions.TryGetValue(tp.Name, out var sub) ? sub : type,
            // A checked generic predicate must carry its call-site type inside the
            // wrapper, so guard queries can consume the authoritative return fact.
            TypeInfo.TypePredicate predicate =>
                predicate with { PredicateType = Sub(predicate.PredicateType) },
            TypeInfo.Array arr =>
                new TypeInfo.Array(Sub(arr.ElementType), arr.IsReadonly),
            TypeInfo.Promise promise =>
                new TypeInfo.Promise(Sub(promise.ValueType)),
            TypeInfo.Iterator iterator =>
                iterator with { ElementType = Sub(iterator.ElementType) },
            TypeInfo.Generator generator =>
                new TypeInfo.Generator(Sub(generator.YieldType)) { ReturnType = Sub(generator.ReturnType), NextType = Sub(generator.NextType) },
            TypeInfo.AsyncGenerator generator =>
                new TypeInfo.AsyncGenerator(Sub(generator.YieldType)) { ReturnType = Sub(generator.ReturnType), NextType = Sub(generator.NextType) },
            TypeInfo.FunctionSupertype => type,
            TypeInfo.GenericFunction generic => SubstituteGenericMethod(generic, substitutions, evalConditionals),
            TypeInfo.OverloadSet overloaded => new TypeInfo.OverloadSet(overloaded.Signatures.Select(Sub).ToList()),
            TypeInfo.Function func =>
                new TypeInfo.Function(
                    func.ParamTypes.Select(Sub).ToList(),
                    Sub(func.ReturnType),
                    func.RequiredParams,
                    func.HasRestParam,
                    ThisType: null,
                    ParamNames: func.ParamNames,
                    // Marking instantiated parameter positions gates the callback comparison rule; only the
                    // assignability path (evalConditionals) needs it. The conditional path leaves them unmarked.
                    InstantiatedTypeParamPositions: evalConditionals
                        ? MarkInstantiatedParamPositions(func, substitutions)
                        : null) { WrittenCallSignature = func.WrittenCallSignature },
            TypeInfo.Tuple tuple =>
                SubstituteTupleWithFlattening(tuple, substitutions, evalConditionals),
            TypeInfo.SpreadType spread =>
                new TypeInfo.SpreadType(Sub(spread.Inner)),
            TypeInfo.Union union =>
                new TypeInfo.Union(union.Types.Select(Sub).ToList()),
            TypeInfo.Intersection intersection =>
                CollapseSubstitutedIntersection(intersection.Types.Select(Sub).ToList()),
            // Assignability path (evalConditionals): fields and indices. Preserving call/construct signatures here
            // would feed generic construct-signature *assignment* relating (which erases/instantiates via
            // Substitute) types it does not yet compare correctly, regressing
            // assignmentCompatWithConstructSignatures. The conditional-type path that #316 needs preserves
            // them (SubstituteRecordMembers).
            TypeInfo.Record rec =>
                evalConditionals
                    ? new TypeInfo.Record(
                        SubstituteFields(rec.Fields, Sub),
                        StringIndexType: rec.StringIndexType is { } stringIndex ? Sub(stringIndex) : null,
                        NumberIndexType: rec.NumberIndexType is { } numberIndex ? Sub(numberIndex) : null,
                        SymbolIndexType: rec.SymbolIndexType is { } symbolIndex ? Sub(symbolIndex) : null,
                        OptionalFields: rec.OptionalFields,
                        IsReadonly: rec.IsReadonly,
                        GetterOnlyFields: rec.GetterOnlyFields,
                        MethodMembers: rec.MethodMembers,
                        ReadonlyFields: rec.ReadonlyFields)
                    : SubstituteRecordMembers(rec, Sub),
            TypeInfo.InstantiatedGeneric ig =>
                new TypeInfo.InstantiatedGeneric(
                    ig.GenericDefinition,
                    ig.TypeArguments.Select(Sub).ToList()),
            // Class type references are represented as Instance(InstantiatedGeneric). Recurse
            // through the wrapper so substituting Base<T>.member: Foo<T> under Base<U> produces
            // Foo<U>, rather than leaving the nested generic argument open.
            TypeInfo.Instance instance =>
                new TypeInfo.Instance(Sub(instance.ClassType)),
            // Handle new mapped type constructs
            TypeInfo.KeyOf keyOf =>
                new TypeInfo.KeyOf(Sub(keyOf.SourceType)),
            TypeInfo.TypeOf => type, // typeof doesn't contain type parameters, return as-is
            TypeInfo.MappedType mapped =>
                new TypeInfo.MappedType(
                    mapped.ParameterName,
                    Sub(mapped.Constraint),
                    // A mapped value may depend on the mapped parameter even while an
                    // outer generic is being instantiated. Evaluating a conditional here
                    // (before the mapped parameter has a concrete key) permanently selects
                    // the wrong branch. Expansion substitutes the key and evaluates it.
                    Substitute(mapped.ValueType, substitutions, evalConditionals: false),
                    mapped.Modifiers,
                    mapped.AsClause != null ? Sub(mapped.AsClause) : null),
            TypeInfo.IndexedAccess ia =>
                evalConditionals
                    // Collapse a fully concrete access to the member type; a generic one stays deferred.
                    ? SimplifyConcreteIndexedAccess(Sub(ia.ObjectType), Sub(ia.IndexType))
                    // The conditional machinery resolves indexed accesses itself (EvaluateConditionalType),
                    // so leave the node deferred here.
                    : new TypeInfo.IndexedAccess(Sub(ia.ObjectType), Sub(ia.IndexType)),
            // Conditional types: evaluate with current substitutions, or (recursion-safe form) substitute
            // into the parts without evaluating — preserving distributivity.
            TypeInfo.ConditionalType cond =>
                evalConditionals
                    ? EvaluateConditionalType(cond, substitutions)
                    : new TypeInfo.ConditionalType(
                        Sub(cond.CheckType),
                        Sub(cond.ExtendsType),
                        Sub(cond.TrueType),
                        Sub(cond.FalseType))
                      { IsDistributive = cond.IsDistributive },
            // Inferred type parameters: substitute if bound, else keep as-is (substituting any
            // outer type parameters referenced by the constraint)
            TypeInfo.InferredTypeParameter infer =>
                substitutions.TryGetValue(infer.Name, out var inferSub)
                    ? inferSub
                    : infer.Constraint is { } inferConstraint
                        ? infer with { Constraint = Sub(inferConstraint) }
                        : type,
            // Recursive type alias: substitute type arguments if present
            TypeInfo.RecursiveTypeAlias rta =>
                rta.TypeArguments is { Count: > 0 }
                    ? new TypeInfo.RecursiveTypeAlias(
                        rta.AliasName,
                        rta.TypeArguments.Select(Sub).ToList())
                    : rta,
            // Primitives, Any, Void, Never, Unknown, Null pass through unchanged
            _ => type
        };
        if (!evalConditionals || type is not TypeInfo.ConditionalType)
            DeferredTypeAliasPresentation.Substitute(type, result, Sub);
        InstantiatedRestTuplePresentation.Capture(type, result);
        SourceTypeMemberOrder.Copy(type, result);
        CopyEditorSignatureMetadata(type, result);
        if (!ReferenceEquals(type, result) && _typeMap.GetClassMethodImplementation(type) is { } implementation)
        {
            TypeInfo substitutedCallable = result switch
            {
                TypeInfo.Function function => function,
                TypeInfo.GenericFunction generic => generic,
                _ => Substitute(
                    ClassMethodCallable(implementation, _classMethodImplementationParameters.GetValueOrDefault(implementation)),
                    substitutions, evalConditionals)
            };
            var substitutedImplementation = ClassMethodImplementation(substitutedCallable);
            _classMethodImplementationParameters[substitutedImplementation] =
                substitutedCallable is TypeInfo.GenericFunction genericCallable ? genericCallable.TypeParams : null;
            _typeMap.SetClassMethodImplementation(result, substitutedImplementation);
            if (result is TypeInfo.OverloadSet overloads)
                RegisterEditorPublicSignatures(result, overloads.Signatures);
        }
        return result;
    }

    private TypeInfo.GenericFunction SubstituteGenericMethod(
        TypeInfo.GenericFunction method, Dictionary<string, TypeInfo> substitutions, bool evalConditionals)
    {
        // A method's own parameters shadow equally named containing-class parameters. Outer
        // parameters still participate in its constraints, defaults and callable signature.
        var ownNames = method.TypeParams.Select(parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
        var scoped = substitutions.Where(pair => !ownNames.Contains(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (scoped.Count == 0) return method;
        var introducedNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var replacement in scoped.Values) CollectSubstitutionParameterNames(replacement, introducedNames);
        var reservedNames = new HashSet<string>(introducedNames.Concat(ownNames), StringComparer.Ordinal);
        var renamedNames = method.TypeParams.Select(parameter =>
        {
            string name = parameter.Name;
            if (introducedNames.Contains(name))
            {
                int suffix = 1;
                while (!reservedNames.Add(name = $"{parameter.Name}_{suffix++}")) { }
            }
            return name;
        }).ToList();
        var parameters = method.TypeParams.Select((parameter, index) => parameter with
            { Name = renamedNames[index], Constraint = null, Default = null }).ToList();
        for (int index = 0; index < parameters.Count; index++) scoped[method.TypeParams[index].Name] = parameters[index];
        for (int pass = 0; pass < parameters.Count; pass++)
        {
            parameters = method.TypeParams.Select((parameter, index) => parameter with
            {
                Name = renamedNames[index],
                Constraint = parameter.Constraint is { } constraint ? Substitute(constraint, scoped, evalConditionals) : null,
                Default = parameter.Default is { } defaultType ? Substitute(defaultType, scoped, evalConditionals) : null,
            }).ToList();
            for (int index = 0; index < parameters.Count; index++) scoped[method.TypeParams[index].Name] = parameters[index];
        }
        return method with
        {
            TypeParams = parameters,
            ParamTypes = method.ParamTypes.Select(parameter => Substitute(parameter, scoped, evalConditionals)).ToList(),
            ReturnType = Substitute(method.ReturnType, scoped, evalConditionals),
            ThisType = method.ThisType is { } thisType ? Substitute(thisType, scoped, evalConditionals) : null,
        };
    }

    private static void CollectSubstitutionParameterNames(TypeInfo type, HashSet<string> names)
    {
        HashSet<TypeInfo> visited = new(ReferenceEqualityComparer.Instance);
        void Visit(TypeInfo current)
        {
            if (!visited.Add(current)) return;
            switch (current)
            {
                case TypeInfo.TypeParameter parameter:
                    names.Add(parameter.Name);
                    if (parameter.Constraint is { } constraint) Visit(constraint);
                    if (parameter.Default is { } defaultType) Visit(defaultType);
                    break;
                case TypeInfo.Array array: Visit(array.ElementType); break;
                case TypeInfo.Promise promise: Visit(promise.ValueType); break;
                case TypeInfo.Union union: foreach (var member in union.Types) Visit(member); break;
                case TypeInfo.Intersection intersection: foreach (var member in intersection.Types) Visit(member); break;
                case TypeInfo.Tuple tuple:
                    foreach (var element in tuple.Elements) Visit(element.Type);
                    if (tuple.RestElementType is { } rest) Visit(rest);
                    break;
                case TypeInfo.Function function:
                    foreach (var parameter in function.ParamTypes) Visit(parameter);
                    Visit(function.ReturnType);
                    if (function.ThisType is { } thisType) Visit(thisType);
                    break;
                case TypeInfo.GenericFunction function:
                    foreach (var parameter in function.TypeParams) Visit(parameter);
                    foreach (var parameter in function.ParamTypes) Visit(parameter);
                    Visit(function.ReturnType);
                    break;
                case TypeInfo.OverloadSet overloads: foreach (var signature in overloads.Signatures) Visit(signature); break;
                case TypeInfo.Record record:
                    foreach (var field in record.Fields.Values) Visit(field);
                    if (record.StringIndexType is { } textIndex) Visit(textIndex);
                    if (record.NumberIndexType is { } numberIndex) Visit(numberIndex);
                    if (record.SymbolIndexType is { } symbolIndex) Visit(symbolIndex);
                    break;
                case TypeInfo.Instance instance: Visit(instance.ResolvedClassType); break;
                case TypeInfo.InstantiatedGeneric instantiated:
                    foreach (var argument in instantiated.TypeArguments) Visit(argument);
                    break;
                case TypeInfo.IndexedAccess indexed: Visit(indexed.ObjectType); Visit(indexed.IndexType); break;
                case TypeInfo.KeyOf key: Visit(key.SourceType); break;
                case TypeInfo.ConditionalType conditional:
                    Visit(conditional.CheckType); Visit(conditional.ExtendsType); Visit(conditional.TrueType); Visit(conditional.FalseType);
                    break;
                case TypeInfo.MappedType mapped:
                    Visit(mapped.Constraint); Visit(mapped.ValueType);
                    if (mapped.AsClause is { } asClause) Visit(asClause);
                    break;
                case TypeInfo.IntrinsicStringType intrinsic: Visit(intrinsic.Inner); break;
                case TypeInfo.TemplateLiteralType template:
                    foreach (var interpolated in template.InterpolatedTypes) Visit(interpolated);
                    break;
                case TypeInfo.SpreadType spread: Visit(spread.Inner); break;
                case TypeInfo.RecursiveTypeAlias alias:
                    foreach (var argument in alias.TypeArguments ?? []) Visit(argument);
                    break;
                default:
                    foreach (var argument in DecomposeBuiltInContainer(current) ?? []) Visit(argument);
                    break;
            }
        }
        Visit(type);
    }

    /// <summary>
    /// Simplifies an indexed access whose object and index are both fully concrete (no remaining
    /// type variables) to the accessed member type — e.g. <c>Part[][number]</c> ⇒ <c>Part</c>,
    /// <c>Foo["bar"]</c> ⇒ the member type. A generic object or index is left as a deferred
    /// <see cref="TypeInfo.IndexedAccess"/> so distribution and per-instantiation resolution still
    /// run. Used by <see cref="Substitute"/> so substituting a concrete argument into a <c>T[K]</c>
    /// position (e.g. flattening <c>DeepReadonlyArray&lt;Part[][number]&gt;</c>) collapses the access
    /// instead of carrying an unresolved node that downstream consumers read as <c>any</c> (#365).
    /// </summary>
    private TypeInfo SimplifyConcreteIndexedAccess(TypeInfo objectType, TypeInfo indexType)
    {
        if (IsGenericTypeShape(objectType) || IsGenericTypeShape(indexType))
            return new TypeInfo.IndexedAccess(objectType, indexType);
        return ResolveIndexedAccess(
            new TypeInfo.IndexedAccess(objectType, indexType), new Dictionary<string, TypeInfo>());
    }

    private static FrozenDictionary<string, TypeInfo> SubstituteFields(
        FrozenDictionary<string, TypeInfo> fields, Func<TypeInfo, TypeInfo> sub)
    {
        // The old ToDictionary call always selected the default comparer.
        Dictionary<string, TypeInfo>? copy = fields.Comparer == EqualityComparer<string>.Default ||
            fields.Comparer == StringComparer.Ordinal ? null : new(fields);
        foreach (var (name, type) in fields)
        {
            var result = sub(type);
            if (!ReferenceEquals(type, result))
            {
                copy ??= new(fields);
                copy[name] = result;
            }
        }
        return copy?.ToFrozenDictionary() ?? fields;
    }

    /// <summary>
    /// Rebuilds a record applying <paramref name="sub"/> to every type-carrying member — fields,
    /// index signatures, and the parameter/return types of call and construct signatures — while
    /// preserving structural metadata (optional/readonly/getter-only/method flags). Used by
    /// <see cref="SubstituteWithoutConditionalEval"/>: the naive "copy Fields only" rebuild silently
    /// dropped construct/call signatures and index types, leaving <c>T extends new (...) =&gt; infer
    /// U</c> with an empty object on both sides so U never bound (#316).
    /// </summary>
    private TypeInfo.Record SubstituteRecordMembers(TypeInfo.Record rec, Func<TypeInfo, TypeInfo> sub) =>
        new(
            SubstituteFields(rec.Fields, sub),
            rec.StringIndexType is { } sit ? sub(sit) : null,
            rec.NumberIndexType is { } nit ? sub(nit) : null,
            rec.SymbolIndexType is { } yit ? sub(yit) : null,
            rec.OptionalFields,
            rec.IsReadonly,
            rec.GetterOnlyFields,
            rec.CallSignatures?.Select(cs => CopyEditorSignatureMetadata(cs, cs with
            {
                ParamTypes = cs.ParamTypes.Select(sub).ToList(),
                ReturnType = sub(cs.ReturnType)
            })).ToList(),
            rec.ConstructorSignatures?.Select(cs => CopyEditorSignatureMetadata(cs, cs with
            {
                ParamTypes = cs.ParamTypes.Select(sub).ToList(),
                ReturnType = sub(cs.ReturnType)
            })).ToList(),
            rec.MethodMembers,
            rec.ReadonlyFields);

    /// <summary>
    /// Like <see cref="Substitute"/>, but preserves (and substitutes into) a Record's call/construct
    /// signatures and index types instead of dropping them. Used by relationships where callable
    /// structure is semantically significant: generic signature contextual instantiation/erasure,
    /// generic calls, interface extends (TS2430), and class-extends index signatures (TS2415). General
    /// <see cref="Substitute"/> intentionally keeps its historical call/construct-signature dropping behavior;
    /// these focused paths preserve the full shape.
    /// Records recurse so a nested Record field keeps its signatures too; every non-Record type
    /// delegates to <see cref="Substitute"/> (whose only signature-dropping happens at Record nodes,
    /// which this intercepts).
    /// </summary>
    private TypeInfo SubstitutePreservingSignatures(TypeInfo type, Dictionary<string, TypeInfo> substitutions) =>
        type switch
        {
            TypeInfo.Record rec => SubstituteRecordMembers(rec, t => SubstitutePreservingSignatures(t, substitutions)),
            TypeInfo.TypePredicate predicate => predicate with
            {
                PredicateType = SubstitutePreservingSignatures(predicate.PredicateType, substitutions)
            },
            _ => Substitute(type, substitutions)
        };

    /// <summary>
    /// Substitutes type parameters in a tuple with flattening of spread elements.
    /// When a spread resolves to a concrete tuple, its elements are inlined.
    /// <paramref name="evalConditionals"/> threads through to the element substitutions (see
    /// <see cref="Substitute(TypeInfo, Dictionary{string, TypeInfo}, bool)"/>).
    /// </summary>
    private TypeInfo SubstituteTupleWithFlattening(TypeInfo.Tuple tuple, Dictionary<string, TypeInfo> substitutions, bool evalConditionals)
    {
        List<TypeInfo.TupleElement> newElements = [];
        int newRequiredCount = 0;

        foreach (var elem in tuple.Elements)
        {
            if (elem.Kind == TupleElementKind.Spread)
            {
                var substitutedInner = Substitute(elem.Type, substitutions, evalConditionals);

                // Flatten if spread resolves to concrete tuple
                if (substitutedInner is TypeInfo.Tuple innerTuple)
                {
                    foreach (var innerElem in innerTuple.Elements)
                    {
                        newElements.Add(innerElem);
                        if (innerElem.Kind == TupleElementKind.Required)
                            newRequiredCount++;
                    }
                    // Preserve inner tuple's rest type as trailing spread
                    if (innerTuple.RestElementType != null)
                    {
                        newElements.Add(new TypeInfo.TupleElement(
                            new TypeInfo.Array(innerTuple.RestElementType),
                            TupleElementKind.Spread
                        ));
                    }
                }
                else if (substitutedInner is TypeInfo.Array arr)
                {
                    // Spread of array stays as spread
                    newElements.Add(new TypeInfo.TupleElement(arr, TupleElementKind.Spread, elem.Name));
                }
                else
                {
                    // Unresolved type parameter or other type - keep spread
                    newElements.Add(new TypeInfo.TupleElement(substitutedInner, TupleElementKind.Spread, elem.Name));
                }
            }
            else
            {
                var substitutedType = Substitute(elem.Type, substitutions, evalConditionals);
                newElements.Add(new TypeInfo.TupleElement(substitutedType, elem.Kind, elem.Name));
                if (elem.Kind == TupleElementKind.Required)
                    newRequiredCount++;
            }
        }

        var newRestType = tuple.RestElementType != null
            ? Substitute(tuple.RestElementType, substitutions, evalConditionals)
            : null;

        return new TypeInfo.Tuple(newElements, newRequiredCount, newRestType);
    }

    /// <summary>
    /// Validates spread constraints in a tuple type.
    /// Spread element inner types must be constrained to extend unknown[] or be concrete tuple/array types.
    /// </summary>
    private void ValidateSpreadConstraints(TypeInfo type, Dictionary<string, TypeInfo>? substitutions = null)
    {
        if (type is not TypeInfo.Tuple tuple) return;

        foreach (var elem in tuple.Elements)
        {
            if (elem.Kind != TupleElementKind.Spread) continue;

            var inner = elem.Type;
            if (substitutions != null)
                inner = Substitute(inner, substitutions);

            if (inner is TypeInfo.TypeParameter tp)
            {
                if (tp.Constraint == null || !IsArrayLikeType(tp.Constraint))
                {
                    throw new TypeSystem.Exceptions.TypeCheckException(
                        $" A rest element type must be an array type. " +
                        $"Type parameter '{tp.Name}' is not constrained to an array type.");
                }
            }
            else if (!IsArrayLikeType(inner))
            {
                throw new TypeSystem.Exceptions.TypeCheckException(
                    " A rest element type must be an array type.");
            }
        }
    }

    /// <summary>
    /// Checks if a type is array-like (valid for spread element).
    /// </summary>
    private static bool IsArrayLikeType(TypeInfo type) => type switch
    {
        TypeInfo.Array => true,
        TypeInfo.Tuple => true,
        TypeInfo.Any => true,
        TypeInfo.Unknown => true,
        _ => false
    };

    /// <summary>
    /// Flattens spread elements in tuples when they contain concrete tuple types.
    /// For example, [string, ...[number, boolean]] becomes [string, number, boolean].
    /// </summary>
    private static TypeInfo FlattenTupleSpreads(TypeInfo type)
    {
        if (type is not TypeInfo.Tuple tuple)
            return type;

        // Check if any spread element contains a tuple that needs flattening
        bool needsFlattening = tuple.Elements.Any(e =>
            e.Kind == TupleElementKind.Spread && e.Type is TypeInfo.Tuple);

        if (!needsFlattening)
        {
            // Recursively process nested tuple elements
            var processedElements = tuple.Elements.Select(e =>
                new TypeInfo.TupleElement(FlattenTupleSpreads(e.Type), e.Kind, e.Name)).ToList();
            return new TypeInfo.Tuple(processedElements, tuple.RequiredCount, tuple.RestElementType);
        }

        // Flatten the tuple
        List<TypeInfo.TupleElement> newElements = [];
        int newRequiredCount = 0;

        foreach (var elem in tuple.Elements)
        {
            if (elem.Kind == TupleElementKind.Spread && elem.Type is TypeInfo.Tuple innerTuple)
            {
                // Flatten: inline all elements from the inner tuple
                foreach (var innerElem in innerTuple.Elements)
                {
                    // Recursively flatten nested tuples
                    var flattenedType = FlattenTupleSpreads(innerElem.Type);
                    newElements.Add(new TypeInfo.TupleElement(flattenedType, innerElem.Kind, innerElem.Name));
                    if (innerElem.Kind == TupleElementKind.Required)
                        newRequiredCount++;
                }
                // Preserve inner tuple's rest type as trailing spread
                if (innerTuple.RestElementType != null)
                {
                    newElements.Add(new TypeInfo.TupleElement(
                        new TypeInfo.Array(innerTuple.RestElementType),
                        TupleElementKind.Spread
                    ));
                }
            }
            else
            {
                // Recursively process the element type
                var flattenedType = FlattenTupleSpreads(elem.Type);
                newElements.Add(new TypeInfo.TupleElement(flattenedType, elem.Kind, elem.Name));
                if (elem.Kind == TupleElementKind.Required)
                    newRequiredCount++;
            }
        }

        var newRestType = tuple.RestElementType;
        return new TypeInfo.Tuple(newElements, newRequiredCount, newRestType);
    }
}
