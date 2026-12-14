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
            EmitStableStringArgument(emitter, arguments);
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

    private static void EmitStableStringArgument(IEmitterContext emitter, List<Expr> arguments)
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
        if (argument is Expr.Literal { Value: string }) return;

        // A string annotation can hide CLR null or an arbitrary guest value.
        // Keep the actual string on the stack and use the prototype's ToString
        // protocol only on a miss, without evaluating the argument twice.
        emitter.EmitBoxIfNeeded(argument);
        var value = emitter.SpillStackToObjectLocal();
        var ready = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Isinst, ctx.Types.String);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brtrue, ready);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Call, ctx.Runtime!.StringCoercion.ToJsString);
        il.MarkLabel(ready);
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
