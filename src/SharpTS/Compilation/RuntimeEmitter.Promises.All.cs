using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    #region PromiseAll State Machine

    private sealed record PrimitiveAllSettlement(
        TypeBuilder Type,
        ConstructorBuilder Constructor,
        FieldBuilder CompletionField,
        MethodBuilder RunMethod);

    private PrimitiveAllSettlement DefineCompletedPrimitivePromiseAllSettlement(
        ModuleBuilder moduleBuilder)
    {
        var type = EmitTypeDefinitions.DefineType(
            moduleBuilder,
            "$PrimitivePromiseAllSettlement",
            TypeAttributes.Public | TypeAttributes.Sealed |
                TypeAttributes.BeforeFieldInit,
            _types.Object);
        var completionField = type.DefineField(
            "Completion", _types.TaskCompletionSourceOfObject,
            FieldAttributes.Public);
        var resultField = type.DefineField(
            "Result", _types.Object, FieldAttributes.Public);
        var constructor = type.DefineConstructor(
            MethodAttributes.Public, CallingConventions.Standard,
            [_types.Object]);
        {
            var il = constructor.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, _types.GetDefaultConstructor(_types.Object));
            il.Emit(OpCodes.Ldarg_0);
            // The only job left is SetResult on a private, already materialized list.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.TaskCompletionSourceOfObject, [_types.Object]));
            il.Emit(OpCodes.Stfld, completionField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, resultField);
            il.Emit(OpCodes.Ret);
        }

        var run = type.DefineMethod(
            "Run", MethodAttributes.Public, _types.Void, Type.EmptyTypes);
        {
            var il = run.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, completionField);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, resultField);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(
                _types.TaskCompletionSourceOfObject, "SetResult", _types.Object));
            il.Emit(OpCodes.Ret);
        }

        return new PrimitiveAllSettlement(type, constructor, completionField, run);
    }

    /// <summary>
    /// Defines the PromiseAll state machine type structure.
    /// </summary>
    private EmittedStateMachine DefinePromiseAllStateMachine(ModuleBuilder moduleBuilder)
    {
        var awaiterType = _types.TaskAwaiterOfObjectArray;
        var shell = DefineCombinatorStateMachineShell(moduleBuilder, "$PromiseAll_SM", "iterable",
            MethodAttributes.Public);
        var awaiterField = shell.Type.DefineField("<>u__1", awaiterType, FieldAttributes.Private);
        var capabilityField = shell.Type.DefineField("capability", _types.Object, FieldAttributes.Public);

        return new EmittedStateMachine
        {
            Type = shell.Type,
            StateField = shell.StateField,
            BuilderField = shell.BuilderField,
            IterableField = shell.InputField,
            ConstructorField = shell.ConstructorField,
            CapabilityField = capabilityField,
            AwaiterField = awaiterField,
            MoveNextMethod = shell.MoveNextMethod,
            BuilderType = shell.BuilderType,
            AwaiterType = awaiterType
        };
    }

    /// <summary>
    /// Emits the PromiseAll wrapper method that creates and starts the state machine.
    /// </summary>
    private void EmitPromiseAllWrapper(
        ILGenerator il,
        EmittedStateMachine sm,
        EmittedRuntime runtime)
    {
        // The intrinsic result is a fresh internal array. When the whole-program
        // feature analysis proves that neither Array/Object prototypes nor
        // property descriptors can change, that array cannot become a thenable.
        // Return the state-machine task directly instead of building a second
        // TCS/callback/continuation facade solely to re-run Promise resolution.
        MethodInfo? adoptResultMethod =
            _features.UsesArrayPrototypeMutation
            || _features.UsesDynamicPropertyDescriptors
            || _features.UsesClassPrototypeMutation
                ? runtime.RequirePromise().AdoptPromiseCombinatorResultMethod
                : null;

        EmitCombinatorWrapper(il, sm.Type, sm.StateField, sm.IterableField, sm.BuilderField, sm.BuilderType,
            () =>
            {
                // Store the raw input. NormalizePromiseList runs inside
                // MoveNext's try block so an abrupt Promise.resolve call rejects.
                il.Emit(OpCodes.Ldarg_0);
            }, sm.ConstructorField, () => il.Emit(OpCodes.Ldarg_1),
            sm.CapabilityField, () => il.Emit(OpCodes.Ldarg_2),
            markNonAutoAwaitMethod: runtime.RequirePromise().MarkNonAutoAwaitPromiseMethod,
            adoptResultMethod: adoptResultMethod,
            adoptLazyCapability: runtime.RequirePromise().AdoptCompletedPromiseCapabilityMethod);
    }

    /// <summary>
    /// Emits the compiler-proven completed primitive Promise.all path. The
    /// analyzer guarantees a fresh, non-escaping Promise&lt;number&gt;[] whose
    /// elements all come from the intrinsic Promise.resolve(number), so the
    /// fulfilled values are carried directly in its private typed backing list
    /// and no per-element promise identity or then observation is possible.
    /// The caller transfers a dead input list or supplies a private snapshot.
    /// Settle directly with that result carrier without constructing input
    /// Tasks, a Task array, Task.WhenAll state machine, object result array, or
    /// numeric reconversion pass. One FIFO job fulfills a nonempty result, preserving
    /// the asynchronous ordering of await/then observation without building the
    /// generic fan-in graph or capability-adoption facade.
    /// </summary>
    private void EmitCompletedPrimitivePromiseAll(
        ILGenerator il,
        EmittedRuntime runtime,
        PrimitiveAllSettlement settlement)
    {
        var settlementLocal = il.DeclareLocal(settlement.Type);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, typeof(List<double>));
        il.Emit(OpCodes.Newobj, settlement.Constructor);
        il.Emit(OpCodes.Stloc, settlementLocal);

        // Empty input has no element reaction. Its result is fulfilled before
        // Promise.all returns, even if a dynamic loop produced the empty list.
        var queue = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, typeof(List<double>));
        il.Emit(OpCodes.Callvirt, typeof(List<double>).GetProperty("Count")!.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, queue);
        il.Emit(OpCodes.Ldloc, settlementLocal);
        il.Emit(OpCodes.Call, settlement.RunMethod);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(queue);
        il.Emit(OpCodes.Ldloc, settlementLocal);
        il.Emit(OpCodes.Ldftn, settlement.RunMethod);
        il.Emit(OpCodes.Newobj,
            typeof(Action).GetConstructor([typeof(object), typeof(IntPtr)])!);
        il.Emit(OpCodes.Call, runtime.Microtasks.QueuePromiseJob);

        il.MarkLabel(done);
        il.Emit(OpCodes.Ldloc, settlementLocal);
        il.Emit(OpCodes.Ldfld, settlement.CompletionField);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(
            _types.TaskCompletionSourceOfObject, "Task").GetGetMethod()!);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Joins a nonempty list of private input reactions. Task.WhenAll would
    /// wait for every input (possibly forever) and select the first error by
    /// index. Instead the first rejecting reaction wins, and only successful
    /// reactions have to count down. Run the bookkeeping inside each reaction
    /// without posting a second job or observing the guest source Task twice.
    /// </summary>
    private MethodBuilder DefinePromiseAllJoin(ModuleBuilder module)
    {
        var type = EmitTypeDefinitions.DefineType(module, "$PromiseAllJoin",
            TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, _types.Object);
        var tcs = typeof(TaskCompletionSource<object[]>);
        var callbackType = typeof(Action<Task<object>, object>);
        var result = type.DefineField("Result", _types.ObjectArray, FieldAttributes.Private);
        var pending = type.DefineField("Pending", _types.Int32, FieldAttributes.Private);
        var completion = type.DefineField("Completion", tcs, FieldAttributes.Private);
        var ctor = type.DefineDefaultConstructor(MethodAttributes.Private);

        var accept = type.DefineMethod("Accept", MethodAttributes.Private,
            _types.Void, [_types.TaskOfObject, _types.Object]);
        var il = accept.GetILGenerator();
        var success = il.DefineLabel();
        var fault = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.Task, "IsCompletedSuccessfully"));
        il.Emit(OpCodes.Brtrue, success);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, completion);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.Task, "IsFaulted"));
        il.Emit(OpCodes.Brtrue, fault);
        il.Emit(OpCodes.Callvirt, tcs.GetMethod("TrySetCanceled", Type.EmptyTypes)!);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(fault);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.Task, "Exception"));
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.Exception, "InnerException"));
        il.Emit(OpCodes.Callvirt, tcs.GetMethod("TrySetException", [_types.Exception])!);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(success);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, result);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Unbox_Any, _types.Int32);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.TaskOfObject, "Result"));
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, pending);
        il.Emit(OpCodes.Call, typeof(Interlocked).GetMethod("Decrement", [typeof(int).MakeByRefType()])!);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, completion);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, result);
        il.Emit(OpCodes.Callvirt, tcs.GetMethod("SetResult")!);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ret);

        var join = type.DefineMethod("Join", MethodAttributes.Assembly | MethodAttributes.Static,
            typeof(Task<object[]>), [_types.ListOfObject]);
        il = join.GetILGenerator();
        var owner = il.DeclareLocal(type);
        var callback = il.DeclareLocal(callbackType);
        var index = il.DeclareLocal(_types.Int32);
        var count = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
        il.Emit(OpCodes.Stloc, count);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Stloc, owner);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Ldloc, count);
        il.Emit(OpCodes.Stfld, pending);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Ldloc, count);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stfld, result);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Newobj, tcs.GetConstructor(Type.EmptyTypes)!);
        il.Emit(OpCodes.Stfld, completion);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Ldftn, accept);
        il.Emit(OpCodes.Newobj, callbackType.GetConstructor([_types.Object, typeof(IntPtr)])!);
        il.Emit(OpCodes.Stloc, callback);
        var next = il.DefineLabel();
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, index);
        il.MarkLabel(next);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Item"));
        il.Emit(OpCodes.Castclass, _types.TaskOfObject);
        il.Emit(OpCodes.Ldloc, callback);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Box, _types.Int32);
        il.Emit(OpCodes.Call, typeof(CancellationToken).GetProperty("None")!.GetGetMethod()!);
        il.Emit(OpCodes.Ldc_I4, (int)TaskContinuationOptions.ExecuteSynchronously);
        il.Emit(OpCodes.Call, typeof(TaskScheduler).GetProperty("Default")!.GetGetMethod()!);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.TaskOfObject, "ContinueWith",
            callbackType, _types.Object, typeof(CancellationToken), typeof(TaskContinuationOptions),
            typeof(TaskScheduler)));
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, count);
        il.Emit(OpCodes.Blt, next);
        il.Emit(OpCodes.Ldloc, owner);
        il.Emit(OpCodes.Ldfld, completion);
        il.Emit(OpCodes.Callvirt, tcs.GetProperty("Task")!.GetGetMethod()!);
        il.Emit(OpCodes.Ret);
        type.CreateType();
        return join;
    }

    private void EmitPromiseAllMoveNext(EmittedStateMachine sm, EmittedRuntime runtime, MethodInfo join)
    {
        var il = sm.MoveNextMethod.GetILGenerator();
        var listType = typeof(List<object?>);
        var taskArrayType = typeof(Task<object?>[]);

        // Local variables
        var exceptionLocal = il.DeclareLocal(typeof(Exception));
        var resultLocal = il.DeclareLocal(typeof(object));
        var taskArrayLocal = il.DeclareLocal(taskArrayType);

        // Labels
        var state0Label = il.DefineLabel();
        var denseJob = il.DefineLabel();
        var continueLabel = il.DefineLabel();
        var setResultLabel = il.DefineLabel();  // success path (empty list jumps here too)
        var returnLabel = il.DefineLabel();

        // Begin outer try block
        il.BeginExceptionBlock();

        // State dispatch: if (this.<>1__state == 0) goto state0Label
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sm.StateField);
        il.Emit(OpCodes.Brfalse, state0Label);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sm.StateField);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Beq, denseJob);

        // ========== STATE -1: Initial execution ==========

        EmitNormalizeCombinatorIterable(il, runtime, sm.IterableField, sm.ConstructorField,
            sm.CapabilityField, combinatorKind: 3);

        // NormalizePromiseList returns an exact task array for the intrinsic
        // Promise.all case after ruling out observable own `then` overrides.
        var genericListLabel = il.DefineLabel();
        var empty = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sm.IterableField);
        il.Emit(OpCodes.Isinst, taskArrayType);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, genericListLabel);
        il.Emit(OpCodes.Stloc, taskArrayLocal);
        il.Emit(OpCodes.Ldloc, taskArrayLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Brfalse, empty);

        // No guest code runs between these native registrations. Their jobs
        // are contiguous, so collect the snapshot in one FIFO turn. Reusing
        // the state machine avoids a chain of forwarding and WhenAll tasks.
        var jobType = runtime.RequirePromise().JobAwaiterType;
        var job = il.DeclareLocal(jobType);
        il.Emit(OpCodes.Ldloca, job);
        il.Emit(OpCodes.Initobj, jobType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, sm.StateField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, sm.BuilderField);
        il.Emit(OpCodes.Ldloca, job);
        il.Emit(OpCodes.Ldarg_0);
        var suspend = EmitGenerics.MakeGenericMethod(_types.GetMethods(sm.BuilderType, BindingFlags.Public | BindingFlags.Instance)
            .First(m => m.Name == "AwaitUnsafeOnCompleted" && m.IsGenericMethod), jobType, sm.Type);
        il.Emit(OpCodes.Call, suspend);
        il.Emit(OpCodes.Leave, returnLabel);

        EmitCombinatorResumeState(il, denseJob, sm.StateField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, sm.IterableField);
        il.Emit(OpCodes.Castclass, taskArrayType);
        il.Emit(OpCodes.Stloc, taskArrayLocal);
        var denseResult = il.DeclareLocal(listType);
        var index = il.DeclareLocal(_types.Int32);
        var awaiterType = typeof(System.Runtime.CompilerServices.TaskAwaiter<object>);
        var awaiter = il.DeclareLocal(awaiterType);
        il.Emit(OpCodes.Ldloc, taskArrayLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Newobj, listType.GetConstructor([_types.Int32])!);
        il.Emit(OpCodes.Stloc, denseResult);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, index);
        var collect = il.DefineLabel();
        il.MarkLabel(collect);
        il.Emit(OpCodes.Ldloc, taskArrayLocal);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Callvirt, _types.TaskOfObjectGetAwaiter);
        il.Emit(OpCodes.Stloc, awaiter);
        il.Emit(OpCodes.Ldloc, denseResult);
        il.Emit(OpCodes.Ldloca, awaiter);
        il.Emit(OpCodes.Call, awaiterType.GetMethod("GetResult")!);
        il.Emit(OpCodes.Callvirt, listType.GetMethod("Add")!);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, taskArrayLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Blt, collect);
        il.Emit(OpCodes.Ldloc, denseResult);
        il.Emit(OpCodes.Stloc, resultLocal);
        il.Emit(OpCodes.Br, setResultLabel);

        il.MarkLabel(genericListLabel);
        il.Emit(OpCodes.Pop);

        // ECMA-262 §27.2.4.1 Promise.all: If iterable is not Object → throw TypeError.
        // Without this, a non-iterable arg falls through to Castclass which throws
        // InvalidCastException, failing test262 `err instanceof TypeError`.
        var listLocal = EmitCombinatorIterableGuard(il, runtime, sm.IterableField, "all");

        // Check for empty list
        var notEmptyLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Callvirt, listType.GetProperty("Count")!.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, notEmptyLabel);

        // Empty list - return empty list immediately (jump to success path)
        il.MarkLabel(empty);
        il.Emit(OpCodes.Newobj, listType.GetConstructor(Type.EmptyTypes)!);
        il.Emit(OpCodes.Stloc, resultLocal);
        il.Emit(OpCodes.Br, setResultLabel);

        il.MarkLabel(notEmptyLabel);

        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Call, join);
        il.Emit(OpCodes.Callvirt, _types.TaskOfObjectArrayGetAwaiter);
        EmitCombinatorAwaitSuspend(il, sm.Type, sm.StateField, sm.BuilderField, sm.BuilderType,
            sm.AwaiterField, sm.AwaiterType, 0, continueLabel, returnLabel);

        // ========== STATE 0: Resume after await ==========
        EmitCombinatorResumeState(il, state0Label, sm.StateField);

        // ========== Continue (completed synchronously or resumed) ==========
        il.MarkLabel(continueLabel);

        // GetResult
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, sm.AwaiterField);
        il.Emit(OpCodes.Call, _types.GetMethod(sm.AwaiterType, "GetResult")!);

        il.Emit(OpCodes.Newobj, listType.GetConstructor([typeof(IEnumerable<object>)])!);
        il.Emit(OpCodes.Stloc, resultLocal);

        // ========== Success path - both normal and empty list converge here ==========
        il.MarkLabel(setResultLabel);
        EmitCombinatorSetResult(il, sm.StateField, sm.BuilderField, sm.BuilderType, resultLocal, returnLabel);

        // ========== Exception handler ==========
        EmitCombinatorCatchSetException(il, sm.StateField, sm.BuilderField, sm.BuilderType, exceptionLocal, returnLabel);

        il.EndExceptionBlock();

        // Return point
        il.MarkLabel(returnLabel);
        il.Emit(OpCodes.Ret);
    }

    #endregion
}
