using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private readonly record struct GetOwnPropertySymbolsInputs(
        EmittedBooleanRuntime Booleans,
        EmittedErrorRuntime Errors,
        MethodBuilder GetProperty,
        ProxyDescriptorCallInputs ProxyDescriptor,
        ProxyOwnKeysCallInputs ProxyOwnKeys,
        EmittedSymbolRuntime Symbols,
        Type UndefinedType,
        EmittedGuestOwnPropertyRuntime? GuestOwnProperties = null
    );

    private readonly record struct ObjectCreateInputs(
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedSymbolRuntime Symbols,
        FieldInfo UndefinedInstance,
        Type UndefinedType
    );

    private readonly record struct ObjectGetPrototypeOfInputs(
        EmittedClassDefinitionRuntime ClassDefinitions,
        EmittedArrayOperationsRuntime ArrayOperations,
        Type NativeArrayType,
        Type? NativePromiseType,
        EmittedBooleanRuntime Booleans,
        TypeBuilder BoundTSFunctionType,
        TypeBuilder BoundAnyFunctionType,
        EmittedDateRuntime Dates,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        FieldBuilder FunctionPrototypeField,
        MethodBuilder FunctionPrototypePopulateMethod,
        MethodBuilder FunctionGetMethodInfo,
        MethodBuilder GeneratorKind,
        MethodBuilder GeneratorFunctionPrototype,
        EmittedGeneratorPrototypeRuntime GeneratorPrototypes,
        MethodBuilder GetProperty,
        Type IHasFieldsInterface,
        MethodBuilder InvokeMethodUnwrapped,
        IReadOnlyList<Type> NativeObjectTypes,
        IReadOnlyList<Type> NativeFunctionTypes,
        EmittedNumberRuntime Numbers,
        EmittedObjectStateRuntime ObjectState,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedPromiseRuntime? Promise,
        EmittedRecordStorageRuntime Records,
        EmittedRegExpRuntime RegExps,
        EmittedStringRuntime Strings,
        TypeBuilder TSFunctionType,
        Type UndefinedType,
        MethodInfo? NativeProxyRejection,
        EmittedGuestOwnPropertyRuntime? GuestOwnProperties = null,
        EmittedVmRuntime? Vm = null,
        EmittedTypedArrayRuntime? TypedArrays = null,
        EmittedArrayBufferRuntime? ArrayBuffer = null,
        EmittedSharedArrayBufferRuntime? SharedArrayBuffer = null,
        EmittedMapRuntime? Map = null,
        EmittedWeakMapRuntime? WeakMap = null
    );

    private readonly record struct ObjectSetPrototypeOfInputs(
        EmittedArrayStorageRuntime ArrayStorage,
        EmittedClassPrototypeRuntime ClassPrototypes,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        MethodBuilder GetProperty,
        Type IHasFieldsInterface,
        MethodBuilder InvokeMethodUnwrapped,
        EmittedObjectStateRuntime ObjectState,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedRecordStorageRuntime Records,
        EmittedSymbolRuntime Symbols,
        Type UndefinedType,
        MethodInfo? NativeProxyRejection,
        EmittedTypedArrayRuntime? TypedArrays = null
    );

    private readonly record struct ObjectPreventExtensionsInputs(EmittedArrayStorageRuntime ArrayStorage, MethodBuilder CreateException, EmittedDescriptorStorageRuntime DescriptorStorage, MethodBuilder GetProperty, MethodBuilder InvokeMethodUnwrapped, EmittedObjectStorageRuntime ObjectStorage, ConstructorBuilder TSTypeErrorCtor, MethodInfo? NativeProxyRejection, MethodBuilder GetOwnPropertyNames, MethodBuilder MaterializeOwnDescriptor);
    private readonly record struct ObjectIsExtensibleInputs(EmittedDescriptorStorageRuntime DescriptorStorage, MethodBuilder GetProperty, MethodBuilder InvokeMethodUnwrapped, MethodInfo? NativeProxyRejection);

    /// <summary>
    /// Emits Object.create(proto, propertiesObject?) - creates a new object with prototype.
    /// Signature: object ObjectCreate(object proto, object propertiesObject)
    /// Fully standalone - uses emitted $PropertyDescriptorStore for descriptor storage.
    /// </summary>
    private void EmitObjectCreate(
        TypeBuilder typeBuilder,
        EmittedObjectPrototypeRuntime objectPrototypes,
        ObjectCreateInputs inputs
    )
    {
        var method = typeBuilder.DefineMethod(
            "ObjectCreate",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object, _types.Object]
        );
        objectPrototypes.Create = method;

        var il = method.GetILGenerator();

        // ECMA-262 §20.1.2.2 step 1: If Type(O) is neither Object nor Null,
        // throw TypeError. Object.create(undefined/number/string/...) throws.
        // null is explicitly permitted (creates a prototype-less object).
        var protoOkLabel = il.DefineLabel();
        var protoThrowLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, protoOkLabel);  // null permitted
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Int32);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Symbols.Type);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        il.Emit(OpCodes.Br, protoOkLabel);

        il.MarkLabel(protoThrowLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Object prototype may only be an Object or null");

        il.MarkLabel(protoOkLabel);

        var resultLocal = il.DeclareLocal(_types.DictionaryStringObject);
        var noPropsLabel = il.DefineLabel();

        // result = new Dictionary<string, object?>()
        NativePrototypeFieldsLookup.EmitCarrierCreate(_nativePrototypeFields, il, _types.DictionaryStringObjectCtor);
        il.Emit(OpCodes.Stloc, resultLocal);

        // Set prototype: $PropertyDescriptorStore.SetPrototype(result, proto)
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ldarg_0);  // proto
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.SetPrototype);

        // ECMA-262 §20.1.2.2 step 2: Let obj be OrdinaryObjectCreate(O).
        // OrdinaryObjectCreate creates a FRESH object whose [[Prototype]] is O.
        // It does NOT copy O's own properties — inherited properties are
        // reached via the prototype chain at access time (not by copying).
        // Pre-fix copied proto's own keys into result, which broke
        // hasOwnProperty / Object.keys / for-in on the created obj
        // (inherited keys leaked into "own"). PDS-installed prototype link
        // (above) handles inheritance correctly without copying.

        // ECMA-262 §20.1.2.2 step 3: only define properties if Properties is
        // not undefined. Everything else — including an explicit null, which
        // must TypeError out of ToObject (test262 15.2.3.5-4-3) — is handed to
        // ObjectDefineProperties, which IS step 3 (§20.1.2.3.1
        // ObjectDefineProperties). Delegating rather than re-walking the props
        // bag here matters: step 4 is `props.[[OwnPropertyKeys]]()` followed by
        // `Get(props, key)`, so an *accessor* property on the bag must have its
        // getter invoked. The bespoke loop this replaces read the backing
        // dictionary entries directly, so a bag built with
        // `Object.defineProperty(props, k, {get})` silently contributed nothing.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, noPropsLabel);

        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.DefineProperties);
        il.Emit(OpCodes.Pop);

        il.MarkLabel(noPropsLabel);

        // Return result
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);

        EmitObjectCreateValueForm(typeBuilder, objectPrototypes, inputs.UndefinedInstance);
    }

    /// <summary>
    /// Emits the VALUE-FORM dispatch wrapper for Object.create. Reflection
    /// dispatch through $TSFunction pads missing args with CLR null, which
    /// ObjectCreate must treat as explicit JS null (TypeError per ECMA-262
    /// §20.1.2.2 step 3 / test262 15.2.3.5-4-3). This wrapper maps a
    /// null props slot — which through this path means ABSENT — to the
    /// $Undefined singleton before delegating, so `var oc = Object.create;
    /// oc(proto)` works. The syntactic call path emits the sentinel for the
    /// missing arg itself and keeps calling ObjectCreate directly, preserving
    /// the explicit-null throw.
    /// </summary>
    private void EmitObjectCreateValueForm(
        TypeBuilder typeBuilder,
        EmittedObjectPrototypeRuntime objectPrototypes,
        FieldInfo undefinedInstance
    )
    {
        var method = typeBuilder.DefineMethod(
            "ObjectCreateValueForm",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object, _types.Object]
        );
        objectPrototypes.CreateValueForm = method;

        var il = method.GetILGenerator();
        var propsPresentLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brtrue, propsPresentLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, undefinedInstance);
        il.Emit(OpCodes.Call, objectPrototypes.Create);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(propsPresentLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, objectPrototypes.Create);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits Object.preventExtensions(obj) - prevents adding new properties.
    /// Signature: object ObjectPreventExtensions(object obj)
    /// Uses PropertyDescriptorStore for enforcement and local table for standalone checks.
    /// </summary>
    private void EmitObjectPreventExtensions(TypeBuilder typeBuilder, EmittedObjectStateRuntime objectState, ObjectPreventExtensionsInputs inputs)
    {
        var method = typeBuilder.DefineMethod(
            "ObjectPreventExtensions",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object]
        );
        objectState.PreventExtensions = method;

        var il = method.GetILGenerator();
        var returnLabel = il.DefineLabel();

        // If obj is null, just return it
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, returnLabel);

        // Proxy [[PreventExtensions]] dispatch. False becomes the mandated
        // Object.preventExtensions TypeError; trap throws and invariant
        // violations propagate through the common proxy reflection bridge.
        var notProxyForPreventExtensionsLabel = il.DefineLabel();
        var proxyForPreventExtensionsLabel = il.DefineLabel();
        EmitProxyTypeCheck(
            il, () => il.Emit(OpCodes.Ldarg_0),
            proxyForPreventExtensionsLabel, notProxyForPreventExtensionsLabel);
        il.MarkLabel(proxyForPreventExtensionsLabel);
        EmitProxyMethodCallUnwrapped(il, inputs.InvokeMethodUnwrapped, () => il.Emit(OpCodes.Ldarg_0),
            "TrapPreventExtensionsCompiled", () =>
            {
                il.Emit(OpCodes.Ldc_I4_3);
                il.Emit(OpCodes.Newarr, _types.Object);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, objectState.PreventExtensions);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, object?>), _types.Object, _types.IntPtr));
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, objectState.IsExtensible);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, bool>), _types.Object, _types.IntPtr));
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_2);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.GetProperty);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, string, object?>), _types.Object, _types.IntPtr));
                il.Emit(OpCodes.Stelem_Ref);
            }, inputs.NativeProxyRejection);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        var proxyPreventExtensionsSucceededLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, proxyPreventExtensionsSucceededLabel);
        GuestErrorEmitter.ThrowError(il, inputs.CreateException, inputs.TSTypeErrorCtor,
            "Proxy preventExtensions trap returned false");
        il.MarkLabel(proxyPreventExtensionsSucceededLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notProxyForPreventExtensionsLabel);

        var afterNativeObject = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldtoken, _types.Object);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Bne_Un, afterNativeObject);
        EmitNativeObjectOwnDescriptors(il, inputs.GetOwnPropertyNames,
            inputs.MaterializeOwnDescriptor, seal: false, freeze: false);
        il.MarkLabel(afterNativeObject);

        // If obj is a $Object, set its instance _isNonExtensible flag so the
        // instance-method SetProperty path honors non-extensibility for new
        // properties. The PDS/CWT bookkeeping below is the cross-type record.
        var notTSObjectLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSObjectLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Callvirt, inputs.ObjectStorage.PreventExtensions);
        il.MarkLabel(notTSObjectLabel);

        // number[] unboxing: mark a $Array non-extensible so the unboxed PushDouble fast path refuses to
        // append (preventExtensions otherwise only records the array in external collections PushDouble
        // can't reach).
        var notTSArrayPxLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSArrayPxLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Callvirt, inputs.ArrayStorage.MarkNonExtensible);
        il.MarkLabel(notTSArrayPxLabel);

        // Call $PropertyDescriptorStore.PreventExtensions(obj) - fully standalone, no reflection
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.PreventExtensions);

        // Also add to local non-extensible objects table for standalone checks
        il.Emit(OpCodes.Ldsfld, objectState.NonExtensibleObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1); // true
        il.Emit(OpCodes.Box, _types.Boolean);
        var addOrUpdateMethod = typeof(System.Runtime.CompilerServices.ConditionalWeakTable<object, object>)
            .GetMethod("AddOrUpdate");
        if (addOrUpdateMethod != null)
        {
            il.Emit(OpCodes.Callvirt, addOrUpdateMethod);
        }
        else
        {
            var setItem = _types.TryGetMethod(_types.ConditionalWeakTable, "set_Item")
                ?? _types.TryGetProperty(_types.ConditionalWeakTable, "Item")?.GetSetMethod();
            if (setItem != null)
            {
                il.Emit(OpCodes.Callvirt, setItem);
            }
            else
            {
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Pop);
            }
        }

        il.MarkLabel(returnLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits Object.isExtensible(obj) - returns whether object can have new properties.
    /// Signature: bool ObjectIsExtensible(object obj)
    /// Checks both PropertyDescriptorStore and local tables for compatibility.
    /// Returns false for primitives, frozen, sealed, or explicitly non-extensible objects.
    /// </summary>
    private void EmitObjectIsExtensible(EmittedObjectStateRuntime objectState, ObjectIsExtensibleInputs inputs)
    {
        var method = objectState.IsExtensible;

        var il = method.GetILGenerator();
        var returnFalseLabel = il.DefineLabel();
        var checkStringLabel = il.DefineLabel();
        var checkNumberLabel = il.DefineLabel();
        var checkBooleanLabel = il.DefineLabel();
        var checkPropertyStoreLabel = il.DefineLabel();
        var checkLocalTablesLabel = il.DefineLabel();
        var checkFrozenLabel = il.DefineLabel();
        var checkSealedLabel = il.DefineLabel();

        var valueLocal = il.DeclareLocal(_types.Object);

        // If obj is null, return false (primitives are not extensible)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brtrue, checkStringLabel);
        il.Emit(OpCodes.Br, returnFalseLabel);

        // If obj is string, return false (immutable)
        il.MarkLabel(checkStringLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, returnFalseLabel);

        // If obj is double (boxed number), return false (immutable)
        il.MarkLabel(checkNumberLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, returnFalseLabel);

        // If obj is bool (boxed boolean), return false (immutable)
        il.MarkLabel(checkBooleanLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brtrue, returnFalseLabel);

        var proxyLabel = il.DefineLabel();
        var notProxyLabel = il.DefineLabel();
        EmitProxyTypeCheck(
            il, () => il.Emit(OpCodes.Ldarg_0), proxyLabel, notProxyLabel);
        il.MarkLabel(proxyLabel);
        EmitProxyMethodCallUnwrapped(
            il, inputs.InvokeMethodUnwrapped, () => il.Emit(OpCodes.Ldarg_0),
            "TrapIsExtensibleCompiled", () =>
            {
                il.Emit(OpCodes.Ldc_I4_2);
                il.Emit(OpCodes.Newarr, _types.Object);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, objectState.IsExtensible);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, bool>), _types.Object, _types.IntPtr)!);
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.GetProperty);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, string, object?>), _types.Object, _types.IntPtr)!);
                il.Emit(OpCodes.Stelem_Ref);
            }, inputs.NativeProxyRejection);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notProxyLabel);

        // Check $PropertyDescriptorStore.IsExtensible(obj) - fully standalone, no reflection
        il.MarkLabel(checkPropertyStoreLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsExtensible);
        il.Emit(OpCodes.Brfalse, returnFalseLabel); // Not extensible per property store

        // Also check local tables for backward compatibility
        // Check if obj is in the non-extensible objects table
        il.MarkLabel(checkLocalTablesLabel);
        il.Emit(OpCodes.Ldsfld, objectState.NonExtensibleObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, valueLocal);
        var tryGetValue = _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue");
        il.Emit(OpCodes.Callvirt, tryGetValue!);
        il.Emit(OpCodes.Brtrue, returnFalseLabel); // Found = not extensible

        // Check if obj is in the frozen objects table
        il.MarkLabel(checkFrozenLabel);
        il.Emit(OpCodes.Ldsfld, objectState.FrozenObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue!);
        il.Emit(OpCodes.Brtrue, returnFalseLabel); // Frozen = not extensible

        // Check if obj is in the sealed objects table
        il.MarkLabel(checkSealedLabel);
        il.Emit(OpCodes.Ldsfld, objectState.SealedObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue!);
        il.Emit(OpCodes.Brtrue, returnFalseLabel); // Sealed = not extensible

        // Not in any table, object is extensible
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        // Return false
        il.MarkLabel(returnFalseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        objectState.MarkIsExtensibleBodyEmitted();
    }

    /// <summary>
    /// Emits Object.getOwnPropertySymbols(obj) - returns array of symbol-keyed properties.
    /// Signature: object GetOwnPropertySymbols(object obj)
    /// Uses the compiled assembly's GetSymbolDict to retrieve symbol keys.
    /// </summary>
    private void EmitGetOwnPropertySymbols(
        TypeBuilder typeBuilder,
        EmittedObjectKeysRuntime objectKeys,
        GetOwnPropertySymbolsInputs inputs
    )
    {
        var method = typeBuilder.DefineMethod(
            "GetOwnPropertySymbols",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object]
        );
        objectKeys.Symbols = method;

        var il = method.GetILGenerator();
        EmitGuestOwnKeyQuery(il, inputs.GuestOwnProperties, symbolsOnly: true);

        // ECMA-262 §20.1.2.11 step 1: Let obj be ? ToObject(O). ToObject throws
        // TypeError on null/undefined.
        var gOPSTypeOkLabel = il.DefineLabel();
        var gOPSThrowLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, gOPSThrowLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, gOPSThrowLabel);
        il.Emit(OpCodes.Br, gOPSTypeOkLabel);
        il.MarkLabel(gOPSThrowLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Cannot convert undefined or null to object");
        il.MarkLabel(gOPSTypeOkLabel);

        // Proxy [[OwnPropertyKeys]] validates the complete mixed key list
        // before GetOwnPropertyKeys filters it to Symbols.
        var notProxyForSymbolsLabel = il.DefineLabel();
        EmitProxyOwnKeysCheck(
            il,
            new ProxyOwnKeysCheckInputs(
                inputs.Booleans,
                inputs.GetProperty,
                inputs.ProxyDescriptor,
                inputs.ProxyOwnKeys,
                inputs.Symbols,
                inputs.UndefinedType
            ),
            () => il.Emit(OpCodes.Ldarg_0),
            notProxyForSymbolsLabel,
            enumerableOnly: false,
            symbolsOnly: true
        );
        il.MarkLabel(notProxyForSymbolsLabel);

        // Create the result list
        // var result = new List<object?>();
        var resultLocal = il.DeclareLocal(_types.ListOfObjectNullable);
        il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.ListOfObjectNullable));
        il.Emit(OpCodes.Stloc, resultLocal);

        // Return a fresh empty list without creating symbol storage on the source.
        var returnResult = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Symbols.TryGetStorage);
        var symbolDictLocal = il.DeclareLocal(_types.DictionaryObjectObject);
        il.Emit(OpCodes.Stloc, symbolDictLocal);
        il.Emit(OpCodes.Ldloc, symbolDictLocal);
        il.Emit(OpCodes.Brfalse, returnResult);

        // Get keys and iterate: foreach (var key in symbolDict.Keys) result.Add(key);
        // symbolDict.Keys
        il.Emit(OpCodes.Ldloc, symbolDictLocal);
        var keysProperty = _types.GetProperty(_types.DictionaryObjectObject, "Keys")!.GetGetMethod()!;
        il.Emit(OpCodes.Callvirt, keysProperty);

        // Get enumerator
        var keysCollectionType = keysProperty.ReturnType;
        var getEnumeratorMethod = _types.GetMethod(keysCollectionType, "GetEnumerator")!;
        il.Emit(OpCodes.Callvirt, getEnumeratorMethod);
        var enumeratorType = getEnumeratorMethod.ReturnType;
        var enumeratorLocal = il.DeclareLocal(enumeratorType);
        il.Emit(OpCodes.Stloc, enumeratorLocal);

        // Loop: while (enumerator.MoveNext())
        var loopStart = il.DefineLabel();
        var loopEnd = il.DefineLabel();

        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        var moveNextMethod = _types.GetMethod(enumeratorType, "MoveNext")!;
        il.Emit(OpCodes.Call, moveNextMethod);
        il.Emit(OpCodes.Brfalse, loopEnd);

        // result.Add(enumerator.Current);
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        var currentProperty = _types.GetProperty(enumeratorType, "Current")!.GetGetMethod()!;
        il.Emit(OpCodes.Call, currentProperty);
        var addMethod = _types.GetMethod(_types.ListOfObjectNullable, "Add", [_types.Object])!;
        il.Emit(OpCodes.Callvirt, addMethod);

        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(loopEnd);

        // Return result
        il.MarkLabel(returnResult);
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Pre-defines the ObjectGetPrototypeOf MethodBuilder so emitters that fire
    /// earlier (e.g. IsPrototypeOfHelper) can reference it. Body emitted in
    /// EmitObjectGetPrototypeOf.
    /// </summary>
    private void DefineObjectGetPrototypeOfShell(TypeBuilder typeBuilder, EmittedObjectPrototypeRuntime objectPrototypes)
    {
        objectPrototypes.GetPrototypeOf = typeBuilder.DefineMethod(
            "ObjectGetPrototypeOf",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object]
        );
    }

    /// <summary>
    /// Emits Object.getPrototypeOf(obj) - returns the prototype of an object.
    /// Signature: object ObjectGetPrototypeOf(object obj)
    /// Checks PropertyDescriptorStore first, then local table for compatibility.
    /// </summary>
    private void EmitObjectGetPrototypeOf(
        EmittedClassPrototypeRuntime classPrototypes,
        EmittedObjectPrototypeRuntime objectPrototypes,
        ObjectGetPrototypeOfInputs inputs,
        FieldBuilder prototypeStoreField
    )
    {
        var method = objectPrototypes.GetPrototypeOf;
        var il = method.GetILGenerator();
        var checkLocalTableLabel = il.DefineLabel();
        var foundInLocalLabel = il.DefineLabel();

        // ECMA-262 §20.1.2.13 step 1: Let O be ? ToObject(O). ToObject throws
        // TypeError on null/undefined. test262 15.2.3.2-1-{2,3,4} verify each.
        // Previously deferred for fear of cascading regressions on undefined
        // built-in slots — but Number/String prototype paths now return real
        // prototype dicts (not undefined), so this should be safe. Watch the
        // regen diff.
        var notNullForGpoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brtrue, notNullForGpoLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Object.getPrototypeOf called on null or undefined");
        il.MarkLabel(notNullForGpoLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        var notUndefForGpoLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notUndefForGpoLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Object.getPrototypeOf called on null or undefined");
        il.MarkLabel(notUndefForGpoLabel);

        // Proxy [[GetPrototypeOf]] dispatch, including trap abrupt completions
        // and non-extensible-target invariants. The delegates return ordinary
        // operations to this emitted runtime for compiler-owned object shapes.
        var notProxyForGpoLabel = il.DefineLabel();
        var proxyForGpoLabel = il.DefineLabel();
        EmitProxyTypeCheck(
            il, () => il.Emit(OpCodes.Ldarg_0), proxyForGpoLabel, notProxyForGpoLabel);
        il.MarkLabel(proxyForGpoLabel);
        EmitProxyMethodCallUnwrapped(il, inputs.InvokeMethodUnwrapped, () => il.Emit(OpCodes.Ldarg_0),
            "TrapGetPrototypeOfCompiled", () =>
            {
                il.Emit(OpCodes.Ldc_I4_3);
                il.Emit(OpCodes.Newarr, _types.Object);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, objectPrototypes.GetPrototypeOf);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, object?>), _types.Object, _types.IntPtr));
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.ObjectState.IsExtensible);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, bool>), _types.Object, _types.IntPtr));
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_2);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.GetProperty);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, string, object?>), _types.Object, _types.IntPtr));
                il.Emit(OpCodes.Stelem_Ref);
            }, inputs.NativeProxyRejection);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notProxyForGpoLabel);

        var tempLocal = il.DeclareLocal(_types.Object);

        // Distinguish "no PDS entry" from "entry with null value" so explicit
        // Object.create(null) / Object.setPrototypeOf(o, null) survive the
        // default-fallback below. HasPrototypeEntry returns the success bit
        // separately; GetPrototype returns the value.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
        il.Emit(OpCodes.Brfalse, checkLocalTableLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPrototype);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(checkLocalTableLabel);
        if (inputs.Vm is not null)
        {
            var ordinaryVmPrototype = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.Vm.IsMappedValue);
            var recordedVmPrototype = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, recordedVmPrototype);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.Vm.IsRelatedValue);
            il.Emit(OpCodes.Brfalse, ordinaryVmPrototype);
            il.MarkLabel(recordedVmPrototype);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.Vm.MappedPrototype);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(ordinaryVmPrototype);
        }
        // Also check local _prototypeStore table for backward compatibility
        var notAssociatedInstance = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ClassDefinitions.InstanceInterface);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, notAssociatedInstance);
        il.Emit(OpCodes.Callvirt, inputs.ClassDefinitions.GetDefinition);
        il.Emit(OpCodes.Isinst, inputs.ClassDefinitions.Type);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, notAssociatedInstance);
        il.Emit(OpCodes.Ldfld, inputs.ClassDefinitions.Prototype);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notAssociatedInstance);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldsfld, prototypeStoreField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, tempLocal);
        var tryGetValue = _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue");
        il.Emit(OpCodes.Callvirt, tryGetValue!);
        il.Emit(OpCodes.Brtrue, foundInLocalLabel);
        if (_features.UsesIteratorHelpers)
        {
            // Lazy iterator helpers use this prototype's @@iterator identity
            // function. A stored guest prototype always takes priority.
            var notIterator = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.IEnumeratorOfObject);
            il.Emit(OpCodes.Brfalse, notIterator);
            il.Emit(OpCodes.Call, inputs.GeneratorPrototypes.Populate);
            il.Emit(OpCodes.Ldsfld, inputs.GeneratorPrototypes.Sync.IteratorPrototype);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notIterator);
        }
        if (inputs.GuestOwnProperties is { } own)
        {
            var legacy = EmitGuestOwnReceiverGuard(il, own, () => il.Emit(OpCodes.Ldarg_0));
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, own.Contract);
            il.Emit(OpCodes.Callvirt, own.InitialPrototype); il.Emit(OpCodes.Ret);
            il.MarkLabel(legacy);
        }

        // The compact JSON scalar carrier implements IHasFields for ordinary
        // object operations, but it is not a user class instance. Its default
        // [[Prototype]] is %Object.prototype% just like a dictionary literal.
        if (inputs.Records.Scalars is not null)
        {
            var notScalarRecord = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Records.MarkerInterface);
            il.Emit(OpCodes.Brfalse, notScalarRecord);
            il.Emit(OpCodes.Ldsfld, objectPrototypes.Prototype);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notScalarRecord);
        }

        // An emitted class instance inherits from the stable object surfaced
        // as Constructor.prototype. Prototype objects themselves have an
        // explicit PDS entry installed by GetClassPrototype, so they return
        // their base class's prototype through the earlier branch instead of
        // cycling back to themselves here.
        var notUserClassInstanceLabel = il.DefineLabel();
        var userClassTypeLocal = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Stloc, userClassTypeLocal);
        il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, userClassTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.Type, "IsAssignableFrom", [_types.Type])!);
        il.Emit(OpCodes.Brfalse, notUserClassInstanceLabel);
        il.Emit(OpCodes.Ldloc, userClassTypeLocal);
        il.Emit(OpCodes.Call, classPrototypes.Get);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notUserClassInstanceLabel);

        // Default-prototype fallback per ECMA-262: plain objects/arrays/dicts
        // have %Object.prototype% as their [[Prototype]] unless overridden.
        // Without this, Object.getPrototypeOf({}) returns null instead of
        // Object.prototype, breaking JSON.parse + literal-object tests.
        // $TSObject is the wrapped form (from `new Object()` and object
        // literals with accessors). It must also default to Object.prototype.
        var notDictForProtoLabel = il.DefineLabel();
        var notTSObjForProtoLabel = il.DefineLabel();
        var notListForProtoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brfalse, notDictForProtoLabel);
        // Object.prototype itself has [[Prototype]] = null per ECMA-262 §20.1.3.
        // Without this, getPrototypeOf(Object.prototype) circularly returns
        // Object.prototype instead of null, breaking isPrototypeOf chain walks
        // that terminate at Op (each step looks up via getPrototypeOf, which
        // infinite-loops without this base case).
        var dictIsNotOpLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, objectPrototypes.Prototype);
        il.Emit(OpCodes.Bne_Un, dictIsNotOpLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(dictIsNotOpLabel);
        il.Emit(OpCodes.Ldsfld, objectPrototypes.Prototype);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDictForProtoLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSObjForProtoLabel);
        il.Emit(OpCodes.Ldsfld, objectPrototypes.Prototype);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notTSObjForProtoLabel);

        // Native-error subclass instances → their distinct subclass prototype
        // (ECMA-262 §20.5.6.4: `Object.getPrototypeOf(new TypeError())` ===
        // %TypeError.prototype%, which is itself %Error.prototype%'s child).
        // MUST check subclasses BEFORE the base $Error check, since
        // `Isinst $Error` succeeds for any subclass.
        void EmitErrorInstanceBranch(Type subclassType, MethodBuilder populate, FieldBuilder protoField)
        {
            var notMatch = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, subclassType);
            il.Emit(OpCodes.Brfalse, notMatch);
            il.Emit(OpCodes.Call, populate);
            il.Emit(OpCodes.Ldsfld, protoField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notMatch);
        }
        EmitErrorInstanceBranch(inputs.Errors.TypeErrorType,      inputs.Errors.TypeErrorPrototypePopulate,      inputs.Errors.TypeErrorPrototype);
        EmitErrorInstanceBranch(inputs.Errors.RangeErrorType,     inputs.Errors.RangeErrorPrototypePopulate,     inputs.Errors.RangeErrorPrototype);
        EmitErrorInstanceBranch(inputs.Errors.ReferenceErrorType, inputs.Errors.ReferenceErrorPrototypePopulate, inputs.Errors.ReferenceErrorPrototype);
        EmitErrorInstanceBranch(inputs.Errors.SyntaxErrorType,    inputs.Errors.SyntaxErrorPrototypePopulate,    inputs.Errors.SyntaxErrorPrototype);
        EmitErrorInstanceBranch(inputs.Errors.URIErrorType,       inputs.Errors.URIErrorPrototypePopulate,       inputs.Errors.URIErrorPrototype);
        EmitErrorInstanceBranch(inputs.Errors.EvalErrorType,      inputs.Errors.EvalErrorPrototypePopulate,      inputs.Errors.EvalErrorPrototype);
        EmitErrorInstanceBranch(inputs.Errors.AggregateErrorType, inputs.Errors.AggregateErrorPrototypePopulate, inputs.Errors.AggregateErrorPrototype);
        if (inputs.Errors.HasDomException)
            EmitErrorInstanceBranch(inputs.Errors.DomExceptionType, inputs.Errors.DomExceptionPrototypePopulate, inputs.Errors.DomExceptionPrototype);

        // Base $Error instances (plain `new Error(...)`) → Error.prototype.
        var notTSErrForProtoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Errors.Type);
        il.Emit(OpCodes.Brfalse, notTSErrForProtoLabel);
        il.Emit(OpCodes.Call, inputs.Errors.PrototypePopulate);
        il.Emit(OpCodes.Ldsfld, inputs.Errors.Prototype);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notTSErrForProtoLabel);

        // Date instances inherit from Date.prototype. They are emitted CLR
        // objects rather than dictionary wrappers, so they need an explicit
        // intrinsic-prototype branch.
        if (inputs.Dates.Implementation is not null)
        {
            var notTSDateForProtoLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Dates.RequireImplementation().Type);
            il.Emit(OpCodes.Brfalse, notTSDateForProtoLabel);
            il.Emit(OpCodes.Call, inputs.Dates.PopulatePrototype);
            il.Emit(OpCodes.Ldsfld, inputs.Dates.Prototype);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notTSDateForProtoLabel);
        }

        // $RegExp instances → RegExp.prototype per ECMA-262 §22.2.3.
        if (inputs.RegExps.Implementation is not null)
        {
            var notTSRegExpForProtoLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.RegExps.RequireImplementation().Type);
            il.Emit(OpCodes.Brfalse, notTSRegExpForProtoLabel);
            il.Emit(OpCodes.Ldsfld, inputs.RegExps.Prototype);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notTSRegExpForProtoLabel);
        }

        // Promise instances ($TSPromise + raw Task<object>) → Promise.prototype
        // per ECMA-262 §27.2.5. Without this, Object.getPrototypeOf(promise)
        // returns null and `Promise.prototype.isPrototypeOf(p)` fails.
        if (inputs.Promise is not null)
        {
            var notTSPromiseForProtoLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.Type);
            il.Emit(OpCodes.Brfalse, notTSPromiseForProtoLabel);
            il.Emit(OpCodes.Call, inputs.Promise!.PrototypePopulateMethod);
            il.Emit(OpCodes.Ldsfld, inputs.Promise!.PrototypeField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notTSPromiseForProtoLabel);
        }
        if (inputs.Promise is not null)
        {
            var notTaskForProtoLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.TaskOfObject);
            il.Emit(OpCodes.Brfalse, notTaskForProtoLabel);
            il.Emit(OpCodes.Call, inputs.Promise!.PrototypePopulateMethod);
            il.Emit(OpCodes.Ldsfld, inputs.Promise!.PrototypeField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notTaskForProtoLabel);
        }

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brfalse, notListForProtoLabel);
        il.Emit(OpCodes.Ldsfld, inputs.ArrayOperations.PrototypeField);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notListForProtoLabel);

        // Constructor functions ($TSFunction wrappers and System.Type
        // instances representing built-in classes like Object/Array/Number/
        // String/RegExp/etc.) inherit from %Function.prototype% unless
        // explicitly remapped by PDS/_prototypeStore. User-defined classes
        // (`class B extends A {}`) currently have no PDS entry either, so
        // their fallback also resolves to Function.prototype — that's still
        // wrong (should be A) but no worse than the previous null.
        var notTSFnForProtoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.TSFunctionType);
        il.Emit(OpCodes.Brfalse, notTSFnForProtoLabel);
        var ordinaryFunctionPrototype = il.DefineLabel();
        var generatorKind = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.TSFunctionType);
        il.Emit(OpCodes.Callvirt, inputs.FunctionGetMethodInfo);
        il.Emit(OpCodes.Call, inputs.GeneratorKind);
        il.Emit(OpCodes.Stloc, generatorKind);
        il.Emit(OpCodes.Ldloc, generatorKind);
        il.Emit(OpCodes.Brfalse, ordinaryFunctionPrototype);
        il.Emit(OpCodes.Ldloc, generatorKind);
        il.Emit(OpCodes.Call, inputs.GeneratorFunctionPrototype);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(ordinaryFunctionPrototype);
        il.Emit(OpCodes.Call, inputs.FunctionPrototypePopulateMethod);
        il.Emit(OpCodes.Ldsfld, inputs.FunctionPrototypeField);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notTSFnForProtoLabel);
        var notBoundTSFnForProtoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.BoundTSFunctionType);
        il.Emit(OpCodes.Brfalse, notBoundTSFnForProtoLabel);
        il.Emit(OpCodes.Call, inputs.FunctionPrototypePopulateMethod);
        il.Emit(OpCodes.Ldsfld, inputs.FunctionPrototypeField);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notBoundTSFnForProtoLabel);
        var notBoundAnyForProtoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.BoundAnyFunctionType);
        il.Emit(OpCodes.Brfalse, notBoundAnyForProtoLabel);
        il.Emit(OpCodes.Call, inputs.FunctionPrototypePopulateMethod);
        il.Emit(OpCodes.Ldsfld, inputs.FunctionPrototypeField);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notBoundAnyForProtoLabel);
        if (inputs.Promise is not null)
        {
            var notResolveCallbackForProtoLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.ResolveCallbackType);
            il.Emit(OpCodes.Brfalse, notResolveCallbackForProtoLabel);
            il.Emit(OpCodes.Call, inputs.FunctionPrototypePopulateMethod);
            il.Emit(OpCodes.Ldsfld, inputs.FunctionPrototypeField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notResolveCallbackForProtoLabel);
            var notRejectCallbackForProtoLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.RejectCallbackType);
            il.Emit(OpCodes.Brfalse, notRejectCallbackForProtoLabel);
            il.Emit(OpCodes.Call, inputs.FunctionPrototypePopulateMethod);
            il.Emit(OpCodes.Ldsfld, inputs.FunctionPrototypeField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notRejectCallbackForProtoLabel);
        }
        var notDelegateForProtoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Delegate);
        il.Emit(OpCodes.Brfalse, notDelegateForProtoLabel);
        il.Emit(OpCodes.Call, inputs.FunctionPrototypePopulateMethod);
        il.Emit(OpCodes.Ldsfld, inputs.FunctionPrototypeField);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDelegateForProtoLabel);

        // Emitted user classes are represented by CLR Type objects. Their CLR
        // BaseType mirrors the JavaScript constructor [[Prototype]] chain, so a
        // derived constructor must expose its emitted base constructor rather
        // than falling straight through to Function.prototype.
        var notUserClassCtorForProtoLabel = il.DefineLabel();
        var userClassCtorTypeLocal = il.DeclareLocal(_types.Type);
        var userClassBaseTypeLocal = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Stloc, userClassCtorTypeLocal);
        il.Emit(OpCodes.Ldloc, userClassCtorTypeLocal);
        il.Emit(OpCodes.Brfalse, notUserClassCtorForProtoLabel);
        il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, userClassCtorTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.Type, "IsAssignableFrom", [_types.Type])!);
        il.Emit(OpCodes.Brfalse, notUserClassCtorForProtoLabel);
        il.Emit(OpCodes.Ldloc, userClassCtorTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "BaseType").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, userClassBaseTypeLocal);
        il.Emit(OpCodes.Ldloc, userClassBaseTypeLocal);
        il.Emit(OpCodes.Ldtoken, _types.Object);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Beq, notUserClassCtorForProtoLabel);
        var ordinaryUserParent = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, userClassBaseTypeLocal);
        il.Emit(OpCodes.Ldtoken, inputs.NativeArrayType);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Bne_Un, ordinaryUserParent);
        EmitRuntimeConstructorValue(il, _types.IListOfObject);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(ordinaryUserParent);
        if (inputs.NativePromiseType != null)
        {
            var ordinaryPromiseParent = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, userClassBaseTypeLocal);
            il.Emit(OpCodes.Ldtoken, inputs.NativePromiseType);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Bne_Un, ordinaryPromiseParent);
            EmitRuntimeConstructorValue(il, _types.TaskOfObject);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(ordinaryPromiseParent);
        }
        var canonicalUserParent = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, userClassBaseTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "IsConstructedGenericType").GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, canonicalUserParent);
        il.Emit(OpCodes.Ldloc, userClassBaseTypeLocal);
        NativeOwnerClosure.EmitNormalization(_nativeOwnerClosure, _types, il, method, NativeOwnerNormalization.ConstructorBase);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(canonicalUserParent);
        il.Emit(OpCodes.Ldloc, userClassBaseTypeLocal);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notUserClassCtorForProtoLabel);

        // Native error constructors form an actual constructor inheritance
        // chain: TypeError/RangeError/etc. have Error as [[Prototype]]. Their
        // compiled identities are CLR Type objects whose BaseType mirrors that
        // hierarchy, so preserve it before the generic Type →
        // Function.prototype fallback below.
        var notDerivedErrorCtorForProtoLabel = il.DefineLabel();
        var errorCtorTypeLocal = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Stloc, errorCtorTypeLocal);
        il.Emit(OpCodes.Ldloc, errorCtorTypeLocal);
        il.Emit(OpCodes.Brfalse, notDerivedErrorCtorForProtoLabel);
        il.Emit(OpCodes.Ldtoken, inputs.Errors.Type);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
        il.Emit(OpCodes.Ldloc, errorCtorTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Brfalse, notDerivedErrorCtorForProtoLabel);
        il.Emit(OpCodes.Ldloc, errorCtorTypeLocal);
        il.Emit(OpCodes.Ldtoken, inputs.Errors.Type);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
        il.Emit(OpCodes.Beq, notDerivedErrorCtorForProtoLabel);
        il.Emit(OpCodes.Ldloc, errorCtorTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "BaseType").GetGetMethod()!);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDerivedErrorCtorForProtoLabel);

        var notTypeForProtoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Brfalse, notTypeForProtoLabel);
        il.Emit(OpCodes.Call, inputs.FunctionPrototypePopulateMethod);
        il.Emit(OpCodes.Ldsfld, inputs.FunctionPrototypeField);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notTypeForProtoLabel);

        // Primitive coercions per ECMA-262 §20.1.2.13 step 1 (ToObject):
        // Object.getPrototypeOf(0) → Number.prototype,
        // Object.getPrototypeOf(true) → Boolean.prototype,
        // Object.getPrototypeOf("") → String.prototype.
        var notDoubleForProtoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, notDoubleForProtoLabel);
        il.Emit(OpCodes.Ldsfld, inputs.Numbers.PrototypeField);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDoubleForProtoLabel);
        var notInt32ForProtoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Int32);
        il.Emit(OpCodes.Brfalse, notInt32ForProtoLabel);
        il.Emit(OpCodes.Ldsfld, inputs.Numbers.PrototypeField);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notInt32ForProtoLabel);
        var notBoolForProtoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brfalse, notBoolForProtoLabel);
        il.Emit(OpCodes.Ldsfld, inputs.Booleans.PrototypeField);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notBoolForProtoLabel);
        var notStrForProtoLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, notStrForProtoLabel);
        il.Emit(OpCodes.Ldsfld, inputs.Strings.PrototypeField);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notStrForProtoLabel);

        // These native carriers have not materialized their intermediate
        // intrinsic prototype objects yet. Preserve their known Object or
        // Function ancestry without treating every missing prototype as an
        // Object link. Explicit entries and Proxy trap results returned above.
        void EmitNativePrototypeFallback(IReadOnlyList<Type> carriers,
            MethodBuilder? populate, FieldBuilder prototype)
        {
            foreach (var carrier in carriers)
            {
                var next = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, carrier);
                il.Emit(OpCodes.Brfalse, next);
                if (populate is not null)
                    il.Emit(OpCodes.Call, populate);
                il.Emit(OpCodes.Ldsfld, prototype);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(next);
            }
        }
        EmitNativePrototypeFallback(inputs.NativeFunctionTypes,
            inputs.FunctionPrototypePopulateMethod, inputs.FunctionPrototypeField);
        if (inputs.Map is { } map)
            EmitNativePrototypeFallback([_types.DictionaryObjectObject], null, map.Prototype);
        if (inputs.WeakMap is { } weakMap)
            EmitNativePrototypeFallback([_types.ConditionalWeakTableObjectObject], null, weakMap.Prototype);
        if (inputs.ArrayBuffer is { } arrayBuffer)
            EmitNativePrototypeFallback([arrayBuffer.Type], null, arrayBuffer.PrototypeField);
        if (inputs.SharedArrayBuffer is { } sharedArrayBuffer)
            EmitNativePrototypeFallback([sharedArrayBuffer.Type], null, sharedArrayBuffer.PrototypeField);
        if (inputs.TypedArrays?.Implementation is { } arrays)
        {
            var notTypedArray = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, arrays.BaseType);
            il.Emit(OpCodes.Brfalse, notTypedArray);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, arrays.IntrinsicPrototype);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notTypedArray);
        }
        EmitNativePrototypeFallback(inputs.NativeObjectTypes,
            null, objectPrototypes.Prototype);

        // Some optional carriers are defined after this body, or are supplied
        // through the soft SharpTS runtime boundary (Intl). Match only those
        // known native classes, including their subclasses, without embedding
        // a SharpTS.dll type reference in an otherwise standalone assembly.
        var nativeType = il.DeclareLocal(_types.Type);
        var nativeName = il.DeclareLocal(_types.String);
        var nativeTypeLoop = il.DefineLabel();
        var nativeObjectFound = il.DefineLabel();
        var noNativeObject = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "GetType"));
        il.Emit(OpCodes.Stloc, nativeType);
        il.MarkLabel(nativeTypeLoop);
        il.Emit(OpCodes.Ldloc, nativeType);
        il.Emit(OpCodes.Brfalse, noNativeObject);
        il.Emit(OpCodes.Ldloc, nativeType);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "FullName").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, nativeName);
        // Mirror the families that emit these carriers. Hosted programs can
        // also receive native values from their host, so retain every family.
        List<string> nativeTypeNames =
        [
            "$MessageChannel", "SharpTS.Runtime.Types.SharpTSMessageChannel",
            "SharpTS.Runtime.Types.SharpTSBlob",
            "SharpTS.Runtime.Types.SharpTSEnum", "SharpTS.Runtime.Types.SharpTSConstEnumValues"
        ];
        if (_emitHosted || _features.UsesIntl)
            nativeTypeNames.AddRange([
                "SharpTS.Runtime.Types.SharpTSIntlFormatterBase", "SharpTS.Runtime.Types.SharpTSIntlSegments"
            ]);
        if (_emitHosted || _features.UsesWebStreams)
            nativeTypeNames.AddRange([
                "$ReadableStream", "$ReadableStreamDefaultController", "$ReadableStreamDefaultReader",
                "$WritableStream", "$WritableStreamDefaultController", "$WritableStreamDefaultWriter",
                "$TransformStream", "$TransformSinkHolder", "$CountQueuingStrategy", "$ByteLengthQueuingStrategy",
                "SharpTS.Runtime.Types.SharpTSReadableStream", "SharpTS.Runtime.Types.SharpTSReadableStreamDefaultController",
                "SharpTS.Runtime.Types.SharpTSReadableStreamDefaultReader", "SharpTS.Runtime.Types.SharpTSWritableStream",
                "SharpTS.Runtime.Types.SharpTSWritableStreamDefaultController", "SharpTS.Runtime.Types.SharpTSWritableStreamDefaultWriter",
                "SharpTS.Runtime.Types.SharpTSTransformStream", "SharpTS.Runtime.Types.SharpTSTransformStreamDefaultController",
                "SharpTS.Runtime.Types.SharpTSQueuingStrategy"
            ]);
        if (_emitHosted || _features.UsesHttp)
            nativeTypeNames.AddRange([
                "$Headers", "$Request", "$Response", "$FetchResponse",
                "SharpTS.Runtime.Types.SharpTSHeaders", "SharpTS.Runtime.Types.SharpTSRequest",
                "SharpTS.Runtime.Types.SharpTSResponse", "SharpTS.Runtime.Types.SharpTSFetchResponse",
                "SharpTS.Runtime.Types.SharpTSCookieJar"
            ]);
        if (_emitHosted || _features.UsesAsyncLocalStorage)
            nativeTypeNames.AddRange([
                "$AsyncLocalStorage", "SharpTS.Runtime.Types.SharpTSAsyncLocalStorage"
            ]);
        if (_emitHosted || _features.UsesNet)
            nativeTypeNames.AddRange(["$BlockList", "SharpTS.Runtime.Types.SharpTSBlockList"]);
        if (_emitHosted || _features.UsesCrypto)
            nativeTypeNames.AddRange([
                "$Hash", "$Hmac", "$Cipher", "$Decipher", "$DiffieHellman", "$ECDH",
                "$Sign", "$Verify", "$KeyObject", "$CryptoKey", "$X509Certificate", "$WebCrypto", "$SubtleCrypto",
                "SharpTS.Runtime.Types.SharpTSHash", "SharpTS.Runtime.Types.SharpTSHmac", "SharpTS.Runtime.Types.SharpTSAesBase",
                "SharpTS.Runtime.Types.SharpTSDiffieHellman", "SharpTS.Runtime.Types.SharpTSECDH", "SharpTS.Runtime.Types.SharpTSSign",
                "SharpTS.Runtime.Types.SharpTSVerify", "SharpTS.Runtime.Types.SharpTSKeyObject", "SharpTS.Runtime.Types.SharpTSCryptoKey",
                "SharpTS.Runtime.Types.SharpTSX509Certificate", "SharpTS.Runtime.Types.SharpTSWebCrypto", "SharpTS.Runtime.Types.SharpTSSubtleCrypto"
            ]);
        if (_emitHosted || _features.UsesFs)
            nativeTypeNames.AddRange(["$Dir", "$Dirent", "SharpTS.Runtime.Types.SharpTSDir"]);
        foreach (var nativeTypeName in nativeTypeNames)
        {
            il.Emit(OpCodes.Ldloc, nativeName);
            il.Emit(OpCodes.Ldstr, nativeTypeName);
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brtrue, nativeObjectFound);
        }
        il.Emit(OpCodes.Ldloc, nativeType);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "BaseType").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, nativeType);
        il.Emit(OpCodes.Br, nativeTypeLoop);
        il.MarkLabel(nativeObjectFound);
        il.Emit(OpCodes.Ldsfld, objectPrototypes.Prototype);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noNativeObject);

        // No known default: return null.
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        // Found in local table: return it
        il.MarkLabel(foundInLocalLabel);
        il.Emit(OpCodes.Ldloc, tempLocal);
        il.Emit(OpCodes.Ret);
        objectPrototypes.MarkGetPrototypeOfBodyEmitted();
    }

    /// <summary>
    /// Emits Object.setPrototypeOf(obj, proto) - sets the prototype of an object.
    /// Signature: object ObjectSetPrototypeOf(object obj, object proto)
    /// Stores in the local prototype table for standalone checks.
    /// </summary>
    private void EmitObjectSetPrototypeOf(
        TypeBuilder typeBuilder,
        EmittedObjectPrototypeRuntime objectPrototypes,
        ObjectSetPrototypeOfInputs inputs,
        FieldBuilder prototypeStoreField
    )
    {
        var method = typeBuilder.DefineMethod(
            "ObjectSetPrototypeOf",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object, _types.Object]
        );
        objectPrototypes.SetPrototypeOf = method;

        var il = method.GetILGenerator();

        // ECMA-262 §20.1.2.21 step 1: RequireObjectCoercible(O) — throw
        // TypeError on null/undefined. Pre-fix the null fall-through skipped
        // the integrity checks but also skipped the spec-mandated throw,
        // returning the input untouched.
        var rocThrowLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, rocThrowLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, rocThrowLabel);
        var afterRocLabel = il.DefineLabel();
        il.Emit(OpCodes.Br, afterRocLabel);
        il.MarkLabel(rocThrowLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Object.setPrototypeOf called on null or undefined");
        il.MarkLabel(afterRocLabel);

        // ECMA-262 §20.1.2.21 step 3: throw TypeError if Type(proto) is
        // neither Object nor Null. CLR null is fine; otherwise reject any
        // primitive (undefined / bool / double / int / string / Symbol /
        // BigInt). Object-like values (Dict, $Object, $IHasFields, $TSFunction,
        // List, etc.) are not caught by any of these Isinst checks.
        var protoOkLabel = il.DefineLabel();
        var protoThrowLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, protoOkLabel);  // null → OK
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Int32);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        if (inputs.Symbols.Type != null)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Isinst, inputs.Symbols.Type);
            il.Emit(OpCodes.Brtrue, protoThrowLabel);
        }
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brtrue, protoThrowLabel);
        il.Emit(OpCodes.Br, protoOkLabel);
        il.MarkLabel(protoThrowLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Object prototype may only be an Object or null");
        il.MarkLabel(protoOkLabel);

        // Primitive targets are returned unchanged after prototype validation.
        // Object.setPrototypeOf differs from Object.getPrototypeOf here: it does
        // not box the target before returning it.
        var objectTargetLabel = il.DefineLabel();
        void ReturnPrimitiveTarget(Type primitiveType)
        {
            var next = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, primitiveType);
            il.Emit(OpCodes.Brfalse, next);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(next);
        }
        ReturnPrimitiveTarget(_types.Boolean);
        ReturnPrimitiveTarget(_types.Double);
        ReturnPrimitiveTarget(_types.Int32);
        ReturnPrimitiveTarget(_types.String);
        ReturnPrimitiveTarget(inputs.Symbols.Type!);
        ReturnPrimitiveTarget(_types.BigInteger);
        il.Emit(OpCodes.Br, objectTargetLabel);
        il.MarkLabel(objectTargetLabel);

        // Proxy [[SetPrototypeOf]] trap. A false status becomes Object.setPrototypeOf's
        // TypeError; abrupt completions and invariant violations propagate.
        var notProxyForSpoLabel = il.DefineLabel();
        var proxyForSpoLabel = il.DefineLabel();
        EmitProxyTypeCheck(
            il, () => il.Emit(OpCodes.Ldarg_0), proxyForSpoLabel, notProxyForSpoLabel);
        il.MarkLabel(proxyForSpoLabel);
        EmitProxyMethodCallUnwrapped(il, inputs.InvokeMethodUnwrapped, () => il.Emit(OpCodes.Ldarg_0),
            "TrapSetPrototypeOfCompiled", () =>
            {
                il.Emit(OpCodes.Ldc_I4_5);
                il.Emit(OpCodes.Newarr, _types.Object);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, objectPrototypes.SetPrototypeOf);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, object?, object?>), _types.Object, _types.IntPtr));
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_2);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.ObjectState.IsExtensible);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, bool>), _types.Object, _types.IntPtr));
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_3);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, objectPrototypes.GetPrototypeOf);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, object?>), _types.Object, _types.IntPtr));
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_4);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.GetProperty);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, string, object?>), _types.Object, _types.IntPtr));
                il.Emit(OpCodes.Stelem_Ref);
            }, inputs.NativeProxyRejection);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        var proxySetSucceeded = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, proxySetSucceeded);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor,
            "Proxy setPrototypeOf trap returned false");
        il.MarkLabel(proxySetSucceeded);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notProxyForSpoLabel);

        // SameValue(proto, current) succeeds even for non-extensible targets.
        var currentPrototypeLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, objectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, currentPrototypeLocal);
        var prototypeDiffers = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, currentPrototypeLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Bne_Un, prototypeDiffers);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(prototypeDiffers);

        // %Object.prototype% is an immutable-prototype exotic object.
        var mutablePrototypeTarget = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, objectPrototypes.Prototype);
        il.Emit(OpCodes.Bne_Un, mutablePrototypeTarget);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor,
            "Immutable prototype object cannot change its prototype");
        il.MarkLabel(mutablePrototypeTarget);

        // Check if object is null - if so, skip checks (dead code now that
        // null throws above, kept for layout symmetry).
        var nullCheckDoneLabel = il.DefineLabel();
        var notExtensibleLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, nullCheckDoneLabel);

        // Check if object is extensible - if not, throw TypeError
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.ObjectState.IsExtensible);
        il.Emit(OpCodes.Brtrue, nullCheckDoneLabel);  // Object is extensible, proceed

        // Object is not extensible - throw TypeError
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Cannot set prototype of non-extensible object");

        il.MarkLabel(nullCheckDoneLabel);

        // OrdinarySetPrototypeOf rejects cycles. Walk the proposed prototype's
        // observable [[GetPrototypeOf]] chain so Proxy traps and abrupt
        // completions participate in the check.
        var cycleCursor = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stloc, cycleCursor);
        var cycleLoop = il.DefineLabel();
        var cycleDone = il.DefineLabel();
        il.MarkLabel(cycleLoop);
        il.Emit(OpCodes.Ldloc, cycleCursor);
        il.Emit(OpCodes.Brfalse, cycleDone);
        il.Emit(OpCodes.Ldloc, cycleCursor);
        il.Emit(OpCodes.Call, inputs.ClassPrototypes.NormalizePrototype);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.ClassPrototypes.NormalizePrototype);
        var noCycleAtCursor = il.DefineLabel();
        il.Emit(OpCodes.Bne_Un, noCycleAtCursor);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor,
            "Cyclic prototype value");
        il.MarkLabel(noCycleAtCursor);
        // OrdinarySetPrototypeOf's cycle walk stops when the next object does
        // not use the ordinary [[GetPrototypeOf]] internal method. A Proxy is
        // such an exotic object, so probing through it would incorrectly fire
        // an observable getPrototypeOf trap during Object.setPrototypeOf.
        var cycleCursorProxy = il.DefineLabel();
        var cycleCursorNotProxy = il.DefineLabel();
        EmitProxyTypeCheck(
            il,
            () => il.Emit(OpCodes.Ldloc, cycleCursor),
            cycleCursorProxy,
            cycleCursorNotProxy);
        il.MarkLabel(cycleCursorProxy);
        il.Emit(OpCodes.Br, cycleDone);
        il.MarkLabel(cycleCursorNotProxy);
        il.Emit(OpCodes.Ldloc, cycleCursor);
        il.Emit(OpCodes.Call, objectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, cycleCursor);
        il.Emit(OpCodes.Br, cycleLoop);
        il.MarkLabel(cycleDone);

        // Store in $PropertyDescriptorStore for standalone operation.
        var skipLocalStoreLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, skipLocalStoreLabel); // Skip if null

        // Call $PropertyDescriptorStore.SetPrototype(obj, proto)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.SetPrototype);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ClassPrototypes.UpdateParent);

        // Also store in local prototype table for backward compatibility
        il.Emit(OpCodes.Ldsfld, prototypeStoreField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        var addOrUpdateMethod = typeof(System.Runtime.CompilerServices.ConditionalWeakTable<object, object>)
            .GetMethod("AddOrUpdate");
        if (addOrUpdateMethod != null)
        {
            il.Emit(OpCodes.Callvirt, addOrUpdateMethod);
        }
        else
        {
            // Fallback: Remove then Add
            var removeMethod = _types.GetMethod(_types.ConditionalWeakTable, "Remove", [_types.Object]);
            il.Emit(OpCodes.Pop); // Pop proto
            il.Emit(OpCodes.Pop); // Pop target
            il.Emit(OpCodes.Pop); // Pop table
            il.Emit(OpCodes.Ldsfld, prototypeStoreField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, removeMethod!);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldsfld, prototypeStoreField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            var addMethod = _types.GetMethod(_types.ConditionalWeakTable, "Add");
            il.Emit(OpCodes.Callvirt, addMethod!);
        }

        il.MarkLabel(skipLocalStoreLabel);
        // Return obj (arg_0)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
    }
}
