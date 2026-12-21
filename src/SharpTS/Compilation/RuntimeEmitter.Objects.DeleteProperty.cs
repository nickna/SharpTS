using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;

namespace SharpTS.Compilation;

// Split out of RuntimeEmitter.Objects.Properties.cs (#1141): the delete-property emitters (sloppy + strict).
public partial class RuntimeEmitter
{
    private readonly record struct DeletePropertyInputs(
        EmittedArrayStorageRuntime ArrayStorage,
        EmittedBooleanRuntime Booleans,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        EmittedFunctionBindingRuntime FunctionBindings,
        MethodBuilder GetProperty,
        FieldBuilder GlobalThisProperties,
        FieldBuilder GlobalThisSingletonField,
        MethodInfo IHasFieldsFieldsGetter,
        Type IHasFieldsInterface,
        MethodBuilder InvokeMethodUnwrapped,
        EmittedNamespaceRuntime Namespaces,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectStateRuntime ObjectState,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedRecordStorageRuntime Records,
        TypeBuilder TSFunctionType,
        Type UndefinedType,
        MethodInfo? NativeProxyRejection,
        EmittedGuestOwnPropertyRuntime? GuestOwnProperties = null,
        Type? DateConstructor = null,
        EmittedTypedArrayRuntime? TypedArrays = null
    );

    private readonly record struct DeletePropertyCoreInputs(
        EmittedArrayStorageRuntime ArrayStorage,
        EmittedBooleanRuntime Booleans,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        EmittedFunctionBindingRuntime FunctionBindings,
        MethodBuilder GetProperty,
        FieldBuilder GlobalThisProperties,
        FieldBuilder GlobalThisSingletonField,
        MethodInfo IHasFieldsFieldsGetter,
        Type IHasFieldsInterface,
        MethodBuilder InvokeMethodUnwrapped,
        EmittedNamespaceRuntime Namespaces,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectStateRuntime ObjectState,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedRecordStorageRuntime Records,
        TypeBuilder TSFunctionType,
        Type UndefinedType,
        MethodInfo? NativeProxyRejection,
        EmittedGuestOwnPropertyRuntime? GuestOwnProperties = null,
        Type? DateConstructor = null,
        EmittedTypedArrayRuntime? TypedArrays = null
    );

    private readonly record struct DeletePropertyStrictInputs(
        EmittedArrayStorageRuntime ArrayStorage,
        EmittedBooleanRuntime Booleans,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        EmittedFunctionBindingRuntime FunctionBindings,
        MethodBuilder GetProperty,
        FieldBuilder GlobalThisProperties,
        FieldBuilder GlobalThisSingletonField,
        MethodInfo IHasFieldsFieldsGetter,
        Type IHasFieldsInterface,
        MethodBuilder InvokeMethodUnwrapped,
        EmittedNamespaceRuntime Namespaces,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectStateRuntime ObjectState,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedRecordStorageRuntime Records,
        TypeBuilder TSFunctionType,
        Type UndefinedType,
        MethodInfo? NativeProxyRejection,
        EmittedGuestOwnPropertyRuntime? GuestOwnProperties = null,
        Type? DateConstructor = null,
        EmittedTypedArrayRuntime? TypedArrays = null
    );

    /// <summary>
    /// Emits DeleteProperty(object obj, string name) -> bool
    /// Removes a property from an object and returns true if successful.
    /// Returns false for frozen/sealed objects or if the object doesn't support deletion.
    /// </summary>
    private void EmitDeleteProperty(
        TypeBuilder typeBuilder,
        EmittedObjectDeletionRuntime objectDeletion,
        DeletePropertyInputs inputs
    )
    {
        EmitCompactDictionaryOrder(typeBuilder, objectDeletion);
        EmitClassFieldDeletionHistory(typeBuilder.Module, objectDeletion);
        EmitDeletePropertyCore(
            typeBuilder,
            objectDeletion,
            new DeletePropertyCoreInputs(
                inputs.ArrayStorage,
                inputs.Booleans,
                inputs.DescriptorStorage,
                inputs.Errors,
                inputs.FunctionBindings,
                inputs.GetProperty,
                inputs.GlobalThisProperties,
                inputs.GlobalThisSingletonField,
                inputs.IHasFieldsFieldsGetter,
                inputs.IHasFieldsInterface,
                inputs.InvokeMethodUnwrapped,
                inputs.Namespaces,
                inputs.ObjectDescriptors,
                inputs.ObjectState,
                inputs.ObjectStorage,
                inputs.Records,
                inputs.TSFunctionType,
                inputs.UndefinedType,
                NativeProxyRejection: inputs.NativeProxyRejection,
                GuestOwnProperties: inputs.GuestOwnProperties,
                DateConstructor: inputs.DateConstructor,
                TypedArrays: inputs.TypedArrays
            ),
            strict: false
        );
    }

    private void EmitClassFieldDeletionHistory(Module module, EmittedObjectDeletionRuntime objectDeletion)
    {
        var owner = EmitTypeDefinitions.DefineType((ModuleBuilder)module, "$ClassFieldDeletionHistory",
            TypeAttributes.NotPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.Object);
        var tableType = _types.MakeGenericType(typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>),
            _types.Object, _types.HashSetOfString);
        var table = owner.DefineField("_deleted", tableType,
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly);
        var initialize = owner.DefineTypeInitializer().GetILGenerator();
        initialize.Emit(OpCodes.Newobj, EmitterTypeHelpers.ResolveConstructor(tableType,
            typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>).GetConstructor(Type.EmptyTypes)!));
        initialize.Emit(OpCodes.Stsfld, table);
        initialize.Emit(OpCodes.Ret);

        var record = owner.DefineMethod("Record", MethodAttributes.Public | MethodAttributes.Static,
            _types.Void, [_types.Object, _types.String]);
        objectDeletion.RecordClassFieldDeletion = record;
        var il = record.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, table);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(tableType,
            typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>).GetMethod("GetOrCreateValue")!));
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.HashSetOfString, "Add", [_types.String])!);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);

        var contains = owner.DefineMethod("Contains", MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean, [_types.Object, _types.String]);
        objectDeletion.WasClassFieldDeleted = contains;
        il = contains.GetILGenerator();
        var keys = il.DeclareLocal(_types.HashSetOfString);
        var absent = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, table);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, keys);
        il.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(tableType,
            typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>).GetMethod("TryGetValue")!));
        il.Emit(OpCodes.Brfalse, absent);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.HashSetOfString, "Contains", [_types.String])!);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(absent);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        owner.CreateType();
    }

    private void EmitCompactDictionaryOrder(TypeBuilder typeBuilder, EmittedObjectDeletionRuntime objectDeletion)
    {
        var method = typeBuilder.DefineMethod(
            "CompactDictionaryOrder",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.DictionaryStringObject]);
        objectDeletion.CompactDictionaryOrder = method;
        var il = method.GetILGenerator();
        var keysLocal = il.DeclareLocal(_types.ListOfString);
        var valuesLocal = il.DeclareLocal(_types.ListOfObject);
        var indexLocal = il.DeclareLocal(_types.Int32);
        var keyLocal = il.DeclareLocal(_types.String);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.DictionaryStringObject, "Keys").GetGetMethod()!);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfString, [_types.IEnumerableOfString])!);
        il.Emit(OpCodes.Stloc, keysLocal);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, valuesLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, indexLocal);

        var copyLoop = il.DefineLabel();
        var copyEnd = il.DefineLabel();
        il.MarkLabel(copyLoop);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, keysLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfString, "get_Count")!);
        il.Emit(OpCodes.Bge, copyEnd);
        il.Emit(OpCodes.Ldloc, keysLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfString, "get_Item", [_types.Int32])!);
        il.Emit(OpCodes.Stloc, keyLocal);
        il.Emit(OpCodes.Ldloc, valuesLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "get_Item", [_types.String])!);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", [_types.Object])!);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, copyLoop);
        il.MarkLabel(copyEnd);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "Clear", Type.EmptyTypes)!);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, indexLocal);
        var restoreLoop = il.DefineLabel();
        var restoreEnd = il.DefineLabel();
        il.MarkLabel(restoreLoop);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, keysLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfString, "get_Count")!);
        il.Emit(OpCodes.Bge, restoreEnd);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, keysLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfString, "get_Item", [_types.Int32])!);
        il.Emit(OpCodes.Ldloc, valuesLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "get_Item", [_types.Int32])!);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "set_Item")!);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, restoreLoop);
        il.MarkLabel(restoreEnd);
        il.Emit(OpCodes.Ret);
    }
    /// <summary>
    /// Emits DeleteProperty(object obj, string name) -> bool (non-strict) or
    /// DeletePropertyStrict(object obj, string name, bool strictMode) -> bool.
    /// On a failed delete (frozen/sealed object, non-configurable property)
    /// the non-strict variant returns false; the strict variant throws a
    /// TypeError when strictMode is set, else returns false.
    /// Strict callable deletion reuses ordinary deletion for storage cleanup
    /// and applies strictness to its result.
    /// </summary>
    private void EmitDeletePropertyCore(
        TypeBuilder typeBuilder,
        EmittedObjectDeletionRuntime objectDeletion,
        DeletePropertyCoreInputs inputs,
        bool strict
    )
    {
        var method = typeBuilder.DefineMethod(
            strict ? "DeletePropertyStrict" : "DeleteProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            strict ? [_types.Object, _types.String, _types.Boolean] : [_types.Object, _types.String]
        );
        if (strict)
            objectDeletion.PropertyStrict = method;
        else
            objectDeletion.Property = method;

        var il = method.GetILGenerator();
        var nullLabel = il.DefineLabel();
        var dictLabel = il.DefineLabel();
        var scalarRecordDelLabel = il.DefineLabel();
        var trueLabel = il.DefineLabel();

        // Emits the failed-delete path: strict mode (arg 2 set) throws
        // TypeError("Cannot delete property '<name>'<suffix>"), otherwise
        // (non-strict variant, or strictMode == false) returns false.
        void EmitDeleteFail(string suffix)
        {
            if (strict)
            {
                var sloppyLabel = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Brfalse, sloppyLabel);
                EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot delete property '", suffix);
                il.MarkLabel(sloppyLabel);
            }
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
        }

        var nullish = il.DefineLabel();
        var validReceiver = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, nullish);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brfalse, validReceiver);
        il.MarkLabel(nullish);
        EmitThrowTypeError(il, inputs.Errors, "Cannot convert undefined or null to object");
        il.MarkLabel(validReceiver);

        // Proxy check: uses obj.GetType().FullName comparison (no SharpTS.dll dependency)
        var notProxyLabel = il.DefineLabel();
        EmitProxyDeleteCheck(
            il,
            objectDeletion,
            new ProxyDeleteCheckInputs(
                inputs.GetProperty,
                inputs.InvokeMethodUnwrapped,
                inputs.ObjectDescriptors,
                inputs.ObjectState,
                NativeProxyRejection: inputs.NativeProxyRejection
            ),
            () => il.Emit(OpCodes.Ldarg_0),
            () => il.Emit(OpCodes.Ldarg_1),
            notProxyLabel
        );
        if (strict)
        {
            // The proxy [[Delete]] boolean is subject to the surrounding
            // delete expression's strictness. A false result becomes the
            // required TypeError in strict code rather than escaping as false.
            il.Emit(OpCodes.Brtrue, trueLabel);
            EmitDeleteFail("' of proxy");
        }
        else
        {
            il.Emit(OpCodes.Ret);
        }

        il.MarkLabel(notProxyLabel);

        if (inputs.TypedArrays?.Implementation is { } typedArrays)
        {
            var notPhysicalElement = il.DefineLabel();
            var key = il.DeclareLocal(_types.String);
            var index = il.DeclareLocal(_types.Int32);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stloc, key);
            EmitTypedArrayPhysicalIndexGuard(il, typedArrays, key, index, notPhysicalElement);
            EmitDeleteFail("' of typed array");
            il.MarkLabel(notPhysicalElement);
        }

        // Standard global bindings are synthesized rather than stored in the
        // mutable global dictionary. Preserve their deletion state in the
        // same per-object ledger used by configurable built-ins.
        var notGlobalObjectLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, inputs.GlobalThisSingletonField);
        il.Emit(OpCodes.Bne_Un, notGlobalObjectLabel);

        // undefined, NaN, and Infinity are non-configurable.
        foreach (var nonConfigurableName in new[] { "undefined", "NaN", "Infinity" })
        {
            var nextName = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, nonConfigurableName);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality",
                _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, nextName);
            EmitDeleteFail(" from global object");
            il.MarkLabel(nextName);
        }

        // User-defined descriptors decide configurability for arbitrary global
        // names. Synthesized globals not listed above are configurable.
        var globalDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, globalDescriptorLocal);
        var globalDescriptorConfigurableLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, globalDescriptorLocal);
        il.Emit(OpCodes.Brfalse, globalDescriptorConfigurableLabel);
        il.Emit(OpCodes.Ldloc, globalDescriptorLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorConfigurable.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, globalDescriptorConfigurableLabel);
        EmitDeleteFail(" from global object");
        il.MarkLabel(globalDescriptorConfigurableLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.DeleteProperty);
        il.Emit(OpCodes.Pop);
        // The value-form global object also keeps assignment values in a
        // dictionary; remove that backing entry so deletion is observable.
        var noGlobalDictionaryLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, inputs.GlobalThisProperties);
        il.Emit(OpCodes.Brfalse, noGlobalDictionaryLabel);
        il.Emit(OpCodes.Ldsfld, inputs.GlobalThisProperties);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.DictionaryStringObject, "Remove", _types.String));
        il.Emit(OpCodes.Pop);
        il.MarkLabel(noGlobalDictionaryLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectState.MarkBuiltinDeleted);
        il.Emit(OpCodes.Br, trueLabel);
        il.MarkLabel(notGlobalObjectLabel);

        // Consult the complete own descriptor before carrier-specific removal.
        // Intrinsic properties such as array/string length, string indices,
        // RegExp.lastIndex, and function prototype are synthesized by
        // ObjectGetOwnPropertyDescriptor rather than necessarily living in PDS.
        // Their non-configurable bit must still make [[Delete]] fail.
        var ordinaryDeleteDescriptorLocal = il.DeclareLocal(_types.Object);
        var ordinaryDeleteDescriptorAllowedLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Stloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Brfalse, ordinaryDeleteDescriptorAllowedLabel);
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, ordinaryDeleteDescriptorAllowedLabel);
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Ldstr, "configurable");
        il.Emit(OpCodes.Call, inputs.GetProperty);
        il.Emit(OpCodes.Call, inputs.Booleans.IsTruthy);
        il.Emit(OpCodes.Brtrue, ordinaryDeleteDescriptorAllowedLabel);
        EmitDeleteFail("' of object");
        il.MarkLabel(ordinaryDeleteDescriptorAllowedLabel);

        var notNamespace = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Namespaces.Type);
        il.Emit(OpCodes.Brfalse, notNamespace);
        var namespaceDeleteAllowed = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Namespaces.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, inputs.Namespaces.Has);
        il.Emit(OpCodes.Brfalse, namespaceDeleteAllowed);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsSealed);
        il.Emit(OpCodes.Brfalse, namespaceDeleteAllowed);
        EmitDeleteFail("' of a sealed namespace");
        il.MarkLabel(namespaceDeleteAllowed);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.DeleteProperty);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Namespaces.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, inputs.Namespaces.Delete);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notNamespace);

        // Check if $TSObject
        var sharpTSObjectLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Brtrue, sharpTSObjectLabel);

        // $TSFunction — `delete fn.name` records in the per-instance set so
        // the synthetic name/length descriptors stop reporting (ECMA-262 §17
        // configurable). Pre-fix this fell through to trueLabel without
        // recording, so verifyProperty's isConfigurable failed.
        var tsFunctionDelLabel = il.DefineLabel();
        var boundFunctionDelLabel = il.DefineLabel();
        var notBoundFunctionDelLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.FunctionBindings.BoundType);
        il.Emit(OpCodes.Brtrue, boundFunctionDelLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.FunctionBindings.AnyType);
        il.Emit(OpCodes.Brfalse, notBoundFunctionDelLabel);
        il.MarkLabel(boundFunctionDelLabel);
        var boundMetadataDelLabel = il.DefineLabel();
        foreach (var metadata in new[] { "name", "length" })
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, metadata);
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brtrue, boundMetadataDelLabel);
        }
        // Other bound properties retain the ordinary descriptor-store path.
        il.Emit(OpCodes.Br, notBoundFunctionDelLabel);
        il.MarkLabel(boundMetadataDelLabel);
        var boundOwnMetadataDelLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
        il.Emit(OpCodes.Brfalse, boundOwnMetadataDelLabel);
        // A previously deleted synthesized slot is absent unless recreated
        // in PDS. Deleting an absent/inherited key succeeds even when sealed.
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Brfalse, trueLabel);
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, trueLabel);
        il.MarkLabel(boundOwnMetadataDelLabel);
        if (strict)
        {
            // Reuse the ordinary bound [[Delete]] operation so both the PDS
            // override and synthesized metadata are removed.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, objectDeletion.Property);
            il.Emit(OpCodes.Brtrue, trueLabel);
            EmitDeleteFail("' of function");
        }
        else
        {
            // A successful deletion must also suppress the cached own
            // name/length, allowing inherited values through the retained
            // bound prototype instead of resurrecting target metadata.
            il.Emit(OpCodes.Br, tsFunctionDelLabel);
        }
        il.MarkLabel(notBoundFunctionDelLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.TSFunctionType);
        il.Emit(OpCodes.Brtrue, tsFunctionDelLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.FuncObjectArrayToObject);
        il.Emit(OpCodes.Brtrue, tsFunctionDelLabel);

        // $Array — `delete arr[i]` turns the slot into a hole. Must come
        // BEFORE the Dictionary check (not relevant here, just ordering)
        // and BEFORE the trueLabel fallthrough so actual deletions happen.
        // The strict variant delegates to the ordinary array deletion below
        // and converts a false result into the required TypeError.
        var tsArrayDelLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Brtrue, tsArrayDelLabel);

        if (inputs.Records.Scalars is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Records.MarkerInterface);
            il.Emit(OpCodes.Brtrue, scalarRecordDelLabel);
        }

        // Dictionary
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, dictLabel);

        // System.Type — `delete String.prototype` / `delete Number.MAX_VALUE`.
        // Shared by sloppy and strict deletion: EmitDeleteFail returns false
        // for the former and throws TypeError for the latter.
        {
            // `delete String.prototype` / `delete Number.MAX_VALUE`.
            // Per ECMA-262 §17 + §22.x: built-in constructor's "prototype" data
            // property is { writable:false, enumerable:false, configurable:false };
            // static constants likewise non-configurable. [[Delete]] returns false
            // on non-configurable. Test262 S15.5.3.1_A3 verifies. PDS check first
            // for user-installed override-descriptors with configurable=true.
            var notTypeForDelLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.Type);
            il.Emit(OpCodes.Brfalse, notTypeForDelLabel);
            var typeDelDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, typeDelDescLocal);
            var typeNoPdsDescLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, typeDelDescLocal);
            il.Emit(OpCodes.Brfalse, typeNoPdsDescLabel);
            il.Emit(OpCodes.Ldloc, typeDelDescLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorConfigurable.GetGetMethod()!);
            var typeConfigurableLabel = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, typeConfigurableLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(typeConfigurableLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.DeleteProperty);
            il.Emit(OpCodes.Pop);
            // Also mark in the per-Type deletion tracker so the static-names list
            // check in HasOwnPropertyHelper / gOPD doesn't resurrect this name.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.ObjectState.MarkBuiltinDeleted);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(typeNoPdsDescLabel);
            // Constructor `prototype` is non-configurable. Function `name`
            // and `length` are configurable per ECMA-262 §17 and therefore
            // use the synthetic built-in deletion ledger below.
            var typeBuiltinNameTrueLabel = il.DefineLabel();
            void EmitTypeBuiltinNameCheck(string n)
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldstr, n);
                il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
                il.Emit(OpCodes.Brtrue, typeBuiltinNameTrueLabel);
            }
            EmitTypeBuiltinNameCheck("prototype");
            foreach (var configurableFunctionKey in new[] { "name", "length" })
            {
                var nextKey = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldstr, configurableFunctionKey);
                il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
                il.Emit(OpCodes.Brfalse, nextKey);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, inputs.ObjectState.MarkBuiltinDeleted);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(nextKey);
            }

            // Number Type-specific non-configurable constants. Reflection
            // probe below would miss these because JS names (UPPER_SNAKE_CASE)
            // differ from .NET names (PascalCase): MAX_VALUE → double.MaxValue
            // etc. Without this, `delete Number.MAX_VALUE` returned true
            // (Test262 S15.7.3.2_A3).
            var notNumberTypeForDelLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.Double);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle")!);
            il.Emit(OpCodes.Bne_Un, notNumberTypeForDelLabel);
            void EmitNumberConstNameCheck(string n)
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldstr, n);
                il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
                il.Emit(OpCodes.Brtrue, typeBuiltinNameTrueLabel);
            }
            EmitNumberConstNameCheck("MAX_VALUE");
            EmitNumberConstNameCheck("MIN_VALUE");
            EmitNumberConstNameCheck("NaN");
            EmitNumberConstNameCheck("POSITIVE_INFINITY");
            EmitNumberConstNameCheck("NEGATIVE_INFINITY");
            EmitNumberConstNameCheck("MAX_SAFE_INTEGER");
            EmitNumberConstNameCheck("MIN_SAFE_INTEGER");
            EmitNumberConstNameCheck("EPSILON");
            il.MarkLabel(notNumberTypeForDelLabel);
            // Object/Array/String constructor static method names: per ECMA-262
            // §17, every other data property has configurable:true. Mark the
            // deletion in the per-Type tracker so subsequent gOPD/hasOwn report
            // the property as absent, then return true. The non-configurable
            // prototype and Number constants have already been handled above.
            var objTypeDelLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.Object);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle")!);
            il.Emit(OpCodes.Bne_Un, objTypeDelLabel);
            void EmitObjectMethodDelCheck(string n)
            {
                var skipLabel = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldstr, n);
                il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
                il.Emit(OpCodes.Brfalse, skipLabel);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, inputs.ObjectState.MarkBuiltinDeleted);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(skipLabel);
            }
            EmitObjectMethodDelCheck("assign"); EmitObjectMethodDelCheck("create");
            EmitObjectMethodDelCheck("defineProperties"); EmitObjectMethodDelCheck("defineProperty");
            EmitObjectMethodDelCheck("entries"); EmitObjectMethodDelCheck("freeze");
            EmitObjectMethodDelCheck("fromEntries"); EmitObjectMethodDelCheck("getOwnPropertyDescriptor");
            EmitObjectMethodDelCheck("getOwnPropertyDescriptors"); EmitObjectMethodDelCheck("getOwnPropertyNames");
            EmitObjectMethodDelCheck("getOwnPropertySymbols"); EmitObjectMethodDelCheck("getPrototypeOf");
            EmitObjectMethodDelCheck("groupBy"); EmitObjectMethodDelCheck("hasOwn"); EmitObjectMethodDelCheck("is");
            EmitObjectMethodDelCheck("isExtensible"); EmitObjectMethodDelCheck("isFrozen");
            EmitObjectMethodDelCheck("isSealed"); EmitObjectMethodDelCheck("keys");
            EmitObjectMethodDelCheck("preventExtensions"); EmitObjectMethodDelCheck("seal");
            EmitObjectMethodDelCheck("setPrototypeOf"); EmitObjectMethodDelCheck("values");
            il.MarkLabel(objTypeDelLabel);

            foreach (var (constructor, names) in new (Type?, string[])[]
            {
                (_types.IListOfObject, ["from", "fromAsync", "isArray", "of"]),
                (_features.UsesIteratorHelpers ? _types.IEnumeratorOfObject : null, ["from", "concat", "zip", "zipKeyed"]),
                (_types.Double, ["isFinite", "isInteger", "isNaN", "isSafeInteger", "parseFloat", "parseInt"]),
                (_types.String, ["fromCharCode", "fromCodePoint", "raw"]),
                (inputs.DateConstructor, ["now", "UTC", "parse"])
            })
            {
                if (constructor is null) continue;
                var nextConstructor = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, constructor);
                il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
                il.Emit(OpCodes.Bne_Un, nextConstructor);
                foreach (var name in names)
                    EmitObjectMethodDelCheck(name);
                il.MarkLabel(nextConstructor);
            }

            // Runtime-backed Promise/Error statics are configurable built-in
            // own properties, but are not discoverable through reflection on
            // their constructor Type tokens. Record deletion explicitly.
            var promiseTypeDelLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.TaskOfObject);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle")!);
            il.Emit(OpCodes.Bne_Un, promiseTypeDelLabel);
            EmitObjectMethodDelCheck("resolve"); EmitObjectMethodDelCheck("reject");
            EmitObjectMethodDelCheck("all"); EmitObjectMethodDelCheck("race");
            EmitObjectMethodDelCheck("allKeyed"); EmitObjectMethodDelCheck("allSettled");
            EmitObjectMethodDelCheck("allSettledKeyed"); EmitObjectMethodDelCheck("any");
            EmitObjectMethodDelCheck("withResolvers");
            il.MarkLabel(promiseTypeDelLabel);

            var errorTypeDelLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, inputs.Errors.Type);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle")!);
            il.Emit(OpCodes.Bne_Un, errorTypeDelLabel);
            EmitObjectMethodDelCheck("isError");
            il.MarkLabel(errorTypeDelLabel);

            // Reflection: any static field/property on the Type → built-in own.
            const System.Reflection.BindingFlags typeDelStaticPub =
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static;
            var typeDelLocal = il.DeclareLocal(_types.Type);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, _types.Type);
            il.Emit(OpCodes.Stloc, typeDelLocal);
            if (_features.UsesUserClasses)
            {
                // The complete own descriptor above has already enforced
                // configurability. User static fields are ordinary properties,
                // even though their backing slot remains a reflected CLR field.
                var nativeTypeDeletion = il.DefineLabel();
                il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
                il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
                il.Emit(OpCodes.Ldloc, typeDelLocal);
                il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
                il.Emit(OpCodes.Brfalse, nativeTypeDeletion);
                // An inherited or previously deleted field is not an own slot.
                // Deleting it succeeds without changing an ancestor or its ledger.
                il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
                il.Emit(OpCodes.Brfalse, trueLabel);
                il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
                il.Emit(OpCodes.Isinst, inputs.UndefinedType);
                il.Emit(OpCodes.Brtrue, trueLabel);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, inputs.ObjectState.MarkBuiltinDeleted);
                il.Emit(OpCodes.Br, trueLabel);
                il.MarkLabel(nativeTypeDeletion);
            }
            il.Emit(OpCodes.Ldloc, typeDelLocal);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, (int)typeDelStaticPub);
            EmitStaticFieldLookup(il);
            il.Emit(OpCodes.Brtrue, typeBuiltinNameTrueLabel);
            il.Emit(OpCodes.Ldloc, typeDelLocal);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, (int)typeDelStaticPub);
            if (_nativeDeletionLookup is { } staticLookup) il.Emit(OpCodes.Call, staticLookup.FindStaticProperty);
            else il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetProperty", _types.String, typeof(System.Reflection.BindingFlags)));
            il.Emit(OpCodes.Brtrue, typeBuiltinNameTrueLabel);
            // Not a built-in own property — return true (delete-missing = success).
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(typeBuiltinNameTrueLabel);
            EmitDeleteFail("' of object");
            il.MarkLabel(notTypeForDelLabel);
        }

        var afterScalarRecordDelLabel = il.DefineLabel();
        il.Emit(OpCodes.Br, afterScalarRecordDelLabel);

        // Compact JSON records use their materialized Fields dictionary as
        // ordinary backing storage. Descriptor configurability was already
        // checked by the common guard above; remove both representations and
        // compact insertion order so delete/re-add appends the key.
        il.MarkLabel(scalarRecordDelLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.DeleteProperty);
        il.Emit(OpCodes.Pop);
        var scalarDeleteFields =
            il.DeclareLocal(_types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Callvirt, inputs.IHasFieldsFieldsGetter);
        il.Emit(OpCodes.Stloc, scalarDeleteFields);
        il.Emit(OpCodes.Ldloc, scalarDeleteFields);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.DictionaryStringObject, "Remove", _types.String));
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldloc, scalarDeleteFields);
        il.Emit(OpCodes.Call, objectDeletion.CompactDictionaryOrder);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(afterScalarRecordDelLabel);

        // Remaining runtime-backed objects (notably Error instances) can own
        // properties represented solely in the descriptor store. Honor the
        // descriptor's configurability and remove it on successful deletion.
        // Previously these objects fell straight through to true without
        // changing observable state, so verifyProperty incorrectly classified
        // configurable Error cause/message slots as non-configurable.
        var fallbackFieldsLabel = il.DefineLabel();
        var fallbackDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var deletedClassDescriptor = il.DeclareLocal(_types.Boolean);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, fallbackDescriptorLocal);
        il.Emit(OpCodes.Ldloc, fallbackDescriptorLocal);
        il.Emit(OpCodes.Brfalse, fallbackFieldsLabel);
        // Sealing/freezing makes every existing own property
        // non-configurable even though the stable stored descriptor retains
        // its original bit. Match gOPD's effective-configurability view.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsSealed);
        var fallbackNotSealedLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, fallbackNotSealedLabel);
        EmitDeleteFail("' of a sealed object");
        il.MarkLabel(fallbackNotSealedLabel);
        il.Emit(OpCodes.Ldloc, fallbackDescriptorLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorConfigurable.GetGetMethod()!);
        var fallbackConfigurableLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, fallbackConfigurableLabel);
        EmitDeleteFail("' of object");
        il.MarkLabel(fallbackConfigurableLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.DeleteProperty);
        il.Emit(OpCodes.Stloc, deletedClassDescriptor);

        il.MarkLabel(fallbackFieldsLabel);
        // Assignment-created class expandos live outside PDS. The public
        // Fields view may be a snapshot containing declared fields; use the
        // generated class's existing accessor for its actual dynamic store.
        // Missing/inherited properties need no backing-store mutation.
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Brfalse, trueLabel);
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, trueLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Brfalse, trueLabel);
        var dynamicStore = il.DeclareLocal(_types.MethodInfo);
        var dynamicFields = il.DeclareLocal(_types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldstr, "$EnsureFields");
        il.Emit(OpCodes.Ldc_I4, (int)(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        if (_nativeDeletionLookup is { } dynamicLookup) il.Emit(OpCodes.Call, dynamicLookup.FindDynamicFields);
        else il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetMethod", _types.String, typeof(BindingFlags)));
        il.Emit(OpCodes.Stloc, dynamicStore);
        il.Emit(OpCodes.Ldloc, dynamicStore);
        il.Emit(OpCodes.Brfalse, trueLabel);
        il.Emit(OpCodes.Ldloc, dynamicStore);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodInfo, "Invoke", _types.Object, _types.ObjectArray));
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Stloc, dynamicFields);
        il.Emit(OpCodes.Ldloc, dynamicFields);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "Remove", _types.String));
        var removedDynamicField = il.DeclareLocal(_types.Boolean);
        il.Emit(OpCodes.Stloc, removedDynamicField);
        il.Emit(OpCodes.Ldloc, removedDynamicField);
        il.Emit(OpCodes.Ldloc, deletedClassDescriptor);
        il.Emit(OpCodes.Or);
        il.Emit(OpCodes.Brfalse, trueLabel);
        // The generated-class storage seam above proves this carrier owns its
        // history. A computed field may have existed only in PDS, not the raw store.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, objectDeletion.RecordClassFieldDeletion);
        il.Emit(OpCodes.Ldloc, removedDynamicField);
        il.Emit(OpCodes.Brfalse, trueLabel);
        il.Emit(OpCodes.Ldloc, dynamicFields);
        il.Emit(OpCodes.Call, objectDeletion.CompactDictionaryOrder);
        il.Emit(OpCodes.Br, trueLabel);

        // $TSFunction delete handler.
        il.MarkLabel(tsFunctionDelLabel);
        // Integrity levels only restrict deletion of existing own properties.
        // The complete descriptor includes synthesized metadata and PDS overrides;
        // an inherited or previously deleted key is absent even when frozen/sealed.
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Brfalse, trueLabel);
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, trueLabel);
        if (strict)
        {
            // Ordinary deletion removes actual descriptor storage as well as
            // synthesized metadata. Recording only a tombstone leaves a live
            // configurable PDS property observable after successful deletion.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, objectDeletion.Property);
            il.Emit(OpCodes.Brtrue, trueLabel);
            EmitDeleteFail("' of function");
        }
        else
        {
            // Honor configurability:
            //   1. If frozen or sealed (via CWT), return false (silent no-op).
            //   2. If a PDS descriptor exists with configurable=false, return false
            //      without removing.
            //   3. Otherwise: clean up PDS, then mark as deleted in the per-instance
            //      tracker so the synthetic descriptor stops reporting and direct
            //      property lookups return undefined.
            // Frozen check.
            var tsFnDelTmp = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldsfld, inputs.ObjectState.FrozenObjects);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloca, tsFnDelTmp);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
            var tsFnNotFrozenLabel = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, tsFnNotFrozenLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            // Sealed check.
            il.MarkLabel(tsFnNotFrozenLabel);
            il.Emit(OpCodes.Ldsfld, inputs.ObjectState.SealedObjects);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloca, tsFnDelTmp);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
            var tsFnNotSealedLabel = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, tsFnNotSealedLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            // PDS configurable check.
            il.MarkLabel(tsFnNotSealedLabel);
            var tsFnDelDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, tsFnDelDescLocal);
            var tsFnNoPdsLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, tsFnDelDescLocal);
            il.Emit(OpCodes.Brfalse, tsFnNoPdsLabel);
            il.Emit(OpCodes.Ldloc, tsFnDelDescLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorConfigurable.GetGetMethod()!);
            var tsFnDelConfigurableLabel = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, tsFnDelConfigurableLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(tsFnDelConfigurableLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.DeleteProperty);
            il.Emit(OpCodes.Pop);
            il.MarkLabel(tsFnNoPdsLabel);

            // Mark as deleted in per-instance tracker (covers synthetic
            // name/length and any other descriptor-less data entry).
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.ObjectState.MarkBuiltinDeleted);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
        }

        // $Array delete handler. The strict entry point reuses the ordinary
        // array [[Delete]] implementation (which handles holes, integrity
        // levels, and descriptor configurability) and throws when it reports
        // failure. This is required by DeletePropertyOrThrow in mutators such
        // as copyWithin.
        il.MarkLabel(tsArrayDelLabel);
        if (strict)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, objectDeletion.Property);
            il.Emit(OpCodes.Brtrue, trueLabel);
            EmitDeleteFail("' of array");
        }
        else
        {
            var tsArrDelIndexLocal = il.DeclareLocal(_types.UInt32);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, tsArrDelIndexLocal);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.UInt32, "TryParse", _types.String, _types.UInt32.MakeByRefType()));
            var tsArrDelNonNumericLabel = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, tsArrDelNonNumericLabel);
            il.Emit(OpCodes.Ldloc, tsArrDelIndexLocal);
            il.Emit(OpCodes.Ldc_I4_M1);
            il.Emit(OpCodes.Conv_U4);
            il.Emit(OpCodes.Beq, tsArrDelNonNumericLabel);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, tsArrDelIndexLocal);
            il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.UInt32, "ToString"));
            il.Emit(OpCodes.Call, _types.GetMethod(
                _types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, tsArrDelNonNumericLabel);

            // A write routed through Proxy/Reflect can install attributes for
            // an indexed element in PDS. Delete both representations so a
            // later [[GetOwnProperty]] cannot resurrect the removed index.
            var tsArrIndexDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            var tsArrIndexDescriptorConfigurableLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, tsArrIndexDescLocal);

            // Sealing makes every existing own indexed property non-configurable,
            // including dense elements that do not have an explicit PDS entry.
            // Missing numeric properties still delete successfully.
            var tsArrIndexNotSealedLabel = il.DefineLabel();
            var tsArrIndexSealedPropertyLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsSealed);
            il.Emit(OpCodes.Brfalse, tsArrIndexNotSealedLabel);
            il.Emit(OpCodes.Ldloc, tsArrIndexDescLocal);
            il.Emit(OpCodes.Brtrue, tsArrIndexSealedPropertyLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.ArrayStorage.Type);
            il.Emit(OpCodes.Ldloc, tsArrDelIndexLocal);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Callvirt, inputs.ArrayStorage.HasIndex);
            il.Emit(OpCodes.Brfalse, tsArrIndexNotSealedLabel);
            il.MarkLabel(tsArrIndexSealedPropertyLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(tsArrIndexNotSealedLabel);

            il.Emit(OpCodes.Ldloc, tsArrIndexDescLocal);
            il.Emit(OpCodes.Brfalse, tsArrIndexDescriptorConfigurableLabel);
            il.Emit(OpCodes.Ldloc, tsArrIndexDescLocal);
            il.Emit(OpCodes.Callvirt,
                inputs.DescriptorStorage.DescriptorConfigurable.GetGetMethod()!);
            il.Emit(OpCodes.Brtrue, tsArrIndexDescriptorConfigurableLabel);
            EmitDeleteFail("' of array");
            il.MarkLabel(tsArrIndexDescriptorConfigurableLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.DeleteProperty);
            il.Emit(OpCodes.Pop);

            // arr.DeleteAt(idx); return true;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.ArrayStorage.Type);
            il.Emit(OpCodes.Ldloc, tsArrDelIndexLocal);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Callvirt, inputs.ArrayStorage.DeleteAt);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(tsArrDelNonNumericLabel);
            // Non-index key. PDS-installed named property: deleting a missing
            // property succeeds even on a sealed array; an existing property
            // still honors the effective integrity level and configurability.
            // Pre-fix returned true unconditionally, allowing `delete arr.foo`
            // to silently succeed even when `Object.freeze(arr)` made the
            // property non-configurable.
            var tsArrDelDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, tsArrDelDescLocal);
            var tsArrDelNoDescLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, tsArrDelDescLocal);
            il.Emit(OpCodes.Brfalse, tsArrDelNoDescLabel);

            var tsArrDelFrozenLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
            il.Emit(OpCodes.Brfalse, tsArrDelFrozenLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(tsArrDelFrozenLabel);
            var tsArrDelSealedLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsSealed);
            il.Emit(OpCodes.Brfalse, tsArrDelSealedLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(tsArrDelSealedLabel);
            // Check PDS descriptor configurable.
            il.Emit(OpCodes.Ldloc, tsArrDelDescLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorConfigurable.GetGetMethod()!);
            var tsArrDelConfigurableLabel = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, tsArrDelConfigurableLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(tsArrDelConfigurableLabel);
            // Configurable — PDS remove + return true.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.DeleteProperty);
            il.Emit(OpCodes.Pop);
            il.MarkLabel(tsArrDelNoDescLabel);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);
        }

        // $TSObject - call the DeleteProperty / DeletePropertyStrict instance method
        il.MarkLabel(sharpTSObjectLabel);

        // Integrity levels constrain existing own properties only. Reuse the
        // complete descriptor so absent or inherited keys succeed when sealed.
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Brfalse, trueLabel);
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, trueLabel);

        // SetIntegrityLevel makes every existing own property non-configurable.
        // The stable PDS descriptor intentionally retains its original bit, so
        // consult the receiver's effective sealed state before either the
        // sloppy or strict deletion path. This mirrors the dictionary/array
        // branches and keeps accessor-backed constructor instances intact.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsSealed);
        var tsObjectNotSealedLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, tsObjectNotSealedLabel);
        EmitDeleteFail("' of a sealed object");
        il.MarkLabel(tsObjectNotSealedLabel);

        if (strict)
        {
            // Indexed/named writes on $Object may have both a live _fields entry
            // and descriptor metadata. DeletePropertyStrict must remove both;
            // otherwise the stale PDS entry remains observable as a null value.
            var tsObjectDeleteDesc = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            var tsObjectDescriptorConfigurable = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, tsObjectDeleteDesc);
            il.Emit(OpCodes.Ldloc, tsObjectDeleteDesc);
            il.Emit(OpCodes.Brfalse, tsObjectDescriptorConfigurable);
            il.Emit(OpCodes.Ldloc, tsObjectDeleteDesc);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorConfigurable.GetGetMethod()!);
            il.Emit(OpCodes.Brtrue, tsObjectDescriptorConfigurable);
            EmitDeleteFail("' of object");
            il.MarkLabel(tsObjectDescriptorConfigurable);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Ldarg_1);
        if (strict)
        {
            il.Emit(OpCodes.Ldarg_2); // strictMode
            il.Emit(OpCodes.Callvirt, inputs.ObjectStorage.DeletePropertyStrict);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.DeleteProperty);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldc_I4_1);
        }
        else
        {
            // The backing $Object dictionary and PDS metadata together form
            // one own property. Honor the descriptor's configurable bit, then
            // remove both representations. Previously the sloppy path removed
            // only _fields, leaving configurable PDS properties observable and
            // allowing non-configurable properties to appear deleted briefly.
            var tsObjectDeleteDesc = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            var tsObjectDescriptorConfigurable = il.DefineLabel();
            il.Emit(OpCodes.Pop); // discard receiver/name loaded for the old direct call
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, tsObjectDeleteDesc);
            il.Emit(OpCodes.Ldloc, tsObjectDeleteDesc);
            il.Emit(OpCodes.Brfalse, tsObjectDescriptorConfigurable);
            il.Emit(OpCodes.Ldloc, tsObjectDeleteDesc);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorConfigurable.GetGetMethod()!);
            il.Emit(OpCodes.Brtrue, tsObjectDescriptorConfigurable);
            EmitDeleteFail("' of object");
            il.MarkLabel(tsObjectDescriptorConfigurable);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.ObjectStorage.Type);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, inputs.ObjectStorage.DeleteProperty);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.DeleteProperty);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldc_I4_1);
        }
        il.Emit(OpCodes.Ret);

        // Dictionary - use Remove, honoring frozen/sealed and PDS configurability.
        il.MarkLabel(dictLabel);
        var valueLocal = il.DeclareLocal(_types.Object);

        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Brfalse, trueLabel);
        il.Emit(OpCodes.Ldloc, ordinaryDeleteDescriptorLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, trueLabel);

        // Check if frozen
        il.Emit(OpCodes.Ldsfld, inputs.ObjectState.FrozenObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
        var notFrozenLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notFrozenLabel);

        // Frozen - fail (strict throws / sloppy returns false)
        EmitDeleteFail("' of a frozen object");

        // Check if sealed
        il.MarkLabel(notFrozenLabel);
        il.Emit(OpCodes.Ldsfld, inputs.ObjectState.SealedObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
        var notSealedLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notSealedLabel);

        // Sealed - fail (strict throws / sloppy returns false)
        EmitDeleteFail("' of a sealed object");

        // Not frozen/sealed — remove from BOTH the dict (default data entries)
        // AND the PDS descriptor store (Object.defineProperty installs). When
        // a PDS descriptor is present and non-configurable, delete fails per
        // ECMA-262 §10.1.10 without removing: strict throws TypeError
        // (§13.5.1.2), sloppy returns false.
        il.MarkLabel(notSealedLabel);
        var descLocalDel = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, descLocalDel);
        var noPdsForDelLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, descLocalDel);
        il.Emit(OpCodes.Brfalse, noPdsForDelLabel);
        // Descriptor present — check Configurable.
        il.Emit(OpCodes.Ldloc, descLocalDel);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorConfigurable.GetGetMethod()!);
        var configurableLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, configurableLabel);
        // Non-configurable — fail without removing.
        EmitDeleteFail("' of object");
        il.MarkLabel(configurableLabel);
        // Configurable — remove PDS entry.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.DeleteProperty);
        il.Emit(OpCodes.Pop);
        il.MarkLabel(noPdsForDelLabel);

        // Always also try to remove from the dict (the property may be a
        // plain data entry without a PDS descriptor). Dictionary.Remove
        // returns false when the key isn't present, which is fine.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "Remove", _types.String));
        il.Emit(OpCodes.Pop);
        // Dictionary reuses removed buckets on a later add, which does not
        // match ECMAScript's chronological string-key order. Rebuild after a
        // delete so a recreated property is appended after all surviving keys.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Call, objectDeletion.CompactDictionaryOrder);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        // Return true (default for null and other types)
        il.MarkLabel(trueLabel);
        EmitGuestOwnMutation(il, inputs.GuestOwnProperties, true, () => il.Emit(OpCodes.Ldarg_0), () => il.Emit(OpCodes.Ldarg_1));
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
    }
    private void EmitDeletePropertyStrict(
        TypeBuilder typeBuilder,
        EmittedObjectDeletionRuntime objectDeletion,
        DeletePropertyStrictInputs inputs
    )
        => EmitDeletePropertyCore(
            typeBuilder,
            objectDeletion,
            new DeletePropertyCoreInputs(
                inputs.ArrayStorage,
                inputs.Booleans,
                inputs.DescriptorStorage,
                inputs.Errors,
                inputs.FunctionBindings,
                inputs.GetProperty,
                inputs.GlobalThisProperties,
                inputs.GlobalThisSingletonField,
                inputs.IHasFieldsFieldsGetter,
                inputs.IHasFieldsInterface,
                inputs.InvokeMethodUnwrapped,
                inputs.Namespaces,
                inputs.ObjectDescriptors,
                inputs.ObjectState,
                inputs.ObjectStorage,
                inputs.Records,
                inputs.TSFunctionType,
                inputs.UndefinedType,
                NativeProxyRejection: inputs.NativeProxyRejection,
                GuestOwnProperties: inputs.GuestOwnProperties,
                DateConstructor: inputs.DateConstructor,
                TypedArrays: inputs.TypedArrays
            ),
            strict: true
        );
}
