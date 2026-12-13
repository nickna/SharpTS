using System.Reflection.Emit;
using SharpTS.Parsing;
using static SharpTS.Compilation.Emitters.Modules.ModuleExport;

namespace SharpTS.Compilation.Emitters.Modules;

/// <summary>
/// Emits IL code for the Node.js 'worker_threads' module.
/// Handles Worker, MessageChannel, isMainThread, threadId, etc.
/// </summary>
public sealed class WorkerThreadsModuleEmitter : IBuiltInModuleEmitter
{
    public string ModuleName => "worker_threads";

    private static readonly ModuleExportCatalog _exports = new(
        "Worker", "MessageChannel", "MessagePort", "BroadcastChannel",
        Property("isMainThread"), Property("threadId"), Property("workerData"), Property("parentPort"),
        "receiveMessageOnPort", "getEnvironmentData", "setEnvironmentData",
        "markAsUntransferable");

    public IReadOnlyList<string> GetExportedMembers() => _exports.Names;
    public bool IsExportedProperty(string memberName) => _exports.IsProperty(memberName);

    public bool TryEmitMethodCall(IEmitterContext emitter, string methodName, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        return methodName switch
        {
            "receiveMessageOnPort" => EmitReceiveMessageOnPort(emitter, arguments),
            "getEnvironmentData" => EmitGetEnvironmentData(emitter, arguments),
            "setEnvironmentData" => EmitSetEnvironmentData(emitter, arguments),
            "markAsUntransferable" => EmitMarkAsUntransferable(emitter, arguments),
            _ => false
        };
    }

    public bool TryEmitPropertyGet(IEmitterContext emitter, string propertyName)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        return propertyName switch
        {
            "isMainThread" => EmitIsMainThread(emitter),
            "threadId" => EmitThreadId(emitter),
            "workerData" => EmitWorkerData(emitter),
            "parentPort" => EmitParentPort(emitter),
            "Worker" => EmitWorkerConstructor(emitter),
            "MessageChannel" => EmitMessageChannelConstructor(emitter),
            "MessagePort" => EmitMessagePortConstructor(emitter),
            "BroadcastChannel" => EmitBroadcastChannelConstructorRef(emitter),
            _ => false
        };
    }

    private static bool EmitBroadcastChannelConstructorRef(IEmitterContext emitter)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // Load the $BroadcastChannel Type so callers can recognize the constructor reference.
        // Actual `new BroadcastChannel(...)` is wired through TryEmitBuiltInConstructor.
        il.Emit(OpCodes.Ldtoken, ctx.Runtime!.RequireBroadcastChannel().Type);
        il.Emit(OpCodes.Call, ctx.Types.GetMethod(ctx.Types.Type, "GetTypeFromHandle", ctx.Types.RuntimeTypeHandle));
        return true;
    }

    private static bool EmitIsMainThread(IEmitterContext emitter)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        il.Emit(OpCodes.Call, ctx.Runtime!.Workers.IsMainThread);
        il.Emit(OpCodes.Box, ctx.Types.Boolean);
        return true;
    }

    private static bool EmitThreadId(IEmitterContext emitter)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        il.Emit(OpCodes.Call, ctx.Runtime!.Workers.ThreadId);
        il.Emit(OpCodes.Box, ctx.Types.Double);
        return true;
    }

    private static bool EmitWorkerData(IEmitterContext emitter)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // The host configures this realm's emitted $Runtime before invoking a compiled
        // worker entry point. Main-thread assemblies retain the default null value.
        il.Emit(OpCodes.Call, ctx.Runtime!.Workers.WorkerData);
        return true;
    }

    private static bool EmitParentPort(IEmitterContext emitter)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // Compiled worker realms receive a host-backed parentPort during bootstrap.
        // Main-thread assemblies are never configured and therefore return null.
        il.Emit(OpCodes.Call, ctx.Runtime!.Workers.ParentPort);
        return true;
    }

    private static bool EmitWorkerConstructor(IEmitterContext emitter)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // Load the Worker constructor as a callable
        // This is used for: const Worker = require('worker_threads').Worker
        // Then: new Worker(...)
        // We return a special marker that the new expression handler recognizes
        il.Emit(OpCodes.Ldtoken, ctx.Types.Object);
        il.Emit(OpCodes.Call, ctx.Types.GetMethod(ctx.Types.Type, "GetTypeFromHandle", ctx.Types.RuntimeTypeHandle));
        return true;
    }

    private static bool EmitMessageChannelConstructor(IEmitterContext emitter)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // Load the MessageChannel constructor type
        il.Emit(OpCodes.Ldtoken, ctx.Runtime!.MessageChannels.Type);
        il.Emit(OpCodes.Call, ctx.Types.GetMethod(ctx.Types.Type, "GetTypeFromHandle", ctx.Types.RuntimeTypeHandle));
        return true;
    }

    private static bool EmitMessagePortConstructor(IEmitterContext emitter)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // MessagePort cannot be constructed directly, return null
        il.Emit(OpCodes.Ldnull);
        return true;
    }

    private static bool EmitReceiveMessageOnPort(IEmitterContext emitter, List<Expr> arguments)
    {
        if (arguments.Count < 1) return false;

        var ctx = emitter.Context;
        var il = ctx.IL;

        emitter.EmitExpression(arguments[0]);
        emitter.EmitBoxIfNeeded(arguments[0]);
        il.Emit(OpCodes.Call, ctx.Runtime!.Workers.ReceiveMessageOnPort);
        return true;
    }

    private static bool EmitGetEnvironmentData(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // Reaching the C# WorkerEnvironmentData store needs SharpTS.dll co-located (#1000).
        ctx.Runtime!.Deployment.Require("worker_threads.getEnvironmentData");

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Workers.GetEnvironmentData);

        // Map absent (CLR null) to JS undefined — stored values are never null (a null/undefined
        // set deletes the key), so null here means "not present".
        var result = il.DeclareLocal(ctx.Types.Object);
        var notNull = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Brtrue, notNull);
        il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(notNull);
        il.Emit(OpCodes.Ldloc, result);
        il.MarkLabel(done);
        return true;
    }

    private static bool EmitSetEnvironmentData(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        ctx.Runtime!.Deployment.Require("worker_threads.setEnvironmentData");

        // key
        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }
        // value (absent → null, which deletes the key)
        if (arguments.Count > 1)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Workers.SetEnvironmentData);

        // setEnvironmentData returns undefined.
        il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        return true;
    }

    private static bool EmitMarkAsUntransferable(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // Reaching the C# StructuredClone registry needs SharpTS.dll co-located (#1002).
        ctx.Runtime!.Deployment.Require("worker_threads.markAsUntransferable");

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Workers.MarkAsUntransferable);

        // markAsUntransferable returns undefined.
        il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        return true;
    }
}
