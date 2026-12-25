using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public abstract partial class AsyncFunctionMoveNextEmitter
{
    protected override void EmitDynamicPropertyRead(Expr.Get read)
    {
        if (Ctx.RuntimeFeatures is not { } features || Ctx.StaticDirectEvalStatements is { Count: > 0 } ||
            !features.PrivatePromiseFieldReads.TryGetValue(read, out var source) ||
            Ctx.TypeMap?.Get(read.Object) is not TypeInfo.Instance instance ||
            Ctx.TypeMapper.IsDynamicClassInstance(instance) ||
            instance.ResolvedClassType is not TypeInfo.Class cls ||
            !Ctx.Classes.TryGetValue(Ctx.ResolveClassName(instance, cls.Name), out var owner) ||
            owner.IsGenericType || Ctx.ClassRegistry is not { } registry ||
            registry.NativeOwnProperties?.ContainsOwner(owner) == true ||
            !registry.TryGetOwnGuestDataField(owner, read.Name.Lexeme, out var field) ||
            !ReferenceEquals(field.Source, source) || field.NativeType != Types.Object || field.NativeGetter == null ||
            registry.HasOwnGuestAccessorBarrier(owner, read.Name.Lexeme))
        {
            base.EmitDynamicPropertyRead(read);
            return;
        }

        // Load the current value on every visit, including after suspension.
        // Keep the original receiver for a failed guard (e.g. an early call
        // before initialization) so normal nullish/TDZ checks still apply.
        EmitExpression(read.Object);
        EnsureBoxed();
        var saved = IL.DeclareLocal(Types.Object);
        var fallback = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Stloc, saved);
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
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(fallback);
        IL.Emit(OpCodes.Ldloc, saved);
        EmitDynamicPropertyReadFromStack(read);
        IL.MarkLabel(done);
    }
}
