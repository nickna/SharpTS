using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    // One local per stringify invocation, including reentrant calls from user
    // code. Only slots below the current depth are active. Siblings overwrite
    // one another, and an abrupt completion discards the whole path.
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)]
    private static readonly Type JsonPathType = typeof(ValueTuple<object, object, object, List<object>>);

    private MethodBuilder EmitEnterJsonValue(TypeBuilder type, MethodBuilder createException, ConstructorBuilder typeError)
    {
        var method = type.DefineMethod("EnterJsonValue", MethodAttributes.Private | MethodAttributes.Static,
            _types.Void, [JsonPathType.MakeByRefType(), _types.Object, _types.Int32]);
        var il = method.GetILGenerator();
        var circular = il.DefineLabel();

        // Keep the common shallow path entirely on the stack. Compare object
        // identity, never host Equals or a guest equality/coercion operation.
        foreach (var (depth, name) in new[] { (0, "Item1"), (1, "Item2"), (2, "Item3") })
        {
            var slot = JsonPathType.GetField(name)!;
            var ancestor = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldc_I4, depth);
            il.Emit(OpCodes.Bne_Un, ancestor);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, slot);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(ancestor);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, slot);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Beq, circular);
        }

        // Allocate overflow storage only once per deep traversal. Its size is
        // bounded by the recursion guard, independent of the width of the tree.
        var overflow = JsonPathType.GetField("Item4")!;
        var list = il.DeclareLocal(_types.ListOfObject);
        var index = il.DeclareLocal(_types.Int32);
        var ready = il.DefineLabel();
        var loop = il.DefineLabel();
        var store = il.DefineLabel();
        var replace = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, overflow);
        il.Emit(OpCodes.Stloc, list);
        il.Emit(OpCodes.Ldloc, list);
        il.Emit(OpCodes.Brtrue, ready);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.ListOfObject));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, list);
        il.Emit(OpCodes.Stfld, overflow);

        il.MarkLabel(ready);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_3);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Starg, 2);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, index);
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Bge, store);
        il.Emit(OpCodes.Ldloc, list);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "get_Item", [_types.Int32]));
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Beq, circular);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, loop);

        il.MarkLabel(store);
        il.Emit(OpCodes.Ldloc, list);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Bgt, replace);
        il.Emit(OpCodes.Ldloc, list);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", [_types.Object]));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(replace);
        il.Emit(OpCodes.Ldloc, list);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "set_Item", [_types.Int32, _types.Object]));
        il.Emit(OpCodes.Ret);

        il.MarkLabel(circular);
        GuestErrorEmitter.ThrowError(il, createException, typeError, "Converting circular structure to JSON");
        return method;
    }
}
