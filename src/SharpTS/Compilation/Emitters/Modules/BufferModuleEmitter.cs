using System.Reflection.Emit;
using SharpTS.Parsing;
using static SharpTS.Compilation.Emitters.Modules.ModuleExport;

namespace SharpTS.Compilation.Emitters.Modules;

/// <summary>
/// Emits IL code for the Node.js 'buffer' module.
/// The main export is the Buffer constructor with static methods; the module also
/// exports the standalone helpers atob/btoa, isUtf8/isAscii, transcode, SlowBuffer
/// and the constants/kMaxLength/kStringMaxLength/INSPECT_MAX_BYTES values.
/// </summary>
/// <remarks>
/// The helper functions/properties route to pure-BCL $Runtime.BufferXxx methods.
/// </remarks>
public sealed class BufferModuleEmitter : IBuiltInModuleEmitter
{
    public string ModuleName => "buffer";

    private static readonly ModuleExportCatalog _exports = new(
        "Buffer",
        "atob", "btoa",
        "isUtf8", "isAscii",
        "transcode", "SlowBuffer",
        Property("constants"), Property("kMaxLength"), Property("kStringMaxLength"),
        Property("INSPECT_MAX_BYTES"));

    public IReadOnlyList<string> GetExportedMembers() => _exports.Names;
    public bool IsExportedProperty(string memberName) => _exports.IsProperty(memberName);

    public bool TryEmitMethodCall(IEmitterContext emitter, string methodName, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        switch (methodName)
        {
            case "atob":
            case "btoa":
                var buffer = ctx.Runtime!.RequireBuffer();
                emitter.EmitArgsArrayWithSpread(arguments);
                il.Emit(OpCodes.Call, methodName == "atob" ? buffer.Atob : buffer.Btoa);
                return true;
            case "isUtf8": return EmitUnary(emitter, arguments, ctx.Runtime!.RequireBuffer().IsUtf8);
            case "isAscii": return EmitUnary(emitter, arguments, ctx.Runtime!.RequireBuffer().IsAscii);
            case "SlowBuffer": return EmitUnary(emitter, arguments, ctx.Runtime!.RequireBuffer().SlowBuffer);
            case "transcode": return EmitTranscode(emitter, arguments);
            default: return false;
        }
    }

    public bool TryEmitPropertyGet(IEmitterContext emitter, string propertyName)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        switch (propertyName)
        {
            case "Buffer":
                NativeConstructorActivationLookup.EmitValue(ctx.Runtime!.NativeConstructorActivation, ctx.Types, il,
                    ctx.Runtime.RequireBuffer().Type, NativeConstructorValueProducerKind.BuiltInConstructor,
                    ctx.CurrentMethod, ctx.CurrentClassBuilder);
                return true;
            case "atob":
                il.Emit(OpCodes.Call, ctx.Runtime!.RequireBuffer().AtobValue);
                return true;
            case "btoa":
                il.Emit(OpCodes.Call, ctx.Runtime!.RequireBuffer().BtoaValue);
                return true;
            case "constants":
                il.Emit(OpCodes.Call, ctx.Runtime!.RequireBuffer().ModuleConstants);
                return true;
            case "kMaxLength":
                EmitDouble(il, ctx, 4294967296.0);
                return true;
            case "kStringMaxLength":
                EmitDouble(il, ctx, 536870888.0);
                return true;
            case "INSPECT_MAX_BYTES":
                EmitDouble(il, ctx, 50.0);
                return true;
            default:
                return false;
        }
    }

    private static void EmitDouble(ILGenerator il, CompilationContext ctx, double value)
    {
        il.Emit(OpCodes.Ldc_R8, value);
        il.Emit(OpCodes.Box, ctx.Types.Double);
    }

    /// <summary>Emits a 1-arg module function call routed to a $Runtime helper.</summary>
    private static bool EmitUnary(IEmitterContext emitter, List<Expr> arguments, MethodBuilder target)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldnull);
        }
        else
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        il.Emit(OpCodes.Call, target);
        return true;
    }

    private static bool EmitTranscode(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        for (int i = 0; i < 3; i++)
        {
            if (arguments.Count > i)
            {
                emitter.EmitExpression(arguments[i]);
                emitter.EmitBoxIfNeeded(arguments[i]);
            }
            else
            {
                il.Emit(OpCodes.Ldnull);
            }
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.RequireBuffer().Transcode);
        return true;
    }
}
