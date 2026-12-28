using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Instance method routing and dispatch for the IL emitter.
/// </summary>
public partial class ILEmitter
{
    protected override bool TryEmitDiscardedExpression(Expr expression)
    {
        // A private companion owns its argument slots. Updating one preserves
        // the value seen by all subsequent flattened reads in this invocation.
        if (expression is Expr.SetIndex update &&
            _ctx.FlattenedNumericRestParameter is { Writes: { } writes } rest &&
            writes.TryGetValue(update, out int slot))
        {
            EmitExpressionAsDouble(update.Value);
            IL.Emit(OpCodes.Starg, rest.FirstArgumentIndex + slot);
            SetStackUnknown();
            return true;
        }
        if (expression is Expr.Call { Arguments: [Expr.ObjectLiteral literal] } && TryEmitProjectedRecordPush(literal))
            return true;
        if (expression is Expr.Call push && TryEmitRetainedRecordPush(push))
            return true;
        if (TryEmitPromiseArrayClear(expression))
            return true;
        // The public wrapper has checked all fields read by this numeric-only
        // body. A discarded store needs no temporary receiver or result slot.
        if (expression is Expr.Set { Object: Expr.This } set
            && _ctx.GuardedNumericFields?.Contains(set.Name.Lexeme) == true
            && _ctx.ClassRegistry!.TryGetPrimitiveGuestField(_ctx.CurrentClassName!, set.Name.Lexeme, out var field))
        {
            IL.Emit(OpCodes.Ldarg_0);
            EmitExpressionAsDouble(set.Value);
            if (field.DeclaringType == _ctx.EmittingTypeBuilder)
                IL.Emit(OpCodes.Stfld, field.BackingField);
            else
                IL.Emit(OpCodes.Call, _ctx.ClassRegistry.GuardedStore(field));
            SetStackUnknown();
            return true;
        }

        if (expression is Expr.Call
            {
                Optional: false, Arguments.Count: 0,
                Callee: Expr.Get { Optional: false, Name.Lexeme: "shift", Object: Expr.Variable shifted }
            }
            && _ctx.TryGetPromotedQueueLocal(shifted.Name.Lexeme) is { Queue.ShiftNumber: { } shift } numericQueue)
        {
            IL.Emit(OpCodes.Ldloc, numericQueue.Local);
            IL.Emit(OpCodes.Call, shift);
            IL.Emit(OpCodes.Pop);
            SetStackUnknown();
            return true;
        }
        if ((expression is Expr.Call { Callee: Expr.Get { Object: Expr.Variable queueCall } }
                && _ctx.TryGetPromotedQueueLocal(queueCall.Name.Lexeme) != null)
            || (expression is Expr.SetIndex { Object: Expr.Variable queueWrite }
                && _ctx.TryGetPromotedQueueLocal(queueWrite.Name.Lexeme) != null))
        {
            // Do not route the private queue through $Array/List-only shortcuts.
            EmitExpression(expression);
            IL.Emit(OpCodes.Pop);
            SetStackUnknown();
            return true;
        }
        // Shared-counter loops almost always discard Atomics.add's old-value result. When the
        // receiver is statically Int32/Uint32, keep all three operands unboxed and call the
        // Interlocked-backed helper directly; manufacturing a boxed double solely to pop it was
        // a dominant per-increment cost in compiled worker contention benchmarks.
        if (GetDiscardedAtomicAdd(expression) is { } atomic)
        {
            EmitExpression(atomic.Receiver);
            IL.Emit(OpCodes.Castclass, _ctx.Runtime!.TypedArrays.RequireImplementation().BaseType);
            EmitExpressionAsDouble(atomic.Index);
            IL.Emit(OpCodes.Conv_I4);
            if (atomic.Value is Expr.Literal { Value: 1.0 })
            {
                IL.Emit(OpCodes.Call, _ctx.Runtime.RequireAtomics().IncrementInt32Discarded);
            }
            else
            {
                EmitExpressionAsDouble(atomic.Value);
                IL.Emit(atomic.Unsigned ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Call, _ctx.Runtime.RequireAtomics().AddInt32);
                IL.Emit(OpCodes.Pop);
            }
            SetStackUnknown();
            return true;
        }

        // Numeric Map.set returns its receiver in JavaScript, but promotion only
        // admits statement-position calls. Emit Dictionary.set_Item directly and
        // leave the evaluation stack empty instead of manufacturing a receiver
        // value solely for the statement emitter to pop.
        if (expression is Expr.Call
            {
                Optional: false,
                Callee: Expr.Get
                {
                    Optional: false,
                    Object: Expr.Variable receiver,
                    Name.Lexeme: "set"
                },
                Arguments: [var key, var value]
            }
            && _ctx.TryGetPromotedNumericMapLocal(receiver.Name.Lexeme) is { } numericMap)
        {
            IL.Emit(OpCodes.Ldloc, numericMap);
            EmitExpressionAsDouble(key);
            EmitExpressionAsDouble(value);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(
                _ctx.Types.DictionaryDoubleDouble,
                "set_Item",
                _ctx.Types.Double,
                _ctx.Types.Double));
            SetStackUnknown();
            return true;
        }

        // A statement-position numeric index assignment has no result consumer.
        // Own that narrow shape before the general expression emitter reloads
        // and boxes the assigned double solely for Stmt.Expression to pop it.
        if (expression is Expr.SetIndex setIndex
            && TryEmitDiscardedNumberArraySetIndex(setIndex))
            return true;

        if (expression is not Expr.Call
            {
                Optional: false,
                Callee: Expr.Get
                {
                    Optional: false,
                    Name.Lexeme: "push"
                } methodGet,
                Arguments: { Count: 1 } arguments
            } || HasOptionalLink(methodGet.Object))
            return false;

        // A widened view can still hold a Promise array. The guarded path
        // resolves the actual method before evaluating the argument and
        // checks storage afterwards. Other receivers retain normal dispatch.
        TypeSystem.TypeInfo? receiverType = _ctx.TypeMap?.Get(methodGet.Object);
        if (_ctx.Runtime?.ObjectWrite.InvalidatedArrayPush is { } invalidated &&
            arguments[0] is not Expr.Spread &&
            (receiverType is TypeSystem.TypeInfo.Array { ElementType: TypeSystem.TypeInfo.Promise } ||
                RuntimeFeatureDetector.IsArrayView(receiverType) &&
                _ctx.TypeMap?.Get(arguments[0]) is TypeSystem.TypeInfo.Promise &&
                ExpressionUnwrapper.Unwrap(methodGet.Object) is not (Expr.Super or Expr.Variable { Name.Lexeme: "globalThis" })))
        {
            EmitGuardedPromiseArrayPush(methodGet.Object, arguments, invalidated);
            return true;
        }
        if (receiverType is not TypeSystem.TypeInfo.Array
            || arguments[0] is Expr.Spread
            || Emitters.ArrayEmitter.RequiresLiveMethod(_ctx.RuntimeFeatures, "push"))
            return false;

        // A discarded push on a promoted local needs neither the JavaScript length
        // result nor the result-producing ArrayPush{Double,Bool} helper. Append the
        // unboxed element directly to the concrete List<T> slot.
        if (methodGet.Object is Expr.Variable pushVariable
            && _ctx.TryGetPromotedArrayLocal(pushVariable.Name.Lexeme) is { } promoted)
        {
            Type listType = promoted.Descriptor.GetListType(_ctx.Types);
            Type elementType = promoted.Descriptor.GetElementType(_ctx.Types);
            IL.Emit(OpCodes.Ldloc, promoted.Local);
            EmitExpression(arguments[0]);
            if (promoted.Descriptor.Kind == ArrayElementsKind.Double) EnsureDouble();
            else EnsureBoolean();
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(listType, "Add", elementType));
            SetStackUnknown();
            return true;
        }

        // Preserve the still-cheaper escaping number[] path, which calls
        // $Array.PushDouble without boxing or representation deoptimization.
        if (ArrayElements.Resolve(receiverType) is { Kind: ArrayElementsKind.Double }
            && IsNumericType(_ctx.TypeMap?.Get(arguments[0])))
            return false;

        EmitExpression(methodGet.Object);
        EmitBoxIfNeeded(methodGet.Object);
        EmitExpression(arguments[0]);
        EmitBoxIfNeeded(arguments[0]);
        if (CanWriteArrayStorageDirectly && !_ctx.RuntimeFeatures!.MayRedefineClassFields &&
            receiverType is TypeSystem.TypeInfo.Array { ElementType: TypeSystem.TypeInfo.Promise } &&
            methodGet.Object is Expr.Variable destination &&
            _ctx.TypeMap?.GetConstInitializer(destination.Name) is Expr.ArrayLiteral &&
            _ctx.RuntimeFeatures.PromiseCallbackWrites?.Contains(destination.Name.Lexeme) == false)
            EmitPromiseArrayPush();
        else
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ArrayOperations.PushOneDiscarded);
        SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Emits a typed reduce loop into the caller. The promotion analysis and
    /// signature checks at the call site prove a dense numeric source and a
    /// non-capturing reducer, so no delegate object or per-element Invoke
    /// dispatch is required.
    /// </summary>
    private void EmitPromotedDoubleReduce(
        LocalBuilder source,
        MethodBuilder reducer,
        Expr initialValue)
    {
        Type listType = _ctx.Types.ListOfDouble;
        var countGetter = _ctx.Types.GetProperty(listType, "Count").GetGetMethod()!;
        var itemGetter = _ctx.Types.GetMethod(listType, "get_Item", _ctx.Types.Int32);
        var count = IL.DeclareLocal(_ctx.Types.Int32);
        var index = IL.DeclareLocal(_ctx.Types.Int32);
        var accumulator = IL.DeclareLocal(_ctx.Types.Double);

        EmitExpressionAsDouble(initialValue);
        IL.Emit(OpCodes.Stloc, accumulator);
        IL.Emit(OpCodes.Ldloc, source);
        IL.Emit(OpCodes.Callvirt, countGetter);
        IL.Emit(OpCodes.Stloc, count);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, index);

        var loop = IL.DefineLabel();
        var end = IL.DefineLabel();
        IL.MarkLabel(loop);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Bge, end);
        IL.Emit(OpCodes.Ldloc, accumulator);
        IL.Emit(OpCodes.Ldloc, source);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Callvirt, itemGetter);
        IL.Emit(OpCodes.Call, reducer);
        IL.Emit(OpCodes.Stloc, accumulator);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, index);
        IL.Emit(OpCodes.Br, loop);

        IL.MarkLabel(end);
        IL.Emit(OpCodes.Ldloc, accumulator);
    }

    private void EmitMethodCall(
        Expr.Get methodGet,
        List<Expr> arguments,
        List<string>? genericTypeArguments = null,
        TypeSystem.TypeInfo? contextualResultType = null)
    {
        string methodName = methodGet.Name.Lexeme;

        if (TryEmitStableNumberConversionCall(methodGet, arguments))
            return;

        // Proven dense numeric includes: ArrayLocalPromotionAnalyzer admits this
        // call only while the receiver remains a non-escaping List<double> and the
        // intrinsic Array.prototype binding is globally stable. Both arguments are
        // native doubles and the helper returns native bool, so the million-element
        // scan has no per-element or result boxing.
        if (methodName == "includes" && !methodGet.Optional
            && methodGet.Object is Expr.Variable includesVariable
            && _ctx.TryGetPromotedArrayLocal(includesVariable.Name.Lexeme) is
                { Descriptor.Kind: ArrayElementsKind.Double } includesPromotion
            && arguments.Count is 1 or 2
            && arguments.All(argument => IsNumericType(_ctx.TypeMap?.Get(argument))))
        {
            if (_ctx.CurrentMethod is MethodBuilder includesMethod)
            {
                includesMethod.SetImplementationFlags(
                    MethodImplAttributes.AggressiveInlining | MethodImplAttributes.AggressiveOptimization);
            }

            if (arguments.Count == 2)
            {
                IL.Emit(OpCodes.Ldloc, includesPromotion.Local);
                EmitExpressionAsDouble(arguments[0]);
                EmitExpressionAsDouble(arguments[1]);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.ArrayOperations.IncludesDouble);
            }
            else
            {
                IL.Emit(OpCodes.Ldloc, includesPromotion.Local);
                IL.Emit(OpCodes.Call, FrameworkEmitMetadata.DoubleListAsSpan);
                EmitExpressionAsDouble(arguments[0]);
                IL.Emit(OpCodes.Call, FrameworkEmitMetadata.DoubleSpanIndexOf);
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Clt);
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Ceq);
            }
            SetStackType(StackType.Boolean);
            return;
        }

        if (!methodGet.Optional && methodGet.Object is Expr.Variable queueReceiver
            && _ctx.TryGetPromotedQueueLocal(queueReceiver.Name.Lexeme) is { } queue)
        {
            if (methodName == "shift")
            {
                IL.Emit(OpCodes.Ldloc, queue.Local);
                IL.Emit(OpCodes.Call, queue.Queue.Shift);
                SetStackUnknown();
                return;
            }
            // Evaluate every argument before changing the receiver, including push.
            var values = new List<LocalBuilder>();
            foreach (var argument in arguments)
            {
                EmitExpression(argument);
                if (queue.Queue.Elements.Kind == ArrayElementsKind.Double) EnsureDouble();
                else EnsureBoolean();
                var value = IL.DeclareLocal(queue.Queue.Elements.GetElementType(_ctx.Types));
                IL.Emit(OpCodes.Stloc, value);
                values.Add(value);
            }
            if (methodName == "unshift") values.Reverse();
            foreach (var value in values)
            {
                IL.Emit(OpCodes.Ldloc, queue.Local);
                IL.Emit(OpCodes.Ldloc, value);
                IL.Emit(OpCodes.Call, methodName == "unshift" ? queue.Queue.Unshift : queue.Queue.Push);
            }
            IL.Emit(OpCodes.Ldloc, queue.Local);
            IL.Emit(OpCodes.Call, queue.Queue.Count);
            IL.Emit(OpCodes.Conv_R8);
            SetStackType(StackType.Double);
            return;
        }

        // Promoted typed-array local push (#857/#860): append unboxed elements directly to the
        // bare List<T> via the typed helper — bypassing ArrayEmitter's $Array unwrap/copy and the
        // per-element boxing. Handled here (not in ArrayEmitter) because EnsureDouble/EnsureBoolean
        // live on the main emitter. Only fires when the receiver is a promoted local (typed slot).
        if (methodName == "push" && !methodGet.Optional && methodGet.Object is Expr.Variable pushVar
            && _ctx.TryGetPromotedArrayLocal(pushVar.Name.Lexeme) is { } pushProm)
        {
            EmitPromotedArrayPush(pushProm.Local, pushProm.Descriptor, arguments);
            return;
        }

        if (methodName == "shift" && !methodGet.Optional && arguments.Count == 0
            && methodGet.Object is Expr.Variable shiftVar
            && _ctx.TryGetPromotedArrayLocal(shiftVar.Name.Lexeme) is { } shiftProm)
        {
            EmitPromotedArrayShift(shiftProm.Local, shiftProm.Descriptor);
            return;
        }

        if (methodName == "unshift" && !methodGet.Optional
            && methodGet.Object is Expr.Variable unshiftVar
            && _ctx.TryGetPromotedArrayLocal(unshiftVar.Name.Lexeme) is { } unshiftProm)
        {
            EmitPromotedArrayUnshift(unshiftProm.Local, unshiftProm.Descriptor, arguments);
            return;
        }

        // Escaping number[] push (number[] unboxing): the receiver is a statically `number[]`
        // expression that is NOT a promoted local — so its runtime value is a $Array (numeric or boxed,
        // never List<double>: the promoted-local branch above + the escape analyzer guarantee that).
        // Append each UNBOXED double via $Array.PushDouble (mode-checked: a numeric array appends into its
        // double[] store with no boxing and STAYS numeric; a boxed array delegates to the boxed Set). The
        // generic ArrayEmitter path would instead unwrap the array (EmitGetListFromArrayOrList), deopting a
        // numeric receiver before the append. Gated so numeric == boxed: every arg must be statically
        // `number` (EmitExpressionAsDouble coerces; an any/undefined-admitting arg would store a coerced
        // double where the boxed path preserves the value/undefined sentinel). Sync-only path (ILEmitter):
        // a push arg cannot contain await/yield here, so the $Array ref on the stack during arg evaluation
        // never strands across a suspension (cf. the promoted-local push, which likewise has no guard).
        // push() with no args falls through to the generic path.
        if (methodName == "push" && !methodGet.Optional && arguments.Count > 0
            && !Emitters.ArrayEmitter.RequiresLiveMethod(_ctx.RuntimeFeatures, methodName)
            && ArrayElements.Resolve(_ctx.TypeMap?.Get(methodGet.Object)) is { Kind: ArrayElementsKind.Double }
            && arguments.All(a => IsNumericType(_ctx.TypeMap?.Get(a))))
        {
            EmitEscapingNumberArrayPush(methodGet.Object, arguments);
            return;
        }

        // Escaping number[] receivers retain their packed-double $Array storage.
        // Whole-program feature gates prove the direct intrinsic is unmodified;
        // the emitted helper repeats exact-type/numeric-mode guards and falls back
        // for holes, boxed arrays, subclasses, and non-extensible receivers.
        if (methodName == "shift" && !methodGet.Optional && arguments.Count == 0
            && _ctx.TypeMap?.Get(methodGet.Object) is TypeSystem.TypeInfo.Array
            && ArrayElements.Resolve(_ctx.TypeMap.Get(methodGet.Object)) is
                { Kind: ArrayElementsKind.Double }
            && _ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors == false
            && !_ctx.RuntimeFeatures.UsesArrayPrototypeMutation)
        {
            EmitExpression(methodGet.Object);
            EmitBoxIfNeeded(methodGet.Object);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ArrayOperations.ShiftNumber);
            SetStackUnknown();
            return;
        }

        if (methodName == "unshift" && !methodGet.Optional
            && _ctx.TypeMap?.Get(methodGet.Object) is TypeSystem.TypeInfo.Array
            && ArrayElements.Resolve(_ctx.TypeMap.Get(methodGet.Object)) is
                { Kind: ArrayElementsKind.Double }
            && arguments.All(argument => argument is not Expr.Spread
                && IsNumericType(_ctx.TypeMap.Get(argument)))
            && _ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors == false
            && !_ctx.RuntimeFeatures.UsesArrayPrototypeMutation)
        {
            EmitExpression(methodGet.Object);
            EmitBoxIfNeeded(methodGet.Object);
            IL.Emit(OpCodes.Ldc_I4, arguments.Count);
            IL.Emit(OpCodes.Newarr, _ctx.Types.Double);
            for (int i = 0; i < arguments.Count; i++)
            {
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Ldc_I4, i);
                EmitExpressionAsDouble(arguments[i]);
                IL.Emit(OpCodes.Stelem_R8);
            }
            IL.Emit(OpCodes.Call, _ctx.Runtime!.ArrayOperations.UnshiftNumber);
            SetStackType(StackType.Double);
            return;
        }

        // Promoted string-accumulator charCodeAt (#857): read the StringBuilder's UTF-16 code unit
        // directly via its [int] indexer (== JS charCodeAt); out-of-range yields NaN (JS semantics).
        // Must intercept before the string-method path, which would emit the slot as a string receiver.
        if (methodName == "charCodeAt" && !methodGet.Optional && methodGet.Object is Expr.Variable ccVar
            && _ctx.TryGetPromotedStringAccumulator(ccVar.Name.Lexeme) is { } ccSb)
        {
            EmitPromotedStringCharCodeAt(ccSb, arguments);
            return;
        }

        // Statically-typed string receiver charCodeAt (lexer / interpreter hot path, e.g. brainfuck's
        // `program.charCodeAt(ip)`): the receiver is known to be a CLR string, so call StringCharCodeAt
        // directly with the index passed UNBOXED via EmitExpressionAsDouble (proper ToNumber, no
        // box→ToNumber round-trip) and leave the result as a raw double (SetStackType) instead of boxing.
        // The common numeric consumer (`=== 43`, `sum + …`) then pays no box/unbox; a boxed consumer
        // re-boxes lazily via EmitBoxIfNeeded. Mirrors the #859 promoted-accumulator path for plain
        // strings; the any-typed receiver still routes through the boxed EmitStringOnlyMethodCall path.
        if (methodName == "charCodeAt" && !methodGet.Optional
            && _ctx.RuntimeFeatures?.UsesStringPrototypeMutation == false
            && Emitters.StringEmitter.EmitsUnboxedCharCodeAt(_ctx.TypeMap, methodGet.Object, arguments))
        {
            EmitExpression(methodGet.Object);
            EmitBoxIfNeeded(methodGet.Object);
            IL.Emit(OpCodes.Castclass, _ctx.Types.String);
            if (arguments.Count > 0)
            {
                // Preserve the unboxed hot path for statically numeric
                // positions. An any/unknown slot can contain a string, null,
                // boolean or coercible object and must go through ToNumber;
                // treating its inferred stack state as double can emit an
                // invalid unbox for a perfectly valid JS argument.
                if (IsNumericType(_ctx.TypeMap?.Get(arguments[0])))
                {
                    EmitExpressionAsDouble(arguments[0]);
                }
                else
                {
                    EmitExpression(arguments[0]);
                    EmitBoxIfNeeded(arguments[0]);
                    IL.Emit(OpCodes.Call, _ctx.Runtime!.NumericCoercion.ToNumber);
                }
            }
            else IL.Emit(OpCodes.Ldc_R8, 0.0);
            IL.Emit(OpCodes.Call, _ctx.Runtime!.Strings.CharCodeAt);
            SetStackType(StackType.Double);
            return;
        }

        // Promoted number[] local reduce (#861 typed-HOF pipeline): `arr.reduce((a,x)=>…, init)` over a
        // List<double> with a non-capturing double(double,double) reducer → bind the arrow's typed static
        // method DIRECTLY to Func<double,double,double> (no boxed adapter) and drive ArrayReduceDouble —
        // zero per-element boxing. The analyzer gates promotion on the SAME criteria, so a promoted
        // List<double> reduced here is always typeable. Other reduce shapes never promote (stay $Array).
        if (methodName == "reduce" && !methodGet.Optional && methodGet.Object is Expr.Variable redVar
            && _ctx.TryGetPromotedArrayLocal(redVar.Name.Lexeme) is { Descriptor.Kind: ArrayElementsKind.Double } redProm
            && arguments.Count == 2 && arguments[0] is Expr.ArrowFunction redArrow
            && !_ctx.DisplayClasses.ContainsKey(redArrow)
            && _ctx.ArrowMethods.TryGetValue(redArrow, out var redMethod)
            && redMethod.ReturnType == _ctx.Types.Double
            && redMethod.GetParameters() is { Length: 2 } redPs
            && redPs[0].ParameterType == _ctx.Types.Double && redPs[1].ParameterType == _ctx.Types.Double)
        {
            EmitPromotedDoubleReduce(redProm.Local, redMethod, arguments[1]);
            SetStackType(StackType.Double);
            return;
        }

        // Try direct dispatch for known class instance methods
        TypeSystem.TypeInfo? objType = _ctx.TypeMap?.Get(methodGet.Object);
        if (TryEmitDirectMethodCall(
                methodGet, methodGet.Object, objType, methodName, arguments,
                genericTypeArguments, contextualResultType))
            return;

        // Timeout instance methods: ref(), unref()
        if (objType is TypeSystem.TypeInfo.Timeout && methodName is "ref" or "unref")
        {
            EmitExpression(methodGet.Object);
            EmitBoxIfNeeded(methodGet.Object);
            IL.Emit(OpCodes.Castclass, _ctx.Runtime!.Timers.TimeoutType);
            IL.Emit(OpCodes.Callvirt, methodName == "ref" ? _ctx.Runtime!.Timers.TimeoutRef : _ctx.Runtime!.Timers.TimeoutUnref);
            SetStackUnknown();
            return;
        }

        // Promise instance methods: then(), catch(), finally()
        // These work on Task<object?> returned by async functions
        if (methodName is "then" or "catch" or "finally"
            && _ctx.RuntimeFeatures?.UsesPromisePrototypeMutation != true)
        {
            // Check if we know it's a Promise at compile time
            if (objType is TypeSystem.TypeInfo.Promise)
            {
                EmitPromiseInstanceMethodCall(methodGet, methodName, arguments);
                return;
            }
        }

        if (objType is TypeSystem.TypeInfo.Array
            && Emitters.ArrayEmitter.RequiresLiveMethod(_ctx.RuntimeFeatures, methodName))
        {
            EmitDynamicMethodCallPreservingThis(methodGet.Object, methodName, arguments);
            return;
        }

        // Type-first dispatch: Use TypeEmitterRegistry if we have type information
        if (objType != null && _ctx.TypeEmitterRegistry != null)
        {
            var strategy = _ctx.TypeEmitterRegistry.GetStrategy(objType);
            if (strategy != null && strategy.TryEmitMethodCall(this, methodGet.Object, methodName, arguments))
                return;

            // Handle union types - try emitters for member types
            // BUT for methods that exist on multiple types, use runtime dispatch instead
            if (objType is TypeSystem.TypeInfo.Union union)
            {
                bool hasBufferMember = union.Types.Any(t => t is TypeSystem.TypeInfo.Buffer);
                bool hasStringMember = union.Types.Any(t => t is TypeSystem.TypeInfo.String or TypeSystem.TypeInfo.StringLiteral);
                bool hasArrayMember = union.Types.Any(t => t is TypeSystem.TypeInfo.Array);

                // Count how many types in the union could have this method
                // Methods like includes, indexOf, slice exist on multiple types
                bool isAmbiguousMethod = methodName is "slice" or "concat" or "includes" or "indexOf"
                    or "toString" or "valueOf";
                int typesWithMethod = 0;
                if (hasBufferMember && isAmbiguousMethod) typesWithMethod++;
                if (hasStringMember && isAmbiguousMethod) typesWithMethod++;
                if (hasArrayMember && isAmbiguousMethod) typesWithMethod++;

                // If multiple types could have this method, skip type-specific emitters
                // and let runtime dispatch handle it below
                if (typesWithMethod <= 1)
                {
                    // Try buffer emitter if union contains buffer
                    if (hasBufferMember)
                    {
                        var bufferStrategy = _ctx.TypeEmitterRegistry.GetStrategy(new TypeSystem.TypeInfo.Buffer());
                        if (bufferStrategy != null && bufferStrategy.TryEmitMethodCall(this, methodGet.Object, methodName, arguments))
                            return;
                    }

                    // Try string emitter if union contains string
                    if (hasStringMember)
                    {
                        var stringStrategy = _ctx.TypeEmitterRegistry.GetStrategy(new TypeSystem.TypeInfo.String());
                        if (stringStrategy != null && stringStrategy.TryEmitMethodCall(this, methodGet.Object, methodName, arguments))
                            return;
                    }

                    // Try array emitter if union contains array
                    if (hasArrayMember)
                    {
                        var arrayStrategy = _ctx.TypeEmitterRegistry.GetStrategy(new TypeSystem.TypeInfo.Array(new TypeSystem.TypeInfo.Any()));
                        if (arrayStrategy != null && arrayStrategy.TryEmitMethodCall(this, methodGet.Object, methodName, arguments))
                            return;
                    }
                }
            }
        }

        // Methods that exist on both strings and arrays - runtime dispatch for any/unknown/union types
        // Note: String and Array types are handled by TypeEmitterRegistry above
        // startsWith/endsWith are string-only but included here for Any-typed values
        // substring/charAt are string-only but need runtime dispatch for union types (string | undefined)
        if (methodName is "slice" or "concat" or "includes" or "indexOf" or "startsWith" or "endsWith"
            or "substring" or "charAt")
        {
            EmitAmbiguousMethodCall(methodGet.Object, methodName, arguments);
            return;
        }

        // BigInt instance methods. bigint is a primitive (no boxed wrapper object),
        // so route toString/valueOf/toLocaleString to dedicated runtime helpers —
        // critically so `toString(radix)` honors the radix instead of falling through
        // to BigInteger.ToString() (which ignores the argument).
        if (objType is TypeSystem.TypeInfo.BigInt or TypeSystem.TypeInfo.BigIntLiteral && methodName is "toString" or "toLocaleString" or "valueOf")
        {
            EmitBigIntMethodCall(methodGet.Object, methodName, arguments);
            return;
        }

        // Number instance methods - runtime dispatch for any/unknown types
        if (methodName is "toFixed" or "toPrecision" or "toExponential" or "valueOf" or "toString"
            && !(_ctx.RuntimeFeatures?.UsesDatePrototypeMutation == true
                && methodName is "valueOf" or "toString"))
        {
            if (_ctx.RuntimeFeatures?.UsesNumberPrototypeMutation == true)
            {
                EmitDynamicMethodCallPreservingThis(methodGet.Object, methodName, arguments);
                return;
            }

            // Check if we know it's a number at compile time
            if (objType is TypeSystem.TypeInfo.Primitive { Type: Parsing.TokenType.TYPE_NUMBER } or TypeSystem.TypeInfo.NumberLiteral)
            {
                EmitNumberMethodCallDirect(methodGet.Object, methodName, arguments);
                return;
            }
            // For unknown types, use runtime dispatch
            EmitNumberMethodCall(methodGet.Object, methodName, arguments);
            return;
        }

        // Note: Date, Map, Set, WeakMap, WeakSet, RegExp methods are handled by TypeEmitterRegistry above
        // For Any types, we need runtime dispatch for Map methods since TypeEmitterRegistry won't catch them
        if (methodName is "get" or "set" or "has" or "delete" or "clear" or "keys" or "values" or "entries" or "forEach")
        {
            EmitMapMethodCall(methodGet.Object, methodName, arguments);
            return;
        }

        // String-only methods - runtime dispatch for any/unknown types
        // When type is known as string, TypeEmitterRegistry's StringEmitter handles these
        // For Any types, we need to check at runtime if the receiver is a string
        if (methodName is "padEnd" or "padStart" or "trim" or "trimStart" or "trimEnd"
            or "toUpperCase" or "toLowerCase" or "replace" or "replaceAll" or "split"
            or "match" or "search" or "repeat" or "charCodeAt" or "at" or "lastIndexOf"
            or "normalize" or "localeCompare")
        {
            EmitStringOnlyMethodCall(methodGet.Object, methodName, arguments);
            return;
        }

        // Iterator protocol (.next() / .return() / .throw()) for any/unknown receivers.
        // Array .values()/.keys()/.entries() return a bare IEnumerator<object>
        // that has no JS-shaped next/value/done members, so the generic
        // GetProperty+InvokeMethodValue fallback below would resolve `next` to
        // undefined and yield null. IteratorProtocolCall synthesizes the result
        // object for enumerator receivers and falls back to the normal dynamic
        // dispatch for everything else (generators, user iterators). Routing
        // `throw` here too gives a bare it.throw() the same undefined default as
        // next/return for generator receivers (#619), instead of the null the
        // generic path would pad. Typed iterators are already handled by the
        // type-first dispatch above, so only any/unknown receivers reach here.
        if (methodName is "next" or "return" or "throw")
        {
            EmitExpression(methodGet.Object);
            EmitBoxIfNeeded(methodGet.Object);
            IL.Emit(OpCodes.Ldstr, methodName);
            IL.Emit(OpCodes.Ldc_I4, arguments.Count);
            IL.Emit(OpCodes.Newarr, _ctx.Types.Object);
            for (int i = 0; i < arguments.Count; i++)
            {
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Ldc_I4, i);
                EmitExpression(arguments[i]);
                EmitBoxIfNeeded(arguments[i]);
                IL.Emit(OpCodes.Stelem_Ref);
            }
            IL.Emit(OpCodes.Call, _ctx.Runtime!.IteratorProtocol.Call);
            SetStackUnknown();
            return;
        }

        // For object method calls, we need to pass the receiver as 'this'
        // Stack order: receiver, function, args

        // Emit receiver object once and store in a local to avoid double evaluation
        EmitExpression(methodGet.Object);
        EmitBoxIfNeeded(methodGet.Object);
        var receiverLocal = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, receiverLocal);

        // ECMA-262 §13.3.2.1 / §13.3.6.1: the member-access callee `recv.method`
        // runs RequireObjectCoercible(recv) before ArgumentListEvaluation, so an
        // undefined receiver throws TypeError *before* the arguments' side effects
        // fire. GetProperty/InvokeMethodValue would otherwise defer the throw until
        // after the args are built. (test262 .../call/11.2.3-3_3)
        if (!methodGet.Optional)
            EmitThrowIfReceiverUndefined(receiverLocal, methodName);

        // Load receiver for InvokeMethodValue's first argument
        IL.Emit(OpCodes.Ldloc, receiverLocal);

        // Get the method/function value from the object using same receiver
        IL.Emit(OpCodes.Ldloc, receiverLocal);
        IL.Emit(OpCodes.Ldstr, methodName);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ObjectRead.Property);

        // Create args array. A `...spread` argument has to be flattened into the array before
        // dispatch — otherwise the callee sees the iterable itself as one argument, which then
        // silently lands in a rest parameter as a single nested element (#1282). The pooled
        // fast path below can't serve that case (the expanded length isn't known statically and
        // ExpandCallArgs allocates its own array), so spreads take the shared helper instead.
        if (arguments.Any(a => a is Expr.Spread))
        {
            EmitArgsArrayWithSpread(arguments);
        }
        else
        {
            // Argument evaluation can re-enter any same-arity method call via a
            // nested call, getter or callback. Retain values in locals until all
            // guest evaluation is complete, then fill the pooled array once.
            var argumentLocals = new LocalBuilder[arguments.Count];
            for (int i = 0; i < arguments.Count; i++)
            {
                argumentLocals[i] = IL.DeclareLocal(_ctx.Types.Object);
                EmitExpression(arguments[i]);
                EmitBoxIfNeeded(arguments[i]);
                IL.Emit(OpCodes.Stloc, argumentLocals[i]);
            }

            // For arity > 0, route through the per-thread $CallArgsPool to skip per-call
            // newarr — the dispatch chain (InvokeMethodValue → $TSFunction.Invoke →
            // MethodInvoker.Invoke) reads values out of the array without retaining a
            // reference, so cross-call reuse on the same thread is sound.
            if (arguments.Count == 0)
            {
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Newarr, _ctx.Types.Object);
            }
            else
            {
                IL.Emit(OpCodes.Ldc_I4, arguments.Count);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.CallArguments.PoolGet);
            }

            for (int i = 0; i < arguments.Count; i++)
            {
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Ldc_I4, i);
                IL.Emit(OpCodes.Ldloc, argumentLocals[i]);
                IL.Emit(OpCodes.Stelem_Ref);
            }
        }

        // Call InvokeMethodValue(receiver, function, args) to bind 'this'
        IL.Emit(OpCodes.Call, _ctx.Runtime!.Invocation.Method);
        // InvokeMethodValue returns object. A final string or null argument
        // says nothing about the result (including a rejected Promise).
        SetStackUnknown();
    }

    /// <summary>
    /// Try to emit a direct method call for known class instance types.
    /// Returns true if direct dispatch was emitted, false to fall back to runtime dispatch.
    /// </summary>
    private bool TryEmitDirectMethodCall(Expr.Get methodGet, Expr receiver,
        TypeSystem.TypeInfo? receiverType,
        string methodName, List<Expr> arguments, List<string>? genericTypeArguments,
        TypeSystem.TypeInfo? contextualResultType)
    {
        // A same-named block class can shadow a top-level class. The type map's
        // simple-name Instance may therefore describe the outer declaration;
        // direct casting would target the wrong emitted Type. Keep calls on a
        // value constructed from the active lexical class binding dynamic.
        if (receiver is Expr.New { Callee: Expr.Variable blockClass }
            && _ctx.Locals.TryGetTag(blockClass.Name.Lexeme, out var classTag)
            && classTag is Stmt.Class)
            return false;

        if (_ctx.TypeMapper.IsDynamicClassInstance(receiverType)) return false;

        // Only handle Instance types (e.g., let p: Person = ...)
        if (receiverType is not TypeSystem.TypeInfo.Instance instance)
            return false;

        // Extract the class name from the instance's class type.
        // Use ResolvedClassType so chained expressions like sb.append(...).append(...)
        // — whose return type was captured during signature collection while the class
        // was still a MutableClass — resolve to the frozen Class here.
        string? simpleClassName = instance.ResolvedClassType switch
        {
            TypeSystem.TypeInfo.Class c => c.Name,
            TypeSystem.TypeInfo.MutableClass mc => mc.Name,
            _ => null
        };
        if (simpleClassName == null)
            return false;

        if (TryResolveExternalTypeInfo(instance, out var externalType))
        {
            EmitExternalInstanceMethodCall(
                receiver, externalType, methodName, arguments,
                genericTypeArguments, contextualResultType);
            return true;
        }

        string className = ResolveInstanceClassName(receiver, simpleClassName);

        // Look up the method and its owner in the class hierarchy. An inherited
        // primitive core is registered on the declaring base, not the exact
        // receiver's derived class.
        if (!_ctx.TryResolveInstanceMethod(
                className, methodName, out string declaringClassName, out var methodBuilder))
            return false;

        MethodBuilder dispatchBuilder = methodBuilder;
        MethodBuilder? typedCore = null;
        string coreOwner = declaringClassName;
        if (_ctx.TypeMap?.TryGetNativeMethodDepth(methodGet, out int depth) == true &&
            _ctx.Classes.TryGetValue(className, out var exactReceiver))
        {
            // A proven argument-free return super.m() is transparent. Use the
            // inherited core directly, leaving virtual dispatch unchanged elsewhere.
            Type? owner = exactReceiver;
            while (depth-- > 0) owner = owner?.BaseType;
            if (owner is TypeBuilder builder) coreOwner = builder.FullName!;
        }
        bool useTypedCore = _ctx.TypeMap?.IsStableExactPrimitiveMethodCall(methodGet) == true
            && _ctx.TypedPrimitiveInstanceMethodCores?.TryGetValue(
                coreOwner, out var classCores) == true
            && classCores.TryGetValue(methodName, out typedCore)
            && (_ctx.RawObservingPrimitiveMethodCores?.Contains(typedCore) != true ||
                _ctx.TypeMap.IsNativePrimitiveFieldMethodCall(methodGet));
        if (useTypedCore)
            dispatchBuilder = typedCore!;

        // Get the class type builder to cast the receiver
        if (!_ctx.Classes.TryGetValue(className, out var classType))
            return false;

        // Generic classes need instantiated tokens (Stack<!T>), only expressible inside
        // the class's own bodies; otherwise fall back to runtime dispatch (#178)
        if (!EmitterTypeHelpers.TryResolveInstanceDispatch(
                classType, dispatchBuilder, _ctx.EmittingTypeBuilder, out var castType, out var callTarget))
            return false;

        // Get target parameter types for proper conversion
        var targetParams = dispatchBuilder.GetParameters();
        int expectedParamCount = targetParams.Length;

        // Detect rest parameter: the ParameterTypeResolver compiles rest params to a
        // single trailing List<object>, so a final parameter of that type is a rest
        // marker. Without this, calling e.g. `this.debug("a", "b")` on a method
        // declared `debug(..._)` would push 2 object args for a method expecting 1
        // List<object> argument — the CLR rejects the resulting IL as an invalid
        // program. (Matches the loose function-call dispatch in
        // ExpressionEmitterBase.CallHelpers.cs / EmitRestParameterCall.)
        bool hasRestParam = expectedParamCount > 0 &&
            targetParams[expectedParamCount - 1].ParameterType == typeof(List<object>);
        int regularParamCount = hasRestParam ? expectedParamCount - 1 : expectedParamCount;

        // Spreads can only be lowered statically inside the trailing rest region, where the
        // runtime flattens them into the rest list. Anywhere else their runtime length decides
        // which value lands in which parameter slot, which this positional emit cannot know —
        // so hand those shapes to the dynamic dispatch path (it flattens via ExpandCallArgs)
        // instead of passing the spread array itself as a single argument (#1282). Bail before
        // emitting any IL: once the receiver is pushed, returning false would strand it.
        for (int i = 0; i < Math.Min(arguments.Count, regularParamCount); i++)
        {
            if (arguments[i] is Expr.Spread)
                return false;
        }
        if (!hasRestParam && arguments.Any(a => a is Expr.Spread))
            return false;

        // A write to this method name can install a replacement on the
        // instance or its prototype, including through an untyped alias.
        if (AnyContainsSuspension(arguments) || _ctx.RuntimeFeatures?.NeedsDynamicMethodLookup(methodName) == true)
        {
            EmitDynamicMethodCallPreservingThis(receiver, methodName, arguments);
            return true;
        }

        var guardedReceiver = EmitAlternateClassMethodCallGuard(
            receiver, methodName, arguments, out var prototypeCallCompleted,
            _ctx.TypeMap?.IsStableExactPrimitiveMethodCall(methodGet) == true ? null : castType);

        // Emit: ((ClassName)receiver).method(args)
        if (guardedReceiver != null)
            IL.Emit(OpCodes.Ldloc, guardedReceiver);
        else
        {
            EmitExpression(receiver);
            EmitBoxIfNeeded(receiver);
        }
        IL.Emit(OpCodes.Castclass, castType);

        // Emit leading regular arguments with type conversion.
        int regularArgsToEmit = Math.Min(arguments.Count, regularParamCount);
        for (int i = 0; i < regularArgsToEmit; i++)
        {
            var arg = arguments[i];
            EmitExpression(arg);
            EmitConversionForParameter(arg, targetParams[i].ParameterType);
        }

        // Pad omitted trailing arguments. An optional/defaulted param uses an object slot, so it is
        // padded with the `undefined` sentinel — observable via typeof for a plain optional and
        // firing the entry prologue for a defaulted one. (#739/#705)
        for (int i = regularArgsToEmit; i < regularParamCount; i++)
        {
            EmitOmittedArgument(targetParams[i].ParameterType);
        }

        if (hasRestParam)
        {
            // Collect all trailing args into a List<object> via the runtime CreateArray
            // helper (which wraps an object[] into the List<object> rest marker type).
            int restArgsCount = Math.Max(0, arguments.Count - regularParamCount);
            bool restHasSpread = false;
            for (int i = 0; i < restArgsCount; i++)
            {
                if (arguments[regularParamCount + i] is Expr.Spread) { restHasSpread = true; break; }
            }

            // With a spread present, spill each trailing arg (spreads spill their inner
            // expression) so the isSpread companion array can be built without re-evaluating
            // anything, then let ExpandCallArgs flatten in place. Without this a `...xs`
            // argument lands in the rest list as one nested array rather than its elements.
            LocalBuilder[]? restLocals = null;
            if (restHasSpread)
            {
                restLocals = new LocalBuilder[restArgsCount];
                for (int i = 0; i < restArgsCount; i++)
                {
                    var restArg = arguments[regularParamCount + i];
                    var inner = restArg is Expr.Spread sp ? sp.Expression : restArg;
                    EmitExpression(inner);
                    EmitBoxIfNeeded(inner);
                    var tmp = IL.DeclareLocal(_ctx.Types.Object);
                    IL.Emit(OpCodes.Stloc, tmp);
                    restLocals[i] = tmp;
                }
            }

            IL.Emit(OpCodes.Ldc_I4, restArgsCount);
            IL.Emit(OpCodes.Newarr, _ctx.Types.Object);
            for (int i = 0; i < restArgsCount; i++)
            {
                IL.Emit(OpCodes.Dup);
                IL.Emit(OpCodes.Ldc_I4, i);
                if (restLocals != null)
                {
                    IL.Emit(OpCodes.Ldloc, restLocals[i]);
                }
                else
                {
                    var arg = arguments[regularParamCount + i];
                    EmitExpression(arg);
                    EmitBoxIfNeeded(arg);
                }
                IL.Emit(OpCodes.Stelem_Ref);
            }

            if (restHasSpread)
            {
                IL.Emit(OpCodes.Ldc_I4, restArgsCount);
                IL.Emit(OpCodes.Newarr, _ctx.Types.Boolean);
                for (int i = 0; i < restArgsCount; i++)
                {
                    if (arguments[regularParamCount + i] is not Expr.Spread) continue;
                    IL.Emit(OpCodes.Dup);
                    IL.Emit(OpCodes.Ldc_I4, i);
                    IL.Emit(OpCodes.Ldc_I4_1);
                    IL.Emit(OpCodes.Stelem_I1);
                }
                EmitExpandCallArgs();
            }

            IL.Emit(OpCodes.Call, _ctx.Runtime!.ArrayOperations.Create);
        }
        else
        {
            // Extra arguments beyond declared parameters — JS semantics drop them,
            // but preserve evaluation order by emitting+popping the extras.
            for (int i = regularParamCount; i < arguments.Count; i++)
            {
                EmitExpression(arguments[i]);
                IL.Emit(OpCodes.Pop);
            }
        }

        IL.Emit(useTypedCore ? OpCodes.Call : OpCodes.Callvirt, callTarget);
        if (guardedReceiver != null)
        {
            if (dispatchBuilder.ReturnType == _ctx.Types.Void)
                EmitUndefinedConstant();
            else if (dispatchBuilder.ReturnType.IsValueType || dispatchBuilder.ReturnType.IsGenericParameter)
                IL.Emit(OpCodes.Box, dispatchBuilder.ReturnType);
            IL.MarkLabel(prototypeCallCompleted);
            SetStackUnknown();
        }
        else if (useTypedCore && _ctx.Types.IsDouble(dispatchBuilder.ReturnType))
            SetStackType(StackType.Double);
        else if (useTypedCore && _ctx.Types.IsBoolean(dispatchBuilder.ReturnType))
            SetStackType(StackType.Boolean);
        else
            SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Emits a non-virtual call to a base class method for super.method() expressions.
    /// Uses OpCodes.Call instead of Callvirt to bypass virtual dispatch and invoke the
    /// base class implementation directly, preventing infinite recursion.
    /// </summary>
    protected override bool TryEmitSuperMethodCall(string methodName, List<Expr> arguments)
    {
        // An arrow body lives on a display class rather than the lexical class.
        // Use the same legal parent-call bridge as a state machine, with EmitThis
        // loading the captured receiver instead of the display class's arg0.
        if (_ctx.CurrentClassBuilder is { } lexicalOwner && !ReferenceEquals(_ctx.EmittingTypeBuilder, lexicalOwner))
            return base.TryEmitSuperMethodCall(methodName, arguments);

        // Resolve the superclass name - try multiple sources:
        // 1. CurrentSuperclassName (set in constructor context)
        // 2. ClassRegistry superclass lookup (works in method body context)
        // 3. Class expression superclass mapping
        string? superclassName = _ctx.CurrentSuperclassName;

        if (superclassName == null && _ctx.CurrentClassName != null)
        {
            // Try qualified name first (includes namespace), then simple name
            superclassName = _ctx.ClassRegistry?.GetSuperclass(
                _ctx.CurrentClassBuilder?.FullName ?? _ctx.CurrentClassName)
                ?? _ctx.ClassRegistry?.GetSuperclass(_ctx.CurrentClassName);
        }

        if (superclassName == null && _ctx.CurrentClassExpr != null)
        {
            _ctx.ClassExprSuperclass?.TryGetValue(_ctx.CurrentClassExpr, out superclassName);
        }

        if (superclassName == null)
            return false;

        // superclassName from ClassRegistry is already qualified; from CurrentSuperclassName it's simple.
        // ResolveClassName is idempotent for already-qualified names, so always safe to call.
        string resolvedSuperName = _ctx.ResolveClassName(superclassName);

        // Resolve from the immediate superclass, walking farther up only when it does
        // not declare the method. Keep the declaring class so its typed core can be
        // selected rather than looking in the current derived class.
        MethodBuilder? methodBuilder = null;
        string declaringClassName = resolvedSuperName;
        if (_ctx.CurrentClassExpr != null &&
            _ctx.VarToClassExpr?.TryGetValue(superclassName, out var parentExpression) == true &&
            _ctx.ClassExprBuilders?.TryGetValue(parentExpression, out var parentBuilder) == true)
        {
            // Class expressions have AST-owned methods rather than ClassRegistry entries.
            // Walk the actual emitted parent chain so super bypasses virtual dispatch.
            for (Type? owner = parentBuilder; owner != null; owner = owner.BaseType)
            {
                var expression = _ctx.ClassExprBuilders.FirstOrDefault(pair => pair.Value == owner).Key;
                if (expression != null &&
                    _ctx.ClassExprInstanceMethods?.TryGetValue(expression, out var methods) == true &&
                    methods.TryGetValue(methodName, out methodBuilder))
                {
                    declaringClassName = owner.FullName!;
                    break;
                }
                if (_ctx.TryResolveInstanceMethod(owner.FullName!, methodName,
                        out declaringClassName, out methodBuilder))
                    break;
            }
        }
        if (methodBuilder == null && !_ctx.TryResolveInstanceMethod(
                resolvedSuperName, methodName, out declaringClassName, out methodBuilder))
            return false;

        if (!CanEmitNominalSuperMethodCall(resolvedSuperName, methodName, methodBuilder, arguments))
            return false;

        MethodBuilder dispatchBuilder = methodBuilder;
        MethodBuilder? typedCore = null;
        bool useTypedCore = _ctx.RuntimeFeatures?.UsesDynamicPropertyDescriptors == false
            && !_ctx.RuntimeFeatures.UsesObjectIntegrityMutation
            && !_ctx.RuntimeFeatures.UsesClassPrototypeMutation
            && _ctx.TypedPrimitiveInstanceMethodCores?.TryGetValue(
                declaringClassName, out var classCores) == true
            && classCores.TryGetValue(methodName, out typedCore)
            && _ctx.RawObservingPrimitiveMethodCores?.Contains(typedCore) != true;
        if (useTypedCore)
            dispatchBuilder = typedCore!;

        // Generic superclasses need the member referenced through the instantiated base
        // (e.g. Base<float64>::count) — an open MethodDef token is not executable (#178)
        if (!EmitterTypeHelpers.TryResolveSuperCall(
                _ctx.CurrentClassBuilder, dispatchBuilder, _ctx.EmittingTypeBuilder, out var superTarget))
            return false;

        var methodParams = dispatchBuilder.GetParameters();

        // Emit: this.Base::method(args) via non-virtual Call
        IL.Emit(OpCodes.Ldarg_0);  // load 'this'

        for (int i = 0; i < arguments.Count; i++)
        {
            EmitExpression(arguments[i]);
            if (i < methodParams.Length)
            {
                EmitConversionForParameter(arguments[i], methodParams[i].ParameterType);
            }
            else
            {
                EmitBoxIfNeeded(arguments[i]);
            }
        }

        // Pad omitted trailing arguments (object slot → `undefined` sentinel). (#739/#705)
        for (int i = arguments.Count; i < methodParams.Length; i++)
        {
            EmitOmittedArgument(methodParams[i].ParameterType);
        }

        // Use Call (NOT Callvirt) to bypass virtual dispatch
        IL.Emit(OpCodes.Call, superTarget);
        if (useTypedCore && _ctx.Types.IsDouble(dispatchBuilder.ReturnType))
            SetStackType(StackType.Double);
        else if (useTypedCore && _ctx.Types.IsBoolean(dispatchBuilder.ReturnType))
            SetStackType(StackType.Boolean);
        else
            SetStackUnknown();
        return true;
    }

    // Promise instance method calls (.then/.catch/.finally) are emitted by
    // ExpressionEmitterBase.EmitPromiseInstanceMethodCall — shared with the
    // state-machine emitters. It unwraps $Promise receivers (incl. #242
    // Promise subclasses) to their task and wraps results back into the
    // receiver's subclass type.
}
