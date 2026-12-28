using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation.Emitters;

/// <summary>
/// Emitter strategy for Promise static method calls.
/// Handles Promise.resolve(), Promise.reject(), Promise.all(), Promise.race(), Promise.allSettled(), Promise.any().
/// </summary>
public sealed class PromiseStaticEmitter : IStaticTypeEmitterStrategy
{
    /// <summary>
    /// Attempts to emit IL for a Promise static method call.
    /// Returns Task&lt;object?&gt; on the stack - does NOT synchronously await.
    /// </summary>
    public bool TryEmitStaticCall(IEmitterContext emitter, string methodName, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        switch (methodName)
        {
            case "resolve":
                // Promise.resolve(value?) - returns Task<object?> directly
                if (arguments.Count > 0)
                {
                    // The whole-program Promise.all proof established that
                    // this fresh promise and its private input array cannot be
                    // observed independently. Its producer is a promoted
                    // List<double>, so carry the unboxed fulfilled primitive
                    // directly instead of allocating a completed Task.
                    if (ctx.TypeMap?.IsStablePrimitivePromiseAllSeedValue(arguments[0]) == true)
                    {
                        emitter.EmitExpressionAsDouble(arguments[0]);
                        emitter.SetStackType(StackType.Double);
                        return true;
                    }

                    emitter.EmitExpression(arguments[0]);
                    emitter.EmitBoxIfNeeded(arguments[0]);

                    // A statically non-null primitive cannot be a thenable.
                    // Task.FromResult<object> creates a fresh Task for every
                    // non-null boxed value, preserving JavaScript Promise
                    // identity without the heavier TCS + dynamic `then` path.
                    if (IsFreshCompletedTaskSafe(ctx.TypeMap?.Get(arguments[0])))
                    {
                        il.Emit(OpCodes.Call, EmitGenerics.MakeGenericMethod(
                            typeof(Task).GetMethod("FromResult")!, typeof(object)));
                        ctx.FulfilledPromiseArguments = arguments;
                        return true;
                    }
                }
                else
                {
                    il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
                }
                il.Emit(OpCodes.Call, ctx.Runtime!.RequirePromise().Resolve);
                return true;

            case "reject":
                // Promise.reject(reason) - returns Task<object?> directly
                if (arguments.Count > 0)
                {
                    emitter.EmitExpression(arguments[0]);
                    emitter.EmitBoxIfNeeded(arguments[0]);
                }
                else
                {
                    il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
                }
                il.Emit(OpCodes.Call, ctx.Runtime!.RequirePromise().Reject);
                return true;

            case "all":
                // Promise.all(iterable) - returns Task<object?> directly
                bool primitive = arguments.Count > 0
                    && ctx.TypeMap?.IsStablePrimitivePromiseAllIterable(arguments[0]) == true;
                if (arguments.Count > 0)
                {
                    emitter.EmitExpression(arguments[0]);
                    emitter.EmitBoxIfNeeded(arguments[0]);
                    if (primitive && !ctx.TypeMap!.CanTransferPromiseAllInput(arguments[0]))
                    {
                        // The input is private but still live. Snapshot it before
                        // settlement so later pushes cannot change this result.
                        il.Emit(OpCodes.Castclass, ctx.Types.ListOfDouble);
                        il.Emit(OpCodes.Newobj, typeof(List<double>).GetConstructor([typeof(IEnumerable<double>)])!);
                    }
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                }
                EmitBasePromiseConstructor(ctx);
                il.Emit(OpCodes.Ldnull); // no materialized capability on intrinsic Promise.all
                il.Emit(OpCodes.Call, primitive
                    ? ctx.Runtime!.RequirePromise().AllPrimitive
                    : ctx.Runtime!.RequirePromise().All);
                return true;

            case "allKeyed":
                EmitSingleArgument(emitter, arguments);
                il.Emit(OpCodes.Call, ctx.Runtime!.RequirePromise().AllKeyed);
                return true;

            case "race":
                // Route through NewPromiseCapability even for the intrinsic
                // constructor. Promise.race passes that exact capability's
                // resolve/reject functions to every nextPromise.then, which is
                // observable and supplies the self-resolution guard.
                EmitBasePromiseConstructor(ctx);
                if (arguments.Count > 0)
                {
                    emitter.EmitExpression(arguments[0]);
                    emitter.EmitBoxIfNeeded(arguments[0]);
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                }
                il.Emit(OpCodes.Call, ctx.Runtime!.RequirePromise().RaceStatic);
                return true;

            case "allSettled":
                // Promise.allSettled(iterable) - returns Task<object?> directly
                if (arguments.Count > 0)
                {
                    emitter.EmitExpression(arguments[0]);
                    emitter.EmitBoxIfNeeded(arguments[0]);
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                }
                EmitBasePromiseConstructor(ctx);
                il.Emit(OpCodes.Call, ctx.Runtime!.RequirePromise().AllSettled);
                return true;

            case "allSettledKeyed":
                EmitSingleArgument(emitter, arguments);
                il.Emit(OpCodes.Call, ctx.Runtime!.RequirePromise().AllSettledKeyed);
                return true;

            case "any":
                // Promise.any(iterable) - returns Task<object?> directly
                if (arguments.Count > 0)
                {
                    emitter.EmitExpression(arguments[0]);
                    emitter.EmitBoxIfNeeded(arguments[0]);
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                }
                EmitBasePromiseConstructor(ctx);
                il.Emit(OpCodes.Ldnull); // no custom capability on intrinsic Promise.any
                il.Emit(OpCodes.Call, ctx.Runtime!.RequirePromise().Any);
                return true;

            case "withResolvers":
                // Promise.withResolvers() - returns Task<object?> wrapping {promise, resolve, reject}
                il.Emit(OpCodes.Call, ctx.Runtime!.RequirePromise().WithResolvers);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Promise has no static properties.
    /// </summary>
    public bool TryEmitStaticPropertyGet(IEmitterContext emitter, string propertyName)
    {
        var ctx = emitter.Context;
        var runtime = ctx.Runtime!;
        // Stage 4y: Promise.* statics as values for `let r = Promise.resolve;
        // r(42).then(...)` patterns + test262 isConstructor harness.
        // ECMA-262 §27.2.5.1: value-form Promise.resolve/reject route through
        // wrappers that validate `this` is Object before delegating. Direct
        // syntactic dispatch (`Promise.resolve(x)`) skips the check (since
        // `Promise` is always an Object).
        MethodInfo? method = propertyName switch
        {
            "resolve"        => runtime.RequirePromise().ResolveStatic,
            "reject"         => runtime.RequirePromise().RejectStatic,
            "all"            => runtime.RequirePromise().AllStatic,
            "allKeyed"       => runtime.RequirePromise().AllKeyedStatic,
            "race"           => runtime.RequirePromise().RaceStatic,
            "allSettled"     => runtime.RequirePromise().AllSettledStatic,
            "allSettledKeyed" => runtime.RequirePromise().AllSettledKeyedStatic,
            "any"            => runtime.RequirePromise().AnyStatic,
            "withResolvers"  => runtime.RequirePromise().WithResolversStatic,
            _ => null
        };
        if (method == null) return false;

        // ECMA-262 §17 built-in `name` + spec `length`. resolve/reject/all/race/
        // allSettled/any take one arg; withResolvers takes none.
        int specLength = propertyName == "withResolvers" ? 0 : 1;
        var il = ctx.IL;
        ctx.Types.EmitLoadMethodInfo(il, method);
        il.Emit(OpCodes.Ldstr, propertyName);
        il.Emit(OpCodes.Ldc_I4, specLength);
        il.Emit(OpCodes.Call, runtime.FunctionConstruction.GetOrCreate);
        return true;
    }

    public bool HasStaticProperty(string memberName) =>
        memberName is "resolve" or "reject" or "all" or "race"
            or "allKeyed" or "allSettled" or "allSettledKeyed"
            or "any" or "withResolvers";

    private static void EmitSingleArgument(IEmitterContext emitter, List<Expr> arguments)
    {
        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            emitter.Context.IL.Emit(OpCodes.Ldnull);
        }
    }

    private static void EmitBasePromiseConstructor(CompilationContext ctx)
    {
        ctx.IL.Emit(OpCodes.Ldtoken, ctx.Types.TaskOfObject);
        ctx.IL.Emit(OpCodes.Call,
            ctx.Types.GetMethod(ctx.Types.Type, "GetTypeFromHandle", ctx.Types.RuntimeTypeHandle));
    }

    private static bool IsFreshCompletedTaskSafe(TypeSystem.TypeInfo? type) => type is
        TypeSystem.TypeInfo.Primitive
        {
            Type: TokenType.TYPE_NUMBER or TokenType.TYPE_BOOLEAN
        }
        or TypeSystem.TypeInfo.NumberLiteral
        or TypeSystem.TypeInfo.BooleanLiteral
        or TypeSystem.TypeInfo.String
        or TypeSystem.TypeInfo.StringLiteral;
}
