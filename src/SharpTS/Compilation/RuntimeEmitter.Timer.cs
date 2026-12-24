using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

/// <summary>
/// Timer support for compiled TypeScript: setTimeout, clearTimeout, setInterval, clearInterval.
/// </summary>
/// <remarks>
/// <para>
/// <strong>Implementation Notes:</strong>
/// Timers use a virtual timer queue processed by the event loop. When timers are created,
/// they call <c>EventLoop.Ref()</c> to keep the event loop alive. When they fire, get cancelled,
/// or are <c>.unref()</c>'d, they call <c>EventLoop.Unref()</c>. This provides Node.js-like
/// semantics where ref'd timers keep the process alive.
/// </para>
/// </remarks>
public partial class RuntimeEmitter
{
    /// <summary>
    /// Emits the $TimeoutClosure class for capturing callback, args, and cancellation token.
    /// This class is used to invoke the callback after the delay in setTimeout.
    /// </summary>
    private void EmitTimeoutClosureClass(ModuleBuilder moduleBuilder, EmittedRuntime runtime)
    {
        // Define class: public sealed class $TimeoutClosure
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$TimeoutClosure",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
            _types.Object
        );
        _ = typeBuilder;

        // Fields: Callback ($TSFunction), Args (object[]), Cts (CancellationTokenSource)
        var callbackField = typeBuilder.DefineField("Callback", runtime.FunctionValues.Type, FieldAttributes.Public);
        var argsField = typeBuilder.DefineField("Args", _types.ObjectArray, FieldAttributes.Public);
        var ctsField = typeBuilder.DefineField("Cts", _types.CancellationTokenSource, FieldAttributes.Public);

        _ = callbackField;
        _ = argsField;
        _ = ctsField;

        // Default constructor
        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            Type.EmptyTypes
        );
        _ = ctor;

        var ctorIL = ctor.GetILGenerator();
        ctorIL.Emit(OpCodes.Ldarg_0);
        ctorIL.Emit(OpCodes.Call, _types.GetConstructor(_types.Object));
        ctorIL.Emit(OpCodes.Ret);

        // Execute method: public void Execute(Task t)
        // This is called by ContinueWith after the delay completes
        var executeMethod = typeBuilder.DefineMethod(
            "Execute",
            MethodAttributes.Public,
            _types.Void,
            [_types.Task]
        );
        _ = executeMethod;

        var il = executeMethod.GetILGenerator();
        var skipLabel = il.DefineLabel();

        // if (t.IsCanceled || Cts.IsCancellationRequested) return;
        // Check t.IsCanceled
        il.Emit(OpCodes.Ldarg_1); // t
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Task, "IsCanceled").GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, skipLabel);

        // Check Cts.IsCancellationRequested
        il.Emit(OpCodes.Ldarg_0); // this
        il.Emit(OpCodes.Ldfld, ctsField);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.CancellationTokenSource, "IsCancellationRequested").GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, skipLabel);

        // Callback.Invoke(Args)
        il.Emit(OpCodes.Ldarg_0); // this
        il.Emit(OpCodes.Ldfld, callbackField);
        il.Emit(OpCodes.Ldarg_0); // this
        il.Emit(OpCodes.Ldfld, argsField);
        il.Emit(OpCodes.Callvirt, runtime.FunctionValues.Invoke);
        il.Emit(OpCodes.Pop); // Discard return value

        il.MarkLabel(skipLabel);
        il.Emit(OpCodes.Ret);

        // Finalize the type
        typeBuilder.CreateType();
    }

    /// <summary>
    /// Emits the $TSTimeout class for timer support in compiled assemblies.
    /// Provides unique ID generation, cancellation, and ref/unref behavior.
    /// NOTE: Must stay in sync with SharpTS.Runtime.Types.SharpTSTimeout
    /// </summary>
    private void EmitTSTimeoutClass(ModuleBuilder moduleBuilder, EmittedRuntime runtime)
    {
        var timers = runtime.Timers;
        // Define class: public sealed class $TSTimeout
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$TSTimeout",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
            _types.Object
        );
        timers.TimeoutType = typeBuilder;

        // Static field: private static int _nextId = 0
        var nextIdField = typeBuilder.DefineField(
            "_nextId",
            _types.Int32,
            FieldAttributes.Private | FieldAttributes.Static
        );

        // Instance fields
        var idField = typeBuilder.DefineField("_id", _types.Int32, FieldAttributes.Private);
        var virtualTimerField = typeBuilder.DefineField("_virtualTimer", timers.VirtualTimerType, FieldAttributes.Private);
        var hasRefField = typeBuilder.DefineField("_hasRef", _types.Boolean, FieldAttributes.Private);

        _ = virtualTimerField;

        // Constructor: public $TSTimeout($VirtualTimer virtualTimer)
        EmitTSTimeoutConstructor(typeBuilder, timers, nextIdField, idField, virtualTimerField, hasRefField);

        // Cancel method: public void Cancel()
        EmitTSTimeoutCancel(typeBuilder, runtime, virtualTimerField, hasRefField);

        // Ref method: public $TSTimeout Ref()
        EmitTSTimeoutRef(typeBuilder, runtime, hasRefField, virtualTimerField);

        // Unref method: public $TSTimeout Unref()
        EmitTSTimeoutUnref(typeBuilder, runtime, hasRefField, virtualTimerField);

        // HasRef property getter: public bool HasRef { get; }
        EmitTSTimeoutHasRefGetter(typeBuilder, timers, hasRefField);

        // ToString override
        EmitTSTimeoutToString(typeBuilder, idField);

        // Finalize the type
        typeBuilder.CreateType();
    }

    private void EmitTSTimeoutConstructor(TypeBuilder typeBuilder, EmittedTimerRuntime timers,
        FieldBuilder nextIdField, FieldBuilder idField, FieldBuilder virtualTimerField, FieldBuilder hasRefField)
    {
        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [timers.VirtualTimerType]
        );
        timers.TimeoutCtor = ctor;

        var il = ctor.GetILGenerator();

        // Call base constructor
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetConstructor(_types.Object));

        // _id = Interlocked.Increment(ref _nextId)
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsflda, nextIdField);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Interlocked, "Increment", _types.Int32.MakeByRefType()));
        il.Emit(OpCodes.Stfld, idField);

        // _virtualTimer = virtualTimer
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, virtualTimerField);

        // _hasRef = true
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, hasRefField);

        il.Emit(OpCodes.Ret);
    }

    private void EmitTSTimeoutCancel(TypeBuilder typeBuilder, EmittedRuntime runtime,
        FieldBuilder virtualTimerField, FieldBuilder hasRefField)
    {
        var timers = runtime.Timers;
        var method = typeBuilder.DefineMethod(
            "Cancel",
            MethodAttributes.Public,
            _types.Void,
            Type.EmptyTypes
        );
        timers.TimeoutCancel = method;

        var il = method.GetILGenerator();
        var doneLabel = il.DefineLabel();

        // if (_virtualTimer == null) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, virtualTimerField);
        il.Emit(OpCodes.Brfalse, doneLabel);

        // _virtualTimer.IsCancelled = true;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, virtualTimerField);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, timers.VirtualTimerIsCancelled);

        // The virtual timer owns the live loop ref. A one-shot timer can already
        // have fired while its public handle still reports _hasRef=true; checking
        // the virtual timer prevents clearTimeout(firedHandle) from Unref'ing a
        // different live handle (for example, an HTTP server).
        var skipUnref = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, hasRefField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, virtualTimerField);
        il.Emit(OpCodes.Ldfld, timers.VirtualTimerHasRef);
        il.Emit(OpCodes.Brfalse, skipUnref);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, virtualTimerField);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, timers.VirtualTimerHasRef);
        il.Emit(OpCodes.Call, runtime.EventLoop.GetInstance);
        il.Emit(OpCodes.Call, runtime.EventLoop.Unref);
        il.MarkLabel(skipUnref);

        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Ret);
    }

    private void EmitTSTimeoutRef(TypeBuilder typeBuilder, EmittedRuntime runtime,
        FieldBuilder hasRefField, FieldBuilder virtualTimerField)
    {
        var timers = runtime.Timers;
        var method = typeBuilder.DefineMethod(
            "Ref",
            MethodAttributes.Public,
            typeBuilder,
            Type.EmptyTypes
        );
        timers.TimeoutRef = method;

        var il = method.GetILGenerator();
        var alreadyRef = il.DefineLabel();

        // if (!_hasRef) { _hasRef = true; _virtualTimer.HasRef = true; EventLoop.Ref(); }
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, hasRefField);
        il.Emit(OpCodes.Brtrue, alreadyRef);

        // A cancelled or completed one-shot timer cannot become live again.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, virtualTimerField);
        il.Emit(OpCodes.Ldfld, timers.VirtualTimerIsCancelled);
        il.Emit(OpCodes.Brtrue, alreadyRef);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, hasRefField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, virtualTimerField);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, timers.VirtualTimerHasRef);
        il.Emit(OpCodes.Call, runtime.EventLoop.GetInstance);
        il.Emit(OpCodes.Call, runtime.EventLoop.Ref);

        il.MarkLabel(alreadyRef);
        // return this
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
    }

    private void EmitTSTimeoutUnref(TypeBuilder typeBuilder, EmittedRuntime runtime,
        FieldBuilder hasRefField, FieldBuilder virtualTimerField)
    {
        var timers = runtime.Timers;
        var method = typeBuilder.DefineMethod(
            "Unref",
            MethodAttributes.Public,
            typeBuilder,
            Type.EmptyTypes
        );
        timers.TimeoutUnref = method;

        var il = method.GetILGenerator();
        var alreadyUnref = il.DefineLabel();

        // Update the public handle state, but only release the loop when the
        // virtual timer still owns a ref. This is idempotent after firing.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, hasRefField);
        il.Emit(OpCodes.Brfalse, alreadyUnref);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, hasRefField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, virtualTimerField);
        il.Emit(OpCodes.Ldfld, timers.VirtualTimerHasRef);
        il.Emit(OpCodes.Brfalse, alreadyUnref);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, virtualTimerField);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, timers.VirtualTimerHasRef);
        il.Emit(OpCodes.Call, runtime.EventLoop.GetInstance);
        il.Emit(OpCodes.Call, runtime.EventLoop.Unref);

        il.MarkLabel(alreadyUnref);
        // return this
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
    }

    private void EmitTSTimeoutHasRefGetter(TypeBuilder typeBuilder, EmittedTimerRuntime timers, FieldBuilder hasRefField)
    {
        var method = typeBuilder.DefineMethod(
            "get_HasRef",
            MethodAttributes.Public | MethodAttributes.SpecialName,
            _types.Boolean,
            Type.EmptyTypes
        );
        timers.TimeoutHasRefGetter = method;

        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, hasRefField);
        il.Emit(OpCodes.Ret);

        // Define property
        var property = typeBuilder.DefineProperty(
            "HasRef",
            PropertyAttributes.None,
            _types.Boolean,
            Type.EmptyTypes
        );
        property.SetGetMethod(method);
    }

    private void EmitTSTimeoutToString(TypeBuilder typeBuilder, FieldBuilder idField)
    {
        var method = typeBuilder.DefineMethod(
            "ToString",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            _types.String,
            Type.EmptyTypes
        );

        var il = method.GetILGenerator();

        // return $"Timeout {{ _id: {_id} }}"
        il.Emit(OpCodes.Ldstr, "Timeout {{ _id: ");
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldflda, idField);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int32, "ToString"));
        il.Emit(OpCodes.Ldstr, " }}");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String, _types.String));
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static $TSTimeout SetTimeout($TSFunction callback, double delay, object[] args)
    /// Creates a $VirtualTimer and adds it to the queue for single-threaded execution.
    /// Timers are processed when Date.now() is called (via ProcessPendingTimers).
    /// </summary>
    private void EmitSetTimeoutMethod(TypeBuilder runtimeType, EmittedRuntime runtime)
    {
        var timers = runtime.Timers;
        var method = runtimeType.DefineMethod(
            "SetTimeout",
            MethodAttributes.Public | MethodAttributes.Static,
            timers.TimeoutType,
            [_types.Object, _types.Double, _types.ObjectArray]
        );
        timers.SetTimeout = method;

        var il = method.GetILGenerator();

        // int delayMs = Math.Max(0, (int)delay);
        var delayMsLocal = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_1); // delay
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Max", _types.Int32, _types.Int32));
        il.Emit(OpCodes.Stloc, delayMsLocal);

        // var virtualTimer = new $VirtualTimer();
        var virtualTimerLocal = il.DeclareLocal(timers.VirtualTimerType);
        il.Emit(OpCodes.Newobj, timers.VirtualTimerCtor);
        il.Emit(OpCodes.Stloc, virtualTimerLocal);

        // virtualTimer.Callback = callback (arg0)
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Ldarg_0); // callback
        il.Emit(OpCodes.Stfld, timers.VirtualTimerCallback);

        // virtualTimer.Args = args (arg2)
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Ldarg_2); // args
        il.Emit(OpCodes.Stfld, timers.VirtualTimerArgs);

        // virtualTimer.ScheduledTime = GetCurrentTimeMs() + delayMs
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Call, timers.GetCurrentTimeMs);
        il.Emit(OpCodes.Ldloc, delayMsLocal);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, timers.VirtualTimerScheduledTime);

        // virtualTimer.IsCancelled = false (default)
        // virtualTimer.IsInterval = false (default)
        // virtualTimer.IntervalMs = 0 (default)

        // AddVirtualTimer(virtualTimer)
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Call, timers.AddVirtualTimer);

        // virtualTimer.HasRef = true
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, timers.VirtualTimerHasRef);

        // EventLoop.GetInstance().Ref() — timer keeps event loop alive
        il.Emit(OpCodes.Call, runtime.EventLoop.GetInstance);
        il.Emit(OpCodes.Call, runtime.EventLoop.Ref);

        // var timeout = new $TSTimeout(virtualTimer);
        var timeoutLocal = il.DeclareLocal(timers.TimeoutType);
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Newobj, timers.TimeoutCtor);
        il.Emit(OpCodes.Stloc, timeoutLocal);

        // return timeout
        il.Emit(OpCodes.Ldloc, timeoutLocal);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static void ClearTimeout(object handle)
    /// Cancels the timeout if handle is a $TSTimeout.
    /// </summary>
    private void EmitClearTimeoutMethod(TypeBuilder runtimeType, EmittedTimerRuntime timers)
    {
        var method = runtimeType.DefineMethod(
            "ClearTimeout",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object]
        );
        timers.ClearTimeout = method;

        var il = method.GetILGenerator();
        var doneLabel = il.DefineLabel();

        // if (handle is $TSTimeout timeout) timeout.Cancel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, timers.TimeoutType);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, doneLabel);

        // Call Cancel on the timeout
        il.Emit(OpCodes.Callvirt, timers.TimeoutCancel);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Pop); // Remove null from stack
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits the $IntervalClosure class for capturing callback, args, delay, and cancellation token.
    /// This class is used to invoke the callback repeatedly in setInterval.
    /// Uses ContinueWith for non-overlapping execution.
    /// </summary>
    private void EmitIntervalClosureClass(ModuleBuilder moduleBuilder, EmittedRuntime runtime)
    {
        // Define class: public sealed class $IntervalClosure
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$IntervalClosure",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
            _types.Object
        );
        _ = typeBuilder;

        // Fields: Callback ($TSFunction), Args (object[]), Cts (CancellationTokenSource), DelayMs (int)
        var callbackField = typeBuilder.DefineField("Callback", runtime.FunctionValues.Type, FieldAttributes.Public);
        var argsField = typeBuilder.DefineField("Args", _types.ObjectArray, FieldAttributes.Public);
        var ctsField = typeBuilder.DefineField("Cts", _types.CancellationTokenSource, FieldAttributes.Public);
        var delayMsField = typeBuilder.DefineField("DelayMs", _types.Int32, FieldAttributes.Public);

        _ = callbackField;
        _ = argsField;
        _ = ctsField;
        _ = delayMsField;

        // Default constructor
        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            Type.EmptyTypes
        );
        _ = ctor;

        var ctorIL = ctor.GetILGenerator();
        ctorIL.Emit(OpCodes.Ldarg_0);
        ctorIL.Emit(OpCodes.Call, _types.GetConstructor(_types.Object));
        ctorIL.Emit(OpCodes.Ret);

        // ExecuteIteration method: public void ExecuteIteration(Task t)
        // This is called by ContinueWith after each delay completes
        var executeMethod = typeBuilder.DefineMethod(
            "ExecuteIteration",
            MethodAttributes.Public,
            _types.Void,
            [_types.Task]
        );
        _ = executeMethod;

        var il = executeMethod.GetILGenerator();
        var skipLabel = il.DefineLabel();
        var doneLabel = il.DefineLabel();

        // if (t.IsCanceled || Cts.IsCancellationRequested) return;
        // Check t.IsCanceled
        il.Emit(OpCodes.Ldarg_1); // t
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Task, "IsCanceled").GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, skipLabel);

        // Check Cts.IsCancellationRequested
        il.Emit(OpCodes.Ldarg_0); // this
        il.Emit(OpCodes.Ldfld, ctsField);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.CancellationTokenSource, "IsCancellationRequested").GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, skipLabel);

        // Callback.Invoke(Args)
        il.Emit(OpCodes.Ldarg_0); // this
        il.Emit(OpCodes.Ldfld, callbackField);
        il.Emit(OpCodes.Ldarg_0); // this
        il.Emit(OpCodes.Ldfld, argsField);
        il.Emit(OpCodes.Callvirt, runtime.FunctionValues.Invoke);
        il.Emit(OpCodes.Pop); // Discard return value

        // Check cancellation again after callback
        il.Emit(OpCodes.Ldarg_0); // this
        il.Emit(OpCodes.Ldfld, ctsField);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.CancellationTokenSource, "IsCancellationRequested").GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, skipLabel);

        // Schedule next iteration: Task.Delay(DelayMs, Cts.Token).ContinueWith(this.ExecuteIteration)
        // Create Action<Task> delegate: new Action<Task>(this.ExecuteIteration)
        var actionLocal = il.DeclareLocal(_types.ActionOfTask);
        il.Emit(OpCodes.Ldarg_0); // this
        il.Emit(OpCodes.Ldftn, executeMethod);
        il.Emit(OpCodes.Newobj, _types.GetConstructor(_types.ActionOfTask, _types.Object, _types.IntPtr));
        il.Emit(OpCodes.Stloc, actionLocal);

        // Task.Delay(DelayMs, Cts.Token)
        il.Emit(OpCodes.Ldarg_0); // this
        il.Emit(OpCodes.Ldfld, delayMsField);
        il.Emit(OpCodes.Ldarg_0); // this
        il.Emit(OpCodes.Ldfld, ctsField);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.CancellationTokenSource, "Token").GetGetMethod()!);
        var taskDelayMethod = _types.GetMethod(_types.Task, "Delay", _types.Int32, _types.CancellationToken);
        il.Emit(OpCodes.Call, taskDelayMethod);

        // .ContinueWith(action)
        il.Emit(OpCodes.Ldloc, actionLocal);
        var continueWithMethod = _types.GetMethod(_types.Task, "ContinueWith", _types.ActionOfTask);
        il.Emit(OpCodes.Callvirt, continueWithMethod);
        il.Emit(OpCodes.Pop); // Discard the continuation task

        il.MarkLabel(skipLabel);
        il.Emit(OpCodes.Ret);

        // Finalize the type
        typeBuilder.CreateType();
    }

    /// <summary>
    /// Emits: public static $TSTimeout SetInterval($TSFunction callback, double delay, object[] args)
    /// Creates a $VirtualTimer marked as interval and adds it to the queue.
    /// Timers are processed when Date.now() is called (via ProcessPendingTimers).
    /// </summary>
    private void EmitSetIntervalMethod(TypeBuilder runtimeType, EmittedRuntime runtime)
    {
        var timers = runtime.Timers;
        var method = runtimeType.DefineMethod(
            "SetInterval",
            MethodAttributes.Public | MethodAttributes.Static,
            timers.TimeoutType,
            [_types.Object, _types.Double, _types.ObjectArray]
        );
        timers.SetInterval = method;

        var il = method.GetILGenerator();

        // int delayMs = Math.Max(0, (int)delay);
        var delayMsLocal = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_1); // delay
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Max", _types.Int32, _types.Int32));
        il.Emit(OpCodes.Stloc, delayMsLocal);

        // var virtualTimer = new $VirtualTimer();
        var virtualTimerLocal = il.DeclareLocal(timers.VirtualTimerType);
        il.Emit(OpCodes.Newobj, timers.VirtualTimerCtor);
        il.Emit(OpCodes.Stloc, virtualTimerLocal);

        // virtualTimer.Callback = callback (arg0)
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Ldarg_0); // callback
        il.Emit(OpCodes.Stfld, timers.VirtualTimerCallback);

        // virtualTimer.Args = args (arg2)
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Ldarg_2); // args
        il.Emit(OpCodes.Stfld, timers.VirtualTimerArgs);

        // virtualTimer.ScheduledTime = GetCurrentTimeMs() + delayMs
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Call, timers.GetCurrentTimeMs);
        il.Emit(OpCodes.Ldloc, delayMsLocal);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, timers.VirtualTimerScheduledTime);

        // virtualTimer.IsCancelled = false (default)

        // virtualTimer.IsInterval = true
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, timers.VirtualTimerIsInterval);

        // virtualTimer.IntervalMs = delayMs
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Ldloc, delayMsLocal);
        il.Emit(OpCodes.Stfld, timers.VirtualTimerIntervalMs);

        // AddVirtualTimer(virtualTimer)
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Call, timers.AddVirtualTimer);

        // virtualTimer.HasRef = true
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stfld, timers.VirtualTimerHasRef);

        // EventLoop.GetInstance().Ref() — interval keeps event loop alive
        il.Emit(OpCodes.Call, runtime.EventLoop.GetInstance);
        il.Emit(OpCodes.Call, runtime.EventLoop.Ref);

        // var interval = new $TSTimeout(virtualTimer);
        var intervalLocal = il.DeclareLocal(timers.TimeoutType);
        il.Emit(OpCodes.Ldloc, virtualTimerLocal);
        il.Emit(OpCodes.Newobj, timers.TimeoutCtor);
        il.Emit(OpCodes.Stloc, intervalLocal);

        // return interval
        il.Emit(OpCodes.Ldloc, intervalLocal);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static void ClearInterval(object handle)
    /// Cancels the interval if handle is a $TSTimeout.
    /// </summary>
    private void EmitClearIntervalMethod(TypeBuilder runtimeType, EmittedTimerRuntime timers)
    {
        var method = runtimeType.DefineMethod(
            "ClearInterval",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object]
        );
        timers.ClearInterval = method;

        var il = method.GetILGenerator();
        var doneLabel = il.DefineLabel();

        // if (handle is $TSTimeout interval) interval.Cancel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, timers.TimeoutType);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, doneLabel);

        // Call Cancel on the interval
        il.Emit(OpCodes.Callvirt, timers.TimeoutCancel);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Pop); // Remove null from stack
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static void QueueMicrotask($TSFunction callback)
    /// Queues a microtask to be executed at the end of the current task,
    /// before any macrotasks (setTimeout/setInterval callbacks).
    /// </summary>
    private FieldBuilder EmitQueueMicrotaskMethod(TypeBuilder runtimeType, EmittedRuntime runtime)
    {
        var microtasks = runtime.Microtasks;
        // queueMicrotask callbacks and Promise reactions are the same FIFO class
        // of ECMAScript job. Store Actions so emitted async state-machine
        // continuations and guest $TSFunction callbacks cannot overtake one
        // another (#1440).
        var queueType = _types.MakeGenericType(_types.QueueOpen, typeof(Action));
        // Serial Promise chains usually have just one runnable job. Keep
        // the head of the FIFO directly and allocate a queue only for its tail.
        // The ready flag indicates a pending job. The delegate can stay
        // cached while the callback executes, even when the FIFO is empty.
        var head = runtimeType.DefineField("_microtaskHead", typeof(Action),
            FieldAttributes.Private | FieldAttributes.Static);
        var occupied = runtimeType.DefineField("_microtaskHeadReady", _types.Boolean,
            FieldAttributes.Private | FieldAttributes.Static);
        var microtaskQueueField = runtimeType.DefineField(
            "_microtaskQueue",
            queueType,
            FieldAttributes.Private | FieldAttributes.Static
        );
        // Idle (0), scheduled (1), or running (2). Both nonzero states
        // already have a drain and need no further event-loop marker.
        var drainState = runtimeType.DefineField(
            "_microtaskDrainState",
            _types.Int32,
            FieldAttributes.Private | FieldAttributes.Static);
        var microtaskDrainActionField = runtimeType.DefineField(
            "_microtaskDrainAction",
            typeof(Action),
            FieldAttributes.Private | FieldAttributes.Static);

        // Reserve the drain method before filling QueuePromiseJob: standalone
        // output posts this method as an event-loop marker so Promise-only
        // programs cannot look quiescent before their first checkpoint.
        microtasks.ProcessMicrotasks = runtimeType.DefineMethod(
            "ProcessMicrotasks",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            Type.EmptyTypes);

        var moduleBuilder = (ModuleBuilder)runtimeType.Module;
        var closure = EmitTypeDefinitions.DefineType(
            moduleBuilder,
            "$MicrotaskCallback",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.Object);
        var callbackField = closure.DefineField(
            "Callback", runtime.FunctionValues.Type, FieldAttributes.Public);
        var closureCtor = closure.DefineConstructor(
            MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
        {
            var ctorIl = closureCtor.GetILGenerator();
            ctorIl.Emit(OpCodes.Ldarg_0);
            ctorIl.Emit(OpCodes.Call, _types.GetDefaultConstructor(_types.Object));
            ctorIl.Emit(OpCodes.Ret);
        }
        var runMethod = closure.DefineMethod(
            "Run", MethodAttributes.Public, _types.Void, Type.EmptyTypes);
        {
            var runIl = runMethod.GetILGenerator();
            runIl.Emit(OpCodes.Ldarg_0);
            runIl.Emit(OpCodes.Ldfld, callbackField);
            runIl.Emit(OpCodes.Ldc_I4_0);
            runIl.Emit(OpCodes.Newarr, _types.Object);
            runIl.Emit(OpCodes.Callvirt, runtime.FunctionValues.Invoke);
            runIl.Emit(OpCodes.Pop);
            runIl.Emit(OpCodes.Ret);
        }
        closure.CreateType();

        // If a backlog exists, new jobs must join it even after the head
        // has been consumed. Never move a queued job ahead of another one.
        if (!_emitHosted)
            microtasks.QueuePromiseJob.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);
        var queueIl = microtasks.QueuePromiseJob.GetILGenerator();
        if (_emitHosted) EmitQueueHostedPromiseJob(queueIl, runtime.EventLoop.RequireHosted());
        var single = queueIl.DefineLabel();
        var append = queueIl.DefineLabel();
        var backlog = queueIl.DefineLabel();
        queueIl.Emit(OpCodes.Ldsfld, microtaskQueueField);
        queueIl.Emit(OpCodes.Brtrue_S, backlog);
        queueIl.Emit(OpCodes.Ldsfld, occupied);
        queueIl.Emit(OpCodes.Brfalse_S, single);
        queueIl.Emit(OpCodes.Newobj, EmitterTypeHelpers.ResolveConstructor(
            queueType, _types.GetConstructor(_types.QueueOpen, Type.EmptyTypes)!));
        queueIl.Emit(OpCodes.Stsfld, microtaskQueueField);
        queueIl.Emit(OpCodes.Br_S, append);

        queueIl.MarkLabel(backlog);
        queueIl.Emit(OpCodes.Ldsfld, microtaskQueueField);
        queueIl.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(
            queueType, _types.GetProperty(_types.QueueOpen, "Count")!.GetGetMethod()!));
        queueIl.Emit(OpCodes.Brtrue_S, append);
        queueIl.Emit(OpCodes.Ldsfld, occupied);
        queueIl.Emit(OpCodes.Brfalse_S, single);
        queueIl.MarkLabel(append);
        queueIl.Emit(OpCodes.Ldsfld, microtaskQueueField);
        queueIl.Emit(OpCodes.Ldarg_0);
        queueIl.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(
            queueType, _types.GetMethod(_types.QueueOpen, "Enqueue")!));
        queueIl.Emit(OpCodes.Ret);

        // A serial reaction often requeues exactly the same delegate. Skip
        // its reference write barrier but always schedule another FIFO turn.
        queueIl.MarkLabel(single);
        var same = queueIl.DefineLabel();
        queueIl.Emit(OpCodes.Ldsfld, head);
        queueIl.Emit(OpCodes.Ldarg_0);
        queueIl.Emit(OpCodes.Beq_S, same);
        queueIl.Emit(OpCodes.Ldarg_0);
        queueIl.Emit(OpCodes.Stsfld, head);
        queueIl.MarkLabel(same);
        queueIl.Emit(OpCodes.Ldc_I4_1);
        queueIl.Emit(OpCodes.Stsfld, occupied);
        if (!_emitHosted)
        {
            // Publishing a batch of reactions needs just one drain marker.
            // Keep marker creation and event-loop scheduling out of the hot
            // enqueue path used by every subsequent job in the checkpoint.
            var scheduleDrain = runtimeType.DefineMethod("ScheduleMicrotaskDrain",
                MethodAttributes.Private | MethodAttributes.Static, _types.Void, Type.EmptyTypes);
            var drainAlreadyScheduled = queueIl.DefineLabel();
            queueIl.Emit(OpCodes.Ldsfld, drainState);
            queueIl.Emit(OpCodes.Brtrue_S, drainAlreadyScheduled);
            queueIl.Emit(OpCodes.Call, scheduleDrain);
            queueIl.MarkLabel(drainAlreadyScheduled);
            queueIl.Emit(OpCodes.Ret);

            queueIl = scheduleDrain.GetILGenerator();
            var drainActionReady = queueIl.DefineLabel();
            queueIl.Emit(OpCodes.Ldc_I4_1);
            queueIl.Emit(OpCodes.Stsfld, drainState);
            queueIl.Emit(OpCodes.Ldsfld, microtaskDrainActionField);
            queueIl.Emit(OpCodes.Brtrue, drainActionReady);
            queueIl.Emit(OpCodes.Ldnull);
            queueIl.Emit(OpCodes.Ldftn, microtasks.ProcessMicrotasks);
            queueIl.Emit(OpCodes.Newobj,
                typeof(Action).GetConstructor([_types.Object, typeof(IntPtr)])!);
            queueIl.Emit(OpCodes.Stsfld, microtaskDrainActionField);
            queueIl.MarkLabel(drainActionReady);
            queueIl.Emit(OpCodes.Call, runtime.EventLoop.GetInstance);
            queueIl.Emit(OpCodes.Ldsfld, microtaskDrainActionField);
            queueIl.Emit(OpCodes.Callvirt, runtime.EventLoop.Schedule);
        }
        queueIl.Emit(OpCodes.Ret);

        // Emit QueueMicrotask($TSFunction) as a thin adapter to the raw Action
        // queue used by Promise state-machine continuations.
        var method = runtimeType.DefineMethod(
            "QueueMicrotask",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [runtime.FunctionValues.Type]
        );
        microtasks.QueueMicrotask = method;

        var il = method.GetILGenerator();
        var closureLocal = il.DeclareLocal(closure);
        il.Emit(OpCodes.Newobj, closureCtor);
        il.Emit(OpCodes.Stloc, closureLocal);
        il.Emit(OpCodes.Ldloc, closureLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stfld, callbackField);
        il.Emit(OpCodes.Ldloc, closureLocal);
        il.Emit(OpCodes.Ldftn, runMethod);
        il.Emit(OpCodes.Newobj, typeof(Action).GetConstructor([_types.Object, typeof(IntPtr)])!);
        il.Emit(OpCodes.Call, microtasks.QueuePromiseJob);
        il.Emit(OpCodes.Ret);

        if (_features.UsesMicrotaskFunctionValues)
            EmitQueueMicrotaskValueAdapter(runtimeType, runtime);

        var capturedRejections = EmitQueueCapturedRejection(runtimeType, runtime, queueType);
        EmitProcessMicrotasksMethod(
            microtasks,
            head,
            occupied,
            microtaskQueueField,
            drainState,
            capturedRejections,
            queueType, runtime.Vm);
        if (runtime.Vm is not null)
            EmitVmAfterCheckpointQueue(runtimeType, runtime.RequireVm(), microtasks, queueType);
        EmitHasMicrotasksMethod(microtasks, occupied, microtaskQueueField, queueType);
        return drainState;
    }

    private FieldBuilder EmitQueueCapturedRejection(TypeBuilder runtimeType, EmittedRuntime runtime, Type queueType)
    {
        var queue = runtimeType.DefineField("_capturedRejections", queueType,
            FieldAttributes.Private | FieldAttributes.Static);
        var il = runtime.Microtasks.QueueCapturedRejection.GetILGenerator();
        if (_emitHosted)
        {
            // A running host owns the checkpoint and drains its own Promise queue.
            var standalone = il.DefineLabel();
            il.Emit(OpCodes.Call, runtime.EventLoop.RequireHosted().GetRuntime);
            il.Emit(OpCodes.Brfalse, standalone);
            il.Emit(OpCodes.Call, runtime.EventLoop.GetInstance);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, runtime.EventLoop.Schedule);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(standalone);
        }

        // Called only from a Promise job. The active drain will visit this
        // queue after all nested reactions, without posting another loop turn.
        var ready = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, queue);
        il.Emit(OpCodes.Brtrue_S, ready);
        il.Emit(OpCodes.Newobj, EmitterTypeHelpers.ResolveConstructor(
            queueType, _types.GetConstructor(_types.QueueOpen, Type.EmptyTypes)!));
        il.Emit(OpCodes.Stsfld, queue);
        il.MarkLabel(ready);
        il.Emit(OpCodes.Ldsfld, queue);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(
            queueType, _types.GetMethod(_types.QueueOpen, "Enqueue")!));
        il.Emit(OpCodes.Ret);
        return queue;
    }

    private void EmitHasMicrotasksMethod(
        EmittedMicrotaskRuntime microtasks,
        FieldBuilder occupied,
        FieldBuilder microtaskQueueField,
        Type queueType)
    {
        var method = microtasks.HasMicrotasks;

        var il = method.GetILGenerator();
        var checkQueue = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, occupied);
        il.Emit(OpCodes.Brfalse_S, checkQueue);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(checkQueue);
        var none = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, microtaskQueueField);
        il.Emit(OpCodes.Brfalse, none);
        var countGetter = EmitterTypeHelpers.ResolveMethod(
            queueType, _types.GetProperty(_types.QueueOpen, "Count")!.GetGetMethod()!);
        il.Emit(OpCodes.Ldsfld, microtaskQueueField);
        il.Emit(OpCodes.Callvirt, countGetter);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Cgt);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(none);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static void ProcessMicrotasks()
    /// Processes all pending microtasks until the queue is empty.
    /// </summary>
    private void EmitProcessMicrotasksMethod(
        EmittedMicrotaskRuntime microtasks,
        FieldBuilder head,
        FieldBuilder occupied,
        FieldBuilder microtaskQueueField,
        FieldBuilder drainState,
        FieldBuilder capturedRejections,
        Type queueType, EmittedVmRuntime? vm)
    {
        var method = microtasks.ProcessMicrotasks;

        var il = method.GetILGenerator();

        var loopStartLabel = il.DefineLabel();
        var doneLabel = il.DefineLabel();

        // A cooperative wait can explicitly pump the loop. Preserve an outer
        // running drain (2), consuming any pending marker (1) on this entry.
        var outerDrain = il.DeclareLocal(_types.Int32);
        il.Emit(OpCodes.Ldsfld, drainState);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Stloc, outerDrain);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Stsfld, drainState);
        il.BeginExceptionBlock();
        var callbackLocal = il.DeclareLocal(typeof(Action));
        var tail = il.DefineLabel();
        var invoke = il.DefineLabel();
        il.MarkLabel(loopStartLabel);
        il.Emit(OpCodes.Ldsfld, occupied);
        il.Emit(OpCodes.Brfalse_S, tail);
        il.Emit(OpCodes.Ldsfld, head);
        il.Emit(OpCodes.Stloc, callbackLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stsfld, occupied);
        il.Emit(OpCodes.Br_S, invoke);

        il.MarkLabel(tail);
        // Release the cached delegate on exit or transition to the backlog.
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stsfld, head);
        il.Emit(OpCodes.Ldsfld, microtaskQueueField);
        il.Emit(OpCodes.Brfalse_S, doneLabel);
        il.Emit(OpCodes.Ldsfld, microtaskQueueField);
        // Keep the common callback local out of the byref dequeue path.
        var other = il.DeclareLocal(typeof(Action));
        il.Emit(OpCodes.Ldloca, other);
        il.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(
            queueType, _types.GetMethod(_types.QueueOpen, "TryDequeue")!));
        il.Emit(OpCodes.Brfalse_S, doneLabel);
        il.Emit(OpCodes.Ldloc, other);
        il.Emit(OpCodes.Stloc, callbackLocal);
        // A long serial chain can run before the next dequeue.
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, other);
        il.MarkLabel(invoke);

        // try { callback.Invoke(); } catch { }
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldloc, callbackLocal);
        il.Emit(OpCodes.Callvirt, typeof(Action).GetMethod("Invoke")!);

        il.BeginCatchBlock(typeof(Exception));
        il.Emit(OpCodes.Pop); // Discard exception
        il.EndExceptionBlock();

        // Continue loop
        il.Emit(OpCodes.Br, loopStartLabel);

        il.MarkLabel(doneLabel);
        if (vm is not null)
            EmitVmAfterCheckpointBatch(il, vm, queueType, loopStartLabel);

        // Node delivers the whole capture batch before jobs queued by error
        // handlers. Run outside the Promise job catch so unhandled errors
        // escape, then revisit the microtask queue before the next due timer.
        var finish = il.DefineLabel();
        var dispatch = il.DefineLabel();
        var count = EmitterTypeHelpers.ResolveMethod(
            queueType, _types.GetProperty(_types.QueueOpen, "Count")!.GetGetMethod()!);
        il.Emit(OpCodes.Ldsfld, capturedRejections);
        il.Emit(OpCodes.Brfalse_S, finish);
        // An explicit nested pump is still inside an outer Promise job.
        // Leave errors to that checkpoint, outside its job exception handler.
        il.Emit(OpCodes.Ldloc, outerDrain);
        il.Emit(OpCodes.Brtrue_S, finish);
        il.Emit(OpCodes.Ldsfld, capturedRejections);
        il.Emit(OpCodes.Callvirt, count);
        il.Emit(OpCodes.Brfalse_S, finish);
        il.MarkLabel(dispatch);
        il.Emit(OpCodes.Ldsfld, capturedRejections);
        il.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(
            queueType, _types.GetMethod(_types.QueueOpen, "Dequeue")!));
        il.Emit(OpCodes.Callvirt, typeof(Action).GetMethod("Invoke")!);
        il.Emit(OpCodes.Ldsfld, capturedRejections);
        il.Emit(OpCodes.Callvirt, count);
        il.Emit(OpCodes.Brtrue_S, dispatch);
        il.Emit(OpCodes.Br, loopStartLabel);
        il.MarkLabel(finish);
        il.BeginFinallyBlock();
        il.Emit(OpCodes.Ldloc, outerDrain);
        il.Emit(OpCodes.Stsfld, drainState);
        il.EndExceptionBlock();
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits wrapper methods for timer functions that can be called via TSFunction invocation.
    /// These wrappers take object[] args and extract the callback, delay, and extra args.
    /// </summary>
    internal void EmitTimerModuleWrappers(TypeBuilder runtimeType, EmittedRuntime runtime)
    {
        EmitSetTimeoutWrapper(runtimeType, runtime);
        EmitClearTimeoutWrapper(runtimeType, runtime);
        EmitSetIntervalWrapper(runtimeType, runtime);
        EmitClearIntervalWrapper(runtimeType, runtime);
        EmitSetImmediateWrapper(runtimeType, runtime);
        EmitClearImmediateWrapper(runtimeType, runtime);
    }

    /// <summary>
    /// Emits: object SetTimeoutWrapper(object[] args)
    /// Wrapper for setTimeout that can be invoked as a TSFunction.
    /// </summary>
    private void EmitSetTimeoutWrapper(TypeBuilder runtimeType, EmittedRuntime runtime)
    {
        var timers = runtime.Timers;
        var method = runtimeType.DefineMethod(
            "SetTimeoutWrapper",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.ObjectArray]
        );

        var il = method.GetILGenerator();

        var callbackLocal = il.DeclareLocal(_types.Object);
        var delayLocal = il.DeclareLocal(_types.Double);
        var extraArgsLocal = il.DeclareLocal(_types.ObjectArray);

        var hasCallbackLabel = il.DefineLabel();
        var hasDelayLabel = il.DefineLabel();
        var callLabel = il.DefineLabel();
        var extractExtraArgsLabel = il.DefineLabel();

        // Extract callback from args[0]
        // if (args == null || args.Length == 0) callback = null; else callback = args[0];
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse_S, hasCallbackLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble_S, hasCallbackLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, callbackLocal);
        il.Emit(OpCodes.Br_S, hasDelayLabel);

        il.MarkLabel(hasCallbackLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, callbackLocal);

        // Extract delay from args[1]
        il.MarkLabel(hasDelayLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse_S, callLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ble_S, callLabel);

        // delay = Convert.ToDouble(args[1])
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Call, _types.ConvertToDoubleFromObject);
        il.Emit(OpCodes.Stloc, delayLocal);
        il.Emit(OpCodes.Br_S, extractExtraArgsLabel);

        il.MarkLabel(callLabel);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Stloc, delayLocal);

        // Extract extra args (args[2..])
        void EmitExtraArgs()
        {
            il.MarkLabel(extractExtraArgsLabel);

            var hasExtraArgsLabel = il.DefineLabel();
            var noExtraArgsLabel = il.DefineLabel();
            var afterExtraArgsLabel = il.DefineLabel();

            // if (args.Length > 2) extraArgs = args[2..]; else extraArgs = new object[0];
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Brfalse_S, noExtraArgsLabel);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Ble_S, noExtraArgsLabel);

            // Create array for extra args
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Stloc, extraArgsLocal);

            // Array.Copy(args, 2, extraArgs, 0, extraArgs.Length)
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_2);
            il.Emit(OpCodes.Ldloc, extraArgsLocal);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldloc, extraArgsLocal);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Call, _types.ArrayCopy5);
            il.Emit(OpCodes.Br_S, afterExtraArgsLabel);

            il.MarkLabel(noExtraArgsLabel);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Stloc, extraArgsLocal);

            il.MarkLabel(afterExtraArgsLabel);

        }

        EmitExtraArgs();

        // Call SetTimeout(callback, delay, extraArgs)
        il.Emit(OpCodes.Ldloc, callbackLocal);
        il.Emit(OpCodes.Ldloc, delayLocal);
        il.Emit(OpCodes.Ldloc, extraArgsLocal);
        il.Emit(OpCodes.Call, timers.SetTimeout);
        il.Emit(OpCodes.Ret);

        // Register the wrapper for the timers module
        runtime.BuiltInModules.Register("timers", "setTimeout", method);
    }

    /// <summary>
    /// Emits: object ClearTimeoutWrapper(object[] args)
    /// </summary>
    private void EmitClearTimeoutWrapper(TypeBuilder runtimeType, EmittedRuntime runtime)
    {
        var timers = runtime.Timers;
        var method = runtimeType.DefineMethod(
            "ClearTimeoutWrapper",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.ObjectArray]
        );

        var il = method.GetILGenerator();

        var hasHandleLabel = il.DefineLabel();
        var callLabel = il.DefineLabel();

        // Extract handle from args[0]
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse_S, callLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble_S, callLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Call, timers.ClearTimeout);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(callLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, timers.ClearTimeout);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        runtime.BuiltInModules.Register("timers", "clearTimeout", method);
    }

    /// <summary>
    /// Emits: object SetIntervalWrapper(object[] args)
    /// </summary>
    private void EmitSetIntervalWrapper(TypeBuilder runtimeType, EmittedRuntime runtime)
    {
        var timers = runtime.Timers;
        var method = runtimeType.DefineMethod(
            "SetIntervalWrapper",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.ObjectArray]
        );

        var il = method.GetILGenerator();

        var callbackLocal = il.DeclareLocal(_types.Object);
        var delayLocal = il.DeclareLocal(_types.Double);
        var extraArgsLocal = il.DeclareLocal(_types.ObjectArray);

        var hasCallbackLabel = il.DefineLabel();
        var hasDelayLabel = il.DefineLabel();
        var callLabel = il.DefineLabel();
        var afterExtraArgsLabel = il.DefineLabel();
        var noExtraArgsLabel = il.DefineLabel();

        // Extract callback from args[0]
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse_S, hasCallbackLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble_S, hasCallbackLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, callbackLocal);
        il.Emit(OpCodes.Br_S, hasDelayLabel);

        il.MarkLabel(hasCallbackLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, callbackLocal);

        // Extract delay from args[1]
        il.MarkLabel(hasDelayLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse_S, callLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ble_S, callLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Call, _types.ConvertToDoubleFromObject);
        il.Emit(OpCodes.Stloc, delayLocal);

        // Extract extra args
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Ble_S, noExtraArgsLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, extraArgsLocal);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Ldloc, extraArgsLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, extraArgsLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Call, _types.ArrayCopy5);
        il.Emit(OpCodes.Br_S, afterExtraArgsLabel);

        il.MarkLabel(callLabel);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Stloc, delayLocal);

        il.MarkLabel(noExtraArgsLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, extraArgsLocal);

        il.MarkLabel(afterExtraArgsLabel);

        // Call SetInterval(callback, delay, extraArgs)
        il.Emit(OpCodes.Ldloc, callbackLocal);
        il.Emit(OpCodes.Ldloc, delayLocal);
        il.Emit(OpCodes.Ldloc, extraArgsLocal);
        il.Emit(OpCodes.Call, timers.SetInterval);
        il.Emit(OpCodes.Ret);

        runtime.BuiltInModules.Register("timers", "setInterval", method);
    }

    /// <summary>
    /// Emits: object ClearIntervalWrapper(object[] args)
    /// </summary>
    private void EmitClearIntervalWrapper(TypeBuilder runtimeType, EmittedRuntime runtime)
    {
        var timers = runtime.Timers;
        var method = runtimeType.DefineMethod(
            "ClearIntervalWrapper",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.ObjectArray]
        );

        var il = method.GetILGenerator();

        var callLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse_S, callLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble_S, callLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Call, timers.ClearInterval);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(callLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, timers.ClearInterval);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        runtime.BuiltInModules.Register("timers", "clearInterval", method);
    }

    /// <summary>
    /// Emits: object SetImmediateWrapper(object[] args)
    /// setImmediate is like setTimeout with 0 delay.
    /// </summary>
    private void EmitSetImmediateWrapper(TypeBuilder runtimeType, EmittedRuntime runtime)
    {
        var timers = runtime.Timers;
        var method = runtimeType.DefineMethod(
            "SetImmediateWrapper",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.ObjectArray]
        );

        var il = method.GetILGenerator();

        var callbackLocal = il.DeclareLocal(runtime.FunctionValues.Type);
        var extraArgsLocal = il.DeclareLocal(_types.ObjectArray);

        var hasCallbackLabel = il.DefineLabel();
        var afterExtraArgsLabel = il.DefineLabel();
        var noExtraArgsLabel = il.DefineLabel();

        // Extract callback from args[0]
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse_S, hasCallbackLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble_S, hasCallbackLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Isinst, runtime.FunctionValues.Type);
        il.Emit(OpCodes.Stloc, callbackLocal);

        // Extract extra args (args[1..]) - setImmediate has no delay parameter
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ble_S, noExtraArgsLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, extraArgsLocal);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldloc, extraArgsLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, extraArgsLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Call, _types.ArrayCopy5);
        il.Emit(OpCodes.Br_S, afterExtraArgsLabel);

        il.MarkLabel(hasCallbackLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, callbackLocal);

        il.MarkLabel(noExtraArgsLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, extraArgsLocal);

        il.MarkLabel(afterExtraArgsLabel);

        // Call SetTimeout(callback, 0, extraArgs) - setImmediate is setTimeout with 0 delay
        il.Emit(OpCodes.Ldloc, callbackLocal);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Ldloc, extraArgsLocal);
        il.Emit(OpCodes.Call, timers.SetTimeout);
        il.Emit(OpCodes.Ret);

        runtime.BuiltInModules.Register("timers", "setImmediate", method);
    }

    /// <summary>
    /// Emits: object ClearImmediateWrapper(object[] args)
    /// clearImmediate is the same as clearTimeout.
    /// </summary>
    private void EmitClearImmediateWrapper(TypeBuilder runtimeType, EmittedRuntime runtime)
    {
        var timers = runtime.Timers;
        var method = runtimeType.DefineMethod(
            "ClearImmediateWrapper",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.ObjectArray]
        );

        var il = method.GetILGenerator();

        var callLabel = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse_S, callLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ble_S, callLabel);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Call, timers.ClearTimeout);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(callLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, timers.ClearTimeout);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        runtime.BuiltInModules.Register("timers", "clearImmediate", method);
    }
}
