using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    // TaskAwaiter can inline just the first of several continuations and post
    // the rest to later event-loop turns (#4284). Attach one completion per
    // source and publish its observers together, in registration order.
    private MethodBuilder DefinePendingPromiseRegistration(ModuleBuilder module, EmittedRuntime runtime,
        MethodBuilder createCaptureReaction)
    {
        var batch = EmitTypeDefinitions.DefineType(module, "$PendingPromiseReactions",
            TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, _types.Object);
        var source = batch.DefineField("_source", _types.TaskOfObject, FieldAttributes.Private);
        var first = batch.DefineField("_first", typeof(Action), FieldAttributes.Private);
        var capture = batch.DefineField("_capture", runtime.EventEmitter.Type, FieldAttributes.Private);
        var jobs = batch.DefineField("_others", typeof(Queue<Action>), FieldAttributes.Private);
        var publish = batch.DefineField("_publish", typeof(Action), FieldAttributes.Private | FieldAttributes.InitOnly);
        var table = batch.DefineField("s_overflow", typeof(ConditionalWeakTable<object, object>), FieldAttributes.Static | FieldAttributes.Private);
        var slots = batch.DefineField("s_slots", _types.MakeArrayType(_types.WeakReferenceObject),
            FieldAttributes.Static | FieldAttributes.Private | FieldAttributes.InitOnly);
        var il = batch.DefineTypeInitializer().GetILGenerator();
        // Most loops have only a few outstanding sources. Reuse their batches
        // without a dependent handle allocation on every serial await.
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Newarr, _types.WeakReferenceObject);
        il.Emit(OpCodes.Stsfld, slots);
        var external = DefineExternalPromiseRegistration(batch, runtime, il);
        il.Emit(OpCodes.Ret);

        var complete = batch.DefineMethod("Publish", MethodAttributes.Private, typeof(void), Type.EmptyTypes);
        var ctor = batch.DefineConstructor(MethodAttributes.Private, CallingConventions.Standard, Type.EmptyTypes);
        il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetDefaultConstructor(_types.Object));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldftn, complete);
        il.Emit(OpCodes.Newobj, typeof(Action).GetConstructor([_types.Object, typeof(IntPtr)])!);
        il.Emit(OpCodes.Stfld, publish);
        il.Emit(OpCodes.Ret);

        // Release overflow entries promptly. Neither the weak slots nor the
        // dependent handles below can keep abandoned pending promises alive.
        il = complete.GetILGenerator();
        var next = il.DefineLabel();
        var clear = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, table);
        il.Emit(OpCodes.Brfalse, clear);
        il.Emit(OpCodes.Ldsfld, table);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, source);
        il.Emit(OpCodes.Callvirt, typeof(ConditionalWeakTable<object, object>).GetMethod("Remove", [_types.Object])!);
        il.Emit(OpCodes.Pop);
        il.MarkLabel(clear);
        // For a capture-only first observer, fulfillment needs no closure,
        // delegate or drain. Later observers still publish in their FIFO order.
        var publishFirst = il.DefineLabel();
        var release = il.DefineLabel();
        var clearCapture = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, first);
        il.Emit(OpCodes.Brtrue, publishFirst);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, source);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.TaskOfObject, "IsFaulted"));
        il.Emit(OpCodes.Brfalse, clearCapture);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, capture);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, source);
        il.Emit(OpCodes.Call, createCaptureReaction);
        il.Emit(OpCodes.Call, runtime.Microtasks.QueuePromiseJob);
        il.MarkLabel(clearCapture);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, capture);
        il.Emit(OpCodes.Br, release);
        il.MarkLabel(publishFirst);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, first);
        il.Emit(OpCodes.Call, runtime.Microtasks.QueuePromiseJob);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, first);
        il.MarkLabel(release);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, source);
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, jobs);
        il.Emit(OpCodes.Brfalse, done);
        var check = il.DefineLabel();
        il.Emit(OpCodes.Br, check);
        il.MarkLabel(next);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, jobs);
        il.Emit(OpCodes.Callvirt, typeof(Queue<Action>).GetMethod("Dequeue")!);
        il.Emit(OpCodes.Call, runtime.Microtasks.QueuePromiseJob);
        il.MarkLabel(check);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, jobs);
        il.Emit(OpCodes.Callvirt, typeof(Queue<Action>).GetProperty("Count")!.GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, next);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ret);

        var find = DefineReactionLookup(batch, ctor, source, slots, table);
        runtime.RequirePromise().RegisterReaction = DefineRegister(isCapture: false);
        runtime.RequirePromise().CanEnqueueReaction = DefineCanEnqueueReaction(batch, runtime, find);
        var registerCapture = DefineRegister(isCapture: true);
        batch.CreateType();
        return registerCapture;

        // Specialize the first observer at emission time. Ordinary registrations
        // still take an Action and do not need to check the observer kind.
        MethodBuilder DefineRegister(bool isCapture)
        {
            var register = batch.DefineMethod(isCapture ? "RegisterCapture" : "Register", MethodAttributes.Assembly | MethodAttributes.Static,
                typeof(void), [_types.TaskOfObject, isCapture ? runtime.EventEmitter.Type : typeof(Action)]);
            var il = register.GetILGenerator();
            // Only the guest loop accesses the slots and overflow table. Its
            // captured context posts worker completions back to this same loop.
            var guest = il.DefineLabel();
            il.Emit(OpCodes.Call, typeof(SynchronizationContext).GetProperty("Current")!.GetGetMethod()!);
            il.Emit(OpCodes.Isinst, runtime.EventLoop.SyncContextCtor.DeclaringType!);
            il.Emit(OpCodes.Brtrue, guest);
            il.Emit(OpCodes.Ldarg_0);
            EmitObserver();
            il.Emit(OpCodes.Call, external);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(guest);
            var current = il.DeclareLocal(batch);
            var awaiter = il.DeclareLocal(typeof(TaskAwaiter<object>));
            var append = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Call, find);
            il.Emit(OpCodes.Stloc, current);
            il.Emit(OpCodes.Ldloc, current);
            il.Emit(OpCodes.Ldfld, source);
            il.Emit(OpCodes.Brtrue, append);
            il.Emit(OpCodes.Ldloc, current);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Stfld, source);
            il.Emit(OpCodes.Ldloc, current);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, isCapture ? capture : first);

            // Capture the loop so worker completion posts one batch, with no
            // worker access to the guest microtask queue.
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, _types.TaskOfObjectGetAwaiter);
            il.Emit(OpCodes.Stloc, awaiter);
            il.Emit(OpCodes.Ldloca, awaiter);
            il.Emit(OpCodes.Ldloc, current);
            il.Emit(OpCodes.Ldfld, publish);
            il.Emit(OpCodes.Call, typeof(TaskAwaiter<object>).GetMethod("UnsafeOnCompleted")!);
            il.Emit(OpCodes.Ret);

            // Only shared sources allocate a queue. Its capacity can be reused.
            il.MarkLabel(append);
            var ready = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, current);
            il.Emit(OpCodes.Ldfld, jobs);
            il.Emit(OpCodes.Brtrue, ready);
            il.Emit(OpCodes.Ldloc, current);
            il.Emit(OpCodes.Newobj, typeof(Queue<Action>).GetConstructor(Type.EmptyTypes)!);
            il.Emit(OpCodes.Stfld, jobs);
            il.MarkLabel(ready);
            il.Emit(OpCodes.Ldloc, current);
            il.Emit(OpCodes.Ldfld, jobs);
            EmitObserver();
            il.Emit(OpCodes.Callvirt, typeof(Queue<Action>).GetMethod("Enqueue")!);
            il.Emit(OpCodes.Ret);
            return register;

            void EmitObserver()
            {
                il.Emit(OpCodes.Ldarg_1);
                if (isCapture)
                {
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Call, createCaptureReaction);
                }
            }
        }
    }

    // A worker can settle the task before the loop receives its Publish
    // callback (#4286). Until then even a completed task must join its batch.
    private MethodBuilder DefineCanEnqueueReaction(TypeBuilder batch, EmittedRuntime runtime, MethodBuilder find)
    {
        var canEnqueue = batch.DefineMethod("CanEnqueueReaction", MethodAttributes.Assembly | MethodAttributes.Static,
            _types.Boolean, [_types.TaskOfObject]);
        canEnqueue.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);
        var il = canEnqueue.GetILGenerator();
        var completed = il.DefineLabel();
        var immediate = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.TaskOfObject, "IsCompleted"));
        il.Emit(OpCodes.Brtrue, completed);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(completed);
        il.Emit(OpCodes.Call, typeof(SynchronizationContext).GetProperty("Current")!.GetGetMethod()!);
        il.Emit(OpCodes.Isinst, runtime.EventLoop.SyncContextCtor.DeclaringType!);
        il.Emit(OpCodes.Brfalse, immediate);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, find);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(immediate);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        return canEnqueue;
    }

    private MethodBuilder DefineReactionLookup(TypeBuilder batch, ConstructorBuilder ctor,
        FieldBuilder source, FieldBuilder slots, FieldBuilder table)
    {
        var find = batch.DefineMethod("Find", MethodAttributes.Private | MethodAttributes.Static,
            batch, [_types.TaskOfObject, _types.Boolean]);
        var il = find.GetILGenerator();
        var index = il.DeclareLocal(typeof(int));
        var free = il.DeclareLocal(_types.WeakReferenceObject);
        var idle = il.DeclareLocal(batch);
        var slot = il.DeclareLocal(_types.WeakReferenceObject);
        var candidate = il.DeclareLocal(batch);
        var existing = il.DeclareLocal(_types.Object);
        var scan = il.DefineLabel();
        var vacant = il.DefineLabel();
        var next = il.DefineLabel();
        var reserve = il.DefineLabel();
        var overflow = il.DefineLabel();
        var checkTable = il.DefineLabel();
        var found = il.DefineLabel();

        // Prefer a drained batch over allocating in a vacant weak slot.
        il.MarkLabel(scan);
        il.Emit(OpCodes.Ldsfld, slots);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, slot);
        il.Emit(OpCodes.Ldloc, slot);
        // Slots are allocated consecutively. A null slot ends the search.
        il.Emit(OpCodes.Brfalse, checkTable);
        il.Emit(OpCodes.Ldloc, slot);
        il.Emit(OpCodes.Ldloca, existing);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.WeakReferenceObject, "TryGetTarget", [_types.Object.MakeByRefType()]));
        il.Emit(OpCodes.Brfalse, vacant);
        il.Emit(OpCodes.Ldloc, existing);
        il.Emit(OpCodes.Castclass, batch);
        il.Emit(OpCodes.Stloc, candidate);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Ldfld, source);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Beq, found);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Ldfld, source);
        il.Emit(OpCodes.Brtrue, next);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Stloc, idle);
        il.Emit(OpCodes.Br, next);
        il.MarkLabel(vacant);
        il.Emit(OpCodes.Ldloc, slot);
        il.Emit(OpCodes.Stloc, free);
        il.MarkLabel(next);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldsfld, slots);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Blt, scan);

        il.MarkLabel(checkTable);
        // A slot may have become free since this source's first observer.
        // Check the overflow table before claiming it.
        il.Emit(OpCodes.Ldsfld, table);
        il.Emit(OpCodes.Brfalse, reserve);
        il.Emit(OpCodes.Ldsfld, table);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloca, existing);
        il.Emit(OpCodes.Callvirt, typeof(ConditionalWeakTable<object, object>).GetMethod("TryGetValue")!);
        il.Emit(OpCodes.Brfalse, reserve);
        il.Emit(OpCodes.Ldloc, existing);
        il.Emit(OpCodes.Castclass, batch);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(reserve);
        // Completed sources only probe. A miss must not create a batch.
        var create = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brtrue, create);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(create);
        il.Emit(OpCodes.Ldloc, idle);
        il.Emit(OpCodes.Stloc, candidate);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Brtrue, found);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Stloc, candidate);
        il.Emit(OpCodes.Ldloc, free);
        var allocateSlot = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, allocateSlot);
        il.Emit(OpCodes.Ldloc, free);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.WeakReferenceObject, "SetTarget", [_types.Object]));
        il.Emit(OpCodes.Br, found);

        il.MarkLabel(allocateSlot);
        il.Emit(OpCodes.Ldloc, slot);
        il.Emit(OpCodes.Brtrue, overflow);
        il.Emit(OpCodes.Ldsfld, slots);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.WeakReferenceObject, [_types.Object]));
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Br, found);

        il.MarkLabel(overflow);
        var haveTable = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, table);
        il.Emit(OpCodes.Brtrue, haveTable);
        il.Emit(OpCodes.Newobj, typeof(ConditionalWeakTable<object, object>).GetConstructor(Type.EmptyTypes)!);
        il.Emit(OpCodes.Stsfld, table);
        il.MarkLabel(haveTable);
        il.Emit(OpCodes.Ldsfld, table);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Callvirt, typeof(ConditionalWeakTable<object, object>).GetMethod("Add")!);
        il.MarkLabel(found);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Ret);
        return find;
    }

    // Direct CLR and hosted callers may run without a single guest loop.
    // Use their scheduler for publication. ExecuteSynchronously lets
    // every observer enqueue during settlement when the scheduler permits.
    private MethodBuilder DefineExternalPromiseRegistration(TypeBuilder batch, EmittedRuntime runtime, ILGenerator init)
    {
        var callbackType = typeof(Action<Task<object>, object>);
        var publish = batch.DefineMethod("PublishExternal", MethodAttributes.Private | MethodAttributes.Static,
            typeof(void), [_types.TaskOfObject, _types.Object]);
        var il = publish.GetILGenerator();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, typeof(Action));
        il.Emit(OpCodes.Call, runtime.Microtasks.QueuePromiseJob);
        il.Emit(OpCodes.Ret);

        var callback = batch.DefineField("s_publish", callbackType,
            FieldAttributes.Private | FieldAttributes.Static | FieldAttributes.InitOnly);
        init.Emit(OpCodes.Ldnull);
        init.Emit(OpCodes.Ldftn, publish);
        init.Emit(OpCodes.Newobj, callbackType.GetConstructor([_types.Object, typeof(IntPtr)])!);
        init.Emit(OpCodes.Stsfld, callback);

        var register = batch.DefineMethod("RegisterExternal", MethodAttributes.Private | MethodAttributes.Static,
            typeof(void), [_types.TaskOfObject, typeof(Action)]);
        il = register.GetILGenerator();
        var useDefault = il.DefineLabel();
        var ready = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, callback);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, typeof(CancellationToken).GetProperty("None")!.GetGetMethod()!);
        il.Emit(OpCodes.Ldc_I4, (int)TaskContinuationOptions.ExecuteSynchronously);
        il.Emit(OpCodes.Call, typeof(SynchronizationContext).GetProperty("Current")!.GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, useDefault);
        il.Emit(OpCodes.Call, typeof(TaskScheduler).GetMethod("FromCurrentSynchronizationContext")!);
        il.Emit(OpCodes.Br, ready);
        il.MarkLabel(useDefault);
        il.Emit(OpCodes.Call, typeof(TaskScheduler).GetProperty("Default")!.GetGetMethod()!);
        il.MarkLabel(ready);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.TaskOfObject, "ContinueWith",
            [callbackType, _types.Object, typeof(CancellationToken), typeof(TaskContinuationOptions), typeof(TaskScheduler)])!);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
        return register;
    }
}
