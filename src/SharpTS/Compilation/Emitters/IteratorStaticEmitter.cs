using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation.Emitters;

/// <summary>
/// Emitter strategy for methods on the Iterator constructor.
/// </summary>
public sealed class IteratorStaticEmitter : IStaticTypeEmitterStrategy
{
    public bool TryEmitStaticCall(IEmitterContext emitter, string methodName, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        if (ctx.RuntimeFeatures?.UsesIteratorConstructorMutation == true)
            return false;
        var il = ctx.IL;

        switch (methodName)
        {
            case "zip":
            case "zipKeyed":
            case "concat":
                emitter.EmitArgsArrayWithSpread(arguments);
                var helpers = ctx.Runtime!.IteratorHelpers;
                var method = methodName switch
                {
                    "zip" => helpers.Zip,
                    "zipKeyed" => helpers.ZipKeyed,
                    _ => helpers.Concat
                };
                il.Emit(OpCodes.Call, method
                    ?? throw new InvalidOperationException($"Iterator.{methodName} was not enabled for this compilation."));
                return true;

            case "from":
                if (arguments.Count > 0)
                {
                    emitter.EmitExpression(arguments[0]);
                    emitter.EmitBoxIfNeeded(arguments[0]);
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                }
                il.Emit(OpCodes.Call, ctx.Runtime!.IteratorHelpers.From);
                return true;

            default:
                return false;
        }
    }

    public bool TryEmitStaticPropertyGet(IEmitterContext emitter, string propertyName)
    {
        if (!HasStaticProperty(propertyName)) return false;
        var ctx = emitter.Context;
        if (ctx.RuntimeFeatures?.UsesIteratorConstructorMutation == true)
            return false;
        ctx.IL.Emit(OpCodes.Ldtoken, ctx.Types.IEnumeratorOfObject);
        ctx.IL.Emit(OpCodes.Call, ctx.Types.TypeGetTypeFromHandle);
        ctx.IL.Emit(OpCodes.Ldstr, propertyName);
        ctx.IL.Emit(OpCodes.Call, ctx.Runtime!.BuiltInStatics.Lookup);
        return true;
    }

    public bool HasStaticProperty(string memberName) => memberName is "from" or "concat" or "zip" or "zipKeyed";
}
