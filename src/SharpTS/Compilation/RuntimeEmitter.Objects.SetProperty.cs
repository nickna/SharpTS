using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;

namespace SharpTS.Compilation;

// Split out of RuntimeEmitter.Objects.Properties.cs (#1141): the property/index assignment emitters (sloppy + strict).
public partial class RuntimeEmitter
{
    // Keep descriptor-aware write bodies for every source or helper escape;
    // a plain program that cannot reach writes needs none of these branches.
    private bool NeedsObjectDescriptorWrites => NeedsObjectDefinitionBodies || _features.UsesPropertyWrites
        || _features.UsesArrayMethodValues || _features.UsesClassPrototypeMutation
        || _features.UsesArrayPrototypeMutation;

    private void EmitNamespaceSetBranch(ILGenerator il, EmittedNamespaceRuntime namespaces)
    {
        var notNamespace = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, namespaces.Type);
        il.Emit(OpCodes.Brfalse, notNamespace);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, namespaces.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, namespaces.Set);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notNamespace);
    }

    private static void EmitBufferPropertyStoreBranches(ILGenerator il, Type? arrayBuffer, Type? sharedBuffer, Label store)
    {
        foreach (var type in new[] { arrayBuffer, sharedBuffer })
        {
            if (type is null) continue;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, type);
            il.Emit(OpCodes.Brtrue, store);
        }
    }

    private readonly record struct SetFieldsPropertyInputs(
        Type? ArrayBufferType,
        Type? SharedArrayBufferType,
        EmittedDateRuntime Dates,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        MethodInfo IHasFieldsHasProperty,
        Type IHasFieldsInterface,
        MethodInfo IHasFieldsSetProperty,
        MethodBuilder InvokeMethodValue,
        EmittedObjectStateRuntime ObjectState,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedPromiseRuntime? Promise,
        EmittedRegExpRuntime RegExps,
        MethodBuilder SafeGetMethod
    );

    private readonly record struct SetFieldsPropertyStrictInputs(
        Type? ArrayBufferType,
        Type? SharedArrayBufferType,
        EmittedDateRuntime Dates,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        MethodInfo IHasFieldsHasProperty,
        Type IHasFieldsInterface,
        MethodInfo IHasFieldsSetProperty,
        MethodBuilder InvokeMethodValue,
        EmittedObjectStateRuntime ObjectState,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedPromiseRuntime? Promise,
        EmittedRegExpRuntime RegExps,
        MethodBuilder SafeGetMethod
    );

    private readonly record struct SetPropertyInputs(
        EmittedClassDefinitionRuntime ClassDefinitions,
        EmittedAbortRuntime? Abort,
        TypeBuilder ArgumentsType,
        EmittedArrayStorageRuntime ArrayStorage,
        EmittedTypedArrayRuntime TypedArrays,
        TypeBuilder BoundAnyFunctionType,
        TypeBuilder BoundTSFunctionType,
        EmittedCommonJsRuntime? CommonJs,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        MethodBuilder GlobalThisSetProperty,
        FieldBuilder GlobalThisSingletonField,
        Type IHasFieldsInterface,
        MethodBuilder InvokeMethodUnwrapped,
        MethodBuilder InvokeMethodValue,
        MethodBuilder LookupBuiltInStaticMember,
        EmittedNamespaceRuntime Namespaces,
        EmittedNumericCoercionRuntime NumericCoercion,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectOwnPropertiesRuntime ObjectOwnProperties,
        EmittedObjectPrototypeRuntime ObjectPrototypes,
        EmittedObjectReadRuntime ObjectRead,
        EmittedObjectStateRuntime ObjectState,
        EmittedObjectStorageRuntime ObjectStorage,
        bool ProxySelected,
        EmittedReflectAssignment? ReflectAssignment,
        EmittedRegExpRuntime RegExps,
        EmittedSymbolAccessorRuntime SymbolAccessors,
        MethodBuilder TSFunctionInvokeWithThis,
        TypeBuilder TSFunctionType,
        Type UndefinedType,
        MethodInfo? NativeProxyRejection,
        NativeSourceOwnerCatalog? SourceOwners = null
    );

    private readonly record struct SetPropertyStrictInputs(
        EmittedClassDefinitionRuntime ClassDefinitions,
        EmittedArrayOperationsRuntime ArrayOperations,
        EmittedArrayStorageRuntime ArrayStorage,
        Type ArgumentsType,
        EmittedTypedArrayRuntime TypedArrays,
        TypeBuilder BoundAnyFunctionType,
        TypeBuilder BoundTSFunctionType,
        EmittedCommonJsRuntime? CommonJs,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        EmittedFunctionPrototypeRuntime FunctionPrototypes,
        MethodBuilder GlobalThisSetPropertyStrict,
        FieldBuilder GlobalThisSingletonField,
        Type IHasFieldsInterface,
        MethodBuilder InvokeMethodUnwrapped,
        MethodBuilder InvokeMethodValue,
        EmittedNamespaceRuntime Namespaces,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectPrototypeRuntime ObjectPrototypes,
        EmittedObjectReadRuntime ObjectRead,
        EmittedObjectStateRuntime ObjectState,
        EmittedObjectStorageRuntime ObjectStorage,
        bool ProxySelected,
        EmittedReflectAssignment? ReflectAssignment,
        MethodBuilder SafeGetMethod,
        EmittedSymbolAccessorRuntime SymbolAccessors,
        MethodInfo ToNumber,
        TypeBuilder TSFunctionType,
        Type UndefinedType,
        MethodInfo? NativeProxyRejection,
        NativeSourceOwnerCatalog? SourceOwners = null,
        EmittedPromiseRuntime? Promise = null,
        EmittedRegExpRuntime? RegExps = null
    );

    private readonly record struct SetIndexStrictInputs(
        EmittedArrayOperationsRuntime ArrayOperations,
        EmittedArrayStorageRuntime ArrayStorage,
        Type ArgumentsType,
        MethodInfo HasOwnProperty,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        MethodBuilder InvokeMethodUnwrapped,
        MethodBuilder InvokeMethodValue,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectPrototypeRuntime ObjectPrototypes,
        EmittedObjectReadRuntime ObjectRead,
        EmittedObjectStateRuntime ObjectState,
        bool ProxySelected,
        EmittedReflectAssignment? ReflectAssignment,
        EmittedStringCoercionRuntime StringCoercion,
        EmittedSymbolRuntime Symbols,
        EmittedTypedArrayRuntime TypedArrays,
        MethodInfo ToNumber,
        MethodInfo ToPropertyKey,
        Type UndefinedType,
        MethodInfo? NativeProxyRejection
    );

    private void EmitSetFieldsProperty(
        TypeBuilder typeBuilder,
        EmittedObjectWriteRuntime objectWrite,
        SetFieldsPropertyInputs inputs
    )
    {
        // SetFieldsProperty(object obj, string name, object value) -> void
        // Updates class-instance state through emitted runtime state only:
        // descriptor store checks and emitted $Object fields.
        var method = typeBuilder.DefineMethod(
            "SetFieldsProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object, _types.String, _types.Object]
        );
        objectWrite.FieldsProperty = method;

        var il = method.GetILGenerator();
        var endLabel = il.DefineLabel();
        var tryFieldsLabel = il.DefineLabel();
        var trySetterLabel = il.DefineLabel();

        // Declare locals upfront
        var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        var frozenCheckLocal = il.DeclareLocal(_types.Object);

        // if (obj == null) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, endLabel);

        // Honor any own descriptor before receiver-specific storage. This is
        // the common OrdinarySet path for CLR-backed JS objects (Date, Error,
        // RegExp, Promise, and other host carriers): accessors invoke their
        // setter, non-writable/getter-only properties reject the write, and a
        // writable data property updates only [[Value]] while preserving its
        // attributes.
        var existingPdsDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var existingPdsSetterLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, existingPdsSetterLocal);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
        var noExistingPdsSetterLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, noExistingPdsSetterLabel);
        EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, existingPdsSetterLocal);
        il.MarkLabel(noExistingPdsSetterLabel);

        // Freeze preserves an existing accessor setter. Only data writes and
        // property creation reach this frozen-receiver rejection.
        il.Emit(OpCodes.Ldsfld, inputs.ObjectState.FrozenObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, frozenCheckLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
        il.Emit(OpCodes.Brtrue, endLabel); // Frozen - silently return

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, existingPdsDescriptorLocal);
        var noExistingPdsDescriptorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, existingPdsDescriptorLocal);
        il.Emit(OpCodes.Brfalse, noExistingPdsDescriptorLabel);
        il.Emit(OpCodes.Ldloc, existingPdsDescriptorLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, endLabel);
        il.Emit(OpCodes.Ldloc, existingPdsDescriptorLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noExistingPdsDescriptorLabel);

        // No additional setter fallback in standalone mode.
        il.MarkLabel(trySetterLabel);

        // Try _fields dictionary - walk up type hierarchy to find non-null _fields
        il.MarkLabel(tryFieldsLabel);
        var notTSObjectLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSObjectLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Callvirt, inputs.ObjectStorage.FieldsGetter);
        il.Emit(OpCodes.Stloc, dictLocal);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Brfalse, endLabel);

        // Found a non-null _fields dictionary
        // Check if sealed: _sealedObjects.TryGetValue(obj, out _)
        var doSetFieldLabel = il.DefineLabel();
        var checkExtensibilityLabel = il.DefineLabel();
        var sealedCheckLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldsfld, inputs.ObjectState.SealedObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, sealedCheckLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
        il.Emit(OpCodes.Brfalse, checkExtensibilityLabel); // Not sealed, check extensibility

        // Object is sealed - check if property exists in dictionary
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldarg_1); // name
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String));
        il.Emit(OpCodes.Brfalse, endLabel); // Property doesn't exist on sealed object, silently return
        il.Emit(OpCodes.Br, doSetFieldLabel); // Property exists, proceed to set

        // Not sealed - check extensibility via $PropertyDescriptorStore - fully standalone, no reflection
        il.MarkLabel(checkExtensibilityLabel);
        il.Emit(OpCodes.Ldarg_0); // obj
        il.Emit(OpCodes.Ldarg_1); // name
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
        il.Emit(OpCodes.Brfalse, endLabel); // Cannot add property, silently return

        // Set the value: dict[name] = value;
        il.MarkLabel(doSetFieldLabel);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "set_Item"));
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notTSObjectLabel);

        // Check $IHasFields interface (covers user-defined classes)
        var notHasFieldsLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Brfalse, notHasFieldsLabel);

        // Existing compact/class carrier slots remain writable after
        // preventExtensions. Only a missing property needs the extensibility
        // check before IHasFields.SetProperty materializes or adds it.
        var hasExistingHasFieldsPropertyLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, inputs.IHasFieldsHasProperty);
        il.Emit(OpCodes.Brtrue, hasExistingHasFieldsPropertyLabel);

        // Check extensibility before adding (handles sealed/non-extensible objects)
        il.Emit(OpCodes.Ldarg_0); // obj
        il.Emit(OpCodes.Ldarg_1); // name
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
        il.Emit(OpCodes.Brfalse, endLabel); // Cannot add property, silently return

        il.MarkLabel(hasExistingHasFieldsPropertyLabel);

        // Call interface method: ((IHasFields)obj).SetProperty(name, value)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.IHasFieldsSetProperty);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notHasFieldsLabel);

        // Check $Error - handle name, message, stack properties
        var notErrorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Errors.Type);
        il.Emit(OpCodes.Brfalse, notErrorLabel);

        // Check "name"
        var notErrorNameLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "name");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorNameLabel);
        // Error properties are ordinary JS data properties after
        // construction and accept values of any ECMAScript type. Keep the
        // string-typed CLR slots as constructor/runtime internals; user writes
        // live in PDS so object-valued name/message assignments round-trip.
        EmitDefineDataDescriptorFromValue(il, inputs.DescriptorStorage);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notErrorNameLabel);

        // Check "message"
        var notErrorMessageLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "message");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorMessageLabel);
        // Constructor-created message is a PDS data property. Keep its stored
        // value synchronized with the CLR backing slot so bracket assignment
        // observes ordinary writable-data-property semantics.
        var errorMessageDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, errorMessageDescriptorLocal);
        var noErrorMessageDescriptorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, errorMessageDescriptorLocal);
        il.Emit(OpCodes.Brfalse, noErrorMessageDescriptorLabel);
        il.Emit(OpCodes.Ldloc, errorMessageDescriptorLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, endLabel);
        il.Emit(OpCodes.Ldloc, errorMessageDescriptorLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
        // The ECMAScript message slot accepts any value after construction;
        // do not flow through the string-typed CLR compatibility property.
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noErrorMessageDescriptorLabel);
        EmitDefineDataDescriptorFromValue(il, inputs.DescriptorStorage);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notErrorMessageLabel);

        // Check "stack"
        var notErrorStackLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "stack");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorStackLabel);
        EmitDefineDataDescriptorFromValue(il, inputs.DescriptorStorage);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notErrorStackLabel);

        // Check "code"
        var notErrorCodeSetLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "code");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorCodeSetLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Errors.Type);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Callvirt, inputs.Errors.CodeSetter);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notErrorCodeSetLabel);

        // Check "syscall"
        var notErrorSyscallSetLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "syscall");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorSyscallSetLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Errors.Type);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Callvirt, inputs.Errors.SyscallSetter);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notErrorSyscallSetLabel);

        il.MarkLabel(notErrorLabel);

        // Scoped PDS-data-store fallback for ECMA built-ins: $TSDate, $TSRegExp,
        // $TSPromise, $TSError. JS allows ad-hoc property assignment on these
        // instances (`d = new Date(); d.foo = 1; d.foo === 1`); the value lands
        // in PDS so GetFieldsProperty's PDS-data-descriptor arm reads it back.
        // Limited to these types so user-defined class instances and runtime-
        // side types (which may rely on silent-no-op semantics for unknown
        // writes — e.g., the Debug npm package) are not affected.
        // Note: $TSError already has explicit name/message/stack/code/syscall
        // handlers above and only reaches the PDS path for OTHER property
        // names (like `obj.length`, `obj[0]`).
        var pdsStoreLabel = il.DefineLabel();
        var afterPdsStoreLabel = il.DefineLabel();
        EmitBufferPropertyStoreBranches(il, inputs.ArrayBufferType, inputs.SharedArrayBufferType, pdsStoreLabel);
        if (inputs.Dates.Implementation is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Dates.RequireImplementation().Type);
            il.Emit(OpCodes.Brtrue, pdsStoreLabel);
        }
        if (inputs.RegExps.Implementation is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.RegExps.RequireImplementation().Type);
            il.Emit(OpCodes.Brtrue, pdsStoreLabel);
        }
        if (inputs.Promise is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.Type);
            il.Emit(OpCodes.Brtrue, pdsStoreLabel);
            // The intrinsic Promise representation is Task<object?>.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.TaskOfObject);
            il.Emit(OpCodes.Brtrue, pdsStoreLabel);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Errors.Type);
        il.Emit(OpCodes.Brtrue, pdsStoreLabel);
        il.Emit(OpCodes.Br, afterPdsStoreLabel);

        il.MarkLabel(pdsStoreLabel);
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
            il.Emit(OpCodes.Brfalse, endLabel);
            var fbDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Newobj, inputs.DescriptorStorage.DescriptorConstructor);
            il.Emit(OpCodes.Stloc, fbDescLocal);
            il.Emit(OpCodes.Ldloc, fbDescLocal);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, fbDescLocal);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.DefineProperty);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
        }

        il.MarkLabel(afterPdsStoreLabel);

        // Fallback: Try SetMember(string, object) method for types like $HttpResponse
        // that expose property setters through their SetMember dispatch method.
        var setMemberLocal = il.DeclareLocal(_types.MethodInfo);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldstr, "SetMember");
        il.Emit(OpCodes.Ldc_I4, (int)(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public));
        il.Emit(OpCodes.Call, inputs.SafeGetMethod);
        il.Emit(OpCodes.Stloc, setMemberLocal);

        il.Emit(OpCodes.Ldloc, setMemberLocal);
        il.Emit(OpCodes.Brfalse, endLabel);

        // Call SetMember(name, value): methodInfo.Invoke(obj, new object[] { name, value })
        il.Emit(OpCodes.Ldloc, setMemberLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_1); // name
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldarg_2); // value
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodInfo, "Invoke", _types.Object, _types.ObjectArray));
        il.Emit(OpCodes.Pop);

        il.MarkLabel(endLabel);
        il.Emit(OpCodes.Ret);
    }
    /// <summary>
    /// Emits SetFieldsPropertyStrict(object obj, string name, object value, bool strictMode) -> void
    /// In strict mode, throws TypeError for modifications to frozen objects.
    /// </summary>
    private void EmitSetFieldsPropertyStrict(
        TypeBuilder typeBuilder,
        EmittedObjectWriteRuntime objectWrite,
        SetFieldsPropertyStrictInputs inputs
    )
    {
        var method = typeBuilder.DefineMethod(
            "SetFieldsPropertyStrict",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object, _types.String, _types.Object, _types.Boolean]
        );
        objectWrite.FieldsPropertyStrict = method;

        var il = method.GetILGenerator();
        var endLabel = il.DefineLabel();
        var notFrozenLabel = il.DefineLabel();
        var tryFieldsLabel = il.DefineLabel();

        // Declare locals upfront
        var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        var frozenCheckLocal = il.DeclareLocal(_types.Object);

        // if (obj == null) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, endLabel);

        // Honor own descriptors before receiver-specific storage. Generic
        // Array mutators use this helper with Throw=true, so callable setters
        // must run and getter-only/non-writable descriptors must reject the
        // write even when the receiver is a compact IHasFields carrier.
        var strictExistingDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var strictExistingSetterLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, strictExistingSetterLocal);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
        var noStrictExistingSetterLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, noStrictExistingSetterLabel);
        EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, strictExistingSetterLocal);
        il.MarkLabel(noStrictExistingSetterLabel);

        // Freeze preserves an existing accessor setter even in strict mode.
        // Data writes and property creation keep their original refusal policy.
        il.Emit(OpCodes.Ldsfld, inputs.ObjectState.FrozenObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, frozenCheckLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
        il.Emit(OpCodes.Brfalse, notFrozenLabel);

        // Frozen - check strictMode and throw if true
        il.Emit(OpCodes.Ldarg_3); // strictMode
        var frozenSilentLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, frozenSilentLabel);
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of object");
        il.MarkLabel(frozenSilentLabel);
        il.Emit(OpCodes.Ret); // Silently return in non-strict mode

        il.MarkLabel(notFrozenLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, strictExistingDescriptorLocal);
        var noStrictExistingDescriptorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, strictExistingDescriptorLocal);
        il.Emit(OpCodes.Brfalse, noStrictExistingDescriptorLabel);

        var strictExistingRejectLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, strictExistingDescriptorLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, strictExistingRejectLabel);
        il.Emit(OpCodes.Ldloc, strictExistingDescriptorLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorSetter.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, strictExistingRejectLabel);
        il.Emit(OpCodes.Ldloc, strictExistingDescriptorLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, strictExistingRejectLabel);
        il.Emit(OpCodes.Ldloc, strictExistingDescriptorLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(strictExistingRejectLabel);
        il.Emit(OpCodes.Ldarg_3);
        var strictExistingSilentLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, strictExistingSilentLabel);
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of object");
        il.MarkLabel(strictExistingSilentLabel);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noStrictExistingDescriptorLabel);

        // No reflection setter fallback in standalone mode.

        // Try _fields dictionary - walk up type hierarchy to find non-null _fields
        il.MarkLabel(tryFieldsLabel);

        var notTSObjectLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSObjectLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Callvirt, inputs.ObjectStorage.FieldsGetter);
        il.Emit(OpCodes.Stloc, dictLocal);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Brfalse, endLabel);

        // Found a non-null _fields dictionary - set the value and return
        // dict[name] = value;
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "set_Item"));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notTSObjectLabel);

        // Check $IHasFields interface (covers user-defined classes)
        var notHasFieldsLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Brfalse, notHasFieldsLabel);

        // Existing carrier slots remain writable on a non-extensible object;
        // only missing properties need the add-property gate.
        var strictHasExistingHasFieldsPropertyLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, inputs.IHasFieldsHasProperty);
        il.Emit(OpCodes.Brtrue, strictHasExistingHasFieldsPropertyLabel);

        // Check extensibility before adding (handles sealed/non-extensible objects)
        il.Emit(OpCodes.Ldarg_0); // obj
        il.Emit(OpCodes.Ldarg_1); // name
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
        il.Emit(OpCodes.Brfalse, endLabel); // Cannot add property, silently return

        il.MarkLabel(strictHasExistingHasFieldsPropertyLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.IHasFieldsSetProperty);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notHasFieldsLabel);

        // Check $Error - handle name, message, stack properties
        var notErrorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Errors.Type);
        il.Emit(OpCodes.Brfalse, notErrorLabel);

        var notErrorNameLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "name");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorNameLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Errors.Type);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Callvirt, inputs.Errors.NameSetter);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notErrorNameLabel);

        var notErrorMessageLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "message");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorMessageLabel);
        var strictErrorMessageDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, strictErrorMessageDescriptorLocal);
        var noStrictErrorMessageDescriptorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, strictErrorMessageDescriptorLocal);
        il.Emit(OpCodes.Brfalse, noStrictErrorMessageDescriptorLabel);
        il.Emit(OpCodes.Ldloc, strictErrorMessageDescriptorLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
        var strictErrorMessageWritableLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, strictErrorMessageWritableLabel);
        il.Emit(OpCodes.Ldarg_3);
        var strictErrorMessageSilentLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, strictErrorMessageSilentLabel);
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of object");
        il.MarkLabel(strictErrorMessageSilentLabel);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(strictErrorMessageWritableLabel);
        il.Emit(OpCodes.Ldloc, strictErrorMessageDescriptorLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noStrictErrorMessageDescriptorLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Errors.Type);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Callvirt, inputs.Errors.MessageSetter);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notErrorMessageLabel);

        var notErrorStackLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "stack");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorStackLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Errors.Type);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Callvirt, inputs.Errors.StackSetter);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notErrorStackLabel);

        il.MarkLabel(notErrorLabel);

        // Built-in exotic objects (Date / RegExp / Promise / Error) accept arbitrary
        // named property assignment per ECMA-262 [[Set]], stored as PDS data
        // descriptors so GetProperty / for-in / gOPD round-trip. Mirrors the
        // non-strict SetFieldsProperty PDS-store arm — without it these writes were
        // silently dropped under "use strict", so e.g. `var d = new Date(0);
        // d.enumerable = true;` (a defineProperty attributes object — Test262
        // Object/defineProperty 15.2.3.6-3-39 et al.) lost the field. Frozen /
        // extensibility throws were already handled at the top of this method.
        var fieldsPdsStoreLabel = il.DefineLabel();
        var afterFieldsPdsStoreLabel = il.DefineLabel();
        EmitBufferPropertyStoreBranches(il, inputs.ArrayBufferType, inputs.SharedArrayBufferType, fieldsPdsStoreLabel);
        if (inputs.Dates.Implementation is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Dates.RequireImplementation().Type);
            il.Emit(OpCodes.Brtrue, fieldsPdsStoreLabel);
        }
        if (inputs.RegExps.Implementation is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.RegExps.RequireImplementation().Type);
            il.Emit(OpCodes.Brtrue, fieldsPdsStoreLabel);
        }
        if (inputs.Promise is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.Type);
            il.Emit(OpCodes.Brtrue, fieldsPdsStoreLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.TaskOfObject);
            il.Emit(OpCodes.Brtrue, fieldsPdsStoreLabel);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Errors.Type);
        il.Emit(OpCodes.Brtrue, fieldsPdsStoreLabel);
        il.Emit(OpCodes.Br, afterFieldsPdsStoreLabel);

        il.MarkLabel(fieldsPdsStoreLabel);
        {
            var fbDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Newobj, inputs.DescriptorStorage.DescriptorConstructor);
            il.Emit(OpCodes.Stloc, fbDescLocal);
            il.Emit(OpCodes.Ldloc, fbDescLocal);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, fbDescLocal);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.DefineProperty);
            var done = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, done);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse, done);
            EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot add property '", "' to a non-extensible object");
            il.MarkLabel(done);
            il.Emit(OpCodes.Ret);
        }

        il.MarkLabel(afterFieldsPdsStoreLabel);

        // Fallback: Try SetMember(string, object) method for types like $HttpResponse
        var setMemberLocal = il.DeclareLocal(_types.MethodInfo);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldstr, "SetMember");
        il.Emit(OpCodes.Ldc_I4, (int)(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public));
        il.Emit(OpCodes.Call, inputs.SafeGetMethod);
        il.Emit(OpCodes.Stloc, setMemberLocal);

        il.Emit(OpCodes.Ldloc, setMemberLocal);
        il.Emit(OpCodes.Brfalse, endLabel);

        // Call SetMember(name, value): methodInfo.Invoke(obj, new object[] { name, value })
        il.Emit(OpCodes.Ldloc, setMemberLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_1); // name
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldarg_2); // value
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodInfo, "Invoke", _types.Object, _types.ObjectArray));
        il.Emit(OpCodes.Pop);

        il.MarkLabel(endLabel);
        il.Emit(OpCodes.Ret);
    }
    private void DeclareObjectWriteProperty(TypeBuilder typeBuilder, EmittedObjectWriteRuntime objectWrite)
    {
        objectWrite.Property = typeBuilder.DefineMethod(
            "SetProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object, _types.String, _types.Object]);
        objectWrite.PropertyStrict = typeBuilder.DefineMethod(
            "SetPropertyStrict",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object, _types.String, _types.Object, _types.Boolean]);
    }

    private void EmitTypedArrayPropertySet(ILGenerator il, EmittedTypedArrayRuntime typedArrays,
        EmittedReflectAssignment? assignment, EmittedErrorRuntime errors, bool forwardStrict)
    {
        if (typedArrays.Implementation is not { } arrays || assignment is null) return;
        var notTypedArray = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, arrays.BaseType);
        il.Emit(OpCodes.Brfalse, notTypedArray);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, assignment.Set);
        if (forwardStrict)
        {
            var accepted = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, accepted);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse, accepted);
            EmitThrowTypeErrorWithName(il, errors, "Cannot assign to property '", "'");
            il.MarkLabel(accepted);
        }
        else il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notTypedArray);
    }

    private void EmitSetProperty(EmittedObjectWriteRuntime objectWrite, SetPropertyInputs inputs)
    {
        // Signature forward-declared by DefineRuntimeClassPhase1.
        var method = (MethodBuilder)objectWrite.Property;

        var il = method.GetILGenerator();
        var nullLabel = il.DefineLabel();
        var dictLabel = il.DefineLabel();
        var tsObjectLabel = il.DefineLabel();
        var listSetNamedProperty = il.DefineLabel();

        // null check
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, nullLabel);

        EmitGlobalThisSetRedirect(
            il,
            new GlobalThisSetRedirectInputs(inputs.GlobalThisSetProperty, inputs.GlobalThisSingletonField)
        );

        // Proxy dispatch is omitted entirely from assemblies that do not use
        // Proxy. Its receiver-aware ordinary-set helper is feature-gated too.
        if (inputs.ProxySelected)
        {
            var notProxyLabel = il.DefineLabel();
            EmitProxySetPropertyCheck(
                il,
                new ProxySetPropertyCheckInputs(
                    inputs.InvokeMethodUnwrapped,
                    inputs.ObjectDescriptors,
                    inputs.ObjectRead,
                    inputs.ReflectAssignment,
                    NativeProxyRejection: inputs.NativeProxyRejection
                ),
                () => il.Emit(OpCodes.Ldarg_0),
                () => il.Emit(OpCodes.Ldarg_1),
                () => il.Emit(OpCodes.Ldarg_2),
                notProxyLabel
            );
            il.MarkLabel(notProxyLabel);
        }

        EmitTypedArrayPropertySet(il, inputs.TypedArrays, inputs.ReflectAssignment, inputs.Errors, forwardStrict: false);

        // OrdinarySetWithOwnDescriptor consults an inherited descriptor before
        // creating a new own property. This shared check covers intrinsic CLR
        // carriers (boxed primitives, Date, and bound functions) whose own
        // storage branches otherwise created a shadow even for a getter-only
        // inherited accessor.
        EmitSloppyClassInstanceSetGuard(il, inputs);
        var inheritedSetContinueLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectOwnProperties.HasOwnProperty);
        il.Emit(OpCodes.Brtrue, inheritedSetContinueLabel);
        var inheritedSetPrototypeLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, inheritedSetPrototypeLocal);
        var inheritedSetPrototypeLoop = il.DefineLabel();
        var inheritedSetNextPrototype = il.DefineLabel();
        var inheritedSetCanonicalDescriptor = il.DefineLabel();
        il.MarkLabel(inheritedSetPrototypeLoop);
        il.Emit(OpCodes.Ldloc, inheritedSetPrototypeLocal);
        il.Emit(OpCodes.Brfalse, inheritedSetContinueLabel);
        // An inherited Proxy supplies [[Set]] itself; dispatch before probing
        // the emitted descriptor store so its trap observes the original
        // receiver (the object on which assignment began).
        if (inputs.ProxySelected)
        {
            var inheritedProxyLabel = il.DefineLabel();
            var inheritedNotProxyLabel = il.DefineLabel();
            EmitProxyTypeCheck(
                il, () => il.Emit(OpCodes.Ldloc, inheritedSetPrototypeLocal),
                inheritedProxyLabel, inheritedNotProxyLabel);
            il.MarkLabel(inheritedProxyLabel);
            EmitProxySetCompiledCall(
                il, new ProxySetCallInputs(inputs.ReflectAssignment!.Set, inputs.ObjectDescriptors.GetOwnPropertyDescriptor, inputs.ObjectRead.Property, inputs.InvokeMethodUnwrapped, NativeProxyRejection: inputs.NativeProxyRejection),
                () => il.Emit(OpCodes.Ldloc, inheritedSetPrototypeLocal),
                () => il.Emit(OpCodes.Ldarg_1),
                () => il.Emit(OpCodes.Ldarg_2),
                () => il.Emit(OpCodes.Ldarg_0));
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(inheritedNotProxyLabel);
        }
        // Normalize descriptors so object-literal accessor tables and PDS
        // descriptors participate in the same inherited [[Set]] operation.
        EmitInheritedTypedArrayIndexSetGuard(il, inputs.TypedArrays, inheritedSetPrototypeLocal,
            () => il.Emit(OpCodes.Ldarg_1));
        var inheritedSetDescriptorLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, inheritedSetPrototypeLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Stloc, inheritedSetDescriptorLocal);
        il.Emit(OpCodes.Ldloc, inheritedSetDescriptorLocal);
        il.Emit(OpCodes.Brfalse, inheritedSetCanonicalDescriptor);
        il.Emit(OpCodes.Ldloc, inheritedSetDescriptorLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, inheritedSetCanonicalDescriptor);
        var inheritedSetDataLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, inheritedSetDescriptorLocal);
        il.Emit(OpCodes.Ldstr, "set");
        il.Emit(OpCodes.Call, inputs.ObjectOwnProperties.HasOwnProperty);
        il.Emit(OpCodes.Brfalse, inheritedSetDataLabel);
        var inheritedSetterLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, inheritedSetDescriptorLocal);
        il.Emit(OpCodes.Ldstr, "set");
        il.Emit(OpCodes.Call, inputs.ObjectRead.Property);
        il.Emit(OpCodes.Stloc, inheritedSetterLocal);
        il.Emit(OpCodes.Ldloc, inheritedSetterLocal);
        il.Emit(OpCodes.Brfalse, nullLabel);
        il.Emit(OpCodes.Ldloc, inheritedSetterLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, nullLabel);
        EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, inheritedSetterLocal);
        il.MarkLabel(inheritedSetDataLabel);
        // Constructor fallback descriptors treat reflected static values as
        // built-in constants. User class statics still shadow on assignment;
        // only an explicit descriptor can make those inherited fields readonly.
        var inheritedSetOrdinaryDataLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, inheritedSetPrototypeLocal);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Brfalse, inheritedSetOrdinaryDataLabel);
        il.Emit(OpCodes.Ldloc, inheritedSetPrototypeLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Brfalse, inheritedSetContinueLabel);
        il.MarkLabel(inheritedSetOrdinaryDataLabel);
        il.Emit(OpCodes.Ldloc, inheritedSetDescriptorLocal);
        il.Emit(OpCodes.Ldstr, "writable");
        il.Emit(OpCodes.Call, inputs.ObjectRead.Property);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Brfalse, nullLabel);
        il.Emit(OpCodes.Br, inheritedSetContinueLabel);

        il.MarkLabel(inheritedSetCanonicalDescriptor);
        // A constructed CLR base still denotes the source constructor's static
        // accessors. Exact descriptors and deletions take precedence over that
        // canonical source fallback; the assignment receiver remains arg0.
        var inheritedConstructor = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldloc, inheritedSetPrototypeLocal);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Stloc, inheritedConstructor);
        il.Emit(OpCodes.Ldloc, inheritedConstructor);
        il.Emit(OpCodes.Brfalse, inheritedSetNextPrototype);
        il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, inheritedConstructor);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Brfalse, inheritedSetNextPrototype);
        il.Emit(OpCodes.Ldloc, inheritedConstructor);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
        il.Emit(OpCodes.Brtrue, inheritedSetNextPrototype);
        var canonicalConstructor = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldloc, inheritedConstructor);
        il.Emit(OpCodes.Call, inputs.SymbolAccessors.RegistryKey);
        il.Emit(OpCodes.Stloc, canonicalConstructor);
        il.Emit(OpCodes.Ldloc, canonicalConstructor);
        il.Emit(OpCodes.Ldloc, inheritedConstructor);
        il.Emit(OpCodes.Beq, inheritedSetNextPrototype);
        var canonicalDescriptor = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        il.Emit(OpCodes.Ldloc, canonicalConstructor);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, canonicalDescriptor);
        il.Emit(OpCodes.Ldloc, canonicalDescriptor);
        il.Emit(OpCodes.Brfalse, inheritedSetNextPrototype);
        var canonicalSetter = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, canonicalDescriptor);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorSetter.GetGetMethod()!);
        il.Emit(OpCodes.Stloc, canonicalSetter);
        var canonicalWithoutSetter = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, canonicalSetter);
        il.Emit(OpCodes.Brfalse, canonicalWithoutSetter);
        il.Emit(OpCodes.Ldloc, canonicalSetter);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, nullLabel);
        EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, canonicalSetter);
        il.MarkLabel(canonicalWithoutSetter);
        il.Emit(OpCodes.Ldloc, canonicalDescriptor);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, nullLabel);
        il.Emit(OpCodes.Ldloc, canonicalDescriptor);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, nullLabel);
        il.Emit(OpCodes.Ldloc, canonicalConstructor);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
        il.Emit(OpCodes.Brtrue, nullLabel);
        il.Emit(OpCodes.Br, inheritedSetContinueLabel);
        il.MarkLabel(inheritedSetNextPrototype);
        il.Emit(OpCodes.Ldloc, inheritedSetPrototypeLocal);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, inheritedSetPrototypeLocal);
        il.Emit(OpCodes.Br, inheritedSetPrototypeLoop);
        il.MarkLabel(inheritedSetContinueLabel);

        EmitNamespaceSetBranch(il, inputs.Namespaces);

        // $Object (with setter support) - call obj.SetProperty(name, value)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Brtrue, tsObjectLabel);

        // $Array — special-case `arr.length = N` (route through $Array.SetLength
        // so truncation/extension uses the sparse-aware path). Other named-
        // property writes on arrays are silently ignored; ECMA-262 §22.1.5
        // permits them but most emitters don't preserve them and the spec
        // compiler tests don't exercise that corner. Must come BEFORE the
        // Dictionary check (since $Array inherits List<object?> which is
        // neither), and BEFORE SetFieldsProperty fallthrough.
        var tsArraySetPropLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Brtrue, tsArraySetPropLabel);

        // Dictionary
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, dictLabel);

        // $TSFunction — JS functions are objects and support arbitrary property assignment
        // (`fn.x = 42`, `lodash.chunk = function(...){}`). Store as a data descriptor in
        // $PropertyDescriptorStore; GetFunctionMethod's fallback path reads it back. Without
        // this, the assignment would fall through to SetFieldsProperty which is a
        // class-instance path that doesn't match $TSFunction.
        var tsFunctionSetLabel = il.DefineLabel();
        var iteratorSet = il.DefineLabel();
        var notIteratorSet = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.IEnumerator);
        il.Emit(OpCodes.Brtrue, iteratorSet);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.MakeGenericType(typeof(IAsyncEnumerator<>), _types.Object));
        il.Emit(OpCodes.Brfalse, notIteratorSet);
        il.MarkLabel(iteratorSet);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, objectWrite.PropertyStrict);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notIteratorSet);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ClassDefinitions.Type);
        il.Emit(OpCodes.Brtrue, tsFunctionSetLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.TSFunctionType);
        il.Emit(OpCodes.Brtrue, tsFunctionSetLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.BoundTSFunctionType);
        il.Emit(OpCodes.Brtrue, tsFunctionSetLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.BoundAnyFunctionType);
        il.Emit(OpCodes.Brtrue, tsFunctionSetLabel);

        // $CJSModule — `module.exports = X` (or any aliased write) goes through here.
        // Only emit when UsesCjsRequire is on (matching the type emission gate).
        var cjsModuleSetLabel = il.DefineLabel();
        if (inputs.CommonJs is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.CommonJs!.Type);
            il.Emit(OpCodes.Brtrue, cjsModuleSetLabel);
        }

        // $RegExp — `r.lastIndex = value` stores the raw JS value. ToLength is
        // deferred until RegExpBuiltinExec observes it.
        var tsRegExpSetLabel = il.DefineLabel();
        if (inputs.RegExps.Implementation is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.RegExps.RequireImplementation().Type);
            il.Emit(OpCodes.Brtrue, tsRegExpSetLabel);
        }

        // System.Type (class reference used as value, e.g. `Scalar.PLAIN = 'x'`). JS allows
        // arbitrary static property assignment on classes; we store them in PropertyDescriptorStore.
        var typeSetLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Brtrue, typeSetLabel);

        // List<object?> — raw arrays from `[...]` literal / Array.prototype.concat
        // / etc. accept arbitrary named property assignment per ECMA-262 §23.1.5
        // [[DefineOwnProperty]]. Numeric indices are handled via SetIndex; only
        // string keys land here. Store named-non-numeric writes in PDS as data
        // descriptors so GetProperty / hasOwn / gOPD round-trip. Pre-fix these
        // fell to SetFieldsProperty which silently dropped them.
        var listSetPropLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brtrue, listSetPropLabel);

        // Not a dict or $Object or $TSFunction or $CJSModule or Type - try SetFieldsProperty for class instances
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, objectWrite.FieldsProperty);
        il.Emit(OpCodes.Ret);

        // List<object?> handler: same shape as $TSArray's non-length path.
        il.MarkLabel(listSetPropLabel);
        {
            // Only legacy List arrays use a special length slot.
            var listSetIsLengthLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.ArgumentsType);
            il.Emit(OpCodes.Brtrue, listSetNamedProperty);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "length");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brtrue, listSetIsLengthLabel);
            il.MarkLabel(listSetNamedProperty);
            // Accessor descriptors keep their setter semantics on List-backed
            // arrays/arguments. A present setter handles the write; getter-only
            // descriptors fall through to the non-writable no-op below.
            var listSetPdsSetterLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, listSetPdsSetterLocal);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
            var listSetNoPdsSetterLabel = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, listSetNoPdsSetterLabel);
            EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, listSetPdsSetterLocal);
            il.MarkLabel(listSetNoPdsSetterLabel);
            // Freezing restricts data writes, while existing setters still run.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
            il.Emit(OpCodes.Brtrue, listSetIsLengthLabel);
            // Existing-descriptor writable=false guard.
            var listSetExistingDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, listSetExistingDescLocal);
            var listSetDefineNewLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, listSetExistingDescLocal);
            il.Emit(OpCodes.Brfalse, listSetDefineNewLabel);
            il.Emit(OpCodes.Ldloc, listSetExistingDescLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
            var listSetUpdateExistingLabel = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, listSetUpdateExistingLabel);
            il.Emit(OpCodes.Ret);
            // Ordinary Set updates only [[Value]] on an existing writable data
            // descriptor; enumerable/configurable/writable remain unchanged.
            il.MarkLabel(listSetUpdateExistingLabel);
            il.Emit(OpCodes.Ldloc, listSetExistingDescLocal);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(listSetDefineNewLabel);
            // A new named property gets the ordinary assignment defaults.
            EmitDefineDataDescriptorFromValue(il, inputs.DescriptorStorage);
            il.MarkLabel(listSetIsLengthLabel);
            il.Emit(OpCodes.Ret);
        }

        // $RegExp handler: store `r.lastIndex = value` without coercion.
        // Other property writes fall through to
        // SetFieldsProperty so user data-property assignments
        // (`Object.defineProperty(r, 'foo', {writable:true}); r.foo = ...`)
        // still hit the user-property bag.
        if (inputs.RegExps.Implementation is not null)
        {
            il.MarkLabel(tsRegExpSetLabel);

            // PDS-first: if user installed an accessor descriptor with a
            // setter, invoke it. If a data descriptor with writable=false
            // is present, silently swallow (non-strict; strict-mode is
            // handled by the strict variant). Mirrors the GET-side fix
            // for spec-aligned override semantics on $RegExp instances.
            var setNoPdsLabel = il.DefineLabel();
            var setPdsDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, setPdsDescLocal);
            il.Emit(OpCodes.Ldloc, setPdsDescLocal);
            il.Emit(OpCodes.Brfalse, setNoPdsLabel);

            // Accessor setter? Setter slot non-null → InvokeWithThis(rx, value).
            var setNoAccessorLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, setPdsDescLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorSetter.GetGetMethod()!);
            var setterValueLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Stloc, setterValueLocal);
            il.Emit(OpCodes.Ldloc, setterValueLocal);
            il.Emit(OpCodes.Brfalse, setNoAccessorLabel);
            var setterFnLocal = il.DeclareLocal(inputs.TSFunctionType);
            il.Emit(OpCodes.Ldloc, setterValueLocal);
            il.Emit(OpCodes.Isinst, inputs.TSFunctionType);
            il.Emit(OpCodes.Stloc, setterFnLocal);
            il.Emit(OpCodes.Ldloc, setterFnLocal);
            il.Emit(OpCodes.Brfalse, setNoAccessorLabel);
            il.Emit(OpCodes.Ldloc, setterFnLocal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Callvirt, inputs.TSFunctionInvokeWithThis);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(setNoAccessorLabel);

            // No setter slot — check getter. If getter present (accessor
            // descriptor), this is getter-only → silently no-op (non-strict).
            var setSilentlyIgnoreLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, setPdsDescLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorGetter.GetGetMethod()!);
            il.Emit(OpCodes.Brtrue, setSilentlyIgnoreLabel);
            // No getter and no setter → data descriptor. Honor writable bit.
            il.Emit(OpCodes.Ldloc, setPdsDescLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
            il.Emit(OpCodes.Brfalse, setSilentlyIgnoreLabel);
            il.Emit(OpCodes.Ldloc, setPdsDescLocal);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(setSilentlyIgnoreLabel);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(setNoPdsLabel);

            var notLastIndexLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "lastIndex");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notLastIndexLabel);

            // ECMA-262: lastIndex is an ordinary writable data property — store
            // the assigned value as-is (ToLength is deferred to RegExpBuiltinExec).
            // Only a plain number can use the typed slot without changing an
            // observable read. Strings, booleans, undefined, and objects stay
            // boxed so `r.lastIndex` returns the assigned value until exec
            // performs ToLength and global/sticky write-back stores a number.
            // NB: JS `null` ToLengths to 0 — it must take the primitive path, not
            // the box (a boxed C# null is indistinguishable from "no box").
            var numericSetLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Brfalse, numericSetLabel);                 // null
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Isinst, _types.Double);
            il.Emit(OpCodes.Brtrue, numericSetLabel);
            // non-number → rx._lastIndexBoxed = value (defer ToLength/valueOf to exec)
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.RegExps.RequireImplementation().Type);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stfld, inputs.RegExps.RequireImplementation().BoxedLastIndexField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(numericSetLabel);
            // primitive: rx._lastIndex = ToLength(value); rx._lastIndexBoxed = null
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.RegExps.RequireImplementation().Type);
            il.Emit(OpCodes.Ldarg_2);
            EmitToLengthBoxed(il, inputs.UndefinedType);
            il.Emit(OpCodes.Callvirt, inputs.RegExps.RequireImplementation().LastIndexSetter);  // also clears boxed
            il.Emit(OpCodes.Ret);

            il.MarkLabel(notLastIndexLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, objectWrite.FieldsProperty);
            il.Emit(OpCodes.Ret);
        }

        // System.Type handler: store as data descriptor in PropertyDescriptorStore.
        // Read path (EmitGetProperty) looks it up before falling through to .NET member
        // resolution, so writes become visible as reads.
        il.MarkLabel(typeSetLabel);
        {
            // Source constructor writes share one descriptor lookup in both
            // language modes. The strictness argument only controls whether a
            // rejected write throws; native constructor handling stays below.
            var nativeConstructor = il.DefineLabel();
            il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, _types.Type);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
            il.Emit(OpCodes.Brfalse, nativeConstructor);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, objectWrite.PropertyStrict);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(nativeConstructor);

            var notNativeMetadata = il.DefineLabel();
            var nativeMetadata = il.DefineLabel();
            foreach (var key in new[] { "name", "length" })
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldstr, key);
                il.Emit(OpCodes.Call, _types.StringOpEquality);
                il.Emit(OpCodes.Brtrue, nativeMetadata);
            }
            il.Emit(OpCodes.Br, notNativeMetadata);
            il.MarkLabel(nativeMetadata);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Call, objectWrite.PropertyStrict);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notNativeMetadata);

            // Per ECMA-262 §17, constructor static "prototype"/"name"/"length"
            // are non-writable; non-strict writes silently no-op. Same for
            // Number constants (MAX_VALUE etc.) which are W:F,E:F,C:F.
            var typeSetSkipLabel = il.DefineLabel();
            void EmitTypeSetSkipName(string n)
            {
                var notNameLabel = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldstr, n);
                il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
                il.Emit(OpCodes.Brfalse, notNameLabel);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(notNameLabel);
            }
            EmitTypeSetSkipName("prototype");
            EmitTypeSetSkipName("name");
            EmitTypeSetSkipName("length");
            // Number constants — non-writable on the Number constructor.
            var notNumberTypeForSetLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.Double);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle")!);
            il.Emit(OpCodes.Bne_Un, notNumberTypeForSetLabel);
            EmitTypeSetSkipName("MAX_VALUE");
            EmitTypeSetSkipName("MIN_VALUE");
            EmitTypeSetSkipName("NaN");
            EmitTypeSetSkipName("POSITIVE_INFINITY");
            EmitTypeSetSkipName("NEGATIVE_INFINITY");
            EmitTypeSetSkipName("MAX_SAFE_INTEGER");
            EmitTypeSetSkipName("MIN_SAFE_INTEGER");
            EmitTypeSetSkipName("EPSILON");
            il.MarkLabel(notNumberTypeForSetLabel);

            // Updating a previously defined static property preserves its
            // attributes. A missing property created by assignment gets the
            // ordinary assignment defaults; a synthesized built-in static is
            // likewise writable/configurable and non-enumerable.
            var existingTypeDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, existingTypeDescriptorLocal);
            var newTypeDescriptorLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, existingTypeDescriptorLocal);
            il.Emit(OpCodes.Brfalse, newTypeDescriptorLabel);
            // Computed static accessors now live in the descriptor store;
            // invoke their current setter before applying data-slot writability.
            var existingTypeSetter = il.DeclareLocal(_types.Object);
            var existingTypeData = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, existingTypeDescriptorLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorSetter.GetGetMethod()!);
            il.Emit(OpCodes.Stloc, existingTypeSetter);
            il.Emit(OpCodes.Ldloc, existingTypeSetter);
            il.Emit(OpCodes.Brfalse, existingTypeData);
            il.Emit(OpCodes.Ldloc, existingTypeSetter);
            il.Emit(OpCodes.Isinst, inputs.UndefinedType);
            il.Emit(OpCodes.Brtrue, typeSetSkipLabel);
            EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, existingTypeSetter);
            il.MarkLabel(existingTypeData);
            il.Emit(OpCodes.Ldloc, existingTypeDescriptorLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorGetter.GetGetMethod()!);
            il.Emit(OpCodes.Brtrue, typeSetSkipLabel);
            il.Emit(OpCodes.Ldloc, existingTypeDescriptorLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
            il.Emit(OpCodes.Brfalse, typeSetSkipLabel);
            il.Emit(OpCodes.Ldloc, existingTypeDescriptorLocal);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(newTypeDescriptorLabel);
            EmitRejectInheritedStaticDataWrite(il, inputs.DescriptorStorage, inputs.IHasFieldsInterface, inputs.Errors, strict: false, inputs.SourceOwners);
            var noComputedSetter = il.DefineLabel();
            var computedSetter = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.SymbolAccessors.FindSetter);
            il.Emit(OpCodes.Stloc, computedSetter);
            il.Emit(OpCodes.Ldloc, computedSetter);
            il.Emit(OpCodes.Brfalse, noComputedSetter);
            il.Emit(OpCodes.Ldloc, computedSetter);
            il.Emit(OpCodes.Castclass, _types.MethodBase);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodBase, "Invoke", _types.Object, _types.ObjectArray));
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(noComputedSetter);
            // A registered getter without a setter rejects ordinary assignment,
            // just like other getter-only properties; do not create a shadow.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.SymbolAccessors.FindGetter);
            il.Emit(OpCodes.Brtrue, typeSetSkipLabel);
            // A user class's own static field is shared with direct CLR loads.
            // Update that storage instead of creating an alias-only descriptor shadow.
            var noOwnUserField = il.DefineLabel();
            var originalOwner = il.DeclareLocal(_types.Type);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, _types.Type);
            il.Emit(OpCodes.Stloc, originalOwner);
            il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Ldloc, originalOwner);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
            il.Emit(OpCodes.Brfalse, noOwnUserField);
            il.Emit(OpCodes.Ldloc, originalOwner);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
            il.Emit(OpCodes.Brtrue, noOwnUserField);
            var fieldOwner = EmitStaticMemberLookupOwner(il, originalOwner, inputs.IHasFieldsInterface, inputs.SourceOwners);
            var ownField = il.DeclareLocal(typeof(FieldInfo));
            il.Emit(OpCodes.Ldloc, fieldOwner);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, (int)(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly));
            EmitStaticFieldLookup(il);
            il.Emit(OpCodes.Stloc, ownField);
            il.Emit(OpCodes.Ldloc, ownField);
            il.Emit(OpCodes.Brfalse, noOwnUserField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
            il.Emit(OpCodes.Brtrue, typeSetSkipLabel);
            il.Emit(OpCodes.Ldloc, ownField);
            il.Emit(OpCodes.Callvirt, _types.GetProperty(typeof(FieldInfo), "IsInitOnly")!.GetGetMethod()!);
            il.Emit(OpCodes.Brtrue, typeSetSkipLabel);
            il.Emit(OpCodes.Ldloc, ownField);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(typeof(FieldInfo), "SetValue", _types.Object, _types.Object));
            il.Emit(OpCodes.Ret);
            il.MarkLabel(noOwnUserField);
            var newTypeDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            var newTypeEnumerableLocal = il.DeclareLocal(_types.Boolean);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, newTypeEnumerableLocal);
            var ordinaryTypeAssignmentLabel = il.DefineLabel();
            // A deleted virtual builtin has no attributes left to preserve.
            // Assignment recreates ordinary enumerable data instead.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
            il.Emit(OpCodes.Brtrue, ordinaryTypeAssignmentLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, _types.Type);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.LookupBuiltInStaticMember);
            il.Emit(OpCodes.Brfalse, ordinaryTypeAssignmentLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc, newTypeEnumerableLocal);
            il.MarkLabel(ordinaryTypeAssignmentLabel);
            il.Emit(OpCodes.Newobj, inputs.DescriptorStorage.DescriptorConstructor);
            il.Emit(OpCodes.Stloc, newTypeDescriptorLocal);
            il.Emit(OpCodes.Ldloc, newTypeDescriptorLocal);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
            il.Emit(OpCodes.Ldloc, newTypeDescriptorLocal);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetSetMethod()!);
            il.Emit(OpCodes.Ldloc, newTypeDescriptorLocal);
            il.Emit(OpCodes.Ldloc, newTypeEnumerableLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorEnumerable.GetSetMethod()!);
            il.Emit(OpCodes.Ldloc, newTypeDescriptorLocal);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorConfigurable.GetSetMethod()!);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, newTypeDescriptorLocal);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.DefineProperty);
            il.Emit(OpCodes.Pop);
            il.MarkLabel(typeSetSkipLabel);
            il.Emit(OpCodes.Ret);
        }

        // $CJSModule handler — only "exports" is writable; others are no-ops (spec behavior).
        if (inputs.CommonJs is not null)
        {
            il.MarkLabel(cjsModuleSetLabel);
            EmitCjsModuleExportsSetBranch(il, inputs.CommonJs!);
        }

        // $Array handler — `arr.length = N` routes through SetLength. Any
        // other name falls off into the normal silent-ignore (JS permits
        // arbitrary named writes on arrays but we don't persist them).
        // ECMA-262 23.1.4.1 [[DefineOwnProperty]] for "length": if
        //   ToNumber(value) !== ToUint32(value)
        // (i.e. value is not a non-negative integer ≤ 2^32 - 1), throw
        // RangeError. Pre-fix Convert.ToInt64 rounded `1.5 → 2` silently.
        il.MarkLabel(tsArraySetPropLabel);
        {
            var notLengthLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "length");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notLengthLabel);

            // A writable:false array-length descriptor blocks assignment.
            // In sloppy code the failed Set is silent.
            var lengthWritableLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldstr, "length");
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsWritable);
            il.Emit(OpCodes.Brtrue, lengthWritableLabel);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(lengthWritableLabel);

            EmitArrayLengthAssignment(il, inputs.ArrayStorage, inputs.DescriptorStorage,
                inputs.NumericCoercion.ToNumber, inputs.Errors);

            il.MarkLabel(notLengthLabel);
            // Other named writes on arrays go to PDS as data descriptors.
            // ECMA-262 23.1.5: arrays are exotic objects but accept arbitrary
            // named property assignment via [[DefineOwnProperty]]. Test262
            // patterns like `var arr = []; arr.foo = ...; arr.foo()` rely on
            // this. GetFieldsProperty's PDS-data-descriptor arm reads it back.
            // Pre-fix unconditionally overwrote — Object.freeze(arr) didn't
            // block `arr.foo = "x"` because the existing PDS descriptor's
            // writable bit (false post-freeze via AND-mask) was ignored.
            {
                // Honor frozen state: if Object.isFrozen(arr), silently no-op
                // (non-strict). Strict callers use SetPropertyStrict which
                // can throw.
                var arrFrozenLabel = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
                il.Emit(OpCodes.Brfalse, arrFrozenLabel);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(arrFrozenLabel);

                // A named accessor installed through defineProperty retains
                // its setter. Invoke it with the array as `this` before the
                // data-descriptor writable check.
                var arrPdsSetterLocal = il.DeclareLocal(_types.Object);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldloca, arrPdsSetterLocal);
                il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
                var arrNoPdsSetterLabel = il.DefineLabel();
                il.Emit(OpCodes.Brfalse, arrNoPdsSetterLabel);
                EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, arrPdsSetterLocal);
                il.MarkLabel(arrNoPdsSetterLabel);

                // Honor existing-descriptor writable=false: if there's a PDS
                // data descriptor for this key with writable=false, silently
                // no-op. Accessor descriptors fall through (defining a value
                // over an accessor is handled by PDSDefineProperty).
                var arrDefineNewLabel = il.DefineLabel();
                var arrExistingDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
                il.Emit(OpCodes.Stloc, arrExistingDescLocal);
                il.Emit(OpCodes.Ldloc, arrExistingDescLocal);
                il.Emit(OpCodes.Brfalse, arrDefineNewLabel);
                // Has descriptor; check writable.
                il.Emit(OpCodes.Ldloc, arrExistingDescLocal);
                il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
                var arrUpdateExistingLabel = il.DefineLabel();
                il.Emit(OpCodes.Brtrue, arrUpdateExistingLabel);
                // Not writable — silent no-op.
                il.Emit(OpCodes.Ret);
                // Preserve descriptor attributes on an ordinary value update.
                il.MarkLabel(arrUpdateExistingLabel);
                il.Emit(OpCodes.Ldloc, arrExistingDescLocal);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(arrDefineNewLabel);

                EmitDefineDataDescriptorFromValue(il, inputs.DescriptorStorage);
            }
            il.Emit(OpCodes.Ret);
        }

        // $TSFunction handler: ECMA-262 §10.1.9 [[Set]] honors non-extensibility for new
        // properties. Gate via PDSCanAddProperty so `Object.preventExtensions(fn); fn.x = v`
        // silently no-ops (non-strict). Existing PDS entries still update.
        il.MarkLabel(tsFunctionSetLabel);
        {
            // Existing function properties retain their descriptor shape.
            // The previous unconditional DefineDataDescriptor replaced
            // non-writable/accessor descriptors with a fresh W/E/C=true data
            // descriptor on ordinary assignment.
            var tsFnSetterLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, tsFnSetterLocal);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
            var tsFnNoSetterLabel = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, tsFnNoSetterLabel);
            EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, tsFnSetterLocal);
            il.MarkLabel(tsFnNoSetterLabel);

            // Freezing changes every data property's effective [[Writable]]
            // to false without mutating the stable stored descriptor. Accessor
            // setters were handled above and remain callable after freeze.
            var tsFnNotFrozenLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
            il.Emit(OpCodes.Brfalse, tsFnNotFrozenLabel);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(tsFnNotFrozenLabel);

            var tsFnExistingDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, tsFnExistingDescLocal);
            var tsFnDefineNewLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, tsFnExistingDescLocal);
            il.Emit(OpCodes.Brfalse, tsFnDefineNewLabel);
            il.Emit(OpCodes.Ldloc, tsFnExistingDescLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
            var tsFnUpdateExistingLabel = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, tsFnUpdateExistingLabel);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(tsFnUpdateExistingLabel);
            il.Emit(OpCodes.Ldloc, tsFnExistingDescLocal);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(tsFnDefineNewLabel);
            EmitIntrinsicFunctionPrototypeAssignment(il, inputs.DescriptorStorage, inputs.ObjectDescriptors, inputs.UndefinedType);
            // Function `name` and `length` are intrinsic own data properties with
            // [[Writable]] false. It is synthesized by Get/descriptor helpers
            // rather than stored in PDS, so an absent PDS entry must not be
            // mistaken for permission to create a writable shadow. Deletion
            // removes that authority; the inherited walk above then decides.
            var tsFnIntrinsicMetadataAbsentLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
            il.Emit(OpCodes.Brtrue, tsFnIntrinsicMetadataAbsentLabel);
            var tsFnNotIntrinsicLengthLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "length");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, tsFnNotIntrinsicLengthLabel);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(tsFnNotIntrinsicLengthLabel);
            var tsFnNotIntrinsicNameLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "name");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, tsFnNotIntrinsicNameLabel);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(tsFnNotIntrinsicNameLabel);
            il.MarkLabel(tsFnIntrinsicMetadataAbsentLabel);
            var tsFnDoSetLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
            il.Emit(OpCodes.Brtrue, tsFnDoSetLabel);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(tsFnDoSetLabel);

            EmitDefineDataDescriptorFromValue(il, inputs.DescriptorStorage);
            il.Emit(OpCodes.Ret);
        }

        // $Object handler. First check PDS for a setter accessor descriptor
        // (defineProperty-installed). If present, invoke it (passing $TSObject
        // as `this`) — TSObject.SetProperty doesn't know about PDS-stored
        // setters. Otherwise delegate to TSObject.SetProperty for the dict /
        // _getters / _setters fast path.
        il.MarkLabel(tsObjectLabel);
        {
            var tsObjPdsSetterLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, tsObjPdsSetterLocal);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
            var tsObjNoPdsSetterLabel = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, tsObjNoPdsSetterLabel);
            // Invoke PDS setter.
            EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, tsObjPdsSetterLocal);
            il.MarkLabel(tsObjNoPdsSetterLabel);

            // A $Object's dictionary fast path must still honor an own PDS
            // data descriptor. Boxed String exotic indices/length and
            // Object.defineProperty-created read-only slots live in PDS even
            // though TSObject.SetProperty itself only sees the dictionary.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsWritable);
            il.Emit(OpCodes.Brfalse, nullLabel);

            // Keep a writable PDS data descriptor synchronized with the
            // $Object dictionary. Descriptor-aware reads (including gOPD and
            // GetProperty's PDS-first path) otherwise keep observing the old
            // value after an ordinary assignment even though the backing
            // dictionary was updated.
            var tsObjDescriptorLocal = il.DeclareLocal(
                inputs.DescriptorStorage.DescriptorType);
            var tsObjRawStoreLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, tsObjDescriptorLocal);
            il.Emit(OpCodes.Ldloc, tsObjDescriptorLocal);
            il.Emit(OpCodes.Brfalse, tsObjRawStoreLabel);
            il.Emit(OpCodes.Ldloc, tsObjDescriptorLocal);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt,
                inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
            il.MarkLabel(tsObjRawStoreLabel);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.ObjectStorage.SetProperty);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(dictLabel);

        // $AbortSignal dict surface (#985): `signal.onabort = cb` on a dynamically-
        // typed (`any`) signal receiver. The typed path intercepts at compile time
        // (AbortSignalEmitter.TryEmitPropertySet); an `any` receiver lands here and
        // would otherwise store a plain "onabort" dict key that FireAbortEvent (which
        // reads the internal "_onabort" slot) never sees — so the handler never fired.
        // Signals are identified by their "_reasonSet" internal slot. Gated on
        // UsesAbortController so non-signal programs pay nothing; mirrors the GetProperty
        // signal branch (#224).
        if (inputs.Abort is not null)
        {
            var notSignalOnAbortSet = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "onabort");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notSignalOnAbortSet);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
            il.Emit(OpCodes.Ldstr, "_reasonSet");
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String));
            il.Emit(OpCodes.Brfalse, notSignalOnAbortSet);
            il.Emit(OpCodes.Ldarg_0);  // signal
            il.Emit(OpCodes.Ldarg_2);  // handler
            il.Emit(OpCodes.Call, inputs.Abort!.SignalSetOnAbort);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notSignalOnAbortSet);
        }

        // For dictionaries, check frozen/sealed tables and silently ignore if frozen/sealed
        var sealedCheckLabel = il.DefineLabel();
        var doSetLabel = il.DefineLabel();
        var valueLocal = il.DeclareLocal(_types.Object);

        // Check if frozen: _frozenObjects.TryGetValue(obj, out _).
        // Per ECMA-262, freeze only forbids writes to DATA properties — accessor
        // setters still fire because the descriptor's writable bit doesn't apply
        // to accessors. So when there's a PDS setter for this key, fall through
        // to the doSetLabel path (which invokes it). Pre-fix dropped frozen
        // accessor writes silently — broke test262 15.2.3.9-2-c-{2,3,4}.
        il.Emit(OpCodes.Ldsfld, inputs.ObjectState.FrozenObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
        var frozenNotFoundLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, frozenNotFoundLabel);
        // Frozen — only allow if there's a PDS accessor setter for this key.
        var frozenAccessorSetterLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, frozenAccessorSetterLocal);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
        il.Emit(OpCodes.Brfalse, nullLabel); // No setter, frozen data — silent return
        il.Emit(OpCodes.Br, doSetLabel);     // Has setter — proceed (doSetLabel re-fetches via PDSTryGetSetter)
        il.MarkLabel(frozenNotFoundLabel);

        // Check if sealed and property doesn't exist
        il.Emit(OpCodes.Ldsfld, inputs.ObjectState.SealedObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
        var extensibleCheckLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, extensibleCheckLabel); // Not sealed, check extensibility

        // Object is sealed - check if property exists (dict OR PDS). Pre-fix
        // only checked the backing dict, so an accessor-only own property
        // (defineProperty with get/set + configurable:false) was treated as
        // missing and the write silently dropped — including its setter.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String));
        il.Emit(OpCodes.Brtrue, doSetLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Brfalse, nullLabel); // Property doesn't exist, silently return
        il.Emit(OpCodes.Br, doSetLabel); // Property exists on sealed object, proceed to set

        // Check extensibility via $PropertyDescriptorStore.CanAddProperty - fully standalone, no reflection
        il.MarkLabel(extensibleCheckLabel);
        // Existing dictionary properties remain writable on a merely
        // non-extensible object. PDSCanAddProperty answers whether a NEW key
        // may be created, so bypass it when ordinary backing storage already
        // owns the key (OrdinarySetWithOwnDescriptor step 3.d).
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String));
        il.Emit(OpCodes.Brtrue, doSetLabel);
        il.Emit(OpCodes.Ldarg_0);  // obj
        il.Emit(OpCodes.Ldarg_1);  // name
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
        il.Emit(OpCodes.Brfalse, nullLabel);  // Cannot add property, silently return

        // Actually set the property
        il.MarkLabel(doSetLabel);

        // Check for setter accessor via $PropertyDescriptorStore - fully standalone, no reflection
        var setterLocal = il.DeclareLocal(_types.Object);
        var noSetterLabel = il.DefineLabel();

        // Call PDSTryGetSetter(obj, name, out setter)
        il.Emit(OpCodes.Ldarg_0);  // obj
        il.Emit(OpCodes.Ldarg_1);  // name
        il.Emit(OpCodes.Ldloca, setterLocal);  // out setter
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
        il.Emit(OpCodes.Brfalse, noSetterLabel);

        // Setter was found - invoke it via InvokeMethodValue(obj, setter, [value])
        EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, setterLocal);

        il.MarkLabel(noSetterLabel);

        // Check if property is writable via $PropertyDescriptorStore - fully standalone, no reflection
        il.Emit(OpCodes.Ldarg_0);  // obj
        il.Emit(OpCodes.Ldarg_1);  // name
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsWritable);
        il.Emit(OpCodes.Brfalse, nullLabel);  // Not writable, silently return

        // Dictionary-backed objects may also carry a PDS data descriptor for
        // the same key. Keep both stores synchronized: descriptor-aware reads
        // observe the PDS value, while ordinary reads use the dictionary.
        var dictDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var dictRawStoreLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, dictDescriptorLocal);
        il.Emit(OpCodes.Ldloc, dictDescriptorLocal);
        il.Emit(OpCodes.Brfalse, dictRawStoreLabel);
        il.Emit(OpCodes.Ldloc, dictDescriptorLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);

        il.MarkLabel(dictRawStoreLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "set_Item"));
        il.Emit(OpCodes.Ret);
        objectWrite.MarkPropertyBodyEmitted();
    }
    /// <summary>
    /// Emits inline IL that coerces the boxed-object value at the top of the
    /// stack to int32 via the JS ToLength algorithm: null/undefined/NaN → 0,
    /// false → 0, true → 1, double via truncate (clamped to int32), int via
    /// pass-through, string via TryParse → double-path (or 0 on parse
    /// failure), other types → 0. Used by RegExpBuiltinExec after a raw
    /// <c>lastIndex</c> value has been observed.
    /// </summary>
    private void EmitToLengthBoxed(ILGenerator il, Type undefinedType)
    {
        var localVal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Stloc, localVal);

        var nullLabel = il.DefineLabel();
        var undefinedLabel = il.DefineLabel();
        var doubleLabel = il.DefineLabel();
        var intLabel = il.DefineLabel();
        var boolLabel = il.DefineLabel();
        var stringLabel = il.DefineLabel();
        var doneLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldloc, localVal);
        il.Emit(OpCodes.Brfalse, nullLabel);

        il.Emit(OpCodes.Ldloc, localVal);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, undefinedLabel);

        il.Emit(OpCodes.Ldloc, localVal);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, doubleLabel);

        il.Emit(OpCodes.Ldloc, localVal);
        il.Emit(OpCodes.Isinst, _types.Int32);
        il.Emit(OpCodes.Brtrue, intLabel);

        il.Emit(OpCodes.Ldloc, localVal);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brtrue, boolLabel);

        il.Emit(OpCodes.Ldloc, localVal);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, stringLabel);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(undefinedLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(doubleLabel);
        var dTmp = il.DeclareLocal(_types.Double);
        il.Emit(OpCodes.Ldloc, localVal);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Stloc, dTmp);

        // NaN check: (d == d) is false iff d is NaN.
        var dNonNanLabel = il.DefineLabel();
        var dPositiveLabel = il.DefineLabel();
        var dClampLabel = il.DefineLabel();
        var dInRangeLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, dTmp);
        il.Emit(OpCodes.Ldloc, dTmp);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brtrue, dNonNanLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(dNonNanLabel);
        il.Emit(OpCodes.Ldloc, dTmp);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Bgt, dPositiveLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(dPositiveLabel);
        il.Emit(OpCodes.Ldloc, dTmp);
        il.Emit(OpCodes.Ldc_R8, (double)int.MaxValue);
        il.Emit(OpCodes.Blt, dInRangeLabel);
        il.Emit(OpCodes.Ldc_I4, int.MaxValue);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(dInRangeLabel);
        il.Emit(OpCodes.Ldloc, dTmp);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(intLabel);
        il.Emit(OpCodes.Ldloc, localVal);
        il.Emit(OpCodes.Unbox_Any, _types.Int32);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(boolLabel);
        il.Emit(OpCodes.Ldloc, localVal);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(stringLabel);
        var sTmp = il.DeclareLocal(_types.Double);
        var parseFailLabel = il.DefineLabel();
        var sPosLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, localVal);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Ldc_I4, (int)System.Globalization.NumberStyles.Float);
        il.Emit(OpCodes.Call, _types.GetProperty(typeof(System.Globalization.CultureInfo), "InvariantCulture").GetGetMethod()!);
        il.Emit(OpCodes.Ldloca, sTmp);
        il.Emit(OpCodes.Call, typeof(double).GetMethod("TryParse",
            [_types.String, typeof(System.Globalization.NumberStyles), typeof(IFormatProvider), typeof(double).MakeByRefType()])!);
        il.Emit(OpCodes.Brfalse, parseFailLabel);
        il.Emit(OpCodes.Ldloc, sTmp);
        il.Emit(OpCodes.Ldloc, sTmp);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brfalse, parseFailLabel);
        il.Emit(OpCodes.Ldloc, sTmp);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Bgt, sPosLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(sPosLabel);
        il.Emit(OpCodes.Ldloc, sTmp);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(parseFailLabel);
        il.Emit(OpCodes.Ldc_I4_0);

        il.MarkLabel(doneLabel);
    }
    // A writable inherited data property may create an own shadow. A read-only
    // descriptor must reject that write before either the CLR field bridge or PDS
    // assignment creates the shadow. Existing own properties take precedence.
    private void EmitRejectInheritedStaticDataWrite(
        ILGenerator il, EmittedDescriptorStorageRuntime descriptors, Type fieldsInterface,
        EmittedErrorRuntime errors, bool strict, NativeSourceOwnerCatalog? sourceOwners = null)
    {
        var done = il.DefineLabel();
        var owner = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Stloc, owner);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, descriptors.GetPropertyDescriptor);
        il.Emit(OpCodes.Brtrue, done);
        var fieldOwner = EmitStaticMemberLookupOwner(il, owner, fieldsInterface, sourceOwners);
        il.Emit(OpCodes.Ldloc, fieldOwner);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, (int)(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly));
        EmitStaticFieldLookup(il);
        il.Emit(OpCodes.Brtrue, done);
        var descriptor = il.DeclareLocal(descriptors.DescriptorType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, descriptors.GetStaticShadow);
        il.Emit(OpCodes.Stloc, descriptor);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, descriptors.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, descriptors.DescriptorSetter.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, descriptors.DescriptorWritable.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, done);
        if (strict)
        {
            var silent = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse, silent);
            EmitThrowTypeErrorWithName(il, errors, "Cannot assign to read only property '", "' of class");
            il.MarkLabel(silent);
        }
        il.Emit(OpCodes.Ret);
        il.MarkLabel(done);
    }

    // Constructor expandos use PDS even though their CLR Type carrier has no
    // instance fields interface. Resolve the nearest property before deciding
    // whether assignment updates an own slot or creates a new one. In particular,
    // an inherited setter can run without extending the receiver.
    private void EmitUserConstructorSetStrict(
        ILGenerator il, SetPropertyStrictInputs inputs, Label reflectedField)
    {
        var notUserConstructor = il.DefineLabel();
        var owner = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Stloc, owner);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Brfalse, notUserConstructor);
        il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Brfalse, notUserConstructor);

        var walk = il.DeclareLocal(_types.Type);
        var descriptor = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var setter = il.DeclareLocal(_types.Object);
        var field = il.DeclareLocal(typeof(FieldInfo));
        var loop = il.DefineLabel();
        var next = il.DefineLabel();
        var descriptorReady = il.DefineLabel();
        var probeMembers = il.DefineLabel();
        var create = il.DefineLabel();
        var reject = il.DefineLabel();
        var rejectAdd = il.DefineLabel();
        var overwriteMethod = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Stloc, walk);
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, descriptor);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Brtrue, descriptorReady);

        // Constructed generic ancestors can have an exact expando while their
        // declared accessors live on the source constructor's open identity.
        var notGenericSource = il.DefineLabel();
        il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Brfalse, notGenericSource);
        var sourceOwner = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Call, inputs.SymbolAccessors.RegistryKey);
        il.Emit(OpCodes.Stloc, sourceOwner);
        il.Emit(OpCodes.Ldloc, sourceOwner);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Beq, probeMembers);
        il.Emit(OpCodes.Ldloc, sourceOwner);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, descriptor);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Brtrue, descriptorReady);
        il.Emit(OpCodes.Br, probeMembers);
        il.MarkLabel(notGenericSource);
        il.Emit(OpCodes.Br, next);

        il.MarkLabel(descriptorReady);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorSetter.GetGetMethod()!);
        il.Emit(OpCodes.Stloc, setter);
        var noSetter = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, setter);
        il.Emit(OpCodes.Brfalse, noSetter);
        il.Emit(OpCodes.Ldloc, setter);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, reject);
        EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, setter);
        il.MarkLabel(noSetter);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, reject);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, reject);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
        il.Emit(OpCodes.Brtrue, reject);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Bne_Un, create);
        // Updating a writable own descriptor keeps all of its attributes.
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(probeMembers);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
        il.Emit(OpCodes.Brtrue, next);
        var memberOwner = EmitStaticMemberLookupOwner(il, walk, inputs.IHasFieldsInterface, inputs.SourceOwners);
        const BindingFlags declaredStatic = BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
        il.Emit(OpCodes.Ldloc, memberOwner);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, (int)declaredStatic);
        EmitStaticFieldLookup(il);
        il.Emit(OpCodes.Stloc, field);
        var noField = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, field);
        il.Emit(OpCodes.Brfalse, noField);
        // Preserve the canonical generic/static field storage bridge for an
        // own source field. An inherited field instead creates a guest shadow.
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Beq, reflectedField);
        il.Emit(OpCodes.Ldloc, field);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(typeof(FieldInfo), "IsInitOnly").GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, reject);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
        il.Emit(OpCodes.Brtrue, reject);
        il.Emit(OpCodes.Br, create);
        il.MarkLabel(noField);

        var methodFound = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.SymbolAccessors.FindOwnMethod);
        il.Emit(OpCodes.Brtrue, methodFound);
        il.Emit(OpCodes.Ldloc, memberOwner);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, (int)declaredStatic);
        il.Emit(OpCodes.Call, inputs.SafeGetMethod);
        var noMethod = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, noMethod);
        il.MarkLabel(methodFound);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Beq, overwriteMethod);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
        il.Emit(OpCodes.Brtrue, reject);
        il.Emit(OpCodes.Br, create);
        il.MarkLabel(noMethod);

        // Still-present synthetic name/length slots are readonly. A deleted
        // slot was skipped above, allowing the inherited descriptor to decide.
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Bne_Un, next);
        foreach (string metadataName in new[] { "name", "length" })
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, metadataName);
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brtrue, reject);
        }

        il.MarkLabel(next);
        var selectedPrototype = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, selectedPrototype);
        il.Emit(OpCodes.Ldloc, selectedPrototype);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Stloc, walk);
        var ordinaryPrototype = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Brfalse, ordinaryPrototype);
        il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, walk);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Brtrue, loop);

        // Only constructors on the live guest chain participate. Retain the
        // source-identity probes above at user-class hops, and let the ordinary
        // descriptor walk handle selected objects and native prototypes.
        il.MarkLabel(ordinaryPrototype);
        EmitConstructorPrototypeSetGuard(il, inputs,
            () => il.Emit(OpCodes.Ldloc, selectedPrototype), create, reject);

        il.MarkLabel(create);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
        il.Emit(OpCodes.Brfalse, rejectAdd);
        EmitDefineDataDescriptorFromValue(il, inputs.DescriptorStorage);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(overwriteMethod);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
        il.Emit(OpCodes.Brtrue, reject);
        var methodDescriptor = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        il.Emit(OpCodes.Newobj, inputs.DescriptorStorage.DescriptorConstructor);
        il.Emit(OpCodes.Stloc, methodDescriptor);
        il.Emit(OpCodes.Ldloc, methodDescriptor);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
        il.Emit(OpCodes.Ldloc, methodDescriptor);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorEnumerable.GetSetMethod()!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, methodDescriptor);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.DefineProperty);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(rejectAdd);
        var silent = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brfalse, silent);
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot add property '", "' to a non-extensible class");
        il.MarkLabel(reject);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brfalse, silent);
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of class");
        il.MarkLabel(silent);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notUserConstructor);
    }

    private readonly record struct ConstructorPrototypeSetGuardInputs(
        bool ProxySelected,
        EmittedTypedArrayRuntime TypedArrays,
        EmittedReflectAssignment? ReflectAssignment,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectReadRuntime ObjectRead,
        MethodBuilder InvokeMethodUnwrapped,
        MethodBuilder InvokeMethodValue,
        EmittedErrorRuntime Errors,
        Type UndefinedType,
        EmittedObjectPrototypeRuntime ObjectPrototypes,
        bool HasStrictArgument, MethodInfo? NativeProxyRejection);

    private void EmitConstructorPrototypeSetGuard(
        ILGenerator il, SetPropertyStrictInputs inputs, Action emitPrototype, Label create, Label reject)
        => EmitConstructorPrototypeSetGuard(il,
            new ConstructorPrototypeSetGuardInputs(inputs.ProxySelected, inputs.TypedArrays, inputs.ReflectAssignment,
                inputs.ObjectDescriptors, inputs.ObjectRead, inputs.InvokeMethodUnwrapped, inputs.InvokeMethodValue,
                inputs.Errors, inputs.UndefinedType, inputs.ObjectPrototypes, true, NativeProxyRejection: inputs.NativeProxyRejection), emitPrototype, create, reject);

    private void EmitPromisePrototypeSetStrict(ILGenerator il, SetPropertyStrictInputs inputs)
    {
        if (inputs.Promise is null) return;
        var promise = il.DefineLabel();
        var proceed = il.DefineLabel();
        var reject = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.TaskOfObject);
        il.Emit(OpCodes.Brtrue, promise);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Promise.Type);
        il.Emit(OpCodes.Brfalse, proceed);
        il.MarkLabel(promise);
        // Existing own descriptors retain the dedicated storage/refusal path.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brfalse, proceed);
        EmitConstructorPrototypeSetGuard(il, inputs, () =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        }, proceed, reject);
        il.MarkLabel(reject);
        il.Emit(OpCodes.Ldarg_3);
        var silent = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, silent);
        EmitThrowTypeErrorWithName(il, inputs.Errors,
            "Cannot assign to read only property '", "' of object");
        il.MarkLabel(silent);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(proceed);
    }

    private void EmitSloppyClassInstanceSetGuard(ILGenerator il, SetPropertyInputs inputs)
    {
        var proceed = il.DefineLabel();
        var reject = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Brfalse, proceed);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brfalse, proceed);
        EmitConstructorPrototypeSetGuard(il,
            new ConstructorPrototypeSetGuardInputs(inputs.ProxySelected, inputs.TypedArrays, inputs.ReflectAssignment,
                inputs.ObjectDescriptors, inputs.ObjectRead, inputs.InvokeMethodUnwrapped, inputs.InvokeMethodValue,
                inputs.Errors, inputs.UndefinedType, inputs.ObjectPrototypes, false, NativeProxyRejection: inputs.NativeProxyRejection), () =>
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
            }, proceed, reject);
        il.MarkLabel(reject);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(proceed);
    }

    private void EmitConstructorPrototypeSetGuard(
        ILGenerator il, ConstructorPrototypeSetGuardInputs inputs, Action emitPrototype, Label create, Label reject)
    {
        var setter = il.DeclareLocal(_types.Object);
        var prototype = il.DeclareLocal(_types.Object);
        var guestDescriptor = il.DeclareLocal(_types.Object);
        var writable = il.DeclareLocal(_types.Object);
        emitPrototype();
        il.Emit(OpCodes.Stloc, prototype);
        var prototypeLoop = il.DefineLabel();
        var nextPrototype = il.DefineLabel();
        il.MarkLabel(prototypeLoop);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Brfalse, create);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, create);
        if (inputs.ProxySelected)
        {
            var isProxy = il.DefineLabel();
            var notProxy = il.DefineLabel();
            EmitProxyTypeCheck(il, () => il.Emit(OpCodes.Ldloc, prototype), isProxy, notProxy);
            il.MarkLabel(isProxy);
            // Inherited assignment enters Proxy [[Set]], with the original
            // object as Receiver, instead of running descriptor traps.
            EmitProxySetCompiledCall(
                il, new ProxySetCallInputs(inputs.ReflectAssignment!.Set, inputs.ObjectDescriptors.GetOwnPropertyDescriptor,
                    inputs.ObjectRead.Property, inputs.InvokeMethodUnwrapped, NativeProxyRejection: inputs.NativeProxyRejection),
                () => il.Emit(OpCodes.Ldloc, prototype),
                () => il.Emit(OpCodes.Ldarg_1),
                () => il.Emit(OpCodes.Ldarg_2),
                () => il.Emit(OpCodes.Ldarg_0));
            var proxySetSucceeded = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, proxySetSucceeded);
            if (inputs.HasStrictArgument)
            {
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Brfalse, proxySetSucceeded);
                GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Proxy set trap returned false");
            }
            il.MarkLabel(proxySetSucceeded);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notProxy);
        }
        EmitInheritedTypedArrayIndexSetGuard(il, inputs.TypedArrays, prototype, () => il.Emit(OpCodes.Ldarg_1));
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Stloc, guestDescriptor);
        il.Emit(OpCodes.Ldloc, guestDescriptor);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, nextPrototype);
        var prototypeNoSetter = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, guestDescriptor);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldstr, "set");
        il.Emit(OpCodes.Ldloca, setter);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "TryGetValue"));
        il.Emit(OpCodes.Brfalse, prototypeNoSetter);
        il.Emit(OpCodes.Ldloc, setter);
        il.Emit(OpCodes.Brfalse, prototypeNoSetter);
        il.Emit(OpCodes.Ldloc, setter);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, prototypeNoSetter);
        EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, setter);
        il.MarkLabel(prototypeNoSetter);
        // Accessor descriptors have no writable field; undefined setter and
        // getter-only cases therefore reject without reading the guest getter.
        il.Emit(OpCodes.Ldloc, guestDescriptor);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldstr, "writable");
        il.Emit(OpCodes.Ldloca, writable);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "TryGetValue"));
        il.Emit(OpCodes.Brfalse, reject);
        il.Emit(OpCodes.Ldloc, writable);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brfalse, reject);
        il.Emit(OpCodes.Ldloc, writable);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Brfalse, reject);
        il.Emit(OpCodes.Br, create);
        il.MarkLabel(nextPrototype);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, prototype);
        il.Emit(OpCodes.Br, prototypeLoop);

    }

    private void EmitNativeMetadataSetStrict(ILGenerator il, SetPropertyStrictInputs inputs)
    {
        var fallback = il.DefineLabel();
        var metadata = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Brfalse, fallback);
        il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.Type);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Brtrue, fallback);
        foreach (var key in new[] { "name", "length" })
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, key);
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brtrue, metadata);
        }
        il.Emit(OpCodes.Br, fallback);
        il.MarkLabel(metadata);
        EmitDescriptorObjectSetStrict(il, inputs, requireDeletedBuiltin: true);
        il.MarkLabel(fallback);
    }

    private void EmitIteratorObjectSetStrict(ILGenerator il, SetPropertyStrictInputs inputs)
    {
        var iterator = il.DefineLabel();
        var fallback = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.IEnumerator);
        il.Emit(OpCodes.Brtrue, iterator);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.MakeGenericType(typeof(IAsyncEnumerator<>), _types.Object));
        il.Emit(OpCodes.Brfalse, fallback);
        il.MarkLabel(iterator);
        EmitDescriptorObjectSetStrict(il, inputs, requireDeletedBuiltin: false);
        il.MarkLabel(fallback);
    }

    private void EmitIntrinsicFunctionPrototypeAssignment(ILGenerator il, EmittedDescriptorStorageRuntime storage,
        EmittedObjectDescriptorRuntime descriptors, Type undefinedType)
    {
        var skip = il.DefineLabel();
        var own = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "prototype");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brfalse, skip);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, descriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Stloc, own);
        il.Emit(OpCodes.Ldloc, own);
        il.Emit(OpCodes.Brfalse, skip);
        il.Emit(OpCodes.Ldloc, own);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, skip);
        il.Emit(OpCodes.Ldloc, own);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldstr, "writable");
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "get_Item"));
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Brfalse, skip);
        // A synthetic own prototype already exists even on a sealed function.
        // Its first assignment materializes that same nonconfigurable slot.
        var descriptor = il.DeclareLocal(storage.DescriptorType);
        il.Emit(OpCodes.Newobj, storage.DescriptorConstructor);
        il.Emit(OpCodes.Stloc, descriptor);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, storage.DescriptorValue.GetSetMethod()!);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, storage.DescriptorEnumerable.GetSetMethod()!);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, storage.DescriptorConfigurable.GetSetMethod()!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Call, storage.DefineValidatedProperty);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(skip);
    }

    private void EmitDescriptorObjectSetStrict(ILGenerator il, SetPropertyStrictInputs inputs, bool requireDeletedBuiltin)
    {
        var descriptor = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var absent = il.DefineLabel();
        var writableOwn = il.DefineLabel();
        var reject = il.DefineLabel();
        var create = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, descriptor);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Brfalse, absent);
        EmitArrayDescriptorSetPolicy(il, inputs.DescriptorStorage, inputs.UndefinedType,
            inputs.InvokeMethodValue, descriptor, writableOwn, reject);
        il.MarkLabel(writableOwn);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
        il.Emit(OpCodes.Brtrue, reject);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(absent);
        // Initial native metadata is readonly; deletion transfers authority to
        // the live prototype, including inherited setters and readonly slots.
        if (requireDeletedBuiltin)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
            il.Emit(OpCodes.Brfalse, reject);
        }
        EmitConstructorPrototypeSetGuard(il, inputs, () =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        }, create, reject);
        il.MarkLabel(create);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
        il.Emit(OpCodes.Brfalse, reject);
        EmitDefineDataDescriptorFromValue(il, inputs.DescriptorStorage);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(reject);
        var silent = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brfalse, silent);
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to property '", "' of constructor");
        il.MarkLabel(silent);
        il.Emit(OpCodes.Ret);
    }

    private void EmitClassInstanceSetStrict(ILGenerator il, SetPropertyStrictInputs inputs)
    {
        var carrierFallback = il.DefineLabel();
        var reject = il.DefineLabel();
        var create = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Brfalse, carrierFallback);

        // Own fields/descriptors shadow prototype accessors. Their existing
        // strict storage path handles writability and an own accessor setter.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brfalse, carrierFallback);

        // The carrier's void SetProperty intentionally ignores getter-only
        // writes in sloppy mode. Strict writes must first resolve the nearest
        // actual prototype descriptor, without invoking a getter or a farther setter.
        EmitConstructorPrototypeSetGuard(il, inputs, () =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        }, create, reject);
        il.MarkLabel(create);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
        il.Emit(OpCodes.Brtrue, carrierFallback);

        il.MarkLabel(reject);
        var rejectStrict = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brtrue, rejectStrict);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(rejectStrict);
        EmitThrowTypeErrorWithName(il, inputs.Errors,
            "Cannot assign to read only property '", "' of object");
        il.MarkLabel(carrierFallback);
    }

    // Both property setters have already checked that this array length is
    // writable. Validate the requested length before changing any elements.
    private void EmitArrayLengthAssignment(ILGenerator il, EmittedArrayStorageRuntime storage,
        EmittedDescriptorStorageRuntime descriptors, MethodInfo toNumber, EmittedErrorRuntime errors,
        Label? reject = null)
    {
        var numeric = il.DeclareLocal(_types.Double);
        var requested = il.DeclareLocal(_types.Int64);
        var coerce = il.DefineLabel();
        var valid = il.DefineLabel();
        var invalid = il.DefineLabel();
        var checkLength = il.DefineLabel();

        // A primitive number cannot run guest code during either conversion.
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, coerce);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Stloc, numeric);
        il.Emit(OpCodes.Ldloc, numeric);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsFinite", [_types.Double])!);
        il.Emit(OpCodes.Brfalse, invalid);

        // Require an exact uint32 round trip, including lengths above Int32.MaxValue.
        il.Emit(OpCodes.Ldloc, numeric);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stloc, requested);
        il.Emit(OpCodes.Ldloc, requested);
        il.Emit(OpCodes.Ldc_I8, (long)uint.MaxValue);
        il.Emit(OpCodes.Bgt_Un, invalid);
        il.Emit(OpCodes.Ldloc, requested);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldloc, numeric);
        il.Emit(OpCodes.Beq, valid);
        il.MarkLabel(invalid);
        GuestErrorEmitter.ThrowError(il, errors.CreateException, errors.RangeErrorConstructor, "Invalid array length");

        il.MarkLabel(coerce);
        var value = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stloc, value);
        var length = EmitCoerceArrayLength(il, value, toNumber, invalid);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stloc, requested);

        // Coercion may have frozen the array or made length read-only.
        // A newly locked length can still be redefined to its current value.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, descriptors.IsWritable);
        il.Emit(OpCodes.Brfalse, checkLength);
        il.MarkLabel(valid);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, storage.Type);
        il.Emit(OpCodes.Ldloc, requested);
        il.Emit(OpCodes.Callvirt, storage.SetLength);
        il.MarkLabel(checkLength);
        if (reject is { } failed)
        {
            // A non-configurable index may stop truncation after higher
            // elements have been deleted. Preserve those deletions and check
            // the effective length without coercing the guest value again.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, storage.Type);
            il.Emit(OpCodes.Callvirt, storage.LongLengthGetter);
            il.Emit(OpCodes.Ldloc, requested);
            il.Emit(OpCodes.Bne_Un, failed);
        }
        il.Emit(OpCodes.Ret);
    }

    // A descriptor claims its key even when it has no callable setter. This
    // distinction matters for arrays: a missing setter must not fall through
    // to a farther inherited setter or create a dense own element.
    private void EmitArrayDescriptorSetPolicy(
        ILGenerator il, EmittedDescriptorStorageRuntime descriptors, Type undefinedType,
        MethodBuilder invokeMethodValue, LocalBuilder descriptor, Label writableData, Label reject)
    {
        var setter = il.DeclareLocal(_types.Object);
        var noSetter = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, descriptors.DescriptorSetter.GetGetMethod()!);
        il.Emit(OpCodes.Stloc, setter);
        il.Emit(OpCodes.Ldloc, setter);
        il.Emit(OpCodes.Brfalse, noSetter);
        il.Emit(OpCodes.Ldloc, setter);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, reject);
        EmitInvokePdsSetterWithValueAndReturn(il, invokeMethodValue, setter);

        il.MarkLabel(noSetter);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, descriptors.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, reject);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, descriptors.DescriptorWritable.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, reject);
        il.Emit(OpCodes.Br, writableData);
    }

    // For a missing index an inherited setter or Proxy can consume the
    // write even when the receiver is non-extensible. Only the remaining
    // ordinary data write needs permission to create a new own property.
    private void EmitMissingArrayIndexSetPolicy(ILGenerator il, ArrayIndexPrototypeSetInputs inputs,
        Action loadKey, Label reject)
    {
        var create = il.DefineLabel();
        EmitArrayIndexPrototypeSetPolicy(il, inputs, loadKey, create, reject);
        il.MarkLabel(create);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsExtensible);
        il.Emit(OpCodes.Brfalse, reject);
    }

    private readonly record struct ArrayIndexPrototypeSetInputs(
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedTypedArrayRuntime TypedArrays,
        MethodBuilder InvokeMethodUnwrapped,
        MethodBuilder InvokeMethodValue,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectPrototypeRuntime ObjectPrototypes,
        EmittedObjectReadRuntime ObjectRead,
        bool ProxySelected,
        EmittedReflectAssignment? ReflectAssignment,
        Type UndefinedType,
        MethodInfo? NativeProxyRejection
    );

    private void EmitArgumentsIndexPrototypeSetPolicy(ILGenerator il, Type argumentsType, MethodInfo hasOwnProperty,
        ArrayIndexPrototypeSetInputs inputs, LocalBuilder key, Label ownStorage, Label reject)
    {
        // Missing arguments indices are ordinary properties. Consult the
        // inherited descriptor before attempting to create an own slot.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, argumentsType);
        il.Emit(OpCodes.Brfalse, ownStorage);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Call, hasOwnProperty);
        il.Emit(OpCodes.Brtrue, ownStorage);
        EmitArrayIndexPrototypeSetPolicy(il, inputs, () => il.Emit(OpCodes.Ldloc, key), ownStorage, reject);
    }

    // Empty stack on entry and every branch. A successful inherited setter or
    // Proxy returns from SetIndex; data continues to the existing storage path
    // after the nearest descriptor has claimed the key.
    private void EmitArrayIndexPrototypeSetPolicy(
        ILGenerator il, ArrayIndexPrototypeSetInputs inputs, Action loadKey,
        Label writableData, Label reject)
    {
        var prototype = il.DeclareLocal(_types.Object);
        var descriptor = il.DeclareLocal(_types.Object);
        var setter = il.DeclareLocal(_types.Object);
        var writable = il.DeclareLocal(_types.Object);
        var loop = il.DefineLabel();
        var next = il.DefineLabel();
        var data = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, prototype);
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Brfalse, writableData);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, writableData);

        // A Proxy supplies [[Set]] itself. Do not replace it with observable
        // descriptor/prototype probes or lose the original array receiver.
        if (inputs.ProxySelected)
        {
            var proxy = il.DefineLabel();
            var notProxy = il.DefineLabel();
            EmitProxyTypeCheck(il, () => il.Emit(OpCodes.Ldloc, prototype), proxy, notProxy);
            il.MarkLabel(proxy);
            EmitProxySetCompiledCall(
                il, new ProxySetCallInputs(inputs.ReflectAssignment!.Set,
                    inputs.ObjectDescriptors.GetOwnPropertyDescriptor,
                    inputs.ObjectRead.Property, inputs.InvokeMethodUnwrapped, NativeProxyRejection: inputs.NativeProxyRejection),
                () => il.Emit(OpCodes.Ldloc, prototype), loadKey,
                () => il.Emit(OpCodes.Ldarg_2), () => il.Emit(OpCodes.Ldarg_0));
            il.Emit(OpCodes.Brfalse, reject);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notProxy);
        }

        EmitInheritedTypedArrayIndexSetGuard(il, inputs.TypedArrays, prototype, loadKey);
        il.Emit(OpCodes.Ldloc, prototype);
        loadKey();
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Stloc, descriptor);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Brfalse, next);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, next);

        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldstr, "set");
        il.Emit(OpCodes.Ldloca, setter);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "TryGetValue"));
        il.Emit(OpCodes.Brfalse, data);
        il.Emit(OpCodes.Ldloc, setter);
        il.Emit(OpCodes.Brfalse, data);
        il.Emit(OpCodes.Ldloc, setter);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, data);
        EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, setter);

        il.MarkLabel(data);
        // Complete own data descriptors have a Boolean writable field;
        // setterless accessors have none and must refuse rather than walking on.
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldstr, "writable");
        il.Emit(OpCodes.Ldloca, writable);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "TryGetValue"));
        il.Emit(OpCodes.Brfalse, reject);
        il.Emit(OpCodes.Ldloc, writable);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brfalse, reject);
        il.Emit(OpCodes.Ldloc, writable);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Brfalse, reject);
        il.Emit(OpCodes.Ldloc, prototype);
        loadKey();
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsWritable);
        il.Emit(OpCodes.Brfalse, reject);
        il.Emit(OpCodes.Br, writableData);

        il.MarkLabel(next);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, prototype);
        il.Emit(OpCodes.Br, loop);
    }

    /// <summary>
    /// Emits SetPropertyStrict(object obj, string name, object value, bool strictMode) -> void
    /// In strict mode, throws TypeError for modifications to frozen objects or new properties on sealed objects.
    /// </summary>
    private void EmitDictionaryInheritedSetGuard(
        ILGenerator il, SetPropertyStrictInputs inputs, Label silentReturn)
    {
        // An own property masks the prototype. Otherwise resolve the nearest
        // inherited descriptor before testing whether a new own slot is allowed;
        // even a non-extensible receiver can invoke an inherited setter.
        var ownPolicy = il.DefineLabel();
        var reject = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String));
        il.Emit(OpCodes.Brtrue, ownPolicy);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Brtrue, ownPolicy);
        EmitConstructorPrototypeSetGuard(il, inputs, () =>
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        }, ownPolicy, reject);
        il.MarkLabel(reject);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brfalse, silentReturn);
        EmitThrowTypeErrorWithName(il, inputs.Errors,
            "Cannot assign to read only property '", "' of object");
        il.MarkLabel(ownPolicy);
    }

    private void EmitSetPropertyStrict(
        TypeBuilder typeBuilder,
        EmittedObjectWriteRuntime objectWrite,
        SetPropertyStrictInputs inputs
    )
    {
        var method = (MethodBuilder)objectWrite.PropertyStrict;
        // Descriptor-aware writes are unreachable only when source writes and
        // every descriptor/prototype/helper escape have all been excluded.
        var emitDescriptorWrites = NeedsObjectDescriptorWrites;

        var il = method.GetILGenerator();
        var nullLabel = il.DefineLabel();
        var dictLabel = il.DefineLabel();

        // null check
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, nullLabel);

        // Without this redirect, a strict-mode top-level `this.foo = v`
        // (compiled `this` resolves to the globalThis sentinel) fell through
        // to SetFieldsPropertyStrict and was dropped — e.g. Test262
        // Object/create 15.2.3.5-4-177 / defineProperty 15.2.3.6-3-230 set
        // `this.value` / `this.get` and reuse `this` as a descriptor.
        EmitGlobalThisSetRedirect(
            il,
            new GlobalThisSetRedirectInputs(inputs.GlobalThisSetPropertyStrict, inputs.GlobalThisSingletonField, ForwardStrict: true)
        );

        // Proxy [[Set]] must run before receiver-shape dispatch. Preserve the
        // proxy as Receiver so a handler's Reflect.set(target, key, value,
        // receiver) observes the receiver's [[GetOwnProperty]] and
        // [[DefineOwnProperty]] methods.
        if (inputs.ProxySelected)
        {
            var strictSetNotProxyLabel = il.DefineLabel();
            var strictSetProxyLabel = il.DefineLabel();
            EmitProxyTypeCheck(
                il, () => il.Emit(OpCodes.Ldarg_0),
                strictSetProxyLabel, strictSetNotProxyLabel);
            il.MarkLabel(strictSetProxyLabel);
            EmitProxySetCompiledCall(
                il, new ProxySetCallInputs(inputs.ReflectAssignment!.Set, inputs.ObjectDescriptors.GetOwnPropertyDescriptor, inputs.ObjectRead.Property, inputs.InvokeMethodUnwrapped, NativeProxyRejection: inputs.NativeProxyRejection),
                () => il.Emit(OpCodes.Ldarg_0),
                () => il.Emit(OpCodes.Ldarg_1),
                () => il.Emit(OpCodes.Ldarg_2),
                () => il.Emit(OpCodes.Ldarg_0));
            var strictSetProxySucceededLabel = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, strictSetProxySucceededLabel);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse, nullLabel);
            GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Proxy set trap returned false");
            il.MarkLabel(strictSetProxySucceededLabel);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(strictSetNotProxyLabel);
        }

        EmitTypedArrayPropertySet(il, inputs.TypedArrays, inputs.ReflectAssignment, inputs.Errors, forwardStrict: true);

        if (inputs.RegExps?.Implementation is { } regularExpressions)
        {
            var ordinaryOwnStorage = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, regularExpressions.Type);
            il.Emit(OpCodes.Brfalse, ordinaryOwnStorage);
            // lastIndex and explicit own overrides retain their carrier store.
            // Absent own properties consult the live inherited descriptor first.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
            il.Emit(OpCodes.Isinst, inputs.UndefinedType);
            il.Emit(OpCodes.Brfalse, ordinaryOwnStorage);
            EmitDescriptorObjectSetStrict(il, inputs, requireDeletedBuiltin: false);
            il.MarkLabel(ordinaryOwnStorage);
        }

        // Constructor metadata descriptors are synthesized rather than stored
        // in PDS. Strict writes must consult that same guest descriptor.
        EmitNativeMetadataSetStrict(il, inputs);
        EmitIteratorObjectSetStrict(il, inputs);
        EmitPromisePrototypeSetStrict(il, inputs);
        var notConstructorPrototype = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Brfalse, notConstructorPrototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "prototype");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notConstructorPrototype);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Ldstr, "writable");
        il.Emit(OpCodes.Call, inputs.ObjectRead.Property);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Brtrue, notConstructorPrototype);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brfalse, nullLabel);
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of class");
        il.MarkLabel(notConstructorPrototype);

        // Check if $Object
        EmitNamespaceSetBranch(il, inputs.Namespaces);
        var sharpTSObjectLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Brtrue, sharpTSObjectLabel);

        // Dictionary
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, dictLabel);

        // $TSFunction — mirror the non-strict SetProperty branch (functions as objects carry
        // user-assigned properties through PDSDefineProperty).
        var tsFunctionSetStrictLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ClassDefinitions.Type);
        il.Emit(OpCodes.Brtrue, tsFunctionSetStrictLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.TSFunctionType);
        il.Emit(OpCodes.Brtrue, tsFunctionSetStrictLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.BoundTSFunctionType);
        il.Emit(OpCodes.Brtrue, tsFunctionSetStrictLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.BoundAnyFunctionType);
        il.Emit(OpCodes.Brtrue, tsFunctionSetStrictLabel);

        // $CJSModule — mirror the non-strict branch. Gated on UsesCjsRequire.
        var cjsModuleSetStrictLabel = il.DefineLabel();
        if (inputs.CommonJs is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.CommonJs!.Type);
            il.Emit(OpCodes.Brtrue, cjsModuleSetStrictLabel);
        }

        // $Array / List<object?> — named property write on an array in strict
        // mode. The non-strict SetProperty has dedicated array branches (length
        // coercion, numeric, PDS data descriptors); without a strict equivalent
        // these writes fell to SetFieldsPropertyStrict, which silently dropped
        // them, so `arr.foo = fn; arr.foo()` saw `foo === undefined` under "use
        // strict" (Test262 Array slice/splice S15.4.4.*_A*_T*, the common
        // `arr.getClass = Object.prototype.toString` pattern). Detect arrays here
        // and route to arraySetStrictLabel, which enforces strict frozen /
        // non-writable throws then reuses the non-strict store logic.
        var arraySetStrictLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Brtrue, arraySetStrictLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brtrue, arraySetStrictLabel);

        var reflectedConstructorField = il.DefineLabel();
        EmitUserConstructorSetStrict(il, inputs, reflectedConstructorField);
        il.MarkLabel(reflectedConstructorField);

        // Class bodies are strict. Emitted static data-field writes must use the
        // same storage/shadow path as value-position writes outside the class.
        // Restrict this bridge to emitted classes with a reflected data
        // field; other receiver kinds retain their dedicated assignment paths.
        EmitRejectInheritedStaticDataWrite(il, inputs.DescriptorStorage, inputs.IHasFieldsInterface, inputs.Errors, strict: true, inputs.SourceOwners);
        var notGenericStaticField = il.DefineLabel();
        var genericOwner = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Stloc, genericOwner);
        il.Emit(OpCodes.Ldloc, genericOwner);
        il.Emit(OpCodes.Brfalse, notGenericStaticField);
        il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, genericOwner);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Brfalse, notGenericStaticField);
        var genericFieldOwner = EmitStaticMemberLookupOwner(il, genericOwner, inputs.IHasFieldsInterface, inputs.SourceOwners);
        var genericField = il.DeclareLocal(typeof(FieldInfo));
        il.Emit(OpCodes.Ldloc, genericFieldOwner);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, (int)(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy));
        EmitStaticFieldLookup(il);
        il.Emit(OpCodes.Stloc, genericField);
        il.Emit(OpCodes.Ldloc, genericField);
        il.Emit(OpCodes.Brfalse, notGenericStaticField);

        var genericSetter = il.DeclareLocal(_types.Object);
        var genericNoSetter = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, genericSetter);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
        il.Emit(OpCodes.Brfalse, genericNoSetter);
        EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, genericSetter);
        il.MarkLabel(genericNoSetter);

        var rejectGenericWrite = il.DefineLabel();
        var storeGenericField = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsWritable);
        il.Emit(OpCodes.Brfalse, rejectGenericWrite);
        il.Emit(OpCodes.Ldloc, genericField);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(typeof(FieldInfo), "IsInitOnly")!.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, rejectGenericWrite);
        // An own CLR field already exists even without a descriptor. An
        // inherited field needs a new own shadow and therefore extensibility.
        il.Emit(OpCodes.Ldloc, genericField);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(typeof(FieldInfo), "DeclaringType")!.GetGetMethod()!);
        il.Emit(OpCodes.Ldloc, genericFieldOwner);
        il.Emit(OpCodes.Beq, storeGenericField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
        il.Emit(OpCodes.Brtrue, storeGenericField);
        il.MarkLabel(rejectGenericWrite);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brfalse, nullLabel);
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of class");
        il.MarkLabel(storeGenericField);
        // Store the resolved own field here. Reentering the sloppy property
        // dispatcher would route this source constructor back to this helper.
        il.Emit(OpCodes.Ldloc, genericField);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(typeof(FieldInfo), "SetValue", _types.Object, _types.Object));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notGenericStaticField);

        if (inputs.ReflectAssignment is { } classAssignment)
        {
            // Class storage can be allocated with another constructor's
            // prototype. Its strict writes must use that guest chain too,
            // including inherited setters, before the CLR field fallback.
            var nominalClassWrite = il.DefineLabel();
            var classWriteReturned = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.IHasFieldsInterface);
            il.Emit(OpCodes.Brfalse, nominalClassWrite);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
            il.Emit(OpCodes.Brfalse, nominalClassWrite);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, classAssignment.Set);
            il.Emit(OpCodes.Brtrue, classWriteReturned);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse, classWriteReturned);
            EmitThrowTypeErrorWithName(il, inputs.Errors,
                "Cannot assign to read only property '", "' of object");
            il.MarkLabel(classWriteReturned);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(nominalClassWrite);
        }

        if (_features.UsesUserClasses)
            EmitClassInstanceSetStrict(il, inputs);

        // Not a dict or $Object or $TSFunction or $CJSModule or array - fall back to SetFieldsPropertyStrict.
        // Native Type and other receiver kinds retain their existing fallback.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3); // strictMode
        il.Emit(OpCodes.Call, objectWrite.FieldsPropertyStrict);
        il.Emit(OpCodes.Ret);

        // $Array / List<object?> strict handler: ECMA-262 §10.4.2.1 / OrdinarySet
        // step 5 — a frozen array or an own non-writable data property makes the
        // assignment fail; in strict mode PutValue then throws a TypeError. We
        // handle partial truncation here and delegate ordinary named stores
        // to the non-strict SetProperty.
        il.MarkLabel(arraySetStrictLabel);
        {
            var arrayDoStoreLabel = il.DefineLabel();
            var arrayRejectLabel = il.DefineLabel();

            // String-keyed writes to canonical array indexes must use the
            // indexed OrdinarySet path.  Array mutators spell their target
            // indexes as strings, and routing those writes through the named
            // property store skipped inherited Array.prototype accessors.
            var arrayNamedPropertyLabel = il.DefineLabel();
            var arrayPropertyIndexLocal = il.DeclareLocal(_types.UInt32);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
            il.Emit(OpCodes.Brfalse, arrayNamedPropertyLabel);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, arrayPropertyIndexLocal);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.UInt32, "TryParse", _types.String, _types.UInt32.MakeByRefType()));
            il.Emit(OpCodes.Brfalse, arrayNamedPropertyLabel);
            il.Emit(OpCodes.Ldloc, arrayPropertyIndexLocal);
            il.Emit(OpCodes.Ldc_I4_M1);
            il.Emit(OpCodes.Conv_U4);
            il.Emit(OpCodes.Beq, arrayNamedPropertyLabel);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, arrayPropertyIndexLocal);
            il.Emit(OpCodes.Box, _types.UInt32);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "ToString"));
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, arrayNamedPropertyLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Brtrue, arrayNamedPropertyLabel);
            var arrayIndexedRawStoreLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.ArrayStorage.Type);
            il.Emit(OpCodes.Ldloc, arrayPropertyIndexLocal);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Callvirt, inputs.ArrayStorage.HasIndex);
            il.Emit(OpCodes.Brtrue, arrayIndexedRawStoreLabel);
            EmitMissingArrayIndexSetPolicy(il,
                new ArrayIndexPrototypeSetInputs(inputs.DescriptorStorage, inputs.TypedArrays, inputs.InvokeMethodUnwrapped,
                    inputs.InvokeMethodValue, inputs.ObjectDescriptors, inputs.ObjectPrototypes,
                    inputs.ObjectRead, inputs.ProxySelected, inputs.ReflectAssignment,
                    inputs.UndefinedType, inputs.NativeProxyRejection),
                () => il.Emit(OpCodes.Ldarg_1), arrayRejectLabel);

            il.MarkLabel(arrayIndexedRawStoreLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.ArrayStorage.Type);
            il.Emit(OpCodes.Ldloc, arrayPropertyIndexLocal);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Callvirt, inputs.ArrayStorage.SetStrictLong);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(arrayNamedPropertyLabel);

            // Callable setters run even on frozen receivers. Missing setters
            // reject before the ordinary data/integrity checks.
            var arrayCheckFrozenLabel = il.DefineLabel();
            var arrayCheckInheritedLabel = il.DefineLabel();
            var arrayDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, arrayDescLocal);
            il.Emit(OpCodes.Ldloc, arrayDescLocal);
            il.Emit(OpCodes.Brfalse, arrayCheckInheritedLabel);
            EmitArrayDescriptorSetPolicy(
                il, inputs.DescriptorStorage, inputs.UndefinedType, inputs.InvokeMethodValue,
                arrayDescLocal, arrayCheckFrozenLabel, arrayRejectLabel);
            il.MarkLabel(arrayCheckInheritedLabel);
            // Array length is an intrinsic own slot even without a PDS entry.
            var checkArrayInheritedProperty = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.ArgumentsType);
            il.Emit(OpCodes.Brtrue, checkArrayInheritedProperty);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "length");
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brtrue, arrayCheckFrozenLabel);
            il.MarkLabel(checkArrayInheritedProperty);
            EmitArrayIndexPrototypeSetPolicy(il,
                new ArrayIndexPrototypeSetInputs(inputs.DescriptorStorage, inputs.TypedArrays, inputs.InvokeMethodUnwrapped,
                    inputs.InvokeMethodValue, inputs.ObjectDescriptors, inputs.ObjectPrototypes,
                    inputs.ObjectRead, inputs.ProxySelected, inputs.ReflectAssignment,
                    inputs.UndefinedType, inputs.NativeProxyRejection),
                () => il.Emit(OpCodes.Ldarg_1), arrayCheckFrozenLabel, arrayRejectLabel);
            il.MarkLabel(arrayCheckFrozenLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
            il.Emit(OpCodes.Brtrue, arrayRejectLabel);
            var checkArrayExtensibility = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.ArgumentsType);
            il.Emit(OpCodes.Brtrue, checkArrayExtensibility);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "length");
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brfalse, checkArrayExtensibility);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
            il.Emit(OpCodes.Brfalse, arrayDoStoreLabel);
            EmitArrayLengthAssignment(il, inputs.ArrayStorage, inputs.DescriptorStorage,
                inputs.ToNumber, inputs.Errors, arrayRejectLabel);
            il.MarkLabel(checkArrayExtensibility);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
            il.Emit(OpCodes.Brtrue, arrayDoStoreLabel);
            il.MarkLabel(arrayRejectLabel);
            il.Emit(OpCodes.Ldarg_3);
            var arraySloppyReturnLabel = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, arraySloppyReturnLabel);
            EmitThrowTypeErrorWithName(
                il,
                inputs.Errors,
                "Cannot assign to read only property '",
                "' of object '[object Array]'"
            );
            il.MarkLabel(arraySloppyReturnLabel);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(arrayDoStoreLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, objectWrite.Property);
            il.Emit(OpCodes.Ret);
        }

        // $CJSModule strict handler — same as non-strict for now. Gated.
        if (inputs.CommonJs is not null)
        {
            il.MarkLabel(cjsModuleSetStrictLabel);
            EmitCjsModuleExportsSetBranch(il, inputs.CommonJs!);
        }

        // $TSFunction handler: ordinary [[Set]] over PDS-backed function
        // properties, including accessors and effective integrity-level state.
        il.MarkLabel(tsFunctionSetStrictLabel);
        {
            var tsFnStrictSetterLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, tsFnStrictSetterLocal);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
            var tsFnStrictNoSetterLabel = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, tsFnStrictNoSetterLabel);
            EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, tsFnStrictSetterLocal);
            il.MarkLabel(tsFnStrictNoSetterLabel);

            var tsFnStrictDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, tsFnStrictDescriptorLocal);
            var tsFnStrictNewPropertyLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, tsFnStrictDescriptorLocal);
            il.Emit(OpCodes.Brfalse, tsFnStrictNewPropertyLabel);

            // Getter-only/accessor-with-undefined-setter and non-writable data
            // descriptors reject assignment. A frozen data property is also
            // effectively non-writable even if its stored bit remains true.
            var tsFnStrictRejectLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, tsFnStrictDescriptorLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorGetter.GetGetMethod()!);
            il.Emit(OpCodes.Brtrue, tsFnStrictRejectLabel);
            il.Emit(OpCodes.Ldloc, tsFnStrictDescriptorLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorSetter.GetGetMethod()!);
            il.Emit(OpCodes.Brtrue, tsFnStrictRejectLabel);
            il.Emit(OpCodes.Ldloc, tsFnStrictDescriptorLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
            il.Emit(OpCodes.Brfalse, tsFnStrictRejectLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
            il.Emit(OpCodes.Brtrue, tsFnStrictRejectLabel);
            il.Emit(OpCodes.Ldloc, tsFnStrictDescriptorLocal);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(tsFnStrictRejectLabel);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse, nullLabel);
            EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of function");

            il.MarkLabel(tsFnStrictNewPropertyLabel);
            var tsFnStrictCheckCanAddLabel = il.DefineLabel();
            var tsFnStrictSyntheticMetadataLabel = il.DefineLabel();
            var tsFnStrictInheritedDescriptorLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.ClassDefinitions.Type);
            il.Emit(OpCodes.Brfalse, tsFnStrictSyntheticMetadataLabel);
            // Evaluated class definitions materialize their metadata in PDS.
            // Once an own slot is deleted, its actual prototype chain decides
            // whether ordinary assignment may create that slot again.
            il.Emit(OpCodes.Br, tsFnStrictInheritedDescriptorLabel);
            il.MarkLabel(tsFnStrictSyntheticMetadataLabel);
            // The synthesized intrinsic function `name` and `length` properties are
            // non-writable until deleted, even without a backing PDS entry.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
            il.Emit(OpCodes.Brtrue, tsFnStrictInheritedDescriptorLabel);
            var tsFnStrictNotIntrinsicLengthLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "length");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, tsFnStrictNotIntrinsicLengthLabel);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse, nullLabel);
            EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of function");
            il.MarkLabel(tsFnStrictNotIntrinsicLengthLabel);
            var tsFnStrictNotIntrinsicNameLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "name");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, tsFnStrictNotIntrinsicNameLabel);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse, nullLabel);
            EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of function");
            il.MarkLabel(tsFnStrictNotIntrinsicNameLabel);
            il.MarkLabel(tsFnStrictInheritedDescriptorLabel);
            EmitIntrinsicFunctionPrototypeAssignment(il, inputs.DescriptorStorage, inputs.ObjectDescriptors, inputs.UndefinedType);
            EmitConstructorPrototypeSetGuard(il, inputs, () =>
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
            }, tsFnStrictCheckCanAddLabel, tsFnStrictRejectLabel);
            il.MarkLabel(tsFnStrictCheckCanAddLabel);
            var tsFnStrictCanAddLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
            il.Emit(OpCodes.Brtrue, tsFnStrictCanAddLabel);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse, nullLabel);
            EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot add property '", "' to a non-extensible function");
            il.MarkLabel(tsFnStrictCanAddLabel);
            EmitDefineDataDescriptorFromValue(il, inputs.DescriptorStorage);
            il.Emit(OpCodes.Ret);
        }

        // $Object - honor PDS accessors/read-only data properties before the
        // TSObject dictionary fast path.
        il.MarkLabel(sharpTSObjectLabel);
        var sharpSetterLocal = il.DeclareLocal(_types.Object);
        var sharpNoSetterLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, sharpSetterLocal);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
        il.Emit(OpCodes.Brfalse, sharpNoSetterLabel);
        EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, sharpSetterLocal);
        il.MarkLabel(sharpNoSetterLabel);

        // Object-literal accessors are stored in $Object's native _setters
        // dictionary rather than PDS. They remain callable after freeze, so
        // delegate before the receiver-wide PDSIsWritable integrity check.
        var sharpDelegateToObjectLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, inputs.ObjectStorage.HasSetter);
        il.Emit(OpCodes.Brtrue, sharpDelegateToObjectLabel);

        var sharpWritableLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsWritable);
        il.Emit(OpCodes.Brtrue, sharpWritableLabel);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brfalse, nullLabel);
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of object");
        il.MarkLabel(sharpWritableLabel);

        if (emitDescriptorWrites)
        {
            // Keep existing writable own descriptors current when the carrier
            // writes its raw dictionary; setter/refusal paths remain above.
            var sharpDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, sharpDescriptorLocal);
            il.Emit(OpCodes.Ldloc, sharpDescriptorLocal);
            il.Emit(OpCodes.Brfalse, sharpDelegateToObjectLabel);
            il.Emit(OpCodes.Ldloc, sharpDescriptorLocal);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
        }

        il.MarkLabel(sharpDelegateToObjectLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3); // strictMode
        il.Emit(OpCodes.Callvirt, inputs.ObjectStorage.SetPropertyStrict);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(dictLabel);
        if (emitDescriptorWrites)
            EmitDictionaryInheritedSetGuard(il, inputs, nullLabel);
        // For dictionaries, check frozen/sealed tables
        var frozenCheckLabel = il.DefineLabel();
        var sealedCheckLabel = il.DefineLabel();
        var doSetLabel = il.DefineLabel();
        var valueLocal = il.DeclareLocal(_types.Object);

        // Check if frozen: _frozenObjects.TryGetValue(obj, out _)
        il.Emit(OpCodes.Ldsfld, inputs.ObjectState.FrozenObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
        il.Emit(OpCodes.Brfalse, sealedCheckLabel); // Not frozen, check sealed

        // Frozen data properties reject writes, but accessor setters remain
        // callable after Object.freeze.
        var strictFrozenSetterLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, strictFrozenSetterLocal);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
        il.Emit(OpCodes.Brtrue, doSetLabel);

        // Object is frozen - check strict mode
        il.Emit(OpCodes.Ldarg_3); // strictMode
        il.Emit(OpCodes.Brfalse, nullLabel); // Not strict, silently return

        // Strict mode and frozen - throw TypeError
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of object");

        // Check if sealed and property doesn't exist
        il.MarkLabel(sealedCheckLabel);
        il.Emit(OpCodes.Ldsfld, inputs.ObjectState.SealedObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
        var extensibleCheckLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, extensibleCheckLabel); // Not sealed, check extensibility

        // Object is sealed - check if property exists
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String));
        il.Emit(OpCodes.Brtrue, doSetLabel); // Property exists, can modify

        // Property doesn't exist and object is sealed - check strict mode
        il.Emit(OpCodes.Ldarg_3); // strictMode
        il.Emit(OpCodes.Brfalse, nullLabel); // Not strict, silently return

        // Strict mode and sealed with new property - throw TypeError
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot add property '", "' to a sealed object");

        // Check extensibility via $PropertyDescriptorStore.CanAddProperty - fully standalone, no reflection
        il.MarkLabel(extensibleCheckLabel);
        il.Emit(OpCodes.Ldarg_0);  // obj
        il.Emit(OpCodes.Ldarg_1);  // name
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
        il.Emit(OpCodes.Brtrue, doSetLabel);  // Can add property, proceed to set

        // Cannot add property (non-extensible) - check strict mode
        il.Emit(OpCodes.Ldarg_3);  // strictMode
        il.Emit(OpCodes.Brfalse, nullLabel);  // Not strict, silently return

        // Strict mode and non-extensible with new property - throw TypeError
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot add property '", "' to a non-extensible object");

        // Actually set the property. Mirrors the non-strict SetProperty doSet
        // arm: honor a PDS accessor setter, and an existing non-writable data
        // descriptor (or getter-only accessor). Pre-fix the strict path skipped
        // straight to dict.set_Item, so under "use strict": (1) an accessor
        // setter was bypassed and overwritten with a data value, and (2) writes
        // to a writable:false property neither threw nor were suppressed —
        // `verifyProperty`'s isWritable probe then saw the write succeed (Test262
        // Object/defineProperty 15.2.3.6-3-181 et al.).
        il.MarkLabel(doSetLabel);

        // Inherited setters and extensibility have already been checked. Ordinary
        // entries have no descriptor, so an unfrozen receiver can store directly
        // without probing the same descriptor table for a setter and writability.
        var strictDictDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var strictDictRawStoreLabel = il.DefineLabel();
        var strictDictHasDescriptor = il.DefineLabel();
        var strictDictReadOnly = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, strictDictDescriptorLocal);
        il.Emit(OpCodes.Ldloc, strictDictDescriptorLocal);
        il.Emit(OpCodes.Brtrue, strictDictHasDescriptor);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsFrozen);
        il.Emit(OpCodes.Brtrue, strictDictReadOnly);
        il.Emit(OpCodes.Br, strictDictRawStoreLabel);
        il.MarkLabel(strictDictHasDescriptor);

        // PDS accessor setter present → invoke it (ECMA-262 OrdinarySet: a setter
        // fires regardless of strictness).
        var strictSetterLocal = il.DeclareLocal(_types.Object);
        var strictNoSetterLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, strictSetterLocal);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetSetter);
        il.Emit(OpCodes.Brfalse, strictNoSetterLabel);
        EmitInvokePdsSetterWithValueAndReturn(il, inputs.InvokeMethodValue, strictSetterLocal);
        il.MarkLabel(strictNoSetterLabel);

        // Non-writable (data writable:false, or getter-only accessor) → strict
        // throws TypeError (ECMA-262 §6.2.5.6 / PutValue), sloppy silently
        // returns. PDSIsWritable returns true when no descriptor exists.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.IsWritable);
        var strictWritableLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, strictWritableLabel);
        il.MarkLabel(strictDictReadOnly);
        il.Emit(OpCodes.Ldarg_3); // strictMode
        il.Emit(OpCodes.Brfalse, nullLabel); // sloppy → silent return
        EmitThrowTypeErrorWithName(il, inputs.Errors, "Cannot assign to read only property '", "' of object");
        il.MarkLabel(strictWritableLabel);

        // Keep PDS-backed data descriptors and dictionary storage synchronized.
        il.Emit(OpCodes.Ldloc, strictDictDescriptorLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);

        il.MarkLabel(strictDictRawStoreLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "set_Item"));
        il.Emit(OpCodes.Ret);
    }
    /// <summary>
    /// Emits SetIndexStrict(object obj, object index, object value, bool strictMode) -> void
    /// In strict mode, throws TypeError for modifications to frozen/sealed arrays.
    /// </summary>
    private void EmitSetIndexStrict(TypeBuilder typeBuilder, EmittedObjectWriteRuntime objectWrite, SetIndexStrictInputs inputs)
    {
        var method = typeBuilder.DefineMethod(
            "SetIndexStrict",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object, _types.Object, _types.Object, _types.Boolean]
        );
        objectWrite.IndexStrict = method;

        var il = method.GetILGenerator();
        EmitArrayPushInvalidation(il, objectWrite);
        var nullLabel = il.DefineLabel();
        var sharpTSArrayLabel = il.DefineLabel();
        var listLabel = il.DefineLabel();
        var dictLabel = il.DefineLabel();

        // null check
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, nullLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ToPropertyKey);
        il.Emit(OpCodes.Starg_S, (byte)1);
        // Symbol writes share the descriptor/prototype policy with sloppy assignment.
        var notSymbolKeyLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.Symbols.IsSymbol);
        il.Emit(OpCodes.Brfalse, notSymbolKeyLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Call, objectWrite.SymbolIndex);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notSymbolKeyLabel);

        EmitTypedArrayCanonicalIndexStrictSet(il, inputs.TypedArrays, inputs.ToNumber,
            inputs.StringCoercion.ToJsString, objectWrite.Index);

        // Check if $Array (for strict mode support)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Brtrue, sharpTSArrayLabel);

        // List<object?>
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObjectNullable);
        il.Emit(OpCodes.Brtrue, listLabel);

        // Dictionary
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, dictLabel);

        // $Object / $TSFunction / System.Type / other receivers: route indexed
        // writes to SetPropertyStrict(obj, ToString(index), value, strictMode),
        // mirroring how the non-strict SetIndex routes them to SetProperty. Pre-fix
        // these fell through to a silent no-op under "use strict", so `child[0] = v`
        // on a class instance / $Object dropped the element — which broke
        // Array.prototype.{reduce,every,filter,indexOf}.call(nonArrayObj, …) on
        // a `new Con()`-style receiver (Test262 Array/prototype/*/15.4.4.*-2-*).
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "ToString"));
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3); // strictMode
        il.Emit(OpCodes.Call, objectWrite.PropertyStrict);
        il.Emit(OpCodes.Ret);

        // $Array indexed writes must perform OrdinarySet's descriptor step
        // before touching dense storage.  Array mutators use SetIndexStrict for
        // their spec-mandated Set(..., Throw=true) operations, so bypassing the
        // PDS here skipped indexed accessors installed by defineProperty and
        // silently overwrote getter-only/non-writable elements.  The non-strict
        // SetIndex path already observes these descriptors; mirror that contract
        // here while retaining strict-mode rejection semantics.
        il.MarkLabel(sharpTSArrayLabel);
        var strictArrayKeyLocal = il.DeclareLocal(_types.String);
        var strictArrayDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var strictArrayRawStoreLabel = il.DefineLabel();
        var strictArrayNoInheritedSetterLabel = il.DefineLabel();
        var strictArrayRejectLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Stloc, strictArrayKeyLocal);

        // Only canonical uint32 strings below 2^32-1 address array storage.
        // Other strings retain ordinary named-property descriptor/strict policy.
        var strictArrayParsedIndexLocal = il.DeclareLocal(_types.Int64);
        var strictArrayParsedUInt32 = il.DeclareLocal(_types.UInt32);
        var strictArrayIndexedKeyLabel = il.DefineLabel();
        var strictArrayNamedKeyLabel = il.DefineLabel();
        EmitCanonicalArrayStringIndex(il, strictArrayKeyLocal, strictArrayParsedUInt32,
            strictArrayParsedIndexLocal, strictArrayNamedKeyLabel);
        il.Emit(OpCodes.Br, strictArrayIndexedKeyLabel);
        il.MarkLabel(strictArrayNamedKeyLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, strictArrayKeyLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Call, objectWrite.PropertyStrict);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(strictArrayIndexedKeyLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, strictArrayKeyLocal);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, strictArrayDescriptorLocal);
        il.Emit(OpCodes.Ldloc, strictArrayDescriptorLocal);
        il.Emit(OpCodes.Brfalse, strictArrayRawStoreLabel);

        // Own descriptors claim the key even without a dense element.
        EmitArrayDescriptorSetPolicy(
            il, inputs.DescriptorStorage, inputs.UndefinedType, inputs.InvokeMethodValue,
            strictArrayDescriptorLocal, strictArrayNoInheritedSetterLabel, strictArrayRejectLabel);

        il.MarkLabel(strictArrayRejectLabel);
        il.Emit(OpCodes.Ldarg_3);
        var strictArraySloppyReturnLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, strictArraySloppyReturnLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor, "Cannot assign to read only array element");
        il.MarkLabel(strictArraySloppyReturnLabel);
        il.Emit(OpCodes.Ret);

        // Stage E.2 M6: widened from TSArraySetStrict (int) to
        // TSArraySetStrictLong so large indexes do not truncate.
        il.MarkLabel(strictArrayRawStoreLabel);

        // An existing dense own element shadows the prototype chain. For a
        // hole, the nearest inherited descriptor decides OrdinarySet.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Convert, "ToInt64", _types.Object));
        il.Emit(OpCodes.Callvirt, inputs.ArrayStorage.HasIndex);
        il.Emit(OpCodes.Brtrue, strictArrayNoInheritedSetterLabel);
        EmitMissingArrayIndexSetPolicy(
            il, new ArrayIndexPrototypeSetInputs(inputs.DescriptorStorage, inputs.TypedArrays,
                inputs.InvokeMethodUnwrapped, inputs.InvokeMethodValue, inputs.ObjectDescriptors,
                inputs.ObjectPrototypes, inputs.ObjectRead, inputs.ProxySelected,
                inputs.ReflectAssignment, inputs.UndefinedType, NativeProxyRejection: inputs.NativeProxyRejection),
            () => il.Emit(OpCodes.Ldloc, strictArrayKeyLocal), strictArrayRejectLabel);

        il.MarkLabel(strictArrayNoInheritedSetterLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Convert, "ToInt64", _types.Object));
        il.Emit(OpCodes.Ldarg_2); // value
        il.Emit(OpCodes.Ldarg_3); // strictMode
        il.Emit(OpCodes.Callvirt, inputs.ArrayStorage.SetStrictLong);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(listLabel);
        // List/$Arguments strict indexed writes use the same PDS descriptor
        // state as Object.defineProperty. The old path unboxed the key as a
        // Double and wrote straight to List.set_Item, so a string key such as
        // "0" threw InvalidCastException before writable:false could produce
        // the required guest TypeError.
        var strictListKeyLocal = il.DeclareLocal(_types.String);
        var strictListIndexLocal = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Stloc, strictListKeyLocal);

        // Non-canonical/non-integer keys are ordinary named properties.
        var strictListNumericLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, strictListKeyLocal);
        il.Emit(OpCodes.Ldloca, strictListIndexLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(
            _types.Int32, "TryParse", _types.String, _types.Int32.MakeByRefType()));
        var strictListNamedLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, strictListNamedLabel);
        il.Emit(OpCodes.Ldloc, strictListIndexLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Blt, strictListNamedLabel);
        il.Emit(OpCodes.Ldloc, strictListKeyLocal);
        il.Emit(OpCodes.Ldloca, strictListIndexLocal);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int32, "ToString"));
        il.Emit(OpCodes.Call, _types.GetMethod(
            _types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brtrue, strictListNumericLabel);

        il.MarkLabel(strictListNamedLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, strictListKeyLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Call, objectWrite.PropertyStrict);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(strictListNumericLabel);
        var strictListRejectLabel = il.DefineLabel();
        if (_features.UsesArguments)
        {
            var strictListOwnStorage = il.DefineLabel();
            EmitArgumentsIndexPrototypeSetPolicy(il, inputs.ArgumentsType, inputs.HasOwnProperty,
                new ArrayIndexPrototypeSetInputs(inputs.DescriptorStorage, inputs.TypedArrays, inputs.InvokeMethodUnwrapped,
                    inputs.InvokeMethodValue, inputs.ObjectDescriptors, inputs.ObjectPrototypes, inputs.ObjectRead,
                    inputs.ProxySelected, inputs.ReflectAssignment, inputs.UndefinedType, inputs.NativeProxyRejection),
                strictListKeyLocal, strictListOwnStorage, strictListRejectLabel);
            il.MarkLabel(strictListOwnStorage);
        }

        // Check if frozen - in strict mode, throw TypeError.
        var listFrozenCheckLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldsfld, inputs.ObjectState.FrozenObjects);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, listFrozenCheckLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ConditionalWeakTable, "TryGetValue", _types.Object, _types.Object.MakeByRefType()));
        var listNotFrozenLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, listNotFrozenLabel);
        // Frozen - check strictMode and throw if true
        il.Emit(OpCodes.Ldarg_3); // strictMode
        var listFrozenSilentLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, listFrozenSilentLabel);
        EmitThrowTypeError(il, inputs.Errors, "Cannot assign to read only property of frozen array");
        il.MarkLabel(listFrozenSilentLabel);
        il.Emit(OpCodes.Ret); // Silently return in non-strict mode
        il.MarkLabel(listNotFrozenLabel);

        var strictListDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var strictListSetterLocal = il.DeclareLocal(_types.Object);
        var strictListCanCreateLabel = il.DefineLabel();
        var strictListRawStoreLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, strictListKeyLocal);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, strictListDescriptorLocal);
        il.Emit(OpCodes.Ldloc, strictListDescriptorLocal);
        il.Emit(OpCodes.Brfalse, strictListCanCreateLabel);

        // Accessor setter wins.
        il.Emit(OpCodes.Ldloc, strictListDescriptorLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorSetter.GetGetMethod()!);
        il.Emit(OpCodes.Stloc, strictListSetterLocal);
        il.Emit(OpCodes.Ldloc, strictListSetterLocal);
        var strictListNoSetterLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, strictListNoSetterLabel);
        il.Emit(OpCodes.Ldloc, strictListSetterLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, strictListRejectLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, strictListSetterLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Call, inputs.InvokeMethodValue);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(strictListNoSetterLabel);
        il.Emit(OpCodes.Ldloc, strictListDescriptorLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, strictListRejectLabel);
        il.Emit(OpCodes.Ldloc, strictListDescriptorLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorWritable.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, strictListRejectLabel);
        // Keep descriptor-backed reads and the live List slot synchronized.
        il.Emit(OpCodes.Ldloc, strictListDescriptorLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetSetMethod()!);
        il.Emit(OpCodes.Br, strictListRawStoreLabel);

        il.MarkLabel(strictListCanCreateLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, strictListKeyLocal);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.CanAddProperty);
        il.Emit(OpCodes.Brfalse, strictListRejectLabel);
        il.Emit(OpCodes.Br, strictListRawStoreLabel);

        il.MarkLabel(strictListRejectLabel);
        il.Emit(OpCodes.Ldarg_3);
        var strictListSloppyReturnLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, strictListSloppyReturnLabel);
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor,
            "Cannot assign to read only arguments element");
        il.MarkLabel(strictListSloppyReturnLabel);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(strictListRawStoreLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.ListOfObjectNullable);
        il.Emit(OpCodes.Ldloc, strictListIndexLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, inputs.ArrayOperations.SetElement);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(dictLabel);
        // Dictionary string-key write: route to SetPropertyStrict(obj, ToString(idx),
        // value, strictMode) so PDS accessor setters, non-writable data descriptors,
        // and strict TypeErrors are honored identically to named-property writes.
        // Pre-fix this did a raw dict.set_Item, bypassing the writable/setter checks —
        // so under "use strict" `obj[name] = v` on a writable:false property neither
        // threw nor was suppressed, which propertyHelper.js's isWritable probe (it
        // writes via `obj[name] = …`) read back as "writable". (Test262 Object/
        // defineProperty 15.2.3.6-3-181, defineProperties 15.2.3.7-* et al.)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "ToString"));
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3); // strictMode
        il.Emit(OpCodes.Call, objectWrite.PropertyStrict);
        il.Emit(OpCodes.Ret);
    }
}
