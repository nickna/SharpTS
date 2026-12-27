using SharpTS.TypeSystem.Exceptions;
using SharpTS.Parsing;
using SharpTS.Runtime.BuiltIns;
using System.Collections.Frozen;

namespace SharpTS.TypeSystem;

/// <summary>
/// Function call type checking and overload resolution.
/// </summary>
/// <remarks>
/// Contains CheckCall and overload resolution helpers:
/// TryMatchConstructorArgs, ResolveOverloadedCall, TryMatchSignature.
/// </remarks>
public partial class TypeChecker
{
    private TypeInfo CheckCall(
        Expr.Call call,
        TypeInfo? contextualResultType = null)
    {
        using var invocationAttempt = BeginEditorInvocation(call, EditorInvocationKind.Call, call.Arguments);
        ForgetSourceMemberCall(call);
        TypeInfo result = CheckCallCore(call, contextualResultType);
        // Promise.resolve(1) infers Promise<number>. Explicit literal type
        // arguments and const assertions keep their narrower type.
        if (result is TypeInfo.Promise promise && _promiseResolve != null &&
            call.Arguments is [Expr.Literal] && call.TypeArgs is not { Count: > 0 } &&
            ReferenceEquals(_typeMap.Get(call.Callee), _promiseResolve))
            result = new TypeInfo.Promise(WidenLiteralType(promise.ValueType));
        result = ApplyImmediateArrowValueFlow(call, result);
        // A selected signature may retain the original shape of a merged declaration.
        result = RefreshCompletedInterfaceBinding(result);
        // Non-generic guards retain the predicate on the callee for narrowing.
        // Reading the call as a value produces a boolean.
        if (result is TypeInfo.TypePredicate { IsAssertion: false } &&
            _typeMap.Get(call.Callee) is TypeInfo.Function { ReturnType: TypeInfo.TypePredicate })
            result = TypeInfo.Primitive.Boolean;
        if (OptionalCallCanShortCircuit(call))
        {
            result = CreateUnion(result, TypeInfo.Undefined.Shared);
            _typeMap.MarkUndefinedReachableReturn(call);
        }
        RecordSourceMemberCall(call);
        invocationAttempt?.Succeed(result);
        return result;
    }

    private TypeInfo CheckCallCore(
        Expr.Call call,
        TypeInfo? contextualResultType)
    {
        if (call.Callee is Expr.Variable { Name.IsGeneratedTemporary: true } helper
            && helper.Name.Lexeme is WithStatementLowering.ToObject or WithStatementLowering.HasBinding
                or WithStatementLowering.CheckGet or WithStatementLowering.SetBinding or WithStatementLowering.CaptureCall)
        {
            foreach (Expr argument in call.Arguments) CheckExpr(argument);
            return helper.Name.Lexeme is WithStatementLowering.HasBinding or WithStatementLowering.CheckGet
                ? new TypeInfo.Primitive(TokenType.TYPE_BOOLEAN) : TypeInfo.Any.Shared;
        }
        // JSX-origin calls (parser-lowered elements) bypass ordinary call checking entirely:
        // the JSX pipeline owns their semantics and diagnostics (see TypeChecker.Jsx.cs), so
        // the factory signature never produces TS2554/TS2345 alongside JSX-shaped errors.
        if (call.JsxOrigin is { } jsxOrigin)
            return CheckJsxExpression(call, jsxOrigin);

        if (TryCheckBuiltinCall(call, out var builtinCallResult))
            return builtinCallResult;

        if (call.OriginalGeneratorCallee is { } originalGenerator)
            CheckClassOrderCallTarget(originalGenerator);
        using var immediateArguments = BeginImmediateArrowArguments(call);
        TypeInfo sourceCalleeType = CheckClassOrderCallTarget(call.Callee);
        if (TryGetOptionalMemberCallType(call.Callee, out var presentMemberType))
            sourceCalleeType = presentMemberType;
        TypeInfo calleeType = IndexedCallableConstraint(sourceCalleeType);
        // Identify the actual static function, even when passed through an alias.
        // A user-defined Iterator or an unrelated .concat uses ordinary call checking.
        if (ReferenceEquals(calleeType, _iteratorZip) || ReferenceEquals(calleeType, _iteratorZipKeyed))
            return CheckIteratorZip(call, keyed: ReferenceEquals(calleeType, _iteratorZipKeyed));
        if (calleeType is TypeInfo.Function or TypeInfo.GenericFunction)
        {
            if (ReferenceEquals(calleeType, _iteratorConcat))
                return CheckIteratorConcat(call);
            if (ReferenceEquals(calleeType, _iteratorFrom))
            {
                var input = call.Arguments.Count > 0 ? CheckExpr(call.Arguments[0]) : TypeInfo.Any.Shared;
                for (int i = 1; i < call.Arguments.Count; i++)
                    CheckExpr(call.Arguments[i]);
                if (call.Arguments.FirstOrDefault() is Expr.ArrayLiteral)
                    input = WidenLiteralType(input);
                return new TypeInfo.Iterator(input is TypeInfo.Tuple tuple ? ComputeTupleElementUnion(tuple) :
                    TryGetIterableElementType(input, out var element) ? element : TypeInfo.Any.Shared);
            }
        }
        if (call.Callee is Expr.Get extensionGet &&
            calleeType is not (TypeInfo.Function or TypeInfo.OverloadedFunction or
                TypeInfo.GenericFunction) &&
            _typeMap.Get(extensionGet.Object) is { } extensionReceiver &&
            _currentModule != null &&
            DotNetTypeSynthesizer.TryBuildExtensionMember(
                extensionReceiver,
                extensionGet.Name.Lexeme,
                _currentModule.DotNetExtensionTypes,
                out var extensionMember))
        {
            calleeType = extensionMember;
            _typeMap.Set(call.Callee, extensionMember);
            RecordEditorExpressionType(call.Callee, extensionMember);
        }
        calleeType = IntersectionCallTarget(calleeType, out var intersectionCallOriginals);
        RecordEditorCallCandidates(IntersectionCallCandidateSurface(calleeType, intersectionCallOriginals), call.Optional);
        if (intersectionCallOriginals is not null)
            foreach (var (adapted, original) in intersectionCallOriginals) RecordEditorInvocationInstantiation(original, adapted);

        // Resolve the callee before invalidating receiver-property narrowings. A guard may narrow
        // the callable property itself (`obj.callback === undefined ? ... : obj.callback()`), and
        // that narrowing is required to prove this invocation is safe. The call can still mutate
        // the receiver, so invalidate its remaining property facts before checking arguments.
        if (call.Callee is Expr.Get methodGet &&
            GetNarrowingPath(methodGet.Object) is { } receiverPath)
        {
            InvalidatePropertiesForFunctionArg(receiverPath);
        }

        // Optional call: if callee could be nullish, strip null/undefined and check the rest.
        // The result type will be unioned with undefined at the end.
        if (call.Optional && calleeType is TypeInfo.Union optUnion)
        {
            var nonNullish = optUnion.FlattenedTypes
                .Where(t => t is not (TypeInfo.Null or TypeInfo.Undefined))
                .ToList();
            if (nonNullish.Count == 0)
            {
                // All members are nullish — result is always undefined
                foreach (var arg in call.Arguments) CheckExpr(arg);
                return TypeInfo.Undefined.Shared;
            }
            calleeType = nonNullish.Count == 1 ? nonNullish[0] : new TypeInfo.Union(nonNullish);
        }

        // Non-optional call on a genuinely nullable callee: tsc rejects this outright (TS2721/2722/
        // 2723) rather than silently allowing it — unlike the union-of-function-members branch further
        // below (which permits reading a possibly-missing PROPERTY that happens to be a function),
        // actually INVOKING a possibly-null/undefined value is always an error.
        if (!call.Optional && calleeType is TypeInfo.Union nullableCallee
            && (nullableCallee.ContainsNull || nullableCallee.ContainsUndefined))
        {
            throw CannotInvokeNullishError(nullableCallee, call.Paren.Line);
        }

        if (calleeType is TypeInfo.Class classType)
        {
             return new TypeInfo.Instance(classType);
        }

        if (TryNormalizeCallableObject(calleeType, out var objectCallable, out var tupleCallableOriginals))
            calleeType = objectCallable;
        tupleCallableOriginals ??= intersectionCallOriginals;

        TypeInfo? genericTupleOriginal = tupleCallableOriginals?.GetValueOrDefault(calleeType);
        if (TryGetGenericTupleCallSignature(calleeType, out var tupleOriginal, out var tupleCallable))
        {
            genericTupleOriginal = tupleOriginal;
            calleeType = tupleCallable;
        }

        // Handle generic function calls
        if (calleeType is TypeInfo.GenericFunction genericFunc)
        {
            // Check each argument and collect their types
            List<TypeInfo> argTypes = CheckGenericInferenceArguments(call.Arguments);
            if (call.TypeArgs is not { Count: > 0 })
                argTypes = ContextualFreshCallArguments(call.Arguments, argTypes, genericFunc.ParamTypes, genericFunc.HasRestParam);
            List<GenericTupleCallSlot>? tupleSlots = genericFunc.HasRestParam &&
                genericFunc.ParamTypes.LastOrDefault() is TypeInfo.Tuple
                    ? GenericTupleCallArguments(call, argTypes) : null;

            // Determine type arguments (explicit or inferred)
            List<TypeInfo> typeArgs;
            if (call.TypeArgs != null && call.TypeArgs.Count > 0)
            {
                // Explicit type arguments provided
                typeArgs = call.TypeArgs.Select((_, i) => ResolveTypeArg(call.TypeArgs, call.TypeArgNodes, i)).ToList();
            }
            else
            {
                // Infer type arguments from call arguments. Constraint failure during inference is
                // a bad argument (TS2345), not a bad explicitly-written type argument (TS2344).
                try
                {
                    typeArgs = InferTypeArguments(
                        genericFunc,
                        tupleSlots is null
                            ? PrepareFreshCallArgumentsForInference(genericFunc, call.Arguments, argTypes)
                            : PrepareGenericTupleInferenceArguments(genericFunc, tupleSlots),
                        contextualResultType,
                        tupleRestArguments: tupleSlots is null ? null : GenericTupleCallType(
                            tupleSlots.Skip(genericFunc.ParamTypes.Count - 1), (TypeInfo.Tuple)genericFunc.ParamTypes[^1]));
                }
                catch (TypeCheckException ex) when (ex.Diagnostic.TsCode == "TS2344")
                {
                    throw new TypeCheckException(ex.Message, call.Paren.Line, tsCode: "TS2345");
                }
            }

            // Instantiate the function with the type arguments
            TypeInfo instantiatedFunc;
            try
            {
                instantiatedFunc = InstantiateGenericFunction(genericFunc, typeArgs);
            }
            catch (TypeCheckException ex) when (
                ex.Diagnostic.TsCode == "TS2344" &&
                (call.TypeArgs is null || call.TypeArgs.Count == 0))
            {
                throw new TypeCheckException(
                    ex.Message,
                    call.Paren.Line,
                    tsCode: "TS2345");
            }
            if (instantiatedFunc is TypeInfo.Function instFunc)
            {
                argTypes = ContextualFreshCallArguments(call.Arguments, argTypes, instFunc.ParamTypes, instFunc.HasRestParam, publish: true);
                TypeInfo originalSignature = genericTupleOriginal ?? genericFunc;
                RecordEditorInvocationInstantiation(originalSignature, instFunc);
                if (tupleSlots is not null)
                {
                    instFunc = CompleteGenericTupleRestCall(call, genericFunc, instFunc, argTypes, contextualResultType);
                    RecordEditorInvocationInstantiation(originalSignature, instFunc);
                    RecordEditorInvocationSelection(originalSignature, instFunc);
                    return instFunc.ReturnType;
                }
                for (int i = 0; i < call.Arguments.Count && i < instFunc.ParamTypes.Count; i++)
                {
                    if (call.Arguments[i] is Expr.ObjectLiteral && argTypes[i] is TypeInfo.Record freshRecord
                        && HasNamedSymbolMembers(instFunc.ParamTypes[i]))
                        CheckExcessProperties(freshRecord, instFunc.ParamTypes[i], call.Arguments[i]);
                }

                // Re-contextualize callbacks after inference. This includes callbacks nested in
                // object/array arguments, whose parameter types depend on the instantiated props.
                ContextualizeGenericCallArguments(call.Arguments, instFunc.ParamTypes, genericFunc.ParamTypes);
                if (call.TypeArgs is not { Count: > 0 } && call.Arguments.Any(ContainsGenericTupleCallback))
                {
                    argTypes = RefreshContextualizedGenericArguments(call.Arguments, argTypes);
                    instFunc = (TypeInfo.Function)InstantiateGenericFunction(genericFunc,
                        InferTypeArguments(genericFunc,
                            PrepareFreshCallArgumentsForInference(genericFunc, call.Arguments, argTypes),
                            contextualResultType));
                    ContextualizeGenericCallArguments(call.Arguments, instFunc.ParamTypes, genericFunc.ParamTypes);
                }
                argTypes = RefreshContextualizedGenericArguments(call.Arguments, argTypes);
                argTypes = ContextualFreshCallArguments(call.Arguments, argTypes, instFunc.ParamTypes, instFunc.HasRestParam, publish: true);
                // An explicit instantiation establishes the callback property's assignment
                // context. Conflicting inferred sibling candidates retain argument diagnostics.
                bool keyed = ReferenceEquals(genericFunc, _promiseAllKeyed) ||
                    ReferenceEquals(genericFunc, _promiseAllSettledKeyed);
                CheckInstantiatedGenericCallArguments(call, instFunc, argTypes,
                    reportCallbackProperties: call.TypeArgs is { Count: > 0 },
                    enforceArity: keyed || genericTupleOriginal is not null || genericFunc.WrittenCallSignature is not null);
                if (keyed)
                    instFunc = CompleteKeyedPromiseSignature(instFunc, ReferenceEquals(genericFunc, _promiseAllSettledKeyed));
                RecordEditorInvocationInstantiation(originalSignature, instFunc);
                RecordEditorInvocationSelection(originalSignature, instFunc);
                return instFunc.ReturnType;
            }
            return TypeInfo.Any.Shared;
        }

        // Handle overloaded function calls
        if (calleeType is TypeInfo.OverloadedFunction overloadedFunc)
        {
            return ResolveOverloadedCall(call, overloadedFunc);
        }

        // Handle generic overloaded function calls
        if (calleeType is TypeInfo.GenericOverloadedFunction genericOverloadedFunc)
        {
            return ResolveGenericOverloadedCall(call, genericOverloadedFunc);
        }

        if (calleeType is TypeInfo.OverloadSet overloadSet)
        {
            return ResolveMixedOverloadedCall(call, overloadSet, tupleCallableOriginals);
        }

        if (calleeType is TypeInfo.Function funcType)
        {
            if (HasTupleRestParameter(funcType))
            {
                var argumentTypes = CheckGenericInferenceArguments(call.Arguments);
                argumentTypes = ContextualFreshCallArguments(call.Arguments, argumentTypes, funcType.ParamTypes, funcType.HasRestParam, publish: true);
                CheckGenericTupleRestCall(call, funcType, GenericTupleCallArguments(call, argumentTypes));
                ContextualFreshCallArguments(call.Arguments,
                    RefreshContextualizedGenericArguments(call.Arguments, argumentTypes), funcType.ParamTypes, funcType.HasRestParam, publish: true);
                InvalidateTupleCallArgumentNarrowings(call.Arguments);
                RecordEditorInvocationSelection(funcType);
                return funcType.ReturnType;
            }
            // Count non-spread arguments and check for spreads
            bool hasSpread = call.Arguments.Any(a => a is Expr.Spread);
            int nonSpreadCount = call.Arguments.Count(a => a is not Expr.Spread);

            // If all declared params are `any`, treat as a loose JS function
            // and skip min-arity checks — JS calls are always variadic by
            // spec (missing args become `undefined`), and untyped CJS
            // functions shouldn't be held to stricter TS rules. Zero-parameter
            // untyped functions also count (the `.All` on an empty list is true
            // but the old `Count > 0` guard excluded them; lodash `function
            // shortOut() { return func.apply(undefined, arguments); }` falls here).
            bool allParamsAny = !funcType.HasExplicitArity && funcType.WrittenCallSignature is null && tupleCallableOriginals?.ContainsKey(funcType) != true &&
                (funcType.ParamTypes.Count == 0 || funcType.ParamTypes.All(p => p is TypeInfo.Any));
            if (funcType.ParamTypes.Count == 0 && call.Callee is Expr.GetIndex)
                allParamsAny = false;

            // Only check min arity if no spreads (spreads can expand to any count)
            if (!hasSpread && !allParamsAny && nonSpreadCount < funcType.MinArity)
            {
                throw new TypeCheckException($"Expected at least {funcType.MinArity} arguments but got {nonSpreadCount}.",
                    line: call.Callee is Expr.Super { Method: null } ? call.Paren.Line : null, tsCode: "TS2554");
            }

            // Check for too many arguments (when there's no rest parameter).
            // Skip when allParamsAny — JS never rejects extra args; they're reachable
            // through the `arguments` object, which any untyped function body may use
            // (lodash passes through `...arguments` in many places).
            if (!hasSpread && !funcType.HasRestParam && !allParamsAny
                && nonSpreadCount > funcType.ParamTypes.Count)
            {
                throw new TypeCheckException($"Expected {funcType.ParamTypes.Count} arguments but got {nonSpreadCount}.",
                    line: call.Callee is Expr.Super { Method: null } ? call.Paren.Line : null, tsCode: "TS2554");
            }

            // Get rest param element type if function has rest parameter
            TypeInfo? restElementType = null;
            if (funcType.HasRestParam && funcType.ParamTypes.Count > 0)
            {
                var lastParamType = funcType.ParamTypes[^1];
                if (lastParamType is TypeInfo.Array arrType)
                {
                    restElementType = arrType.ElementType;
                }
            }

            // Check types for provided arguments
            int argIndex = 0;
            int paramIndex = 0;
            int regularParamCount = funcType.HasRestParam ? funcType.ParamTypes.Count - 1 : funcType.ParamTypes.Count;
            bool hasOpenSpread = false;

            void CheckOpenSpread(TypeInfo elementType)
            {
                // An unknown-length spread may start after all required parameters,
                // including at an optional parameter. Like TypeScript's synthetic call
                // arguments, it occupies one position for subsequent type checks.
                if (!allParamsAny && !hasOpenSpread &&
                    (paramIndex < funcType.MinArity || !funcType.HasRestParam && paramIndex >= regularParamCount))
                    throw new TypeCheckException("A spread argument must either have a tuple type or be passed to a rest parameter.", call.Paren.Line, tsCode: "TS2556");
                TypeInfo? expected = paramIndex < regularParamCount
                    ? funcType.ParamTypes[paramIndex] : restElementType;
                if (expected != null && !IsArgumentCompatible(
                    expected, elementType, paramIndex < regularParamCount && paramIndex >= funcType.MinArity))
                    throw new TypeCheckException($"Spread element type '{elementType}' not compatible with parameter type '{expected}'.", tsCode: "TS2345");
                hasOpenSpread = true;
                paramIndex++;
            }

            TypeInfo CheckSpreadOperand(Expr operand, int position)
            {
                if (operand is not (Expr.ArrayLiteral or Expr.Grouping)) return CheckExpr(operand);
                if (EditorFacts.IsEnabled) BeginEditorExpression(operand);
                try
                {
                    TypeInfo result;
                    if (operand is Expr.Grouping grouping)
                        result = CheckSpreadOperand(grouping.Expression, position);
                    else
                    {
                        var literal = (Expr.ArrayLiteral)operand;
                        var elements = new List<TypeInfo.TupleElement>();
                        foreach (var element in literal.Elements)
                        {
                            if (element is Expr.Spread nestedSpread)
                            {
                                TypeInfo nestedType = CheckExpr(nestedSpread.Expression);
                                if (nestedType is TypeInfo.Tuple nestedTuple)
                                {
                                    nestedTuple = (TypeInfo.Tuple)FlattenTupleSpreads(nestedTuple);
                                    elements.AddRange(nestedTuple.Elements);
                                    position += nestedTuple.Elements.Count;
                                    if (nestedTuple.RestElementType is null) continue;
                                    nestedType = new TypeInfo.Array(nestedTuple.RestElementType);
                                }
                                if (!TryGetSpreadElementType(nestedType, out var nestedElement))
                                    throw new TypeCheckException($"Spread argument must be an iterable type, got '{nestedType}'.", tsCode: "TS2488");
                                elements.Add(new TypeInfo.TupleElement(new TypeInfo.Array(nestedElement), TupleElementKind.Spread));
                                position++;
                                continue;
                            }
                            TypeInfo expected = position < regularParamCount
                                ? funcType.ParamTypes[position] : restElementType ?? TypeInfo.Any.Shared;
                            elements.Add(new TypeInfo.TupleElement(CheckExprWithContext(element, expected), TupleElementKind.Required));
                            position++;
                        }
                        result = new TypeInfo.Tuple(elements, elements.Count(element => element.IsRequired));
                    }
                    _typeMap.Set(operand, result);
                    RecordEditorExpressionType(operand, result);
                    return result;
                }
                catch
                {
                    if (EditorFacts.IsEnabled) FailEditorExpression(operand);
                    throw;
                }
            }

            foreach (var arg in call.Arguments)
            {
                if (arg is Expr.Spread spread)
                {
                    // Fresh array literals in call spreads receive positional tuple context;
                    // retained array values still have an unknown length. Other iterables may
                    // start once the signature's required parameters have been supplied.
                    TypeInfo spreadType = CheckSpreadOperand(spread.Expression, paramIndex);
                    if (sourceCalleeType is TypeInfo.IndexedAccess && !ReferenceEquals(sourceCalleeType, calleeType))
                    {
                        // The constraint selects the invocation signature, not a new
                        // source type for a spread that was already checked as A.
                        _typeMap.Set(spread, spreadType);
                        RecordEditorExpressionType(spread, spreadType);
                    }
                    if (spreadType is TypeInfo.Tuple tupleSpread)
                    {
                        tupleSpread = (TypeInfo.Tuple)FlattenTupleSpreads(tupleSpread);
                        // Fixed tuple elements consume the same parameter positions as written
                        // arguments. Only elements beyond the fixed prefix belong to the rest.
                        foreach (var element in tupleSpread.Elements)
                        {
                            if (element.IsSpread && TryGetSpreadElementType(element.Type, out var nestedElement))
                            {
                                CheckOpenSpread(nestedElement);
                                continue;
                            }
                            TypeInfo tupleElem = element.IsOptional
                                ? new TypeInfo.Union([element.Type, TypeInfo.Undefined.Shared])
                                : element.Type;
                            TypeInfo? expected = paramIndex < regularParamCount
                                ? funcType.ParamTypes[paramIndex]
                                : restElementType;
                            if (expected is not null && !IsArgumentCompatible(
                                expected, tupleElem, paramIndex < regularParamCount && paramIndex >= funcType.MinArity))
                            {
                                throw new TypeCheckException($"Spread element type '{tupleElem}' not compatible with parameter type '{expected}'.", tsCode: "TS2345");
                            }
                            paramIndex++;
                        }
                        if (tupleSpread.RestElementType != null)
                        {
                            CheckOpenSpread(tupleSpread.RestElementType);
                        }
                        argIndex++;
                        continue;
                    }
                    else if (TryGetSpreadElementType(spreadType, out var spreadElementType))
                    {
                        CheckOpenSpread(spreadElementType);
                    }
                    else
                    {
                        throw new TypeCheckException($"Spread argument must be an iterable type (array, iterator, set, map, string, or generator), got '{spreadType}'.", tsCode: "TS2488");
                    }
                    argIndex++;
                    continue;
                }
                else
                {
                    TypeInfo expectedParamType = paramIndex < regularParamCount
                        ? funcType.ParamTypes[paramIndex]
                        : restElementType ?? TypeInfo.Any.Shared;

                    // Apply contextual typing for array literals with tuple parameter types
                    if (expectedParamType is TypeInfo.Tuple tupleParamType && arg is Expr.ArrayLiteral argArrayLit)
                    {
                        CheckArrayLiteralAgainstTuple(argArrayLit, tupleParamType, $"argument {argIndex + 1}");
                    }
                    else
                    {
                        // Contextual typing: when an arrow is passed where a function
                        // type is expected, flow the expected signature into the arrow
                        // so its untyped parameters get the proper types (e.g.
                        // `arr.sort((a, b) => ...)` infers a, b as number).
                        TypeInfo argType;
                        if (arg is Expr.ArrowFunction arrowArg &&
                            (expectedParamType is TypeInfo.Function or TypeInfo.GenericFunction))
                        {
                            argType = CheckArrowFunction(
                                arrowArg,
                                expectedParamType,
                                contextualReturnTsCode: "TS2345");
                            _typeMap.Set(arg, argType);
                            RecordEditorExpressionType(arg, argType);
                        }
                        else
                        {
                            // Conditional branches consume the same parameter context as a
                            // directly written literal; retained values keep their own types.
                            argType = UnwrapTransparentForWidening(arg) is Expr.ObjectLiteral or Expr.ArrayLiteral or Expr.Ternary
                                ? CheckExprWithContext(arg, expectedParamType) : CheckExpr(arg);
                            if (tupleCallableOriginals is not null && ContainsGenericTupleCallback(arg))
                            {
                                ContextualizeNestedGenericCallback(arg, expectedParamType);
                                argType = RefreshContextualizedGenericArgument(arg, argType);
                            }
                        }
                        if (paramIndex < regularParamCount)
                        {
                            // Check against regular parameter. An optional/default-valued parameter
                            // (position >= MinArity) also accepts an explicit `undefined` (#668).
                            bool optional = paramIndex >= funcType.MinArity;
                            if (!IsArgumentCompatible(funcType.ParamTypes[paramIndex], argType, optional))
                            {
                                if (GetNestedCallbackPropertyError(arg, funcType.ParamTypes[paramIndex]) is { } propertyError)
                                    throw propertyError;
                                throw new TypeCheckException($"Argument {argIndex + 1} expected type '{funcType.ParamTypes[paramIndex]}' but got '{argType}'.",
                                    line: call.Callee is Expr.Super { Method: null } ? call.Paren.Line : null, tsCode: "TS2345");
                            }
                        }
                        else if (restElementType != null)
                        {
                            // Check against rest parameter element type
                            if (!IsCompatible(restElementType, argType))
                            {
                                throw new TypeCheckException(
                                    $"Argument {argIndex + 1} expected type '{restElementType}' but got '{argType}'.",
                                    line: call.Paren.Line,
                                    tsCode: "TS2345");
                            }
                        }

                        // Invalidate property narrowings for object arguments
                        // If the argument is a variable/property path referencing an object,
                        // the function might mutate its properties
                        if (IsObjectType(argType))
                        {
                            var argPath = GetNarrowingPath(arg);
                            if (argPath != null)
                            {
                                InvalidatePropertiesForFunctionArg(argPath);
                                // Mark variable as escaped for inter-procedural analysis
                                // The function might store a reference to this object
                                if (argPath is Narrowing.NarrowingPath.Variable escapedVar)
                                {
                                    _escapeAnalyzer.MarkEscaped(escapedVar.Name);
                                }
                            }
                        }
                    }

                    paramIndex++;
                    argIndex++;
                }
            }
            if (hasSpread && !hasOpenSpread && !allParamsAny &&
                (paramIndex < funcType.MinArity || !funcType.HasRestParam && paramIndex > regularParamCount))
                throw new TypeCheckException($"Expected {funcType.MinArity} to {regularParamCount} arguments but got {paramIndex}.", call.Paren.Line, tsCode: "TS2554");
            RecordEditorInvocationSelection(funcType);
            // The legacy array surface models reduce as returning `any`, but
            // the two-argument form has an explicit accumulator seed. When a
            // typed reducer returns the same primitive kind as that seed, keep
            // the precise callback return type. Besides matching TypeScript's
            // generic reduce overload, this prevents a proven numeric result
            // from needlessly widening an annotated function's CLR return slot.
            if (call.Callee is Expr.Get
                {
                    Optional: false,
                    Name.Lexeme: "reduce" or "reduceRight",
                    Object: var reduceReceiver
                } &&
                _typeMap.Get(reduceReceiver) is TypeInfo.Array or TypeInfo.Tuple &&
                call.Arguments.Count >= 2 &&
                _typeMap.Get(call.Arguments[0]) is TypeInfo.Function reducer &&
                _typeMap.Get(call.Arguments[1]) is { } initialType &&
                reducer.ReturnType is TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } &&
                initialType is TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER }
                    or TypeInfo.NumberLiteral)
            {
                return reducer.ReturnType;
            }

            return funcType.ReturnType;
        }
        else if (calleeType is TypeInfo.Any)
        {
             foreach(var arg in call.Arguments) CheckExpr(arg);
             return TypeInfo.Any.Shared;
        }

        // Handle interfaces with call signatures (callable interfaces)
        if (calleeType is TypeInfo.Interface itf && itf.IsCallable)
        {
            return CheckCallableInterfaceCall(itf, call);
        }
        if (calleeType is TypeInfo.GenericInterface gi && gi.IsCallable)
        {
            return CheckGenericCallableInterfaceCall(gi, call.TypeArgs, call.Arguments, call.TypeArgNodes);
        }
        // Handle callable inline object types: `{ (x): T }`
        if (calleeType is TypeInfo.Record callableRec && callableRec.IsCallable)
        {
            return CheckCallSignaturesCall(callableRec.CallSignatures!, "object type", call.TypeArgs, call.Arguments, call.TypeArgNodes, call);
        }

        // Handle union types containing functions (e.g., from property access on union type)
        if (calleeType is TypeInfo.Union unionCallee)
        {
            var functionMembers = unionCallee.FlattenedTypes
                .Where(t => t is TypeInfo.Function or TypeInfo.OverloadedFunction or TypeInfo.GenericFunction)
                .ToList();

            if (functionMembers.Count > 0)
            {
                // The effective parameters of a callable union are intersections: every
                // constituent signature must accept each argument.
                for (int argumentIndex = 0; argumentIndex < call.Arguments.Count; argumentIndex++)
                {
                    TypeInfo argumentType = CheckExpr(call.Arguments[argumentIndex]);
                    foreach (var functionMember in functionMembers)
                    {
                        TypeInfo? parameterType = functionMember switch
                        {
                            TypeInfo.Function function => Parameter(function.ParamTypes, function.HasRestParam),
                            TypeInfo.GenericFunction generic => Parameter(generic.ParamTypes, generic.HasRestParam),
                            TypeInfo.OverloadedFunction { Implementation: var implementation } =>
                                Parameter(implementation.ParamTypes, implementation.HasRestParam),
                            _ => null,
                        };
                        if (parameterType is not null && !IsCompatible(parameterType, argumentType))
                            throw new TypeCheckException(
                                $"Argument {argumentIndex + 1} is not accepted by every member of the callable union.",
                                call.Paren.Line,
                                tsCode: "TS2345");
                    }

                    TypeInfo? Parameter(List<TypeInfo> parameters, bool hasRest)
                    {
                        // Array.push and a structural push(item) can describe the
                        // same call. Each ordinary rest argument is one element.
                        if (hasRest && parameters.Count > 0 && argumentIndex >= parameters.Count - 1 &&
                            parameters[^1] is TypeInfo.Array array)
                            return call.Arguments[argumentIndex] is Expr.Spread ? array : array.ElementType;
                        return argumentIndex < parameters.Count ? parameters[argumentIndex] : null;
                    }
                }

                // Collect return types from all function members
                List<TypeInfo> returnTypes = [];
                foreach (var funcMember in functionMembers)
                {
                    if (funcMember is TypeInfo.Function func)
                    {
                        returnTypes.Add(func.ReturnType);
                    }
                    else if (funcMember is TypeInfo.OverloadedFunction of)
                    {
                        returnTypes.Add(of.Implementation.ReturnType);
                    }
                    else if (funcMember is TypeInfo.GenericFunction gf)
                    {
                        returnTypes.Add(gf.ReturnType);
                    }
                }

                // No undefined/null member can survive to here: a non-optional call on a nullable
                // union already threw above, and an optional call already stripped them.
                var unique = returnTypes.Distinct(TypeInfoEqualityComparer.Instance).ToList();
                return unique.Count == 1 ? unique[0] : new TypeInfo.Union(unique);
            }
        }

        throw new TypeCheckException($"Can only call functions.", call.Paren.Line, tsCode: "TS2349");
    }

    /// <summary>
    /// Builds the "cannot invoke" error for a non-optional call on a nullable union callee,
    /// picking the same code tsc would (TS2721 null-only, TS2722 undefined-only, TS2723 both) —
    /// unlike member access, calls have no separate bare-identifier code family.
    /// </summary>
    private static TypeCheckException CannotInvokeNullishError(TypeInfo.Union union, int line)
    {
        (string code, string subject) = (union.ContainsNull, union.ContainsUndefined) switch
        {
            (true, false) => ("TS2721", "'null'"),
            (false, true) => ("TS2722", "'undefined'"),
            _ => ("TS2723", "'null' or 'undefined'"),
        };
        return new TypeCheckException($"Cannot invoke an object which is possibly {subject}.", line, tsCode: code);
    }

    /// <summary>
    /// Checks a call on an interface with call signatures.
    /// Returns the return type of the matching call signature.
    /// </summary>
    /// <summary>
    /// Handles the special-cased builtin call forms that short-circuit ordinary
    /// callable resolution: bare-identifier globals (console.*, Symbol, BigInt, Date,
    /// Error family, parseInt/parseFloat/isNaN/isFinite/eval, timers, queueMicrotask,
    /// the __objectRest/__arrayDestructure desugaring helpers) and namespace statics
    /// (Object/Array/Map/JSON/Number/Date/Buffer/AbortSignal/Response/String).
    /// Returns <c>true</c> with <paramref name="result"/> set when the call is one of
    /// these; <c>false</c> (leaving the general path to run) otherwise. Extracted from
    /// CheckCall (#1140); no behaviour change.
    /// </summary>
    private bool TryCheckBuiltinCall(Expr.Call call, out TypeInfo result)
    {
        // Handle all console.* methods
        if (call.Callee is Expr.Variable v && v.Name.Lexeme.StartsWith("console."))
        {
            var methodName = v.Name.Lexeme["console.".Length..];
            var methodType = BuiltInTypes.GetConsoleStaticMethodType(methodName);
            if (methodType is TypeInfo.Function)
            {
                foreach (var arg in call.Arguments) CheckExpr(arg);
                { result = TypeInfo.Void.Shared; return true; }
            }
        }

        // Handle Symbol() constructor - creates unique symbols
        if (call.Callee is Expr.Variable symVar && symVar.Name.Lexeme == "Symbol")
        {
            if (call.Arguments.Count > 1)
            {
                throw new TypeCheckException("Symbol() accepts at most one argument (description).", tsCode: "TS2554");
            }
            if (call.Arguments.Count == 1)
            {
                var argType = CheckExpr(call.Arguments[0]);
                if (!IsString(argType) && argType is not TypeInfo.Any)
                {
                    throw new TypeCheckException($"Symbol() description must be a string, got '{argType}'.", tsCode: "TS2345");
                }
            }
            { result = TypeInfo.Symbol.Shared; return true; }
        }

        // Handle Symbol.for(key) - returns a shared symbol from the global registry. `Symbol` bare
        // resolves to Any (LookupVariable), so without this the call fell through and stayed Any too
        // — silently bypassing every arithmetic/comparison operand check a real `symbol` would trip.
        if (call.Callee is Expr.Get { Object: Expr.Variable { Name.Lexeme: "Symbol" }, Name.Lexeme: "for" })
        {
            if (call.Arguments.Count != 1)
            {
                throw new TypeCheckException("Symbol.for() requires exactly one argument.", tsCode: "TS2554");
            }
            var argType = CheckExpr(call.Arguments[0]);
            if (!IsString(argType) && argType is not TypeInfo.Any)
            {
                throw new TypeCheckException($"Symbol.for() argument must be a string, got '{argType}'.", tsCode: "TS2345");
            }
            { result = TypeInfo.Symbol.Shared; return true; }
        }

        // Handle Symbol.keyFor(sym) - returns the key registered for a symbol, or undefined if none.
        if (call.Callee is Expr.Get { Object: Expr.Variable { Name.Lexeme: "Symbol" }, Name.Lexeme: "keyFor" })
        {
            if (call.Arguments.Count != 1)
            {
                throw new TypeCheckException("Symbol.keyFor() requires exactly one argument.", tsCode: "TS2554");
            }
            CheckExpr(call.Arguments[0]);
            { result = new TypeInfo.Union([TypeInfo.String.Shared, TypeInfo.Undefined.Shared]); return true; }
        }

        // Handle BigInt() constructor - converts number or string to bigint
        if (call.Callee is Expr.Variable bigIntVar && bigIntVar.Name.Lexeme == "BigInt")
        {
            if (call.Arguments.Count != 1)
            {
                throw new TypeCheckException("BigInt() requires exactly one argument.", tsCode: "TS2554");
            }
            var argType = CheckExpr(call.Arguments[0]);
            // BigInt's parameter type is `string | number | bigint | boolean` (a boolean coerces to 0n/1n).
            bool isBoolean = argType is TypeInfo.Primitive { Type: TokenType.TYPE_BOOLEAN } or TypeInfo.BooleanLiteral;
            if (!IsNumber(argType) && !IsString(argType) && !IsBigInt(argType) && !isBoolean && argType is not TypeInfo.Any)
            {
                throw new TypeCheckException($"BigInt() argument must be a number, string, bigint, or boolean, got '{argType}'.", tsCode: "TS2345");
            }
            { result = TypeInfo.BigInt.Shared; return true; }
        }

        // Handle Date() function call - returns current date as string (without 'new')
        if (call.Callee is Expr.Variable dateVar && dateVar.Name.Lexeme == "Date")
        {
            // Date() called as a function (not with new) ignores arguments and returns a string
            foreach (var arg in call.Arguments) CheckExpr(arg);
            { result = TypeInfo.String.Shared; return true; }
        }

        if (call.Callee is Expr.Variable errorVar && IsIntrinsicErrorConstructor(errorVar.Name.Lexeme))
        {
            result = CheckErrorArguments(errorVar.Name.Lexeme, call.Arguments, construct: false);
            return true;
        }

        // Math.min/max always produce a Number (or throw while coercing an
        // argument).  Math itself is otherwise modeled as `any`, but retaining
        // this result type lets annotated numeric callers keep their native
        // double return slot.  A lexical Math binding is user code and must go
        // through ordinary callable resolution instead.
        if (call.Callee is Expr.Get mathGet &&
            mathGet.Object is Expr.Variable mathVar &&
            mathVar.Name.Lexeme == "Math" &&
            _environment.Get("Math") is null &&
            mathGet.Name.Lexeme is "min" or "max")
        {
            foreach (var arg in call.Arguments)
                CheckExpr(arg is Expr.Spread spread ? spread.Expression : arg);
            { result = TypeInfo.Primitive.Number; return true; }
        }

        // Handle Object.keys(), Object.values(), Object.entries()
        if (call.Callee is Expr.Get get &&
            get.Object is Expr.Variable objVar &&
            objVar.Name.Lexeme == "Object")
        {
            if (_hasDefaultLibraries && (get.Name.Lexeme is "values" or "entries") &&
                (_environment.GetTypeBinding("ObjectConstructor") is not TypeInfo.Interface objectCtor ||
                 !objectCtor.Members.ContainsKey(get.Name.Lexeme)))
            {
                throw new TypeCheckException(
                    $"Property '{get.Name.Lexeme}' does not exist on type 'ObjectConstructor'. " +
                    "Try changing the 'lib' compiler option to 'es2017' or later.",
                    get.Name.Line,
                    tsCode: "TS2550");
            }
            var methodType = BuiltInTypes.GetObjectStaticMethodType(get.Name.Lexeme);
            if (methodType is TypeInfo.Function objMethodType)
            {
                foreach (var arg in call.Arguments) CheckExpr(arg);
                { result = objMethodType.ReturnType; return true; }
            }
        }

        // Handle Array static methods.
        if (call.Callee is Expr.Get arrGet &&
            arrGet.Object is Expr.Variable arrVar &&
            arrVar.Name.Lexeme == "Array")
        {
            if (arrGet.Name.Lexeme == "fromAsync" && call.TypeArgs is not { Count: > 0 } &&
                call.Arguments.Count is >= 1 and <= 3 && !call.Arguments.Any(arg => arg is Expr.Spread) &&
                ReferenceEquals(_environment.GetValueBinding("Array"), _defaultLibraryArrayBinding) &&
                (!_hasDefaultLibraries || _environment.GetTypeBinding("ArrayConstructor") is TypeInfo.Interface ctor &&
                    ctor.Members.ContainsKey("fromAsync")))
            {
                result = CheckArrayFromAsync(call);
                return true;
            }
            var methodType = BuiltInTypes.GetArrayStaticMethodType(arrGet.Name.Lexeme);
            if (methodType is TypeInfo.Function arrMethodType)
            {
                foreach (var arg in call.Arguments) CheckExpr(arg);
                { result = arrMethodType.ReturnType; return true; }
            }
        }

        // Handle Map.groupBy()
        if (call.Callee is Expr.Get mapGet &&
            mapGet.Object is Expr.Variable mapVar &&
            mapVar.Name.Lexeme == "Map")
        {
            var methodType = BuiltInTypes.GetMapStaticMethodType(mapGet.Name.Lexeme);
            if (methodType is TypeInfo.Function mapMethodType)
            {
                foreach (var arg in call.Arguments) CheckExpr(arg);
                { result = mapMethodType.ReturnType; return true; }
            }
        }

        // Handle JSON.parse(), JSON.stringify()
        if (call.Callee is Expr.Get jsonGet &&
            jsonGet.Object is Expr.Variable jsonVar &&
            jsonVar.Name.Lexeme == "JSON" &&
            (jsonGet.Name.Lexeme != "parse" || AllowEs2026Fallbacks) &&
            ReferenceEquals(_environment.GetValueBinding("JSON"), _defaultLibraryJsonBinding))
        {
            var methodType = BuiltInTypes.GetJSONStaticMethodType(jsonGet.Name.Lexeme);
            if (methodType is TypeInfo.Function jsonMethodType)
            {
                for (int i = 0; i < call.Arguments.Count; i++)
                {
                    if (i == 1 && jsonGet.Name.Lexeme == "parse" && (!_hasDefaultLibraries || _hasJsonSourceLibrary))
                        CheckExprWithContext(call.Arguments[i], jsonMethodType.ParamTypes[i]);
                    else
                        CheckExpr(call.Arguments[i]);
                }
                { result = jsonMethodType.ReturnType; return true; }
            }
        }

        // Handle Number.parseInt(), Number.parseFloat(), Number.isNaN(), etc.
        if (call.Callee is Expr.Get numGet &&
            numGet.Object is Expr.Variable numVar &&
            numVar.Name.Lexeme == "Number")
        {
            var methodType = BuiltInTypes.GetNumberStaticMemberType(numGet.Name.Lexeme);
            if (methodType is TypeInfo.Function numMethodType)
            {
                foreach (var arg in call.Arguments) CheckExpr(arg);
                { result = numMethodType.ReturnType; return true; }
            }
        }

        // Handle Date.now()
        if (call.Callee is Expr.Get dateGet &&
            dateGet.Object is Expr.Variable dateStaticVar &&
            dateStaticVar.Name.Lexeme == "Date")
        {
            var methodType = BuiltInTypes.GetDateStaticMemberType(dateGet.Name.Lexeme);
            if (methodType is TypeInfo.Function dateMethodType)
            {
                foreach (var arg in call.Arguments) CheckExpr(arg);
                { result = dateMethodType.ReturnType; return true; }
            }
        }

        // Handle Buffer.from(), Buffer.alloc(), Buffer.isBuffer(), etc.
        if (call.Callee is Expr.Get bufferGet &&
            bufferGet.Object is Expr.Variable bufferVar &&
            bufferVar.Name.Lexeme == "Buffer")
        {
            var methodType = BuiltInTypes.GetBufferStaticMethodType(bufferGet.Name.Lexeme);
            if (methodType is TypeInfo.Function bufferMethodType)
            {
                foreach (var arg in call.Arguments) CheckExpr(arg);
                { result = bufferMethodType.ReturnType; return true; }
            }
        }

        // Handle AbortSignal.abort(), AbortSignal.timeout(), AbortSignal.any()
        if (call.Callee is Expr.Get abortSignalGet &&
            abortSignalGet.Object is Expr.Variable abortSignalVar &&
            abortSignalVar.Name.Lexeme == "AbortSignal")
        {
            var methodType = BuiltInTypes.GetAbortSignalStaticMethodType(abortSignalGet.Name.Lexeme);
            if (methodType is TypeInfo.Function abortSignalMethodType)
            {
                foreach (var arg in call.Arguments) CheckExpr(arg);
                { result = abortSignalMethodType.ReturnType; return true; }
            }
        }

        // Handle Response.json(), Response.redirect(), Response.error()
        if (call.Callee is Expr.Get responseGet &&
            responseGet.Object is Expr.Variable responseVar &&
            responseVar.Name.Lexeme == "Response" &&
            responseGet.Name.Lexeme is "json" or "redirect" or "error")
        {
            foreach (var arg in call.Arguments) CheckExpr(arg);
            { result = TypeInfo.Any.Shared; return true; }
        }

        // Handle String.fromCharCode(), String.raw()
        if (call.Callee is Expr.Get stringGet &&
            stringGet.Object is Expr.Variable stringVar &&
            stringVar.Name.Lexeme == "String")
        {
            var methodType = BuiltInTypes.GetStringStaticMethodType(stringGet.Name.Lexeme);
            if (methodType is TypeInfo.Function stringMethodType)
            {
                foreach (var arg in call.Arguments) CheckExpr(arg);
                { result = stringMethodType.ReturnType; return true; }
            }
        }

        // Handle global parseInt()
        if (call.Callee is Expr.Variable parseIntVar && parseIntVar.Name.Lexeme == "parseInt")
        {
            foreach (var arg in call.Arguments) CheckExpr(arg);
            { result = new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER); return true; }
        }

        // Handle global parseFloat()
        if (call.Callee is Expr.Variable parseFloatVar && parseFloatVar.Name.Lexeme == "parseFloat")
        {
            foreach (var arg in call.Arguments) CheckExpr(arg);
            { result = new TypeInfo.Primitive(Parsing.TokenType.TYPE_NUMBER); return true; }
        }

        // Handle global isNaN()
        if (call.Callee is Expr.Variable isNaNVar && isNaNVar.Name.Lexeme == "isNaN")
        {
            foreach (var arg in call.Arguments) CheckExpr(arg);
            { result = new TypeInfo.Primitive(Parsing.TokenType.TYPE_BOOLEAN); return true; }
        }

        // Handle global isFinite()
        if (call.Callee is Expr.Variable isFiniteVar && isFiniteVar.Name.Lexeme == "isFinite")
        {
            foreach (var arg in call.Arguments) CheckExpr(arg);
            { result = new TypeInfo.Primitive(Parsing.TokenType.TYPE_BOOLEAN); return true; }
        }

        // Handle global eval() — typed as (s: string) => any. The argument string is
        // not statically analyzed (matching tsc's `eval` lib typing), so the result is Any.
        if (call.Callee is Expr.Variable evalVar && evalVar.Name.Lexeme == "eval")
        {
            foreach (var arg in call.Arguments) CheckExpr(arg);
            { result = TypeInfo.Any.Shared; return true; }
        }

        // Timer functions (setTimeout / clearTimeout / setInterval / clearInterval)
        // have two resolutions: the JS globals (untyped, `_environment.Get` returns
        // null — handled here) and imports from stdlib/node/timers{,/promises}.ts
        // (which return a proper Function with a concrete signature — generic
        // function-call validation handles them, so this block is skipped).
        if (call.Callee is Expr.Variable setTimeoutVar && setTimeoutVar.Name.Lexeme == "setTimeout"
            && _environment.Get(setTimeoutVar.Name.Lexeme) is null)
        {
            if (call.Arguments.Count < 1)
                throw new TypeCheckException("setTimeout() requires at least one argument (callback).", tsCode: "TS2554");

            var callbackType = CheckExpr(call.Arguments[0]);
            if (callbackType is not TypeInfo.Function && callbackType is not TypeInfo.Any)
                throw new TypeCheckException($"setTimeout() callback must be a function, got '{callbackType}'.", tsCode: "TS2345");

            if (call.Arguments.Count >= 2)
            {
                var delayType = CheckExpr(call.Arguments[1]);
                if (!IsNumber(delayType) && delayType is not TypeInfo.Any && delayType is not TypeInfo.Undefined)
                    throw new TypeCheckException($"setTimeout() delay must be a number, got '{delayType}'.", tsCode: "TS2345");
            }

            for (int i = 2; i < call.Arguments.Count; i++) CheckExpr(call.Arguments[i]);
            { result = TypeInfo.Timeout.Shared; return true; }
        }

        if (call.Callee is Expr.Variable clearTimeoutVar && clearTimeoutVar.Name.Lexeme == "clearTimeout"
            && _environment.Get(clearTimeoutVar.Name.Lexeme) is null)
            { result = CheckClearTimerCall(call, "clearTimeout"); return true; }

        if (call.Callee is Expr.Variable setIntervalVar && setIntervalVar.Name.Lexeme == "setInterval"
            && _environment.Get(setIntervalVar.Name.Lexeme) is null)
        {
            if (call.Arguments.Count < 1)
                throw new TypeCheckException("setInterval() requires at least one argument (callback).", tsCode: "TS2554");

            var callbackType = CheckExpr(call.Arguments[0]);
            if (callbackType is not TypeInfo.Function && callbackType is not TypeInfo.Any)
                throw new TypeCheckException($"setInterval() callback must be a function, got '{callbackType}'.", tsCode: "TS2345");

            if (call.Arguments.Count >= 2)
            {
                var delayType = CheckExpr(call.Arguments[1]);
                if (!IsNumber(delayType) && delayType is not TypeInfo.Any && delayType is not TypeInfo.Undefined)
                    throw new TypeCheckException($"setInterval() delay must be a number, got '{delayType}'.", tsCode: "TS2345");
            }

            for (int i = 2; i < call.Arguments.Count; i++) CheckExpr(call.Arguments[i]);
            { result = TypeInfo.Timeout.Shared; return true; }
        }

        if (call.Callee is Expr.Variable clearIntervalVar && clearIntervalVar.Name.Lexeme == "clearInterval"
            && _environment.Get(clearIntervalVar.Name.Lexeme) is null)
            { result = CheckClearTimerCall(call, "clearInterval"); return true; }

        if (call.Callee is Expr.Variable setImmediateVar && setImmediateVar.Name.Lexeme == "setImmediate"
            && _environment.Get(setImmediateVar.Name.Lexeme) is null)
        {
            if (call.Arguments.Count < 1)
                throw new TypeCheckException("setImmediate() requires at least one argument (callback).", tsCode: "TS2554");
            var callbackType = CheckExpr(call.Arguments[0]);
            if (callbackType is not TypeInfo.Function && callbackType is not TypeInfo.Any)
                throw new TypeCheckException($"setImmediate() callback must be a function, got '{callbackType}'.", tsCode: "TS2345");
            for (int i = 1; i < call.Arguments.Count; i++) CheckExpr(call.Arguments[i]);
            result = TypeInfo.Timeout.Shared;
            return true;
        }
        if (call.Callee is Expr.Variable clearImmediateVar && clearImmediateVar.Name.Lexeme == "clearImmediate"
            && _environment.Get(clearImmediateVar.Name.Lexeme) is null)
        {
            result = CheckClearTimerCall(call, "clearImmediate");
            return true;
        }

        // Handle queueMicrotask(callback)
        if (call.Callee is Expr.Variable queueMicrotaskVar && queueMicrotaskVar.Name.Lexeme == "queueMicrotask"
            && _environment.Get(queueMicrotaskVar.Name.Lexeme) is null)
        {
            if (!call.Arguments.Any(argument => argument is Expr.Spread) && call.Arguments.Count != 1)
                throw new TypeCheckException("queueMicrotask() requires exactly one argument (callback).", tsCode: "TS2554");

            // Reuse checked argument slots so tuple spreads supply their elements.
            // This void callback has no parameter context; retain checked callback facts.
            var argumentTypes = call.Arguments.Select(argument => argument is Expr.Spread spread
                ? CheckExpr(spread.Expression) : CheckExpr(argument)).ToList();
            var callback = new TypeInfo.Function([], TypeInfo.Void.Shared);
            var parameters = new TypeInfo.Tuple([new TypeInfo.TupleElement(callback, TupleElementKind.Required)], 1);
            var signature = new TypeInfo.Function([parameters], TypeInfo.Void.Shared, HasRestParam: true);
            CheckGenericTupleRestCall(call, signature, GenericTupleCallArguments(call, argumentTypes),
                contextualizeCallbacks: false);

            { result = TypeInfo.Void.Shared; return true; } // queueMicrotask returns undefined
        }

        // Handle __objectRest (internal helper for object rest patterns)
        if (call.Callee is Expr.Variable restVar && restVar.Name.Lexeme == "__objectRest")
        {
            foreach (var arg in call.Arguments) CheckExpr(arg);
            { result = TypeInfo.Any.Shared; return true; } // Returns an object with remaining properties
        }

        if (call.Callee is Expr.Variable { Name: { Lexeme: BuiltInNames.ArrayBinding, IsGeneratedTemporary: true } })
        {
            var argumentTypes = call.Arguments.Select(CheckExpr).ToList();
            result = call.Arguments[0] switch
            {
                Expr.Literal { Value: "start" } => NormalizeArrayDestructureSourceType(argumentTypes[2]),
                Expr.Literal { Value: "next" } => CheckExpr(new Expr.GetIndex(call.Arguments[1], call.Arguments[2])),
                Expr.Literal { Value: "rest" } when TryGetIterableElementType(argumentTypes[1], out var elementType)
                    => new TypeInfo.Array(elementType),
                _ => TypeInfo.Any.Shared
            };
            return true;
        }

        // Handle __arrayDestructure (internal helper for array binding patterns, #685).
        // Normalizes the destructuring source so the desugared positional index
        // access types correctly for non-indexable iterables.
        if (call.Callee is Expr.Variable arrDestVar && arrDestVar.Name.Lexeme == BuiltInNames.ArrayDestructure)
        {
            var sourceType = call.Arguments.Count == 1 ? CheckExpr(call.Arguments[0]) : TypeInfo.Any.Shared;
            { result = NormalizeArrayDestructureSourceType(sourceType); return true; }
        }
        result = null!;
        return false;
    }

    /// <summary>
    /// Checks generic-call arguments before inference while deferring the narrow JSX-arrow
    /// implicit-any rule. A second pass supplies the instantiated contextual types.
    /// </summary>
    private List<TypeInfo> CheckGenericInferenceArguments(IReadOnlyList<Expr> arguments)
    {
        _deferGenericJsxArrowImplicitAnyDepth++;
        try
        {
            return arguments.Select(argument => argument is Expr.Spread spread
                ? CheckExpr(spread.Expression)
                : CheckExpr(argument)).ToList();
        }
        finally
        {
            _deferGenericJsxArrowImplicitAnyDepth--;
        }
    }

    /// <summary>
    /// Applies instantiated generic parameter types to arrow functions nested inside fresh
    /// object and array arguments. This is the contextual-typing pass needed by APIs shaped like
    /// <c>&lt;T&gt;(props: Props&lt;T&gt;)</c>, where callbacks coexist with the values that infer T.
    /// </summary>
    private void ContextualizeGenericCallArguments(
        IReadOnlyList<Expr> arguments,
        IReadOnlyList<TypeInfo> parameterTypes,
        IReadOnlyList<TypeInfo>? sourceParameterTypes = null)
    {
        for (int i = 0; i < arguments.Count && i < parameterTypes.Count; i++)
        {
            bool constrained = sourceParameterTypes is not null && i < sourceParameterTypes.Count &&
                sourceParameterTypes[i] is TypeInfo.TypeParameter { Constraint: not null };
            if (constrained) _constrainedCallbackReturnWideningDepth++;
            try { ContextualizeNestedGenericCallback(arguments[i], parameterTypes[i]); }
            finally { if (constrained) _constrainedCallbackReturnWideningDepth--; }
        }
    }

    private List<TypeInfo> RefreshContextualizedGenericArguments(IReadOnlyList<Expr> arguments, IReadOnlyList<TypeInfo> previous)
        => arguments.Select((argument, i) => RefreshContextualizedGenericArgument(argument, previous[i])).ToList();

    private TypeInfo RefreshContextualizedGenericArgument(Expr expression, TypeInfo fallback)
    {
        if (expression is Expr.Grouping grouping) return RefreshContextualizedGenericArgument(grouping.Expression, fallback);
        if (expression is Expr.Spread spread) return RefreshContextualizedGenericArgument(spread.Expression, fallback);
        TypeInfo current = _typeMap.Get(expression) ?? fallback;
        if (expression is Expr.ObjectLiteral literal && current is TypeInfo.Record record)
        {
            var fields = record.Fields.ToDictionary();
            foreach (var property in literal.Properties.Where(property => !property.IsSpread && property.Key is not null &&
                property.Kind is Expr.ObjectPropertyKind.Value or Expr.ObjectPropertyKind.Method))
            {
                string name = GetPropertyKeyNameForTypeCheck(property.Key!);
                if (fields.TryGetValue(name, out var member))
                    fields[name] = RefreshContextualizedGenericArgument(property.Value, member);
            }
            // Accessor bodies have function types, while their fields contain the getter result
            // or setter parameter type. Preserve those value types and all record metadata.
            current = record with { Fields = fields.ToFrozenDictionary() };
            _typeMap.Set(expression, current);
        }
        return current;
    }

    /// <summary>Checks provided arguments after generic substitution and callback contextualization.</summary>
    private void CheckInstantiatedGenericCallArguments(
        Expr.Call call,
        TypeInfo.Function signature,
        IReadOnlyList<TypeInfo> inferenceArgumentTypes,
        bool reportCallbackProperties = true,
        bool enforceArity = false)
    {
        if (enforceArity) CheckNormalizedCallableArity(call, signature, inferenceArgumentTypes);
        int regularCount = signature.ParamTypes.Count - (signature.HasRestParam ? 1 : 0);
        TypeInfo? restElement = signature.HasRestParam && signature.ParamTypes.Count > 0 &&
            signature.ParamTypes[^1] is TypeInfo.Array restArray ? restArray.ElementType : null;
        int parameterIndex = 0;

        for (int i = 0; i < call.Arguments.Count; i++)
        {
            Expr argument = call.Arguments[i];
            if (argument is Expr.Spread spread)
            {
                TypeInfo spreadType = _typeMap.Get(spread.Expression) ?? inferenceArgumentTypes[i];
                if (spreadType is TypeInfo.Tuple tuple && !tuple.HasSpread)
                {
                    foreach (var element in tuple.Elements)
                    {
                        TypeInfo type = element.IsOptional
                            ? new TypeInfo.Union([element.Type, TypeInfo.Undefined.Shared]) : element.Type;
                        CheckElement(type);
                    }
                    if (tuple.RestElementType is null) continue;
                    CheckSpreadElement(tuple.RestElementType);
                }
                else if (spreadType is TypeInfo.Tuple)
                {
                    // Keep variadic tuple matching under its existing inference policy. Its
                    // fixed prefix must not be compared wholesale with the rest element type.
                    return;
                }
                else if (TryGetSpreadElementType(spreadType, out var elementType))
                    CheckSpreadElement(elementType);
                else
                    throw new TypeCheckException(
                        $"Spread argument must be an iterable type (array, iterator, set, map, string, or generator), got '{spreadType}'.",
                        call.Paren.Line, tsCode: "TS2488");

                // Within an array rest parameter every later argument has the same
                // element context, regardless of how many values this spread supplies.
                if (restElement is not null && parameterIndex >= regularCount) continue;
                // Before that boundary an unknown length prevents reliable positional
                // matching. Do not treat its array as one argument.
                return;
            }

            TypeInfo? expected = parameterIndex < regularCount
                ? signature.ParamTypes[parameterIndex] : restElement;
            if (expected is TypeInfo.Tuple tupleTarget && argument is Expr.ArrayLiteral literal)
            {
                // This is the same intentionally contextual, element-wise check used by an
                // ordinary tuple parameter, not a second CheckExpr pass over all arguments.
                CheckArrayLiteralAgainstTuple(literal, tupleTarget, $"argument {i + 1}");
                parameterIndex++;
            }
            else
                CheckElement(_typeMap.Get(argument) ?? inferenceArgumentTypes[i], argument);
        }

        void CheckElement(TypeInfo actual, Expr? expression = null)
        {
            TypeInfo? expected = parameterIndex < regularCount
                ? signature.ParamTypes[parameterIndex] : restElement;
            bool optional = parameterIndex < regularCount && parameterIndex >= signature.MinArity;
            if (expected is not null && !IsArgumentCompatible(expected, actual, optional))
            {
                if (reportCallbackProperties && expression is not null && GetNestedCallbackPropertyError(expression, expected) is { } propertyError)
                    throw propertyError;
                throw new TypeCheckException(
                    $"Argument {parameterIndex + 1} expected type '{expected}' but got '{actual}'.",
                    call.Paren.Line, tsCode: "TS2345");
            }
            parameterIndex++;
        }

        void CheckSpreadElement(TypeInfo actual)
        {
            if (restElement is not null && !IsCompatible(restElement, actual))
                throw new TypeCheckException(
                    $"Spread element type '{actual}' not compatible with rest parameter type '{restElement}'.",
                    call.Paren.Line, tsCode: "TS2345");
        }
    }

    // Callable-object adapters have declaration-owned arity, including zero/any
    // parameters. Count only already-checked slots; ordinary JS functions retain
    // their existing permissive policy and no argument or callback is replayed.
    private void CheckNormalizedCallableArity(Expr.Call call, TypeInfo.Function signature,
        IReadOnlyList<TypeInfo> argumentTypes)
    {
        var slots = GenericTupleCallArguments(call, argumentTypes.ToList());
        int position = 0;
        bool openSpread = false;
        foreach (var slot in slots)
        {
            if (slot.Spread)
            {
                if (!openSpread && (position < signature.MinArity ||
                    !signature.HasRestParam && position >= signature.ParamTypes.Count))
                    throw new TypeCheckException("A spread argument must either have a tuple type or be passed to a rest parameter.",
                        call.Paren.Line, tsCode: "TS2556");
                openSpread = true;
            }
            position++;
        }
        if (!openSpread && (position < signature.MinArity ||
            !signature.HasRestParam && position > signature.ParamTypes.Count))
            throw new TypeCheckException($"Expected {signature.MinArity} to {signature.ParamTypes.Count} arguments but got {position}.",
                call.Paren.Line, tsCode: "TS2554");
    }

    private void ContextualizeNestedGenericCallback(Expr expression, TypeInfo? contextualType)
    {
        switch (expression)
        {
            case Expr.ArrowFunction arrow:
            {
                TypeInfo checkedType = CheckArrowFunction(arrow, contextualType);
                // Void sinks select CLR Action delegates. Preserve the callback's checked
                // parameters so explicit annotations still participate in argument validation.
                if (checkedType is TypeInfo.Function function &&
                    GetContextualFunctionType(contextualType)?.ReturnType is TypeInfo.Void)
                    checkedType = function with { ReturnType = TypeInfo.Void.Shared };
                _typeMap.Set(arrow, checkedType);
                RecordEditorExpressionType(arrow, checkedType);
                return;
            }

            case Expr.Grouping grouping:
                ContextualizeNestedGenericCallback(grouping.Expression, contextualType);
                return;

            case Expr.TypeAssertion assertion:
                ContextualizeNestedGenericCallback(assertion.Expression, contextualType);
                return;

            case Expr.Satisfies satisfies:
                ContextualizeNestedGenericCallback(satisfies.Expression, contextualType);
                return;

            case Expr.Ternary ternary:
                ContextualizeNestedGenericCallback(ternary.ThenBranch, contextualType);
                ContextualizeNestedGenericCallback(ternary.ElseBranch, contextualType);
                return;

            case Expr.ObjectLiteral obj:
                foreach (Expr.Property property in obj.Properties)
                {
                    if (property.IsSpread)
                    {
                        ContextualizeNestedGenericCallback(property.Value, contextualType);
                        continue;
                    }
                    if (property.Kind is not (Expr.ObjectPropertyKind.Value or Expr.ObjectPropertyKind.Method) ||
                        property.Key is null)
                        continue;

                    string memberName = GetPropertyKeyNameForTypeCheck(property.Key);
                    TypeInfo? memberType = GetContextualMemberType(contextualType, memberName);
                    ContextualizeNestedGenericCallback(property.Value, memberType);
                }
                return;

            case Expr.ArrayLiteral array:
                for (int i = 0; i < array.Elements.Count; i++)
                {
                    Expr element = array.Elements[i];
                    if (element is Expr.Spread spread)
                    {
                        ContextualizeNestedGenericCallback(spread.Expression, contextualType);
                        continue;
                    }
                    ContextualizeNestedGenericCallback(
                        element, GetContextualElementType(contextualType, i));
                }
                return;
        }
    }

    private TypeInfo? GetContextualMemberType(TypeInfo? contextualType, string memberName)
    {
        if (contextualType is null) return null;
        if (contextualType is TypeInfo.Union union)
        {
            List<TypeInfo> candidates = union.FlattenedTypes
                .Select(type => GetContextualMemberType(type, memberName))
                .Where(type => type is not null)
                .Cast<TypeInfo>()
                .Distinct(TypeInfoEqualityComparer.Instance)
                .ToList();
            return candidates.Count == 0 ? null : CollapseOrCreateUnion(candidates);
        }
        if (contextualType is TypeInfo.Intersection intersection)
        {
            List<TypeInfo> candidates = intersection.FlattenedTypes
                .Select(type => GetContextualMemberType(type, memberName))
                .Where(type => type is not null)
                .Cast<TypeInfo>()
                .Distinct(TypeInfoEqualityComparer.Instance)
                .ToList();
            return candidates.Count == 0 ? null : CollapseOrCreateUnion(candidates);
        }
        return GetMemberType(contextualType, memberName);
    }

    private TypeInfo? GetContextualElementType(TypeInfo? contextualType, int index)
    {
        return contextualType switch
        {
            TypeInfo.Array array => array.ElementType,
            TypeInfo.Tuple tuple when index < tuple.Elements.Count => tuple.Elements[index].Type,
            TypeInfo.Tuple { RestElementType: { } rest } => rest,
            TypeInfo.Union union => CollapseContextualElementTypes(union.FlattenedTypes, index),
            TypeInfo.Intersection intersection => CollapseContextualElementTypes(intersection.FlattenedTypes, index),
            _ => null,
        };
    }

    private TypeInfo? CollapseContextualElementTypes(IEnumerable<TypeInfo> types, int index)
    {
        List<TypeInfo> candidates = types
            .Select(type => GetContextualElementType(type, index))
            .Where(type => type is not null)
            .Cast<TypeInfo>()
            .Distinct(TypeInfoEqualityComparer.Instance)
            .ToList();
        return candidates.Count == 0 ? null : CollapseOrCreateUnion(candidates);
    }

    private TypeInfo CheckCallableInterfaceCall(
        TypeInfo.Interface itf,
        Expr.Call call)
    {
        if (itf.CallSignatures == null || itf.CallSignatures.Count == 0)
        {
            throw new TypeCheckException($"Interface '{itf.Name}' is not callable.", tsCode: "TS2349");
        }

        return CheckCallSignaturesCall(itf.CallSignatures, $"interface '{itf.Name}'", call.TypeArgs, call.Arguments, call.TypeArgNodes, call);
    }

    /// <summary>
    /// Resolves a call against a set of call signatures (shared by callable interfaces and callable
    /// inline object types). Returns the matching signature's return type.
    /// </summary>
    private TypeInfo CheckCallSignaturesCall(
        List<TypeInfo.CallSignature> callSignatures,
        string calleeDescription,
        List<string>? typeArgs,
        List<Expr> arguments,
        List<TypeNode?>? typeArgNodes = null,
        Expr.Call? sourceCall = null)
    {
        List<TypeInfo> argTypes = callSignatures.Any(signature => signature.IsGeneric)
            ? CheckGenericInferenceArguments(arguments)
            : arguments.Select(CheckExpr).ToList();
        List<TypeInfo.Function> rejectedSignatures = [];

        // Try each call signature
        foreach (var callSig in PrioritizeSpecializedOverloads(callSignatures))
        {
            if (callSig.IsGeneric)
            {
                // Generic call signature - try to instantiate
                var result = TryMatchGenericCallSignature(
                    callSig, typeArgs, argTypes, out var rejected, typeArgNodes, arguments);
                if (result != null)
                    return result;
                if (rejected is not null && typeArgs is { Count: > 0 }) rejectedSignatures.Add(rejected);
            }
            else
            {
                // Non-generic - direct matching
                var signature = new TypeInfo.Function(callSig.ParamTypes, callSig.ReturnType, callSig.MinArity, callSig.HasRestParam);
                if (TryMatchSignature(signature, ContextualFreshCallArguments(arguments, argTypes, signature.ParamTypes, signature.HasRestParam)))
                {
                    ContextualFreshCallArguments(arguments, argTypes, signature.ParamTypes, signature.HasRestParam, publish: true);
                    RecordEditorInvocationSelection(callSig);
                    return callSig.ReturnType;
                }
                rejectedSignatures.Add(signature);
            }
        }

        // A single applicable arity has an assignment context for a written callback
        // property. Multiple failed overloads retain the family-level TS2769 diagnostic.
        if (sourceCall is not null && !arguments.Any(argument => argument is Expr.Spread))
        {
            var slots = GenericTupleCallArguments(sourceCall, argTypes);
            int arityCandidates = callSignatures.Count(signature =>
                (signature.IsGeneric || typeArgs is not { Count: > 0 }) &&
                GenericTupleCallArityCouldMatch(new(signature.ParamTypes, signature.ReturnType,
                    signature.RequiredParams, signature.HasRestParam), slots));
            if (arityCandidates == 1)
                foreach (var signature in rejectedSignatures)
                    if (GenericTupleCallArityCouldMatch(signature, slots) &&
                        GetCallCallbackPropertyError(sourceCall, signature, argTypes) is { } error) throw error;
        }
        throw new TypeCheckException($"No call signature matches the call for {calleeDescription}.", tsCode: "TS2769");
    }

    /// <summary>
    /// Checks a call on a generic interface with call signatures.
    /// </summary>
    private TypeInfo CheckGenericCallableInterfaceCall(
        TypeInfo.GenericInterface gi,
        List<string>? typeArgs,
        List<Expr> arguments,
        List<TypeNode?>? typeArgNodes = null)
    {
        if (gi.CallSignatures == null || gi.CallSignatures.Count == 0)
        {
            throw new TypeCheckException($"Generic interface '{gi.Name}' is not callable.", tsCode: "TS2349");
        }

        // If type args provided, substitute and check
        if (typeArgs != null && typeArgs.Count > 0)
        {
            var instantiatedTypeArgs = typeArgs.Select((_, i) => ResolveTypeArg(typeArgs, typeArgNodes, i)).ToList();
            Dictionary<string, TypeInfo> subs = [];
            for (int i = 0; i < gi.TypeParams.Count && i < instantiatedTypeArgs.Count; i++)
            {
                subs[gi.TypeParams[i].Name] = instantiatedTypeArgs[i];
            }

            List<TypeInfo> argTypes = arguments.Select(CheckExpr).ToList();
            foreach (var callSig in PrioritizeSpecializedOverloads(gi.CallSignatures))
            {
                var substitutedParamTypes = callSig.ParamTypes.Select(p => Substitute(p, subs)).ToList();
                var candidateTypes = ContextualFreshCallArguments(arguments, argTypes, substitutedParamTypes, callSig.HasRestParam);
                if (TryMatchSignature(new TypeInfo.Function(substitutedParamTypes, Substitute(callSig.ReturnType, subs), callSig.MinArity, callSig.HasRestParam), candidateTypes))
                {
                    ContextualFreshCallArguments(arguments, argTypes, substitutedParamTypes, callSig.HasRestParam, publish: true);
                    TypeInfo result = Substitute(callSig.ReturnType, subs);
                    if (_editorInvocationAttempt is { CanPublish: true })
                    {
                        var instantiated = new TypeInfo.Function(substitutedParamTypes,
                            result, callSig.MinArity, callSig.HasRestParam,
                            ParamNames: callSig.ParamNames);
                        RecordEditorInvocationInstantiation(callSig, instantiated);
                        RecordEditorInvocationSelection(callSig, instantiated);
                    }
                    return result;
                }
            }
        }

        throw new TypeCheckException($"No call signature matches the call for generic interface '{gi.Name}'.", tsCode: "TS2769");
    }

    /// <summary>
    /// Tries to match a generic call signature by inferring type arguments.
    /// </summary>
    private TypeInfo? TryMatchGenericCallSignature(
        TypeInfo.CallSignature callSig,
        List<string>? explicitTypeArgs,
        List<TypeInfo> argTypes,
        out TypeInfo.Function? rejectedSignature,
        List<TypeNode?>? explicitTypeArgNodes = null,
        IReadOnlyList<Expr>? arguments = null)
    {
        rejectedSignature = null;
        if (callSig.TypeParams == null || callSig.TypeParams.Count == 0)
            return null;

        Dictionary<string, TypeInfo> inferred = [];

        if (explicitTypeArgs != null && explicitTypeArgs.Count > 0)
        {
            // Use explicit type arguments
            for (int i = 0; i < callSig.TypeParams.Count && i < explicitTypeArgs.Count; i++)
            {
                inferred[callSig.TypeParams[i].Name] = ResolveTypeArg(explicitTypeArgs, explicitTypeArgNodes, i);
            }
        }
        else
        {
            var inferenceTypes = arguments is null ? argTypes :
                ContextualFreshCallArguments(arguments, argTypes, callSig.ParamTypes, callSig.HasRestParam);
            // Try to infer from argument types
            for (int i = 0; i < callSig.ParamTypes.Count && i < argTypes.Count; i++)
            {
                TypeInfo inferenceType = arguments is not null && i < arguments.Count
                    ? PrepareFreshCallArgumentForInference(
                        callSig.ParamTypes[i], arguments[i], inferenceTypes[i])
                    : inferenceTypes[i];
                InferFromType(callSig.ParamTypes[i], inferenceType, inferred);
            }
        }

        // Check if all type parameters were inferred
        foreach (var tp in callSig.TypeParams)
        {
            if (!inferred.ContainsKey(tp.Name))
            {
                if (tp.Default != null)
                    inferred[tp.Name] = tp.Default;
                else
                    // TypeScript permits calls where a type parameter has no inference
                    // candidate (for example `<T>(value?: T)` invoked with no arguments).
                    // The unresolved parameter is instantiated as unknown rather than making
                    // an otherwise arity-compatible signature inapplicable.
                    inferred[tp.Name] = TypeInfo.Unknown.Shared;
            }
        }

        // Substitute and check argument compatibility
        var substitutedParamTypes = callSig.ParamTypes.Select(p => Substitute(p, inferred)).ToList();
        TypeInfo matchedReturn = Substitute(callSig.ReturnType, inferred);
        TypeInfo.Function? editorSignature = null;
        if (_editorInvocationAttempt is { CanPublish: true })
        {
            editorSignature = new(substitutedParamTypes, matchedReturn,
                callSig.MinArity, callSig.HasRestParam, ParamNames: callSig.ParamNames);
            RecordEditorInvocationInstantiation(callSig, editorSignature);
        }
        var checkedSignature = new TypeInfo.Function(substitutedParamTypes, matchedReturn, callSig.MinArity, callSig.HasRestParam);
        var checkedTypes = arguments is null ? argTypes :
            ContextualFreshCallArguments(arguments, argTypes, substitutedParamTypes, callSig.HasRestParam);
        if (!TryMatchSignature(checkedSignature, checkedTypes))
        {
            rejectedSignature = checkedSignature;
            return null;
        }

        if (arguments is not null)
        {
            ContextualFreshCallArguments(arguments, argTypes, substitutedParamTypes, callSig.HasRestParam, publish: true);
            ContextualizeGenericCallArguments(arguments, substitutedParamTypes);
        }

        TypeInfo result = Substitute(callSig.ReturnType, inferred);
        if (editorSignature is not null)
        {
            editorSignature = editorSignature with { ReturnType = result };
            RecordEditorInvocationInstantiation(callSig, editorSignature);
            RecordEditorInvocationSelection(callSig, editorSignature);
        }
        return result;
    }

    /// <summary>
    /// Checks if constructor arguments match a constructor signature.
    /// </summary>
    private bool TryMatchConstructorArgs(List<TypeInfo> argTypes, List<TypeInfo> paramTypes, int minArity, bool hasRestParam)
    {
        if (argTypes.Count < minArity)
            return false;
        if (!hasRestParam && argTypes.Count > paramTypes.Count)
            return false;

        int regularParamCount = hasRestParam ? paramTypes.Count - 1 : paramTypes.Count;

        for (int i = 0; i < argTypes.Count && i < regularParamCount; i++)
        {
            if (!IsCompatible(paramTypes[i], argTypes[i]))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Resolve an overloaded function call by finding the best matching signature.
    /// </summary>
    /// <summary>
    /// True when every argument SUBTYPE-matches its parameter — the stricter first-pass relation
    /// of tsc's two-pass overload resolution: identical to assignability except that an
    /// <c>any</c> argument only subtype-matches an <c>any</c>/<c>unknown</c> parameter.
    /// </summary>
    private static bool ArgsSubtypeMatch(TypeInfo.Function signature, List<TypeInfo> argTypes)
    {
        for (int i = 0; i < argTypes.Count && i < signature.ParamTypes.Count; i++)
        {
            if (argTypes[i] is TypeInfo.Any &&
                signature.ParamTypes[i] is not (TypeInfo.Any or TypeInfo.Unknown))
            {
                return false;
            }
        }
        return true;
    }

    private TypeInfo ResolveOverloadedCall(Expr.Call call, TypeInfo.OverloadedFunction overloadedFunc)
    {
        if (overloadedFunc.Signatures.Any(HasTupleRestParameter))
            return ResolveMixedOverloadedCall(call, new TypeInfo.OverloadSet(overloadedFunc.Signatures.Cast<TypeInfo>().ToList()));

        // Collect argument types
        List<TypeInfo> argTypes = [];
        foreach (var arg in call.Arguments)
        {
            if (arg is Expr.Spread spread)
            {
                argTypes.Add(CheckExpr(spread.Expression));
            }
            else
            {
                argTypes.Add(CheckExpr(arg));
            }
        }

        // Find matching signatures
        List<TypeInfo.Function> matchingSignatures = [];


        foreach (var signature in PrioritizeSpecializedOverloads(overloadedFunc.Signatures))
        {
            var candidateTypes = ContextualFreshCallArguments(call.Arguments, argTypes, signature.ParamTypes, signature.HasRestParam);
            if (MatchFixedOverloadSpread(call, signature, candidateTypes) ?? TryMatchSignature(signature, candidateTypes))
            {
                matchingSignatures.Add(signature);
            }
        }

        if (matchingSignatures.Count == 0)
        {
            string argTypesStr = string.Join(", ", argTypes);
            throw new TypeCheckException($"No overload matches call with arguments ({argTypesStr}).",
                line: call.Callee is Expr.Super { Method: null } ? call.Paren.Line : null, tsCode: "TS2769");
        }

        // tsc resolves overloads in two passes: SUBTYPE matching first, then assignability. The
        // practical difference here: an `any` argument is assignable to every parameter but is a
        // subtype only of any/unknown — so `foo(a)` with `a: any` picks a later `(x: any)`
        // overload over an earlier `(x: number)` one.
        var subtypeMatches = matchingSignatures.Where(sig =>
            MatchFixedOverloadSpread(call, sig, argTypes, subtype: true) ?? ArgsSubtypeMatch(sig, argTypes)).ToList();
        if (subtypeMatches.Count > 0)
        {
            matchingSignatures = subtypeMatches;
        }

        // tsc takes the FIRST matching overload in declaration order (that's why overloads are
        // conventionally ordered most-specific first) — `foo16(e)` against `(x: Object)` then
        // `(x: E)` resolves to Object, not the more specific E.
        TypeInfo.Function bestMatch = matchingSignatures[0];

        if (!PublishFixedOverloadSpread(call, bestMatch, argTypes))
            ContextualFreshCallArguments(call.Arguments, argTypes, bestMatch.ParamTypes, bestMatch.HasRestParam, publish: true);
        RecordEditorInvocationSelection(bestMatch);
        return bestMatch.ReturnType;
    }

    /// <summary>
    /// Resolve a generic overloaded function call by inferring type arguments and finding the best matching signature.
    /// </summary>
    private TypeInfo ResolveGenericOverloadedCall(Expr.Call call, TypeInfo.GenericOverloadedFunction genericOverloadedFunc)
    {
        // Collect argument types
        List<TypeInfo> argTypes = CheckGenericInferenceArguments(call.Arguments);

        // Infer and instantiate each overload independently. The implementation signature is
        // intentionally broad (`any`, rest args) and is not an inference source; using it once
        // for the entire group loses literal key arguments and rejects otherwise-valid overloads.
        List<TypeInfo.Function> matchingSignatures = [];
        Dictionary<TypeInfo.Function, (TypeInfo.GenericFunction Generic, TypeInfo.Function Original)> tupleCandidates =
            new(ReferenceEqualityComparer.Instance);
        List<TypeCheckException> tupleFailures = [];
        List<TypeCheckException> propertyFailures = [];
        var tupleArityArguments = !call.Arguments.Any(argument => argument is Expr.Spread) || genericOverloadedFunc.Signatures.Any(signature =>
            signature.HasRestParam && signature.ParamTypes.LastOrDefault() is TypeInfo.Tuple)
                ? GenericTupleCallArguments(call, argTypes) : null;
        int arityCandidates = tupleArityArguments is null ? 0 : genericOverloadedFunc.Signatures.Count(signature =>
            GenericTupleCallArityCouldMatch(signature, tupleArityArguments));

        foreach (var signature in PrioritizeSpecializedOverloads(genericOverloadedFunc.Signatures))
        {
            TypeInfo.Function instantiatedSig;
            bool validatingTuple = false;
            try
            {
                var candidate = new TypeInfo.GenericFunction(
                    genericOverloadedFunc.TypeParams,
                    signature.ParamTypes,
                    signature.ReturnType,
                    signature.RequiredParams,
                    signature.HasRestParam,
                    signature.ThisType);
                CopyOverloadPriority(signature, candidate);
                var candidateTypes = call.TypeArgs is { Count: > 0 } ? argTypes :
                    ContextualFreshCallArguments(call.Arguments, argTypes, candidate.ParamTypes, candidate.HasRestParam);
                var tupleArguments = candidate.HasRestParam && candidate.ParamTypes.LastOrDefault() is TypeInfo.Tuple
                    ? GenericTupleCallArguments(call, candidateTypes) : null;
                List<TypeInfo> typeArgs = call.TypeArgs is { Count: > 0 }
                    ? call.TypeArgs.Select((_, i) => ResolveTypeArg(call.TypeArgs, call.TypeArgNodes, i)).ToList()
                    : InferTypeArguments(
                        candidate,
                        tupleArguments is null
                            ? PrepareOverloadInferenceArguments(call, candidate, candidateTypes)
                            : PrepareGenericTupleInferenceArguments(candidate, tupleArguments),
                        tupleRestArguments: tupleArguments is null ? null : GenericTupleCallType(
                            tupleArguments.Skip(candidate.ParamTypes.Count - 1), (TypeInfo.Tuple)candidate.ParamTypes[^1]));
                instantiatedSig = (TypeInfo.Function)InstantiateGenericFunction(candidate, typeArgs);
                RecordEditorInvocationInstantiation(signature, instantiatedSig);
                if (tupleArguments is not null)
                {
                    validatingTuple = true;
                    CheckGenericTupleRestCall(call, instantiatedSig, GenericTupleCallArguments(call,
                        ContextualFreshCallArguments(call.Arguments, argTypes, instantiatedSig.ParamTypes, instantiatedSig.HasRestParam)), contextualizeCallbacks: false,
                        reportCallbackProperties: call.TypeArgs is { Count: > 0 }, preferArgumentTypes: true);
                    tupleCandidates[instantiatedSig] = (candidate, signature);
                    matchingSignatures.Add(instantiatedSig);
                    continue;
                }
            }
            catch (TypeCheckException error)
            {
                if (validatingTuple && error.Diagnostic.TsCode != "TS2554") tupleFailures.Add(error);
                continue;
            }

            var instantiatedTypes = ContextualFreshCallArguments(call.Arguments, argTypes, instantiatedSig.ParamTypes, instantiatedSig.HasRestParam);
            if (MatchFixedOverloadSpread(call, instantiatedSig, instantiatedTypes) ??
                (TryMatchSignature(instantiatedSig, instantiatedTypes) ||
                 TryMatchSpreadSignature(instantiatedSig, instantiatedTypes, call.Arguments)))
            {
                matchingSignatures.Add(instantiatedSig);
            }
            else if (call.TypeArgs is { Count: > 0 } && tupleArityArguments is not null &&
                GenericTupleCallArityCouldMatch(instantiatedSig, tupleArityArguments) &&
                GetCallCallbackPropertyError(call, instantiatedSig, argTypes) is { } propertyError)
                propertyFailures.Add(propertyError);
        }

        if (matchingSignatures.Count == 0)
        {
            if (tupleFailures.Count == 1 && arityCandidates == 1) throw tupleFailures[0];
            if (propertyFailures.Count == 1 && arityCandidates == 1) throw propertyFailures[0];
            string argTypesStr = string.Join(", ", argTypes);
            throw new TypeCheckException($"No overload matches call with arguments ({argTypesStr}).", tsCode: "TS2769");
        }

        // tsc resolves overloads in two passes: SUBTYPE matching first, then assignability. The
        // practical difference here: an `any` argument is assignable to every parameter but is a
        // subtype only of any/unknown — so `foo(a)` with `a: any` picks a later `(x: any)`
        // overload over an earlier `(x: number)` one.
        var subtypeMatches = matchingSignatures.Where(sig =>
            MatchFixedOverloadSpread(call, sig, argTypes, subtype: true) ?? ArgsSubtypeMatch(sig, argTypes)).ToList();
        if (subtypeMatches.Count > 0)
        {
            matchingSignatures = subtypeMatches;
        }

        // tsc takes the FIRST matching overload in declaration order (that's why overloads are
        // conventionally ordered most-specific first) — `foo16(e)` against `(x: Object)` then
        // `(x: E)` resolves to Object, not the more specific E.
        TypeInfo.Function bestMatch = matchingSignatures[0];

        bool fixedSpread = PublishFixedOverloadSpread(call, bestMatch, argTypes);
        if (!fixedSpread)
            argTypes = ContextualFreshCallArguments(call.Arguments, argTypes, bestMatch.ParamTypes, bestMatch.HasRestParam, publish: true);

        // Ambient generic declarations can be collected once during the preparatory module pass
        // and again during the authoritative pass, which represents the same declaration as a
        // GenericOverloadedFunction. Fresh object literals still receive the ordinary excess-
        // property check against the selected instantiated signature.
        for (int i = 0; !fixedSpread && i < call.Arguments.Count && i < bestMatch.ParamTypes.Count; i++)
        {
            if (call.Arguments[i] is Expr.ObjectLiteral && argTypes[i] is TypeInfo.Record freshRecord
                && HasNamedSymbolMembers(bestMatch.ParamTypes[i]))
                CheckExcessProperties(freshRecord, bestMatch.ParamTypes[i], call.Arguments[i]);
        }

        if (tupleCandidates.TryGetValue(bestMatch, out var tupleCandidate))
        {
            bestMatch = CompleteGenericTupleRestCall(call, tupleCandidate.Generic, bestMatch, argTypes);
            RecordEditorInvocationInstantiation(tupleCandidate.Original, bestMatch);
            RecordEditorInvocationSelection(tupleCandidate.Original, bestMatch);
            return bestMatch.ReturnType;
        }
        if (!fixedSpread) ContextualizeGenericCallArguments(call.Arguments, bestMatch.ParamTypes);

        RecordEditorInvocationSelection(bestMatch);
        return bestMatch.ReturnType;
    }

    private static bool HasNamedSymbolMembers(TypeInfo type) => type switch
    {
        TypeInfo.Interface iface => iface.GetAllMembers().Any(member => member.Key.StartsWith("@@", StringComparison.Ordinal)),
        TypeInfo.Record record => record.Fields.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)),
        TypeInfo.Instance instance => HasNamedSymbolMembers(instance.ResolvedClassType),
        TypeInfo.Class cls =>
            cls.FieldTypes.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            cls.Methods.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            cls.Getters.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            cls.Setters.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            (cls.Superclass != null && HasNamedSymbolMembers(cls.Superclass)),
        TypeInfo.MutableClass mutable =>
            mutable.FieldTypes.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            mutable.Methods.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            mutable.Getters.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            mutable.Setters.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            (mutable.Superclass != null && HasNamedSymbolMembers(mutable.Superclass)),
        TypeInfo.GenericClass genericClass =>
            genericClass.FieldTypes.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            genericClass.Methods.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            genericClass.Getters.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            genericClass.Setters.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            (genericClass.Superclass != null && HasNamedSymbolMembers(genericClass.Superclass)),
        TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericInterface genericInterface } =>
            genericInterface.Members.Keys.Any(key => key.StartsWith("@@", StringComparison.Ordinal)) ||
            (genericInterface.Extends?.Any(parent => parent.GetAllMembers()
                .Any(member => member.Key.StartsWith("@@", StringComparison.Ordinal))) ?? false),
        _ => false,
    };

    private TypeInfo ResolveMixedOverloadedCall(Expr.Call call, TypeInfo.OverloadSet overloadSet,
        IReadOnlyDictionary<TypeInfo, TypeInfo>? originalSignatures = null)
    {
        TypeInfo Original(TypeInfo candidate) => originalSignatures?.GetValueOrDefault(candidate) ?? candidate;
        bool hasTupleRest = overloadSet.Signatures.Any(candidate => candidate switch
        {
            TypeInfo.Function function => HasTupleRestParameter(function),
            TypeInfo.GenericFunction generic => generic.HasRestParam && generic.ParamTypes.LastOrDefault() is TypeInfo.Tuple,
            _ => false
        });
        List<TypeInfo> argTypes = hasTupleRest ? CheckGenericInferenceArguments(call.Arguments) : call.Arguments.Select(arg =>
            arg is Expr.Spread spread ? CheckExpr(spread.Expression) : CheckExpr(arg)).ToList();
        List<TypeInfo.Function> matches = [];
        HashSet<TypeInfo.Function> genericMatches = new(ReferenceEqualityComparer.Instance);
        Dictionary<TypeInfo.Function, TypeInfo.GenericFunction> tupleCandidates = new(ReferenceEqualityComparer.Instance);
        List<TypeCheckException> tupleFailures = [];
        List<TypeCheckException> propertyFailures = [];
        var tupleArityArguments = hasTupleRest || !call.Arguments.Any(argument => argument is Expr.Spread)
            ? GenericTupleCallArguments(call, argTypes) : null;
        int arityCandidates = 0;
        if (tupleArityArguments is not null)
            foreach (var candidate in overloadSet.Signatures)
            {
                TypeInfo.Function? signature = candidate switch
                {
                    TypeInfo.Function function when call.TypeArgs is not { Count: > 0 } => function,
                    TypeInfo.GenericFunction generic => new(generic.ParamTypes, generic.ReturnType, generic.RequiredParams, generic.HasRestParam),
                    _ => null
                };
                if (signature is not null && GenericTupleCallArityCouldMatch(signature, tupleArityArguments)) arityCandidates++;
            }

        foreach (TypeInfo candidate in PrioritizeSpecializedOverloads(overloadSet.Signatures))
        {
            TypeInfo.Function? signature;
            bool validatingTuple = false;
            try
            {
                signature = candidate switch
                {
                    TypeInfo.Function function when call.TypeArgs is not { Count: > 0 } => function,
                    TypeInfo.GenericFunction generic => InstantiateMixedOverload(generic, call, argTypes),
                    _ => null,
                };
                if (signature is not null) RecordEditorInvocationInstantiation(Original(candidate), signature);
                if (signature is not null && candidate is TypeInfo.GenericFunction) genericMatches.Add(signature);
                if (signature is not null && HasTupleRestParameter(signature))
                {
                    validatingTuple = true;
                    CheckGenericTupleRestCall(call, signature, GenericTupleCallArguments(call,
                        ContextualFreshCallArguments(call.Arguments, argTypes, signature.ParamTypes, signature.HasRestParam)), contextualizeCallbacks: false,
                        reportCallbackProperties: candidate is not TypeInfo.GenericFunction || call.TypeArgs is { Count: > 0 }, preferArgumentTypes: true);
                    if (candidate is TypeInfo.GenericFunction tupleGeneric) tupleCandidates[signature] = tupleGeneric;
                    matches.Add(signature);
                    continue;
                }
            }
            catch (TypeCheckException error)
            {
                if (validatingTuple && error.Diagnostic.TsCode != "TS2554") tupleFailures.Add(error);
                // A failed generic candidate does not invalidate later overloads.
                continue;
            }

            if (signature is not null) RecordEditorInvocationInstantiation(Original(candidate), signature);
            var candidateTypes = signature is null ? argTypes :
                ContextualFreshCallArguments(call.Arguments, argTypes, signature.ParamTypes, signature.HasRestParam);
            if (signature is not null && (MatchFixedOverloadSpread(call, signature, candidateTypes) ??
                (TryMatchSignature(signature, candidateTypes) ||
                 TryMatchSpreadSignature(signature, candidateTypes, call.Arguments))))
            {
                matches.Add(signature);
            }
            else if (signature is not null && (candidate is not TypeInfo.GenericFunction || call.TypeArgs is { Count: > 0 }) &&
                tupleArityArguments is not null && GenericTupleCallArityCouldMatch(signature, tupleArityArguments) &&
                GetCallCallbackPropertyError(call, signature, argTypes) is { } propertyError)
                propertyFailures.Add(propertyError);
        }

        if (matches.Count == 0)
        {
            if (tupleFailures.Count == 1 && arityCandidates == 1) throw tupleFailures[0];
            if (propertyFailures.Count == 1 && arityCandidates == 1) throw propertyFailures[0];
            string rendered = string.Join(", ", argTypes);
            throw new TypeCheckException(
                $"No overload matches call with arguments ({rendered}).", tsCode: "TS2769");
        }

        var subtypeMatches = matches.Where(sig => HasTupleRestParameter(sig)
            ? TupleRestArgsSubtypeMatch(call, sig,
                ContextualFreshCallArguments(call.Arguments, argTypes, sig.ParamTypes, sig.HasRestParam))
            : MatchFixedOverloadSpread(call, sig, argTypes, subtype: true) ?? ArgsSubtypeMatch(sig, argTypes)).ToList();
        TypeInfo.Function bestMatch = subtypeMatches.Count > 0 ? subtypeMatches[0] : matches[0];
        bool fixedSpread = PublishFixedOverloadSpread(call, bestMatch, argTypes);
        if (!fixedSpread)
            argTypes = ContextualFreshCallArguments(call.Arguments, argTypes, bestMatch.ParamTypes, bestMatch.HasRestParam, publish: true);
        if (tupleCandidates.TryGetValue(bestMatch, out var tupleCandidate))
        {
            bestMatch = CompleteGenericTupleRestCall(call, tupleCandidate, bestMatch, argTypes);
            RecordEditorInvocationInstantiation(Original(tupleCandidate), bestMatch);
            RecordEditorInvocationSelection(Original(tupleCandidate), bestMatch);
            return bestMatch.ReturnType;
        }
        if (HasTupleRestParameter(bestMatch))
        {
            CheckGenericTupleRestCall(call, bestMatch, GenericTupleCallArguments(call, argTypes));
            ContextualFreshCallArguments(call.Arguments,
                RefreshContextualizedGenericArguments(call.Arguments, argTypes), bestMatch.ParamTypes, bestMatch.HasRestParam, publish: true);
            InvalidateTupleCallArgumentNarrowings(call.Arguments);
        }
        else if (hasTupleRest || originalSignatures is not null)
        {
            if (!fixedSpread) ContextualizeGenericCallArguments(call.Arguments, bestMatch.ParamTypes);
            argTypes = RefreshContextualizedGenericArguments(call.Arguments, argTypes);
            if (!fixedSpread)
                argTypes = ContextualFreshCallArguments(call.Arguments, argTypes, bestMatch.ParamTypes, bestMatch.HasRestParam, publish: true);
            CheckInstantiatedGenericCallArguments(call, bestMatch, argTypes,
                reportCallbackProperties: !genericMatches.Contains(bestMatch) || call.TypeArgs is { Count: > 0 });
        }
        RecordEditorInvocationSelection(bestMatch);
        return bestMatch.ReturnType;
    }

    private TypeInfo.Function InstantiateMixedOverload(
        TypeInfo.GenericFunction generic,
        Expr.Call call,
        List<TypeInfo> argTypes)
    {
        if (call.TypeArgs is not { Count: > 0 })
            argTypes = ContextualFreshCallArguments(call.Arguments, argTypes, generic.ParamTypes, generic.HasRestParam);
        var tupleArguments = generic.HasRestParam && generic.ParamTypes.LastOrDefault() is TypeInfo.Tuple
            ? GenericTupleCallArguments(call, argTypes) : null;
        List<TypeInfo> typeArgs = call.TypeArgs is { Count: > 0 }
            ? call.TypeArgs.Select((_, i) => ResolveTypeArg(call.TypeArgs, call.TypeArgNodes, i)).ToList()
            : InferTypeArguments(
                generic,
                tupleArguments is null
                    ? PrepareOverloadInferenceArguments(call, generic, argTypes)
                    : PrepareGenericTupleInferenceArguments(generic, tupleArguments),
                tupleRestArguments: tupleArguments is null ? null : GenericTupleCallType(
                    tupleArguments.Skip(generic.ParamTypes.Count - 1), (TypeInfo.Tuple)generic.ParamTypes[^1]));
        return (TypeInfo.Function)InstantiateGenericFunction(generic, typeArgs);
    }

    private List<TypeInfo> PrepareFreshCallArgumentsForInference(
        TypeInfo.GenericFunction signature,
        IReadOnlyList<Expr> arguments,
        List<TypeInfo> argumentTypes)
    {
        var parameterTypes = signature.ParamTypes;
        bool widenRest = signature.HasRestParam && parameterTypes.LastOrDefault() is
            TypeInfo.TypeParameter { IsConst: false, Constraint: TypeInfo.Array { ElementType: TypeInfo.Any or TypeInfo.Unknown } };
        var prepared = new List<TypeInfo>(argumentTypes.Count);
        for (int i = 0; i < argumentTypes.Count; i++)
        {
            if (i < arguments.Count && arguments[i] is Expr.Spread)
            {
                switch (argumentTypes[i])
                {
                    case TypeInfo.Tuple { HasSpread: false } tuple:
                        prepared.AddRange(tuple.Elements.Select(element => element.IsOptional
                            ? CreateUnion(element.Type, TypeInfo.Undefined.Shared) : element.Type));
                        if (tuple.RestElementType is not null) prepared.Add(tuple.RestElementType);
                        continue;
                    case TypeInfo.Array array:
                        prepared.Add(array.ElementType);
                        continue;
                }
            }
            if (widenRest && i >= parameterTypes.Count - 1 && i < arguments.Count)
            {
                // Mutable inferred rest tuples widen fresh values. Source assertions,
                // literal annotations and const type parameters retain their facts.
                prepared.Add(WidenClassFieldInitializerType(arguments[i], argumentTypes[i]));
                continue;
            }
            prepared.Add(i < parameterTypes.Count && i < arguments.Count
                ? PrepareFreshCallArgumentForInference(
                    parameterTypes[i], arguments[i], argumentTypes[i])
                : argumentTypes[i]);
        }
        return prepared;
    }

    private TypeInfo PrepareFreshCallArgumentForInference(
        TypeInfo parameterType,
        Expr argument,
        TypeInfo argumentType)
    {
        // A plain generic parameter preserves a top-level primitive literal, but a fresh mutable
        // object literal widens its member literals (`useRef({ alive: true })` infers boolean).
        // Const type parameters and `as const` records retain their literal members.
        return parameterType is TypeInfo.TypeParameter { IsConst: false, Constraint: null } &&
               UnwrapTransparentForWidening(argument) is Expr.ObjectLiteral &&
               argumentType is TypeInfo.Record { IsReadonly: false }
            ? WidenLiteralType(argumentType)
            : argumentType;
    }

    /// <summary>
    /// Check if a signature matches the given argument types.
    /// </summary>
    private bool TryMatchSignature(TypeInfo.Function signature, List<TypeInfo> argTypes)
    {
        // Check argument count
        if (argTypes.Count < signature.MinArity)
            return false;

        if (!signature.HasRestParam && argTypes.Count > signature.ParamTypes.Count)
            return false;

        // Check each argument type
        int regularParamCount = signature.HasRestParam ? signature.ParamTypes.Count - 1 : signature.ParamTypes.Count;

        for (int i = 0; i < argTypes.Count; i++)
        {
            TypeInfo expectedType;
            if (i < regularParamCount)
            {
                expectedType = signature.ParamTypes[i];
            }
            else if (signature.HasRestParam && signature.ParamTypes.Count > 0)
            {
                // Rest parameter - check against element type
                var restType = signature.ParamTypes[^1];
                if (restType is TypeInfo.Array arrType)
                {
                    expectedType = arrType.ElementType;
                }
                else
                {
                    expectedType = TypeInfo.Any.Shared;
                }
            }
            else
            {
                break; // No more parameters to check
            }

            bool optional = i < regularParamCount && i >= signature.MinArity;
            if (!IsArgumentCompatible(expectedType, argTypes[i], optional))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Matches the common spread-to-rest form after expression checking has represented the
    /// spread operand as one Array/Tuple argument. Ordinary matching deliberately sees argument
    /// positions only; this companion uses the AST to compare every spread element with the rest
    /// element type (`fn(...xs)` where fn has `...args: T[]`).
    /// </summary>
    private bool TryMatchSpreadSignature(
        TypeInfo.Function signature,
        List<TypeInfo> argTypes,
        List<Expr> arguments)
    {
        if (!signature.HasRestParam || !arguments.Any(argument => argument is Expr.Spread) ||
            signature.ParamTypes.Count == 0)
            return false;

        int regularCount = signature.ParamTypes.Count - 1;
        TypeInfo restType = signature.ParamTypes[^1] is TypeInfo.Array restArray
            ? restArray.ElementType
            : signature.ParamTypes[^1];

        for (int i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] is Expr.Spread)
            {
                TypeInfo spreadType = argTypes[i];
                IEnumerable<TypeInfo> elements = spreadType switch
                {
                    TypeInfo.Array array => [array.ElementType],
                    TypeInfo.Tuple tuple => tuple.ElementTypes,
                    TypeInfo.Any => [TypeInfo.Any.Shared],
                    _ => [],
                };
                if (!elements.Any() || elements.Any(element => !IsCompatible(restType, element)))
                    return false;
                continue;
            }

            TypeInfo expected = i < regularCount ? signature.ParamTypes[i] : restType;
            if (!IsCompatible(expected, argTypes[i]))
                return false;
        }

        return arguments.Take(regularCount).Count(argument => argument is not Expr.Spread) >= signature.MinArity;
    }

    private TypeInfo CheckClearTimerCall(Expr.Call call, string functionName)
    {
        if (call.Arguments.Count > 1)
        {
            throw new TypeCheckException($"{functionName}() accepts at most one argument.", tsCode: "TS2554");
        }

        if (call.Arguments.Count == 1)
        {
            var handleType = CheckExpr(call.Arguments[0]);
            if (handleType is not TypeInfo.Timeout &&
                handleType is not TypeInfo.Null &&
                handleType is not TypeInfo.Undefined &&
                handleType is not TypeInfo.Any)
            {
                if (handleType is TypeInfo.Union union)
                {
                    bool hasTimeout = union.FlattenedTypes.Any(t => t is TypeInfo.Timeout);
                    if (!hasTimeout)
                    {
                        throw new TypeCheckException($"{functionName}() argument must be a Timeout, got '{handleType}'.", tsCode: "TS2345");
                    }
                }
                else
                {
                    throw new TypeCheckException($"{functionName}() argument must be a Timeout, got '{handleType}'.", tsCode: "TS2345");
                }
            }
        }

        return TypeInfo.Void.Shared;
    }
}
