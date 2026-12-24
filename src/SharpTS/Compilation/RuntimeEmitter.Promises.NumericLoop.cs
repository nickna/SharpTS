using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

// Both the public Task and the caller-owned awaiter perform the same work per
// reaction. Only their publication jobs differ.
internal sealed class NumericReactionFields(TypeBuilder type)
{
    public readonly FieldBuilder Value = type.DefineField("_value", typeof(double), FieldAttributes.Assembly);
    public readonly FieldBuilder Index = type.DefineField("_index", typeof(int), FieldAttributes.Assembly);
    public readonly FieldBuilder Count = type.DefineField("_count", typeof(int), FieldAttributes.Assembly);
    public readonly FieldBuilder Literal = type.DefineField("_literal", typeof(double), FieldAttributes.Assembly);
    public readonly FieldBuilder UseIndex = type.DefineField("_useIndex", typeof(bool), FieldAttributes.Assembly);
    public readonly FieldBuilder Run = type.DefineField("_run", typeof(Action), FieldAttributes.Private);

    public void EmitStep(ILGenerator il, EmittedRuntime runtime)
    {
        var publish = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, Index);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, Count);
        il.Emit(OpCodes.Bge, publish);
        EmitAddition(il);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, Run);
        il.Emit(OpCodes.Call, runtime.Microtasks.QueuePromiseJob);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(publish);
    }

    public void EmitAddition(ILGenerator il)
    {
        var loadLiteral = il.DefineLabel();
        var add = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldfld, Value);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, UseIndex);
        il.Emit(OpCodes.Brfalse, loadLiteral);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, Index);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Br, add);
        il.MarkLabel(loadLiteral);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, Literal);
        il.MarkLabel(add);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, Value);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldfld, Index);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, Index);
    }
}

public partial class RuntimeEmitter
{
    // All links have already been counted by the caller. The only possible
    // snapshots are a constant or the consecutive integers 0 .. count - 1.
    // The outer async function owns the sole observable Task. In particular
    // this is not an appendable $AdditivePromiseChain.
    private FieldBuilder DefineNumericPromiseLoop(ModuleBuilder module, EmittedRuntime runtime)
    {
        var type = EmitTypeDefinitions.DefineType(module, "$NumericPromiseLoop",
            TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, typeof(object));
        var completion = type.DefineField("Completion", _types.TaskCompletionSourceOfObject,
            FieldAttributes.Assembly | FieldAttributes.InitOnly);
        var fields = new NumericReactionFields(type);
        var run = type.DefineMethod("RunOne", MethodAttributes.Private, typeof(void), Type.EmptyTypes);
        var args = new[] { typeof(int), typeof(double), typeof(double), typeof(bool) };
        var ctor = type.DefineConstructor(MethodAttributes.Private, CallingConventions.Standard, args);
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetDefaultConstructor(typeof(object)));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.TaskCompletionSourceOfObject, [_types.Object]));
        il.Emit(OpCodes.Stfld, completion);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, fields.Count);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stfld, fields.Value);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Stfld, fields.Literal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_S, (byte)4);
        il.Emit(OpCodes.Stfld, fields.UseIndex);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldftn, run);
        il.Emit(OpCodes.Newobj, typeof(Action).GetConstructor([typeof(object), typeof(IntPtr)])!);
        il.Emit(OpCodes.Stfld, fields.Run);
        il.Emit(OpCodes.Ret);

        var start = type.DefineMethod("Start", MethodAttributes.Assembly | MethodAttributes.Static,
            _types.TaskOfObject, args);
        runtime.RequirePromise().StartNumericChain = start;
        il = start.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldfld, fields.Run);
        il.Emit(OpCodes.Call, runtime.Microtasks.QueuePromiseJob);
        il.Emit(OpCodes.Ldfld, completion);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.TaskCompletionSourceOfObject, "Task"));
        il.Emit(OpCodes.Ret);

        il = run.GetILGenerator();
        fields.EmitStep(il, runtime);

        // Even a zero-trip loop suspends for the final return await. Never
        // publish in the last addition job or combine multiple additions.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, fields.Run);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, completion);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, fields.Value);
        il.Emit(OpCodes.Box, typeof(double));
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.TaskCompletionSourceOfObject, "SetResult", _types.Object));
        il.Emit(OpCodes.Ret);
        type.CreateType();
        return completion;
    }
}
