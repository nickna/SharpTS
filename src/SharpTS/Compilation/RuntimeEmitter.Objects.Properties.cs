using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private void EmitSkipNativeConstructorClrStatics(ILGenerator il, LocalBuilder owner, Label skip)
    {
        // These BCL types represent JavaScript constructors in value position.
        // Other CLR types and emitted native types keep their reflected members.
        Type[] constructors = [_types.Double, _types.String, _types.Boolean, _types.Object,
            _types.IListOfObject, _types.DictionaryObjectObject, _types.HashSetOfObject,
            _types.ConditionalWeakTableObjectObject, _types.ConditionalWeakTableObjectString, _types.WeakReferenceObject,
            _types.ObjectArray, _types.TaskOfObject, _types.BigInteger];
        foreach (var constructor in constructors)
        {
            il.Emit(OpCodes.Ldloc, owner);
            il.Emit(OpCodes.Ldtoken, constructor);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Beq, skip);
        }
    }

    private void EmitCachedStaticMethodValue(ILGenerator il, GetPropertyInputs inputs, LocalBuilder method)
    {
        // Static methods are unbound function objects. Share the direct-reference
        // cache while retaining the method's JS length metadata (defaults/rest).
        il.Emit(OpCodes.Ldloc, method);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldloc, method);
        var parameterProducer = _nativeUnionParameters?.ReflectionQuery(il, method);
        EmitReflectedFunctionConstructor(il, inputs.TSFunctionCtor, parameterProducer, cached: false);
        il.Emit(OpCodes.Callvirt, inputs.TSFunctionLengthGetter);
        EmitReflectedFunctionFactory(il, inputs.TSFunctionGetOrCreate, parameterProducer);
    }

    // A present descriptor owns the read even when its accessor has no getter.
    // Empty entry stack; every path returns one JavaScript value from the caller.
    private void EmitDescriptorReadAndReturn(ILGenerator il, EmittedDescriptorStorageRuntime storage,
        LocalBuilder descriptor, Action emitReceiver, MethodInfo invoke, FieldInfo undefined, Type undefinedType)
    {
        var getter = il.DeclareLocal(_types.Object);
        var noGetter = il.DefineLabel();
        var getterless = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, storage.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Stloc, getter);
        il.Emit(OpCodes.Ldloc, getter);
        il.Emit(OpCodes.Brfalse, noGetter);
        il.Emit(OpCodes.Ldloc, getter);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, getterless);
        emitReceiver();
        il.Emit(OpCodes.Ldloc, getter);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Call, invoke);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noGetter);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, storage.DescriptorSetter.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, getterless);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Callvirt, storage.DescriptorValue.GetGetMethod()!);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(getterless);
        il.Emit(OpCodes.Ldsfld, undefined);
        il.Emit(OpCodes.Ret);
    }

    // Empty entry stack; all paths return with the original constructor receiver.
    // Source generic constructors own descriptors on their canonical source Type,
    // while the actual live prototype can be a constructed CLR Type.
    private void EmitTypePrototypeReadAndReturn(ILGenerator il, GetPropertyInputs inputs)
    {
        var prototype = il.DeclareLocal(_types.Object);
        var prototypeType = il.DeclareLocal(_types.Type);
        var sourceType = il.DeclareLocal(_types.Type);
        var descriptor = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var synthesizedDescriptor = il.DeclareLocal(_types.Object);
        var loop = il.DefineLabel();
        var advance = il.DefineLabel();
        var missing = il.DefineLabel();
        var reflectGet = il.DefineLabel();
        var readDescriptor = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, prototype);
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Brfalse, missing);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Stloc, prototypeType);
        il.Emit(OpCodes.Ldloc, prototypeType);
        il.Emit(OpCodes.Brfalse, reflectGet);
        il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, prototypeType);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Brfalse, reflectGet);

        // A real descriptor on the actual prototype wins over its source identity,
        // including data undefined and accessors without getters.
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, descriptor);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Brtrue, readDescriptor);
        il.Emit(OpCodes.Ldloc, prototypeType);
        il.Emit(OpCodes.Call, inputs.SymbolAccessors.RegistryKey);
        il.Emit(OpCodes.Stloc, sourceType);
        il.Emit(OpCodes.Ldloc, sourceType);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, descriptor);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Brtrue, readDescriptor);

        // A source class can still expose ordinary CLR-backed own slots, such as
        // static fields, through synthesized descriptors. Tombstones suppress that
        // fallback on both identities without hiding a live PDS descriptor above.
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
        il.Emit(OpCodes.Brtrue, advance);
        var sourceNotDeleted = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, sourceType);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Beq, sourceNotDeleted);
        il.Emit(OpCodes.Ldloc, sourceType);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
        il.Emit(OpCodes.Brtrue, advance);
        il.MarkLabel(sourceNotDeleted);

        var noExactSynthesizedDescriptor = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Stloc, synthesizedDescriptor);
        il.Emit(OpCodes.Ldloc, synthesizedDescriptor);
        il.Emit(OpCodes.Brfalse, noExactSynthesizedDescriptor);
        il.Emit(OpCodes.Ldloc, synthesizedDescriptor);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brfalse, reflectGet);
        il.MarkLabel(noExactSynthesizedDescriptor);
        il.Emit(OpCodes.Ldloc, sourceType);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Beq, advance);
        il.Emit(OpCodes.Ldloc, sourceType);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Stloc, synthesizedDescriptor);
        il.Emit(OpCodes.Ldloc, synthesizedDescriptor);
        il.Emit(OpCodes.Brfalse, advance);
        il.Emit(OpCodes.Ldloc, synthesizedDescriptor);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, advance);
        il.Emit(OpCodes.Ldloc, sourceType);
        il.Emit(OpCodes.Stloc, prototype);
        il.Emit(OpCodes.Br, reflectGet);

        il.MarkLabel(advance);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, prototype);
        il.Emit(OpCodes.Br, loop);

        il.MarkLabel(readDescriptor);
        EmitDescriptorReadAndReturn(il, inputs.DescriptorStorage, descriptor,
            () => il.Emit(OpCodes.Ldarg_0), inputs.InvokeMethodValue, inputs.UndefinedInstance, inputs.UndefinedType);
        // Native constructors and arbitrary object/Proxy prototypes retain their
        // ordinary Reflect.get path and its original receiver.
        il.MarkLabel(reflectGet);
        il.Emit(OpCodes.Ldloc, prototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Reflect.Get);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(missing);
        il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
        il.Emit(OpCodes.Ret);
    }

    private LocalBuilder EmitStaticMemberLookupOwner(ILGenerator il, LocalBuilder owner, Type userClassInterface,
        NativeSourceOwnerCatalog? sourceOwners = null)
    {
        // Only source classes can be generic implementers of this output's own
        // $IHasFields interface; its built-in carriers are non-generic.
        if (!_features.UsesUserClasses) return owner;
        if (_nativeOwnerClosure is not null)
        {
            var nativeOwner = il.DeclareLocal(_types.Type);
            il.Emit(OpCodes.Ldloc, owner); il.Emit(OpCodes.Call, _nativeOwnerClosure.StaticMemberOwner);
            il.Emit(OpCodes.Stloc, nativeOwner); return nativeOwner;
        }
        var methodOwnerLocal = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Stloc, methodOwnerLocal);
        // TypeScript class type parameters are erased for static members.
        // Respect their CLR bounds when choosing the canonical owner, without changing the
        // constructor value used as the descriptor/prototype identity.
        var methodOwnerReady = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, methodOwnerLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "ContainsGenericParameters")!.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, methodOwnerReady);
        il.Emit(OpCodes.Ldloc, methodOwnerLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "IsGenericType")!.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, methodOwnerReady);
        il.Emit(OpCodes.Ldtoken, userClassInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, methodOwnerLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Brfalse, methodOwnerReady);
        EmitCloseOwnedGenericOwner(il, methodOwnerLocal, sourceOwners);
        il.MarkLabel(methodOwnerReady);
        return methodOwnerLocal;
    }

    /// <summary>
    /// Closes an owner already known to contain generic parameters with arguments
    /// selected from its emitted CLR bounds. The caller retains the guest owner
    /// separately for constructor identity and accessor receivers.
    /// </summary>
    private void EmitCloseOpenGenericOwner(ILGenerator il, LocalBuilder owner) =>
        GenericTypeClosingEmitter.Emit(il, _types, owner);

    private void EmitCloseOwnedGenericOwner(ILGenerator il, LocalBuilder owner, NativeSourceOwnerCatalog? sourceOwners)
    {
        if (sourceOwners == null) { EmitCloseOpenGenericOwner(il, owner); return; }
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Call, sourceOwners.Resolve);
        il.Emit(OpCodes.Stloc, owner);
    }

    internal static void EmitLegacyOwnerClosureOperation(ILGenerator il, TypeProvider types,
        NativeSourceOwnerCatalog sources, EmittedRuntime runtime, bool storage)
    {
        // Use the original whole operation with its native bridge absent. This
        // emitter only supplies IL; its default class policy enables the same
        // predicates used by the original class-bearing caller.
        var legacy = new RuntimeEmitter(types);
        var owner = il.DeclareLocal(types.Type);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Stloc, owner);
        var result = storage
            ? legacy.EmitDeferredStaticFieldStorageOwner(il, owner, sources.Contract,
                runtime.ClassInitialization.CanonicalStaticStorageAttributeConstructor, true, sources)
            : legacy.EmitStaticMemberLookupOwner(il, owner, sources.Contract, sources);
        il.Emit(OpCodes.Ldloc, result); il.Emit(OpCodes.Ret);
    }

    private LocalBuilder EmitDeferredStaticFieldStorageOwner(ILGenerator il, LocalBuilder owner,
        Type userClassInterface, ConstructorBuilder policyAttribute, bool userClasses,
        NativeSourceOwnerCatalog? sourceOwners = null)
    {
        // Only a deferred generic definition initializes all source statics in
        // canonical storage. Ordinary closed generic parents keep their own .cctor storage.
        // Built-in carriers cannot need this closure when no source class exists.
        if (!userClasses) return owner;
        if (_nativeOwnerClosure is not null)
        {
            var nativeOwner = il.DeclareLocal(_types.Type);
            il.Emit(OpCodes.Ldloc, owner); il.Emit(OpCodes.Call, _nativeOwnerClosure.StaticStorageOwner);
            il.Emit(OpCodes.Stloc, nativeOwner); return nativeOwner;
        }
        var storageOwner = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Stloc, storageOwner);
        var ready = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, storageOwner);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "IsGenericType")!.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, ready);
        il.Emit(OpCodes.Ldtoken, userClassInterface);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldloc, storageOwner);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
        il.Emit(OpCodes.Brfalse, ready);
        il.Emit(OpCodes.Ldloc, storageOwner);
        il.Emit(OpCodes.Ldtoken, policyAttribute.DeclaringType!);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsDefined", _types.Type, _types.Boolean));
        il.Emit(OpCodes.Brfalse, ready);
        EmitCloseOwnedGenericOwner(il, storageOwner, sourceOwners);
        il.MarkLabel(ready);
        return storageOwner;
    }

    private readonly record struct GetPropertyInputs(
        EmittedClassDefinitionRuntime ClassDefinitions,
        EmittedClassInitializationRuntime ClassInitialization,
        EmittedGeneratorPrototypeRuntime GeneratorPrototypes,
        EmittedAbortRuntime? Abort,
        TypeBuilder ArgumentsType,
        EmittedArrayBufferRuntime? ArrayBuffer,
        EmittedArrayOperationsRuntime ArrayOperations,
        EmittedArrayStorageRuntime ArrayStorage,
        EmittedBigIntRuntime BigInt,
        EmittedBooleanRuntime Booleans,
        TypeBuilder BoundAnyFunctionType,
        TypeBuilder BoundTSFunctionType,
        EmittedBufferRuntime? Buffer,
        EmittedClassPrototypeRuntime ClassPrototypes,
        EmittedCommonJsRuntime? CommonJs,
        EmittedDataViewRuntime? DataView,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        EmittedFileSystemRuntime? FileSystem,
        EmittedFinalizationRegistryRuntime FinalizationRegistry,
        TypeBuilder FunctionApplyWrapperType,
        TypeBuilder FunctionBindWrapperType,
        TypeBuilder FunctionCallWrapperType,
        EmittedFunctionAttributesRuntime FunctionAttributes,
        FieldBuilder FunctionPrototypeField,
        MethodBuilder FunctionPrototypePopulateMethod,
        MethodBuilder GetFunctionMethod,
        MethodBuilder GlobalThisGetProperty,
        FieldBuilder GlobalThisSingletonField,
        MethodInfo IHasFieldsGetProperty,
        Type IHasFieldsInterface,
        MethodBuilder InvokeMethodUnwrapped,
        MethodBuilder InvokeMethodValue,
        MethodBuilder LookupBuiltInStaticMember,
        EmittedMapRuntime? Map,
        EmittedNumberRuntime Numbers,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectOwnPropertiesRuntime ObjectOwnProperties,
        EmittedObjectPrototypeRuntime ObjectPrototypes,
        EmittedObjectStateRuntime ObjectState,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedPromiseRuntime? Promise,
        EmittedReflectRuntime Reflect,
        EmittedRegExpRuntime RegExps,
        MethodBuilder SafeGetMethod,
        EmittedSetRuntime? Set,
        EmittedSharedArrayBufferRuntime? SharedArrayBuffer,
        EmittedStringRuntime Strings,
        EmittedSymbolAccessorRuntime SymbolAccessors,
        EmittedSymbolRuntime Symbols,
        MethodBuilder TSFunctionBindThis,
        ConstructorBuilder TSFunctionCtor,
        ConstructorBuilder TSFunctionCtorWithCache,
        FieldBuilder TSFunctionExpectsThisField,
        MethodBuilder TSFunctionGetOrCreate,
        MethodBuilder TSFunctionLengthGetter,
        MethodBuilder TSFunctionInvokeWithThis,
        TypeBuilder TSFunctionType,
        MethodBuilder TSNamespaceGet,
        TypeBuilder TSNamespaceType,
        EmittedTypedArrayRuntime TypedArrays,
        FieldInfo UndefinedInstance,
        Type UndefinedType,
        EmittedWeakMapRuntime? WeakMap,
        EmittedWeakRefRuntime? WeakRef,
        EmittedWeakSetRuntime? WeakSet,
        bool UserClasses,
        MethodInfo? NativeProxyRejection,
        NativeSourceOwnerCatalog? SourceOwners = null,
        EmittedVmRuntime? Vm = null
    );

    private readonly record struct GetFieldsPropertyInputs(
        EmittedArrayOperationsRuntime ArrayOperations,
        Type ArrayIteratorType,
        MethodBuilder? ArrayIteratorNext,
        MethodBuilder? IteratorHelperLookup,
        MethodBuilder GetOrCreateFunction,
        TypeBuilder BoundTSFunctionType,
        EmittedDateRuntime Dates,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedErrorRuntime Errors,
        Type GeneratorInterface,
        Type? AsyncGeneratorInterface,
        MethodBuilder ReadGeneratorProperty,
        MethodInfo IHasFieldsGetProperty,
        MethodInfo IHasFieldsHasProperty,
        Type IHasFieldsInterface,
        Type GuestClassFactoryAttribute,
        MethodBuilder InvokeMethodValue,
        ConstructorBuilder MethodCallableCtor,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectOwnPropertiesRuntime ObjectOwnProperties,
        EmittedObjectPrototypeRuntime ObjectPrototypes,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedRecordStorageRuntime Records,
        EmittedReflectRuntime Reflect,
        FieldBuilder ReflectedMethodCacheField,
        MethodBuilder SafeGetMethod,
        ConstructorBuilder TSFunctionCtor,
        TypeBuilder TSFunctionType,
        MethodBuilder ToPascalCase,
        FieldInfo UndefinedInstance,
        Type UndefinedType,
        MethodInfo? NativePropertyGetter = null,
        EmittedVmRuntime? Vm = null,
        bool ExternalFieldReads = true
    );

    private readonly record struct GetListPropertyInputs(
        EmittedArrayOperationsRuntime ArrayOperations,
        bool ArrayPrototypeMutation,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        bool DynamicPropertyDescriptors,
        bool ExposeArrayMethodValues,
        MethodBuilder InvokeMethodValue,
        EmittedObjectPrototypeRuntime ObjectPrototypes,
        EmittedTemplateRuntime Templates,
        FieldInfo UndefinedInstance,
        Type UndefinedType
    );

    internal void EmitToPascalCase(TypeBuilder typeBuilder, EmittedReflectedMethodRuntime reflectedMethods)
    {
        // ToPascalCase(string name) -> string
        // Converts "camelCase" to "PascalCase" by upper-casing first character
        var method = typeBuilder.DefineMethod(
            "ToPascalCase",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.String,
            [_types.String]
        );
        reflectedMethods.ToPascalCase = method;

        var il = method.GetILGenerator();
        var returnOriginalLabel = il.DefineLabel();

        // if (string.IsNullOrEmpty(name)) return name;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "IsNullOrEmpty"));
        il.Emit(OpCodes.Brtrue, returnOriginalLabel);

        // if (char.IsUpper(name[0])) return name;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "get_Chars", _types.Int32));
        il.Emit(OpCodes.Call, typeof(char).GetMethod("IsUpper", [typeof(char)])!);
        il.Emit(OpCodes.Brtrue, returnOriginalLabel);

        // return char.ToString(char.ToUpperInvariant(name[0])) + name.Substring(1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "get_Chars", _types.Int32));
        il.Emit(OpCodes.Call, typeof(char).GetMethod("ToUpperInvariant", [typeof(char)])!);
        il.Emit(OpCodes.Call, typeof(char).GetMethod("ToString", [typeof(char)])!);  // static char.ToString(char)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "Substring", _types.Int32));
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String));
        il.Emit(OpCodes.Ret);

        il.MarkLabel(returnOriginalLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits a reflection helper <c>SafeGetMethod(Type, string, BindingFlags) -> MethodInfo</c>
    /// that wraps <see cref="Type.GetMethod(string, BindingFlags)"/> and degrades gracefully
    /// when the lookup would otherwise throw <see cref="System.Reflection.AmbiguousMatchException"/>
    /// because multiple overloads share the name. On ambiguity: prefer a zero-argument
    /// overload (matches the "read property, invoke with no args" pattern used by
    /// <c>GetFieldsProperty</c>'s callable wrapping); otherwise return the first
    /// name-matching overload. Returns null when no method matches the name.
    /// </summary>
    internal void EmitSafeGetMethod(TypeBuilder typeBuilder, EmittedReflectedMethodRuntime reflectedMethods)
    {
        var method = typeBuilder.DefineMethod(
            "SafeGetMethod",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.MethodInfo,
            [_types.Type, _types.String, typeof(BindingFlags)]
        );
        reflectedMethods.FindMethod = method;

        var il = method.GetILGenerator();
        var resultLocal = il.DeclareLocal(_types.MethodInfo);
        var methodsArrayType = _types.MakeArrayType(_types.MethodInfo);
        var methodsLocal = il.DeclareLocal(methodsArrayType);
        var iLocal = il.DeclareLocal(_types.Int32);
        var mLocal = il.DeclareLocal(_types.MethodInfo);

        var retLabel = il.DefineLabel();

        // Happy path: return t.GetMethod(name, flags) when unambiguous.
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        int selectedCallOffset = il.ILOffset;
        if (reflectedMethods.NativeMethodLookup is { } nativeSelect)
            il.Emit(OpCodes.Call, nativeSelect.Select);
        else
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetMethod", _types.String, typeof(BindingFlags)));
        il.Emit(OpCodes.Stloc, resultLocal);
        il.Emit(OpCodes.Leave, retLabel);

        // Ambiguous — fall back to a deterministic pick.
        il.BeginCatchBlock(typeof(System.Reflection.AmbiguousMatchException));
        il.Emit(OpCodes.Pop); // discard exception
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, resultLocal);

        // methods = t.GetMethods(flags)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        int enumeratedCallOffset = il.ILOffset;
        if (reflectedMethods.NativeMethodLookup is { } nativeEnumerate)
            il.Emit(OpCodes.Call, nativeEnumerate.Enumerate);
        else
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetMethods", typeof(BindingFlags)));
        il.Emit(OpCodes.Stloc, methodsLocal);

        // Pass 1: prefer a zero-arg overload.
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, iLocal);
        var pass1Start = il.DefineLabel();
        var pass1End = il.DefineLabel();
        var pass1Continue = il.DefineLabel();
        il.MarkLabel(pass1Start);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldloc, methodsLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge, pass1End);

        il.Emit(OpCodes.Ldloc, methodsLocal);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, mLocal);

        // if (!m.Name.Equals(name, OrdinalIgnoreCase)) continue
        il.Emit(OpCodes.Ldloc, mLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.MethodBase, "Name"));
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, (int)StringComparison.OrdinalIgnoreCase);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Equals", _types.String, _types.String, _types.StringComparison));
        il.Emit(OpCodes.Brfalse, pass1Continue);

        // if (m.GetParameters().Length != 0) continue
        il.Emit(OpCodes.Ldloc, mLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodBase, "GetParameters"));
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Brtrue, pass1Continue);

        // Zero-arg match — store and break out of pass 1.
        il.Emit(OpCodes.Ldloc, mLocal);
        il.Emit(OpCodes.Stloc, resultLocal);
        il.Emit(OpCodes.Br, pass1End);

        il.MarkLabel(pass1Continue);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, iLocal);
        il.Emit(OpCodes.Br, pass1Start);
        il.MarkLabel(pass1End);

        // If pass 1 found something, we're done.
        var catchEnd = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Brtrue, catchEnd);

        // Pass 2: first name match (arbitrary but deterministic).
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, iLocal);
        var pass2Start = il.DefineLabel();
        var pass2End = il.DefineLabel();
        var pass2Continue = il.DefineLabel();
        il.MarkLabel(pass2Start);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldloc, methodsLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge, pass2End);

        il.Emit(OpCodes.Ldloc, methodsLocal);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, mLocal);

        il.Emit(OpCodes.Ldloc, mLocal);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.MethodBase, "Name"));
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4, (int)StringComparison.OrdinalIgnoreCase);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Equals", _types.String, _types.String, _types.StringComparison));
        il.Emit(OpCodes.Brfalse, pass2Continue);

        il.Emit(OpCodes.Ldloc, mLocal);
        il.Emit(OpCodes.Stloc, resultLocal);
        il.Emit(OpCodes.Br, pass2End);

        il.MarkLabel(pass2Continue);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, iLocal);
        il.Emit(OpCodes.Br, pass2Start);
        il.MarkLabel(pass2End);

        il.MarkLabel(catchEnd);
        il.Emit(OpCodes.Leave, retLabel);
        il.EndExceptionBlock();

        il.MarkLabel(retLabel);
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);
        if (reflectedMethods.NativeMethodLookup is { } lookup)
            _nativeUnionParameters?.RecordReflectionSelector(method, il, lookup, selectedCallOffset, enumeratedCallOffset);
    }

    private void EmitGetFieldsProperty(
        TypeBuilder typeBuilder,
        EmittedObjectReadRuntime objectRead,
        GetFieldsPropertyInputs inputs
    )
    {
        // GetFieldsProperty(object obj, string name) -> object
        // Resolves class-instance properties through emitted runtime state only:
        // descriptor store accessors, emitted $Object fields, and known method wrappers.
        var method = typeBuilder.DefineMethod(
            "GetFieldsProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object, _types.String]
        );
        objectRead.FieldsProperty = method;

        var il = method.GetILGenerator();
        var nullLabel = il.DefineLabel();

        var tryMethodLabel = il.DefineLabel();
        var errorPrototypeLookupLabel = il.DefineLabel();

        // Declare locals upfront
        var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        var valueLocal = il.DeclareLocal(_types.Object);
        var objectFieldsLocal = il.DeclareLocal(_types.DictionaryStringObject);

        // if (obj == null) return null;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, nullLabel);

        // Only actual VM-created Core Errors enter this bridge; arbitrary CLR
        // objects retain the existing property path.
        if (inputs.Vm is not null)
        {
            var ordinary = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.Vm.IsErrorValue);
            il.Emit(OpCodes.Brfalse, ordinary);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.Vm.ReadErrorProperty);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(ordinary);
            var unrelated = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.Vm.IsRelatedValue);
            il.Emit(OpCodes.Brfalse, unrelated);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.Vm.ReadMappedProperty);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(unrelated);
        }
        // ECMA-262: `error.constructor` should return the constructor that built it.
        // For $Error subclasses (and $Error itself), return the instance's runtime
        // type as a System.Type. Compiled-mode `TypeError` resolves to the same
        // System.Type, so `caught.constructor === TypeError` strict-equality works.
        // Without this, test262's `assert.throws(TypeError, fn)` fails because
        // `thrown.constructor === expectedErrorConstructor` reads `undefined`.
        var afterErrorCtorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Errors.Type);
        il.Emit(OpCodes.Brfalse, afterErrorCtorLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "constructor");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, afterErrorCtorLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(typeof(object), "GetType"));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(afterErrorCtorLabel);

        // ECMA-262: `(42).constructor === Number`, `true.constructor === Boolean`.
        // Compiled `Number` resolves to typeof(double); `Boolean` to typeof(bool).
        // (String is handled by EmitGetProperty's EmitStringGetBranch arm.)
        var afterPrimCtorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "constructor");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, afterPrimCtorLabel);
        // double?
        var notDoubleCtorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, notDoubleCtorLabel);
        EmitRuntimeConstructorValue(il, _types.Double);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDoubleCtorLabel);
        // bool?
        var notBoolCtorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brfalse, notBoolCtorLabel);
        EmitRuntimeConstructorValue(il, _types.Boolean);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notBoolCtorLabel);
        il.MarkLabel(afterPrimCtorLabel);

        // Special case: HashSet<object?>.size for compiled Sets
        // Compiled code uses HashSet<object?> for Sets, and structuredClone returns the same type.
        // When accessing .size, we need to return HashSet.Count.
        var hashSetSizeLabel = il.DefineLabel();
        var afterHashSetSizeLabel = il.DefineLabel();

        // Check if obj is HashSet<object?> and name == "size"
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.HashSetOfObject);
        il.Emit(OpCodes.Brfalse, afterHashSetSizeLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "size");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, afterHashSetSizeLabel);

        // It's a HashSet and property is "size" - return Count as double
        il.MarkLabel(hashSetSizeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.HashSetOfObject);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.HashSetOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(afterHashSetSizeLabel);

        // An own dynamic descriptor shadows receiver-specific and inherited
        // properties, including when its accessor has no callable getter.
        var afterPDSCheckLabel = il.DefineLabel();
        var pdsDescriptorLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, pdsDescriptorLocal);
        il.Emit(OpCodes.Ldloc, pdsDescriptorLocal);
        il.Emit(OpCodes.Brfalse, afterPDSCheckLabel);
        EmitDescriptorReadAndReturn(il, inputs.DescriptorStorage, pdsDescriptorLocal,
            () => il.Emit(OpCodes.Ldarg_0), inputs.InvokeMethodValue, inputs.UndefinedInstance, inputs.UndefinedType);

        il.MarkLabel(afterPDSCheckLabel);

        if (inputs.IteratorHelperLookup is { } lookup)
        {
            var ordinary = il.DefineLabel();
            var missing = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.IEnumeratorOfObject);
            il.Emit(OpCodes.Brfalse, ordinary);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, lookup);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brfalse, missing);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(missing);
            il.Emit(OpCodes.Pop);
            il.MarkLabel(ordinary);
        }

        // Generator methods are inherited guest properties, not reflected CLR methods.
        var readGeneratorProperty = il.DefineLabel();
        var notGenerator = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.GeneratorInterface);
        il.Emit(OpCodes.Brtrue, readGeneratorProperty);
        if (inputs.AsyncGeneratorInterface is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.AsyncGeneratorInterface);
            il.Emit(OpCodes.Brtrue, readGeneratorProperty);
        }
        il.Emit(OpCodes.Br, notGenerator);
        il.MarkLabel(readGeneratorProperty);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ReadGeneratorProperty);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notGenerator);

        // Array iterators expose one unbound intrinsic, shared across receivers.
        // Own descriptors above still shadow it, including an explicit undefined.
        // Replacing [[Prototype]] removes the intrinsic next from the lookup chain.
        if (inputs.ArrayIteratorNext is { } arrayIteratorNext)
        {
            var notArrayIteratorNext = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.ArrayIteratorType);
            il.Emit(OpCodes.Brfalse, notArrayIteratorNext);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "next");
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brfalse, notArrayIteratorNext);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
            il.Emit(OpCodes.Brtrue, errorPrototypeLookupLabel);
            var nextParameters = EmitReflectedMethodLiteral(il, arrayIteratorNext);
            il.Emit(OpCodes.Ldstr, "next");
            il.Emit(OpCodes.Ldc_I4_0);
            EmitReflectedFunctionFactory(il, inputs.GetOrCreateFunction, nextParameters);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notArrayIteratorNext);
        }

        // $TSDate has no JavaScript-visible CLR own methods. Once expando/PDS
        // own properties miss, every named lookup must continue through the
        // mutable Date.prototype singleton. Bypassing reflection here prevents
        // the emitted CLR ToString method from shadowing a user replacement of
        // Date.prototype.toString.
        if (inputs.Dates.Implementation is not null)
        {
            var notDateLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Dates.RequireImplementation().Type);
            il.Emit(OpCodes.Brfalse, notDateLabel);
            il.Emit(OpCodes.Call, inputs.Dates.PopulatePrototype);
            il.Emit(OpCodes.Ldsfld, inputs.Dates.Prototype);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.Reflect.Get);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notDateLabel);
        }

        // If obj is emitted $Object, query its _fields dictionary directly.
        // If property not found in _fields, fall through to $IHasFields check
        // (since $Object subclasses may have typed properties with backing fields)
        var notTSObjectLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notTSObjectLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Callvirt, inputs.ObjectStorage.FieldsGetter);
        il.Emit(OpCodes.Stloc, objectFieldsLocal);

        il.Emit(OpCodes.Ldloc, objectFieldsLocal);
        il.Emit(OpCodes.Brfalse, notTSObjectLabel);  // Changed: check $IHasFields if _fields is null

        il.Emit(OpCodes.Ldloc, objectFieldsLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "TryGetValue"));
        il.Emit(OpCodes.Brfalse, notTSObjectLabel);  // Changed: check $IHasFields if not in _fields
        EmitModuleNamespaceDataRead(il, inputs.ObjectStorage.ModuleNamespaces, valueLocal,
            () => il.Emit(OpCodes.Ldarg_0), () => il.Emit(OpCodes.Ldarg_1));
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notTSObjectLabel);

        // Check plain Dictionary<string, object?> (vm.Script objects, CreateObject results, etc.)
        var notDictLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brfalse, notDictLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "TryGetValue"));
        il.Emit(OpCodes.Brfalse, notDictLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notDictLabel);

        // A plain $Object has no generated typed members beyond its dynamic
        // fields/accessor tables. Once those miss, continue through the shared
        // receiver-aware prototype walk. Emitted subclasses still use their
        // $IHasFields dispatch below.
        var notPlainTSObjectLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Brfalse, notPlainTSObjectLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldtoken, inputs.ObjectStorage.Type);
        il.Emit(OpCodes.Call, _types.GetMethod(
            _types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
        il.Emit(OpCodes.Beq, errorPrototypeLookupLabel);
        il.MarkLabel(notPlainTSObjectLabel);

        // A compact JSON record is an ordinary object, not a class instance:
        // own slots win, but an own miss must continue through its mutable
        // [[Prototype]] chain. General IHasFields instances return immediately
        // because their class lookup is handled by the generated carrier.
        if (inputs.Records.Scalars is not null)
        {
            var notScalarRecordLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Records.MarkerInterface);
            il.Emit(OpCodes.Brfalse, notScalarRecordLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.IHasFieldsInterface);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, inputs.IHasFieldsHasProperty);
            il.Emit(OpCodes.Brfalse, errorPrototypeLookupLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.IHasFieldsInterface);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, inputs.IHasFieldsGetProperty);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notScalarRecordLabel);
        }

        // Check $IHasFields interface (covers user-defined classes and $Object subclasses with typed properties)
        var notHasFieldsLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Brfalse, notHasFieldsLabel);

        var classInstanceOwnDescriptor = il.DeclareLocal(_types.Object);
        var classInstanceOwn = il.DefineLabel();
        var classInstancePrototype = il.DeclareLocal(_types.Object);
        // Native IHasFields carriers such as $Process expose their own live
        // properties through the interface. Only emitted guest class templates
        // need the class-prototype shadowing path below.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldtoken, inputs.GuestClassFactoryAttribute);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(typeof(System.Reflection.MemberInfo), "GetCustomAttributes", _types.Type, _types.Boolean));
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Brfalse, classInstanceOwn);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Stloc, classInstanceOwnDescriptor);
        il.Emit(OpCodes.Ldloc, classInstanceOwnDescriptor);
        var classInstanceNoOwn = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, classInstanceNoOwn);
        il.Emit(OpCodes.Ldloc, classInstanceOwnDescriptor);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brfalse, classInstanceOwn);
        il.MarkLabel(classInstanceNoOwn);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, classInstancePrototype);
        il.Emit(OpCodes.Ldloc, classInstancePrototype);
        var classInstanceHasPrototype = il.DefineLabel();
        il.Emit(OpCodes.Brtrue, classInstanceHasPrototype);
        il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(classInstanceHasPrototype);
        il.Emit(OpCodes.Ldloc, classInstancePrototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Reflect.Get);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(classInstanceOwn);

        // Call interface method: ((IHasFields)obj).GetProperty(name)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, inputs.IHasFieldsGetProperty);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notHasFieldsLabel);

        // Check $Error - handle native own properties.  Any remaining name
        // must continue directly on the JavaScript prototype chain: exposing
        // CLR methods here (notably $Error.ToString) would shadow mutable
        // Error.prototype properties.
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
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Errors.Type);
        il.Emit(OpCodes.Callvirt, inputs.Errors.NameGetter);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notErrorNameLabel);

        // Check "message"
        var notErrorMessageLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "message");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorMessageLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Errors.Type);
        il.Emit(OpCodes.Callvirt, inputs.Errors.MessageGetter);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notErrorMessageLabel);

        // Check "stack"
        var notErrorStackLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "stack");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorStackLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Errors.Type);
        il.Emit(OpCodes.Callvirt, inputs.Errors.StackGetter);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notErrorStackLabel);

        // Check "code" — only return if non-null (absent on plain Error objects)
        var notErrorCodeNameLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "code");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorCodeNameLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Errors.Type);
        il.Emit(OpCodes.Callvirt, inputs.Errors.CodeGetter);
        var codeNullLabel = il.DefineLabel();
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, codeNullLabel);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(codeNullLabel);
        il.Emit(OpCodes.Pop); // discard null from Dup
        il.MarkLabel(notErrorCodeNameLabel);

        // Check "syscall" — only return if non-null
        var notErrorSyscallNameLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "syscall");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notErrorSyscallNameLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Errors.Type);
        il.Emit(OpCodes.Callvirt, inputs.Errors.SyscallGetter);
        var syscallNullLabel = il.DefineLabel();
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, syscallNullLabel);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(syscallNullLabel);
        il.Emit(OpCodes.Pop); // discard null from Dup
        il.MarkLabel(notErrorSyscallNameLabel);

        // AggregateError has one additional native own property.  Keep it in
        // the explicit Error dispatch so bypassing CLR reflection does not hide
        // the rejection list from dynamically-typed/caught values.
        var notAggregateErrorsNameLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "errors");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notAggregateErrorsNameLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Errors.AggregateErrorType);
        il.Emit(OpCodes.Brfalse, notAggregateErrorsNameLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Errors.AggregateErrorType);
        il.Emit(OpCodes.Callvirt, inputs.Errors.AggregateErrorErrorsGetter);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notAggregateErrorsNameLabel);

        il.Emit(OpCodes.Br, errorPrototypeLookupLabel);

        il.MarkLabel(notErrorLabel);

        // $StringDecoder dispatch removed — StringDecoder migrated to
        // stdlib/node/string_decoder.ts. Its instances now go through the
        // standard user-class property dispatch path like any other TS class.

        // Try to find a method with this name and wrap as TSFunction
        il.MarkLabel(tryMethodLabel);

        // First try array methods if it's an array
        var noArrayMethodLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ArrayOperations.GetMethod);
        var arrayMethodLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Stloc, arrayMethodLocal);
        il.Emit(OpCodes.Ldloc, arrayMethodLocal);
        il.Emit(OpCodes.Brfalse, noArrayMethodLabel);
        il.Emit(OpCodes.Ldloc, arrayMethodLocal);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(noArrayMethodLabel);

        // Skip all .NET reflection fallbacks for System.Type instances. An
        // emitted `Array` / user-class token bound to a local becomes a
        // System.Type at runtime; `P_0.GetType()` returns RuntimeType, whose
        // .NET properties (IsArray, IsClass, Name, FullName, …) would
        // otherwise bleed through as JS property values — notably making
        // `var f = Array.isArray` resolve to the boolean `false` because
        // IgnoreCase matches System.Type.IsArray and returns its value
        // for typeof(IList<object>). The legitimate static-member lookups
        // for Type live in EmitGetProperty's Type branch (static method
        // → $TSFunction, static field → value, "name" → type.Name) and
        // already ran before falling through here; no further reflection
        // is correct for a Type. Returning $Undefined.Instance matches
        // ECMAScript §7.3.2 Get for absent properties.
        var skipTypeReflectionLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Brtrue, skipTypeReflectionLabel);

        // Repeated reads of a reflection-backed CLR method must return the
        // same bound callable and should not redo reflection / wrapper setup on
        // every invocation. Dynamic own descriptors were checked above, so an
        // expando or monkey-patch still shadows this cache exactly as before.
        var reflectedMethodDictionaryType = _types.MakeGenericType(
            _types.ConcurrentDictionaryOpen, _types.String, _types.Object);
        var reflectedMethodCacheType = _types.MakeGenericType(
            typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>),
            _types.Object,
            reflectedMethodDictionaryType);
        var reflectedMethodDictionaryLocal = il.DeclareLocal(reflectedMethodDictionaryType);
        var reflectedMethodWrapperLocal = il.DeclareLocal(_types.Object);
        var noCachedReflectedMethodLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldsfld, inputs.ReflectedMethodCacheField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, reflectedMethodDictionaryLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            reflectedMethodCacheType,
            "TryGetValue",
            _types.Object,
            reflectedMethodDictionaryType.MakeByRefType()));
        il.Emit(OpCodes.Brfalse, noCachedReflectedMethodLabel);
        il.Emit(OpCodes.Ldloc, reflectedMethodDictionaryLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, reflectedMethodWrapperLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            reflectedMethodDictionaryType,
            "TryGetValue",
            _types.String,
            _types.Object.MakeByRefType()));
        il.Emit(OpCodes.Brfalse, noCachedReflectedMethodLabel);
        il.Emit(OpCodes.Ldloc, reflectedMethodWrapperLocal);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noCachedReflectedMethodLabel);

        // Fallback: Try reflection-based property access for runtime-emitted types
        // This handles types like $Readable, $Writable, $Duplex that don't implement $IHasFields

        // Convert camelCase name to PascalCase for .NET property lookup
        // e.g., "readable" -> "Readable", "readableEnded" -> "ReadableEnded"
        var pascalNameLocal = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ToPascalCase);
        il.Emit(OpCodes.Stloc, pascalNameLocal);

        var noPropertyLabel = il.DefineLabel();
        if (inputs.NativePropertyGetter is { } nativeGetter)
        {
            var getter = il.DeclareLocal(_types.MethodInfo);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "GetType"));
            il.Emit(OpCodes.Ldloc, pascalNameLocal);
            il.Emit(OpCodes.Call, nativeGetter); il.Emit(OpCodes.Stloc, getter);
            il.Emit(OpCodes.Ldloc, getter); il.Emit(OpCodes.Brfalse, noPropertyLabel);
            il.Emit(OpCodes.Ldloc, getter); il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodInfo, "Invoke", _types.Object, _types.ObjectArray));
            EmitNormalizeClrNumericReturn(il); il.Emit(OpCodes.Ret);
        }
        else
        {
            // Try to get property: obj.GetType().GetProperty(pascalName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.IgnoreCase)
            var propertyInfoLocal = il.DeclareLocal(_types.PropertyInfo);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
            il.Emit(OpCodes.Ldloc, pascalNameLocal);
            il.Emit(OpCodes.Ldc_I4, (int)(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.IgnoreCase));
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetProperty", _types.String, typeof(System.Reflection.BindingFlags)));
            il.Emit(OpCodes.Stloc, propertyInfoLocal);

            // If property found, call getter
            il.Emit(OpCodes.Ldloc, propertyInfoLocal);
            il.Emit(OpCodes.Brfalse, noPropertyLabel);

            // return propertyInfo.GetValue(obj)
            il.Emit(OpCodes.Ldloc, propertyInfoLocal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.PropertyInfo, "GetValue", _types.Object));
            EmitNormalizeClrNumericReturn(il);
            il.Emit(OpCodes.Ret);

        }

        il.MarkLabel(noPropertyLabel);

        if (inputs.NativePropertyGetter is null && inputs.ExternalFieldReads)
        {
            // Managed CLR instances can cross an any/object boundary after
            // construction. Match the interop spelling before the exact CLR
            // spelling; source-class names already returned through IHasFields.
            // Native output keeps its completed owner/property contract above.
            var owner = il.DeclareLocal(_types.Type);
            var field = il.DeclareLocal(_types.FieldInfo);
            var foundField = il.DefineLabel();
            var noField = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "GetType"));
            il.Emit(OpCodes.Stloc, owner);
            void EmitFieldQuery(Action emitName)
            {
                il.Emit(OpCodes.Ldloc, owner);
                emitName();
                il.Emit(OpCodes.Ldc_I4, (int)(BindingFlags.Instance | BindingFlags.Public));
                il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetField", _types.String, typeof(BindingFlags)));
                il.Emit(OpCodes.Stloc, field);
            }
            EmitFieldQuery(() => il.Emit(OpCodes.Ldloc, pascalNameLocal));
            il.Emit(OpCodes.Ldloc, field);
            il.Emit(OpCodes.Brtrue, foundField);
            EmitFieldQuery(() => il.Emit(OpCodes.Ldarg_1));
            il.MarkLabel(foundField);
            il.Emit(OpCodes.Ldloc, field);
            il.Emit(OpCodes.Brfalse, noField);
            il.Emit(OpCodes.Ldloc, field);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.FieldInfo, "GetValue", _types.Object));
            EmitNormalizeClrNumericReturn(il);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(noField);
        }

        // Fallback: Try reflection-based method lookup for runtime-emitted types
        // This handles methods like Push, Pipe, etc. on $Readable, $Writable, $Dir, etc.
        // Uses SafeGetMethod so overloaded methods (e.g. Guid.ToString, StringBuilder.Append)
        // don't crash with AmbiguousMatchException.
        var methodInfoLocal = il.DeclareLocal(_types.MethodInfo);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldloc, pascalNameLocal);
        il.Emit(OpCodes.Ldc_I4, (int)(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.IgnoreCase));
        EmitReflectedMethodQuery(il, inputs.SafeGetMethod, methodInfoLocal);

        // If method found, wrap in $TSFunction and return
        var noMethodLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, methodInfoLocal);
        il.Emit(OpCodes.Brfalse, noMethodLabel);

        // Wrap in $TSFunction: new $TSFunction(target, methodInfo), then publish
        // the stable bound wrapper. GetOrAdd handles the unlikely case where
        // two threads first access the same receiver/name concurrently.
        il.Emit(OpCodes.Ldarg_0);  // target object
        il.Emit(OpCodes.Ldloc, methodInfoLocal);
        EmitReflectedFunctionConstructor(il, inputs.TSFunctionCtor, _nativeUnionParameters?.ReflectionQuery(il, methodInfoLocal), cached: false);
        il.Emit(OpCodes.Stloc, reflectedMethodWrapperLocal);
        il.Emit(OpCodes.Ldsfld, inputs.ReflectedMethodCacheField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            reflectedMethodCacheType,
            "GetOrCreateValue",
            _types.Object));
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, reflectedMethodWrapperLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            reflectedMethodDictionaryType,
            "GetOrAdd",
            _types.String,
            _types.Object));
        il.Emit(OpCodes.Ret);

        il.MarkLabel(noMethodLabel);

        // Fallback: Try GetMember(string) method for types like $DiffieHellman, $ECDH
        // that expose properties only through their GetMember dispatch method.
        var getMemberLocal = il.DeclareLocal(_types.MethodInfo);
        var noGetMemberLabel = il.DefineLabel();

        // Guard: if obj is a System.Type (e.g. a compiled class reference used as
        // a dynamic target), its inherited GetMember overloads cause
        // AmbiguousMatchException from GetMethod(name, flags). Skip the fallback
        // for Type instances — their PropertyDescriptorStore entries (if any)
        // were already consulted above.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Brtrue, noGetMemberLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldstr, "GetMember");
        il.Emit(OpCodes.Ldc_I4, (int)(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public));
        il.Emit(OpCodes.Call, inputs.SafeGetMethod);
        il.Emit(OpCodes.Stloc, getMemberLocal);

        il.Emit(OpCodes.Ldloc, getMemberLocal);
        il.Emit(OpCodes.Brfalse, noGetMemberLabel);

        // Call GetMember(name): methodInfo.Invoke(obj, new object[] { name })
        var getMemberResultLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, getMemberLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_1); // name
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodInfo, "Invoke", _types.Object, _types.ObjectArray));
        EmitNormalizeClrNumericReturn(il);
        il.Emit(OpCodes.Stloc, getMemberResultLocal);

        // If result is null, fall through to undefined
        var getMemberNullLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, getMemberResultLocal);
        il.Emit(OpCodes.Brfalse, getMemberNullLabel);

        // If result is $TSFunction or $BoundTSFunction, return as-is (fast path)
        var returnCallableAsIsLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, getMemberResultLocal);
        il.Emit(OpCodes.Isinst, inputs.TSFunctionType);
        il.Emit(OpCodes.Brtrue, returnCallableAsIsLabel);
        il.Emit(OpCodes.Ldloc, getMemberResultLocal);
        il.Emit(OpCodes.Isinst, inputs.BoundTSFunctionType);
        il.Emit(OpCodes.Brtrue, returnCallableAsIsLabel);

        // Check if result has a "Call" method — if so it's a callable (BuiltInMethod etc.)
        // and should be wrapped in $MethodCallable for dispatch through InvokeMethodValue.
        // Objects without "Call" (property values like SearchParams) are returned as-is.
        var returnAsIsLabel = il.DefineLabel();
        var callMethodLocal = il.DeclareLocal(_types.MethodInfo);
        il.Emit(OpCodes.Ldloc, getMemberResultLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldstr, "Call");
        il.Emit(OpCodes.Ldc_I4, (int)(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public));
        il.Emit(OpCodes.Call, inputs.SafeGetMethod);
        il.Emit(OpCodes.Stloc, callMethodLocal);
        il.Emit(OpCodes.Ldloc, callMethodLocal);
        il.Emit(OpCodes.Brfalse, returnAsIsLabel);

        // Has "Call" method → wrap in $MethodCallable
        il.Emit(OpCodes.Ldloc, getMemberResultLocal);
        NativePrototypeFieldsLookup.EmitCarrierCreate(_nativePrototypeFields, il, inputs.MethodCallableCtor);
        il.Emit(OpCodes.Ret);

        // Return $TSFunction/$BoundTSFunction as-is
        il.MarkLabel(returnCallableAsIsLabel);
        il.Emit(OpCodes.Ldloc, getMemberResultLocal);
        il.Emit(OpCodes.Ret);

        // Return non-callable values as-is
        il.MarkLabel(returnAsIsLabel);
        il.Emit(OpCodes.Ldloc, getMemberResultLocal);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(getMemberNullLabel);

        il.MarkLabel(skipTypeReflectionLabel);
        il.MarkLabel(noGetMemberLabel);

        // Ordinary [[Get]] continues on the receiver's [[Prototype]] after
        // all own-property mechanisms miss. Specialized GetProperty arms for
        // intrinsic CLR-backed objects delegate here, but this helper used to
        // return undefined immediately; arbitrary inherited properties on
        // RegExp.prototype, Error.prototype, Promise.prototype, and explicit
        // Object.setPrototypeOf targets were consequently invisible.
        il.MarkLabel(errorPrototypeLookupLabel);

        // Object.prototype methods inherited by CLR-backed intrinsic objects
        // must be bound to the original receiver, not to Object.prototype.
        // The generic prototype recursion below is correct for data/accessor
        // values but would bind these helper wrappers to the prototype dict.
        void EmitInheritedObjectMethod(string jsName, MethodBuilder helper)
        {
            var notThisMethodLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, jsName);
            il.Emit(OpCodes.Call, _types.GetMethod(
                _types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notThisMethodLabel);
            il.Emit(OpCodes.Ldarg_0);
            var parameterMethod1 = EmitReflectedMethodLiteral(il, helper);
            EmitReflectedFunctionConstructor(il, inputs.TSFunctionCtor, parameterMethod1, cached: false);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notThisMethodLabel);
        }
        EmitInheritedObjectMethod("hasOwnProperty", inputs.ObjectOwnProperties.HasOwnProperty);
        EmitInheritedObjectMethod("propertyIsEnumerable", inputs.ObjectOwnProperties.IsEnumerable);
        EmitInheritedObjectMethod("isPrototypeOf", inputs.ObjectPrototypes.IsPrototypeOf);

        var noPrototypeLabel = il.DefineLabel();
        var prototypeLocal = il.DeclareLocal(_types.Object);
        // Internal runtime probes historically use GetProperty(undefined, k)
        // as a non-throwing "not present" check (notably awaitable coercion).
        // Preserve that contract rather than passing the sentinel to the
        // public Object.getPrototypeOf semantics, which correctly throw.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, noPrototypeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, prototypeLocal);
        il.Emit(OpCodes.Ldloc, prototypeLocal);
        il.Emit(OpCodes.Brfalse, noPrototypeLabel);
        // Guard malformed host/custom prototype cycles from recursing forever.
        il.Emit(OpCodes.Ldloc, prototypeLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Beq, noPrototypeLabel);
        il.Emit(OpCodes.Ldloc, prototypeLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Reflect.Get);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(noPrototypeLabel);
        il.MarkLabel(nullLabel);
        // Return $Undefined.Instance for non-existent properties (JavaScript semantics)
        il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
        il.Emit(OpCodes.Ret);
    }

    private void EmitGetListProperty(TypeBuilder typeBuilder, EmittedObjectReadRuntime objectRead, GetListPropertyInputs inputs)
    {
        // GetListProperty(list: List<object>, name: string) -> object?
        // Returns length as double, or a $BoundArrayMethod for array methods
        var method = typeBuilder.DefineMethod(
            "GetListProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.ListOfObject, _types.String]
        );
        objectRead.ListProperty = method;

        var il = method.GetILGenerator();

        var lengthLabel = il.DefineLabel();
        var returnNullLabel = il.DefineLabel();
        var createBoundMethodLabel = il.DefineLabel();

        // if (name == "length") goto lengthLabel
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, lengthLabel);

        // if (name == "raw") - check for TemplateStringsList.raw property
        var rawLabel = il.DefineLabel();
        var skipRawLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "raw");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, rawLabel);
        il.Emit(OpCodes.Br, skipRawLabel);

        il.MarkLabel(rawLabel);
        // For tagged template arrays, call emitted TemplateStringsList.raw getter.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Templates.StringsListType);
        il.Emit(OpCodes.Brfalse, returnNullLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Templates.StringsListType);
        il.Emit(OpCodes.Callvirt, inputs.Templates.RawGetter);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(skipRawLabel);

        // Check for known array method names
        // For each method name, if match, create $BoundArrayMethod
        // Must stay in sync with EmitBoundArrayMethodFinalize's dispatch switch
        // (RuntimeEmitter.Arrays.cs) and ArrayEmitter.cs static dispatch.
        string[] methodNames = [
            "join", "push", "pop", "shift", "unshift", "slice", "splice",
            "indexOf", "lastIndexOf", "includes", "concat", "reverse", "sort", "map", "filter", "forEach",
            "find", "findIndex", "findLast", "findLastIndex", "some", "every",
            "reduce", "reduceRight",
            "flat", "flatMap", "at",
            "toSorted", "toSpliced", "toReversed", "with",
            "fill", "copyWithin",
            "entries", "keys", "values",
            "toString", "toLocaleString"
        ];

        // When source code can replace array methods or install descriptors,
        // resolve the live own/prototype slot below. The compact bound-method
        // shortcut also cannot represent a method value with a later receiver.
        // VM member reads likewise require these canonical prototype functions.
        foreach (var methodName in methodNames.Where(_ =>
                     !inputs.ArrayPrototypeMutation
                     && !inputs.DynamicPropertyDescriptors
                     && !inputs.ExposeArrayMethodValues))
        {
            var skipLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, methodName);
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brfalse, skipLabel);

            // Create $BoundArrayMethod(list, name) and return
            il.Emit(OpCodes.Ldarg_0); // list
            il.Emit(OpCodes.Ldarg_1); // name
            il.Emit(OpCodes.Newobj, inputs.ArrayOperations.BoundMethodCtor);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(skipLabel);
        }

        // No known array method match — check PropertyDescriptorStore for custom defined properties
        il.MarkLabel(returnNullLabel);
        var reallyNullLabel = il.DefineLabel();
        var pdsDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        il.Emit(OpCodes.Ldarg_0); // list (as object)
        il.Emit(OpCodes.Ldarg_1); // name
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, pdsDescLocal);
        il.Emit(OpCodes.Ldloc, pdsDescLocal);
        il.Emit(OpCodes.Brfalse, reallyNullLabel);
        // Return descriptor.Value
        il.Emit(OpCodes.Ldloc, pdsDescLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.GetGetMethod()!);
        il.Emit(OpCodes.Ret);

        // Final fallback: walk Array.prototype, then Object.prototype singleton
        // dicts. ECMA-262 says a List receiver inherits from %Array.prototype%
        // which inherits from %Object.prototype%, so user-added entries
        // (`Array.prototype.foo = 1`) reach indexed-access reads as
        // `arr.foo === 1`, and Object.prototype methods like hasOwnProperty,
        // toString, valueOf flow through too. Populate both prototype dicts
        // if not yet populated.
        il.MarkLabel(reallyNullLabel);
        var arrayProtoFallbackLabel = il.DefineLabel();
        var objectProtoFallbackLabel = il.DefineLabel();
        il.Emit(OpCodes.Call, inputs.ArrayOperations.PrototypePopulateMethod);
        // Accessor descriptors live in the descriptor store rather than the
        // prototype dictionary's data-value slot. Invoke an inherited
        // Array.prototype getter with the original array as receiver before
        // consulting ordinary prototype values (notably a poisoned `then`
        // observed by Promise resolving functions).
        var arrayProtoGetterLocal = il.DeclareLocal(_types.Object);
        var noArrayProtoGetterLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, inputs.ArrayOperations.PrototypeField);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, arrayProtoGetterLocal);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.TryGetGetter);
        il.Emit(OpCodes.Brfalse, noArrayProtoGetterLabel);
        il.Emit(OpCodes.Ldloc, arrayProtoGetterLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        var invokeArrayProtoGetterLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, invokeArrayProtoGetterLabel);
        il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(invokeArrayProtoGetterLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, arrayProtoGetterLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Call, inputs.InvokeMethodValue);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noArrayProtoGetterLabel);
        var arrayProtoValLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldsfld, inputs.ArrayOperations.PrototypeField);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, arrayProtoValLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "TryGetValue",
            [_types.String, _types.Object.MakeByRefType()])!);
        il.Emit(OpCodes.Brfalse, arrayProtoFallbackLabel);
        il.Emit(OpCodes.Ldloc, arrayProtoValLocal);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(arrayProtoFallbackLabel);
        // Walk to Object.prototype for shared methods like hasOwnProperty.
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.Populate);
        il.Emit(OpCodes.Ldsfld, inputs.ObjectPrototypes.Prototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, arrayProtoValLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "TryGetValue",
            [_types.String, _types.Object.MakeByRefType()])!);
        il.Emit(OpCodes.Brfalse, objectProtoFallbackLabel);
        il.Emit(OpCodes.Ldloc, arrayProtoValLocal);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(objectProtoFallbackLabel);
        // Missing-property reads should return JS undefined, not C# null —
        // tests assert `arr.foo === undefined` not `arr.foo === null`.
        il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
        il.Emit(OpCodes.Ret);

        // Length for legacy List carriers. Arguments reads use ordinary descriptors.
        il.MarkLabel(lengthLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);
    }

    private void EmitGetMapProperty(TypeBuilder typeBuilder, EmittedMapRuntime map, MethodInfo reflectGet)
    {
        // GetMapProperty(map: Dictionary<object,object>, name: string) -> object?
        // Returns size as double, or a $BoundMapMethod wrapper for known Map methods.
        // Mirrors GetListProperty — ensures duck typing works across module boundaries:
        // typeof map.get === 'function' and map.get.call(map, k) both work on a Map
        // received from another module.
        var method = typeBuilder.DefineMethod(
            "GetMapProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.DictionaryObjectObject, _types.String]
        );
        map.GetProperty = method;

        var il = method.GetILGenerator();

        var sizeLabel = il.DefineLabel();

        // if (name == "size") goto sizeLabel
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "size");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, sizeLabel);

        // For each known Map method name, return a $BoundMapMethod wrapper.
        string[] methodNames = ["get", "set", "has", "delete", "clear",
            "keys", "values", "entries", "forEach"];

        foreach (var methodName in methodNames)
        {
            var skipLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, methodName);
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brfalse, skipLabel);

            il.Emit(OpCodes.Ldarg_0); // map
            il.Emit(OpCodes.Ldarg_1); // name
            il.Emit(OpCodes.Newobj, map.BoundMethodConstructor);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(skipLabel);
        }

        // Live prototype methods must remain unbound on ordinary reads.
        il.Emit(OpCodes.Ldsfld, map.Prototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, reflectGet);
        il.Emit(OpCodes.Ret);

        // size case: return (double)map.Count
        il.MarkLabel(sizeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.DictionaryObjectObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);
    }

    private void EmitGetSetProperty(TypeBuilder typeBuilder, EmittedSetRuntime set, FieldInfo undefinedInstance)
    {
        // GetSetProperty(set: HashSet<object>, name: string) -> object?
        // Returns size as double, or a $BoundSetMethod wrapper for known Set methods
        // (including ES2025 set operations). Mirrors GetListProperty / GetMapProperty.
        var method = typeBuilder.DefineMethod(
            "GetSetProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.HashSetOfObject, _types.String]
        );
        set.GetProperty = method;

        var il = method.GetILGenerator();

        var sizeLabel = il.DefineLabel();

        // if (name == "size") goto sizeLabel
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "size");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, sizeLabel);

        // For each known Set method name, return a $BoundSetMethod wrapper.
        string[] methodNames = ["add", "has", "delete", "clear",
            "keys", "values", "entries", "forEach",
            "union", "intersection", "difference", "symmetricDifference",
            "isSubsetOf", "isSupersetOf", "isDisjointFrom"];

        foreach (var methodName in methodNames)
        {
            var skipLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, methodName);
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brfalse, skipLabel);

            il.Emit(OpCodes.Ldarg_0); // set
            il.Emit(OpCodes.Ldarg_1); // name
            il.Emit(OpCodes.Newobj, set.BoundMethodConstructor);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(skipLabel);
        }

        // Missing JavaScript properties use the guest undefined sentinel.
        il.Emit(OpCodes.Ldsfld, undefinedInstance);
        il.Emit(OpCodes.Ret);

        // size case: return (double)set.Count
        il.MarkLabel(sizeLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.HashSetOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);
    }

    private void DeclareObjectReadProperty(TypeBuilder typeBuilder, EmittedObjectReadRuntime objectRead)
    {
        objectRead.Property = typeBuilder.DefineMethod(
            "GetProperty",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object, _types.String]);
    }

    private void EmitGetProperty(EmittedObjectReadRuntime objectRead, GetPropertyInputs inputs)
    {
        // Signature forward-declared by DefineRuntimeClassPhase1.
        var method = (MethodBuilder)objectRead.Property;

        var il = method.GetILGenerator();
        var nullLabel = il.DefineLabel();

        void EmitBoundRuntimeMethod(MethodBuilder helper, string jsName, int jsLength)
        {
            il.Emit(OpCodes.Ldarg_0);
            var parameterMethod2 = EmitReflectedMethodLiteral(il, helper);
            il.Emit(OpCodes.Ldstr, jsName);
            il.Emit(OpCodes.Ldc_I4, jsLength);
            EmitReflectedFunctionConstructor(il, inputs.TSFunctionCtorWithCache, parameterMethod2, cached: true);
            il.Emit(OpCodes.Ret);
        }

        // null check
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, nullLabel);
        // Actual namespace own data wins over inherited Object.prototype names.
        if (inputs.ObjectStorage.ModuleNamespaces is { } namespaces)
        {
            var namespaceValue = il.DeclareLocal(_types.Object);
            var ordinary = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, namespaceValue);
            il.Emit(OpCodes.Call, namespaces.TryRead);
            il.Emit(OpCodes.Brfalse, ordinary);
            il.Emit(OpCodes.Ldloc, namespaceValue);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(ordinary);
        }

        // globalThis/global sentinel (#271): a value-position globalThis reads
        // properties through GlobalThisGetProperty (user props → built-in
        // constructors/singletons), so `root.Object`/`root.Math` resolve to real
        // values. Checked first so the bare-object sentinel never falls through to
        // the class-instance handler (which would report every member undefined).
        var notGlobalThisLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, inputs.GlobalThisSingletonField);
        il.Emit(OpCodes.Bne_Un, notGlobalThisLabel);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.GlobalThisGetProperty);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notGlobalThisLabel);

        if (inputs.Vm is not null)
        {
            var ordinaryVmValue = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.Vm.IsMappedValue);
            il.Emit(OpCodes.Brfalse, ordinaryVmValue);
            var descriptor = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            var noOwn = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, descriptor);
            il.Emit(OpCodes.Ldloc, descriptor);
            il.Emit(OpCodes.Brfalse, noOwn);
            EmitDescriptorReadAndReturn(il, inputs.DescriptorStorage, descriptor,
                () => il.Emit(OpCodes.Ldarg_0), inputs.InvokeMethodValue, inputs.UndefinedInstance, inputs.UndefinedType);
            il.MarkLabel(noOwn);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.Vm.ReadMappedProperty);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(ordinaryVmValue);
        }
        var notDefinitionValue = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ClassDefinitions.Type);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, notDefinitionValue);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.ClassDefinitions.ReadProperty);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDefinitionValue);
        il.Emit(OpCodes.Pop);

        // Proxy check: uses obj.GetType().FullName comparison (no SharpTS.dll dependency)
        var notProxyLabel = il.DefineLabel();
        EmitProxyGetPropertyCheck(
            il,
            objectRead,
            new ProxyGetPropertyCheckInputs(
                inputs.GetFunctionMethod,
                inputs.InvokeMethodUnwrapped,
                inputs.ObjectDescriptors,
                inputs.Reflect,
                inputs.Errors,
                NativeProxyRejection: inputs.NativeProxyRejection
            ),
            () => il.Emit(OpCodes.Ldarg_0),
            () => il.Emit(OpCodes.Ldarg_1),
            notProxyLabel
        );

        il.MarkLabel(notProxyLabel);

        // $TSNamespace - call ns.Get(name)
        var notNamespaceLabel = il.DefineLabel();
        EmitNamespaceGetBranch(
            il,
            new NamespaceGetBranchInputs(inputs.TSNamespaceGet, inputs.TSNamespaceType),
            notNamespaceLabel
        );
        il.MarkLabel(notNamespaceLabel);

        // $Object (with getter/setter support) - obj.GetProperty(name) + PDS + proto walk.
        var notTSObjectLabel = il.DefineLabel();
        EmitTSObjectGetBranch(
            il,
            new TSObjectGetBranchInputs(
                inputs.DescriptorStorage,
                inputs.InvokeMethodValue,
                inputs.ObjectOwnProperties,
                inputs.ObjectPrototypes,
                inputs.ObjectStorage,
                inputs.Symbols,
                inputs.TSFunctionCtor,
                inputs.UndefinedInstance
            ),
            inputs.Reflect.Get,
            notTSObjectLabel
        );
        il.MarkLabel(notTSObjectLabel);

        // Native collection slots are inherited. An own descriptor shadows
        // them and must be read before the native member dispatch returns.
        var collectionDescriptorRead = il.DefineLabel();
        var noCollectionDescriptor = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.DictionaryObjectObject);
        il.Emit(OpCodes.Brtrue, collectionDescriptorRead);
        if (inputs.WeakMap is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.ConditionalWeakTableObjectObject);
            il.Emit(OpCodes.Brtrue, collectionDescriptorRead);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.HashSetOfObject);
        il.Emit(OpCodes.Brfalse, noCollectionDescriptor);
        il.MarkLabel(collectionDescriptorRead);
        var collectionDescriptor = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, collectionDescriptor);
        il.Emit(OpCodes.Ldloc, collectionDescriptor);
        il.Emit(OpCodes.Brfalse, noCollectionDescriptor);
        EmitDescriptorReadAndReturn(il, inputs.DescriptorStorage, collectionDescriptor,
            () => il.Emit(OpCodes.Ldarg_0), inputs.InvokeMethodValue, inputs.UndefinedInstance, inputs.UndefinedType);
        il.MarkLabel(noCollectionDescriptor);

        // Map (Dictionary<object, object>) - "size" + $BoundMapMethod wrappers.
        if (inputs.Map is not null)
        {
            var notMapLabel = il.DefineLabel();
            EmitMapGetBranch(il, inputs.Map, notMapLabel);
            il.MarkLabel(notMapLabel);
        }

        // Set (HashSet<object>) - duck-typed access via GetSetProperty.
        if (inputs.Set is not null)
        {
            var notSetLabel = il.DefineLabel();
            EmitSetGetBranch(il, inputs.Set, notSetLabel);
            il.MarkLabel(notSetLabel);
        }

        // Dictionary (regular object) - own entries, PDS, prototype chain, Object.prototype.
        var notDictLabel = il.DefineLabel();
        EmitDictGetBranch(
            il,
            new DictGetBranchInputs(
                inputs.Abort,
                inputs.DescriptorStorage,
                inputs.InvokeMethodValue,
                inputs.ObjectOwnProperties,
                inputs.ObjectPrototypes,
                inputs.Reflect,
                inputs.TSFunctionBindThis,
                inputs.TSFunctionCtorWithCache,
                inputs.TSFunctionExpectsThisField,
                inputs.TSFunctionGetOrCreate,
                inputs.TSFunctionType,
                inputs.UndefinedInstance,
                inputs.UndefinedType
            ),
            notDictLabel
        );
        il.MarkLabel(notDictLabel);

        // User Array subclass (#233): a guest class extending Array derives
        // from $Array AND implements $IHasFields. Its class members (declared
        // fields, getters, methods) take precedence over the built-in array
        // surface; the per-class GetProperty returns $Undefined on miss, in
        // which case we fall through to the ordinary $Array dispatch below.
        var notArraySubclassLabel = il.DefineLabel();
        var arraySubclassMissLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Brfalse, notArraySubclassLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Brfalse, notArraySubclassLabel);

        // Own Array exotic slots take precedence over inherited class members.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, notArraySubclassLabel);
        var subclassIndex = il.DeclareLocal(_types.UInt32);
        var subclassNamedProperty = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, subclassIndex);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.UInt32, "TryParse", _types.String, _types.UInt32.MakeByRefType()));
        il.Emit(OpCodes.Brfalse, subclassNamedProperty);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca, subclassIndex);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.UInt32, "ToString"));
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brfalse, subclassNamedProperty);
        il.Emit(OpCodes.Ldloc, subclassIndex);
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Beq, subclassNamedProperty);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Ldloc, subclassIndex);
        il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.Callvirt, inputs.ArrayStorage.HasIndex);
        il.Emit(OpCodes.Brtrue, notArraySubclassLabel);
        il.MarkLabel(subclassNamedProperty);

        var arraySubclassOwnDescriptor = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var noArraySubclassOwnDescriptor = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, arraySubclassOwnDescriptor);
        il.Emit(OpCodes.Ldloc, arraySubclassOwnDescriptor);
        il.Emit(OpCodes.Brfalse, noArraySubclassOwnDescriptor);
        EmitDescriptorReadAndReturn(il, inputs.DescriptorStorage, arraySubclassOwnDescriptor,
            () => il.Emit(OpCodes.Ldarg_0), inputs.InvokeMethodValue, inputs.UndefinedInstance, inputs.UndefinedType);
        il.MarkLabel(noArraySubclassOwnDescriptor);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.IHasFieldsInterface);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, inputs.IHasFieldsGetProperty);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
        il.Emit(OpCodes.Beq, arraySubclassMissLabel);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(arraySubclassMissLabel);
        il.Emit(OpCodes.Pop);
        il.MarkLabel(notArraySubclassLabel);

        // $Array - "length"/"constructor"/index/methods. MUST come BEFORE the plain
        // List arm so sparse-aware length is used ($Array inherits List<object?>);
        // otherwise `new Array(10_000_000).length` returns 0.
        var notSharpTSArrayLabel = il.DefineLabel();
        EmitSharpTSArrayGetBranch(
            il,
            objectRead,
            new SharpTSArrayGetBranchInputs(
                inputs.ArrayStorage,
                inputs.DescriptorStorage,
                inputs.InvokeMethodValue,
                inputs.ObjectPrototypes,
                inputs.Reflect,
                inputs.UndefinedInstance,
                inputs.UndefinedType
            ),
            notSharpTSArrayLabel
        );
        il.MarkLabel(notSharpTSArrayLabel);

        // List - "length"/"constructor"/index/methods.
        var notListLabel = il.DefineLabel();
        EmitListGetBranch(
            il,
            objectRead,
            new ListGetBranchInputs(
                inputs.ArgumentsType,
                inputs.ArrayStorage,
                inputs.DescriptorStorage,
                inputs.InvokeMethodValue,
                inputs.ObjectPrototypes,
                inputs.Reflect,
                inputs.UndefinedInstance,
                inputs.UndefinedType
            ),
            notListLabel
        );
        il.MarkLabel(notListLabel);

        // Distinct table types keep the prototype and method surfaces separate.
        if (inputs.WeakMap is not null || inputs.WeakSet is not null)
        {
            void EmitWeakMethod(string name, MethodBuilder helper, int length)
            {
                var next = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldstr, name);
                il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
                il.Emit(OpCodes.Brfalse, next);
                EmitBoundRuntimeMethod(helper, name, length);
                il.MarkLabel(next);
            }

            if (inputs.WeakMap is { } weakMap)
            {
                var notWeakMap = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, _types.ConditionalWeakTableObjectObject);
                il.Emit(OpCodes.Brfalse, notWeakMap);
                EmitWeakMethod("get", weakMap.Get, 1);
                EmitWeakMethod("set", weakMap.Set, 2);
                EmitWeakMethod("has", weakMap.Has, 1);
                EmitWeakMethod("delete", weakMap.Delete, 1);
                il.Emit(OpCodes.Ldsfld, weakMap.Prototype);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, inputs.Reflect.Get);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(notWeakMap);
            }
            if (inputs.WeakSet is { } weakSet)
            {
                var notWeakSet = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, _types.ConditionalWeakTableObjectString);
                il.Emit(OpCodes.Brfalse, notWeakSet);
                EmitWeakMethod("add", weakSet.Add, 1);
                EmitWeakMethod("has", weakSet.Has, 1);
                EmitWeakMethod("delete", weakSet.Delete, 1);
                il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(notWeakSet);
            }
        }

        if (inputs.WeakRef is not null)
        {
            var notWeakRefLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.WeakReferenceObject);
            il.Emit(OpCodes.Brfalse, notWeakRefLabel);
            var notDerefLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "deref");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notDerefLabel);
            EmitBoundRuntimeMethod(inputs.WeakRef!.Dereference, "deref", 0);
            il.MarkLabel(notDerefLabel);
            il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notWeakRefLabel);
        }

        // FinalizationRegistry is an internal four-slot object[]. Intercept its
        // unique method names before the generic arguments-array branch.
        if (inputs.FinalizationRegistry.Implementation is not null)
        {
            var notFinalizationRegistryLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.ObjectArray);
            il.Emit(OpCodes.Brfalse, notFinalizationRegistryLabel);

            var notRegisterLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "register");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notRegisterLabel);
            EmitBoundRuntimeMethod(inputs.FinalizationRegistry.RequireImplementation().Register, "register", 2);
            il.MarkLabel(notRegisterLabel);

            var notUnregisterLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "unregister");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notUnregisterLabel);
            EmitBoundRuntimeMethod(inputs.FinalizationRegistry.RequireImplementation().Unregister, "unregister", 1);
            il.MarkLabel(notUnregisterLabel);
            il.Emit(OpCodes.Br, notFinalizationRegistryLabel);
            il.MarkLabel(notFinalizationRegistryLabel);
        }

        // object[] (compiled `arguments` representation) - "length"/index.
        var notObjectArrayLabel = il.DefineLabel();
        EmitObjectArrayGetBranch(il, inputs.UndefinedInstance, notObjectArrayLabel);
        il.MarkLabel(notObjectArrayLabel);

        // String - "length"/"constructor"/index/String.prototype methods.
        var notStringArmLabel = il.DefineLabel();
        EmitStringGetBranch(il, inputs.Strings, inputs.Reflect.Get, notStringArmLabel);
        il.MarkLabel(notStringArmLabel);

        // $Buffer - "length" and "toString". Only meaningful when some feature
        // emitted $Buffer (crypto/fs/zlib/http/fetch/dgram/net).
        if (inputs.Buffer is not null)
        {
            var notBufferLabel = il.DefineLabel();
            EmitBufferGetBranch(il, new BufferGetBranchInputs(inputs.Buffer, inputs.TSFunctionCtor,
                inputs.TSFunctionGetOrCreate, inputs.UndefinedInstance), notBufferLabel);
            il.MarkLabel(notBufferLabel);
        }

        // $Stats - isFile, isDirectory, size, etc. Only when fs is on.
        if (inputs.FileSystem is not null)
        {
            var notStatsLabel = il.DefineLabel();
            EmitStatsGetBranch(il, new StatsGetBranchInputs(inputs.FileSystem, inputs.TSFunctionCtor), notStatsLabel);
            il.MarkLabel(notStatsLabel);
        }

        // Host delegates are used for a handful of anonymous built-in
        // functions (notably Proxy revocation functions).  Their CLR Invoke
        // signature is an implementation detail: ECMAScript exposes an empty
        // name and zero length, while call/apply/bind still use the ordinary
        // callable wrappers.
        var notAnonymousDelegateLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.FuncObjectArrayToObject);
        il.Emit(OpCodes.Brfalse, notAnonymousDelegateLabel);
        var anonymousDelegateNotLengthLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brfalse, anonymousDelegateNotLengthLabel);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(anonymousDelegateNotLengthLabel);
        var anonymousDelegateNotNameLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "name");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brfalse, anonymousDelegateNotNameLabel);
        il.Emit(OpCodes.Ldstr, string.Empty);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(anonymousDelegateNotNameLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.GetFunctionMethod);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notAnonymousDelegateLabel);

        // $TSFunction - check for bind/call/apply
        var notTSFunctionLabel = il.DefineLabel();
        EmitFunctionGetBranch(il, inputs.GetFunctionMethod, inputs.TSFunctionType, notTSFunctionLabel);
        il.MarkLabel(notTSFunctionLabel);

        // $BoundTSFunction - also check for bind/call/apply
        var notBoundFunctionLabel = il.DefineLabel();
        EmitFunctionGetBranch(il, inputs.GetFunctionMethod, inputs.BoundTSFunctionType, notBoundFunctionLabel);
        il.MarkLabel(notBoundFunctionLabel);

        // $CJSModule - route to the module's GetMember(name) for exports/id/filename/etc.
        // Only emitted when the program uses CommonJS (require/module/exports).
        if (inputs.CommonJs is not null)
        {
            var notCjsModuleLabel = il.DefineLabel();
            EmitCjsModuleGetBranch(il, inputs.CommonJs!, notCjsModuleLabel);
            il.MarkLabel(notCjsModuleLabel);
        }

        // RegExp instances expose lastIndex as own data and inherit live
        // flag accessors and methods from RegExp.prototype.
        if (inputs.RegExps.Implementation is not null)
        {
            var notRegExpLabel = il.DefineLabel();
            EmitRegExpGetBranch(
                il,
                new RegExpGetBranchInputs(
                    _features.UsesRegExpPrototypeMutation,
                    inputs.DescriptorStorage,
                    inputs.Reflect,
                    inputs.RegExps,
                    inputs.InvokeMethodValue,
                    inputs.UndefinedInstance,
                    inputs.UndefinedType
                ),
                notRegExpLabel
            );
            il.MarkLabel(notRegExpLabel);
        }

        Label promiseLabel = default;
        if (inputs.Promise is not null)
        {
            // Task<object?> (Promise) - check for then/catch/finally
            promiseLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.TaskOfObject);
            il.Emit(OpCodes.Brtrue, promiseLabel);

            // User Promise subclass (#242): declared class members take
            // precedence over the intrinsic Promise surface.
            var notPromiseSubclassLabel = il.DefineLabel();
            var promiseSubclassMissLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.Type);
            il.Emit(OpCodes.Brfalse, notPromiseSubclassLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.IHasFieldsInterface);
            il.Emit(OpCodes.Brfalse, notPromiseSubclassLabel);

            // Compiler-created class prototypes also use the subclass carrier.
            // Their own descriptors (including the canonical constructor) must
            // win before the generated member lookup follows their base chain.
            var subclassOwnDescriptor = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            var noSubclassOwnDescriptor = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, subclassOwnDescriptor);
            il.Emit(OpCodes.Ldloc, subclassOwnDescriptor);
            il.Emit(OpCodes.Brfalse, noSubclassOwnDescriptor);
            EmitDescriptorReadAndReturn(il, inputs.DescriptorStorage, subclassOwnDescriptor,
                () => il.Emit(OpCodes.Ldarg_0), inputs.InvokeMethodValue, inputs.UndefinedInstance, inputs.UndefinedType);
            il.MarkLabel(noSubclassOwnDescriptor);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.IHasFieldsInterface);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, inputs.IHasFieldsGetProperty);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
            il.Emit(OpCodes.Beq, promiseSubclassMissLabel);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(promiseSubclassMissLabel);
            il.Emit(OpCodes.Pop);
            il.MarkLabel(notPromiseSubclassLabel);

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.Type);
            il.Emit(OpCodes.Brtrue, promiseLabel);
        }

        // ArrayBuffer / SharedArrayBuffer / DataView / TypedArray dispatch arms —
        // skipped when no typed-array kind is referenced. The handler bodies
        // (MarkLabel'd at lines ~1834+) are gated on the same flag.
        var arrayBufferLabel = il.DefineLabel();
        var sharedArrayBufferLabel = il.DefineLabel();
        var dataViewLabel = il.DefineLabel();
        var typedArrayLabel = il.DefineLabel();
        if (inputs.TypedArrays.Implementation is not null)
        {
            // $ArrayBuffer - check for "byteLength"
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.ArrayBuffer!.Type);
            il.Emit(OpCodes.Brtrue, arrayBufferLabel);

            // $SharedArrayBuffer - check for "byteLength"
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.SharedArrayBuffer!.Type);
            il.Emit(OpCodes.Brtrue, sharedArrayBufferLabel);

            // $DataView - check for "byteLength", "byteOffset", "buffer"
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.DataView!.Type);
            il.Emit(OpCodes.Brtrue, dataViewLabel);

            // TypedArray - use emitted helper dispatch for standalone behavior
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.TypedArrays.IsTypedArray);
            il.Emit(OpCodes.Brtrue, typedArrayLabel);
        }

        // Symbol primitives walk Symbol.prototype. Handle description with
        // the primitive as the accessor receiver; ordinary methods recurse
        // through the populated prototype dictionary so their $Runtime-backed
        // wrappers retain non-constructor semantics.
        var notSymbolPrimitiveLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Symbols.Type);
        il.Emit(OpCodes.Brfalse, notSymbolPrimitiveLabel);
        var notSymbolDescriptionLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "description");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notSymbolDescriptionLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Symbols.PrototypeDescription);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notSymbolDescriptionLabel);
        il.Emit(OpCodes.Call, inputs.Symbols.PopulatePrototype);
        il.Emit(OpCodes.Ldsfld, inputs.Symbols.Prototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Reflect.Get);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notSymbolPrimitiveLabel);

        // Primitive bool/double receivers — look up the named property in the
        // matching prototype singleton (Boolean.prototype / Number.prototype).
        // ECMA-262 7.3.2 OrdinaryGetPrototypeOf treats every primitive as if
        // wrapped via ToObject, so `(true).valueOf` walks Boolean.prototype.
        // Without this branch, `b.valueOf` returned undefined for any-typed
        // bools because the routing fell through to classInstanceLabel which
        // can't resolve methods on a CLR `bool` value-type box.
        var notBoolPrimLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brfalse, notBoolPrimLabel);
        il.Emit(OpCodes.Call, inputs.Booleans.PrototypePopulateMethod);
        // Preserve the original primitive as the receiver of an accessor
        // installed on Boolean.prototype. Recursing through GetProperty on the
        // prototype dictionary would invoke the getter with that dictionary as
        // `this`, making strict getters observe typeof this === "object".
        var boolProtoDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        var boolProtoGetterLocal = il.DeclareLocal(_types.Object);
        var boolProtoOrdinaryLookupLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, inputs.Booleans.PrototypeField);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, boolProtoDescLocal);
        il.Emit(OpCodes.Ldloc, boolProtoDescLocal);
        il.Emit(OpCodes.Brfalse, boolProtoOrdinaryLookupLabel);
        il.Emit(OpCodes.Ldloc, boolProtoDescLocal);
        il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorGetter.GetGetMethod()!);
        il.Emit(OpCodes.Stloc, boolProtoGetterLocal);
        il.Emit(OpCodes.Ldloc, boolProtoGetterLocal);
        il.Emit(OpCodes.Brfalse, boolProtoOrdinaryLookupLabel);
        il.Emit(OpCodes.Ldloc, boolProtoGetterLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, boolProtoOrdinaryLookupLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, boolProtoGetterLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Call, inputs.InvokeMethodValue);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(boolProtoOrdinaryLookupLabel);
        il.Emit(OpCodes.Ldsfld, inputs.Booleans.PrototypeField);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, method);  // recursive GetProperty lookup on the dict
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notBoolPrimLabel);

        var notDoublePrimLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, notDoublePrimLabel);
        il.Emit(OpCodes.Call, inputs.Numbers.PrototypePopulateMethod);
        il.Emit(OpCodes.Ldsfld, inputs.Numbers.PrototypeField);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, method);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDoublePrimLabel);

        if (inputs.BigInt.Implementation is not null)
        {
            // BigInt primitive receivers walk BigInt.prototype. Accessor
            // descriptors must observe the primitive (not the prototype
            // dictionary) as `this`, matching GetV/Call semantics used by
            // JSON.stringify's toJSON lookup.
            var notBigIntPrimLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.BigInteger);
            il.Emit(OpCodes.Brfalse, notBigIntPrimLabel);
            il.Emit(OpCodes.Call, inputs.BigInt.PrototypePopulateMethod);

            var bigIntProtoDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            var bigIntProtoGetterLocal = il.DeclareLocal(_types.Object);
            var bigIntProtoOrdinaryLookupLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldsfld, inputs.BigInt.PrototypeField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, bigIntProtoDescLocal);
            il.Emit(OpCodes.Ldloc, bigIntProtoDescLocal);
            il.Emit(OpCodes.Brfalse, bigIntProtoOrdinaryLookupLabel);
            il.Emit(OpCodes.Ldloc, bigIntProtoDescLocal);
            il.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorGetter.GetGetMethod()!);
            il.Emit(OpCodes.Stloc, bigIntProtoGetterLocal);
            il.Emit(OpCodes.Ldloc, bigIntProtoGetterLocal);
            il.Emit(OpCodes.Brfalse, bigIntProtoOrdinaryLookupLabel);
            il.Emit(OpCodes.Ldloc, bigIntProtoGetterLocal);
            il.Emit(OpCodes.Isinst, inputs.UndefinedType);
            il.Emit(OpCodes.Brtrue, bigIntProtoOrdinaryLookupLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, bigIntProtoGetterLocal);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Call, inputs.InvokeMethodValue);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(bigIntProtoOrdinaryLookupLabel);
            il.Emit(OpCodes.Ldsfld, inputs.BigInt.PrototypeField);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, method);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notBigIntPrimLabel);
        }

        // $Bound*Method and $BoundAnyFunction - callable wrappers that need .call/.apply/.bind
        // support. Route through GetFunctionMethod which handles bind/call/apply/length/name.
        // Bound methods already capture their receiver, so thisArg passed to .call/.apply is
        // ignored per JS bound-callable semantics — the CallWrapper/ApplyWrapper Invoke bodies
        // implement that via EmitDispatchToTarget.
        var callableWrapperLabel = il.DefineLabel();

        if (inputs.TypedArrays.Implementation is { } typedArrayMethods)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, typedArrayMethods.BoundMethodType);
            il.Emit(OpCodes.Brtrue, callableWrapperLabel);
        }

        if (inputs.Promise is not null)
        {
            // Promise resolving functions are ECMAScript anonymous built-ins.
            var notPromiseResolveCallbackLabel = il.DefineLabel();
            var promiseCallbackMetadataLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.ResolveCallbackType);
            il.Emit(OpCodes.Brfalse, notPromiseResolveCallbackLabel);
            il.Emit(OpCodes.Br, promiseCallbackMetadataLabel);
            il.MarkLabel(notPromiseResolveCallbackLabel);
            var notPromiseCallbackLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Promise!.RejectCallbackType);
            il.Emit(OpCodes.Brfalse, notPromiseCallbackLabel);
            il.MarkLabel(promiseCallbackMetadataLabel);
            var promiseCallbackNotLengthLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "length");
            il.Emit(OpCodes.Call, _types.GetMethod(
                _types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, promiseCallbackNotLengthLabel);
            il.Emit(OpCodes.Ldc_R8, 1.0);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(promiseCallbackNotLengthLabel);
            var promiseCallbackNotNameLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "name");
            il.Emit(OpCodes.Call, _types.GetMethod(
                _types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, promiseCallbackNotNameLabel);
            il.Emit(OpCodes.Ldstr, string.Empty);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(promiseCallbackNotNameLabel);
            il.Emit(OpCodes.Br, callableWrapperLabel);
            il.MarkLabel(notPromiseCallbackLabel);
        }

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ArrayOperations.BoundMethodType);
        il.Emit(OpCodes.Brtrue, callableWrapperLabel);
        if (inputs.Map is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Map!.BoundMethodType);
            il.Emit(OpCodes.Brtrue, callableWrapperLabel);
        }
        if (inputs.Set is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Set!.BoundMethodType);
            il.Emit(OpCodes.Brtrue, callableWrapperLabel);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.BoundAnyFunctionType);
        il.Emit(OpCodes.Brtrue, callableWrapperLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.FunctionBindWrapperType);
        il.Emit(OpCodes.Brtrue, callableWrapperLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.FunctionCallWrapperType);
        il.Emit(OpCodes.Brtrue, callableWrapperLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.FunctionApplyWrapperType);
        il.Emit(OpCodes.Brtrue, callableWrapperLabel);

        // System.Type (a class reference used as a value, e.g. `Scalar.PLAIN = 'x'` then
        // reading `Scalar.PLAIN`). JS allows arbitrary static property assignment on classes;
        // we store them in $PropertyDescriptorStore. Check PDS first; if no descriptor, fall
        // through to class-instance resolver (which on a Type will read its .NET members).
        var typeGetLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Brtrue, typeGetLabel);

        // Default - try class-instance fields/property resolution helper
        var classInstanceLabel = il.DefineLabel();
        il.Emit(OpCodes.Br, classInstanceLabel);

        // Class instance handler
        il.MarkLabel(classInstanceLabel);
        // Call GetFieldsProperty(obj, name) helper
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, objectRead.FieldsProperty);
        il.Emit(OpCodes.Ret);

        // System.Type handler: check PropertyDescriptorStore first for user-added static
        // properties (`ClassName.foo = 'bar'`). Then look up declared static methods,
        // fields, and accessors on the .NET Type via reflection. Only falls through to
        // the class-instance handler (which returns Undefined for Type) if none match.
        //
        // Without the reflection step, `const Alias = Foo; Alias.bar()` and
        // `require('./mod').Cls.staticMethod()` silently bind to undefined — compiled
        // classes are emitted as System.Type tokens, so static access must walk the Type.
        il.MarkLabel(typeGetLabel);
        {
            // Boolean/Number/String.prototype — return the per-type singleton
            // Dictionary so writes/reads round-trip. Stage 4w: required for
            // test262 patterns like `Boolean.prototype[0] = true; Boolean.prototype.length = 1;
            // Array.prototype.every.call(false, cb)` to surface the customization
            // when the materializer falls back to the prototype for primitive
            // receivers. Check first, before PDS lookup, so the singleton wins
            // over any user-stored "prototype" descriptor.
            var notProtoNameLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "prototype");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notProtoNameLabel);
            var notArrayPrototype = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.IListOfObject);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Bne_Un, notArrayPrototype);
            il.Emit(OpCodes.Call, inputs.ArrayOperations.PrototypePopulateMethod);
            il.Emit(OpCodes.Ldsfld, inputs.ArrayOperations.PrototypeField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notArrayPrototype);
            if (_features.UsesIteratorHelpers)
            {
                var notIterator = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, _types.IEnumeratorOfObject);
                il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
                il.Emit(OpCodes.Bne_Un, notIterator);
                il.Emit(OpCodes.Call, inputs.GeneratorPrototypes.Populate);
                il.Emit(OpCodes.Ldsfld, inputs.GeneratorPrototypes.Sync.IteratorPrototype);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(notIterator);
            }
            // typeof(object) is the value-form representation of the Object
            // constructor.  Its prototype is the real Object.prototype
            // singleton, not a reflected CLR member.
            var notObjectLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.Object);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notObjectLabel);
            il.Emit(OpCodes.Call, inputs.ObjectPrototypes.Populate);
            il.Emit(OpCodes.Ldsfld, inputs.ObjectPrototypes.Prototype);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notObjectLabel);
            // typeof Boolean
            var notBoolLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.Boolean);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notBoolLabel);
            // Lazy-populate Boolean.prototype with $TSFunction wrappers on first read.
            il.Emit(OpCodes.Call, inputs.Booleans.PrototypePopulateMethod);
            il.Emit(OpCodes.Ldsfld, inputs.Booleans.PrototypeField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notBoolLabel);
            var notDoubleLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.Double);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notDoubleLabel);
            // Lazy-populate Number.prototype with $TSFunction wrappers on first read.
            il.Emit(OpCodes.Call, inputs.Numbers.PrototypePopulateMethod);
            il.Emit(OpCodes.Ldsfld, inputs.Numbers.PrototypeField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notDoubleLabel);
            var notBigIntLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.BigInteger);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notBigIntLabel);
            if (inputs.BigInt.Implementation is not null)
                il.Emit(OpCodes.Call, inputs.BigInt.PrototypePopulateMethod);
            il.Emit(OpCodes.Ldsfld, inputs.BigInt.PrototypeField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notBigIntLabel);
            var notSymbolLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, inputs.Symbols.Type);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notSymbolLabel);
            il.Emit(OpCodes.Call, inputs.Symbols.PopulatePrototype);
            il.Emit(OpCodes.Ldsfld, inputs.Symbols.Prototype);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notSymbolLabel);
            var notStringLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.String);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notStringLabel);
            // Lazy-populate String.prototype with $TSFunction wrappers on first read.
            il.Emit(OpCodes.Call, inputs.Strings.PrototypePopulateMethod);
            il.Emit(OpCodes.Ldsfld, inputs.Strings.PrototypeField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notStringLabel);
            // typeof($Error) and its native-error subclasses → return the
            // matching prototype singleton. Each subclass has a *distinct*
            // prototype object per ECMA-262 §20.5.6.4 (TypeError.prototype !==
            // Error.prototype, etc.). The shell helpers populate constructor/
            // name/message lazily and wire [[Prototype]] to Error.prototype.
            void EmitErrorTypeBranch(Type ctorType, MethodBuilder populate, FieldBuilder protoField)
            {
                var notMatch = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, ctorType);
                il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
                il.Emit(OpCodes.Bne_Un, notMatch);
                il.Emit(OpCodes.Call, populate);
                il.Emit(OpCodes.Ldsfld, protoField);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(notMatch);
            }
            EmitErrorTypeBranch(inputs.Errors.TypeErrorType,      inputs.Errors.TypeErrorPrototypePopulate,      inputs.Errors.TypeErrorPrototype);
            EmitErrorTypeBranch(inputs.Errors.RangeErrorType,     inputs.Errors.RangeErrorPrototypePopulate,     inputs.Errors.RangeErrorPrototype);
            EmitErrorTypeBranch(inputs.Errors.ReferenceErrorType, inputs.Errors.ReferenceErrorPrototypePopulate, inputs.Errors.ReferenceErrorPrototype);
            EmitErrorTypeBranch(inputs.Errors.SyntaxErrorType,    inputs.Errors.SyntaxErrorPrototypePopulate,    inputs.Errors.SyntaxErrorPrototype);
            EmitErrorTypeBranch(inputs.Errors.URIErrorType,       inputs.Errors.URIErrorPrototypePopulate,       inputs.Errors.URIErrorPrototype);
            EmitErrorTypeBranch(inputs.Errors.EvalErrorType,      inputs.Errors.EvalErrorPrototypePopulate,      inputs.Errors.EvalErrorPrototype);
            if (inputs.Errors.HasDomException)
                EmitErrorTypeBranch(inputs.Errors.DomExceptionType, inputs.Errors.DomExceptionPrototypePopulate, inputs.Errors.DomExceptionPrototype);
            EmitErrorTypeBranch(inputs.Errors.AggregateErrorType, inputs.Errors.AggregateErrorPrototypePopulate, inputs.Errors.AggregateErrorPrototype);
            // Base Error last (its Type token is distinct from the subclass tokens).
            EmitErrorTypeBranch(inputs.Errors.Type, inputs.Errors.PrototypePopulate, inputs.Errors.Prototype);

            // typeof($TSFunction) → return Function.prototype singleton.
            // Required so `Function.prototype.call.bind(...)` (test262
            // propertyHelper.js's first line) resolves; without this, the
            // harness errors at load and ~1200 tests show as RuntimeError.
            var notFunctionLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, inputs.TSFunctionType);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notFunctionLabel);
            il.Emit(OpCodes.Call, inputs.FunctionPrototypePopulateMethod);
            il.Emit(OpCodes.Ldsfld, inputs.FunctionPrototypeField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notFunctionLabel);

            if (inputs.Promise is not null)
            {
                // typeof(Task<object>) → return Promise.prototype singleton.
                var notPromiseProtoLabel = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, _types.TaskOfObject);
                il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
                il.Emit(OpCodes.Bne_Un, notPromiseProtoLabel);
                il.Emit(OpCodes.Call, inputs.Promise!.PrototypePopulateMethod);
                il.Emit(OpCodes.Ldsfld, inputs.Promise!.PrototypeField);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(notPromiseProtoLabel);
            }

            // typeof($RegExp) → return RegExp.prototype singleton. Hosts the
            // five well-known-symbol-keyed methods (@@match, etc.) used by
            // ECMA-262 §22.2.5 protocol tests. Gated on UsesRegExp because
            // $RegExp itself is gated and the populate's referenced helpers
            // (TSRegExpSym*Helper) only exist when RegExp is emitted.
            if (inputs.RegExps.Implementation is not null)
            {
                var notRegExpLabel = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, inputs.RegExps.RequireImplementation().Type);
                il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
                il.Emit(OpCodes.Bne_Un, notRegExpLabel);
                il.Emit(OpCodes.Call, inputs.RegExps.PopulatePrototype);
                il.Emit(OpCodes.Ldsfld, inputs.RegExps.Prototype);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(notRegExpLabel);
            }

            if (inputs.Map is { } mapPrototype)
                EmitNativeConstructorPrototype(_types.DictionaryObjectObject, mapPrototype.Prototype);
            if (inputs.WeakMap is { } weakMapPrototype)
                EmitNativeConstructorPrototype(_types.ConditionalWeakTableObjectObject, weakMapPrototype.Prototype);
            if (inputs.ArrayBuffer is { } arrayBufferPrototype)
                EmitNativeConstructorPrototype(arrayBufferPrototype.Type, arrayBufferPrototype.PrototypeField);
            if (inputs.SharedArrayBuffer is { } sharedArrayBufferPrototype)
                EmitNativeConstructorPrototype(sharedArrayBufferPrototype.Type, sharedArrayBufferPrototype.PrototypeField);

            void EmitNativeConstructorPrototype(Type receiverType, FieldBuilder prototype)
            {
                var nextConstructor = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldtoken, receiverType);
                il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
                il.Emit(OpCodes.Bne_Un, nextConstructor);
                il.Emit(OpCodes.Ldsfld, prototype);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(nextConstructor);
            }

            if (inputs.TypedArrays.Implementation is { } arrayPrototypes)
            {
                var notTypedArrayConstructor = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, arrayPrototypes.IntrinsicPrototype);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse, notTypedArrayConstructor);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(notTypedArrayConstructor);
                il.Emit(OpCodes.Pop);
            }

            // Emitted user classes implement $IHasFields. Their prototype is
            // a stable constructor-free instance whose normal GetProperty
            // implementation exposes declared methods/accessors.
            var notUserClassPrototypeLabel = il.DefineLabel();
            var prototypeClassTypeLocal = il.DeclareLocal(_types.Type);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, _types.Type);
            il.Emit(OpCodes.Stloc, prototypeClassTypeLocal);
            il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Ldloc, prototypeClassTypeLocal);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(
                _types.Type, "IsAssignableFrom", [_types.Type])!);
            il.Emit(OpCodes.Brfalse, notUserClassPrototypeLabel);
            il.Emit(OpCodes.Ldloc, prototypeClassTypeLocal);
            il.Emit(OpCodes.Call, inputs.ClassPrototypes.Get);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notUserClassPrototypeLabel);
            il.MarkLabel(notProtoNameLabel);

            var typePdsDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, typePdsDescLocal);
            il.Emit(OpCodes.Ldloc, typePdsDescLocal);
            var noTypePdsLabel = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, noTypePdsLabel);
            EmitDescriptorReadAndReturn(il, inputs.DescriptorStorage, typePdsDescLocal,
                () => il.Emit(OpCodes.Ldarg_0), inputs.InvokeMethodValue, inputs.UndefinedInstance, inputs.UndefinedType);
            il.MarkLabel(noTypePdsLabel);

            // Computed static accessors also use synthetic CLR names. Resolve
            // their evaluated string keys after own descriptors, just as the
            // symbol-index path resolves the same accessor registry.
            var noComputedStaticGetterLabel = il.DefineLabel();
            var computedStaticGetterLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.SymbolAccessors.FindOwnGetter);
            il.Emit(OpCodes.Stloc, computedStaticGetterLocal);
            il.Emit(OpCodes.Ldloc, computedStaticGetterLocal);
            il.Emit(OpCodes.Brfalse, noComputedStaticGetterLabel);
            il.Emit(OpCodes.Ldloc, computedStaticGetterLocal);
            il.Emit(OpCodes.Castclass, _types.MethodBase);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodBase, "Invoke", _types.Object, _types.ObjectArray));
            EmitNormalizeClrNumericReturn(il);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(noComputedStaticGetterLabel);

            var typePrototypeRead = _features.UsesUserClasses ? il.DefineLabel() : default;
            if (_features.UsesUserClasses)
            {
                // Computed static methods own canonical data descriptors. Once the
                // own descriptor misses, their registry entry is ownership metadata,
                // not a value to reconstruct: follow the live constructor prototype
                // so deletion cannot resurrect a synthetic CLR method wrapper.
                var noComputedStaticMethodLabel = il.DefineLabel();
                var computedStaticMethodLocal = il.DeclareLocal(_types.Object);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, inputs.SymbolAccessors.FindOwnMethod);
                il.Emit(OpCodes.Stloc, computedStaticMethodLocal);
                il.Emit(OpCodes.Ldloc, computedStaticMethodLocal);
                il.Emit(OpCodes.Brfalse, noComputedStaticMethodLabel);
                il.Emit(OpCodes.Br, typePrototypeRead);
                il.MarkLabel(noComputedStaticMethodLabel);
            }

            // A deleted own built-in must not be synthesized again, but reads
            // still follow the live prototype with the original receiver.
            var typeBuiltinPresentLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
            il.Emit(OpCodes.Brfalse, typeBuiltinPresentLabel);
            if (_features.UsesUserClasses)
            {
                // Computed-method misses and deleted own slots share one emitted
                // continuation, including canonical descriptors at every class hop.
                il.MarkLabel(typePrototypeRead);
                EmitTypePrototypeReadAndReturn(il, inputs);
            }
            else
            {
                var deletedTypePrototype = il.DeclareLocal(_types.Object);
                var deletedTypeMissing = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
                il.Emit(OpCodes.Stloc, deletedTypePrototype);
                il.Emit(OpCodes.Ldloc, deletedTypePrototype);
                il.Emit(OpCodes.Brfalse, deletedTypeMissing);
                il.Emit(OpCodes.Ldloc, deletedTypePrototype);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, inputs.Reflect.Get);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(deletedTypeMissing);
                il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
                il.Emit(OpCodes.Ret);
            }
            il.MarkLabel(typeBuiltinPresentLabel);

            // Prefer the JS static-member table to CLR reflection. Besides
            // adapting signatures such as Date.UTC(object[]), this returns the
            // identity-cached function used by getOwnPropertyDescriptor.
            var typeBuiltInLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, _types.Type);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.LookupBuiltInStaticMember);
            il.Emit(OpCodes.Stloc, typeBuiltInLocal);
            var noEarlyTypeBuiltInLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, typeBuiltInLocal);
            il.Emit(OpCodes.Brfalse, noEarlyTypeBuiltInLabel);
            il.Emit(OpCodes.Ldloc, typeBuiltInLocal);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(noEarlyTypeBuiltInLabel);

            // Function.prototype.length for built-in constructor Type tokens.
            // CLR constructor overload counts are not JS arities, so identify
            // emitted intrinsics explicitly.  Error.constructor is Function,
            // hence both $Error and $TSFunction report length 1.
            var notTypeLengthLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "length");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notTypeLengthLabel);
            var notArrayLength = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.IListOfObject);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Bne_Un, notArrayLength);
            il.Emit(OpCodes.Ldc_R8, 1.0);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notArrayLength);
            var notNumberLengthLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.Double);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notNumberLengthLabel);
            il.Emit(OpCodes.Ldc_R8, 1.0);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notNumberLengthLabel);
            var notAggregateErrorLength = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, inputs.Errors.AggregateErrorType);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Bne_Un, notAggregateErrorLength);
            il.Emit(OpCodes.Ldc_R8, 2.0);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notAggregateErrorLength);
            var notErrorLengthLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, inputs.Errors.Type);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notErrorLengthLabel);
            il.Emit(OpCodes.Ldc_R8, 1.0);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notErrorLengthLabel);
            var notFunctionLengthLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, inputs.TSFunctionType);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notFunctionLengthLabel);
            il.Emit(OpCodes.Ldc_R8, 1.0);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notFunctionLengthLabel);
            var notObjectLengthLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.Object);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notObjectLengthLabel);
            il.Emit(OpCodes.Ldc_R8, 1.0);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notObjectLengthLabel);
            var notBigIntLengthLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, _types.BigInteger);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, notBigIntLengthLabel);
            il.Emit(OpCodes.Ldc_R8, 1.0);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notBigIntLengthLabel);
            il.MarkLabel(notTypeLengthLabel);

            // Cache the casted Type reference for the three reflection probes below.
            var typeLocal = il.DeclareLocal(_types.Type);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, _types.Type);
            il.Emit(OpCodes.Stloc, typeLocal);

            const BindingFlags staticPublic = BindingFlags.Public | BindingFlags.Static;

            var skipNativeClrStatics = il.DefineLabel();
            EmitSkipNativeConstructorClrStatics(il, typeLocal, skipNativeClrStatics);

            // Static method: SafeGetMethod(type, name, Public|Static).
            // SafeGetMethod handles AmbiguousMatchException deterministically, which matters
            // because user-declared statics can collide with inherited Type overloads.
            var staticMethodLocal = il.DeclareLocal(_types.MethodInfo);
            var methodOwnerLocal = EmitStaticMemberLookupOwner(il, typeLocal, inputs.IHasFieldsInterface, inputs.SourceOwners);
            il.Emit(OpCodes.Ldloc, methodOwnerLocal);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, (int)staticPublic);
            EmitReflectedMethodQuery(il, inputs.SafeGetMethod, staticMethodLocal);

            var noStaticMethodLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, staticMethodLocal);
            il.Emit(OpCodes.Brfalse, noStaticMethodLabel);

            EmitCachedStaticMethodValue(il, inputs, staticMethodLocal);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(noStaticMethodLabel);

            // A live constructor-prototype read reenters here on its closed
            // generic parent. Select deferred storage without changing that parent identity.
            var fieldOwnerLocal = EmitDeferredStaticFieldStorageOwner(il, methodOwnerLocal,
                inputs.IHasFieldsInterface, inputs.ClassInitialization.CanonicalStaticStorageAttributeConstructor, inputs.UserClasses, inputs.SourceOwners);
            // Static field: type.GetField(name, Public|Static).
            var staticFieldLocal = il.DeclareLocal(typeof(FieldInfo));
            il.Emit(OpCodes.Ldloc, fieldOwnerLocal);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, (int)staticPublic);
            EmitStaticFieldLookup(il);
            il.Emit(OpCodes.Stloc, staticFieldLocal);

            var noStaticFieldLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, staticFieldLocal);
            il.Emit(OpCodes.Brfalse, noStaticFieldLabel);

            // Found a static field — return field.GetValue(null).
            il.Emit(OpCodes.Ldloc, staticFieldLocal);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(typeof(FieldInfo), "GetValue", _types.Object));
            EmitNormalizeClrNumericReturn(il);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(noStaticFieldLabel);
            il.MarkLabel(skipNativeClrStatics);

            // Function.prototype.name: JS spec — classes expose their declared name as
            // `Foo.name === "Foo"`. Without this, `Class.name` falls through to Undefined
            // even though typeof(Class) === "function".
            var notClassNameLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "name");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notClassNameLabel);
            if (_features.UsesIteratorHelpers)
            {
                var notIterator = il.DefineLabel();
                il.Emit(OpCodes.Ldloc, typeLocal);
                il.Emit(OpCodes.Ldtoken, _types.IEnumeratorOfObject);
                il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
                il.Emit(OpCodes.Bne_Un, notIterator);
                il.Emit(OpCodes.Ldstr, "Iterator");
                il.Emit(OpCodes.Ret);
                il.MarkLabel(notIterator);
            }
            var notNumberNameLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, typeLocal);
            il.Emit(OpCodes.Ldtoken, _types.Double);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Bne_Un, notNumberNameLabel);
            il.Emit(OpCodes.Ldstr, "Number");
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notNumberNameLabel);
            var notFunctionNameLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, typeLocal);
            il.Emit(OpCodes.Ldtoken, inputs.TSFunctionType);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Bne_Un, notFunctionNameLabel);
            il.Emit(OpCodes.Ldstr, "Function");
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notFunctionNameLabel);
            var notMapNameLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, typeLocal);
            il.Emit(OpCodes.Ldtoken, _types.DictionaryObjectObject);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Bne_Un, notMapNameLabel);
            il.Emit(OpCodes.Ldstr, "Map");
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notMapNameLabel);
            var genericTypeNameLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, typeLocal);
            il.Emit(OpCodes.Ldtoken, _types.BigInteger);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, genericTypeNameLabel);
            il.Emit(OpCodes.Ldstr, "BigInt");
            il.Emit(OpCodes.Ret);
            il.MarkLabel(genericTypeNameLabel);
            var reflectedTypeNameLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, typeLocal);
            il.Emit(OpCodes.Ldtoken, inputs.FunctionAttributes.FunctionNameType);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsDefined", _types.Type, _types.Boolean));
            il.Emit(OpCodes.Brfalse, reflectedTypeNameLabel);
            il.Emit(OpCodes.Ldloc, typeLocal);
            il.Emit(OpCodes.Ldtoken, inputs.FunctionAttributes.FunctionNameType);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetCustomAttributes", _types.Type, _types.Boolean));
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Castclass, inputs.FunctionAttributes.FunctionNameType);
            il.Emit(OpCodes.Ldfld, inputs.FunctionAttributes.FunctionNameValueField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(reflectedTypeNameLabel);
            il.Emit(OpCodes.Ldloc, typeLocal);
            il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "Name").GetGetMethod()!);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notClassNameLabel);

            if (_features.UsesUserClasses)
            {
                // Own slots have been exhausted. Inherited reads must follow
                // the live guest prototype rather than the CLR BaseType chain.
                var notUserClass = il.DefineLabel();
                il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
                il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
                il.Emit(OpCodes.Ldloc, typeLocal);
                il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
                il.Emit(OpCodes.Brfalse, notUserClass);
                EmitTypePrototypeReadAndReturn(il, inputs);
                il.MarkLabel(notUserClass);
            }

            // Built-in constructor Types retain their inherited helper surface.
            // User classes reached the live prototype lookup above instead.
            var notHasOwnLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "hasOwnProperty");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notHasOwnLabel);
            il.Emit(OpCodes.Ldarg_0);
            var parameterMethod3 = EmitReflectedMethodLiteral(il, inputs.ObjectOwnProperties.HasOwnProperty);
            EmitReflectedFunctionConstructor(il, inputs.TSFunctionCtor, parameterMethod3, cached: false);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notHasOwnLabel);

            // ECMA-262 §20.2.3: every Function instance inherits from
            // %Function.prototype%. Constructors (System.Type tokens) are
            // function objects, so `Error.constructor` / `String.constructor`
            // walks the proto chain to Function.prototype.constructor = Function
            // (= typeof($TSFunction)). Required for Test262 patterns like
            // `Function.prototype.isPrototypeOf(Error.constructor)`.
            var notTypeConstructorLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "constructor");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notTypeConstructorLabel);
            EmitRuntimeConstructorValue(il, inputs.TSFunctionType);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notTypeConstructorLabel);

            // #265/#358: walk the constructor's superclass chain for inherited
            // statics. In Node a class constructor inherits from its parent
            // constructor (Object.getPrototypeOf(D) === C), so a static set on a
            // base — whether a string-keyed expando (`Base.foo = 1`) or a declared
            // static field/method (`static n = 7`) — is readable through a subclass
            // `D.foo` / `D.n`. Neither PDS (keyed by Type identity per-class with no
            // parent awareness) nor the own-only reflection probes above
            // (Public|Static finds no inherited statics without FlattenHierarchy)
            // crosses the chain, so probe each ancestor here. At every level the
            // order mirrors the subclass's own probes: PDS shadow first
            // (shadow-before-declared, so an expando write on an ancestor wins over
            // its declared field — #339 keeps nearer-subclass shadows out of this
            // walk by resolving them above), then declared static method, then
            // declared static field. Declared-member probes are gated on
            // $IHasFields so only emitted user classes are inspected — this skips
            // System.Object / runtime base types ($Array/$Promise/$Error) whose
            // BCL statics (e.g. Object.Equals) would otherwise bleed through.
            const BindingFlags declaredStaticPublic =
                BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly;
            var walkTypeLocal = il.DeclareLocal(_types.Type);
            var baseDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            var baseBuiltInLocal = il.DeclareLocal(_types.Object);
            var baseStaticMethodLocal = il.DeclareLocal(_types.MethodInfo);
            var baseStaticFieldLocal = il.DeclareLocal(typeof(FieldInfo));
            var baseDescriptorOwner = il.DeclareLocal(_types.Type);
            il.Emit(OpCodes.Ldloc, typeLocal);
            il.Emit(OpCodes.Stloc, walkTypeLocal);
            var baseWalkLoop = il.DefineLabel();
            il.MarkLabel(baseWalkLoop);
            // walkType = walkType.BaseType;  (null terminates the chain)
            il.Emit(OpCodes.Ldloc, walkTypeLocal);
            il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "BaseType").GetGetMethod()!);
            il.Emit(OpCodes.Stloc, walkTypeLocal);
            il.Emit(OpCodes.Ldloc, walkTypeLocal);
            il.Emit(OpCodes.Brfalse, classInstanceLabel);
            if (_features.UsesUserClasses)
            {
                // Native ancestors retain their actual identity; the source-class
                // probe below can replace this separate lookup/deletion owner.
                il.Emit(OpCodes.Ldloc, walkTypeLocal);
                il.Emit(OpCodes.Stloc, baseDescriptorOwner);
            }
            // desc = PDSGetPropertyDescriptor(walkType, name);  (expando shadow)
            il.Emit(OpCodes.Ldloc, walkTypeLocal);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, baseDescLocal);
            il.Emit(OpCodes.Ldloc, baseDescLocal);
            var baseProbeDeclaredLabel = il.DefineLabel();
            var baseDescriptorReady = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, baseDescriptorReady);

            // Source generic constructors own descriptors on the open source
            // type, while CLR BaseType supplies a constructed owner. Preserve
            // an exact descriptor first, then probe that source identity.
            il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Ldloc, walkTypeLocal);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
            il.Emit(OpCodes.Brfalse, baseProbeDeclaredLabel);
            il.Emit(OpCodes.Ldloc, walkTypeLocal);
            il.Emit(OpCodes.Call, inputs.SymbolAccessors.RegistryKey);
            il.Emit(OpCodes.Stloc, baseDescriptorOwner);
            il.Emit(OpCodes.Ldloc, baseDescriptorOwner);
            il.Emit(OpCodes.Ldloc, walkTypeLocal);
            il.Emit(OpCodes.Beq, baseProbeDeclaredLabel);
            il.Emit(OpCodes.Ldloc, baseDescriptorOwner);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, baseDescLocal);
            il.Emit(OpCodes.Ldloc, baseDescLocal);
            il.Emit(OpCodes.Brfalse, baseProbeDeclaredLabel);

            il.MarkLabel(baseDescriptorReady);
            EmitDescriptorReadAndReturn(il, inputs.DescriptorStorage, baseDescLocal,
                () => il.Emit(OpCodes.Ldarg_0), inputs.InvokeMethodValue, inputs.UndefinedInstance, inputs.UndefinedType);

            il.MarkLabel(baseProbeDeclaredLabel);
            if (_features.UsesUserClasses)
            {
                // Live descriptors above win over old tombstones. A deleted
                // ancestor suppresses only its synthesized slots, not farther bases.
                il.Emit(OpCodes.Ldloc, walkTypeLocal);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
                il.Emit(OpCodes.Brtrue, baseWalkLoop);
                var baseNotDeleted = il.DefineLabel();
                il.Emit(OpCodes.Ldloc, baseDescriptorOwner);
                il.Emit(OpCodes.Ldloc, walkTypeLocal);
                il.Emit(OpCodes.Beq, baseNotDeleted);
                il.Emit(OpCodes.Ldloc, baseDescriptorOwner);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, inputs.ObjectState.IsBuiltinDeleted);
                il.Emit(OpCodes.Brtrue, baseWalkLoop);
                il.MarkLabel(baseNotDeleted);
            }
            // Runtime intrinsic constructors (notably $Promise) do not implement
            // $IHasFields, but their JS static table still participates in the
            // constructor inheritance chain (Custom.resolve → Promise.resolve).
            if (inputs.Promise is not null)
            {
                var noBaseBuiltInLabel = il.DefineLabel();
                il.Emit(OpCodes.Ldloc, walkTypeLocal);
                il.Emit(OpCodes.Ldtoken, inputs.Promise!.Type);
                il.Emit(OpCodes.Call, _types.GetMethod(
                    _types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
                il.Emit(OpCodes.Bne_Un, noBaseBuiltInLabel);
                il.Emit(OpCodes.Ldloc, walkTypeLocal);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Call, inputs.LookupBuiltInStaticMember);
                il.Emit(OpCodes.Stloc, baseBuiltInLocal);
                il.Emit(OpCodes.Ldloc, baseBuiltInLocal);
                il.Emit(OpCodes.Brfalse, noBaseBuiltInLabel);
                il.Emit(OpCodes.Ldloc, baseBuiltInLocal);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(noBaseBuiltInLabel);
            }

            // No expando or built-in shadow on this ancestor — probe its declared statics, but
            // only when it is an emitted user class ($IHasFields.IsAssignableFrom).
            il.Emit(OpCodes.Ldtoken, inputs.IHasFieldsInterface);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
            il.Emit(OpCodes.Ldloc, walkTypeLocal);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "IsAssignableFrom", _types.Type));
            il.Emit(OpCodes.Brfalse, baseWalkLoop);

            // declared static method → $TSFunction(null, methodInfo)
            var baseMethodOwner = EmitStaticMemberLookupOwner(il, walkTypeLocal, inputs.IHasFieldsInterface, inputs.SourceOwners);
            il.Emit(OpCodes.Ldloc, baseMethodOwner);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, (int)declaredStaticPublic);
            EmitReflectedMethodQuery(il, inputs.SafeGetMethod, baseStaticMethodLocal);
            il.Emit(OpCodes.Ldloc, baseStaticMethodLocal);
            var noBaseStaticMethodLabel = il.DefineLabel();
            il.Emit(OpCodes.Brfalse, noBaseStaticMethodLabel);
            EmitCachedStaticMethodValue(il, inputs, baseStaticMethodLocal);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(noBaseStaticMethodLabel);

            // Keep the ancestor's guest identity for descriptors/deletion above;
            // only deferred generic field storage uses the canonical closed owner.
            var baseFieldOwner = EmitDeferredStaticFieldStorageOwner(il, baseMethodOwner,
                inputs.IHasFieldsInterface, inputs.ClassInitialization.CanonicalStaticStorageAttributeConstructor, inputs.UserClasses, inputs.SourceOwners);
            // declared static field → field.GetValue(null)
            il.Emit(OpCodes.Ldloc, baseFieldOwner);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, (int)declaredStaticPublic);
            EmitStaticFieldLookup(il);
            il.Emit(OpCodes.Stloc, baseStaticFieldLocal);
            il.Emit(OpCodes.Ldloc, baseStaticFieldLocal);
            il.Emit(OpCodes.Brfalse, baseWalkLoop);
            il.Emit(OpCodes.Ldloc, baseStaticFieldLocal);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(typeof(FieldInfo), "GetValue", _types.Object));
            EmitNormalizeClrNumericReturn(il);
            il.Emit(OpCodes.Ret);
        }

        // Callable wrapper handler: route .bind/.call/.apply/.length/.name through
        // GetFunctionMethod. Also handles .name specially for $BoundArrayMethod /
        // $BoundMapMethod / $BoundSetMethod by returning the captured method name,
        // which is more useful than GetFunctionMethod's empty-string fallback.
        il.MarkLabel(callableWrapperLabel);

        // Special-case "name" for bound methods — return the captured method name
        // (e.g. `map.get.name === 'get'`). GetFunctionMethod returns "" for unknown
        // callables, which is wrong for our wrappers.
        var notNameLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "name");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brfalse, notNameLabel);

        var notBAMNameLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.ArrayOperations.BoundMethodType);
        il.Emit(OpCodes.Brfalse, notBAMNameLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.ArrayOperations.BoundMethodType);
        il.Emit(OpCodes.Ldfld, inputs.ArrayOperations.BoundMethodNameField);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notBAMNameLabel);

        var notBMMNameLabel = il.DefineLabel();
        if (inputs.Map is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Map!.BoundMethodType);
            il.Emit(OpCodes.Brfalse, notBMMNameLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.Map!.BoundMethodType);
            il.Emit(OpCodes.Ldfld, inputs.Map!.BoundNameField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notBMMNameLabel);
        }

        var notBSMNameLabel = il.DefineLabel();
        if (inputs.Set is not null)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.Set!.BoundMethodType);
            il.Emit(OpCodes.Brfalse, notBSMNameLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, inputs.Set!.BoundMethodType);
            il.Emit(OpCodes.Ldfld, inputs.Set!.BoundNameField);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notBSMNameLabel);
        }

        // $BoundAnyFunction has no name field — fall through to GetFunctionMethod (returns "")

        il.MarkLabel(notNameLabel);

        // All other names (bind/call/apply/length/anything else) — delegate to GetFunctionMethod
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.GetFunctionMethod);
        il.Emit(OpCodes.Ret);

        // TypedArray family handlers — gated together with the dispatch arms
        // above. When typed arrays aren't referenced, none of these labels are
        // branched to, so we skip the entire body.
        if (inputs.TypedArrays.Implementation is not null)
        {
            // TypedArray handler - call emitted typed-array member helper
            il.MarkLabel(typedArrayLabel);
            var intrinsicTypedArrayMember = il.DefineLabel();
            var noTypedArrayOwnDescriptor = il.DefineLabel();
            var typedArrayOwnDescriptor = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, typedArrayOwnDescriptor);
            il.Emit(OpCodes.Ldloc, typedArrayOwnDescriptor);
            il.Emit(OpCodes.Brfalse, noTypedArrayOwnDescriptor);
            EmitDescriptorReadAndReturn(il, inputs.DescriptorStorage, typedArrayOwnDescriptor,
                () => il.Emit(OpCodes.Ldarg_0), inputs.InvokeMethodValue, inputs.UndefinedInstance, inputs.UndefinedType);
            il.MarkLabel(noTypedArrayOwnDescriptor);
            // A stored parent owns inherited reads; retain the original typed-array Receiver.
            var noExplicitTypedArrayParent = il.DefineLabel();
            var typedArrayParent = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
            il.Emit(OpCodes.Brfalse, noExplicitTypedArrayParent);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
            il.Emit(OpCodes.Stloc, typedArrayParent);
            il.Emit(OpCodes.Ldloc, typedArrayParent);
            var presentTypedArrayParent = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, presentTypedArrayParent);
            il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(presentTypedArrayParent);
            il.Emit(OpCodes.Ldloc, typedArrayParent);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.Reflect.Get);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(noExplicitTypedArrayParent);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, "length");
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, intrinsicTypedArrayMember);
            // Ordinary length reads consult the live own descriptor and actual
            // prototype with the original typed-array receiver.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.Reflect.Get);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(intrinsicTypedArrayMember);
            // The Uint8Array conversions live on its prototype. Keep the original
            // receiver when a user replaces a method with an accessor.
            var otherTypedArrayMember = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, inputs.TypedArrays.RequireImplementation().Uint8ArrayType);
            il.Emit(OpCodes.Brfalse, otherTypedArrayMember);
            var uint8Method = il.DefineLabel();
            foreach (string name in Uint8ArrayPrototypeMembers)
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldstr, name);
                il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
                il.Emit(OpCodes.Brtrue, uint8Method);
            }
            il.Emit(OpCodes.Br, otherTypedArrayMember);
            il.MarkLabel(uint8Method);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.TypedArrays.RequireImplementation().IntrinsicPrototype);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.Reflect.Get);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(otherTypedArrayMember);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.TypedArrays.RequireImplementation().GetMember);
            il.Emit(OpCodes.Ret);

            // Own properties on ArrayBuffers shadow their intrinsic members.
            il.MarkLabel(arrayBufferLabel);
            il.MarkLabel(sharedArrayBufferLabel);
            var arrayBufferDescriptor = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
            var noArrayBufferDescriptor = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Stloc, arrayBufferDescriptor);
            il.Emit(OpCodes.Ldloc, arrayBufferDescriptor);
            il.Emit(OpCodes.Brfalse, noArrayBufferDescriptor);
            EmitDescriptorReadAndReturn(il, inputs.DescriptorStorage, arrayBufferDescriptor,
                () => il.Emit(OpCodes.Ldarg_0), inputs.InvokeMethodValue, inputs.UndefinedInstance, inputs.UndefinedType);
            il.MarkLabel(noArrayBufferDescriptor);

            // Use the live prototype and preserve the ArrayBuffer as Receiver.
            var hasArrayBufferPrototype = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brtrue, hasArrayBufferPrototype);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(hasArrayBufferPrototype);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, inputs.Reflect.Get);
            il.Emit(OpCodes.Ret);

            EmitDataViewHandler();
        }

        // $DataView handler local helper — extracted so the enclosing
        // `if (inputs.TypedArrays.Implementation is not null)` block can call it once.
        void EmitDataViewHandler()
        {
            // $DataView handler - check for "byteLength", "byteOffset", "buffer"
            il.MarkLabel(dataViewLabel);
        // Check "byteLength"
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "byteLength");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        var notDataViewByteLengthLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notDataViewByteLengthLabel);
        // Return ByteLength as double
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.DataView!.Type);
        il.Emit(OpCodes.Callvirt, inputs.DataView!.ByteLengthGetter);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDataViewByteLengthLabel);
        // Check "byteOffset"
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "byteOffset");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        var notDataViewByteOffsetLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notDataViewByteOffsetLabel);
        // Return ByteOffset as double
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.DataView!.Type);
        il.Emit(OpCodes.Callvirt, inputs.DataView!.ByteOffsetGetter);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notDataViewByteOffsetLabel);
        // Check "buffer"
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "buffer");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        var notDataViewBufferLabel = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, notDataViewBufferLabel);
        // Return Buffer
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.DataView!.Type);
        il.Emit(OpCodes.Callvirt, inputs.DataView!.BufferGetter);
        il.Emit(OpCodes.Ret);
            il.MarkLabel(notDataViewBufferLabel);
            // DataView's methods live on the emitted concrete type. Expose
            // them as receiver-bound $TSFunctions for value-form calls.
            void EmitDataViewMethod(string jsName, MethodBuilder helper, int length)
            {
                var next = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldstr, jsName);
                il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
                il.Emit(OpCodes.Brfalse, next);
                il.Emit(OpCodes.Ldarg_0);
                var parameterMethod6 = EmitReflectedMethodLiteral(il, helper);
                il.Emit(OpCodes.Ldstr, jsName);
                il.Emit(OpCodes.Ldc_I4, length);
                EmitReflectedFunctionConstructor(il, inputs.TSFunctionCtorWithCache, parameterMethod6, cached: true);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(next);
            }

            // Bind the public adapters rather than the concrete $DataView
            // instance methods.  The adapters implement the ECMAScript
            // argument coercions (ToNumber/ToBigInt) and normalize setter
            // results to the emitted undefined singleton.  $TSFunction
            // prepends its bound target when invoking a static helper.
            EmitDataViewMethod("getInt8", inputs.DataView!.GetInt8Object, 1);
            EmitDataViewMethod("getUint8", inputs.DataView!.GetUint8Object, 1);
            EmitDataViewMethod("getInt16", inputs.DataView!.GetInt16Object, 1);
            EmitDataViewMethod("getUint16", inputs.DataView!.GetUint16Object, 1);
            EmitDataViewMethod("getInt32", inputs.DataView!.GetInt32Object, 1);
            EmitDataViewMethod("getUint32", inputs.DataView!.GetUint32Object, 1);
            EmitDataViewMethod("getFloat32", inputs.DataView!.GetFloat32Object, 1);
            EmitDataViewMethod("getFloat64", inputs.DataView!.GetFloat64Object, 1);
            EmitDataViewMethod("getBigInt64", inputs.DataView!.GetBigInt64Object, 1);
            EmitDataViewMethod("getBigUint64", inputs.DataView!.GetBigUint64Object, 1);
            EmitDataViewMethod("setInt8", inputs.DataView!.SetInt8Object, 2);
            EmitDataViewMethod("setUint8", inputs.DataView!.SetUint8Object, 2);
            EmitDataViewMethod("setInt16", inputs.DataView!.SetInt16Object, 2);
            EmitDataViewMethod("setUint16", inputs.DataView!.SetUint16Object, 2);
            EmitDataViewMethod("setInt32", inputs.DataView!.SetInt32Object, 2);
            EmitDataViewMethod("setUint32", inputs.DataView!.SetUint32Object, 2);
            EmitDataViewMethod("setFloat32", inputs.DataView!.SetFloat32Object, 2);
            EmitDataViewMethod("setFloat64", inputs.DataView!.SetFloat64Object, 2);
            EmitDataViewMethod("setBigInt64", inputs.DataView!.SetBigInt64Object, 2);
            EmitDataViewMethod("setBigUint64", inputs.DataView!.SetBigUint64Object, 2);

            il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
            il.Emit(OpCodes.Ret);
        }

        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        if (inputs.Promise is not null)
        {
        // Promise (Task<object?> or $Promise) handler - return TSFunction wrappers for then/catch/finally
        il.MarkLabel(promiseLabel);

        // Promise instances are ordinary extensible objects.  An own data or
        // accessor descriptor must shadow Promise.prototype (notably `then`,
        // whose lookup is observable from catch/finally).  Raw intrinsic
        // promises are Task<object?> values, so they cannot expose expandos as
        // CLR fields and use the descriptor store instead.
        var promisePdsDescLocal = il.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Stloc, promisePdsDescLocal);
        var noPromisePdsDescLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, promisePdsDescLocal);
        il.Emit(OpCodes.Brfalse, noPromisePdsDescLabel);
        EmitDescriptorReadAndReturn(il, inputs.DescriptorStorage, promisePdsDescLocal,
            () => il.Emit(OpCodes.Ldarg_0), inputs.InvokeMethodValue, inputs.UndefinedInstance, inputs.UndefinedType);
        il.MarkLabel(noPromisePdsDescLabel);

        // A native Task can carry an actual subclass/explicit prototype.
        // Its inherited properties must precede the intrinsic Promise surface,
        // and inherited accessors receive the original Promise as this.
        var intrinsicPromisePrototype = il.DefineLabel();
        var selectedPromisePrototype = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
        il.Emit(OpCodes.Brfalse, intrinsicPromisePrototype);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.ObjectPrototypes.GetPrototypeOf);
        il.Emit(OpCodes.Stloc, selectedPromisePrototype);
        var hasPromisePrototype = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, selectedPromisePrototype);
        il.Emit(OpCodes.Brtrue, hasPromisePrototype);
        il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(hasPromisePrototype);
        il.Emit(OpCodes.Ldloc, selectedPromisePrototype);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Reflect.Get);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(intrinsicPromisePrototype);

        // First, extract the underlying Task if this is a $Promise object
        // Store the task in a local variable for use in creating TSFunction wrappers
        var taskLocal = il.DeclareLocal(_types.TaskOfObject);
        var isTSPromiseLabel = il.DefineLabel();
        var haveTaskLabel = il.DefineLabel();

        // Check if obj is $Promise
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Promise!.Type);
        il.Emit(OpCodes.Brtrue, isTSPromiseLabel);

        // It's a raw Task<object?>, use directly
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.TaskOfObject);
        il.Emit(OpCodes.Stloc, taskLocal);
        il.Emit(OpCodes.Br, haveTaskLabel);

        // It's a $Promise, extract the Task property
        il.MarkLabel(isTSPromiseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, inputs.Promise!.Type);
        il.Emit(OpCodes.Callvirt, inputs.Promise!.TaskGetter);
        il.Emit(OpCodes.Stloc, taskLocal);

        il.MarkLabel(haveTaskLabel);

        // then/catch/finally: walk Promise.prototype dict so the wrappers
        // returned are identical to those on Promise.prototype itself
        // (`p.then === Promise.prototype.then`, spec-correct .length/.name
        // derived from the __this-aware helper signatures). The previous
        // implementation constructed bound $TSFunction wrappers per access
        // — which broke identity AND reported length=3 / name="PromiseThen"
        // for `p.then`. The PromiseThenHelper/PromiseCatchHelper/
        // PromiseFinallyHelper installed in PromisePrototypePopulate accept
        // `__this` so chaining via `.call(p, fn)` works without needing
        // task pre-binding.
        var taskLocal2 = taskLocal; // silence unused-warning; kept for legacy
        void EmitPromiseProtoLookup(string jsName)
        {
            var notThisLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, jsName);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Brfalse, notThisLabel);
            il.Emit(OpCodes.Call, inputs.Promise!.PrototypePopulateMethod);
            var protoValLocal = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldsfld, inputs.Promise!.PrototypeField);
            il.Emit(OpCodes.Ldstr, jsName);
            il.Emit(OpCodes.Ldloca, protoValLocal);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "TryGetValue",
                _types.String, _types.Object.MakeByRefType()));
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Ldloc, protoValLocal);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(notThisLabel);
        }
        EmitPromiseProtoLookup("then");
        EmitPromiseProtoLookup("catch");
        EmitPromiseProtoLookup("finally");

        // ECMA-262 §27.2.5.1: Promise.prototype.constructor is %Promise%.
        // Bare `Promise` resolves to typeof(Task<object?>) in compiled mode
        // (TryEmitBuiltInClassType / GlobalThisGetProperty), so return the
        // same Type token here for identity:
        // `Promise.resolve(1).constructor === Promise` (#221 increment).
        // #242 subclass instances ($Promise-derived emitted classes) return
        // their own class token instead, so `MyP.resolve(1).constructor === MyP`.
        // Generic subclasses carry constructed types (MyP<object>) while bare
        // `MyP` emits the open definition — return the definition (same gap
        // InstanceOf's generic-definition walk handles).
        var notPromiseCtorLabel = il.DefineLabel();
        var defaultPromiseCtorLabel = il.DefineLabel();
        var nonGenericCtorLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldstr, "constructor");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, notPromiseCtorLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.Promise!.Type);
        il.Emit(OpCodes.Brfalse, defaultPromiseCtorLabel);
        var ctorTypeLocal = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "GetType"));
        il.Emit(OpCodes.Stloc, ctorTypeLocal);
        il.Emit(OpCodes.Ldloc, ctorTypeLocal);
        il.Emit(OpCodes.Ldtoken, inputs.Promise!.Type);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
        il.Emit(OpCodes.Beq, defaultPromiseCtorLabel);
        il.Emit(OpCodes.Ldloc, ctorTypeLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "IsGenericType")!.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, nonGenericCtorLabel);
        il.Emit(OpCodes.Ldloc, ctorTypeLocal);
        NativeOwnerClosure.EmitNormalization(_nativeOwnerClosure, _types, il, method, NativeOwnerNormalization.PromiseConstructor);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(nonGenericCtorLabel);
        il.Emit(OpCodes.Ldloc, ctorTypeLocal);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(defaultPromiseCtorLabel);
        EmitRuntimeConstructorValue(il, _types.TaskOfObject);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(notPromiseCtorLabel);

        // Guest code can install other keys on Promise.prototype, including
        // toJSON. Continue [[Get]] with the original Promise as receiver so
        // inherited accessors see the same value as an own accessor would.
        il.Emit(OpCodes.Call, inputs.Promise!.PrototypePopulateMethod);
        il.Emit(OpCodes.Ldsfld, inputs.Promise.PrototypeField);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Reflect.Get);
        il.Emit(OpCodes.Ret);
        }

        objectRead.MarkPropertyBodyEmitted();
    }

    /// <summary>
    /// Phase 1: Define $MethodCallable type (wraps BuiltInMethod or other callable objects
    /// returned by GetMember so they can be dispatched through InvokeMethodValue/InvokeValue).
    /// </summary>
    internal void EmitMethodCallableTypeDefinition(ModuleBuilder moduleBuilder, EmittedReflectedMethodRuntime reflectedMethods,
        EmittedNativeCallableRuntime? nativeCallables = null)
    {
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$MethodCallable",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.Object
        );
        reflectedMethods.CallableType = typeBuilder;

        // Field: object _callable
        var callableField = typeBuilder.DefineField("_callable", _types.Object, FieldAttributes.Private);
        reflectedMethods.CallableField = callableField;

        // Constructor: $MethodCallable(object callable)
        var ctorBuilder = typeBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [_types.Object]
        );
        reflectedMethods.CallableConstructor = ctorBuilder;

        var ctorIL = ctorBuilder.GetILGenerator();
        ctorIL.Emit(OpCodes.Ldarg_0);
        ctorIL.Emit(OpCodes.Call, _types.GetDefaultConstructor(_types.Object));
        ctorIL.Emit(OpCodes.Ldarg_0);
        ctorIL.Emit(OpCodes.Ldarg_1);
        ctorIL.Emit(OpCodes.Stfld, callableField);
        ctorIL.Emit(OpCodes.Ret);

        // Define Invoke method signature (body emitted in Phase 2)
        var invokeBuilder = typeBuilder.DefineMethod(
            "Invoke",
            MethodAttributes.Public,
            _types.Object,
            [_types.ObjectArray]
        );
        reflectedMethods.CallableInvoke = invokeBuilder;
        nativeCallables?.Register(typeBuilder, invokeBuilder);
    }

    /// <summary>
    /// Phase 2: Emit Invoke method body for $MethodCallable and create the type.
    /// Uses reflection to call "Invoke" (for TSFunction) or "Call" (for BuiltInMethod) on the wrapped object.
    /// </summary>
    internal void EmitMethodCallableFinalize(EmittedReflectedMethodRuntime reflectedMethods,
        EmittedNativeCallableRuntime? nativeCallables = null, MethodInfo? reflectiveCallRejection = null)
    {
        var callableField = reflectedMethods.CallableField;
        var invokeBuilder = reflectedMethods.CallableInvoke;

        var il = invokeBuilder.GetILGenerator();

        // Locals
        var callableLocal = il.DeclareLocal(_types.Object);         // 0: _callable
        var typeLocal = il.DeclareLocal(typeof(Type));               // 1: callable.GetType()
        var methodLocal = il.DeclareLocal(_types.MethodInfo);        // 2: MethodInfo

        // Load _callable
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, callableField);
        il.Emit(OpCodes.Stloc, callableLocal);

        if (nativeCallables is not null)
            EmitNativeCallableFastPath(il, nativeCallables,
                () => il.Emit(OpCodes.Ldloc, callableLocal), () => il.Emit(OpCodes.Ldarg_1));

        // Get type
        il.Emit(OpCodes.Ldloc, callableLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Stloc, typeLocal);

        if (reflectiveCallRejection is not null)
            EmitReflectiveCallableRejection(il, invokeBuilder.Module, reflectiveCallRejection);
        else
        {
            // Try "Invoke" method first (TSFunction, Func<>, etc.)
            il.Emit(OpCodes.Ldloc, typeLocal);
            il.Emit(OpCodes.Ldstr, "Invoke");
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetMethod", _types.String));
            il.Emit(OpCodes.Stloc, methodLocal);

            var noInvokeLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, methodLocal);
            il.Emit(OpCodes.Brfalse, noInvokeLabel);

            // Found "Invoke" - call: methodInfo.Invoke(_callable, new object[] { args })
            il.Emit(OpCodes.Ldloc, methodLocal);
            il.Emit(OpCodes.Ldloc, callableLocal);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldarg_1); // args (object[])
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodInfo, "Invoke", _types.Object, _types.ObjectArray));
            EmitNormalizeClrNumericReturn(il);
            il.Emit(OpCodes.Ret);

            // Try "Call" method (BuiltInMethod.Call(Interpreter, List<object?>))
            il.MarkLabel(noInvokeLabel);
            il.Emit(OpCodes.Ldloc, typeLocal);
            il.Emit(OpCodes.Ldstr, "Call");
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetMethod", _types.String));
            il.Emit(OpCodes.Stloc, methodLocal);

            var noCallLabel = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, methodLocal);
            il.Emit(OpCodes.Brfalse, noCallLabel);

            // Found "Call" - call: methodInfo.Invoke(_callable, new object[] { null, new List<object?>(args) })
            // null interpreter is an established pattern (SharpTSEventEmitter.InvokeListenerDirect)
            il.Emit(OpCodes.Ldloc, methodLocal);
            il.Emit(OpCodes.Ldloc, callableLocal);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Newarr, _types.Object);
            // args[0] = null (interpreter)
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Stelem_Ref);
            // args[1] = new List<object?>(args)
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldarg_1); // args (object[])
            il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, [typeof(IEnumerable<object>)])!);
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodInfo, "Invoke", _types.Object, _types.ObjectArray));
            EmitNormalizeClrNumericReturn(il);
            il.Emit(OpCodes.Ret);

            // No callable method found - return null
            il.MarkLabel(noCallLabel);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);
        }

        reflectedMethods.CallableType.CreateType();
        reflectedMethods.MarkCallableFinalized();
    }
}

