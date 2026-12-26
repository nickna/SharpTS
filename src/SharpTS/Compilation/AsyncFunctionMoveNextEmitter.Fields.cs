using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public abstract partial class AsyncFunctionMoveNextEmitter
{
    protected override void EmitDynamicPropertyReadFromStack(Expr.Get read)
    {
        var invalidated = Ctx.Runtime?.GuestOwnProperties?.InvalidatedFieldReads;
        if (Ctx.RuntimeFeatures is not { } features || Ctx.StaticDirectEvalStatements is { Count: > 0 } ||
            !features.PromiseFieldReads.TryGetValue(read, out var plan) ||
            (plan.RequiresGuard && invalidated == null) ||
            Ctx.TypeMap?.Get(read.Object) is not TypeInfo.Instance instance ||
            Ctx.TypeMapper.IsDynamicClassInstance(instance) ||
            instance.ResolvedClassType is not TypeInfo.Class cls ||
            !Ctx.Classes.TryGetValue(Ctx.ResolveClassName(instance, cls.Name), out var owner) ||
            owner.IsGenericType || Ctx.ClassRegistry is not { } registry ||
            registry.NativeOwnProperties?.ContainsOwner(owner) == true ||
            !registry.TryGetOwnGuestDataField(owner, read.Name.Lexeme, out var field) ||
            !ReferenceEquals(field.Source, plan.Source) || field.NativeType != Types.Object || field.NativeGetter == null ||
            registry.HasOwnGuestAccessorBarrier(owner, read.Name.Lexeme))
        {
            base.EmitDynamicPropertyReadFromStack(read);
            return;
        }

        // Load the current value on every visit, including after suspension.
        // Keep the original receiver for a failed guard (e.g. an early call
        // before initialization) so normal nullish/TDZ checks still apply.
        var saved = IL.DeclareLocal(Types.Object);
        var fallback = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Stloc, saved);
        if (plan.RequiresGuard)
        {
            IL.Emit(OpCodes.Volatile);
            IL.Emit(OpCodes.Ldsfld, invalidated!);
            IL.Emit(OpCodes.Brtrue, fallback);
        }
        IL.Emit(OpCodes.Ldloc, saved);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, saved);
        IL.Emit(OpCodes.Callvirt, Types.GetMethodNoParams(Types.Object, "GetType"));
        IL.Emit(OpCodes.Ldtoken, owner);
        IL.Emit(OpCodes.Call, Types.TypeGetTypeFromHandle);
        IL.Emit(OpCodes.Bne_Un, fallback);
        IL.Emit(OpCodes.Ldloc, saved);
        IL.Emit(OpCodes.Castclass, owner);
        IL.Emit(OpCodes.Callvirt, field.NativeGetter);
        if (plan.RequiresGuard)
        {
            // A constructor can expose 'this' before the initializer has run.
            // CLR null cannot distinguish an absent field from an assigned null.
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Brtrue, done);
            IL.Emit(OpCodes.Pop);
        }
        else IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(fallback);
        IL.Emit(OpCodes.Ldloc, saved);
        base.EmitDynamicPropertyReadFromStack(read);
        IL.MarkLabel(done);
    }
}
