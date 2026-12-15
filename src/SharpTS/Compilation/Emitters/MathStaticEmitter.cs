using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation.Emitters;

/// <summary>
/// Emitter strategy for Math static method calls and property access.
/// Handles Math.random(), Math.min(), Math.max(), Math.round(), etc. and Math.PI, Math.E.
/// </summary>
public sealed class MathStaticEmitter : IStaticTypeEmitterStrategy
{
    /// <summary>
    /// Attempts to emit IL for a Math static method call.
    /// </summary>
    public bool TryEmitStaticCall(IEmitterContext emitter, string methodName, List<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // Reject non-Math members before emitting any arguments. The generic
        // call emitter must handle inherited/user properties such as
        // Math.hasOwnProperty("x"). Previously this method converted and left
        // every argument on the IL stack before eventually returning false,
        // so the fallback emitted the call a second time and produced invalid
        // IL at runtime.
        if (methodName is not (
            "random" or "min" or "max" or "sumPrecise" or "hypot" or
            "round" or "sign" or "abs" or "floor" or "ceil" or "sqrt" or
            "sin" or "cos" or "tan" or "log" or "exp" or "trunc" or "pow" or
            "asin" or "acos" or "atan" or "atan2" or "sinh" or "cosh" or
            "tanh" or "asinh" or "acosh" or "atanh" or "cbrt" or "log10" or
            "log2" or "log1p" or "expm1" or "fround" or "f16round" or
            "clz32" or "imul"))
        {
            return false;
        }

        if (methodName == "random")
        {
            emitter.EmitArgsArrayWithSpread(arguments);
            il.Emit(OpCodes.Pop);
            il.Emit(OpCodes.Call, ctx.Runtime!.Math.Random);
            il.Emit(OpCodes.Box, ctx.Types.Double);
            return true;
        }

        // Handle variadic min/max (JavaScript allows any number of arguments)
        if (methodName is "min" or "max")
        {
            // A replaced Math binding/property must be obtained and invoked as
            // an ordinary live property. Returning false leaves that work to
            // the generic call emitter.
            if (ctx.RuntimeFeatures?.UsesMathMutation != false)
                return false;

            if (EmitsUnboxedMinMax(emitter, methodName, arguments))
            {
                if (arguments is [Expr.Spread spread])
                    EmitSpreadMinMax(emitter, methodName, spread);
                else
                    EmitUnboxedFixedArityMinMax(emitter, methodName, arguments);
                return true;
            }

            emitter.EmitArgsArrayWithSpread(arguments);
            il.Emit(OpCodes.Call, methodName == "min"
                ? ctx.Runtime!.Math.MinAdapter
                : ctx.Runtime!.Math.MaxAdapter);
            return true;
        }

        // Math.sumPrecise(iterable) — ECMA-262 21.3.2.31. Iterates the input,
        // throws TypeError on non-Number elements (incl. BigInt), and returns
        // the precise sum. Unlike other Math.* methods, the arg is an iterable
        // not a number, so it bypasses the ToNumber-coercion loop below.
        if (methodName == "sumPrecise")
        {
            emitter.EmitArgsArrayWithSpread(arguments);
            var values = il.DeclareLocal(ctx.Types.ObjectArray);
            il.Emit(OpCodes.Stloc, values);
            EmitExpandedArgument(emitter, values, 0);
            il.Emit(OpCodes.Call, ctx.Runtime!.Math.SumPrecise);
            return true;
        }

        // Variadic hypot with spread args (\`Math.hypot(...arr)\`) has a runtime-
        // unknown count, so the inline local-stash path below can't expand it.
        // Route to the \`object[]\`-taking adapter with a spread-expanded args
        // array (it applies ToNumber + the Infinity-first / NaN-propagating
        // sqrt(Σx²)). Must run BEFORE the general ToNumber loop, which would
        // otherwise emit ToNumber(array) → NaN for the spread element (#951).
        if (methodName == "hypot" && arguments.Any(a => a is Expr.Spread))
        {
            emitter.EmitArgsArrayWithSpread(arguments);
            il.Emit(OpCodes.Call, ctx.Runtime!.Math.HypotAdapter);
            return true;
        }

        // Fixed-arity Math methods coerce only their required arguments; all
        // supplied expressions are evaluated, but surplus values are ignored.
        // Pre-fix EmitExpressionAsDouble used Convert.ToDouble(object) which
        // threw InvalidCastException on $Undefined.Instance. Routing through
        // $Runtime.ToNumber gives spec semantics for all primitives.
        // Evaluate before loading numeric operands: nested calls can open a
        // resumed-generator exception guard even without containing await/yield.
        emitter.EmitArgsArrayWithSpread(arguments);
        var argumentValues = il.DeclareLocal(ctx.Types.ObjectArray);
        il.Emit(OpCodes.Stloc, argumentValues);
        int parameterCount = methodName switch
        {
            "hypot" => arguments.Count,
            "pow" or "atan2" or "imul" => 2,
            _ => 1
        };
        for (int index = 0; index < parameterCount; index++)
        {
            EmitExpandedArgument(emitter, argumentValues, index);
            il.Emit(OpCodes.Call, ctx.Runtime!.NumericCoercion.ToNumber);
        }

        if (methodName == "round")
        {
            il.Emit(OpCodes.Box, ctx.Types.Double);
            il.Emit(OpCodes.Call, ctx.Runtime!.Math.RoundAdapter);
            return true;
        }

        if (methodName == "sign")
        {
            // System.Math.Sign throws ArithmeticException on NaN; spec says
            // Math.sign(NaN) === NaN. Math.sign(±0) must preserve sign per
            // ECMA-262 21.3.2.30: Math.sign(-0) = -0, Math.sign(+0) = +0.
            // Math.Sign(-0.0) returns 0 (loses sign), so short-circuit on zero.
            var argLocal = il.DeclareLocal(ctx.Types.Double);
            il.Emit(OpCodes.Stloc, argLocal);
            var notNaN = il.DefineLabel();
            var notZero = il.DefineLabel();
            var done = il.DefineLabel();
            // NaN check
            il.Emit(OpCodes.Ldloc, argLocal);
            il.Emit(OpCodes.Call, ctx.Types.GetMethod(ctx.Types.Double, "IsNaN", ctx.Types.Double));
            il.Emit(OpCodes.Brfalse, notNaN);
            il.Emit(OpCodes.Ldc_R8, double.NaN);
            il.Emit(OpCodes.Br, done);
            il.MarkLabel(notNaN);
            // Zero check (preserves -0/+0 sign): if (x == 0) return x.
            il.Emit(OpCodes.Ldloc, argLocal);
            il.Emit(OpCodes.Ldc_R8, 0.0);
            il.Emit(OpCodes.Bne_Un, notZero);
            il.Emit(OpCodes.Ldloc, argLocal);
            il.Emit(OpCodes.Br, done);
            il.MarkLabel(notZero);
            il.Emit(OpCodes.Ldloc, argLocal);
            il.Emit(OpCodes.Call, ctx.Types.GetMethod(ctx.Types.Math, "Sign", ctx.Types.Double));
            il.Emit(OpCodes.Conv_R8);
            il.MarkLabel(done);
            il.Emit(OpCodes.Box, ctx.Types.Double);
            return true;
        }

        if (methodName is "pow" or "log1p" or "expm1")
        {
            if (methodName == "pow")
                EmitPow(il, ctx.Types);
            else
                EmitLog1pOrExpm1(il, ctx.Types, log1p: methodName == "log1p");
            il.Emit(OpCodes.Box, ctx.Types.Double);
            return true;
        }

        MethodInfo? mathMethod = methodName switch
        {
            "abs" => ctx.Types.GetMethod(ctx.Types.Math, "Abs", ctx.Types.Double),
            "floor" => ctx.Types.GetMethod(ctx.Types.Math, "Floor", ctx.Types.Double),
            "ceil" => ctx.Types.GetMethod(ctx.Types.Math, "Ceiling", ctx.Types.Double),
            "sqrt" => ctx.Types.GetMethod(ctx.Types.Math, "Sqrt", ctx.Types.Double),
            "sin" => ctx.Types.GetMethod(ctx.Types.Math, "Sin", ctx.Types.Double),
            "cos" => ctx.Types.GetMethod(ctx.Types.Math, "Cos", ctx.Types.Double),
            "tan" => ctx.Types.GetMethod(ctx.Types.Math, "Tan", ctx.Types.Double),
            "log" => ctx.Types.GetMethod(ctx.Types.Math, "Log", ctx.Types.Double),
            "exp" => ctx.Types.GetMethod(ctx.Types.Math, "Exp", ctx.Types.Double),
            "trunc" => ctx.Types.GetMethod(ctx.Types.Math, "Truncate", ctx.Types.Double),
            // Inverse trig + hyperbolic — direct .NET Math equivalents.
            "asin" => ctx.Types.GetMethod(ctx.Types.Math, "Asin", ctx.Types.Double),
            "acos" => ctx.Types.GetMethod(ctx.Types.Math, "Acos", ctx.Types.Double),
            "atan" => ctx.Types.GetMethod(ctx.Types.Math, "Atan", ctx.Types.Double),
            "atan2" => ctx.Types.GetMethod(ctx.Types.Math, "Atan2", ctx.Types.Double, ctx.Types.Double),
            "sinh" => ctx.Types.GetMethod(ctx.Types.Math, "Sinh", ctx.Types.Double),
            "cosh" => ctx.Types.GetMethod(ctx.Types.Math, "Cosh", ctx.Types.Double),
            "tanh" => ctx.Types.GetMethod(ctx.Types.Math, "Tanh", ctx.Types.Double),
            "asinh" => ctx.Types.GetMethod(ctx.Types.Math, "Asinh", ctx.Types.Double),
            "acosh" => ctx.Types.GetMethod(ctx.Types.Math, "Acosh", ctx.Types.Double),
            "atanh" => ctx.Types.GetMethod(ctx.Types.Math, "Atanh", ctx.Types.Double),
            "cbrt" => ctx.Types.GetMethod(ctx.Types.Math, "Cbrt", ctx.Types.Double),
            "log10" => ctx.Types.GetMethod(ctx.Types.Math, "Log10", ctx.Types.Double),
            "log2" => ctx.Types.GetMethod(ctx.Types.Math, "Log2", ctx.Types.Double),
            _ => null
        };

        if (mathMethod != null)
        {
            il.Emit(OpCodes.Call, mathMethod);
            il.Emit(OpCodes.Box, ctx.Types.Double);
            return true;
        }

        // Math.hypot(...args) — sqrt(sum(a_i^2)) per spec.
        // ECMA-262 21.3.2.16: Infinity check fires BEFORE NaN check, so
        // Math.hypot(NaN, Infinity) returns Infinity (not NaN). Stack on
        // entry: [arg0, arg1, ..., argN-1] (each a double).
        if (methodName == "hypot")
        {
            if (arguments.Count == 0)
            {
                il.Emit(OpCodes.Ldc_R8, 0.0);
                il.Emit(OpCodes.Box, ctx.Types.Double);
                return true;
            }
            // Stash all args into locals; deepest arg on bottom of stack → pop reversed.
            var argLocals = new LocalBuilder[arguments.Count];
            for (int i = arguments.Count - 1; i >= 0; i--)
            {
                argLocals[i] = il.DeclareLocal(ctx.Types.Double);
                il.Emit(OpCodes.Stloc, argLocals[i]);
            }
            // First pass: any infinity → return +Infinity.
            // Use Math.Abs(x) > 0 to detect both +∞ and -∞ via comparison with double.MaxValue.
            // Simpler: check IsInfinity directly per arg.
            var endLabel = il.DefineLabel();
            var notInfLabel = il.DefineLabel();
            for (int i = 0; i < arguments.Count; i++)
            {
                il.Emit(OpCodes.Ldloc, argLocals[i]);
                il.Emit(OpCodes.Call, ctx.Types.GetMethod(ctx.Types.Double, "IsInfinity", ctx.Types.Double));
                var notThisInfLabel = il.DefineLabel();
                il.Emit(OpCodes.Brfalse, notThisInfLabel);
                il.Emit(OpCodes.Ldc_R8, double.PositiveInfinity);
                il.Emit(OpCodes.Br, endLabel);
                il.MarkLabel(notThisInfLabel);
            }
            // No arg was Infinity. Compute sum-of-squares: Math.Sqrt(NaN) = NaN
            // automatically propagates if any arg is NaN.
            il.Emit(OpCodes.Ldloc, argLocals[0]);
            il.Emit(OpCodes.Ldloc, argLocals[0]);
            il.Emit(OpCodes.Mul);
            for (int i = 1; i < arguments.Count; i++)
            {
                il.Emit(OpCodes.Ldloc, argLocals[i]);
                il.Emit(OpCodes.Ldloc, argLocals[i]);
                il.Emit(OpCodes.Mul);
                il.Emit(OpCodes.Add);
            }
            il.Emit(OpCodes.Call, ctx.Types.GetMethod(ctx.Types.Math, "Sqrt", ctx.Types.Double));
            il.MarkLabel(endLabel);
            il.Emit(OpCodes.Box, ctx.Types.Double);
            return true;
        }

        // Math.fround(x) — round to nearest float32 then back to double.
        if (methodName == "fround")
        {
            il.Emit(OpCodes.Conv_R4);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Box, ctx.Types.Double);
            return true;
        }

        // Math.f16round(x) — round to nearest binary16 (Float16) then back to
        // double. Per Float16Array proposal in ECMA-262. Uses System.Half's
        // double→Half (op_Explicit) + Half→double (op_Explicit returning double)
        // conversions. Both directions are op_Explicit on Half; need to filter
        // by signature to disambiguate.
        if (methodName == "f16round")
        {
            var halfFromDouble = typeof(System.Half).GetMethods()
                .First(m => m.Name == "op_Explicit"
                            && m.ReturnType == typeof(System.Half)
                            && m.GetParameters().Length == 1
                            && m.GetParameters()[0].ParameterType == typeof(double));
            var doubleFromHalf = typeof(System.Half).GetMethods()
                .First(m => m.Name == "op_Explicit"
                            && m.ReturnType == typeof(double)
                            && m.GetParameters().Length == 1
                            && m.GetParameters()[0].ParameterType == typeof(System.Half));
            il.Emit(OpCodes.Call, halfFromDouble);
            il.Emit(OpCodes.Call, doubleFromHalf);
            il.Emit(OpCodes.Box, ctx.Types.Double);
            return true;
        }

        // Math.clz32(x) — count leading zeros of ToUint32(x).
        // ECMA-262 21.3.2.7: ToUint32 modular-reduces the truncated value to
        // [0, 2^32). Conv_U4 from double is undefined for values outside
        // [0, 2^32); JsToInt32 handles NaN/Infinity → 0 + reduction. Cast
        // its int32 result to uint32 by reinterpretation (same bit pattern).
        if (methodName == "clz32")
        {
            // Stack: [double]. Box, JsToInt32 → int32, then uint32 view.
            il.Emit(OpCodes.Box, ctx.Types.Double);
            il.Emit(OpCodes.Call, ctx.Runtime!.NumericCoercion.JsToInt32);
            // int32 → uint32 reinterpret (no-op at IL level)
            il.Emit(OpCodes.Call, typeof(System.Numerics.BitOperations).GetMethod("LeadingZeroCount", [typeof(uint)])!);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Box, ctx.Types.Double);
            return true;
        }

        // Math.imul(a, b) — multiply two 32-bit ints, return as int32.
        // ECMA-262 21.3.2.18: a = ToInt32(x), b = ToInt32(y); result = (a*b) mod 2^32
        // returned as int32. Conv_I4 from double is undefined for values outside
        // [-2^31, 2^31); JsToInt32 handles NaN/Infinity → 0 and modular reduction
        // properly. Box/JsToInt32 round-trip is acceptable for spec-correctness.
        if (methodName == "imul")
        {
            // Stack: [a_double, b_double]. Stash b → local; box a, call JsToInt32 → int32 a.
            var bDoubleLocal = il.DeclareLocal(ctx.Types.Double);
            il.Emit(OpCodes.Stloc, bDoubleLocal);
            il.Emit(OpCodes.Box, ctx.Types.Double);
            il.Emit(OpCodes.Call, ctx.Runtime!.NumericCoercion.JsToInt32);
            // Stack: [a_int32]. Box b, call JsToInt32 → int32 b.
            il.Emit(OpCodes.Ldloc, bDoubleLocal);
            il.Emit(OpCodes.Box, ctx.Types.Double);
            il.Emit(OpCodes.Call, ctx.Runtime!.NumericCoercion.JsToInt32);
            // Stack: [a_int32, b_int32]. Multiply (Mul wraps mod 2^32).
            il.Emit(OpCodes.Mul);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Box, ctx.Types.Double);
            return true;
        }

        return false;
    }

    // Direct calls and live Math adapters share the operation after ToNumber.
    // ECMAScript preserves both zero signs through log1p and expm1.
    internal static void EmitLog1pOrExpm1(ILGenerator il, TypeProvider types, bool log1p)
    {
        var done = il.DefineLabel();
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_R8, 0d);
        il.Emit(OpCodes.Beq, done);
        if (log1p)
        {
            il.Emit(OpCodes.Ldc_R8, 1d);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Call, types.GetMethod(types.Math, "Log", types.Double));
        }
        else
        {
            il.Emit(OpCodes.Call, types.GetMethod(types.Math, "Exp", types.Double));
            il.Emit(OpCodes.Ldc_R8, 1d);
            il.Emit(OpCodes.Sub);
        }
        il.MarkLabel(done);
    }

    // .NET can return 1 for a NaN exponent or an infinite exponent
    // with |base| == 1. ECMAScript requires NaN in both cases.
    internal static void EmitPow(ILGenerator il, TypeProvider types)
    {
        var exponent = il.DeclareLocal(types.Double);
        var number = il.DeclareLocal(types.Double);
        var nan = il.DefineLabel();
        var power = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Stloc, exponent);
        il.Emit(OpCodes.Stloc, number);
        il.Emit(OpCodes.Ldloc, exponent);
        il.Emit(OpCodes.Call, types.GetMethod(types.Double, "IsNaN", types.Double));
        il.Emit(OpCodes.Brtrue, nan);
        il.Emit(OpCodes.Ldloc, number);
        il.Emit(OpCodes.Call, types.GetMethod(types.Math, "Abs", types.Double));
        il.Emit(OpCodes.Ldc_R8, 1d);
        il.Emit(OpCodes.Bne_Un, power);
        il.Emit(OpCodes.Ldloc, exponent);
        il.Emit(OpCodes.Call, types.GetMethod(types.Double, "IsInfinity", types.Double));
        il.Emit(OpCodes.Brfalse, power);
        il.MarkLabel(nan);
        il.Emit(OpCodes.Ldc_R8, double.NaN);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(power);
        il.Emit(OpCodes.Ldloc, number);
        il.Emit(OpCodes.Ldloc, exponent);
        il.Emit(OpCodes.Call, types.GetMethod(types.Math, "Pow", types.Double, types.Double));
        il.MarkLabel(done);
    }

    // A source spread can contribute zero or many arguments. Load from the
    // expanded list using the target arity, with the guest undefined value for
    // absent parameters. Reusing the direct numeric path preserves its signed
    // zero and pow edge semantics without coercing ignored extra arguments.
    private static void EmitExpandedArgument(IEmitterContext emitter, LocalBuilder values, int index)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;
        var missing = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, values);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4, index);
        il.Emit(OpCodes.Ble, missing);
        il.Emit(OpCodes.Ldloc, values);
        il.Emit(OpCodes.Ldc_I4, index);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(missing);
        il.Emit(OpCodes.Ldsfld, ctx.Runtime!.Sentinels.UndefinedInstance);
        il.MarkLabel(done);
    }

    internal static bool EmitsUnboxedMinMax(
        IEmitterContext emitter, string methodName, IReadOnlyList<Expr> arguments)
        => EmitsUnboxedMinMax(emitter.Context.RuntimeFeatures, methodName, arguments);

    // Even a dynamic argument must pass ToNumber before the intrinsic returns.
    // The one-spread path also unboxes the adapter's result on a guard miss.
    internal static bool EmitsUnboxedMinMax(
        RuntimeFeatureSet? features, string methodName, IReadOnlyList<Expr> arguments)
        => methodName is "min" or "max"
            && features?.UsesMathMutation == false
            && (!arguments.Any(argument => argument is Expr.Spread)
                || (!features.UsesArrayPrototypeMutation
                    && arguments is [Expr.Spread { IsMaterializedArguments: false }]));

    // Inspect only dense storage and actual Numbers. No iterator, getter or
    // coercion can have run on a miss, so the ordinary path can consume the
    // original operand exactly once, before performing any conversions.
    private static void EmitSpreadMinMax(IEmitterContext emitter, string methodName, Expr.Spread spread)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;
        var runtime = ctx.Runtime!;
        var arrays = runtime.ArrayStorage;
        var types = ctx.Types;
        var source = emitter.SpillBoxedArg(spread.Expression);
        var array = il.DeclareLocal(arrays.Type);
        var count = il.DeclareLocal(types.Int32);
        var index = il.DeclareLocal(types.Int32);
        var result = il.DeclareLocal(types.Double);
        var boxed = il.DefineLabel();
        var fallback = il.DefineLabel();
        var done = il.DefineLabel();
        var fold = types.GetMethod(types.Math, methodName == "min" ? "Min" : "Max", types.Double, types.Double);

        il.Emit(OpCodes.Ldloc, source);
        il.Emit(OpCodes.Isinst, arrays.Type);
        il.Emit(OpCodes.Stloc, array);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Brfalse, fallback);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.HasPropertyDescriptors);
        il.Emit(OpCodes.Brtrue, fallback);
        il.Emit(OpCodes.Ldc_R8, methodName == "min" ? double.PositiveInfinity : double.NegativeInfinity);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Call, arrays.IsNumericGetter);
        il.Emit(OpCodes.Brfalse, boxed);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Call, arrays.NumericCountGetter);
        il.Emit(OpCodes.Stloc, count);
        EmitLoop(numeric: true);

        il.MarkLabel(boxed);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Callvirt, types.GetPropertyGetter(types.ListOfObject, "Count"));
        il.Emit(OpCodes.Stloc, count);
        il.Emit(OpCodes.Ldloc, count);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Call, arrays.LongLengthGetter);
        il.Emit(OpCodes.Bne_Un, fallback);
        EmitLoop(numeric: false);

        il.MarkLabel(fallback);
        il.Emit(OpCodes.Ldloc, source);
        il.Emit(OpCodes.Ldsfld, runtime.Symbols.Iterator);
        il.Emit(OpCodes.Ldtoken, runtime.RuntimeClass.Type);
        il.Emit(OpCodes.Call, types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newobj, arrays.RestCtor);
        il.Emit(OpCodes.Call, runtime.IteratorCollection.IntoList);
        il.Emit(OpCodes.Callvirt, types.GetMethod(types.ListOfObject, "ToArray", types.EmptyTypes));
        il.Emit(OpCodes.Call, methodName == "min" ? runtime.Math.MinAdapter : runtime.Math.MaxAdapter);
        il.Emit(OpCodes.Unbox_Any, types.Double);
        il.Emit(OpCodes.Stloc, result);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ldloc, result);
        emitter.SetStackType(StackType.Double);

        void EmitLoop(bool numeric)
        {
            var test = il.DefineLabel();
            il.MarkLabel(test);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldloc, count);
            il.Emit(OpCodes.Bge, done);
            il.Emit(OpCodes.Ldloc, array);
            il.Emit(OpCodes.Ldloc, index);
            if (numeric)
                il.Emit(OpCodes.Call, arrays.GetDouble);
            else
            {
                var element = il.DeclareLocal(types.Object);
                il.Emit(OpCodes.Callvirt, types.GetMethod(types.ListOfObject, "get_Item", types.Int32));
                il.Emit(OpCodes.Stloc, element);
                il.Emit(OpCodes.Ldloc, element);
                il.Emit(OpCodes.Isinst, types.Double);
                il.Emit(OpCodes.Brfalse, fallback);
                il.Emit(OpCodes.Ldloc, element);
                il.Emit(OpCodes.Unbox_Any, types.Double);
            }
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Call, fold);
            il.Emit(OpCodes.Stloc, result);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, index);
            il.Emit(OpCodes.Br, test);
        }
    }

    private static void EmitUnboxedFixedArityMinMax(
        IEmitterContext emitter, string methodName, IReadOnlyList<Expr> arguments)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;
        if (arguments.Count == 0)
        {
            il.Emit(OpCodes.Ldc_R8,
                methodName == "min"
                    ? double.PositiveInfinity
                    : double.NegativeInfinity);
            emitter.SetStackType(StackType.Double);
            return;
        }

        if (emitter is ILEmitter compiler && (compiler.TryEmitCounterMinMax(methodName, arguments) ||
            compiler.TryEmitLoopMinMaxSuffix(methodName, arguments)))
            return;

        // Evaluate every argument before the first observable conversion.
        // Registered object spills survive re-entry when a later argument suspends.
        bool suspends = emitter.ArgsContainSuspension(arguments);
        var values = new LocalBuilder[arguments.Count];
        for (int i = 0; i < arguments.Count; i++)
        {
            values[i] = emitter is ExpressionEmitterBase expressions
                ? expressions.SpillNumberOrObject(arguments[i], suspends)
                : emitter.SpillBoxedArg(arguments[i]);
        }

        MethodInfo fold = methodName == "min"
            ? ctx.Types.GetMethod(ctx.Types.Math, "Min", ctx.Types.Double, ctx.Types.Double)
            : ctx.Types.GetMethod(ctx.Types.Math, "Max", ctx.Types.Double, ctx.Types.Double);
        // Bound the extra locals and IL to short calls in ordinary loops.
        bool cacheStrings = values.Length <= 4 && !suspends && emitter is ILEmitter &&
            ctx.CurrentLoop != null && ctx.CurrentMethod is MethodBuilder { InitLocals: true };
        for (int i = 0; i < values.Length; i++)
        {
            if (cacheStrings && values[i].LocalType == ctx.Types.Object)
                EmitLoopNumber(ctx, values[i]);
            else
            {
                il.Emit(OpCodes.Ldloc, values[i]);
                if (values[i].LocalType != ctx.Types.Double)
                    il.Emit(OpCodes.Call, ctx.Runtime!.NumericCoercion.ToNumber);
            }
            if (i > 0) il.Emit(OpCodes.Call, fold);
        }
        emitter.SetStackType(StackType.Double);
    }

    // Cache two primitive strings per argument site and invocation. A miss
    // evicts the older entry. Reference equality guards the actual spilled value,
    // including after reassignment or calls that change a captured binding.
    // Only an immutable string can hit. In particular null never matches an
    // empty slot and object coercion still runs on every visit.
    private static void EmitLoopNumber(CompilationContext ctx, LocalBuilder value)
    {
        var il = ctx.IL;
        var text = il.DeclareLocal(ctx.Types.String);
        var first = il.DeclareLocal(ctx.Types.String);
        var second = il.DeclareLocal(ctx.Types.String);
        var firstNumber = il.DeclareLocal(ctx.Types.Double);
        var secondNumber = il.DeclareLocal(ctx.Types.Double);
        var number = il.DefineLabel();
        var convert = il.DefineLabel();
        var useFirst = il.DefineLabel();
        var useSecond = il.DefineLabel();
        var done = il.DefineLabel();

        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Isinst, ctx.Types.Double);
        il.Emit(OpCodes.Brtrue, number);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Isinst, ctx.Types.String);
        il.Emit(OpCodes.Stloc, text);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Brfalse, convert);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Ldloc, first);
        il.Emit(OpCodes.Beq, useFirst);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Ldloc, second);
        il.Emit(OpCodes.Beq, useSecond);

        il.MarkLabel(convert);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Call, ctx.Runtime!.NumericCoercion.ToNumber);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldloc, first);
        il.Emit(OpCodes.Stloc, second);
        il.Emit(OpCodes.Ldloc, firstNumber);
        il.Emit(OpCodes.Stloc, secondNumber);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Stloc, first);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, firstNumber);
        il.Emit(OpCodes.Br, done);

        il.MarkLabel(number);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Unbox_Any, ctx.Types.Double);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(useFirst);
        il.Emit(OpCodes.Ldloc, firstNumber);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(useSecond);
        il.Emit(OpCodes.Ldloc, secondNumber);
        il.MarkLabel(done);
    }

    /// <summary>
    /// Attempts to emit IL for bare access to a Math static member without
    /// a call — data constants (<c>PI</c>, <c>E</c>) and method references
    /// (<c>var f = Math.floor</c>). Method references emit a
    /// <c>$TSFunction</c> wrapping the matching <c>$Runtime</c> adapter so
    /// subsequent invocations dispatch correctly. See issue #60 for the
    /// motivating lodash pattern (<c>var nativeMax = Math.max, …</c> at IIFE
    /// init).
    /// </summary>
    public bool TryEmitStaticPropertyGet(IEmitterContext emitter, string propertyName)
    {
        var ctx = emitter.Context;
        var il = ctx.IL;

        // Property replacement also affects value-form reads (`const f =
        // Math.min`) and numeric constants. Let ordinary live lookup observe it.
        if (ctx.RuntimeFeatures?.UsesMathMutation == true)
            return false;

        // ECMA-262 21.3.1: numeric constants on the Math object.
        foreach (var (name, value) in EnumerateConstantValues())
        {
            if (propertyName != name) continue;
            il.Emit(OpCodes.Ldc_R8, value);
            il.Emit(OpCodes.Box, ctx.Types.Double);
            return true;
        }

        var runtime = ctx.Runtime!;
        // Stage 4z5: tuple of (adapter, jsName, jsLength) so .name reports
        // the JS-spec name (lowercase) instead of the .NET adapter method
        // name (e.g. "MathFloorAdapter") and .length reports the spec length.
        (MethodInfo? adapter, int len) info = ResolveValueFormMethod(runtime.Math, propertyName);
        if (info.adapter == null) return false;

        // $TSFunction.GetOrCreate(MethodInfo, name, length) — cached identity
        // (Math.abs === Math.abs) so delete-and-readd round-trips on the
        // same instance.
        ctx.Types.EmitLoadMethodInfo(il, info.adapter);
        il.Emit(OpCodes.Ldstr, propertyName);
        il.Emit(OpCodes.Ldc_I4, info.len);
        il.Emit(OpCodes.Call, runtime.FunctionConstruction.GetOrCreate);
        return true;
    }

    /// <summary>
    /// Numeric constants shared by direct reads and ordinary Math singleton
    /// population, in their intrinsic property order.
    /// </summary>
    internal static IEnumerable<(string Name, double Value)> EnumerateConstantValues()
    {
        yield return ("E", Math.E);
        yield return ("LN10", Math.Log(10));
        yield return ("LN2", Math.Log(2));
        yield return ("LOG10E", 1.0 / Math.Log(10));
        yield return ("LOG2E", 1.0 / Math.Log(2));
        yield return ("PI", Math.PI);
        yield return ("SQRT1_2", Math.Sqrt(0.5));
        yield return ("SQRT2", Math.Sqrt(2));
    }

    /// <summary>Math methods shared by direct reads and singleton population, with their spec lengths.</summary>
    internal static IEnumerable<(string Name, MethodInfo? Adapter, int Length)> EnumerateValueFormMethods(EmittedMathRuntime math)
    {
        yield return ("floor",  math.FloorAdapter, 1);
        yield return ("ceil",   math.CeilAdapter, 1);
        yield return ("abs",    math.AbsAdapter, 1);
        yield return ("sqrt",   math.SqrtAdapter, 1);
        yield return ("round",  math.RoundAdapter, 1);
        yield return ("trunc",  math.TruncAdapter, 1);
        yield return ("sign",   math.SignAdapter, 1);
        yield return ("sin",    math.SinAdapter, 1);
        yield return ("cos",    math.CosAdapter, 1);
        yield return ("tan",    math.TanAdapter, 1);
        yield return ("log",    math.LogAdapter, 1);
        yield return ("exp",    math.ExpAdapter, 1);
        yield return ("pow",    math.PowAdapter, 2);
        yield return ("max",    math.MaxAdapter, 2);
        yield return ("min",    math.MinAdapter, 2);
        yield return ("random", math.Random, 0);
        yield return ("asin",   math.AsinAdapter, 1);
        yield return ("acos",   math.AcosAdapter, 1);
        yield return ("atan",   math.AtanAdapter, 1);
        yield return ("atan2",  math.Atan2Adapter, 2);
        yield return ("sinh",   math.SinhAdapter, 1);
        yield return ("cosh",   math.CoshAdapter, 1);
        yield return ("tanh",   math.TanhAdapter, 1);
        yield return ("asinh",  math.AsinhAdapter, 1);
        yield return ("acosh",  math.AcoshAdapter, 1);
        yield return ("atanh",  math.AtanhAdapter, 1);
        yield return ("cbrt",   math.CbrtAdapter, 1);
        yield return ("log10",  math.Log10Adapter, 1);
        yield return ("log2",   math.Log2Adapter, 1);
        yield return ("log1p",  math.Log1pAdapter, 1);
        yield return ("expm1",  math.Expm1Adapter, 1);
        yield return ("fround", math.FroundAdapter, 1);
        yield return ("f16round", math.F16RoundAdapter, 1);
        yield return ("sumPrecise", math.SumPrecise, 1);
        yield return ("clz32",  math.Clz32Adapter, 1);
        yield return ("imul",   math.ImulAdapter, 2);
        yield return ("hypot",  math.HypotAdapter, 2);
    }

    /// <summary>
    /// Looks up a single value-form Math method by name. Returns
    /// <c>(null, 0)</c> if the name is not a value-form method.
    /// </summary>
    internal static (MethodInfo? adapter, int len) ResolveValueFormMethod(EmittedMathRuntime math, string propertyName)
    {
        foreach (var (name, adapter, len) in EnumerateValueFormMethods(math))
        {
            if (name == propertyName) return (adapter, len);
        }
        return (null, 0);
    }

    public bool HasStaticProperty(string memberName) =>
        memberName is "PI" or "E" or "LN10" or "LN2" or "LOG10E" or "LOG2E"
            or "SQRT2" or "SQRT1_2"
            or "floor" or "ceil" or "abs" or "sqrt"
            or "round" or "trunc" or "sign" or "sin" or "cos" or "tan"
            or "log" or "exp" or "pow" or "max" or "min" or "random"
            or "asin" or "acos" or "atan" or "atan2" or "sinh" or "cosh" or "tanh"
            or "asinh" or "acosh" or "atanh" or "cbrt" or "log10" or "log2"
            or "log1p" or "expm1" or "fround" or "clz32" or "imul" or "hypot"
            or "f16round";
}
