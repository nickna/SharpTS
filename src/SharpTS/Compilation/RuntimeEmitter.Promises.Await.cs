using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    /// <summary>
    /// Implements Await's intrinsic PromiseResolve identity decision without
    /// changing the resolving-function policy of shared coercion consumers.
    /// </summary>
    private void EmitAwaitValueToTask(EmittedRuntime runtime)
    {
        var promise = runtime.RequirePromise();
        var il = promise.PrepareAwait.GetILGenerator();
        var nativePromiseLabel = il.DefineLabel();
        var intrinsicPromiseLabel = il.DefineLabel();
        var normalizedLabel = il.DefineLabel();
        var source = il.DeclareLocal(_types.TaskOfObject);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.TaskOfObject);
        if (!_emitHosted && runtime.Vm is null && !_features.UsesPromisePrototypeMutation)
        {
            // GetProperty's raw Task arm returns the intrinsic constructor
            // unless there is an own descriptor or an explicit prototype.
            // Once either store has seen a task, recheck both on every await.
            var intrinsicTask = il.DefineLabel();
            var notTask = il.DefineLabel();
            il.Emit(OpCodes.Stloc, source);
            il.Emit(OpCodes.Ldloc, source);
            il.Emit(OpCodes.Brfalse, notTask);
            il.Emit(OpCodes.Volatile);
            il.Emit(OpCodes.Ldsfld, promise.MayHaveTaskMetadata);
            il.Emit(OpCodes.Brfalse, intrinsicTask);
            il.Emit(OpCodes.Ldloc, source);
            il.Emit(OpCodes.Call, runtime.DescriptorStorage.HasPropertyDescriptors);
            il.Emit(OpCodes.Brtrue, nativePromiseLabel);
            il.Emit(OpCodes.Ldloc, source);
            il.Emit(OpCodes.Call, runtime.DescriptorStorage.HasPrototypeEntry);
            il.Emit(OpCodes.Brtrue, nativePromiseLabel);
            il.MarkLabel(intrinsicTask);
            il.Emit(OpCodes.Ldloc, source);
            il.Emit(OpCodes.Br, normalizedLabel);
            il.MarkLabel(notTask);
        }
        else
        {
            il.Emit(OpCodes.Brtrue, nativePromiseLabel);
        }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, promise.Type);
        il.Emit(OpCodes.Brtrue, nativePromiseLabel);

        // A primitive cannot have an observable then getter. For other
        // non-promises read then now, but invoke it in a separate Promise job.
        var primitive = il.DefineLabel();
        var resolveValue = il.DefineLabel();
        EmitPromisePrimitiveValueBranch(il, runtime, primitive);
        il.Emit(OpCodes.Br, resolveValue);
        il.MarkLabel(primitive);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, EmitGenerics.MakeGenericMethod(typeof(Task).GetMethod("FromResult")!, _types.Object));
        // A freshly resolved primitive has never had pending observers.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stind_I1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(nativePromiseLabel);
        // Get constructor once, before choosing a fast path. A subclass may
        // override it with intrinsic Promise, and a base promise may replace it.
        // An abrupt constructor getter propagates from PromiseResolve itself.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "constructor");
        il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
        il.Emit(OpCodes.Ldtoken, _types.TaskOfObject);
        il.Emit(OpCodes.Call, _types.GetMethod(
            _types.Type, "GetTypeFromHandle", _types.RuntimeTypeHandle));
        il.Emit(OpCodes.Beq, intrinsicPromiseLabel);

        // ResolveValue captures the live then once and queues invocation with
        // the original receiver. Coerce would incorrectly unwrap this promise.
        il.MarkLabel(resolveValue);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, promise.ResolveValueMethod);
        il.Emit(OpCodes.Br, normalizedLabel);

        il.MarkLabel(intrinsicPromiseLabel);
        // The intrinsic identity permits task reuse, including ignoring a
        // poisoned own then property. Coerce performs only the native unwrap.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, promise.CoerceAwaitableToTaskMethod);

        il.MarkLabel(normalizedLabel);
        // The async caller owns the reaction job, including for rejection.
        // Register handling before returning the source task. If settlement
        // races registration, the pending batch will still queue the job once.
        var alreadyFulfilled = il.DefineLabel();
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.TaskOfObject, "IsCompletedSuccessfully"));
        il.Emit(OpCodes.Brtrue, alreadyFulfilled);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Call, promise.NotifyPromiseRejectionHandler);
        il.MarkLabel(alreadyFulfilled);
        il.Emit(OpCodes.Stloc, source);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, source);
        il.Emit(OpCodes.Call, promise.CanEnqueueReaction);
        il.Emit(OpCodes.Stind_I1);
        il.Emit(OpCodes.Ldloc, source);
        il.Emit(OpCodes.Ret);

        // Generators, hosted awaits and iterator helpers consume a task which
        // already owns its reaction job, including for an immediate result.
        il = promise.AwaitValueToTaskMethod.GetILGenerator();
        var enqueue = il.DeclareLocal(_types.Boolean);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, enqueue);
        il.Emit(OpCodes.Call, promise.PrepareAwait);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, promise.Then);
        il.Emit(OpCodes.Ret);
    }
}
