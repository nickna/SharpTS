using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public abstract partial class ExpressionEmitterBase
{
    // Publish at the evaluation point, even if a later property overwrites
    // this one or the literal never finishes. Never walk the resulting object
    // or read its accessors. Nested literals handle their own children.
    protected void EmitBoxedLiteralValue(Expr value)
    {
        Ctx.FulfilledPromiseArguments = null;
        EmitExpression(value);
        // A direct Task.FromResult is already boxed and cannot reject.
        // A nested resolve or a user-defined method must not skip observation.
        if (value is Expr.Call call && ReferenceEquals(call.Arguments, Ctx.FulfilledPromiseArguments))
            return;

        // A const initializer already observed this exact reference. Do not
        // probe the rejection tables again for each copy of a pending task.
        bool alreadyObserved = value is Expr.Variable variable &&
            Ctx.RuntimeFeatures?.UsesWithEnvironment == false &&
            Ctx.TypeMap?.GetConstInitializer(variable.Name) != null;
        if (!alreadyObserved && value is not (Expr.Literal or Expr.ArrayLiteral or Expr.ObjectLiteral or Expr.ArrowFunction))
            EmitObservePublishedPromiseValue(skipFulfilled: true);
        EnsureBoxedArg(value);
    }

    protected LocalBuilder SpillLiteralValue(Expr value)
    {
        EmitBoxedLiteralValue(value);
        return _helpers.SpillStoreObject();
    }

    // Observe actual boxed promise values without awaiting or consuming the value.
    // Primitive locals retain their original stack representation and hot path.
    protected internal void EmitObservePublishedPromiseValue(bool skipFulfilled = false)
    {
        if (Ctx.Runtime?.Promise is not { } promise || StackType != StackType.Unknown)
            return;
        var done = IL.DefineLabel();
        if (skipFulfilled || Ctx.RuntimeFeatures?.UsesPromiseFieldCallback == true)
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
