using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace SharpTS.Compilation;

/// <summary>
/// Emits the $PropertyDescriptorStore class and supporting types into the compiled assembly.
/// This makes compiled DLLs fully standalone without any runtime dependency on SharpTS.dll.
/// </summary>
public partial class RuntimeEmitter
{
    private readonly record struct DescriptorKeyInputs(
        Type FunctionType, MethodInfo GetMethodInfo, FieldInfo PropertyIdentityField, MethodInfo ForgetConstructorKey,
        FieldInfo? TaskMetadataFlag, FieldInfo? PromiseFieldsFlag);

    /// <summary>
    /// Emits all property descriptor types: $FrozenSealedState, $PrototypeInfo,
    /// $CompiledPropertyDescriptor, and $PropertyDescriptorStore.
    /// </summary>
    private EmittedGuestOwnPropertyRuntime? EmitPropertyDescriptorTypes(ModuleBuilder moduleBuilder, EmittedDescriptorStorageRuntime storage,
        DescriptorKeyInputs keys, Type undefinedType, Type? ownPropertySymbolType = null)
    {
        // Phase 1: Define all types first (for cross-references)
        EmitFrozenSealedStateClass(moduleBuilder, storage);
        EmitPrototypeInfoClass(moduleBuilder, storage);
        EmitCompiledPropertyDescriptorClass(moduleBuilder, storage);
        var own = ownPropertySymbolType == null ? null : DeclareGuestOwnProperties(moduleBuilder, storage.DescriptorType, ownPropertySymbolType);

        // Phase 2: Define $PropertyDescriptorStore (references the above types)
        EmitPropertyDescriptorStoreClass(moduleBuilder, storage, keys, undefinedType, own);
        return own;
    }

    /// <summary>
    /// Emits: internal class $FrozenSealedState { bool IsFrozen, IsSealed, IsExtensible = true }
    /// </summary>
    private void EmitFrozenSealedStateClass(ModuleBuilder moduleBuilder, EmittedDescriptorStorageRuntime storage)
    {
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$FrozenSealedState",
            TypeAttributes.NotPublic | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
            _types.Object
        );

        // Fields
        var isFrozenField = typeBuilder.DefineField("_isFrozen", _types.Boolean, FieldAttributes.Private);
        var isSealedField = typeBuilder.DefineField("_isSealed", _types.Boolean, FieldAttributes.Private);
        var isExtensibleField = typeBuilder.DefineField("_isExtensible", _types.Boolean, FieldAttributes.Private);

        // Constructor - sets IsExtensible = true by default
        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            Type.EmptyTypes
        );
        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, _types.GetConstructor(_types.Object, Type.EmptyTypes)!);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldc_I4_1); // true
        ctorIl.Emit(OpCodes.Stfld, isExtensibleField);
        ctorIl.Emit(OpCodes.Ret);

        // Property: IsFrozen
        EmitAutoProperty(typeBuilder, "IsFrozen", _types.Boolean, isFrozenField);

        // Property: IsSealed
        EmitAutoProperty(typeBuilder, "IsSealed", _types.Boolean, isSealedField);

        // Property: IsExtensible
        EmitAutoProperty(typeBuilder, "IsExtensible", _types.Boolean, isExtensibleField);

        var type = typeBuilder.CreateType()!;
        storage.StateType = type;
        _ = ctor;
        storage.StateIsFrozen = type.GetProperty("IsFrozen")!;
        storage.StateIsSealed = type.GetProperty("IsSealed")!;
        storage.StateIsExtensible = type.GetProperty("IsExtensible")!;
    }

    /// <summary>
    /// Emits: internal class $PrototypeInfo { object? Prototype }
    /// </summary>
    private void EmitPrototypeInfoClass(ModuleBuilder moduleBuilder, EmittedDescriptorStorageRuntime storage)
    {
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$PrototypeInfo",
            TypeAttributes.NotPublic | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
            _types.Object
        );

        // Field
        var prototypeField = typeBuilder.DefineField("_prototype", _types.Object, FieldAttributes.Private);

        // Constructor
        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            Type.EmptyTypes
        );
        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, _types.GetConstructor(_types.Object, Type.EmptyTypes)!);
        ctorIl.Emit(OpCodes.Ret);

        // Property: Prototype
        EmitAutoProperty(typeBuilder, "Prototype", _types.Object, prototypeField);

        var type = typeBuilder.CreateType()!;
        storage.PrototypeInfoType = type;
        _ = ctor;
        storage.PrototypeValue = type.GetProperty("Prototype")!;
    }

    /// <summary>
    /// Emits: public class $CompiledPropertyDescriptor { Value, Getter, Setter, Writable, Enumerable, Configurable }
    /// </summary>
    private void EmitCompiledPropertyDescriptorClass(ModuleBuilder moduleBuilder,
        EmittedDescriptorStorageRuntime storage)
    {
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$CompiledPropertyDescriptor",
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.BeforeFieldInit,
            _types.Object
        );

        // Fields
        var valueField = typeBuilder.DefineField("_value", _types.Object, FieldAttributes.Private);
        var getterField = typeBuilder.DefineField("_getter", _types.Object, FieldAttributes.Private);
        var setterField = typeBuilder.DefineField("_setter", _types.Object, FieldAttributes.Private);
        var writableField = typeBuilder.DefineField("_writable", _types.Boolean, FieldAttributes.Private);
        var enumerableField = typeBuilder.DefineField("_enumerable", _types.Boolean, FieldAttributes.Private);
        var configurableField = typeBuilder.DefineField("_configurable", _types.Boolean, FieldAttributes.Private);

        // Constructor - sets defaults: Writable=true, Enumerable=true, Configurable=true
        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            Type.EmptyTypes
        );
        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, _types.GetConstructor(_types.Object, Type.EmptyTypes)!);
        // Writable = true
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldc_I4_1);
        ctorIl.Emit(OpCodes.Stfld, writableField);
        // Enumerable = true
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldc_I4_1);
        ctorIl.Emit(OpCodes.Stfld, enumerableField);
        // Configurable = true
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Ldc_I4_1);
        ctorIl.Emit(OpCodes.Stfld, configurableField);
        ctorIl.Emit(OpCodes.Ret);

        // Properties
        if (_features.UsesArguments)
            EmitMappedDescriptorValue(typeBuilder, valueField);
        else
            EmitAutoProperty(typeBuilder, "Value", _types.Object, valueField);
        EmitAutoProperty(typeBuilder, "Getter", _types.Object, getterField);
        EmitAutoProperty(typeBuilder, "Setter", _types.Object, setterField);
        EmitAutoProperty(typeBuilder, "Writable", _types.Boolean, writableField);
        EmitAutoProperty(typeBuilder, "Enumerable", _types.Boolean, enumerableField);
        EmitAutoProperty(typeBuilder, "Configurable", _types.Boolean, configurableField);

        var type = typeBuilder.CreateType()!;
        storage.DescriptorType = type;
        storage.DescriptorConstructor = ctor;
        storage.DescriptorValue = type.GetProperty("Value")!;
        if (_features.UsesArguments)
            storage.DescriptorParameterCell = type.GetProperty("ParameterCell")!;
        storage.DescriptorGetter = type.GetProperty("Getter")!;
        storage.DescriptorSetter = type.GetProperty("Setter")!;
        storage.DescriptorWritable = type.GetProperty("Writable")!;
        storage.DescriptorEnumerable = type.GetProperty("Enumerable")!;
        storage.DescriptorConfigurable = type.GetProperty("Configurable")!;
    }

    private void EmitMappedDescriptorValue(TypeBuilder typeBuilder, FieldBuilder valueField)
    {
        var cellType = typeof(IStrongBox);
        var cell = typeBuilder.DefineField("_parameterCell", cellType, FieldAttributes.Private);
        EmitAutoProperty(typeBuilder, "ParameterCell", cellType, cell);

        var value = typeBuilder.DefineProperty("Value", PropertyAttributes.None, _types.Object, null);
        const MethodAttributes attributes = MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig;
        var get = typeBuilder.DefineMethod("get_Value", attributes, _types.Object, Type.EmptyTypes);
        var il = get.GetILGenerator();
        var ordinaryRead = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, cell);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, ordinaryRead);
        il.Emit(OpCodes.Callvirt, typeof(IStrongBox).GetProperty(nameof(IStrongBox.Value))!.GetGetMethod()!);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(ordinaryRead);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, valueField);
        il.Emit(OpCodes.Ret);
        value.SetGetMethod(get);

        var set = typeBuilder.DefineMethod("set_Value", attributes, _types.Void, [_types.Object]);
        il = set.GetILGenerator();
        var ordinaryWrite = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, cell);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, ordinaryWrite);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IStrongBox).GetProperty(nameof(IStrongBox.Value))!.GetSetMethod()!);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(ordinaryWrite);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, valueField);
        il.Emit(OpCodes.Ret);
        value.SetSetMethod(set);
    }

    /// <summary>
    /// Emits: public static class $PropertyDescriptorStore
    /// with ConditionalWeakTable fields and all methods.
    /// </summary>
    private void EmitPropertyDescriptorStoreClass(ModuleBuilder moduleBuilder, EmittedDescriptorStorageRuntime storage,
        DescriptorKeyInputs keys, Type undefinedType, EmittedGuestOwnPropertyRuntime? own = null)
    {
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$PropertyDescriptorStore",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.Object
        );

        // Get ConditionalWeakTable types
        var cwtDescriptors = _types.MakeGenericType(typeof(ConditionalWeakTable<,>),
            _types.Object,
            _types.MakeGenericType(typeof(Dictionary<,>), _types.String, storage.DescriptorType)
        );
        var cwtFrozenSealed = _types.MakeGenericType(typeof(ConditionalWeakTable<,>), _types.Object, storage.StateType);
        var cwtSymbols = _types.MakeGenericType(typeof(ConditionalWeakTable<,>),
            _types.Object,
            _types.MakeGenericType(typeof(Dictionary<,>), _types.Object, _types.Object)
        );
        var cwtPrototype = _types.MakeGenericType(typeof(ConditionalWeakTable<,>), _types.Object, storage.PrototypeInfoType);

        // Static fields
        var descriptorsField = typeBuilder.DefineField(
            "_descriptors",
            cwtDescriptors,
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly
        );
        var frozenSealedField = typeBuilder.DefineField(
            "_frozenSealedState",
            cwtFrozenSealed,
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly
        );
        var symbolStorageField = typeBuilder.DefineField(
            "_symbolStorage",
            cwtSymbols,
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly
        );
        var prototypeStoreField = typeBuilder.DefineField(
            "_prototypeStore",
            cwtPrototype,
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly
        );

        // Static constructor to initialize fields
        var cctor = typeBuilder.DefineTypeInitializer();
        var cctorIl = cctor.GetILGenerator();

        // Get the open generic constructor for ConditionalWeakTable<,>
        var cwtOpenCtor = typeof(ConditionalWeakTable<,>).GetConstructor(Type.EmptyTypes)!;

        // Use TypeBuilder.GetConstructor for generic types containing TypeBuilder-created types
        // _descriptors = new ConditionalWeakTable<...>()
        cctorIl.Emit(OpCodes.Newobj, EmitterTypeHelpers.ResolveConstructor(cwtDescriptors, cwtOpenCtor));
        cctorIl.Emit(OpCodes.Stsfld, descriptorsField);

        // _frozenSealedState = new ConditionalWeakTable<...>()
        cctorIl.Emit(OpCodes.Newobj, EmitterTypeHelpers.ResolveConstructor(cwtFrozenSealed, cwtOpenCtor));
        cctorIl.Emit(OpCodes.Stsfld, frozenSealedField);

        // _symbolStorage = new ConditionalWeakTable<...>()
        cctorIl.Emit(OpCodes.Newobj, _types.GetConstructor(cwtSymbols, Type.EmptyTypes)!);
        cctorIl.Emit(OpCodes.Stsfld, symbolStorageField);

        // _prototypeStore = new ConditionalWeakTable<...>()
        cctorIl.Emit(OpCodes.Newobj, EmitterTypeHelpers.ResolveConstructor(cwtPrototype, cwtOpenCtor));
        cctorIl.Emit(OpCodes.Stsfld, prototypeStoreField);

        cctorIl.Emit(OpCodes.Ret);

        // Store field references for method emission
        _ = descriptorsField;
        _ = frozenSealedField;
        _ = symbolStorageField;
        _ = prototypeStoreField;

        // Get methods from open generic types for use with TypeBuilder.GetMethod
        var cwtOpenType = typeof(ConditionalWeakTable<,>);
        var cwtGetOrCreateValue = cwtOpenType.GetMethod("GetOrCreateValue")!;
        var cwtTryGetValue = cwtOpenType.GetMethod("TryGetValue")!;

        // Get closed methods for each ConditionalWeakTable type
        var frozenSealedGetOrCreate = EmitterTypeHelpers.ResolveMethod(cwtFrozenSealed, cwtGetOrCreateValue);
        var frozenSealedTryGet = EmitterTypeHelpers.ResolveMethod(cwtFrozenSealed, cwtTryGetValue);
        var prototypeGetOrCreate = EmitterTypeHelpers.ResolveMethod(cwtPrototype, cwtGetOrCreateValue);
        var prototypeTryGet = EmitterTypeHelpers.ResolveMethod(cwtPrototype, cwtTryGetValue);
        var descriptorsTryGet = EmitterTypeHelpers.ResolveMethod(cwtDescriptors, cwtTryGetValue);

        // Get Dictionary<string, CompiledPropertyDescriptor> type and methods
        // Must use TypeBuilder.GetMethod since CompiledPropertyDescriptorType is TypeBuilder-created
        var descriptorsDictType = _types.MakeGenericType(typeof(Dictionary<,>), _types.String, storage.DescriptorType);
        var dictOpenType = typeof(Dictionary<,>);
        var dictOpenContainsKey = dictOpenType.GetMethod("ContainsKey")!;
        var dictOpenTryGetValue = dictOpenType.GetMethod("TryGetValue")!;
        var dictOpenSetItem = dictOpenType.GetMethod("set_Item")!;
        var descriptorsDictContainsKey = EmitterTypeHelpers.ResolveMethod(descriptorsDictType, dictOpenContainsKey);
        var descriptorsDictTryGetValue = EmitterTypeHelpers.ResolveMethod(descriptorsDictType, dictOpenTryGetValue);
        var descriptorsDictSetItem = EmitterTypeHelpers.ResolveMethod(descriptorsDictType, dictOpenSetItem);

        // Get _descriptors.GetOrCreateValue method for DefineProperty
        var descriptorsGetOrCreate = EmitterTypeHelpers.ResolveMethod(cwtDescriptors, cwtGetOrCreateValue);

        // Emit all methods
        EmitPDSFreeze(typeBuilder, storage, frozenSealedField, frozenSealedGetOrCreate,
            descriptorsField, descriptorsTryGet, descriptorsDictType);
        EmitPDSSeal(typeBuilder, storage, frozenSealedField, frozenSealedGetOrCreate);
        EmitPDSPreventExtensions(typeBuilder, storage, frozenSealedField, frozenSealedGetOrCreate);
        EmitPDSIsExtensible(typeBuilder, storage, frozenSealedField, frozenSealedTryGet);
        EmitPDSIsFrozen(typeBuilder, storage, frozenSealedField, frozenSealedTryGet);
        EmitPDSIsSealed(typeBuilder, storage, frozenSealedField, frozenSealedTryGet);
        EmitPDSCanAddProperty(typeBuilder, storage, frozenSealedField, frozenSealedTryGet, descriptorsField, descriptorsTryGet, descriptorsDictType, descriptorsDictContainsKey, descriptorsDictTryGetValue, own);
        EmitPDSTryGetGetter(typeBuilder, storage, descriptorsField, descriptorsTryGet, descriptorsDictType, descriptorsDictTryGetValue, keys, undefinedType);
        EmitPDSTryGetSetter(typeBuilder, storage, descriptorsField, descriptorsTryGet, descriptorsDictType, descriptorsDictTryGetValue, keys, undefinedType);
        EmitPDSIsWritable(typeBuilder, storage, frozenSealedField, frozenSealedTryGet, descriptorsField, descriptorsTryGet, descriptorsDictType, descriptorsDictTryGetValue, keys);
        EmitPDSSetPrototype(typeBuilder, storage, prototypeStoreField, prototypeGetOrCreate, keys.TaskMetadataFlag);
        EmitPDSGetPrototype(typeBuilder, storage, prototypeStoreField, prototypeTryGet);
        EmitPDSHasPrototypeEntry(typeBuilder, storage, prototypeStoreField, prototypeTryGet);
        EmitPDSDefineProperty(typeBuilder, storage, descriptorsField, descriptorsGetOrCreate, descriptorsDictType, descriptorsDictSetItem, keys, own);
        EmitPDSDeleteProperty(typeBuilder, storage, descriptorsField, descriptorsTryGet, descriptorsDictType, descriptorsDictContainsKey, keys);
        EmitPDSGetPropertyDescriptor(typeBuilder, storage, descriptorsField, descriptorsTryGet, descriptorsDictType, descriptorsDictTryGetValue, keys);
        EmitPDSHasPropertyDescriptors(typeBuilder, storage, descriptorsField, descriptorsTryGet, descriptorsDictType, keys);
        EmitPDSHasIndexedOwnProperty(typeBuilder, storage, descriptorsField, descriptorsTryGet, descriptorsDictType, keys);
        EmitPDSGetStaticShadow(typeBuilder, storage);
        EmitPDSGetEnumerableExtraKeys(typeBuilder, storage, descriptorsField, descriptorsTryGet, descriptorsDictType, keys);
        EmitPDSGetAllExtraKeys(typeBuilder, storage, descriptorsField, descriptorsTryGet, descriptorsDictType, descriptorsDictTryGetValue, keys);

        var type = typeBuilder.CreateType()!;
        _ = type;
    }

    /// <summary>
    /// Emits: public static void Freeze(object obj)
    /// </summary>
    private void EmitPDSFreeze(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder frozenSealedField, MethodInfo getOrCreateValue,
        FieldBuilder descriptorsField, MethodInfo descriptorsTryGet, Type descriptorsDictType)
    {
        var method = typeBuilder.DefineMethod(
            "Freeze",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object]
        );
        storage.Freeze = method;

        var il = method.GetILGenerator();
        var stateLocal = il.DeclareLocal(storage.StateType);

        if (storage.DescriptorParameterCell is { } parameterCell)
            EmitFreezeMappedArgumentDescriptors(il, storage, parameterCell, descriptorsField, descriptorsTryGet, descriptorsDictType);

        // var state = _frozenSealedState.GetOrCreateValue(obj);
        il.Emit(OpCodes.Ldsfld, frozenSealedField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, getOrCreateValue);
        il.Emit(OpCodes.Stloc, stateLocal);

        // state.IsFrozen = true
        il.Emit(OpCodes.Ldloc, stateLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, storage.StateIsFrozen.GetSetMethod()!);

        // state.IsSealed = true
        il.Emit(OpCodes.Ldloc, stateLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, storage.StateIsSealed.GetSetMethod()!);

        // state.IsExtensible = false
        il.Emit(OpCodes.Ldloc, stateLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, storage.StateIsExtensible.GetSetMethod()!);

        il.Emit(OpCodes.Ret);
    }

    private void EmitFreezeMappedArgumentDescriptors(ILGenerator il, EmittedDescriptorStorageRuntime storage,
        PropertyInfo parameterCell, FieldBuilder descriptorsField, MethodInfo descriptorsTryGet, Type descriptorsDictType)
    {
        // Only arguments objects have mapped descriptors, and their carrier
        // is a List. Snapshot live values before freezing makes them immutable.
        var done = il.DefineLabel();
        var descriptors = il.DeclareLocal(descriptorsDictType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, descriptors);
        il.Emit(OpCodes.Callvirt, descriptorsTryGet);
        il.Emit(OpCodes.Brfalse, done);

        var pairType = _types.MakeGenericType(typeof(KeyValuePair<,>), _types.String, storage.DescriptorType);
        var enumeratorType = _types.MakeGenericType(typeof(Dictionary<,>.Enumerator), _types.String, storage.DescriptorType);
        var enumerator = il.DeclareLocal(enumeratorType);
        var pair = il.DeclareLocal(pairType);
        var descriptor = il.DeclareLocal(storage.DescriptorType);
        var value = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, descriptors);
        il.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(descriptorsDictType, typeof(Dictionary<,>).GetMethod("GetEnumerator")!));
        il.Emit(OpCodes.Stloc, enumerator);
        var loop = il.DefineLabel();
        var dispose = il.DefineLabel();
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloca, enumerator);
        il.Emit(OpCodes.Call, EmitterTypeHelpers.ResolveMethod(enumeratorType, typeof(Dictionary<,>.Enumerator).GetMethod("MoveNext")!));
        il.Emit(OpCodes.Brfalse, dispose);
        il.Emit(OpCodes.Ldloca, enumerator);
        il.Emit(OpCodes.Call, EmitterTypeHelpers.ResolveMethod(enumeratorType, typeof(Dictionary<,>.Enumerator).GetProperty("Current")!.GetGetMethod()!));
        il.Emit(OpCodes.Stloc, pair);
        il.Emit(OpCodes.Ldloca, pair);
        il.Emit(OpCodes.Call, EmitterTypeHelpers.ResolveMethod(pairType, typeof(KeyValuePair<,>).GetProperty("Value")!.GetGetMethod()!));
        il.Emit(OpCodes.Stloc, descriptor);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, parameterCell.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, loop);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, storage.DescriptorValue.GetGetMethod()!);
        il.Emit(OpCodes.Stloc, value);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Callvirt, parameterCell.GetSetMethod()!);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Callvirt, storage.DescriptorValue.GetSetMethod()!);
        il.Emit(OpCodes.Br, loop);
        il.MarkLabel(dispose);
        il.Emit(OpCodes.Ldloca, enumerator);
        il.Emit(OpCodes.Call, EmitterTypeHelpers.ResolveMethod(enumeratorType, typeof(Dictionary<,>.Enumerator).GetMethod("Dispose")!));
        il.MarkLabel(done);
    }

    /// <summary>
    /// Emits: public static void Seal(object obj)
    /// </summary>
    private void EmitPDSSeal(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder frozenSealedField, MethodInfo getOrCreateValue)
    {
        var method = typeBuilder.DefineMethod(
            "Seal",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object]
        );
        storage.Seal = method;

        var il = method.GetILGenerator();
        var stateLocal = il.DeclareLocal(storage.StateType);

        // var state = _frozenSealedState.GetOrCreateValue(obj);
        il.Emit(OpCodes.Ldsfld, frozenSealedField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, getOrCreateValue);
        il.Emit(OpCodes.Stloc, stateLocal);

        // state.IsSealed = true
        il.Emit(OpCodes.Ldloc, stateLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, storage.StateIsSealed.GetSetMethod()!);

        // state.IsExtensible = false
        il.Emit(OpCodes.Ldloc, stateLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, storage.StateIsExtensible.GetSetMethod()!);

        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static void PreventExtensions(object obj)
    /// </summary>
    private void EmitPDSPreventExtensions(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder frozenSealedField, MethodInfo getOrCreateValue)
    {
        var method = typeBuilder.DefineMethod(
            "PreventExtensions",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object]
        );
        storage.PreventExtensions = method;

        var il = method.GetILGenerator();
        var stateLocal = il.DeclareLocal(storage.StateType);

        // var state = _frozenSealedState.GetOrCreateValue(obj);
        il.Emit(OpCodes.Ldsfld, frozenSealedField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, getOrCreateValue);
        il.Emit(OpCodes.Stloc, stateLocal);

        // state.IsExtensible = false
        il.Emit(OpCodes.Ldloc, stateLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, storage.StateIsExtensible.GetSetMethod()!);

        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool IsExtensible(object obj)
    /// </summary>
    private void EmitPDSIsExtensible(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder frozenSealedField, MethodInfo tryGetValue)
    {
        var method = typeBuilder.DefineMethod(
            "IsExtensible",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object]
        );
        storage.IsExtensible = method;

        var il = method.GetILGenerator();
        var stateLocal = il.DeclareLocal(storage.StateType);
        var returnTrueLabel = il.DefineLabel();

        // if (_frozenSealedState.TryGetValue(obj, out var state))
        il.Emit(OpCodes.Ldsfld, frozenSealedField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, stateLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue);
        il.Emit(OpCodes.Brfalse, returnTrueLabel);

        // return state.IsExtensible
        il.Emit(OpCodes.Ldloc, stateLocal);
        il.Emit(OpCodes.Callvirt, storage.StateIsExtensible.GetGetMethod()!);
        il.Emit(OpCodes.Ret);

        // return true (default)
        il.MarkLabel(returnTrueLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool IsFrozen(object obj)
    /// </summary>
    private void EmitPDSIsFrozen(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder frozenSealedField, MethodInfo tryGetValue)
    {
        var method = typeBuilder.DefineMethod(
            "IsFrozen",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object]
        );
        storage.IsFrozen = method;

        var il = method.GetILGenerator();
        var stateLocal = il.DeclareLocal(storage.StateType);
        var returnFalseLabel = il.DefineLabel();

        // if (_frozenSealedState.TryGetValue(obj, out var state) && state.IsFrozen)
        il.Emit(OpCodes.Ldsfld, frozenSealedField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, stateLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue);
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        il.Emit(OpCodes.Ldloc, stateLocal);
        il.Emit(OpCodes.Callvirt, storage.StateIsFrozen.GetGetMethod()!);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnFalseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool IsSealed(object obj)
    /// </summary>
    private void EmitPDSIsSealed(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder frozenSealedField, MethodInfo tryGetValue)
    {
        var method = typeBuilder.DefineMethod(
            "IsSealed",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object]
        );
        storage.IsSealed = method;

        var il = method.GetILGenerator();
        var stateLocal = il.DeclareLocal(storage.StateType);
        var returnFalseLabel = il.DefineLabel();

        // if (_frozenSealedState.TryGetValue(obj, out var state) && state.IsSealed)
        il.Emit(OpCodes.Ldsfld, frozenSealedField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, stateLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue);
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        il.Emit(OpCodes.Ldloc, stateLocal);
        il.Emit(OpCodes.Callvirt, storage.StateIsSealed.GetGetMethod()!);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnFalseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool CanAddProperty(object obj, string propertyKey)
    /// </summary>
    private void EmitPDSCanAddProperty(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder frozenSealedField, MethodInfo frozenSealedTryGet, FieldBuilder descriptorsField,
        MethodInfo descriptorsTryGet, Type descriptorsDictType, MethodInfo descriptorsDictContainsKey,
        MethodInfo descriptorsDictTryGetValue, EmittedGuestOwnPropertyRuntime? own = null)
    {
        var method = typeBuilder.DefineMethod(
            "CanAddProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.String]
        );
        storage.CanAddProperty = method;

        var il = method.GetILGenerator();
        var stateLocal = il.DeclareLocal(storage.StateType);
        var returnTrueLabel = il.DefineLabel();
        var checkListLabel = il.DefineLabel();
        var checkDescriptorsLabel = il.DefineLabel();
        var returnFalseLabel = il.DefineLabel();

        // if (!_frozenSealedState.TryGetValue(obj, out var state)) return true
        il.Emit(OpCodes.Ldsfld, frozenSealedField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, stateLocal);
        il.Emit(OpCodes.Callvirt, frozenSealedTryGet);
        il.Emit(OpCodes.Brfalse, returnTrueLabel);

        // if (state.IsExtensible) return true
        il.Emit(OpCodes.Ldloc, stateLocal);
        il.Emit(OpCodes.Callvirt, storage.StateIsExtensible.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, returnTrueLabel);

        if (own != null)
        {
            var legacy = EmitGuestOwnReceiverGuard(il, own, () => il.Emit(OpCodes.Ldarg_0));
            il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Castclass, own.Contract); il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, own.GetOwnDescriptor); il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Cgt_Un); il.Emit(OpCodes.Ret);
            il.MarkLabel(legacy);
        }

        // Not extensible - check if property already exists
        // If the backing dictionary contains the key, the property exists.
        // Accessor-only properties deliberately have no backing entry, though,
        // so a miss must still consult the descriptor store below.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brfalse, checkListLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String));
        il.Emit(OpCodes.Brtrue, returnTrueLabel);
        il.Emit(OpCodes.Br, checkDescriptorsLabel);

        // if (obj is List<object?> list)
        il.MarkLabel(checkListLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brfalse, checkDescriptorsLabel);

        // For arrays, check if numeric index within bounds
        var indexLocal = il.DeclareLocal(_types.Int32);
        var parseSuccessLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, indexLocal);
        il.Emit(OpCodes.Call, typeof(int).GetMethod("TryParse", [typeof(string), typeof(int).MakeByRefType()])!);
        il.Emit(OpCodes.Brfalse, checkDescriptorsLabel);

        // index >= 0 && index < list.Count
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Blt, checkDescriptorsLabel);

        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "get_Count"));
        il.Emit(OpCodes.Bge, checkDescriptorsLabel);

        // Only canonical index text denotes an existing physical slot. Other
        // spellings need their own named descriptor even when they parse to it.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, indexLocal);
        il.Emit(OpCodes.Call, _types.GetProperty(typeof(System.Globalization.CultureInfo), "InvariantCulture").GetGetMethod()!);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Int32, "ToString", typeof(IFormatProvider)));
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brfalse, checkDescriptorsLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        // Check descriptors dictionary
        il.MarkLabel(checkDescriptorsLabel);
        var descriptorsDictLocal = il.DeclareLocal(descriptorsDictType);

        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, descriptorsDictLocal);
        il.Emit(OpCodes.Callvirt, descriptorsTryGet);
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        il.Emit(OpCodes.Ldloc, descriptorsDictLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, descriptorsDictContainsKey);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnFalseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnTrueLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool TryGetGetter(object obj, string propertyKey, out object? getter)
    /// </summary>
    private void EmitPDSTryGetGetter(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder descriptorsField, MethodInfo descriptorsTryGet, Type descriptorsDictType,
        MethodInfo descriptorsDictTryGetValue, DescriptorKeyInputs keys, Type undefinedType)
    {
        var method = typeBuilder.DefineMethod(
            "TryGetGetter",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.String, _types.Object.MakeByRefType()]
        );
        storage.TryGetGetter = method;

        var il = method.GetILGenerator();
        var descriptorsDictLocal = il.DeclareLocal(descriptorsDictType);
        var descriptorLocal = il.DeclareLocal(storage.DescriptorType);
        var returnFalseLabel = il.DefineLabel();
        var keyLocal = il.DeclareLocal(_types.Object);
        EmitNormalizePDSKey(il, keys, keyLocal);

        // if (!_descriptors.TryGetValue(key, out var descriptors)) goto returnFalse
        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, descriptorsDictLocal);
        il.Emit(OpCodes.Callvirt, descriptorsTryGet);
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        // if (!descriptors.TryGetValue(propertyKey, out var descriptor)) goto returnFalse
        il.Emit(OpCodes.Ldloc, descriptorsDictLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, descriptorLocal);
        il.Emit(OpCodes.Callvirt, descriptorsDictTryGetValue);
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        // if (descriptor.Getter == null) goto returnFalse
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Callvirt, storage.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        // A getter slot holding JS-undefined marks an accessor descriptor whose
        // `get` is explicitly `undefined` (e.g. `Object.defineProperty(o, "p",
        // { set() {} })`): the slot is non-null only so the descriptor stays
        // classified as an accessor. It is NOT an invokable getter — reading the
        // property must yield undefined, never Invoke() the sentinel. Treat it as
        // "no getter" so callers fall through to the descriptor's undefined value
        // instead of throwing "undefined is not a function".
        // (Test262 Object.{defineProperty,defineProperties,create} 15.2.3.6-3-215..217 et al.)
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Callvirt, storage.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, returnFalseLabel);

        // getter = descriptor.Getter; return true
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Callvirt, storage.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Stind_Ref);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        // getter = null; return false
        il.MarkLabel(returnFalseLabel);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stind_Ref);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool TryGetSetter(object obj, string propertyKey, out object? setter)
    /// </summary>
    private void EmitPDSTryGetSetter(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder descriptorsField, MethodInfo descriptorsTryGet, Type descriptorsDictType,
        MethodInfo descriptorsDictTryGetValue, DescriptorKeyInputs keys, Type undefinedType)
    {
        var method = typeBuilder.DefineMethod(
            "TryGetSetter",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.String, _types.Object.MakeByRefType()]
        );
        storage.TryGetSetter = method;

        var il = method.GetILGenerator();
        var descriptorsDictLocal = il.DeclareLocal(descriptorsDictType);
        var descriptorLocal = il.DeclareLocal(storage.DescriptorType);
        var returnFalseLabel = il.DefineLabel();
        var keyLocal = il.DeclareLocal(_types.Object);
        EmitNormalizePDSKey(il, keys, keyLocal);

        // if (!_descriptors.TryGetValue(key, out var descriptors)) goto returnFalse
        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, descriptorsDictLocal);
        il.Emit(OpCodes.Callvirt, descriptorsTryGet);
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        // if (!descriptors.TryGetValue(propertyKey, out var descriptor)) goto returnFalse
        il.Emit(OpCodes.Ldloc, descriptorsDictLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, descriptorLocal);
        il.Emit(OpCodes.Callvirt, descriptorsDictTryGetValue);
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        // if (descriptor.Setter == null) goto returnFalse
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Callvirt, storage.DescriptorSetter.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, returnFalseLabel);

        // Explicit undefined retains the accessor descriptor's presence, but
        // does not supply a callable setter. Writers still apply the stored
        // descriptor's sloppy/strict rejection policy after this lookup misses.
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Callvirt, storage.DescriptorSetter.GetGetMethod()!);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, returnFalseLabel);

        // setter = descriptor.Setter; return true
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Callvirt, storage.DescriptorSetter.GetGetMethod()!);
        il.Emit(OpCodes.Stind_Ref);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        // setter = null; return false
        il.MarkLabel(returnFalseLabel);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stind_Ref);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool IsWritable(object obj, string propertyKey)
    /// </summary>
    private void EmitPDSIsWritable(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder frozenSealedField, MethodInfo frozenSealedTryGet, FieldBuilder descriptorsField,
        MethodInfo descriptorsTryGet, Type descriptorsDictType, MethodInfo descriptorsDictTryGetValue,
        DescriptorKeyInputs keys)
    {
        var method = typeBuilder.DefineMethod(
            "IsWritable",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.String]
        );
        storage.IsWritable = method;

        var il = method.GetILGenerator();
        var stateLocal = il.DeclareLocal(storage.StateType);
        var descriptorsDictLocal = il.DeclareLocal(descriptorsDictType);
        var descriptorLocal = il.DeclareLocal(storage.DescriptorType);
        var returnTrueLabel = il.DefineLabel();
        var returnFalseLabel = il.DefineLabel();
        var checkDescriptorsLabel = il.DefineLabel();

        // Frozen objects are never writable
        il.Emit(OpCodes.Ldsfld, frozenSealedField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, stateLocal);
        il.Emit(OpCodes.Callvirt, frozenSealedTryGet);
        il.Emit(OpCodes.Brfalse, checkDescriptorsLabel);

        il.Emit(OpCodes.Ldloc, stateLocal);
        il.Emit(OpCodes.Callvirt, storage.StateIsFrozen.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, returnFalseLabel);

        // Check descriptors
        il.MarkLabel(checkDescriptorsLabel);
        var keyLocal = il.DeclareLocal(_types.Object);
        EmitNormalizePDSKey(il, keys, keyLocal);
        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, descriptorsDictLocal);
        il.Emit(OpCodes.Callvirt, descriptorsTryGet);
        il.Emit(OpCodes.Brfalse, returnTrueLabel);

        il.Emit(OpCodes.Ldloc, descriptorsDictLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, descriptorLocal);
        il.Emit(OpCodes.Callvirt, descriptorsDictTryGetValue);
        il.Emit(OpCodes.Brfalse, returnTrueLabel);

        // return descriptor.Writable
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Callvirt, storage.DescriptorWritable.GetGetMethod()!);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnFalseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnTrueLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
    }

    // Console inspection must check both carrier types and both stores.
    // Keep this separate from the await guard so symbol storage on a wrapper
    // never deoptimizes awaiting unrelated tasks.
    private void EmitMarkPromiseFields(ILGenerator il, FieldInfo? flag)
    {
        if (flag == null) return;
        var mark = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.TaskOfObject);
        il.Emit(OpCodes.Brtrue, mark);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, flag.DeclaringType!);
        il.Emit(OpCodes.Brfalse, done);
        il.MarkLabel(mark);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Stsfld, flag);
        il.MarkLabel(done);
    }

    // Await can skip both weak-table probes until the first write to a
    // Task. Never reset this flag, even when a property is later deleted.
    private void EmitMarkTaskMetadata(ILGenerator il, FieldInfo? flag)
    {
        if (flag is null || _emitHosted || _features.UsesPromisePrototypeMutation)
            return;

        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.TaskOfObject);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Stsfld, flag);
        il.MarkLabel(done);
    }

    /// <summary>
    /// Emits: public static void SetPrototype(object obj, object? proto)
    /// </summary>
    private void EmitPDSSetPrototype(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder prototypeStoreField, MethodInfo getOrCreateValue, FieldInfo? taskMetadataFlag)
    {
        var method = typeBuilder.DefineMethod(
            "SetPrototype",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object, _types.Object]
        );
        storage.SetPrototype = method;

        var il = method.GetILGenerator();
        var infoLocal = il.DeclareLocal(storage.PrototypeInfoType);

        EmitMarkTaskMetadata(il, taskMetadataFlag);
        // var info = _prototypeStore.GetOrCreateValue(obj);
        il.Emit(OpCodes.Ldsfld, prototypeStoreField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, getOrCreateValue);
        il.Emit(OpCodes.Stloc, infoLocal);

        // info.Prototype = proto;
        il.Emit(OpCodes.Ldloc, infoLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, storage.PrototypeValue.GetSetMethod()!);

        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static object? GetPrototype(object obj)
    /// </summary>
    private void EmitPDSGetPrototype(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder prototypeStoreField, MethodInfo tryGetValue)
    {
        var method = typeBuilder.DefineMethod(
            "GetPrototype",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object]
        );
        storage.GetPrototype = method;

        var il = method.GetILGenerator();
        var infoLocal = il.DeclareLocal(storage.PrototypeInfoType);
        var returnNullLabel = il.DefineLabel();

        // if (!_prototypeStore.TryGetValue(obj, out var info)) return null
        il.Emit(OpCodes.Ldsfld, prototypeStoreField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, infoLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue);
        il.Emit(OpCodes.Brfalse, returnNullLabel);

        // return info.Prototype
        il.Emit(OpCodes.Ldloc, infoLocal);
        il.Emit(OpCodes.Callvirt, storage.PrototypeValue.GetGetMethod()!);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnNullLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool HasPrototypeEntry(object obj). Returns true
    /// iff the prototype store contains an entry for <paramref name="obj"/>,
    /// regardless of whether the stored value is null. Used by
    /// Object.getPrototypeOf to distinguish "no entry" (fall through to default
    /// prototype fallback) from "entry exists with null value" (e.g.
    /// Object.create(null) — must return null, not Object.prototype).
    /// </summary>
    private void EmitPDSHasPrototypeEntry(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder prototypeStoreField, MethodInfo tryGetValue)
    {
        var method = typeBuilder.DefineMethod(
            "HasPrototypeEntry",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object]
        );
        storage.HasPrototypeEntry = method;

        var il = method.GetILGenerator();
        var infoLocal = il.DeclareLocal(storage.PrototypeInfoType);

        il.Emit(OpCodes.Ldsfld, prototypeStoreField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, infoLocal);
        il.Emit(OpCodes.Callvirt, tryGetValue);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool DefineProperty(object obj, string propertyKey, $CompiledPropertyDescriptor descriptor)
    /// Returns true if property was defined successfully, false if object is not extensible and property doesn't exist.
    /// </summary>
    private void EmitPDSDefineProperty(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder descriptorsField, MethodInfo descriptorsGetOrCreate, Type descriptorsDictType,
        MethodInfo descriptorsDictSetItem, DescriptorKeyInputs keys, EmittedGuestOwnPropertyRuntime? own = null)
    {
        var method = typeBuilder.DefineMethod(
            "DefineProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.String, storage.DescriptorType]
        );
        storage.DefineProperty = method;

        var il = method.GetILGenerator();
        var dictLocal = il.DeclareLocal(descriptorsDictType);
        var keyLocal = il.DeclareLocal(_types.Object);
        EmitNormalizePDSKey(il, keys, keyLocal);

        // OrdinaryDefineOwnProperty cannot create a new property on a
        // non-extensible receiver. Existing backing or descriptor properties
        // remain redefinable and are recognized by CanAddProperty.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, storage.CanAddProperty);
        var canDefinePropertyLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, canDefinePropertyLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(canDefinePropertyLabel);

        // Ordinary definition callers which resolve synthesized own slots have
        // already checked extensibility and descriptor compatibility. They must
        // not repeat a carrier-only existence check at the storage boundary.
        var store = typeBuilder.DefineMethod("DefineValidatedProperty",
            MethodAttributes.Assembly | MethodAttributes.Static, _types.Boolean,
            [_types.Object, _types.String, storage.DescriptorType]);
        storage.DefineValidatedProperty = store;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, store);
        il.Emit(OpCodes.Ret);
        il = store.GetILGenerator();
        dictLocal = il.DeclareLocal(descriptorsDictType);
        keyLocal = il.DeclareLocal(_types.Object);
        EmitNormalizePDSKey(il, keys, keyLocal);

        EmitMarkTaskMetadata(il, keys.TaskMetadataFlag);
        EmitMarkPromiseFields(il, keys.PromiseFieldsFlag);
        // var descriptors = _descriptors.GetOrCreateValue(key);
        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Callvirt, descriptorsGetOrCreate);
        il.Emit(OpCodes.Stloc, dictLocal);

        // descriptors[propertyKey] = descriptor;
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Callvirt, descriptorsDictSetItem);
        EmitGuestOwnMutation(il, own, false, () => il.Emit(OpCodes.Ldarg_0), () => il.Emit(OpCodes.Ldarg_1));

        // return true
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool DeleteProperty(object obj, string propertyKey)
    /// Removes the property's descriptor from the per-object dict (if present).
    /// Returns true on successful removal or when the descriptor wasn't there.
    /// Non-configurable descriptors must be filtered by callers — this helper
    /// is the unconditional removal step. PDS doesn't track per-property
    /// configurability separately from the descriptor itself, so the caller
    /// reads the descriptor first via GetPropertyDescriptor for that check.
    /// </summary>
    private void EmitPDSDeleteProperty(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder descriptorsField, MethodInfo descriptorsTryGet, Type descriptorsDictType,
        MethodInfo descriptorsDictContainsKey, DescriptorKeyInputs keys)
    {
        var method = typeBuilder.DefineMethod(
            "DeleteProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.String]
        );
        storage.DeleteProperty = method;

        var il = method.GetILGenerator();
        var dictLocal = il.DeclareLocal(descriptorsDictType);
        var keyLocal = il.DeclareLocal(_types.Object);
        EmitNormalizePDSKey(il, keys, keyLocal);

        // if (!_descriptors.TryGetValue(key, out dict)) return true (nothing to delete)
        il.Emit(OpCodes.Ldloc, keyLocal); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Call, keys.ForgetConstructorKey);
        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, dictLocal);
        il.Emit(OpCodes.Callvirt, descriptorsTryGet);
        var hasDictLabel = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, hasDictLabel);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(hasDictLabel);

        // dict.Remove(propertyKey)
        var removeMethod = EmitterTypeHelpers.ResolveMethod(descriptorsDictType,
            typeof(Dictionary<,>).GetMethod("Remove", [typeof(Dictionary<,>).GetGenericArguments()[0]])!);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, removeMethod);
        var unchangedLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, unchangedLabel);

        // Dictionary reuses removed entry slots. Compact only after a real
        // deletion so a recreated property receives a new creation position,
        // preserving surviving descriptor instances and their current order.
        var dictionaryInterface = _types.MakeGenericType(typeof(IDictionary<,>),
            typeof(Dictionary<,>).GetGenericArguments());
        // Persisted emission retains the descriptor TypeBuilder; in-memory
        // emission has baked it and requires the closed interface signature.
        var copyConstructor = storage.DescriptorType is TypeBuilder
            ? EmitterTypeHelpers.ResolveConstructor(descriptorsDictType,
                typeof(Dictionary<,>).GetConstructor([dictionaryInterface])!)
            : _types.GetConstructor(descriptorsDictType,
                _types.MakeGenericType(typeof(IDictionary<,>), _types.String, storage.DescriptorType));
        var weakTableArguments = typeof(ConditionalWeakTable<,>).GetGenericArguments();
        var compactLocal = il.DeclareLocal(descriptorsDictType);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Newobj, copyConstructor);
        il.Emit(OpCodes.Stloc, compactLocal);
        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(descriptorsField.FieldType,
            typeof(ConditionalWeakTable<,>).GetMethod("Remove", [weakTableArguments[0]])!));
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloc, compactLocal);
        il.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(descriptorsField.FieldType,
            typeof(ConditionalWeakTable<,>).GetMethod("Add", weakTableArguments)!));

        il.MarkLabel(unchangedLabel);
        // DeleteProperty returns true on success or absence.
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static $CompiledPropertyDescriptor? GetPropertyDescriptor(object obj, string propertyKey)
    /// Returns the property descriptor if found, null otherwise.
    /// </summary>
    private void EmitPDSGetPropertyDescriptor(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder descriptorsField, MethodInfo descriptorsTryGet, Type descriptorsDictType,
        MethodInfo descriptorsDictTryGetValue, DescriptorKeyInputs keys)
    {
        var method = typeBuilder.DefineMethod(
            "GetPropertyDescriptor",
            MethodAttributes.Public | MethodAttributes.Static,
            storage.DescriptorType,
            [_types.Object, _types.String]
        );
        storage.GetPropertyDescriptor = method;

        var il = method.GetILGenerator();
        var descriptorsDictLocal = il.DeclareLocal(descriptorsDictType);
        var descriptorLocal = il.DeclareLocal(storage.DescriptorType);
        var returnNullLabel = il.DefineLabel();
        var keyLocal = il.DeclareLocal(_types.Object);
        EmitNormalizePDSKey(il, keys, keyLocal);

        // if (!_descriptors.TryGetValue(key, out var descriptors)) return null
        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, descriptorsDictLocal);
        il.Emit(OpCodes.Callvirt, descriptorsTryGet);
        il.Emit(OpCodes.Brfalse, returnNullLabel);

        // if (!descriptors.TryGetValue(propertyKey, out var descriptor)) return null
        il.Emit(OpCodes.Ldloc, descriptorsDictLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, descriptorLocal);
        il.Emit(OpCodes.Callvirt, descriptorsDictTryGetValue);
        il.Emit(OpCodes.Brfalse, returnNullLabel);

        // return descriptor
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Ret);

        // return null
        il.MarkLabel(returnNullLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool HasPropertyDescriptors(object obj).
    /// This shape-only query lets callers retain direct dictionary operations
    /// until defineProperty/accessor metadata is actually attached to an object.
    /// A stale empty descriptor table is conservatively reported as present.
    /// </summary>
    private void EmitPDSHasPropertyDescriptors(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder descriptorsField, MethodInfo descriptorsTryGet, Type descriptorsDictType,
        DescriptorKeyInputs keys)
    {
        var method = typeBuilder.DefineMethod(
            "HasPropertyDescriptors",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object]);
        storage.HasPropertyDescriptors = method;

        var il = method.GetILGenerator();
        var descriptorsLocal = il.DeclareLocal(descriptorsDictType);
        var keyLocal = il.DeclareLocal(_types.Object);
        EmitNormalizePDSKey(il, keys, keyLocal);

        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, descriptorsLocal);
        il.Emit(OpCodes.Callvirt, descriptorsTryGet);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static bool HasIndexedOwnProperty(object obj, int exclusiveLength).
    /// Checks descriptor keys and ordinary dictionary keys without invoking any
    /// getter. This is the cheap shape query used by guarded dense-array paths.
    /// </summary>
    private void EmitPDSHasIndexedOwnProperty(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder descriptorsField, MethodInfo descriptorsTryGet, Type descriptorsDictType,
        DescriptorKeyInputs keys)
    {
        var method = typeBuilder.DefineMethod(
            "HasIndexedOwnProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.Int32]);
        storage.HasIndexedOwnProperty = method;

        var il = method.GetILGenerator();
        var next = typeBuilder.DefineMethod("NextIndexedOwnProperty",
            MethodAttributes.Assembly | MethodAttributes.Static, _types.Int64,
            [_types.Object, _types.Int64, _types.Int64]);
        storage.NextIndexedOwnProperty = next;

        // The dense guard only needs to know whether the range is empty.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I8, 0L);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Call, next);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Clt);
        il.Emit(OpCodes.Ret);

        // Find the first possible indexed property in [start, end), or
        // return end. A numeric-looking name may cause a harmless extra
        // probe. Only the ordinary HasProperty/Get path runs guest code.
        il = next.GetILGenerator();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Bge, done);

        var tryParse = typeof(uint).GetMethod(
            nameof(uint.TryParse), [typeof(string), typeof(uint).MakeByRefType()])!;
        var parsedIndex = il.DeclareLocal(_types.UInt32);
        var keyLocal = il.DeclareLocal(_types.Object);
        EmitNormalizePDSKey(il, keys, keyLocal);

        // First scan explicitly-defined descriptor keys for the receiver.
        var descriptorsLocal = il.DeclareLocal(descriptorsDictType);
        var scanOrdinaryDictionary = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, descriptorsLocal);
        il.Emit(OpCodes.Callvirt, descriptorsTryGet);
        il.Emit(OpCodes.Brfalse, scanOrdinaryDictionary);

        var descriptorKvpType = _types.MakeGenericType(
            typeof(KeyValuePair<,>), _types.String, storage.DescriptorType);
        var descriptorEnumeratorType = _types.MakeGenericType(
            typeof(Dictionary<,>.Enumerator), _types.String, storage.DescriptorType);
        var descriptorGetEnumerator = EmitterTypeHelpers.ResolveMethod(
            descriptorsDictType, typeof(Dictionary<,>).GetMethod("GetEnumerator")!);
        var descriptorMoveNext = EmitterTypeHelpers.ResolveMethod(
            descriptorEnumeratorType, typeof(Dictionary<,>.Enumerator).GetMethod("MoveNext")!);
        var descriptorCurrent = EmitterTypeHelpers.ResolveMethod(
            descriptorEnumeratorType,
            typeof(Dictionary<,>.Enumerator).GetProperty("Current")!.GetGetMethod()!);
        var descriptorDispose = EmitterTypeHelpers.ResolveMethod(
            descriptorEnumeratorType, typeof(Dictionary<,>.Enumerator).GetMethod("Dispose")!);
        var descriptorKeyGetter = EmitterTypeHelpers.ResolveMethod(
            descriptorKvpType, typeof(KeyValuePair<,>).GetProperty("Key")!.GetGetMethod()!);
        var descriptorEnumerator = il.DeclareLocal(descriptorEnumeratorType);
        var descriptorKvp = il.DeclareLocal(descriptorKvpType);
        var descriptorKey = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldloc, descriptorsLocal);
        il.Emit(OpCodes.Callvirt, descriptorGetEnumerator);
        il.Emit(OpCodes.Stloc, descriptorEnumerator);

        var descriptorLoop = il.DefineLabel();
        var descriptorDone = il.DefineLabel();
        il.MarkLabel(descriptorLoop);
        il.Emit(OpCodes.Ldloca, descriptorEnumerator);
        il.Emit(OpCodes.Call, descriptorMoveNext);
        il.Emit(OpCodes.Brfalse, descriptorDone);
        il.Emit(OpCodes.Ldloca, descriptorEnumerator);
        il.Emit(OpCodes.Call, descriptorCurrent);
        il.Emit(OpCodes.Stloc, descriptorKvp);
        il.Emit(OpCodes.Ldloca, descriptorKvp);
        il.Emit(OpCodes.Call, descriptorKeyGetter);
        il.Emit(OpCodes.Stloc, descriptorKey);
        ConsiderKey(descriptorKey, descriptorLoop);
        il.Emit(OpCodes.Br, descriptorLoop);
        il.MarkLabel(descriptorDone);
        il.Emit(OpCodes.Ldloca, descriptorEnumerator);
        il.Emit(OpCodes.Call, descriptorDispose);

        // Then scan value-backed own keys when the object is an ordinary dict
        // (the representation used by Array/Object.prototype in compiled code).
        il.MarkLabel(scanOrdinaryDictionary);
        var ordinaryDictionary = il.DeclareLocal(_types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Stloc, ordinaryDictionary);
        il.Emit(OpCodes.Ldloc, ordinaryDictionary);
        il.Emit(OpCodes.Brfalse, done);

        var ordinaryKvpType = _types.MakeGenericType(
            typeof(KeyValuePair<,>), _types.String, _types.Object);
        var ordinaryEnumeratorType = _types.MakeGenericType(
            typeof(Dictionary<,>.Enumerator), _types.String, _types.Object);
        var ordinaryEnumerator = il.DeclareLocal(ordinaryEnumeratorType);
        var ordinaryKvp = il.DeclareLocal(ordinaryKvpType);
        var ordinaryKey = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldloc, ordinaryDictionary);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.DictionaryStringObject, "GetEnumerator", Type.EmptyTypes));
        il.Emit(OpCodes.Stloc, ordinaryEnumerator);

        var ordinaryLoop = il.DefineLabel();
        var ordinaryDone = il.DefineLabel();
        il.MarkLabel(ordinaryLoop);
        il.Emit(OpCodes.Ldloca, ordinaryEnumerator);
        il.Emit(OpCodes.Call, _types.GetMethod(
            ordinaryEnumeratorType, "MoveNext", Type.EmptyTypes));
        il.Emit(OpCodes.Brfalse, ordinaryDone);
        il.Emit(OpCodes.Ldloca, ordinaryEnumerator);
        il.Emit(OpCodes.Call, _types.GetProperty(
            ordinaryEnumeratorType, "Current").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, ordinaryKvp);
        il.Emit(OpCodes.Ldloca, ordinaryKvp);
        il.Emit(OpCodes.Call, _types.GetProperty(ordinaryKvpType, "Key").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, ordinaryKey);
        ConsiderKey(ordinaryKey, ordinaryLoop);
        il.Emit(OpCodes.Br, ordinaryLoop);
        il.MarkLabel(ordinaryDone);
        il.Emit(OpCodes.Ldloca, ordinaryEnumerator);
        il.Emit(OpCodes.Call, _types.GetMethod(
            ordinaryEnumeratorType, "Dispose", Type.EmptyTypes));

        il.MarkLabel(done);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ret);

        void ConsiderKey(LocalBuilder key, Label skip)
        {
            il.Emit(OpCodes.Ldloc, key);
            il.Emit(OpCodes.Ldloca, parsedIndex);
            il.Emit(OpCodes.Call, tryParse);
            il.Emit(OpCodes.Brfalse, skip);
            il.Emit(OpCodes.Ldloc, parsedIndex);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Blt, skip);
            il.Emit(OpCodes.Ldloc, parsedIndex);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Bge, skip);
            il.Emit(OpCodes.Ldloc, parsedIndex);
            il.Emit(OpCodes.Conv_U8);
            il.Emit(OpCodes.Starg_S, (byte)2);
        }
    }

    /// <summary>
    /// Emits: public static $CompiledPropertyDescriptor? GetStaticShadow(object typeObj, string propertyKey)
    /// Walks the constructor Type chain (typeObj and each <c>BaseType</c>) probing each class's PDS
    /// store, returning the nearest own-shadow descriptor or null when a nearer ordinary static
    /// field takes precedence. A subclass static-field write
    /// (<c>Sub.field = v</c>) stores a per-subclass shadow keyed by the subclass Type (the SetProperty
    /// System.Type arm); inherited static-field reads consult this before falling back to the declaring
    /// base's field so JS own-shadow semantics hold in compiled mode (issue #339). Mirrors the inline
    /// ancestor walk already used by the dynamic type-property reader (#265).
    /// </summary>
    private void EmitPDSGetStaticShadow(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage)
    {
        var method = typeBuilder.DefineMethod(
            "GetStaticShadow",
            MethodAttributes.Public | MethodAttributes.Static,
            storage.DescriptorType,
            [_types.Object, _types.String]
        );
        storage.GetStaticShadow = method;

        var il = method.GetILGenerator();
        var walkTypeLocal = il.DeclareLocal(_types.Type);
        var descLocal = il.DeclareLocal(storage.DescriptorType);

        // Type walkType = typeObj as Type;  (null when the receiver isn't a constructor → return null)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Stloc, walkTypeLocal);

        var loopLabel = il.DefineLabel();
        var returnNullLabel = il.DefineLabel();
        il.MarkLabel(loopLabel);

        // if (walkType == null) return null;
        il.Emit(OpCodes.Ldloc, walkTypeLocal);
        il.Emit(OpCodes.Brfalse, returnNullLabel);

        // desc = GetPropertyDescriptor(walkType, propertyKey);
        // Generic class constructor values use the definition token, whereas
        // BaseType may be a constructed Base<T>. Probe the same PDS identity.
        var descriptorOwner = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldloc, walkTypeLocal);
        il.Emit(OpCodes.Stloc, descriptorOwner);
        var probeDescriptor = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, descriptorOwner);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "IsGenericType").GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, probeDescriptor);
        il.Emit(OpCodes.Ldloc, descriptorOwner);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Type, "GetGenericTypeDefinition"));
        il.Emit(OpCodes.Stloc, descriptorOwner);
        il.MarkLabel(probeDescriptor);
        il.Emit(OpCodes.Ldloc, descriptorOwner);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, storage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, descLocal);

        // if (desc != null) return desc;
        il.Emit(OpCodes.Ldloc, descLocal);
        var nextLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, nextLabel);
        il.Emit(OpCodes.Ldloc, descLocal);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(nextLabel);
        // An ordinary own field is a writable data property. It hides farther
        // descriptors just as an own PDS entry does; callers fall back to the
        // nearest resolved CLR field when no descriptor is returned.
        il.Emit(OpCodes.Ldloc, descriptorOwner);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, (int)(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly));
        EmitStaticFieldLookup(il);
        il.Emit(OpCodes.Brtrue, returnNullLabel);

        // walkType = walkType.BaseType; continue;
        il.Emit(OpCodes.Ldloc, walkTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "BaseType").GetGetMethod()!);
        il.Emit(OpCodes.Stloc, walkTypeLocal);
        il.Emit(OpCodes.Br, loopLabel);

        il.MarkLabel(returnNullLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static List&lt;object?&gt; GetEnumerableExtraKeys(object obj, Dictionary&lt;string,object?&gt; dict)
    /// Returns the set of enumerable PDS keys that are NOT already in dict.
    /// Used by GetKeys / GetValues / GetEntries to surface accessor-only own
    /// properties (created via Object.defineProperty without backing-dict
    /// writes) in ECMA-262 §10.1.11.1 OrdinaryOwnPropertyKeys order.
    /// </summary>
    private void EmitPDSGetEnumerableExtraKeys(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder descriptorsField, MethodInfo descriptorsTryGet, Type descriptorsDictType, DescriptorKeyInputs keys)
    {
        var method = typeBuilder.DefineMethod(
            "GetEnumerableExtraKeys",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.ListOfObject,
            [_types.Object, _types.DictionaryStringObject]
        );
        storage.GetEnumerableExtraKeys = method;

        var append = typeBuilder.DefineMethod(
            "AppendEnumerableExtraKeys", MethodAttributes.Public | MethodAttributes.Static,
            _types.Void, [_types.Object, _types.DictionaryStringObject, _types.ListOfObject]);
        storage.AppendEnumerableExtraKeys = append;
        var create = method.GetILGenerator();
        var result = create.DeclareLocal(_types.ListOfObject);
        create.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.ListOfObject));
        create.Emit(OpCodes.Stloc, result);
        create.Emit(OpCodes.Ldarg_0);
        create.Emit(OpCodes.Ldarg_1);
        create.Emit(OpCodes.Ldloc, result);
        create.Emit(OpCodes.Call, append);
        create.Emit(OpCodes.Ldloc, result);
        create.Emit(OpCodes.Ret);

        var count = typeBuilder.DefineMethod(
            "CountEnumerableKeys", MethodAttributes.Public | MethodAttributes.Static,
            _types.Int32, [_types.Object, _types.DictionaryStringObject]);
        storage.CountEnumerableKeys = count;

        EmitPDSEnumerableKeyScan(append.GetILGenerator(), storage, descriptorsField,
            descriptorsTryGet, descriptorsDictType, keys, countOnly: false);
        EmitPDSEnumerableKeyScan(count.GetILGenerator(), storage, descriptorsField,
            descriptorsTryGet, descriptorsDictType, keys, countOnly: true);
    }

    private void EmitPDSEnumerableKeyScan(ILGenerator il, EmittedDescriptorStorageRuntime storage,
        FieldBuilder descriptorsField, MethodInfo descriptorsTryGet, Type descriptorsDictType,
        DescriptorKeyInputs keys, bool countOnly)
    {
        var pdsDictLocal = il.DeclareLocal(descriptorsDictType);
        var keyLocal = il.DeclareLocal(_types.Object);
        LocalBuilder? count = null;
        if (countOnly)
        {
            // The caller has checked for an exact $Object, so no function
            // identity normalization is necessary. Start with all backing fields.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Stloc, keyLocal);
            count = il.DeclareLocal(_types.Int32);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.DictionaryStringObject, "Count").GetMethod!);
            il.Emit(OpCodes.Stloc, count);
        }
        else
        {
            EmitNormalizePDSKey(il, keys, keyLocal);
        }

        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, pdsDictLocal);
        il.Emit(OpCodes.Callvirt, descriptorsTryGet);
        var returnResultLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, returnResultLabel);

        // Use the dict's GetEnumerator → MoveNext → Current pattern via the
        // ResolveMethod-resolved methods (descriptorsDictType is a TypeBuilder
        // generic instantiation; direct GetMethod doesn't work).
        var kvpType = _types.MakeGenericType(typeof(KeyValuePair<,>), _types.String, storage.DescriptorType);
        var enumeratorType = _types.MakeGenericType(typeof(Dictionary<,>.Enumerator), _types.String, storage.DescriptorType);

        var dictOpenType = typeof(Dictionary<,>);
        var dictOpenGetEnumerator = dictOpenType.GetMethod("GetEnumerator")!;
        var descriptorsDictGetEnumerator = EmitterTypeHelpers.ResolveMethod(descriptorsDictType, dictOpenGetEnumerator);

        var enumOpenType = typeof(Dictionary<,>.Enumerator);
        var enumOpenMoveNext = enumOpenType.GetMethod("MoveNext")!;
        var enumOpenCurrent = enumOpenType.GetProperty("Current")!.GetGetMethod()!;
        var enumOpenDispose = enumOpenType.GetMethod("Dispose")!;
        var resolvedEnumMoveNext = EmitterTypeHelpers.ResolveMethod(enumeratorType, enumOpenMoveNext);
        var resolvedEnumCurrent = EmitterTypeHelpers.ResolveMethod(enumeratorType, enumOpenCurrent);
        var resolvedEnumDispose = EmitterTypeHelpers.ResolveMethod(enumeratorType, enumOpenDispose);

        var kvpOpenType = typeof(KeyValuePair<,>);
        var kvpOpenKey = kvpOpenType.GetProperty("Key")!.GetGetMethod()!;
        var kvpOpenValue = kvpOpenType.GetProperty("Value")!.GetGetMethod()!;
        var resolvedKvpKey = EmitterTypeHelpers.ResolveMethod(kvpType, kvpOpenKey);
        var resolvedKvpValue = EmitterTypeHelpers.ResolveMethod(kvpType, kvpOpenValue);

        var enumeratorLocal = il.DeclareLocal(enumeratorType);
        var kvpLocal = il.DeclareLocal(kvpType);
        il.Emit(OpCodes.Ldloc, pdsDictLocal);
        il.Emit(OpCodes.Callvirt, descriptorsDictGetEnumerator);
        il.Emit(OpCodes.Stloc, enumeratorLocal);

        var loopStart = il.DefineLabel();
        var loopEnd = il.DefineLabel();
        var currentKeyLocal = il.DeclareLocal(_types.String);
        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, resolvedEnumMoveNext);
        il.Emit(OpCodes.Brfalse, loopEnd);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, resolvedEnumCurrent);
        il.Emit(OpCodes.Stloc, kvpLocal);
        // currentKey = kvp.Key
        il.Emit(OpCodes.Ldloca, kvpLocal);
        il.Emit(OpCodes.Call, resolvedKvpKey);
        il.Emit(OpCodes.Stloc, currentKeyLocal);
        var containsKey = _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String);
        if (count is not null)
        {
            // Replace this key's contribution to fields.Count (0 or 1) with
            // its enumerable bit. This covers hidden fields and descriptor-only
            // accessors in one pass, with no property reads or duplicate keys.
            il.Emit(OpCodes.Ldloc, count);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, currentKeyLocal);
            il.Emit(OpCodes.Callvirt, containsKey);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Ldloca, kvpLocal);
            il.Emit(OpCodes.Call, resolvedKvpValue);
            il.Emit(OpCodes.Callvirt, storage.DescriptorEnumerable.GetGetMethod()!);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, count);
        }
        else
        {
            // Append only enumerable descriptors with no backing field.
            il.Emit(OpCodes.Ldarg_1);
            var skipDictNullLabel = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, skipDictNullLabel);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, currentKeyLocal);
            il.Emit(OpCodes.Callvirt, containsKey);
            il.Emit(OpCodes.Brtrue, loopStart);
            il.MarkLabel(skipDictNullLabel);
            il.Emit(OpCodes.Ldloca, kvpLocal);
            il.Emit(OpCodes.Call, resolvedKvpValue);
            il.Emit(OpCodes.Callvirt, storage.DescriptorEnumerable.GetGetMethod()!);
            il.Emit(OpCodes.Brfalse, loopStart);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, currentKeyLocal);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", [_types.Object])!);
        }
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(loopEnd);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, resolvedEnumDispose);

        il.MarkLabel(returnResultLabel);
        if (count is not null) il.Emit(OpCodes.Ldloc, count);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Like <see cref="EmitPDSGetEnumerableExtraKeys"/>, but does NOT filter
    /// by the Enumerable bit. Used by <c>Object.getOwnPropertyNames</c>
    /// (ECMA-262 §20.1.2.10), which returns the union of own enumerable AND
    /// non-enumerable string-keyed properties.
    /// </summary>
    private void EmitPDSGetAllExtraKeys(TypeBuilder typeBuilder, EmittedDescriptorStorageRuntime storage,
        FieldBuilder descriptorsField, MethodInfo descriptorsTryGet, Type descriptorsDictType,
        MethodInfo descriptorsDictTryGetValue, DescriptorKeyInputs keys)
    {
        var method = typeBuilder.DefineMethod(
            "GetAllExtraKeys",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.ListOfObject,
            [_types.Object, _types.DictionaryStringObject]
        );
        storage.GetAllExtraKeys = method;

        var il = method.GetILGenerator();
        var resultLocal = il.DeclareLocal(_types.ListOfObject);
        var pdsDictLocal = il.DeclareLocal(descriptorsDictType);
        var keyLocal = il.DeclareLocal(_types.Object);
        EmitNormalizePDSKey(il, keys, keyLocal);

        il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.ListOfObject));
        il.Emit(OpCodes.Stloc, resultLocal);

        il.Emit(OpCodes.Ldsfld, descriptorsField);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, pdsDictLocal);
        il.Emit(OpCodes.Callvirt, descriptorsTryGet);
        var returnResultLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, returnResultLabel);

        var kvpType = _types.MakeGenericType(typeof(KeyValuePair<,>), _types.String, storage.DescriptorType);
        var enumeratorType = _types.MakeGenericType(typeof(Dictionary<,>.Enumerator), _types.String, storage.DescriptorType);
        var dictOpenType = typeof(Dictionary<,>);
        var descriptorsDictGetEnumerator = EmitterTypeHelpers.ResolveMethod(descriptorsDictType, dictOpenType.GetMethod("GetEnumerator")!);
        var enumOpenType = typeof(Dictionary<,>.Enumerator);
        var resolvedEnumMoveNext = EmitterTypeHelpers.ResolveMethod(enumeratorType, enumOpenType.GetMethod("MoveNext")!);
        var resolvedEnumCurrent = EmitterTypeHelpers.ResolveMethod(enumeratorType, enumOpenType.GetProperty("Current")!.GetGetMethod()!);
        var resolvedEnumDispose = EmitterTypeHelpers.ResolveMethod(enumeratorType, enumOpenType.GetMethod("Dispose")!);
        var kvpOpenType = typeof(KeyValuePair<,>);
        var resolvedKvpKey = EmitterTypeHelpers.ResolveMethod(kvpType, kvpOpenType.GetProperty("Key")!.GetGetMethod()!);

        var enumeratorLocal = il.DeclareLocal(enumeratorType);
        var kvpLocal = il.DeclareLocal(kvpType);
        il.Emit(OpCodes.Ldloc, pdsDictLocal);
        il.Emit(OpCodes.Callvirt, descriptorsDictGetEnumerator);
        il.Emit(OpCodes.Stloc, enumeratorLocal);

        var loopStart = il.DefineLabel();
        var loopEnd = il.DefineLabel();
        var currentKeyLocal = il.DeclareLocal(_types.String);
        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, resolvedEnumMoveNext);
        il.Emit(OpCodes.Brfalse, loopEnd);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, resolvedEnumCurrent);
        il.Emit(OpCodes.Stloc, kvpLocal);
        il.Emit(OpCodes.Ldloca, kvpLocal);
        il.Emit(OpCodes.Call, resolvedKvpKey);
        il.Emit(OpCodes.Stloc, currentKeyLocal);
        // Skip if dict (arg1) already contains the key.
        il.Emit(OpCodes.Ldarg_1);
        var skipDictNullLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, skipDictNullLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, currentKeyLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "ContainsKey", _types.String));
        il.Emit(OpCodes.Brtrue, loopStart);
        il.MarkLabel(skipDictNullLabel);
        // No Enumerable filter — return all PDS keys.
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ldloc, currentKeyLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", [_types.Object])!);
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(loopEnd);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, resolvedEnumDispose);

        il.MarkLabel(returnResultLabel);
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Reads <c>arg0</c> (the receiver), and stores the canonical PDS key in
    /// <paramref name="keyLocal"/>: if the receiver is a <c>$TSFunction</c>,
    /// use its explicit expression identity when supplied, otherwise its underlying
    /// <c>MethodInfo</c>; other receivers use their own identity. Required so
    /// <c>fn.x = v</c> followed by <c>fn.x</c> resolve
    /// to the same descriptor entry even when each <c>fn</c> reference produces
    /// a fresh wrapper instance — function declarations don't share identity
    /// across references in compiled mode (no <c>GetOrCreate</c> instance cache
    /// at the IL emit sites). MethodInfo is identity-stable across reflection
    /// reads, so it makes a reliable canonical key for ConditionalWeakTable.
    /// </summary>
    private void EmitNormalizePDSKey(ILGenerator il, DescriptorKeyInputs keys, LocalBuilder keyLocal)
    {
        // var key = arg0;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stloc, keyLocal);

        // if (arg0 is $TSFunction f) key = f.GetMethodInfo() ?? arg0;
        var afterLabel = il.DefineLabel();
        var fLocal = il.DeclareLocal(keys.FunctionType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, keys.FunctionType);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, fLocal);
        il.Emit(OpCodes.Brfalse, afterLabel);

        // An evaluated function keeps its own property identity even when
        // another evaluation reuses the same emitted kickoff method.
        var useMethod = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, fLocal);
        il.Emit(OpCodes.Ldfld, keys.PropertyIdentityField);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, useMethod);
        il.Emit(OpCodes.Stloc, keyLocal);
        il.Emit(OpCodes.Br, afterLabel);
        il.MarkLabel(useMethod);
        il.Emit(OpCodes.Pop);

        // mi = f.GetMethodInfo()
        var miLocal = il.DeclareLocal(_types.MethodInfo);
        il.Emit(OpCodes.Ldloc, fLocal);
        il.Emit(OpCodes.Callvirt, keys.GetMethodInfo);
        il.Emit(OpCodes.Stloc, miLocal);

        // if (mi != null) key = mi
        il.Emit(OpCodes.Ldloc, miLocal);
        il.Emit(OpCodes.Brfalse, afterLabel);
        il.Emit(OpCodes.Ldloc, miLocal);
        il.Emit(OpCodes.Stloc, keyLocal);

        il.MarkLabel(afterLabel);
    }

    /// <summary>
    /// Helper to emit a simple auto-property (get/set for a backing field).
    /// </summary>
    private void EmitAutoProperty(TypeBuilder typeBuilder, string name, Type propertyType, FieldBuilder backingField)
    {
        var property = typeBuilder.DefineProperty(
            name,
            PropertyAttributes.None,
            propertyType,
            null
        );

        // Getter
        var getter = typeBuilder.DefineMethod(
            $"get_{name}",
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            propertyType,
            Type.EmptyTypes
        );
        var getterIl = getter.GetILGenerator();
        getterIl.Emit(OpCodes.Ldarg_0);
        getterIl.Emit(OpCodes.Ldfld, backingField);
        getterIl.Emit(OpCodes.Ret);
        property.SetGetMethod(getter);

        // Setter
        var setter = typeBuilder.DefineMethod(
            $"set_{name}",
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            null,
            [propertyType]
        );
        var setterIl = setter.GetILGenerator();
        setterIl.Emit(OpCodes.Ldarg_0);
        setterIl.Emit(OpCodes.Ldarg_1);
        setterIl.Emit(OpCodes.Stfld, backingField);
        setterIl.Emit(OpCodes.Ret);
        property.SetSetMethod(setter);
    }
}
