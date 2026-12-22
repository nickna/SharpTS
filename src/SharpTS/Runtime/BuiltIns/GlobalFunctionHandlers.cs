using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Runtime.BuiltIns;

/// <summary>
/// Handler implementations for global JavaScript functions.
/// Each handler corresponds to a global function like Symbol(), parseInt(), setTimeout(), etc.
/// </summary>
internal static class GlobalFunctionHandlers
{
    /// <summary>
    /// Registers all global function handlers with the registry.
    /// </summary>
    public static void RegisterAll(GlobalFunctionRegistry registry)
    {
        // Constructors (can be called without 'new')
        registry.RegisterV2(BuiltInNames.Symbol, HandleSymbol);
        registry.RegisterV2(BuiltInNames.BigInt, HandleBigInt);
        registry.RegisterV2(BuiltInNames.Date, HandleDate);

        // Dynamic code evaluation
        registry.RegisterV2(BuiltInNames.Eval, HandleEval);

        // Parsing functions
        registry.RegisterV2(BuiltInNames.ParseInt, HandleParseInt);
        registry.RegisterV2(BuiltInNames.ParseFloat, HandleParseFloat);

        // Type checking functions
        registry.RegisterV2(BuiltInNames.IsNaN, HandleIsNaN);
        registry.RegisterV2(BuiltInNames.IsFinite, HandleIsFinite);

        // Utility functions
        registry.RegisterV2(BuiltInNames.StructuredClone, HandleStructuredClone);

        // URI encoding globals (ECMAScript standard)
        registry.RegisterV2(BuiltInNames.EncodeURIComponent, HandleEncodeURIComponent);
        registry.RegisterV2(BuiltInNames.DecodeURIComponent, HandleDecodeURIComponent);

        // Base64 globals (also exported by the 'buffer' module)
        registry.RegisterV2(BuiltInNames.Atob, HandleAtob);
        registry.RegisterV2(BuiltInNames.Btoa, HandleBtoa);

        // Timer functions
        registry.RegisterV2(BuiltInNames.SetTimeout, HandleSetTimeout);
        registry.RegisterV2(BuiltInNames.ClearTimeout, HandleClearTimeout);
        registry.RegisterV2(BuiltInNames.SetInterval, HandleSetInterval);
        registry.RegisterV2(BuiltInNames.ClearInterval, HandleClearInterval);
        registry.RegisterV2(BuiltInNames.SetImmediate, HandleSetImmediate);
        registry.RegisterV2(BuiltInNames.ClearImmediate, HandleClearImmediate);

        // Microtask function
        registry.RegisterV2(BuiltInNames.QueueMicrotask, HandleQueueMicrotask);

        // CommonJS require
        registry.RegisterV2(BuiltInNames.Require, HandleRequire);

        // Internal helper
        registry.RegisterV2(BuiltInNames.ObjectRest, HandleObjectRest);
        registry.RegisterV2(BuiltInNames.ArrayDestructure, HandleArrayDestructure);
        registry.RegisterV2(WithStatementLowering.ToObject, HandleWithObject);
        registry.RegisterV2(WithStatementLowering.HasBinding, HandleWithHasBinding);
        registry.RegisterV2(WithStatementLowering.CheckGet, HandleWithGetCheck);
        registry.RegisterV2(WithStatementLowering.SetBinding, HandleWithSet);
        registry.RegisterV2(WithStatementLowering.CaptureCall, HandleWithCaptureCall);
        registry.RegisterV2(WithStatementLowering.IsIntrinsicEval, async (evaluate, arguments, _) =>
            RuntimeValue.FromBoolean((await evaluate(arguments[0])).ToObject() is SharpTSGlobalFunction { Name: "eval" }));
        registry.RegisterV2(WithStatementLowering.CaptureLexicalCall, (evaluate, arguments, _) => evaluate(arguments[0]));
        registry.RegisterV2(BuiltInNames.ArrayBinding, HandleArrayBinding);

        // Note: Error constructors are handled by SharpTSErrorClass (registered as globals).
        // Error() without 'new' resolves to SharpTSErrorClass.Call() via the general
        // ISharpTSCallable dispatch path.
    }

    private static async ValueTask<RuntimeValue> HandleSymbol(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        string? description = null;
        if (arguments.Count > 0)
        {
            var arg = await evaluateArg(arguments[0]);
            // ECMA-262 §20.4.1.1: Symbol(undefined) has no description.
            description = arg.IsUndefined ? null : arg.ToObject()?.ToString();
        }
        // FromSymbol (not FromObject) so the result carries ValueKind.Symbol —
        // otherwise `typeof Symbol("x")` reports "object".
        return RuntimeValue.FromSymbol(new SharpTSSymbol(description));
    }

    private static async ValueTask<RuntimeValue> HandleBigInt(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count != 1)
            throw new InterpreterException($"{BuiltInNames.BigInt}() requires exactly one argument.");

        var argRV = await evaluateArg(arguments[0]);

        object? primitive = interpreter.ToPrimitiveForBuiltIn(argRV.ToObject());
        if (primitive is SharpTSBigInt bi)
            return RuntimeValue.FromBigInt(bi);
        if (primitive is System.Numerics.BigInteger biVal)
            return RuntimeValue.FromBigInt(new SharpTSBigInt(biVal));
        if (primitive is bool boolean)
            return RuntimeValue.FromBigInt(new SharpTSBigInt(
                boolean ? System.Numerics.BigInteger.One : System.Numerics.BigInteger.Zero));
        if (primitive is double number)
        {
            if (!double.IsFinite(number) || Math.Truncate(number) != number)
                throw new ThrowException(new SharpTSRangeError(
                    "Cannot convert a non-integer Number to BigInt"));
            return RuntimeValue.FromBigInt(new SharpTSBigInt(number));
        }
        if (primitive is string text)
        {
            try
            {
                return RuntimeValue.FromBigInt(new SharpTSBigInt(text));
            }
            catch (FormatException)
            {
                throw new ThrowException(new SharpTSSyntaxError(
                    "Cannot convert string to BigInt"));
            }
        }

        throw new ThrowException(new SharpTSTypeError(
            $"Cannot convert {primitive?.GetType().Name ?? "null"} to BigInt"));
    }

    private static ValueTask<RuntimeValue> HandleDate(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        return ValueTask.FromResult(RuntimeValue.FromString(new SharpTSDate().ToString()));
    }

    private static async ValueTask<RuntimeValue> HandleEval(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count < 1)
            return RuntimeValue.Undefined;

        var argRV = await evaluateArg(arguments[0]);
        for (int i = 1; i < arguments.Count; i++)
            await evaluateArg(arguments[i]);

        // Per ECMA-262 §19.2.1: if the argument is not a string, eval returns it unchanged.
        if (!argRV.IsString)
            return argRV;

        return RuntimeValue.FromBoxed(interpreter.Eval(argRV.AsString()));
    }

    private static async ValueTask<RuntimeValue> HandleParseInt(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count < 1)
            return RuntimeValue.FromNumber(double.NaN);

        var strRV = await evaluateArg(arguments[0]);
        var radixRV = arguments.Count > 1
            ? await evaluateArg(arguments[1])
            : RuntimeValue.Undefined;
        for (int i = 2; i < arguments.Count; i++)
            await evaluateArg(arguments[i]);

        // Complete the argument list before converting either retained value.
        // Ignored extra values are never coerced by the builtin.
        var str = strRV.IsString
            ? strRV.AsString()
            : interpreter.ToStringForBuiltInArgument(strRV.ToObject());
        int radix = arguments.Count > 1
            ? unchecked((int)interpreter.ToUint32(radixRV.ToObject()))
            : 0;
        return RuntimeValue.FromNumber(NumberBuiltIns.ParseInt(str, radix));
    }

    private static async ValueTask<RuntimeValue> HandleParseFloat(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count < 1)
            return RuntimeValue.FromNumber(double.NaN);

        var strRV = await evaluateArg(arguments[0]);
        var str = strRV.ToObject()?.ToString() ?? "";
        return RuntimeValue.FromNumber(NumberBuiltIns.ParseFloat(str));
    }

    private static async ValueTask<RuntimeValue> HandleIsNaN(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count < 1) return RuntimeValue.True;

        var argRV = await evaluateArg(arguments[0]);
        return RuntimeValue.FromBoolean(double.IsNaN(
            interpreter.ToNumberWithPrimitive(argRV.ToObject())));
    }

    private static async ValueTask<RuntimeValue> HandleIsFinite(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count < 1) return RuntimeValue.False;

        var argRV = await evaluateArg(arguments[0]);
        if (argRV.IsNumber) return RuntimeValue.FromBoolean(double.IsFinite(Interpreter.ToNumber(argRV)));
        if (argRV.IsString && double.TryParse(argRV.AsString(), out double parsed))
            return RuntimeValue.FromBoolean(double.IsFinite(parsed));
        if (argRV.IsNull) return RuntimeValue.True; // null coerces to 0 which is finite
        if (argRV.IsBoolean) return RuntimeValue.True; // true=1, false=0, both finite
        return RuntimeValue.False;
    }

    private static async ValueTask<RuntimeValue> HandleStructuredClone(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count < 1)
            throw new InterpreterException($"{BuiltInNames.StructuredClone}() requires at least one argument (value).");

        var value = (await evaluateArg(arguments[0])).ToObject();
        SharpTSArray? transfer = null;
        if (arguments.Count > 1)
        {
            var options = (await evaluateArg(arguments[1])).ToObject();
            if (options is SharpTSObject optObj && optObj.Fields.TryGetValue("transfer", out var transferValue))
            {
                transfer = transferValue as SharpTSArray;
            }
        }
        return RuntimeValue.FromBoxed(StructuredClone.CloneWithInterpreter(value, transfer, interpreter));
    }

    private static async ValueTask<RuntimeValue> HandleEncodeURIComponent(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        var str = arguments.Count < 1
            ? "undefined"
            : CoerceToString(await evaluateArg(arguments[0]));
        return RuntimeValue.FromString(Uri.EscapeDataString(str));
    }

    private static async ValueTask<RuntimeValue> HandleDecodeURIComponent(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        var str = arguments.Count < 1
            ? "undefined"
            : CoerceToString(await evaluateArg(arguments[0]));
        try
        {
            return RuntimeValue.FromString(Uri.UnescapeDataString(str));
        }
        catch (UriFormatException ex)
        {
            throw new InterpreterException($"URIError: {ex.Message}");
        }
    }

    private static async ValueTask<RuntimeValue> HandleAtob(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count < 1)
            throw CreateMissingBase64InputError();
        var str = interpreter.ToStringForBuiltInArgument((await evaluateArg(arguments[0])).ToObject());
        return RuntimeValue.FromString(Types.BufferModuleHelpers.Atob(str));
    }

    private static async ValueTask<RuntimeValue> HandleBtoa(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count < 1)
            throw CreateMissingBase64InputError();
        var str = interpreter.ToStringForBuiltInArgument((await evaluateArg(arguments[0])).ToObject());
        return RuntimeValue.FromString(Types.BufferModuleHelpers.Btoa(str));
    }

    private static ThrowException CreateMissingBase64InputError() =>
        new(new SharpTSTypeError(BufferModuleHelpers.MissingInputMessage) { Code = BufferModuleHelpers.MissingInputCode });

    private static string CoerceToString(RuntimeValue value)
    {
        if (value.IsUndefined) return "undefined";
        if (value.IsNull) return "null";
        if (value.IsString) return value.AsString();
        return value.ToObject()?.ToString() ?? "";
    }

    private static async ValueTask<RuntimeValue> HandleSetTimeout(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count < 1)
            throw new InterpreterException($"{BuiltInNames.SetTimeout}() requires at least one argument (callback).");

        var callbackValue = (await evaluateArg(arguments[0])).ToObject();
        if (callbackValue is not ISharpTSCallable callback)
            throw new InterpreterException($"{BuiltInNames.SetTimeout}() callback must be a function.");

        double delayMs = 0;
        if (arguments.Count >= 2)
        {
            var delayRV = await evaluateArg(arguments[1]);
            if (delayRV.IsNumber)
                delayMs = Interpreter.ToNumber(delayRV);
            else if (!delayRV.IsUndefined && !delayRV.IsNull)
                throw new Exception($"Runtime Error: {BuiltInNames.SetTimeout}() delay must be a number.");
        }

        List<object?> callbackArgs = [];
        for (int i = 2; i < arguments.Count; i++)
        {
            callbackArgs.Add((await evaluateArg(arguments[i])).ToObject());
        }

        return RuntimeValue.FromBoxed(TimerBuiltIns.SetTimeout(interpreter, callback, delayMs, callbackArgs));
    }

    private static async ValueTask<RuntimeValue> HandleClearTimeout(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        object? handle = null;
        if (arguments.Count > 0)
        {
            handle = (await evaluateArg(arguments[0])).ToObject();
        }
        TimerBuiltIns.ClearTimeout(handle);
        return RuntimeValue.Undefined;
    }

    private static async ValueTask<RuntimeValue> HandleSetInterval(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count < 1)
            throw new InterpreterException($"{BuiltInNames.SetInterval}() requires at least one argument (callback).");

        var callbackValue = (await evaluateArg(arguments[0])).ToObject();
        if (callbackValue is not ISharpTSCallable callback)
            throw new InterpreterException($"{BuiltInNames.SetInterval}() callback must be a function.");

        double delayMs = 0;
        if (arguments.Count >= 2)
        {
            var delayRV = await evaluateArg(arguments[1]);
            if (delayRV.IsNumber)
                delayMs = Interpreter.ToNumber(delayRV);
            else if (!delayRV.IsUndefined && !delayRV.IsNull)
                throw new Exception($"Runtime Error: {BuiltInNames.SetInterval}() delay must be a number.");
        }

        List<object?> callbackArgs = [];
        for (int i = 2; i < arguments.Count; i++)
        {
            callbackArgs.Add((await evaluateArg(arguments[i])).ToObject());
        }

        return RuntimeValue.FromBoxed(TimerBuiltIns.SetInterval(interpreter, callback, delayMs, callbackArgs));
    }

    private static async ValueTask<RuntimeValue> HandleClearInterval(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        object? handle = null;
        if (arguments.Count > 0)
        {
            handle = (await evaluateArg(arguments[0])).ToObject();
        }
        TimerBuiltIns.ClearInterval(handle);
        return RuntimeValue.Undefined;
    }

    private static async ValueTask<RuntimeValue> HandleSetImmediate(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        object? callbackValue = null;
        List<object?> callbackArgs = [];
        for (int i = 0; i < arguments.Count; i++)
        {
            object? value = (await evaluateArg(arguments[i])).ToObject();
            if (i == 0) callbackValue = value;
            else callbackArgs.Add(value);
        }
        if (callbackValue is not ISharpTSCallable callback)
            throw new ThrowException(new SharpTSTypeError("setImmediate() callback must be a function."));
        return RuntimeValue.FromBoxed(TimerBuiltIns.SetTimeout(interpreter, callback, 0, callbackArgs));
    }

    private static async ValueTask<RuntimeValue> HandleClearImmediate(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        object? handle = null;
        for (int i = 0; i < arguments.Count; i++)
        {
            object? value = (await evaluateArg(arguments[i])).ToObject();
            if (i == 0) handle = value;
        }
        TimerBuiltIns.ClearTimeout(handle);
        return RuntimeValue.Undefined;
    }

    private static async ValueTask<RuntimeValue> HandleQueueMicrotask(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count < 1)
            throw new ThrowException(new SharpTSTypeError($"{BuiltInNames.QueueMicrotask}() requires a callback."));

        var callbackValue = (await evaluateArg(arguments[0])).ToObject();
        if (callbackValue is not ISharpTSCallable callback || callbackValue is SharpTSProxy { IsCallable: false })
            throw new ThrowException(new SharpTSTypeError($"{BuiltInNames.QueueMicrotask}() callback must be a function."));

        interpreter.QueueMicrotask(callback);
        return RuntimeValue.Undefined;
    }

    private static async ValueTask<RuntimeValue> HandleObjectRest(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count >= 2)
        {
            var source = (await evaluateArg(arguments[0])).ToObject();
            var excludeKeys = (await evaluateArg(arguments[1])).ToObject() as SharpTSArray;
            return RuntimeValue.FromBoxed(ObjectBuiltIns.ObjectRest(interpreter, source, (IEnumerable<object?>?)excludeKeys ?? []));
        }
        throw new Exception($"{BuiltInNames.ObjectRest} requires 2 arguments");
    }

    private static async ValueTask<RuntimeValue> HandleArrayBinding(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        // Operation, position and read-value are parser literals. Evaluate only
        // the live operands, without allocating an argument array per step.
        if (arguments[0] is not Expr.Literal { Value: string operation })
            throw new InvalidOperationException("Expected an array binding operation.");
        var state = arguments.Count > 1 ? (await evaluateArg(arguments[1])).ToObject() : null;
        if (operation == "next" && arguments[2] is Expr.Literal { Value: double index }
            && arguments[3] is Expr.Literal { Value: bool readValue })
            return interpreter.ReadArrayBinding(state!, (long)index, readValue);
        var source = operation == "start" ? (await evaluateArg(arguments[2])).ToObject() : null;
        return RuntimeValue.FromBoxed(interpreter.ExecuteArrayBinding(operation, state, source));
    }

    private static async ValueTask<RuntimeValue> HandleArrayDestructure(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count != 1)
            throw new Exception($"{BuiltInNames.ArrayDestructure} requires 1 argument");

        var source = (await evaluateArg(arguments[0])).ToObject();
        return RuntimeValue.FromBoxed(interpreter.NormalizeArrayDestructureSource(source));
    }

    private static async ValueTask<RuntimeValue> HandleWithObject(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg, IReadOnlyList<Expr> arguments, Interpreter interpreter)
    {
        object? value = (await evaluateArg(arguments[0])).ToObject();
        if (value is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError("Cannot convert null or undefined to object"));
        return RuntimeValue.FromBoxed(BuiltInConstructorFactory.ToObject(value, interpreter));
    }

    private static async ValueTask<RuntimeValue> HandleWithHasBinding(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg, IReadOnlyList<Expr> arguments, Interpreter interpreter)
    {
        object value = (await evaluateArg(arguments[0])).ToObject()!;
        string name = (string)(await evaluateArg(arguments[1])).ToObject()!;
        if (!interpreter.HasProperty(value, name)) return RuntimeValue.False;
        object? unscopables = interpreter.GetSymbolPropertyValue(value, SharpTSSymbol.Unscopables);
        bool blocked = RuntimeValue.FromBoxed(unscopables).IsObject
            && RuntimeValue.FromBoxed(interpreter.GetProperty(unscopables, name)).IsTruthy();
        return RuntimeValue.FromBoolean(!blocked);
    }

    private static async ValueTask<RuntimeValue> HandleWithGetCheck(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg, IReadOnlyList<Expr> arguments, Interpreter interpreter)
    {
        object value = (await evaluateArg(arguments[0])).ToObject()!;
        string name = (string)(await evaluateArg(arguments[1])).ToObject()!;
        bool strict = (await evaluateArg(arguments[2])).IsTruthy();
        bool exists = interpreter.HasProperty(value, name);
        if (!exists && strict)
            throw new ThrowException(new SharpTSReferenceError($"'{name}' is not defined"));
        return RuntimeValue.FromBoolean(exists);
    }

    private static async ValueTask<RuntimeValue> HandleWithCaptureCall(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg, IReadOnlyList<Expr> arguments, Interpreter interpreter)
    {
        object value = (await evaluateArg(arguments[0])).ToObject()!;
        string name = (string)(await evaluateArg(arguments[1])).ToObject()!;
        bool strict = (await evaluateArg(arguments[2])).IsTruthy();
        if (!interpreter.HasProperty(value, name))
        {
            if (strict) throw new ThrowException(new SharpTSReferenceError($"'{name}' is not defined"));
            return RuntimeValue.Undefined;
        }
        return RuntimeValue.FromBoxed(interpreter.CaptureWithCall(value, name));
    }

    private static async ValueTask<RuntimeValue> HandleWithSet(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg, IReadOnlyList<Expr> arguments, Interpreter interpreter)
    {
        object value = (await evaluateArg(arguments[0])).ToObject()!;
        string name = (string)(await evaluateArg(arguments[1])).ToObject()!;
        RuntimeValue assigned = await evaluateArg(arguments[2]);
        bool strict = (await evaluateArg(arguments[3])).IsTruthy();
        if (!interpreter.HasProperty(value, name) && strict)
            throw new ThrowException(new SharpTSReferenceError($"'{name}' is not defined"));
        interpreter.SetWithBinding(value, name, assigned.ToObject(), strict);
        return assigned;
    }

    /// <summary>
    /// Implements the CommonJS <c>require(specifier)</c> function. Resolves the module relative
    /// to the calling module and returns its <c>module.exports</c> value. Specifier must be a
    /// string at runtime; throws an error with code <c>MODULE_NOT_FOUND</c> if resolution fails.
    /// </summary>
    private static async ValueTask<RuntimeValue> HandleRequire(
        Func<Expr, ValueTask<RuntimeValue>> evaluateArg,
        IReadOnlyList<Expr> arguments,
        Interpreter interpreter)
    {
        if (arguments.Count != 1)
        {
            throw new InterpreterException("require() requires exactly one argument.");
        }

        var argRV = await evaluateArg(arguments[0]);
        var specifier = argRV.ToObject()?.ToString();
        if (string.IsNullOrEmpty(specifier))
        {
            throw new InterpreterException("require() argument must be a non-empty string.");
        }

        var result = interpreter.RequireCommonJsModule(specifier);
        return RuntimeValue.FromBoxed(result);
    }

}
