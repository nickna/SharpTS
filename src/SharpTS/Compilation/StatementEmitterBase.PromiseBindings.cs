using System.Reflection.Emit;

namespace SharpTS.Compilation;

public abstract partial class StatementEmitterBase
{
    // Observe actual boxed promise values without awaiting or consuming the value.
    // Primitive locals retain their original stack representation and hot path.
    protected internal void EmitObservePublishedPromiseValue()
    {
        if (Ctx.Runtime?.Promise is not { } promise || StackType != StackType.Unknown)
            return;
        var done = IL.DefineLabel();
        if (Ctx.RuntimeFeatures?.UsesPromiseFieldCallback == true)
        {
            // A fulfilled task cannot acquire a rejection. The observer
            // would return immediately, so avoid the weak-table probe too.
            var check = IL.DefineLabel();
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Isinst, Ctx.Types.TaskOfObject);
            IL.Emit(OpCodes.Brfalse, check);
            IL.Emit(OpCodes.Dup);
            IL.Emit(OpCodes.Castclass, Ctx.Types.TaskOfObject);
            IL.Emit(OpCodes.Callvirt, Ctx.Types.GetPropertyGetter(Ctx.Types.TaskOfObject, "IsCompletedSuccessfully"));
            IL.Emit(OpCodes.Brtrue, done);
            IL.MarkLabel(check);
        }
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Call, promise.ShouldAutoAwaitPromiseMethod);
        IL.Emit(OpCodes.Brfalse, done);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Call, promise.ObserveDiscardedPromiseResult);
        IL.MarkLabel(done);
    }
}
