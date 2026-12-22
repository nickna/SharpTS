using SharpTS.Compilation;
using SharpTS.Execution;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;

namespace SharpTS.Runtime.Types;

/// <summary>
/// Runtime wrapper for JavaScript Proxy objects.
/// Supports handler traps: get, set, has, deleteProperty, apply, construct.
/// </summary>
public class SharpTSProxy : ISharpTSCallable
{
    private readonly object _target;
    private object? _handler;
    private bool _isRevoked;

    // Bound recursive GET before CLR exception dispatch exhausts the native stack.
    // Entered scopes balance through abrupt completion and share the real thread stack.
    private const int MaximumGetDepth = 256;
    [ThreadStatic] private static int _getDepth;

    /// <summary>Typed exception transport for the standalone Proxy GET bridge.</summary>
    public static string[]? GetPropertyErrorInfo(Exception exception)
        => exception is ThrowException thrown ? thrown.Value switch
        {
            SharpTSRangeError error => ["RangeError", error.Message],
            SharpTSTypeError error => ["TypeError", error.Message],
            _ => null
        } : null;

    private GetScope EnterGet()
    {
        EnsureNotRevoked();
        if (_getDepth >= MaximumGetDepth)
            throw new ThrowException(new SharpTSRangeError("Maximum call stack size exceeded"));
        _getDepth++;
        return default;
    }

    private readonly struct GetScope : IDisposable
    {
        public void Dispose() => _getDepth--;
    }

    private static bool IsUndefinedLike(object? value)
        => value is SharpTSUndefined
            || value?.GetType().Name == "$Undefined";

    public object Target => _target;
    public bool IsRevoked => _isRevoked;

    public SharpTSProxy(object target, object handler)
    {
        ValidateObject(target, "target");
        ValidateObject(handler, "handler");
        _target = target;
        _handler = handler;
    }

    public void Revoke()
    {
        _isRevoked = true;
        _handler = null;
    }

    private void EnsureNotRevoked()
    {
        if (_isRevoked)
            throw new ThrowException(new SharpTSTypeError(
                "Cannot perform operation on a revoked proxy."));
    }

    private static void EnsureSufficientStack()
    {
        if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new ThrowException(new SharpTSRangeError("Maximum call stack size exceeded"));
    }

    private static void ValidateObject(object? value, string argName)
    {
        if (value == null || value is SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                $"Cannot create proxy with a non-object as {argName}."));
        if (value is string or bool or byte or sbyte or short or ushort or int
            or uint or long or ulong or float or double or decimal
            or System.Numerics.BigInteger or SharpTSSymbol or SharpTSBigInt)
            throw new ThrowException(new SharpTSTypeError(
                $"Cannot create proxy with a non-object as {argName}."));
    }

    private object? GetTrapCallable(string trapName, Interpreter? interpreter)
    {
        EnsureNotRevoked();
        EnsureSufficientStack();

        object? value = null;

        if (interpreter != null)
        {
            // GetMethod performs an ordinary [[Get]] on the handler. Going
            // through the interpreter preserves accessor side effects and
            // abrupt completions instead of reading the handler's backing
            // property store directly.
            value = interpreter.GetPropertyValue(_handler, trapName);
        }
        else if (_handler is SharpTSProxy proxy)
        {
            value = proxy.TrapGet(trapName, interpreter);
        }
        else if (_handler is SharpTSObject obj)
        {
            value = obj.GetProperty(trapName);
        }
        else if (_handler is SharpTSInstance inst)
        {
            var token = new Parsing.Token(Parsing.TokenType.IDENTIFIER, trapName, null, 0);
            try { value = inst.Get(token); }
            catch { return null; }
        }
        else if (_handler is Dictionary<string, object?> dict)
        {
            dict.TryGetValue(trapName, out value);
        }

        if (value == null || IsUndefinedLike(value))
            return null;

        if (RuntimeCallableDispatcher.IsCallable(value))
            return value;

        // Preserve the managed .NET interop fallback for arbitrary callable
        // objects. Known compiler-emitted functions are handled above.
        var invokeMethod = ManagedStructuralClrReflection.TryGetPublicMethodByName(
            value.GetType(), "Invoke");
        if (invokeMethod != null)
            return value;

        throw new ThrowException(new SharpTSTypeError(
            $"Proxy handler trap '{trapName}' is not callable"));
    }

    private object? GetTrapCallableCompiled(
        string trapName, Func<object, string, object?> ordinaryGet)
    {
        EnsureNotRevoked();
        EnsureSufficientStack();
        object? value = _handler is SharpTSProxy proxy
            ? proxy.TrapGetCompiled(
                trapName, proxy,
                (target, key, _) => ordinaryGet(target, (string)key),
                ordinaryGet, ordinaryGet,
                (_, _) => SharpTSUndefined.Instance)
            : ordinaryGet(_handler!, trapName);

        if (value == null || IsUndefinedLike(value)) return null;
        if (RuntimeCallableDispatcher.IsCallable(value)) return value;
        if (ManagedStructuralClrReflection.TryGetPublicMethodByName(
                value.GetType(), "Invoke") != null)
            return value;

        throw new ThrowException(new SharpTSTypeError(
            $"Proxy handler trap '{trapName}' is not callable"));
    }

    /// <summary>
    /// Invokes a trap function (either ISharpTSCallable, TSFunction, or Func delegate).
    /// </summary>
    private object? InvokeTrap(object trap, Interpreter? interp, List<object?> args)
    {
        if (trap is ISharpTSCallable callable && interp != null)
            return FunctionBuiltIns.CallWithThis(
                interp, callable, _handler, args);

        if (RuntimeCallableDispatcher.IsCallable(trap))
            return RuntimeCallableDispatcher.InvokeWithThis(
                interp, trap, _handler, args.ToArray());

        // Managed .NET interop fallback for arbitrary Invoke-shaped objects.
        // The emitted function path above no longer needs to inspect its
        // private _method field because InvokeWithThis owns that contract.
        var invokeMethod = ManagedStructuralClrReflection.TryGetPublicMethodByName(
            trap.GetType(), "Invoke");
        if (invokeMethod != null)
            return invokeMethod.Invoke(trap, [args.ToArray()]);

        throw new Exception("Runtime Error: Cannot invoke proxy trap.");
    }

    #region Trap Dispatch

    public object? TrapGet(string prop, Interpreter? interp)
        => TrapGet(prop, interp, interp != null ? this : null);

    /// <summary>
    /// Compiled-runtime get dispatch. The emitted runtime owns ordinary
    /// property lookup for compiler representations such as Task-backed
    /// promises, so an absent proxy trap must delegate back to it instead of
    /// BuiltInRegistry's interpreter-oriented fallback.
    /// </summary>
    public object? TrapGetCompiled(
        object prop,
        object? receiver,
        Func<object, object, object, object?> ordinaryGet,
        Func<object, string, object?> ordinaryHandlerGet,
        Func<object, string, object?> ordinaryFunctionGet,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor)
    {
        using var scope = EnterGet();
        var trap = GetTrapCallableCompiled("get", ordinaryHandlerGet);
        if (trap == null)
        {
            return _target is SharpTSProxy targetProxy
                ? targetProxy.TrapGetCompiled(
                    prop, receiver, ordinaryGet, ordinaryHandlerGet,
                    ordinaryFunctionGet,
                    ordinaryGetOwnPropertyDescriptor)
                : prop is string functionProperty && (functionProperty is "call" or "apply" or "bind")
                    && IsCallable
                    ? ordinaryFunctionGet(this, functionProperty)
                    : ordinaryGet(_target, prop, receiver!);
        }

        object? result = InvokeTrap(
            trap, null, [_target, prop, receiver]);
        ValidateGetTrapResultCompiled(
            prop, result, ordinaryGetOwnPropertyDescriptor);
        return result;
    }

    private void ValidateGetTrapResultCompiled(
        object propertyKey,
        object? result,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor)
    {
        object? targetDescriptor = _target is SharpTSProxy targetProxy
            ? targetProxy.TrapGetOwnPropertyDescriptorCompiled(
                propertyKey, ordinaryGetOwnPropertyDescriptor,
                _ => true, (_, _) => SharpTSUndefined.Instance)
            : ordinaryGetOwnPropertyDescriptor(_target, propertyKey);
        if (targetDescriptor == null || IsUndefinedLike(targetDescriptor)) return;

        var descriptor = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor);
        if (descriptor.Configurable) return;
        if (descriptor.HasValue && !descriptor.Writable
            && !PropertySemantics.SameValue(result, descriptor.Value))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy get trap must return the value of a fixed data property"));
        }
        if ((descriptor.HasGet || descriptor.HasSet)
            && IsUndefinedLike(descriptor.RawGet)
            && !IsUndefinedLike(result))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy get trap must return undefined for a fixed accessor without a getter"));
        }
    }

    /// <summary>
    /// Compiled-runtime keyed get dispatch. Unlike <see cref="TrapGetCompiled"/>,
    /// this preserves Symbol keys for the proxy trap and delegates ordinary
    /// lookup back to the emitted runtime's keyed-property implementation.
    /// </summary>
    public object? TrapGetIndexCompiled(
        object? prop,
        Func<object, object, object?> ordinaryGet,
        Func<object, string, object?> ordinaryHandlerGet,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor)
    {
        object propertyKey = prop is SharpTSSymbol
            || prop?.GetType().Name == "$TSSymbol"
                ? prop
                : prop?.ToString() ?? "";

        using var scope = EnterGet();
        var trap = GetTrapCallableCompiled("get", ordinaryHandlerGet);
        if (trap == null)
        {
            return _target is SharpTSProxy targetProxy
                ? targetProxy.TrapGetIndexCompiled(
                    propertyKey, ordinaryGet, ordinaryHandlerGet,
                    ordinaryGetOwnPropertyDescriptor)
                : ordinaryGet(_target, propertyKey);
        }

        object? result = InvokeTrap(trap, null, [_target, propertyKey, this]);
        ValidateGetTrapResultCompiled(
            propertyKey, result, ordinaryGetOwnPropertyDescriptor);
        return result;
    }

    internal object? TrapGet(
        string prop, Interpreter? interp, object? receiver)
    {
        using var scope = EnterGet();
        var trap = GetTrapCallable("get", interp);
        if (trap == null)
        {
            if (interp == null) return ForwardGet(prop, interp);
            return _target is SharpTSProxy targetProxy
                ? targetProxy.TrapGet(prop, interp, receiver)
                : interp.GetPropertyValue(_target, prop, receiver);
        }

        object? result = InvokeTrap(trap, interp, [_target, prop, receiver]);
        ValidateGetTrapResult(prop, result, interp);
        return result;
    }

    /// <summary>
    /// Symbol-keyed variant of <see cref="TrapGet(string, Interpreter?)"/>.
    /// Proxy traps observe the symbol itself as the property key; it must not be
    /// stringified before dispatch. When no trap exists, ordinary symbol lookup
    /// is forwarded to the target, including through nested proxies.
    /// </summary>
    internal object? TrapGet(SharpTSSymbol prop, Interpreter interp)
        => TrapGet(prop, interp, this);

    internal object? TrapGet(SharpTSSymbol prop, Interpreter interp, object receiver)
    {
        using var scope = EnterGet();
        var trap = GetTrapCallable("get", interp);
        if (trap == null)
            return interp.GetSymbolPropertyValue(_target, prop, receiver);

        object? result = InvokeTrap(trap, interp, [_target, prop, receiver]);
        ValidateGetTrapResult(prop, result, interp);
        return result;
    }

    private void ValidateGetTrapResult(
        object propertyKey, object? result, Interpreter? interpreter)
    {
        object? targetDescriptor = GetTargetOwnPropertyDescriptor(
            propertyKey, interpreter);
        if (targetDescriptor is null or SharpTSUndefined) return;

        var descriptor = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor);
        if (descriptor.Configurable) return;

        if (descriptor.HasValue && !descriptor.Writable
            && !PropertySemantics.SameValue(result, descriptor.Value))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy get trap must return the value of a fixed data property"));
        }
        if ((descriptor.HasGet || descriptor.HasSet)
            && (descriptor.RawGet == null || IsUndefinedLike(descriptor.RawGet))
            && result is not SharpTSUndefined)
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy get trap must return undefined for a fixed accessor without a getter"));
        }
    }

    /// <summary>
    /// Implements the proxy branch of ECMA-262 IsArray. Revoked proxies throw;
    /// otherwise classification recursively follows the final proxy target.
    /// </summary>
    internal bool HasVmInputArrayTarget()
    {
        EnsureNotRevoked();
        return _target is VmInputPropertyView { NativeRole: 1 }
            || _target is SharpTSProxy proxy && proxy.HasVmInputArrayTarget();
    }
    public bool HasArrayTarget()
    {
        EnsureNotRevoked();
        return _target is SharpTSArray or List<object?>
            || _target is SharpTSProxy proxy && proxy.HasArrayTarget();
    }

    /// <summary>ECMA-262 §10.5.1 [[GetPrototypeOf]].</summary>
    internal object? TrapGetPrototypeOf(Interpreter? interpreter)
    {
        var trap = GetTrapCallable("getPrototypeOf", interpreter);
        if (trap == null)
            return _target is SharpTSProxy proxy
                ? proxy.TrapGetPrototypeOf(interpreter)
                : ObjectBuiltIns.PrototypeOf(interpreter, _target);

        object? result = InvokeTrap(trap, interpreter, [_target]);
        if (result is SharpTSUndefined or string or bool or double or int or long
            or float or decimal or SharpTSSymbol or SharpTSBigInt
            or System.Numerics.BigInteger)
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy getPrototypeOf trap must return an object or null"));
        }

        if (TargetIsExtensible(_target, interpreter)) return result;

        object? targetPrototype = _target is SharpTSProxy targetProxy
            ? targetProxy.TrapGetPrototypeOf(interpreter)
            : ObjectBuiltIns.PrototypeOf(interpreter, _target);
        if (!ReferenceEquals(result, targetPrototype))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy getPrototypeOf trap result does not match the non-extensible target"));
        }
        return result;
    }

    /// <summary>
    /// Compiled-runtime [[GetPrototypeOf]] dispatch. Ordinary target operations
    /// are supplied by the emitted runtime so compiler-owned object shapes and
    /// integrity state participate in the Proxy invariant checks.
    /// </summary>
    public object? TrapGetPrototypeOfCompiled(
        Func<object, object?> ordinaryGetPrototypeOf,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, string, object?> ordinaryGet)
    {
        var trap = GetTrapCallableCompiled("getPrototypeOf", ordinaryGet);
        if (trap == null)
        {
            return _target is SharpTSProxy proxy
                ? proxy.TrapGetPrototypeOfCompiled(
                    ordinaryGetPrototypeOf, ordinaryIsExtensible, ordinaryGet)
                : ordinaryGetPrototypeOf(_target);
        }

        object? result = InvokeTrap(trap, null, [_target]);
        if (IsUndefinedLike(result)
            || result is string or bool or byte or sbyte or short or ushort
                or int or uint or long or ulong or float or double or decimal
                or System.Numerics.BigInteger or SharpTSSymbol or SharpTSBigInt
            || result?.GetType().Name is "$TSSymbol" or "$TSBigInt")
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy getPrototypeOf trap must return an object or null"));
        }

        if (ordinaryIsExtensible(_target)) return result;

        object? targetPrototype = _target is SharpTSProxy targetProxy
            ? targetProxy.TrapGetPrototypeOfCompiled(
                ordinaryGetPrototypeOf, ordinaryIsExtensible, ordinaryGet)
            : ordinaryGetPrototypeOf(_target);
        if (!ReferenceEquals(result, targetPrototype))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy getPrototypeOf trap result does not match the non-extensible target"));
        }
        return result;
    }

    /// <summary>ECMA-262 §10.5.2 [[SetPrototypeOf]].</summary>
    internal bool TrapSetPrototypeOf(Interpreter interpreter, object? prototype)
    {
        var trap = GetTrapCallable("setPrototypeOf", interpreter);
        if (trap == null)
            return ObjectBuiltIns.SetPrototypeOfTarget(interpreter, _target, prototype);

        bool result = ToBoolean(InvokeTrap(trap, interpreter, [_target, prototype]));
        if (!result) return false;

        bool targetIsExtensible = _target is SharpTSProxy targetProxy
            ? targetProxy.TrapIsExtensible(interpreter)
            : TargetIsExtensible(_target, interpreter);
        if (targetIsExtensible) return true;

        object? targetPrototype = _target is SharpTSProxy proxy
            ? proxy.TrapGetPrototypeOf(interpreter)
            : ObjectBuiltIns.PrototypeOf(interpreter, _target);
        if (!ReferenceEquals(prototype, targetPrototype))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy setPrototypeOf trap cannot change a non-extensible target"));
        }
        return true;
    }

    /// <summary>ECMA-262 §10.5.3 [[IsExtensible]].</summary>
    internal bool TrapIsExtensible(Interpreter? interpreter)
    {
        var trap = GetTrapCallable("isExtensible", interpreter);
        if (trap == null)
            return _target is SharpTSProxy proxy
                ? proxy.TrapIsExtensible(interpreter)
                : TargetIsExtensible(_target, interpreter);

        bool result = ToBoolean(InvokeTrap(trap, interpreter, [_target]));
        bool targetResult = _target is SharpTSProxy targetProxy
            ? targetProxy.TrapIsExtensible(interpreter)
            : TargetIsExtensible(_target, interpreter);
        if (result != targetResult)
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy isExtensible trap result does not match the target"));
        }
        return result;
    }

    public bool TrapIsExtensibleCompiled(
        Func<object, bool> ordinaryIsExtensible,
        Func<object, string, object?> ordinaryGet)
    {
        var trap = GetTrapCallableCompiled("isExtensible", ordinaryGet);
        if (trap == null)
        {
            return _target is SharpTSProxy proxy
                ? proxy.TrapIsExtensibleCompiled(
                    ordinaryIsExtensible, ordinaryGet)
                : ordinaryIsExtensible(_target);
        }

        bool result = ToBoolean(InvokeTrap(trap, null, [_target]));
        bool targetResult = _target is SharpTSProxy targetProxy
            ? targetProxy.TrapIsExtensibleCompiled(
                ordinaryIsExtensible, ordinaryGet)
            : ordinaryIsExtensible(_target);
        if (result != targetResult)
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy isExtensible trap result does not match the target"));
        }
        return result;
    }

    /// <summary>ECMA-262 §10.5.4 [[PreventExtensions]].</summary>
    internal bool TrapPreventExtensions(Interpreter interpreter)
    {
        var trap = GetTrapCallable("preventExtensions", interpreter);
        if (trap == null)
            return ObjectBuiltIns.PreventExtensionsTarget(interpreter, _target);

        bool result = ToBoolean(InvokeTrap(trap, interpreter, [_target]));
        if (!result) return false;
        if ((_target is SharpTSProxy proxy
                ? proxy.TrapIsExtensible(interpreter)
                : TargetIsExtensible(_target, interpreter)))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy preventExtensions trap returned true for an extensible target"));
        }
        return true;
    }

    /// <summary>
    /// Compiled-runtime [[PreventExtensions]] dispatch. Ordinary target
    /// operations are supplied by the emitted runtime so its descriptor-store
    /// state participates in the proxy invariant check.
    /// </summary>
    public bool TrapPreventExtensionsCompiled(
        Func<object, object?> ordinaryPreventExtensions,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, string, object?> ordinaryGet)
    {
        var trap = GetTrapCallableCompiled("preventExtensions", ordinaryGet);
        if (trap == null)
        {
            if (_target is SharpTSProxy proxy)
                return proxy.TrapPreventExtensionsCompiled(
                    ordinaryPreventExtensions, ordinaryIsExtensible, ordinaryGet);
            _ = ordinaryPreventExtensions(_target);
            return true;
        }

        bool result = ToBoolean(InvokeTrap(trap, null, [_target]));
        if (!result) return false;
        if (ordinaryIsExtensible(_target))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy preventExtensions trap returned true for an extensible target"));
        }
        return true;
    }

    public object? TrapSet(string prop, object? value, Interpreter? interp)
    {
        TrapSetProperty(prop, value, interp, interp != null ? this : null);
        return value;
    }

    /// <summary>
    /// Compiled-runtime [[Set]] dispatch. The ordinary-set and descriptor
    /// callbacks keep generated carrier semantics inside the emitted runtime,
    /// while preserving the original receiver through proxy forwarding.
    /// </summary>
    public bool TrapSetCompiled(
        object prop,
        object? value,
        object? receiver,
        Func<object, object, object, object, bool> ordinarySet,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, string, object?> ordinaryGet)
    {
        var trap = GetTrapCallableCompiled("set", ordinaryGet);
        if (trap == null)
        {
            return _target is SharpTSProxy targetProxy
                ? targetProxy.TrapSetCompiled(
                    prop, value, receiver, ordinarySet,
                    ordinaryGetOwnPropertyDescriptor, ordinaryGet)
                : ordinarySet(_target, prop, value!, receiver!);
        }

        bool result = ToBoolean(InvokeTrap(
            trap, null, [_target, prop, value, receiver]));
        if (!result) return false;

        object? targetDescriptor = _target is SharpTSProxy targetProxyForDescriptor
            ? targetProxyForDescriptor.TrapGetOwnPropertyDescriptorCompiled(
                prop, ordinaryGetOwnPropertyDescriptor,
                _ => true, ordinaryGet)
            : ordinaryGetOwnPropertyDescriptor(_target, prop);
        if (targetDescriptor is null || IsUndefinedLike(targetDescriptor))
            return true;

        var descriptor = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor);
        if (descriptor.Configurable) return true;
        if (descriptor.HasValue && !descriptor.Writable
            && !PropertySemantics.SameValue(value, descriptor.Value))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy set trap cannot change a fixed data property"));
        }
        if ((descriptor.HasGet || descriptor.HasSet)
            && (descriptor.RawSet == null || IsUndefinedLike(descriptor.RawSet)))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy set trap cannot assign to a fixed accessor without a setter"));
        }
        return true;
    }

    internal bool TrapSetProperty(
        object prop, object? value, Interpreter? interp, object? receiver)
    {
        var trap = GetTrapCallable("set", interp);
        if (trap == null)
        {
            if (_target is SharpTSProxy targetProxy)
                return targetProxy.TrapSetProperty(prop, value, interp, receiver);
            return ForwardOrdinarySet(prop, value, interp, receiver);
        }

        bool result = ToBoolean(InvokeTrap(
            trap, interp, [_target, prop, value, receiver]));
        if (!result) return false;

        object? targetDescriptor = GetTargetOwnPropertyDescriptor(prop, interp);
        if (targetDescriptor is null or SharpTSUndefined) return true;

        var descriptor = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor);
        if (descriptor.Configurable) return true;
        if (descriptor.HasValue && !descriptor.Writable
            && !PropertySemantics.SameValue(value, descriptor.Value))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy set trap cannot change a fixed data property"));
        }
        if ((descriptor.HasGet || descriptor.HasSet) && descriptor.Set == null)
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy set trap cannot assign to a fixed accessor without a setter"));
        }
        return true;
    }

    /// <summary>
    /// OrdinarySetWithOwnDescriptor for the proxy's target.  The receiver must
    /// remain the original proxy: defining directly on the target would bypass
    /// the receiver's getOwnPropertyDescriptor and defineProperty internal
    /// methods, which are observable when those operations are trapped.
    /// </summary>
    private bool ForwardOrdinarySet(
        object prop, object? value, Interpreter? interpreter, object? receiver)
    {
        if (interpreter == null)
        {
            // Legacy host-only forwarding supplies string keys. Interpreted
            // Symbol dispatch always retains its interpreter and receiver.
            ForwardSet((string)prop, value, interpreter);
            return true;
        }

        return OrdinarySet(interpreter, _target, prop, value, receiver);
    }

    internal static bool OrdinarySet(
        Interpreter interpreter,
        object target,
        object prop,
        object? value,
        object? receiver)
    {
        if (target is SharpTSProxy targetProxy)
            return targetProxy.TrapSetProperty(prop, value, interpreter, receiver);

        // Integer-indexed [[Set]] stops here for an invalid index on a
        // different Receiver, without converting the value or probing Receiver.
        if (!ReferenceEquals(target, receiver) && target is SharpTSTypedArray array
            && prop is string indexKey && array.IsInvalidCanonicalIndex(indexKey))
            return true;

        SharpTSPropertyDescriptor? ownDescriptor =
            GetOwnPropertyDescriptorForSet(interpreter, target, prop);
        // Implicit TypedArray metadata is inherited and read-only. Own
        // descriptors and explicit prototype chains retain their own behavior.
        if (ownDescriptor is null
            && prop is "length" or "byteLength" or "byteOffset" or "buffer" or "BYTES_PER_ELEMENT"
            && target is SharpTSTypedArray { HasExplicitPrototype: false })
            return false;
        if (ownDescriptor == null)
        {
            object? parent = ObjectBuiltIns.PrototypeOf(interpreter, target);
            if (parent is not null and not SharpTSUndefined)
                return OrdinarySet(interpreter, parent, prop, value, receiver);
        }

        SharpTSPropertyDescriptor descriptor;
        if (ownDescriptor == null)
        {
            descriptor = new SharpTSPropertyDescriptor
            {
                Writable = true,
                Enumerable = true,
                Configurable = true,
                HasValue = true,
                HasWritable = true,
                HasEnumerable = true,
                HasConfigurable = true,
            };
        }
        else
        {
            descriptor = ownDescriptor;
        }

        if (descriptor.HasValue)
        {
            if (!descriptor.Writable || !IsObjectValue(receiver))
                return false;

            var existingDescriptor = GetOwnPropertyDescriptorForSet(interpreter, receiver!, prop);
            bool receiverHasProperty = existingDescriptor != null;
            if (receiverHasProperty)
            {
                if (existingDescriptor!.HasGet || existingDescriptor.HasSet
                    || !existingDescriptor.Writable)
                    return false;
            }

            var valueDescriptor = new SharpTSPropertyDescriptor
            {
                Value = value,
                HasValue = true,
            };
            if (!receiverHasProperty)
            {
                valueDescriptor.Writable = true;
                valueDescriptor.HasWritable = true;
                valueDescriptor.Enumerable = true;
                valueDescriptor.HasEnumerable = true;
                valueDescriptor.Configurable = true;
                valueDescriptor.HasConfigurable = true;
            }

            if (receiver is SharpTSProxy receiverProxyForDefine)
                return receiverProxyForDefine.TrapDefineConvertedProperty(prop, valueDescriptor, interpreter);

            try
            {
                return ObjectBuiltIns.DefinePropertyOnProxyTarget(
                    interpreter, receiver!, prop, ObjectBuiltIns.ToPartialDescriptorObject(valueDescriptor));
            }
            catch (Exception ex) when (ex.Message.StartsWith(
                "TypeError: Cannot define property '",
                StringComparison.Ordinal))
            {
                return false;
            }
            catch (ThrowException error) when (prop is SharpTSSymbol
                && error.Value is SharpTSTypeError { Message: "Cannot redefine symbol property" })
            {
                // Object.defineProperty translates a refused Symbol definition
                // into TypeError; OrdinarySet reports that refusal as false.
                return false;
            }
        }

        if (descriptor.Set == null) return false;
        FunctionBuiltIns.CallWithThis(
            interpreter, descriptor.Set, receiver, [value]);
        return true;
    }

    private static SharpTSPropertyDescriptor? GetOwnPropertyDescriptorForSet(
        Interpreter interpreter, object target, object prop)
    {
        object? descriptorObject;
        if (target is SharpTSProxy proxy)
        {
            descriptorObject = prop is SharpTSSymbol symbol
                ? proxy.TrapGetOwnPropertyDescriptor(symbol, interpreter)
                : proxy.TrapGetOwnPropertyDescriptor((string)prop, interpreter);
        }
        else if (target is ISharpTSOwnPropertyObject ownPropertyObject)
        {
            return prop is SharpTSSymbol symbol
                ? ownPropertyObject.OwnProperties.GetOwnPropertyDescriptor(symbol)
                : ownPropertyObject.OwnProperties.GetOwnPropertyDescriptor((string)prop);
        }
        else if (prop is SharpTSSymbol numberSymbol
            && target is SharpTSNumberPrototype numberPrototype)
        {
            return numberPrototype.GetOwnSymbolPropertyDescriptor(numberSymbol);
        }
        else if (prop is SharpTSSymbol booleanSymbol
            && target is SharpTSBooleanPrototype booleanPrototype)
        {
            return booleanPrototype.GetOwnSymbolPropertyDescriptor(booleanSymbol);
        }
        else if (prop is SharpTSSymbol prototypeSymbol
            && target is SharpTSObjectPrototype objectPrototype)
        {
            return objectPrototype.GetOwnSymbolPropertyDescriptor(prototypeSymbol);
        }
        else if (prop is string name)
        {
            return ObjectBuiltIns.OwnPropertyDescriptorOf(interpreter, target, name);
        }
        else if (target is ISharpTSFunctionObject function)
        {
            return FunctionObjectProperties.GetProperties(function, interpreter)
                .GetOwnPropertyDescriptor((SharpTSSymbol)prop);
        }
        else
        {
            descriptorObject = ObjectBuiltIns.RuntimeGetOwnPropertyDescriptorInRealm(interpreter, target, prop);
        }
        return descriptorObject is null or SharpTSUndefined
            ? null
            : SharpTSPropertyDescriptor.FromAnyObject(descriptorObject);
    }

    private static bool IsObjectValue(object? value)
        => value is not (null or SharpTSUndefined or string or bool or byte
            or sbyte or short or ushort or int or uint or long or ulong or float
            or double or decimal or System.Numerics.BigInteger or SharpTSBigInt
            or SharpTSSymbol)
            && value.GetType().Name is not ("$Undefined" or "$TSSymbol" or "$TSBigInt");

    public bool TrapHas(string prop, Interpreter? interp)
        => TrapHasCore(prop, interp);

    /// <summary>
    /// Compiled-runtime [[HasProperty]] dispatch. When no handler trap exists,
    /// ordinary lookup is delegated back to the emitted runtime so compiler
    /// carriers such as <c>List&lt;object?&gt;</c> retain their indexed semantics.
    /// </summary>
    public bool TrapHasCompiled(
        object prop,
        Func<object, object, bool> ordinaryHas,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, string, object?> ordinaryGet)
    {
        var trap = GetTrapCallableCompiled("has", ordinaryGet);
        if (trap == null)
        {
            return _target is SharpTSProxy targetProxy
                ? targetProxy.TrapHasCompiled(
                    prop, ordinaryHas, ordinaryGetOwnPropertyDescriptor,
                    ordinaryIsExtensible, ordinaryGet)
                : ordinaryHas(_target, prop);
        }

        bool result = ToBoolean(InvokeTrap(trap, null, [_target, prop]));
        if (result) return true;

        object? targetDescriptor = _target is SharpTSProxy descriptorProxy
            ? descriptorProxy.TrapGetOwnPropertyDescriptorCompiled(
                prop, ordinaryGetOwnPropertyDescriptor,
                ordinaryIsExtensible, ordinaryGet)
            : ordinaryGetOwnPropertyDescriptor(_target, prop);
        if (targetDescriptor == null || IsUndefinedLike(targetDescriptor))
            return false;

        var descriptor = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor);
        if (!descriptor.Configurable)
            throw new ThrowException(new SharpTSTypeError(
                "Proxy has trap cannot hide a non-configurable property"));

        if (!ordinaryIsExtensible(_target))
            throw new ThrowException(new SharpTSTypeError(
                "Proxy has trap cannot hide a property on a non-extensible target"));

        return false;
    }

    internal bool TrapHas(SharpTSSymbol prop, Interpreter interp)
        => TrapHasCore(prop, interp);

    private bool TrapHasCore(object prop, Interpreter? interp)
    {
        var trap = GetTrapCallable("has", interp);
        if (trap == null)
        {
            if (interp != null)
                return prop is SharpTSSymbol symbol
                    ? interp.HasSymbolProperty(_target, symbol)
                    : interp.HasProperty(_target, (string)prop);
            return ForwardHas((string)prop, interp);
        }

        bool result = ToBoolean(InvokeTrap(trap, interp, [_target, prop]));
        if (result) return true;

        object? targetDescriptor = GetTargetOwnPropertyDescriptor(prop, interp);
        if (targetDescriptor is null or SharpTSUndefined) return false;

        var descriptor = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor);
        if (!descriptor.Configurable)
            throw new ThrowException(new SharpTSTypeError(
                "Proxy has trap cannot hide a non-configurable property"));

        bool targetIsExtensible = _target is SharpTSProxy proxy && interp != null
            ? proxy.TrapIsExtensible(interp)
            : TargetIsExtensible(_target, interp);
        if (!targetIsExtensible)
            throw new ThrowException(new SharpTSTypeError(
                "Proxy has trap cannot hide a property on a non-extensible target"));

        return false;
    }

    public bool TrapDeleteProperty(string prop, Interpreter? interp)
        => TrapDeletePropertyCore(prop, interp);

    internal bool TrapDeleteProperty(SharpTSSymbol prop, Interpreter interp)
        => TrapDeletePropertyCore(prop, interp);

    private bool TrapDeletePropertyCore(object prop, Interpreter? interp)
    {
        var trap = GetTrapCallable("deleteProperty", interp);
        if (trap == null)
            return prop is SharpTSSymbol symbol
                ? interp!.DeleteSymbolProperty(_target, symbol, strictMode: false)
                : ForwardDeleteProperty((string)prop, interp);

        bool result = ToBoolean(InvokeTrap(trap, interp, [_target, prop]));
        if (!result) return false;

        object? targetDescriptor = GetTargetOwnPropertyDescriptor(prop, interp);
        if (targetDescriptor is null or SharpTSUndefined) return true;

        var descriptor = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor);
        if (!descriptor.Configurable)
            throw new ThrowException(new SharpTSTypeError(
                "Proxy deleteProperty trap cannot delete a non-configurable property"));

        bool targetIsExtensible = _target is SharpTSProxy proxy && interp != null
            ? proxy.TrapIsExtensible(interp)
            : TargetIsExtensible(_target, interp);
        if (!targetIsExtensible)
            throw new ThrowException(new SharpTSTypeError(
                "Proxy deleteProperty trap cannot hide a property on a non-extensible target"));

        return true;
    }

    // Named-property delete is emitted before the object-key deletion and
    // optional Reflect helpers. Keep its existing callback contract while
    // sharing the object-key Proxy protocol without reflection overloads.
    public bool TrapDeletePropertyCompiled(
        string prop,
        Func<object, string, bool> ordinaryDelete,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, string, object?> ordinaryGet)
        => TrapDeletePropertyKeyCompiled(
            prop, (target, key) => ordinaryDelete(target, (string)key),
            ordinaryGetOwnPropertyDescriptor, ordinaryIsExtensible, ordinaryGet);

    public bool TrapDeletePropertyKeyCompiled(
        object prop,
        Func<object, object, bool> ordinaryDelete,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, string, object?> ordinaryGet)
    {
        var trap = GetTrapCallableCompiled("deleteProperty", ordinaryGet);
        if (trap == null)
        {
            return _target is SharpTSProxy proxy
                ? proxy.TrapDeletePropertyKeyCompiled(
                    prop, ordinaryDelete, ordinaryGetOwnPropertyDescriptor,
                    ordinaryIsExtensible, ordinaryGet)
                : ordinaryDelete(_target, prop);
        }

        bool result = ToBoolean(InvokeTrap(trap, null, [_target, prop]));
        if (!result) return false;

        object? targetDescriptor = _target is SharpTSProxy descriptorProxy
            ? descriptorProxy.TrapGetOwnPropertyDescriptorCompiled(
                prop, ordinaryGetOwnPropertyDescriptor,
                ordinaryIsExtensible, ordinaryGet)
            : ordinaryGetOwnPropertyDescriptor(_target, prop);
        if (targetDescriptor == null || IsUndefinedLike(targetDescriptor))
            return true;

        var descriptor = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor);
        if (!descriptor.Configurable)
            throw new ThrowException(new SharpTSTypeError(
                "Proxy deleteProperty trap cannot delete a non-configurable property"));
        if (!ordinaryIsExtensible(_target))
            throw new ThrowException(new SharpTSTypeError(
                "Proxy deleteProperty trap cannot hide a property on a non-extensible target"));
        return true;
    }

    /// <summary>
    /// ECMA-262 §10.5.5 [[GetOwnProperty]]. A missing trap forwards to the target;
    /// an explicit undefined result means the proxy reports no own descriptor.
    /// The returned descriptor object is intentionally not read through [[Get]].
    /// </summary>
    public object? TrapGetOwnPropertyDescriptor(string prop, Interpreter? interp)
        => GetOwnPropertyDescriptorWithTrap(prop, interp, GetTrapCallable("getOwnPropertyDescriptor", interp));

    private object? GetOwnPropertyDescriptorWithTrap(string prop, Interpreter? interp, object? trap)
    {
        if (trap == null)
        {
            if (_target is SharpTSProxy proxy)
                return proxy.TrapGetOwnPropertyDescriptor(prop, interp);

            object? descriptor = interp == null
                ? ObjectBuiltIns.RuntimeGetOwnPropertyDescriptor(_target, prop)
                : ObjectBuiltIns.OwnPropertyDescriptorOf(interp, _target, prop)?.ToObject();
            return descriptor ?? SharpTSUndefined.Instance;
        }

        object? result = InvokeTrap(trap, interp, [_target, prop]);
        // Compiler-emitted functions use CLR null for a returned JS undefined
        // on this reflection bridge. Normalize it before descriptor validation.
        if (interp == null && result == null)
            result = SharpTSUndefined.Instance;
        return ValidateDescriptorTrapResult(result, prop, interp);
    }

    /// <summary>
    /// Compiled-runtime [[GetOwnProperty]] dispatch. Property keys remain
    /// object-valued so emitted Symbols cross the SharpTS.dll reflection
    /// boundary without being stringified. Ordinary descriptor lookup and
    /// extensibility checks are delegated to the emitted runtime, whose
    /// descriptor/integrity stores own the compiled target representation.
    /// </summary>
    public object? TrapGetOwnPropertyDescriptorCompiled(
        object prop,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, string, object?> ordinaryGet)
        => GetOwnPropertyDescriptorCompiledCore(
            GetTrapCallableCompiled("getOwnPropertyDescriptor", ordinaryGet), prop,
            ordinaryGetOwnPropertyDescriptor, ordinaryIsExtensible, ordinaryGet);

    private object? GetOwnPropertyDescriptorCompiledCore(
        object? trap,
        object prop,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, string, object?> ordinaryGet)
    {
        if (trap == null)
        {
            if (_target is SharpTSProxy proxy)
            {
                return proxy.TrapGetOwnPropertyDescriptorCompiled(
                    prop, ordinaryGetOwnPropertyDescriptor,
                    ordinaryIsExtensible, ordinaryGet);
            }

            return ordinaryGetOwnPropertyDescriptor(_target, prop)
                ?? SharpTSUndefined.Instance;
        }

        object? result = InvokeTrap(trap, null, [_target, prop]);
        if (result == null) result = SharpTSUndefined.Instance;

        object? targetDescriptor = _target is SharpTSProxy targetProxy
            ? targetProxy.TrapGetOwnPropertyDescriptorCompiled(
                prop, ordinaryGetOwnPropertyDescriptor,
                ordinaryIsExtensible, ordinaryGet)
            : ordinaryGetOwnPropertyDescriptor(_target, prop);
        bool targetHasProperty = !IsUndefinedLike(targetDescriptor)
            && targetDescriptor != null;

        if (IsUndefinedLike(result))
        {
            if (!targetHasProperty) return SharpTSUndefined.Instance;
            var targetRecord = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor!);
            if (!targetRecord.Configurable || !ordinaryIsExtensible(_target))
                ThrowDescriptorInvariant();
            return SharpTSUndefined.Instance;
        }

        if (result is string or bool or byte or sbyte or short or ushort
            or int or uint or long or ulong or float or double or decimal
            or System.Numerics.BigInteger or SharpTSSymbol or SharpTSBigInt
            || result.GetType().Name is "$TSSymbol" or "$TSBigInt")
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy getOwnPropertyDescriptor trap must return an object or undefined"));
        }

        var resultDescriptor = SharpTSPropertyDescriptor.FromAnyObject(result);
        if (!targetHasProperty)
        {
            if (!ordinaryIsExtensible(_target) || !resultDescriptor.Configurable)
                ThrowDescriptorInvariant();
        }
        else
        {
            var targetRecord = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor!);
            ValidateDefinePropertyInvariant(resultDescriptor, targetRecord);
            if (!resultDescriptor.Configurable && targetRecord.Configurable)
                ThrowDescriptorInvariant();
        }

        return resultDescriptor.ToObject();

        static void ThrowDescriptorInvariant() => throw new ThrowException(
            new SharpTSTypeError(
                "Proxy getOwnPropertyDescriptor trap result is incompatible with the target"));
    }

    internal object? TrapGetOwnPropertyDescriptor(
        SharpTSSymbol prop, Interpreter interpreter)
    {
        var trap = GetTrapCallable("getOwnPropertyDescriptor", interpreter);
        if (trap == null)
        {
            return _target is SharpTSProxy proxy
                ? proxy.TrapGetOwnPropertyDescriptor(prop, interpreter)
                : ObjectBuiltIns.RuntimeGetOwnPropertyDescriptorInRealm(interpreter, _target, prop)
                    ?? SharpTSUndefined.Instance;
        }

        return ValidateDescriptorTrapResult(
            InvokeTrap(trap, interpreter, [_target, prop]), prop, interpreter);
    }

    private object? ValidateDescriptorTrapResult(
        object? result, object propertyKey, Interpreter? interpreter)
    {
        object? targetDescriptor = GetTargetOwnPropertyDescriptor(
            propertyKey, interpreter);
        bool targetHasProperty = targetDescriptor is not (null or SharpTSUndefined);

        if (IsUndefinedLike(result))
        {
            if (!targetHasProperty) return SharpTSUndefined.Instance;
            var targetRecord = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor!);
            if (!targetRecord.Configurable || !TargetIsExtensible(_target, interpreter))
                ThrowDescriptorInvariant();
            return SharpTSUndefined.Instance;
        }
        if (result is null or string or bool or double or int or long or float
            or decimal or SharpTSSymbol or SharpTSBigInt
            or System.Numerics.BigInteger)
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy getOwnPropertyDescriptor trap must return an object or undefined"));
        }

        var resultDescriptor = interpreter == null
            ? SharpTSPropertyDescriptor.FromAnyObject(result)
            : ObjectBuiltIns.ToPropertyDescriptor(interpreter, result);

        if (!targetHasProperty)
        {
            if (!TargetIsExtensible(_target, interpreter) || !resultDescriptor.Configurable)
                ThrowDescriptorInvariant();
        }
        else
        {
            var targetRecord = SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor!);
            ValidateDefinePropertyInvariant(resultDescriptor, targetRecord);
            if (!resultDescriptor.Configurable && targetRecord.Configurable)
                ThrowDescriptorInvariant();
        }

        // [[GetOwnProperty]] returns a complete descriptor record. Expose a fresh
        // descriptor object rather than the handler's potentially partial object.
        return resultDescriptor.ToObject();

        static void ThrowDescriptorInvariant() => throw new ThrowException(
            new SharpTSTypeError(
                "Proxy getOwnPropertyDescriptor trap result is incompatible with the target"));
    }

    private object? GetTargetOwnPropertyDescriptor(
        object propertyKey, Interpreter? interpreter)
    {
        if (_target is SharpTSProxy proxy)
        {
            return propertyKey switch
            {
                SharpTSSymbol symbol when interpreter != null
                    => proxy.TrapGetOwnPropertyDescriptor(symbol, interpreter),
                string name => proxy.TrapGetOwnPropertyDescriptor(name, interpreter),
                _ => SharpTSUndefined.Instance,
            };
        }

        if (propertyKey is SharpTSSymbol symbolKey)
            return ObjectBuiltIns.RuntimeGetOwnPropertyDescriptorInRealm(interpreter, _target, symbolKey)
                ?? SharpTSUndefined.Instance;
        if (propertyKey is string nameKey && interpreter != null)
            return (object?)ObjectBuiltIns.OwnPropertyDescriptorOf(
                    interpreter, _target, nameKey)?.ToObject()
                ?? SharpTSUndefined.Instance;
        return ObjectBuiltIns.RuntimeGetOwnPropertyDescriptor(_target, propertyKey)
            ?? SharpTSUndefined.Instance;
    }

    /// <summary>
    /// Enumerates the proxy's own enumerable string keys by combining
    /// [[OwnPropertyKeys]] with [[GetOwnProperty]] for each key.
    /// </summary>
    internal IEnumerable<string> TrapOwnEnumerableKeys(Interpreter interpreter)
    {
        foreach (object? key in TrapOwnPropertyKeys(interpreter))
        {
            if (key is not string name) continue;
            var trap = GetTrapCallable("getOwnPropertyDescriptor", interpreter);
            if (trap is null && _target is SharpTSObject { NamespaceDataReader: null, IsPrimitiveWrapper: false } record
                && record.GetType() == typeof(SharpTSObject))
            {
                if (record.IsOwnEnumerableProperty(name))
                    yield return name;
                continue;
            }
            object? descriptor = GetOwnPropertyDescriptorWithTrap(name, interpreter, trap);
            if (descriptor is null or SharpTSUndefined) continue;
            if (SharpTSPropertyDescriptor.FromAnyObject(descriptor).Enumerable)
                yield return name;
        }
    }

    /// <summary>
    /// ECMA-262 §10.5.6 [[DefineOwnProperty]]. A missing trap forwards the
    /// original descriptor object to the target; otherwise the trap receives
    /// (target, propertyKey, descriptor) and its result is boolean-coerced.
    /// </summary>
    public bool TrapDefineProperty(
        string prop, object descriptor, Interpreter interpreter)
        => TrapDefinePropertyCore(prop, descriptor, interpreter, classField: false);

    internal bool TrapDefineProperty(
        SharpTSSymbol prop, object descriptor, Interpreter interpreter)
        => TrapDefinePropertyCore(prop, descriptor, interpreter, classField: false);

    internal bool TrapDefineField(object prop, object descriptor, Interpreter interpreter)
        => TrapDefinePropertyCore(prop, descriptor, interpreter, classField: true);

    internal bool TrapDefineConvertedProperty(
        object prop, SharpTSPropertyDescriptor descriptor, Interpreter interpreter)
        => TrapDefinePropertyCore(prop, ObjectBuiltIns.ToPartialDescriptorObject(descriptor),
            interpreter, classField: false, convertedDescriptor: descriptor);

    private bool TrapDefinePropertyCore(
        object prop, object descriptor, Interpreter interpreter, bool classField,
        SharpTSPropertyDescriptor? convertedDescriptor = null)
    {
        var trap = GetTrapCallable("defineProperty", interpreter);
        if (trap == null)
        {
            if (classField)
            {
                ObjectBuiltIns.CreateDataPropertyOrThrow(interpreter, _target, prop,
                    SharpTSPropertyDescriptor.FromAnyObject(descriptor).Value);
                return true;
            }
            if (convertedDescriptor is not null && _target is SharpTSProxy convertedProxy)
                return convertedProxy.TrapDefineConvertedProperty(prop, convertedDescriptor, interpreter);
            if (prop is SharpTSSymbol symbol && _target is SharpTSProxy symbolProxy)
                return symbolProxy.TrapDefineProperty(symbol, descriptor, interpreter);
            try
            {
                return ObjectBuiltIns.DefinePropertyOnProxyTarget(
                    interpreter, _target, prop, descriptor);
            }
            catch (Exception ex) when (ex.Message.StartsWith(
                "TypeError: Cannot define property '",
                StringComparison.Ordinal))
            {
                // [[DefineOwnProperty]] reports an incompatible descriptor as
                // false. Object.defineProperty turns that false into a thrown
                // TypeError, so translate only that wrapper error here while
                // preserving abrupt descriptor evaluation.
                return false;
            }
            catch (ThrowException error) when (prop is SharpTSSymbol
                && error.Value is SharpTSTypeError { Message: "Cannot redefine symbol property" })
            {
                return false;
            }
        }

        // Internal converted records stay isolated from Object.prototype during
        // forwarding. Only a user trap receives the ordinary public object.
        object trapDescriptor = convertedDescriptor is null ? descriptor
            : ObjectBuiltIns.ToPartialDescriptorObject(convertedDescriptor, nullPrototype: false);
        bool trapResult = ToBoolean(InvokeTrap(
            trap, interpreter, [_target, prop, trapDescriptor]));
        if (!trapResult) return false;

        object? targetDescriptor = GetTargetOwnPropertyDescriptor(prop, interpreter);
        bool targetHasProperty = targetDescriptor is not (null or SharpTSUndefined);
        var requested = convertedDescriptor ?? SharpTSPropertyDescriptor.FromAnyObject(descriptor);
        if (!targetHasProperty)
        {
            if (!TargetIsExtensible(_target, interpreter))
                throw new ThrowException(new SharpTSTypeError(
                    "Proxy defineProperty trap cannot add a property to a non-extensible target"));

            if (requested.HasConfigurable && !requested.Configurable)
                throw new ThrowException(new SharpTSTypeError(
                    "Proxy defineProperty trap cannot create a non-configurable target property"));
        }
        else
        {
            ValidateDefinePropertyInvariant(
                requested,
                SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor!));
        }

        return true;
    }

    /// <summary>Compiled-runtime [[SetPrototypeOf]] dispatch.</summary>
    public bool TrapSetPrototypeOfCompiled(
        object? prototype,
        Func<object, object?, object?> ordinarySetPrototypeOf,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, object?> ordinaryGetPrototypeOf,
        Func<object, string, object?> ordinaryGet)
    {
        var trap = GetTrapCallableCompiled("setPrototypeOf", ordinaryGet);
        if (trap == null)
        {
            if (_target is SharpTSProxy proxy)
            {
                return proxy.TrapSetPrototypeOfCompiled(
                    prototype, ordinarySetPrototypeOf,
                    ordinaryIsExtensible, ordinaryGetPrototypeOf, ordinaryGet);
            }
            _ = ordinarySetPrototypeOf(_target, prototype);
            return true;
        }

        bool result = ToBoolean(InvokeTrap(trap, null, [_target, prototype]));
        if (!result) return false;
        if (ordinaryIsExtensible(_target)) return true;

        object? targetPrototype = _target is SharpTSProxy targetProxy
            ? targetProxy.TrapGetPrototypeOfCompiled(
                ordinaryGetPrototypeOf, ordinaryIsExtensible, ordinaryGet)
            : ordinaryGetPrototypeOf(_target);
        if (!ReferenceEquals(prototype, targetPrototype))
        {
            throw new ThrowException(new SharpTSTypeError(
                "Proxy setPrototypeOf trap cannot change a non-extensible target"));
        }
        return true;
    }

    /// <summary>
    /// Compiled-runtime [[DefineOwnProperty]] dispatch. When the handler has no
    /// trap, the emitted runtime callback applies the descriptor to the proxy
    /// target's compiled carrier rather than going through interpreter-only
    /// object representations.
    /// </summary>
    public bool TrapDefinePropertyCompiled(
        object prop,
        object descriptor,
        Func<object, object, object, object?> ordinaryDefine,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, string, object?> ordinaryGet,
        Func<object, string, bool> ordinaryHasOwn)
        => TrapDefinePropertyCompiledCore(prop, descriptor, ordinaryDefine,
            ordinaryGetOwnPropertyDescriptor, ordinaryIsExtensible,
            ordinaryGet, ordinaryHasOwn, converted: false);

    /// <summary>
    /// Defines from a compiler-normalized partial descriptor. Forwarding keeps
    /// that record private; a user trap receives its ordinary public copy.
    /// </summary>
    public bool TrapDefineConvertedPropertyCompiled(
        object prop,
        object descriptor,
        Func<object, object, object, object?> ordinaryDefine,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, string, object?> ordinaryGet,
        Func<object, string, bool> ordinaryHasOwn)
        => TrapDefinePropertyCompiledCore(prop, descriptor, ordinaryDefine,
            ordinaryGetOwnPropertyDescriptor, ordinaryIsExtensible,
            ordinaryGet, ordinaryHasOwn, converted: true);

    private bool TrapDefinePropertyCompiledCore(
        object prop,
        object descriptor,
        Func<object, object, object, object?> ordinaryDefine,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, string, object?> ordinaryGet,
        Func<object, string, bool> ordinaryHasOwn,
        bool converted)
    {
        var trap = GetTrapCallableCompiled("defineProperty", ordinaryGet);
        if (trap == null)
        {
            if (_target is SharpTSProxy proxy)
                return proxy.TrapDefinePropertyCompiledCore(
                    prop, descriptor, ordinaryDefine,
                    ordinaryGetOwnPropertyDescriptor, ordinaryIsExtensible,
                    ordinaryGet, ordinaryHasOwn, converted);
            object? result = ordinaryDefine(_target, prop, descriptor);
            // Object.defineProperty's callback returns the target object and
            // therefore denotes success. Reflect.defineProperty's callback
            // returns the target [[DefineOwnProperty]] boolean; preserve that
            // false result through every trapless Proxy layer.
            return result is bool status ? status : true;
        }

        object trapDescriptor = descriptor;
        if (converted)
        {
            // These records were already validated and have only own data
            // fields. Do not re-read guest getters or expose their null root.
            var fields = (Dictionary<string, object?>)descriptor;
            var publicDescriptor = new Dictionary<string, object?>();
            foreach (string field in new[] { "value", "writable", "get", "set", "enumerable", "configurable" })
                if (fields.TryGetValue(field, out var value)) publicDescriptor.Add(field, value);
            trapDescriptor = publicDescriptor;
        }
        bool trapResult = ToBoolean(InvokeTrap(
            trap, null, [_target, prop, trapDescriptor]));
        if (!trapResult) return false;

        object? targetDescriptor = _target is SharpTSProxy targetProxy
            ? targetProxy.TrapGetOwnPropertyDescriptorCompiled(
                prop, ordinaryGetOwnPropertyDescriptor,
                ordinaryIsExtensible, ordinaryGet)
            : ordinaryGetOwnPropertyDescriptor(_target, prop);
        bool targetHasProperty = targetDescriptor != null
            && !IsUndefinedLike(targetDescriptor);
        var requested = SharpTSPropertyDescriptor.FromAnyObject(descriptor);
        // Compiler-emitted descriptor carriers cross this late-bound boundary
        // without sharing a CLR type identity with SharpTS.dll. Preserve field
        // presence through emitted callbacks so an explicit false is not
        // confused with an omitted boolean attribute.
        HydrateRequestedDescriptor(
            requested, descriptor, ordinaryGet, ordinaryHasOwn);
        if (!targetHasProperty)
        {
            if (!ordinaryIsExtensible(_target))
                throw new ThrowException(new SharpTSTypeError(
                    "Proxy defineProperty trap cannot add a property to a non-extensible target"));
            if (requested.HasConfigurable && !requested.Configurable)
                throw new ThrowException(new SharpTSTypeError(
                    "Proxy defineProperty trap cannot create a non-configurable target property"));
        }
        else
        {
            var targetRecord =
                SharpTSPropertyDescriptor.FromAnyObject(targetDescriptor!);
            HydrateRequestedDescriptor(
                targetRecord, targetDescriptor!, ordinaryGet, ordinaryHasOwn);
            ValidateDefinePropertyInvariant(
                requested, targetRecord);
        }
        return true;
    }

    private static void HydrateRequestedDescriptor(
        SharpTSPropertyDescriptor descriptor,
        object source,
        Func<object, string, object?> get,
        Func<object, string, bool> hasOwn)
    {
        if (hasOwn(source, "value"))
        {
            descriptor.HasValue = true;
            descriptor.Value = get(source, "value");
        }
        if (hasOwn(source, "get"))
        {
            descriptor.HasGet = true;
            descriptor.RawGet = get(source, "get");
        }
        if (hasOwn(source, "set"))
        {
            descriptor.HasSet = true;
            descriptor.RawSet = get(source, "set");
        }
        if (hasOwn(source, "writable"))
        {
            descriptor.HasWritable = true;
            descriptor.Writable = ToBoolean(get(source, "writable"));
        }
        if (hasOwn(source, "enumerable"))
        {
            descriptor.HasEnumerable = true;
            descriptor.Enumerable = ToBoolean(get(source, "enumerable"));
        }
        if (hasOwn(source, "configurable"))
        {
            descriptor.HasConfigurable = true;
            descriptor.Configurable = ToBoolean(get(source, "configurable"));
        }
    }

    private static void ValidateDefinePropertyInvariant(
        SharpTSPropertyDescriptor requested,
        SharpTSPropertyDescriptor target)
    {
        bool settingConfigFalse = requested.HasConfigurable
            && !requested.Configurable;
        if (settingConfigFalse && target.Configurable)
            ThrowInvariant();

        if (target.Configurable) return;
        if (requested.HasConfigurable && requested.Configurable)
            ThrowInvariant();
        if (requested.HasEnumerable
            && requested.Enumerable != target.Enumerable)
            ThrowInvariant();

        bool requestedAccessor = requested.HasGet || requested.HasSet;
        bool requestedData = requested.HasValue || requested.HasWritable;
        bool targetAccessor = target.HasGet || target.HasSet;
        if ((requestedAccessor && !targetAccessor)
            || (requestedData && targetAccessor))
            ThrowInvariant();

        if (targetAccessor)
        {
            if (requested.HasGet
                && !PropertySemantics.SameValue(requested.RawGet, target.RawGet))
                ThrowInvariant();
            if (requested.HasSet
                && !PropertySemantics.SameValue(requested.RawSet, target.RawSet))
                ThrowInvariant();
            return;
        }

        if (target.Writable && requested.HasWritable && !requested.Writable)
            ThrowInvariant();
        if (!target.Writable)
        {
            if (requested.HasWritable && requested.Writable)
                ThrowInvariant();
            if (requested.HasValue
                && !PropertySemantics.SameValue(requested.Value, target.Value))
                ThrowInvariant();
        }

        static void ThrowInvariant() => throw new ThrowException(
            new SharpTSTypeError(
                "Proxy defineProperty trap returned an incompatible descriptor"));
    }

    private static bool TargetIsExtensible(object target, Interpreter? interpreter = null)
    {
        if (interpreter?.TryGetPromiseConstructorSymbolProperties(target, out var intrinsicProperties) == true)
            return intrinsicProperties.IsExtensible;
        return target switch
        {
            ISharpTSOwnPropertyObject ownPropertyObject => ownPropertyObject.OwnProperties.IsExtensible,
            ISharpTSFunctionObject function => function.OwnProperties.IsExtensible,
            SharpTSProxy proxy => TargetIsExtensible(proxy.Target, interpreter),
            SharpTSObject obj => obj.IsExtensible,
            SharpTSInstance instance => instance.IsExtensible,
            SharpTSArray array => array.IsExtensible,
            SharpTSRegExp regex => regex.IsExtensible,
            Dictionary<string, object?> dictionary
                => PropertyDescriptorStore.IsExtensible(dictionary),
            System.Collections.IDictionary dictionary
                => PropertyDescriptorStore.IsExtensible(dictionary),
            _ => PropertyDescriptorStore.IsExtensible(target),
        };
    }

    /// <summary>
    /// ECMA-262 10.5.11 [[OwnPropertyKeys]] trap. Returns the property names visible
    /// to enumeration (Object.keys / JSON.stringify / for-in). Falls back to forwarding
    /// to the target's own string keys when no ownKeys trap is defined. Throws if the
    /// proxy is revoked. The returned list is the union of the trap's keys and any
    /// non-configurable own keys on the target (per spec, those must always appear).
    /// </summary>
    public List<string> TrapOwnKeys(Interpreter? interp)
        => TrapOwnPropertyKeys(interp).OfType<string>().ToList();

    /// <summary>
    /// Compiled-runtime [[OwnPropertyKeys]] dispatch. Unlike the legacy
    /// string-only reflection bridge, this retains emitted Symbol keys through
    /// duplicate and target-invariant validation. Compiler-owned callbacks
    /// provide CreateListFromArrayLike, ordinary target keys/descriptors, and
    /// extensibility state.
    /// </summary>
    public List<object?> TrapOwnKeysCompiled(
        Func<object, List<object?>> ordinaryOwnPropertyKeys,
        Func<object, List<object?>> createListFromArrayLike,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, bool> isSymbol,
        Func<object, string, object?> ordinaryGet)
    {
        var trap = GetTrapCallableCompiled("ownKeys", ordinaryGet);
        if (trap == null)
        {
            return _target is SharpTSProxy proxy
                ? proxy.TrapOwnKeysCompiled(
                    ordinaryOwnPropertyKeys, createListFromArrayLike,
                    ordinaryGetOwnPropertyDescriptor, ordinaryIsExtensible,
                    isSymbol, ordinaryGet)
                : ordinaryOwnPropertyKeys(_target);
        }

        object? trapResult = InvokeTrap(trap, null, [_target]);
        if (trapResult == null || IsUndefinedLike(trapResult)
            || trapResult is string or bool or byte or sbyte or short or ushort
                or int or uint or long or ulong or float or double or decimal
                or System.Numerics.BigInteger or SharpTSSymbol or SharpTSBigInt
            || trapResult.GetType().Name is "$TSSymbol" or "$TSBigInt")
        {
            throw InvalidOwnKeysResult();
        }

        List<object?> values = createListFromArrayLike(trapResult);
        var uniqueKeys = new HashSet<object?>();
        foreach (object? value in values)
        {
            if (value is not string && (value == null || !isSymbol(value)))
                throw InvalidOwnKeysResult();
            if (!uniqueKeys.Add(value))
            {
                throw new ThrowException(new SharpTSTypeError(
                    "Proxy ownKeys trap returned duplicate property keys"));
            }
        }

        bool extensible = ordinaryIsExtensible(_target);
        List<object?> targetKeys = _target is SharpTSProxy targetProxy
            ? targetProxy.TrapOwnKeysCompiled(
                ordinaryOwnPropertyKeys, createListFromArrayLike,
                ordinaryGetOwnPropertyDescriptor, ordinaryIsExtensible,
                isSymbol, ordinaryGet)
            : ordinaryOwnPropertyKeys(_target);

        // The descriptor of an ordinary own key can only reject the result when
        // that key is absent. Reading descriptor metadata on a plain compiled
        // dictionary runs no guest code. Exotic targets still see every read.
        bool ordinaryRecord = OrdinaryRecordTarget() is not null;
        bool missingFixedKey = false;
        foreach (object? targetKey in targetKeys)
        {
            if (targetKey == null || ordinaryRecord && uniqueKeys.Contains(targetKey)) continue;
            object? descriptor = _target is SharpTSProxy descriptorProxy
                ? descriptorProxy.TrapGetOwnPropertyDescriptorCompiled(
                    targetKey, ordinaryGetOwnPropertyDescriptor,
                    ordinaryIsExtensible, ordinaryGet)
                : ordinaryGetOwnPropertyDescriptor(_target, targetKey);
            if (descriptor == null || IsUndefinedLike(descriptor)) continue;
            if (!SharpTSPropertyDescriptor.FromAnyObject(descriptor).Configurable
                && !uniqueKeys.Contains(targetKey))
            {
                missingFixedKey = true;
            }
        }

        // A later [[GetOwnProperty]] can throw. Complete the descriptor pass
        // before testing omissions (ECMA-262 Proxy [[OwnPropertyKeys]]).
        if (missingFixedKey) ThrowOwnKeysInvariant();
        if (!extensible
            && (values.Count != targetKeys.Count
                || targetKeys.Any(key => !uniqueKeys.Contains(key))))
        {
            ThrowOwnKeysInvariant();
        }

        return values;

        static ThrowException InvalidOwnKeysResult() => new(
            new SharpTSTypeError(
                "Proxy ownKeys trap result must contain only strings and symbols"));
        static void ThrowOwnKeysInvariant() => throw new ThrowException(
            new SharpTSTypeError(
                "Proxy ownKeys trap result is incompatible with the target"));
    }

    private Dictionary<string, object?>? OrdinaryRecordTarget()
        => _target is Dictionary<string, object?> record
            && record.GetType() == typeof(Dictionary<string, object?>)
            && (ReferenceEquals(record.Comparer, EqualityComparer<string>.Default)
                || ReferenceEquals(record.Comparer, StringComparer.Ordinal)) ? record : null;

    /// <summary>Preserves the reflection ABI of previously emitted guests.</summary>
    public List<object?> EnumerableStringKeysCompiled(
        Func<object, List<object?>> ordinaryOwnPropertyKeys,
        Func<object, List<object?>> createListFromArrayLike,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, bool> isSymbol,
        Func<object, string, object?> ordinaryGet,
        Func<object?, bool> isTruthy)
        => EnumerableStringKeysWithRecordCheckCompiled(ordinaryOwnPropertyKeys, createListFromArrayLike,
            ordinaryGetOwnPropertyDescriptor, ordinaryIsExtensible, isSymbol, ordinaryGet, isTruthy, null);

    /// <summary>
    /// Object.keys on a compiled proxy. Keep both observable proxy operations
    /// together so the caller crosses the reflection boundary once per enumeration.
    /// The emitted realm supplies the live descriptor check for ordinary records.
    /// </summary>
    public List<object?> EnumerableStringKeysWithRecordCheckCompiled(
        Func<object, List<object?>> ordinaryOwnPropertyKeys,
        Func<object, List<object?>> createListFromArrayLike,
        Func<object, object, object?> ordinaryGetOwnPropertyDescriptor,
        Func<object, bool> ordinaryIsExtensible,
        Func<object, bool> isSymbol,
        Func<object, string, object?> ordinaryGet,
        Func<object?, bool> isTruthy,
        Func<object, bool>? hasSpecialDescriptors)
    {
        var keys = TrapOwnKeysCompiled(ordinaryOwnPropertyKeys, createListFromArrayLike,
            ordinaryGetOwnPropertyDescriptor, ordinaryIsExtensible, isSymbol, ordinaryGet);
        var result = new List<object?>();
        var record = OrdinaryRecordTarget();
        foreach (var key in keys)
        {
            if (key is not string name) continue;
            // GetMethod can mutate the target, install metadata, revoke the proxy
            // or replace itself. Only test the current key after this lookup.
            var trap = GetTrapCallableCompiled("getOwnPropertyDescriptor", ordinaryGet);
            if (trap is null && record is not null && hasSpecialDescriptors is not null && !hasSpecialDescriptors(record))
            {
                if (record.ContainsKey(name)) result.Add(name);
                continue;
            }
            var descriptor = GetOwnPropertyDescriptorCompiledCore(trap, name, ordinaryGetOwnPropertyDescriptor,
                ordinaryIsExtensible, ordinaryGet);
            if (descriptor is not null && !IsUndefinedLike(descriptor) && isTruthy(ordinaryGet(descriptor, "enumerable")))
                result.Add(name);
        }
        return result;
    }

    /// <summary>
    /// Full [[OwnPropertyKeys]] result, retaining both string and Symbol keys.
    /// String-only consumers such as Object.keys use <see cref="TrapOwnKeys"/>.
    /// </summary>
    internal List<object?> TrapOwnPropertyKeys(Interpreter? interp)
    {
        var trap = GetTrapCallable("ownKeys", interp);
        if (trap == null)
            return ForwardOwnPropertyKeys(interp);

        var result = InvokeTrap(trap, interp, [_target]);
        var values = new List<object?>();
        switch (result)
        {
            case SharpTSArray arr:
                foreach (var item in arr)
                    values.Add(item);
                break;
            case List<object?> list:
                values.AddRange(list);
                break;
            case IEnumerable<object?> seq:
                values.AddRange(seq);
                break;
            case null or SharpTSUndefined or string or bool or double or int
                or long or SharpTSBigInt or SharpTSSymbol:
                throw InvalidOwnKeysResult();
            case object when interp != null:
                long length = ArrayBuiltIns.ToLength(
                    interp.GetProperty(result, "length"), interp);
                for (long index = 0; index < length; index++)
                {
                    values.Add(interp.GetProperty(
                        result,
                        index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }
                break;
            default:
                throw InvalidOwnKeysResult();
        }

        var uniqueKeys = new HashSet<object?>();
        foreach (object? value in values)
        {
            if (value is not (string or SharpTSSymbol))
                throw InvalidOwnKeysResult();
            if (!uniqueKeys.Add(value))
                throw new ThrowException(new SharpTSTypeError(
                    "Proxy ownKeys trap returned duplicate property keys"));
        }
        ValidateOwnKeysInvariant(values, uniqueKeys, interp);
        return values;

        static ThrowException InvalidOwnKeysResult() => new(
            new SharpTSTypeError(
                "Proxy ownKeys trap result must contain only strings and symbols"));
    }

    private void ValidateOwnKeysInvariant(
        List<object?> trapKeys,
        HashSet<object?> trapKeySet,
        Interpreter? interpreter)
    {
        if (_target is SharpTSObject { HasUnrestrictedProxyOwnKeys: true })
            return;

        bool extensible = _target is SharpTSProxy targetProxy
            ? targetProxy.TrapIsExtensible(interpreter)
            : TargetIsExtensible(_target, interpreter);
        List<object?> targetKeys = ForwardOwnPropertyKeys(interpreter);

        bool missingFixedKey = false;
        foreach (object? targetKey in targetKeys)
        {
            object? descriptor = targetKey switch
            {
                string name when _target is SharpTSProxy proxy
                    => proxy.TrapGetOwnPropertyDescriptor(name, interpreter),
                string name when interpreter != null && _target is
                    (SharpTSClass or SharpTSNumberPrototype or SharpTSBooleanPrototype)
                    => ObjectBuiltIns.OwnPropertyDescriptorOf(interpreter, _target, name)?.ToObject(),
                string name
                    => ObjectBuiltIns.RuntimeGetOwnPropertyDescriptor(_target, name),
                SharpTSSymbol symbol when _target is SharpTSProxy proxy
                    && interpreter != null
                    => proxy.TrapGetOwnPropertyDescriptor(symbol, interpreter),
                SharpTSSymbol symbol
                    => ObjectBuiltIns.RuntimeGetOwnPropertyDescriptorInRealm(interpreter, _target, symbol),
                _ => null,
            };
            if (descriptor is null or SharpTSUndefined) continue;
            var record = SharpTSPropertyDescriptor.FromAnyObject(descriptor);
            if (!record.Configurable && !trapKeySet.Contains(targetKey))
                missingFixedKey = true;
        }

        if (missingFixedKey) ThrowOwnKeysInvariant();
        if (extensible) return;
        if (trapKeys.Count != targetKeys.Count
            || targetKeys.Any(key => !trapKeySet.Contains(key)))
            ThrowOwnKeysInvariant();

        static void ThrowOwnKeysInvariant() => throw new ThrowException(
            new SharpTSTypeError(
                "Proxy ownKeys trap result is incompatible with the target"));
    }

    private List<object?> ForwardOwnPropertyKeys(Interpreter? interpreter)
    {
        var keys = new List<object?>();
        if (FunctionObjectProperties.TryGetStorage(_target, interpreter, out var properties))
        {
            keys.AddRange(properties.OwnVisibleStringKeys());
            keys.AddRange(properties.GetSymbolPropertyNames());
            return keys;
        }
        switch (_target)
        {
            case SharpTSObjectNamespace objectNamespace:
                keys.AddRange(objectNamespace.OwnPropertyKeys());
                break;
            case SharpTSProxy proxy:
                keys.AddRange(proxy.TrapOwnPropertyKeys(interpreter));
                break;
            case ISharpTSOwnPropertyObject ownPropertyObject:
                keys.AddRange(ownPropertyObject.OwnProperties.OwnVisibleStringKeys());
                keys.AddRange(ownPropertyObject.OwnProperties.GetSymbolPropertyNames());
                break;
            case SharpTSClass klass:
                keys.AddRange(klass.OwnStaticStringKeys());
                keys.AddRange(klass.OwnStaticSymbolKeys());
                break;
            case SharpTSClassPrototype prototype:
                keys.AddRange(prototype.OwnStringKeys());
                keys.AddRange(prototype.GetSymbolPropertyNames());
                break;
            case SharpTSObject obj:
                keys.AddRange(obj.OwnVisibleStringKeys());
                keys.AddRange(obj.GetSymbolPropertyNames());
                break;
            case SharpTSInstance inst:
                keys.AddRange(inst.GetFieldNames());
                keys.AddRange(inst.GetSymbolPropertyNames());
                break;
            case SharpTSArray arr:
                for (int i = 0; i < arr.Length; i++)
                    keys.Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                keys.Add("length");
                keys.AddRange(arr.GetSymbolPropertyNames());
                break;
            case SharpTSTypedArray typedArray:
                keys.AddRange(typedArray.OwnStringKeys());
                keys.AddRange(typedArray.GetSymbolPropertyNames());
                break;
            case SharpTSNumberPrototype numberPrototype:
                keys.AddRange(numberPrototype.OwnStringKeys());
                keys.AddRange(numberPrototype.GetSymbolPropertyNames());
                break;
            case SharpTSBooleanPrototype booleanPrototype:
                keys.AddRange(booleanPrototype.OwnStringKeys());
                keys.AddRange(booleanPrototype.GetSymbolPropertyNames());
                break;
            case Dictionary<string, object?> dict:
                keys.AddRange(dict.Keys);
                break;
            case List<object?> list:
                for (int i = 0; i < list.Count; i++)
                    keys.Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
                keys.Add("length");
                break;
        }
        if (interpreter != null
            && interpreter.TryGetPromiseConstructorSymbolProperties(_target, out var intrinsicProperties))
            keys.AddRange(intrinsicProperties.GetSymbolPropertyNames());
        return keys;
    }

    public object? TrapApply(object? thisArg, List<object?> args, Interpreter? interp)
    {
        if (!IsCallable)
            throw new ThrowException(new SharpTSTypeError("Proxy target is not callable"));
        var trap = GetTrapCallable("apply", interp);
        if (trap == null)
        {
            if (_target is SharpTSProxy targetProxy)
                return targetProxy.TrapApply(thisArg, args, interp);
            if (_target is ISharpTSCallable callable && interp != null)
                return FunctionBuiltIns.CallWithThis(
                    interp, callable, thisArg, args);

            // Compiled mode: target is an emitted callable shape.
            if (interp == null)
            {
                if (RuntimeCallableDispatcher.IsCallable(_target))
                    return RuntimeCallableDispatcher.InvokeWithThis(
                        null, _target, thisArg, args.ToArray());
            }

            throw new Exception("Runtime Error: Proxy target is not callable.");
        }

        // Compiled mode uses List<object?> for arrays; interpreter uses SharpTSArray
        object argsArg = interp != null ? new SharpTSArray(args) : (object)args;
        return InvokeTrap(trap, interp, [_target, thisArg, argsArg]);
    }

    public object? TrapApplyCompiled(
        object? thisArg,
        object?[] args,
        Func<object, object, object?[], object?> ordinaryCall,
        Func<object, string, object?> ordinaryGet)
    {
        if (!IsCallable)
            throw new ThrowException(new SharpTSTypeError("Proxy target is not callable"));
        var trap = GetTrapCallableCompiled("apply", ordinaryGet);
        if (trap == null)
        {
            if (_target is SharpTSProxy targetProxy)
                return targetProxy.TrapApplyCompiled(
                    thisArg, args, ordinaryCall, ordinaryGet);
            return ordinaryCall(thisArg!, _target, args);
        }

        return InvokeTrap(
            trap, null, [_target, thisArg, new List<object?>(args)]);
    }

    /// <summary>
    /// Late-bound callable contract used by compiler-emitted Function.prototype
    /// call/apply wrappers. Keeping this method on the proxy avoids a hard
    /// SharpTS.dll reference in emitted programs while preserving [[Call]].
    /// </summary>
    public object? InvokeWithThis(object? thisArg, object?[] args)
        => TrapApply(thisArg, args.ToList(), null);

    public object? TrapConstruct(
        List<object?> args, Interpreter? interp, object? newTarget = null)
    {
        EnsureNotRevoked();
        if (ReflectBuiltIns.IsNotConstructor(_target))
            throw new ThrowException(new SharpTSTypeError("Proxy target is not a constructor"));
        var trap = GetTrapCallable("construct", interp);
        if (trap == null)
        {
            if (_target is SharpTSProxy targetProxy)
                return targetProxy.TrapConstruct(
                    args, interp, newTarget ?? this);
            if (interp is not null)
                return interp.Construct(_target, args, newTarget ?? this);
            throw new Exception("Runtime Error: Proxy target is not constructable.");
        }

        var argsArray = new SharpTSArray(args);
        object? result = InvokeTrap(
            trap, interp, [_target, argsArray, newTarget ?? this]);
        if (!IsObjectValue(result))
            throw new ThrowException(new SharpTSTypeError(
                "Proxy construct trap must return an object"));
        return result;
    }

    public object? TrapConstructCompiled(
        object?[] args,
        object? newTarget,
        Func<object, object?[], object?, object?> ordinaryConstruct,
        Func<object, string, object?> ordinaryGet)
    {
        object effectiveNewTarget = newTarget ?? this;
        var trap = GetTrapCallableCompiled("construct", ordinaryGet);
        if (trap == null)
        {
            if (_target is SharpTSProxy targetProxy)
                return targetProxy.TrapConstructCompiled(
                    args, effectiveNewTarget, ordinaryConstruct, ordinaryGet);
            return ordinaryConstruct(_target, args, effectiveNewTarget);
        }

        object? result = InvokeTrap(
            trap, null,
            [_target, new List<object?>(args), effectiveNewTarget]);
        if (!IsObjectValue(result))
            throw new ThrowException(new SharpTSTypeError(
                "Proxy construct trap must return an object"));
        return result;
    }

    public bool HasConstructableTarget(Func<object, bool> isConstructor)
    {
        EnsureNotRevoked();
        return _target is SharpTSProxy proxy
            ? proxy.HasConstructableTarget(isConstructor)
            : isConstructor(_target);
    }

    #endregion

    #region Default Forwarding

    private object? ForwardGet(string prop, Interpreter? interp)
    {
        if (_target is SharpTSProxy proxy)
            return proxy.TrapGet(prop, interp);
        if (FunctionObjectProperties.TryGetStorage(_target, interp, out var properties)
            && properties.GetOwnPropertyDescriptor(prop) is not null)
            return properties.GetProperty(prop);
        if (_target is SharpTSObject obj)
            return obj.GetProperty(prop);
        if (_target is SharpTSInstance inst)
        {
            if (interp != null) inst.SetInterpreter(interp);
            var token = new Parsing.Token(Parsing.TokenType.IDENTIFIER, prop, null, 0);
            return inst.Get(token);
        }
        if (_target is SharpTSArray arr)
        {
            // Handle array properties
            if (prop == "length") return (double)arr.Length;
            if (long.TryParse(prop, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out long index)
                && index >= 0)
            {
                return arr.HasIndex(index)
                    ? arr.Get(index)
                    : SharpTSUndefined.Instance;
            }
            var member = BuiltInRegistry.Instance.GetInstanceMember(arr, prop);
            if (member is BuiltInMethod m) return m.Bind(arr);
            if (member is BuiltInAsyncMethod am) return am.Bind(arr);
            return member;
        }
        if (_target is System.Collections.IList list)
        {
            if (prop == "length") return (double)list.Count;
            if (int.TryParse(prop, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int index)
                && index >= 0)
            {
                return index < list.Count
                    ? list[index]
                    : SharpTSUndefined.Instance;
            }
        }
        if (_target is SharpTSFunction function)
        {
            if (function.TryGetProperty(prop, out var value)) return value;
        }
        if (_target is SharpTSArrowFunction arrow)
        {
            if (arrow.TryGetProperty(prop, out var value)) return value;
        }
        if (_target is Dictionary<string, object?> dict)
        {
            dict.TryGetValue(prop, out var val);
            return val;
        }
        // Fall through to built-in member lookup
        if (_target != null)
        {
            var member = BuiltInRegistry.Instance.GetInstanceMember(_target, prop);
            if (member is BuiltInMethod m) return m.Bind(_target);
            if (member is BuiltInAsyncMethod am) return am.Bind(_target);
            return member;
        }
        return null;
    }

    private object? ForwardSet(string prop, object? value, Interpreter? interp)
    {
        if (_target is SharpTSProxy proxy)
            return proxy.TrapSet(prop, value, interp);
        if (_target is SharpTSObject obj)
        {
            obj.SetProperty(prop, value);
            return value;
        }
        if (_target is SharpTSFunction function)
        {
            function.SetProperty(prop, value);
            return value;
        }
        if (_target is SharpTSArrowFunction arrow)
        {
            arrow.SetProperty(prop, value);
            return value;
        }
        if (_target is SharpTSArray array)
        {
            if (long.TryParse(prop, System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out long index)
                && index >= 0)
                array.Set(index, value);
            else
                array.SetNamedProperty(prop, value);
            return value;
        }
        if (_target is System.Collections.IList list
            && int.TryParse(prop, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int listIndex)
            && listIndex >= 0)
        {
            while (list.Count <= listIndex)
                list.Add(SharpTSUndefined.Instance);
            list[listIndex] = value;
            return value;
        }
        if (_target is SharpTSRegExp regex)
        {
            regex.SetPropertyStrict(prop, value, strictMode: false);
            return value;
        }
        if (_target is SharpTSInstance inst)
        {
            if (interp != null) inst.SetInterpreter(interp);
            var token = new Parsing.Token(Parsing.TokenType.IDENTIFIER, prop, null, 0);
            inst.Set(token, value);
            return value;
        }
        if (_target is Dictionary<string, object?> dict)
        {
            dict[prop] = value;
            return value;
        }
        return value;
    }

    private bool ForwardHas(string prop, Interpreter? interp)
    {
        if (_target is SharpTSProxy proxy)
            return proxy.TrapHas(prop, interp);
        if (FunctionObjectProperties.TryGetStorage(_target, interp, out var properties))
            return interp is null ? properties.HasProperty(prop) : interp.HasProperty(_target, prop);
        if (_target is SharpTSObject obj)
            return obj.HasProperty(prop);
        if (_target is SharpTSInstance inst)
            return inst.HasProperty(prop);
        if (_target is SharpTSArray arr)
        {
            if (double.TryParse(prop, out double index))
            {
                int i = (int)index;
                return i >= 0 && i < arr.Length;
            }
            return false;
        }
        if (_target is Dictionary<string, object?> dict)
            return dict.ContainsKey(prop);
        return false;
    }

    private bool ForwardDeleteProperty(string prop, Interpreter? interp)
    {
        if (_target is SharpTSProxy proxy)
            return proxy.TrapDeleteProperty(prop, interp);
        if (FunctionObjectProperties.TryGetStorage(_target, interp, out var properties))
            return properties.GetOwnPropertyDescriptor(prop) is null || properties.DeletePropertyStrict(prop, false);
        if (_target is ISharpTSOwnPropertyObject ownPropertyObject)
            return ownPropertyObject.OwnProperties.GetOwnPropertyDescriptor(prop) is null
                || ownPropertyObject.OwnProperties.DeletePropertyStrict(prop, false);
        if (_target is SharpTSObject obj)
            return obj.DeletePropertyStrict(prop, false);
        if (_target is SharpTSInstance inst)
            return inst.DeleteFieldStrict(prop, false);
        if (_target is SharpTSClassPrototype prototype)
            return prototype.DeleteProperty(prop);
        if (_target is Dictionary<string, object?> dict)
            return dict.Remove(prop);
        if (_target is SharpTSFunction function)
            return function.DeleteProperty(prop);
        if (_target is SharpTSArrowFunction arrow)
            return arrow.DeleteProperty(prop);
        if (_target is SharpTSArray array)
            return array.DeletePropertyStrict(prop, false);
        if (_target is SharpTSRegExp regex)
            return regex.DeleteProperty(prop);
        return true;
    }

    #endregion

    #region ISharpTSCallable (for apply trap)

    public int Arity() => _target is ISharpTSCallable callable ? callable.Arity() : 0;

    public object? Call(Interpreter interpreter, List<object?> arguments)
    {
        return TrapApply(null, arguments, interpreter);
    }

    #endregion

    /// <summary>
    /// Returns whether the proxy target is callable (function-like).
    /// Checks interpreter callables, compiled class Type tokens, delegates and emitted functions.
    /// </summary>
    public bool IsCallable => _target is SharpTSProxy proxy
        ? proxy.IsCallable
        : _target is ISharpTSCallable or Delegate or Type
        || _target?.GetType().Name is "$TSFunction" or "$BoundTSFunction"
            or "$PromisifiedFunction" or "$DeprecatedFunction" or "$FunctionPrototype";

    #region RuntimeValue Overloads

    public RuntimeValue TrapGetRV(string property, Interpreter? interpreter)
        => RuntimeValue.FromBoxed(TrapGet(property, interpreter));

    public RuntimeValue TrapSetRV(string property, object? value, Interpreter? interpreter)
        => RuntimeValue.FromBoxed(TrapSet(property, value, interpreter));

    public RuntimeValue TrapConstructRV(List<object?> args, Interpreter? interpreter)
        => RuntimeValue.FromBoxed(TrapConstruct(args, interpreter));

    #endregion

    public override string ToString() => "Proxy {}";

    /// <summary>
    /// Converts a trap result to boolean using JavaScript truthiness rules.
    /// </summary>
    private static bool ToBoolean(object? value)
    {
        if (value == null || IsUndefinedLike(value)) return false;
        return value switch
        {
        bool b => b,
        double d => d != 0 && !double.IsNaN(d),
        float f => f != 0 && !float.IsNaN(f),
        int i => i != 0,
        long l => l != 0,
        decimal m => m != 0,
        System.Numerics.BigInteger bigInteger => !bigInteger.IsZero,
        SharpTSBigInt bigInt => !bigInt.Value.IsZero,
        string s => s.Length > 0,
        _ => true
        };
    }
}
