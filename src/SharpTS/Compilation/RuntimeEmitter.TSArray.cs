using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

/// <summary>
/// Emits the $Array class for standalone array support.
/// NOTE: Must stay in sync with SharpTS.Runtime.Types.SharpTSArray.
/// </summary>
/// <remarks>
/// Dense boxed storage is inherited from List&lt;object?&gt;; sparse entries and
/// packed-double storage are private fields of the emitted type. Construction
/// handles stay local, while callable declarations belong to ArrayStorage.
/// </remarks>
public partial class RuntimeEmitter
{
    // Construction metadata lives only while this $Array type is emitted.
    private sealed record ArrayConstruction(
        Type SparseType,
        ConstructorBuilder SparseConstructor,
        FieldBuilder SparseIndices,
        ArrayCollectionMethods Methods,
        FieldBuilder Sparse,
        FieldBuilder Length,
        FieldBuilder IsFrozen,
        FieldBuilder IsSealed,
        FieldBuilder NonExtensible,
        FieldBuilder NumStore,
        FieldBuilder NumCount,
        FieldBuilder IsNumeric);

    private sealed record ArrayCollectionMethods(
        MethodInfo SparseTryGetValue,
        MethodInfo SparseRemove,
        MethodInfo SparseSetItem,
        MethodInfo ListCountGetter,
        MethodInfo ListAdd,
        MethodInfo ListRemoveRange,
        MethodInfo ListGetItem,
        MethodInfo ListSetItem);

    private ArrayCollectionMethods CreateArrayCollectionMethods(Type sparseType)
    {
        var sparseTryGetValue = _types.GetMethod(sparseType, "TryGetValue", [_types.UInt32, _types.Object.MakeByRefType()])!;
        var sparseRemove = _types.GetMethod(sparseType, "Remove", [_types.UInt32])!;
        var sparseSetItem = _types.GetMethod(sparseType, "set_Item", [_types.UInt32, _types.Object])!;
        var listCountGetter = _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!;
        var listAdd = _types.GetMethod(_types.ListOfObject, "Add", [_types.Object])!;
        var listRemoveRange = _types.GetMethod(_types.ListOfObject, "RemoveRange", [_types.Int32, _types.Int32])!;
        var listGetItem = _types.GetMethod(_types.ListOfObject, "get_Item", [_types.Int32])!;
        var listSetItem = _types.GetMethod(_types.ListOfObject, "set_Item", [_types.Int32, _types.Object])!;
        return new ArrayCollectionMethods(
            sparseTryGetValue, sparseRemove, sparseSetItem,
            listCountGetter, listAdd, listRemoveRange, listGetItem, listSetItem);
    }

    private void EmitTSArrayClass(ModuleBuilder moduleBuilder, EmittedRuntime runtime)
    {
        var sparseType = _types.MakeGenericType(_types.DictionaryOpen, _types.UInt32, _types.Object);
        var methods = CreateArrayCollectionMethods(sparseType);

        // public class $Array : List<object?>
        //
        // Design rationale (Stage E.2 M2): $Array *inherits* from List<object?>
        // rather than owning one as a field. This matters because ~48 IL
        // emission sites throughout Compilation/ still do
        //   Isinst List<object?> → Castclass List<object?>
        // on JS array values. Inheritance makes those sites pass-through
        // automatically — the emitted `$Array` IS a List<object?> at the CLR
        // type-check level. M3's runtime-dispatch cleanup can then prefer the
        // long-indexed API incrementally, without each intermediate commit
        // breaking 100+ tests.
        //
        // The interpreter's SharpTSArray uses composition (owns a Deque<object?>)
        // because it's C# code and C# callers use its public API directly.
        // The emitted class has no such luxury — legacy IL emitters expect
        // List<object?> semantics and will keep expecting them until M3.
        //
        // Dense prefix = the inherited List's own storage (indices [0, Count)).
        // Sparse tail and true _length live in added fields. Past Stage-E,
        // base Count may diverge from _length once sparse writes occur; built-
        // in emitters that care use the explicit getters (Length / LongLength /
        // HasIndex) rather than falling through to base Count.
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$Array",
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
            _types.ListOfObject
        );
        runtime.ArrayStorage.Type = typeBuilder;

        // Sparse-aware fields. Dense boxed elements live in the inherited List.
        // Keep the optional sorted index on the sparse tail. Dense arrays
        // pay no additional per-instance storage for sparse enumeration.
        var tail = EmitTypeDefinitions.DefineType(moduleBuilder, "$SparseElements",
            TypeAttributes.NotPublic | TypeAttributes.Sealed, sparseType);
        var tailCtor = tail.DefineDefaultConstructor(MethodAttributes.Public);
        var indices = tail.DefineField("Indices", _types.MakeGenericType(_types.ListOpen, _types.UInt32),
            FieldAttributes.Assembly);
        tail.CreateType();
        var sparseField = typeBuilder.DefineField("_sparse", tail, FieldAttributes.Private);
        var lengthField = typeBuilder.DefineField("_length", _types.Int64, FieldAttributes.Private);
        var isFrozenField = typeBuilder.DefineField("_isFrozen", _types.Boolean, FieldAttributes.Private);
        var isSealedField = typeBuilder.DefineField("_isSealed", _types.Boolean, FieldAttributes.Private);
        var nonExtensibleField = typeBuilder.DefineField("_isNonExtensible", _types.Boolean, FieldAttributes.Private);
        // _tsArrayDenseField retired; every previous read-of-_dense is replaced
        // by a no-op (receiver is already the List via inheritance).

        // Packed-double storage defaults to boxed mode until a numeric constructor
        // or MarkNumeric selects it. EnsureBoxed materializes the inherited List.
        var numStoreField = typeBuilder.DefineField("_numStore", _types.DoubleArray, FieldAttributes.Private);
        var numCountField = typeBuilder.DefineField("_numCount", _types.Int32, FieldAttributes.Private);
        var isNumericField = typeBuilder.DefineField("_isNumeric", _types.Boolean, FieldAttributes.Private);
        var construction = new ArrayConstruction(
            sparseType, tailCtor, indices, methods, sparseField, lengthField, isFrozenField, isSealedField,
            nonExtensibleField, numStoreField, numCountField, isNumericField);

        // Define the deopt method up front (body emitted in
        // EmitTSArrayNumericAccessors) so the base-list methods below can guard
        // themselves with EmitTSArrayDeoptGuard — any boxed-representation access
        // on a numeric-mode array first materializes the unboxed store.
        runtime.ArrayStorage.EnsureBoxed = typeBuilder.DefineMethod("EnsureBoxed",
            MethodAttributes.Public | MethodAttributes.HideBySig, _types.Void, System.Type.EmptyTypes);

        EmitTSArrayConstructor(construction, typeBuilder, runtime.ArrayStorage);
        EmitTSArrayNumericLiteralConstructor(construction, typeBuilder, runtime.ArrayStorage);

        // Elements returns `this` (the inherited List<object?>). In practice
        // callers that cared about the sparse tail have migrated to the
        // long-indexed accessors (Get/Set/HasIndex/LongLength); Elements
        // remains for (a) call sites whose semantics are "get the dense
        // prefix as a List" (e.g. GroupBy, DNS results feed the list into
        // interop paths), and (b) as a semantic marker in emitted IL vs.
        // an opaque Castclass. Kept post-Stage E as a shallow forward-
        // compatible helper; safe because the dense prefix IS the instance.
        EmitTSArrayElementsProperty(construction, typeBuilder, runtime.ArrayStorage);

        // Private helpers emitted first — all public getters/methods below
        // call SyncLength to absorb mutations that went through inherited
        // List<T>.Add / Insert / RemoveAt (which bump base.Count without
        // touching our _length field). Without this sync, e.g. GroupBy's
        // `new $Array(list).Add(x)` path sees stale _length and reads return
        // undefined.
        var syncLength = EmitTSArraySyncLength(construction, typeBuilder, runtime);
        var materializeDense = EmitTSArrayMaterializeDense(construction, typeBuilder, runtime);
        var tryCollapseSparse = EmitTSArrayTryCollapseSparse(construction, typeBuilder, runtime.ArrayStorage);
        var getCore = EmitTSArrayGetCore(construction, typeBuilder, runtime.ArrayStorage);
        var setCore = EmitTSArraySetCore(construction, typeBuilder, runtime);
        var setCoreWithExtend = EmitTSArraySetCoreWithExtend(construction, typeBuilder, runtime, setCore);
        // Computed resets through erased array views can occur even without
        // a Promise runtime. Guarded Promise appends also use the invalidator.
        if (_features.UsesPropertyWrites || _features.UsesPromise)
            EmitTSArrayBoxedWrites(construction, typeBuilder, runtime.ArrayStorage, syncLength, setCoreWithExtend);
        _ = materializeDense;  // reserved for M5 mutator emitters

        EmitTSArrayLongLengthProperty(construction, typeBuilder, runtime.ArrayStorage, syncLength);
        EmitTSArrayLengthProperty(construction, typeBuilder, runtime.ArrayStorage, syncLength);
        // No custom Count property — inherited from List<object?>. The public
        // Count + interface ICollection<T>.Count / IReadOnlyCollection<T>.Count
        // all come from the base class. `arr.Count == arr._dense.Count`, which
        // matches pre-refactor semantics; callers wanting the full sparse
        // length use LongLength.

        EmitTSArrayIsFrozenProperty(construction, typeBuilder, runtime);
        EmitTSArrayIsSealedProperty(construction, typeBuilder, runtime);

        EmitTSArrayFreeze(construction, typeBuilder, runtime.ArrayStorage);
        EmitTSArraySeal(construction, typeBuilder, runtime.ArrayStorage);

        // Legacy int-indexed methods (pre-Stage-E surface; unchanged semantics).
        EmitTSArrayGet(construction, typeBuilder, runtime.ArrayStorage);
        EmitTSArraySet(construction, typeBuilder, runtime.ArrayStorage);

        EmitTSArrayHasIndex(construction, typeBuilder, runtime.ArrayStorage, syncLength);
        EmitNonListLength(construction, typeBuilder, runtime.ArrayStorage);
        EmitNextPresentIndex(construction, typeBuilder, runtime.ArrayStorage);
        EmitTSArrayGetRaw(construction, typeBuilder, runtime, getCore, syncLength);
        EmitTSArrayGetLong(construction, typeBuilder, runtime, getCore, syncLength);
        EmitTSArraySetLong(construction, typeBuilder, runtime, setCoreWithExtend, syncLength);
        EmitTSArraySetStrictLong(construction, typeBuilder, runtime, setCoreWithExtend, syncLength);
        EmitTSArraySetLength(construction, typeBuilder, runtime, tryCollapseSparse, syncLength);
        EmitTSArrayDeleteAt(construction, typeBuilder, runtime, syncLength);

        // Constructor-args overload for guest classes extending Array (#233) —
        // must be emitted after SetLength, whose MethodBuilder it calls.
        EmitTSArraySubclassConstructor(construction, typeBuilder, runtime);

        EmitTSArrayToString(construction, typeBuilder, runtime.ArrayStorage);
        // IList<object?> impl is inherited from List<object?> — no explicit
        // bridges needed (was the old composition-based approach).

        // Unboxed packed-double accessors (number[] unboxing project). Emitted
        // after SetLong (SetDouble delegates the boxed/gap paths to it). Mode is
        // never entered until creation/fast-path emission is wired, so these are
        // dead-but-valid IL today.
        EmitTSArrayNumericAccessors(construction, typeBuilder, runtime);
        EmitTSArrayRestConstruction(construction, typeBuilder, runtime);
        EmitTSArrayRestBuilderHelpers(construction, typeBuilder, runtime);

        typeBuilder.CreateType();
    }

    /// <summary>
    /// Prepends a deopt guard to a base-list method body: <c>if (_isNumeric)
    /// this.EnsureBoxed();</c>. Any method that reads/writes the inherited
    /// <c>List&lt;object?&gt;</c>, <c>_sparse</c>, or reconciles <c>_length</c>
    /// against base <c>Count</c> must call this first — in numeric mode the base
    /// list is empty and those operations would corrupt. Costs one field load +
    /// branch in the common boxed case (mode off); only numeric arrays pay the
    /// materialization. Idempotent (EnsureBoxed self-guards), so redundant
    /// guards across delegating methods are harmless.
    /// </summary>
    private void EmitTSArrayDeoptGuard(ArrayConstruction construction, ILGenerator il, EmittedArrayStorageRuntime arrays)
    {
        var skip = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsNumeric);
        il.Emit(OpCodes.Brfalse, skip);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, arrays.EnsureBoxed);
        il.MarkLabel(skip);
    }

    /// <summary>
    /// Emits, into ANY runtime helper (not just <c>$Array</c>'s own methods), a
    /// deopt of a numeric-mode <c>$Array</c> that the helper is about to read AS a
    /// base <c>List&lt;object?&gt;</c> directly — the generic-consumption sites that
    /// bypass <c>$Array</c>'s guarded methods because <c>$Array : List&lt;object?&gt;</c>
    /// (string coercion / JSON / <c>Object.*</c> / call-spread / …). <paramref name="loadValue"/>
    /// pushes the candidate value; this emits <c>if (v is $Array a) a.EnsureBoxed();</c>
    /// (value re-loaded for the cast, so it leaves the stack exactly as found).
    /// <c>EnsureBoxed</c> self-guards (no-op unless actually numeric) and materializes
    /// <c>_numStore</c> back into the base list, so the subsequent <c>is List&lt;object&gt;</c>
    /// read sees the elements. Costs one isinst on the cold generic-consumption path.
    /// </summary>
    private void EmitDeoptIfNumericArray(ILGenerator il, EmittedRuntime runtime, Action loadValue)
        => EmitDeoptIfNumericArrayStorage(il, runtime.ArrayStorage, loadValue);

    private void EmitDeoptIfNumericArrayStorage(ILGenerator il, EmittedArrayStorageRuntime arrays, Action loadValue)
    {
        var skip = il.DefineLabel();
        loadValue();
        il.Emit(OpCodes.Isinst, arrays.Type);
        il.Emit(OpCodes.Brfalse, skip);
        loadValue();
        il.Emit(OpCodes.Castclass, arrays.Type);
        il.Emit(OpCodes.Callvirt, arrays.EnsureBoxed);
        il.MarkLabel(skip);
    }

    /// <summary>Convenience: <see cref="EmitDeoptIfNumericArray"/> for a method argument by index.</summary>
    private void EmitDeoptArgIfNumericArray(ILGenerator il, EmittedRuntime runtime, int argIndex)
        => EmitDeoptIfNumericArray(il, runtime, () => il.Emit(OpCodes.Ldarg, checked((short)argIndex)));

    private void EmitDeoptArgIfNumericArrayStorage(ILGenerator il, EmittedArrayStorageRuntime arrays, int argIndex)
        => EmitDeoptIfNumericArrayStorage(il, arrays, () => il.Emit(OpCodes.Ldarg, checked((short)argIndex)));

    /// <summary>
    /// Emits the unboxed packed-double accessors on <c>$Array</c>:
    /// <c>GetDouble</c>/<c>SetDouble</c>/<c>PushDouble</c> (the fast paths the
    /// compiler will emit at statically-<c>number[]</c> sites) and
    /// <c>EnsureBoxed</c> (the deopt that materializes the <c>double[]</c> store
    /// back into the boxed base list). Numeric mode is dense-only for now: a
    /// gap-creating write (<c>index &gt; _numCount</c>) deopts via EnsureBoxed
    /// rather than punching a NaN-sentinel hole (that holey-fast upgrade is a
    /// later phase). Until creation/fast-path emission is wired these are
    /// emitted-but-uncalled — valid IL, zero behavior change.
    /// </summary>
    private void EmitTSArrayNumericAccessors(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var arrayResize = EmitGenerics.MakeGenericMethod(typeof(System.Array).GetMethod("Resize")!, _types.Double);

        // EnsureBoxed's builder was defined early (so base-list methods can guard
        // on it); we only emit its body here. The other accessors are defined now.
        var ensureBoxed = runtime.ArrayStorage.EnsureBoxed;
        var canGetDouble = typeBuilder.DefineMethod("CanGetDouble",
            MethodAttributes.Public | MethodAttributes.HideBySig, _types.Boolean, [_types.Int32]);
        runtime.ArrayStorage.CanGetDouble = canGetDouble;
        var tryGetDoubleAtCounter = typeBuilder.DefineMethod("TryGetDoubleAtCounter",
            MethodAttributes.Assembly | MethodAttributes.HideBySig, _types.Boolean,
            [_types.Int64, _types.Double.MakeByRefType()]);
        runtime.ArrayStorage.TryGetDoubleAtCounter = tryGetDoubleAtCounter;
        tryGetDoubleAtCounter.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);
        {
            var il = tryGetDoubleAtCounter.GetILGenerator();
            var miss = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsNumeric);
            il.Emit(OpCodes.Brfalse, miss);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Bge_Un, miss);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldelem_R8);
            il.Emit(OpCodes.Stind_R8);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(miss);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
        }
        EmitTrySumDoublePrefix(typeBuilder, construction, runtime);
        var getDouble = typeBuilder.DefineMethod("GetDouble",
            MethodAttributes.Public | MethodAttributes.HideBySig, _types.Double, [_types.Int32]);
        runtime.ArrayStorage.GetDouble = getDouble;
        EmitTryGetBoxedDouble(construction, typeBuilder, runtime);
        var setDouble = typeBuilder.DefineMethod("SetDouble",
            MethodAttributes.Public | MethodAttributes.HideBySig, _types.Void, [_types.Int32, _types.Double]);
        runtime.ArrayStorage.SetDouble = setDouble;
        var setReservedDouble = typeBuilder.DefineMethod("SetReservedDouble",
            MethodAttributes.Assembly | MethodAttributes.HideBySig, _types.Void, [_types.Int32, _types.Double]);
        runtime.ArrayStorage.SetReservedDouble = setReservedDouble;
        setReservedDouble.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);
        // Counted writes visit every index from zero on a mutable packed array
        // with enough capacity. Publish any new length at the individual write
        // so cancellation leaves the same visible prefix as ordinary indexing.
        {
            var il = setReservedDouble.GetILGenerator();
            var done = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stelem_R8);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Blt, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stfld, construction.NumCount);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Stfld, construction.Length);
            il.MarkLabel(done);
            il.Emit(OpCodes.Ret);
        }
        EmitFillScaledIndices(typeBuilder, runtime);
        var pushDouble = typeBuilder.DefineMethod("PushDouble",
            MethodAttributes.Public | MethodAttributes.HideBySig, _types.Void, [_types.Double]);
        runtime.ArrayStorage.PushDouble = pushDouble;
        var ensureDoubleCapacity = typeBuilder.DefineMethod("EnsureDoubleCapacity",
            MethodAttributes.Public | MethodAttributes.HideBySig, _types.Void, [_types.Int32]);
        runtime.ArrayStorage.EnsureDoubleCapacity = ensureDoubleCapacity;
        // #927 step 2: these are the per-element hot paths the compiler emits at statically-number[]
        // sites. They are non-virtual (HideBySig), so a `callvirt` on a $Array-typed receiver
        // devirtualizes; AggressiveInlining lets the JIT fold the field loads + bounds check into the
        // caller's loop (the $Array-wrapper equivalent of List<double>.Add's inlined fast path).
        canGetDouble.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);
        getDouble.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);
        setDouble.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);
        pushDouble.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);

        // Capacity reservation changes neither length nor elements. It is used
        // only for analyzer-proven counted sequential writes and is a no-op when
        // the array has already deoptimized to boxed storage.
        {
            var il = ensureDoubleCapacity.GetILGenerator();
            var resize = il.DefineLabel();
            var done = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsNumeric);
            il.Emit(OpCodes.Brfalse, done);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ble, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Brfalse, resize);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Bge, done);
            il.MarkLabel(resize);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, construction.NumStore);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, arrayResize);
            il.MarkLabel(done);
            il.Emit(OpCodes.Ret);
        }
        var markNumeric = typeBuilder.DefineMethod("MarkNumeric",
            MethodAttributes.Public | MethodAttributes.HideBySig, _types.Void, System.Type.EmptyTypes);
        runtime.ArrayStorage.MarkNumeric = markNumeric;
        var markNonExtensible = typeBuilder.DefineMethod("MarkNonExtensible",
            MethodAttributes.Public | MethodAttributes.HideBySig, _types.Void, System.Type.EmptyTypes);
        runtime.ArrayStorage.MarkNonExtensible = markNonExtensible;
        var isNumericGetter = typeBuilder.DefineMethod("get_IsNumeric",
            MethodAttributes.Assembly | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            _types.Boolean, Type.EmptyTypes);
        runtime.ArrayStorage.IsNumericGetter = isNumericGetter;
        var numericCountGetter = typeBuilder.DefineMethod("get_NumericCount",
            MethodAttributes.Assembly | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            _types.Int32, Type.EmptyTypes);
        runtime.ArrayStorage.NumericCountGetter = numericCountGetter;
        var canMutateNumericGetter = typeBuilder.DefineMethod("get_CanMutateNumeric",
            MethodAttributes.Assembly | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            _types.Boolean, Type.EmptyTypes);
        runtime.ArrayStorage.CanMutateNumericGetter = canMutateNumericGetter;
        var shiftNumeric = typeBuilder.DefineMethod("ShiftNumeric",
            MethodAttributes.Assembly | MethodAttributes.HideBySig,
            _types.Object, Type.EmptyTypes);
        runtime.ArrayStorage.ShiftNumeric = shiftNumeric;
        var unshiftNumeric = typeBuilder.DefineMethod("UnshiftNumeric",
            MethodAttributes.Assembly | MethodAttributes.HideBySig,
            _types.Double, [_types.DoubleArray]);
        runtime.ArrayStorage.UnshiftNumeric = unshiftNumeric;
        var cloneNumeric = typeBuilder.DefineMethod("CloneNumeric",
            MethodAttributes.Assembly | MethodAttributes.HideBySig,
            typeBuilder, Type.EmptyTypes);
        runtime.ArrayStorage.CloneNumeric = cloneNumeric;
        var numericComparatorType = typeof(Func<double, double, double>);
        var sortNumeric = typeBuilder.DefineMethod("SortNumeric",
            MethodAttributes.Assembly | MethodAttributes.HideBySig,
            _types.Void, [numericComparatorType]);
        sortNumeric.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
        runtime.ArrayStorage.SortNumeric = sortNumeric;

        // These representation probes are consumed only by guarded emitted-runtime
        // helpers. They expose no backing storage and do not force materialization.
        {
            var il = isNumericGetter.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsNumeric);
            il.Emit(OpCodes.Ret);
        }
        {
            var il = numericCountGetter.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ret);
        }
        {
            var il = canMutateNumericGetter.GetILGenerator();
            var unavailable = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsNumeric);
            il.Emit(OpCodes.Brfalse, unavailable);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsFrozen);
            il.Emit(OpCodes.Brtrue, unavailable);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsSealed);
            il.Emit(OpCodes.Brtrue, unavailable);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NonExtensible);
            il.Emit(OpCodes.Brtrue, unavailable);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(unavailable);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
        }

        // Packed numeric shift/unshift kernels. Their callers require the exact
        // $Array type and CanMutateNumeric; all observable or deoptimized shapes
        // stay on ArrayShiftProto/ArrayUnshiftProto.
        {
            var il = shiftNumeric.GetILGenerator();
            var nonEmpty = il.DefineLabel();
            var skipCopy = il.DefineLabel();
            var first = il.DeclareLocal(_types.Double);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Brtrue, nonEmpty);
            il.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(nonEmpty);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldelem_R8);
            il.Emit(OpCodes.Stloc, first);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ble, skipCopy);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Call, _types.ArrayCopy5);

            il.MarkLabel(skipCopy);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stfld, construction.NumCount);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Stfld, construction.Length);
            il.Emit(OpCodes.Ldloc, first);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Ret);
        }
        {
            var il = unshiftNumeric.GetILGenerator();
            var nonEmptyItems = il.DefineLabel();
            var haveStore = il.DefineLabel();
            var capacityReady = il.DefineLabel();
            var required = il.DeclareLocal(_types.Int32);
            var newCapacity = il.DeclareLocal(_types.Int32);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Brtrue, nonEmptyItems);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(nonEmptyItems);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, required);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Brtrue, haveStore);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Ldloc, required);
            il.Emit(OpCodes.Call, _types.MathMaxInt32);
            il.Emit(OpCodes.Stloc, newCapacity);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, newCapacity);
            il.Emit(OpCodes.Newarr, _types.Double);
            il.Emit(OpCodes.Stfld, construction.NumStore);
            il.Emit(OpCodes.Br, capacityReady);

            il.MarkLabel(haveStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldloc, required);
            il.Emit(OpCodes.Bge, capacityReady);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Ldloc, required);
            il.Emit(OpCodes.Call, _types.MathMaxInt32);
            il.Emit(OpCodes.Stloc, newCapacity);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, construction.NumStore);
            il.Emit(OpCodes.Ldloc, newCapacity);
            il.Emit(OpCodes.Call, arrayResize);

            il.MarkLabel(capacityReady);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Call, _types.ArrayCopy5);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Call, _types.ArrayCopy5);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, required);
            il.Emit(OpCodes.Stfld, construction.NumCount);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, required);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Stfld, construction.Length);
            il.Emit(OpCodes.Ldloc, required);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Ret);
        }

        // CloneNumeric() preserves the packed-double representation for a fresh
        // zero-argument slice. The caller proves numeric mode plus ordinary dense
        // array observability before entering, so one exact-sized double[] is the
        // complete slice storage and no element is boxed.
        {
            var il = cloneNumeric.GetILGenerator();
            var result = il.DeclareLocal(typeBuilder);
            var index = il.DeclareLocal(_types.Int32);
            var loop = il.DefineLabel();
            var done = il.DefineLabel();

            il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.ListOfObject));
            il.Emit(OpCodes.Newobj, runtime.ArrayStorage.Ctor);
            il.Emit(OpCodes.Stloc, result);
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stfld, construction.IsNumeric);
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Stfld, construction.NumCount);
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Stfld, construction.Length);
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Newarr, _types.Double);
            il.Emit(OpCodes.Stfld, construction.NumStore);

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, index);
            il.MarkLabel(loop);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Bge, done);
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldelem_R8);
            il.Emit(OpCodes.Stelem_R8);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, index);
            il.Emit(OpCodes.Br, loop);
            il.MarkLabel(done);
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Ret);
        }

        // Stable bottom-up merge sort over the packed store. The persistent
        // slice buffer is one side of the merge and a single double[] is the
        // scratch side; after the last pass the sorted buffer becomes the store.
        // The proven comparator has signature double(double,double), so neither
        // elements nor comparison results cross an object boundary. A bgt on the
        // result treats NaN like zero and takes the left run, preserving stability.
        {
            var il = sortNumeric.GetILGenerator();
            var n = il.DeclareLocal(_types.Int32);
            var src = il.DeclareLocal(_types.DoubleArray);
            var dst = il.DeclareLocal(_types.DoubleArray);
            var swap = il.DeclareLocal(_types.DoubleArray);
            var width = il.DeclareLocal(_types.Int32);
            var lo = il.DeclareLocal(_types.Int32);
            var mid = il.DeclareLocal(_types.Int32);
            var hi = il.DeclareLocal(_types.Int32);
            var i = il.DeclareLocal(_types.Int32);
            var j = il.DeclareLocal(_types.Int32);
            var k = il.DeclareLocal(_types.Int32);

            var done = il.DefineLabel();
            var widthCond = il.DefineLabel();
            var widthBody = il.DefineLabel();
            var loCond = il.DefineLabel();
            var loBody = il.DefineLabel();
            var loNext = il.DefineLabel();
            var midAdd = il.DefineLabel();
            var midDone = il.DefineLabel();
            var hiAdd = il.DefineLabel();
            var hiDone = il.DefineLabel();
            var widthDouble = il.DefineLabel();
            var mergeCond = il.DefineLabel();
            var mergeBody = il.DefineLabel();
            var takeLeft = il.DefineLabel();
            var takeRight = il.DefineLabel();
            var afterTake = il.DefineLabel();
            var drainLeftCond = il.DefineLabel();
            var drainLeftBody = il.DefineLabel();
            var drainRightCond = il.DefineLabel();
            var drainRightBody = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Stloc, n);
            il.Emit(OpCodes.Ldloc, n);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Blt, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Stloc, src);
            il.Emit(OpCodes.Ldloc, n);
            il.Emit(OpCodes.Newarr, _types.Double);
            il.Emit(OpCodes.Stloc, dst);

            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, width);
            il.Emit(OpCodes.Br, widthCond);
            il.MarkLabel(widthBody);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, lo);
            il.Emit(OpCodes.Br, loCond);
            il.MarkLabel(loBody);

            il.Emit(OpCodes.Ldloc, width);
            il.Emit(OpCodes.Ldloc, n);
            il.Emit(OpCodes.Ldloc, lo);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Blt, midAdd);
            il.Emit(OpCodes.Ldloc, n);
            il.Emit(OpCodes.Stloc, mid);
            il.Emit(OpCodes.Br, midDone);
            il.MarkLabel(midAdd);
            il.Emit(OpCodes.Ldloc, lo);
            il.Emit(OpCodes.Ldloc, width);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, mid);
            il.MarkLabel(midDone);

            il.Emit(OpCodes.Ldloc, width);
            il.Emit(OpCodes.Ldloc, n);
            il.Emit(OpCodes.Ldloc, mid);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Blt, hiAdd);
            il.Emit(OpCodes.Ldloc, n);
            il.Emit(OpCodes.Stloc, hi);
            il.Emit(OpCodes.Br, hiDone);
            il.MarkLabel(hiAdd);
            il.Emit(OpCodes.Ldloc, mid);
            il.Emit(OpCodes.Ldloc, width);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, hi);
            il.MarkLabel(hiDone);

            il.Emit(OpCodes.Ldloc, lo);
            il.Emit(OpCodes.Stloc, i);
            il.Emit(OpCodes.Ldloc, mid);
            il.Emit(OpCodes.Stloc, j);
            il.Emit(OpCodes.Ldloc, lo);
            il.Emit(OpCodes.Stloc, k);
            il.Emit(OpCodes.Br, mergeCond);

            il.MarkLabel(mergeBody);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, src);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldelem_R8);
            il.Emit(OpCodes.Ldloc, src);
            il.Emit(OpCodes.Ldloc, j);
            il.Emit(OpCodes.Ldelem_R8);
            il.Emit(OpCodes.Callvirt, numericComparatorType.GetMethod("Invoke")!);
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Bgt, takeRight);

            il.MarkLabel(takeLeft);
            il.Emit(OpCodes.Ldloc, dst);
            il.Emit(OpCodes.Ldloc, k);
            il.Emit(OpCodes.Ldloc, src);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldelem_R8);
            il.Emit(OpCodes.Stelem_R8);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, i);
            il.Emit(OpCodes.Br, afterTake);

            il.MarkLabel(takeRight);
            il.Emit(OpCodes.Ldloc, dst);
            il.Emit(OpCodes.Ldloc, k);
            il.Emit(OpCodes.Ldloc, src);
            il.Emit(OpCodes.Ldloc, j);
            il.Emit(OpCodes.Ldelem_R8);
            il.Emit(OpCodes.Stelem_R8);
            il.Emit(OpCodes.Ldloc, j);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, j);

            il.MarkLabel(afterTake);
            il.Emit(OpCodes.Ldloc, k);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, k);
            il.MarkLabel(mergeCond);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldloc, mid);
            il.Emit(OpCodes.Bge, drainLeftCond);
            il.Emit(OpCodes.Ldloc, j);
            il.Emit(OpCodes.Ldloc, hi);
            il.Emit(OpCodes.Blt, mergeBody);

            il.MarkLabel(drainLeftCond);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldloc, mid);
            il.Emit(OpCodes.Bge, drainRightCond);
            il.MarkLabel(drainLeftBody);
            il.Emit(OpCodes.Ldloc, dst);
            il.Emit(OpCodes.Ldloc, k);
            il.Emit(OpCodes.Ldloc, src);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldelem_R8);
            il.Emit(OpCodes.Stelem_R8);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, i);
            il.Emit(OpCodes.Ldloc, k);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, k);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldloc, mid);
            il.Emit(OpCodes.Blt, drainLeftBody);

            il.MarkLabel(drainRightCond);
            il.Emit(OpCodes.Ldloc, j);
            il.Emit(OpCodes.Ldloc, hi);
            il.Emit(OpCodes.Bge, loNext);
            il.MarkLabel(drainRightBody);
            il.Emit(OpCodes.Ldloc, dst);
            il.Emit(OpCodes.Ldloc, k);
            il.Emit(OpCodes.Ldloc, src);
            il.Emit(OpCodes.Ldloc, j);
            il.Emit(OpCodes.Ldelem_R8);
            il.Emit(OpCodes.Stelem_R8);
            il.Emit(OpCodes.Ldloc, j);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, j);
            il.Emit(OpCodes.Ldloc, k);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, k);
            il.Emit(OpCodes.Ldloc, j);
            il.Emit(OpCodes.Ldloc, hi);
            il.Emit(OpCodes.Blt, drainRightBody);

            il.MarkLabel(loNext);
            il.Emit(OpCodes.Ldloc, hi);
            il.Emit(OpCodes.Stloc, lo);
            il.MarkLabel(loCond);
            il.Emit(OpCodes.Ldloc, lo);
            il.Emit(OpCodes.Ldloc, n);
            il.Emit(OpCodes.Blt, loBody);

            il.Emit(OpCodes.Ldloc, src);
            il.Emit(OpCodes.Stloc, swap);
            il.Emit(OpCodes.Ldloc, dst);
            il.Emit(OpCodes.Stloc, src);
            il.Emit(OpCodes.Ldloc, swap);
            il.Emit(OpCodes.Stloc, dst);
            il.Emit(OpCodes.Ldloc, width);
            il.Emit(OpCodes.Ldc_I4, int.MaxValue / 2);
            il.Emit(OpCodes.Ble, widthDouble);
            il.Emit(OpCodes.Ldc_I4, int.MaxValue);
            il.Emit(OpCodes.Stloc, width);
            il.Emit(OpCodes.Br, widthCond);
            il.MarkLabel(widthDouble);
            il.Emit(OpCodes.Ldloc, width);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Stloc, width);
            il.MarkLabel(widthCond);
            il.Emit(OpCodes.Ldloc, width);
            il.Emit(OpCodes.Ldloc, n);
            il.Emit(OpCodes.Blt, widthBody);

            il.Emit(OpCodes.Ldloc, src);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Beq, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, src);
            il.Emit(OpCodes.Stfld, construction.NumStore);
            il.MarkLabel(done);
            il.Emit(OpCodes.Ret);
        }

        // ── void EnsureBoxed() ── numeric -> boxed: box each _numStore[i] into
        // the (empty) base list, then clear the numeric mode.
        {
            var il = ensureBoxed.GetILGenerator();
            var done = il.DefineLabel();
            var loop = il.DefineLabel();
            var loopCheck = il.DefineLabel();
            var i = il.DeclareLocal(_types.Int32);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsNumeric);
            il.Emit(OpCodes.Brfalse, done);

            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, i);
            il.Emit(OpCodes.Br, loopCheck);
            il.MarkLabel(loop);
            il.Emit(OpCodes.Ldarg_0);                       // Add receiver (this : List)
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldelem_R8);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Callvirt, construction.Methods.ListAdd);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, i);
            il.MarkLabel(loopCheck);
            il.Emit(OpCodes.Ldloc, i);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Blt, loop);

            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stfld, construction.IsNumeric);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Stfld, construction.NumStore);
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stfld, construction.NumCount);

            il.MarkLabel(done);
            il.Emit(OpCodes.Ret);
        }

        // ── bool CanGetDouble(int index) ── numeric-mode and dense in-range guard.
        // The compiler calls this before GetDouble so boxed arrays, holes, and OOB
        // reads retain the ordinary property lookup path.
        {
            var il = canGetDouble.GetILGenerator();
            var unavailable = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsNumeric);
            il.Emit(OpCodes.Brfalse, unavailable);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Clt_Un); // unsigned comparison rejects negative indices too
            il.Emit(OpCodes.Ret);
            il.MarkLabel(unavailable);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
        }

        // ── double GetDouble(int index) ──
        {
            var il = getDouble.GetILGenerator();
            var boxed = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsNumeric);
            il.Emit(OpCodes.Brfalse, boxed);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldelem_R8);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(boxed);                            // (double) base[index]
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, construction.Methods.ListGetItem);
            il.Emit(OpCodes.Unbox_Any, _types.Double);
            il.Emit(OpCodes.Ret);
        }

        // ── void SetDouble(int index, double value) ──
        {
            var il = setDouble.GetILGenerator();
            var notNumeric = il.DefineLabel();
            var notOverwrite = il.DefineLabel();
            var gap = il.DefineLabel();
            var hasStore = il.DefineLabel();
            var doStore = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsNumeric);
            il.Emit(OpCodes.Brfalse, notNumeric);

            // overwrite in range: if (index < _numCount) { _numStore[index] = value; return; }
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Bge, notOverwrite);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stelem_R8);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(notOverwrite);
            // gap write (index > _numCount): deopt then boxed set
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Bgt, gap);

            // append at _numCount: ensure capacity
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Brtrue, hasStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Newarr, _types.Double);
            il.Emit(OpCodes.Stfld, construction.NumStore);
            il.Emit(OpCodes.Br, doStore);
            il.MarkLabel(hasStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Bne_Un, doStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, construction.NumStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldc_I4_2);                      // a cloned empty array has count 0; floor before ×2 so overflow stays negative
            il.Emit(OpCodes.Call, _types.MathMaxInt32);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Call, arrayResize);

            il.MarkLabel(doStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stelem_R8);
            il.Emit(OpCodes.Ldarg_0);                       // _numCount++
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stfld, construction.NumCount);
            il.Emit(OpCodes.Ldarg_0);                       // _length = (long)_numCount
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Stfld, construction.Length);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(gap);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, ensureBoxed);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Call, runtime.ArrayStorage.SetLong);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(notNumeric);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Call, runtime.ArrayStorage.SetLong);
            il.Emit(OpCodes.Ret);
        }

        // ── void PushDouble(double value) ── append at the current length. (#927 step 2: dedicated
        // numeric-append fast path. Previously delegated to SetDouble, which re-checked _isNumeric and
        // ran two dead index branches (index<_numCount, index>_numCount) on every push. The numeric
        // branch is now straight-line ensure-capacity + store + _numCount++/_length=, mirroring
        // List<double>.Add, so AggressiveInlining can fold it into the caller's push loop.)
        {
            var il = pushDouble.GetILGenerator();
            var boxedPath = il.DefineLabel();
            var hasStore = il.DefineLabel();
            var doStore = il.DefineLabel();
            var blockedReturn = il.DefineLabel();

            // Non-extensible (frozen / sealed / preventExtensions) → push is a no-op, matching the boxed
            // ArrayPush (which consults the external _frozenObjects/_sealedObjects/_nonExtensibleObjects
            // collections this unboxed path can't reach). _isFrozen is set by $Array.Freeze();
            // _isNonExtensible by Object.seal / Object.preventExtensions via MarkNonExtensible.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsFrozen);
            il.Emit(OpCodes.Brtrue, blockedReturn);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NonExtensible);
            il.Emit(OpCodes.Brtrue, blockedReturn);

            // Boxed mode → delegate to SetDouble at the base-list count (rare; non-numeric $Array).
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.IsNumeric);
            il.Emit(OpCodes.Brfalse, boxedPath);

            // Numeric append: ensure capacity (null → new double[4]; full → Array.Resize ×2, at least 4).
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Brtrue, hasStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Newarr, _types.Double);
            il.Emit(OpCodes.Stfld, construction.NumStore);
            il.Emit(OpCodes.Br, doStore);
            il.MarkLabel(hasStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Bne_Un, doStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldflda, construction.NumStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldc_I4_2);                      // a cloned empty array has count 0; floor before ×2 so overflow stays negative
            il.Emit(OpCodes.Call, _types.MathMaxInt32);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Call, arrayResize);

            il.MarkLabel(doStore);
            il.Emit(OpCodes.Ldarg_0);                       // _numStore[_numCount] = value
            il.Emit(OpCodes.Ldfld, construction.NumStore);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stelem_R8);
            il.Emit(OpCodes.Ldarg_0);                       // _numCount++
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stfld, construction.NumCount);
            il.Emit(OpCodes.Ldarg_0);                       // _length = (long)_numCount
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, construction.NumCount);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Stfld, construction.Length);
            il.Emit(OpCodes.Ret);

            // Boxed append: index = base-list Count, then SetDouble (boxed delegate path).
            il.MarkLabel(boxedPath);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, setDouble);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(blockedReturn);                    // non-extensible: leave length unchanged
            il.Emit(OpCodes.Ret);
        }

        // ── void MarkNumeric() ── flip an EMPTY dense array into numeric mode.
        // The compiler emits this at statically-number[] creation sites (e.g.
        // `const a: number[] = []`) so escaping number[] arrays start unboxed.
        // Guarded so it is a safe no-op on anything that isn't an empty dense
        // array (already numeric, sparse, or holding elements) — those stay
        // boxed and correct (non-empty element-move is a later phase). The
        // invariant "numeric ⟹ base list empty" therefore holds by construction.
        {
            var il = markNumeric.GetILGenerator();
            var done = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);                       // if (_isNumeric) return;
            il.Emit(OpCodes.Ldfld, construction.IsNumeric);
            il.Emit(OpCodes.Brtrue, done);
            il.Emit(OpCodes.Ldarg_0);                       // if (_sparse != null) return;
            il.Emit(OpCodes.Ldfld, construction.Sparse);
            il.Emit(OpCodes.Brtrue, done);
            il.Emit(OpCodes.Ldarg_0);                       // if (this.Count != 0) return;
            il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
            il.Emit(OpCodes.Brtrue, done);
            il.Emit(OpCodes.Ldarg_0);                       // _isNumeric = true;
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stfld, construction.IsNumeric);
            il.MarkLabel(done);
            il.Emit(OpCodes.Ret);
        }

        // ── void MarkNonExtensible() ── set _isNonExtensible so the unboxed PushDouble fast path refuses
        // to append; called by Object.seal / Object.preventExtensions on a $Array (Object.freeze already
        // sets _isFrozen via $Array.Freeze()). No deopt — the array may stay numeric and simply stop growing.
        {
            var il = markNonExtensible.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stfld, construction.NonExtensible);
            il.Emit(OpCodes.Ret);
        }
    }

    /// <summary>
    /// Numeric-consumer helper for programs whose feature proof excludes observable
    /// descriptors/prototype mutations. Does not coerce values or expose numeric base storage.
    /// </summary>
    private void EmitTryGetBoxedDouble(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = typeBuilder.DefineMethod("TryGetBoxedDouble",
            MethodAttributes.Public | MethodAttributes.Static, _types.Boolean,
            [_types.Object, _types.Int32, _types.Double.MakeByRefType()]);
        runtime.ArrayStorage.TryGetBoxedDouble = method;
        method.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);
        var il = method.GetILGenerator();
        var array = il.DeclareLocal(typeBuilder);
        var list = il.DeclareLocal(_types.ListOfObject);
        var value = il.DeclareLocal(_types.Object);
        var plainList = il.DefineLabel();
        var read = il.DefineLabel();
        var unavailable = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_R8, 0d);
        il.Emit(OpCodes.Stind_R8);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, typeBuilder);
        il.Emit(OpCodes.Stloc, array);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Brfalse, plainList);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Ldfld, construction.IsNumeric);
        il.Emit(OpCodes.Brtrue, unavailable);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Bge_Un, unavailable);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Stloc, list);
        il.Emit(OpCodes.Br, read);

        il.MarkLabel(plainList);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Stloc, list);
        il.Emit(OpCodes.Ldloc, list);
        il.Emit(OpCodes.Brfalse, unavailable);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldtoken, _types.ListOfObject);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Bne_Un, unavailable);

        il.MarkLabel(read);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, list);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Bge_Un, unavailable);
        il.Emit(OpCodes.Ldloc, list);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListGetItem);
        il.Emit(OpCodes.Stloc, value);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, unavailable);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Stind_R8);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(unavailable);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    // Only used while constructing private, fresh, dense rest storage.
    private void EmitTSArrayRestConstruction(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var ctor = typeBuilder.DefineConstructor(MethodAttributes.Assembly,
            CallingConventions.Standard, [_types.Int32]);
        runtime.ArrayStorage.RestCtor = ctor;
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, _types.GetConstructor(_types.ListOfObject, [_types.Int32]));
        il.Emit(OpCodes.Ret);

        var numeric = typeBuilder.DefineMethod("CreateNumericRest",
            MethodAttributes.Assembly | MethodAttributes.Static, typeBuilder, [_types.Int32]);
        runtime.ArrayStorage.CreateNumericRest = numeric;
        il = numeric.GetILGenerator();
        var result = il.DeclareLocal(typeBuilder);
        var ready = il.DefineLabel();
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, construction.IsNumeric);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, ready);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Newarr, _types.Double);
        il.Emit(OpCodes.Stfld, construction.NumStore);
        il.MarkLabel(ready);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ret);

        var append = typeBuilder.DefineMethod("AppendRest", MethodAttributes.Assembly,
            _types.Void, [_types.Object]);
        runtime.ArrayStorage.AppendRest = append;
        il = append.GetILGenerator();
        var boxedAppend = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsNumeric);
        il.Emit(OpCodes.Brfalse, boxedAppend);
        var deopt = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, deopt);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Call, runtime.ArrayStorage.PushDouble);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(deopt);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, runtime.ArrayStorage.EnsureBoxed);
        il.MarkLabel(boxedAppend);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, construction.Methods.ListAdd);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, construction.Length);
        il.Emit(OpCodes.Ret);

        // Once all arguments have evaluated, remove regular parameters from
        // whichever private store survived expansion and synchronize length.
        var finish = typeBuilder.DefineMethod("FinishRest", MethodAttributes.Assembly,
            _types.Void, [_types.Int32]);
        runtime.ArrayStorage.FinishRest = finish;
        il = finish.GetILGenerator();
        var boxedFinish = il.DefineLabel();
        var removed = il.DeclareLocal(_types.Int32);
        var remaining = il.DeclareLocal(_types.Int32);
        var numericDone = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsNumeric);
        il.Emit(OpCodes.Brfalse, boxedFinish);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.NumCount);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Min", [_types.Int32, _types.Int32])!);
        il.Emit(OpCodes.Stloc, removed);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.NumCount);
        il.Emit(OpCodes.Ldloc, removed);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, remaining);
        il.Emit(OpCodes.Ldloc, removed);
        il.Emit(OpCodes.Brfalse, numericDone);
        il.Emit(OpCodes.Ldloc, remaining);
        il.Emit(OpCodes.Brfalse, numericDone);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.NumStore);
        il.Emit(OpCodes.Ldloc, removed);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.NumStore);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, remaining);
        il.Emit(OpCodes.Call, _types.ArrayCopy5);
        il.MarkLabel(numericDone);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, remaining);
        il.Emit(OpCodes.Stfld, construction.NumCount);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, remaining);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stfld, construction.Length);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(boxedFinish);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Min", [_types.Int32, _types.Int32])!);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.ListOfObject, "RemoveRange", [_types.Int32, _types.Int32])!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stfld, construction.Length);
        il.Emit(OpCodes.Ret);
    }

    private void EmitTSArrayNumericLiteralConstructor(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays)
    {
        // The emitter hands over a fresh, dense double[]; no other value can
        // observe its storage. Holes continue to use the ordinary literal path.
        var ctor = typeBuilder.DefineConstructor(MethodAttributes.Assembly,
            CallingConventions.Standard, [_types.DoubleArray]);
        arrays.NumericLiteralCtor = ctor;
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetDefaultConstructor(_types.ListOfObject));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, construction.NumStore);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stfld, construction.NumCount);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stfld, construction.Length);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, construction.IsNumeric);
        il.Emit(OpCodes.Ret);
    }

    private void EmitTSArrayConstructor(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays)
    {
        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [_types.ListOfObject]
        );
        arrays.Ctor = ctor;

        // Internal element construction is distinct from the object[] overload
        // implementing Array(...args), where one number denotes a length.
        var literalCtor = typeBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [_types.IEnumerableOfObject]);
        arrays.LiteralCtor = literalCtor;
        var forwardingIl = ctor.GetILGenerator();
        forwardingIl.Emit(OpCodes.Ldarg_0);
        forwardingIl.Emit(OpCodes.Ldarg_1);
        forwardingIl.Emit(OpCodes.Call, literalCtor);
        forwardingIl.Emit(OpCodes.Ret);

        var il = literalCtor.GetILGenerator();

        // One copy, directly from the supplied elements into our own storage.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, _types.GetConstructor(_types.ListOfObject, _types.IEnumerableOfObject));

        // _length = (long)this.Count  (read AFTER base ctor has populated it).
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stfld, construction.Length);

        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// <c>public $Array(object?[] ctorArgs)</c> — ECMA-262 §23.1.1.1 Array
    /// constructor semantics applied to a fresh instance, for guest classes
    /// extending Array (#233): their emitted constructors chain here (both the
    /// implicit-constructor path and explicit <c>super(...)</c> calls). A
    /// single numeric argument sets the length (holes); any other shape
    /// appends the arguments as elements.
    /// </summary>
    private void EmitTSArraySubclassConstructor(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [_types.ObjectArray]
        );
        runtime.ArrayStorage.CtorFromCtorArgs = ctor;

        var il = ctor.GetILGenerator();
        var elementsLabel = il.DefineLabel();
        var loopStart = il.DefineLabel();
        var loopCheck = il.DefineLabel();
        var doneLabel = il.DefineLabel();
        var iLocal = il.DeclareLocal(_types.Int32);

        // base() — empty List<object?>
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetDefaultConstructor(_types.ListOfObject));
        // _length starts at 0 (field default)

        // if (ctorArgs.Length == 1 && ctorArgs[0] is double) { SetLength((long)d); return; }
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Bne_Un, elementsLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, elementsLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Call, runtime.ArrayStorage.SetLength);
        il.Emit(OpCodes.Br, doneLabel);

        // else: append each ctor arg as an element, then sync _length.
        il.MarkLabel(elementsLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, iLocal);
        il.Emit(OpCodes.Br, loopCheck);
        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListAdd);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, iLocal);
        il.MarkLabel(loopCheck);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Blt, loopStart);

        // _length = (long)Count
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stfld, construction.Length);

        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Ret);
    }

    private void EmitTSArrayElementsProperty(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays)
    {
        var prop = typeBuilder.DefineProperty("Elements", PropertyAttributes.None, _types.ListOfObject, null);
        var getter = typeBuilder.DefineMethod(
            "get_Elements",
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            _types.ListOfObject, Type.EmptyTypes);
        arrays.ElementsGetter = getter;

        var il = getter.GetILGenerator();
        // Elements hands out the inherited List<object?> directly; a numeric-mode
        // array's base list is empty, so materialize first.
        EmitTSArrayDeoptGuard(construction, il, arrays);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);

        prop.SetGetMethod(getter);
    }

    private void EmitTSArrayLongLengthProperty(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays, MethodBuilder syncLength)
    {
        var prop = typeBuilder.DefineProperty("LongLength", PropertyAttributes.None, _types.Int64, null);
        var getter = typeBuilder.DefineMethod(
            "get_LongLength",
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            _types.Int64, Type.EmptyTypes);
        arrays.LongLengthGetter = getter;

        var il = getter.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, syncLength);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Ret);

        prop.SetGetMethod(getter);
    }

    private void EmitTSArrayLengthProperty(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays, MethodBuilder syncLength)
    {
        var prop = typeBuilder.DefineProperty("Length", PropertyAttributes.None, _types.Int32, null);
        var getter = typeBuilder.DefineMethod(
            "get_Length",
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            _types.Int32, Type.EmptyTypes);
        arrays.LengthGetter = getter;

        var il = getter.GetILGenerator();
        var clampLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, syncLength);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Ldc_I8, (long)int.MaxValue);
        il.Emit(OpCodes.Bgt, clampLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(clampLabel);
        il.Emit(OpCodes.Ldc_I4, int.MaxValue);
        il.Emit(OpCodes.Ret);

        prop.SetGetMethod(getter);
    }

    private void EmitTSArrayIsFrozenProperty(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var prop = typeBuilder.DefineProperty("IsFrozen", PropertyAttributes.None, _types.Boolean, null);
        var getter = typeBuilder.DefineMethod(
            "get_IsFrozen",
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            _types.Boolean, Type.EmptyTypes);
        _ = getter;

        var il = getter.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsFrozen);
        il.Emit(OpCodes.Ret);

        prop.SetGetMethod(getter);
    }

    private void EmitTSArrayIsSealedProperty(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var prop = typeBuilder.DefineProperty("IsSealed", PropertyAttributes.None, _types.Boolean, null);
        var getter = typeBuilder.DefineMethod(
            "get_IsSealed",
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            _types.Boolean, Type.EmptyTypes);
        _ = getter;

        var il = getter.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsSealed);
        il.Emit(OpCodes.Ret);

        prop.SetGetMethod(getter);
    }

    private void EmitTSArrayFreeze(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays)
    {
        var method = typeBuilder.DefineMethod("Freeze", MethodAttributes.Public, _types.Void, Type.EmptyTypes);
        arrays.Freeze = method;

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, arrays);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, construction.IsFrozen);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, construction.IsSealed);

        il.Emit(OpCodes.Ret);
    }

    private void EmitTSArraySeal(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays)
    {
        var method = typeBuilder.DefineMethod("Seal", MethodAttributes.Public, _types.Void, Type.EmptyTypes);
        _ = method;

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, arrays);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, construction.IsSealed);
        il.Emit(OpCodes.Ret);
    }

    private void EmitTSArrayGet(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays)
    {
        var method = typeBuilder.DefineMethod("Get", MethodAttributes.Public, _types.Object, [_types.Int32]);
        arrays.Get = method;

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, arrays);
        var throwLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Blt, throwLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Bge, throwLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListGetItem);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(throwLabel);
        il.Emit(OpCodes.Ldstr, "Index out of bounds.");
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.Exception, [_types.String])!);
        il.Emit(OpCodes.Throw);
    }

    private void EmitTSArraySet(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays)
    {
        var method = typeBuilder.DefineMethod("Set", MethodAttributes.Public, _types.Void, [_types.Int32, _types.Object]);
        arrays.Set = method;

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, arrays);
        var frozenLabel = il.DefineLabel();
        var throwLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsFrozen);
        il.Emit(OpCodes.Brtrue, frozenLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Blt, throwLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Bge, throwLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListSetItem);

        il.MarkLabel(frozenLabel);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(throwLabel);
        il.Emit(OpCodes.Ldstr, "Index out of bounds.");
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.Exception, [_types.String])!);
        il.Emit(OpCodes.Throw);
    }
    // -----------------------------------------------------------------------
    // Long-indexed / sparse-aware API — mirrors SharpTSArray semantics.
    // -----------------------------------------------------------------------

    // The caller checks the exact boxed representation and rules out integrity
    // and descriptor changes. Only ordinary indexed writes may bypass lookup.
    private void EmitTSArrayBoxedWrites(ArrayConstruction construction, TypeBuilder typeBuilder,
        EmittedArrayStorageRuntime storage, MethodBuilder syncLength, MethodBuilder setCoreWithExtend)
    {
        const MethodAttributes attributes = MethodAttributes.Assembly | MethodAttributes.HideBySig;
        var invalidated = typeBuilder.DefineField("_mayHaveCustomProperties",
            _types.Boolean, FieldAttributes.Assembly | FieldAttributes.Static);
        var clear = typeBuilder.DefineMethod("ClearBoxedElements", attributes,
            _types.Void, Type.EmptyTypes);
        var il = clear.GetILGenerator();
        // A zero length discards the entire sparse tail. Dropping the dictionary
        // also restores Count-based length tracking for subsequent dense pushes.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.ListOfObject, "Clear"));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, construction.Sparse);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stfld, construction.Length);
        il.Emit(OpCodes.Ret);

        var set = typeBuilder.DefineMethod("SetBoxedElement", attributes,
            _types.Void, [_types.Int64, _types.Object]);
        storage.BoxedWrites = new(invalidated, clear, set);
        il = set.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, syncLength);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, setCoreWithExtend);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// <c>private void SyncLength()</c> — reconciles <c>_length</c> with the
    /// inherited <c>List&lt;T&gt;.Count</c> whenever the array is purely dense.
    /// Needed because external IL emitters push/pop via base-class List methods
    /// (Add, Insert, RemoveAt), which don't touch our <c>_length</c> field.
    /// Every public entry point calls this first so reads see a consistent
    /// view.
    /// </summary>
    private MethodBuilder EmitTSArraySyncLength(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = typeBuilder.DefineMethod("SyncLength", MethodAttributes.Private, _types.Void, Type.EmptyTypes);
        var il = method.GetILGenerator();
        var doneLabel = il.DefineLabel();

        // Numeric-aware (number[] unboxing): in numeric mode _length is the
        // authoritative length (maintained by SetDouble/PushDouble) and the
        // inherited base list is empty, so there is nothing to reconcile.
        // Critically we must NOT deopt here — doing so would materialize the
        // unboxed store on every `arr.length` read, defeating the win. Callers
        // that genuinely touch the base list (GetLong/SetLong/HasIndex/GetRaw/
        // SetLength/DeleteAt) carry their own EmitTSArrayDeoptGuard, which fires
        // before they call SyncLength; by then mode is boxed and the reconcile
        // below runs normally. The only callers reaching here still-numeric are
        // the Length / LongLength getters, which read the authoritative _length.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsNumeric);
        il.Emit(OpCodes.Brtrue, doneLabel);

        // if (_sparse != null) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Brtrue, doneLabel);

        // _length = (long)base.Count;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stfld, construction.Length);

        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Ret);

        return method;
    }

    /// <summary>
    /// <c>private void MaterializeDense()</c> — flattens the sparse tail into
    /// <c>_dense</c>. Throws RangeError if length > int.MaxValue.
    /// </summary>
    private MethodBuilder EmitTSArrayMaterializeDense(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = typeBuilder.DefineMethod("MaterializeDense", MethodAttributes.Private, _types.Void, Type.EmptyTypes);

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, runtime.ArrayStorage);
        var sparseBranch = il.DefineLabel();
        var throwRangeLabel = il.DefineLabel();
        var loopHead = il.DefineLabel();
        var loopExit = il.DefineLabel();
        var padHoleLabel = il.DefineLabel();
        var afterAddLabel = il.DefineLabel();

        // if (_sparse == null) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Brtrue, sparseBranch);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(sparseBranch);

        // if (_length > int.MaxValue) throw RangeError
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Ldc_I8, (long)int.MaxValue);
        il.Emit(OpCodes.Bgt, throwRangeLabel);

        var idxLocal = il.DeclareLocal(_types.Int32);
        var sparseValueLocal = il.DeclareLocal(_types.Object);

        il.MarkLabel(loopHead);
        // while (_dense.Count < _length)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Bge, loopExit);

        // int i = _dense.Count;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Stloc, idxLocal);

        // if (_sparse.TryGetValue((uint)i, out v)) _dense.Add(v); else _dense.Add($ArrayHole.Instance);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Ldloc, idxLocal);
        il.Emit(OpCodes.Ldloca, sparseValueLocal);
        il.Emit(OpCodes.Callvirt, construction.Methods.SparseTryGetValue);
        il.Emit(OpCodes.Brfalse, padHoleLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, sparseValueLocal);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListAdd);
        il.Emit(OpCodes.Br, afterAddLabel);

        il.MarkLabel(padHoleLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListAdd);

        il.MarkLabel(afterAddLabel);
        il.Emit(OpCodes.Br, loopHead);

        il.MarkLabel(loopExit);

        // _sparse = null;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, construction.Sparse);
        il.Emit(OpCodes.Ret);

        EmitInlineThrowError(il, runtime, "Array operation requires materializing a sparse array whose length exceeds int.MaxValue.", runtime.Errors.RangeErrorConstructor, throwRangeLabel);

        return method;
    }

    /// <summary>
    /// <c>private void TryCollapseSparse()</c> — drops the sparse dict when
    /// the dense prefix covers the full logical length.
    /// </summary>
    private MethodBuilder EmitTSArrayTryCollapseSparse(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays)
    {
        var method = typeBuilder.DefineMethod("TryCollapseSparse", MethodAttributes.Private, _types.Void, Type.EmptyTypes);

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, arrays);
        var doneLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Brfalse, doneLabel);

        // Even an empty sparse dictionary can represent holes or descriptor-only
        // indices. Clearing it early would let SyncLength discard that tail.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Bgt, doneLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, construction.Sparse);

        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Ret);

        return method;
    }

    /// <summary>
    /// <c>private object? GetCore(long index)</c> — raw read, returns
    /// <c>$ArrayHole.Instance</c> for holes. Callers ensure index is in range
    /// (<c>0 &lt;= index &lt; _length</c>).
    /// </summary>
    private MethodBuilder EmitTSArrayGetCore(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays)
    {
        var method = typeBuilder.DefineMethod("GetCore", MethodAttributes.Private, _types.Object, [_types.Int64]);

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, arrays);
        var sparsePathLabel = il.DefineLabel();
        var returnHoleLabel = il.DefineLabel();
        var lookupLabel = il.DefineLabel();

        // if (_sparse != null && index >= _dense.Count) goto sparsePath; else goto lookup;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Brfalse, lookupLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Bge, sparsePathLabel);

        il.MarkLabel(lookupLabel);
        // return _dense[(int)index];
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListGetItem);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(sparsePathLabel);
        // if (index > uint.MaxValue) return $ArrayHole.Instance;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I8, (long)uint.MaxValue);
        il.Emit(OpCodes.Bgt, returnHoleLabel);

        var vLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Ldloca, vLocal);
        il.Emit(OpCodes.Callvirt, construction.Methods.SparseTryGetValue);
        il.Emit(OpCodes.Brfalse, returnHoleLabel);
        il.Emit(OpCodes.Ldloc, vLocal);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnHoleLabel);
        il.Emit(OpCodes.Ldsfld, arrays.HoleInstance);
        il.Emit(OpCodes.Ret);

        return method;
    }

    /// <summary>
    /// <c>private void SetCore(long index, object? value)</c> — in-place write,
    /// does NOT extend length. Caller ensures index is in a writable slot.
    /// </summary>
    private MethodBuilder EmitTSArraySetCore(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime)
    {
        var method = typeBuilder.DefineMethod("SetCore", MethodAttributes.Private, _types.Void,
            [_types.Int64, _types.Object]);

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, runtime.ArrayStorage);
        var sparseLabel = il.DefineLabel();
        var denseLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Brfalse, denseLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Bge, sparseLabel);

        il.MarkLabel(denseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListSetItem);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(sparseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, construction.Methods.SparseSetItem);
        il.Emit(OpCodes.Ret);

        return method;
    }

    /// <summary>
    /// <c>private void SetCoreWithExtend(long index, object? value)</c> —
    /// storage-aware writer: dense fast path, sparse transition past
    /// <see cref="SharpTS.Runtime.Types.SharpTSArray"/>'s SparseThreshold,
    /// and writes within an already-sparse array.
    /// </summary>
    private MethodBuilder EmitTSArraySetCoreWithExtend(
        ArrayConstruction construction,
        TypeBuilder typeBuilder, EmittedRuntime runtime, MethodBuilder setCore)
    {
        var method = typeBuilder.DefineMethod("SetCoreWithExtend", MethodAttributes.Private, _types.Void,
            [_types.Int64, _types.Object]);

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, runtime.ArrayStorage);
        var denseEntryLabel = il.DefineLabel();
        var sparseWriteReturn = il.DefineLabel();
        var skipLenUpdate = il.DefineLabel();
        var padDenseLabel = il.DefineLabel();
        var transitionSparseLabel = il.DefineLabel();
        var padLoopHead = il.DefineLabel();
        var padLoopExit = il.DefineLabel();

        // if (_sparse != null) { SetCore(index, value); if (index >= _length) _length = index + 1; return; }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Brfalse, denseEntryLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, setCore);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Blt, sparseWriteReturn);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, construction.Length);

        il.MarkLabel(sparseWriteReturn);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(denseEntryLabel);

        // Pure-dense path.
        // if (index < _length) { _dense[(int)index] = value; return; }
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Bge, padDenseLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListSetItem);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(padDenseLabel);

        // long growth = index + 1 - _length;
        // if (growth <= SparseThreshold && index + 1 <= int.MaxValue) { pad dense; return; }
        // else transition sparse.
        var growthLocal = il.DeclareLocal(_types.Int64);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, growthLocal);

        // growth > SparseThreshold → sparse
        il.Emit(OpCodes.Ldloc, growthLocal);
        il.Emit(OpCodes.Ldc_I8, (long)TSArraySparseThreshold);
        il.Emit(OpCodes.Bgt, transitionSparseLabel);

        // index + 1 > int.MaxValue → sparse
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldc_I8, (long)int.MaxValue);
        il.Emit(OpCodes.Bgt, transitionSparseLabel);

        // Pad with $ArrayHole.Instance, then write value at index.
        // while (_dense.Count <= (int)index) _dense.Add($ArrayHole.Instance);
        il.MarkLabel(padLoopHead);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Bgt, padLoopExit);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListAdd);
        il.Emit(OpCodes.Br, padLoopHead);

        il.MarkLabel(padLoopExit);

        // _dense[(int)index] = value;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListSetItem);

        // _length = (long)_dense.Count;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stfld, construction.Length);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(transitionSparseLabel);
        // _sparse = new Dictionary<uint,object?> { [(uint)index] = value };
        // _length = index + 1;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Newobj, construction.SparseConstructor);
        il.Emit(OpCodes.Stfld, construction.Sparse);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, construction.Methods.SparseSetItem);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, construction.Length);
        il.Emit(OpCodes.Ret);

        _ = skipLenUpdate;
        return method;
    }

    /// <summary>
    /// <c>public bool HasIndex(long index)</c> — ECMA-262 HasProperty for
    /// numeric indices. False for holes and out-of-range indices.
    /// </summary>
    private void EmitTSArrayHasIndex(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays, MethodBuilder syncLength)
    {
        var method = typeBuilder.DefineMethod("HasIndex", MethodAttributes.Public, _types.Boolean, [_types.Int64]);
        arrays.HasIndex = method;

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, arrays);
        var returnFalseLabel = il.DefineLabel();
        var sparseBranchLabel = il.DefineLabel();
        var checkDenseHoleLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, syncLength);

        // if ((ulong)index >= (ulong)_length) return false;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Blt, returnFalseLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Bge, returnFalseLabel);

        // if (_sparse == null || index < _dense.Count) -> check dense hole
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Brfalse, checkDenseHoleLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Bge, sparseBranchLabel);

        il.MarkLabel(checkDenseHoleLabel);
        // return !(_dense[(int)index] is $ArrayHole)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListGetItem);
        il.Emit(OpCodes.Isinst, arrays.HoleType);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ceq);   // 1 if result was null → not a hole → true
        il.Emit(OpCodes.Ret);

        il.MarkLabel(sparseBranchLabel);
        // if (index > uint.MaxValue) return false;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I8, (long)uint.MaxValue);
        il.Emit(OpCodes.Bgt, returnFalseLabel);

        // return _sparse.ContainsKey((uint)index);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(construction.SparseType, "ContainsKey", [_types.UInt32])!);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnFalseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// <c>public object? GetRaw(long index)</c> — returns <c>$ArrayHole.Instance</c>
    /// for holes (in-range but not written); <c>$Undefined.Instance</c> for OOB.
    /// Built-ins that distinguish holes from explicit undefined use this.
    /// </summary>
    private void EmitTSArrayGetRaw(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime, MethodBuilder getCore, MethodBuilder syncLength)
    {
        var method = typeBuilder.DefineMethod("GetRaw", MethodAttributes.Public, _types.Object, [_types.Int64]);
        _ = method;

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, runtime.ArrayStorage);
        var oobLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, syncLength);

        // if ((ulong)index >= (ulong)_length) return $Undefined.Instance;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Blt, oobLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Bge, oobLabel);

        // return GetCore(index);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, getCore);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(oobLabel);
        il.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// <c>public object? Get(long index)</c> — JS-semantic read: OOB and holes
    /// both return <c>$Undefined.Instance</c>.
    /// </summary>
    private void EmitTSArrayGetLong(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime, MethodBuilder getCore, MethodBuilder syncLength)
    {
        var method = typeBuilder.DefineMethod("Get", MethodAttributes.Public, _types.Object, [_types.Int64]);
        runtime.ArrayStorage.GetLong = method;

        var il = method.GetILGenerator();
        var oobLabel = il.DefineLabel();
        var notHoleLabel = il.DefineLabel();
        var notNumeric = il.DefineLabel();

        // Numeric-aware read (number[] unboxing): in numeric mode the elements live unboxed in _numStore;
        // read directly + box the double, OOB → undefined, and crucially do NOT deopt — so a numeric array
        // stays numeric across index reads, keeping interleaved read/write on the fast path. _numCount is
        // authoritative; the unsigned compare also rejects negative indices. (Numeric mode is dense, so no
        // hole check is needed here — gap writes deopt before they can punch a hole.)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsNumeric);
        il.Emit(OpCodes.Brfalse, notNumeric);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.NumCount);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Bge_Un, oobLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.NumStore);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldelem_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notNumeric);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, syncLength);

        // if ((ulong)index >= (ulong)_length) return $Undefined.Instance;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Blt, oobLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Bge, oobLabel);

        // var v = GetCore(index); if (v is $ArrayHole) return $Undefined.Instance; return v;
        var vLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, getCore);
        il.Emit(OpCodes.Stloc, vLocal);

        il.Emit(OpCodes.Ldloc, vLocal);
        il.Emit(OpCodes.Isinst, runtime.ArrayStorage.HoleType);
        il.Emit(OpCodes.Brfalse, notHoleLabel);
        il.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notHoleLabel);
        il.Emit(OpCodes.Ldloc, vLocal);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(oobLabel);
        il.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// <c>public void Set(long index, object? value)</c> — JS-semantic write.
    /// Extends the array; intermediate positions become holes. Transitions to
    /// sparse past SparseThreshold. Throws RangeError for negative indices and
    /// indices beyond the ECMA-262 uint32 maximum.
    /// </summary>
    private void EmitTSArraySetLong(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime, MethodBuilder setCoreWithExtend, MethodBuilder syncLength)
    {
        var method = typeBuilder.DefineMethod("Set", MethodAttributes.Public, _types.Void,
            [_types.Int64, _types.Object]);
        runtime.ArrayStorage.SetLong = method;

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, runtime.ArrayStorage);
        var frozenReturnLabel = il.DefineLabel();
        var negThrowLabel = il.DefineLabel();
        var maxThrowLabel = il.DefineLabel();
        var notExtensibleReturnLabel = il.DefineLabel();
        var indexInRangeLabel = il.DefineLabel();
        var lengthWritableLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, syncLength);

        // if (_isFrozen) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsFrozen);
        il.Emit(OpCodes.Brtrue, frozenReturnLabel);

        // if (index < 0) throw RangeError;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Blt, negThrowLabel);

        // if (index > MaxWriteIndex) throw RangeError;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I8, TSArrayMaxWriteIndex);
        il.Emit(OpCodes.Bgt, maxThrowLabel);

        // Extending an array requires its independent length descriptor to be writable.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Blt, lengthWritableLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.IsWritable);
        il.Emit(OpCodes.Brfalse, frozenReturnLabel);
        il.MarkLabel(lengthWritableLabel);

        // SetCoreWithExtend(index, value);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, setCoreWithExtend);
        EmitTSArrayOwnDataDescriptorValueSync(il, runtime.DescriptorStorage);

        il.MarkLabel(frozenReturnLabel);
        il.MarkLabel(notExtensibleReturnLabel);
        il.MarkLabel(indexInRangeLabel);
        il.Emit(OpCodes.Ret);

        EmitInlineThrowError(il, runtime, "Index out of bounds.", runtime.Errors.RangeErrorConstructor, negThrowLabel);
        EmitInlineThrowError(il, runtime, "Array index exceeds ECMA-262 uint32 maximum.", runtime.Errors.RangeErrorConstructor, maxThrowLabel);
    }

    /// <summary>
    /// <c>public void SetStrict(long index, object? value, bool strictMode)</c> —
    /// like <see cref="EmitTSArraySetLong"/> but throws TypeError for writes to
    /// frozen arrays or extension beyond a non-writable length in strict mode
    /// rather than silently no-op'ing.
    /// </summary>
    private void EmitTSArraySetStrictLong(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime, MethodBuilder setCoreWithExtend, MethodBuilder syncLength)
    {
        var method = typeBuilder.DefineMethod("SetStrict", MethodAttributes.Public, _types.Void,
            [_types.Int64, _types.Object, _types.Boolean]);
        runtime.ArrayStorage.SetStrictLong = method;

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, runtime.ArrayStorage);
        var notFrozenLabel = il.DefineLabel();
        var frozenReturnLabel = il.DefineLabel();
        var negThrowLabel = il.DefineLabel();
        var maxThrowLabel = il.DefineLabel();
        var lengthWritableLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, syncLength);

        // if (_isFrozen)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsFrozen);
        il.Emit(OpCodes.Brfalse, notFrozenLabel);

        // if (!strictMode) return;
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brfalse, frozenReturnLabel);

        // throw TypeError
        EmitInlineThrowErrorInline(il, "TypeError: Cannot assign to read only property of array", runtime.Errors.TypeErrorConstructor);

        il.MarkLabel(frozenReturnLabel);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notFrozenLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Blt, negThrowLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I8, TSArrayMaxWriteIndex);
        il.Emit(OpCodes.Bgt, maxThrowLabel);

        // PutValue rejects length growth only after the caller has computed its value.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Blt, lengthWritableLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.IsWritable);
        il.Emit(OpCodes.Brtrue, lengthWritableLabel);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brfalse, frozenReturnLabel);
        EmitInlineThrowErrorInline(il, "TypeError: Cannot extend an array with a non-writable length", runtime.Errors.TypeErrorConstructor);
        il.MarkLabel(lengthWritableLabel);

        // SetCoreWithExtend(index, value); return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, setCoreWithExtend);
        EmitTSArrayOwnDataDescriptorValueSync(il, runtime.DescriptorStorage);
        il.Emit(OpCodes.Ret);

        EmitInlineThrowError(il, runtime, "Index out of bounds.", runtime.Errors.RangeErrorConstructor, negThrowLabel);
        EmitInlineThrowError(il, runtime, "Array index exceeds ECMA-262 uint32 maximum.", runtime.Errors.RangeErrorConstructor, maxThrowLabel);
    }

    // Args 0/1/2 are the array, normalized long index and successfully stored value.
    // Keep this after the backing write: rejected frozen/length writes must not alter PDS.
    private void EmitTSArrayOwnDataDescriptorValueSync(ILGenerator il, EmittedDescriptorStorageRuntime descriptors)
    {
        // Opaque Object/Reflect aliases can install descriptors without the narrower
        // direct-descriptor flag. Omit probes only while both existing guards are clear.
        if (!_features.UsesDynamicPropertyDescriptors && !_features.UsesObjectDefinitionRuntime)
            return;

        var done = il.DefineLabel();
        var descriptor = il.DeclareLocal(descriptors.DescriptorType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, descriptors.HasPropertyDescriptors);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarga_S, (byte)1);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int64, "ToString"));
        il.Emit(OpCodes.Call, descriptors.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, descriptor);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, descriptors.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, descriptors.DescriptorSetter.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, done);
        // Do not test Writable here: defineProperty also uses SetLong to install
        // a readonly data value. Only Value changes; all descriptor flags survive.
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, descriptors.DescriptorValue.GetSetMethod()!);
        il.MarkLabel(done);
    }

    /// <summary>
    /// <c>public void SetLength(long newLength)</c> — implements <c>arr.length = N</c>.
    /// Truncates or extends with holes. Respects frozen state.
    /// </summary>
    private void EmitTSArraySetLength(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime, MethodBuilder tryCollapseSparse, MethodBuilder syncLength)
    {
        var method = typeBuilder.DefineMethod("SetLength", MethodAttributes.Public, _types.Void, [_types.Int64]);
        runtime.ArrayStorage.SetLength = method;

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, runtime.ArrayStorage);
        var negThrowLabel = il.DefineLabel();
        var tooBigThrowLabel = il.DefineLabel();
        var notFrozenLabel = il.DefineLabel();
        var lengthChangedLabel = il.DefineLabel();
        var extendPathLabel = il.DefineLabel();
        var padHolesLabel = il.DefineLabel();
        var sparseExtendLabel = il.DefineLabel();
        var padLoopHead = il.DefineLabel();
        var padLoopExit = il.DefineLabel();
        var truncateSparseDoneLabel = il.DefineLabel();
        var denseTruncated = il.DefineLabel();
        var truncateForLoopHead = il.DefineLabel();
        var truncateForLoopBody = il.DefineLabel();
        var truncateForLoopNext = il.DefineLabel();
        var truncateForLoopExit = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, syncLength);

        // if (_isFrozen) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsFrozen);
        il.Emit(OpCodes.Brfalse, notFrozenLabel);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notFrozenLabel);

        // if (newLength < 0) throw;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Blt, negThrowLabel);

        // if (newLength > MaxLength) throw;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I8, TSArrayMaxLength);
        il.Emit(OpCodes.Bgt, tooBigThrowLabel);

        // if (newLength == _length) return;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Bne_Un, lengthChangedLabel);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(lengthChangedLabel);

        // if (newLength >= _length) goto extendPath;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Bge, extendPathLabel);

        // Object.seal records effective configurability in the descriptor
        // store. The array's non-extensible flag also covers preventExtensions,
        // which still permits deleting configurable elements.
        LocalBuilder? sealedArray = null;
        if (_features.UsesObjectIntegrityMutation)
        {
            sealedArray = il.DeclareLocal(_types.Boolean);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, runtime.DescriptorStorage.IsSealed);
            il.Emit(OpCodes.Stloc, sealedArray);
        }

        // ArraySetLength must also truncate indexed properties represented by
        // the descriptor store. First raise the effective length above the
        // highest non-configurable indexed descriptor, then delete every
        // configurable indexed descriptor at or above that effective length.
        // Dense/sparse storage is truncated to the same boundary below.
        var descriptorKeysLocal = il.DeclareLocal(_types.ListOfObject);
        var descriptorKeyLocal = il.DeclareLocal(_types.String);
        var descriptorIndexLocal = il.DeclareLocal(_types.UInt32);
        var descriptorLocal = il.DeclareLocal(runtime.DescriptorStorage.DescriptorType);
        var descriptorLoopIndexLocal = il.DeclareLocal(_types.Int32);
        var descriptorLoopCountLocal = il.DeclareLocal(_types.Int32);
        var descriptorFirstLoop = il.DefineLabel();
        var descriptorFirstNext = il.DefineLabel();
        var descriptorFirstDone = il.DefineLabel();
        var descriptorSecondLoop = il.DefineLabel();
        var descriptorSecondNext = il.DefineLabel();
        var descriptorSecondDone = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetAllExtraKeys);
        il.Emit(OpCodes.Stloc, descriptorKeysLocal);
        il.Emit(OpCodes.Ldloc, descriptorKeysLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, descriptorLoopCountLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, descriptorLoopIndexLocal);

        // Pass 1: compute the effective lower bound imposed by
        // non-configurable indexed descriptors.
        il.MarkLabel(descriptorFirstLoop);
        il.Emit(OpCodes.Ldloc, descriptorLoopIndexLocal);
        il.Emit(OpCodes.Ldloc, descriptorLoopCountLocal);
        il.Emit(OpCodes.Bge, descriptorFirstDone);
        il.Emit(OpCodes.Ldloc, descriptorKeysLocal);
        il.Emit(OpCodes.Ldloc, descriptorLoopIndexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Item").GetGetMethod()!);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Stloc, descriptorKeyLocal);
        il.Emit(OpCodes.Ldloc, descriptorKeyLocal);
        il.Emit(OpCodes.Brfalse, descriptorFirstNext);
        il.Emit(OpCodes.Ldloc, descriptorKeyLocal);
        il.Emit(OpCodes.Ldloca, descriptorIndexLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.UInt32, "TryParse", [_types.String, _types.UInt32.MakeByRefType()])!);
        il.Emit(OpCodes.Brfalse, descriptorFirstNext);
        il.Emit(OpCodes.Ldloc, descriptorIndexLocal);
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Beq, descriptorFirstNext);
        il.Emit(OpCodes.Ldloc, descriptorKeyLocal);
        il.Emit(OpCodes.Ldloca, descriptorIndexLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.UInt32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, descriptorFirstNext);
        il.Emit(OpCodes.Ldloc, descriptorIndexLocal);
        il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Blt_Un, descriptorFirstNext);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, descriptorKeyLocal);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, descriptorLocal);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Brfalse, descriptorFirstNext);
        var retainDescriptor = il.DefineLabel();
        if (sealedArray != null)
        {
            il.Emit(OpCodes.Ldloc, sealedArray);
            il.Emit(OpCodes.Brtrue, retainDescriptor);
        }
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Callvirt, runtime.DescriptorStorage.DescriptorConfigurable.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, descriptorFirstNext);
        il.MarkLabel(retainDescriptor);
        il.Emit(OpCodes.Ldloc, descriptorIndexLocal);
        il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Starg_S, (byte)1);
        il.MarkLabel(descriptorFirstNext);
        il.Emit(OpCodes.Ldloc, descriptorLoopIndexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, descriptorLoopIndexLocal);
        il.Emit(OpCodes.Br, descriptorFirstLoop);

        // Pass 2: remove configurable indexed descriptors that are actually
        // truncated at the effective length.
        il.MarkLabel(descriptorFirstDone);
        if (sealedArray != null)
        {
            il.Emit(OpCodes.Ldloc, sealedArray);
            il.Emit(OpCodes.Brtrue, descriptorSecondDone);
        }
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, descriptorLoopIndexLocal);
        il.MarkLabel(descriptorSecondLoop);
        il.Emit(OpCodes.Ldloc, descriptorLoopIndexLocal);
        il.Emit(OpCodes.Ldloc, descriptorLoopCountLocal);
        il.Emit(OpCodes.Bge, descriptorSecondDone);
        il.Emit(OpCodes.Ldloc, descriptorKeysLocal);
        il.Emit(OpCodes.Ldloc, descriptorLoopIndexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Item").GetGetMethod()!);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Stloc, descriptorKeyLocal);
        il.Emit(OpCodes.Ldloc, descriptorKeyLocal);
        il.Emit(OpCodes.Brfalse, descriptorSecondNext);
        il.Emit(OpCodes.Ldloc, descriptorKeyLocal);
        il.Emit(OpCodes.Ldloca, descriptorIndexLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.UInt32, "TryParse", [_types.String, _types.UInt32.MakeByRefType()])!);
        il.Emit(OpCodes.Brfalse, descriptorSecondNext);
        il.Emit(OpCodes.Ldloc, descriptorIndexLocal);
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Beq, descriptorSecondNext);
        il.Emit(OpCodes.Ldloc, descriptorKeyLocal);
        il.Emit(OpCodes.Ldloca, descriptorIndexLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.UInt32, "ToString", Type.EmptyTypes)!);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, descriptorSecondNext);
        il.Emit(OpCodes.Ldloc, descriptorIndexLocal);
        il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Blt_Un, descriptorSecondNext);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, descriptorKeyLocal);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.DeleteProperty);
        il.Emit(OpCodes.Pop);
        il.MarkLabel(descriptorSecondNext);
        il.Emit(OpCodes.Ldloc, descriptorLoopIndexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, descriptorLoopIndexLocal);
        il.Emit(OpCodes.Br, descriptorSecondLoop);
        il.MarkLabel(descriptorSecondDone);

        // Truncate path.
        // if (_sparse != null) remove keys >= newLength.
        var sparseCheckSkipLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Brfalse, sparseCheckSkipLabel);

        // Snapshot keys into a List<uint> (can't remove while iterating Dictionary.Keys),
        // then index it with a plain for-loop to avoid struct-enumerator complexity.
        var keysEnumerableType = _types.MakeGenericType(_types.IEnumerableOpen, _types.UInt32);
        var keysCollectionGetter = _types.GetProperty(construction.SparseType, "Keys")!.GetGetMethod()!;
        var listUIntType = _types.MakeGenericType(_types.ListOpen, _types.UInt32);
        var listUIntCtorFromEnum = _types.GetConstructor(listUIntType, [keysEnumerableType])!;
        var listUIntGetCount = _types.GetProperty(listUIntType, "Count")!.GetGetMethod()!;
        var listUIntGetItem = _types.GetMethod(listUIntType, "get_Item", [_types.Int32])!;

        var keysListLocal = il.DeclareLocal(listUIntType);
        var iLocal = il.DeclareLocal(_types.Int32);
        var countLocal = il.DeclareLocal(_types.Int32);
        var keyLocal = il.DeclareLocal(_types.UInt32);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Callvirt, keysCollectionGetter);
        il.Emit(OpCodes.Newobj, listUIntCtorFromEnum);
        il.Emit(OpCodes.Stloc, keysListLocal);

        il.Emit(OpCodes.Ldloc, keysListLocal);
        il.Emit(OpCodes.Callvirt, listUIntGetCount);
        il.Emit(OpCodes.Stloc, countLocal);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, iLocal);

        il.MarkLabel(truncateForLoopHead);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldloc, countLocal);
        il.Emit(OpCodes.Bge, truncateForLoopExit);

        // uint key = keysList[i];
        il.Emit(OpCodes.Ldloc, keysListLocal);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Callvirt, listUIntGetItem);
        il.Emit(OpCodes.Stloc, keyLocal);

        // if ((ulong)key < (ulong)newLength) skip;
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Blt_Un, truncateForLoopNext);

        // On a sealed array each present key raises the lower bound to
        // key + 1. Iterate stored keys only, even for a uint32-sized tail.
        if (sealedArray != null)
        {
            var remove = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, sealedArray);
            il.Emit(OpCodes.Brfalse, remove);
            il.Emit(OpCodes.Ldloc, keyLocal);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Ldc_I8, 1L);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Starg_S, (byte)1);
            il.Emit(OpCodes.Br, truncateForLoopNext);
            il.MarkLabel(remove);
        }

        // _sparse.Remove(key);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        EmitInvalidateSparseIndices(il, construction);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Callvirt, construction.Methods.SparseRemove);
        il.Emit(OpCodes.Pop);

        il.MarkLabel(truncateForLoopNext);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, iLocal);
        il.Emit(OpCodes.Br, truncateForLoopHead);
        il.MarkLabel(truncateForLoopExit);

        il.MarkLabel(sparseCheckSkipLabel);

        // Sealing leaves length writable. Skip trailing dense holes, but
        // stop at the last own element (including null or undefined).
        if (sealedArray != null)
        {
            var end = il.DeclareLocal(_types.Int32);
            var check = il.DefineLabel();
            var done = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, sealedArray);
            il.Emit(OpCodes.Brfalse, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
            il.Emit(OpCodes.Stloc, end);
            il.MarkLabel(check);
            il.Emit(OpCodes.Ldloc, end);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ble, done);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, end);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, end);
            il.Emit(OpCodes.Callvirt, construction.Methods.ListGetItem);
            il.Emit(OpCodes.Isinst, runtime.ArrayStorage.HoleType);
            il.Emit(OpCodes.Brtrue, check);
            il.Emit(OpCodes.Ldloc, end);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Starg_S, (byte)1);
            il.MarkLabel(done);
        }

        // Clear the dense suffix once, retaining the capacity for reuse.
        // A remaining sparse tail can still put newLength above Int32.MaxValue.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ble, denseTruncated);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListRemoveRange);

        il.MarkLabel(denseTruncated);

        // _length = newLength; TryCollapseSparse(); return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, construction.Length);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, tryCollapseSparse);

        il.MarkLabel(truncateSparseDoneLabel);
        il.Emit(OpCodes.Ret);

        // Extend path.
        il.MarkLabel(extendPathLabel);

        // long growth = newLength - _length;
        var growthLocal = il.DeclareLocal(_types.Int64);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, growthLocal);

        // if (_sparse != null || growth > SparseThreshold || newLength > int.MaxValue) → sparse extend
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Brtrue, sparseExtendLabel);

        il.Emit(OpCodes.Ldloc, growthLocal);
        il.Emit(OpCodes.Ldc_I8, (long)TSArraySparseThreshold);
        il.Emit(OpCodes.Bgt, sparseExtendLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I8, (long)int.MaxValue);
        il.Emit(OpCodes.Bgt, sparseExtendLabel);

        il.MarkLabel(padHolesLabel);

        // while (_dense.Count < newLength) _dense.Add($ArrayHole.Instance);
        il.MarkLabel(padLoopHead);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Bge, padLoopExit);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListAdd);
        il.Emit(OpCodes.Br, padLoopHead);

        il.MarkLabel(padLoopExit);
        // _length = (long)_dense.Count;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stfld, construction.Length);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(sparseExtendLabel);
        // _sparse ??= new Dictionary<uint,object?>();
        var hasSparseLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Brtrue, hasSparseLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Newobj, construction.SparseConstructor);
        il.Emit(OpCodes.Stfld, construction.Sparse);

        il.MarkLabel(hasSparseLabel);
        // _length = newLength;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, construction.Length);
        il.Emit(OpCodes.Ret);

        // Throw a real $RangeError instance wrapped in a CLR Exception so
        // catch blocks unwrap to a RangeError per ECMA-262 22.1.5.4. The
        // wrapping is inlined here because CreateException isn't yet emitted
        // at TSArray-time. Uses Exception.Data["__tsValue"] = $RangeError so
        // WrapException's existing __tsValue path returns the error instance.
        EmitInlineThrowError(il, runtime, "Invalid array length.", runtime.Errors.RangeErrorConstructor, negThrowLabel);
        EmitInlineThrowError(il, runtime, "Array length exceeds ECMA-262 uint32 maximum.", runtime.Errors.RangeErrorConstructor, tooBigThrowLabel);
    }

    /// <summary>
    /// Inlined equivalent of `$Runtime.CreateException(new $XError(message))`
    /// + Throw. Used by emitters that run before $Runtime is built (e.g.
    /// $Array, $TSObject). Stores the original `$XError` instance in
    /// `ex.Data["__tsValue"]` so `WrapException` returns it on catch.
    /// </summary>
    private void EmitInlineThrowError(ILGenerator il, EmittedRuntime runtime, string message, ConstructorBuilder errorCtor, System.Reflection.Emit.Label markLabel)
    {
        il.MarkLabel(markLabel);
        EmitInlineThrowErrorInline(il, message, errorCtor);
    }

    /// <summary>Inline form of <see cref="EmitInlineThrowError"/> that doesn't mark a label first.</summary>
    private void EmitInlineThrowErrorInline(ILGenerator il, string message, ConstructorBuilder errorCtor)
    {
        var errLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldstr, message);
        il.Emit(OpCodes.Newobj, errorCtor);
        il.Emit(OpCodes.Stloc, errLocal);
        var exLocal2 = il.DeclareLocal(_types.Exception);
        il.Emit(OpCodes.Ldstr, message);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.Exception, _types.String));
        il.Emit(OpCodes.Stloc, exLocal2);
        il.Emit(OpCodes.Ldloc, exLocal2);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Exception, "Data").GetGetMethod()!);
        il.Emit(OpCodes.Ldstr, "__tsValue");
        il.Emit(OpCodes.Ldloc, errLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.IDictionary, "set_Item"));
        il.Emit(OpCodes.Ldloc, exLocal2);
        il.Emit(OpCodes.Throw);
    }

    /// <summary>
    /// <c>public void DeleteAt(long index)</c> — ECMA-262 <c>delete arr[i]</c>.
    /// Turns the slot into a hole; length is unchanged. No-op for frozen
    /// arrays or out-of-range indices.
    /// </summary>
    private void EmitTSArrayDeleteAt(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedRuntime runtime, MethodBuilder syncLength)
    {
        var method = typeBuilder.DefineMethod("DeleteAt", MethodAttributes.Public, _types.Void, [_types.Int64]);
        runtime.ArrayStorage.DeleteAt = method;

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, runtime.ArrayStorage);
        var retLabel = il.DefineLabel();
        var denseDeleteLabel = il.DefineLabel();
        var sparseDeleteCheckLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, syncLength);

        // if (_isFrozen) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.IsFrozen);
        il.Emit(OpCodes.Brtrue, retLabel);

        // if ((ulong)index >= (ulong)_length) return;
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Blt, retLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Length);
        il.Emit(OpCodes.Bge, retLabel);

        // if (_sparse == null || index < _dense.Count) _dense[(int)index] = $ArrayHole.Instance;
        // else if (index <= uint.MaxValue) _sparse.Remove((uint)index);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        il.Emit(OpCodes.Brfalse, denseDeleteLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Bge, sparseDeleteCheckLabel);

        il.MarkLabel(denseDeleteLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldsfld, runtime.ArrayStorage.HoleInstance);
        il.Emit(OpCodes.Callvirt, construction.Methods.ListSetItem);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(sparseDeleteCheckLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I8, (long)uint.MaxValue);
        il.Emit(OpCodes.Bgt, retLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, construction.Sparse);
        EmitInvalidateSparseIndices(il, construction);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Callvirt, construction.Methods.SparseRemove);
        il.Emit(OpCodes.Pop);

        il.MarkLabel(retLabel);
        il.Emit(OpCodes.Ret);
    }

    private void EmitTSArrayToString(ArrayConstruction construction, TypeBuilder typeBuilder, EmittedArrayStorageRuntime arrays)
    {
        var method = typeBuilder.DefineMethod(
            "ToString",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            _types.String,
            Type.EmptyTypes
        );
        _ = method;

        var il = method.GetILGenerator();
        EmitTSArrayDeoptGuard(construction, il, arrays);

        // ToString renders _dense elements joined by comma — matches pre-refactor
        // behavior exactly. Hole-aware join lives in the array built-ins (M5).
        il.Emit(OpCodes.Ldstr, ",");
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.ListOfObject, "ToArray"));
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Join", [_types.String, _types.ObjectArray])!);
        il.Emit(OpCodes.Ret);
    }


    // Reserved for a future int→long convenience shim if needed by legacy call
    // sites. M1 does not add one because the legacy int-indexed Get/Set above
    // already cover the pre-Stage-E surface.
    private const long TSArraySparseThreshold = 1024;
    private const long TSArrayMaxWriteIndex = (long)uint.MaxValue - 1;
    private const long TSArrayMaxLength = (long)uint.MaxValue;
}
