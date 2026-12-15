using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation.Emitters;

/// <summary>
/// Emitter strategy for string method calls and property access.
/// Handles all TypeScript string methods like charAt, substring, toUpperCase, etc.
/// </summary>
public sealed class StringEmitter : ITypeEmitterStrategy
{
    /// <summary>
    /// Attempts to emit IL for a method call on a string receiver.
    /// </summary>
    public bool TryEmitMethodCall(IEmitterContext emitter, Expr receiver, string methodName, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // Keep observable prototype lookup ahead of type-directed shortcuts.
        if (methodName is "indexOf" or "includes" or "slice" or "substring" or "charCodeAt"
            && ctx.RuntimeFeatures?.UsesStringPrototypeMutation != false)
        {
            EmitDynamicMethodCall(emitter, receiver, methodName, arguments);
            return true;
        }

        if (RequiresRuntimeStringReceiver(ctx.TypeMap, receiver)
            || (methodName is "replace" or "match") && ctx.RuntimeFeatures?.UsesStringPrototypeMutation != false)
        {
            emitter.EmitRuntimeStringReceiverCall(receiver, methodName, arguments);
            return true;
        }

        if (methodName is "indexOf" or "includes" or "slice" or "substring"
            && TryEmitPrimitiveStringIntrinsic(emitter, receiver, methodName, arguments))
            return true;

        // String protocol hooks receive the original receiver before ToString.
        // Preserve boxed String identity on the direct typed path too.
        if (methodName is "replace" or "replaceAll" or "match" or "matchAll" or "search" or "split")
        {
            emitter.EmitExpression(receiver);
            emitter.EmitBoxIfNeeded(receiver);
            switch (methodName)
            {
                case "replace":
                    if (!TryEmitStableRegExpReplace(emitter, receiver, arguments))
                        EmitReplace(emitter, arguments);
                    break;
                case "replaceAll": EmitReplaceAll(emitter, arguments); break;
                case "match": EmitMatch(emitter, arguments); break;
                case "matchAll": EmitMatchAll(emitter, arguments); break;
                case "search": EmitSearch(emitter, arguments); break;
                case "split": EmitSplit(emitter, arguments); break;
            }
            // Protocol helpers return an object, including arbitrary @@replace
            // results. Argument emission must not leave a native string proof.
            emitter.SetStackUnknown();
            return true;
        }

        // Emit the receiver. UnwrapStringReceiver handles primitive strings
        // (fast pass-through) AND Stage-4z19 boxed-primitive wrappers from
        // `new String(x)` — the type checker treats `s : String` for both
        // shapes, so this dispatch must accept either. Without the unwrap,
        // `(new String("hi")).charAt(0)` blew up at the Castclass. Falls back
        // to ToJsString for non-string non-wrapper receivers (matches
        // ECMA-262 22.1.3.* "Let S = ? ToString(O)" coercion).
        emitter.EmitExpression(receiver);
        emitter.EmitBoxIfNeeded(receiver);
        il.Emit(OpCodes.Call, ctx.Runtime!.BoxedPrimitives.UnwrapStringReceiver);

        switch (methodName)
        {
            case "charAt":
                EmitCharAt(emitter, arguments);
                return true;

            case "substring":
                EmitSubstring(emitter, arguments);
                return true;

            case "substr":
                EmitSubstr(emitter, arguments);
                return true;

            case "indexOf":
                EmitIndexOf(emitter, arguments);
                return true;

            case "toUpperCase":
                il.Emit(OpCodes.Callvirt, ctx.Types.GetMethodNoParams(ctx.Types.String, "ToUpper"));
                return true;

            case "toLowerCase":
                il.Emit(OpCodes.Callvirt, ctx.Types.GetMethodNoParams(ctx.Types.String, "ToLower"));
                return true;

            case "trim":
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Call, ctx.Runtime!.Strings.TrimInline);
                return true;

            case "split":
                EmitSplit(emitter, arguments);
                return true;

            case "match":
                EmitMatch(emitter, arguments);
                return true;

            case "matchAll":
                EmitMatchAll(emitter, arguments);
                return true;

            case "search":
                EmitSearch(emitter, arguments);
                return true;

            case "includes":
                EmitIncludes(emitter, arguments);
                return true;

            case "startsWith":
                EmitStartsWith(emitter, arguments);
                return true;

            case "endsWith":
                EmitEndsWith(emitter, arguments);
                return true;

            case "slice":
                EmitSlice(emitter, arguments);
                return true;

            case "repeat":
                EmitRepeat(emitter, arguments);
                return true;

            case "padStart":
                EmitPadStart(emitter, arguments);
                return true;

            case "padEnd":
                EmitPadEnd(emitter, arguments);
                return true;

            case "charCodeAt":
                EmitCharCodeAt(emitter, arguments);
                return true;

            case "codePointAt":
                EmitCodePointAt(emitter, arguments);
                return true;

            case "concat":
                EmitConcat(emitter, arguments);
                return true;

            case "lastIndexOf":
                EmitLastIndexOf(emitter, arguments);
                return true;

            case "trimStart":
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Call, ctx.Runtime!.Strings.TrimInline);
                return true;

            case "trimEnd":
                il.Emit(OpCodes.Ldc_I4_2);
                il.Emit(OpCodes.Call, ctx.Runtime!.Strings.TrimInline);
                return true;

            case "at":
                EmitAt(emitter, arguments);
                return true;

            case "isWellFormed":
                il.Emit(OpCodes.Call, ctx.Runtime!.Strings.IsWellFormed);
                il.Emit(OpCodes.Box, ctx.Types.Boolean);
                return true;

            case "toWellFormed":
                il.Emit(OpCodes.Call, ctx.Runtime!.Strings.ToWellFormed);
                return true;

            case "normalize":
                EmitNormalize(emitter, arguments);
                return true;

            case "localeCompare":
                EmitLocaleCompare(emitter, arguments);
                return true;

            default:
                return false;
        }
    }

    /// <summary>
    /// Attempts to emit IL for a property get on a string receiver.
    /// </summary>
    public bool TryEmitPropertyGet(IEmitterContext emitter, Expr receiver, string propertyName)
    {
        if (propertyName != "length")
            return false;

        var ctx = emitter.Context;
        var il = ctx.IL;

        // Emit the receiver and unwrap (see TryEmitMethodCall comment for
        // why Castclass is wrong once `new String` returns a wrapper).
        emitter.EmitExpression(receiver);
        emitter.EmitBoxIfNeeded(receiver);
        il.Emit(OpCodes.Call, ctx.Runtime!.BoxedPrimitives.UnwrapStringReceiver);

        // Get length and convert to double (TypeScript number)
        il.Emit(OpCodes.Call, ctx.Types.GetProperty(ctx.Types.String, "Length").GetGetMethod()!);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, ctx.Types.Double);

        return true;
    }

    /// <summary>
    /// Keeps a statically typed primitive string length as a native double. When
    /// the receiver is a stable slice/substring call, emits the corresponding
    /// bounds-only helper so the temporary result string never materializes.
    /// </summary>
    internal static bool TryEmitPrimitiveStringLengthGet(
        IEmitterContext emitter, Expr.Get get)
    {
        var ctx = emitter.Context;
        if (get.Optional
            || get.Name.Lexeme != "length"
            || ctx.TypeMap?.Get(get.Object) is not TypeSystem.TypeInfo.String
                and not TypeSystem.TypeInfo.StringLiteral)
            return false;

        if (TryEmitPrimitiveSliceLengthIntrinsic(emitter, get.Object))
            return true;

        emitter.EmitExpression(get.Object);
        emitter.EnsureBoxed();
        ctx.IL.Emit(OpCodes.Call, ctx.Runtime!.BoxedPrimitives.UnwrapStringReceiver);
        ctx.IL.Emit(OpCodes.Call,
            ctx.Types.GetProperty(ctx.Types.String, "Length").GetGetMethod()!);
        ctx.IL.Emit(OpCodes.Conv_R8);
        emitter.SetStackType(StackType.Double);
        return true;
    }

    private static bool TryEmitPrimitiveSliceLengthIntrinsic(
        IEmitterContext emitter, Expr expression)
    {
        if (expression is not Expr.Call
            {
                Optional: false,
                Callee: Expr.Get { Optional: false } methodGet,
                Arguments: var arguments
            })
            return false;

        string methodName = methodGet.Name.Lexeme;
        if (methodName is not ("slice" or "substring"))
            return false;

        Expr receiver = methodGet.Object;

        var ctx = emitter.Context;
        if (ctx.RuntimeFeatures?.UsesStringPrototypeMutation != false
            || !IsSideEffectFreePrimitiveString(receiver, ctx)
            || arguments.Count is 0 or > 2
            || arguments.Any(argument =>
                !IsSideEffectFreePrimitiveNumber(argument, ctx)))
            return false;

        emitter.EmitExpression(receiver);
        emitter.EmitConversionForParameter(receiver, ctx.Types.String);
        emitter.EmitExpressionAsDouble(arguments[0]);
        if (arguments.Count == 1)
        {
            ctx.IL.Emit(
                OpCodes.Call,
                methodName == "slice"
                    ? ctx.Runtime!.Strings.SliceFromLengthPrimitive
                    : ctx.Runtime!.Strings.SubstringFromLengthPrimitive);
        }
        else
        {
            emitter.EmitExpressionAsDouble(arguments[1]);
            if (methodName != "slice" || emitter is not ILEmitter ordinary ||
                !ordinary.TryEmitFixedSliceLength(receiver, arguments[0], arguments[1]))
            {
                ctx.IL.Emit(
                    OpCodes.Call,
                    methodName == "slice"
                        ? ctx.Runtime!.Strings.SliceLengthPrimitive
                        : ctx.Runtime!.Strings.SubstringLengthPrimitive);
            }
        }
        emitter.SetStackType(StackType.Double);
        return true;
    }

    /// <summary>
    /// Attempts to emit IL for a property set on a string receiver.
    /// Strings are immutable in TypeScript/JavaScript.
    /// </summary>
    public bool TryEmitPropertySet(IEmitterContext emitter, Expr receiver, string propertyName, Expr value)
    {
        return false;
    }

    #region String Method Implementations

    private static void EmitCharAt(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        il.Emit(OpCodes.Ldc_I4, arguments.Count);
        il.Emit(OpCodes.Newarr, ctx.Types.Object);
        for (int i = 0; i < arguments.Count; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            emitter.EmitExpression(arguments[i]);
            emitter.EmitBoxIfNeeded(arguments[i]);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.CharAt);
    }

    private static void EmitSubstring(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        il.Emit(OpCodes.Ldc_I4, arguments.Count);
        il.Emit(OpCodes.Newarr, ctx.Types.Object);
        for (int i = 0; i < arguments.Count; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            emitter.EmitExpression(arguments[i]);
            emitter.EmitBoxIfNeeded(arguments[i]);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.Substring);
    }

    private static void EmitSubstr(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        il.Emit(OpCodes.Ldc_I4, arguments.Count);
        il.Emit(OpCodes.Newarr, ctx.Types.Object);
        for (int i = 0; i < arguments.Count; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            emitter.EmitExpression(arguments[i]);
            emitter.EmitBoxIfNeeded(arguments[i]);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.Substr);
    }

    private static void EmitIndexOf(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
            // ECMA-262: argument coerced via ToString protocol — handles objects
            // with custom toString/valueOf and avoids InvalidCastException for
            // non-string args (e.g. `"abc".indexOf({toString: () => "b"})`).
            il.Emit(OpCodes.Call, ctx.Runtime!.StringCoercion.ToJsString);
        }
        else
        {
            // ECMA-262 §22.1.3.8: ToString(undefined) = "undefined".
            il.Emit(OpCodes.Ldstr, "undefined");
        }

        // JS: str.indexOf(search, fromIndex). With fromIndex, use the from-variant.
        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
            il.Emit(OpCodes.Call, ctx.Runtime!.Strings.IndexOfFrom);
        }
        else
        {
            il.Emit(OpCodes.Call, ctx.Runtime!.Strings.IndexOf);
        }
        il.Emit(OpCodes.Box, ctx.Types.Double);
    }

    private static void EmitReplace(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        }

        if (arguments.Count > 1)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        }

        // The helper performs @@replace dispatch before deciding whether the
        // original replacement is callable or needs ToString coercion.
        il.Emit(OpCodes.Call, ctx.Runtime!.RegExps.RequireImplementation().StringReplace);
    }

    internal static bool IsOrdinalRegExpPattern(string pattern) =>
        pattern.Length != 0 && pattern.AsSpan().IndexOfAny(@"^$\.*+?()[]{}|") < 0;

    private static bool TryEmitStableRegExpReplace(
        IEmitterContext emitter, Expr receiver, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        if (ctx.RuntimeFeatures?.UsesRegExpPrototypeMutation != false
            || arguments.Count != 2
            || arguments[0] is not Expr.RegexLiteral literal
            || literal.Flags.IndexOfAny(['u', 'v', 'y']) >= 0
            || ctx.Runtime?.RegexLiteralCache.Fields.ContainsKey(literal) != true
            || !IsSideEffectFreePrimitiveString(receiver, ctx)
            || !IsSideEffectFreePrimitiveString(arguments[1], ctx))
            return false;

        // Unwrap only after selecting the stable native path. Ordinary
        // protocol calls retain the receiver object for @@replace dispatch.
        ctx.IL.Emit(OpCodes.Call, ctx.Runtime.BoxedPrimitives.UnwrapStringReceiver);
        // With no metacharacters, flags other than g, or substitution tokens,
        // every match is an ordinal, non-overlapping occurrence of the pattern.
        if (literal.Flags == "g" && IsOrdinalRegExpPattern(literal.Pattern)
            && arguments[1] is Expr.Literal { Value: string replacement } && !replacement.Contains('$'))
        {
            ctx.IL.Emit(OpCodes.Ldstr, literal.Pattern);
            ctx.IL.Emit(OpCodes.Ldstr, replacement);
            ctx.IL.Emit(OpCodes.Callvirt, ctx.Types.GetMethod(ctx.Types.String, "Replace", ctx.Types.String, ctx.Types.String));
            emitter.SetStackType(StackType.String);
            return true;
        }

        var inputLocal = ctx.IL.DeclareLocal(ctx.Types.String);
        ctx.IL.Emit(OpCodes.Stloc, inputLocal);

        ctx.IL.Emit(OpCodes.Ldloc, inputLocal);
        emitter.EmitExpression(literal);
        emitter.EmitBoxIfNeeded(literal);
        ctx.IL.Emit(OpCodes.Castclass, ctx.Runtime.RegExps.RequireImplementation().Type);
        emitter.EmitExpression(arguments[1]);
        emitter.EmitConversionForParameter(arguments[1], ctx.Types.String);
        ctx.IL.Emit(literal.Flags.Contains('g') ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        ctx.IL.Emit(OpCodes.Call, ctx.Runtime.RegExps.RequireImplementation().StableStringReplace);
        emitter.SetStackType(StackType.String);
        return true;
    }

    private static bool IsSideEffectFreePrimitiveString(Expr expression, CompilationContext ctx)
        => IsSideEffectFreePrimitiveString(expression, ctx.TypeMap);

    private static bool IsSideEffectFreePrimitiveString(Expr expression, TypeSystem.TypeMap? typeMap)
    {
        if (RequiresRuntimeStringReceiver(typeMap, expression)) return false;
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

        return typeMap?.Get(expression) is TypeSystem.TypeInfo.String
            or TypeSystem.TypeInfo.StringLiteral;
    }

    internal static bool RequiresRuntimeStringReceiver(TypeSystem.TypeMap? map, Expr receiver)
    {
        var actual = ExpressionUnwrapper.Unwrap(receiver);
        return map is null || map.IsRawNumericResult(receiver) || map.IsUndefinedReachableReturn(receiver)
            || map.IsRawNumericResult(actual) || actual is Expr.New
            || map.Get(actual) is not (TypeSystem.TypeInfo.String or TypeSystem.TypeInfo.StringLiteral)
            || actual is Expr.Variable variable && (map.IsRawNumericStorage(variable.Name)
                || map.IsRawCallStorage(variable.Name) || map.IsAssertedAssignmentStorage(variable.Name));
    }

    internal static bool EmitsUnboxedCharCodeAt(
        TypeSystem.TypeMap? typeMap, Expr receiver, IReadOnlyList<Expr> arguments)
        => typeMap?.Get(receiver) is TypeSystem.TypeInfo.String
            && !RequiresRuntimeStringReceiver(typeMap, receiver)
            && arguments.Count <= 1
            && (arguments.Count == 0 || arguments[0] is not Expr.Spread);

    internal static bool EmitsUnboxedPrimitiveSearch(
        TypeSystem.TypeMap? typeMap, RuntimeFeatureSet? features, Expr receiver,
        string methodName, IReadOnlyList<Expr> arguments)
        => features?.UsesStringPrototypeMutation == false
            && methodName is "indexOf" or "includes"
            && IsSideEffectFreePrimitiveString(receiver, typeMap)
            && arguments.Count is 1 or 2
            && IsSideEffectFreePrimitiveString(arguments[0], typeMap)
            && (arguments.Count == 1 || IsSideEffectFreePrimitiveNumber(arguments[1], typeMap));

    private static bool TryEmitPrimitiveStringIntrinsic(
        IEmitterContext emitter,
        Expr receiver,
        string methodName,
        List<Expr> arguments)
    {
        var ctx = emitter.Context;
        if (!IsSideEffectFreePrimitiveString(receiver, ctx))
            return false;

        bool isSearch = methodName is "indexOf" or "includes";
        if (isSearch)
        {
            if (!EmitsUnboxedPrimitiveSearch(ctx.TypeMap, ctx.RuntimeFeatures,
                    receiver, methodName, arguments))
                return false;

            emitter.EmitExpression(receiver);
            emitter.EmitConversionForParameter(receiver, ctx.Types.String);
            emitter.EmitExpression(arguments[0]);
            emitter.EmitConversionForParameter(arguments[0], ctx.Types.String);
            if (arguments.Count == 2)
                emitter.EmitExpressionAsDouble(arguments[1]);
            else
                ctx.IL.Emit(OpCodes.Ldc_R8, 0.0);

            if (methodName == "indexOf")
            {
                ctx.IL.Emit(OpCodes.Call, ctx.Runtime!.Strings.IndexOfPrimitive);
                emitter.SetStackType(StackType.Double);
            }
            else
            {
                ctx.IL.Emit(OpCodes.Call, ctx.Runtime!.Strings.IncludesPrimitive);
                emitter.SetStackType(StackType.Boolean);
            }
            return true;
        }

        if (arguments.Count > 2
            || arguments.Any(argument =>
                !IsSideEffectFreePrimitiveNumber(argument, ctx)))
            return false;

        emitter.EmitExpression(receiver);
        emitter.EmitConversionForParameter(receiver, ctx.Types.String);
        if (arguments.Count > 0)
            emitter.EmitExpressionAsDouble(arguments[0]);
        else
            ctx.IL.Emit(OpCodes.Ldc_R8, 0.0);
        if (arguments.Count > 1)
            emitter.EmitExpressionAsDouble(arguments[1]);
        else
            ctx.IL.Emit(OpCodes.Ldc_R8, 0.0);
        ctx.IL.Emit(arguments.Count > 1 ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        ctx.IL.Emit(
            OpCodes.Call,
            methodName == "slice"
                ? ctx.Runtime!.Strings.SlicePrimitive
                : ctx.Runtime!.Strings.SubstringPrimitive);
        emitter.SetStackType(StackType.String);
        return true;
    }

    private static bool IsSideEffectFreePrimitiveNumber(
        Expr expression, CompilationContext ctx)
        => IsSideEffectFreePrimitiveNumber(expression, ctx.TypeMap);

    private static bool IsSideEffectFreePrimitiveNumber(
        Expr expression, TypeSystem.TypeMap? typeMap)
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

        bool sideEffectFree = expression is Expr.Variable
            or Expr.Literal { Value: double }
            || expression is Expr.Unary unary
                && IsSideEffectFreePrimitiveNumber(unary.Right, typeMap);
        return sideEffectFree
            && typeMap?.Get(expression) is TypeSystem.TypeInfo.Primitive
                { Type: TokenType.TYPE_NUMBER }
                or TypeSystem.TypeInfo.NumberLiteral;
    }

    private static void EmitDynamicMethodCall(
        IEmitterContext emitter,
        Expr receiver,
        string methodName,
        List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        emitter.EmitExpression(receiver);
        emitter.EmitBoxIfNeeded(receiver);
        var receiverLocal = emitter.SpillStackToObjectLocal();

        // GetValue precedes ArgumentListEvaluation for a method call.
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

    private static void EmitSplit(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
            // Don't cast - let runtime handle string or RegExp
        }
        else
        {
            // ECMA-262 22.1.3.21 step 4: missing separator is `undefined`,
            // not `""`. The helper's undefined-arm returns [str], so push
            // the $Undefined singleton.
            il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        }
        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.RegExps.RequireImplementation().StringSplitProto);
    }

    private static void EmitMatch(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldstr, "");
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.RegExps.RequireImplementation().StringMatch);
    }

    private static void EmitMatchAll(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldstr, "");
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.RegExps.RequireImplementation().StringMatchAll);
    }

    private static void EmitSearch(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldstr, "");
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.RegExps.RequireImplementation().StringSearch);
    }

    private static void EmitIncludes(IEmitterContext emitter, List<Expr> arguments)
    {
        EmitStringSearchCall(emitter, arguments, emitter.Context.Runtime!.Strings.Includes);
    }

    private static void EmitStartsWith(IEmitterContext emitter, List<Expr> arguments)
    {
        EmitStringSearchCall(emitter, arguments, emitter.Context.Runtime!.Strings.StartsWith);
    }

    private static void EmitEndsWith(IEmitterContext emitter, List<Expr> arguments)
    {
        EmitStringSearchCall(emitter, arguments, emitter.Context.Runtime!.Strings.EndsWith);
    }

    /// <summary>
    /// Emits a String.{includes,startsWith,endsWith} call. The helper signature
    /// is (string, object, object): self, searchString, position. The helper
    /// handles IsRegExp / ToJsString / ToInt32 internally and throws TypeError
    /// per spec when needed. Caller just boxes the args.
    /// </summary>
    private static void EmitStringSearchCall(IEmitterContext emitter, List<Expr> arguments, System.Reflection.MethodInfo helper)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;
        // Use the state-machine spill store so the receiver and earlier
        // arguments survive a later argument suspending MoveNext.
        var receiver = emitter.SpillStackToObjectLocal();

        // searchString (always supplied; default to "" if missing).
        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldstr, "");
        }
        var search = emitter.SpillStackToObjectLocal();

        // position (optional; helper treats null/undefined as default).
        if (arguments.Count > 1)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }
        var position = emitter.SpillStackToObjectLocal();

        il.Emit(OpCodes.Ldloc, receiver);
        il.Emit(OpCodes.Castclass, ctx.Types.String);
        il.Emit(OpCodes.Ldloc, search);
        il.Emit(OpCodes.Ldloc, position);
        il.Emit(OpCodes.Call, helper);
        il.Emit(OpCodes.Box, ctx.Types.Boolean);
    }

    private static void EmitSlice(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // StringSlice now takes (string, object[]) — argCount derived from
        // args.Length internally so the helper is borrowable via \$TSFunction.
        il.Emit(OpCodes.Ldc_I4, arguments.Count);
        il.Emit(OpCodes.Newarr, ctx.Types.Object);
        for (int i = 0; i < arguments.Count; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            emitter.EmitExpression(arguments[i]);
            emitter.EmitBoxIfNeeded(arguments[i]);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.Slice);
    }

    private static void EmitRepeat(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // StringRepeat now takes (string, object); helper does ToNumber
        // internally (throws TypeError on Symbol / BigInt per spec). undefined
        // → ToNumber returns NaN → 0 repetitions.
        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldnull);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.Repeat);
    }

    private static void EmitPadStart(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // StringPadStart now takes (string, object[]) — argCount derived from args.Length.
        il.Emit(OpCodes.Ldc_I4, arguments.Count);
        il.Emit(OpCodes.Newarr, ctx.Types.Object);
        for (int i = 0; i < arguments.Count; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            emitter.EmitExpression(arguments[i]);
            emitter.EmitBoxIfNeeded(arguments[i]);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.PadStart);
    }

    private static void EmitPadEnd(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // StringPadEnd now takes (string, object[]) — argCount derived from args.Length.
        il.Emit(OpCodes.Ldc_I4, arguments.Count);
        il.Emit(OpCodes.Newarr, ctx.Types.Object);
        for (int i = 0; i < arguments.Count; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            emitter.EmitExpression(arguments[i]);
            emitter.EmitBoxIfNeeded(arguments[i]);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.PadEnd);
    }

    private static void EmitCharCodeAt(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
            // Use ToNumber instead of raw Unbox_Any Double — non-double args
            // (bool, string, object) per ECMA-262 ToInteger.
            il.Emit(OpCodes.Call, ctx.Runtime!.NumericCoercion.ToNumber);
        }
        else
        {
            il.Emit(OpCodes.Ldc_R8, 0.0);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.CharCodeAt);
        il.Emit(OpCodes.Box, ctx.Types.Double);
    }

    private static void EmitCodePointAt(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.CodePointAt);
        // Result is already boxed (returns object: double or null)
    }

    private static void EmitConcat(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        il.Emit(OpCodes.Ldc_I4, arguments.Count);
        il.Emit(OpCodes.Newarr, ctx.Types.Object);
        for (int i = 0; i < arguments.Count; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            emitter.EmitExpression(arguments[i]);
            emitter.EmitBoxIfNeeded(arguments[i]);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.Concat);
    }

    private static void EmitLastIndexOf(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
            // ECMA-262: argument coerced via ToString protocol — handles objects
            // with custom toString/valueOf and avoids InvalidCastException for
            // non-string args (e.g. `"abc".indexOf({toString: () => "b"})`).
            il.Emit(OpCodes.Call, ctx.Runtime!.StringCoercion.ToJsString);
        }
        else
        {
            // ECMA-262 §22.1.3.9: ToString(undefined) = "undefined".
            il.Emit(OpCodes.Ldstr, "undefined");
        }

        // ECMA-262 22.1.3.10 step 5: ToIntegerOrInfinity(position) is performed
        // before the actual lastIndexOf scan, so a throwing toString/valueOf
        // on the position argument must propagate. Evaluate via $Runtime.ToNumber
        // (handles object/Symbol/etc.) and discard — current StringLastIndexOf
        // helper doesn't yet support an explicit fromIndex.
        if (arguments.Count >= 2)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
            il.Emit(OpCodes.Call, ctx.Runtime!.NumericCoercion.ToNumber);
            il.Emit(OpCodes.Pop);
        }

        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.LastIndexOf);
        il.Emit(OpCodes.Box, ctx.Types.Double);
    }

    private static void EmitReplaceAll(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        }

        if (arguments.Count > 1)
        {
            emitter.EmitExpression(arguments[1]);
            emitter.EmitBoxIfNeeded(arguments[1]);
        }
        else
        {
            il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.RegExps.RequireImplementation().StringReplaceAll);
    }

    private static void EmitAt(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
            il.Emit(OpCodes.Call, ctx.Runtime!.NumericCoercion.ToNumber);
        }
        else
        {
            il.Emit(OpCodes.Ldc_R8, 0.0);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.At);
    }

    private static void EmitNormalize(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        il.Emit(OpCodes.Ldc_I4, arguments.Count);
        il.Emit(OpCodes.Ldc_I4, arguments.Count);
        il.Emit(OpCodes.Newarr, ctx.Types.Object);
        for (int i = 0; i < arguments.Count; i++)
        {
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, i);
            emitter.EmitExpression(arguments[i]);
            emitter.EmitBoxIfNeeded(arguments[i]);
            il.Emit(OpCodes.Stelem_Ref);
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.Normalize);
    }

    private static void EmitLocaleCompare(IEmitterContext emitter, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        if (arguments.Count > 0)
        {
            emitter.EmitExpression(arguments[0]);
            emitter.EmitBoxIfNeeded(arguments[0]);
            // ECMA-262: argument coerced via ToString protocol — handles objects
            // with custom toString/valueOf and avoids InvalidCastException for
            // non-string args (e.g. `"abc".indexOf({toString: () => "b"})`).
            il.Emit(OpCodes.Call, ctx.Runtime!.StringCoercion.ToJsString);
        }
        else
        {
            // ECMA-262 22.1.3.10: missing arg is treated as undefined →
            // ToString(undefined) === "undefined". Pre-fix used "" which
            // diverged from `.localeCompare(undefined)` and `.localeCompare("undefined")`.
            il.Emit(OpCodes.Ldstr, "undefined");
        }
        il.Emit(OpCodes.Call, ctx.Runtime!.Strings.LocaleCompare);
        il.Emit(OpCodes.Box, ctx.Types.Double);
    }

    #endregion
}
