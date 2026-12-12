using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Runtime.Types;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private void EmitOwnedProxyEnumerableKeys(ILGenerator il, ProxyOwnKeysCheckInputs inputs,
        ProxyRecordInputs record, Action loadProxy)
    {
        // A managed guest can run without SharpTS.dll. Only resolve the optional host ABI
        // when we encounter a proxy. The guest never receives this array of static callbacks.
        var keys = inputs.ProxyOwnKeys;
        var holder = EmitTypeDefinitions.DefineNestedType((TypeBuilder)keys.OwnKeys.DeclaringType!, "$ProxyEnumerableKeys",
            TypeAttributes.NestedPrivate | TypeAttributes.Abstract | TypeAttributes.Sealed, _types.Object, interfaces: null);
        const FieldAttributes flags = FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.InitOnly;
        var operation = holder.DefineField("Operation", _types.MethodInfo, flags);
        var callbacks = holder.DefineField("Callbacks", _types.ObjectArray, flags);

        // The Core bridge proves an exact dictionary. Only the emitted realm
        // knows which dictionaries have synthetic or stored descriptor metadata.
        var hasSpecialDescriptors = holder.DefineMethod("HasSpecialDescriptors",
            MethodAttributes.Private | MethodAttributes.Static, _types.Boolean, [_types.Object]);
        var check = hasSpecialDescriptors.GetILGenerator();
        var ordinary = check.DefineLabel();
        check.Emit(OpCodes.Ldarg_0);
        check.Emit(OpCodes.Ldsfld, record.MathSingleton);
        check.Emit(OpCodes.Bne_Un, ordinary);
        check.Emit(OpCodes.Ldc_I4_1);
        check.Emit(OpCodes.Ret);
        check.MarkLabel(ordinary);
        check.Emit(OpCodes.Ldarg_0);
        check.Emit(OpCodes.Call, record.HasPropertyDescriptors);
        check.Emit(OpCodes.Ret);

        var init = holder.DefineTypeInitializer().GetILGenerator();
        var done = init.DefineLabel();
        var proxyType = init.DeclareLocal(_types.Type);
        init.Emit(OpCodes.Ldstr, ProxyAssemblyQualifiedTypeName);
        init.Emit(OpCodes.Call, _types.GetMethod(_types.Type, "GetType", _types.String));
        init.Emit(OpCodes.Stloc, proxyType);
        init.Emit(OpCodes.Ldloc, proxyType);
        init.Emit(OpCodes.Brfalse, done);
        init.Emit(OpCodes.Ldloc, proxyType);
        init.Emit(OpCodes.Ldstr, nameof(SharpTSProxy.EnumerableStringKeysWithRecordCheckCompiled));
        init.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Type, "GetMethod", _types.String));
        init.Emit(OpCodes.Stsfld, operation);
        init.Emit(OpCodes.Ldsfld, operation);
        init.Emit(OpCodes.Brfalse, done);

        (MethodInfo Method, Type Delegate)[] arguments = [
            (keys.OwnKeys, typeof(Func<object, List<object?>>)),
            (keys.CreateList, typeof(Func<object, List<object?>>)),
            (keys.GetOwnPropertyDescriptor, typeof(Func<object, object, object?>)),
            (keys.IsExtensible, typeof(Func<object, bool>)),
            (keys.IsSymbol, typeof(Func<object, bool>)),
            (keys.GetProperty, typeof(Func<object, string, object?>)),
            (inputs.Booleans.IsTruthy, typeof(Func<object?, bool>)),
            (hasSpecialDescriptors, typeof(Func<object, bool>)),
        ];
        init.Emit(OpCodes.Ldc_I4, arguments.Length);
        init.Emit(OpCodes.Newarr, _types.Object);
        for (int i = 0; i < arguments.Length; i++)
        {
            init.Emit(OpCodes.Dup);
            init.Emit(OpCodes.Ldc_I4, i);
            EmitProxyGetCallback(init, arguments[i].Method, arguments[i].Delegate);
            init.Emit(OpCodes.Stelem_Ref);
        }
        init.Emit(OpCodes.Stsfld, callbacks);
        init.MarkLabel(done);
        init.Emit(OpCodes.Ret);
        holder.CreateType();

        // Keep receiver-owned dispatch for proxy lookalikes, foreign load contexts
        // and older host libraries which do not expose this operation.
        var legacy = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, operation);
        il.Emit(OpCodes.Brfalse, legacy);
        loadProxy();
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType"));
        il.Emit(OpCodes.Ldsfld, operation);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.MethodInfo, "DeclaringType").GetGetMethod()!);
        il.Emit(OpCodes.Bne_Un, legacy);
        il.Emit(OpCodes.Ldsfld, operation);
        loadProxy();
        il.Emit(OpCodes.Ldsfld, callbacks);
        il.Emit(OpCodes.Call, keys.InvokeMethodUnwrapped);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(legacy);
    }
}
