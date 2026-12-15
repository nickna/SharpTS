using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation.Emitters;

/// <summary>
/// Emitter strategy for RegExp method calls and property access.
/// Handles TypeScript RegExp methods (test, exec) and properties (source, flags, global, etc.).
/// </summary>
public sealed class RegExpEmitter : ITypeEmitterStrategy
{
    /// <summary>
    /// Attempts to emit IL for a method call on a RegExp receiver.
    /// </summary>
    public bool TryEmitMethodCall(IEmitterContext emitter, Expr receiver, string methodName, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // Bail before emitting the receiver for unknown methods — emitting
        // first and returning false would leave an orphaned stack value.
        if (methodName is not ("test" or "exec"))
            return false;

        if (methodName == "test" && IsStableIntrinsicTest(emitter, receiver, arguments))
        {
            // The receiver is the exact non-global/non-sticky literal node that
            // RegexLiteralHoistAnalyzer proved cannot escape. With the prototype
            // bindings also stable, call $RegExp.Test directly: its non-stateful
            // branch is Regex.IsMatch and returns a native IL bool.
            emitter.EmitExpression(receiver);
            emitter.EmitBoxIfNeeded(receiver);
            il.Emit(OpCodes.Castclass, ctx.Runtime!.RegExps.RequireImplementation().Type);
            // Only ordinary loop bodies have both repeated visits and initialized
            // locals scoped to this invocation. Keep evaluation inside the loop.
            var input = arguments.Count == 1 && emitter is ILEmitter &&
                ctx.CurrentLoop != null && ctx.CurrentMethod is MethodBuilder { InitLocals: true }
                ? il.DeclareLocal(ctx.Types.String) : null;
            EmitStableStringArgument(emitter, arguments, input);
            if (input != null)
                EmitLoopTest(ctx, input);
            else
                il.Emit(OpCodes.Callvirt, ctx.Runtime.RegExps.RequireImplementation().InstanceTest);
            emitter.SetStackType(StackType.Boolean);
            return true;
        }

        // Escaped/aliased receivers and every observable or ambiguous case use
        // ordinary property lookup. This preserves own/prototype method and
        // accessor overrides, then lets RegExp.prototype.test perform the full
        // RegExpExec operation (including a custom exec and strict lastIndex).
        EmitDynamicMethodCall(emitter, receiver, methodName, arguments);
        return true;
    }

    /// <summary>
    /// Attempts to emit IL for a property get on a RegExp receiver.
    /// </summary>
    public bool TryEmitPropertyGet(IEmitterContext emitter, Expr receiver, string propertyName)
        => TryEmitRegExpPropertyGet(emitter, receiver, propertyName);

    internal static bool TryEmitRegExpPropertyGet(IEmitterContext emitter, Expr receiver, string propertyName)
    {
        if (propertyName is not ("source" or "flags" or "global" or "ignoreCase" or "multiline"
            or "sticky" or "unicode" or "dotAll" or "hasIndices" or "unicodeSets" or "lastIndex"))
            return false;

        // Even a statically typed RegExp can shadow its prototype accessors.
        // A replacement getter can return any JS value, including undefined.
        emitter.EmitExpression(receiver);
        emitter.EmitBoxIfNeeded(receiver);
        emitter.IL.Emit(OpCodes.Ldstr, propertyName);
        emitter.IL.Emit(OpCodes.Call, emitter.Context.Runtime!.ObjectRead.Property);
        emitter.SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Attempts to emit IL for a property set on a RegExp receiver.
    /// RegExp writes use the generic descriptor-aware property path.
    /// </summary>
    public bool TryEmitPropertySet(IEmitterContext emitter, Expr receiver, string propertyName, Expr value)
    {
        return false;
    }

    #region Helper Methods

    private static bool IsStableIntrinsicTest(
        IEmitterContext emitter, Expr receiver, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        if (ctx.RuntimeFeatures?.UsesRegExpPrototypeMutation != false
            || receiver is not Expr.RegexLiteral literal
            || ctx.Runtime?.RegexLiteralCache.Fields.ContainsKey(literal) != true
            || arguments.Count > 1)
            return false;

        return arguments.Count == 0 || IsSideEffectFreeString(arguments[0], ctx);
    }

    private static bool IsSideEffectFreeString(Expr expression, CompilationContext ctx)
    {
        while (true)
        {
            switch (expression)
            {
                case Expr.Grouping grouping:
                    expression = grouping.Expression;
                    continue;
                case Expr.TypeAssertion assertion:
                    expression = assertion.Expression;
                    continue;
                case Expr.Satisfies satisfies:
                    expression = satisfies.Expression;
                    continue;
                case Expr.NonNullAssertion nonNull:
                    expression = nonNull.Expression;
                    continue;
            }

            break;
        }

        if (expression is not Expr.Variable and not Expr.Literal { Value: string })
            return false;

        return ctx.TypeMap?.Get(expression) is TypeSystem.TypeInfo.String
            or TypeSystem.TypeInfo.StringLiteral;
    }

    private static void EmitStableStringArgument(
        IEmitterContext emitter, List<Expr> arguments, LocalBuilder? input)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldstr, "undefined");
            return;
        }

        var argument = arguments[0];
        emitter.EmitExpression(argument);
        LocalBuilder? value = null;
        if (argument is not Expr.Literal { Value: string })
        {
            // A string annotation can hide CLR null or an arbitrary guest value.
            emitter.EmitBoxIfNeeded(argument);
            value = emitter.SpillStackToObjectLocal();
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Isinst, ctx.Types.String);
        }

        // Save the primitive string (or null) BEFORE any observable coercion.
        if (input != null)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Stloc, input);
        }
        if (value == null) return;

        var ready = il.DefineLabel();
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brtrue, ready);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Call, ctx.Runtime!.StringCoercion.ToJsString);
        il.MarkLabel(ready);
    }

    // The stable literal's non-stateful Test only calls Regex.IsMatch, with no
    // match record or lastIndex write to replay. Reuse a completed result only
    // for the identical immutable string. Null is the initial empty slot.
    private static void EmitLoopTest(CompilationContext ctx, LocalBuilder input)
    {
        var il = ctx.IL;
        var previous = il.DeclareLocal(ctx.Types.String);
        var result = il.DeclareLocal(ctx.Types.Boolean);
        var miss = il.DefineLabel();
        var done = il.DefineLabel();

        il.Emit(OpCodes.Ldloc, input);
        il.Emit(OpCodes.Brfalse, miss);
        il.Emit(OpCodes.Ldloc, input);
        il.Emit(OpCodes.Ldloc, previous);
        il.Emit(OpCodes.Bne_Un, miss);
        il.Emit(OpCodes.Pop); // argument
        il.Emit(OpCodes.Pop); // receiver
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Br, done);

        il.MarkLabel(miss);
        il.Emit(OpCodes.Callvirt, ctx.Runtime!.RegExps.RequireImplementation().InstanceTest);
        il.Emit(OpCodes.Ldloc, input);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Ldloc, input);
        il.Emit(OpCodes.Stloc, previous);
        il.MarkLabel(done);
    }

    private static void EmitDynamicMethodCall(
        IEmitterContext emitter, Expr receiver, string methodName, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        emitter.EmitExpression(receiver);
        emitter.EmitBoxIfNeeded(receiver);
        var receiverLocal = emitter.SpillStackToObjectLocal();

        // Property lookup precedes ArgumentListEvaluation.
        il.Emit(OpCodes.Ldloc, receiverLocal);
        il.Emit(OpCodes.Ldstr, methodName);
        il.Emit(OpCodes.Call, ctx.Runtime!.ObjectRead.Property);
        var functionLocal = emitter.SpillStackToObjectLocal();

        if (arguments.Any(argument => argument is Expr.Spread))
            emitter.EmitArgsArrayWithSpread(arguments);
        else
            emitter.EmitArgsArray(arguments);
        var argumentsLocal = emitter.SpillStackToObjectLocal();

        il.Emit(OpCodes.Ldloc, receiverLocal);
        il.Emit(OpCodes.Ldloc, functionLocal);
        il.Emit(OpCodes.Ldloc, argumentsLocal);
        il.Emit(OpCodes.Castclass, ctx.Types.ObjectArray);
        il.Emit(OpCodes.Call, ctx.Runtime.Invocation.Method);
        emitter.SetStackUnknown();
    }

    #endregion
}
