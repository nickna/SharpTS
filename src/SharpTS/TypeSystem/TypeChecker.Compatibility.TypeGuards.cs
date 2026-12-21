using SharpTS.Parsing;

namespace SharpTS.TypeSystem;

/// <summary>
/// Type guard analysis for control-flow based type narrowing.
/// </summary>
public partial class TypeChecker
{
    private bool IsUndefinedValue(Expr expression)
        => expression is Expr.Literal { Value: Runtime.Types.SharpTSUndefined }
            || expression is Expr.Variable { Name.Lexeme: "undefined" }
                && _environment.Get("undefined") is null or TypeInfo.Undefined;

    private static Expr FinalConditionOperand(Expr expression)
    {
        while (true)
            switch (expression)
            {
                case Expr.Grouping grouping: expression = grouping.Expression; break;
                case Expr.Comma comma: expression = comma.Right; break;
                default: return expression;
            }
    }

    private (string? VarName, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzeTypeGuard(Expr condition)
    {
        condition = FinalConditionOperand(condition);
        // Pattern 1: typeof x === "string" or typeof x == "string"
        if (condition is Expr.Binary bin &&
            bin.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL &&
            bin.Left is Expr.Unary { Operator.Type: TokenType.TYPEOF, Right: Expr.Variable v } &&
            bin.Right is Expr.Literal { Value: string typeStr })
        {
            return AnalyzeTypeofGuard(v.Name.Lexeme, typeStr, negated: false);
        }

        // Pattern 1b: "string" === typeof x (reversed operands)
        if (condition is Expr.Binary bin1b &&
            bin1b.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL &&
            bin1b.Right is Expr.Unary { Operator.Type: TokenType.TYPEOF, Right: Expr.Variable v1b } &&
            bin1b.Left is Expr.Literal { Value: string typeStr1b })
        {
            return AnalyzeTypeofGuard(v1b.Name.Lexeme, typeStr1b, negated: false);
        }

        // Pattern 2: typeof x !== "string" or typeof x != "string"
        if (condition is Expr.Binary bin2 &&
            bin2.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL &&
            bin2.Left is Expr.Unary { Operator.Type: TokenType.TYPEOF, Right: Expr.Variable v2 } &&
            bin2.Right is Expr.Literal { Value: string typeStr2 })
        {
            return AnalyzeTypeofGuard(v2.Name.Lexeme, typeStr2, negated: true);
        }

        // Pattern 3: x instanceof ClassName
        if (condition is Expr.Binary bin3 &&
            bin3.Operator.Type == TokenType.INSTANCEOF &&
            bin3.Left is Expr.Variable v3 &&
            bin3.Right is Expr.Variable classVar)
        {
            return AnalyzeInstanceofGuard(v3.Name.Lexeme, classVar.Name);
        }

        // Pattern 4: x === null or x == null. A LOOSE `==` against EITHER null or undefined narrows
        // away BOTH (JS: `null == undefined`); only STRICT `===` narrows away just the one compared.
        if (condition is Expr.Binary bin4 &&
            bin4.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL &&
            bin4.Left is Expr.Variable v4 &&
            bin4.Right is Expr.Literal { Value: null })
        {
            return AnalyzeNullCheck(v4.Name.Lexeme, checkingForNull: true, negated: false, checkBoth: bin4.Operator.Type == TokenType.EQUAL_EQUAL);
        }

        // Pattern 4b: null === x (reversed)
        if (condition is Expr.Binary bin4b &&
            bin4b.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL &&
            bin4b.Right is Expr.Variable v4b &&
            bin4b.Left is Expr.Literal { Value: null })
        {
            return AnalyzeNullCheck(v4b.Name.Lexeme, checkingForNull: true, negated: false, checkBoth: bin4b.Operator.Type == TokenType.EQUAL_EQUAL);
        }

        // Pattern 5: x !== null or x != null
        if (condition is Expr.Binary bin5 &&
            bin5.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL &&
            bin5.Left is Expr.Variable v5 &&
            bin5.Right is Expr.Literal { Value: null })
        {
            return AnalyzeNullCheck(v5.Name.Lexeme, checkingForNull: true, negated: true, checkBoth: bin5.Operator.Type == TokenType.BANG_EQUAL);
        }

        // Note: Property null checks (x.prop !== null) are handled by the
        // NarrowingPath-based AnalyzePathTypeGuard below

        // Pattern 6: x === undefined (a lexical binding can shadow the global)
        if (condition is Expr.Binary bin6 &&
            bin6.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL &&
            bin6.Left is Expr.Variable v6 &&
            IsUndefinedValue(bin6.Right))
        {
            return AnalyzeNullCheck(v6.Name.Lexeme, checkingForNull: false, negated: false, checkBoth: bin6.Operator.Type == TokenType.EQUAL_EQUAL);
        }

        // Pattern 6b: undefined === x (reversed)
        if (condition is Expr.Binary bin6b &&
            bin6b.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL &&
            bin6b.Right is Expr.Variable v6b &&
            IsUndefinedValue(bin6b.Left))
        {
            return AnalyzeNullCheck(v6b.Name.Lexeme, checkingForNull: false, negated: false, checkBoth: bin6b.Operator.Type == TokenType.EQUAL_EQUAL);
        }

        // Pattern 7: x !== undefined
        if (condition is Expr.Binary bin7 &&
            bin7.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL &&
            bin7.Left is Expr.Variable v7 &&
            IsUndefinedValue(bin7.Right))
        {
            return AnalyzeNullCheck(v7.Name.Lexeme, checkingForNull: false, negated: true, checkBoth: bin7.Operator.Type == TokenType.BANG_EQUAL);
        }

        // Pattern 7b: x === <literal> / x !== <literal> (string/number/boolean literal equality).
        // null/undefined literals are handled by Patterns 4-7 above; LiteralTypeFor
        // returns null for them so this pattern never double-handles.
        if (condition is Expr.Binary binLit &&
            binLit.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL
                or TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL)
        {
            bool negatedLit = binLit.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL;
            if (binLit.Left is Expr.Variable vLit &&
                binLit.Right is Expr.Literal { Value: var litVal } &&
                LiteralTypeFor(litVal) is TypeInfo litType)
            {
                return AnalyzeLiteralEqualityGuard(vLit.Name.Lexeme, litType, negatedLit);
            }
            if (binLit.Right is Expr.Variable vLitR &&
                binLit.Left is Expr.Literal { Value: var litValR } &&
                LiteralTypeFor(litValR) is TypeInfo litTypeR)
            {
                return AnalyzeLiteralEqualityGuard(vLitR.Name.Lexeme, litTypeR, negatedLit);
            }
        }

        // Pattern 8: "prop" in x (in operator narrowing)
        if (condition is Expr.Binary bin8 &&
            bin8.Operator.Type == TokenType.IN &&
            bin8.Left is Expr.Literal { Value: string propName } &&
            bin8.Right is Expr.Variable v8)
        {
            return AnalyzeInOperatorGuard(v8.Name.Lexeme, propName);
        }

        // Pattern 9: x.kind === "literal" (discriminated union narrowing)
        if (condition is Expr.Binary bin9 &&
            bin9.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL
                or TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL &&
            bin9.Left is Expr.Get { Object: Expr.Variable v9, Name: var propToken } &&
            bin9.Right is Expr.Literal { Value: string literalValue })
        {
            var guard = AnalyzeDiscriminatedUnionGuard(
                v9.Name.Lexeme, propToken.Lexeme, literalValue);
            return bin9.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL
                ? (guard.VarName, guard.ExcludedType, guard.NarrowedType)
                : guard;
        }

        // Pattern 9b: "literal" === x.kind (reversed)
        if (condition is Expr.Binary bin9b &&
            bin9b.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL
                or TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL &&
            bin9b.Right is Expr.Get { Object: Expr.Variable v9b, Name: var propToken9b } &&
            bin9b.Left is Expr.Literal { Value: string literalValue9b })
        {
            var guard = AnalyzeDiscriminatedUnionGuard(
                v9b.Name.Lexeme, propToken9b.Lexeme, literalValue9b);
            return bin9b.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL
                ? (guard.VarName, guard.ExcludedType, guard.NarrowedType)
                : guard;
        }

        // Pattern 9c: truthiness of a boolean-literal discriminant (`if (!result.changed)`).
        // Narrow the containing union, not only the property path, so an early return/continue
        // exposes members that exist solely on the surviving constituent.
        bool propertyNegated = false;
        Expr propertyCondition = condition;
        while (propertyCondition is Expr.Grouping grouping)
            propertyCondition = grouping.Expression;
        if (propertyCondition is Expr.Unary { Operator.Type: TokenType.BANG } unary)
        {
            propertyNegated = true;
            propertyCondition = unary.Right;
            while (propertyCondition is Expr.Grouping grouping)
                propertyCondition = grouping.Expression;
        }
        if (propertyCondition is Expr.Get
            {
                Object: Expr.Variable propertyVariable,
                Name: var booleanProperty
            })
        {
            var guard = AnalyzeBooleanDiscriminantTruthinessGuard(
                propertyVariable.Name.Lexeme,
                booleanProperty.Lexeme);
            if (guard.VarName is not null)
                return propertyNegated
                    ? (guard.VarName, guard.ExcludedType, guard.NarrowedType)
                    : guard;
        }

        // Pattern 10: Array.isArray(x)
        if (condition is Expr.Call call &&
            call.Callee is Expr.Get { Object: Expr.Variable { Name.Lexeme: "Array" }, Name.Lexeme: "isArray" } &&
            call.Arguments.Count == 1 &&
            call.Arguments[0] is Expr.Variable v10)
        {
            return AnalyzeArrayIsArrayGuard(v10.Name.Lexeme);
        }

        return (null, null, null);
    }

    /// <summary>
    /// Finds the parameter index for a given parameter name in a function type.
    /// Returns -1 if parameter names are not available or the name is not found.
    /// </summary>
    private static int FindParameterIndex(TypeInfo funcType, string paramName)
    {
        List<string>? paramNames = funcType switch
        {
            TypeInfo.Function f => f.ParamNames,
            TypeInfo.GenericFunction gf => gf.ParamNames,
            _ => null
        };

        if (paramNames == null) return 0; // Fallback to first param for backwards compatibility
        int index = paramNames.IndexOf(paramName);
        return index >= 0 ? index : 0; // Fallback to first param if not found
    }

    /// <summary>
    /// Analyzes a declared type predicate, such as isString(x) or Error.isError(box.value).
    /// Returns narrowing information for the path passed as the guarded argument.
    /// </summary>
    private (Narrowing.NarrowingPath? Path, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzeTypePredicateCall(Expr.Call call)
    {
        // Get the callee's type
        TypeInfo? calleeType = _typeMap.Get(call.Callee);

        // Handle direct function calls: isString(x)
        if (calleeType is null && call.Callee is Expr.Variable funcVar)
        {
            calleeType = _environment.Get(funcVar.Name.Lexeme);
        }
        // Handle method calls: obj.isString(x)
        else if (calleeType is null && call.Callee is Expr.Get getExpr)
        {
            if (_typeMap.Get(getExpr.Object) is { } objType)
                calleeType = GetMemberType(objType, getExpr.Name.Lexeme);
        }

        if (calleeType == null) return (null, null, null);

        // Handle GenericFunction by checking if it has a predicate return type
        TypeInfo? returnType = _typeMap.Get(call) as TypeInfo.TypePredicate ?? (calleeType switch
        {
            TypeInfo.Function func => func.ReturnType,
            TypeInfo.GenericFunction gf => gf.ReturnType,
            _ => null
        });

        // Check for type predicate return type (not assertion - those are handled differently)
        if (returnType is TypeInfo.TypePredicate pred && !pred.IsAssertion)
        {
            // Look up the parameter index by name from the function type
            int paramIndex = FindParameterIndex(calleeType, pred.ParameterName);
            if (paramIndex >= 0 && paramIndex < call.Arguments.Count &&
                ExtractNarrowingPath(call.Arguments[paramIndex]) is { } path &&
                Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path))
            {
                TypeInfo? currentType = CheckedGuardExpressionType(call.Arguments[paramIndex]);

                TypeInfo narrowedType = pred.PredicateType;

                // A generic predicate (`isFunction<T>(value: T): value is Extract<T, Function>`)
                // narrows by the predicate type INSTANTIATED at this call site — the declaration
                // form references the callee's own type parameters, which mean nothing here.
                // `isFunction(x)` with `x: string | (() => string)` must narrow to `() => string`
                // (the conditional distributes over the inferred union), not to a dangling
                // `T extends Function ? T : never`.
                if (_typeMap.Get(call) is not TypeInfo.TypePredicate &&
                    calleeType is TypeInfo.GenericFunction predGf && predGf.TypeParams.Count > 0)
                {
                    var argTypes = call.Arguments
                        .Select(a => _typeMap.Get(a) ?? (a is Expr.Variable v ? _environment.Get(v.Name.Lexeme) : null))
                        .ToList();
                    if (argTypes.Any(type => type is null)) return (null, null, null);
                    var typeArgs = InferTypeArguments(predGf, argTypes.OfType<TypeInfo>().ToList());
                    var subs = new Dictionary<string, TypeInfo>();
                    for (int i = 0; i < predGf.TypeParams.Count && i < typeArgs.Count; i++)
                        subs[predGf.TypeParams[i].Name] = typeArgs[i];
                    narrowedType = Substitute(narrowedType, subs);
                }

                TypeInfo? excludedType = currentType != null
                    ? ExcludeTypeFromUnion(currentType, narrowedType)
                    : null;

                return (path, narrowedType, excludedType);
            }
        }

        return (null, null, null);
    }

    /// <summary>
    /// Excludes a type from a union, returning the remaining types.
    /// </summary>
    private static TypeInfo? ExcludeTypeFromUnion(TypeInfo source, TypeInfo toExclude)
    {
        if (source is TypeInfo.Union union)
        {
            var remaining = union.FlattenedTypes
                .Where(t => t.ToString() != toExclude.ToString())
                .ToList();

            if (remaining.Count == 0) return TypeInfo.Never.Shared;
            if (remaining.Count == 1) return remaining[0];
            return new TypeInfo.Union(remaining);
        }

        // If source equals toExclude, nothing remains
        if (source.ToString() == toExclude.ToString())
            return TypeInfo.Never.Shared;

        // Otherwise, the type doesn't change in else branch
        return source;
    }

    /// <summary>
    /// Analyzes typeof type guards like `typeof x === "string"`.
    /// </summary>
    private (string? VarName, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzeTypeofGuard(
        string varName, string typeStr, bool negated)
    {
        var currentType = _environment.Get(varName);
        if (currentType == null) return (null, null, null);
        var (narrowedType, excludedType) = AnalyzeTypeofGuard(currentType, typeStr, negated);
        return (varName, narrowedType, excludedType);
    }

    private (TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzeTypeofGuard(
        TypeInfo currentType, string typeStr, bool negated, HashSet<TypeInfo>? activeParameters = null)
    {
        currentType = RefreshCompletedInterfaceBinding(currentType);
        // Handle unknown type narrowing - typeof checks narrow unknown to specific types
        if (currentType is TypeInfo.Unknown)
        {
            TypeInfo? narrowedType = TypeofStringToType(typeStr);
            // Excluded type remains unknown (we don't know what else it could be)
            if (negated)
                return (TypeInfo.Unknown.Shared, narrowedType);
            return (narrowedType, TypeInfo.Unknown.Shared);
        }

        // Handle any type narrowing
        if (currentType is TypeInfo.Any)
        {
            TypeInfo? narrowedType = TypeofStringToType(typeStr);
            if (negated)
                return (TypeInfo.Any.Shared, narrowedType);
            return (narrowedType, TypeInfo.Any.Shared);
        }

        if (currentType is TypeInfo.Union union)
        {
            var projections = union.FlattenedTypes.Select(type =>
                AnalyzeTypeofGuard(type, typeStr, false, activeParameters)).ToList();
            TypeInfo narrowedType = UnionTypeofProjections(projections.Select(projection => projection.NarrowedType));
            TypeInfo excludedType = UnionTypeofProjections(projections.Select(projection => projection.ExcludedType));

            if (negated)
                return (excludedType, narrowedType);
            return (narrowedType, excludedType);
        }

        if (currentType is TypeInfo.TypeParameter parameter)
        {
            activeParameters ??= new(ReferenceEqualityComparer.Instance);
            if (!activeParameters.Add(parameter)) return (parameter, parameter);
            try
            {
                var implied = TypeofStringToType(typeStr);
                var constraint = parameter.Constraint;
                bool openConstraint = constraint is null or TypeInfo.Any or TypeInfo.Unknown;
                var projected = constraint is null or TypeInfo.Any or TypeInfo.Unknown
                    ? (NarrowedType: implied, ExcludedType: (TypeInfo?)parameter)
                    : AnalyzeTypeofGuard(constraint, typeStr, false, activeParameters);
                TypeInfo narrowed = projected.NarrowedType is null or TypeInfo.Never
                    ? TypeInfo.Never.Shared
                    : projected.ExcludedType is TypeInfo.Never ? parameter
                    : new TypeInfo.Intersection([parameter, projected.NarrowedType]);
                if (openConstraint && typeStr == "object")
                    narrowed = new TypeInfo.Intersection([parameter, new TypeInfo.Union([TypeInfo.Object.Shared, TypeInfo.Null.Shared])]);
                // Keep the source parameter itself, rather than manufacturing a new
                // parameter/owner or replacing its declaration with its constraint.
                TypeInfo excluded = projected.ExcludedType is null or TypeInfo.Never
                    ? TypeInfo.Never.Shared
                    : openConstraint ? parameter
                    : new TypeInfo.Intersection([parameter, projected.ExcludedType]);
                return negated ? (excluded, narrowed) : (narrowed, excluded);
            }
            finally { activeParameters.Remove(parameter); }
        }

        // Non-union type: check if current type matches typeof
        if (TypeMatchesTypeof(currentType, typeStr))
        {
            // Current type matches - narrowed stays same, excluded is never
            if (negated)
                return (TypeInfo.Never.Shared, currentType);
            return (currentType, TypeInfo.Never.Shared);
        }
        else
        {
            // A structural supertype can also admit a primitive or callable value
            // (for example { length: number } admits string). Keep its false edge
            // and project the matching implied type without dropping members to any.
            if (IsStructuralTypeofDomain(currentType) && TypeofStringToType(typeStr) is { } implied &&
                IsCompatible(currentType, implied))
                return negated ? (currentType, implied) : (implied, currentType);
            // Current type doesn't match - narrowed is never, excluded stays same
            if (negated)
                return (currentType, TypeInfo.Never.Shared);
            return (TypeInfo.Never.Shared, currentType);
        }
    }

    /// <summary>
    /// Converts a typeof result string to the corresponding TypeInfo.
    /// </summary>
    private static TypeInfo? TypeofStringToType(string typeStr) => typeStr switch
    {
        "string" => TypeInfo.String.Shared,
        "number" => TypeInfo.Primitive.Number,
        "boolean" => TypeInfo.Primitive.Boolean,
        "bigint" => TypeInfo.BigInt.Shared,
        // Narrow to a permissive function type: accepts any args, returns any.
        // Without a rest param the type would constrain callers to 0 args,
        // breaking common patterns like `if (typeof cb === 'function') cb(err, val)`.
        "function" => new TypeInfo.Function(
            [new TypeInfo.Array(TypeInfo.Any.Shared)],
            TypeInfo.Any.Shared,
            RequiredParams: 0,
            HasRestParam: true),
        "object" => TypeInfo.Object.Shared,
        "symbol" => TypeInfo.Symbol.Shared,
        "undefined" => TypeInfo.Undefined.Shared,
        _ => null
    };

    /// <summary>
    /// Analyzes instanceof type guards like `x instanceof Dog`.
    /// </summary>
    private (string? VarName, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzeInstanceofGuard(
        string varName, Token classToken)
    {
        var currentType = _environment.Get(varName);
        if (currentType == null) return (null, null, null);

        // The no-library native Error constructors are value fallbacks, not class bindings.
        // Do not project a same-named source value, type parameter, or namespace member.
        if (currentType is TypeInfo.Any or TypeInfo.Unknown &&
            Runtime.BuiltIns.BuiltInNames.IsErrorTypeName(classToken.Lexeme) &&
            _environment.Get(classToken.Lexeme) is null &&
            _environment.GetValueBinding(classToken.Lexeme) is null &&
            _currentMergedNamespace?.Values.ContainsKey(classToken.Lexeme) != true)
        {
            return (varName, new TypeInfo.Error(classToken.Lexeme), currentType);
        }

        // Loaded libraries bind Error as a constructor interface. Only the captured native
        // value binding can use its selected-library instance projection; local aliases and
        // unrelated constructable interfaces keep the existing class-resolution path.
        if (currentType is TypeInfo.Any or TypeInfo.Unknown &&
            _defaultLibraryErrorBindings.TryGetValue(classToken.Lexeme, out var errorBinding) &&
            ReferenceEquals(_environment.GetValueBinding(classToken.Lexeme), errorBinding) &&
            _environment.Get(classToken.Lexeme) is TypeInfo.Interface errorConstructor &&
            ProjectDefaultLibraryErrorHeritage(new Expr.Variable(classToken), errorConstructor)
                is TypeInfo.Class errorClass)
        {
            return (varName, new TypeInfo.Instance(errorClass), currentType);
        }

        // Look up the class
        var classType = _environment.GetTypeBinding(classToken.Lexeme) ?? _environment.Get(classToken.Lexeme);
        if (classType == null) return (null, null, null);

        // Determine the instance type we're narrowing to
        TypeInfo instanceType;
        if (classType is TypeInfo.Class cls)
        {
            instanceType = new TypeInfo.Instance(cls);
        }
        else if (classType is TypeInfo.MutableClass mc)
        {
            instanceType = new TypeInfo.Instance(mc.Frozen ?? (TypeInfo)mc);
        }
        else if (classType is TypeInfo.Instance inst)
        {
            instanceType = inst;
        }
        else
        {
            // Not a class - can't narrow
            return (null, null, null);
        }

        // If current type is a union containing the class or its subclasses, narrow
        if (currentType is TypeInfo.Union union)
        {
            var flattenedTypes = union.FlattenedTypes;
            var matching = new List<TypeInfo>();
            var nonMatching = new List<TypeInfo>();

            foreach (var t in flattenedTypes)
            {
                if (IsInstanceOf(t, classType))
                    matching.Add(t);
                else
                    nonMatching.Add(t);
            }

            TypeInfo? narrowedType = matching.Count == 0 ? instanceType : // Narrow to the class if no match
                matching.Count == 1 ? matching[0] : new TypeInfo.Union(matching);
            TypeInfo? excludedType = nonMatching.Count == 0 ? null :
                nonMatching.Count == 1 ? nonMatching[0] : new TypeInfo.Union(nonMatching);

            return (varName, narrowedType, excludedType);
        }

        // For non-union types (e.g., base class), narrow to the specific class
        if (currentType is TypeInfo.Instance currentInst)
        {
            // If checking instanceof a subclass, narrow to that subclass
            return (varName, instanceType, currentType);
        }

        // For any/unknown types, narrow to the instance type
        if (currentType is TypeInfo.Any or TypeInfo.Unknown)
        {
            return (varName, instanceType, currentType);
        }

        return (varName, instanceType, currentType);
    }

    /// <summary>
    /// Checks if a type is an instance of a class or its subclass.
    /// </summary>
    private bool IsInstanceOf(TypeInfo type, TypeInfo classType)
    {
        if (type is not TypeInfo.Instance inst) return false;

        TypeInfo.Class? targetClass = classType switch
        {
            TypeInfo.Class c => c,
            TypeInfo.MutableClass mc => mc.Frozen,
            TypeInfo.Instance i when i.ClassType is TypeInfo.Class ic => ic,
            _ => null
        };

        if (targetClass == null) return false;

        TypeInfo? current = inst.ClassType switch
        {
            TypeInfo.Class c => c,
            TypeInfo.MutableClass mc => mc.Frozen,
            _ => null
        };

        while (current != null)
        {
            if (GetClassName(current) == targetClass.Name) return true;
            current = GetSuperclass(current);
        }

        return false;
    }

    /// <summary>
    /// Analyzes null/undefined equality checks like `x === null` or `x !== undefined`.
    /// </summary>
    private (string? VarName, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzeNullCheck(
        string varName, bool checkingForNull, bool negated, bool checkBoth = false)
    {
        var currentType = _environment.Get(varName);
        if (currentType == null) return (null, null, null);

        // checkBoth: a LOOSE comparison (`== null`/`!= null`/`== undefined`/`!= undefined`) against
        // EITHER literal narrows away BOTH null and undefined — JS's abstract equality treats them
        // as mutually `==`-equal (`null == undefined` is true) — unlike a STRICT `===`/`!==`
        // comparison, which narrows away only the specific one compared.
        bool IsNullish(TypeInfo t) => checkBoth
            ? t is TypeInfo.Null or TypeInfo.Undefined
            : checkingForNull ? t is TypeInfo.Null : t is TypeInfo.Undefined;

        TypeInfo nullishType = checkBoth
            ? new TypeInfo.Union([TypeInfo.Null.Shared, TypeInfo.Undefined.Shared])
            : checkingForNull ? TypeInfo.Null.Shared : TypeInfo.Undefined.Shared;

        if (currentType is TypeInfo.Intersection intersection &&
            intersection.FlattenedTypes.Any(t => t is TypeInfo.Union facet && facet.FlattenedTypes.Any(IsNullish)))
        {
            // Generic typeof projections retain T alongside their selected domain.
            // Exclude null from that domain without replacing the source parameter.
            var nonNullishFacets = intersection.FlattenedTypes.Select(t => t is TypeInfo.Union facet
                ? UnionTypeofProjections(facet.FlattenedTypes.Where(member => !IsNullish(member)))
                : t).ToList();
            TypeInfo nonNullishType = nonNullishFacets.Any(t => t is TypeInfo.Never)
                ? TypeInfo.Never.Shared : new TypeInfo.Intersection(nonNullishFacets);
            TypeInfo nullishResult = new TypeInfo.Intersection([currentType, nullishType]);
            return negated ? (varName, nonNullishType, nullishResult) : (varName, nullishResult, nonNullishType);
        }

        if (currentType is TypeInfo.Union union)
        {
            var flattenedTypes = union.FlattenedTypes;
            var nonNullish = flattenedTypes.Where(t => !IsNullish(t)).ToList();
            var nullish = flattenedTypes.Where(IsNullish).ToList();

            TypeInfo? nonNullishType = nonNullish.Count == 0 ? TypeInfo.Never.Shared :
                nonNullish.Count == 1 ? nonNullish[0] : new TypeInfo.Union(nonNullish);
            TypeInfo? nullishResultType = nullish.Count == 0 ? nullishType :
                nullish.Count == 1 ? nullish[0] : new TypeInfo.Union(nullish);

            // if (x === null) -> then: null, else: non-null
            // if (x !== null) -> then: non-null, else: null
            if (negated)
                return (varName, nonNullishType, nullishResultType);
            return (varName, nullishResultType, nonNullishType);
        }

        // Non-union type: if it's nullable, we can still narrow
        if (currentType is TypeInfo.Null && (checkingForNull || checkBoth))
        {
            if (negated)
                return (varName, TypeInfo.Never.Shared, currentType);
            return (varName, currentType, TypeInfo.Never.Shared);
        }
        if (currentType is TypeInfo.Undefined && (!checkingForNull || checkBoth))
        {
            if (negated)
                return (varName, TypeInfo.Never.Shared, currentType);
            return (varName, currentType, TypeInfo.Never.Shared);
        }

        // Type is not nullable - narrowing has no effect
        return (null, null, null);
    }

    /// <summary>
    /// Maps a literal AST value to its literal type for equality narrowing.
    /// Returns null for values that don't participate (null/undefined have their
    /// own guard patterns).
    /// </summary>
    private static TypeInfo? LiteralTypeFor(object? value) => value switch
    {
        string s => new TypeInfo.StringLiteral(s),
        int i => new TypeInfo.NumberLiteral(i),
        double d => new TypeInfo.NumberLiteral(d),
        bool b => new TypeInfo.BooleanLiteral(b),
        System.Numerics.BigInteger bi => new TypeInfo.BigIntLiteral(bi),
        _ => null
    };

    /// <summary>
    /// Analyzes literal equality guards like `x === "a"` (tsc's narrowTypeByLiteralExpression).
    /// For a union, the true branch keeps the matching literal constituent (a general
    /// primitive constituent narrows to the literal itself); the false branch drops only
    /// the exactly-equal literal constituent — a general `string` stays, since other
    /// string values still inhabit it.
    /// </summary>
    private (string? VarName, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzeLiteralEqualityGuard(
        string varName, TypeInfo literalType, bool negated)
    {
        var currentType = _environment.Get(varName);
        if (currentType == null) return (null, null, null);

        static bool LiteralInhabits(TypeInfo general, TypeInfo literal) => general switch
        {
            TypeInfo.String => literal is TypeInfo.StringLiteral,
            TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } => literal is TypeInfo.NumberLiteral,
            TypeInfo.Primitive { Type: TokenType.TYPE_BOOLEAN } => literal is TypeInfo.BooleanLiteral,
            TypeInfo.BigInt => literal is TypeInfo.BigIntLiteral,
            _ => false
        };

        if (currentType is TypeInfo.Union union)
        {
            var matching = new List<TypeInfo>();
            var rest = new List<TypeInfo>();
            foreach (var t in union.FlattenedTypes)
            {
                if (TypeInfoEqualityComparer.Instance.Equals(t, literalType))
                {
                    matching.Add(t);
                }
                else
                {
                    if (LiteralInhabits(t, literalType) &&
                        !matching.Any(m => TypeInfoEqualityComparer.Instance.Equals(m, literalType)))
                    {
                        matching.Add(literalType);
                    }
                    rest.Add(t);
                }
            }

            TypeInfo narrowed = matching.Count == 0 ? TypeInfo.Never.Shared :
                matching.Count == 1 ? matching[0] : new TypeInfo.Union(matching);
            TypeInfo excluded = rest.Count == 0 ? TypeInfo.Never.Shared :
                rest.Count == 1 ? rest[0] : new TypeInfo.Union(rest);

            if (negated)
                return (varName, excluded, narrowed);
            return (varName, narrowed, excluded);
        }

        // Exactly the literal already.
        if (TypeInfoEqualityComparer.Instance.Equals(currentType, literalType))
        {
            if (negated)
                return (varName, TypeInfo.Never.Shared, currentType);
            return (varName, currentType, TypeInfo.Never.Shared);
        }

        // A different literal of the same kind can never equal it.
        if (currentType is TypeInfo.StringLiteral && literalType is TypeInfo.StringLiteral ||
            currentType is TypeInfo.NumberLiteral && literalType is TypeInfo.NumberLiteral ||
            currentType is TypeInfo.BooleanLiteral && literalType is TypeInfo.BooleanLiteral ||
            currentType is TypeInfo.BigIntLiteral && literalType is TypeInfo.BigIntLiteral)
        {
            if (negated)
                return (varName, currentType, TypeInfo.Never.Shared);
            return (varName, TypeInfo.Never.Shared, currentType);
        }

        // General primitive narrows to the literal in the true branch; the false
        // branch can't shrink a general primitive.
        if (LiteralInhabits(currentType, literalType))
        {
            if (negated)
                return (varName, currentType, literalType);
            return (varName, literalType, currentType);
        }

        return (null, null, null);
    }


    /// <summary>
    /// Analyzes type guards for any narrowable path (variables, property access chains, etc.).
    /// Returns a NarrowingPath-based result that supports nested property access.
    /// </summary>
    /// <remarks>
    /// This is the new unified type guard analysis that supports:
    /// - Simple variables: if (x !== null)
    /// - Property access: if (obj.prop !== null)
    /// - Nested paths: if (obj.a.b.c !== null)
    /// </remarks>
    private (Narrowing.NarrowingPath? Path, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzePathTypeGuard(Expr condition)
    {
        condition = FinalConditionOperand(condition);
        if (condition is Expr.Binary comparison && comparison.Operator.Type is
            TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL)
        {
            (Expr? operand, string? typeName) = (comparison.Left, comparison.Right) switch
            {
                (Expr.Unary { Operator.Type: TokenType.TYPEOF, Right: var expression }, Expr.Literal { Value: string name })
                    => (expression, name),
                (Expr.Literal { Value: string name }, Expr.Unary { Operator.Type: TokenType.TYPEOF, Right: var expression })
                    => (expression, name),
                _ => (null, null)
            };
            if (operand is not null && typeName is not null &&
                ExtractNarrowingPath(operand) is { } path &&
                path is not Narrowing.NarrowingPath.Variable && Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path))
            {
                bool negated = comparison.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL;
                if (CheckedGuardExpressionType(operand) is not { } operandType) return (null, null, null);
                var (narrowedType, excludedType) = AnalyzeTypeofGuard(operandType, typeName, negated);
                return (path, narrowedType, excludedType);
            }

            // A nested discriminant such as results.job.status narrows
            // results.job, while sibling keys keep their independent unions.
            (Expr.Get? member, string? literal) = (comparison.Left, comparison.Right) switch
            {
                (Expr.Get get, Expr.Literal { Value: string text }) => (get, text),
                (Expr.Literal { Value: string text }, Expr.Get get) => (get, text),
                _ => (null, null)
            };
            if (member is not null && literal is not null &&
                ExtractNarrowingPath(member.Object) is { } receiver &&
                receiver is not Narrowing.NarrowingPath.Variable &&
                Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(receiver) &&
                CheckedGuardExpressionType(member.Object) is TypeInfo.Union union &&
                union.FlattenedTypes.All(t => GetDiscriminantPropertyType(t, member.Name.Lexeme) is TypeInfo.StringLiteral))
            {
                var (match, rest) = SplitDiscriminatedUnion(union, member.Name.Lexeme, literal);
                return comparison.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL
                    ? (receiver, rest, match) : (receiver, match, rest);
            }
        }

        // Pattern: path !== null or path != null. A LOOSE `!=` against EITHER null or undefined
        // narrows away BOTH (JS: `null == undefined`); STRICT `!==` narrows away just the one compared.
        if (condition is Expr.Binary bin &&
            bin.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL &&
            bin.Right is Expr.Literal { Value: null })
        {
            var path = ExtractNarrowingPath(bin.Left);
            if (path != null && Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path))
            {
                return AnalyzePathNullCheck(path, bin.Left, negated: true, checkingForNull: true, checkBoth: bin.Operator.Type == TokenType.BANG_EQUAL);
            }
        }

        // Pattern: null !== path (reversed)
        if (condition is Expr.Binary bin2 &&
            bin2.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL &&
            bin2.Left is Expr.Literal { Value: null })
        {
            var path = ExtractNarrowingPath(bin2.Right);
            if (path != null && Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path))
            {
                return AnalyzePathNullCheck(path, bin2.Right, negated: true, checkingForNull: true, checkBoth: bin2.Operator.Type == TokenType.BANG_EQUAL);
            }
        }

        // Pattern: path === null
        if (condition is Expr.Binary bin3 &&
            bin3.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL &&
            bin3.Right is Expr.Literal { Value: null })
        {
            var path = ExtractNarrowingPath(bin3.Left);
            if (path != null && Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path))
            {
                return AnalyzePathNullCheck(path, bin3.Left, negated: false, checkingForNull: true, checkBoth: bin3.Operator.Type == TokenType.EQUAL_EQUAL);
            }
        }

        // Pattern: null === path (reversed)
        if (condition is Expr.Binary bin4 &&
            bin4.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL &&
            bin4.Left is Expr.Literal { Value: null })
        {
            var path = ExtractNarrowingPath(bin4.Right);
            if (path != null && Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path))
            {
                return AnalyzePathNullCheck(path, bin4.Right, negated: false, checkingForNull: true, checkBoth: bin4.Operator.Type == TokenType.EQUAL_EQUAL);
            }
        }

        // Pattern: path !== undefined or path != undefined
        if (condition is Expr.Binary bin5 &&
            bin5.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL &&
            IsUndefinedValue(bin5.Right))
        {
            var path = ExtractNarrowingPath(bin5.Left);
            if (path != null && Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path))
            {
                return AnalyzePathNullCheck(path, bin5.Left, negated: true, checkingForNull: false, checkBoth: bin5.Operator.Type == TokenType.BANG_EQUAL);
            }
        }

        // Pattern: undefined !== path (reversed)
        if (condition is Expr.Binary bin6 &&
            bin6.Operator.Type is TokenType.BANG_EQUAL or TokenType.BANG_EQUAL_EQUAL &&
            IsUndefinedValue(bin6.Left))
        {
            var path = ExtractNarrowingPath(bin6.Right);
            if (path != null && Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path))
            {
                return AnalyzePathNullCheck(path, bin6.Right, negated: true, checkingForNull: false, checkBoth: bin6.Operator.Type == TokenType.BANG_EQUAL);
            }
        }

        // Pattern: path === undefined
        if (condition is Expr.Binary bin7 &&
            bin7.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL &&
            IsUndefinedValue(bin7.Right))
        {
            var path = ExtractNarrowingPath(bin7.Left);
            if (path != null && Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path))
            {
                return AnalyzePathNullCheck(path, bin7.Left, negated: false, checkingForNull: false, checkBoth: bin7.Operator.Type == TokenType.EQUAL_EQUAL);
            }
        }

        // Pattern: undefined === path (reversed)
        if (condition is Expr.Binary bin8 &&
            bin8.Operator.Type is TokenType.EQUAL_EQUAL or TokenType.EQUAL_EQUAL_EQUAL &&
            IsUndefinedValue(bin8.Left))
        {
            var path = ExtractNarrowingPath(bin8.Right);
            if (path != null && Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path))
            {
                return AnalyzePathNullCheck(path, bin8.Right, negated: false, checkingForNull: false, checkBoth: bin8.Operator.Type == TokenType.EQUAL_EQUAL);
            }
        }

        // Pattern: truthiness guard — `if (path)`, `if (obj.prop)`, `if (!path)`, etc.
        // Placed last so the explicit `=== null` / `!== null` forms above keep their precise
        // (literal-preserving) handling; truthiness is the general fallback.
        var truthiness = AnalyzePathTruthinessGuard(condition);
        if (truthiness.Path != null)
        {
            return truthiness;
        }

        return (null, null, null);
    }

    /// <summary>
    /// Analyzes a truthiness guard on a narrowable path: <c>if (x)</c>, <c>if (obj.prop)</c>,
    /// <c>if (!x)</c>, and groupings/double-negations thereof. The truthy branch keeps the
    /// constituents that can be truthy (always-falsy ones removed); the falsy branch keeps the
    /// constituents that can be falsy (always-truthy ones removed). A leading <c>!</c> swaps the
    /// two branches. Calls with a type predicate narrow the guarded argument instead.
    /// Returns no narrowing when the target is not a stable path or when
    /// neither branch refines the type.
    /// </summary>
    private (Narrowing.NarrowingPath? Path, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzePathTruthinessGuard(Expr condition)
    {
        bool negated = false;
        Expr expr = condition;

        // Peel parentheses and logical-not so `!x`, `!!x`, and `(x)` resolve to the underlying
        // path with the correct branch polarity.
        while (true)
        {
            if (expr is Expr.Grouping g) { expr = g.Expression; continue; }
            if (expr is Expr.Unary { Operator.Type: TokenType.BANG } notExpr)
            {
                negated = !negated;
                expr = notExpr.Right;
                continue;
            }
            break;
        }

        // A predicate's argument is the guarded path. Apply the same polarity
        // as other truthiness guards, including early exits after !isError(x).
        if (expr is Expr.Call call)
        {
            var guard = AnalyzeTypePredicateCall(call);
            return negated ? (guard.Path, guard.ExcludedType, guard.NarrowedType) : guard;
        }

        var path = ExtractNarrowingPath(expr);
        if (path == null || !Narrowing.NarrowingPathExtractor.IsWithinDepthLimit(path))
        {
            return (null, null, null);
        }

        if (CheckedGuardExpressionType(expr) is not { } checkedType) return (null, null, null);
        var (truthy, falsy) = ComputeTruthinessNarrowing(checkedType);
        if (truthy == null || falsy == null)
        {
            return (null, null, null);
        }

        return negated ? (path, falsy, truthy) : (path, truthy, falsy);
    }

    /// <summary>
    /// Analyzes compound conditions (&&, ||) and collects all type guard narrowings.
    /// For &&, all narrowings apply (intersection). For ||, narrowings only apply if in both branches.
    /// </summary>
    /// <returns>
    /// A list of narrowings to apply. For the then branch, use NarrowedType.
    /// For the else branch, use ExcludedType.
    /// </returns>
    private List<(Narrowing.NarrowingPath Path, TypeInfo NarrowedType, TypeInfo ExcludedType)> AnalyzeCompoundTypeGuards(Expr condition)
    {
        condition = FinalConditionOperand(condition);
        if (condition is Expr.Logical logicalCondition && _checkedAndGuards.TryGetValue(logicalCondition, out var checkedGuards) &&
            checkedGuards.Writes.Length > 0)
            return AnalyzeCheckedAndGuards(logicalCondition, checkedGuards);
        if (condition is Expr.Logical orCondition && _checkedOrGuards.TryGetValue(orCondition, out var checkedOr) &&
            checkedOr.Writes.Length > 0)
            return AnalyzeCheckedOrGuards(orCondition, checkedOr);
        var narrowings = new List<(Narrowing.NarrowingPath Path, TypeInfo NarrowedType, TypeInfo ExcludedType)>();

        void CollectNarrowings(Expr expr)
        {
            expr = FinalConditionOperand(expr);
            if (expr is Expr.Logical checkedLogical && _checkedAndGuards.TryGetValue(checkedLogical, out var checkedFacts) &&
                checkedFacts.Writes.Length > 0)
            {
                narrowings.AddRange(AnalyzeCheckedAndGuards(checkedLogical, checkedFacts));
                return;
            }
            if (expr is Expr.Logical checkedOrLogical && _checkedOrGuards.TryGetValue(checkedOrLogical, out var checkedOrFacts) &&
                checkedOrFacts.Writes.Length > 0)
            {
                narrowings.AddRange(AnalyzeCheckedOrGuards(checkedOrLogical, checkedOrFacts));
                return;
            }
            // For &&, collect narrowings from both sides. Apply LHS narrowings while
            // analyzing the RHS so checked path queries (e.g. inside
            // AnalyzePathNullCheck) see the narrowed receiver. Without this,
            // `a != null && a.b != null` errors when reading `a.b`, because `a` is
            // still typed `T | null` at the point we compute `a.b`'s current type.
            if (expr is Expr.Logical logical && logical.Operator.Type == TokenType.AND_AND)
            {
                int leftStart = narrowings.Count;
                CollectNarrowings(logical.Left);
                int leftCount = narrowings.Count - leftStart;

                if (leftCount == 0)
                {
                    CollectNarrowings(logical.Right);
                    return;
                }

                var narrowedEnv = new TypeEnvironment(_environment);
                var narrowedCtx = Narrowing.NarrowingContext.Empty;
                for (int i = leftStart; i < leftStart + leftCount; i++)
                {
                    var (path, narrowedType, _) = narrowings[i];
                    if (path is Narrowing.NarrowingPath.Variable v)
                        narrowedEnv.Define(v.Name, narrowedType);
                    else
                        narrowedCtx = narrowedCtx.WithNarrowing(path, narrowedType);
                }

                using (new EnvironmentScope(this, narrowedEnv))
                {
                    bool pushed = !narrowedCtx.IsEmpty;
                    if (pushed) PushNarrowingContext(narrowedCtx);
                    try
                    {
                        CollectNarrowings(logical.Right);
                    }
                    finally
                    {
                        if (pushed) PopNarrowingContext();
                    }
                }
                return;
            }

            // For ||, a path narrows in the TRUE branch only when BOTH disjuncts
            // narrow it — to the union of the two narrowings (`x === "a" || x === "b"`
            // gives x: "a" | "b"). The right disjunct is analyzed under the left's
            // excluded types (it's only evaluated when the left was false), so its
            // excluded type already subtracts both disjuncts — use it as the merged
            // exclusion for the else branch (De Morgan). Paths guarded on only one
            // side contribute nothing: the other disjunct may have been the true one.
            if (expr is Expr.Logical orLogical && orLogical.Operator.Type == TokenType.OR_OR)
            {
                var leftGuards = AnalyzeCompoundTypeGuards(orLogical.Left);

                List<(Narrowing.NarrowingPath Path, TypeInfo NarrowedType, TypeInfo ExcludedType)> rightGuards;
                if (leftGuards.Count > 0)
                {
                    var narrowedEnv = new TypeEnvironment(_environment);
                    var narrowedCtx = Narrowing.NarrowingContext.Empty;
                    foreach (var (path, _, excludedType) in leftGuards)
                    {
                        if (path is Narrowing.NarrowingPath.Variable v)
                            narrowedEnv.Define(v.Name, excludedType);
                        else
                            narrowedCtx = narrowedCtx.WithNarrowing(path, excludedType);
                    }

                    using (new EnvironmentScope(this, narrowedEnv))
                    {
                        bool pushed = !narrowedCtx.IsEmpty;
                        if (pushed) PushNarrowingContext(narrowedCtx);
                        try
                        {
                            rightGuards = AnalyzeCompoundTypeGuards(orLogical.Right);
                        }
                        finally
                        {
                            if (pushed) PopNarrowingContext();
                        }
                    }
                }
                else
                {
                    rightGuards = AnalyzeCompoundTypeGuards(orLogical.Right);
                }

                foreach (var left in leftGuards)
                {
                    var right = rightGuards.FirstOrDefault(r => r.Path.Equals(left.Path));
                    if (right.Path is null) continue;
                    narrowings.Add((left.Path,
                        UnionOfNarrowedTypes(left.NarrowedType, right.NarrowedType),
                        right.ExcludedType));
                }
                return;
            }

            // `if (x OP= y)` — a compound logical assignment used as a condition. CheckExpr already
            // ran (VisitIf checks the condition before narrowing analysis), so LookupVariable(x)
            // reflects the post-assignment type CheckLogicalAssign installed; split THAT for the
            // guard, same as a bare `if (x)`.
            if (expr is Expr.LogicalAssign logicalAssign)
            {
                narrowings.AddRange(AnalyzeLogicalAssignGuard(logicalAssign));
                return;
            }

            // Prefer a root-variable guard when a property discriminates its containing union.
            // The general path guard would narrow only `result.changed`, leaving `result` as the
            // full union and hiding constituent-only members after a terminating branch.
            var legacyGuard = AnalyzeTypeGuard(expr);
            if (legacyGuard.VarName != null && legacyGuard.NarrowedType != null &&
                legacyGuard.ExcludedType != null)
            {
                var varPath = new Narrowing.NarrowingPath.Variable(legacyGuard.VarName);
                narrowings.Add((varPath, legacyGuard.NarrowedType, legacyGuard.ExcludedType));
            }
            else
            {
                var guard = AnalyzePathTypeGuard(expr);
                if (guard.Path != null && guard.NarrowedType != null && guard.ExcludedType != null)
                {
                    narrowings.Add((guard.Path, guard.NarrowedType, guard.ExcludedType));
                }
            }
        }

        CollectNarrowings(condition);
        return narrowings;
    }

    /// <summary>
    /// Type-guard analysis for `if (x OP= y)`. The LHS narrows the same way a bare `if (x)` would,
    /// using its post-assignment type (already installed in the environment by CheckLogicalAssign
    /// by the time this runs). For `&&=` specifically, a truthy overall result additionally
    /// guarantees the RHS was evaluated (the LHS was truthy) AND the RHS's own value was truthy —
    /// `&&=` only assigns/returns the RHS when the LHS is truthy, so a truthy overall result can't
    /// come from a falsy RHS. If the RHS is a bare identifier, narrow it too (`||=`/`??=` don't get
    /// this: their truthy branch is also reachable via an already-truthy/non-nullish LHS that never
    /// touched the RHS at all, so nothing can be said about the RHS's truthiness there).
    /// </summary>
    private List<(Narrowing.NarrowingPath Path, TypeInfo NarrowedType, TypeInfo ExcludedType)> AnalyzeLogicalAssignGuard(
        Expr.LogicalAssign logical)
    {
        var result = new List<(Narrowing.NarrowingPath, TypeInfo, TypeInfo)>();

        var lhsType = LookupVariable(logical.Name);
        var lhsPath = new Narrowing.NarrowingPath.Variable(logical.Name.Lexeme);
        result.Add((lhsPath, NarrowLogicalTruthy(lhsType), NarrowLogicalFalsy(lhsType)));

        if (logical.Operator.Type == TokenType.AND_AND_EQUAL && logical.Value is Expr.Variable rhsVar)
        {
            var rhsType = LookupVariable(rhsVar.Name);
            result.Add((new Narrowing.NarrowingPath.Variable(rhsVar.Name.Lexeme),
                NarrowLogicalTruthy(rhsType), NarrowLogicalFalsy(rhsType)));
        }
        else if (logical.Operator.Type == TokenType.QUESTION_QUESTION_EQUAL &&
                 logical.Value is Expr.Variable nullishRhs)
        {
            // A truthy result says nothing about the RHS: the non-nullish LHS
            // may have short-circuited before the RHS was evaluated.
            TypeInfo rhsType = LookupVariable(nullishRhs.Name);
            result.Add((new Narrowing.NarrowingPath.Variable(nullishRhs.Name.Lexeme),
                rhsType, rhsType));
        }

        return result;
    }

    /// <summary>
    /// Unions two narrowed types, flattening nested unions and deduplicating.
    /// Never contributes nothing (it's the empty union).
    /// </summary>
    private static TypeInfo UnionOfNarrowedTypes(TypeInfo a, TypeInfo b)
    {
        var parts = new List<TypeInfo>();
        void Add(TypeInfo t)
        {
            if (t is TypeInfo.Never) return;
            IEnumerable<TypeInfo> flat = t is TypeInfo.Union u ? u.FlattenedTypes : [t];
            foreach (var f in flat)
            {
                if (!parts.Any(p => TypeInfoEqualityComparer.Instance.Equals(p, f)))
                    parts.Add(f);
            }
        }
        Add(a);
        Add(b);
        return parts.Count == 0 ? TypeInfo.Never.Shared :
               parts.Count == 1 ? parts[0] : new TypeInfo.Union(parts);
    }

    /// <summary>
    /// Flattens an <c>||</c> chain and collects the type guard of each
    /// disjunct (#216). Callers use the EXCLUDED types: in contexts where the
    /// whole disjunction is known false — the right operand of <c>||</c>, or
    /// code following a terminating <c>if (a == null || b == null) return;</c>
    /// — De Morgan gives the negation of every disjunct. Disjuncts that are
    /// not simple guards (including nested <c>&amp;&amp;</c>, whose negation
    /// is itself a disjunction) contribute nothing. Later disjuncts are
    /// analyzed under the accumulated exclusions of earlier ones so that
    /// checked path queries (e.g. <c>a.length === 0</c> after
    /// <c>a == null</c>) see the narrowed receiver.
    /// </summary>
    private List<(Narrowing.NarrowingPath Path, TypeInfo NarrowedType, TypeInfo ExcludedType)> CollectDisjunctGuards(Expr condition)
    {
        var narrowings = new List<(Narrowing.NarrowingPath Path, TypeInfo NarrowedType, TypeInfo ExcludedType)>();

        void Walk(Expr expr)
        {
            expr = FinalConditionOperand(expr);
            if (expr is Expr.Logical checkedOr && _checkedOrGuards.TryGetValue(checkedOr, out var checkedGuards) &&
                checkedGuards.Writes.Length > 0)
            {
                narrowings.AddRange(AnalyzeCheckedOrGuards(checkedOr, checkedGuards, exclusionsOnly: true));
                return;
            }
            if (expr is Expr.Logical orExpr && orExpr.Operator.Type == TokenType.OR_OR)
            {
                Walk(orExpr.Left);

                // Analyze the right disjunct with the left disjuncts' excluded
                // types in scope (mirrors the && handling above).
                if (narrowings.Count > 0)
                {
                    var narrowedEnv = new TypeEnvironment(_environment);
                    var narrowedCtx = Narrowing.NarrowingContext.Empty;
                    foreach (var (path, _, excludedType) in narrowings)
                    {
                        if (path is Narrowing.NarrowingPath.Variable v)
                            narrowedEnv.Define(v.Name, excludedType);
                        else
                            narrowedCtx = narrowedCtx.WithNarrowing(path, excludedType);
                    }

                    using (new EnvironmentScope(this, narrowedEnv))
                    {
                        bool pushed = !narrowedCtx.IsEmpty;
                        if (pushed) PushNarrowingContext(narrowedCtx);
                        try
                        {
                            Walk(orExpr.Right);
                        }
                        finally
                        {
                            if (pushed) PopNarrowingContext();
                        }
                    }
                }
                else
                {
                    Walk(orExpr.Right);
                }
                return;
            }

            var guard = AnalyzePathTypeGuard(expr);
            if (guard.Path != null && guard.NarrowedType != null && guard.ExcludedType != null)
            {
                narrowings.Add((guard.Path, guard.NarrowedType, guard.ExcludedType));
                return;
            }

            var legacyGuard = AnalyzeTypeGuard(expr);
            if (legacyGuard.VarName != null && legacyGuard.NarrowedType != null && legacyGuard.ExcludedType != null)
            {
                narrowings.Add((new Narrowing.NarrowingPath.Variable(legacyGuard.VarName),
                    legacyGuard.NarrowedType, legacyGuard.ExcludedType));
            }
        }

        Walk(condition);
        return narrowings;
    }

    /// <summary>
    /// Analyzes a null check for a narrowable path.
    /// </summary>
    private (Narrowing.NarrowingPath? Path, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzePathNullCheck(
        Narrowing.NarrowingPath path, Expr expr, bool negated, bool checkingForNull = true, bool checkBoth = false)
    {
        if (CheckedGuardExpressionType(expr) is not { } currentType) return (null, null, null);

        // checkBoth: a LOOSE comparison (`== null`/`!= null`/`== undefined`/`!= undefined`) against
        // EITHER literal narrows away BOTH null and undefined (JS: `null == undefined`) — unlike a
        // STRICT `===`/`!==` comparison, which narrows away only the specific one compared.
        bool IsNullish(TypeInfo t) => checkBoth
            ? t is TypeInfo.Null or TypeInfo.Undefined
            : checkingForNull ? t is TypeInfo.Null : t is TypeInfo.Undefined;

        // If it's a union containing the checked nullish type(s), we can narrow
        if (currentType is TypeInfo.Union union)
        {
            var flattenedTypes = union.FlattenedTypes;
            var nonNullish = flattenedTypes.Where(t => !IsNullish(t)).ToList();
            var nullishTypes = flattenedTypes.Where(IsNullish).ToList();

            if (nonNullish.Count == 0 && nullishTypes.Count == 0)
                return (null, null, null);

            TypeInfo nonNullishType = nonNullish.Count == 0 ? TypeInfo.Never.Shared :
                nonNullish.Count == 1 ? nonNullish[0] : new TypeInfo.Union(nonNullish);
            TypeInfo nullishType = nullishTypes.Count == 0
                ? (checkBoth ? new TypeInfo.Union([TypeInfo.Null.Shared, TypeInfo.Undefined.Shared])
                    : checkingForNull ? TypeInfo.Null.Shared : TypeInfo.Undefined.Shared)
                : nullishTypes.Count == 1 ? nullishTypes[0] : new TypeInfo.Union(nullishTypes);

            // if (path !== null) -> then: non-null, else: null
            // if (path === null) -> then: null, else: non-null
            if (negated)
                return (path, nonNullishType, nullishType);
            return (path, nullishType, nonNullishType);
        }

        // Non-union type: if it's nullable, we can still narrow
        if (currentType is TypeInfo.Null && (checkingForNull || checkBoth))
        {
            if (negated)
                return (path, TypeInfo.Never.Shared, currentType);
            return (path, currentType, TypeInfo.Never.Shared);
        }
        if (currentType is TypeInfo.Undefined && (!checkingForNull || checkBoth))
        {
            if (negated)
                return (path, TypeInfo.Never.Shared, currentType);
            return (path, currentType, TypeInfo.Never.Shared);
        }

        // Not nullable in the checked sense - no narrowing effect
        return (null, null, null);
    }

    private TypeInfo? CheckedGuardExpressionType(Expr expression)
    {
        if (ExtractNarrowingPath(expression) is { } path)
        {
            // Variable writes are reflected in the current branch environment. A checked
            // member read additionally carries optional/instantiated/inherited metadata
            // that the declared-slot lookup alone cannot reconstruct.
            return GetNarrowing(path) ?? (path is Narrowing.NarrowingPath.Variable
                ? GetTypeForNarrowingPath(path) ?? _typeMap.Get(expression)
                : _typeMap.Get(expression) ?? GetTypeForNarrowingPath(path));
        }
        return _typeMap.Get(expression);
    }

    /// <summary>
    /// Analyzes 'in' operator type guards like `"prop" in x`.
    /// Narrows union types to only those members that have the specified property.
    /// </summary>
    private (string? VarName, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzeInOperatorGuard(
        string varName, string propertyName)
    {
        var currentType = _environment.Get(varName);
        if (currentType == null) return (null, null, null);

        if (currentType is TypeInfo.Union union)
        {
            var flattenedTypes = union.FlattenedTypes;
            var hasProperty = new List<TypeInfo>();
            var lacksProperty = new List<TypeInfo>();

            foreach (var t in flattenedTypes)
            {
                if (TypeHasProperty(t, propertyName))
                    hasProperty.Add(t);
                else
                    lacksProperty.Add(t);
            }

            TypeInfo? narrowedType = hasProperty.Count == 0 ? null :
                hasProperty.Count == 1 ? hasProperty[0] : new TypeInfo.Union(hasProperty);
            TypeInfo? excludedType = lacksProperty.Count == 0 ? null :
                lacksProperty.Count == 1 ? lacksProperty[0] : new TypeInfo.Union(lacksProperty);

            return (varName, narrowedType, excludedType);
        }

        // Non-union type: check if it has the property
        if (TypeHasProperty(currentType, propertyName))
        {
            return (varName, currentType, TypeInfo.Never.Shared);
        }

        return (null, null, null);
    }

    /// <summary>
    /// Checks if a type has a specific property.
    /// </summary>
    private bool TypeHasProperty(TypeInfo type, string propertyName)
    {
        return type switch
        {
            TypeInfo.Interface iface => iface.Members.ContainsKey(propertyName),
            TypeInfo.Record record => record.Fields.ContainsKey(propertyName),
            TypeInfo.Class cls => cls.FieldTypes.ContainsKey(propertyName) ||
                                  cls.Methods.ContainsKey(propertyName) ||
                                  cls.Getters.ContainsKey(propertyName),
            TypeInfo.Instance inst => TypeHasProperty(inst.ResolvedClassType, propertyName),
            _ => false
        };
    }

    /// <summary>
    /// Analyzes discriminated union type guards like `x.kind === "circle"`.
    /// Narrows union types to only those members where the discriminant property matches.
    /// </summary>
    private (string? VarName, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzeDiscriminatedUnionGuard(
        string varName, string discriminantProp, string literalValue)
    {
        if (_environment.Get(varName) is not TypeInfo.Union union) return (null, null, null);
        var (matching, nonMatching) = SplitDiscriminatedUnion(union, discriminantProp, literalValue);
        return (varName, matching, nonMatching);
    }

    private static (TypeInfo? Matching, TypeInfo? NonMatching) SplitDiscriminatedUnion(
        TypeInfo.Union union, string discriminantProp, string literalValue)
    {
        List<TypeInfo> matching = [], nonMatching = [];
        foreach (var t in union.FlattenedTypes)
        {
            var propType = GetDiscriminantPropertyType(t, discriminantProp);
            if (propType != null && DiscriminantMatches(propType, literalValue))
                matching.Add(t);
            else
                nonMatching.Add(t);
        }
        return (matching.Count == 0 ? null : CollapseOrCreateUnion(matching),
            nonMatching.Count == 0 ? null : CollapseOrCreateUnion(nonMatching));
    }

    private (string? VarName, TypeInfo? NarrowedType, TypeInfo? ExcludedType)
        AnalyzeBooleanDiscriminantTruthinessGuard(string varName, string discriminantProp)
    {
        if (_environment.Get(varName) is not TypeInfo.Union union)
            return (null, null, null);

        var truthy = new List<TypeInfo>();
        var falsy = new List<TypeInfo>();
        foreach (TypeInfo member in union.FlattenedTypes)
        {
            TypeInfo? propertyType = GetDiscriminantPropertyType(member, discriminantProp);
            if (propertyType is TypeInfo.BooleanLiteral { Value: true })
                truthy.Add(member);
            else if (propertyType is TypeInfo.BooleanLiteral { Value: false })
                falsy.Add(member);
            else
            {
                truthy.Add(member);
                falsy.Add(member);
            }
        }

        if (truthy.Count == 0 || falsy.Count == 0)
            return (null, null, null);
        TypeInfo truthyType = truthy.Count == 1 ? truthy[0] : new TypeInfo.Union(truthy);
        TypeInfo falsyType = falsy.Count == 1 ? falsy[0] : new TypeInfo.Union(falsy);
        return (varName, truthyType, falsyType);
    }

    /// <summary>
    /// Gets the type of a discriminant property from a type.
    /// </summary>
    private static TypeInfo? GetDiscriminantPropertyType(TypeInfo type, string propertyName)
    {
        return type switch
        {
            TypeInfo.Interface iface => iface.Members.TryGetValue(propertyName, out var t) ? t : null,
            TypeInfo.Record record => record.Fields.TryGetValue(propertyName, out var t) ? t : null,
            TypeInfo.Class cls => cls.FieldTypes.TryGetValue(propertyName, out var t) ? t : null,
            TypeInfo.Instance inst => GetDiscriminantPropertyType(inst.ResolvedClassType, propertyName),
            _ => null
        };
    }

    /// <summary>
    /// Checks if a discriminant property type matches a literal value.
    /// </summary>
    private static bool DiscriminantMatches(TypeInfo propType, string literalValue)
    {
        return propType switch
        {
            TypeInfo.StringLiteral sl => sl.Value == literalValue,
            TypeInfo.String => true, // String type could match any literal (less precise)
            _ => false
        };
    }

    /// <summary>
    /// Analyzes Array.isArray type guards.
    /// Narrows union types to array types vs non-array types.
    /// </summary>
    private (string? VarName, TypeInfo? NarrowedType, TypeInfo? ExcludedType) AnalyzeArrayIsArrayGuard(
        string varName)
    {
        var currentType = _environment.Get(varName);
        if (currentType == null) return (null, null, null);

        if (currentType is TypeInfo.Union union)
        {
            var flattenedTypes = union.FlattenedTypes;
            var arrays = flattenedTypes.Where(t => t is TypeInfo.Array or TypeInfo.Tuple).ToList();
            var nonArrays = flattenedTypes.Where(t => t is not TypeInfo.Array and not TypeInfo.Tuple).ToList();

            TypeInfo? narrowedType = arrays.Count == 0 ? null :
                arrays.Count == 1 ? arrays[0] : new TypeInfo.Union(arrays);
            TypeInfo? excludedType = nonArrays.Count == 0 ? null :
                nonArrays.Count == 1 ? nonArrays[0] : new TypeInfo.Union(nonArrays);

            return (varName, narrowedType, excludedType);
        }

        // Non-union type
        if (currentType is TypeInfo.Array or TypeInfo.Tuple)
        {
            return (varName, currentType, TypeInfo.Never.Shared);
        }

        // For any/unknown, narrow to array
        if (currentType is TypeInfo.Any or TypeInfo.Unknown)
        {
            return (varName, new TypeInfo.Array(TypeInfo.Any.Shared), currentType);
        }

        return (null, null, null);
    }

    /// <summary>
    /// Splits a type into its truthy and falsy projections for truthiness narrowing
    /// (<c>if (x)</c>), mirroring tsc's <c>getTypeWithFacts(TypeFacts.Truthy / .Falsy)</c>: the
    /// truthy projection drops constituents that are always falsy; the falsy projection drops
    /// constituents that are always truthy. An emptied projection becomes <c>never</c>.
    /// Returns <c>(null, null)</c> when neither branch refines the type — e.g. a lone
    /// <c>string</c>/<c>number</c>/<c>boolean</c>, or <c>any</c>/<c>unknown</c>, whose values
    /// straddle both branches — so callers can skip applying a no-op guard.
    /// </summary>
    private static (TypeInfo? Truthy, TypeInfo? Falsy) ComputeTruthinessNarrowing(TypeInfo currentType)
    {
        // any/unknown straddle both branches: tsc keeps `any` as-is, and member access on
        // `unknown` still requires a further guard, so leave both untouched here.
        if (currentType is TypeInfo.Any or TypeInfo.Unknown)
        {
            return (null, null);
        }

        IEnumerable<TypeInfo> constituents =
            currentType is TypeInfo.Union union ? union.FlattenedTypes : [currentType];

        var truthy = new List<TypeInfo>();
        var falsy = new List<TypeInfo>();
        foreach (var t in constituents)
        {
            if (t is TypeInfo.Never) continue;       // bottom type inhabits neither branch
            // A general `boolean` is the only general primitive tsc narrows for truthiness: it
            // splits into `true` (truthy branch) and `false` (falsy branch). Equivalent to expanding
            // it to `true | false` and running the filters below, but without the per-constituent
            // allocation. (`string`/`number` stay intact — no single literal models "non-empty".)
            if (t is TypeInfo.Primitive { Type: TokenType.TYPE_BOOLEAN })
            {
                truthy.Add(new TypeInfo.BooleanLiteral(true));
                falsy.Add(new TypeInfo.BooleanLiteral(false));
                continue;
            }
            if (!IsAlwaysFalsy(t)) truthy.Add(t);    // can be truthy → keep in the truthy branch
            if (!IsAlwaysTruthy(t)) falsy.Add(t);    // can be falsy  → keep in the falsy branch
        }

        static TypeInfo Build(List<TypeInfo> parts) =>
            parts.Count == 0 ? TypeInfo.Never.Shared :
            parts.Count == 1 ? parts[0] :
            new TypeInfo.Union(parts);

        TypeInfo truthyType = Build(truthy);
        TypeInfo falsyType = Build(falsy);

        // No-op when neither branch refines the type (e.g. a lone `string`): both projections
        // equal the original, so report "no narrowing" rather than redefining to itself.
        if (TypeInfoEqualityComparer.Instance.Equals(truthyType, currentType) &&
            TypeInfoEqualityComparer.Instance.Equals(falsyType, currentType))
        {
            return (null, null);
        }

        return (truthyType, falsyType);
    }

    /// <summary>
    /// True when every value of the type is falsy in JS: <c>null</c>, <c>undefined</c>,
    /// <c>void</c>, and the falsy literal types (<c>false</c>, <c>0</c>, <c>""</c>).
    /// Deliberately conservative — a false positive would wrongly drop a constituent from the
    /// truthy branch (a soundness bug), so only definite cases qualify.
    /// </summary>
    private static bool IsAlwaysFalsy(TypeInfo type) => type switch
    {
        TypeInfo.Null or TypeInfo.Undefined or TypeInfo.Void => true,
        TypeInfo.BooleanLiteral { Value: false } => true,
        TypeInfo.NumberLiteral n => n.Value == 0,            // 0 and -0 (NaN literals don't occur)
        TypeInfo.StringLiteral s => s.Value.Length == 0,
        TypeInfo.BigIntLiteral b => b.Value.IsZero,
        _ => false
    };

    /// <summary>
    /// True when every value of the type is truthy in JS: object-like types (objects, arrays,
    /// functions, class instances, symbols, built-in references) and the non-falsy literal
    /// types. Deliberately conservative — under-approximating only costs precision in the falsy
    /// branch (never correctness), so ambiguous/unmodeled types (general <c>string</c>/
    /// <c>number</c>/<c>boolean</c>/<c>bigint</c>, <c>enum</c>, type parameters, intersections,
    /// template-literal types) return false.
    /// </summary>
    private static bool IsAlwaysTruthy(TypeInfo type) => type switch
    {
        TypeInfo.BooleanLiteral { Value: true } => true,
        TypeInfo.NumberLiteral n => n.Value != 0 && !double.IsNaN(n.Value),
        TypeInfo.StringLiteral s => s.Value.Length > 0,
        TypeInfo.BigIntLiteral b => !b.Value.IsZero,
        // Object-like types are truthy regardless of contents (even empty arrays/objects/`{}`).
        TypeInfo.Object or TypeInfo.Record or TypeInfo.Array or TypeInfo.Tuple or
        TypeInfo.Instance or TypeInfo.Class or TypeInfo.MutableClass or TypeInfo.Interface or
        TypeInfo.Function or TypeInfo.GenericFunction or TypeInfo.OverloadedFunction or
        TypeInfo.GenericOverloadedFunction or TypeInfo.Symbol or TypeInfo.UniqueSymbol or
        TypeInfo.Map or TypeInfo.Set or TypeInfo.WeakMap or TypeInfo.WeakSet or
        TypeInfo.WeakRef or TypeInfo.FinalizationRegistry or TypeInfo.Iterator or
        TypeInfo.Generator or TypeInfo.AsyncGenerator or TypeInfo.AsyncIterable or
        TypeInfo.Date or TypeInfo.RegExp or TypeInfo.Error or TypeInfo.Promise or
        TypeInfo.Buffer or TypeInfo.EventEmitter or TypeInfo.AbortController or
        TypeInfo.AbortSignal or TypeInfo.Worker or TypeInfo.MessagePort or
        TypeInfo.MessageChannel or TypeInfo.SharedArrayBuffer or TypeInfo.ArrayBuffer or
        TypeInfo.DataView or TypeInfo.TypedArray or TypeInfo.Timeout or
        TypeInfo.Namespace or TypeInfo.Module => true,
        _ => false
    };

    private bool TypeMatchesTypeof(TypeInfo type, string typeofResult) => typeofResult switch
    {
        // A numeric/string enum's members ARE plain numbers/strings at runtime — matches like any
        // other number/string-typed union member (a heterogeneous enum can't be split this way, so
        // it matches neither and stays whichever side the surrounding logic puts it on).
        "string" => type is TypeInfo.String or TypeInfo.StringLiteral or TypeInfo.Enum { Kind: EnumKind.String },
        "number" => type is TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral or TypeInfo.Enum { Kind: EnumKind.Numeric },
        "boolean" => type is TypeInfo.Primitive { Type: TokenType.TYPE_BOOLEAN } or TypeInfo.BooleanLiteral,
        "bigint" => type is TypeInfo.BigInt or TypeInfo.BigIntLiteral,
        "symbol" => type is TypeInfo.Symbol or TypeInfo.UniqueSymbol,
        "object" => IsTypeofObjectDomain(type),
        "function" => HasTypeofCallableFacet(type),
        _ => false
    };
}
