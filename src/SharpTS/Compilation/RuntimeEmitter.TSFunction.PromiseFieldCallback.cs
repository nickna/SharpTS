using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    // Bind only the bare, one-argument ABI. Keep the delegate on its own
    // wrapper so it cannot retain a dead closure or pick up another target.
    private MethodBuilder EmitPromiseFieldCallback(TypeBuilder wrapper, FieldBuilder method, FieldBuilder target,
        Type sourceMarker, FieldBuilder arity, params FieldBuilder[] needsDispatch)
    {
        var cache = wrapper.DefineField("_promiseFieldCallback", _types.Object, FieldAttributes.Private);
        var getter = wrapper.DefineMethod("GetPromiseFieldCallback", MethodAttributes.Assembly,
            _types.Object, Type.EmptyTypes);
        var il = getter.GetILGenerator();
        var miss = il.DefineLabel();
        var bind = il.DefineLabel();
        var ready = il.DefineLabel();
        var entry = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, cache);
        il.Emit(OpCodes.Stloc, entry);
        il.Emit(OpCodes.Ldloc, entry);
        il.Emit(OpCodes.Brtrue, ready);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, arity);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Bne_Un, miss);
        foreach (var flag in needsDispatch)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, flag);
            il.Emit(OpCodes.Brtrue, miss);
        }

        // A static method with a target takes that target as an extra
        // argument. Instance methods, conversely, require a bound target.
        LoadMethod();
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.MethodInfo, "IsStatic"));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, target);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Bne_Un, miss);
        LoadMethod();
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.MethodInfo, "ContainsGenericParameters"));
        il.Emit(OpCodes.Brtrue, miss);
        LoadMethod();
        il.Emit(OpCodes.Ldtoken, sourceMarker);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.MethodInfo, "IsDefined", _types.Type, _types.Boolean));
        il.Emit(OpCodes.Brfalse, miss);
        LoadMethod();
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.MethodInfo, "ReturnType"));
        il.Emit(OpCodes.Ldtoken, _types.Void);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        var returnsValue = il.DefineLabel();
        il.Emit(OpCodes.Bne_Un, returnsValue);
        il.Emit(OpCodes.Ldtoken, typeof(Action<object>));
        il.Emit(OpCodes.Br, bind);
        il.MarkLabel(returnsValue);
        il.Emit(OpCodes.Ldtoken, typeof(Func<object, object>));
        il.MarkLabel(bind);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, target);
        LoadMethod();
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Delegate, "CreateDelegate",
            _types.Type, _types.Object, _types.MethodInfo, _types.Boolean));
        il.Emit(OpCodes.Stloc, entry);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, entry);
        il.Emit(OpCodes.Stfld, cache);
        il.MarkLabel(ready);
        il.Emit(OpCodes.Ldloc, entry);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(miss);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        return getter;

        void LoadMethod()
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, method);
        }
    }
}
