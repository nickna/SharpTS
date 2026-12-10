using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.DotNet;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    #region Object Property Dispatch Helpers

    /// <summary>
    /// Attempts to get a property value from an object-like runtime value.
    /// Handles <see cref="SharpTSInstance"/>, <see cref="SharpTSObject"/>, and <see cref="SharpTSArray"/>.
    /// </summary>
    /// <param name="obj">The object to get the property from.</param>
    /// <param name="name">The property name (as a Token for instance access).</param>
    /// <param name="value">The retrieved value if successful.</param>
    /// <returns><c>true</c> if the property was found; otherwise <c>false</c>.</returns>
    private bool TryGetProperty(object? obj, Token name, out object? value)
    {
        if (UsesPrimitivePrototypePropertyReads(obj) || UsesNonextensibleBuiltInPrototypeWrite(obj))
        {
            value = GetPropertyValue(obj!, name.Lexeme);
            return true;
        }
        switch (obj)
        {
            case VmInputPropertyView inputView:
                if (!inputView.CanWrite) return TryGetProperty(inputView.Original, name, out value);
                value = inputView.Read(name.Lexeme);
                return true;
            case SharpTSObjectNamespace objectNamespace:
                value = GetPropertyValue(objectNamespace, name.Lexeme);
                return true;
            case SharpTSObjectPrototype objectPrototype:
                value = GetPropertyValue(objectPrototype, name.Lexeme);
                return true;
            case SharpTSTypedArray typedArray when typedArray.UsesOrdinaryNamedPropertyLookup(name.Lexeme):
                value = GetPropertyValue(typedArray, name.Lexeme);
                return true;
            case SharpTSProxy proxy:
                value = proxy.TrapGet(name.Lexeme, this);
                return true;
            case ISharpTSOwnPropertyObject ownPropertyObject:
                value = GetPropertyValue(ownPropertyObject, name.Lexeme);
                return true;
            case BuiltInMethod nativeMethod:
                value = GetPropertyValue(nativeMethod, name.Lexeme);
                return true;
            case SharpTSClass klass:
                value = EvaluateGetOnClass(klass, name.Lexeme);
                return true;
            case SharpTSInstance instance:
                instance.SetInterpreter(this);
                value = instance.Get(name);
                return true;
            case SharpTSObject simpleObj:
                value = GetPropertyValue(simpleObj, name.Lexeme);
                return true;
            case SharpTSGlobalThis globalThis:
                value = GetPropertyValue(globalThis, name.Lexeme);
                return true;
            case DotNetInstance external:
                value = external.GetMember(name.Lexeme);
                return true;
            default:
                value = null;
                return false;
        }
    }

    /// <summary>
    /// Attempts to get a property value from an object-like runtime value, returning RuntimeValue directly.
    /// </summary>
    private bool TryGetPropertyRV(object? obj, Token name, out RuntimeValue value)
    {
        if (UsesPrimitivePrototypePropertyReads(obj) || UsesNonextensibleBuiltInPrototypeWrite(obj))
        {
            value = RuntimeValue.FromBoxed(GetPropertyValue(obj!, name.Lexeme));
            return true;
        }
        switch (obj)
        {
            case VmInputPropertyView inputView:
                if (!inputView.CanWrite) return TryGetPropertyRV(inputView.Original, name, out value);
                value = RuntimeValue.FromBoxed(inputView.Read(name.Lexeme));
                return true;
            case SharpTSObjectNamespace objectNamespace:
                value = RuntimeValue.FromBoxed(GetPropertyValue(objectNamespace, name.Lexeme));
                return true;
            case SharpTSObjectPrototype objectPrototype:
                value = RuntimeValue.FromBoxed(GetPropertyValue(objectPrototype, name.Lexeme));
                return true;
            case SharpTSTypedArray typedArray when typedArray.UsesOrdinaryNamedPropertyLookup(name.Lexeme):
                value = RuntimeValue.FromBoxed(GetPropertyValue(typedArray, name.Lexeme));
                return true;
            case SharpTSProxy proxy:
                value = proxy.TrapGetRV(name.Lexeme, this);
                return true;
            case ISharpTSOwnPropertyObject ownPropertyObject:
                value = RuntimeValue.FromBoxed(GetPropertyValue(ownPropertyObject, name.Lexeme));
                return true;
            case BuiltInMethod nativeMethod:
                value = RuntimeValue.FromBoxed(GetPropertyValue(nativeMethod, name.Lexeme));
                return true;
            case SharpTSClass klass:
                value = RuntimeValue.FromBoxed(EvaluateGetOnClass(klass, name.Lexeme));
                return true;
            case SharpTSInstance instance:
                instance.SetInterpreter(this);
                value = instance.GetRV(name);
                return true;
            case SharpTSObject simpleObj:
                value = RuntimeValue.FromBoxed(GetPropertyValue(simpleObj, name.Lexeme));
                return true;
            case DotNetInstance external:
                value = RuntimeValue.FromBoxed(external.GetMember(name.Lexeme));
                return true;
            default:
                value = RuntimeValue.Undefined;
                return false;
        }
    }

    /// <summary>
    /// Attempts to set a property value on an object-like runtime value.
    /// Handles <see cref="SharpTSInstance"/>, <see cref="SharpTSObject"/>, and <see cref="SharpTSClass"/> (static properties).
    /// </summary>
    /// <param name="obj">The object to set the property on.</param>
    /// <param name="name">The property name (as a Token for instance access).</param>
    /// <param name="value">The value to set.</param>
    /// <returns><c>true</c> if the property was set; otherwise <c>false</c>.</returns>
    private bool TrySetProperty(object? obj, Token name, object? value)
    {
        if (UsesPrimitivePrototypePropertyReads(obj) || UsesNonextensibleBuiltInPrototypeWrite(obj))
        {
            SetOwnPropertyObjectValue(obj!, name.Lexeme, value, _environment.IsStrictMode);
            return true;
        }
        switch (obj)
        {
            case VmInputPropertyView inputView:
                if (!inputView.CanWrite) return TrySetProperty(inputView.Original, name, value);
                WriteVmInputProperty(inputView, name.Lexeme, value, _environment.IsStrictMode);
                return true;
            case SharpTSObjectNamespace objectNamespace:
                SetOwnPropertyObjectValue(objectNamespace, name.Lexeme, value, _environment.IsStrictMode);
                return true;
            case SharpTSObjectPrototype objectPrototype:
                SetOwnPropertyObjectValue(objectPrototype, name.Lexeme, value, _environment.IsStrictMode);
                return true;
            case SharpTSStringPrototype stringPrototype:
                SetOwnPropertyObjectValue(stringPrototype, name.Lexeme, value, _environment.IsStrictMode);
                return true;
            case SharpTSTypedArray typedArray when typedArray.UsesOrdinaryNamedPropertyLookup(name.Lexeme):
                SetOwnPropertyObjectValue(typedArray, name.Lexeme, value, _environment.IsStrictMode);
                return true;
            case SharpTSProxy proxy:
                proxy.TrapSet(name.Lexeme, value, this);
                return true;
            case ISharpTSOwnPropertyObject ownPropertyObject:
                SetOwnPropertyObjectValue(ownPropertyObject, name.Lexeme, value, _environment.IsStrictMode);
                return true;
            case BuiltInMethod nativeMethod:
                SetOwnPropertyObjectValue(nativeMethod, name.Lexeme, value, _environment.IsStrictMode);
                return true;
            case SharpTSClass klass:
                if (!TryAssignThroughClassDescriptor(klass, name.Lexeme, value, _environment.IsStrictMode))
                    klass.SetStaticProperty(name.Lexeme, value, _environment.IsStrictMode);
                return true;
            case SharpTSInstance instance:
                instance.SetInterpreter(this);
                instance.Set(name, value);
                return true;
            case SharpTSObject simpleObj:
                EvaluateSetOnObject(new Expr.Set(null!, name, null!), simpleObj, value);
                return true;
            case SharpTSGlobalThis globalThis:
                globalThis.SetProperty(name.Lexeme, value);
                return true;
            case DotNetInstance external:
                external.SetMember(name.Lexeme, value, this);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Attempts to read an indexed property from a canonical property target,
    /// array-like value or CLR indexer.
    /// </summary>
    /// <param name="obj">The indexed target.</param>
    /// <param name="index">The raw property key or numeric array index.</param>
    /// <param name="value">The retrieved value if successful.</param>
    /// <returns><c>true</c> if the element was found; otherwise <c>false</c>.</returns>
    private bool TryGetIndex(object? obj, object? index, out object? value)
    {
        if (obj is SharpTSTypedArray typedArray
            && (index is double || RuntimeValue.FromBoxed(index).IsObject))
        {
            value = ReadTypedArrayReferenceValue(typedArray, TypedArrayReferenceKey(index));
            return true;
        }
        if (obj is VmInputPropertyView inputView)
        {
            if (!inputView.CanWrite) return TryGetIndex(inputView.Original, index, out value);
            object key = ToPropertyKey(index);
            if (key is not string name) return TryGetIndex(inputView.Original, key, out value);
            value = inputView.Read(name);
            return true;
        }
        if (UsesArrayUpdateReference(obj, index))
        {
            value = GetOwnPropertyObjectValue(obj!, ToPropertyKey(index));
            return true;
        }
        if (ResolveGlobalIndexTarget(obj, index) is { } global)
        {
            value = GetPropertyValue(global.Target, global.Key);
            return true;
        }
        if (HasCanonicalIndexProperties(obj) || UsesPrimitivePrototypePropertyReads(obj)
            || UsesNonextensibleBuiltInPrototypeStringIndex(obj, index)
            || UsesTypedArrayOrdinaryIndex(obj, index))
        {
            value = GetOwnPropertyObjectValue(obj!, ToPropertyKey(index));
            return true;
        }
        if (obj is DotNetInstance external && external.HasReadableIndexer)
        {
            value = external.GetIndex(index, this);
            return true;
        }
        value = null;
        return false;
    }

    /// <summary>
    /// Attempts to write an indexed property on a canonical property target,
    /// array-like value or CLR indexer.
    /// </summary>
    /// <param name="obj">The indexed target.</param>
    /// <param name="index">The raw property key or numeric array index.</param>
    /// <param name="value">The value to set.</param>
    /// <returns><c>true</c> if the element was set; otherwise <c>false</c>.</returns>
    private bool TrySetIndex(object? obj, object? index, object? value)
    {
        if (obj is SharpTSTypedArray typedArray
            && (index is double || RuntimeValue.FromBoxed(index).IsObject))
        {
            WriteTypedArrayReferenceValue(typedArray, TypedArrayReferenceKey(index), value, _environment.IsStrictMode);
            return true;
        }
        if (obj is VmInputPropertyView inputView)
        {
            if (!inputView.CanWrite) return TrySetIndex(inputView.Original, index, value);
            PerformIndexSet(inputView, index, value);
            return true;
        }
        if (UsesArrayUpdateReference(obj, index))
        {
            PerformIndexSet(obj, index, value);
            return true;
        }
        if (ResolveGlobalIndexTarget(obj, index) is { } global)
        {
            SetGlobalPropertyValue(global.Target, global.Key, value, _environment.IsStrictMode);
            return true;
        }
        if (HasCanonicalIndexProperties(obj) || UsesNonextensibleBuiltInPrototypeStringIndex(obj, index)
            || UsesTypedArrayOrdinaryIndex(obj, index)
            || UsesPrimitivePrototypePropertyReads(obj)
            || (UsesExplicitPrimitivePrototypeLink(obj) && index is string or SharpTSSymbol))
        {
            SetOwnPropertyObjectValue(obj!, ToPropertyKey(index), value, _environment.IsStrictMode);
            return true;
        }
        if (obj is DotNetInstance external && external.HasWritableIndexer)
        {
            external.SetIndex(index, value, this);
            return true;
        }
        return false;
    }

    // Compound/logical/update references retain the raw key until each phase.
    // Raw numbers must become property keys before selecting physical storage.
    private static bool UsesArrayRawIndexReference(object? target, object? key)
        => target is SharpTSArray && (key is double || RuntimeValue.FromBoxed(key).IsObject);

    private static bool UsesArrayUpdateReference(object? target, object? key)
        => UsesArrayRawIndexReference(target, key)
            || target is SharpTSArray && key is string name && PropertySemantics.TryGetArrayIndex(name, out _);

    private static bool HasArrayObjectKey(object? target, object? key)
        => target is SharpTSArray && RuntimeValue.FromBoxed(key).IsObject;

    private static bool UsesPrimitivePrototypePropertyReads(object? target)
        => target is SharpTSStringPrototype or SharpTSNumberPrototype or SharpTSBooleanPrototype;

    private static bool UsesExplicitPrimitivePrototypeLink(object? target)
        => target is SharpTSNumberPrototype { HasExplicitPrototype: true }
            or SharpTSBooleanPrototype { HasExplicitPrototype: true };

    private static bool UsesNonextensibleBuiltInPrototypeStringIndex(object? target, object? key)
        => key is string && UsesNonextensibleBuiltInPrototypeWrite(target);

    private static bool UsesTypedArrayOrdinaryIndex(object? target, object? key)
        => target is SharpTSTypedArray typedArray && (key is SharpTSSymbol
            || key is string name && typedArray.UsesOrdinaryNamedPropertyLookup(name));

    private bool HasCanonicalIndexProperties(object? target)
        => target is ISharpTSOwnPropertyObject or SharpTSObject or SharpTSObjectNamespace or SharpTSObjectPrototype
            || FunctionObjectProperties.TryGetStorage(target, this, out _);

    // Callers supply an already normalized string or Symbol property key.
    private object? GetOwnPropertyObjectValue(object target, object key)
        => key is SharpTSSymbol symbol
            ? GetSymbolPropertyValue(target, symbol)
            : GetPropertyValue(target, (string)key);

    #endregion

    #region Increment/Decrement Helpers

    /// <summary>
    /// Evaluates an increment or decrement operation on any valid l-value.
    /// Consolidates prefix (++x, --x) and postfix (x++, x--) increment logic.
    /// </summary>
    /// <param name="operand">The l-value expression to increment/decrement.</param>
    /// <param name="delta">The amount to add (+1 for increment, -1 for decrement).</param>
    /// <param name="returnOld">If <c>true</c>, returns the old value (postfix); otherwise returns the new value (prefix).</param>
    /// <returns>The old or new value depending on <paramref name="returnOld"/>.</returns>
    /// <exception cref="Exception">Thrown if the operand is not a valid l-value.</exception>
    private RuntimeValue EvaluateIncrement(Expr operand, double delta, bool returnOld)
    {
        switch (operand)
        {
            case Expr.Variable variable:
                return IncrementVariable(variable, delta, returnOld);

            case Expr.GetPrivate field:
                return IncrementPrivateField(Evaluate(field.Object), field.Name.Lexeme, delta, returnOld);

            case Expr.Get get:
                return IncrementProperty(Evaluate(get.Object), get.Name, delta, returnOld);

            case Expr.GetIndex getIndex:
            {
                object? obj = Evaluate(getIndex.Object);
                object? index = Evaluate(getIndex.Index);
                return IncrementIndex(obj, index, delta, returnOld);
            }
        }

        throw new InterpreterException("Invalid increment operand.");
    }

    /// <summary>
    /// Async counterpart of <see cref="EvaluateIncrement"/>. Resolves the operand's
    /// receiver (and index) through the async-aware evaluator so an <c>await</c> or
    /// thenable in the receiver/index — e.g. <c>(await foo()).n++</c>, <c>arr[await i()]--</c> —
    /// is awaited rather than routed to the synchronous <c>VisitAwait</c>, which throws
    /// "'await' can only be used inside async functions." The read-modify-write itself is
    /// identical to the synchronous path. See issue #451.
    /// </summary>
    private async Task<RuntimeValue> EvaluateIncrementAsync(Expr operand, double delta, bool returnOld)
    {
        switch (operand)
        {
            case Expr.Variable variable:
                return IncrementVariable(variable, delta, returnOld);

            case Expr.GetPrivate field:
                return IncrementPrivateField((await EvaluateAsync(field.Object)).ToObject(), field.Name.Lexeme, delta, returnOld);

            case Expr.Get get:
                return IncrementProperty((await EvaluateAsync(get.Object)).ToObject(), get.Name, delta, returnOld);

            case Expr.GetIndex getIndex:
            {
                object? obj = (await EvaluateAsync(getIndex.Object)).ToObject();
                object? index = (await EvaluateAsync(getIndex.Index)).ToObject();
                return IncrementIndex(obj, index, delta, returnOld);
            }
        }

        throw new InterpreterException("Invalid increment operand.");
    }

    /// <summary>Increments a variable l-value, returning the old or new value.</summary>
    private RuntimeValue IncrementVariable(Expr.Variable variable, double delta, bool returnOld)
    {
        var selected = SelectVariableAssignment(variable.Name, variable);
        RuntimeValue oldValue = ReadSelectedVariable(selected, variable.Name, variable);
        if (TryEvaluateDotNetIncrement(
                oldValue,
                delta > 0 ? TokenType.PLUS_PLUS : TokenType.MINUS_MINUS,
                out var clrValue))
        {
            AssignSelectedVariable(selected, variable.Name, clrValue);
            return returnOld ? oldValue : clrValue;
        }
        oldValue = ToNumericRV(oldValue);
        if (oldValue.IsBigInt)
        {
            var newBigInt = new SharpTSBigInt(
                oldValue.AsBigInt().Value + (delta > 0 ? 1 : -1));
            AssignSelectedVariable(selected, variable.Name, RuntimeValue.FromBigInt(newBigInt));
            return returnOld ? oldValue : RuntimeValue.FromBigInt(newBigInt);
        }

        double current = oldValue.AsNumber();
        double newValue = current + delta;
        AssignSelectedVariable(selected, variable.Name, RuntimeValue.FromNumber(newValue));
        return RuntimeValue.FromNumber(returnOld ? current : newValue);
    }

    private bool TryEvaluateDotNetIncrement(
        RuntimeValue current,
        TokenType token,
        out RuntimeValue result)
    {
        if (!current.IsObject || current.ToObject() is not SharpTS.Runtime.DotNet.DotNetInstance instance)
        {
            result = default;
            return false;
        }

        var methods = SharpTS.Runtime.DotNet.DotNetOperatorResolver.GetIncrementCandidates(
            token, instance.Type);
        if (methods.Length == 0)
        {
            result = default;
            return false;
        }

        var arguments = new List<object?> { instance };
        var candidate = SharpTS.Runtime.DotNet.DotNetMethodResolver.ResolveMethod(
            methods, arguments);
        var method = (System.Reflection.MethodInfo)candidate.Method;
        var invokeArgs = SharpTS.Runtime.DotNet.DotNetMethod.BuildInvokeArgs(
            method.GetParameters(), arguments, candidate, this);
        object? value = SharpTS.Runtime.DotNet.DotNetInstance.InvokeWithMapping(
            () => method.Invoke(null, invokeArgs));
        result = RuntimeValue.FromBoxed(
            SharpTS.Runtime.DotNet.DotNetMarshaller.WrapReturn(value, method.ReturnType));
        return true;
    }

    /// <summary>
    /// Increments a property l-value on an already-resolved receiver. Shared by the
    /// synchronous and async increment paths so the read-modify-write semantics stay identical.
    /// </summary>
    private RuntimeValue IncrementProperty(object? obj, Token name, double delta, bool returnOld)
    {
        if (TryGetProperty(obj, name, out object? currentObj))
        {
            RuntimeValue oldValue = RuntimeValue.FromBoxed(currentObj);
            if (TryEvaluateDotNetIncrement(
                    oldValue,
                    delta > 0 ? TokenType.PLUS_PLUS : TokenType.MINUS_MINUS,
                    out RuntimeValue externalValue) &&
                TrySetProperty(obj, name, externalValue.ToObject()))
            {
                return returnOld ? oldValue : externalValue;
            }
            // Conversion can run guest code or throw. Complete it once, before
            // writing, and retain its Number/BigInt result for postfix return.
            oldValue = ToNumericRV(oldValue);
            if (oldValue.IsBigInt)
            {
                var newBigInt = new SharpTSBigInt(
                    oldValue.AsBigInt().Value + (delta > 0 ? 1 : -1));
                if (TrySetProperty(obj, name, newBigInt))
                    return returnOld ? oldValue : RuntimeValue.FromBigInt(newBigInt);
            }

            double current = oldValue.AsNumber();
            double newValue = current + delta;
            if (TrySetProperty(obj, name, newValue))
            {
                return RuntimeValue.FromNumber(returnOld ? current : newValue);
            }
        }

        throw new InterpreterException("Invalid increment operand.");
    }

    /// <summary>
    /// Increments an indexed l-value on an already-resolved receiver/index. Shared by the
    /// synchronous and async increment paths so the read-modify-write semantics stay identical.
    /// </summary>
    private RuntimeValue IncrementIndex(object? obj, object? index, double delta, bool returnOld)
    {
        // A present Number data element needs no guest ToNumeric call. The
        // guarded write still admits only ordinary writable dense storage;
        // every other representation retains the reference operations below.
        if (obj is SharpTSArray array && array is not SharpTSArguments && !array.IsFrozen
            && index is double number && double.IsFinite(number)
            && number >= 0 && number <= SharpTSArray.MaxWriteIndex && Math.Truncate(number) == number
            && array.TryGetPresentDataIndexRV((long)number, out var denseOld)
            && denseOld.Kind == ValueKind.Number)
        {
            var denseNew = RuntimeValue.FromNumber(denseOld.AsNumberUnsafe() + delta);
            if (array.TrySetDenseDataIndex((long)number, denseNew))
                return returnOld ? denseOld : denseNew;
        }

        // Retain the evaluated key expression. GetValue and PutValue each
        // convert an object key, so the write may select a different property.
        if (TryGetIndex(obj, index, out object? currentObj))
        {
            RuntimeValue oldValue = RuntimeValue.FromBoxed(currentObj);
            if (TryEvaluateDotNetIncrement(
                    oldValue,
                    delta > 0 ? TokenType.PLUS_PLUS : TokenType.MINUS_MINUS,
                    out RuntimeValue externalValue) &&
                TrySetIndex(obj, index, externalValue.ToObject()))
            {
                return returnOld ? oldValue : externalValue;
            }
            oldValue = ToNumericRV(oldValue);
            if (oldValue.IsBigInt)
            {
                var newBigInt = new SharpTSBigInt(
                    oldValue.AsBigInt().Value + (delta > 0 ? 1 : -1));
                if (TrySetIndex(obj, index, newBigInt))
                    return returnOld ? oldValue : RuntimeValue.FromBigInt(newBigInt);
            }

            double current = oldValue.AsNumber();
            double newValue = current + delta;
            if (TrySetIndex(obj, index, newValue))
            {
                return RuntimeValue.FromNumber(returnOld ? current : newValue);
            }
        }

        throw new InterpreterException("Invalid increment operand.");
    }

    #endregion

    #region Scope Management

    /// <summary>
    /// Creates a scoped environment that automatically restores the previous environment on disposal.
    /// Use with <c>using</c> statement to ensure proper scope cleanup.
    /// </summary>
    /// <param name="newEnvironment">The new environment to use within the scope.</param>
    /// <returns>A disposable scope guard that restores the environment on disposal.</returns>
    /// <example>
    /// <code>
    /// using (PushScope(new RuntimeEnvironment(_environment)))
    /// {
    ///     // Execute statements in new scope
    /// }
    /// // Previous environment automatically restored
    /// </code>
    /// </example>
    private ScopedEnvironment PushScope(RuntimeEnvironment newEnvironment)
    {
        return new ScopedEnvironment(this, newEnvironment);
    }

    /// <summary>
    /// A disposable scope guard that manages environment switching.
    /// </summary>
    private readonly struct ScopedEnvironment : IDisposable
    {
        private readonly Interpreter _interpreter;
        private readonly ExecutionFrame _previous;

        public ScopedEnvironment(Interpreter interpreter, RuntimeEnvironment newEnvironment)
        {
            _interpreter = interpreter;
            _previous = interpreter.CurrentExecutionFrame;
            interpreter._environment = newEnvironment;
        }

        public void Dispose()
        {
            var current = _interpreter.CurrentExecutionFrame;
            if (ReferenceEquals(current, _previous) && !_interpreter._isDisposed) return;
            if (ReferenceEquals(current.YieldCallback, _previous.YieldCallback) &&
                ReferenceEquals(current.AsyncGenerator, _previous.AsyncGenerator))
            {
                // The immutable caller frame is still valid for this execution context.
                _interpreter.CurrentExecutionFrame = _previous;
            }
            else
            {
                _interpreter._environment = _previous.Environment;
            }
        }
    }

    /// <summary>
    /// Creates a scoped context for script execution that saves/restores environment and current module.
    /// Use with <c>using</c> statement to ensure proper context cleanup.
    /// </summary>
    /// <param name="newEnvironment">The new environment to use within the scope.</param>
    /// <param name="newModule">The new current module to use within the scope.</param>
    /// <returns>A disposable scope guard that restores the previous context on disposal.</returns>
    private ScopedScriptContext PushScriptContext(RuntimeEnvironment newEnvironment, ParsedModule? newModule)
    {
        return new ScopedScriptContext(this, newEnvironment, newModule);
    }

    /// <summary>
    /// A disposable scope guard that manages environment and module context switching for script execution.
    /// </summary>
    private readonly struct ScopedScriptContext : IDisposable
    {
        private readonly Interpreter _interpreter;
        private readonly RuntimeEnvironment _previousEnvironment;
        private readonly ParsedModule? _previousModule;

        public ScopedScriptContext(Interpreter interpreter, RuntimeEnvironment newEnvironment, ParsedModule? newModule)
        {
            _interpreter = interpreter;
            _previousEnvironment = interpreter._environment;
            _previousModule = interpreter._currentModule;
            newEnvironment.ModulePath = newModule?.Path;
            interpreter._environment = newEnvironment;
            interpreter._currentModule = newModule;
        }

        public void Dispose()
        {
            _interpreter._environment = _previousEnvironment;
            _interpreter._currentModule = _previousModule;
        }
    }

    /// <summary>
    /// Creates a scoped context for module execution that saves/restores environment, current module, and module instance.
    /// Use with <c>using</c> statement to ensure proper context cleanup.
    /// </summary>
    /// <param name="newEnvironment">The new environment to use within the scope.</param>
    /// <param name="newModule">The new current module to use within the scope.</param>
    /// <param name="newModuleInstance">The new module instance to use within the scope.</param>
    /// <returns>A disposable scope guard that restores the previous context on disposal.</returns>
    private ScopedModuleContext PushModuleContext(RuntimeEnvironment newEnvironment, ParsedModule? newModule, ModuleInstance? newModuleInstance)
    {
        return new ScopedModuleContext(this, newEnvironment, newModule, newModuleInstance);
    }

    /// <summary>
    /// A disposable scope guard that manages full module context switching (environment, module, and module instance).
    /// </summary>
    private readonly struct ScopedModuleContext : IDisposable
    {
        private readonly Interpreter _interpreter;
        private readonly RuntimeEnvironment _previousEnvironment;
        private readonly ParsedModule? _previousModule;
        private readonly ModuleInstance? _previousModuleInstance;

        public ScopedModuleContext(Interpreter interpreter, RuntimeEnvironment newEnvironment, ParsedModule? newModule, ModuleInstance? newModuleInstance)
        {
            _interpreter = interpreter;
            _previousEnvironment = interpreter._environment;
            _previousModule = interpreter._currentModule;
            _previousModuleInstance = interpreter._currentModuleInstance;
            newEnvironment.ModulePath = newModule?.Path;
            interpreter._environment = newEnvironment;
            interpreter._currentModule = newModule;
            interpreter._currentModuleInstance = newModuleInstance;
        }

        public void Dispose()
        {
            _interpreter._environment = _previousEnvironment;
            _interpreter._currentModule = _previousModule;
            _interpreter._currentModuleInstance = _previousModuleInstance;
        }
    }

    #endregion

    #region Promise Helpers

    /// <summary>
    /// Creates a Promise from an executor function following the JavaScript Promise constructor pattern.
    /// The executor is called immediately with (resolve, reject) callbacks.
    /// </summary>
    /// <param name="executor">The executor function that receives resolve and reject callbacks.</param>
    /// <returns>A SharpTSPromise that will be resolved or rejected based on the executor's behavior.</returns>
    private SharpTSPromise CreatePromiseFromExecutor(object? executor, SharpTSBuiltInConstructor? constructor = null)
    {
        if (executor is not ISharpTSCallable callable)
        {
            throw new Runtime.Exceptions.ThrowException(new SharpTSTypeError("Promise executor must be callable."));
        }

        // The executor wiring (host resolve/reject callbacks, promise
        // flattening, throw-to-rejection) is shared with the Promise
        // subclass bridge's super(executor) path (#242).
        var tcs = new TaskCompletionSource<object?>();
        SharpTSPromiseClass.RunExecutor(this, callable, tcs);
        return new SharpTSPromise(tcs.Task) { IntrinsicConstructor = constructor ?? PromiseGlobalValue };
    }

    #endregion
}
