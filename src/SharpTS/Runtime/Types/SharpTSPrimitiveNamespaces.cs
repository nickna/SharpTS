using SharpTS.Execution;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;

namespace SharpTS.Runtime.Types;

/// <summary>
/// Singleton representing the String namespace/constructor.
/// Callable as String(value) for type conversion, and provides static methods.
/// </summary>
public class SharpTSStringNamespace : ISharpTSCallable, ISharpTSPrimitiveConstructor
{
    /// <summary>
    /// Process-wide template instance. Retained as the BuiltInRegistry singleton (existence
    /// checks like <c>"String" in globalThis</c>), but guest reads resolve to a per-realm
    /// instance (see <c>Interpreter.GetStringNamespace</c>) so expando writes stay
    /// realm-local rather than leaking between programs sharing a process. Mirrors Math /
    /// JSON / Object (#101).
    /// </summary>
    public static readonly SharpTSStringNamespace Instance = new();
    // internal (not private) so each Interpreter can construct its own realm instance;
    // the built-in members are stateless, only the _extras overlay differs.
    internal SharpTSStringNamespace() { }

    private readonly SharpTSObject _extras = new([]);
    private bool _builtInPropertiesInitialized;
    internal Func<SharpTSStringPrototype>? RealmPrototypeFactory { get; set; }
    private readonly Dictionary<string, object?> _realmBuiltIns = [];

    private void EnsureBuiltInProperties()
    {
        if (_builtInPropertiesInitialized) return;
        _builtInPropertiesInitialized = true;
        DefineIntrinsic("length", 1.0, writable: false, configurable: true);
        DefineIntrinsic("name", "String", writable: false, configurable: true);
        DefineIntrinsic("prototype", RealmPrototypeFactory?.Invoke() ?? SharpTSStringPrototype.Instance,
            writable: false, configurable: false);
        foreach (string name in StringBuiltIns.StaticMemberNames)
            DefineIntrinsic(name, GetIntrinsicMember(name), writable: true, configurable: true);
    }

    private void DefineIntrinsic(string name, object? value, bool writable, bool configurable)
        => _extras.DefineProperty(name, new SharpTSPropertyDescriptor(
            value, writable: writable, enumerable: false, configurable: configurable)
            { HasValue = true });

    public bool HasExtra(string name) => HasOwnProperty(name);
    public object? TryGetExtra(string name) => GetMember(name);

    public void SetExtra(string name, object? value)
    {
        EnsureBuiltInProperties();
        _extras.SetProperty(name, value);
    }

    public bool DefineExtraProperty(string name, SharpTSPropertyDescriptor descriptor)
    {
        EnsureBuiltInProperties();
        return _extras.DefineProperty(name, descriptor);
    }
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
    {
        EnsureBuiltInProperties();
        return _extras.GetOwnPropertyDescriptor(name);
    }
    public ISharpTSCallable? GetExtraGetter(string name) => _extras.GetGetter(name);
    public ISharpTSCallable? GetExtraSetter(string name) => _extras.GetSetter(name);
    public bool DeleteProperty(string name) => DeletePropertyStrict(name, false);
    public bool DeletePropertyStrict(string name, bool strictMode)
    {
        EnsureBuiltInProperties();
        return _extras.DeletePropertyStrict(name, strictMode);
    }
    public IEnumerable<string> OwnEnumerableKeys()
    {
        EnsureBuiltInProperties();
        return _extras.OwnEnumerableKeys();
    }
    public IEnumerable<string> OwnStringKeys()
    {
        EnsureBuiltInProperties();
        return _extras.OwnVisibleStringKeys();
    }
    public bool HasOwnProperty(string name)
        => GetOwnPropertyDescriptor(name) is not null;

    public bool DefineProperty(SharpTSSymbol symbol, SharpTSPropertyDescriptor descriptor)
    {
        EnsureBuiltInProperties();
        return _extras.DefineProperty(symbol, descriptor);
    }
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(SharpTSSymbol symbol)
        => _extras.GetOwnPropertyDescriptor(symbol);
    public IEnumerable<SharpTSSymbol> GetSymbolPropertyNames() => _extras.GetSymbolPropertyNames();
    public bool DeleteBySymbolStrict(SharpTSSymbol symbol, bool strictMode)
        => _extras.DeleteBySymbolStrict(symbol, strictMode);
    bool ISharpTSSymbolPropertyBag.HasSymbolProperty(SharpTSSymbol symbol)
        => _extras.HasSymbolProperty(symbol);
    object? ISharpTSSymbolPropertyBag.GetBySymbol(SharpTSSymbol symbol) => _extras.GetBySymbol(symbol);
    bool ISharpTSSymbolPropertyBag.TryGetSymbolAccessor(
        SharpTSSymbol symbol, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
        => _extras.TryGetSymbolAccessor(symbol, out getter, out setter);
    void ISharpTSSymbolPropertyBag.SetBySymbolStrict(
        SharpTSSymbol symbol, object? value, bool strictMode)
    {
        EnsureBuiltInProperties();
        _extras.SetBySymbolStrict(symbol, value, strictMode);
    }

    public int Arity() => 1;

    public object? Call(Interpreter interpreter, List<object?> arguments)
    {
        if (arguments.Count == 0) return "";
        var arg = arguments[0];
        if (arg is SharpTSUndefined) return "undefined";
        if (arg == null) return "null";
        if (arg is bool b) return b ? "true" : "false";
        if (arg is double d) return Compilation.RuntimeTypes.FormatNumber(d);
        // ECMA-262 7.1.17 ToString(bigint) = BigInt::toString = bare numeric form
        // ("42"), NOT the "42n" debug form used by console.log / util.inspect.
        if (arg is SharpTSBigInt bi) return bi.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (arg is SharpTSArray) return interpreter.ToStringForStringCall(arg);
        if (arg is SharpTSPromise) return interpreter.ToStringForBuiltInArgument(arg);
        // A boxed wrapper / plain object goes through ToString = ToPrimitive
        // (string hint) then stringify, honoring an own toString override and
        // unwrapping a bare wrapper to its primitive (#574). A raw Symbol is
        // exempt from the ToString TypeError per §22.1.1.1 — fall through to its
        // descriptive string.
        if (arg is SharpTSObject) return interpreter.ToStringForStringCall(arg);
        // A class instance (incl. Error subclasses) resolves toString through its
        // class chain; route it through ToString so String(new TypeError("x"))
        // yields "TypeError: x" rather than the C# "TypeError instance" form
        // (#921/#922 follow-up). ToStringForStringCall stringifies via the
        // instance's own toString.
        if (arg is SharpTSInstance) return interpreter.ToStringForStringCall(arg);
        if (arg is SharpTSGlobalThis) return interpreter.ToStringForStringCall(arg);
        if (arg is ISharpTSCallable) return interpreter.ToStringForStringCall(arg);
        return arg.ToString() ?? "";
    }

    /// <summary>
    /// Returns <c>String.prototype</c> so real-world patterns like
    /// <c>String.prototype.trim.call(x)</c> resolve correctly; built-in static
    /// methods (String.raw, String.fromCharCode, ...) fall through to the
    /// registry lookup.
    /// </summary>
    public object? GetMember(string name)
    {
        var descriptor = GetOwnPropertyDescriptor(name);
        return descriptor is null ? null
            : descriptor.HasGet || descriptor.HasSet ? SharpTSUndefined.Instance
            : descriptor.Value;
    }

    private object? GetIntrinsicMember(string name)
    {
        if (_realmBuiltIns.TryGetValue(name, out var cached)) return cached;
        var member = StringBuiltIns.GetStaticMember(name);
        if (member is BuiltInMethod method) member = method.CloneForRealm();
        if (member != null) _realmBuiltIns[name] = member;
        return member;
    }

    public override string ToString() => "function String() { [native code] }";
}

/// <summary>
/// <c>String.prototype</c>. Exposes every registered String method as an
/// unbound <see cref="BuiltInMethod"/> via <see cref="StringBuiltIns"/>,
/// wrapped so <c>String.prototype.trim.call(value)</c> throws a proper
/// TypeError on null/undefined receivers and ToString-coerces every other
/// receiver per ECMA-262 before dispatch. Also accepts arbitrary user-assigned
/// properties (ECMA-262: String.prototype is an ordinary object).
/// </summary>
public sealed class SharpTSStringPrototype : ISharpTSMutableBuiltIn, ISharpTSSymbolPropertyBag
{
    /// <summary>
    /// The constructor this prototype reports as its <c>constructor</c> property. Set by the
    /// Interpreter to its per-realm SharpTSStringNamespace instance so
    /// <c>String.prototype.constructor === String</c> holds — the bare global resolves
    /// per-realm, so pointing at the process-wide singleton here would break that identity.
    /// </summary>
    internal SharpTSStringNamespace? RealmConstructor { get; set; }

    /// <summary>
    /// Process-wide template instance. Retained as a fallback, but guest reads
    /// of <c>String.prototype</c> resolve to a per-realm instance (see
    /// <c>Interpreter.GetStringPrototype</c>) so user-added properties stay
    /// realm-local and don't race across worker threads. Mirrors the per-realm
    /// RegExp.prototype (#101).
    /// </summary>
    public static readonly SharpTSStringPrototype Instance = new();
    // internal (not private) so each Interpreter can construct its own realm
    // instance with its own overlay and method cache.
    internal SharpTSStringPrototype()
    {
        _overlay.DefineProperty("length", new SharpTSPropertyDescriptor(
            0d, writable: false, enumerable: false, configurable: false));
        var iterator = new StringPrototypeMethodWrapper(
            "[Symbol.iterator]",
            StringBuiltIns.GetPrototypeMethod("[Symbol.iterator]")!);
        _overlay.DefineProperty(SharpTSSymbol.Iterator, new SharpTSPropertyDescriptor
        {
            Value = iterator,
            HasValue = true,
            Writable = true,
            HasWritable = true,
            Enumerable = false,
            HasEnumerable = true,
            Configurable = true,
            HasConfigurable = true,
        });
    }

    private readonly PrototypePropertyOverlay _overlay = new(IsBuiltIn);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, StringPrototypeMethodWrapper>
        _methodCache = new(StringComparer.Ordinal);
    public bool HasExtra(string name) => _overlay.HasExtra(name);
    public object? TryGetExtra(string name) => _overlay.GetProperty(name);
    public void SetExtra(string name, object? value)
    {
        if (!_overlay.IsExtensible && !_overlay.HasExtra(name))
        {
            DefineExtraProperty(name, new SharpTSPropertyDescriptor { Value = value, HasValue = true });
            return;
        }
        _overlay.SetProperty(name, value);
    }
    public bool DefineExtraProperty(string name, SharpTSPropertyDescriptor descriptor)
        => _overlay.DefinePropertyPreservingVirtualData(name, descriptor, GetMember);
    internal void PreventExtensionsOwnProperties() => _overlay.PreventExtensions();
    internal void FreezeOwnProperties() => _overlay.Freeze();
    internal void SealOwnProperties() => _overlay.Seal();
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
        => _overlay.GetOwnPropertyDescriptor(name, GetMember);
    internal SharpTSPropertyDescriptor? GetStoredOwnPropertyDescriptor(string name)
        => _overlay.GetOwnPropertyDescriptor(name);
    public ISharpTSCallable? GetExtraGetter(string name) => _overlay.GetGetter(name);
    public ISharpTSCallable? GetExtraSetter(string name) => _overlay.GetSetter(name);
    internal IEnumerable<SharpTSSymbol> GetSymbolPropertyNames()
        => _overlay.GetSymbolPropertyNames();
    internal object? GetBySymbol(SharpTSSymbol symbol) => _overlay.GetBySymbol(symbol);
    internal void SetBySymbolStrict(SharpTSSymbol symbol, object? value, bool strictMode)
        => _overlay.SetBySymbolStrict(symbol, value, strictMode);
    internal bool DeleteBySymbolStrict(SharpTSSymbol symbol, bool strictMode)
        => _overlay.DeleteBySymbolStrict(symbol, strictMode);
    internal bool DefineProperty(SharpTSSymbol symbol, SharpTSPropertyDescriptor descriptor)
        => _overlay.DefineProperty(symbol, descriptor);
    internal SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(SharpTSSymbol symbol)
        => _overlay.GetOwnPropertyDescriptor(symbol);
    bool ISharpTSSymbolPropertyBag.HasSymbolProperty(SharpTSSymbol symbol)
        => _overlay.HasSymbolProperty(symbol);
    object? ISharpTSSymbolPropertyBag.GetBySymbol(SharpTSSymbol symbol)
        => _overlay.GetBySymbol(symbol);
    bool ISharpTSSymbolPropertyBag.TryGetSymbolAccessor(
        SharpTSSymbol symbol, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
        => _overlay.TryGetSymbolAccessor(symbol, out getter, out setter);
    void ISharpTSSymbolPropertyBag.SetBySymbolStrict(
        SharpTSSymbol symbol, object? value, bool strictMode)
        => _overlay.SetBySymbolStrict(symbol, value, strictMode);

    private static bool IsBuiltIn(string name)
        => name == "constructor" || StringBuiltIns.GetPrototypeMethod(name) != null;

    public bool HasOwnProperty(string name) => _overlay.HasOwnProperty(name);

    public bool DeleteProperty(string name) => _overlay.DeleteProperty(name);

    public IEnumerable<string> OwnEnumerableKeys() => _overlay.OwnEnumerableKeys();
    internal IEnumerable<string> OwnStringKeys() => _overlay.OwnVisibleStringKeys();

    // A primitive has no own method names. An unshadowed virtual method on
    // this prototype therefore resolves before any inherited descriptor.
    internal BuiltInMethod? GetUnmodifiedMethod(string name)
        => _overlay.IsUnmodified(name) ? StringBuiltIns.GetPrototypeMethod(name) : null;

    public object? GetMember(string name)
    {
        if (_overlay.TryGetOverride(name, out var value)) return value;
        if (name == "constructor") return RealmConstructor ?? (object)SharpTSStringNamespace.Instance;
        var method = StringBuiltIns.GetPrototypeMethod(name);
        if (method is null) return null;
        return _methodCache.GetOrAdd(name,
            static (key, implementation) => new StringPrototypeMethodWrapper(key, implementation), method);
    }

    public override string ToString() => "[object String]";
}

/// <summary>
/// Adapter around a String <see cref="BuiltInMethod"/>. Throws TypeError for
/// null/undefined receivers and otherwise coerces the receiver to a string
/// (ToString — the abstract operation, not the method) before binding and
/// dispatching.
/// </summary>
internal sealed class StringPrototypeMethodWrapper : ISharpTSCallable, IBuiltInFunctionMetadata
{
    private readonly string _name;
    private readonly BuiltInMethod _inner;
    private readonly HashSet<string> _deletedMetadataProperties;
    private readonly object? _receiver;
    private readonly bool _hasReceiver;

    public StringPrototypeMethodWrapper(string name, BuiltInMethod inner)
    {
        _name = name;
        _inner = inner;
        _deletedMetadataProperties = [];
    }

    private StringPrototypeMethodWrapper(
        string name,
        BuiltInMethod inner,
        HashSet<string> deletedMetadataProperties,
        object? receiver)
    {
        _name = name;
        _inner = inner;
        _deletedMetadataProperties = deletedMetadataProperties;
        _receiver = receiver;
        _hasReceiver = true;
    }

    public int Arity() => _inner.SpecLength;

    public StringPrototypeMethodWrapper Bind(object? receiver)
        => new(_name, _inner, _deletedMetadataProperties, receiver);

    internal BuiltInMethod BindPrimitive(string receiver) => _inner.Bind(receiver);

    public string FunctionName => _name;

    public bool HasMetadataProperty(string name)
        => name is "name" or "length"
            && !_deletedMetadataProperties.Contains(name);

    public bool DeleteMetadataProperty(string name)
    {
        if (name is not ("name" or "length"))
            return true;
        _deletedMetadataProperties.Add(name);
        return true;
    }

    public object? Call(Interpreter interpreter, List<object?> arguments)
    {
        if (!_hasReceiver || _receiver is null or SharpTSUndefined)
        {
            throw new ThrowException(new SharpTSTypeError(
                $"String.prototype.{_name} called on null or undefined"));
        }

        // The string implementation already performs protocol dispatch and
        // observable argument reads. Use it directly when no receiver coercion
        // is needed, rather than repeating those operations in the generic adapter.
        if (_receiver is string text)
            return BindPrimitive(text).Call(interpreter, arguments);

        if (_name is "replace" or "replaceAll"
            && StringBuiltIns.TryInvokeCustomReplace(
                interpreter, _receiver, arguments,
                requireGlobalRegExp: _name == "replaceAll",
                out object? customResult))
        {
            return customResult;
        }

        if (_name == "match"
            && StringBuiltIns.TryInvokeCustomMatch(
                interpreter, _receiver, arguments, out object? matchResult))
        {
            return matchResult;
        }

        if (_name == "search"
            && StringBuiltIns.TryInvokeCustomSearch(
                interpreter, _receiver, arguments, out object? searchResult))
        {
            return searchResult;
        }

        if (_name == "split")
        {
            return StringBuiltIns.Split(interpreter, _receiver,
                arguments.Count > 0 ? arguments[0] : SharpTSUndefined.Instance,
                arguments.Count > 1 ? arguments[1] : SharpTSUndefined.Instance).ToObject();
        }

        if (_name == "matchAll"
            && StringBuiltIns.TryInvokeCustomMatchAll(
                interpreter, _receiver, arguments, out object? matchAllResult))
        {
            return matchAllResult;
        }

        if (_name is "toString" or "valueOf")
        {
            bool isStringReceiver = _receiver is string or SharpTSStringPrototype
                || _receiver is SharpTSObject boxed
                    && boxed.GetProperty("__primitiveType") is "String";
            if (!isStringReceiver)
            {
                throw new ThrowException(new SharpTSTypeError(
                    $"String.prototype.{_name} called on incompatible receiver"));
            }
            // These two intrinsics read [[StringData]] without invoking any
            // conversion hooks. Generic String methods below perform ToString.
            return _receiver is SharpTSObject stringObject
                ? stringObject.GetProperty("__primitiveValue") as string ?? ""
                : "";
        }

        var coerced = _receiver is SharpTSStringPrototype
            ? ""
            : interpreter.ToStringForBuiltInArgument(_receiver);
        if (_name == "replace")
        {
            return StringBuiltIns.ReplaceWithoutSymbolDispatch(interpreter, coerced,
                arguments.Count > 0 ? arguments[0] : SharpTSUndefined.Instance,
                arguments.Count > 1 ? arguments[1] : SharpTSUndefined.Instance).ToObject();
        }
        if (_name == "replaceAll")
        {
            return StringBuiltIns.ReplaceAllWithoutSymbolDispatch(interpreter, coerced,
                arguments.Count > 0 ? arguments[0] : SharpTSUndefined.Instance,
                arguments.Count > 1 ? arguments[1] : SharpTSUndefined.Instance).ToObject();
        }
        if (_name == "matchAll")
        {
            return StringBuiltIns.MatchAllWithoutSymbolDispatch(interpreter, coerced,
                arguments.Count > 0 ? arguments[0] : SharpTSUndefined.Instance).ToObject();
        }
        return _inner.Bind(coerced).Call(interpreter, arguments);
    }

    public override string ToString() => $"function {_name}() {{ [native code] }}";
}

/// <summary>
/// Realm-local <c>BigInt.prototype</c> object. BigInt conversion is exposed by
/// a first-class global function, while this ordinary mutable object carries
/// its constructor back-reference and guest-defined properties.
/// </summary>
public sealed class SharpTSBigIntPrototype : ISharpTSMutableBuiltIn, ISharpTSSymbolPropertyBag
{
    internal object? RealmConstructor { get; set; }
    private readonly PrototypePropertyOverlay _overlay = new(IsBuiltIn, preserveBuiltInAssignmentAttributes: true);
    private readonly Dictionary<string, BigIntPrototypeMethodWrapper> _methodCache = [];

    internal SharpTSBigIntPrototype()
    {
        _overlay.DefineProperty(SharpTSSymbol.ToStringTag, new SharpTSPropertyDescriptor
        {
            Value = "BigInt",
            HasValue = true,
            Writable = false,
            HasWritable = true,
            Enumerable = false,
            HasEnumerable = true,
            Configurable = true,
            HasConfigurable = true,
        });
    }

    public bool HasExtra(string name) => _overlay.HasExtra(name);
    public object? TryGetExtra(string name) => _overlay.GetProperty(name);
    public void SetExtra(string name, object? value) => _overlay.SetProperty(name, value);
    public bool DefineExtraProperty(string name, SharpTSPropertyDescriptor descriptor)
        => _overlay.DefineProperty(name, descriptor);
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
        => _overlay.GetOwnPropertyDescriptor(name);
    public ISharpTSCallable? GetExtraGetter(string name) => _overlay.GetGetter(name);
    public ISharpTSCallable? GetExtraSetter(string name) => _overlay.GetSetter(name);
    private static bool IsBuiltIn(string name) => name is "constructor" or "valueOf" or "toString" or "toLocaleString";

    public bool HasOwnProperty(string name) => _overlay.HasOwnProperty(name);
    public bool DeleteProperty(string name) => _overlay.DeleteProperty(name);
    public IEnumerable<string> OwnEnumerableKeys() => _overlay.OwnEnumerableKeys();
    internal bool DefineProperty(SharpTSSymbol symbol, SharpTSPropertyDescriptor descriptor)
        => _overlay.DefineProperty(symbol, descriptor);
    internal SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(SharpTSSymbol symbol)
        => _overlay.GetOwnPropertyDescriptor(symbol);
    internal bool DeleteBySymbolStrict(SharpTSSymbol symbol, bool strictMode)
        => _overlay.DeleteBySymbolStrict(symbol, strictMode);
    bool ISharpTSSymbolPropertyBag.HasSymbolProperty(SharpTSSymbol symbol)
        => _overlay.HasSymbolProperty(symbol);
    object? ISharpTSSymbolPropertyBag.GetBySymbol(SharpTSSymbol symbol)
        => _overlay.GetBySymbol(symbol);
    bool ISharpTSSymbolPropertyBag.TryGetSymbolAccessor(
        SharpTSSymbol symbol, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
        => _overlay.TryGetSymbolAccessor(symbol, out getter, out setter);
    void ISharpTSSymbolPropertyBag.SetBySymbolStrict(
        SharpTSSymbol symbol, object? value, bool strictMode)
        => _overlay.SetBySymbolStrict(symbol, value, strictMode);
    public object? GetMember(string name)
    {
        if (_overlay.TryGetOverride(name, out var value)) return value;
        if (name == "constructor") return RealmConstructor;
        return name is "valueOf" or "toString" or "toLocaleString"
            ? _methodCache.GetValueOrDefault(name)
                ?? (_methodCache[name] = new BigIntPrototypeMethodWrapper(name))
            : null;
    }
    public override string ToString() => "[object BigInt]";
}

internal sealed class BigIntPrototypeMethodWrapper : ISharpTSCallable, IBuiltInFunctionMetadata
{
    private readonly string _name;
    private readonly BuiltInFunctionMetadata _metadata;
    private readonly object? _receiver;
    private readonly bool _hasReceiver;

    public BigIntPrototypeMethodWrapper(string name)
    {
        _name = name;
        _metadata = new BuiltInFunctionMetadata();
    }

    private BigIntPrototypeMethodWrapper(
        string name, BuiltInFunctionMetadata metadata, object? receiver)
    {
        _name = name;
        _metadata = metadata;
        _receiver = receiver;
        _hasReceiver = true;
    }

    public BigIntPrototypeMethodWrapper Bind(object? receiver)
        => new(_name, _metadata, receiver);
    public int Arity() => 0;
    public string FunctionName => _name;
    public bool HasMetadataProperty(string name) => _metadata.Has(name);
    public bool DeleteMetadataProperty(string name) => _metadata.Delete(name);

    public object? Call(Interpreter interpreter, List<object?> arguments)
    {
        SharpTSBigInt? value = _receiver switch
        {
            SharpTSBigInt primitive => primitive,
            SharpTSObject boxed when boxed.GetProperty("__primitiveType") is "BigInt"
                => boxed.GetProperty("__primitiveValue") as SharpTSBigInt,
            _ => null,
        };
        if (!_hasReceiver || value is null)
            throw new ThrowException(new SharpTSTypeError(
                $"BigInt.prototype.{_name} called on incompatible receiver"));
        if (_name == "valueOf") return value;
        var method = BigIntBuiltIns.GetInstanceMember(value, _name) as ISharpTSCallable
            ?? throw new ThrowException(new SharpTSTypeError(
                $"BigInt.prototype.{_name} is unavailable"));
        return method.Call(interpreter, arguments);
    }

    public override string ToString() => $"function {_name}() {{ [native code] }}";
}

/// <summary>Realm-local ordinary object backing <c>Symbol.prototype</c>.</summary>
public sealed class SharpTSSymbolPrototype : ISharpTSMutableBuiltIn
{
    internal object? RealmConstructor { get; set; }
    private readonly PrototypePropertyOverlay _overlay = new(IsBuiltIn, preserveBuiltInAssignmentAttributes: true);
    private readonly Dictionary<string, SymbolPrototypeMethodWrapper> _methodCache = [];

    internal SharpTSSymbolPrototype() { }

    public bool HasExtra(string name) => _overlay.HasExtra(name);
    public object? TryGetExtra(string name) => _overlay.GetProperty(name);
    public void SetExtra(string name, object? value) => _overlay.SetProperty(name, value);
    public bool DefineExtraProperty(string name, SharpTSPropertyDescriptor descriptor)
        => _overlay.DefineProperty(name, descriptor);
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
        => _overlay.GetOwnPropertyDescriptor(name);
    public ISharpTSCallable? GetExtraGetter(string name) => _overlay.GetGetter(name);
    public ISharpTSCallable? GetExtraSetter(string name) => _overlay.GetSetter(name);
    private static bool IsBuiltIn(string name) => name is "constructor" or "toString" or "valueOf";

    public bool HasOwnProperty(string name) => _overlay.HasOwnProperty(name);
    public bool DeleteProperty(string name) => _overlay.DeleteProperty(name);
    public IEnumerable<string> OwnEnumerableKeys() => _overlay.OwnEnumerableKeys();
    public object? GetMember(string name)
    {
        if (_overlay.TryGetOverride(name, out var value)) return value;
        if (name == "constructor") return RealmConstructor;
        return name is "toString" or "valueOf"
            ? _methodCache.GetValueOrDefault(name)
                ?? (_methodCache[name] = new SymbolPrototypeMethodWrapper(name))
            : null;
    }
    public override string ToString() => "[object Symbol]";
}

internal sealed class SymbolPrototypeMethodWrapper : ISharpTSCallable, IBuiltInFunctionMetadata
{
    private readonly string _name;
    private readonly BuiltInFunctionMetadata _metadata;
    private readonly object? _receiver;
    private readonly bool _hasReceiver;

    public SymbolPrototypeMethodWrapper(string name)
    {
        _name = name;
        _metadata = new BuiltInFunctionMetadata();
    }

    private SymbolPrototypeMethodWrapper(
        string name, BuiltInFunctionMetadata metadata, object? receiver)
    {
        _name = name;
        _metadata = metadata;
        _receiver = receiver;
        _hasReceiver = true;
    }

    public SymbolPrototypeMethodWrapper Bind(object? receiver)
        => new(_name, _metadata, receiver);
    public int Arity() => 0;
    public string FunctionName => _name;
    public bool HasMetadataProperty(string name) => _metadata.Has(name);
    public bool DeleteMetadataProperty(string name) => _metadata.Delete(name);

    public object? Call(Interpreter interpreter, List<object?> arguments)
    {
        SharpTSSymbol? symbol = _receiver switch
        {
            SharpTSSymbol primitive => primitive,
            SharpTSObject boxed when boxed.GetProperty("__primitiveType") is "Symbol"
                => boxed.GetProperty("__primitiveValue") as SharpTSSymbol,
            _ => null,
        };
        if (!_hasReceiver || symbol is null)
            throw new ThrowException(new SharpTSTypeError(
                $"Symbol.prototype.{_name} called on incompatible receiver"));
        return _name == "toString" ? symbol.ToString() : symbol;
    }

    public override string ToString() => $"function {_name}() {{ [native code] }}";
}

/// <summary>
/// Singleton representing the Number namespace/constructor.
/// Callable as Number(value) for type conversion, and provides static methods.
/// </summary>
public class SharpTSNumberNamespace : ISharpTSCallable, ISharpTSPrimitiveConstructor
{
    /// <summary>
    /// Process-wide template instance. Retained as the BuiltInRegistry singleton (existence
    /// checks like <c>"Number" in globalThis</c>), but guest reads resolve to a per-realm
    /// instance (see <c>Interpreter.GetNumberNamespace</c>) so expando writes stay
    /// realm-local rather than leaking between programs sharing a process. Mirrors Math /
    /// JSON / Object (#101).
    /// </summary>
    public static readonly SharpTSNumberNamespace Instance = new();
    // internal (not private) so each Interpreter can construct its own realm instance;
    // the built-in members are stateless, only the _extras overlay differs.
    internal SharpTSNumberNamespace() { }

    // ECMA-262 makes a constructor object ordinary and extensible, so `Number.foo = 1`
    // must take. Descriptor-aware storage keeps defineProperty attributes intact.
    private readonly SharpTSObject _extras = new([]);
    private readonly Dictionary<string, object?> _realmBuiltIns = [];
    private bool _builtInPropertiesInitialized;
    internal Func<SharpTSNumberPrototype>? RealmPrototypeFactory { get; set; }

    internal void SetRealmBuiltInAlias(string name, object value)
        => _realmBuiltIns[name] = value;

    private void EnsureBuiltInProperties()
    {
        if (_builtInPropertiesInitialized) return;
        _builtInPropertiesInitialized = true;
        DefineIntrinsic("length", 1.0, writable: false, configurable: true);
        DefineIntrinsic("name", "Number", writable: false, configurable: true);
        DefineIntrinsic("prototype", RealmPrototypeFactory?.Invoke() ?? SharpTSNumberPrototype.Instance,
            writable: false, configurable: false);
        foreach (string name in NumberBuiltIns.StaticMemberNames)
        {
            bool constant = NumberBuiltIns.GetStaticMember(name) is BuiltInMethod { IsConstant: true };
            DefineIntrinsic(name, GetIntrinsicMember(name), writable: !constant, configurable: !constant);
        }
    }

    private void DefineIntrinsic(string name, object? value, bool writable, bool configurable)
        => _extras.DefineProperty(name, new SharpTSPropertyDescriptor(
            value, writable: writable, enumerable: false, configurable: configurable)
            { HasValue = true });

    public bool HasExtra(string name) => HasOwnProperty(name);
    public object? TryGetExtra(string name) => GetMember(name);

    /// <summary>
    /// Assigns an expando. A write targeting a numeric constant is dropped because those
    /// slots are non-writable; built-in methods are ordinary writable/configurable data
    /// properties and therefore may be replaced.
    /// </summary>
    public void SetExtra(string name, object? value)
    {
        EnsureBuiltInProperties();
        _extras.SetProperty(name, value);
    }

    public bool DefineExtraProperty(string name, SharpTSPropertyDescriptor descriptor)
    {
        EnsureBuiltInProperties();
        return _extras.DefineProperty(name, descriptor);
    }
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
    {
        EnsureBuiltInProperties();
        return _extras.GetOwnPropertyDescriptor(name);
    }
    public ISharpTSCallable? GetExtraGetter(string name) => _extras.GetGetter(name);
    public ISharpTSCallable? GetExtraSetter(string name) => _extras.GetSetter(name);
    public bool DeleteProperty(string name) => DeletePropertyStrict(name, false);
    public bool DeletePropertyStrict(string name, bool strictMode)
    {
        EnsureBuiltInProperties();
        return _extras.DeletePropertyStrict(name, strictMode);
    }
    public IEnumerable<string> OwnEnumerableKeys()
    {
        EnsureBuiltInProperties();
        return _extras.OwnEnumerableKeys();
    }
    public IEnumerable<string> OwnStringKeys()
    {
        EnsureBuiltInProperties();
        return _extras.OwnVisibleStringKeys();
    }
    public bool HasOwnProperty(string name)
        => GetOwnPropertyDescriptor(name) is not null;

    public bool DefineProperty(SharpTSSymbol symbol, SharpTSPropertyDescriptor descriptor)
    {
        EnsureBuiltInProperties();
        return _extras.DefineProperty(symbol, descriptor);
    }
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(SharpTSSymbol symbol)
        => _extras.GetOwnPropertyDescriptor(symbol);
    public IEnumerable<SharpTSSymbol> GetSymbolPropertyNames() => _extras.GetSymbolPropertyNames();
    public bool DeleteBySymbolStrict(SharpTSSymbol symbol, bool strictMode)
        => _extras.DeleteBySymbolStrict(symbol, strictMode);
    bool ISharpTSSymbolPropertyBag.HasSymbolProperty(SharpTSSymbol symbol)
        => _extras.HasSymbolProperty(symbol);
    object? ISharpTSSymbolPropertyBag.GetBySymbol(SharpTSSymbol symbol) => _extras.GetBySymbol(symbol);
    bool ISharpTSSymbolPropertyBag.TryGetSymbolAccessor(
        SharpTSSymbol symbol, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
        => _extras.TryGetSymbolAccessor(symbol, out getter, out setter);
    void ISharpTSSymbolPropertyBag.SetBySymbolStrict(
        SharpTSSymbol symbol, object? value, bool strictMode)
    {
        EnsureBuiltInProperties();
        _extras.SetBySymbolStrict(symbol, value, strictMode);
    }

    public int Arity() => 1;

    public object? Call(Interpreter interpreter, List<object?> arguments)
    {
        if (arguments.Count == 0) return 0.0;
        var arg = arguments[0];
        // Number(bigint) is an explicit, allowed conversion (ECMA-262 21.1.1.1
        // step 3): it returns the numeric value, even though *implicit* ToNumber
        // on a bigint throws a TypeError. The radix-free decimal magnitude maps
        // to the nearest double.
        if (arg is SharpTSBigInt bi) return NumberBuiltIns.BigIntToNumber(bi.Value);
        return interpreter.ToNumberWithPrimitive(arg);
    }

    /// <summary>
    /// Returns <c>Number.prototype</c> (so <c>Number.prototype.toString.call(x)</c>
    /// resolves), with built-in static members (Number.MAX_VALUE, isNaN, etc.)
    /// falling through to the registry.
    /// </summary>
    public object? GetMember(string name)
    {
        var descriptor = GetOwnPropertyDescriptor(name);
        return descriptor is null ? null
            : descriptor.HasGet || descriptor.HasSet ? SharpTSUndefined.Instance
            : descriptor.Value;
    }

    private object? GetIntrinsicMember(string name)
    {
        if (_realmBuiltIns.TryGetValue(name, out var cached)) return cached;
        // Materialize constant-wrapping members (MAX_VALUE, EPSILON, …) here rather than
        // leaving the wrapper for each read path to unwrap — a per-realm intrinsic bypasses
        // the namespace static fast-path in EvaluateGet that used to do it.
        var member = NumberBuiltIns.GetStaticMember(name);
        if (member is BuiltInMethod { IsConstant: true } constant) return constant.ConstantValue;
        // Built-in function metadata is configurable. Keep each realm's copy isolated so a
        // delete/redefinition of `name` or `length` cannot leak into another interpreter.
        if (member is BuiltInMethod method) member = method.CloneForRealm();
        if (member != null) _realmBuiltIns[name] = member;
        return member;
    }

    public override string ToString() => "function Number() { [native code] }";
}

/// <summary>
/// <c>Number.prototype</c>. Exposes registered Number instance methods
/// (toFixed, toPrecision, toExponential, toString) as unbound callables
/// wrapped to coerce the receiver to a number per ECMA-262.
/// Also accepts arbitrary user-assigned properties (ECMA-262: Number.prototype is
/// an ordinary object — Test262 sets indexed elements and <c>length</c> on it
/// before invoking Array.prototype.* with a number primitive as the receiver).
/// </summary>
public sealed class SharpTSNumberPrototype : ISharpTSMutableBuiltIn, ISharpTSSymbolPropertyBag
{
    /// <summary>
    /// The constructor this prototype reports as its <c>constructor</c> property. Set by the
    /// Interpreter to its per-realm SharpTSNumberNamespace instance so
    /// <c>Number.prototype.constructor === Number</c> holds — the bare global resolves
    /// per-realm, so pointing at the process-wide singleton here would break that identity.
    /// </summary>
    internal SharpTSNumberNamespace? RealmConstructor { get; set; }

    /// <summary>
    /// Process-wide template instance. Retained as a fallback, but guest reads
    /// of <c>Number.prototype</c> resolve to a per-realm instance (see
    /// <c>Interpreter.GetNumberPrototype</c>) so user-added properties stay
    /// realm-local and don't race across worker threads. Mirrors the per-realm
    /// RegExp.prototype (#101).
    /// </summary>
    public static readonly SharpTSNumberPrototype Instance = new();
    // internal (not private) so each Interpreter can construct its own realm
    // instance with its own overlay and method cache.
    internal SharpTSNumberPrototype() { }

    internal bool HasExplicitPrototype { get; private set; }
    internal object? ExplicitPrototype { get; private set; }
    internal void SetExplicitPrototype(object? prototype)
    {
        ExplicitPrototype = prototype;
        HasExplicitPrototype = true;
    }

    private readonly PrototypePropertyOverlay _overlay = new(IsBuiltIn,
        initialStringKeys: ["constructor", "toExponential", "toFixed", "toPrecision", "toString", "valueOf", "toLocaleString"]);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, NumberPrototypeMethodWrapper>
        _methodCache = new(StringComparer.Ordinal);
    public bool HasExtra(string name) => _overlay.HasExtra(name);
    public object? TryGetExtra(string name) => _overlay.GetProperty(name);
    public void SetExtra(string name, object? value)
    {
        if (!_overlay.IsExtensible && !_overlay.HasExtra(name))
        {
            DefineExtraProperty(name, new SharpTSPropertyDescriptor { Value = value, HasValue = true });
            return;
        }
        _overlay.SetProperty(name, value);
    }
    public bool DefineExtraProperty(string name, SharpTSPropertyDescriptor descriptor)
        => _overlay.DefinePropertyPreservingVirtualData(name, descriptor, GetMember);
    internal void PreventExtensionsOwnProperties() => _overlay.PreventExtensions();
    internal void FreezeOwnProperties() => _overlay.Freeze();
    internal void SealOwnProperties() => _overlay.Seal();
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
        => _overlay.GetOwnPropertyDescriptor(name, GetMember);
    internal SharpTSPropertyDescriptor? GetOwnSymbolPropertyDescriptor(SharpTSSymbol symbol)
        => _overlay.GetOwnPropertyDescriptor(symbol);
    internal bool DefineOwnSymbolProperty(SharpTSSymbol symbol, SharpTSPropertyDescriptor descriptor)
        => _overlay.DefineProperty(symbol, descriptor);
    internal bool DeleteBySymbolStrict(SharpTSSymbol symbol, bool strictMode)
        => _overlay.DeleteBySymbolStrict(symbol, strictMode);
    public ISharpTSCallable? GetExtraGetter(string name) => _overlay.GetGetter(name);
    public ISharpTSCallable? GetExtraSetter(string name) => _overlay.GetSetter(name);
    bool ISharpTSSymbolPropertyBag.HasSymbolProperty(SharpTSSymbol symbol)
        => _overlay.HasSymbolProperty(symbol);
    object? ISharpTSSymbolPropertyBag.GetBySymbol(SharpTSSymbol symbol)
        => _overlay.GetBySymbol(symbol);
    bool ISharpTSSymbolPropertyBag.TryGetSymbolAccessor(
        SharpTSSymbol symbol, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
        => _overlay.TryGetSymbolAccessor(symbol, out getter, out setter);
    void ISharpTSSymbolPropertyBag.SetBySymbolStrict(
        SharpTSSymbol symbol, object? value, bool strictMode)
        => _overlay.SetBySymbolStrict(symbol, value, strictMode);

    public IEnumerable<string> OwnEnumerableKeys() => _overlay.OwnEnumerableKeys();
    internal IEnumerable<string> OwnStringKeys() => _overlay.OwnVisibleStringKeys();
    internal IEnumerable<SharpTSSymbol> GetSymbolPropertyNames() => _overlay.GetSymbolPropertyNames();

    private static bool IsBuiltIn(string name)
        => name == "constructor" || NumberBuiltIns.GetPrototypeMethod(name) != null;

    public bool HasOwnProperty(string name) => _overlay.HasOwnProperty(name);

    /// <summary>
    /// Number.prototype is an ordinary object, so its built-in methods are configurable
    /// and `delete Number.prototype.toString` must take — after which the name resolves
    /// up the chain to Object.prototype.
    /// </summary>
    public bool DeleteProperty(string name) => _overlay.DeleteProperty(name);

    public object? GetMember(string name)
    {
        if (_overlay.TryGetOverride(name, out var value)) return value;
        if (name == "constructor") return RealmConstructor ?? (object)SharpTSNumberNamespace.Instance;
        var method = NumberBuiltIns.GetPrototypeMethod(name);
        if (method is null) return null;
        return _methodCache.GetOrAdd(name, _ => new NumberPrototypeMethodWrapper(name, method));
    }

    public override string ToString() => "[object Number]";
}

/// <summary>
/// Adapter around a Number <see cref="BuiltInMethod"/>. Throws TypeError on
/// non-number receivers per ECMA-262 (Number.prototype.toString and friends
/// require <c>thisNumberValue</c>). Accepts boxed Number wrappers produced by
/// <c>new Number(x)</c> by extracting their <c>__primitiveValue</c>.
/// </summary>
internal sealed class NumberPrototypeMethodWrapper : ISharpTSCallable, IBuiltInFunctionMetadata
{
    private readonly string _name;
    private readonly BuiltInMethod _inner;
    private readonly BuiltInFunctionMetadata _metadata;
    private readonly object? _receiver;
    private readonly bool _hasReceiver;

    public NumberPrototypeMethodWrapper(string name, BuiltInMethod inner)
    {
        _name = name;
        _inner = inner;
        _metadata = new BuiltInFunctionMetadata();
    }

    private NumberPrototypeMethodWrapper(
        string name, BuiltInMethod inner, BuiltInFunctionMetadata metadata, object? receiver)
    {
        _name = name;
        _inner = inner;
        _metadata = metadata;
        _receiver = receiver;
        _hasReceiver = true;
    }

    public int Arity() => _inner.SpecLength;

    // Bound copies share the metadata store: `delete Number.prototype.toFixed.length`
    // must stay observable through any later binding of the same method object.
    public NumberPrototypeMethodWrapper Bind(object? receiver)
        => new(_name, _inner, _metadata, receiver);

    public string FunctionName => _name;

    public bool HasMetadataProperty(string name) => _metadata.Has(name);

    public bool DeleteMetadataProperty(string name) => _metadata.Delete(name);

    public object? Call(Interpreter interpreter, List<object?> arguments)
    {
        if (!_hasReceiver)
        {
            throw new ThrowException(new SharpTSTypeError(
                $"Number.prototype.{_name} requires that 'this' be a Number"));
        }
        // ECMA-262 §21.1.3: Number.prototype is itself a Number object whose
        // [[NumberData]] is +0, so `Number.prototype.toString()` is "0" rather
        // than a TypeError.
        if (_receiver is SharpTSNumberPrototype)
            return _inner.Bind(0.0).Call(interpreter, arguments);
        // Unwrap boxed Number wrapper produced by `new Number(x)`.
        var numValue = _receiver is SharpTSObject obj
            && obj.GetProperty("__primitiveType") is string pt && pt == "Number"
            && obj.GetProperty("__primitiveValue") is double wv
            ? (double?)wv : null;
        if (numValue is not null)
            return _inner.Bind(numValue.Value).Call(interpreter, arguments);
        if (_receiver is not double d)
        {
            throw new ThrowException(new SharpTSTypeError(
                $"Number.prototype.{_name} requires that 'this' be a Number"));
        }
        return _inner.Bind(d).Call(interpreter, arguments);
    }

    public override string ToString() => $"function {_name}() {{ [native code] }}";
}

/// <summary>
/// Singleton representing the Boolean namespace/constructor.
/// Callable as Boolean(value) for type conversion.
/// </summary>
public class SharpTSBooleanNamespace : ISharpTSCallable, ISharpTSPrimitiveConstructor
{
    /// <summary>
    /// Process-wide template instance; guest reads resolve to a per-realm instance (see
    /// <c>Interpreter.GetBooleanNamespace</c>) so expando writes stay realm-local. Mirrors
    /// Math / JSON / Object (#101).
    /// </summary>
    public static readonly SharpTSBooleanNamespace Instance = new();
    internal SharpTSBooleanNamespace() { }

    private readonly SharpTSObject _extras = new([]);
    private bool _builtInPropertiesInitialized;
    internal Func<SharpTSBooleanPrototype>? RealmPrototypeFactory { get; set; }

    private void EnsureBuiltInProperties()
    {
        if (_builtInPropertiesInitialized) return;
        _builtInPropertiesInitialized = true;
        DefineIntrinsic("length", 1.0, writable: false, configurable: true);
        DefineIntrinsic("name", "Boolean", writable: false, configurable: true);
        DefineIntrinsic("prototype", RealmPrototypeFactory?.Invoke() ?? SharpTSBooleanPrototype.Instance,
            writable: false, configurable: false);
    }

    private void DefineIntrinsic(string name, object? value, bool writable, bool configurable)
        => _extras.DefineProperty(name, new SharpTSPropertyDescriptor(
            value, writable: writable, enumerable: false, configurable: configurable)
            { HasValue = true });

    public bool HasExtra(string name) => HasOwnProperty(name);
    public object? TryGetExtra(string name) => GetMember(name);

    public void SetExtra(string name, object? value)
    {
        EnsureBuiltInProperties();
        _extras.SetProperty(name, value);
    }

    public bool DefineExtraProperty(string name, SharpTSPropertyDescriptor descriptor)
    {
        EnsureBuiltInProperties();
        return _extras.DefineProperty(name, descriptor);
    }
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
    {
        EnsureBuiltInProperties();
        return _extras.GetOwnPropertyDescriptor(name);
    }
    public ISharpTSCallable? GetExtraGetter(string name) => _extras.GetGetter(name);
    public ISharpTSCallable? GetExtraSetter(string name) => _extras.GetSetter(name);
    public bool DeleteProperty(string name) => DeletePropertyStrict(name, false);
    public bool DeletePropertyStrict(string name, bool strictMode)
    {
        EnsureBuiltInProperties();
        return _extras.DeletePropertyStrict(name, strictMode);
    }
    public IEnumerable<string> OwnEnumerableKeys()
    {
        EnsureBuiltInProperties();
        return _extras.OwnEnumerableKeys();
    }
    public IEnumerable<string> OwnStringKeys()
    {
        EnsureBuiltInProperties();
        return _extras.OwnVisibleStringKeys();
    }
    public bool HasOwnProperty(string name)
        => GetOwnPropertyDescriptor(name) is not null;

    public bool DefineProperty(SharpTSSymbol symbol, SharpTSPropertyDescriptor descriptor)
    {
        EnsureBuiltInProperties();
        return _extras.DefineProperty(symbol, descriptor);
    }
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(SharpTSSymbol symbol)
        => _extras.GetOwnPropertyDescriptor(symbol);
    public IEnumerable<SharpTSSymbol> GetSymbolPropertyNames() => _extras.GetSymbolPropertyNames();
    public bool DeleteBySymbolStrict(SharpTSSymbol symbol, bool strictMode)
        => _extras.DeleteBySymbolStrict(symbol, strictMode);
    bool ISharpTSSymbolPropertyBag.HasSymbolProperty(SharpTSSymbol symbol)
        => _extras.HasSymbolProperty(symbol);
    object? ISharpTSSymbolPropertyBag.GetBySymbol(SharpTSSymbol symbol) => _extras.GetBySymbol(symbol);
    bool ISharpTSSymbolPropertyBag.TryGetSymbolAccessor(
        SharpTSSymbol symbol, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
        => _extras.TryGetSymbolAccessor(symbol, out getter, out setter);
    void ISharpTSSymbolPropertyBag.SetBySymbolStrict(
        SharpTSSymbol symbol, object? value, bool strictMode)
    {
        EnsureBuiltInProperties();
        _extras.SetBySymbolStrict(symbol, value, strictMode);
    }

    public int Arity() => 1;

    public object? Call(Interpreter interpreter, List<object?> arguments)
    {
        if (arguments.Count == 0) return false;
        var arg = arguments[0];
        return SharpTS.Compilation.RuntimeTypes.IsTruthy(arg);
    }

    /// <summary>
    /// Returns <c>Boolean.prototype</c>. Boolean has no static members worth
    /// exposing here, so an unknown name returns null (= undefined to user).
    /// </summary>
    public object? GetMember(string name)
    {
        var descriptor = GetOwnPropertyDescriptor(name);
        return descriptor is null ? null
            : descriptor.HasGet || descriptor.HasSet ? SharpTSUndefined.Instance
            : descriptor.Value;
    }

    public override string ToString() => "function Boolean() { [native code] }";
}

/// <summary>
/// <c>Boolean.prototype</c>. Exposes <c>toString</c> and <c>valueOf</c>
/// per ECMA-262 as wrapper callables that throw TypeError on non-boolean
/// receivers. Also accepts arbitrary user-assigned properties — Test262 sets
/// indexed elements and <c>length</c> before calling Array.prototype.* with a
/// boolean primitive as the receiver.
/// </summary>
public sealed class SharpTSBooleanPrototype : ISharpTSMutableBuiltIn, ISharpTSSymbolPropertyBag
{
    /// <summary>
    /// The constructor this prototype reports as its <c>constructor</c> property. Set by the
    /// Interpreter to its per-realm SharpTSBooleanNamespace instance so
    /// <c>Boolean.prototype.constructor === Boolean</c> holds — the bare global resolves
    /// per-realm, so pointing at the process-wide singleton here would break that identity.
    /// </summary>
    internal SharpTSBooleanNamespace? RealmConstructor { get; set; }

    /// <summary>
    /// Process-wide template instance. Retained as a fallback, but guest reads
    /// of <c>Boolean.prototype</c> resolve to a per-realm instance (see
    /// <c>Interpreter.GetBooleanPrototype</c>) so user-added properties stay
    /// realm-local and don't race across worker threads. Mirrors the per-realm
    /// RegExp.prototype (#101).
    /// </summary>
    public static readonly SharpTSBooleanPrototype Instance = new();
    // internal (not private) so each Interpreter can construct its own realm
    // instance with its own overlay.
    internal SharpTSBooleanPrototype() { }

    internal bool HasExplicitPrototype { get; private set; }
    internal object? ExplicitPrototype { get; private set; }
    internal void SetExplicitPrototype(object? prototype)
    {
        ExplicitPrototype = prototype;
        HasExplicitPrototype = true;
    }

    private readonly PrototypePropertyOverlay _overlay = new(IsBuiltIn,
        initialStringKeys: ["constructor", "toString", "valueOf"]);
    public bool HasExtra(string name) => _overlay.HasExtra(name);
    public object? TryGetExtra(string name) => _overlay.GetProperty(name);
    public void SetExtra(string name, object? value)
    {
        if (!_overlay.IsExtensible && !_overlay.HasExtra(name))
        {
            DefineExtraProperty(name, new SharpTSPropertyDescriptor { Value = value, HasValue = true });
            return;
        }
        _overlay.SetProperty(name, value);
    }
    public bool DefineExtraProperty(string name, SharpTSPropertyDescriptor descriptor)
        => _overlay.DefinePropertyPreservingVirtualData(name, descriptor, GetMember);
    internal void PreventExtensionsOwnProperties() => _overlay.PreventExtensions();
    internal void FreezeOwnProperties() => _overlay.Freeze();
    internal void SealOwnProperties() => _overlay.Seal();
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
        => _overlay.GetOwnPropertyDescriptor(name, GetMember);
    internal SharpTSPropertyDescriptor? GetOwnSymbolPropertyDescriptor(SharpTSSymbol symbol)
        => _overlay.GetOwnPropertyDescriptor(symbol);
    internal bool DefineOwnSymbolProperty(SharpTSSymbol symbol, SharpTSPropertyDescriptor descriptor)
        => _overlay.DefineProperty(symbol, descriptor);
    internal bool DeleteBySymbolStrict(SharpTSSymbol symbol, bool strictMode)
        => _overlay.DeleteBySymbolStrict(symbol, strictMode);
    public ISharpTSCallable? GetExtraGetter(string name) => _overlay.GetGetter(name);
    public ISharpTSCallable? GetExtraSetter(string name) => _overlay.GetSetter(name);
    bool ISharpTSSymbolPropertyBag.HasSymbolProperty(SharpTSSymbol symbol)
        => _overlay.HasSymbolProperty(symbol);
    object? ISharpTSSymbolPropertyBag.GetBySymbol(SharpTSSymbol symbol)
        => _overlay.GetBySymbol(symbol);
    bool ISharpTSSymbolPropertyBag.TryGetSymbolAccessor(
        SharpTSSymbol symbol, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
        => _overlay.TryGetSymbolAccessor(symbol, out getter, out setter);
    void ISharpTSSymbolPropertyBag.SetBySymbolStrict(
        SharpTSSymbol symbol, object? value, bool strictMode)
        => _overlay.SetBySymbolStrict(symbol, value, strictMode);
    private static bool IsBuiltIn(string name)
        => name is "constructor" or "toString" or "valueOf";

    public bool DeleteProperty(string name) => _overlay.DeleteProperty(name);
    public bool HasOwnProperty(string name) => _overlay.HasOwnProperty(name);
    public IEnumerable<string> OwnEnumerableKeys() => _overlay.OwnEnumerableKeys();
    internal IEnumerable<string> OwnStringKeys() => _overlay.OwnVisibleStringKeys();
    internal IEnumerable<SharpTSSymbol> GetSymbolPropertyNames() => _overlay.GetSymbolPropertyNames();
    public object? GetMember(string name)
    {
        if (_overlay.TryGetOverride(name, out var value)) return value;
        return name switch
        {
            "constructor" => RealmConstructor ?? (object)SharpTSBooleanNamespace.Instance,
            "toString" => BooleanPrototypeMethodWrapper.ToStringInstance,
            "valueOf" => BooleanPrototypeMethodWrapper.ValueOfInstance,
            _ => null,
        };
    }

    public override string ToString() => "[object Boolean]";
}

/// <summary>
/// Adapter for Boolean.prototype.toString/valueOf. Throws TypeError on non-
/// boolean receivers per ECMA-262 (<c>thisBooleanValue</c>); returns the JS
/// string form ("true"/"false") or the primitive otherwise.
/// </summary>
internal sealed class BooleanPrototypeMethodWrapper : ISharpTSCallable, IBuiltInFunctionMetadata
{
    public static readonly BooleanPrototypeMethodWrapper ToStringInstance = new("toString", isToString: true);
    public static readonly BooleanPrototypeMethodWrapper ValueOfInstance = new("valueOf", isToString: false);

    private readonly string _name;
    private readonly bool _isToString;
    private readonly BuiltInFunctionMetadata _metadata;
    private readonly object? _receiver;
    private readonly bool _hasReceiver;

    private BooleanPrototypeMethodWrapper(string name, bool isToString)
    {
        _name = name;
        _isToString = isToString;
        _metadata = new BuiltInFunctionMetadata();
    }

    private BooleanPrototypeMethodWrapper(
        string name, bool isToString, BuiltInFunctionMetadata metadata, object? receiver)
    {
        _name = name;
        _isToString = isToString;
        _metadata = metadata;
        _receiver = receiver;
        _hasReceiver = true;
    }

    public int Arity() => 0;

    public BooleanPrototypeMethodWrapper Bind(object? receiver)
        => new(_name, _isToString, _metadata, receiver);

    public string FunctionName => _name;

    public bool HasMetadataProperty(string name) => _metadata.Has(name);

    public bool DeleteMetadataProperty(string name) => _metadata.Delete(name);

    public object? Call(Interpreter interpreter, List<object?> arguments)
    {
        if (!_hasReceiver)
        {
            throw new ThrowException(new SharpTSTypeError(
                $"Boolean.prototype.{_name} requires that 'this' be a Boolean"));
        }
        // Unwrap boxed Boolean wrapper produced by `new Boolean(x)`.
        bool boolValue;
        // ECMA-262 §20.3.3: Boolean.prototype is itself a Boolean object whose
        // [[BooleanData]] is false, so `Boolean.prototype.toString()` is "false".
        if (_receiver is SharpTSBooleanPrototype)
            boolValue = false;
        else if (_receiver is SharpTSObject obj
            && obj.GetProperty("__primitiveType") is string pt && pt == "Boolean"
            && obj.GetProperty("__primitiveValue") is bool wv)
            boolValue = wv;
        else if (_receiver is bool b)
            boolValue = b;
        else
            throw new ThrowException(new SharpTSTypeError(
                $"Boolean.prototype.{_name} requires that 'this' be a Boolean"));
        return _isToString ? (boolValue ? "true" : "false") : (object)boolValue;
    }

    public override string ToString() => $"function {_name}() {{ [native code] }}";
}
