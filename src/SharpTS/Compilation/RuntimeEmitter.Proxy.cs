using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    internal readonly record struct ProxyInvokeCheckInputs(EmittedObjectReadRuntime ObjectRead, EmittedReflectedMethodRuntime ReflectedMethods);

    private readonly record struct ProxyHasCheckInputs(
        EmittedBooleanRuntime Booleans,
        MethodBuilder InvokeMethodUnwrapped,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectReadRuntime ObjectRead,
        EmittedObjectStateRuntime ObjectState,
        MethodInfo? NativeProxyRejection
    );

    private readonly record struct ProxySetPropertyCheckInputs(
        MethodBuilder InvokeMethodUnwrapped,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectReadRuntime ObjectRead,
        EmittedReflectAssignment? ReflectAssignment,
        MethodInfo? NativeProxyRejection
    );

    private readonly record struct ProxySetIndexCheckInputs(
        MethodBuilder InvokeMethodUnwrapped,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectReadRuntime ObjectRead,
        EmittedReflectAssignment? ReflectAssignment,
        MethodInfo? NativeProxyRejection
    );

    private readonly record struct ProxyGetPropertyCheckInputs(
        MethodBuilder GetFunctionMethod,
        MethodBuilder InvokeMethodUnwrapped,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedReflectRuntime Reflect,
        EmittedErrorRuntime Errors,
        MethodInfo? NativeProxyRejection
    );

    private readonly record struct ProxyGetIndexCheckInputs(MethodBuilder InvokeMethodUnwrapped,
        EmittedObjectDescriptorRuntime ObjectDescriptors, EmittedErrorRuntime Errors, MethodInfo? NativeProxyRejection);

    private readonly record struct ProxyDeleteCheckInputs(
        MethodBuilder GetProperty,
        MethodBuilder InvokeMethodUnwrapped,
        EmittedObjectDescriptorRuntime ObjectDescriptors,
        EmittedObjectStateRuntime ObjectState,
        MethodInfo? NativeProxyRejection
    );

    private readonly record struct ProxyEnumerableOwnPropertiesCheckInputs(
        EmittedBooleanRuntime Booleans,
        MethodBuilder GetProperty,
        ProxyDescriptorCallInputs ProxyDescriptor,
        ProxyOwnKeysCallInputs ProxyOwnKeys,
        EmittedReflectRuntime Reflect,
        Type UndefinedType
    );

    private readonly record struct ProxyOwnKeysHelperBodiesInputs(MethodBuilder GetProperty, EmittedNumericCoercionRuntime NumericCoercion);

    private readonly record struct ProxyRecordInputs(MethodInfo HasPropertyDescriptors, FieldInfo MathSingleton);

    private readonly record struct ProxyOwnKeysCheckInputs(
        EmittedBooleanRuntime Booleans,
        MethodBuilder GetProperty,
        ProxyDescriptorCallInputs ProxyDescriptor,
        ProxyOwnKeysCallInputs ProxyOwnKeys,
        EmittedSymbolRuntime Symbols,
        Type UndefinedType,
        ProxyRecordInputs? Record = null
    );

    private readonly record struct ProxySetCallInputs(MethodInfo Set, MethodInfo GetOwnPropertyDescriptor,
        MethodInfo GetProperty, MethodInfo InvokeMethodUnwrapped, MethodInfo? NativeProxyRejection);

    private readonly record struct ProxyOwnKeysCallInputs(MethodInfo OwnKeys, MethodInfo CreateList,
        MethodInfo GetOwnPropertyDescriptor, MethodInfo IsExtensible, MethodInfo IsSymbol, MethodInfo GetProperty,
        MethodInfo InvokeMethodUnwrapped, MethodInfo? NativeProxyRejection);

    private const string ProxyTypeName = "SharpTS.Runtime.Types.SharpTSProxy";
    private const string ProxyAssemblyQualifiedTypeName = "SharpTS.Runtime.Types.SharpTSProxy, SharpTS";

    private readonly record struct ProxyConstructionInputs(
        Type UndefinedType, Type SymbolType, FieldInfo UndefinedInstance,
        MethodInfo CreateException, ConstructorInfo TypeErrorConstructor);

    private void EmitProxyMethods(
        TypeBuilder typeBuilder, EmittedProxyConstructionRuntime proxies, ProxyConstructionInputs inputs)
    {
        EmitCreateProxy(typeBuilder, proxies, inputs);
        EmitCreateRevocableProxy(typeBuilder, proxies, inputs);
    }

    /// <summary>
    /// Emits a null-safe proxy type check: if (obj.GetType().FullName == "SharpTS.Runtime.Types.SharpTSProxy") goto proxyLabel;
    /// Assumes obj is already on the stack (does NOT consume it). Falls through to notProxyLabel if not a proxy.
    /// </summary>
    /// <param name="il">The IL generator.</param>
    /// <param name="loadObj">Action to emit loading the object onto the stack.</param>
    /// <param name="proxyLabel">Label to jump to if obj is a proxy.</param>
    /// <param name="notProxyLabel">Label to jump to if obj is not a proxy.</param>
    private void EmitProxyTypeCheck(ILGenerator il, Action emitLoadObj, Label proxyLabel, Label notProxyLabel)
    {
        // obj != null && obj.GetType().FullName == "SharpTS.Runtime.Types.SharpTSProxy"
        emitLoadObj();
        il.Emit(OpCodes.Brfalse, notProxyLabel);
        emitLoadObj();
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "FullName").GetGetMethod()!);
        il.Emit(OpCodes.Ldstr, ProxyTypeName);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brtrue, proxyLabel);
        il.Emit(OpCodes.Br, notProxyLabel);
    }

    /// <summary>
    /// Emits a call to a method on the proxy object via reflection on the object's own type:
    /// obj.GetType().GetMethod(methodName).Invoke(obj, args)
    /// This avoids any dependency on SharpTS.dll being loaded.
    /// </summary>
    private static void EmitNativeProxyRejection(MethodBuilder method, EmittedErrorRuntime errors)
    {
        GuestErrorEmitter.ThrowError(method.GetILGenerator(), errors.CreateException, errors.TypeErrorConstructor,
            "Proxy is not supported in native guest output. Use --target dll or --target exe.");
    }

    private void EmitProxyMethodCall(ILGenerator il, Action emitLoadObj, string methodName, Action emitArgs,
        MethodInfo? nativeProxyRejection)
    {
        if (nativeProxyRejection is not null)
        {
            il.Emit(OpCodes.Call, nativeProxyRejection);
            return;
        }
        // obj.GetType().GetMethod(methodName)
        emitLoadObj();
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldstr, methodName);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetMethod", _types.String));

        // .Invoke(obj, args)
        emitLoadObj();
        emitArgs();
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodBase, "Invoke", _types.Object, _types.ObjectArray));
    }

    /// <summary>
    /// Reflection call variant that unwraps TargetInvocationException and maps
    /// SharpTS.dll TypeErrors to the emitted assembly's $TypeError brand.
    /// </summary>
    private void EmitProxyMethodCallUnwrapped(
        ILGenerator il, EmittedRuntime runtime, Action emitLoadObj,
        string methodName, Action emitArgs) =>
        EmitProxyMethodCallUnwrapped(il, runtime.ReflectedMethods.InvokeUnwrapped, emitLoadObj, methodName, emitArgs,
            runtime.ReflectedMethods.NativeProxyRejection);

    private void EmitProxyMethodCallUnwrapped(ILGenerator il, MethodInfo invokeMethodUnwrapped, Action emitLoadObj,
        string methodName, Action emitArgs, MethodInfo? nativeProxyRejection)
    {
        if (nativeProxyRejection is not null)
        {
            il.Emit(OpCodes.Call, nativeProxyRejection);
            return;
        }
        emitLoadObj();
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldstr, methodName);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.Type, "GetMethod", _types.String));
        emitLoadObj();
        emitArgs();
        il.Emit(OpCodes.Call, invokeMethodUnwrapped);
    }

    private LocalBuilder EmitOwnedProxyGetCheck(ILGenerator il, Action loadObj, Label legacy)
    {
        var coreType = il.DeclareLocal(_types.Type);
        il.Emit(OpCodes.Ldstr, ProxyAssemblyQualifiedTypeName);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetType", _types.String));
        il.Emit(OpCodes.Stloc, coreType);
        il.Emit(OpCodes.Ldloc, coreType);
        il.Emit(OpCodes.Brfalse, legacy);
        // Derived and unrelated name-lookalikes retain their own legacy operation.
        il.Emit(OpCodes.Ldloc, coreType);
        loadObj();
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Brfalse, legacy);
        return coreType;
    }

    private void EmitProxyGetTransport(ILGenerator il, EmittedErrorRuntime errors, LocalBuilder coreType,
        string operationName, Type delegateType, Type[] parameters, Action loadObj, Action emitArguments)
    {
        var proxyResult = il.DeclareLocal(_types.Object);
        var foreignThrow = il.DeclareLocal(_types.Exception);
        var errorInfo = il.DeclareLocal(typeof(string[]));
        var translateErrorType = typeof(Func<Exception, string[]?>);
        var translateError = il.DeclareLocal(translateErrorType);
        // Resolve the typed error bridge before descending into the operation.
        // Unwinding must not need reflection/native stack on an exhausted thread.
        il.Emit(OpCodes.Ldloc, coreType);
        il.Emit(OpCodes.Ldstr, nameof(SharpTS.Runtime.Types.SharpTSProxy.GetPropertyErrorInfo));
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetMethod", _types.String));
        il.Emit(OpCodes.Ldtoken, translateErrorType);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodInfo, "CreateDelegate", _types.Type));
        il.Emit(OpCodes.Castclass, translateErrorType);
        il.Emit(OpCodes.Stloc, translateError);
        var proxyDone = il.DefineLabel();
        il.BeginExceptionBlock();
        // Bind only the fixed Core operation with its exact existing ABI.
        // A direct delegate avoids native reflection frames during recursive GET.
        il.Emit(OpCodes.Ldloc, coreType);
        il.Emit(OpCodes.Ldstr, operationName);
        il.Emit(OpCodes.Ldc_I4, parameters.Length);
        il.Emit(OpCodes.Newarr, _types.Type);
        for (int index = 0; index < parameters.Length; index++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldtoken, parameters[index]);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetMethod", _types.String,
            typeof(Type[])));
        il.Emit(OpCodes.Ldtoken, delegateType);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        loadObj();
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodInfo, "CreateDelegate", _types.Type, _types.Object));
        il.Emit(OpCodes.Castclass, delegateType);
        emitArguments();
        il.Emit(OpCodes.Callvirt, _types.GetMethod(delegateType, "Invoke", parameters));
        il.Emit(OpCodes.Stloc, proxyResult);
        il.Emit(OpCodes.Leave, proxyDone);
        il.BeginExceptFilterBlock();
        il.Emit(OpCodes.Castclass, _types.Exception);
        il.Emit(OpCodes.Stloc, foreignThrow);
        // A filter lets foreign/already-emitted errors unwind without entering
        // another catch/rethrow at every recursive GET frame.
        // The bound fixed Core bridge recognizes only its actual typed errors.
        il.Emit(OpCodes.Ldloc, translateError);
        il.Emit(OpCodes.Ldloc, foreignThrow);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(translateErrorType, "Invoke", _types.Exception));
        il.Emit(OpCodes.Stloc, errorInfo);
        il.Emit(OpCodes.Ldloc, errorInfo);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Cgt_Un);
        il.BeginCatchBlock(null);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldloc, errorInfo);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Ldstr, "RangeError");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        var typeError = il.DefineLabel();
        var throwError = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, typeError);
        EmitErrorMessage();
        il.Emit(OpCodes.Newobj, errors.RangeErrorConstructor);
        il.Emit(OpCodes.Br, throwError);
        il.MarkLabel(typeError);
        EmitErrorMessage();
        il.Emit(OpCodes.Newobj, errors.TypeErrorConstructor);
        il.MarkLabel(throwError);
        il.Emit(OpCodes.Call, errors.CreateException);
        il.Emit(OpCodes.Throw);
        il.EndExceptionBlock();
        il.MarkLabel(proxyDone);
        il.Emit(OpCodes.Ldloc, proxyResult);

        void EmitErrorMessage()
        {
            il.Emit(OpCodes.Ldloc, errorInfo);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldelem_Ref);
        }
    }

    private void EmitProxyGetCallback(ILGenerator il, MethodInfo target, Type delegateType)
    {
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, target);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(delegateType, _types.Object, _types.IntPtr)!);
    }

    private void EmitProxyNamedGetTransport(ILGenerator il, EmittedErrorRuntime errors, LocalBuilder coreType,
        Action loadObj, Action loadKey, Action loadReceiver, MethodInfo ordinaryGet,
        MethodInfo handlerGet, MethodInfo functionGet, MethodInfo descriptorGet)
    {
        var delegateType = typeof(Func<object, object,
            Func<object, object, object, object?>, Func<object, string, object?>,
            Func<object, string, object?>, Func<object, object, object?>, object?>);
        Type[] parameters = [typeof(object), typeof(object),
            typeof(Func<object, object, object, object?>), typeof(Func<object, string, object?>),
            typeof(Func<object, string, object?>), typeof(Func<object, object, object?>)];
        EmitProxyGetTransport(il, errors, coreType, "TrapGetCompiled", delegateType, parameters, loadObj, () =>
        {
            loadKey();
            loadReceiver();
            EmitProxyGetCallback(il, ordinaryGet, typeof(Func<object, object, object, object?>));
            EmitProxyGetCallback(il, handlerGet, typeof(Func<object, string, object?>));
            EmitProxyGetCallback(il, functionGet, typeof(Func<object, string, object?>));
            EmitProxyGetCallback(il, descriptorGet, typeof(Func<object, object, object?>));
        });
    }

    private void EmitProxyReflectGet(ILGenerator il, EmittedReflectRuntime reflect,
        ReflectGetInputs inputs, LocalBuilder key)
    {
        if (inputs.NativeProxyRejection is not null)
        {
            il.Emit(OpCodes.Call, inputs.NativeProxyRejection);
            il.Emit(OpCodes.Ret);
            return;
        }
        if (_features.UsesProxy)
        {
            var legacy = il.DefineLabel();
            var coreType = EmitOwnedProxyGetCheck(il, () => il.Emit(OpCodes.Ldarg_0), legacy);
            EmitProxyNamedGetTransport(il, inputs.Errors, coreType, () => il.Emit(OpCodes.Ldarg_0),
                () => il.Emit(OpCodes.Ldloc, key), () => il.Emit(OpCodes.Ldarg_2),
                reflect.Get, inputs.GetProperty, inputs.GetFunctionMethod, inputs.ObjectGetOwnPropertyDescriptor);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(legacy);
        }
        EmitProxyMethodCallUnwrapped(
            il, inputs.InvokeMethodUnwrapped, () => il.Emit(OpCodes.Ldarg_0),
            "TrapGetCompiled", () =>
            {
                il.Emit(OpCodes.Ldc_I4_6);
                il.Emit(OpCodes.Newarr, _types.Object);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ldloc, key);
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Stelem_Ref);
                EmitDelegate(2, reflect.Get,
                    typeof(Func<object, object, object, object?>));
                EmitDelegate(3, inputs.GetProperty,
                    typeof(Func<object, string, object?>));
                EmitDelegate(4, inputs.GetFunctionMethod,
                    typeof(Func<object, string, object?>));
                EmitDelegate(5, inputs.ObjectGetOwnPropertyDescriptor,
                    typeof(Func<object, object, object?>));

                void EmitDelegate(int slot, MethodInfo target, Type delegateType)
                {
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Ldc_I4, slot);
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Ldftn, target);
                    il.Emit(OpCodes.Newobj, _types.GetConstructor(
                        delegateType, _types.Object, _types.IntPtr)!);
                    il.Emit(OpCodes.Stelem_Ref);
                }
            }, inputs.NativeProxyRejection);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits a proxy-aware property get: checks if obj is a proxy and calls TrapGet(name, null),
    /// otherwise falls through to notProxyLabel.
    /// Emitted IL equivalent:
    ///   if (obj.GetType().FullName == ProxyTypeName) return obj.TrapGet(name, null);
    /// </summary>
    private void EmitProxyGetPropertyCheck(
        ILGenerator il,
        EmittedObjectReadRuntime objectRead,
        ProxyGetPropertyCheckInputs inputs,
        Action emitLoadObj,
        Action emitLoadName,
        Label notProxyLabel
    )
    {
        var proxyLabel = il.DefineLabel();
        EmitProxyTypeCheck(il, emitLoadObj, proxyLabel, notProxyLabel);

        il.MarkLabel(proxyLabel);
        if (_features.UsesProxy && inputs.NativeProxyRejection is null)
        {
            var legacy = il.DefineLabel();
            var coreType = EmitOwnedProxyGetCheck(il, emitLoadObj, legacy);
            EmitProxyNamedGetTransport(il, inputs.Errors, coreType, emitLoadObj, emitLoadName, emitLoadObj,
                inputs.Reflect.Get, objectRead.Property, inputs.GetFunctionMethod,
                inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(legacy);
        }
        EmitProxyMethodCallUnwrapped(il, inputs.InvokeMethodUnwrapped, emitLoadObj, "TrapGetCompiled", () =>
        {
            il.Emit(OpCodes.Ldc_I4_6);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            emitLoadName();
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_1);
            emitLoadObj();
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, inputs.Reflect.Get);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(
                typeof(Func<object, object, object, object?>), _types.Object, _types.IntPtr));
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_3);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, objectRead.Property);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(
                typeof(Func<object, string, object?>), _types.Object, _types.IntPtr));
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, inputs.GetFunctionMethod);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(
                typeof(Func<object, string, object?>), _types.Object, _types.IntPtr));
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_5);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(
                typeof(Func<object, object, object?>), _types.Object, _types.IntPtr));
            il.Emit(OpCodes.Stelem_Ref);
        }, inputs.NativeProxyRejection);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits a proxy-aware property set: checks if obj is a proxy and calls TrapSet(name, value, null),
    /// otherwise falls through to notProxyLabel.
    /// </summary>
    private void EmitProxySetPropertyCheck(
        ILGenerator il,
        ProxySetPropertyCheckInputs inputs,
        Action emitLoadObj,
        Action emitLoadName,
        Action emitLoadValue,
        Label notProxyLabel
    )
    {
        var proxyLabel = il.DefineLabel();
        EmitProxyTypeCheck(il, emitLoadObj, proxyLabel, notProxyLabel);

        il.MarkLabel(proxyLabel);
        EmitProxySetCompiledCall(
            il, new ProxySetCallInputs(inputs.ReflectAssignment!.Set, inputs.ObjectDescriptors.GetOwnPropertyDescriptor, inputs.ObjectRead.Property, inputs.InvokeMethodUnwrapped, NativeProxyRejection: inputs.NativeProxyRejection), emitLoadObj, emitLoadName, emitLoadValue, emitLoadObj);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits a proxy-aware index get: checks if obj is a proxy and calls TrapGet(key.ToString(), null).
    /// </summary>
    private void EmitProxyGetIndexCheck(
        ILGenerator il,
        EmittedObjectReadRuntime objectRead,
        ProxyGetIndexCheckInputs inputs,
        Action emitLoadObj,
        Action emitLoadIndex,
        Label notProxyLabel
    )
    {
        var proxyLabel = il.DefineLabel();
        EmitProxyTypeCheck(il, emitLoadObj, proxyLabel, notProxyLabel);

        il.MarkLabel(proxyLabel);
        if (_features.UsesProxy && inputs.NativeProxyRejection is null)
        {
            var legacy = il.DefineLabel();
            var coreType = EmitOwnedProxyGetCheck(il, emitLoadObj, legacy);
            var delegateType = typeof(Func<object, Func<object, object, object?>,
                Func<object, string, object?>, Func<object, object, object?>, object?>);
            Type[] parameters = [typeof(object), typeof(Func<object, object, object?>),
                typeof(Func<object, string, object?>), typeof(Func<object, object, object?>)];
            EmitProxyGetTransport(il, inputs.Errors, coreType, "TrapGetIndexCompiled", delegateType, parameters,
                emitLoadObj, () =>
                {
                    emitLoadIndex();
                    EmitProxyGetCallback(il, objectRead.Index, typeof(Func<object, object, object?>));
                    EmitProxyGetCallback(il, objectRead.Property, typeof(Func<object, string, object?>));
                    EmitProxyGetCallback(il, inputs.ObjectDescriptors.GetOwnPropertyDescriptor,
                        typeof(Func<object, object, object?>));
                });
            il.Emit(OpCodes.Ret);
            il.MarkLabel(legacy);
        }
        EmitProxyMethodCallUnwrapped(il, inputs.InvokeMethodUnwrapped, emitLoadObj, "TrapGetIndexCompiled", () =>
        {
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            emitLoadIndex();
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, objectRead.Index);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(
                typeof(Func<object, object, object?>), _types.Object, _types.IntPtr));
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, objectRead.Property);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(
                typeof(Func<object, string, object?>), _types.Object, _types.IntPtr));
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_3);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, inputs.ObjectDescriptors.GetOwnPropertyDescriptor);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(
                typeof(Func<object, object, object?>), _types.Object, _types.IntPtr));
            il.Emit(OpCodes.Stelem_Ref);
        }, inputs.NativeProxyRejection);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits a proxy-aware indexed write while preserving the property key.
    /// </summary>
    private void EmitProxySetIndexCheck(
        ILGenerator il,
        ProxySetIndexCheckInputs inputs,
        Action emitLoadObj,
        Action emitLoadIndex,
        Action emitLoadValue,
        Label notProxyLabel,
        EmittedErrorRuntime? strictErrors = null
    )
    {
        var proxyLabel = il.DefineLabel();
        EmitProxyTypeCheck(il, emitLoadObj, proxyLabel, notProxyLabel);

        il.MarkLabel(proxyLabel);
        EmitProxySetCompiledCall(
            il, new ProxySetCallInputs(inputs.ReflectAssignment!.Set, inputs.ObjectDescriptors.GetOwnPropertyDescriptor, inputs.ObjectRead.Property, inputs.InvokeMethodUnwrapped, NativeProxyRejection: inputs.NativeProxyRejection), emitLoadObj,
            emitLoadIndex,
            emitLoadValue, emitLoadObj);
        if (strictErrors is not null)
        {
            var accepted = il.DefineLabel();
            il.Emit(OpCodes.Brtrue, accepted);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Brfalse, accepted);
            GuestErrorEmitter.ThrowError(il, strictErrors.CreateException, strictErrors.TypeErrorConstructor,
                "Proxy set trap returned false");
            il.MarkLabel(accepted);
        }
        else il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits a proxy-aware has check: checks if obj is a proxy and calls TrapHas(key, null).
    /// Returns bool result.
    /// </summary>
    private void EmitProxyHasCheck(
        ILGenerator il,
        Action emitLoadObj,
        Action emitLoadKey,
        Label notProxyLabel,
        EmittedOperatorRuntime operators,
        ProxyHasCheckInputs inputs
    )
    {
        EmitProxyHasResult(il, emitLoadObj, emitLoadKey, notProxyLabel, new ProxyHasInputs(inputs.InvokeMethodUnwrapped, operators.ProxyOrdinaryHas, inputs.ObjectDescriptors.GetOwnPropertyDescriptor, inputs.ObjectState.IsExtensible, inputs.ObjectRead.Property, inputs.Booleans.IsTruthy, NativeProxyRejection: inputs.NativeProxyRejection));
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits compiled Proxy [[Set]] dispatch while preserving the original
    /// receiver and delegating ordinary operations back to generated helpers.
    /// Leaves the trap's boolean status on the stack.
    /// </summary>


    private void EmitProxySetCompiledCall(ILGenerator il, ProxySetCallInputs inputs, Action emitLoadObj,
        Action emitLoadName, Action emitLoadValue, Action emitLoadReceiver)
    {
        EmitProxyMethodCallUnwrapped(
            il, inputs.InvokeMethodUnwrapped, emitLoadObj, "TrapSetCompiled", () =>
            {
                il.Emit(OpCodes.Ldc_I4_6);
                il.Emit(OpCodes.Newarr, _types.Object);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_0);
                emitLoadName();
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_1);
                emitLoadValue();
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_2);
                emitLoadReceiver();
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_3);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.Set);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, object, object, object, bool>),
                    _types.Object, _types.IntPtr)!);
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_4);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.GetOwnPropertyDescriptor);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, object, object?>),
                    _types.Object, _types.IntPtr)!);
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_5);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.GetProperty);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, string, object?>),
                    _types.Object, _types.IntPtr)!);
                il.Emit(OpCodes.Stelem_Ref);
            }, inputs.NativeProxyRejection);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
    }

    private readonly record struct ProxyHasInputs(
        MethodInfo InvokeMethodUnwrapped, MethodInfo OrdinaryHas, MethodInfo GetOwnPropertyDescriptor,
        MethodInfo IsExtensible, MethodInfo GetProperty, MethodInfo IsTruthy, MethodInfo? NativeProxyRejection);

    /// <summary>
    /// Emits the Proxy [[HasProperty]] trap and leaves its boolean result on
    /// the stack. Non-Proxy receivers branch to <paramref name="notProxyLabel"/>.
    /// </summary>


    private void EmitProxyHasResult(ILGenerator il, Action emitLoadObj, Action emitLoadKey, Label notProxyLabel, ProxyHasInputs inputs)
    {
        var proxyLabel = il.DefineLabel();
        EmitProxyTypeCheck(il, emitLoadObj, proxyLabel, notProxyLabel);

        il.MarkLabel(proxyLabel);
        EmitProxyMethodCallUnwrapped(il, inputs.InvokeMethodUnwrapped, emitLoadObj, "TrapHasCompiled", () =>
        {
            il.Emit(OpCodes.Ldc_I4_5);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            emitLoadKey();
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, inputs.OrdinaryHas);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(
                typeof(Func<object, object, bool>), _types.Object, _types.IntPtr));
            il.Emit(OpCodes.Stelem_Ref);
            EmitDelegateArgument(2, inputs.GetOwnPropertyDescriptor,
                typeof(Func<object, object, object?>));
            EmitDelegateArgument(3, inputs.IsExtensible,
                typeof(Func<object, bool>));
            EmitDelegateArgument(4, inputs.GetProperty,
                typeof(Func<object, string, object?>));

            void EmitDelegateArgument(int slot, MethodInfo target, Type delegateType)
            {
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4, slot);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, target);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    delegateType, _types.Object, _types.IntPtr)!);
                il.Emit(OpCodes.Stelem_Ref);
            }
        }, inputs.NativeProxyRejection);
        // TrapHas returns object — apply truthy coercion (JS `in` coerces to boolean)
        il.Emit(OpCodes.Call, inputs.IsTruthy);
    }

    /// <summary>
    /// Emits a proxy-aware delete check: checks if obj is a proxy and calls TrapDeleteProperty(name, null).
    /// Returns bool result.
    /// </summary>
    private void EmitProxyDeleteCheck(
        ILGenerator il,
        EmittedObjectDeletionRuntime objectDeletion,
        ProxyDeleteCheckInputs inputs,
        Action emitLoadObj,
        Action emitLoadName,
        Label notProxyLabel,
        bool objectKey = false
    )
    {
        var proxyLabel = il.DefineLabel();
        EmitProxyTypeCheck(il, emitLoadObj, proxyLabel, notProxyLabel);

        il.MarkLabel(proxyLabel);
        EmitProxyMethodCallUnwrapped(
            il, inputs.InvokeMethodUnwrapped, emitLoadObj,
            objectKey ? "TrapDeletePropertyKeyCompiled" : "TrapDeletePropertyCompiled", () =>
        {
            il.Emit(OpCodes.Ldc_I4_5);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            emitLoadName();
            il.Emit(OpCodes.Stelem_Ref);
            EmitDelegateArgument(1, objectKey ? objectDeletion.Index : objectDeletion.Property,
                objectKey ? typeof(Func<object, object, bool>) : typeof(Func<object, string, bool>));
            EmitDelegateArgument(2, inputs.ObjectDescriptors.GetOwnPropertyDescriptor,
                typeof(Func<object, object, object?>));
            EmitDelegateArgument(3, inputs.ObjectState.IsExtensible,
                typeof(Func<object, bool>));
            EmitDelegateArgument(4, inputs.GetProperty,
                typeof(Func<object, string, object?>));

            void EmitDelegateArgument(int slot, MethodInfo target, Type delegateType)
            {
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4, slot);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, target);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    delegateType, _types.Object, _types.IntPtr)!);
                il.Emit(OpCodes.Stelem_Ref);
            }
        }, inputs.NativeProxyRejection);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
    }

    private void DeclareProxyOwnKeysHelpers(TypeBuilder typeBuilder, EmittedObjectKeysRuntime objectKeys)
    {
        objectKeys.Ordinary = typeBuilder.DefineMethod(
            "GetOrdinaryOwnPropertyKeys",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.ListOfObject,
            [_types.Object]);
        objectKeys.CreateProxyList = typeBuilder.DefineMethod(
            "CreateProxyOwnKeysList",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.ListOfObject,
            [_types.Object]);
    }

    private void EmitProxyOwnKeysHelperBodies(EmittedObjectKeysRuntime objectKeys, ProxyOwnKeysHelperBodiesInputs inputs)
    {
        // OrdinaryOwnPropertyKeys = ordered string keys followed by Symbols.
        var il = objectKeys.Ordinary.GetILGenerator();
        var result = il.DeclareLocal(_types.ListOfObject);
        var symbols = il.DeclareLocal(_types.ListOfObject);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, objectKeys.Names);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, objectKeys.Symbols);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Stloc, symbols);
        var noSymbols = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, symbols);
        il.Emit(OpCodes.Brfalse, noSymbols);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ldloc, symbols);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.ListOfObject, "AddRange", [_types.IEnumerableOfObject])!);
        il.MarkLabel(noSymbols);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ret);

        // CreateListFromArrayLike for an ownKeys trap result. Every read goes
        // through the emitted [[Get]] path so accessors and Proxy receivers are
        // observed in the required length-then-index order.
        il = objectKeys.CreateProxyList.GetILGenerator();
        result = il.DeclareLocal(_types.ListOfObject);
        var lengthNumber = il.DeclareLocal(_types.Double);
        var length = il.DeclareLocal(_types.Int32);
        var index = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(
            _types.ListOfObject, Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, inputs.GetProperty);
        il.Emit(OpCodes.Call, inputs.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Stloc, lengthNumber);

        var zeroLength = il.DefineLabel();
        var clampLength = il.DefineLabel();
        var lengthReady = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, lengthNumber);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNaN", [_types.Double])!);
        il.Emit(OpCodes.Brtrue, zeroLength);
        il.Emit(OpCodes.Ldloc, lengthNumber);
        il.Emit(OpCodes.Ldc_R8, 0d);
        il.Emit(OpCodes.Ble, zeroLength);
        il.Emit(OpCodes.Ldloc, lengthNumber);
        il.Emit(OpCodes.Ldc_R8, (double)int.MaxValue);
        il.Emit(OpCodes.Bge, clampLength);
        il.Emit(OpCodes.Ldloc, lengthNumber);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Floor", [_types.Double])!);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, length);
        il.Emit(OpCodes.Br, lengthReady);
        il.MarkLabel(zeroLength);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, length);
        il.Emit(OpCodes.Br, lengthReady);
        il.MarkLabel(clampLength);
        il.Emit(OpCodes.Ldc_I4, int.MaxValue);
        il.Emit(OpCodes.Stloc, length);
        il.MarkLabel(lengthReady);

        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, index);
        var loop = il.DefineLabel();
        var done = il.DefineLabel();
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Bge, done);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, index);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int32, "ToString")!);
        il.Emit(OpCodes.Call, inputs.GetProperty);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.ListOfObject, "Add", [_types.Object])!);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, loop);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ret);
        objectKeys.MarkProxyCallbackBodiesEmitted();
    }

    /// <summary>Leaves the full mixed string/Symbol own-key list on stack.</summary>
    private void EmitProxyOwnKeysCompiledCall(
        ILGenerator il, EmittedRuntime runtime, Action emitLoadObj) =>
        EmitProxyOwnKeysCompiledCall(
            il,
            new ProxyOwnKeysCallInputs(
                runtime.ObjectKeys.Ordinary,
                runtime.ObjectKeys.CreateProxyList,
                runtime.ObjectDescriptors.GetOwnPropertyDescriptor,
                runtime.ObjectState.IsExtensible,
                runtime.Symbols.IsSymbol,
                runtime.ObjectRead.Property,
                runtime.ReflectedMethods.InvokeUnwrapped,
                NativeProxyRejection: runtime.ReflectedMethods.NativeProxyRejection
            ),
            emitLoadObj
        );

    private void EmitProxyOwnKeysCompiledCall(ILGenerator il, ProxyOwnKeysCallInputs inputs, Action emitLoadObj)
    {
        EmitProxyMethodCallUnwrapped(
            il, inputs.InvokeMethodUnwrapped, emitLoadObj, "TrapOwnKeysCompiled", () =>
        {
            il.Emit(OpCodes.Ldc_I4_6);
            il.Emit(OpCodes.Newarr, _types.Object);
            EmitDelegateArgument(0, inputs.OwnKeys,
                typeof(Func<object, List<object?>>));
            EmitDelegateArgument(1, inputs.CreateList,
                typeof(Func<object, List<object?>>));
            EmitDelegateArgument(2, inputs.GetOwnPropertyDescriptor,
                typeof(Func<object, object, object?>));
            EmitDelegateArgument(3, inputs.IsExtensible,
                typeof(Func<object, bool>));
            EmitDelegateArgument(4, inputs.IsSymbol,
                typeof(Func<object, bool>));
            EmitDelegateArgument(5, inputs.GetProperty,
                typeof(Func<object, string, object?>));
        }, inputs.NativeProxyRejection);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);

        void EmitDelegateArgument(int slot, MethodInfo target, Type delegateType)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, slot);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, target);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(
                delegateType, _types.Object, _types.IntPtr)!);
            il.Emit(OpCodes.Stelem_Ref);
        }
    }

    private readonly record struct ProxyDescriptorCallInputs(
        MethodInfo InvokeMethodUnwrapped, MethodInfo GetOwnPropertyDescriptor,
        MethodInfo IsExtensible, MethodInfo GetProperty, MethodInfo? NativeProxyRejection);

    /// <summary>Leaves a compiled Proxy [[GetOwnProperty]] result on stack.</summary>
    private void EmitProxyGetOwnPropertyDescriptorCompiledCall(
        ILGenerator il, EmittedRuntime runtime, Action emitLoadObj,
        Action emitLoadKey)
    {
        EmitProxyGetOwnPropertyDescriptorCompiledCall(il,
            new ProxyDescriptorCallInputs(runtime.ReflectedMethods.InvokeUnwrapped,
                runtime.ObjectDescriptors.GetOwnPropertyDescriptor, runtime.ObjectState.IsExtensible,
                runtime.ObjectRead.Property, NativeProxyRejection: runtime.ReflectedMethods.NativeProxyRejection), emitLoadObj, emitLoadKey);
    }

    private void EmitProxyGetOwnPropertyDescriptorCompiledCall(
        ILGenerator il, ProxyDescriptorCallInputs inputs, Action emitLoadObj,
        Action emitLoadKey)
    {
        EmitProxyMethodCallUnwrapped(
            il, inputs.InvokeMethodUnwrapped, emitLoadObj,
            "TrapGetOwnPropertyDescriptorCompiled", () =>
            {
                il.Emit(OpCodes.Ldc_I4_4);
                il.Emit(OpCodes.Newarr, _types.Object);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_0);
                emitLoadKey();
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.GetOwnPropertyDescriptor);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, object, object?>),
                    _types.Object, _types.IntPtr)!);
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_2);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.IsExtensible);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, bool>),
                    _types.Object, _types.IntPtr)!);
                il.Emit(OpCodes.Stelem_Ref);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldc_I4_3);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ldftn, inputs.GetProperty);
                il.Emit(OpCodes.Newobj, _types.GetConstructor(
                    typeof(Func<object, string, object?>),
                    _types.Object, _types.IntPtr)!);
                il.Emit(OpCodes.Stelem_Ref);
            }, inputs.NativeProxyRejection);
    }

    /// <summary>
    /// Emits a proxy-aware ownKeys check. The full mixed key list is validated
    /// before this consumer filters it to strings or Symbols.
    /// </summary>
    private void EmitProxyOwnKeysCheck(
        ILGenerator il,
        ProxyOwnKeysCheckInputs inputs,
        Action emitLoadObj,
        Label notProxyLabel,
        bool enumerableOnly,
        bool symbolsOnly = false
    )
    {
        var proxyLabel = il.DefineLabel();
        EmitProxyTypeCheck(il, emitLoadObj, proxyLabel, notProxyLabel);

        il.MarkLabel(proxyLabel);

        if (enumerableOnly && inputs.Record is { } record && _features.UsesProxy && inputs.ProxyOwnKeys.NativeProxyRejection is null)
            EmitOwnedProxyEnumerableKeys(il, inputs, record, emitLoadObj);

        var keysListLocal = il.DeclareLocal(_types.ListOfObject);
        EmitProxyOwnKeysCompiledCall(il, inputs.ProxyOwnKeys, emitLoadObj);
        il.Emit(OpCodes.Stloc, keysListLocal);

        // result = new List<object?>();
        var resultLocal = il.DeclareLocal(_types.ListOfObject);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, Type.EmptyTypes));
        il.Emit(OpCodes.Stloc, resultLocal);

        var iLocal = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, iLocal);

        var loopStart = il.DefineLabel();
        var loopEnd = il.DefineLabel();

        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldloc, keysListLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Bge, loopEnd);

        var currentKeyLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldloc, keysListLocal);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "get_Item", [_types.Int32]));
        il.Emit(OpCodes.Stloc, currentKeyLocal);

        var advanceLabel = il.DefineLabel();
        if (symbolsOnly)
        {
            il.Emit(OpCodes.Ldloc, currentKeyLocal);
            il.Emit(OpCodes.Call, inputs.Symbols.IsSymbol);
            il.Emit(OpCodes.Brfalse, advanceLabel);
        }
        else
        {
            il.Emit(OpCodes.Ldloc, currentKeyLocal);
            il.Emit(OpCodes.Isinst, _types.String);
            il.Emit(OpCodes.Brfalse, advanceLabel);
        }

        if (enumerableOnly)
        {
            // EnumerableOwnProperties performs [[GetOwnProperty]] for every
            // ownKeys result and keeps only descriptors whose Enumerable bit
            // is true. Calling the public proxy method preserves trap order,
            // abrupt completions, revocation, and invariant validation.
            var descriptorLocal = il.DeclareLocal(_types.Object);
            EmitProxyGetOwnPropertyDescriptorCompiledCall(
                il, inputs.ProxyDescriptor, emitLoadObj,
                () => il.Emit(OpCodes.Ldloc, currentKeyLocal));
            il.Emit(OpCodes.Stloc, descriptorLocal);
            il.Emit(OpCodes.Ldloc, descriptorLocal);
            il.Emit(OpCodes.Brfalse, advanceLabel);
            il.Emit(OpCodes.Ldloc, descriptorLocal);
            il.Emit(OpCodes.Isinst, inputs.UndefinedType);
            il.Emit(OpCodes.Brtrue, advanceLabel);
            // Reflection bridges use SharpTS.dll's undefined singleton.
            il.Emit(OpCodes.Ldloc, descriptorLocal);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType")!);
            il.Emit(OpCodes.Callvirt, _types.GetProperty(
                _types.Type, "Name").GetGetMethod()!);
            il.Emit(OpCodes.Ldstr, "SharpTSUndefined");
            il.Emit(OpCodes.Call, _types.GetMethod(
                _types.String, "op_Equality", _types.String, _types.String)!);
            il.Emit(OpCodes.Brtrue, advanceLabel);
            il.Emit(OpCodes.Ldloc, descriptorLocal);
            il.Emit(OpCodes.Ldstr, "enumerable");
            il.Emit(OpCodes.Call, inputs.GetProperty);
            il.Emit(OpCodes.Call, inputs.Booleans.IsTruthy);
            il.Emit(OpCodes.Brfalse, advanceLabel);
        }

        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ldloc, currentKeyLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", [_types.Object]));

        il.MarkLabel(advanceLabel);
        il.Emit(OpCodes.Ldloc, iLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, iLocal);
        il.Emit(OpCodes.Br, loopStart);

        il.MarkLabel(loopEnd);
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits the Proxy branch of EnumerableOwnProperties for Object.values or
    /// Object.entries. The descriptor check and value get intentionally occur
    /// in the same per-key loop, matching the observable specification order.
    /// Non-proxy receivers branch to <paramref name="notProxyLabel"/>.
    /// </summary>
    private void EmitProxyEnumerableOwnPropertiesCheck(
        ILGenerator il,
        ProxyEnumerableOwnPropertiesCheckInputs inputs,
        Action emitLoadObj,
        Label notProxyLabel,
        bool entries
    )
    {
        var proxyLabel = il.DefineLabel();
        EmitProxyTypeCheck(il, emitLoadObj, proxyLabel, notProxyLabel);
        il.MarkLabel(proxyLabel);

        var keysLocal = il.DeclareLocal(_types.ListOfObject);
        EmitProxyOwnKeysCompiledCall(il, inputs.ProxyOwnKeys, emitLoadObj);
        il.Emit(OpCodes.Stloc, keysLocal);

        var resultLocal = il.DeclareLocal(_types.ListOfObject);
        var indexLocal = il.DeclareLocal(_types.Int32);
        var keyLocal = il.DeclareLocal(_types.Object);
        var descriptorLocal = il.DeclareLocal(_types.Object);
        var valueLocal = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, resultLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, indexLocal);

        var loopStart = il.DefineLabel();
        var advance = il.DefineLabel();
        var loopEnd = il.DefineLabel();
        il.MarkLabel(loopStart);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, keysLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Bge, loopEnd);
        il.Emit(OpCodes.Ldloc, keysLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "get_Item", [_types.Int32])!);
        il.Emit(OpCodes.Stloc, keyLocal);
        // EnumerableOwnProperties ignores Symbols before any descriptor/Get.
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, advance);

        EmitProxyGetOwnPropertyDescriptorCompiledCall(il, inputs.ProxyDescriptor,
            emitLoadObj, () => il.Emit(OpCodes.Ldloc, keyLocal));
        il.Emit(OpCodes.Stloc, descriptorLocal);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Brfalse, advance);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, advance);
        // The late-bound runtime bridge can return its own undefined singleton.
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "GetType"));
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "Name").GetGetMethod()!);
        il.Emit(OpCodes.Ldstr, "SharpTSUndefined");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, advance);
        il.Emit(OpCodes.Ldloc, descriptorLocal);
        il.Emit(OpCodes.Ldstr, "enumerable");
        il.Emit(OpCodes.Call, inputs.GetProperty);
        il.Emit(OpCodes.Call, inputs.Booleans.IsTruthy);
        il.Emit(OpCodes.Brfalse, advance);

        emitLoadObj();
        il.Emit(OpCodes.Ldloc, keyLocal);
        emitLoadObj();
        il.Emit(OpCodes.Call, inputs.Reflect.Get);
        il.Emit(OpCodes.Stloc, valueLocal);
        if (entries)
        {
            var entryLocal = il.DeclareLocal(_types.ListOfObject);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ListOfObject, Type.EmptyTypes)!);
            il.Emit(OpCodes.Stloc, entryLocal);
            il.Emit(OpCodes.Ldloc, entryLocal);
            il.Emit(OpCodes.Ldloc, keyLocal);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", [_types.Object])!);
            il.Emit(OpCodes.Ldloc, entryLocal);
            il.Emit(OpCodes.Ldloc, valueLocal);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", [_types.Object])!);
            il.Emit(OpCodes.Ldloc, resultLocal);
            il.Emit(OpCodes.Ldloc, entryLocal);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", [_types.Object])!);
        }
        else
        {
            il.Emit(OpCodes.Ldloc, resultLocal);
            il.Emit(OpCodes.Ldloc, valueLocal);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", [_types.Object])!);
        }

        il.MarkLabel(advance);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, loopStart);
        il.MarkLabel(loopEnd);
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits a proxy-aware invoke check: checks if callee is a proxy and calls TrapApply(null, argsList, null).
    /// </summary>
    internal void EmitProxyInvokeCheck(
        ILGenerator il,
        EmittedInvocationRuntime invocation,
        ProxyInvokeCheckInputs inputs,
        Action emitLoadCallee,
        Action emitLoadThisArg,
        Action emitLoadArgs,
        Label notProxyLabel
    )
    {
        var proxyLabel = il.DefineLabel();
        EmitProxyTypeCheck(il, emitLoadCallee, proxyLabel, notProxyLabel);

        il.MarkLabel(proxyLabel);
        EmitProxyMethodCallUnwrapped(
            il, inputs.ReflectedMethods.InvokeUnwrapped, emitLoadCallee, "TrapApplyCompiled", () =>
        {
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            emitLoadThisArg();
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_1);
            emitLoadArgs();
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, invocation.Method);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(
                typeof(Func<object, object, object?[], object?>),
                _types.Object, _types.IntPtr)!);
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_3);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ldftn, inputs.ObjectRead.Property);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(
                typeof(Func<object, string, object?>),
                _types.Object, _types.IntPtr)!);
            il.Emit(OpCodes.Stelem_Ref);
        }, inputs.ReflectedMethods.NativeProxyRejection);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits CreateProxy(object target, object handler) -> object (SharpTSProxy).
    /// Validates both args are non-null objects and creates a SharpTSProxy.
    /// Uses reflection to avoid compile-time dependency on SharpTS.dll.
    /// </summary>
    private void EmitCreateProxy(
        TypeBuilder typeBuilder, EmittedProxyConstructionRuntime proxies, ProxyConstructionInputs inputs)
    {
        var method = typeBuilder.DefineMethod(
            "CreateProxy",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object, _types.Object]
        );
        proxies.Create = method;

        var il = method.GetILGenerator();

        EmitRequireProxyObject(il, inputs, 0, "target");
        EmitRequireProxyObject(il, inputs, 1, "handler");

        // Late-bound construction of SharpTSProxy(target, handler) — soft dependency
        // on SharpTS.dll (the Proxy feature records Deployment.Require).
        EmitReflectionCreateInstance(il, ProxyAssemblyQualifiedTypeName, 2,
            runtimeFeature: "Proxy");
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits CreateRevocableProxy(object target, object handler) -> object ({ proxy, revoke }).
    /// Calls RuntimeTypes.CreateRevocableProxy via reflection to avoid SharpTS.dll dependency.
    /// </summary>
    private void EmitCreateRevocableProxy(
        TypeBuilder typeBuilder, EmittedProxyConstructionRuntime proxies, ProxyConstructionInputs inputs)
    {
        var method = typeBuilder.DefineMethod(
            "CreateRevocableProxy",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object, _types.Object]
        );
        proxies.CreateRevocable = method;

        var il = method.GetILGenerator();
        EmitRequireProxyObject(il, inputs, 0, "target");
        EmitRequireProxyObject(il, inputs, 1, "handler");
        EmitReflectionCall(
            il, RuntimeTypesLateBoundName, "CreateRevocableProxy", 3,
            i =>
            {
                if (i < 2) il.Emit(OpCodes.Ldarg, i);
                else il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
            });
        il.Emit(OpCodes.Ret);
    }

    private void EmitRequireProxyObject(
        ILGenerator il, ProxyConstructionInputs inputs, int argument, string role)
    {
        var invalid = il.DefineLabel();
        var valid = il.DefineLabel();
        il.Emit(OpCodes.Ldarg, argument);
        il.Emit(OpCodes.Brfalse, invalid);

        Type[] primitiveTypes =
        [
            inputs.UndefinedType, _types.String, _types.Boolean,
            _types.Byte, _types.SByte, _types.Int16, _types.UInt16,
            _types.Int32, _types.UInt32, _types.Int64, _types.UInt64,
            _types.Single, _types.Double, _types.Decimal, _types.BigInteger,
            inputs.SymbolType,
        ];
        foreach (Type primitiveType in primitiveTypes)
        {
            il.Emit(OpCodes.Ldarg, argument);
            il.Emit(OpCodes.Isinst, primitiveType);
            il.Emit(OpCodes.Brtrue, invalid);
        }
        il.Emit(OpCodes.Br, valid);

        il.MarkLabel(invalid);
        GuestErrorEmitter.ThrowError(
            il, inputs.CreateException, inputs.TypeErrorConstructor,
            $"Cannot create proxy with a non-object as {role}");
        il.MarkLabel(valid);
    }
}
