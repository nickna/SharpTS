using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private void EmitFillScaledIndices(TypeBuilder type, EmittedRuntime runtime)
    {
        // The caller has reserved the entire prefix and checked CanMutateNumeric.
        // SetReservedDouble publishes each growth before the next cancellation poll.
        var method = type.DefineMethod("FillScaledIndices", MethodAttributes.Assembly | MethodAttributes.HideBySig,
            _types.Void, [_types.Int32, _types.Double]);
        runtime.ArrayStorage.FillScaledIndices = method;
        method.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
        var il = method.GetILGenerator();
        var index = il.DeclareLocal(_types.Int32);
        var next = il.DefineLabel();
        var finished = il.DefineLabel();
        var cancelled = il.DefineLabel();
        il.MarkLabel(next);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldsfld, runtime.Cancellation.Requested);
        il.Emit(OpCodes.Brtrue, cancelled);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Bge, finished);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Call, runtime.ArrayStorage.SetReservedDouble);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, next);
        il.MarkLabel(finished);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(cancelled);
        il.Emit(OpCodes.Call, runtime.Cancellation.BuildException);
        il.Emit(OpCodes.Throw);
    }

    private void EmitTrySumDoublePrefix(TypeBuilder type, ArrayConstruction array, EmittedRuntime runtime)
    {
        var method = type.DefineMethod("TrySumDoublePrefix", MethodAttributes.Assembly | MethodAttributes.HideBySig,
            _types.Boolean, [_types.Double, _types.Double.MakeByRefType()]);
        runtime.ArrayStorage.TrySumDoublePrefix = method;
        // The short-loop entry cost is significant before ordinary guest code tiers up.
        // Both kernels have direct calls and need no receiver profiles to inline them.
        method.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
        var il = method.GetILGenerator();
        var limit = il.DeclareLocal(_types.Int32);
        var index = il.DeclareLocal(_types.Int32);
        var store = il.DeclareLocal(_types.Double.MakeArrayType());
        var sum = il.DeclareLocal(_types.Double);
        var miss = il.DefineLabel();
        var next = il.DefineLabel();
        var finished = il.DefineLabel();
        var cancelled = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, array.IsNumeric);
        il.Emit(OpCodes.Brfalse, miss);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Blt_Un, miss);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, array.NumCount);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Bgt_Un, miss);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, typeof(Math).GetMethod(nameof(Math.Ceiling), [typeof(double)])!);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Stloc, limit);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, array.NumStore);
        il.Emit(OpCodes.Stloc, store);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldind_R8);
        il.Emit(OpCodes.Stloc, sum);
        il.MarkLabel(next);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldsfld, runtime.Cancellation.Requested);
        il.Emit(OpCodes.Brtrue, cancelled);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, limit);
        il.Emit(OpCodes.Bge, finished);
        il.Emit(OpCodes.Ldloc, sum);
        il.Emit(OpCodes.Ldloc, store);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldelem_R8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, sum);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, next);
        il.MarkLabel(finished);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc, sum);
        il.Emit(OpCodes.Stind_R8);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(cancelled);
        // A catch or finally block must see every addition that completed.
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc, sum);
        il.Emit(OpCodes.Stind_R8);
        il.Emit(OpCodes.Call, runtime.Cancellation.BuildException);
        il.Emit(OpCodes.Throw);
        il.MarkLabel(miss);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }
}
