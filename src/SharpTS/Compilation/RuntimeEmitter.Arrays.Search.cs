using System.Reflection;
using System.Reflection.Emit;
using System.Text;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    /// <summary>
    /// Variadic Array.prototype.includes entry point. Keeping the original
    /// argument count distinguishes an omitted searchElement (undefined) from
    /// an explicitly supplied null while still forwarding the optional
    /// fromIndex to the complete boxed algorithm.
    /// </summary>
    private void EmitArrayIncludesProto(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = typeBuilder.DefineMethod(
            "ArrayIncludesProto",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.ListOfObject, _types.ObjectArray]);
        var paramArrayCtor = typeof(ParamArrayAttribute).GetConstructor(Type.EmptyTypes)!;
        method.DefineParameter(2, ParameterAttributes.None, "args")
            .SetCustomAttribute(paramArrayCtor, CustomAttributeEncoder.EmptyBlob);
        runtime.ArrayOperations.IncludesProto = method;

        var il = method.GetILGenerator();
        var haveSearch = il.DefineLabel();
        var afterSearch = il.DefineLabel();
        var haveFromIndex = il.DefineLabel();
        var afterFromIndex = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Brtrue, haveSearch);
        il.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
        il.Emit(OpCodes.Br, afterSearch);
        il.MarkLabel(haveSearch);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.MarkLabel(afterSearch);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Bge, haveFromIndex);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Br, afterFromIndex);
        il.MarkLabel(haveFromIndex);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldelem_Ref);
        il.MarkLabel(afterFromIndex);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.WithReceiverScope(runtime.ArrayOperations.Includes));
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits the allocation-free SameValueZero scan used only for a proven
    /// dense, non-escaping <c>number[]</c> promoted to <c>List&lt;double&gt;</c>.
    /// The caller supplies an already-numeric fromIndex (zero when omitted), so
    /// ToIntegerOrInfinity can be implemented without boxing or observable
    /// coercion. NaN matches NaN and CLR equality supplies signed-zero parity.
    /// </summary>
    private void EmitArrayIncludesDouble(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = typeBuilder.DefineMethod(
            "ArrayIncludesDouble",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.ListOfDouble, _types.Double, _types.Double]);
        method.SetImplementationFlags(
            MethodImplAttributes.AggressiveInlining | MethodImplAttributes.AggressiveOptimization);
        runtime.ArrayOperations.IncludesDouble = method;

        var il = method.GetILGenerator();
        var len = il.DeclareLocal(_types.Int32);
        var n = il.DeclareLocal(_types.Double);
        var index = il.DeclareLocal(_types.Int32);
        var returnFalse = il.DefineLabel();
        var normalizeFinite = il.DefineLabel();
        var nonNegative = il.DefineLabel();
        var startReady = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfDouble, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, len);
        il.Emit(OpCodes.Ldloc, len);
        il.Emit(OpCodes.Brfalse, returnFalse);

        // n = Math.Truncate(fromIndex); NaN becomes +0 per ToIntegerOrInfinity.
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Truncate", _types.Double));
        il.Emit(OpCodes.Stloc, n);
        il.Emit(OpCodes.Ldloc, n);
        il.Emit(OpCodes.Ldloc, n);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brtrue, normalizeFinite);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Stloc, n);

        il.MarkLabel(normalizeFinite);
        // +Infinity and every finite n >= len cannot match.
        il.Emit(OpCodes.Ldloc, n);
        il.Emit(OpCodes.Ldloc, len);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Bge, returnFalse);
        il.Emit(OpCodes.Ldloc, n);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Bge, nonNegative);

        // Negative infinity and n <= -len both clamp to zero. Avoid conv.i4
        // for infinity by comparing in double space before conversion.
        il.Emit(OpCodes.Ldloc, n);
        il.Emit(OpCodes.Ldloc, len);
        il.Emit(OpCodes.Neg);
        il.Emit(OpCodes.Conv_R8);
        var negativeInRange = il.DefineLabel();
        il.Emit(OpCodes.Bgt, negativeInRange);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, startReady);

        il.MarkLabel(negativeInRange);
        il.Emit(OpCodes.Ldloc, len);
        il.Emit(OpCodes.Ldloc, n);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, startReady);

        il.MarkLabel(nonNegative);
        il.Emit(OpCodes.Ldloc, n);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, index);

        il.MarkLabel(startReady);
        // Span<double>.IndexOf implements the exact SameValueZero relation needed
        // here: NaN equals NaN and signed zeroes compare equal. Searching the
        // List<T> backing span lets the runtime use its vectorized primitive scan
        // while also avoiding two NaN tests on every ordinary miss.
        var span = il.DeclareLocal(typeof(Span<double>));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, FrameworkEmitMetadata.DoubleListAsSpan);
        il.Emit(OpCodes.Stloc, span);
        il.Emit(OpCodes.Ldloca, span);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Call, FrameworkEmitMetadata.DoubleSpanSlice);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, FrameworkEmitMetadata.DoubleSpanIndexOf);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Clt);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(returnFalse);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    private void EmitArrayIncludes(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = typeBuilder.DefineMethod(
            "ArrayIncludes",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,  // Return boxed bool to match ILEmitter expectations
            [_types.ListOfObject, _types.Object, _types.Object]
        );
        runtime.ArrayOperations.Includes = method;

        var il = method.GetILGenerator();

        EmitHoistedLazyCheck(il, runtime, out var lazy, out var receiver);
        var length = il.DeclareLocal(_types.Int64);
        var array = il.DeclareLocal(runtime.ArrayStorage.Type);
        var previous = il.DeclareLocal(_types.Int64);
        var element = il.DeclareLocal(_types.Object);
        var returnFalse = il.DefineLabel();
        var matched = il.DefineLabel();
        var next = il.DefineLabel();
        var read = il.DefineLabel();
        EmitArrayMethodLength(il, runtime, receiver);
        il.Emit(OpCodes.Stloc, length);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Brfalse, returnFalse);
        var index = EmitArrayRelativeIndex(il, runtime, length, returnFalse, includes: true);
        il.Emit(OpCodes.Ldloc, receiver);
        il.Emit(OpCodes.Isinst, runtime.ArrayStorage.Type);
        il.Emit(OpCodes.Stloc, array);

        il.MarkLabel(next);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Bge, returnFalse);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Brfalse, read);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Blt, read);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Stloc, previous);
        EmitAdvanceSparseIndex(il, runtime, array, index);
        // A skipped gap contains at least one undefined value. Unlike indexOf,
        // includes observes missing elements even when there are no own keys.
        il.Emit(OpCodes.Ldloc, previous);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Beq, read);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brtrue, matched);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Bge, returnFalse);

        il.MarkLabel(read);
        EmitArraySearchElement(il, runtime, index, receiver, lazy);
        il.Emit(OpCodes.Stloc, element);
        EmitIncludesMatch(il, element, runtime.Operators.StrictEquals, matched);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I8, 1L);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, next);

        il.MarkLabel(matched);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Box, _types.Boolean);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnFalse);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Box, _types.Boolean);
        il.Emit(OpCodes.Ret);
    }

    // Array and iterator includes both receive searchElement in argument 1.
    // Their SameValueZero comparison adds a NaN match to strict equality.
    private void EmitIncludesMatch(ILGenerator il, LocalBuilder element, MethodInfo strictEquals, Label matched)
    {
        var ordinaryCompare = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, element);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, ordinaryCompare);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, ordinaryCompare);
        il.Emit(OpCodes.Ldloc, element);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Call, _types.DoubleIsNaN);
        il.Emit(OpCodes.Brfalse, ordinaryCompare);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Call, _types.DoubleIsNaN);
        il.Emit(OpCodes.Brtrue, matched);

        il.MarkLabel(ordinaryCompare);
        il.Emit(OpCodes.Ldloc, element);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, strictEquals);
        il.Emit(OpCodes.Brtrue, matched);
    }

    /// <summary>
    /// Emits <c>$Runtime.LikeMaterialize(object receiver) -&gt; List&lt;object&gt;</c>.
    /// Mirrors <c>ArrayPrototypeMethodWrapper.TryMaterializeArrayLike</c> on the
    /// interpreter side (<c>Runtime/Types/SharpTSArrayGlobal.cs</c>) — ECMA-262
    /// requires Array.prototype.* to accept any array-like (anything with a
    /// <c>length</c> + indexed properties) as <c>this</c>. Supported receivers:
    /// <list type="bullet">
    /// <item>null / <c>$Undefined</c> → TypeError (spec step: ToObject(this)).</item>
    /// <item><c>List&lt;object&gt;</c> → pass-through.</item>
    /// <item><c>$Array</c> (emitted TSArray wrapper) → unwrap via <c>.Elements</c>.</item>
    /// <item><c>string</c> → one-char-per-index materialization.</item>
    /// <item><c>Dictionary&lt;string, object&gt;</c> (JS object literals in compiled
    ///       mode) → read <c>length</c>, then indexed properties 0..len-1; absent
    ///       slots materialize as <c>$ArrayHole</c>.Instance.</item>
    /// </list>
    /// Holes are preserved so downstream hole-skipping methods (every/map/reduce/etc.)
    /// behave correctly. Length is clamped at 1M to guard against accidental
    /// runaway <c>length: 2**53-1</c> configurations.
    /// </summary>
    /// <summary>
    /// Phase 1 — declare the MethodBuilder so call sites emitted before
    /// <see cref="EmitArrayLikeMaterialize"/> (notably InvokeMethodValue's
    /// $BoundArrayMethod receiver-rebind path) can reference it. Body is
    /// filled in by EmitArrayLikeMaterialize, which depends on $Runtime
    /// helpers (GetProperty, ToNumber) emitted later in EmitRuntimeClass.
    /// </summary>
    internal void DeclareArrayLikeMaterialize(TypeBuilder typeBuilder, EmittedArrayOperationsRuntime arrays)
    {
        arrays.Materialize = typeBuilder.DefineMethod(
            "ArrayLikeMaterialize",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.ListOfObject,
            [_types.Object]
        );
    }

    private void EmitArrayLikeMaterialize(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = runtime.ArrayOperations.Materialize;
        var il = method.GetILGenerator();

        var throwLabel = il.DefineLabel();

        // null / undefined → TypeError
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, throwLabel);

        var notUndefined = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brfalse, notUndefined);
        il.Emit(OpCodes.Br, throwLabel);
        il.MarkLabel(notUndefined);

        // Arguments has an independent length and its mapped indices read
        // the live parameter binding. Snapshot through ordinary properties.
        var materializeProperties = il.DefineLabel();
        if (_features.UsesArguments)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, runtime.Arguments.Type);
            il.Emit(OpCodes.Brtrue, materializeProperties);
        }

        // List<object> → passthrough
        var notList = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brfalse, notList);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notList);

        // $Array → .Elements
        var notTSArray = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.ArrayStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSArray);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, runtime.ArrayStorage.Type);
        il.Emit(OpCodes.Callvirt, runtime.ArrayStorage.ElementsGetter);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notTSArray);

        // string → materialize char-by-char
        var notString = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, notString);
        EmitMaterializeString(il);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notString);

        // object[] → wrap as List<object>. This hits the compiled-mode
        // `arguments` representation (thread-static object[] per
        // $ArgumentsContext). Tests pass `arguments` as a receiver to
        // Array.prototype.* and expect array-like iteration.
        var notObjectArray = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ObjectArray);
        il.Emit(OpCodes.Brfalse, notObjectArray);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.IEnumerableOfObject);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, _types.IEnumerableOfObject));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notObjectArray);

        // Dictionary<string, object> → materialize from length + indexed
        var notDict = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brfalse, notDict);
        EmitMaterializeDictionary(il, runtime);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDict);

        // $Object → materialize via $Runtime.GetProperty so prototype-chain
        // length + indexed reads fire (Test262 patterns: `Con.prototype = proto;
        // obj = new Con(); obj[i] = …; Array.prototype.X.call(obj, …)`).
        var notTSObject = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSObject);
        EmitMaterializeViaGetProperty(il, runtime);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notTSObject);

        // Bool primitive → materialize from Boolean.prototype singleton.
        // Per spec, ToObject(false) creates a Boolean wrapper that inherits
        // from Boolean.prototype. Test262 patterns customize Boolean.prototype
        // (`Boolean.prototype[0] = true; Boolean.prototype.length = 1;`)
        // before calling Array.prototype.X.call(false, ...) — those reads must
        // surface here. Routes through MaterializeFromPrototype which reads
        // length + indexed properties from the supplied dict.
        var notBool = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brfalse, notBool);
        il.Emit(OpCodes.Ldsfld, runtime.Booleans.PrototypeField);
        EmitMaterializeFromPrototypeDict(il, runtime);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notBool);

        // Double (number) primitive → materialize from Number.prototype singleton
        // (mirrors the bool case for `Array.prototype.X.call(42, cb)`).
        var notNumber = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, notNumber);
        il.Emit(OpCodes.Ldsfld, runtime.Numbers.PrototypeField);
        EmitMaterializeFromPrototypeDict(il, runtime);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notNumber);

        // Generic fallback for any non-null receiver: materialize via
        // $Runtime.GetProperty(receiver, "length") + indexed reads. Unlocks
        // Date / RegExp / $TSPromise (paired with SetFieldsProperty's scoped
        // PDS-store fallback) and other receivers that expose length+indexed
        // properties. Receivers without length yield NaN → 0 → empty list,
        // matching the previous fallback's silent-empty behavior.
        il.MarkLabel(materializeProperties);
        EmitMaterializeViaGetProperty(il, runtime, allowArgumentsLength: true);
        il.Emit(OpCodes.Ret);

        // null / undefined: ECMA-262 ToObject(null) / ToObject(undefined) throws
        // TypeError per 7.1.18. `Array.prototype.X.call(undefined, ...)` and
        // `.call(null, ...)` must surface this throw rather than silently
        // iterate an empty list.
        il.MarkLabel(throwLabel);
        GuestErrorEmitter.ThrowTypeError(il, runtime, "Cannot convert undefined or null to object");
    }

    /// <summary>
    /// Emits <c>$Runtime.RequireObjectCoercibleThis(object)</c> — combines
    /// ECMA-262 7.1.18 RequireObjectCoercible (null/undefined → TypeError)
    /// and the Symbol-rejection that ToString performs on receivers. All
    /// <c>String.prototype.*</c> methods do "Let O = ? RequireObjectCoercible(this)"
    /// followed by "Let S = ? ToString(O)" — both can throw TypeError, so a
    /// single guard at the dispatch site catches both for any string-typed
    /// <c>__this</c> slot.
    /// </summary>
    /// <remarks>
    /// Called directly from <c>$TSFunction.CoercePrimitiveArgs</c> through an
    /// early method declaration; its body follows the TSError declarations.
    /// Routing through this helper lets us throw a real <c>$TypeError</c>
    /// instance that <c>e instanceof TypeError</c> sees correctly, without
    /// each <c>String.prototype.X</c> helper repeating the null/Symbol check.
    /// </remarks>
    private void DeclareRequireObjectCoercibleThis(TypeBuilder typeBuilder, EmittedReceiverGuardRuntime receiverGuard)
    {
        receiverGuard.RequireObjectCoercibleThis = typeBuilder.DefineMethod(
            "RequireObjectCoercibleThis",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object]);
    }

    private void EmitRequireObjectCoercibleThis(
        EmittedReceiverGuardRuntime receiverGuard,
        Type undefinedType, Type symbolType, MethodInfo createException, ConstructorInfo typeErrorConstructor)
    {
        var method = receiverGuard.RequireObjectCoercibleThis;
        var il = method.GetILGenerator();
        var passThroughLabel = il.DefineLabel();

        // null → throw TypeError "null/undefined"
        il.Emit(OpCodes.Ldarg_0);
        var notNullLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, notNullLabel);
        GuestErrorEmitter.ThrowError(il, createException, typeErrorConstructor, "Cannot convert undefined or null to object");
        il.MarkLabel(notNullLabel);

        // $Undefined → throw TypeError "null/undefined"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, undefinedType);
        var notUndefLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notUndefLabel);
        GuestErrorEmitter.ThrowError(il, createException, typeErrorConstructor, "Cannot convert undefined or null to object");
        il.MarkLabel(notUndefLabel);

        // Symbol → throw TypeError "Cannot convert a Symbol to a string".
        // ECMA-262 7.1.5 ToString(symbol) throws — every String.prototype.*
        // does this implicitly via "Let S = ? ToString(O)". Catches the
        // `return-abrupt-from-this-as-symbol.js` cluster (~6 tests).
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, symbolType);
        il.Emit(OpCodes.Brfalse, passThroughLabel);
        GuestErrorEmitter.ThrowError(il, createException, typeErrorConstructor, "Cannot convert a Symbol value to a string");

        // Pass-through (string, $TSObject, etc.).
        il.MarkLabel(passThroughLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Materializes a list from any receiver via $Runtime.GetProperty calls
    /// (length + indexed reads). Used for $Object instances where prototype-
    /// chain walks for `length` matter and indexed reads must go through the
    /// public property pipeline (getters / accessors / chain). Stack-in: arg0
    /// holds the receiver. Stack-out: [List&lt;object&gt;].
    /// </summary>
    private void EmitMaterializeViaGetProperty(
        ILGenerator il, EmittedRuntime runtime, bool allowArgumentsLength = false)
    {
        var lenLocal = il.DeclareLocal(_types.Int32);
        var listLocal = il.DeclareLocal(_types.ListOfObject);
        var idxLocal = il.DeclareLocal(_types.Int32);
        var idxAsIntLocal = il.DeclareLocal(_types.Int32);
        var idxKeyLocal = il.DeclareLocal(_types.String);

        // lenVal = $Runtime.GetProperty(receiver, "length")
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        // double d = $Runtime.ToNumber(lenVal);
        il.Emit(OpCodes.Call, runtime.NumericCoercion.ToNumber);
        var dLocal = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Stloc, dLocal);

        // NaN → 0
        var afterLen = il.DefineLabel();
        var notNaN = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brtrue, notNaN);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);
        il.MarkLabel(notNaN);

        // ±Infinity / finite branches
        var notPosInf = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsPositiveInfinity", [_types.Double])!);
        il.Emit(OpCodes.Brfalse, notPosInf);
        il.Emit(OpCodes.Ldc_I4, 1 << 20);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);
        il.MarkLabel(notPosInf);

        var notNegInf = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNegativeInfinity", [_types.Double])!);
        il.Emit(OpCodes.Brfalse, notNegInf);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);
        il.MarkLabel(notNegInf);

        EmitClampMaterializedLength(il, runtime, dLocal, lenLocal, afterLen, allowArgumentsLength);
        il.MarkLabel(afterLen);

        // list = new List<object>(len)
        il.Emit(OpCodes.Ldloc, lenLocal);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, _types.Int32));
        il.Emit(OpCodes.Stloc, listLocal);

        // for (i = 0; i < len; i++) list.Add($Runtime.GetProperty(receiver, i.ToString()))
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, idxLocal);

        var loopStart = il.DefineLabel();
        var loopEnd = il.DefineLabel();
        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldloc, lenLocal);
        il.Emit(OpCodes.Bge, loopEnd);

        // Ordinary indexed iteration first performs HasProperty. Preserve an
        // absent property as the shared hole sentinel; a present property
        // whose Get result is undefined remains observably present.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Stloc, idxAsIntLocal);
        il.Emit(OpCodes.Ldloca, idxAsIntLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, idxKeyLocal);
        il.Emit(OpCodes.Ldloc, idxKeyLocal);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.HasArrayLikeProperty);
        var addHoleLabel = il.DefineLabel();
        var addValueLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, addHoleLabel);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, idxKeyLocal);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Br, addValueLabel);
        il.MarkLabel(addHoleLabel);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
        il.MarkLabel(addValueLabel);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));

        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, idxLocal);
        il.Emit(OpCodes.Br, loopStart);

        il.MarkLabel(loopEnd);
        il.Emit(OpCodes.Ldloc, listLocal);
    }

    private void EmitMaterializeString(ILGenerator il)
    {
        // str = (string)receiver; list = new List<object>(str.Length);
        // for (int i = 0; i < str.Length; i++) list.Add(str[i].ToString());
        // return list;
        var strLocal = il.DeclareLocal(_types.String);
        var listLocal = il.DeclareLocal(_types.ListOfObject);
        var idxLocal = il.DeclareLocal(_types.Int32);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Stloc, strLocal);

        il.Emit(OpCodes.Ldloc, strLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetGetMethod()!);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, _types.Int32));
        il.Emit(OpCodes.Stloc, listLocal);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, idxLocal);

        var loopStart = il.DefineLabel();
        var loopEnd = il.DefineLabel();

        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldloc, strLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetGetMethod()!);
        il.Emit(OpCodes.Bge, loopEnd);

        // list.Add(str[i].ToString())
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ldloc, strLocal);
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "get_Chars", [_types.Int32])!);
        // Box char to string via ToString()
        var charLocal = il.DeclareLocal(_types.Char);
        il.Emit(OpCodes.Stloc, charLocal);
        il.Emit(OpCodes.Ldloca, charLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Char, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));

        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, idxLocal);
        il.Emit(OpCodes.Br, loopStart);

        il.MarkLabel(loopEnd);
        il.Emit(OpCodes.Ldloc, listLocal);
    }

    /// <summary>
    /// Reads length + indexed slots from a prototype-singleton dict that's
    /// already on top of the stack and emits IL that produces a List&lt;object&gt;.
    /// Used by the materializer's primitive-receiver branches (bool, double).
    /// Stack-in: [dict]. Stack-out: [list].
    /// Distinct from <see cref="EmitMaterializeDictionary"/> which expects the
    /// receiver in arg0 and routes through GetProperty (for accessor getters);
    /// prototype singletons hold plain dict entries written directly by user
    /// code, so we use TryGetValue on the dict for both length and indexed reads.
    /// </summary>
    private void EmitMaterializeFromPrototypeDict(ILGenerator il, EmittedRuntime runtime)
    {
        var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        il.Emit(OpCodes.Stloc, dictLocal);

        var lenLocal = il.DeclareLocal(_types.Int32);
        var lenValLocal = il.DeclareLocal(_types.Object);
        var listLocal = il.DeclareLocal(_types.ListOfObject);
        var idxLocal = il.DeclareLocal(_types.Int32);
        var valLocal = il.DeclareLocal(_types.Object);

        var tryGetValue = _types.GetMethod(_types.DictionaryStringObject,
            "TryGetValue",
            [_types.String, _types.Object.MakeByRefType()])!;

        // if (dict.TryGetValue("length", out lenVal)) ... else len = 0
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Ldloca, lenValLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue);
        var haveLen = il.DefineLabel();
        var afterLen = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, haveLen);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);

        il.MarkLabel(haveLen);
        // len = (int)$Runtime.ToNumber(lenVal); clamp [0, 1<<20]
        il.Emit(OpCodes.Ldloc, lenValLocal);
        il.Emit(OpCodes.Call, runtime.NumericCoercion.ToNumber);
        var lenAsDouble = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Stloc, lenAsDouble);
        // NaN/Infinity → 0; else clamp
        il.Emit(OpCodes.Ldloc, lenAsDouble);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsFinite", [_types.Double])!);
        var finiteLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, finiteLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);
        il.MarkLabel(finiteLabel);
        il.Emit(OpCodes.Ldloc, lenAsDouble);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, lenLocal);
        // clamp to [0, 1<<20]
        il.Emit(OpCodes.Ldloc, lenLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        var notNegLabel = il.DefineLabel();
        il.Emit(OpCodes.Bge, notNegLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.MarkLabel(notNegLabel);
        il.Emit(OpCodes.Ldloc, lenLocal);
        il.Emit(OpCodes.Ldc_I4, 1 << 20);
        var notTooBigLabel = il.DefineLabel();
        il.Emit(OpCodes.Ble, notTooBigLabel);
        il.Emit(OpCodes.Ldc_I4, 1 << 20);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.MarkLabel(notTooBigLabel);

        il.MarkLabel(afterLen);

        // list = new List<object>(len)
        il.Emit(OpCodes.Ldloc, lenLocal);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, _types.Int32));
        il.Emit(OpCodes.Stloc, listLocal);

        // i = 0
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, idxLocal);

        var loopStart = il.DefineLabel();
        var loopEnd = il.DefineLabel();
        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldloc, lenLocal);
        il.Emit(OpCodes.Bge, loopEnd);

        // if (dict.TryGetValue(i.ToString(), out val)) list.Add(val); else list.Add(ArrayHole.Instance)
        il.Emit(OpCodes.Ldloc, dictLocal);
        var idxAsIntLocal = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Stloc, idxAsIntLocal);
        il.Emit(OpCodes.Ldloca, idxAsIntLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Ldloca, valLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue);
        var noEntry = il.DefineLabel();
        var afterEntry = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, noEntry);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ldloc, valLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.Emit(OpCodes.Br, afterEntry);
        il.MarkLabel(noEntry);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.MarkLabel(afterEntry);

        // i++
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, idxLocal);
        il.Emit(OpCodes.Br, loopStart);

        il.MarkLabel(loopEnd);
        il.Emit(OpCodes.Ldloc, listLocal);
    }

    private void EmitMaterializeDictionary(ILGenerator il, EmittedRuntime runtime)
    {
        // dict = (Dictionary<string,object>)receiver;
        // Read length via $Runtime.GetProperty(receiver, "length") so accessor
        // getters defined via Object.defineProperty are invoked correctly
        // (TryGetValue would only see direct dictionary entries, missing PDS-
        // stored accessors). Clamp to [0, 1<<20]. For i in [0..len): use
        // GetProperty for the same reason — supports indexed accessors and
        // tests that iterate with side-effecting getters.
        var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        var lenLocal = il.DeclareLocal(_types.Int32);
        var listLocal = il.DeclareLocal(_types.ListOfObject);
        var idxLocal = il.DeclareLocal(_types.Int32);
        var valLocal = il.DeclareLocal(_types.Object);
        var lenValLocal = il.DeclareLocal(_types.Object);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Stloc, dictLocal);

        // Reused below for indexed reads (must distinguish "absent" → hole
        // from "present" → value, which GetProperty can't do alone).
        var tryGetValue = _types.GetMethod(_types.DictionaryStringObject, "TryGetValue", [_types.String, _types.Object.MakeByRefType()])!;

        // lenVal = $Runtime.GetProperty(receiver, "length")
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Stloc, lenValLocal);
        var haveLen = il.DefineLabel();
        var afterLen = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, lenValLocal);
        il.Emit(OpCodes.Brtrue, haveLen);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);
        il.MarkLabel(haveLen);

        // ECMA-262 ToPrimitive: if lenVal is an object (Dictionary OR $Object —
        // the latter when `obj.length` is `new Con()` whose proto carries
        // valueOf/toString), try valueOf() then toString() to coerce to a
        // primitive. Without this, tests that use `length: child` where
        // `child = new Con(); Con.prototype.valueOf = () => 2` get NaN from
        // ToNumber and iterate nothing. The $Object branch matters because
        // user constructors emit instances as $Object, not as Dictionary.
        var notObjLen = il.DefineLabel();
        var doToPrimLen = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, lenValLocal);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, doToPrimLen);
        il.Emit(OpCodes.Ldloc, lenValLocal);
        il.Emit(OpCodes.Isinst, runtime.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notObjLen);
        il.MarkLabel(doToPrimLen);
        EmitLengthToPrimitive(il, runtime, lenValLocal);
        il.MarkLabel(notObjLen);

        // len = clamp(ToInteger($Runtime.ToNumber(lenVal)), 0, 1<<20).
        // ToNumber catches conversion failures and returns NaN — matches ECMA-262
        // ToLength semantics for non-numeric `length` (e.g. `length: undefined`,
        // `length: "asdf!_"`). Special-case +/-Infinity since Conv_I4 on those
        // produces undefined behavior (typically int.MinValue), which would clamp
        // wrongly to 0 instead of 1<<20 / 0 respectively.
        il.Emit(OpCodes.Ldloc, lenValLocal);
        il.Emit(OpCodes.Call, runtime.NumericCoercion.ToNumber);
        var dLocal = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Stloc, dLocal);

        // NaN → 0
        var notNaN2 = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brtrue, notNaN2);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);
        il.MarkLabel(notNaN2);

        // +Infinity → 1<<20 (clamp), -Infinity → 0
        var notPosInf = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsPositiveInfinity", [_types.Double])!);
        il.Emit(OpCodes.Brfalse, notPosInf);
        il.Emit(OpCodes.Ldc_I4, 1 << 20);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);
        il.MarkLabel(notPosInf);

        var notNegInf = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNegativeInfinity", [_types.Double])!);
        il.Emit(OpCodes.Brfalse, notNegInf);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);
        il.MarkLabel(notNegInf);

        // Finite: Conv_I4 + clamp [0, 1<<20]
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Conv_I4);
        // clamp < 0 → 0
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        var nonNeg = il.DefineLabel();
        il.Emit(OpCodes.Bge, nonNeg);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldc_I4_0);
        il.MarkLabel(nonNeg);
        // clamp > 1<<20 → 1<<20
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4, 1 << 20);
        var notTooBig = il.DefineLabel();
        il.Emit(OpCodes.Ble, notTooBig);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldc_I4, 1 << 20);
        il.MarkLabel(notTooBig);
        il.Emit(OpCodes.Stloc, lenLocal);

        il.MarkLabel(afterLen);

        // list = new List<object>(len)
        il.Emit(OpCodes.Ldloc, lenLocal);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, _types.Int32));
        il.Emit(OpCodes.Stloc, listLocal);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, idxLocal);

        var loopStart = il.DefineLabel();
        var loopEnd = il.DefineLabel();

        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldloc, lenLocal);
        il.Emit(OpCodes.Bge, loopEnd);

        // First try TryGetValue on the dict to distinguish "absent" (hole) from
        // "present-but-undefined". If present, push the value. If absent, check
        // PDS for an accessor descriptor (Object.defineProperty(obj, "1",
        // {get: ...})); invoke the getter via GetProperty so the throw
        // propagates. If no PDS entry either, push ArrayHole sentinel.
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldloca, idxLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Ldloca, valLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue);
        var wasPresent = il.DefineLabel();
        var afterPush = il.DefineLabel();
        var pushHole_dict = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, wasPresent);
        // Absent from _fields: ask GetProperty (which checks PDS getter first).
        // If GetProperty returns null/$Undefined, the property genuinely doesn't
        // exist — push ArrayHole. Otherwise the getter ran and returned a value.
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldloca, idxLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Stloc, valLocal);
        il.Emit(OpCodes.Ldloc, valLocal);
        il.Emit(OpCodes.Brfalse, pushHole_dict);
        il.Emit(OpCodes.Ldloc, valLocal);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brtrue, pushHole_dict);
        il.Emit(OpCodes.Br, wasPresent);
        il.MarkLabel(pushHole_dict);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.Emit(OpCodes.Br, afterPush);
        il.MarkLabel(wasPresent);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ldloc, valLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.MarkLabel(afterPush);

        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, idxLocal);
        il.Emit(OpCodes.Br, loopStart);

        il.MarkLabel(loopEnd);
        il.Emit(OpCodes.Ldloc, listLocal);
    }

    /// <summary>
    /// ECMA-262 ToPrimitive applied to the length property value in the
    /// array-like materializer. If <paramref name="lenValLocal"/> holds a
    /// Dictionary with a callable <c>valueOf</c>, invokes it; if the result is
    /// still a Dictionary, tries <c>toString</c>. Updates <paramref name="lenValLocal"/>
    /// with the first primitive encountered. No-op if neither protocol method
    /// exists or both return objects (falls through to ToNumber → NaN → 0).
    /// </summary>
    private void EmitLengthToPrimitive(ILGenerator il, EmittedRuntime runtime, LocalBuilder lenValLocal)
    {
        var emptyArgsLocal = il.DeclareLocal(_types.ObjectArray);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, emptyArgsLocal);

        void TryInvoke(string name, Label afterLabel)
        {
            var fnLocal = il.DeclareLocal(_types.Object);
            // fn = $Runtime.GetProperty(lenVal, name)
            il.Emit(OpCodes.Ldloc, lenValLocal);
            il.Emit(OpCodes.Ldstr, name);
            il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
            il.Emit(OpCodes.Stloc, fnLocal);
            il.Emit(OpCodes.Ldloc, fnLocal);
            il.Emit(OpCodes.Brfalse, afterLabel);
            // GetProperty returns $Undefined.Instance (not null) for absent
            // properties on Dictionary receivers — exclude that too.
            il.Emit(OpCodes.Ldloc, fnLocal);
            il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
            il.Emit(OpCodes.Brtrue, afterLabel);

            // result = $Runtime.InvokeMethodValue(lenVal, fn, emptyArgs)
            var resultLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldloc, lenValLocal);
            il.Emit(OpCodes.Ldloc, fnLocal);
            il.Emit(OpCodes.Ldloc, emptyArgsLocal);
            il.Emit(OpCodes.Call, runtime.Invocation.Method);
            il.Emit(OpCodes.Stloc, resultLocal);

            // If result is still an object (Dictionary or $Object), don't
            // commit — fall through so the outer toString fallback runs.
            il.Emit(OpCodes.Ldloc, resultLocal);
            il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
            il.Emit(OpCodes.Brtrue, afterLabel);
            il.Emit(OpCodes.Ldloc, resultLocal);
            il.Emit(OpCodes.Isinst, runtime.ObjectStorage.Type);
            il.Emit(OpCodes.Brtrue, afterLabel);
            il.Emit(OpCodes.Ldloc, resultLocal);
            il.Emit(OpCodes.Stloc, lenValLocal);
        }

        var afterValueOf = il.DefineLabel();
        TryInvoke("valueOf", afterValueOf);
        il.MarkLabel(afterValueOf);

        // If still an object (Dictionary or $Object), try toString.
        var afterToString = il.DefineLabel();
        var stillObjForToString = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, lenValLocal);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, stillObjForToString);
        il.Emit(OpCodes.Ldloc, lenValLocal);
        il.Emit(OpCodes.Isinst, runtime.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, afterToString);
        il.MarkLabel(stillObjForToString);
        TryInvoke("toString", afterToString);
        il.MarkLabel(afterToString);

        // ECMA-262 ToPrimitive: if both valueOf and toString returned non-
        // primitives (lenVal still an object), throw TypeError.
        var afterTypeErrorCheck = il.DefineLabel();
        var stillObjForThrow = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, lenValLocal);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, stillObjForThrow);
        il.Emit(OpCodes.Ldloc, lenValLocal);
        il.Emit(OpCodes.Isinst, runtime.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, afterTypeErrorCheck);
        il.MarkLabel(stillObjForThrow);
        GuestErrorEmitter.ThrowTypeError(il, runtime, "Cannot convert object to primitive value");
        il.MarkLabel(afterTypeErrorCheck);
    }

    private void EmitArrayIndexOf(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        EmitArraySearch(typeBuilder, runtime, findLast: false);
    }

    // Normalize the relative index without narrowing a uint32 array length
    // or an infinite offset. Only includes clamps an offset before index 0.
    private LocalBuilder EmitArrayRelativeIndex(ILGenerator il, EmittedRuntime runtime, LocalBuilder length,
        Label outside, bool includes)
    {
        var relative = il.DeclareLocal(_types.Double);
        var index = il.DeclareLocal(_types.Int64);
        var absolute = il.DefineLabel();
        var zero = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(includes ? OpCodes.Ldarg_2 : OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Truncate", _types.Double));
        il.Emit(OpCodes.Stloc, relative);
        il.Emit(OpCodes.Ldloc, relative);
        il.Emit(OpCodes.Call, _types.DoubleIsNaN);
        il.Emit(OpCodes.Brtrue, zero);
        il.Emit(OpCodes.Ldloc, relative);
        il.Emit(OpCodes.Ldc_R8, 0d);
        il.Emit(OpCodes.Bge, absolute);
        il.Emit(OpCodes.Ldloc, relative);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, relative);
        il.Emit(OpCodes.Ldloc, relative);
        il.Emit(OpCodes.Ldc_R8, 0d);
        il.Emit(OpCodes.Blt, includes ? zero : outside);
        il.MarkLabel(absolute);
        il.Emit(OpCodes.Ldloc, relative);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Bge, outside);
        il.Emit(OpCodes.Ldloc, relative);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(zero);
        il.Emit(OpCodes.Ldc_I8, 0L);
        il.Emit(OpCodes.Stloc, index);
        il.MarkLabel(done);
        return index;
    }

    private void EmitArraySearchElement(ILGenerator il, EmittedRuntime runtime,
        LocalBuilder index, LocalBuilder receiver, LocalBuilder lazy)
    {
        // LoadArrayLikeElement already honors live descriptors and prototypes.
        // Wide indices cannot go through its Int32 list argument.
        var wide = il.DefineLabel();
        var done = il.DefineLabel();
        var narrow = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I8, (long)int.MaxValue);
        il.Emit(OpCodes.Bgt, wide);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, narrow);
        if (runtime.ArrayStorage.BoxedWrites is { } writes)
        {
            // An existing own data slot wins over any prototype. Recheck
            // after coercion or a previous getter, and never trust a borrowed
            // method's materialized list in place of the original receiver.
            var live = il.DefineLabel();
            var data = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldsfld, writes.MayHaveCustomProperties);
            il.Emit(OpCodes.Brtrue, live);
            il.Emit(OpCodes.Ldloc, receiver);
            il.Emit(OpCodes.Isinst, runtime.ArrayStorage.Type);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Bne_Un, live);
            il.Emit(OpCodes.Ldloc, narrow);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
            il.Emit(OpCodes.Bge, live);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, narrow);
            il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Item"));
            il.Emit(OpCodes.Stloc, data);
            il.Emit(OpCodes.Ldloc, data);
            il.Emit(OpCodes.Isinst, runtime.ArrayStorage.HoleType);
            il.Emit(OpCodes.Brtrue, live);
            il.Emit(OpCodes.Ldloc, data);
            il.Emit(OpCodes.Br, done);
            il.MarkLabel(live);
        }
        EmitLoadElementUnholed(il, narrow, runtime, lazy);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(wide);
        il.Emit(OpCodes.Ldloc, receiver);
        il.Emit(OpCodes.Ldloca, index);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int64, "ToString"));
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.MarkLabel(done);
    }

    private void EmitArrayLastIndexOf(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        EmitArraySearch(typeBuilder, runtime, findLast: true);
    }

    /// <summary>
    /// Emits the generic Array.prototype indexOf/lastIndexOf algorithm against
    /// the original receiver. Indices and length remain doubles so sparse
    /// array-likes retain the full ECMAScript safe-integer range; each visited
    /// slot uses observable HasProperty/Get rather than a bounded CLR snapshot.
    /// Arg2 uses the private ArrayHole singleton to mean "not supplied".
    /// </summary>
    private void EmitArraySearch(TypeBuilder typeBuilder, EmittedRuntime runtime, bool findLast)
    {
        var method = typeBuilder.DefineMethod(
            findLast ? "ArrayLastIndexOf" : "ArrayIndexOf",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Double,
            [_types.Object, _types.Object, _types.Object]
        );
        if (findLast)
            runtime.ArrayOperations.LastIndexOf = method;
        else
            runtime.ArrayOperations.IndexOf = method;

        var il = method.GetILGenerator();
        var lenLocal = il.DeclareLocal(_types.Double);
        var rawLenLocal = il.DeclareLocal(_types.Double);
        var nLocal = il.DeclareLocal(_types.Double);
        var indexLocal = il.DeclareLocal(_types.Double);
        var keyLocal = il.DeclareLocal(_types.String);

        // Array.prototype search methods begin with ToObject(this). The
        // generic property path would otherwise turn null/undefined length
        // into NaN and silently return -1 instead of throwing TypeError.
        var receiverPresent = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brtrue, receiverPresent);
        GuestErrorEmitter.ThrowTypeError(il, runtime, "Cannot convert undefined or null to object");
        il.MarkLabel(receiverPresent);
        var receiverDefined = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brfalse, receiverDefined);
        GuestErrorEmitter.ThrowTypeError(il, runtime, "Cannot convert undefined or null to object");
        il.MarkLabel(receiverDefined);

        // len = ToLength(Get(O, "length")), without narrowing to Int32.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Call, runtime.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Stloc, rawLenLocal);

        var positiveLength = il.DefineLabel();
        var finiteLength = il.DefineLabel();
        var lengthReady = il.DefineLabel();
        var returnMinusOne = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rawLenLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNaN", _types.Double));
        il.Emit(OpCodes.Brtrue, returnMinusOne);
        il.Emit(OpCodes.Ldloc, rawLenLocal);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Bgt, positiveLength);
        il.Emit(OpCodes.Br, returnMinusOne);
        il.MarkLabel(positiveLength);
        il.Emit(OpCodes.Ldloc, rawLenLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsPositiveInfinity", _types.Double));
        il.Emit(OpCodes.Brfalse, finiteLength);
        il.Emit(OpCodes.Ldc_R8, 9007199254740991.0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, lengthReady);
        il.MarkLabel(finiteLength);
        il.Emit(OpCodes.Ldloc, rawLenLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Floor", _types.Double));
        il.Emit(OpCodes.Ldc_R8, 9007199254740991.0);
        var lengthBelowMax = il.DefineLabel();
        il.Emit(OpCodes.Ble, lengthBelowMax);
        il.Emit(OpCodes.Ldc_R8, 9007199254740991.0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, lengthReady);
        il.MarkLabel(lengthBelowMax);
        il.Emit(OpCodes.Ldloc, rawLenLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Floor", _types.Double));
        il.Emit(OpCodes.Stloc, lenLocal);
        il.MarkLabel(lengthReady);

        var suppliedFromIndex = il.DefineLabel();
        var startReady = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Isinst, runtime.ArrayStorage.HoleType);
        il.Emit(OpCodes.Brfalse, suppliedFromIndex);
        if (findLast)
        {
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Ldc_R8, 1.0);
            il.Emit(OpCodes.Sub);
        }
        else
        {
            il.Emit(OpCodes.Ldc_R8, 0.0);
        }
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, startReady);

        il.MarkLabel(suppliedFromIndex);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, runtime.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Stloc, nLocal);

        // ToIntegerOrInfinity: NaN => 0; finite values truncate toward zero.
        var nNotNaN = il.DefineLabel();
        var nIntegral = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, nLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNaN", _types.Double));
        il.Emit(OpCodes.Brfalse, nNotNaN);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Stloc, nLocal);
        il.Emit(OpCodes.Br, nIntegral);
        il.MarkLabel(nNotNaN);
        var nNonPositive = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, nLocal);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Ble, nNonPositive);
        il.Emit(OpCodes.Ldloc, nLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Floor", _types.Double));
        il.Emit(OpCodes.Stloc, nLocal);
        il.Emit(OpCodes.Br, nIntegral);
        il.MarkLabel(nNonPositive);
        il.Emit(OpCodes.Ldloc, nLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Ceiling", _types.Double));
        il.Emit(OpCodes.Stloc, nLocal);
        il.MarkLabel(nIntegral);

        if (findLast)
        {
            // n >= 0 ? min(n, len - 1) : len + n. This naturally handles
            // both infinities: +Infinity clamps, -Infinity remains negative.
            var negativeN = il.DefineLabel();
            var useN = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, nLocal);
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Blt, negativeN);
            il.Emit(OpCodes.Ldloc, nLocal);
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Ldc_R8, 1.0);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Blt, useN);
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Ldc_R8, 1.0);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, indexLocal);
            il.Emit(OpCodes.Br, startReady);
            il.MarkLabel(useN);
            var lastNonZeroStart = il.DefineLabel();
            var lastStoredStart = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, nLocal);
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Bne_Un, lastNonZeroStart);
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Stloc, indexLocal);
            il.Emit(OpCodes.Br, lastStoredStart);
            il.MarkLabel(lastNonZeroStart);
            il.Emit(OpCodes.Ldloc, nLocal);
            il.Emit(OpCodes.Stloc, indexLocal);
            il.MarkLabel(lastStoredStart);
            il.Emit(OpCodes.Br, startReady);
            il.MarkLabel(negativeN);
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Ldloc, nLocal);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, indexLocal);
        }
        else
        {
            // n >= len (including +Infinity) skips; negative starts at
            // max(len+n, 0), with -Infinity clamping to zero.
            il.Emit(OpCodes.Ldloc, nLocal);
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Bge, returnMinusOne);
            var nonNegativeN = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, nLocal);
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Bge, nonNegativeN);
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Ldloc, nLocal);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, indexLocal);
            var negativeSum = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, indexLocal);
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Blt, negativeSum);
            il.Emit(OpCodes.Br, startReady);
            il.MarkLabel(negativeSum);
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Stloc, indexLocal);
            il.Emit(OpCodes.Br, startReady);
            il.MarkLabel(nonNegativeN);
            // ToIntegerOrInfinity preserves -0, but the observable index
            // returned for the first element must be +0.
            var nonZeroStart = il.DefineLabel();
            var storedStart = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, nLocal);
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Bne_Un, nonZeroStart);
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Stloc, indexLocal);
            il.Emit(OpCodes.Br, storedStart);
            il.MarkLabel(nonZeroStart);
            il.Emit(OpCodes.Ldloc, nLocal);
            il.Emit(OpCodes.Stloc, indexLocal);
            il.MarkLabel(storedStart);
        }
        il.MarkLabel(startReady);

        var loopStart = il.DefineLabel();
        var advance = il.DefineLabel();
        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Blt, returnMinusOne);
        if (!findLast)
        {
            il.Emit(OpCodes.Ldloc, indexLocal);
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Bge, returnMinusOne);
        }

        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Call, runtime.StringCoercion.ToJsString);
        il.Emit(OpCodes.Stloc, keyLocal);

        // ECMA-262 requires HasProperty for every visited index, even when the
        // search element is not undefined. Proxy `has` traps observe this, and
        // may mutate the receiver (including zeroing its live length) while the
        // loop must continue against the snapshotted len above.
        var getElement = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.HasArrayLikeProperty);
        il.Emit(OpCodes.Brfalse, advance);
        il.MarkLabel(getElement);

        // $Array/List sparse tails are exposed by GetIndex. Ordinary objects
        // need string-keyed Get so indices at/above 2^32 and descriptor-only
        // setter properties retain their exact ordinary-object semantics.
        var listElement = il.DefineLabel();
        var elementReady = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brtrue, listElement);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Br, elementReady);
        il.MarkLabel(listElement);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Index);
        il.MarkLabel(elementReady);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.Operators.StrictEquals);
        il.Emit(OpCodes.Brfalse, advance);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(advance);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_R8, 1.0);
        il.Emit(findLast ? OpCodes.Sub : OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(returnMinusOne);
        il.Emit(OpCodes.Ldc_R8, -1.0);
        il.Emit(OpCodes.Ret);
    }

    private void EmitArrayJoin(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = typeBuilder.DefineMethod(
            "ArrayJoin",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.String,
            [_types.ListOfObject, _types.Object]
        );
        // join must distinguish an omitted separator (undefined => ",") from
        // an explicit null separator (ToString(null) => "null") when invoked
        // through a $TSFunction prototype wrapper.
        method.SetCustomAttribute(
            runtime.FunctionAttributes.PadUndefinedCtor, CustomAttributeEncoder.EmptyBlob);
        runtime.ArrayOperations.Join = method;

        var il = method.GetILGenerator();
        if (_features.UsesVm || _features.UsesArrayMethodValues || _features.UsesReflect)
            EmitDeoptIfNumericArray(il, runtime, () => il.Emit(OpCodes.Ldarg_0));

        // Snapshot the logical length before the separator or an element
        // can shrink the array. Later indexed reads still use live storage.
        var length = il.DeclareLocal(_types.Int64);
        EmitArrayMethodLength(il, runtime);
        il.Emit(OpCodes.Stloc, length);

        // separator = (arg1 is $Undefined) ? "," : ToString(arg1).
        // Explicit null therefore becomes "null", while all dispatch paths
        // encode an omitted separator with the undefined sentinel.
        var sepLocal = il.DeclareLocal(_types.String);
        var hasSep = il.DefineLabel();
        var afterSep = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brtrue, afterSep);
        il.Emit(OpCodes.Br, hasSep);
        il.MarkLabel(afterSep);
        il.Emit(OpCodes.Ldstr, ",");
        var setSepLabel = il.DefineLabel();
        il.Emit(OpCodes.Br, setSepLabel);
        il.MarkLabel(hasSep);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.StringCoercion.ToJsString);
        il.MarkLabel(setSepLabel);
        il.Emit(OpCodes.Stloc, sepLocal);

        // StringBuilder sb = new()
        var sbLocal = il.DeclareLocal(_types.StringBuilder);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.StringBuilder, _types.EmptyTypes));
        il.Emit(OpCodes.Stloc, sbLocal);

        var indexLocal = il.DeclareLocal(_types.Int64);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stloc, indexLocal);

        var loopStart = il.DefineLabel();
        var loopEnd = il.DefineLabel();

        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Bge, loopEnd);

        // if (i > 0) sb.Append(separator)
        var skipSep = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Brfalse, skipSep);
        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Ldloc, sepLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);

        il.MarkLabel(skipSep);
        // ECMA-262 23.1.3.16: skip null, undefined, and holes (treat as empty
        // string in the join output). Stringify normally returns "null"/"undefined"
        // for those, but join's spec text says they must render as empty.
        var skipAppend = il.DefineLabel();
        var elemLocal = il.DeclareLocal(_types.Object);
        var outsidePrefix = il.DefineLabel();
        var readProperty = il.DefineLabel();
        var haveValue = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Bge, outsidePrefix);
        // Conversion can install a getter on a later element, including
        // one in the original dense prefix.
        if (runtime.ArrayStorage.BoxedWrites is { } writes)
        {
            il.Emit(OpCodes.Ldsfld, writes.MayHaveCustomProperties);
            il.Emit(OpCodes.Brtrue, readProperty);
        }
        else if (_features.UsesObjectDefinitionRuntime)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, runtime.DescriptorStorage.HasPropertyDescriptors);
            il.Emit(OpCodes.Brtrue, readProperty);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Item").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, elemLocal);
        il.Emit(OpCodes.Ldloc, elemLocal);
        il.Emit(OpCodes.Isinst, runtime.ArrayStorage.HoleType);
        il.Emit(OpCodes.Brfalse, haveValue);
        il.Emit(OpCodes.Br, readProperty);

        il.MarkLabel(outsidePrefix);
        // Skip only unobservable holes. Each still contributes a separator,
        // including trailing holes left by a conversion that shrank the array.
        var array = il.DeclareLocal(runtime.ArrayStorage.Type);
        var gap = il.DeclareLocal(_types.Int64);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.ArrayStorage.Type);
        il.Emit(OpCodes.Stloc, array);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Brfalse, readProperty);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Stloc, gap);
        EmitAdvanceSparseIndex(il, runtime, array, indexLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Min", _types.Int64, _types.Int64));
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, gap);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, gap);
        il.Emit(OpCodes.Ldloc, gap);
        il.Emit(OpCodes.Brfalse, readProperty);
        il.Emit(OpCodes.Ldloc, sepLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.String, "Length"));
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ldloc, gap);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Dup);
        var nonEmpty = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, nonEmpty);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Br, readProperty);
        il.MarkLabel(nonEmpty);
        var canAppend = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.StringBuilder, "Length"));
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldc_I8, (long)Runtime.Types.BufferModuleHelpers.MaxStringLength);
        il.Emit(OpCodes.Ble, canAppend);
        GuestErrorEmitter.ThrowRangeError(il, runtime, "Invalid string length");
        il.MarkLabel(canAppend);
        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.StringBuilder, "Length"));
        il.Emit(OpCodes.Ldloc, sepLocal);
        il.Emit(OpCodes.Ldloc, gap);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Insert", _types.Int32, _types.String, _types.Int32));
        il.Emit(OpCodes.Pop);

        il.MarkLabel(readProperty);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, indexLocal);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int64, "ToString"));
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Stloc, elemLocal);
        il.MarkLabel(haveValue);
        // null?
        il.Emit(OpCodes.Ldloc, elemLocal);
        il.Emit(OpCodes.Brfalse, skipAppend);
        // undefined?
        il.Emit(OpCodes.Ldloc, elemLocal);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brtrue, skipAppend);

        // sb.Append(ToJsString(elem)) — ECMA-262 23.1.3.16 step 7 ToString per element:
        // a nested array joins recursively and an object / class instance (incl. Error)
        // dispatches its toString, rather than the console/debug Stringify form
        // ("[1, 2]" / "{ a: 1 }" / "ClassName") (#922 follow-up).
        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Ldloc, elemLocal);
        il.Emit(OpCodes.Call, runtime.StringCoercion.ToJsString);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
        il.Emit(OpCodes.Pop);

        il.MarkLabel(skipAppend);

        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, loopStart);

        il.MarkLabel(loopEnd);
        il.Emit(OpCodes.Ldloc, sbLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "ToString"));
        il.Emit(OpCodes.Ret);
    }

    private void EmitArrayConcat(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        // ECMA-262 23.1.3.1: concat is generic and takes ...items (variadic).
        // Keep the receiver as object so borrowed calls can observe
        // @@isConcatSpreadable, length and indexed properties on any object.
        // The trailing object[] is marked params via ParamArrayAttribute so
        // reflection-via-$TSFunction auto-packs trailing args into the array.
        var method = typeBuilder.DefineMethod(
            "ArrayConcat",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.ListOfObject,
            [_types.Object, _types.ObjectArray]
        );
        var paramArrayCtor = typeof(ParamArrayAttribute).GetConstructor(Type.EmptyTypes)!;
        method.DefineParameter(2, System.Reflection.ParameterAttributes.None, "items")
            .SetCustomAttribute(paramArrayCtor, CustomAttributeEncoder.EmptyBlob);
        runtime.ArrayOperations.Concat = method;

        var il = method.GetILGenerator();

        // RequireObjectCoercible(this).
        var receiverOkLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, receiverOkLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        var receiverNotUndefinedLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, receiverNotUndefinedLabel);
        il.MarkLabel(receiverOkLabel);
        GuestErrorEmitter.ThrowTypeError(il, runtime, "Cannot convert undefined or null to object");
        il.MarkLabel(receiverNotUndefinedLabel);

        // Concat starts from O = ToObject(this). Primitive items remain
        // primitives, but a primitive receiver is appended as its wrapper
        // object when it is not spreadable.
        var receiverObjectLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, runtime.BoxedPrimitives.ToObject);
        il.Emit(OpCodes.Stloc, receiverObjectLocal);

        // A = ArraySpeciesCreate(O, 0) currently lowers to the runtime's fresh
        // dense carrier. Holes are represented by the shared sentinel.
        var resultLocal = il.DeclareLocal(_types.ListOfObject);
        il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.ListOfObject));
        il.Emit(OpCodes.Stloc, resultLocal);

        // Iterate the receiver followed by each supplied item.
        var argsLocal = il.DeclareLocal(_types.ObjectArray);
        var idxLocal = il.DeclareLocal(_types.Int32);
        var elementLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stloc, argsLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, idxLocal);

        var loopStart = il.DefineLabel();
        var loopEnd = il.DefineLabel();
        var advance = il.DefineLabel();

        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Bge, loopEnd);

        // E = idx == 0 ? receiver : items[idx - 1].
        var loadArgumentLabel = il.DefineLabel();
        var elementLoadedLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Brtrue, loadArgumentLabel);
        il.Emit(OpCodes.Ldloc, receiverObjectLocal);
        il.Emit(OpCodes.Stloc, elementLocal);
        il.Emit(OpCodes.Br, elementLoadedLabel);
        il.MarkLabel(loadArgumentLabel);
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, elementLocal);
        il.MarkLabel(elementLoadedLabel);

        // spreadable = Get(E, @@isConcatSpreadable). When absent, fall back
        // to IsArray(E); $Arguments deliberately fails that brand check.
        var spreadValueLocal = il.DeclareLocal(_types.Object);
        var spreadableLocal = il.DeclareLocal(_types.Boolean);
        var readSpreadabilityLabel = il.DefineLabel();
        var spreadabilityKnownLabel = il.DefineLabel();

        // IsConcatSpreadable returns false for every primitive before Get.
        // Hooks on primitive prototypes apply only to wrapper objects.
        var primitiveElementLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, elementLocal);
        il.Emit(OpCodes.Brfalse, primitiveElementLabel);
        foreach (var primitiveType in new[]
        {
            _types.String, _types.Boolean, _types.Double, _types.Int32,
            _types.Int64, typeof(System.Numerics.BigInteger),
            runtime.Symbols.Type, runtime.Sentinels.UndefinedType
        })
        {
            il.Emit(OpCodes.Ldloc, elementLocal);
            il.Emit(OpCodes.Isinst, primitiveType);
            il.Emit(OpCodes.Brtrue, primitiveElementLabel);
        }
        il.Emit(OpCodes.Br, readSpreadabilityLabel);
        il.MarkLabel(primitiveElementLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, spreadableLocal);
        il.Emit(OpCodes.Br, spreadabilityKnownLabel);

        il.MarkLabel(readSpreadabilityLabel);
        il.Emit(OpCodes.Ldloc, elementLocal);
        il.Emit(OpCodes.Ldsfld, runtime.Symbols.IsConcatSpreadable);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Index);
        il.Emit(OpCodes.Stloc, spreadValueLocal);

        var defaultSpreadabilityLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, spreadValueLocal);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brtrue, defaultSpreadabilityLabel);
        il.Emit(OpCodes.Ldloc, spreadValueLocal);
        il.Emit(OpCodes.Call, runtime.Booleans.IsTruthy);
        il.Emit(OpCodes.Stloc, spreadableLocal);
        il.Emit(OpCodes.Br, spreadabilityKnownLabel);

        il.MarkLabel(defaultSpreadabilityLabel);
        // IsArray recursively unwraps proxies and rejects revoked proxies.
        il.Emit(OpCodes.Ldloc, elementLocal);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.IsArray);
        il.Emit(OpCodes.Stloc, spreadableLocal);
        il.MarkLabel(spreadabilityKnownLabel);

        var spreadElementLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, spreadableLocal);
        il.Emit(OpCodes.Brtrue, spreadElementLabel);
        // Non-spreadable E is appended as one value.
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ldloc, elementLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.Emit(OpCodes.Br, advance);

        il.MarkLabel(spreadElementLabel);
        // len = ToLength(Get(E, "length")). Keep it as double so the
        // 2^53-1 limit is checked before any bounded CLR allocation.
        var lengthLocal = il.DeclareLocal(_types.Double);
        var rawLengthLocal = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Ldloc, elementLocal);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Call, runtime.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Stloc, rawLengthLocal);

        var lengthZeroLabel = il.DefineLabel();
        var lengthPositiveLabel = il.DefineLabel();
        var lengthReadyLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rawLengthLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNaN", _types.Double));
        il.Emit(OpCodes.Brtrue, lengthZeroLabel);
        il.Emit(OpCodes.Ldloc, rawLengthLocal);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Bgt, lengthPositiveLabel);
        il.MarkLabel(lengthZeroLabel);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Stloc, lengthLocal);
        il.Emit(OpCodes.Br, lengthReadyLabel);

        il.MarkLabel(lengthPositiveLabel);
        var lengthFiniteLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rawLengthLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsPositiveInfinity", _types.Double));
        il.Emit(OpCodes.Brfalse, lengthFiniteLabel);
        il.Emit(OpCodes.Ldc_R8, 9007199254740991.0);
        il.Emit(OpCodes.Stloc, lengthLocal);
        il.Emit(OpCodes.Br, lengthReadyLabel);
        il.MarkLabel(lengthFiniteLabel);
        il.Emit(OpCodes.Ldloc, rawLengthLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Floor", _types.Double));
        il.Emit(OpCodes.Ldc_R8, 9007199254740991.0);
        var lengthBelowMaxLabel = il.DefineLabel();
        il.Emit(OpCodes.Ble_Un, lengthBelowMaxLabel);
        il.Emit(OpCodes.Ldc_R8, 9007199254740991.0);
        il.Emit(OpCodes.Stloc, lengthLocal);
        il.Emit(OpCodes.Br, lengthReadyLabel);
        il.MarkLabel(lengthBelowMaxLabel);
        il.Emit(OpCodes.Ldloc, rawLengthLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Floor", _types.Double));
        il.Emit(OpCodes.Stloc, lengthLocal);
        il.MarkLabel(lengthReadyLabel);

        // If n + len exceeds max-safe-integer, concat throws TypeError.
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldloc, lengthLocal);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldc_R8, 9007199254740991.0);
        var lengthWithinLimitLabel = il.DefineLabel();
        il.Emit(OpCodes.Ble_Un, lengthWithinLimitLabel);
        GuestErrorEmitter.ThrowTypeError(il, runtime, "Array.prototype.concat result exceeds maximum safe integer");
        il.MarkLabel(lengthWithinLimitLabel);

        // Copy present properties and advance across absent ones as holes.
        var copyIndexLocal = il.DeclareLocal(_types.Int32);
        var copyKeyLocal = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, copyIndexLocal);
        var copyLoopLabel = il.DefineLabel();
        var copyDoneLabel = il.DefineLabel();
        il.MarkLabel(copyLoopLabel);
        il.Emit(OpCodes.Ldloc, copyIndexLocal);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldloc, lengthLocal);
        il.Emit(OpCodes.Bge_Un, copyDoneLabel);
        il.Emit(OpCodes.Ldloca, copyIndexLocal);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int32, "ToString"));
        il.Emit(OpCodes.Stloc, copyKeyLocal);

        var copyHoleLabel = il.DefineLabel();
        var copyAddedLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, elementLocal);
        il.Emit(OpCodes.Ldloc, copyKeyLocal);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.HasArrayLikeProperty);
        il.Emit(OpCodes.Brfalse, copyHoleLabel);
        il.Emit(OpCodes.Ldloc, resultLocal);
        var concatListElement = il.DefineLabel();
        var concatElementReady = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, elementLocal);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brtrue, concatListElement);
        il.Emit(OpCodes.Ldloc, elementLocal);
        il.Emit(OpCodes.Ldloc, copyKeyLocal);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Br, concatElementReady);
        il.MarkLabel(concatListElement);
        il.Emit(OpCodes.Ldloc, elementLocal);
        il.Emit(OpCodes.Ldloc, copyIndexLocal);
        il.Emit(OpCodes.Box, _types.Int32);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Index);
        il.MarkLabel(concatElementReady);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.Emit(OpCodes.Br, copyAddedLabel);
        il.MarkLabel(copyHoleLabel);
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.MarkLabel(copyAddedLabel);
        il.Emit(OpCodes.Ldloc, copyIndexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, copyIndexLocal);
        il.Emit(OpCodes.Br, copyLoopLabel);
        il.MarkLabel(copyDoneLabel);

        il.MarkLabel(advance);
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, idxLocal);
        il.Emit(OpCodes.Br, loopStart);

        il.MarkLabel(loopEnd);
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits a length snapshot for array-like iterator helpers.
    /// Iterator-helper companion to <see cref="DeclareArrayLikeMaterialize"/>:
    /// for dictionary, object and arguments receivers, returns a placeholder
    /// list with the snapshotted length. Short-circuit helpers carry the
    /// arguments length in an empty arguments object. The
    /// dispatch site has already stored the receiver in
    /// <c>_currentArrayLikeReceiver</c>; iterator helpers calling
    /// <see cref="EmitLoadArrayLikeElement"/> re-read each slot via
    /// <c>$Runtime.GetProperty</c> per iteration so that ECMA-262 23.1.3.*
    /// element-read ordering (getter at index N mutating index N+1 must be
    /// observed) is honored. Array storage supplies a length snapshot directly.
    /// Strings and other eager receivers delegate to ArrayLikeMaterialize.
    /// </summary>
    internal void DeclareArrayLikeMaterializeForIteration(TypeBuilder typeBuilder, EmittedArrayOperationsRuntime arrays)
    {
        arrays.MaterializeForIteration = typeBuilder.DefineMethod(
            "ArrayLikeMaterializeForIteration",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.ListOfObject,
            [_types.Object, _types.Boolean, _types.Object]
        );
    }

    private void EmitArrayLikeMaterializeForIteration(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = runtime.ArrayOperations.MaterializeForIteration;
        var il = method.GetILGenerator();

        // null/undefined → throw via the existing materializer (it handles the
        // ToObject(null) TypeError uniformly).
        var delegateLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, delegateLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brtrue, delegateLabel);

        // Dynamic prototype calls can receive a packed numeric $Array whose
        // List storage is empty. Materialize that storage before snapshotting
        // the iteration length; otherwise the callback is never invoked.
        var notPackedArray = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.ArrayStorage.Type);
        il.Emit(OpCodes.Brfalse, notPackedArray);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, runtime.ArrayStorage.Type);
        il.Emit(OpCodes.Callvirt, runtime.ArrayStorage.EnsureBoxed);
        il.MarkLabel(notPackedArray);

        // Arguments inherits List<object>, but its length and indexed
        // properties are independent of the backing list.
        var lazyObject = il.DefineLabel();
        if (_features.UsesArguments)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, runtime.Arguments.Type);
            il.Emit(OpCodes.Brtrue, lazyObject);
        }

        // Array/List receivers can carry index accessors installed by
        // defineProperty and inherited indexed properties. Snapshot their raw
        // storage to preserve the iteration length while LoadArrayLikeElement re-reads observable
        // slots from the original receiver on each iteration.
        var notListReceiver = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brfalse, notListReceiver);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.IEnumerableOfObject);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, _types.IEnumerableOfObject));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notListReceiver);

        // Lazy-eligible: Dictionary<string, object> — pre-detect holes via
        // ContainsKey without invoking getters. Iteration still reads each
        // indexed property live.
        var notDict = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brfalse, notDict);
        EmitLazyMaterializePath(il, runtime, holeAware: true);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDict);

        // $Object and $Arguments need only the length. Iterator helpers
        // check indexed properties when they visit each slot.
        var notTSObject = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSObject);
        il.MarkLabel(lazyObject);
        EmitLazyMaterializePath(il, runtime, holeAware: false, allowArgumentsLength: true);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notTSObject);

        // Compact ordinary-object carriers can acquire indexed descriptors
        // and fields while an Array algorithm is running. Keep only the
        // snapshotted length here; LoadArrayLikeElement performs live
        // HasProperty/Get operations for each index.
        var notCompactRecord = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.Records.MarkerInterface);
        il.Emit(OpCodes.Brfalse, notCompactRecord);
        EmitLazyMaterializePath(il, runtime, holeAware: false);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notCompactRecord);

        // Eager paths (strings, object arrays, primitives, null/undefined)
        // defer to ArrayLikeMaterialize.
        il.MarkLabel(delegateLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.Materialize);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Copying-array companion to ArrayLikeMaterializeForIteration. Descriptor-
    /// capable receivers stay lazy so indexed getters run exactly once in the
    /// consuming algorithm, while their single length read also enforces the
    /// ArrayCreate 2^32-1 limit.
    /// </summary>
    private void EmitArrayLikeMaterializeForCopy(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = typeBuilder.DefineMethod(
            "ArrayLikeMaterializeForCopy",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.ListOfObject,
            [_types.Object]);
        runtime.ArrayOperations.MaterializeForCopy = method;

        var il = method.GetILGenerator();

        var notDict = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brfalse, notDict);
        EmitLazyMaterializePath(il, runtime, holeAware: true, rejectOverArrayLength: true);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDict);

        var notTSObject = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSObject);
        EmitLazyMaterializePath(il, runtime, holeAware: false, rejectOverArrayLength: true);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notTSObject);

        if (_features.UsesArguments)
        {
            var notArguments = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, runtime.Arguments.Type);
            il.Emit(OpCodes.Brfalse, notArguments);
            EmitLazyMaterializePath(il, runtime, holeAware: false, copyArguments: true);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notArguments);
        }

        // Arrays, strings, and primitive wrappers have bounded CLR
        // storage and retain the established materialization behavior.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.MaterializeForIteration);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Reads and coerces <c>length</c> from arg0, then allocates a list of
    /// placeholders. The hole-aware dictionary path identifies missing
    /// entries without invoking getters. The dispatch site stores the
    /// receiver in <c>_currentArrayLikeReceiver</c> for live indexed reads.
    /// </summary>
    private void EmitLazyMaterializePath(
        ILGenerator il,
        EmittedRuntime runtime,
        bool holeAware,
        bool rejectOverArrayLength = false,
        bool allowArgumentsLength = false,
        bool copyArguments = false)
    {
        var lenLocal = il.DeclareLocal(_types.Int32);
        var listLocal = il.DeclareLocal(_types.ListOfObject);
        var idxLocal = il.DeclareLocal(_types.Int32);
        var dLocal = il.DeclareLocal(_types.Double);

        // d = ToNumber(GetProperty(receiver, "length"))
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Call, runtime.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Stloc, dLocal);

        if (rejectOverArrayLength || copyArguments)
        {
            var withinArrayLimit = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, dLocal);
            if (copyArguments)
                il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Truncate", _types.Double));
            il.Emit(OpCodes.Ldc_R8, copyArguments ? (double)Array.MaxLength : uint.MaxValue);
            // NaN is unordered and becomes length zero below; finite values at
            // or below the maximum are valid. Positive infinity and larger
            // finite values require ArrayCreate to throw RangeError.
            il.Emit(OpCodes.Ble_Un, withinArrayLimit);
            GuestErrorEmitter.ThrowRangeError(il, runtime, "Invalid array length");
            il.MarkLabel(withinArrayLimit);
        }

        if (_features.UsesArguments && allowArgumentsLength)
        {
            // map allocates a result of the source length. After the single
            // observable length read, validate the callback before capacity.
            var supported = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Brfalse, supported);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, runtime.Arguments.Type);
            il.Emit(OpCodes.Brfalse, supported);
            EmitThrowIfCallbackNotCallable(il, runtime, 2, "Array.prototype.map");
            il.Emit(OpCodes.Ldloc, dLocal);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Truncate", _types.Double));
            il.Emit(OpCodes.Ldc_R8, (double)Array.MaxLength);
            il.Emit(OpCodes.Ble_Un, supported);
            GuestErrorEmitter.ThrowRangeError(il, runtime, "Invalid array length");
            il.MarkLabel(supported);
        }

        // NaN → 0
        var afterLen = il.DefineLabel();
        var notNaN = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brtrue, notNaN);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);
        il.MarkLabel(notNaN);

        // +Inf → 1<<20 cap (matches ArrayLikeMaterialize's existing clamp)
        var notPosInf = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsPositiveInfinity", [_types.Double])!);
        il.Emit(OpCodes.Brfalse, notPosInf);
        il.Emit(OpCodes.Ldc_I4, 1 << 20);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);
        il.MarkLabel(notPosInf);

        // -Inf → 0
        var notNegInf = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, dLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNegativeInfinity", [_types.Double])!);
        il.Emit(OpCodes.Brfalse, notNegInf);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lenLocal);
        il.Emit(OpCodes.Br, afterLen);
        il.MarkLabel(notNegInf);

        EmitClampMaterializedLength(il, runtime, dLocal, lenLocal, afterLen, allowArgumentsLength || copyArguments);
        il.MarkLabel(afterLen);

        if (_features.UsesArguments && allowArgumentsLength)
        {
            // Short-circuit helpers need a stable length but may visit only
            // one index. Carry the length in an empty Arguments snapshot.
            var materializeSlots = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brfalse, materializeSlots);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, runtime.Arguments.Type);
            il.Emit(OpCodes.Brfalse, materializeSlots);
            il.Emit(OpCodes.Newobj, runtime.Arguments.DefaultCtor);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Call, runtime.Arguments.DefineLength);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(materializeSlots);
        }

        // list = new List<object>(len)
        il.Emit(OpCodes.Ldloc, lenLocal);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, _types.Int32));
        il.Emit(OpCodes.Stloc, listLocal);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, idxLocal);
        var fillLoop = il.DefineLabel();
        var fillDone = il.DefineLabel();

        if (holeAware)
        {
            // Dict path: probe ContainsKey AND PDS for each idx. ContainsKey
            // catches direct entries (`obj[k] = v`); PDS catches accessor-
            // defined slots (`Object.defineProperty(obj, k, {get/set: ...})`).
            // Either is "present" — push null placeholder so
            // LoadArrayLikeElement re-reads via GetProperty (firing the
            // getter for accessors). Neither → push $ArrayHole so
            // the iterator skips. Crucially, neither check fires the
            // getter, preserving lazy semantics (issue #90).
            var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
            il.Emit(OpCodes.Stloc, dictLocal);

            var containsKey = _types.GetMethod(_types.DictionaryStringObject,
                "ContainsKey", [_types.String])!;

            var keyStrLocal = il.DeclareLocal(_types.String);

            il.MarkLabel(fillLoop);
            il.Emit(OpCodes.Ldloc, idxLocal);
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Bge, fillDone);

            // keyStr = idx.ToString()
            il.Emit(OpCodes.Ldloca, idxLocal);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", Type.EmptyTypes)!);
            il.Emit(OpCodes.Stloc, keyStrLocal);

            var present = il.DefineLabel();
            var afterAdd = il.DefineLabel();

            // dict.ContainsKey(keyStr)?
            il.Emit(OpCodes.Ldloc, dictLocal);
            il.Emit(OpCodes.Ldloc, keyStrLocal);
            il.Emit(OpCodes.Callvirt, containsKey);
            il.Emit(OpCodes.Brtrue, present);

            // PDSGetPropertyDescriptor(dict, keyStr) — non-null = accessor present
            il.Emit(OpCodes.Ldloc, dictLocal);
            il.Emit(OpCodes.Ldloc, keyStrLocal);
            il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Brtrue, present);

            // Absent: list.Add($ArrayHole.Instance)
            il.Emit(OpCodes.Ldloc, listLocal);
            il.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
            il.Emit(OpCodes.Br, afterAdd);

            il.MarkLabel(present);
            // Present: list.Add(null) — LoadArrayLikeElement overrides via GetProperty
            il.Emit(OpCodes.Ldloc, listLocal);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
            il.MarkLabel(afterAdd);

            il.Emit(OpCodes.Ldloc, idxLocal);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, idxLocal);
            il.Emit(OpCodes.Br, fillLoop);
            il.MarkLabel(fillDone);
        }
        else
        {
            // TSObject path: all-null placeholder, no hole detection.
            il.MarkLabel(fillLoop);
            il.Emit(OpCodes.Ldloc, idxLocal);
            il.Emit(OpCodes.Ldloc, lenLocal);
            il.Emit(OpCodes.Bge, fillDone);
            il.Emit(OpCodes.Ldloc, listLocal);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
            il.Emit(OpCodes.Ldloc, idxLocal);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, idxLocal);
            il.Emit(OpCodes.Br, fillLoop);
            il.MarkLabel(fillDone);
        }

        // The dispatch site has already stored the receiver in
        // _currentArrayLikeReceiver; LoadArrayLikeElement reads it. Leave the
        // placeholder list on the stack for the caller's Ret.
        il.Emit(OpCodes.Ldloc, listLocal);
    }

    private void EmitClampMaterializedLength(
        ILGenerator il, EmittedRuntime runtime, LocalBuilder numberLocal,
        LocalBuilder lengthLocal, Label done, bool allowArgumentsLength)
    {
        il.Emit(OpCodes.Ldloc, numberLocal);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, lengthLocal);
        il.Emit(OpCodes.Ldloc, lengthLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        var nonnegative = il.DefineLabel();
        il.Emit(OpCodes.Bge, nonnegative);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, lengthLocal);
        il.MarkLabel(nonnegative);

        // Arguments previously materialized up to its full int length.
        if (_features.UsesArguments && allowArgumentsLength)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, runtime.Arguments.Type);
            il.Emit(OpCodes.Brtrue, done);
        }

        il.Emit(OpCodes.Ldloc, lengthLocal);
        il.Emit(OpCodes.Ldc_I4, 1 << 20);
        il.Emit(OpCodes.Ble, done);
        il.Emit(OpCodes.Ldc_I4, 1 << 20);
        il.Emit(OpCodes.Stloc, lengthLocal);
    }

    /// <summary>
    /// Emits <c>$Runtime.LoadArrayLikeElement(List&lt;object&gt; list, int idx) -&gt; object</c>.
    /// Replaces the direct <c>list[idx]</c> callvirt in iterator-helper IL.
    /// Uses the dispatch-site-set <c>_currentArrayLikeReceiver</c>, or the list
    /// argument for a direct array-method call. Descriptor-capable receivers
    /// re-read the observable slot through <c>$Runtime.GetProperty</c> for
    /// per-iteration accessor and prototype side effects (issue #90).
    /// </summary>
    /// <remarks>
    /// The type check disambiguates the two roles of
    /// <c>_currentArrayLikeReceiver</c>: it's also read by
    /// <see cref="EmitCallbackArgsAndInvoke"/> as the callback's array-slot
    /// arg. We can't tell from the field alone whether dispatch chose the
    /// lazy or the eager materializer. Strings and other non-lazy receivers
    /// are fully populated by the eager materializer, so
    /// falling through to <c>list[idx]</c> remains correct for them.
    /// </remarks>
    internal void DeclareLoadArrayLikeElement(TypeBuilder typeBuilder, EmittedArrayOperationsRuntime arrays)
    {
        arrays.LoadArrayLikeElement = typeBuilder.DefineMethod(
            "LoadArrayLikeElement",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.ListOfObject, _types.Int32]
        );
    }

    private void EmitLoadArrayLikeElement(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = runtime.ArrayOperations.LoadArrayLikeElement;
        var il = method.GetILGenerator();

        var rcvrLocal = il.DeclareLocal(_types.Object);
        var listValLocal = il.DeclareLocal(_types.Object);
        var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        var keyStrLocal = il.DeclareLocal(_types.String);
        var dictValLocal = il.DeclareLocal(_types.Object);
        var pdsDescLocal = il.DeclareLocal(runtime.DescriptorStorage.DescriptorType);
        var returnListValLabel = il.DefineLabel();
        var returnHoleLabel = il.DefineLabel();
        var loadArrayPropertyLabel = il.DefineLabel();

        // listVal = idx < list.Count ? list[idx] : $ArrayHole. A getter at an
        // earlier index may shrink the backing list while the algorithm keeps
        // iterating to its snapshotted length; the now-missing own slot must
        // become a hole (and may still resolve through the prototype), not a
        // CLR ArgumentOutOfRangeException.
        var loadListValue = il.DefineLabel();
        var listValueReady = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Blt, loadListValue);
        il.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
        il.Emit(OpCodes.Stloc, listValLocal);
        il.Emit(OpCodes.Br, listValueReady);
        il.MarkLabel(loadListValue);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Item").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, listValLocal);
        il.MarkLabel(listValueReady);

        // var rcvr = _currentArrayLikeReceiver ?? list. Direct array method
        // calls bypass the generic dispatcher that initializes the field, but
        // arg0 is still their original observable receiver.
        il.Emit(OpCodes.Ldsfld, runtime.ArrayOperations.CurrentReceiverField);
        il.Emit(OpCodes.Stloc, rcvrLocal);
        var haveReceiverLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Brtrue, haveReceiverLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, rcvrLocal);
        il.MarkLabel(haveReceiverLabel);

        // Array/List paths read the original receiver. The materialized list
        // can snapshot the iteration length, but its old data slots must not
        // hide deletions, writes, or inherited values exposed by a callback.
        var notTSArrayReceiver = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Isinst, runtime.ArrayStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSArrayReceiver);
        il.Emit(OpCodes.Ldarga_S, (byte)1);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, keyStrLocal);
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Ldloc, keyStrLocal);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.HasArrayLikeProperty);
        il.Emit(OpCodes.Brfalse, returnHoleLabel);
        il.Emit(OpCodes.Br, loadArrayPropertyLabel);
        il.MarkLabel(notTSArrayReceiver);

        // Plain compiled arrays use the same live property protocol.
        var notListReceiver = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brfalse, notListReceiver);
        il.Emit(OpCodes.Ldarga_S, (byte)1);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, keyStrLocal);
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Ldloc, keyStrLocal);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.HasArrayLikeProperty);
        il.Emit(OpCodes.Brfalse, returnHoleLabel);
        il.MarkLabel(loadArrayPropertyLabel);
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Ldloc, keyStrLocal);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notListReceiver);

        // Dict path: per-iteration HasProperty check via TryGetValue + PDS.
        // - dict._fields hit: return value directly (fast path for plain
        //   `obj[k] = v` data entries; SetIndex routes accessor writes through
        //   SetProperty so _fields and PDS are mutually exclusive for any
        //   given key).
        // - PDS hit: invoke GetProperty so the accessor's get function fires
        //   (also handles accessors dynamically added during iteration —
        //   Test262 -b-X tests).
        // - Neither: return $ArrayHole so SkipIfHole skips this slot.
        // This re-check supersedes the materializer's static pre-detection
        // (which can't see slots added during iteration).
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        var notDict = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notDict);
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Stloc, dictLocal);
        // keyStr = idx.ToString()
        il.Emit(OpCodes.Ldarga_S, (byte)1);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, keyStrLocal);
        // if (dict.TryGetValue(keyStr, out dictVal)) return dictVal;
        var tryGetValue = _types.GetMethod(_types.DictionaryStringObject,
            "TryGetValue",
            [_types.String, _types.Object.MakeByRefType()])!;
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldloc, keyStrLocal);
        il.Emit(OpCodes.Ldloca, dictValLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue);
        var notInDict = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notInDict);
        il.Emit(OpCodes.Ldloc, dictValLocal);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notInDict);
        // Not in dict._fields: check own PDS for accessor descriptor.
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldloc, keyStrLocal);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, pdsDescLocal);
        il.Emit(OpCodes.Ldloc, pdsDescLocal);
        var noOwnPds = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, noOwnPds);
        // Own PDS descriptor exists — fire GetProperty so the accessor runs
        // and any throw propagates. Note: an own accessor with no `get`
        // returns undefined; we propagate that undefined (HasProperty is
        // still true) instead of treating it as a hole.
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldloc, keyStrLocal);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noOwnPds);
        // Not own (neither in _fields nor own PDS). ECMA-262 7.3.10
        // HasProperty walks the prototype chain — invoke the existence-only
        // helper so we distinguish HasProperty=true (callback fires with
        // value, even if undefined from a set-only accessor or a getter
        // returning undefined) from HasProperty=false (skip via $ArrayHole).
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldloc, keyStrLocal);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.HasArrayLikeProperty);
        il.Emit(OpCodes.Brfalse, returnHoleLabel);
        // Found somewhere on the chain — fire GetProperty (which walks the
        // chain itself and invokes accessors).
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldloc, keyStrLocal);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDict);

        // $Object path: same own-or-chain HasProperty check as Dict, then
        // either fire GetProperty (which fires the get accessor / walks the
        // chain) or signal hole. Pre-fix this branch unconditionally invoked
        // GetProperty regardless of HasProperty, which matched baseline
        // TSObject materializer behavior but skipped the spec-correct
        // distinction; with HasArrayLikeProperty, callbacks correctly fire
        // for inherited set-only accessors (val=undefined) and skip for
        // truly absent slots.
        var notTSObject = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Isinst, runtime.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSObject);
        var tsoKeyStrLocal = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldarga_S, (byte)1);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, tsoKeyStrLocal);
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Ldloc, tsoKeyStrLocal);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.HasArrayLikeProperty);
        il.Emit(OpCodes.Brfalse, returnHoleLabel);
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Ldloc, tsoKeyStrLocal);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Ret);

        // Compact ordinary-object carriers use the same live protocol as
        // $Object. Their placeholder list contains no element values; query
        // the original receiver on every iteration so accessors, deletions,
        // and newly added indexed properties remain observable.
        il.MarkLabel(notTSObject);
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Isinst, runtime.Records.MarkerInterface);
        il.Emit(OpCodes.Brfalse, returnListValLabel);
        il.Emit(OpCodes.Ldarga_S, (byte)1);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, tsoKeyStrLocal);
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Ldloc, tsoKeyStrLocal);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.HasArrayLikeProperty);
        il.Emit(OpCodes.Brfalse, returnHoleLabel);
        il.Emit(OpCodes.Ldloc, rcvrLocal);
        il.Emit(OpCodes.Ldloc, tsoKeyStrLocal);
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnHoleLabel);
        il.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnListValLabel);
        il.Emit(OpCodes.Ldloc, listValLocal);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits <c>$Runtime.HasArrayLikeProperty(object obj, string key) -&gt; bool</c>:
    /// existence-only check (no get accessors fire) for the iterator-helper
    /// element loader. Walks own dict._fields, own PDS, then prototype chain
    /// (Dict and $Object) via PDSGetPrototype until null. Used by
    /// <see cref="EmitLoadArrayLikeElement"/> to distinguish ECMA-262
    /// HasProperty=false (absent → return $ArrayHole) from HasProperty=true
    /// with undefined value (present → callback fires with undefined).
    /// </summary>
    internal void DeclareHasArrayLikeProperty(TypeBuilder typeBuilder, EmittedArrayOperationsRuntime arrays)
    {
        arrays.HasArrayLikeProperty = typeBuilder.DefineMethod(
            "HasArrayLikeProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.String]
        );
    }

    private void EmitHasArrayLikeProperty(TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = runtime.ArrayOperations.HasArrayLikeProperty;
        var il = method.GetILGenerator();

        var currentLocal = il.DeclareLocal(_types.Object);
        var dictTmpLocal = il.DeclareLocal(_types.DictionaryStringObject);
        var loopStart = il.DefineLabel();
        var checkObjectPrototypeLabel = il.DefineLabel();
        var trueLabel = il.DefineLabel();
        var falseLabel = il.DefineLabel();

        // current = obj. Track whether we've already inspected
        // ObjectPrototypeField — once obj's explicit chain runs out
        // (PDSGetPrototype returns null) we look there one final time, the
        // same fallback GetProperty uses for default-prototype Dicts.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, currentLocal);

        il.MarkLabel(loopStart);
        // if (current == null) → check Object.prototype as final fallback
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Brfalse, checkObjectPrototypeLabel);

        // Proxy [[HasProperty]] is observable and must dispatch the `has`
        // trap. This also applies when a proxy appears later in the receiver's
        // prototype chain.
        var notProxyLabel = il.DefineLabel();
        EmitProxyHasCheck(
            il,
            () => il.Emit(OpCodes.Ldloc, currentLocal),
            () => il.Emit(OpCodes.Ldarg_1),
            notProxyLabel,
            runtime.Operators,
            new ProxyHasCheckInputs(
                runtime.Booleans,
                runtime.ReflectedMethods.InvokeUnwrapped,
                runtime.ObjectDescriptors,
                runtime.ObjectRead,
                runtime.ObjectState,
                NativeProxyRejection: runtime.ReflectedMethods.NativeProxyRejection
            )
        );
        il.MarkLabel(notProxyLabel);

        // Date/Error/function/built-in singleton receivers store expando
        // properties in the shared descriptor store rather than a visible
        // Dictionary or $Object field bag. HasProperty must inspect that
        // store for every receiver shape before entering specialized storage.
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Brtrue, trueLabel);

        // Dict branch: ContainsKey OR PDS
        var notDictLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brfalse, notDictLabel);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Stloc, dictTmpLocal);
        // dict.ContainsKey(key)
        il.Emit(OpCodes.Ldloc, dictTmpLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", [_types.String])!);
        il.Emit(OpCodes.Brtrue, trueLabel);
        // PDSGetPropertyDescriptor(current, key) — non-null = own accessor.
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Brtrue, trueLabel);
        // Walk prototype: current = PDSGetPrototype(current)
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPrototype);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(notDictLabel);

        // $Object branch: TSObjectHasProperty for own check, then chain walk.
        var notTSObjectLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Isinst, runtime.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSObjectLabel);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Castclass, runtime.ObjectStorage.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, runtime.ObjectStorage.HasProperty);
        il.Emit(OpCodes.Brtrue, trueLabel);
        // PDS check on TSObject too — defineProperty on a $Object lands in PDS.
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Brtrue, trueLabel);
        // Walk prototype
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPrototype);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(notTSObjectLabel);

        // Other emitted ordinary-object carriers (notably compact records)
        // expose their own properties through $IHasFields rather than a
        // Dictionary or $Object field bag.  Generic Array algorithms perform
        // HasProperty on the live receiver for every index, so consult that
        // interface before walking the receiver's prototype chain.  This is
        // also an existence-only operation: null/undefined-valued slots remain
        // present without invoking any getter.
        var notIHasFieldsLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Isinst, runtime.ObjectFields.Interface);
        il.Emit(OpCodes.Brfalse, notIHasFieldsLabel);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Castclass, runtime.ObjectFields.Interface);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, runtime.ObjectFields.HasProperty);
        il.Emit(OpCodes.Brtrue, trueLabel);
        il.MarkLabel(notIHasFieldsLabel);

        // $Array branch: check a real (non-hole) own index, then continue via
        // its intrinsic/custom prototype when absent.
        var notTSArrayLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Isinst, runtime.ArrayStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSArrayLabel);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Brtrue, trueLabel);
        var tsArrayIdxLocal = il.DeclareLocal(_types.Int64);
        var tsArrayWalkPrototype = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, tsArrayIdxLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int64, "TryParse", [_types.String, _types.Int64.MakeByRefType()])!);
        il.Emit(OpCodes.Brfalse, tsArrayWalkPrototype);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Castclass, runtime.ArrayStorage.Type);
        il.Emit(OpCodes.Ldloc, tsArrayIdxLocal);
        il.Emit(OpCodes.Callvirt, runtime.ArrayStorage.HasIndex);
        il.Emit(OpCodes.Brtrue, trueLabel);
        il.MarkLabel(tsArrayWalkPrototype);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Call, runtime.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(notTSArrayLabel);

        // List<object> branch: when the prototype chain walks into
        // an array (e.g., `foo.prototype = new Array(1,2,3); var f = new foo();
        // f.forEach(cb)` — `f`'s prototype IS the array, and array indices
        // count as inherited "own" properties). Numeric key + in-range index
        // → HasProperty true.
        var notListLabel = il.DefineLabel();
        var walkListPrototypeLabel = il.DefineLabel();
        var listForCheckLocal = il.DeclareLocal(_types.ListOfObject);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brfalse, notListLabel);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);
        il.Emit(OpCodes.Stloc, listForCheckLocal);

        // Indexed accessors installed on arrays/arguments are own properties
        // even though their fast backing slot is a hole. Check PDS before the
        // dense-storage probe so generic algorithms such as concat observe
        // accessor getters instead of treating the index as absent.
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Brtrue, trueLabel);

        var checkListIndex = il.DefineLabel();
        il.MarkLabel(checkListIndex);
        // Try parsing key as int. If it parses to a non-negative idx < count,
        // HasProperty true.
        var listIdxLocal = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, listIdxLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "TryParse", [_types.String, _types.Int32.MakeByRefType()])!);
        il.Emit(OpCodes.Brfalse, walkListPrototypeLabel);
        il.Emit(OpCodes.Ldloc, listIdxLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Blt, walkListPrototypeLabel);
        il.Emit(OpCodes.Ldloc, listIdxLocal);
        il.Emit(OpCodes.Ldloc, listForCheckLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Bge, walkListPrototypeLabel);
        il.Emit(OpCodes.Ldloc, listForCheckLocal);
        il.Emit(OpCodes.Ldloc, listIdxLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Item").GetGetMethod()!);
        il.Emit(OpCodes.Isinst, runtime.ArrayStorage.HoleType);
        il.Emit(OpCodes.Brtrue, walkListPrototypeLabel);
        il.Emit(OpCodes.Br, trueLabel);

        il.MarkLabel(walkListPrototypeLabel);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Call, runtime.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Br, loopStart);

        il.MarkLabel(notListLabel);

        // Primitive wrappers expose indexed/string data through their
        // intrinsic prototypes. Mirror GetProperty's boxing semantics so
        // borrowed searches see Boolean.prototype / Number.prototype fields,
        // and string character indices count as present own properties.
        var notStringPrimitive = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, notStringPrimitive);
        var stringIndexLocal = il.DeclareLocal(_types.Int32);
        var walkStringPrototype = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, stringIndexLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "TryParse", [_types.String, _types.Int32.MakeByRefType()])!);
        il.Emit(OpCodes.Brfalse, walkStringPrototype);
        il.Emit(OpCodes.Ldloc, stringIndexLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Blt, walkStringPrototype);
        il.Emit(OpCodes.Ldloc, stringIndexLocal);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetGetMethod()!);
        il.Emit(OpCodes.Blt, trueLabel);
        il.MarkLabel(walkStringPrototype);
        il.Emit(OpCodes.Ldsfld, runtime.Strings.PrototypeField);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(notStringPrimitive);

        var notBooleanPrimitive = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brfalse, notBooleanPrimitive);
        il.Emit(OpCodes.Ldsfld, runtime.Booleans.PrototypeField);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(notBooleanPrimitive);

        var notNumberPrimitive = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, notNumberPrimitive);
        il.Emit(OpCodes.Ldsfld, runtime.Numbers.PrototypeField);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(notNumberPrimitive);

        // RegExp instances have an intrinsic RegExp.prototype even though
        // that relationship is not represented by a per-instance PDS entry.
        // Generic Array algorithms use HasProperty before Get, so walk that
        // singleton explicitly for indexed properties installed by user code.
        if (runtime.RegExps.Implementation is not null)
        {
            var notRegExpInstance = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, currentLocal);
            il.Emit(OpCodes.Isinst, runtime.RegExps.RequireImplementation().Type);
            il.Emit(OpCodes.Brfalse, notRegExpInstance);
            il.Emit(OpCodes.Call, runtime.RegExps.PopulatePrototype);
            il.Emit(OpCodes.Ldsfld, runtime.RegExps.Prototype);
            il.Emit(OpCodes.Stloc, currentLocal);
            il.Emit(OpCodes.Br, loopStart);
            il.MarkLabel(notRegExpInstance);
        }

        // Function objects have an intrinsic Function.prototype relationship
        // that is not represented by a per-instance PDS prototype. Generic
        // array algorithms call HasProperty before Get, so explicitly walk
        // the function prototype to observe inherited indexed properties.
        var notFunctionInstance = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Isinst, runtime.FunctionValues.Type);
        il.Emit(OpCodes.Brfalse, notFunctionInstance);
        il.Emit(OpCodes.Call, runtime.FunctionPrototypes.Populate);
        il.Emit(OpCodes.Ldsfld, runtime.FunctionPrototypes.Prototype);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(notFunctionInstance);

        var notBoundFunctionInstance = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Isinst, runtime.FunctionBindings.BoundType);
        il.Emit(OpCodes.Brfalse, notBoundFunctionInstance);
        il.Emit(OpCodes.Call, runtime.FunctionPrototypes.Populate);
        il.Emit(OpCodes.Ldsfld, runtime.FunctionPrototypes.Prototype);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(notBoundFunctionInstance);

        // Other object shapes can still carry an explicit PDS prototype.
        // Continue that chain before falling back to Object.prototype.
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPrototype);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Br, loopStart);

        // Default-prototype fallback: when the explicit PDS prototype chain
        // is exhausted, mirror GetProperty's check of the lazily-populated
        // ObjectPrototypeField singleton (where toString/valueOf/etc. live,
        // and where Test262 tests like `Object.prototype[0] = true` install
        // inherited indexed data properties — those would otherwise look
        // absent here).
        il.MarkLabel(checkObjectPrototypeLabel);
        il.Emit(OpCodes.Call, runtime.ObjectPrototypes.Populate);
        il.Emit(OpCodes.Ldsfld, runtime.ObjectPrototypes.Prototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", [_types.String])!);
        il.Emit(OpCodes.Brtrue, trueLabel);
        il.Emit(OpCodes.Ldsfld, runtime.ObjectPrototypes.Prototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Brtrue, trueLabel);
        il.Emit(OpCodes.Br, falseLabel);

        il.MarkLabel(trueLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(falseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }
}

