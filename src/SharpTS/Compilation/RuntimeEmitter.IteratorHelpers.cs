using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

/// <summary>
/// Emits iterator helper methods and lazy wrapper types into the generated assembly.
/// Supports ES2025 Iterator Helpers: map, filter, take, drop, flatMap (lazy) and
/// reduce, toArray, forEach, some, every, find (eager).
/// </summary>
public partial class RuntimeEmitter
{
    private readonly record struct IteratorHelperInputs(
        EmittedErrorRuntime Errors,
        ConstructorInfo WrapperCtor,
        MethodInfo InvokeMethod,
        MethodInfo IsTruthy,
        MethodInfo TypeOf,
        EmittedGeneratorRuntime Generators,
        MethodInfo ToNumber,
        MethodInfo CloseIterator,
        FieldInfo UndefinedInstance,
        IteratorFromInputs From
    );

    private readonly record struct IteratorCallbackInputs(MethodInfo InvokeMethod, MethodInfo IsTruthy);

    private readonly record struct IteratorLimitInputs(EmittedErrorRuntime Errors,
        MethodInfo ToNumber, MethodInfo CloseIterator);

    private readonly record struct IteratorFromInputs(FieldInfo IteratorSymbol,
        MethodInfo GetIteratorFunction, MethodInfo InvokeMethod, ConstructorInfo ArrayIteratorCtor,
        ConstructorInfo WrapperCtor, Type UndefinedType);

    /// <summary>
    /// Emits all iterator helper methods and types.
    /// Must be called AFTER EmitIteratorMethodsAdvanced (needs IterateToList, InvokeMethodValue).
    /// </summary>
    private void EmitIteratorHelperMethods(TypeBuilder typeBuilder, ModuleBuilder moduleBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, IteratorHelperInputs inputs)
    {
        // Helper to normalize any iterable source to IEnumerator<object>
        EmitNormalizeToEnumerator(typeBuilder, iteratorHelpers, inputs.WrapperCtor, inputs.Errors);
        var withCallback = EmitNormalizeIteratorWithCallback(typeBuilder, iteratorHelpers, inputs);
        var invokeCallback = EmitIteratorCallback(typeBuilder, inputs.InvokeMethod, inputs.CloseIterator);
        var callback = new IteratorCallbackInputs(invokeCallback, inputs.IsTruthy);

        // Lazy wrapper types
        EmitMapIteratorType(moduleBuilder, iteratorHelpers, callback, inputs.CloseIterator);
        EmitFilterIteratorType(moduleBuilder, iteratorHelpers, callback, inputs.CloseIterator);
        EmitTakeIteratorType(moduleBuilder, iteratorHelpers, inputs.CloseIterator);
        EmitDropIteratorType(moduleBuilder, iteratorHelpers, inputs.CloseIterator);
        EmitFlatMapIteratorType(moduleBuilder, iteratorHelpers, invokeCallback, inputs.CloseIterator);

        // Lazy factory methods (on $Runtime)
        EmitIteratorMap(typeBuilder, iteratorHelpers, withCallback);
        EmitIteratorFilter(typeBuilder, iteratorHelpers, withCallback);
        var limits = new IteratorLimitInputs(inputs.Errors, inputs.ToNumber, inputs.CloseIterator);
        EmitIteratorTake(typeBuilder, iteratorHelpers, limits);
        EmitIteratorDrop(typeBuilder, iteratorHelpers, limits);
        EmitIteratorFlatMap(typeBuilder, iteratorHelpers, withCallback);

        // Eager methods (on $Runtime)
        EmitIteratorReduce(typeBuilder, iteratorHelpers, invokeCallback, inputs.Errors, withCallback);
        EmitIteratorToArray(typeBuilder, iteratorHelpers);
        EmitIteratorForEach(typeBuilder, iteratorHelpers, invokeCallback, inputs.UndefinedInstance, withCallback);
        EmitIteratorSome(typeBuilder, iteratorHelpers, callback, withCallback);
        EmitIteratorEvery(typeBuilder, iteratorHelpers, callback, withCallback);
        EmitIteratorFind(typeBuilder, iteratorHelpers, callback, withCallback);
        EmitIteratorNext(typeBuilder, iteratorHelpers, inputs.Generators, inputs.UndefinedInstance);
        EmitIteratorFrom(typeBuilder, iteratorHelpers, inputs.From);
    }

    // A failing callback closes the active cursor with a throw completion.
    // For lazy helpers, closing the helper itself marks it complete before
    // forwarding return() to the source, even when that method also throws.
    private MethodBuilder EmitIteratorCallback(TypeBuilder owner, MethodInfo invoke, MethodInfo close)
    {
        var method = owner.DefineMethod("IteratorCallback", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object, _types.ObjectArray]);
        var il = method.GetILGenerator();
        var result = il.DeclareLocal(_types.Object);
        var done = il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, invoke);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Leave, done);
        il.BeginCatchBlock(_types.Exception);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, close);
        il.Emit(OpCodes.Rethrow);
        il.EndExceptionBlock();
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ret);
        return method;
    }

    // Validate at helper creation, even when the source is empty or never
    // consumed. A bad callback closes the receiver with a throw completion.
    private MethodBuilder EmitNormalizeIteratorWithCallback(TypeBuilder typeBuilder,
        EmittedIteratorHelpersRuntime iteratorHelpers, IteratorHelperInputs inputs)
    {
        var method = typeBuilder.DefineMethod("NormalizeIteratorWithCallback",
            MethodAttributes.Private | MethodAttributes.Static, _types.IEnumeratorOfObject,
            [_types.Object, _types.Object]);
        var il = method.GetILGenerator();
        var valid = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.TypeOf);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, valid);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, inputs.CloseIterator);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor,
            "Iterator callback must be callable");
        il.MarkLabel(valid);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, iteratorHelpers.NormalizeToEnumerator);
        il.Emit(OpCodes.Ret);
        return method;
    }

    /// <summary>
    /// Emits NormalizeToEnumerator: converts any iterable source to IEnumerator&lt;object&gt;.
    /// Handles List&lt;object&gt;, IEnumerable&lt;object&gt;, and custom iterators via $IteratorWrapper.
    /// Signature: IEnumerator&lt;object&gt; NormalizeToEnumerator(object source)
    /// </summary>
    private void EmitNormalizeToEnumerator(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, ConstructorInfo wrapperCtor, EmittedErrorRuntime errors)
    {
        var method = typeBuilder.DefineMethod(
            "NormalizeToEnumerator",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.IEnumeratorOfObject,
            [_types.Object]
        );
        iteratorHelpers.NormalizeToEnumerator = method;

        var il = method.GetILGenerator();
        var tryEnumerableLabel = il.DefineLabel();
        var tryWrapperLabel = il.DefineLabel();
        var throwLabel = il.DefineLabel();

        // If source is already IEnumerator<object>, return it
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.IEnumeratorOfObject);
        il.Emit(OpCodes.Brfalse, tryEnumerableLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.IEnumeratorOfObject);
        il.Emit(OpCodes.Ret);

        // If source is IEnumerable<object>, call GetEnumerator
        il.MarkLabel(tryEnumerableLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.IEnumerableOfObject);
        il.Emit(OpCodes.Brfalse, tryWrapperLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.IEnumerableOfObject);
        var getEnumerator = _types.GetMethodNoParams(_types.IEnumerableOfObject, "GetEnumerator");
        il.Emit(OpCodes.Callvirt, getEnumerator);
        il.Emit(OpCodes.Ret);

        // Otherwise, wrap in $IteratorWrapper (for custom iterator objects with next())
        il.MarkLabel(tryWrapperLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, throwLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull); // runtimeType parameter (unused)
        il.Emit(OpCodes.Newobj, wrapperCtor);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(throwLabel);
        GuestErrorEmitter.ThrowError(il, errors.CreateException, errors.TypeErrorConstructor, "Value is not iterable.");
    }

    #region Lazy Iterator Types

    /// <summary>
    /// Emits $MapIterator: wraps a source enumerator and applies a callback to each element.
    /// Fields: _source (IEnumerator&lt;object&gt;), _callback (object), _index (int), _current (object)
    /// </summary>
    private void EmitMapIteratorType(ModuleBuilder moduleBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, IteratorCallbackInputs callback, MethodInfo closeIterator)
    {
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$MapIterator",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.Object,
            [_types.IEnumeratorOfObject, _types.IEnumerator, _types.IDisposable,
             _types.IEnumerableOfObject, _types.IEnumerable]
        );

        var sourceField = typeBuilder.DefineField("_source", _types.IEnumeratorOfObject, FieldAttributes.Private);
        var callbackField = typeBuilder.DefineField("_callback", _types.Object, FieldAttributes.Private);
        var indexField = typeBuilder.DefineField("_index", _types.Int32, FieldAttributes.Private);
        var currentField = typeBuilder.DefineField("_current", _types.Object, FieldAttributes.Private);
        var completedField = typeBuilder.DefineField("_completed", _types.Boolean, FieldAttributes.Private);

        // Constructor(IEnumerator<object> source, object callback)
        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public, CallingConventions.Standard,
            [_types.IEnumeratorOfObject, _types.Object]);
        iteratorHelpers.MapIteratorCtor = ctor;

        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, _types.GetConstructor(_types.Object, Type.EmptyTypes)!);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_1);
        ctorIl.Emit(OpCodes.Stfld, sourceField);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_2);
        ctorIl.Emit(OpCodes.Stfld, callbackField);
        ctorIl.Emit(OpCodes.Ret);

        // MoveNext: source.MoveNext() ? { _current = callback(source.Current, _index++); return true; } : false
        EmitCallbackMoveNext(typeBuilder, callback, sourceField, callbackField, indexField, currentField,
            includeIndex: true, filterMode: false, completedField);

        EmitCurrentProperty(typeBuilder, currentField);
        EmitResetThrows(typeBuilder);
        EmitDisposeIteratorSource(typeBuilder, sourceField, closeIterator, completedField);
        EmitGetEnumeratorReturnsSelf(typeBuilder);

        typeBuilder.CreateType();
    }

    /// <summary>
    /// Emits $FilterIterator: wraps a source enumerator and yields only elements matching a predicate.
    /// </summary>
    private void EmitFilterIteratorType(ModuleBuilder moduleBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, IteratorCallbackInputs callback, MethodInfo closeIterator)
    {
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$FilterIterator",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.Object,
            [_types.IEnumeratorOfObject, _types.IEnumerator, _types.IDisposable,
             _types.IEnumerableOfObject, _types.IEnumerable]
        );

        var sourceField = typeBuilder.DefineField("_source", _types.IEnumeratorOfObject, FieldAttributes.Private);
        var callbackField = typeBuilder.DefineField("_callback", _types.Object, FieldAttributes.Private);
        var indexField = typeBuilder.DefineField("_index", _types.Int32, FieldAttributes.Private);
        var currentField = typeBuilder.DefineField("_current", _types.Object, FieldAttributes.Private);
        var completedField = typeBuilder.DefineField("_completed", _types.Boolean, FieldAttributes.Private);

        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public, CallingConventions.Standard,
            [_types.IEnumeratorOfObject, _types.Object]);
        iteratorHelpers.FilterIteratorCtor = ctor;

        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, _types.GetConstructor(_types.Object, Type.EmptyTypes)!);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_1);
        ctorIl.Emit(OpCodes.Stfld, sourceField);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_2);
        ctorIl.Emit(OpCodes.Stfld, callbackField);
        ctorIl.Emit(OpCodes.Ret);

        // MoveNext: loop source.MoveNext(), call predicate, if truthy set current and return true
        EmitCallbackMoveNext(typeBuilder, callback, sourceField, callbackField, indexField, currentField,
            includeIndex: true, filterMode: true, completedField);

        EmitCurrentProperty(typeBuilder, currentField);
        EmitResetThrows(typeBuilder);
        EmitDisposeIteratorSource(typeBuilder, sourceField, closeIterator, completedField);
        EmitGetEnumeratorReturnsSelf(typeBuilder);

        typeBuilder.CreateType();
    }

    /// <summary>
    /// Emits $TakeIterator: wraps a source enumerator and yields at most 'limit' elements.
    /// </summary>
    private void EmitTakeIteratorType(ModuleBuilder moduleBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, MethodInfo closeIterator)
    {
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$TakeIterator",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.Object,
            [_types.IEnumeratorOfObject, _types.IEnumerator, _types.IDisposable,
             _types.IEnumerableOfObject, _types.IEnumerable]
        );

        var sourceField = typeBuilder.DefineField("_source", _types.IEnumeratorOfObject, FieldAttributes.Private);
        var limitField = typeBuilder.DefineField("_limit", _types.Double, FieldAttributes.Private);
        var countField = typeBuilder.DefineField("_count", _types.Double, FieldAttributes.Private);
        var currentField = typeBuilder.DefineField("_current", _types.Object, FieldAttributes.Private);
        var completedField = typeBuilder.DefineField("_completed", _types.Boolean, FieldAttributes.Private);

        // Constructor(IEnumerator<object> source, double integerLimit)
        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public, CallingConventions.Standard,
            [_types.IEnumeratorOfObject, _types.Double]);
        iteratorHelpers.TakeIteratorCtor = ctor;

        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, _types.GetConstructor(_types.Object, Type.EmptyTypes)!);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_1);
        ctorIl.Emit(OpCodes.Stfld, sourceField);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_2);
        ctorIl.Emit(OpCodes.Stfld, limitField);
        ctorIl.Emit(OpCodes.Ret);

        // MoveNext: if (_count >= _limit) return false; if (!source.MoveNext()) return false; _current = source.Current; _count++; return true;
        var moveNext = typeBuilder.DefineMethod(
            "MoveNext", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            _types.Boolean, Type.EmptyTypes);
        var il = moveNext.GetILGenerator();
        var returnFalseLabel = il.DefineLabel();
        var limitReached = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, completedField);
        il.Emit(OpCodes.Brtrue, returnFalseLabel);

        // if (_count >= _limit) return false
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, countField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, limitField);
        il.Emit(OpCodes.Bge, limitReached);

        // A next/value failure completes this helper without closing its source.
        // Successful advancement reopens it until the next resume or disposal.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, completedField);
        // if (!source.MoveNext()) return false
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sourceField);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        // _current = source.Current
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sourceField);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        il.Emit(OpCodes.Stfld, currentField);

        // _count++
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, countField);
        il.Emit(OpCodes.Ldc_R8, 1d);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, countField);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, completedField);

        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(limitReached);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, completedField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sourceField);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, closeIterator);
        il.MarkLabel(returnFalseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        EmitCurrentProperty(typeBuilder, currentField);
        EmitResetThrows(typeBuilder);
        EmitDisposeIteratorSource(typeBuilder, sourceField, closeIterator, completedField);
        EmitGetEnumeratorReturnsSelf(typeBuilder);

        typeBuilder.CreateType();
    }

    /// <summary>
    /// Emits $DropIterator: wraps a source enumerator and skips the first 'count' elements.
    /// </summary>
    private void EmitDropIteratorType(ModuleBuilder moduleBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, MethodInfo closeIterator)
    {
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$DropIterator",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.Object,
            [_types.IEnumeratorOfObject, _types.IEnumerator, _types.IDisposable,
             _types.IEnumerableOfObject, _types.IEnumerable]
        );

        var sourceField = typeBuilder.DefineField("_source", _types.IEnumeratorOfObject, FieldAttributes.Private);
        var toDropField = typeBuilder.DefineField("_toDrop", _types.Double, FieldAttributes.Private);
        var droppedField = typeBuilder.DefineField("_dropped", _types.Double, FieldAttributes.Private);
        var currentField = typeBuilder.DefineField("_current", _types.Object, FieldAttributes.Private);
        var completedField = typeBuilder.DefineField("_completed", _types.Boolean, FieldAttributes.Private);

        // Constructor(IEnumerator<object> source, double integerLimit)
        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public, CallingConventions.Standard,
            [_types.IEnumeratorOfObject, _types.Double]);
        iteratorHelpers.DropIteratorCtor = ctor;

        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, _types.GetConstructor(_types.Object, Type.EmptyTypes)!);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_1);
        ctorIl.Emit(OpCodes.Stfld, sourceField);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_2);
        ctorIl.Emit(OpCodes.Stfld, toDropField);
        ctorIl.Emit(OpCodes.Ret);

        // MoveNext: skip while _dropped < _toDrop; then yield from source
        var moveNext = typeBuilder.DefineMethod(
            "MoveNext", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            _types.Boolean, Type.EmptyTypes);
        var il = moveNext.GetILGenerator();
        var skipLoopLabel = il.DefineLabel();
        var skipCheckLabel = il.DefineLabel();
        var yieldLabel = il.DefineLabel();
        var returnFalseLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, completedField);
        il.Emit(OpCodes.Brtrue, returnFalseLabel);

        // Skip loop: while (_dropped < _toDrop)
        il.Emit(OpCodes.Br, skipCheckLabel);

        il.MarkLabel(skipLoopLabel);
        // if (!source.MoveNext()) return false
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sourceField);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, returnFalseLabel);
        // _dropped++
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, droppedField);
        il.Emit(OpCodes.Ldc_R8, 1d);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, droppedField);

        il.MarkLabel(skipCheckLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, droppedField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, toDropField);
        il.Emit(OpCodes.Blt, skipLoopLabel);

        // After skipping, yield from source
        il.MarkLabel(yieldLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sourceField);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        // _current = source.Current
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sourceField);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        il.Emit(OpCodes.Stfld, currentField);

        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnFalseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, completedField);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        EmitCurrentProperty(typeBuilder, currentField);
        EmitResetThrows(typeBuilder);
        EmitDisposeIteratorSource(typeBuilder, sourceField, closeIterator, completedField);
        EmitGetEnumeratorReturnsSelf(typeBuilder);

        typeBuilder.CreateType();
    }

    /// <summary>
    /// Emits $FlatMapIterator: wraps a source enumerator, calls callback for each element,
    /// and flattens the result by iterating inner results.
    /// </summary>
    private void EmitFlatMapIteratorType(ModuleBuilder moduleBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, MethodInfo invokeMethod, MethodInfo closeIterator)
    {
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$FlatMapIterator",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.Object,
            [_types.IEnumeratorOfObject, _types.IEnumerator, _types.IDisposable,
             _types.IEnumerableOfObject, _types.IEnumerable]
        );

        var sourceField = typeBuilder.DefineField("_source", _types.IEnumeratorOfObject, FieldAttributes.Private);
        var callbackField = typeBuilder.DefineField("_callback", _types.Object, FieldAttributes.Private);
        var indexField = typeBuilder.DefineField("_index", _types.Int32, FieldAttributes.Private);
        var currentField = typeBuilder.DefineField("_current", _types.Object, FieldAttributes.Private);
        var completedField = typeBuilder.DefineField("_completed", _types.Boolean, FieldAttributes.Private);
        var innerField = typeBuilder.DefineField("_inner", _types.IEnumeratorOfObject, FieldAttributes.Private);

        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public, CallingConventions.Standard,
            [_types.IEnumeratorOfObject, _types.Object]);
        iteratorHelpers.FlatMapIteratorCtor = ctor;

        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, _types.GetConstructor(_types.Object, Type.EmptyTypes)!);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_1);
        ctorIl.Emit(OpCodes.Stfld, sourceField);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldarg_2);
        ctorIl.Emit(OpCodes.Stfld, callbackField);
        ctorIl.Emit(OpCodes.Ret);

        // MoveNext: advance inner; if exhausted advance outer -> callback -> new inner
        var moveNext = typeBuilder.DefineMethod(
            "MoveNext", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            _types.Boolean, Type.EmptyTypes);
        var il = moveNext.GetILGenerator();
        var tryInnerLabel = il.DefineLabel();
        var advanceOuterLabel = il.DefineLabel();
        var returnFalseLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, completedField);
        il.Emit(OpCodes.Brtrue, returnFalseLabel);

        // try inner first
        il.MarkLabel(tryInnerLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, innerField);
        il.Emit(OpCodes.Brfalse, advanceOuterLabel);

        // if (inner.MoveNext())
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, innerField);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, advanceOuterLabel);

        // _current = inner.Current; return true;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, innerField);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        il.Emit(OpCodes.Stfld, currentField);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        // advance outer
        il.MarkLabel(advanceOuterLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sourceField);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        // result = IteratorCallback(this, callback, [source.Current, _index++])
        // Build args array
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Newarr, _types.Object);

        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sourceField);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        il.Emit(OpCodes.Stelem_Ref);

        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, indexField);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Stelem_Ref);

        // _index++
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, indexField);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, indexField);

        // Call IteratorCallback
        var argsLocal = il.DeclareLocal(_types.ObjectArray);
        il.Emit(OpCodes.Stloc, argsLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, callbackField);
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Call, invokeMethod);

        // this._inner = NormalizeToEnumerator(result)
        il.Emit(OpCodes.Call, iteratorHelpers.NormalizeToEnumerator);
        var innerLocal = il.DeclareLocal(_types.IEnumeratorOfObject);
        il.Emit(OpCodes.Stloc, innerLocal);   // pop enumerator into local
        il.Emit(OpCodes.Ldarg_0);              // push this
        il.Emit(OpCodes.Ldloc, innerLocal);    // push enumerator
        il.Emit(OpCodes.Stfld, innerField);    // this._inner = enumerator

        // Go back to tryInner
        il.Emit(OpCodes.Br, tryInnerLabel);

        il.MarkLabel(returnFalseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, completedField);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        EmitCurrentProperty(typeBuilder, currentField);
        EmitResetThrows(typeBuilder);
        EmitDisposeIteratorSource(typeBuilder, sourceField, closeIterator, completedField, innerField);
        EmitGetEnumeratorReturnsSelf(typeBuilder);

        typeBuilder.CreateType();
    }

    #endregion

    #region Shared Iterator Type Helpers

    /// <summary>
    /// Emits MoveNext for map/filter iterator types.
    /// For map: calls callback and stores result as current.
    /// For filter: loops until predicate returns truthy.
    /// </summary>
    private void EmitCallbackMoveNext(TypeBuilder typeBuilder, IteratorCallbackInputs callback,
        FieldBuilder sourceField, FieldBuilder callbackField, FieldBuilder indexField, FieldBuilder currentField,
        bool includeIndex, bool filterMode, FieldBuilder? completed = null)
    {
        var moveNext = typeBuilder.DefineMethod(
            "MoveNext", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            _types.Boolean, Type.EmptyTypes);
        var il = moveNext.GetILGenerator();

        var loopStartLabel = il.DefineLabel();
        var returnFalseLabel = il.DefineLabel();

        il.MarkLabel(loopStartLabel);

        if (completed != null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, completed);
            il.Emit(OpCodes.Brtrue, returnFalseLabel);
        }

        // if (!source.MoveNext()) return false
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sourceField);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        // Build args: [source.Current, index]
        var argCount = includeIndex ? 2 : 1;
        il.Emit(OpCodes.Ldc_I4, argCount);
        il.Emit(OpCodes.Newarr, _types.Object);

        // args[0] = source.Current
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sourceField);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        il.Emit(OpCodes.Stelem_Ref);

        if (includeIndex)
        {
            // args[1] = (double)_index
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, indexField);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Stelem_Ref);
        }

        // _index++
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, indexField);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, indexField);

        // result = IteratorCallback(this, callback, args)
        var argsLocal = il.DeclareLocal(_types.ObjectArray);
        il.Emit(OpCodes.Stloc, argsLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, callbackField);
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Call, callback.InvokeMethod);

        if (filterMode)
        {
            // if (!IsTruthy(result)) goto loopStart (skip this element)
            il.Emit(OpCodes.Call, callback.IsTruthy);
            il.Emit(OpCodes.Brfalse, loopStartLabel);

            // Passed filter: _current = source.Current (not the callback result)
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, sourceField);
            il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
            il.Emit(OpCodes.Stfld, currentField);
        }
        else
        {
            // Map mode: _current = result (result is on stack from InvokeMethodValue)
            var resultLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Stloc, resultLocal);  // pop result into local
            il.Emit(OpCodes.Ldarg_0);              // push this
            il.Emit(OpCodes.Ldloc, resultLocal);   // push result
            il.Emit(OpCodes.Stfld, currentField);  // this._current = result
        }

        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnFalseLabel);
        if (completed != null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stfld, completed);
        }
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    private void EmitCurrentProperty(TypeBuilder typeBuilder, FieldBuilder currentField)
    {
        // Generic Current property
        var currentProp = typeBuilder.DefineProperty("Current", PropertyAttributes.None, _types.Object, Type.EmptyTypes);
        var currentGetter = typeBuilder.DefineMethod(
            "get_Current",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            _types.Object, Type.EmptyTypes);
        var il = currentGetter.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, currentField);
        il.Emit(OpCodes.Ret);
        currentProp.SetGetMethod(currentGetter);

        // Non-generic IEnumerator.Current
        var ienumeratorCurrentGetter = typeBuilder.DefineMethod(
            "System.Collections.IEnumerator.get_Current",
            MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.SpecialName |
            MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Final,
            _types.Object, Type.EmptyTypes);
        var il2 = ienumeratorCurrentGetter.GetILGenerator();
        il2.Emit(OpCodes.Ldarg_0);
        il2.Emit(OpCodes.Ldfld, currentField);
        il2.Emit(OpCodes.Ret);
        typeBuilder.DefineMethodOverride(ienumeratorCurrentGetter, _types.GetProperty(_types.IEnumerator, "Current")!.GetGetMethod()!);
    }

    private void EmitResetThrows(TypeBuilder typeBuilder)
    {
        var reset = typeBuilder.DefineMethod(
            "Reset", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            _types.Void, Type.EmptyTypes);
        var il = reset.GetILGenerator();
        il.Emit(OpCodes.Ldstr, "Reset is not supported");
        il.Emit(OpCodes.Newobj, typeof(NotSupportedException).GetConstructor([typeof(string)])!);
        il.Emit(OpCodes.Throw);
    }

    private void EmitDisposeIteratorSource(TypeBuilder typeBuilder, FieldBuilder source,
        MethodInfo closeIterator, FieldBuilder? completed = null, FieldBuilder? inner = null)
    {
        completed ??= typeBuilder.DefineField("_disposed", _types.Boolean, FieldAttributes.Private);
        var dispose = typeBuilder.DefineMethod(
            "Dispose", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            _types.Void, Type.EmptyTypes);
        var il = dispose.GetILGenerator();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, completed);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, completed);
        void Close(FieldBuilder field, bool preserveThrow)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(preserveThrow ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, closeIterator);
        }
        if (inner is not null)
        {
            var closeOuter = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, inner);
            il.Emit(OpCodes.Brfalse, closeOuter);
            il.BeginExceptionBlock();
            Close(inner, false);
            il.Emit(OpCodes.Leave, closeOuter);
            il.BeginCatchBlock(_types.Exception);
            il.Emit(OpCodes.Pop);
            Close(source, true);
            il.Emit(OpCodes.Rethrow);
            il.EndExceptionBlock();
            il.MarkLabel(closeOuter);
        }
        Close(source, false);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ret);
    }

    private void EmitGetEnumeratorReturnsSelf(TypeBuilder typeBuilder)
    {
        // IEnumerable<object>.GetEnumerator()
        var getEnum = typeBuilder.DefineMethod(
            "GetEnumerator",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            _types.IEnumeratorOfObject, Type.EmptyTypes);
        var il = getEnum.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);

        // IEnumerable.GetEnumerator() explicit
        var getEnumNonGeneric = typeBuilder.DefineMethod(
            "System.Collections.IEnumerable.GetEnumerator",
            MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.HideBySig |
            MethodAttributes.NewSlot | MethodAttributes.Final,
            _types.IEnumerator, Type.EmptyTypes);
        var il2 = getEnumNonGeneric.GetILGenerator();
        il2.Emit(OpCodes.Ldarg_0);
        il2.Emit(OpCodes.Ret);
        typeBuilder.DefineMethodOverride(getEnumNonGeneric,
            _types.GetMethod(_types.IEnumerable, "GetEnumerator")!);
    }

    #endregion

    #region Lazy Factory Methods (on $Runtime)

    private void EmitIteratorMap(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, MethodInfo withCallback)
    {
        // static object IteratorMap(object source, object callback)
        // Returns a lazy $MapIterator wrapping the normalized source enumerator
        var method = typeBuilder.DefineMethod(
            "IteratorMap", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object]);
        iteratorHelpers.Map = method;

        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, withCallback);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Newobj, iteratorHelpers.MapIteratorCtor);
        il.Emit(OpCodes.Ret);
    }

    private void EmitIteratorFilter(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, MethodInfo withCallback)
    {
        var method = typeBuilder.DefineMethod(
            "IteratorFilter", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object]);
        iteratorHelpers.Filter = method;

        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, withCallback);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Newobj, iteratorHelpers.FilterIteratorCtor);
        il.Emit(OpCodes.Ret);
    }

    private void EmitIteratorTake(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, IteratorLimitInputs inputs)
    {
        iteratorHelpers.Take = EmitIteratorLimitFactory(typeBuilder, iteratorHelpers.NormalizeToEnumerator,
            iteratorHelpers.TakeIteratorCtor, inputs, "IteratorTake");
    }

    private void EmitIteratorDrop(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, IteratorLimitInputs inputs)
    {
        iteratorHelpers.Drop = EmitIteratorLimitFactory(typeBuilder, iteratorHelpers.NormalizeToEnumerator,
            iteratorHelpers.DropIteratorCtor, inputs, "IteratorDrop");
    }

    private MethodBuilder EmitIteratorLimitFactory(TypeBuilder typeBuilder, MethodInfo normalize,
        ConstructorInfo constructor, IteratorLimitInputs inputs, string name)
    {
        var method = typeBuilder.DefineMethod(
            name, MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object]);
        var il = method.GetILGenerator();
        var limit = il.DeclareLocal(_types.Double);
        var invalid = il.DefineLabel();
        var valid = il.DefineLabel();
        // Coercion/validation precedes source normalization. A resulting throw
        // closes the receiver, retaining that throw even if close itself fails.
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ToNumber);
        il.Emit(OpCodes.Stloc, limit);
        il.Emit(OpCodes.Ldloc, limit);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNaN", [_types.Double]));
        il.Emit(OpCodes.Brtrue, invalid);
        il.Emit(OpCodes.Ldloc, limit);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Truncate", [_types.Double]));
        il.Emit(OpCodes.Stloc, limit);
        il.Emit(OpCodes.Ldloc, limit);
        il.Emit(OpCodes.Ldc_R8, 0d);
        il.Emit(OpCodes.Blt, invalid);
        il.Emit(OpCodes.Leave, valid);
        il.MarkLabel(invalid);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.RangeErrorConstructor,
            "Iterator limit must be a non-negative number");
        il.BeginCatchBlock(_types.Exception);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, inputs.CloseIterator);
        il.Emit(OpCodes.Rethrow);
        il.EndExceptionBlock();
        il.MarkLabel(valid);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, normalize);
        il.Emit(OpCodes.Ldloc, limit);
        il.Emit(OpCodes.Newobj, constructor);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private void EmitIteratorFlatMap(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, MethodInfo withCallback)
    {
        var method = typeBuilder.DefineMethod(
            "IteratorFlatMap", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object]);
        iteratorHelpers.FlatMap = method;

        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, withCallback);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Newobj, iteratorHelpers.FlatMapIteratorCtor);
        il.Emit(OpCodes.Ret);
    }

    #endregion

    #region Eager Methods (on $Runtime)

    private void EmitIteratorReduce(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, MethodInfo invokeMethod, EmittedErrorRuntime errors, MethodInfo withCallback)
    {
        // static object IteratorReduce(object source, object callback, object initial, bool hasInitial)
        var method = typeBuilder.DefineMethod(
            "IteratorReduce", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object, _types.Object, _types.Boolean]);
        iteratorHelpers.Reduce = method;

        var il = method.GetILGenerator();
        var accLocal = il.DeclareLocal(_types.Object);
        var firstLocal = il.DeclareLocal(_types.Boolean);
        var enumLocal = il.DeclareLocal(_types.IEnumeratorOfObject);
        var argsLocal = il.DeclareLocal(_types.ObjectArray);

        var loopStartLabel = il.DefineLabel();
        var loopEndLabel = il.DefineLabel();
        var notFirstLabel = il.DefineLabel();
        var throwLabel = il.DefineLabel();

        // acc = initial; first = !hasInitial
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stloc, accLocal);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Stloc, firstLocal);

        // enum = NormalizeToEnumerator(source)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, withCallback);
        il.Emit(OpCodes.Stloc, enumLocal);

        // Allocate args array [2]
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, argsLocal);

        // Loop
        il.MarkLabel(loopStartLabel);
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, loopEndLabel);

        // if (first) { acc = current; first = false; continue; }
        il.Emit(OpCodes.Ldloc, firstLocal);
        il.Emit(OpCodes.Brfalse, notFirstLabel);
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        il.Emit(OpCodes.Stloc, accLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, firstLocal);
        il.Emit(OpCodes.Br, loopStartLabel);

        il.MarkLabel(notFirstLabel);
        // args[0] = acc; args[1] = current
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, accLocal);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        il.Emit(OpCodes.Stelem_Ref);

        // acc = IteratorCallback(source, callback, args)
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Call, invokeMethod);
        il.Emit(OpCodes.Stloc, accLocal);
        il.Emit(OpCodes.Br, loopStartLabel);

        il.MarkLabel(loopEndLabel);
        // if (first) throw TypeError
        il.Emit(OpCodes.Ldloc, firstLocal);
        il.Emit(OpCodes.Brtrue, throwLabel);
        il.Emit(OpCodes.Ldloc, accLocal);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(throwLabel);
        GuestErrorEmitter.ThrowError(il, errors.CreateException, errors.TypeErrorConstructor, "Reduce of empty iterator with no initial value.");
    }

    private void EmitIteratorToArray(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers)
    {
        // static object IteratorToArray(object source)
        var method = typeBuilder.DefineMethod(
            "IteratorToArray", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object]);
        iteratorHelpers.ToArray = method;

        var il = method.GetILGenerator();
        var listLocal = il.DeclareLocal(_types.ListOfObject);
        var enumLocal = il.DeclareLocal(_types.IEnumeratorOfObject);
        var loopLabel = il.DefineLabel();
        var doneLabel = il.DefineLabel();

        // var list = new List<object>()
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, _types.EmptyTypes));
        il.Emit(OpCodes.Stloc, listLocal);

        // var enum = NormalizeToEnumerator(source)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, iteratorHelpers.NormalizeToEnumerator);
        il.Emit(OpCodes.Stloc, enumLocal);

        il.MarkLabel(loopLabel);
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, doneLabel);

        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        var addMethod = _types.GetMethod(_types.ListOfObject, "Add", [_types.Object])!;
        il.Emit(OpCodes.Callvirt, addMethod);
        il.Emit(OpCodes.Br, loopLabel);

        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ret);
    }

    private void EmitIteratorForEach(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers,
        MethodInfo invokeMethod, FieldInfo undefinedInstance, MethodInfo withCallback)
    {
        // static object IteratorForEach(object source, object callback)
        var method = typeBuilder.DefineMethod(
            "IteratorForEach", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object]);
        iteratorHelpers.ForEach = method;

        var il = method.GetILGenerator();
        var enumLocal = il.DeclareLocal(_types.IEnumeratorOfObject);
        var indexLocal = il.DeclareLocal(_types.Int32);
        var argsLocal = il.DeclareLocal(_types.ObjectArray);
        var loopLabel = il.DefineLabel();
        var doneLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, withCallback);
        il.Emit(OpCodes.Stloc, enumLocal);

        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, argsLocal);

        il.MarkLabel(loopLabel);
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, doneLabel);

        // args[0] = current, args[1] = index
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        il.Emit(OpCodes.Stelem_Ref);

        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Stelem_Ref);

        // index++
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);

        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Call, invokeMethod);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Br, loopLabel);

        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Ldsfld, undefinedInstance);
        il.Emit(OpCodes.Ret);
    }

    private void EmitIteratorSome(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, IteratorCallbackInputs callback, MethodInfo withCallback)
    {
        EmitIteratorPredicateMethod(typeBuilder, withCallback, callback, "IteratorSome",
            trueOnMatch: true, out var methodBuilder);
        iteratorHelpers.Some = methodBuilder;
    }

    private void EmitIteratorEvery(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, IteratorCallbackInputs callback, MethodInfo withCallback)
    {
        EmitIteratorPredicateMethod(typeBuilder, withCallback, callback, "IteratorEvery",
            trueOnMatch: false, out var methodBuilder);
        iteratorHelpers.Every = methodBuilder;
    }

    /// <summary>
    /// Emits a predicate-based iterator method (some/every).
    /// For some: returns true on first truthy match, false if none match.
    /// For every: returns false on first falsy match, true if all match.
    /// </summary>
    private void EmitIteratorPredicateMethod(TypeBuilder typeBuilder, MethodInfo withCallback, IteratorCallbackInputs callback,
        string name, bool trueOnMatch, out MethodBuilder methodBuilder)
    {
        var method = typeBuilder.DefineMethod(
            name, MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object]);
        methodBuilder = method;

        var il = method.GetILGenerator();
        var enumLocal = il.DeclareLocal(_types.IEnumeratorOfObject);
        var indexLocal = il.DeclareLocal(_types.Int32);
        var argsLocal = il.DeclareLocal(_types.ObjectArray);
        var loopLabel = il.DefineLabel();
        var doneLabel = il.DefineLabel();
        var earlyReturnLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, withCallback);
        il.Emit(OpCodes.Stloc, enumLocal);

        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, argsLocal);

        il.MarkLabel(loopLabel);
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, doneLabel);

        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        il.Emit(OpCodes.Stelem_Ref);

        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Stelem_Ref);

        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);

        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Call, callback.InvokeMethod);
        il.Emit(OpCodes.Call, callback.IsTruthy);

        if (trueOnMatch)
        {
            // some: if truthy -> return true
            il.Emit(OpCodes.Brtrue, earlyReturnLabel);
        }
        else
        {
            // every: if not truthy -> return false
            il.Emit(OpCodes.Brfalse, earlyReturnLabel);
        }
        il.Emit(OpCodes.Br, loopLabel);

        // Early return
        il.MarkLabel(earlyReturnLabel);
        il.Emit(trueOnMatch ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Box, _types.Boolean);
        il.Emit(OpCodes.Ret);

        // Done (exhausted)
        il.MarkLabel(doneLabel);
        il.Emit(trueOnMatch ? OpCodes.Ldc_I4_0 : OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Box, _types.Boolean);
        il.Emit(OpCodes.Ret);
    }

    private void EmitIteratorFind(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, IteratorCallbackInputs callback, MethodInfo withCallback)
    {
        var method = typeBuilder.DefineMethod(
            "IteratorFind", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object]);
        iteratorHelpers.Find = method;

        var il = method.GetILGenerator();
        var enumLocal = il.DeclareLocal(_types.IEnumeratorOfObject);
        var indexLocal = il.DeclareLocal(_types.Int32);
        var argsLocal = il.DeclareLocal(_types.ObjectArray);
        var currentLocal = il.DeclareLocal(_types.Object);
        var loopLabel = il.DefineLabel();
        var doneLabel = il.DefineLabel();
        var foundLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, withCallback);
        il.Emit(OpCodes.Stloc, enumLocal);

        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, argsLocal);

        il.MarkLabel(loopLabel);
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, doneLabel);

        // Save current
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        il.Emit(OpCodes.Stloc, currentLocal);

        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Stelem_Ref);

        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Stelem_Ref);

        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);

        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, argsLocal);
        il.Emit(OpCodes.Call, callback.InvokeMethod);
        il.Emit(OpCodes.Call, callback.IsTruthy);
        il.Emit(OpCodes.Brtrue, foundLabel);
        il.Emit(OpCodes.Br, loopLabel);

        il.MarkLabel(foundLabel);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
    }

    private void EmitIteratorNext(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, EmittedGeneratorRuntime generators, FieldInfo undefinedInstance)
    {
        // static object IteratorNext(object source, object sent)
        // Calls MoveNext on the source (which should already be an IEnumerator from prior normalization
        // or a lazy iterator type). Returns a Dictionary<string, object?> with value and done.
        // `sent` is the value passed to next(v); it only has an effect for SharpTS
        // generators, which thread it into the resumed yield (#452).
        var method = typeBuilder.DefineMethod(
            "IteratorNext", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object]);
        iteratorHelpers.Next = method;

        var il = method.GetILGenerator();
        var enumLocal = il.DeclareLocal(_types.IEnumeratorOfObject);
        var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        var doneLabel = il.DefineLabel();

        // SharpTS generators implement $IGenerator. Route through next(value) so the
        // sent value reaches the suspended yield; the call also drives MoveNext and
        // builds the {value,done} result. Other sources (BCL enumerators from
        // array.values(), user iterators) carry no resume slot — fall through and
        // drive MoveNext directly (the sent value is ignored, matching the spec's
        // "the next method of a built-in iterator ignores its argument").
        if (generators.Type != null)
        {
            var notGeneratorLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, generators.Type);
            il.Emit(OpCodes.Brfalse, notGeneratorLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, generators.Type);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, generators.Next);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notGeneratorLabel);
        }

        // Normalize source to IEnumerator<object>
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, iteratorHelpers.NormalizeToEnumerator);
        il.Emit(OpCodes.Stloc, enumLocal);

        // Call MoveNext
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.IEnumerator, "MoveNext"));
        il.Emit(OpCodes.Brfalse, doneLabel);

        // MoveNext returned true — build { value: Current, done: false }
        il.Emit(OpCodes.Newobj, _types.DictionaryStringObjectCtor);
        il.Emit(OpCodes.Stloc, dictLocal);

        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldstr, "value");
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        il.Emit(OpCodes.Callvirt, _types.DictionaryStringObjectSetItem);

        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldstr, "done");
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Box, _types.Boolean);
        il.Emit(OpCodes.Callvirt, _types.DictionaryStringObjectSetItem);

        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ret);

        // MoveNext returned false — build { value: <completion>, done: true }
        // ECMA-262 27.3.2: the completion value is the generator's return expression
        // result. SharpTS-emitted generators preserve it in Current even after MoveNext
        // returns false (see EmitReturn in GeneratorMoveNextEmitter.Statements.cs). Native
        // IEnumerators may throw on Current after done; swallow the exception to null.
        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Newobj, _types.DictionaryStringObjectCtor);
        il.Emit(OpCodes.Stloc, dictLocal);

        var completionLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldsfld, undefinedInstance);
        il.Emit(OpCodes.Stloc, completionLocal);
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldloc, enumLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.IEnumeratorOfObject, "Current"));
        var currentLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Stloc, currentLocal);
        il.Emit(OpCodes.Ldloc, currentLocal);
        var keepLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, keepLabel);
        il.Emit(OpCodes.Ldloc, currentLocal);
        il.Emit(OpCodes.Stloc, completionLocal);
        il.MarkLabel(keepLabel);
        il.BeginCatchBlock(typeof(Exception));
        il.Emit(OpCodes.Pop);
        il.EndExceptionBlock();

        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldstr, "value");
        il.Emit(OpCodes.Ldloc, completionLocal);
        il.Emit(OpCodes.Callvirt, _types.DictionaryStringObjectSetItem);

        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldstr, "done");
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Box, _types.Boolean);
        il.Emit(OpCodes.Callvirt, _types.DictionaryStringObjectSetItem);

        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ret);
    }

    private void EmitIteratorFrom(TypeBuilder typeBuilder, EmittedIteratorHelpersRuntime iteratorHelpers, IteratorFromInputs inputs)
    {
        var method = typeBuilder.DefineMethod(
            "IteratorFrom", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object]);
        iteratorHelpers.From = method;

        var il = method.GetILGenerator();
        var iteratorMethod = il.DeclareLocal(_types.Object);
        var iterator = il.DeclareLocal(_types.Object);
        var defaultIterator = il.DefineLabel();
        var compatibleIterator = il.DefineLabel();
        var normalize = il.DefineLabel();

        // Select a custom @@iterator once, before default native adaptation.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, inputs.IteratorSymbol);
        il.Emit(OpCodes.Call, inputs.GetIteratorFunction);
        il.Emit(OpCodes.Stloc, iteratorMethod);
        il.Emit(OpCodes.Ldloc, iteratorMethod);
        il.Emit(OpCodes.Brfalse, defaultIterator);
        il.Emit(OpCodes.Ldloc, iteratorMethod);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, defaultIterator);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, iteratorMethod);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Call, inputs.InvokeMethod);
        il.Emit(OpCodes.Stloc, iterator);
        il.Emit(OpCodes.Ldloc, iterator);
        il.Emit(OpCodes.Isinst, _types.IEnumeratorOfObject);
        il.Emit(OpCodes.Brtrue, compatibleIterator);
        il.Emit(OpCodes.Ldloc, iterator);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Newobj, inputs.WrapperCtor);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(compatibleIterator);
        il.Emit(OpCodes.Ldloc, iterator);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(defaultIterator);
        // Array values use live indexed reads, including descriptor getters.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brfalse, normalize);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newobj, inputs.ArrayIteratorCtor);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(normalize);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, iteratorHelpers.NormalizeToEnumerator);
        il.Emit(OpCodes.Ret);
    }

    #endregion
}
