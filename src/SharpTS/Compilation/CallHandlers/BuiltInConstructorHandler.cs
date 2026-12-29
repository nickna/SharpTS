using System.Reflection.Emit;
using SharpTS.Compilation.Emitters;
using SharpTS.Diagnostics.Exceptions;
using SharpTS.Parsing;

namespace SharpTS.Compilation.CallHandlers;

/// <summary>
/// Handles built-in constructor-like function calls: Symbol(), BigInt(), Date(), Error(), etc.
/// Note: Date() without 'new' returns current date as string.
/// Note: Error() without 'new' still creates an error object (same as with 'new').
/// </summary>
public class BuiltInConstructorHandler : ICallHandler
{
    public int Priority => 60;

    public bool TryHandle(IEmitterContext emitter, Expr.Call call)
    {
        if (call.Callee is not Expr.Variable v)
            return false;
        if (v.Name.Lexeme == "Array" && (emitter.Context.RuntimeFeatures?.UsesArrayConstructorMutation == true ||
            emitter.HasVariable("Array") || emitter.Context.HasVisibleValueBinding("Array")))
            return false;

        return v.Name.Lexeme switch
        {
            "Symbol" => EmitSymbol(emitter, call),
            "BigInt" => EmitBigInt(emitter, call),
            "Date" => EmitDate(emitter, call),
            "Array" => EmitArray(emitter, call),
            "RegExp" => EmitRegExp(emitter, call),
            "Error" or "TypeError" or "RangeError" or "ReferenceError" or
            "SyntaxError" or "URIError" or "EvalError" or "AggregateError"
                when !emitter.HasVariable(v.Name.Lexeme) && !emitter.Context.HasVisibleValueBinding(v.Name.Lexeme) =>
                EmitError(emitter, call.Arguments, v.Name.Lexeme),
            _ => false
        };
    }

    private static bool EmitSymbol(IEmitterContext emitter, Expr.Call call)
    {
        var il = emitter.IL;
        var ctx = emitter.Context;

        if (call.Arguments.Count == 0)
        {
            // Symbol() with no description
            il.Emit(OpCodes.Ldnull);
        }
        else
        {
            // Symbol(description) - emit the description argument
            emitter.EmitExpression(call.Arguments[0]);
            emitter.EmitBoxIfNeeded(call.Arguments[0]);
            var description = il.DeclareLocal(ctx.Types.Object);
            var stringify = il.DefineLabel();
            var ready = il.DefineLabel();
            il.Emit(OpCodes.Stloc, description);
            il.Emit(OpCodes.Ldloc, description);
            il.Emit(OpCodes.Isinst, ctx.Runtime!.Sentinels.UndefinedType);
            il.Emit(OpCodes.Brfalse, stringify);
            // Explicit undefined is the same as an omitted description.
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Br, ready);
            il.MarkLabel(stringify);
            il.Emit(OpCodes.Ldloc, description);
            il.Emit(OpCodes.Call, ctx.Runtime!.StringCoercion.ToJsString);
            il.MarkLabel(ready);
        }
        // Create new $TSSymbol instance
        il.Emit(OpCodes.Newobj, ctx.Runtime!.Symbols.Constructor);
        return true;
    }

    private static bool EmitBigInt(IEmitterContext emitter, Expr.Call call)
    {
        var il = emitter.IL;
        var ctx = emitter.Context;

        if (call.Arguments.Count != 1)
            throw new CompileException("BigInt() requires exactly one argument.");

        emitter.EmitExpression(call.Arguments[0]);
        emitter.EmitBoxIfNeeded(call.Arguments[0]);
        il.Emit(OpCodes.Call, ctx.Runtime!.BigInt.RequireImplementation().Create);
        emitter.SetStackUnknown();
        return true;
    }

    private static bool EmitDate(IEmitterContext emitter, Expr.Call call)
    {
        var il = emitter.IL;
        var ctx = emitter.Context;

        // Date() without 'new' returns current date as string
        il.Emit(OpCodes.Call, ctx.Runtime!.Dates.RequireImplementation().CreateNoArgs);
        il.Emit(OpCodes.Call, ctx.Runtime!.Dates.RequireImplementation().ToStringMethod);
        return true;
    }

    /// <summary>
    /// Emits <c>Array(…)</c> called without <c>new</c> (issue #61). Per
    /// ECMAScript §23.1.1 the call form is identical to the construct form:
    /// <c>Array(3)</c> === <c>new Array(3)</c>. Route through the same
    /// <c>$Runtime.Constructor</c> helper as the <c>new</c> path.
    /// </summary>
    private static bool EmitArray(IEmitterContext emitter, Expr.Call call)
    {
        var il = emitter.IL;
        var ctx = emitter.Context;

        emitter.EmitArgsArrayWithSpread(call.Arguments);
        il.Emit(OpCodes.Call, ctx.Runtime!.ArrayOperations.Constructor);
        emitter.SetStackUnknown();
        return true;
    }

    /// <summary>
    /// Emits <c>RegExp(…)</c> called without <c>new</c>. Per ECMA-262 §22.2.4.1
    /// the call form is (for these purposes) identical to the construct form:
    /// <c>RegExp("a","g")</c> produces a RegExp object. Route through the same
    /// <c>RegExpFromArgs</c> helper as <c>new RegExp</c> (it handles the
    /// pattern-is-RegExp and undefined-argument coercions). Without this the
    /// call falls through to the generic value-call path and returns null, so a
    /// RegExp is never produced (e.g. test262 S15.10.7_A1_T2).
    /// </summary>
    private static bool EmitRegExp(IEmitterContext emitter, Expr.Call call)
    {
        var il = emitter.IL;
        var ctx = emitter.Context;
        var runtime = ctx.Runtime;
        if (runtime?.RegExps.Implementation == null)
            return false;

        var patternLocal = il.DeclareLocal(ctx.Types.Object);
        var flagsLocal = il.DeclareLocal(ctx.Types.Object);

        // pattern → patternLocal (the undefined sentinel when omitted; CLR
        // null is the distinct JavaScript null value and stringifies to "null")
        if (call.Arguments.Count >= 1)
        {
            emitter.EmitExpression(call.Arguments[0]);
            emitter.EmitBoxIfNeeded(call.Arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
        }
        il.Emit(OpCodes.Stloc, patternLocal);
        // flags → flagsLocal (undefined sentinel when omitted)
        if (call.Arguments.Count >= 2)
        {
            emitter.EmitExpression(call.Arguments[1]);
            emitter.EmitBoxIfNeeded(call.Arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
        }
        il.Emit(OpCodes.Stloc, flagsLocal);

        // ECMA-262 §22.2.4.1 step 1: the RegExp *call* form returns the SAME
        // object when flags is undefined AND IsRegExp(pattern) (pattern[Symbol.match]
        // truthy, or undefined on a RegExp) AND pattern.constructor is %RegExp%. `new RegExp(re)` copies
        // (separate path). test262 S15.10.3.1 + from-regexp-like-short-circuit;
        // the brand checks keep call_with_regexp_{not_same_constructor,match_falsy}
        // copying as required.
        var doFromArgs = il.DefineLabel();
        var done = il.DefineLabel();
        if (runtime.RegExps.Implementation != null)
        {
            var regExpType = runtime.RegExps.RequireImplementation().Type;
            var flagsUndefined = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, flagsLocal);
            il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
            il.Emit(OpCodes.Brtrue, flagsUndefined);
            // defined flags, null included → copy. IsRegExp still reads pattern[Symbol.match],
            // whose getter can throw; FromArguments reads it only on what is not a RegExp.
            il.Emit(OpCodes.Ldloc, patternLocal);
            il.Emit(OpCodes.Isinst, regExpType);
            il.Emit(OpCodes.Brfalse, doFromArgs);
            il.Emit(OpCodes.Ldloc, patternLocal);
            il.Emit(OpCodes.Ldsfld, runtime.Symbols.Match);
            il.Emit(OpCodes.Call, runtime.ObjectRead.Index);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Br, doFromArgs);
            il.MarkLabel(flagsUndefined);
            // pattern must be a non-null, non-string object
            il.Emit(OpCodes.Ldloc, patternLocal);
            il.Emit(OpCodes.Brfalse, doFromArgs);
            il.Emit(OpCodes.Ldloc, patternLocal);
            il.Emit(OpCodes.Isinst, ctx.Types.String);
            il.Emit(OpCodes.Brtrue, doFromArgs);
            // IsRegExp: an undefined pattern[Symbol.match] leaves the answer to the brand
            var matcherLocal = il.DeclareLocal(ctx.Types.Object);
            var matcherDefined = il.DefineLabel();
            var isRegExp = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, patternLocal);
            il.Emit(OpCodes.Ldsfld, runtime.Symbols.Match);
            il.Emit(OpCodes.Call, runtime.ObjectRead.Index);
            il.Emit(OpCodes.Stloc, matcherLocal);
            il.Emit(OpCodes.Ldloc, matcherLocal);
            il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
            il.Emit(OpCodes.Brfalse, matcherDefined);
            il.Emit(OpCodes.Ldloc, patternLocal);
            il.Emit(OpCodes.Isinst, regExpType);
            il.Emit(OpCodes.Brfalse, doFromArgs);
            il.Emit(OpCodes.Br, isRegExp);
            il.MarkLabel(matcherDefined);
            il.Emit(OpCodes.Ldloc, matcherLocal);
            il.Emit(OpCodes.Call, runtime.Booleans.IsTruthy);
            il.Emit(OpCodes.Brfalse, doFromArgs);
            il.MarkLabel(isRegExp);
            // pattern.constructor === %RegExp% (the $RegExp Type token)
            il.Emit(OpCodes.Ldloc, patternLocal);
            il.Emit(OpCodes.Ldstr, "constructor");
            il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
            il.Emit(OpCodes.Ldtoken, regExpType);
            il.Emit(OpCodes.Call, ctx.Types.GetMethod(ctx.Types.Type, "GetTypeFromHandle", ctx.Types.RuntimeTypeHandle));
            il.Emit(OpCodes.Bne_Un, doFromArgs);                     // constructor !== RegExp → copy
            // short-circuit: return pattern unchanged
            il.Emit(OpCodes.Ldloc, patternLocal);
            il.Emit(OpCodes.Br, done);
        }
        il.MarkLabel(doFromArgs);
        il.Emit(OpCodes.Ldloc, patternLocal);
        il.Emit(OpCodes.Ldloc, flagsLocal);
        il.Emit(OpCodes.Call, runtime.RegExps.RequireImplementation().FromArguments);
        il.MarkLabel(done);
        emitter.SetStackUnknown();
        return true;
    }

    // Calling an Error constructor and using new evaluate the same argument
    // list. Expand spreads before loading the name so suspension is stack-safe.
    internal static bool EmitError(IEmitterContext emitter, IReadOnlyList<Expr> arguments, string errorTypeName)
    {
        var il = emitter.IL;
        var ctx = emitter.Context;
        var values = il.DeclareLocal(ctx.Types.ObjectArray);
        emitter.EmitArgsArrayWithSpread(arguments);
        il.Emit(OpCodes.Stloc, values);
        il.Emit(OpCodes.Ldstr, errorTypeName);
        il.Emit(OpCodes.Ldloc, values);
        il.Emit(OpCodes.Call, ctx.Runtime!.Errors.CreateError);
        var createdError = il.DeclareLocal(ctx.Types.Object);
        il.Emit(OpCodes.Stloc, createdError);
        il.Emit(OpCodes.Ldloc, createdError);
        il.Emit(OpCodes.Castclass, ctx.Runtime.Errors.Type);
        il.Emit(OpCodes.Ldstr, ctx.CurrentMethod?.Name ?? "Main");
        il.Emit(OpCodes.Callvirt, ctx.Runtime.Errors.CapturedStackSetter);
        il.Emit(OpCodes.Ldloc, createdError);
        emitter.SetStackUnknown();
        return true;
    }
}
