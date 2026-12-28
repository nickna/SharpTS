using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    // Depths 0..2 are expanded. Keep their ancestors in a stack local and
    // allocate the reference-number table only when a back edge is found.
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields)]
    private static readonly Type InspectionPathType =
        typeof(ValueTuple<object, object, object, Dictionary<object, string>>);

    private MethodBuilder EmitInspectionReference(TypeBuilder type)
    {
        var method = type.DefineMethod("InspectionReference", MethodAttributes.Private | MethodAttributes.Static,
            _types.String, [_types.Object, InspectionPathType.MakeByRefType(), _types.Boolean]);
        var il = method.GetILGenerator();
        var numbersType = typeof(Dictionary<object, string>);
        var field = InspectionPathType.GetField("Item4")!;
        var numbers = il.DeclareLocal(numbersType);
        var id = il.DeclareLocal(_types.String);
        var index = il.DeclareLocal(_types.Int32);
        var lookup = il.DefineLabel();
        var found = il.DefineLabel();
        var prefix = il.DefineLabel();
        var none = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldfld, field);
        il.Emit(OpCodes.Stloc, numbers);
        il.Emit(OpCodes.Ldloc, numbers);
        il.Emit(OpCodes.Brtrue, lookup);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Brfalse, none);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, _types.GetPropertyGetter(typeof(ReferenceEqualityComparer), "Instance"));
        il.Emit(OpCodes.Newobj, _types.GetConstructor(numbersType, [_types.IEqualityComparerOfObject]));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, numbers);
        il.Emit(OpCodes.Stfld, field);

        il.MarkLabel(lookup);
        il.Emit(OpCodes.Ldloc, numbers);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, id);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(numbersType, "TryGetValue", _types.Object, _types.String.MakeByRefType()));
        il.Emit(OpCodes.Brtrue, found);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Brfalse, none);
        il.Emit(OpCodes.Ldloc, numbers);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(numbersType, "Count"));
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Ldloca, index);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int32, "ToString"));
        il.Emit(OpCodes.Stloc, id);
        il.Emit(OpCodes.Ldloc, numbers);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, id);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(numbersType, "Add", _types.Object, _types.String));

        il.MarkLabel(found);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Brfalse, prefix);
        Marker("[Circular *", "]");
        il.MarkLabel(prefix);
        Marker("<ref *", "> ");
        il.MarkLabel(none);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        return method;

        void Marker(string start, string end)
        {
            il.Emit(OpCodes.Ldstr, start);
            il.Emit(OpCodes.Ldloc, id);
            il.Emit(OpCodes.Ldstr, end);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String, _types.String));
            il.Emit(OpCodes.Ret);
        }
    }

    // Inspect only slots strictly above the current depth. Siblings overwrite
    // their own slot, so a shared child is not mistaken for an ancestor.
    private static void EmitEnterInspection(ILGenerator il, MethodBuilder reference)
    {
        var circular = il.DefineLabel();
        var entered = il.DefineLabel();
        foreach (var (depth, name) in new[] { (OpCodes.Ldc_I4_0, "Item1"), (OpCodes.Ldc_I4_1, "Item2"), (OpCodes.Ldc_I4_2, "Item3") })
        {
            var slot = InspectionPathType.GetField(name)!;
            var ancestor = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(depth);
            il.Emit(OpCodes.Bne_Un, ancestor);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Stfld, slot);
            il.Emit(OpCodes.Br, entered);
            il.MarkLabel(ancestor);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldfld, slot);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Beq, circular);
        }
        il.Emit(OpCodes.Br, entered);
        il.MarkLabel(circular);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, reference);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(entered);
    }

    // The reference number is known only after the children have been inspected.
    private void EmitInspectionPrefix(ILGenerator il, MethodBuilder reference)
    {
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldfld, InspectionPathType.GetField("Item4")!);
        il.Emit(OpCodes.Brfalse, done);
        var text = il.DeclareLocal(_types.String);
        il.Emit(OpCodes.Stloc, text);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, reference);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String));
        il.MarkLabel(done);
    }
}
