using SharpTS.TypeSystem.Exceptions;
using System.Collections.Frozen;
using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.Runtime.BuiltIns;

namespace SharpTS.TypeSystem;

/// <summary>
/// Expression type checking - CheckExpr dispatch and basic expression handlers.
/// </summary>
/// <remarks>
/// Contains the main expression dispatch (CheckExpr) and handlers for: literals, arrays,
/// objects, templates, spread, arrow functions, assign, type assertions, and basic helper
/// methods (LookupVariable, GetLiteralType).
/// </remarks>
public partial class TypeChecker
{
    /// <summary>
    /// Type-checks an expression and returns its resolved type.
    /// Dispatches to the appropriate Visit* method via the dispatch switch.
    /// </summary>
    /// <param name="expr">The expression AST node to type-check.</param>
    /// <returns>The resolved TypeInfo for the expression.</returns>
    private TypeInfo CheckExpr(Expr expr)
    {
        var immediateArguments = ActiveImmediateArgumentCache;
        if (immediateArguments is { Capturing: false } && !immediateArguments.Refresh.Contains(expr) &&
            immediateArguments.Types.TryGetValue(expr, out var checkedArgument)) return checkedArgument;
        using var loopReads = BeginLoopValueReads(expr);
        if (!EditorFacts.IsEnabled)
        {
            TypeInfo ordinaryResult = RefreshForwardClassConstructor(DispatchExpr(expr));
            _typeMap.Set(expr, ordinaryResult);
            loopReads?.Complete(ordinaryResult);
            RecordTryValueMutation(expr);
            RecordImmediateArgumentType(immediateArguments, expr, ordinaryResult);
            return ordinaryResult;
        }
        BeginEditorExpression(expr);
        try
        {
            TypeInfo result = RefreshForwardClassConstructor(DispatchExpr(expr));
            _typeMap.Set(expr, result);
            loopReads?.Complete(result);
            RecordTryValueMutation(expr);
            RecordEditorExpressionType(expr, result);
            RecordImmediateArgumentType(immediateArguments, expr, result);
            return result;
        }
        catch
        {
            FailEditorExpression(expr);
            throw;
        }
    }

    private static TypeInfo? ParameterDefaultTupleContext(TypeInfo parameterType) =>
        parameterType is TypeInfo.Tuple ||
        parameterType is TypeInfo.Union union && union.FlattenedTypes.Any(member => member is TypeInfo.Tuple)
            ? parameterType : null;

    /// <summary>
    /// Type-checks an expression under a contextual type (a narrow slice of tsc's
    /// checkExpressionWithContextualType). The context is consumed only by the node
    /// kinds that use it: array literals against a tuple (or tuple-containing union)
    /// context infer a tuple instead of an array, ternaries propagate the context
    /// into their branches, and groupings unwrap. Everything else — including a null
    /// context — falls through to plain <see cref="CheckExpr"/>.
    /// </summary>
    private TypeInfo CheckExprWithContext(Expr expr, TypeInfo? contextualType)
    {
        using var loopReads = BeginLoopValueReads(expr);
        if (!EditorFacts.IsEnabled)
        {
            var result = CheckExprWithContextCore(expr, contextualType);
            loopReads?.Complete(result);
            return result;
        }
        BeginEditorExpression(expr);
        try
        {
            TypeInfo result = CheckExprWithContextCore(expr, contextualType);
            loopReads?.Complete(result);
            RecordEditorExpressionType(expr, result);
            return result;
        }
        catch
        {
            FailEditorExpression(expr);
            throw;
        }
    }

    private TypeInfo CheckExprWithContextCore(Expr expr, TypeInfo? contextualType)
    {
        if (contextualType is null) return CheckExpr(expr);

        switch (expr)
        {
            case Expr.Grouping grouping:
            {
                TypeInfo inner = CheckExprWithContext(grouping.Expression, contextualType);
                _typeMap.Set(expr, inner);
                return inner;
            }
            case Expr.Ternary ternary:
            {
                TypeInfo result = CheckTernary(ternary, contextualType);
                _typeMap.Set(expr, result);
                return result;
            }
            case Expr.ArrayLiteral arrayLit when TryCheckArrayLiteralAsTuple(arrayLit, contextualType, out var tupleType):
            {
                _typeMap.Set(expr, tupleType);
                return tupleType;
            }
            case Expr.ArrayLiteral array when ContextualArrayElement(contextualType) is { } elementContext:
            {
                TypeInfo result = CheckArray(array, elementContext);
                _typeMap.Set(expr, result);
                return result;
            }
            // The destructuring desugarer wraps the source in `__arrayDestructure(src)` (#685). Re-thread
            // the contextual shape to the wrapped source so a mixed array literal infers as a tuple, then
            // normalize as the plain call branch does (#783).
            case Expr.Call { Callee: Expr.Variable { Name.Lexeme: BuiltInNames.ArrayDestructure }, Arguments: [var src] }:
            {
                var sourceType = NormalizeArrayDestructureSourceType(CheckExprWithContext(src, contextualType));
                _typeMap.Set(expr, sourceType);
                return sourceType;
            }
            case Expr.Call
            {
                Callee: Expr.Variable { Name: { Lexeme: BuiltInNames.ArrayBinding, IsGeneratedTemporary: true } },
                Arguments: [Expr.Literal { Value: "start" }, var scope, var source]
            }:
            {
                CheckExpr(scope);
                var sourceType = NormalizeArrayDestructureSourceType(CheckExprWithContext(source, contextualType));
                _typeMap.Set(expr, sourceType);
                return sourceType;
            }
            case Expr.Call call:
            {
                TypeInfo result = CheckCall(call, contextualType);
                _typeMap.Set(expr, result);
                return result;
            }
            case Expr.ArrowFunction arrow:
            {
                TypeInfo result = CheckArrowFunction(arrow, contextualType);
                _typeMap.Set(expr, result);
                return result;
            }
            case Expr.ObjectLiteral literal:
            {
                TypeInfo result = CheckObject(literal, contextualType);
                _typeMap.Set(expr, result);
                return result;
            }
            default:
                return CheckExpr(expr);
        }
    }

    /// <summary>
    /// Contextually types an array literal as a tuple when the context contains tuple
    /// constituents whose arity the literal can satisfy. Element expressions are checked
    /// under the union of the candidates' types at that position, so nested literals and
    /// ternaries keep contextual typing. Returns false (no tuple inference) when the
    /// context has no arity-compatible tuple constituent or the literal uses spreads.
    /// </summary>
    private bool TryCheckArrayLiteralAsTuple(Expr.ArrayLiteral array, TypeInfo contextualType, out TypeInfo result)
    {
        result = null!;
        if (array.Elements.Any(e => e is Expr.Spread)) return false;

        IEnumerable<TypeInfo.Tuple> tupleConstituents = contextualType switch
        {
            TypeInfo.Tuple tuple => [tuple],
            TypeInfo.Union union => union.FlattenedTypes.OfType<TypeInfo.Tuple>(),
            _ => []
        };

        var candidates = tupleConstituents
            .Where(t => !t.HasSpread
                && array.Elements.Count >= t.RequiredCount
                && (t.RestElementType != null || array.Elements.Count <= t.Elements.Count))
            .ToList();
        if (candidates.Count == 0) return false;

        var elements = new List<TypeInfo.TupleElement>(array.Elements.Count);
        for (int i = 0; i < array.Elements.Count; i++)
        {
            var positionContexts = new List<TypeInfo>();
            foreach (var candidate in candidates)
            {
                TypeInfo? at = i < candidate.Elements.Count
                    ? candidate.Elements[i].Type
                    : candidate.RestElementType;
                if (at != null && !positionContexts.Any(p => TypeInfoEqualityComparer.Instance.Equals(p, at)))
                    positionContexts.Add(at);
            }
            TypeInfo? elementContext = positionContexts.Count == 0 ? null :
                positionContexts.Count == 1 ? positionContexts[0] :
                new TypeInfo.Union(positionContexts);

            TypeInfo elementType = CheckExprWithContext(array.Elements[i], elementContext);
            elements.Add(new TypeInfo.TupleElement(elementType, TupleElementKind.Required));
        }

        result = new TypeInfo.Tuple(elements, elements.Count);
        return true;
    }

    // Expression handlers - called by the registry
    // Simple expressions are implemented inline, complex ones delegate to Check* methods

    internal TypeInfo VisitLiteral(Expr.Literal expr) => GetLiteralType(expr.Value);
    internal TypeInfo VisitVariable(Expr.Variable expr) => LookupVariable(expr.Name);
    internal TypeInfo VisitGrouping(Expr.Grouping expr) => CheckExpr(expr.Expression);
    internal TypeInfo VisitRegexLiteral(Expr.RegexLiteral expr) => TypeInfo.RegExp.Shared;
    internal TypeInfo VisitAwait(Expr.Await expr) => CheckAwait(expr);
    internal TypeInfo VisitDynamicImport(Expr.DynamicImport expr) => CheckDynamicImport(expr);
    internal TypeInfo VisitImportMeta(Expr.ImportMeta expr) => CheckImportMeta(expr);
    internal TypeInfo VisitYield(Expr.Yield expr) => CheckYield(expr);
    internal TypeInfo VisitTypeAssertion(Expr.TypeAssertion expr) => CheckTypeAssertion(expr);
    internal TypeInfo VisitSatisfies(Expr.Satisfies expr) => CheckSatisfies(expr);
    internal TypeInfo VisitNonNullAssertion(Expr.NonNullAssertion expr) => CheckNonNullAssertion(expr);
    internal TypeInfo VisitTemplateLiteral(Expr.TemplateLiteral expr) => CheckTemplateLiteral(expr);
    internal TypeInfo VisitTaggedTemplateLiteral(Expr.TaggedTemplateLiteral expr) => CheckTaggedTemplateLiteral(expr);
    internal TypeInfo VisitObjectLiteral(Expr.ObjectLiteral expr) => CheckObject(expr);
    internal TypeInfo VisitArrayLiteral(Expr.ArrayLiteral expr) => CheckArray(expr);
    internal TypeInfo VisitSpread(Expr.Spread expr) => CheckSpread(expr);
    internal TypeInfo VisitArrowFunction(Expr.ArrowFunction expr) => CheckArrowFunction(expr);
    internal TypeInfo VisitAssign(Expr.Assign expr) => CheckAssign(expr);
    internal TypeInfo VisitClassExpr(Expr.ClassExpr expr) => CheckClassExpression(expr);

    // The following Visit* methods delegate to Check* methods in other partial files
    // (TypeChecker.Properties.cs, TypeChecker.Operators.cs, TypeChecker.Calls.cs)

    // Comma (sequence) operator - evaluates all, returns type of last
    internal TypeInfo VisitComma(Expr.Comma expr)
    {
        CheckExpr(expr.Left);
        if (expr.Left is Expr.Variable)
        {
            var error = new TypeCheckException(
                "Left side of comma operator is unused and has no side effects.",
                TryGetExprLine(expr.Left),
                tsCode: "TS2695");
            if (!_recoveryMode)
                throw error;
            RecordTypeError(error);
        }
        return CheckExpr(expr.Right);
    }

    // Assignment destructuring (#754): check the lowered statements (which declare the rhs temp and
    // validate each target write — e.g. assigning a number element to a `string` target raises TS2322),
    // then report the result type as the rhs's, since the expression evaluates to its right-hand side.
    internal TypeInfo VisitDestructuringAssign(Expr.DestructuringAssign expr)
    {
        foreach (var stmt in expr.Assignments)
            CheckStmt(stmt);

        // The lowered spill temps live inside an EXPRESSION, so they escape the whole-body
        // numeric-slot taint pass (MarkUndefinedReachableNumericSlots) that the declaration
        // desugaring's Stmt.Sequence goes through. A defaulted element/property whose source value
        // is absent (`[a = 5] = arr`, `({c = 5} = obj)`) leaves the spill holding the runtime
        // `undefined` sentinel; an unboxed `double` slot would coerce it to NaN at the store. Widen
        // every synthesized temp back to an object slot (a no-op for the non-numeric source temps). #784
        foreach (var stmt in expr.Assignments)
        {
            if (stmt is Stmt.Var { Initializer: { } init } varStmt)
            {
                _typeMap.MarkUndefinedReachableNumericLocal(varStmt);
                _typeMap.MarkUndefinedReachableNumericLocal(init);
            }
        }

        return CheckExpr(expr.ResultValue);
    }

    // Binary/logical operators (TypeChecker.Operators.cs)
    internal TypeInfo VisitBinary(Expr.Binary expr) => CheckBinary(expr);
    internal TypeInfo VisitLogical(Expr.Logical expr) => CheckLogical(expr);
    internal TypeInfo VisitNullishCoalescing(Expr.NullishCoalescing expr) => CheckNullishCoalescing(expr);
    internal TypeInfo VisitTernary(Expr.Ternary expr) => CheckTernary(expr);
    internal TypeInfo VisitUnary(Expr.Unary expr) => CheckUnary(expr);
    internal TypeInfo VisitDelete(Expr.Delete expr) => CheckDelete(expr);

    // Compound assignment operators (TypeChecker.Operators.cs)
    internal TypeInfo VisitCompoundAssign(Expr.CompoundAssign expr) => CheckCompoundAssign(expr);
    internal TypeInfo VisitCompoundSet(Expr.CompoundSet expr) => CheckCompoundSet(expr);
    internal TypeInfo VisitCompoundSetPrivate(Expr.CompoundSetPrivate expr) => CheckCompoundSetPrivate(expr);
    internal TypeInfo VisitCompoundSetIndex(Expr.CompoundSetIndex expr) => CheckCompoundSetIndex(expr);
    internal TypeInfo VisitLogicalAssign(Expr.LogicalAssign expr) => CheckLogicalAssign(expr);
    internal TypeInfo VisitLogicalSet(Expr.LogicalSet expr) => CheckLogicalSet(expr);
    internal TypeInfo VisitLogicalSetPrivate(Expr.LogicalSetPrivate expr) => CheckLogicalSetPrivate(expr);
    internal TypeInfo VisitLogicalSetIndex(Expr.LogicalSetIndex expr) => CheckLogicalSetIndex(expr);
    internal TypeInfo VisitPrefixIncrement(Expr.PrefixIncrement expr) => CheckPrefixIncrement(expr);
    internal TypeInfo VisitPostfixIncrement(Expr.PostfixIncrement expr) => CheckPostfixIncrement(expr);

    // Function calls (TypeChecker.Calls.cs)
    internal TypeInfo VisitCall(Expr.Call expr) => CheckCall(expr);

    // Property access (TypeChecker.Properties.cs)
    internal TypeInfo VisitGet(Expr.Get expr) => CheckGet(expr);
    internal TypeInfo VisitSet(Expr.Set expr) => CheckSet(expr);
    internal TypeInfo VisitGetPrivate(Expr.GetPrivate expr) => CheckGetPrivate(expr);
    internal TypeInfo VisitSetPrivate(Expr.SetPrivate expr) => CheckSetPrivate(expr);
    internal TypeInfo VisitCallPrivate(Expr.CallPrivate expr) => CheckCallPrivate(expr);
    internal TypeInfo VisitThis(Expr.This expr) => CheckThis(expr);
    internal TypeInfo VisitNew(Expr.New expr) => CheckNew(expr);
    internal TypeInfo VisitSuper(Expr.Super expr) => CheckSuper(expr);
    internal TypeInfo VisitSetSuper(Expr.SetSuper expr) => CheckSetSuper(expr);

    // Index access (TypeChecker.Properties.Index.cs)
    internal TypeInfo VisitGetIndex(Expr.GetIndex expr) => CheckGetIndex(expr);
    internal TypeInfo VisitSetIndex(Expr.SetIndex expr) => CheckSetIndex(expr);

    private TypeInfo CheckAwait(Expr.Await awaitExpr)
    {
        bool isModuleTopLevel = _allowHostedTopLevelAwait && _currentFunctionReturnType is null &&
            _currentModule is { IsScript: false, IsCommonJs: false };
        if (!_inAsyncFunction && !isModuleTopLevel)
        {
            throw new TypeCheckException(
                "'await' is only valid inside an async function.",
                tsCode: "TS1308");
        }

        TypeInfo exprType = CheckExpr(awaitExpr.Expression);
        // Promise is represented as an Any-valued special global, so the
        // ordinary member-call path cannot preserve Promise.resolve<T>'s T.
        // Recover it only for a directly awaited intrinsic resolve. Keeping
        // the call itself Any retains the checker's intentionally permissive
        // Promise method surface, while preventing a known primitive await
        // from needlessly tainting numeric locals as possibly undefined.
        if (_environment.Get("Promise") is null
            && awaitExpr.Expression is Expr.Call
            {
                Optional: false,
                Callee: Expr.Get
                {
                    Optional: false,
                    Object: Expr.Variable { Name.Lexeme: "Promise" },
                    Name.Lexeme: "resolve"
                },
                Arguments: [var resolvedValue]
            }
            && _typeMap.Get(resolvedValue) is { } resolvedType)
        {
            return ResolveAwaitedType(resolvedType);
        }
        return ResolveAwaitedType(exprType);
    }

    private TypeInfo CheckImportMeta(Expr.ImportMeta im)
    {
        // The parser already reports TS17012 for `import.foo`. Keep the malformed
        // meta-property permissive during recovery so a following `.bar` does not
        // manufacture a second, unrelated missing-property diagnostic.
        if (im.IsInvalidProperty)
            return TypeInfo.Any.Shared;

        // lib.es5 declares the extensible ImportMeta interface; later libraries and
        // user `declare global` blocks augment it. Prefer that authoritative merged
        // shape whenever a program resolver supplied libraries.
        if (_environment.GetTypeBinding("ImportMeta") is { } declaredImportMeta)
            return declaredImportMeta;

        // Standalone product checking keeps its historical runtime-oriented shape.
        return new TypeInfo.Record(
            new Dictionary<string, TypeInfo>
            {
                ["url"] = TypeInfo.String.Shared,
                ["dirname"] = TypeInfo.String.Shared,
                ["filename"] = TypeInfo.String.Shared
            }.ToFrozenDictionary()
        );
    }

    // Promise.resolve("...") widens to Promise<string>, but the module graph
    // still needs the literal when an import awaits that value. Follow only
    // immutable bindings and the library resolve method, without rechecking
    // expressions or narrowing their TypeScript types.
    private string? GetDynamicImportSpecifier(Expr path, TypeInfo pathType)
    {
        if (pathType is TypeInfo.StringLiteral literal)
            return literal.Value;
        if (pathType is not TypeInfo.String || _promiseResolve is null || _defaultLibraryPromiseBinding is null)
            return null;

        HashSet<BindingSymbol>? visited = null;
        while (true)
        {
            switch (UnwrapTransparentForWidening(path))
            {
                case Expr.Literal { Value: string specifier }:
                    return specifier;
                case Expr.Variable variable when Bindings.GetSymbol(variable.Name) is { } binding &&
                    _typeMap.GetConstInitializer(binding) is { } initializer &&
                    (visited ??= []).Add(binding):
                    path = initializer;
                    break;
                case Expr.Await { Expression: Expr.Call { Optional: false, Arguments: [var value] } call }
                    when call.Callee is Expr.Get { Optional: false, Object: Expr.Variable receiver } &&
                        ReferenceEquals(Bindings.GetSymbol(receiver.Name), _defaultLibraryPromiseBinding) &&
                        ReferenceEquals(_typeMap.Get(call.Callee), _promiseResolve):
                    path = value;
                    break;
                default:
                    return null;
            }
        }
    }

    private TypeInfo CheckDynamicImport(Expr.DynamicImport di)
    {
        if (di.IsSourcePhase)
            return CheckDynamicSourceImport(di);

        TypeInfo pathType = CheckExpr(di.PathExpression);

        // Path must be string, string literal, or any
        bool isValidPath = pathType is TypeInfo.String
                        || pathType is TypeInfo.StringLiteral
                        || pathType is TypeInfo.Any;

        if (!isValidPath)
        {
            throw new TypeCheckException($" Dynamic import path must be a string, got '{pathType}'.", tsCode: "TS2345");
        }

        // For string literal paths, try to resolve the module and return Promise<Module>
        if (GetDynamicImportSpecifier(di.PathExpression, pathType) is { } specifier)
        {
            // Track this path for module discovery (even if resolution fails)
            _dynamicImportPaths.Add(specifier);
            if (_currentModule is not null)
                _dynamicImportReferences.Add((specifier, _currentModule.Path));

            // Try to resolve the module and get its exports
            if (_moduleResolver != null && _currentModule != null)
            {
                try
                {
                    string resolvedPath = _moduleResolver.ResolveModulePath(specifier, _currentModule.Path);
                    var targetModule = _moduleResolver.GetCachedModule(resolvedPath);

                    if (targetModule != null && targetModule.IsTypeChecked)
                    {
                        // Build module namespace type from exports
                        var moduleType = new TypeInfo.Module(
                            resolvedPath,
                            targetModule.ExportedTypes.ToFrozenDictionary(),
                            targetModule.DefaultExportType
                        );
                        return new TypeInfo.Promise(moduleType);
                    }
                }
                catch
                {
                    // Module resolution failed - fall through to Promise<any>
                }
            }
        }

        // Variable paths or unresolved modules: Promise<any>
        return new TypeInfo.Promise(TypeInfo.Any.Shared);
    }

    private TypeInfo CheckYield(Expr.Yield yieldExpr)
    {
        if (!_inGeneratorFunction)
        {
            throw new TypeCheckException("'yield' is only valid inside a generator function.", tsCode: "TS1163");
        }

        if (yieldExpr.Value != null)
        {
            TypeInfo valueType = CheckExpr(yieldExpr.Value);

            // For yield*, the expression must be iterable and we yield each element
            if (yieldExpr.IsDelegating)
            {
                // yield* requires an iterable (array, generator, etc.)
                TypeInfo delegatedElement = GetIterableElementType(valueType);
                // The delegated iterable's element type flows into the enclosing generator's yield type
                // (#548): `function* g() { yield* [1, 2]; }` yields `number`, so it must infer
                // Generator<number>, not Generator<void>. Collected only while that type is being inferred.
                _inferredYieldTypes?.Add(delegatedElement);
                return valueType switch
                {
                    TypeInfo.Generator generator => generator.ReturnType,
                    TypeInfo.AsyncGenerator generator => generator.ReturnType,
                    _ => TypeInfo.Any.Shared,
                };
            }

            _inferredYieldTypes?.Add(valueType);
            return GetGeneratorNextType();
        }

        // Bare `yield` yields `undefined`; it contributes `undefined` to the inferred yield type (#548).
        _inferredYieldTypes?.Add(TypeInfo.Undefined.Shared);
        return GetGeneratorNextType();
    }

    private TypeInfo GetGeneratorNextType() => _currentFunctionReturnType switch
    {
        TypeInfo.Generator generator => generator.NextType,
        TypeInfo.AsyncGenerator generator => generator.NextType,
        _ => TypeInfo.Any.Shared,
    };

    /// <summary>
    /// Gets the element type from an iterable type (for yield* delegation).
    /// </summary>
    private TypeInfo GetIterableElementType(TypeInfo type)
    {
        // Async generators are valid yield* delegates but are deliberately not spreadable by the
        // synchronous spread helper.
        if (type is TypeInfo.AsyncGenerator asyncGen)
            return asyncGen.YieldType;

        if (TryGetSpreadElementType(type, out var elementType))
            return elementType;

        throw new TypeCheckException($" Type '{type}' is not iterable for yield*.", tsCode: "TS2488");
    }

    /// <summary>
    /// Tries to get the element type from a spreadable/iterable type.
    /// Returns true if the type is spreadable, with the element type in the out parameter.
    /// </summary>
    private bool TryGetSpreadElementType(TypeInfo type, out TypeInfo elementType)
    {
        switch (type)
        {
            case TypeInfo.Array arr:
                elementType = arr.ElementType;
                return true;
            case TypeInfo.Iterator iter:
                elementType = iter.ElementType;
                return true;
            case TypeInfo.Iterable iterable:
                elementType = iterable.ElementType;
                return true;
            case TypeInfo.Generator gen:
                elementType = gen.YieldType;
                return true;
            case TypeInfo.Set set:
                elementType = set.ElementType;
                return true;
            case TypeInfo.Map map:
                elementType = TypeInfo.Tuple.FromTypes([map.KeyType, map.ValueType], 2);
                return true;
            case TypeInfo.String:
            case TypeInfo.StringLiteral:
                elementType = TypeInfo.String.Shared;
                return true;
            case TypeInfo.Any:
                elementType = TypeInfo.Any.Shared;
                return true;
            case TypeInfo.TypedArray typed:
                elementType = typed.ElementType.StartsWith("Big")
                    ? (TypeInfo)TypeInfo.BigInt.Shared
                    : new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER);
                return true;
            // Buffer is a Uint8Array subclass in Node, so it spreads to numbers. (#1282)
            case TypeInfo.Buffer:
                elementType = new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER);
                return true;
            default:
                // A hand-written object exposing [Symbol.iterator] is spreadable structurally (#485).
                return TryGetStructuralIterableElement(type, out elementType);
        }
    }

    /// <summary>
    /// Resolves the Awaited&lt;T&gt; type - recursively unwraps Promise types.
    /// Handles Promise<T> → T, Promise<Promise<T>> → T, and distributes over unions.
    /// </summary>
    private TypeInfo ResolveAwaitedType(TypeInfo type) => type switch
    {
        TypeInfo.Promise p => ResolveAwaitedType(p.ValueType),
        TypeInfo.InstantiatedGeneric
        {
            GenericDefinition: TypeInfo.GenericInterface { Name: "PromiseLike" } definition,
            TypeArguments: [var value]
        } when _hasDefaultLibraries &&
            ReferenceEquals(definition, _globalDeclarationEnvironment?.GetTypeBinding("PromiseLike")) =>
            ResolveAwaitedType(value),
        TypeInfo.Instance instance when TryGetDefaultLibraryPromiseType(instance, out var promise) =>
            ResolveAwaitedType(promise.ValueType),
        TypeInfo.Union u => new TypeInfo.Union(
            u.FlattenedTypes.Select(ResolveAwaitedType).ToList()),
        _ => type
    };

    private TypeInfo CheckTypeAssertion(Expr.TypeAssertion ta)
    {
        // Handle 'as const' - deep readonly inference with literal types
        if (ta.TargetType == "const")
        {
            return InferConstType(ta.Expression, CheckExpr(ta.Expression));
        }

        // Resolve the target node-first: a composite target such as a conditional type whose
        // extends clause is a function type (`X extends () => infer U ? U : V`) is mis-scanned by
        // the string resolver (the '>' of '=>' reads as a closing bracket, so the conditional's
        // '?' is missed and the type garbles). The node path resolves it structurally; the string
        // path stays the fallback for any node the migration doesn't cover yet (#346).
        long editorVersion = BeginEditorExpressionAnnotation(ta);
        TypeInfo targetType = (ta.TargetTypeNode is { } targetNode ? TryToTypeInfo(targetNode) : null)
            ?? ToTypeInfo(ta.TargetType);
        CompleteEditorExpressionAnnotation(ta, editorVersion);

        // Assertions provide tuple context to fresh literals while ordinary array-to-tuple
        // assignment keeps its length requirements. Preserve positions instead of comparing
        // a union of literal element types with every asserted tuple element.
        TypeInfo sourceType = CheckExprWithContext(ta.Expression, FlattenTupleSpreads(targetType));

        // Allow any <-> anything (escape hatch)
        if (sourceType is TypeInfo.Any || targetType is TypeInfo.Any)
            return targetType;

        // An unconstrained type parameter can be instantiated with the source type, so the two
        // types sufficiently overlap for an assertion (`null as T` is accepted by tsc). A
        // constrained parameter is checked normally against its constraint and can still report
        // TS2352 (`null as T extends Base`). This is assertion-only; assignability to a bare type
        // parameter remains intentionally strict.
        if (targetType is TypeInfo.TypeParameter { Constraint: null })
            return targetType;

        // Check if types are related (either direction)
        if (IsCompatible(targetType, sourceType) || IsCompatible(sourceType, targetType))
            return targetType;

        throw new TypeCheckException($" Cannot assert type '{sourceType}' to '{targetType}'.", tsCode: "TS2352");
    }

    private TypeInfo CheckSatisfies(Expr.Satisfies sat)
    {
        // Node-first, mirroring CheckTypeAssertion (#346): a composite constraint such as a
        // conditional with a function-type extends clause garbles in the string resolver.
        long editorVersion = BeginEditorExpressionAnnotation(sat);
        TypeInfo constraintType = (sat.ConstraintTypeNode is { } constraintNode ? TryToTypeInfo(constraintNode) : null)
            ?? ToTypeInfo(sat.ConstraintType);
        CompleteEditorExpressionAnnotation(sat, editorVersion);
        TypeInfo inferredType = CheckExprWithContext(sat.Expression, constraintType);

        // Escape hatches - any/unknown constraints always pass
        if (constraintType is TypeInfo.Any or TypeInfo.Unknown)
            return inferredType;

        // any value satisfies any constraint
        if (inferredType is TypeInfo.Any)
            return inferredType;

        // One-way validation: inferred must be assignable TO constraint
        if (!IsCompatible(constraintType, inferredType))
        {
            throw new TypeCheckException(
                $"Type '{inferredType}' does not satisfy constraint '{constraintType}'.", tsCode: "TS1360");
        }

        // Key difference from 'as': return the inferred type, not the constraint type
        return inferredType;
    }

    /// <summary>
    /// Infers the const type for an expression, recursively converting:
    /// - Array literals to tuples with literal element types
    /// - Object literals to records with literal property types
    /// - Primitive literals to their literal types (string literal, number literal, etc.)
    /// </summary>
    private TypeInfo InferConstType(Expr expr, TypeInfo sourceType)
    {
        TypeInfo result = expr switch
        {
            Expr.ArrayLiteral arr => InferConstArrayType(arr),
            Expr.ObjectLiteral obj => InferConstObjectType(obj, sourceType as TypeInfo.Record),
            Expr.Literal lit => InferConstLiteralType(lit.Value),
            _ => sourceType // Variables and other expressions keep their inferred type
        };
        if (expr is Expr.ObjectLiteral or Expr.ArrayLiteral)
        {
            _typeMap.Set(expr, result);
            RecordEditorExpressionType(expr, result);
        }
        return result;
    }

    /// <summary>
    /// Converts an array literal to a readonly tuple type with literal element types.
    /// The tuple is marked <see cref="TypeInfo.Tuple.IsReadonly"/> because <c>as const</c> produces
    /// readonly literal-typed elements; this both rejects element writes and protects the literal
    /// element types from <c>const</c>-initializer widening (#493 — see <see cref="WidenLiteralType"/>).
    /// </summary>
    private TypeInfo InferConstArrayType(Expr.ArrayLiteral arr)
    {
        var elementTypes = arr.Elements
            .Select(e => InferConstType(e, CheckExpr(e)))
            .ToList();
        return TypeInfo.Tuple.FromTypes(elementTypes, elementTypes.Count, isReadonly: true);
    }

    /// <summary>
    /// Converts an object literal to a readonly record type with literal property types.
    /// The record is marked <see cref="TypeInfo.Record.IsReadonly"/> because <c>as const</c> produces
    /// readonly literal-typed members; this both rejects member writes with TS2540 and protects the
    /// literal member types from <c>const</c>-initializer widening (#493 — see <see cref="WidenLiteralType"/>).
    /// </summary>
    private TypeInfo InferConstObjectType(Expr.ObjectLiteral obj, TypeInfo.Record? source)
    {
        var fields = new Dictionary<string, TypeInfo>();
        var getters = new HashSet<string>();
        var setters = new HashSet<string>();
        foreach (var prop in obj.Properties)
        {
            if (prop.IsSpread)
            {
                // For spread properties, merge the spread type
                var spreadType = InferConstType(prop.Value, CheckExpr(prop.Value));
                if (spreadType is TypeInfo.Record rec)
                {
                    foreach (var (k, v) in rec.Fields)
                        fields[k] = v;
                }
            }
            else if (prop.Kind == Expr.ObjectPropertyKind.Getter || prop.Kind == Expr.ObjectPropertyKind.Setter)
            {
                // For getters/setters, extract the property type from the function
                string name = GetAccessorMemberName(prop.Key!);
                TypeInfo fnType = CheckExpr(prop.Value);
                if (prop.Kind == Expr.ObjectPropertyKind.Getter && fnType is TypeInfo.Function fn)
                {
                    fields[name] = fn.ReturnType;
                    getters.Add(name);
                }
                else if (prop.Kind == Expr.ObjectPropertyKind.Setter && fnType is TypeInfo.Function setterFn && setterFn.ParamTypes.Count > 0)
                {
                    setters.Add(name);
                    // Only set if not already defined by a getter
                    if (!fields.ContainsKey(name))
                    {
                        fields[name] = setterFn.ParamTypes[0];
                    }
                }
            }
            else if (prop.Key is Expr.IdentifierKey ik)
            {
                fields[ik.Name.Lexeme] = InferConstType(prop.Value, CheckExpr(prop.Value));
            }
            else if (prop.Key is Expr.LiteralKey lk && lk.Literal.Literal is string strKey)
            {
                fields[strKey] = InferConstType(prop.Value, CheckExpr(prop.Value));
            }
            // Keep computed members already resolved while checking this object.
            else if (prop.Key is Expr.ComputedKey computed &&
                TryGetComputedClassMemberName(computed.Expression) is { } computedName)
                fields[computedName] = InferConstType(prop.Value, CheckExpr(prop.Value));
        }
        // Properties with a getter but no setter are getter-only
        var getterOnly = getters.Except(setters).ToFrozenSet();
        return new TypeInfo.Record(fields.ToFrozenDictionary(),
            source?.StringIndexType, source?.NumberIndexType, source?.SymbolIndexType,
            IsReadonly: true,
            GetterOnlyFields: getterOnly.Count > 0 ? getterOnly : null)
        { SymbolFields = source?.SymbolFields };
    }

    /// <summary>
    /// Converts a literal value to its corresponding literal type.
    /// </summary>
    private static TypeInfo InferConstLiteralType(object? value)
    {
        return value switch
        {
            string s => new TypeInfo.StringLiteral(s),
            double d => new TypeInfo.NumberLiteral(d),
            int i => new TypeInfo.NumberLiteral(i),
            bool b => new TypeInfo.BooleanLiteral(b),
            null => TypeInfo.Null.Shared,
            Runtime.Types.SharpTSUndefined => TypeInfo.Undefined.Shared,
            _ => TypeInfo.Any.Shared
        };
    }

    private TypeInfo CheckTemplateLiteral(Expr.TemplateLiteral template)
    {
        // Type check all interpolated expressions (any type is allowed)
        foreach (var expr in template.Expressions)
        {
            CheckExpr(expr);
        }
        // An untagged template with an invalid escape sequence (`\xtraordinary`, `\u{hello}`, ...) is
        // a real syntax error — the parser recovers instead of aborting the whole file (a tagged
        // template's raw form tolerates it fine), so it surfaces here as a normal diagnostic.
        if (template.InvalidEscapeLines != null)
        {
            foreach (var line in template.InvalidEscapeLines)
            {
                RecordTypeError(new TypeCheckException(
                    "Hexadecimal digit expected.", line: line, tsCode: "TS1125"));
            }
        }
        // Template literals always result in string
        return TypeInfo.String.Shared;
    }

    private TypeInfo CheckTaggedTemplateLiteral(Expr.TaggedTemplateLiteral tagged)
    {
        TypeInfo tagType = CheckExpr(tagged.Tag);

        // Check all interpolated expressions
        foreach (var expr in tagged.Expressions)
            CheckExpr(expr);

        // Tag must be callable - return its return type, or any if uncertain
        return tagType switch
        {
            TypeInfo.Function f => f.ReturnType,
            TypeInfo.OverloadedFunction of => of.Implementation.ReturnType,
            TypeInfo.GenericFunction gf => gf.ReturnType,
            TypeInfo.Any => TypeInfo.Any.Shared,
            TypeInfo.Class => TypeInfo.Any.Shared, // constructors are callable but shouldn't be used as tag
            _ => throw new TypeCheckException(
                $"Type Error: Tagged template tag must be callable, got '{tagType}'.", tsCode: "TS2349")
        };
    }

    /// <summary>
    /// Merges the known fields of a spread source (<c>{ ...source }</c>) into <paramref name="fields"/>.
    /// Spread accepts any object-like type per TS, not just object literals. Returns false for
    /// non-object types (primitives, void, etc.) which should be reported as TS2698.
    /// Class-like and dynamic sources (Instance/Class/Any/Unknown) are accepted without merging
    /// concrete fields, mirroring the pre-existing Instance behavior.
    /// </summary>
    private bool TryMergeSpreadFields(
        TypeInfo spreadType,
        Dictionary<string, TypeInfo> fields,
        HashSet<string>? optionalFields = null)
    {
        void MergeField(string name, TypeInfo value, bool sourceOptional)
        {
            if (sourceOptional && fields.TryGetValue(name, out TypeInfo? previous))
            {
                // A missing right-hand property leaves the earlier value in
                // place. Its optionality therefore cannot erase prior presence.
                if (!_exactOptionalPropertyTypes)
                    value = value switch
                    {
                        TypeInfo.Undefined => TypeInfo.Never.Shared,
                        TypeInfo.Union values => values.FlattenedTypes
                            .Where(part => part is not TypeInfo.Undefined)
                            .Aggregate((TypeInfo)TypeInfo.Never.Shared, CreateUnion),
                        _ => value,
                    };
                fields[name] = CreateUnion(previous, value);
                return;
            }
            fields[name] = value;
            if (sourceOptional) optionalFields?.Add(name);
            else optionalFields?.Remove(name);
        }

        switch (spreadType)
        {
            case TypeInfo.Record record:
                foreach (var kv in record.Fields)
                    MergeField(kv.Key, kv.Value, record.OptionalFields?.Contains(kv.Key) == true);
                return true;

            case TypeInfo.Interface iface:
                foreach (var kv in iface.GetAllMembers())
                    MergeField(kv.Key, kv.Value, iface.GetAllOptionalMembers().Contains(kv.Key));
                return true;

            case TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericInterface } instantiated
                when FlattenInstantiatedInterface(instantiated) is { } flattened:
                return TryMergeSpreadFields(flattened, fields, optionalFields);

            case TypeInfo.TypeParameter { Constraint: { } constraint }:
                return TryMergeSpreadFields(constraint, fields, optionalFields);

            case TypeInfo.TypeParameter:
                // An unconstrained generic can be spread, but contributes no statically known keys.
                return true;

            case TypeInfo.Intersection intersection:
                // Spread of an intersection contributes the fields of every object-like constituent.
                // Reject only if no constituent is object-like (e.g. `string & number`).
                var intersectionParts = new List<(Dictionary<string, TypeInfo> Fields, HashSet<string> Optional)>();
                foreach (var part in intersection.Types)
                {
                    var partFields = new Dictionary<string, TypeInfo>(StringComparer.Ordinal);
                    var partOptional = new HashSet<string>(StringComparer.Ordinal);
                    if (TryMergeSpreadFields(part, partFields, partOptional))
                        intersectionParts.Add((partFields, partOptional));
                }
                foreach (string name in intersectionParts.SelectMany(part => part.Fields.Keys).Distinct(StringComparer.Ordinal))
                {
                    var members = intersectionParts.Where(part => part.Fields.ContainsKey(name)).ToList();
                    MergeField(name, SimplifyIntersection(members.Select(part => part.Fields[name]).ToList()),
                        members.All(part => part.Optional.Contains(name)));
                }
                return intersectionParts.Count != 0;

            case TypeInfo.SpreadType spread:
                return TryMergeSpreadFields(spread.Inner, fields, optionalFields);

            case TypeInfo.Union union:
            {
                List<TypeInfo> parts = union.FlattenedTypes
                    .Where(part => part is not (TypeInfo.Null or TypeInfo.Undefined or TypeInfo.Never))
                    .ToList();
                if (parts.Count == 0)
                    return true;

                var alternatives = new List<(Dictionary<string, TypeInfo> Fields, HashSet<string> Optional)>();
                foreach (TypeInfo part in parts)
                {
                    var partFields = new Dictionary<string, TypeInfo>(StringComparer.Ordinal);
                    var partOptional = new HashSet<string>(StringComparer.Ordinal);
                    if (!TryMergeSpreadFields(part, partFields, partOptional))
                        return false;
                    alternatives.Add((partFields, partOptional));
                }

                foreach (string name in alternatives.SelectMany(alternative => alternative.Fields.Keys).Distinct(StringComparer.Ordinal))
                {
                    List<TypeInfo> valueTypes = alternatives
                        .Where(alternative => alternative.Fields.ContainsKey(name))
                        .Select(alternative => alternative.Fields[name])
                        .ToList();
                    TypeInfo valueType = CollapseOrCreateUnion(valueTypes);
                    bool sourceOptional = union.FlattenedTypes.Any(part => part is TypeInfo.Null or TypeInfo.Undefined) || alternatives.Any(alternative =>
                        !alternative.Fields.ContainsKey(name) || alternative.Optional.Contains(name));
                    MergeField(name, valueType, sourceOptional);
                }
                return true;
            }

            // Class-like / dynamic sources: accept but don't enumerate concrete fields here.
            case TypeInfo.Instance:
            case TypeInfo.Class:
            case TypeInfo.GenericClass:
            case TypeInfo.InstantiatedGeneric:
            case TypeInfo.Any:
            case TypeInfo.Unknown:
            case TypeInfo.Object:
                return true;

            default:
                return false;
        }
    }

    private TypeInfo CheckObject(Expr.ObjectLiteral obj, TypeInfo? contextualType = null)
    {
        contextualType ??= _jsxAttributeContexts.GetValueOrDefault(obj);
        contextualType = SelectObjectLiteralContext(obj, contextualType);
        Dictionary<string, TypeInfo> fields = [];
        HashSet<string> optionalFields = [];
        TypeInfo? stringIndexType = null;
        TypeInfo? numberIndexType = null;
        TypeInfo? symbolIndexType = null;
        Dictionary<BindingSymbol, TypeInfo>? symbolFields = null;

        // Track accessor properties for two-pass type inference
        List<Expr.Property> accessorProps = [];
        bool hasAccessors = false;
        // Track getter/setter names to identify getter-only properties
        HashSet<string> getterNames = [];
        HashSet<string> setterNames = [];
        Dictionary<string, int> explicitPropertyLines = new(StringComparer.Ordinal);

        // Pass 1: Collect property types without checking accessor bodies
        // For accessors, use type annotations only (don't check bodies yet)
        foreach (var prop in obj.Properties)
        {
            if (prop.IsSpread)
            {
                // Spread property - merge fields from the spread object
                TypeInfo spreadType = CheckExpr(prop.Value);
                if (prop.Value is Expr.Variable spreadVariable &&
                    _environment.GetValueBinding(spreadVariable.Name.Lexeme) is { } spreadSymbol &&
                    _uninitializedImplicitAnyVarSymbols.Contains(spreadSymbol))
                {
                    throw new TypeCheckException(
                        "Spread types may only be created from object types.",
                        spreadVariable.Name.Line,
                        tsCode: "TS2698");
                }
                if (spreadType is TypeInfo.Any)
                {
                    stringIndexType = TypeInfo.Any.Shared;
                    continue;
                }
                Dictionary<string, TypeInfo> spreadFields = [];
                HashSet<string> spreadOptional = [];
                if (!_jsxAttributeObjects.Contains(obj) && TryMergeSpreadFields(spreadType, spreadFields, spreadOptional))
                    foreach (string name in spreadFields.Keys)
                        if (!spreadOptional.Contains(name) && explicitPropertyLines.Remove(name, out int line))
                            RecordTypeError(new TypeCheckException(
                                $"'{name}' is specified more than once, so this usage will be overwritten.",
                                line, tsCode: "TS2783"));
                if (!TryMergeSpreadFields(spreadType, fields, optionalFields))
                {
                    throw new TypeCheckException($" Spread in object literal requires an object, got '{spreadType}'.", tsCode: "TS2698");
                }
            }
            else if (prop.Kind == Expr.ObjectPropertyKind.Getter)
            {
                hasAccessors = true;
                accessorProps.Add(prop);

                // Getter - extract return type from annotation only (don't check body yet)
                ValidateComputedPropertyNameType(prop.Key!);
                string name = GetAccessorMemberName(prop.Key!);
                getterNames.Add(name);
                if (prop.Value is Expr.ArrowFunction arrow && arrow.ReturnType != null)
                {
                    fields[name] = ResolveAnnotation(arrow.ReturnType, arrow.ReturnTypeNode, arrow, EditorAnnotationSlot.Return)!;
                }
                else
                {
                    // No return type annotation - use Any for now (will be inferred on pass 2)
                    fields[name] = TypeInfo.Any.Shared;
                }
            }
            else if (prop.Kind == Expr.ObjectPropertyKind.Setter)
            {
                hasAccessors = true;
                accessorProps.Add(prop);

                // Setter - extract parameter type from annotation only
                ValidateComputedPropertyNameType(prop.Key!);
                string name = GetAccessorMemberName(prop.Key!);
                setterNames.Add(name);
                if (prop.Value is Expr.ArrowFunction arrow && arrow.Parameters.Count > 0 && arrow.Parameters[0].Type != null)
                {
                    // If getter already defined the type, verify compatibility
                    if (!fields.ContainsKey(name))
                    {
                        fields[name] = ResolveAnnotation(arrow.Parameters[0].Type, arrow.Parameters[0].TypeAnnotationNode, arrow.Parameters[0])!;
                    }
                }
                else if (!fields.ContainsKey(name))
                {
                    // No type annotation - use Any for now
                    fields[name] = TypeInfo.Any.Shared;
                }
            }
            else
            {
                if (prop.IsShorthandDefault)
                {
                    // A `{ a = 5 }` CoverInitializedName reaching CheckObject was used as a plain object
                    // literal expression, not a destructuring target (assignment-destructuring patterns are
                    // consumed by BuildDestructuringAssignment before type-checking). tsc rejects it (#780).
                    throw new TypeCheckException(
                        " '=' can only be used in an object literal property inside a destructuring assignment.",
                        tsCode: "TS1312");
                }

                TypeInfo? context = ObjectMemberContext(contextualType, prop.Key);
                if (_jsxAttributeObjects.Contains(obj) &&
                    UnwrapTransparentForWidening(prop.Value) is not (Expr.ObjectLiteral or Expr.ArrayLiteral))
                    context = null; // The JSX pipeline selects and contextualizes direct callbacks later.
                TypeInfo rawValue = CheckExprWithContext(prop.Value, context);
                TypeInfo valueType = _jsxAttributeObjects.Contains(obj)
                    ? rawValue : WidenMutableMemberValue(prop.Value, rawValue, context);

                switch (prop.Key)
                {
                    case Expr.IdentifierKey ik:
                        fields[ik.Name.Lexeme] = valueType;
                        optionalFields.Remove(ik.Name.Lexeme);
                        break;

                    case Expr.LiteralKey lk when lk.Literal.Type == TokenType.STRING:
                        fields[(string)lk.Literal.Literal!] = valueType;
                        optionalFields.Remove((string)lk.Literal.Literal!);
                        break;

                    case Expr.LiteralKey lk when lk.Literal.Type == TokenType.NUMBER:
                        // Number keys are converted to strings in JS/TS
                        fields[lk.Literal.Literal!.ToString()!] = valueType;
                        optionalFields.Remove(lk.Literal.Literal!.ToString()!);
                        numberIndexType = UnifyIndexTypes(numberIndexType, valueType);
                        break;

                    case Expr.ComputedKey ck:
                        TypeInfo keyType = CheckExpr(ck.Expression);
                        // Infer index signature based on key type
                        if (keyType is (TypeInfo.Symbol or TypeInfo.UniqueSymbol) &&
                            TryGetWellKnownSymbolMemberName(ck.Expression) is { } wellKnownSymbolName)
                        {
                            // Symbol.iterator/toStringTag/toPrimitive/... — a named member (canonical
                            // "@@name", matching interfaces/classes), not merged into the symbol index
                            // signature. Merging would lose the per-symbol type (#99 Cluster B).
                            // TS1117: tsc rejects a second plain (non-accessor) property with the same
                            // canonical name — an object literal, unlike a class/interface, can't
                            // overload. Getter/setter pairs are exempt (handled in their own branches,
                            // which never touch `fields` at this point) but a second PLAIN duplicate is not.
                            if (!getterNames.Contains(wellKnownSymbolName) && !setterNames.Contains(wellKnownSymbolName)
                                && fields.ContainsKey(wellKnownSymbolName))
                                RecordTypeError(new TypeCheckException(
                                    " An object literal cannot have multiple properties with the same name.",
                                    line: TryGetExprLine(ck.Expression), tsCode: "TS1117"));
                            fields[wellKnownSymbolName] = valueType;
                        }
                        else if (keyType is TypeInfo.String)
                            stringIndexType = UnifyIndexTypes(stringIndexType, valueType);
                        else if (keyType is TypeInfo.Primitive n && n.Type == TokenType.TYPE_NUMBER)
                            numberIndexType = UnifyIndexTypes(numberIndexType, valueType);
                        else if (keyType is TypeInfo.Symbol or TypeInfo.UniqueSymbol)
                        {
                            symbolIndexType = UnifyIndexTypes(symbolIndexType, valueType);
                            if (GetSymbolKeyBinding((ck.Expression as Expr.Variable)?.Name, keyType) is { } binding)
                                (symbolFields ??= [])[binding] = valueType;
                        }
                        else if (keyType is TypeInfo.StringLiteral sl)
                        {
                            fields[sl.Value] = valueType;  // Known key at compile time
                            optionalFields.Remove(sl.Value);
                        }
                        else if (keyType is TypeInfo.NumberLiteral nl)
                        {
                            fields[nl.Value.ToString()] = valueType;
                            optionalFields.Remove(nl.Value.ToString());
                        }
                        else if (keyType is TypeInfo.Any)
                            stringIndexType = UnifyIndexTypes(stringIndexType, valueType);
                        else if (keyType is TypeInfo.Union)
                            // Union of string/number types - use string index signature
                            stringIndexType = UnifyIndexTypes(stringIndexType, valueType);
                        else
                            // Record (don't throw) so every offending computed key in this object
                            // literal is reported, not just the first — mirrors the interface
                            // string-index-collision loop (TS2411) elsewhere in this file.
                            RecordTypeError(new TypeCheckException(" A computed property name must be of type 'string', 'number', 'symbol', or 'any'.", line: TryGetExprLine(ck.Expression), tsCode: "TS2464"));
                        break;
                }
            }
            if (!prop.IsSpread)
            {
                string? name = FreshCallPropertyName(prop.Key);
                if (name is not null)
                    explicitPropertyLines[name] = prop.Key switch
                    {
                        Expr.IdentifierKey identifier => identifier.Name.Line,
                        Expr.LiteralKey literal => literal.Literal.Line,
                        _ => TryGetExprLine(prop.Value) ?? _currentStatementLine ?? 0,
                    };
            }
        }

        // Pass 2: If there are accessors, build the object type and re-check accessor bodies with proper 'this'
        if (hasAccessors)
        {
            // Data members have already completed fresh/contextual inference.
            var objectType = new TypeInfo.Record(
                fields.ToFrozenDictionary(),
                stringIndexType,
                numberIndexType,
                symbolIndexType
            );

            // Set contextual 'this' type for accessor bodies
            var previousPendingThis = _pendingObjectThisType;
            _pendingObjectThisType = objectType;

            try
            {
                // Re-check accessor bodies with proper 'this' type
                foreach (var prop in accessorProps)
                {
                    if (prop.Kind == Expr.ObjectPropertyKind.Getter)
                    {
                        string name = GetAccessorMemberName(prop.Key!);
                        TypeInfo getterType = CheckExpr(prop.Value);

                        // Update the field type with the actual inferred type
                        if (getterType is TypeInfo.Function fn)
                        {
                            fields[name] = fn.ReturnType;
                        }
                        else
                        {
                            fields[name] = getterType;
                        }
                    }
                    else if (prop.Kind == Expr.ObjectPropertyKind.Setter)
                    {
                        string name = GetAccessorMemberName(prop.Key!);
                        TypeInfo setterType = CheckExpr(prop.Value);

                        // Setter - extract the parameter type (or merge with existing getter type)
                        if (setterType is TypeInfo.Function fn && fn.ParamTypes.Count > 0)
                        {
                            // If getter already defined the type, verify compatibility
                            if (!fields.ContainsKey(name))
                            {
                                fields[name] = fn.ParamTypes[0];
                            }
                        }
                    }
                }
            }
            finally
            {
                _pendingObjectThisType = previousPendingThis;
            }
        }

        // Properties with a getter but no setter are getter-only
        var getterOnly = getterNames.Except(setterNames).ToFrozenSet();
        return new TypeInfo.Record(fields.ToFrozenDictionary(), stringIndexType, numberIndexType, symbolIndexType,
            OptionalFields: optionalFields.Count > 0 ? optionalFields.ToFrozenSet() : null,
            GetterOnlyFields: getterOnly.Count > 0 ? getterOnly : null)
        { SymbolFields = symbolFields?.ToFrozenDictionary() };
    }

    /// <summary>
    /// Gets the string name from a property key for type checking.
    /// </summary>
    private static string GetPropertyKeyNameForTypeCheck(Expr.PropertyKey key)
    {
        return key switch
        {
            Expr.IdentifierKey ik => ik.Name.Lexeme,
            Expr.LiteralKey lk when lk.Literal.Type == TokenType.STRING => (string)lk.Literal.Literal!,
            Expr.LiteralKey lk when lk.Literal.Type == TokenType.NUMBER => lk.Literal.Literal!.ToString()!,
            Expr.ComputedKey => "[computed]", // Computed keys need special handling at runtime
            _ => throw new TypeCheckException("Invalid property key for accessor.", tsCode: "TS1170")
        };
    }

    /// <summary>
    /// Accessor-name resolution used when inferring an object literal's type: a well-known-symbol
    /// computed key (<c>get [Symbol.toPrimitive]()</c>) uses the canonical <c>@@name</c> form —
    /// matching how interfaces/classes model the same members (<see cref="TryGetWellKnownSymbolMemberName"/>)
    /// — so it lands as a distinct named field instead of collapsing multiple accessors onto the
    /// literal string <c>"[computed]"</c>. Anything else falls back to <see cref="GetPropertyKeyNameForTypeCheck"/>.
    /// </summary>
    private string GetAccessorMemberName(Expr.PropertyKey key) =>
        key is Expr.ComputedKey ck && TryGetWellKnownSymbolMemberName(ck.Expression) is { } wellKnownName
            ? wellKnownName
            : GetPropertyKeyNameForTypeCheck(key);

    /// <summary>
    /// TS2464: an object-literal accessor's computed key (<c>get [expr]() {}</c>/<c>set [expr](v) {}</c>)
    /// must be of type string/number/symbol/any, mirroring tsc. The plain-property computed-key switch
    /// in <see cref="CheckObject"/> validates this inline (it also needs the key's type to route index
    /// signatures); accessors only extract a NAME via <see cref="GetAccessorMemberName"/> and never
    /// evaluated/validated the key's type at all, so a non-conforming accessor key silently passed.
    /// Records (doesn't throw) so multiple offending members in one literal are all reported.
    /// </summary>
    private void ValidateComputedPropertyNameType(Expr.PropertyKey key)
    {
        if (key is not Expr.ComputedKey ck) return;
        TypeInfo keyType = CheckExpr(ck.Expression);
        if (IsValidComputedPropertyNameType(keyType)) return;
        RecordTypeError(new TypeCheckException(
            " A computed property name must be of type 'string', 'number', 'symbol', or 'any'.",
            line: TryGetExprLine(ck.Expression), tsCode: "TS2464"));
    }

    private static bool IsValidComputedPropertyNameType(TypeInfo keyType) => keyType switch
    {
        TypeInfo.Any => true,
        TypeInfo.String => true,
        TypeInfo.StringLiteral => true,
        TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } => true,
        TypeInfo.NumberLiteral => true,
        TypeInfo.Symbol or TypeInfo.UniqueSymbol => true,
        TypeInfo.Union u => u.FlattenedTypes.All(IsValidComputedPropertyNameType),
        _ => false,
    };

    /// <summary>
    /// Unifies index signature types - creates a union if types differ.
    /// </summary>
    private TypeInfo UnifyIndexTypes(TypeInfo? existing, TypeInfo newType)
    {
        if (existing == null) return newType;
        if (IsCompatible(existing, newType)) return existing;
        if (IsCompatible(newType, existing)) return newType;
        // Create union if incompatible
        return new TypeInfo.Union([existing, newType]);
    }

    /// <summary>
    /// Widens literal types to their base types for 'this' type inference.
    /// E.g., 0 -> number, "test" -> string, true -> boolean
    /// </summary>
    private static TypeInfo WidenLiteralType(TypeInfo type)
    {
        return type switch
        {
            TypeInfo.NumberLiteral => TypeInfo.Primitive.Number,
            TypeInfo.StringLiteral => TypeInfo.String.Shared,
            TypeInfo.BooleanLiteral => TypeInfo.Primitive.Boolean,
            TypeInfo.BigIntLiteral => TypeInfo.BigInt.Shared,
            TypeInfo.Union u => new TypeInfo.Union(u.FlattenedTypes.Select(WidenLiteralType).ToList()),
            // `as const` (and other readonly) arrays/tuples/records keep their literal element/member
            // types — readonly literal types are never widened (#493). Without this, an `as const`
            // sitting as an array *element* or a spread *member* (positions where `const`-initializer
            // widening recurses through a fresh literal) would be widened away.
            TypeInfo.Array { IsReadonly: true } => type,
            TypeInfo.Tuple { IsReadonly: true } => type,
            TypeInfo.Record { IsReadonly: true } => type,
            TypeInfo.Array arr => new TypeInfo.Array(WidenLiteralType(arr.ElementType)),
            TypeInfo.Record rec => new TypeInfo.Record(
                rec.Fields.ToDictionary(kv => kv.Key, kv => WidenLiteralType(kv.Value)).ToFrozenDictionary(),
                rec.StringIndexType != null ? WidenLiteralType(rec.StringIndexType) : null,
                rec.NumberIndexType != null ? WidenLiteralType(rec.NumberIndexType) : null,
                rec.SymbolIndexType != null ? WidenLiteralType(rec.SymbolIndexType) : null
            ) { SymbolFields = rec.SymbolFields?.ToFrozenDictionary(p => p.Key, p => WidenLiteralType(p.Value)) },
            _ => type
        };
    }

    /// <summary>
    /// Widens the inferred type of an un-annotated <c>const</c> initializer to match TypeScript.
    /// A <c>const</c> binding freezes the <em>binding</em>, not the mutability of an object/array
    /// literal's members, so a fresh object- or array-literal initializer has its property/element
    /// types widened to their base types (<c>const o = { n: 1 }</c> ⇒ <c>{ n: number }</c>), which
    /// keeps a later <c>o.n = 9</c> legal. A bare primitive literal keeps its literal type
    /// (<c>const x = 1</c> ⇒ <c>1</c>), and <c>as const</c> assertions keep their readonly literal
    /// types — including an <c>as const</c> nested inside a plain object literal, sitting as an array
    /// element, or spread into a plain object literal (#493). Non-literal initializers (variables,
    /// calls, …) are not "fresh" and pass through unchanged.
    /// </summary>
    private TypeInfo WidenConstInitializerType(Expr initializer, TypeInfo inferredType)
        => WidenFreshLiteralsForConst(initializer, inferredType, topLevel: true);

    /// <summary>
    /// Recursively widens the literal types produced by <em>fresh</em> object/array literals for a
    /// <c>const</c> binding, while preserving <c>as const</c> assertions and non-literal
    /// expressions. At the binding top level a bare primitive literal is preserved
    /// (<c>const x = 1</c> ⇒ <c>1</c>); inside an object literal it is widened
    /// (<c>{ a: 1 }</c> ⇒ <c>{ a: number }</c>), mirroring the <c>let</c> path.
    /// </summary>
    private TypeInfo WidenFreshLiteralsForConst(Expr expr, TypeInfo type, bool topLevel)
    {
        // `satisfies` and parentheses are transparent to widening:
        // `const o = ({ n: 1 }) satisfies T` widens exactly like `const o = { n: 1 }`.
        Expr inner = UnwrapTransparentForWidening(expr);

        switch (inner)
        {
            // `as const` keeps its readonly literal property/element types.
            case Expr.TypeAssertion { TargetType: "const" }:
                return type;

            // A fresh object literal widens each member; a member that is itself `as const`, or a
            // spread of a non-fresh source, is preserved per-member (see WidenConstObjectLiteralFields).
            case Expr.ObjectLiteral obj when type is TypeInfo.Record rec:
                return rec;

            // A fresh array literal widens only the elements that are themselves fresh. Types
            // contributed by a variable/call/non-fresh spread are already fixed and must retain
            // literal discriminants used for union narrowing.
            case Expr.ArrayLiteral array when type is TypeInfo.Array arr:
                return WidenConstArrayLiteralElements(array, arr);

            // A bare primitive literal: preserved at the binding top level, widened inside a literal.
            case Expr.Literal:
                return topLevel ? type : WidenLiteralType(type);

            // Variables, calls, non-const assertions, …: not fresh — preserve as-is.
            default:
                return type;
        }
    }

    /// <summary>
    /// Widens the fields of a fresh object-literal <see cref="TypeInfo.Record"/> for a <c>const</c>
    /// binding, mirroring TypeScript's freshness rules. A direct <c>name: value</c> member is fresh:
    /// its value expression is widened (recursing so a nested <c>as const</c> survives). A spread
    /// member contributes its source's fields: spreading a <em>fresh</em> inline object literal
    /// widens them (recursively), while spreading a <em>non-fresh</em> source (an <c>as const</c>, a
    /// variable, a call) preserves their already-fixed literal types verbatim — this is what keeps
    /// <c>const o = { ...({ a: 1 } as const) }</c> at <c>{ a: 1 }</c> (#493). Members are processed in
    /// source order so a later member overrides an earlier one (JS spread/override order). A field not
    /// resolved to any member (a computed key, or a non-enumerable spread source) widens
    /// conservatively, and other record metadata (optional/getter-only/index signatures, …) is preserved.
    /// </summary>
    private TypeInfo WidenConstObjectLiteralFields(Expr.ObjectLiteral obj, TypeInfo.Record rec)
    {
        // Resolve, per final field name, the widened member type by walking members in source order
        // so the last writer for a name wins — matching how `rec` itself was merged during inference.
        var resolved = new Dictionary<string, TypeInfo>();
        foreach (var prop in obj.Properties)
        {
            if (prop.IsSpread)
            {
                Expr source = UnwrapTransparentForWidening(prop.Value);
                // The spread source was already type-checked while inferring this object literal;
                // re-checking an r-value here is idempotent and surfaces no new diagnostics.
                TypeInfo sourceType = CheckExpr(prop.Value);
                if (source is Expr.ObjectLiteral innerObj && sourceType is TypeInfo.Record innerRec)
                {
                    // Fresh inline object-literal spread: widen its members recursively.
                    var widenedInner = (TypeInfo.Record)WidenConstObjectLiteralFields(innerObj, innerRec);
                    foreach (var (k, v) in widenedInner.Fields)
                        resolved[k] = v;
                }
                else
                {
                    // Non-fresh spread (`as const`, a variable, a call, …): preserve the source's
                    // already-fixed field types verbatim, so spread `as const` literals survive.
                    foreach (var k in EnumerateRecordLikeFieldNames(sourceType))
                        if (rec.Fields.TryGetValue(k, out var preserved))
                            resolved[k] = preserved;
                }
            }
            else if (prop.Kind == Expr.ObjectPropertyKind.Value &&
                     TryGetStaticFieldNameForWidening(prop.Key, out var name) &&
                     rec.Fields.TryGetValue(name, out var directType))
            {
                resolved[name] = WidenFreshLiteralsForConst(prop.Value, directType, topLevel: false);
            }
        }

        var widenedFields = new Dictionary<string, TypeInfo>(rec.Fields.Count);
        foreach (var (name, fieldType) in rec.Fields)
            widenedFields[name] = resolved.TryGetValue(name, out var w) ? w : WidenLiteralType(fieldType);

        return rec with
        {
            Fields = widenedFields.ToFrozenDictionary(),
            StringIndexType = rec.StringIndexType != null ? WidenLiteralType(rec.StringIndexType) : null,
            NumberIndexType = rec.NumberIndexType != null ? WidenLiteralType(rec.NumberIndexType) : null,
            SymbolIndexType = rec.SymbolIndexType != null ? WidenLiteralType(rec.SymbolIndexType) : null,
            SymbolFields = rec.SymbolFields?.ToFrozenDictionary(p => p.Key, p => WidenLiteralType(p.Value)),
        };
    }

    /// <summary>
    /// Widens fresh members of a const-bound array literal without recursively widening types
    /// contributed by non-fresh expressions. For example, <c>const xs = [...commands, make()]</c>
    /// must keep <c>Command</c>'s literal discriminants, while <c>const xs = [{ n: 1 }]</c> still
    /// widens the fresh object's <c>n</c> member to <c>number</c>.
    /// </summary>
    private TypeInfo WidenConstArrayLiteralElements(Expr.ArrayLiteral array, TypeInfo.Array inferred)
    {
        List<TypeInfo> elementTypes = [];
        foreach (Expr element in array.Elements)
        {
            if (element is Expr.Spread spread)
            {
                TypeInfo sourceType = CheckExpr(spread.Expression);
                Expr source = UnwrapTransparentForWidening(spread.Expression);
                TypeInfo widenedSource = source is Expr.ArrayLiteral
                    ? WidenFreshLiteralsForConst(source, sourceType, topLevel: false)
                    : sourceType;

                if (widenedSource is TypeInfo.Tuple tuple)
                {
                    elementTypes.AddRange(tuple.ElementTypes);
                    if (tuple.RestElementType is not null)
                        elementTypes.Add(tuple.RestElementType);
                }
                else if (TryGetSpreadElementType(widenedSource, out TypeInfo spreadElementType))
                {
                    elementTypes.Add(spreadElementType);
                }
                else
                {
                    // CheckArray already validated this spread. Preserve its inferred element
                    // type if a later specialized iterable view is unavailable here.
                    return inferred;
                }
                continue;
            }

            TypeInfo elementType = CheckExpr(element);
            elementTypes.Add(WidenFreshLiteralsForConst(element, elementType, topLevel: false));
        }

        if (elementTypes.Count == 0) return inferred;

        TypeInfo commonType = elementTypes[0];
        for (int i = 1; i < elementTypes.Count; i++)
        {
            TypeInfo next = elementTypes[i];
            if (IsCompatible(commonType, next))
                continue;
            if (IsCompatible(next, commonType))
            {
                commonType = next;
                continue;
            }
            commonType = CreateUnion(commonType, next);
        }

        return new TypeInfo.Array(commonType, inferred.IsReadonly);
    }

    /// <summary>
    /// Unwraps the widening-transparent wrappers (<c>satisfies</c> and parentheses) so widening sees
    /// the underlying literal/assertion shape.
    /// </summary>
    private static Expr UnwrapTransparentForWidening(Expr expr)
    {
        while (true)
        {
            if (expr is Expr.Satisfies sat) { expr = sat.Expression; continue; }
            if (expr is Expr.Grouping grp) { expr = grp.Expression; continue; }
            return expr;
        }
    }

    /// <summary>Enumerates the statically known field names a spread source contributes.</summary>
    private static IEnumerable<string> EnumerateRecordLikeFieldNames(TypeInfo sourceType) => sourceType switch
    {
        TypeInfo.Record rec => rec.Fields.Keys,
        TypeInfo.Interface iface => iface.GetAllMembers().Select(m => m.Key),
        _ => [],
    };

    /// <summary>Resolves the static field name of a <c>name: value</c> object-literal member key.</summary>
    private static bool TryGetStaticFieldNameForWidening(Expr.PropertyKey? key, out string name)
    {
        name = key switch
        {
            Expr.IdentifierKey ik => ik.Name.Lexeme,
            Expr.LiteralKey { Literal.Literal: string s } => s,
            _ => null!,
        };
        return name != null;
    }

    private TypeInfo CheckArray(Expr.ArrayLiteral array, TypeInfo? elementContext = null)
    {
        if (array.Elements.Count == 0) return new TypeInfo.Array(TypeInfo.Any.Shared); // Empty array is any[]? or generic?

        List<TypeInfo> elementTypes = [];
        foreach (var element in array.Elements)
        {
            TypeInfo elemType;
            if (element is Expr.Spread spread)
            {
                if (_jsxSpreadChildren.Contains(spread))
                {
                    // JSX spread children use array syntax only as an automatic-runtime
                    // lowering detail. Their source type need not be iterable.
                    elementTypes.Add(CheckExpr(spread.Expression));
                    continue;
                }
                // Spread element - get element type from any iterable type
                TypeInfo spreadType = CheckExpr(spread.Expression);
                if (spreadType is TypeInfo.Tuple tupType)
                {
                    // Spread tuple - add all its element types
                    elementTypes.AddRange(tupType.ElementTypes);
                    if (tupType.RestElementType != null)
                        elementTypes.Add(tupType.RestElementType);
                    continue; // Don't add elemType again since we added multiple
                }
                else if (TryGetSpreadElementType(spreadType, out var spreadElemType))
                {
                    elemType = spreadElemType;
                }
                else
                {
                    throw new TypeCheckException($" Spread expression must be an iterable type (array, iterator, set, map, string, or generator), got '{spreadType}'.", tsCode: "TS2488");
                }
            }
            else
            {
                elemType = CheckExprWithContext(element, elementContext);
            }
            elementTypes.Add(elemType);
        }

        // Empty tuple spreads contribute no elements, just like an empty literal.
        if (elementTypes.Count == 0) return new TypeInfo.Array(TypeInfo.Any.Shared);

        // Find common type or create union
        TypeInfo commonType = elementTypes[0];
        bool allCompatible = true;
        for (int i = 1; i < elementTypes.Count; i++)
        {
            if (IsCompatible(commonType, elementTypes[i])) continue;
            if (IsCompatible(elementTypes[i], commonType))
            {
                commonType = elementTypes[i];
            }
            else
            {
                allCompatible = false;
                break;
            }
        }

        if (!allCompatible)
        {
            // Create union of all unique element types
            var uniqueTypes = elementTypes.Distinct(TypeInfoEqualityComparer.Instance).ToList();
            commonType = uniqueTypes.Count == 1 ? uniqueTypes[0] : new TypeInfo.Union(uniqueTypes);
        }

        return new TypeInfo.Array(commonType);
    }

    private TypeInfo CheckSpread(Expr.Spread spread)
    {
        // Spread just passes through to the underlying expression type
        // The actual spread logic is handled by the caller (array literal, call, etc.)
        return CheckExpr(spread.Expression);
    }

    private void CheckArrayLiteralAgainstTuple(Expr.ArrayLiteral arrayLit, TypeInfo.Tuple tupleType, string varName)
    {
        int elemCount = arrayLit.Elements.Count;
        int requiredCount = tupleType.RequiredCount;

        // Check minimum element count
        if (elemCount < requiredCount)
        {
            throw new TypeCheckException($" Tuple requires at least {requiredCount} elements, but got {elemCount} for variable '{varName}'.", tsCode: "TS2741");
        }

        // Check maximum element count (only for fixed tuples without spread or rest)
        if (tupleType.RestElementType == null && !tupleType.HasSpread && elemCount > tupleType.Elements.Count)
        {
            throw new TypeCheckException($" Tuple expects at most {tupleType.Elements.Count} elements, but got {elemCount} for variable '{varName}'.", tsCode: "TS2322");
        }

        // Use variadic tuple logic if the tuple has a spread element
        if (tupleType.HasSpread)
        {
            CheckArrayLiteralAgainstVariadicTuple(arrayLit, tupleType, varName);
        }
        else
        {
            CheckArrayLiteralAgainstFixedTuple(arrayLit, tupleType, varName);
        }
    }

    /// <summary>
    /// Checks an array literal against a fixed (non-variadic) tuple type.
    /// </summary>
    private void CheckArrayLiteralAgainstFixedTuple(Expr.ArrayLiteral arrayLit, TypeInfo.Tuple tupleType, string varName)
    {
        int elemCount = arrayLit.Elements.Count;

        // Check each element type
        for (int i = 0; i < elemCount; i++)
        {
            var element = arrayLit.Elements[i];
            TypeInfo expectedType;

            if (i < tupleType.ElementTypes.Count)
            {
                expectedType = tupleType.ElementTypes[i];
            }
            else if (tupleType.RestElementType != null)
            {
                expectedType = tupleType.RestElementType;
            }
            else
            {
                throw new TypeCheckException($" Tuple index {i} is out of bounds for variable '{varName}'.", tsCode: "TS2493");
            }

            // Recursively apply contextual typing for nested array literals with tuple types
            if (expectedType is TypeInfo.Tuple nestedTuple && element is Expr.ArrayLiteral nestedArrayLit)
            {
                CheckArrayLiteralAgainstTuple(nestedArrayLit, nestedTuple, $"{varName}[{i}]");
            }
            else
            {
                TypeInfo elemType = CheckExprWithContext(element, expectedType);
                if (!IsCompatible(expectedType, elemType))
                {
                    throw new TypeCheckException($" Element at index {i} has type '{elemType}' but expected '{expectedType}' for variable '{varName}'.", tsCode: "TS2322");
                }
            }
        }
    }

    /// <summary>
    /// Checks an array literal against a variadic tuple type with positional spread matching.
    /// Handles patterns like [E, ...T] or [...T, E] or [A, ...T, B].
    /// </summary>
    private void CheckArrayLiteralAgainstVariadicTuple(Expr.ArrayLiteral arrayLit, TypeInfo.Tuple tupleType, string varName)
    {
        // Find the spread position
        int spreadIdx = tupleType.Elements.FindIndex(e => e.Kind == TupleElementKind.Spread);
        if (spreadIdx < 0)
        {
            // No spread found - shouldn't happen since HasSpread was true, but fallback to fixed tuple logic
            CheckArrayLiteralAgainstFixedTuple(arrayLit, tupleType, varName);
            return;
        }

        var spreadElem = tupleType.Elements[spreadIdx];
        int leadingCount = spreadIdx;
        int trailingCount = tupleType.Elements.Count - spreadIdx - 1;
        int spreadCount = arrayLit.Elements.Count - leadingCount - trailingCount;

        if (spreadCount < 0)
        {
            throw new TypeCheckException($" Not enough elements for variadic tuple: expected at least {leadingCount + trailingCount} elements, got {arrayLit.Elements.Count} for variable '{varName}'.", tsCode: "TS2741");
        }

        // Check leading elements (before spread)
        for (int i = 0; i < leadingCount; i++)
        {
            var element = arrayLit.Elements[i];
            var expectedType = tupleType.Elements[i].Type;

            if (expectedType is TypeInfo.Tuple nestedTuple && element is Expr.ArrayLiteral nestedArrayLit)
            {
                CheckArrayLiteralAgainstTuple(nestedArrayLit, nestedTuple, $"{varName}[{i}]");
            }
            else
            {
                TypeInfo elemType = CheckExpr(element);
                if (!IsCompatible(expectedType, elemType))
                {
                    throw new TypeCheckException($" Element at index {i} has type '{elemType}' but expected '{expectedType}' for variable '{varName}'.", tsCode: "TS2322");
                }
            }
        }

        // Check spread elements (middle)
        // Get the inner type of the spread element (if it's an array, use element type; otherwise use the type directly)
        TypeInfo spreadInnerType = spreadElem.Type is TypeInfo.Array arr ? arr.ElementType : spreadElem.Type;
        for (int i = 0; i < spreadCount; i++)
        {
            int arrIdx = leadingCount + i;
            var element = arrayLit.Elements[arrIdx];

            if (spreadInnerType is TypeInfo.Tuple nestedTuple && element is Expr.ArrayLiteral nestedArrayLit)
            {
                CheckArrayLiteralAgainstTuple(nestedArrayLit, nestedTuple, $"{varName}[{arrIdx}]");
            }
            else
            {
                TypeInfo elemType = CheckExpr(element);
                if (!IsCompatible(spreadInnerType, elemType))
                {
                    throw new TypeCheckException($" Element at index {arrIdx} has type '{elemType}' but expected '{spreadInnerType}' for variable '{varName}'.", tsCode: "TS2322");
                }
            }
        }

        // Check trailing elements (after spread)
        for (int i = 0; i < trailingCount; i++)
        {
            int arrIdx = arrayLit.Elements.Count - trailingCount + i;
            int tupleIdx = tupleType.Elements.Count - trailingCount + i;
            var element = arrayLit.Elements[arrIdx];
            var expectedType = tupleType.Elements[tupleIdx].Type;

            if (expectedType is TypeInfo.Tuple nestedTuple && element is Expr.ArrayLiteral nestedArrayLit)
            {
                CheckArrayLiteralAgainstTuple(nestedArrayLit, nestedTuple, $"{varName}[{arrIdx}]");
            }
            else
            {
                TypeInfo elemType = CheckExpr(element);
                if (!IsCompatible(expectedType, elemType))
                {
                    throw new TypeCheckException($" Element at index {arrIdx} has type '{elemType}' but expected '{expectedType}' for variable '{varName}'.", tsCode: "TS2322");
                }
            }
        }
    }

    private TypeInfo CheckArrowFunction(
        Expr.ArrowFunction arrow,
        TypeInfo? expectedType = null,
        string contextualReturnTsCode = "TS2322",
        bool useContextualReturnType = true)
    {
        bool signatureOnly = _immediateArrowArguments is { Capturing: true } arguments && arguments.DeferredArrows.Contains(arrow);
        using var argumentCache = new ImmediateArgumentCacheSuspension(this);
        using var deferredFlow = new DeferredValueFlowScope(this, _immediateClassCallables.ContainsKey(arrow));
        if (!EditorFacts.IsEnabled)
            return CheckArrowFunctionCore(arrow, expectedType, contextualReturnTsCode, useContextualReturnType, signatureOnly);
        BeginEditorExpression(arrow);
        try
        {
            TypeInfo result = CheckArrowFunctionCore(arrow, expectedType, contextualReturnTsCode, useContextualReturnType, signatureOnly);
            RecordEditorExpressionType(arrow, result);
            return result;
        }
        catch
        {
            FailEditorExpression(arrow);
            throw;
        }
    }

    private TypeInfo CheckArrowFunctionCore(
        Expr.ArrowFunction arrow,
        TypeInfo? expectedType,
        string contextualReturnTsCode,
        bool useContextualReturnType,
        bool signatureOnly = false)
    {
        // Extract expected function type for parameter inference
        TypeInfo.Function? expectedFuncType = GetContextualFunctionType(expectedType);

        // JSX-returning arrows are common render callbacks, and their unannotated parameters
        // are genuine implicit-any errors when no contextual function type is available. Keep
        // the broader conservative arrow policy, but cover this syntax-directed case exactly.
        if (_deferGenericJsxArrowImplicitAnyDepth == 0 &&
            expectedFuncType is null &&
            arrow.ExpressionBody is Expr.Call { JsxOrigin: not null })
        {
            ReportImplicitAnyParameters(arrow.Parameters, isAmbient: false);
        }

        // Set up generic type parameters (if any)
        TypeEnvironment typeParamEnv = _environment;
        List<TypeInfo.TypeParameter>? typeParams = null;

        if (arrow.TypeParams != null && arrow.TypeParams.Count > 0)
        {
            typeParamEnv = new TypeEnvironment(_environment);
            RegisterEditorScope(arrow, typeParamEnv, EditorScopeKind.Function, EditorSyntaxRole.Whole);
            using (new EnvironmentScope(this, typeParamEnv))
                typeParams = BuildGenericTypeParameters(
                    arrow.TypeParams,
                    typeParamEnv);
        }

        // Parse 'this' type, parameter types, and return type in the type-parameter scope
        TypeInfo? thisType;
        List<TypeInfo> paramTypes = [];
        int requiredParams = 0;
        bool seenDefault = false;
        TypeInfo returnType;
        bool hasRest = arrow.Parameters.Any(p => p.IsRest);
        List<string> paramNames = arrow.Parameters.Select(p => p.Name.Lexeme).ToList();
        TypeInfo funcType;
        TypeEnvironment? completedDefaultSelfEditorEnvironment = null;

        using (new EnvironmentScope(this, typeParamEnv))
        {
            // Parse explicit 'this' type if present (for object literal method shorthand)
            // Note: Arrow function expressions shouldn't have 'this' parameter in standard TypeScript,
            // but we support it for object literal method shorthand which is parsed as ArrowFunction.
            thisType = ResolveAnnotation(arrow.ThisType, arrow.ThisTypeNode, arrow, EditorAnnotationSlot.This);

            // For function expressions and object method shorthand (HasOwnThis=true), allow 'this' even without explicit type annotation
            // TypeScript infers 'this' as the containing object type - use _pendingObjectThisType if available
            if (arrow.HasOwnThis && thisType == null)
            {
                thisType = _pendingObjectThisType ?? TypeInfo.Any.Shared;
            }
            // Complete the callable signature before checking defaults, so the private
            // name of a function expression has its actual generic/parameter/return types.
            for (int i = 0; i < arrow.Parameters.Count; i++)
            {
                var param = arrow.Parameters[i];
                TypeInfo paramType;

                if (param.Type != null)
                {
                    // Explicit type annotation - use it
                    paramType = ResolveAnnotation(param.Type, param.TypeAnnotationNode, param)!;
                }
                else if (expectedFuncType != null && i < expectedFuncType.ParamTypes.Count)
                {
                    // Infer from expected type
                    paramType = expectedFuncType.ParamTypes[i];
                }
                else
                {
                    // No type annotation and no expected type - use Any
                    paramType = param.DefaultValue is Expr.Literal literal
                        ? WidenLiteralType(GetLiteralType(literal.Value)) : TypeInfo.Any.Shared;
                }
                paramTypes.Add(paramType);
                if (!param.IsRest && param.DefaultValue is null && !param.IsOptional)
                    requiredParams++;
            }

            if (arrow.ReturnType != null)
            {
                returnType = ResolveAnnotation(arrow.ReturnType, arrow.ReturnTypeNode, arrow, EditorAnnotationSlot.Return)!;
            }
            else if (expectedFuncType != null && useContextualReturnType)
            {
                returnType = expectedFuncType.ReturnType;
            }
            else
            {
                returnType = TypeInfo.Inferred.Shared;
            }

            funcType = (typeParams != null && typeParams.Count > 0)
                ? new TypeInfo.GenericFunction(typeParams, paramTypes, returnType, requiredParams, hasRest, thisType, paramNames)
                : new TypeInfo.Function(paramTypes, returnType, requiredParams, hasRest, thisType, paramNames);
            if (signatureOnly) return funcType;

            TypeEnvironment defaultParent = _environment;
            if (arrow.Name is { } privateName)
            {
                defaultParent = new TypeEnvironment(defaultParent);
                RegisterEditorScope(arrow, defaultParent, EditorScopeKind.ParameterList, EditorSyntaxRole.Whole);
                DeclareValue(defaultParent, privateName, funcType);
                defaultParent.MarkAsConst(privateName.Lexeme);
            }
            // Earlier parameters become visible progressively. A same-name parameter
            // masks the private name even before initialization, including pattern bindings.
            var paramScope = new TypeEnvironment(defaultParent);
            RegisterEditorParameterScope(arrow, paramScope);
            var defaultBindings = new ParameterDefaultBindings(this, arrow, arrow.Parameters, paramTypes, paramScope);
            var namedDefaults = arrow.Name is not null
                ? new NamedExpressionParameterDefaults(this, arrow, paramScope, paramTypes) : null;
            using var bindingScope = new ParameterBindingCheckScope(this, arrow, validate: true);

            for (int i = 0; i < arrow.Parameters.Count; i++)
            {
                var param = arrow.Parameters[i];
                TypeInfo paramType = paramTypes[i];

                // Rest parameters are not counted toward required params
                if (param.IsRest)
                {
                    DeclareValue(paramScope, param.Name, paramType);
                    bindingScope.Initialize(param, paramScope, paramType);
                    defaultBindings.Initialize(param, i);
                    namedDefaults?.Initialize(param, i);
                    continue;
                }

                if (param.DefaultValue != null)
                {
                    seenDefault = true;
                    TypeInfo defaultType;
                    using (new EnvironmentScope(this, paramScope))
                    {
                        TypeInfo? defaultContext = ParameterDefaultTupleContext(paramType);
                        defaultType = _immediateClassCallables.ContainsKey(arrow)
                            ? (defaultContext is null
                                ? CheckExpr(param.DefaultValue)
                                : CheckExprWithContext(param.DefaultValue, defaultContext))
                            : CheckDeferredClassDefault(param.DefaultValue, defaultContext);
                    }
                    namedDefaults?.Check(param.DefaultValue, i);
                    defaultBindings.Check(param.DefaultValue, i);
                    if (param.Type is null && (expectedFuncType is null || i >= expectedFuncType.ParamTypes.Count))
                    {
                        paramType = WidenClassFieldInitializerType(param.DefaultValue, defaultType);
                        paramTypes[i] = paramType;
                    }
                    if (!IsCompatible(paramType, defaultType))
                    {
                        throw new TypeCheckException($" Default value type '{defaultType}' is not assignable to parameter type '{paramType}'.",
                            line: TryGetExprLine(param.DefaultValue) ?? param.Name.Line, tsCode: "TS2322");
                    }
                }
                else if (param.IsOptional)
                {
                    seenDefault = true; // Optional parameters are like having a default
                }
                else
                {
                    if (seenDefault)
                    {
                        throw new TypeCheckException($" Required parameter cannot follow optional parameter.", tsCode: "TS1016");
                    }
                }

                DeclareValue(paramScope, param.Name, paramType);
                bindingScope.Initialize(param, paramScope, paramType);
                defaultBindings.Initialize(param, i);
                namedDefaults?.Initialize(param, i);
            }

            // A real same-name parameter owns this shared editor scope slot.
            if (ShouldCaptureEditorFacts && arrow.Name is { } defaultName &&
                ReferenceEquals(paramScope.GetValueBinding(defaultName.Lexeme), Bindings.GetSymbol(defaultName)))
                completedDefaultSelfEditorEnvironment = defaultParent;
        }

        _newTargetSourceTypes[arrow] = funcType;

        // Create new environment for function body
        TypeEnvironment arrowEnv = new(typeParamEnv);
        RegisterEditorScope(arrow, arrowEnv, EditorScopeKind.Function, EditorSyntaxRole.Whole);

        // For named function expressions, add the function name to the inner scope
        // This enables recursion: const f = function myFunc(n) { return myFunc(n-1); }
        // Note: Parameters can shadow the function name, so define name first
        if (arrow.Name != null)
        {
            DeclareValue(arrowEnv, arrow.Name, funcType);
            arrowEnv.MarkAsConst(arrow.Name.Lexeme);  // Function name is read-only in strict mode
        }

        // Define parameters (may shadow function name if same identifier). Body-scope binding widens
        // a bare `?`-optional parameter with `| undefined` (the caller may omit it) — see
        // WidenOptionalParamsForBody; paramTypes itself stays the declared type for the callable
        // signature (funcType above).
        var bodyParamTypes = WidenOptionalParamsForBody(paramTypes, arrow.Parameters);
        for (int i = 0; i < arrow.Parameters.Count; i++)
        {
            DeclareValue(
                arrowEnv,
                arrow.Parameters[i].Name,
                bodyParamTypes[i]);
        }
        RecordLoopImmediateParameters(arrow, arrowEnv, bodyParamTypes);

        // Save and set context - function bodies are isolated from outer loop/switch/label context
        TypeEnvironment previousEnv = _environment;
        TypeInfo? previousReturn = _currentFunctionReturnType;
        var previousInferredArrow = _inferredReturnTypes;
        TypeInfo? previousThisType = _currentFunctionThisType;
        bool previousArrowCapturesScriptGlobalThis = _currentArrowCapturesScriptGlobalThis;
        bool previousInAsync = _inAsyncFunction;
        bool previousInGenerator = _inGeneratorFunction;
        var previousInferredYieldTypes = _inferredYieldTypes;
        int previousLoopDepth = _loopDepth;
        int previousSwitchDepth = _switchDepth;
        var previousActiveLabels = new Dictionary<string, ActiveLabel>(_activeLabels);

        bool inferringArrowReturn = returnType is TypeInfo.Inferred ||
            arrow.ReturnType is null && !arrow.IsAsync && !arrow.IsGenerator &&
            expectedFuncType?.ReturnType is TypeInfo.Void;
        _environment = arrowEnv;
        MarkEditorBodyEntered(arrow);
        if (inferringArrowReturn)
        {
            _inferredReturnTypes = new List<TypeInfo>();
            _currentFunctionReturnType = TypeInfo.Inferred.Shared;
        }
        else
        {
            _currentFunctionReturnType = returnType;
        }
        // A top-level arrow in an external module captures the module's lexical `this`, which
        // is undefined. Use that only while checking the BODY; it is not an explicit `this`
        // parameter and must not leak into the arrow's public function type.
        bool capturesScriptGlobalThis = !arrow.HasOwnThis &&
            (previousArrowCapturesScriptGlobalThis ||
             previousThisType is null && previousReturn is null && _currentClass is null &&
             _currentModule?.IsScript == true);
        _currentArrowCapturesScriptGlobalThis = capturesScriptGlobalThis;
        _currentFunctionThisType = arrow.HasOwnThis
            ? thisType
            : previousThisType ??
              (previousReturn is null && _currentClass is null
                  ? _currentModule is { IsScript: false }
                          ? TypeInfo.Undefined.Shared
                          : capturesScriptGlobalThis
                              ? TypeInfo.Any.Shared
                              : null
                  : null);
        _inAsyncFunction = arrow.IsAsync;
        // A generator function EXPRESSION establishes its own generator context so `yield` is valid in
        // its body and its element type is inferred from the yields. Reached only for generator arrows
        // the GeneratorArrowLifter intentionally leaves in place — i.e. those closing over a block-scoped
        // binding (#678); all other generator expressions are lifted to declarations before type-check.
        _inGeneratorFunction = arrow.IsGenerator;
        // Collect yield operand types only while inferring a generator's type (mirrors the declaration
        // path, #548). Null otherwise so a nested explicitly-typed generator's yields cannot leak into an
        // enclosing inferred one.
        _inferredYieldTypes = inferringArrowReturn && arrow.IsGenerator ? new List<TypeInfo>() : null;
        _loopDepth = 0;
        _switchDepth = 0;
        _activeLabels.Clear();
        PushDeclaredVariableScope();
        for (int i = 0; i < arrow.Parameters.Count; i++)
            RecordDeclaredType(arrow.Parameters[i].Name.Lexeme, bodyParamTypes[i]);
        _definiteAssignmentStack.TryPeek(out var classBodyFlow);
        if (classBodyFlow is not null && _immediateClassCallables.TryGetValue(arrow, out var callerFlow))
            _immediateClassFlows[classBodyFlow] = callerFlow;

        _classFieldDeferredReadDepth++;
        var valueFlowReturns = BeginArrowValueFlow();
        try
        {
            if (arrow.ExpressionBody != null)
            {
                RecordStableCaptureParameters(arrow.Parameters, null, arrow.ExpressionBody);
                // Expression body - infer return type if not specified
                TypeInfo? expressionContext = arrow.ReturnType != null ? returnType :
                    useContextualReturnType ? expectedFuncType?.ReturnType : null;
                if (arrow.IsAsync && expressionContext is not null) expressionContext = ResolveAwaitedType(expressionContext);
                TypeInfo exprType = UnwrapTransparentForWidening(arrow.ExpressionBody) is Expr.ObjectLiteral
                    ? CheckExprWithContext(arrow.ExpressionBody, expressionContext) : CheckExpr(arrow.ExpressionBody);
                if (arrow.ReturnType == null && expectedFuncType is not null && useContextualReturnType)
                {
                    TypeInfo expectedRetType = expectedFuncType.ReturnType;
                    if (arrow.IsAsync && expectedRetType is TypeInfo.Promise expectedPromise)
                        expectedRetType = expectedPromise.ValueType;
                    // A value-returning synchronous callback is assignable to a void-returning
                    // contextual signature; callers intentionally discard its result. Generic
                    // inference can also leave a literal contextual result (`5`) where the
                    // callback expression naturally widens to its primitive (`number`).
                    bool discardsResult = !arrow.IsAsync && expectedFuncType.ReturnType is TypeInfo.Void;
                    var (expectedValueType, returnedValueType) =
                        arrow.IsAsync && expectedFuncType.ReturnType is TypeInfo.Promise
                            ? (ResolveAwaitedType(expectedRetType), ResolveAwaitedType(exprType))
                            : (expectedRetType, exprType);
                    if (!discardsResult && !IsCompatible(WidenLiteralType(expectedValueType), returnedValueType))
                    {
                        throw new TypeCheckException(
                            $"Arrow function expression evaluates to '{exprType}', but its contextual return type is '{expectedRetType}'.",
                            tsCode: contextualReturnTsCode);
                    }
                    // Context supplies parameter types and validates the result, but the arrow's
                    // own function type still reflects what its expression returns. Compiled code
                    // relies on that distinction for value-returning callbacks passed to APIs that
                    // contextually accept `void` (for example Array.forEach).
                    returnType = arrow.IsAsync && exprType is not TypeInfo.Promise
                        ? new TypeInfo.Promise(exprType)
                        : exprType;
                }
                else if (arrow.ReturnType == null)
                {
                    // For async arrow functions, wrap return type in Promise if not already
                    if (arrow.IsAsync && exprType is not TypeInfo.Promise)
                    {
                        returnType = new TypeInfo.Promise(exprType);
                    }
                    else
                    {
                        returnType = exprType;
                    }
                }
                else
                {
                    // For async arrow functions, the return type is Promise<T> but we can return T directly
                    TypeInfo expectedRetType = returnType;
                    if (arrow.IsAsync && returnType is TypeInfo.Promise promiseType)
                    {
                        expectedRetType = promiseType.ValueType;
                    }

                    var (expectedValueType, returnedValueType) =
                        arrow.IsAsync && returnType is TypeInfo.Promise
                            ? (ResolveAwaitedType(expectedRetType), ResolveAwaitedType(exprType))
                            : (expectedRetType, exprType);

                    if (!IsCompatible(expectedValueType, returnedValueType))
                    {
                        throw new TypeCheckException($" Arrow function declared to return '{returnType}' but expression evaluates to '{exprType}'.", tsCode: "TS2322");
                    }
                }

                // Expression-bodied arrows have no Stmt.Return. Inferred returns need the
                // same representation hint as annotated ones, including accessor reads (#2234).
                MarkIfUndefinedReachableTypedReturn(arrow.ExpressionBody, exprType, returnType);
            }
            else if (arrow.BlockBody != null)
            {
                // Hoist inner function declarations so forward references within
                // an arrow body (incl. IIFEs like `(function runInContext() {…})()`)
                // resolve. Matches the behavior in CheckFunctionDeclaration.
                HoistClassDeclarations(arrow.BlockBody);
                HoistFunctionDeclarations(arrow.BlockBody, hoistBodyVars: true);

                // Likewise hoist the body's own let/const (as `any`) so an inner function declared
                // before a later block-scoped binding in the same body can forward-reference it (#533).
                HoistLexicalDeclarations(arrow.BlockBody);
                RecordStableCaptureParameters(arrow.Parameters, arrow.BlockBody);

                // Block body - check statements
                CheckStmtList(arrow.BlockBody);

                // #367/#372: object-slot number/boolean-typed locals, parameters, and returns left
                // holding the undefined sentinel by an `any`/`undefined` assignment. Expression-bodied
                // arrows have no body statements that could reassign a slot, so only block bodies need this.
                MarkUndefinedReachableNumericSlots(arrow.BlockBody, arrow.Parameters);

                // Resolve inferred return type for block-body arrows
                if (inferringArrowReturn)
                {
                    var collected = _inferredReturnTypes!;
                    _inferredReturnTypes = null;

                    if (arrow.IsGenerator)
                    {
                        // A generator's element type is its YIELD type (#548), not the return-derived
                        // type; build Generator<Y> (or AsyncGenerator<Y> for an async generator).
                        returnType = BuildInferredGeneratorType(_inferredYieldTypes!, arrow.IsAsync);
                    }
                    else if (collected.Count == 0)
                    {
                        returnType = DoesBlockDefinitelyReturn(arrow.BlockBody)
                            ? TypeInfo.Never.Shared
                            : TypeInfo.Void.Shared;
                    }
                    else
                    {
                        var distinct = collected.Distinct(TypeInfoEqualityComparer.Instance).ToList();
                        returnType = CollapseOrCreateUnion(distinct);
                    }

                    if (arrow.IsAsync && !arrow.IsGenerator)
                        returnType = new TypeInfo.Promise(returnType);
                }
            }
        }
        finally
        {
            CompleteArrowValueFlow(arrow, valueFlowReturns);
            _classFieldDeferredReadDepth--;
            if (classBodyFlow is not null) _immediateClassFlows.Remove(classBodyFlow);
            PopDeclaredVariableScope();
            _environment = previousEnv;
            _currentFunctionReturnType = previousReturn;
            _inferredReturnTypes = previousInferredArrow;
            _currentFunctionThisType = previousThisType;
            _currentArrowCapturesScriptGlobalThis = previousArrowCapturesScriptGlobalThis;
            _inAsyncFunction = previousInAsync;
            _inGeneratorFunction = previousInGenerator;
            _inferredYieldTypes = previousInferredYieldTypes;
            _loopDepth = previousLoopDepth;
            _switchDepth = previousSwitchDepth;
            _activeLabels.Clear();
            foreach (var kvp in previousActiveLabels)
                _activeLabels[kvp.Key] = kvp.Value;
        }

        TypeInfo completedType = typeParams != null && typeParams.Count > 0
            ? new TypeInfo.GenericFunction(typeParams, paramTypes, returnType, requiredParams, hasRest, thisType, paramNames)
            : new TypeInfo.Function(paramTypes, returnType, requiredParams, hasRest, thisType, paramNames);
        if (arrow.ReturnType == null && !arrow.IsGenerator)
            completedType = WidenFreshArrowReturn(arrow, completedType, useContextualReturnType ? expectedFuncType?.ReturnType : null);
        RecordEditorExpressionType(arrow, completedType);
        if (arrow.Name is { } sourceName)
        {
            RegisterEditorSignature(completedType, arrow, sourceName);
            if (completedDefaultSelfEditorEnvironment is { } defaultSelfEditorEnvironment &&
                Bindings.GetSymbol(sourceName) is { } self)
                RecordEditorBinding(defaultSelfEditorEnvironment, sourceName, self,
                    BindingNamespace.Value, completedType, EditorFactAvailability.Available);
        }
        else RegisterEditorAnonymousSignature(completedType, arrow);
        return completedType;
    }

    private TypeInfo.Function? GetContextualFunctionType(TypeInfo? type)
    {
        switch (type)
        {
            case TypeInfo.Function function:
                return function;
            case TypeInfo.GenericFunction generic:
                return new TypeInfo.Function(
                    generic.ParamTypes, generic.ReturnType, generic.RequiredParams,
                    generic.HasRestParam, generic.ThisType, generic.ParamNames);
            case TypeInfo.Interface { CallSignatures: { Count: > 0 } signatures }:
            {
                TypeInfo.CallSignature signature = signatures[0];
                return new TypeInfo.Function(
                    signature.ParamTypes, signature.ReturnType, signature.RequiredParams,
                    signature.HasRestParam, ParamNames: signature.ParamNames);
            }
            case TypeInfo.Record { CallSignatures: { Count: > 0 } signatures }:
            {
                TypeInfo.CallSignature signature = signatures[0];
                return new TypeInfo.Function(
                    signature.ParamTypes, signature.ReturnType, signature.RequiredParams,
                    signature.HasRestParam, ParamNames: signature.ParamNames);
            }
            case TypeInfo.InstantiatedGeneric
                 {
                     GenericDefinition: TypeInfo.GenericInterface genericInterface
                 } instantiated when genericInterface.CallSignatures is { Count: > 0 } signatures:
            {
                TypeInfo.CallSignature signature = signatures[0];
                Dictionary<string, TypeInfo> substitutions =
                    GenericInterfaceSubs(genericInterface, instantiated.TypeArguments);
                return new TypeInfo.Function(
                    signature.ParamTypes.Select(parameter => Substitute(parameter, substitutions)).ToList(),
                    Substitute(signature.ReturnType, substitutions),
                    signature.RequiredParams,
                    signature.HasRestParam,
                    ParamNames: signature.ParamNames);
            }
            case TypeInfo.Union union:
                return union.FlattenedTypes
                    .Select(GetContextualFunctionType)
                    .FirstOrDefault(function => function is not null);
            case TypeInfo.Intersection intersection:
                return intersection.FlattenedTypes
                    .Select(GetContextualFunctionType)
                    .FirstOrDefault(function => function is not null);
            default:
                return null;
        }
    }

    private TypeInfo CheckAssign(Expr.Assign assign)
    {
        ValidateImportValueUse(assign.Name);
        BindValueUse(assign.Name);
        if (IsSourceImportBinding(assign.Name.Lexeme))
            throw new TypeCheckException($"Cannot assign to '{assign.Name.Lexeme}' because it is an import.",
                assign.Name.Line, tsCode: "TS2632");

        // For assignment, check against the DECLARED type, not the narrowed type
        // This allows reassigning within narrowed scopes (e.g., x = "found" when x was narrowed to null)
        // Use GetDeclaredType to get the original declared type, not the potentially narrowed type
        // The unshadowed global undefined is immutable; a local with that name
        // retains ordinary assignment and declared-type checks.
        if (assign.Name.Lexeme == "undefined" && GetDeclaredType(assign.Name.Lexeme) is null)
        {
            throw new TypeCheckException($" Cannot assign to 'undefined' because it is not a variable.", line: assign.Name.Line, tsCode: "TS2539");
        }
        if (assign.Name.Lexeme == "import.meta")
        {
            throw new TypeCheckException(
                "The left-hand side of an assignment expression must be a variable or a property access.",
                line: assign.Name.Line,
                tsCode: "TS2364");
        }

        var declaredType = GetDeclaredType(assign.Name.Lexeme)
            ?? (assign.Name.Lexeme == BuiltInNames.Array ? LookupVariable(assign.Name) : null);
        if (declaredType == null)
        {
            throw new TypeCheckException($" Undefined variable '{assign.Name.Lexeme}'.", line: assign.Name.Line, tsCode: "TS2304");
        }

        // VarHoister synthesizes a self-assignment (`z = z`) carrying an explicit annotation when a
        // later `var` re-declares an existing name with only a type annotation (no initializer).
        // tsc's TS2403 requires subsequent declarations to have the SAME type — structural identity,
        // not mere assignability — so compare the established declared type against the re-declared
        // annotation with TypeInfoEqualityComparer, mirroring CheckVarRedeclaration. The synthesized
        // value (`z`) is irrelevant to the check and is not type-checked.
        if (assign.RedeclarationTypeAnnotation is not null || assign.RedeclarationTypeAnnotationNode is not null)
        {
            // `Any` covers the var-hoisting placeholder and explicit any-typed vars — neither participates.
            if (declaredType is TypeInfo.Any)
            {
                if (assign.Value is not Expr.Variable { Name.Lexeme: var self } ||
                    self != assign.Name.Lexeme)
                {
                    CheckExpr(assign.Value);
                }
                return declaredType;
            }
            var redeclaredType = ResolveAnnotation(assign.RedeclarationTypeAnnotation, assign.RedeclarationTypeAnnotationNode) ?? TypeInfo.Any.Shared;
            if (!AreEquivalentVarDeclarationTypes(declaredType, redeclaredType))
            {
                throw new TypeCheckException(
                    $" Subsequent variable declarations must have the same type. Variable '{assign.Name.Lexeme}' must be of type '{declaredType}', but here has type '{redeclaredType}'.",
                    line: assign.Name.Line, tsCode: "TS2403");
            }
            if (assign.Value is not Expr.Variable { Name.Lexeme: var sameName } ||
                sameName != assign.Name.Lexeme)
            {
                CheckExprWithContext(assign.Value, redeclaredType);
            }
            return declaredType;
        }

        TypeInfo valueType;
        try
        {
            valueType = UnwrapTransparentForWidening(assign.Value) is Expr.ObjectLiteral or Expr.ArrayLiteral
                ? CheckExprWithContext(assign.Value, declaredType) : CheckExpr(assign.Value);
        }
        catch (TypeCheckException ex) when (ex.Diagnostic.TsCode == "TS2454")
        {
            // A simple unassigned RHS can produce both TS2454 on the read and an assignability
            // diagnostic on the write. Recover its declared type so both are retained.
            if (assign.Value is Expr.Variable rhs &&
                (GetDeclaredType(rhs.Name.Lexeme) ?? _environment.Get(rhs.Name.Lexeme)) is { } rhsType)
            {
                RecordTypeError(ex);
                valueType = rhsType;
            }
            else
            {
                MarkDefinitelyAssigned(assign.Name);
                throw;
            }
        }

        if (assign.IsVarRedeclaration && declaredType is TypeInfo.Any &&
            _environment.GetValueBinding(assign.Name.Lexeme) is { } redeclaredSymbol &&
            _explicitAnyVarSymbols.Contains(redeclaredSymbol) && valueType is not TypeInfo.Any)
        {
            throw new TypeCheckException(
                $" Subsequent variable declarations must have the same type. Variable '{assign.Name.Lexeme}' must be of type 'any', but here has type '{valueType}'.",
                line: assign.Name.Line,
                tsCode: "TS2403");
        }

        if (!IsCompatible(declaredType, valueType))
        {
            // The write occurs for control-flow purposes even when its value is ill-typed. Mark the
            // target assigned before reporting the mismatch so a later read does not gain a
            // cascading TS2454 that tsc does not emit.
            MarkDefinitelyAssigned(assign.Name);
            var failedAssignmentPath = new Narrowing.NarrowingPath.Variable(assign.Name.Lexeme);
            InvalidateNarrowingsFor(failedAssignmentPath);
            WidenEnclosingNarrowing(assign.Name.Lexeme, declaredType);
            _environment.Define(assign.Name.Lexeme, declaredType);
            // An assignment synthesized from a duplicate `var` declaration (VarHoister) that
            // fails against the established type is tsc's TS2403: subsequent variable
            // declarations must have the same type.
            if (assign.IsVarRedeclaration)
            {
                throw new TypeCheckException(
                    $" Subsequent variable declarations must have the same type. Variable '{assign.Name.Lexeme}' must be of type '{declaredType}', but here has type '{valueType}'.",
                    line: assign.Name.Line, tsCode: "TS2403");
            }
            string code = declaredType is TypeInfo.Intersection ||
                _environment.GetValueBinding(assign.Name.Lexeme) is { } targetSymbol &&
                _intersectionDeclaredVariables.Contains(targetSymbol)
                ? "TS2322"
                : AssignmentDiagnosticCode(declaredType, valueType);
            throw new TypeCheckException(DescribeMissingQualifiedMember(declaredType, valueType, code) ??
                $" Cannot assign type '{QualifiedInterfaceNames.Display(valueType)}' to variable '{assign.Name.Lexeme}' of type '{QualifiedInterfaceNames.Display(declaredType)}'.",
                line: assign.Name.Line, tsCode: code);
        }

        // A reassignment widens the variable's OWN narrowing only when the assigned value falls
        // OUTSIDE it: tsc keeps `x` narrowed after `x = stillNarrowValue` (a value the guard still
        // admits) but widens it after a value the guard excluded. The variable's PROPERTY narrowings,
        // however, describe the now-replaced value and are always stale, so they are dropped either
        // way. (#570 — and incidentally the loop over-invalidation where a reassign-to-narrow widened
        // a still-valid loop-condition narrowing.)
        var assignedPath = new Narrowing.NarrowingPath.Variable(assign.Name.Lexeme);
        var currentNarrowedType = GetNarrowing(assignedPath) ?? _environment.Get(assign.Name.Lexeme) ?? declaredType;
        if (IsCompatible(currentNarrowedType, valueType))
        {
            InvalidatePropertyNarrowingsFor(assignedPath);
        }
        else
        {
            // The value escapes the narrowing: drop the variable's own (context-stack) narrowing and
            // its descendants, AND widen any enclosing lexical narrowing the context stack can't reach.
            // `if`-guard variable narrowing lives in a child TypeEnvironment that a nested block's own
            // env shadows-then-discards, so without WidenEnclosingNarrowing a reassignment inside a
            // nested branch leaves the outer guard's narrowing in place for later statements (#570/#654).
            InvalidateNarrowingsFor(assignedPath);
            WidenEnclosingNarrowing(assign.Name.Lexeme, declaredType);
        }

        // Restore the environment binding, undoing any control-flow narrowing applied via
        // TypeEnvironment.Define(). For a tracked (function-local/parameter) variable, restore it to
        // the post-write flow-narrowed type (#653): subsequent reads see the declared type filtered to
        // the members the RHS can be, mirroring the property-write narrowing of #48 (`o.x = "s"`
        // narrows `o.x` to `string`). The narrowed binding lives in the current lexical scope and is
        // discarded at its block's join, so it does not leak a too-narrow type past a conditional.
        //
        // One guard keeps this sound and non-regressive: only TRACKED (function-local/parameter)
        // variables narrow. Module/top-level variables are not in the declared-type stack, so
        // GetDeclaredType falls back to the environment for them — narrowing the binding would then
        // corrupt the declared type a later assignment checks against.
        //
        // A purely-nullish narrowed slot (`null`/`undefined`) IS installed: `x = undefined` narrows
        // to `undefined` (parity with the property-write narrowing of #48). A later `x.length` is now
        // flagged directly on the bare nullish type (ResolveMemberType, #742), so narrowing no longer
        // risks dropping the "possibly null/undefined" diagnostic.
        var postAssignType = declaredType;
        if (IsDeclaredTypeTracked(assign.Name.Lexeme)
            && NarrowToDeclaredSlot(declaredType, valueType) is { } narrowedSlot)
        {
            postAssignType = narrowedSlot;
        }
        _environment.Define(assign.Name.Lexeme, postAssignType);

        // tsc narrows a reference whose declared type is a bare type parameter by assignment:
        // the constraint is the narrowing domain, so after `x = y` the reference reads as the
        // assigned value's base (apparent) type. This is what makes
        //   function f2<T extends string | undefined>(x: T, y: NonNullable<T>) {
        //       x = y; let s: string = x;  // ok — x reads as `string` here
        //   }
        // type-check, while leaving an *unconstrained* `T` (no derivable base type) at `T` so its
        // assignments still error. Only install when a concrete narrower type can be derived.
        if (declaredType is TypeInfo.TypeParameter &&
            AssignmentNarrowedBaseType(valueType) is { } narrowed &&
            narrowed is not (TypeInfo.Any or TypeInfo.Unknown) &&
            !TypeInfoEqualityComparer.Instance.Equals(narrowed, declaredType))
        {
            AddNarrowing(assignedPath, narrowed);
        }

        MarkDefinitelyAssigned(assign.Name);
        return valueType;
    }

    private void ReportImplicitAnyVariableCapture(Token use, BindingSymbol symbol)
    {
        if (!_implicitAnyVarSymbols.TryGetValue(symbol, out var declaration) ||
            _definiteAssignmentStack.Count <= declaration.FlowDepth)
        {
            return;
        }

        if (_reportedImplicitAnyVarDeclarations.Add(symbol))
        {
            RecordTypeError(new TypeCheckException(
                $"Variable '{symbol.Name}' implicitly has type 'any' in some locations where its type cannot be determined.",
                declaration.Declaration.Line,
                tsCode: "TS7034"));
        }
        RecordTypeError(new TypeCheckException(
            $"Variable '{symbol.Name}' implicitly has an 'any' type.",
            use.Line,
            tsCode: "TS7005"));
    }

    private TypeInfo LookupVariable(Token name)
    {
        ValidateImportValueUse(name);
        if (name.Lexeme == "globalThis" && _hasDefaultLibraries)
            return GetGlobalThisType();

        // Program declarations and local bindings take precedence over built-in
        // compatibility fallbacks. This both honors normal shadowing and lets
        // loaded lib.*.d.ts constructor/function declarations supply their
        // structural signatures.
        if (_environment.Get(name.Lexeme) is { } declared)
        {
            if (_currentModule is { } currentModule &&
                currentModule.Statements.OfType<Stmt.Export>().Any(export =>
                    export.NamespaceExportName?.Lexeme == name.Lexeme) &&
                currentModule.Statements.Select(statement => statement switch
                    {
                        Stmt.Var { IsVar: false } variable => variable.Name,
                        Stmt.Const constant => constant.Name,
                        _ => null,
                    })
                    .FirstOrDefault(declaration => declaration?.Lexeme == name.Lexeme)
                    is { } lexicalDeclaration &&
                name.Line < lexicalDeclaration.Line)
            {
                RecordTypeError(new TypeCheckException(
                    $"Block-scoped variable '{name.Lexeme}' used before its declaration.",
                    name.Line,
                    tsCode: "TS2448"));
                RecordTypeError(new TypeCheckException(
                    $"Variable '{name.Lexeme}' is used before being assigned.",
                    name.Line,
                    tsCode: "TS2454"));
            }
            BindValueUse(name);
            if (_environment.GetValueBinding(name.Lexeme) is { } symbol)
            {
                CheckClassValueDeclarationOrder(name, symbol);
                ReportImplicitAnyVariableCapture(name, symbol);
                ThrowIfUsedBeforeAssigned(name, symbol);
            }
            // Values may retain an interface from before later declarations merged.
            // Follow that exact interface's completion, never a same-named type in
            // the use site's scope (which may shadow the original declaration).
            declared = ResolveForwardClassConstructor(name, declared);
            declared = RefreshCompletedInterfaceBinding(declared);
            declared = GetClassFieldOuterBindingType(name, declared);
            var declaredPath = new Narrowing.NarrowingPath.Variable(name.Lexeme);
            return GetNarrowing(declaredPath) ?? declared;
        }

        // A later declaration in a merged namespace can reference values exported by an
        // earlier declaration with an unqualified name. They are not re-hoisted into the
        // later declaration's lexical scope, so consult the merged namespace symbol here.
        if (_currentMergedNamespace?.Values.GetValueOrDefault(name.Lexeme) is { } mergedMember)
        {
            if (_currentMergedNamespace.GetValueBinding(name.Lexeme) is { } binding)
                Bindings.Bind(name, CurrentSourceDocument, binding);
            return mergedMember;
        }

        if (name.Lexeme == "console") return TypeInfo.Any.Shared;
        if (name.Lexeme == "Math") return TypeInfo.Any.Shared; // Math is a special global object
        if (name.Lexeme == "Object")
        {
            if (_environment.GetTypeBinding("ObjectConstructor") is { } objectConstructor)
                return objectConstructor;
            return TypeInfo.Any.Shared; // Object is a special global object
        }
        if (name.Lexeme == "Array") return TypeInfo.Any.Shared; // Array is a special global object
        if (name.Lexeme == "JSON") return TypeInfo.Any.Shared; // JSON is a special global object
        if (name.Lexeme == "Promise") return TypeInfo.Any.Shared; // Promise is a special global object
        if (name.Lexeme == "Number") return TypeInfo.Any.Shared; // Number is a special global object
        if (name.Lexeme == "String") return TypeInfo.Any.Shared; // String is a special global object
        if (name.Lexeme == "Boolean") return TypeInfo.Any.Shared; // Boolean is a special global object
        if (name.Lexeme == "BigInt") return TypeInfo.Any.Shared; // BigInt is a special global function object
        if (name.Lexeme == "Symbol")
        {
            // tsc lets user code augment the global `SymbolConstructor` interface via declaration
            // merging (`interface SymbolConstructor { foo: string }` adds a real `Symbol.foo`).
            // Prefer a user-declared SymbolConstructor when present so those members resolve;
            // otherwise fall back to the built-in shape. Not a full merge (a file combining both a
            // custom member AND a built-in one like Symbol.for would only see the custom interface),
            // but covers the real declaration-merging tests, which never mix the two.
            if (_environment.GetTypeBinding("SymbolConstructor") is TypeInfo.Interface userSymbolCtor)
                return userSymbolCtor;
            return WellKnownSymbolTypes.SymbolConstructor; // tsc's SymbolConstructor shape
        }
        if (name.Lexeme == "Function") return TypeInfo.Any.Shared; // Function is the Function constructor
        if (name.Lexeme == "Proxy") return TypeInfo.Any.Shared; // Proxy is a special global object
        if (name.Lexeme == "Buffer") return TypeInfo.Any.Shared; // Buffer is a global constructor for binary data
        if (name.Lexeme == "parseInt") return TypeInfo.Any.Shared; // Global parseInt function
        if (name.Lexeme == "parseFloat") return TypeInfo.Any.Shared; // Global parseFloat function
        if (name.Lexeme == "isNaN") return TypeInfo.Any.Shared; // Global isNaN function
        if (name.Lexeme == "isFinite") return TypeInfo.Any.Shared; // Global isFinite function
        if (name.Lexeme == "eval") return TypeInfo.Any.Shared; // Global eval(): (s: string) => any
        if (name.Lexeme == "globalThis") return TypeInfo.Any.Shared; // standalone globalThis
        if (name.Lexeme == "fetch") return TypeInfo.Any.Shared; // fetch() global function
        if (name.Lexeme == "setTimeout") return TypeInfo.Any.Shared; // setTimeout() global function
        if (name.Lexeme == "setInterval") return TypeInfo.Any.Shared; // setInterval() global function
        if (name.Lexeme == "clearTimeout") return TypeInfo.Any.Shared; // clearTimeout() global function
        if (name.Lexeme == "clearInterval") return TypeInfo.Any.Shared; // clearInterval() global function
        if (name.Lexeme is "setImmediate" or "clearImmediate") return TypeInfo.Any.Shared;
        if (name.Lexeme == "queueMicrotask") return TypeInfo.Any.Shared; // queueMicrotask() global function
        if (name.Lexeme == "encodeURIComponent") return TypeInfo.Any.Shared; // URI encoding global
        if (name.Lexeme == "decodeURIComponent") return TypeInfo.Any.Shared; // URI decoding global
        // Base64 globals (also exported by the 'buffer' module): (data: string) => string
        if (name.Lexeme == "atob" || name.Lexeme == "btoa")
            return new TypeInfo.Function([TypeInfo.String.Shared], TypeInfo.String.Shared);
        if (name.Lexeme == "undefined") return TypeInfo.Undefined.Shared; // Global undefined
        if (name.Lexeme == "NaN") return TypeInfo.Primitive.Number; // Global NaN
        if (name.Lexeme == "Infinity") return TypeInfo.Primitive.Number; // Global Infinity
        if (name.Lexeme == "__dirname") return TypeInfo.String.Shared; // Node.js __dirname
        if (name.Lexeme == "__filename") return TypeInfo.String.Shared; // Node.js __filename
        // CommonJS globals — bound by the CJS module wrapper at runtime. Treated as `any` because
        // CJS modules don't carry static type info for module.exports.
        if (name.Lexeme == "require") return TypeInfo.Any.Shared;
        if (_currentModule?.IsCommonJs == true)
        {
            if (name.Lexeme == "module" || name.Lexeme == "exports" || name.Lexeme == "global")
                return TypeInfo.Any.Shared;
        }
        // Worker-scoped globals — only valid inside a worker_threads worker script,
        // where SharpTSWorker.SetupWorkerGlobals binds them at runtime. Gated on
        // worker context so they stay undefined (TS2304) on the main thread, matching
        // Node (these are not main-thread globals).
        if (_isWorkerContext && name.Lexeme is "parentPort" or "postMessage"
            or "workerData" or "threadId" or "isMainThread")
            return TypeInfo.Any.Shared;
        // Worker Threads globals
        if (name.Lexeme == "structuredClone") return TypeInfo.Any.Shared; // structuredClone() global function
        if (name.Lexeme == "SharedArrayBuffer" &&
            (!_hasDefaultLibraries || !Options.RespectLoadedLibraries))
            return TypeInfo.Any.Shared; // standalone execution compatibility fallback
        if (name.Lexeme == "ArrayBuffer") return TypeInfo.Any.Shared; // ArrayBuffer constructor
        if (name.Lexeme == "Atomics") return TypeInfo.Any.Shared; // Atomics static object
        if (name.Lexeme == "MessageChannel") return TypeInfo.Any.Shared; // MessageChannel constructor
        if (name.Lexeme == "DataView") return TypeInfo.Any.Shared; // DataView constructor
        if (name.Lexeme == "AbortController") return TypeInfo.Any.Shared; // AbortController constructor
        if (name.Lexeme == "AbortSignal") return TypeInfo.Any.Shared; // AbortSignal static namespace
        if (name.Lexeme == "Headers") return TypeInfo.Any.Shared; // Headers constructor
        if (name.Lexeme == "Request") return TypeInfo.Any.Shared; // Request constructor
        if (name.Lexeme == "Response") return TypeInfo.Any.Shared; // Response constructor/namespace
        if (name.Lexeme == "Iterator" && AllowEs2026Fallbacks)
            return BuiltInTypes.IteratorConstructor;
        if (name.Lexeme == "Intl") return TypeInfo.Any.Shared; // Intl namespace
        // URL / URLSearchParams — migrated to stdlib/node/url.ts; no longer
        // implicit globals. Resolved through normal import lookup.
        if (name.Lexeme is "ReadableStream" or "WritableStream" or "TransformStream"
            or "ByteLengthQueuingStrategy" or "CountQueuingStrategy")
            return TypeInfo.Any.Shared; // Web Streams constructors
        if (name.Lexeme is "Blob" or "File") return TypeInfo.Any.Shared; // Blob/File constructors
        // TypedArray constructors
        if (name.Lexeme is "Int8Array" or "Uint8Array" or "Uint8ClampedArray"
            or "Int16Array" or "Uint16Array" or "Int32Array" or "Uint32Array"
            or "Float32Array" or "Float64Array" or "BigInt64Array" or "BigUint64Array")
            return TypeInfo.Any.Shared; // TypedArray constructor
        // Error constructors (Error, TypeError, RangeError, etc.)
        if (BuiltInNames.IsErrorTypeName(name.Lexeme))
            return TypeInfo.Any.Shared;
        // Built-in constructors that can be referenced as variables.
        // Exposing these as Any lets code like `value instanceof Promise`,
        // `new TextEncoder()`, and `typeof Buffer === 'function'` type-check
        // without a dedicated declaration, mirroring the compile-mode handling
        // in ILEmitter.TryEmitBuiltInClassType.
        if (name.Lexeme is "Map" or "Set" or "WeakMap" or "WeakSet" or "WeakRef"
            or "Date" or "RegExp" or "Promise" or "Buffer"
            or "TextEncoder" or "TextDecoder"
            or "FinalizationRegistry" or "Proxy" or "BroadcastChannel")
            return TypeInfo.Any.Shared;
        // `arguments` is a JS function-scoped array-like, bound at call time by
        // the runtime (SharpTSFunction / ILEmitter's function prologue). The
        // type checker doesn't track function-vs-module context, so we accept
        // it as Any everywhere; runtime throws a ReferenceError if referenced
        // outside a non-arrow function, matching JS semantics.
        if (name.Lexeme == "arguments")
            return TypeInfo.Any.Shared;

        var type = _environment.Get(name.Lexeme);
        if (type == null)
        {
            string tsCode = name.Lexeme == "test" ? "TS2593" : "TS2304";
            throw new TypeCheckException(
                $" Undefined variable '{name.Lexeme}'.",
                line: name.Line,
                tsCode: tsCode);
        }

        // Check for variable narrowing in the narrowing context
        var path = new Narrowing.NarrowingPath.Variable(name.Lexeme);
        var narrowedType = GetNarrowing(path);
        if (narrowedType != null)
        {
            return narrowedType;
        }

        return type;
    }

    private void ValidateImportValueUse(Token name)
    {
        if (_environment.IsTypeOnlyImport(name.Lexeme))
            throw new TypeCheckException(
                $"'{name.Lexeme}' cannot be used as a value because it was imported using 'import type'.",
                line: name.Line, tsCode: "TS1361");
    }

    private TypeInfo GetLiteralType(object? value)
    {
        if (value is null) return TypeInfo.Null.Shared;
        if (value is Runtime.Types.SharpTSUndefined) return TypeInfo.Undefined.Shared;
        if (value is int i) return new TypeInfo.NumberLiteral((double)i);
        if (value is double d) return new TypeInfo.NumberLiteral(d);
        if (value is string s) return new TypeInfo.StringLiteral(s);
        if (value is bool b) return new TypeInfo.BooleanLiteral(b);
        if (value is System.Numerics.BigInteger bi) return new TypeInfo.BigIntLiteral(bi);
        return TypeInfo.Void.Shared;
    }

    // Counter for generating unique anonymous class expression names
    private int _classExprCounter = 0;

    /// <summary>
    /// Type checks a class expression and returns the class type.
    /// Unlike class declarations, the class is not added to the outer environment.
    /// </summary>
    private TypeInfo CheckClassExpression(Expr.ClassExpr classExpr)
    {
        // Hoisting can check this AST before the body pass. Reuse only its identity;
        // signatures and bodies must still be checked in the current environment.
        TypeInfo.Class? previousClass = _typeMap.GetClassExprType(classExpr);
        string className = previousClass?.Name ?? classExpr.Name?.Lexeme ?? $"$ClassExpr_{++_classExprCounter}";

        // Make the expression's own type parameters available to heritage
        // arguments, while resolving the superclass value in its enclosing scope.
        List<TypeInfo.TypeParameter>? classTypeParams = null;
        TypeEnvironment classTypeEnv = new(_environment);
        MarkEditorBodyEntered(classExpr);
        RegisterEditorScope(classExpr, classTypeEnv, EditorScopeKind.Class, EditorSyntaxRole.Whole);
        if (classExpr.TypeParams != null && classExpr.TypeParams.Count > 0)
        {
            using (new EnvironmentScope(this, classTypeEnv))
                classTypeParams = BuildGenericTypeParameters(classExpr.TypeParams, classTypeEnv);
        }

        // Resolve superclass if present. Stored as TypeInfo so a MutableClass
        // placeholder (for `any`-typed supers like CJS-imported classes) can
        // also sit in this slot — CheckSuper special-cases MutableClass.
        TypeInfo? superclass = null;
        if (classExpr.SuperclassExpr != null)
        {
            TypeInfo superType = CheckExpr(classExpr.SuperclassExpr);
            superType = ProjectDefaultLibraryErrorHeritage(classExpr.SuperclassExpr, superType);
            bool defaultLibraryArray = IsDefaultLibraryArrayHeritage(classExpr.SuperclassExpr, superType);
            TypeInfo.Class? promiseBase;
            using (new EnvironmentScope(this, classTypeEnv))
                promiseBase = ProjectDefaultLibraryPromiseHeritage(classExpr.SuperclassExpr, superType,
                    classExpr.SuperclassTypeArgs, classExpr.SuperclassTypeArgNodes);
            if (promiseBase is not null)
                superType = promiseBase;
            else if (defaultLibraryArray)
                ValidateArrayHeritageTypeArgumentCount(classExpr.SuperclassTypeArgs);
            else if (classExpr.SuperclassTypeArgs is { Count: > 0 })
            {
                if (superType is TypeInfo.GenericClass genericSuperclass)
                {
                    using (new EnvironmentScope(this, classTypeEnv))
                    {
                        List<TypeInfo> arguments = classExpr.SuperclassTypeArgs
                            .Select((_, index) => ResolveTypeArg(
                                classExpr.SuperclassTypeArgs, classExpr.SuperclassTypeArgNodes, index))
                            .ToList();
                        superType = InstantiateGenericClass(genericSuperclass, arguments);
                    }
                }
                else if (superType is not TypeInfo.Any)
                {
                    throw new TypeCheckException(
                        $"Cannot use type arguments with non-generic class '{Expr.GetSuperclassLeafName(classExpr.SuperclassExpr)}'",
                        tsCode: "TS2315");
                }
            }
            if (superType is TypeInfo.Instance si && si.ClassType is TypeInfo.Class sic)
                superclass = sic;
            else if (superType is TypeInfo.Class sc)
                superclass = sc;
            else if (superType is TypeInfo.InstantiatedGeneric
                     { GenericDefinition: TypeInfo.GenericClass })
                superclass = superType;
            else if (superType is TypeInfo.Any || defaultLibraryArray)
            {
                // Extending an `any`-typed expression (e.g. CJS-imported
                // class `orig.Minimatch`). Use a placeholder MutableClass as
                // the superclass so that `super(...)` calls inside this
                // class body type-check as `any` instead of erroring with
                // "does not have a superclass".
                bool useBuiltInPlaceholder = defaultLibraryArray || !_hasDefaultLibraries &&
                    classExpr.SuperclassExpr is Expr.Variable nativeBase &&
                    (nativeBase.Name.Lexeme is "Array" or "Promise" || BuiltInNames.IsErrorTypeName(nativeBase.Name.Lexeme)) &&
                    _environment.Get(nativeBase.Name.Lexeme) is null &&
                    _currentMergedNamespace?.Values.ContainsKey(nativeBase.Name.Lexeme) != true;
                string placeholderName = useBuiltInPlaceholder
                    ? ((Expr.Variable)classExpr.SuperclassExpr).Name.Lexeme
                    : "$AnySuperclass";
                var placeholder = new TypeInfo.MutableClass(placeholderName)
                {
                    IsDynamicSuperclass = true,
                    IsBuiltInArraySuperclass = placeholderName == BuiltInNames.Array
                };
                if (useBuiltInPlaceholder)
                {
                    // Match built-in declaration heritage without changing
                    // the constructor policy of other Any-typed expression bases.
                    using (new EnvironmentScope(this, classTypeEnv))
                    {
                        List<TypeInfo> arguments = classExpr.SuperclassTypeArgs is null ? []
                            : classExpr.SuperclassTypeArgs.Select((_, index) => ResolveTypeArg(
                                classExpr.SuperclassTypeArgs, classExpr.SuperclassTypeArgNodes, index)).ToList();
                        placeholder.Methods["constructor"] = new TypeInfo.Function(
                            [TypeInfo.Any.Shared], TypeInfo.Void.Shared, RequiredParams: 0, HasRestParam: true);
                        if (placeholder.Name == "Array")
                        {
                            TypeInfo element = arguments.Count > 0 ? arguments[0] : TypeInfo.Any.Shared;
                            placeholder.Methods["@@iterator"] = new TypeInfo.Function(
                                [], new TypeInfo.Iterator(element), RequiredParams: 0, HasRestParam: false);
                        }
                    }
                }
                superclass = placeholder;
            }
            else
                throw new TypeCheckException("Superclass must be a class", tsCode: "TS2507");
        }

        var declarationView = new Stmt.Class(
            classExpr.Name ?? new Token(TokenType.IDENTIFIER, className, null, TryGetExprLine(classExpr) ?? 0),
            classExpr.TypeParams, classExpr.SuperclassExpr, classExpr.SuperclassTypeArgs,
            classExpr.Methods, classExpr.Fields, classExpr.Accessors, classExpr.AutoAccessors,
            StaticInitializers: classExpr.StaticInitializers,
            IndexSignatures: classExpr.IndexSignatures);

        // Create mutable class early so self-references work
        var mutableClass = previousClass is null
            ? new TypeInfo.MutableClass(className)
            : new TypeInfo.MutableClass(className, previousClass.Core.DeclarationId);
        HashSet<string> pendingInstanceGetters = [];
        _newTargetSourceTypes[classExpr] = mutableClass;
        mutableClass.Superclass = superclass;
        mutableClass.IsAbstract = classExpr.IsAbstract;
        RegisterSourceClassMembers(classExpr, mutableClass);

        // If named, define the name in class body scope for self-reference
        if (classExpr.Name != null)
        {
            DeclareValue(classTypeEnv, classExpr.Name, mutableClass);
        }

        using (new EnvironmentScope(this, classTypeEnv))
        {
            CollectClassIndexSignatures(classExpr.IndexSignatures, mutableClass);
            TypeInfo BuildMethodFuncType(Stmt.Function method) => BuildClassMethodSignature(method, validateDefaults: false);

            CollectComputedClassMethodSignatures(classExpr.Methods.Where(method =>
                IsLiteralComputedClassMemberKey(method.ComputedKey)), mutableClass);

            // Computed symbol-keyed methods (`[Symbol.iterator]() {...}`) are modeled under their
            // canonical @@name (@@iterator, …) so structural iterability sees them (#592). They carry the
            // synthetic `<computed>` name, so they're pulled out of the name-keyed overload grouping.
            // An iterator factory's explicit return type is used as-is (not generator-wrapped), so the
            // structural probe reads the right element type.
            foreach (var method in classExpr.Methods.Where(m => m.ComputedKey != null && m.Body != null &&
                !IsLiteralComputedClassMemberKey(m.ComputedKey)))
            {
                if (TryGetComputedClassMemberName(method.ComputedKey) is not { } memberName)
                    continue;
                var computedFunc = BuildClassMethodSignature(method, wrapGeneratorReturn: false, validateDefaults: false);
                PublishComputedClassMethod(mutableClass, method, memberName, computedFunc);
            }

            // Collect method signatures (computed-key methods handled above)
            var methodGroups = classExpr.Methods.Where(m => m.ComputedKey == null).GroupBy(m => (m.IsStatic, Name: m.Name.Lexeme)).ToList();
            foreach (var group in methodGroups)
            {
                string methodName = group.Key.Name;
                var methods = group.ToList();

                var signatures = methods.Where(m => m.Body == null && !m.IsAbstract).ToList();
                var implementations = methods.Where(m => m.Body != null).ToList();

                if (signatures.Count > 0)
                {
                    if (implementations.Count == 0)
                        throw new TypeCheckException($" Overloaded method '{methodName}' has no implementation.", tsCode: "TS2391");
                    if (implementations.Count > 1)
                        throw new TypeCheckException($" Overloaded method '{methodName}' has multiple implementations.", tsCode: "TS2393");

                    var implementation = implementations[0];
                    var signatureTypes = signatures.Select(BuildMethodFuncType).ToList();
                    var implType = BuildMethodFuncType(implementation);

                    foreach (var sig in signatureTypes)
                    {
                        if (ClassMethodImplementation(implType).MinArity > ClassMethodImplementation(sig).MinArity)
                            throw new TypeCheckException($" Implementation of '{methodName}' requires {ClassMethodImplementation(implType).MinArity} arguments but overload signature requires only {ClassMethodImplementation(sig).MinArity}.", tsCode: "TS2394");
                    }

                    var overloadedFunc = BuildClassMethodOverload(signatureTypes, implType);
                    RegisterEditorPublicSignatures(overloadedFunc, signatureTypes);
                    if (implementation.IsStatic)
                        mutableClass.StaticMethods[methodName] = overloadedFunc;
                    else
                        mutableClass.Methods[methodName] = overloadedFunc;
                    (implementation.IsStatic ? mutableClass.StaticMethodAccess : mutableClass.MethodAccess)[methodName] = implementation.Access;
                }
                else if (implementations.Count == 1)
                {
                    var method = implementations[0];
                    var funcType = BuildMethodFuncType(method);
                    if (method.IsPrivate)
                    {
                        if (method.IsStatic) mutableClass.StaticPrivateMethods[methodName] = funcType;
                        else mutableClass.PrivateMethods[methodName] = funcType;
                    }
                    else if (method.IsStatic)
                        mutableClass.StaticMethods[methodName] = funcType;
                    else
                        mutableClass.Methods[methodName] = funcType;
                    (method.IsStatic ? mutableClass.StaticMethodAccess : mutableClass.MethodAccess)[methodName] = method.Access;
                }
                else if (implementations.Count > 1)
                {
                    throw new TypeCheckException($" Multiple implementations of method '{methodName}' without overload signatures.", tsCode: "TS2393");
                }
            }

            // Collect field types
            foreach (var field in classExpr.Fields)
            {
                string fieldName = GetFieldMemberName(field);
                TypeInfo fieldType = ResolveAnnotation(field.TypeAnnotation, field.TypeAnnotationNode, field)
                    ?? TypeInfo.Any.Shared;

                ValidateClassFieldSyntax(field);

                if (field.IsPrivate)
                {
                    if (field.IsStatic) mutableClass.StaticPrivateFields[fieldName] = fieldType;
                    else mutableClass.PrivateFields[fieldName] = fieldType;
                }
                else if (field.IsStatic)
                    mutableClass.StaticProperties[fieldName] = fieldType;
                else
                    mutableClass.FieldTypes[fieldName] = fieldType;

                (field.IsStatic ? mutableClass.StaticFieldAccess : mutableClass.FieldAccess)[fieldName] = field.Access;
                if (field.IsReadonly)
                    (field.IsStatic ? mutableClass.StaticReadonlyFields : mutableClass.ReadonlyFields).Add(fieldName);
            }

            // Collect accessor types
            if (classExpr.Accessors != null)
            {
                var seenGetters = new Dictionary<(bool IsStatic, string Name), int>();
                var seenSetters = new Dictionary<(bool IsStatic, string Name), int>();
                foreach (var accessor in classExpr.Accessors)
                {
                    CheckDuplicateClassAccessorName(classExpr.Methods, accessor, mutableClass, seenGetters, seenSetters);
                    string? propName = accessor.ComputedKey != null
                        ? TryGetWellKnownSymbolMemberName(accessor.ComputedKey)
                        : accessor.Name.Lexeme;
                    if (propName is null) continue;
                    PublishAccessorReadAccess(mutableClass, accessor, propName);
                    if (accessor.Kind.Type == TokenType.GET)
                    {
                        TypeInfo getterRetType = accessor.ReturnType != null
                            ? ResolveAnnotation(accessor.ReturnType, accessor.ReturnTypeNode, accessor, EditorAnnotationSlot.Return)!
                            : TypeInfo.Inferred.Shared;
                        (accessor.IsStatic ? mutableClass.StaticGetters : mutableClass.Getters)[propName] = getterRetType;
                    }
                    else
                    {
                        TypeInfo paramType = accessor.SetterParam?.Type != null
                            ? ResolveAnnotation(accessor.SetterParam.Type, accessor.SetterParam.TypeAnnotationNode, accessor.SetterParam)!
                            : TypeInfo.Inferred.Shared;
                        (accessor.IsStatic ? mutableClass.StaticSetters : mutableClass.Setters)[propName] = paramType;
                    }
                }

                // Validate getter/setter type compatibility
                foreach (var propName in mutableClass.Getters.Keys.Intersect(mutableClass.Setters.Keys))
                {
                    TypeInfo getterType = mutableClass.Getters[propName];
                    TypeInfo setterType = mutableClass.Setters[propName];
                    if (getterType is TypeInfo.Inferred && setterType is not TypeInfo.Inferred)
                        mutableClass.Getters[propName] = setterType;
                    else if (setterType is TypeInfo.Inferred && getterType is not TypeInfo.Inferred)
                        mutableClass.Setters[propName] = getterType;
                }
                // Methods are checked before accessor bodies. Preserve their
                // existing permissive view of pending expression getters, then
                // infer those getters before publishing the final class type.
                foreach (string name in mutableClass.Getters.Keys.ToList())
                    if (mutableClass.Getters[name] is TypeInfo.Inferred)
                    {
                        pendingInstanceGetters.Add(name);
                        mutableClass.Getters[name] = TypeInfo.Any.Shared;
                    }
                // No known getter type can contextually type these setter
                // parameters yet; keep their prior permissive body behavior.
                foreach (string name in mutableClass.Setters.Keys.ToList())
                    if (mutableClass.Setters[name] is TypeInfo.Inferred)
                        mutableClass.Setters[name] = TypeInfo.Any.Shared;
                ValidateStaticAccessorPairs(mutableClass);
                ValidateAccessorAccessibility(classExpr.Accessors);
            }
        }

        using (new EnvironmentScope(this, classTypeEnv))
            CollectClassAutoAccessorTypes(declarationView, mutableClass, superclass);
        mutableClass.ResetFrozenCache();

        bool anyInferredFieldTypeResolved = CheckClassFieldInitializers(
            classExpr, classExpr.Fields, mutableClass, classTypeEnv, classTypeParams,
            out var fieldsWithUnresolvedGetters);
        using (new EnvironmentScope(this, classTypeEnv))
            anyInferredFieldTypeResolved |= CheckClassAutoAccessorInitializers(declarationView, mutableClass);
        if (anyInferredFieldTypeResolved)
        {
            _compatibilityCache = null;
            _identityCompatibilityCache = null;
        }

        if (CheckClassMethodParameterDefaults(classExpr.Methods, mutableClass, classTypeEnv))
            RevalidateClassFieldInitializers(classExpr, classExpr.Fields, mutableClass, classTypeEnv, classTypeParams);

        // Freeze the mutable class after initializer inference so every body and
        // external expression result sees the same completed field metadata.
        // For body checking, always use the frozen MutableClass (which is a TypeInfo.Class)
        // This matches CheckClassDeclaration: generic classes store GenericClass externally but use
        // the frozen MutableClass for body checking since it has the same methods/fields structure.
        // `classExprResultType` is the value the expression evaluates to (the binding's type): for a
        // generic class expression that is the GenericClass, so `new <expr>(...)` runs the same
        // type-argument inference as a generic class declaration (issue #291).
        TypeInfo.Class classTypeForBody;
        TypeInfo classExprResultType;
        if (classTypeParams != null && classTypeParams.Count > 0)
        {
            var genericClassType = mutableClass.FreezeGeneric(classTypeParams);
            // Store for later lookups - don't add to outer environment
            // For body check, freeze the mutable class (methods/fields have TypeParameter types)
            classTypeForBody = mutableClass.Freeze();
            _typeMap.SetClassType(className, classTypeForBody);
            _typeMap.SetClassExprType(classExpr, classTypeForBody);
            classExprResultType = genericClassType;
        }
        else
        {
            TypeInfo.Class classType = mutableClass.Freeze();
            _typeMap.SetClassType(className, classType);
            _typeMap.SetClassExprType(classExpr, classType);
            classTypeForBody = classType;
            classExprResultType = classType;
        }

        ValidateOverrideMembers(classExpr.Methods, classExpr.Accessors, classTypeForBody);
        ValidateStaticOverrideCompatibility(classExpr.Methods, classExpr.Accessors, className, classTypeForBody);

        if (fieldsWithUnresolvedGetters is null)
            ValidateImplementedInterfaces(classTypeForBody);

        void ValidateImplementedInterfaces(TypeInfo.Class implementation)
        {
            // Generic classes are validated at instantiation.
            if (classExpr.Interfaces is null || classTypeParams is not null) return;
            for (int i = 0; i < classExpr.Interfaces.Count; i++)
            {
                var interfaceToken = classExpr.Interfaces[i];
                TypeInfo? itfTypeInfo = interfaceToken.Lexeme.Contains('.', StringComparison.Ordinal)
                    ? ResolveTypeName(interfaceToken.Lexeme)
                    : _environment.GetTypeBinding(interfaceToken.Lexeme);
                if (itfTypeInfo is TypeInfo.Interface interfaceType)
                {
                    ValidateInterfaceImplementation(implementation, interfaceType, className, classExpr.Name?.Line);
                }
                else if (itfTypeInfo == null && TryResolveIterableProtocolInterface(
                             interfaceToken.Lexeme,
                             classExpr.InterfaceTypeArgs != null && i < classExpr.InterfaceTypeArgs.Count ? classExpr.InterfaceTypeArgs[i] : null,
                             out var protocolType,
                             classExpr.InterfaceTypeArgNodes != null && i < classExpr.InterfaceTypeArgNodes.Count ? classExpr.InterfaceTypeArgNodes[i] : null))
                {
                    // Built-in iterable-protocol interface (Iterable<T>, AsyncIterable<T>, …) — not a
                    // user-declared interface, so validate the class structurally implements it (#756).
                    ValidateProtocolInterfaceImplementation(implementation, protocolType, className);
                }
                else
                {
                    throw new TypeCheckException($" '{interfaceToken.Lexeme}' is not an interface.", tsCode: "TS2304");
                }
            }
        }

        // Check method bodies
        TypeEnvironment classEnv = new(_environment);
        RegisterEditorScope(classExpr, classEnv, EditorScopeKind.Class, EditorSyntaxRole.Whole);
        BindEditorClassSelf(classExpr, classEnv, classExprResultType);
        if (classExpr.Name is { } innerName)
            classEnv.Define(innerName.Lexeme, classExprResultType);
        if (classTypeParams != null)
        {
            for (int i = 0; i < classTypeParams.Count; i++)
            {
                if (classExpr.TypeParams is { } declarations &&
                    i < declarations.Count)
                {
                    DefineSourceTypeParameter(
                        classEnv,
                        declarations[i],
                        classTypeParams[i]);
                }
            }
        }
        classEnv.Define("this", new TypeInfo.Instance(classTypeForBody));
        if (superclass != null)
            classEnv.Define("super", superclass);

        TypeEnvironment prevEnv = _environment;
        TypeInfo.Class? prevClass = _currentClass;
        _environment = classEnv;
        _privateNameEnclosingClasses.Push(prevClass);
        _currentClass = classTypeForBody is TypeInfo.Class c ? c : mutableClass.Freeze();

        // Set when a method's inferred (un-annotated) return type is resolved during the body
        // pass below. The class was frozen with <inferred> placeholders before this pass, so when
        // this is true the frozen class is rebuilt and re-published afterwards (#793; mirrors the
        // class-declaration path #658/#661).
        bool anyInferredMethodReturnResolved = false;

        var previousGetterScope = _fieldGetterScope;
        _fieldGetterScope = CreatePrivateGetterBodyScope(classExpr.Methods, mutableClass, classEnv);
        try
        {
            CheckClassMethodsInDependencyOrder(ClassMethodsInCheckOrder(classExpr.Methods), mutableClass, CheckMethod);

            void CheckMethod(Stmt.Function method)
            {
                ValidatePrivateSetterReturns(method);
                TypeEnvironment methodEnv;
                if (method.IsStatic)
                {
                    methodEnv = new TypeEnvironment(prevEnv);
                    if (classExpr.Name is { } staticInnerName)
                        methodEnv.Define(staticInnerName.Lexeme, classExprResultType);
                }
                else
                    methodEnv = new TypeEnvironment(_environment);

                RegisterEditorScope(method, methodEnv, EditorScopeKind.Function, EditorSyntaxRole.Whole);
                TypeInfo declaredMethodType;
                if (method.ComputedKey != null)
                {
                    // Computed methods carry the `<computed>` name; well-known ones are keyed by their
                    // @@name, arbitrary ones aren't modeled — build a signature inline to bind params.
                    string? memberName = TryGetComputedClassMemberName(method.ComputedKey);
                    var computedDict = method.IsStatic ? classTypeForBody.StaticMethods : classTypeForBody.Methods;
                    if (!method.IsStatic && memberName == "constructor" &&
                        classTypeForBody.Core.ComputedConstructorMethodType is { } constructorMethod)
                    {
                        declaredMethodType = constructorMethod;
                    }
                    else if (memberName != null && computedDict.TryGetValue(memberName, out var ct))
                    {
                        declaredMethodType = ct;
                    }
                    else
                    {
                        declaredMethodType = _classMethodSignatures.TryGetValue(method, out var signature)
                            ? ClassMethodCallable(signature.Body, signature.Parameters)
                            : BuildClassMethodSignature(method, wrapGeneratorReturn: false);
                    }
                }
                else
                {
                    declaredMethodType = method.IsPrivate
                        ? method.IsStatic
                            ? classTypeForBody.StaticPrivateMethodTypes[method.Name.Lexeme]
                            : classTypeForBody.PrivateMethodTypes[method.Name.Lexeme]
                        : method.IsStatic
                        ? classTypeForBody.StaticMethods[method.Name.Lexeme]
                        : classTypeForBody.Methods[method.Name.Lexeme];
                }

                TypeInfo.Function methodType = ClassMethodBodySignature(method, methodEnv);
                if (InferPrivateAccessorSetterParameter(method, mutableClass) is { } accessorParameter)
                    methodType = methodType with { ParamTypes = [accessorParameter] };

                var bodyParamTypes = WidenOptionalParamsForBody(methodType.ParamTypes, method.Parameters);
                for (int i = 0; i < method.Parameters.Count; i++)
                    DeclareParameterValue(
                        methodEnv,
                        method.Parameters[i],
                        bodyParamTypes[i]);

                TypeEnvironment previousEnvFunc = _environment;
                TypeInfo? previousReturnFunc = _currentFunctionReturnType;
                TypeInfo? previousThisTypeFunc = _currentFunctionThisType;
                var previousInferredFunc = _inferredReturnTypes;
                var previousInferredYieldFunc = _inferredYieldTypes;
                bool previousInStatic = _inStaticMethod;
                bool previousInAsyncFunc = _inAsyncFunction;
                bool previousInGeneratorFunc = _inGeneratorFunction;
                int previousLoopDepthFunc = _loopDepth;
                int previousSwitchDepthFunc = _switchDepth;
                var previousActiveLabelsFunc = new Dictionary<string, ActiveLabel>(_activeLabels);

                bool inferringMethodReturn = methodType.ReturnType is TypeInfo.Inferred;
                _environment = methodEnv;
                MarkEditorBodyEntered(method);
                if (inferringMethodReturn)
                {
                    _inferredReturnTypes = new List<TypeInfo>();
                    _currentFunctionReturnType = TypeInfo.Inferred.Shared;
                }
                else
                {
                    _currentFunctionReturnType = methodType.ReturnType;
                }
                // Collect yield operand types only while inferring a generator method's type (#548).
                _inferredYieldTypes = inferringMethodReturn && method.IsGenerator ? new List<TypeInfo>() : null;
                _currentFunctionThisType = methodType.ThisType;
                _inStaticMethod = method.IsStatic;
                _inAsyncFunction = method.IsAsync;
                _inGeneratorFunction = method.IsGenerator;
                _loopDepth = 0;
                _switchDepth = 0;
                _activeLabels.Clear();
                PushDefiniteAssignmentScope();

                try
                {
                    if (method.Body != null)
                    {
                        // Match ordinary function-body checking (and class declarations): generator
                        // expression lifting appends __genArrow_N at the body end while its binding is
                        // referenced earlier, so declarations and lexical bindings must be visible
                        // before the sequential pass.
                        HoistClassDeclarations(method.Body);
                        HoistFunctionDeclarations(method.Body, hoistBodyVars: true);
                        HoistLexicalDeclarations(method.Body);
                        RecordStableCaptureParameters(method.Parameters, method.Body);
                        CheckStmtList(method.Body);

                        // #367/#372: object-slot number/boolean-typed locals, parameters, and returns
                        // that may hold the undefined sentinel.
                        MarkUndefinedReachableNumericSlots(method.Body, method.Parameters);
                    }

                    // Resolve inferred method return type (#793; mirrors CheckClassDeclaration).
                    if (inferringMethodReturn && method.Body != null)
                    {
                        var collected = _inferredReturnTypes!;
                        _inferredReturnTypes = null;

                        TypeInfo inferredReturn;
                        if (collected.Count == 0)
                        {
                            inferredReturn = TypeInfo.Void.Shared;
                        }
                        else
                        {
                            var distinct = collected.Distinct(TypeInfoEqualityComparer.Instance).ToList();
                            inferredReturn = CollapseOrCreateUnion(distinct);
                        }

                        if (!method.IsGenerator)
                            inferredReturn = WidenInferredClassMemberReturn(method.Body, inferredReturn);

                        // A generator method's type argument is its YIELD type (#548), not the
                        // `return`-derived inferredReturn; a non-generator async method wraps in Promise.
                        // The resolved type is re-published below (anyInferredMethodReturnResolved), so
                        // `new C().m()` reads the real Generator<…>/Promise<…> at the call site rather
                        // than the `<inferred>` placeholder.
                        if (method.IsGenerator)
                            inferredReturn = BuildInferredGeneratorType(_inferredYieldTypes!, method.IsAsync);
                        else if (method.IsAsync && inferredReturn is not TypeInfo.Void)
                            inferredReturn = new TypeInfo.Promise(inferredReturn);

                        // Update the method type in the class. Computed symbol-keyed methods are keyed
                        // by their @@name (e.g. @@iterator); an arbitrary computed key (no well-known
                        // @@name) carries no static member to update.
                        var updatedMethodType = UpdateClassMethodReturn(method, declaredMethodType, methodType, inferredReturn);
                        string? mName = method.ComputedKey != null
                            ? TryGetComputedClassMemberName(method.ComputedKey)
                            : method.Name.Lexeme;
                        if (mName != null)
                        {
                            if (method.ComputedKey != null)
                            {
                                PublishComputedClassMethod(mutableClass, method, mName, updatedMethodType);
                            }
                            else if (method.IsPrivate)
                            {
                                if (method.IsStatic) mutableClass.StaticPrivateMethods[mName] = updatedMethodType;
                                else mutableClass.PrivateMethods[mName] = updatedMethodType;
                                if (method.PrivateAccessorName is not null)
                                {
                                    mutableClass.ResetFrozenCache();
                                    _currentClass = classTypeForBody = mutableClass.Freeze();
                                }
                            }
                            else
                            {
                                if (method.IsStatic) mutableClass.StaticMethods[mName] = updatedMethodType;
                                else mutableClass.Methods[mName] = updatedMethodType;
                            }
                            anyInferredMethodReturnResolved = true;
                        }
                    }
                }
                finally
                {
                    PopDefiniteAssignmentScope();
                    _environment = previousEnvFunc;
                    _currentFunctionReturnType = previousReturnFunc;
                    _currentFunctionThisType = previousThisTypeFunc;
                    _inferredReturnTypes = previousInferredFunc;
                    _inferredYieldTypes = previousInferredYieldFunc;
                    _inStaticMethod = previousInStatic;
                    _inAsyncFunction = previousInAsyncFunc;
                    _inGeneratorFunction = previousInGeneratorFunc;
                    _loopDepth = previousLoopDepthFunc;
                    _switchDepth = previousSwitchDepthFunc;
                    _activeLabels.Clear();
                    foreach (var kvp in previousActiveLabelsFunc)
                        _activeLabels[kvp.Key] = kvp.Value;
                }
            }

            foreach (string name in pendingInstanceGetters)
                mutableClass.Getters[name] = TypeInfo.Inferred.Shared;
            anyInferredMethodReturnResolved |= CheckClassAccessorBodies(
                classExpr.Accessors, mutableClass, recoverComputedSymbolDiagnostics: false);
        }
        finally
        {
            _fieldGetterScope = previousGetterScope;
            _environment = prevEnv;
            _privateNameEnclosingClasses.Pop();
            _currentClass = prevClass;
        }

        if (anyInferredMethodReturnResolved && fieldsWithUnresolvedGetters is { Count: > 0 })
        {
            bool resolvedFields = RevalidateClassFieldInitializers(
                classExpr, classExpr.Fields, mutableClass, classTypeEnv, classTypeParams, fieldsWithUnresolvedGetters);
            anyInferredFieldTypeResolved |= resolvedFields;
            if (resolvedFields)
                RecheckInferredClassMethodReturns(classExpr.Methods, mutableClass, classEnv, classExpr.Name,
                    classTypeParams, recoverComputedSymbolDiagnostics: false);
        }

        // Publish method return types inferred during the body pass. The class was frozen with
        // <inferred> placeholders before the body could be checked, so the frozen Class the binding
        // (`const C = class …`) and the TypeMap (read by the compiler) hold still carry the
        // placeholder for every un-annotated method. Rebuild the frozen form from the now-resolved
        // mutable state, re-register the TypeMap, and recompute the result type returned below.
        // Unlike a class declaration, a class expression publishes nothing to the outer environment —
        // its resolved type flows out solely through the return value and the TypeMap (#793).
        if (anyInferredMethodReturnResolved || anyInferredFieldTypeResolved)
        {
            mutableClass.ResetFrozenCache();
            if (classTypeParams != null && classTypeParams.Count > 0)
            {
                var refrozenCore = mutableClass.Freeze();
                _typeMap.SetClassType(className, refrozenCore);
                _typeMap.SetClassExprType(classExpr, refrozenCore);
                classExprResultType = mutableClass.FreezeGeneric(classTypeParams);
            }
            else
            {
                var refrozen = mutableClass.Freeze();
                _typeMap.SetClassType(className, refrozen);
                _typeMap.SetClassExprType(classExpr, refrozen);
                classExprResultType = refrozen;
            }
            // Structural compatibility results cache on CacheKey() (carries the stable DeclarationId),
            // so any comparison made against the placeholder during the body pass must not be reused.
            _compatibilityCache = null;
            _identityCompatibilityCache = null;
        }

        if (classExpr.Name is { } completedInnerName)
        {
            classEnv.Define(completedInnerName.Lexeme, classExprResultType);
            classEnv.DefineType(completedInnerName.Lexeme, classExprResultType);
            BindEditorClassSelf(classExpr, classEnv, classExprResultType);
        }

        // Validate against completed inferred signatures, not the placeholders
        // collected before method and getter bodies were checked.
        mutableClass.ResetFrozenCache();
        TypeInfo.Class indexValidatedClass = mutableClass.Freeze();
        if (fieldsWithUnresolvedGetters is not null)
            ValidateImplementedInterfaces(indexValidatedClass);
        ValidateClassPropertiesAgainstIndex(declarationView, indexValidatedClass);
        ValidateClassMembersAgainstSymbolIndex(declarationView, indexValidatedClass);
        ValidateClassIndexSignatureExtends(declarationView, indexValidatedClass);
        ValidateStaticOverrideCompatibility(classExpr.Methods, classExpr.Accessors,
            className, mutableClass.Freeze());

        using (new EnvironmentScope(this, classEnv))
            CheckClassStaticBlocks(declarationView, indexValidatedClass);
        if (classExpr.StaticInitializers?.Any(initializer => initializer is Stmt.StaticBlock) == true)
            RevalidateClassFieldInitializers(classExpr, classExpr.Fields, mutableClass, classTypeEnv, classTypeParams);

        // Return the class type (not an instance). For a generic class expression this is the
        // GenericClass so callers (e.g. `new`) can instantiate/infer its type arguments (#291).
        return classExprResultType;
    }
}
