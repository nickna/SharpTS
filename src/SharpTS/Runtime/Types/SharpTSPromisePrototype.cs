using SharpTS.Runtime.BuiltIns;

namespace SharpTS.Runtime.Types;

/// <summary>
/// <c>Promise.prototype</c> (ECMA-262 §27.2.5). Exposes the reaction methods as *unbound*
/// callables — <c>Promise.prototype.then</c> read off the prototype has no receiver until a
/// member call or an explicit <c>.call</c>/<c>.apply</c> supplies one.
/// <para>
/// Before this existed <c>Promise.prototype</c> read as <c>undefined</c>, so every
/// <c>Promise/prototype/*</c> conformance test died dereferencing it — even though the
/// per-instance dispatch in <see cref="PromiseBuiltIns.GetMember"/> worked fine. This object
/// is the prototype *as a value*; instance property reads still go through that dispatch.
/// </para>
/// </summary>
public sealed class SharpTSPromisePrototype : ISharpTSMutableBuiltIn
{
    /// <summary>
    /// Process-wide template. Guest reads use the interpreter's per-realm prototype;
    /// its <see cref="_overlay"/> and method cache belong to that instance.
    /// </summary>
    public static readonly SharpTSPromisePrototype Instance = new();

    internal SharpTSPromisePrototype()
    {
        SymbolProperties.DefineProperty(SharpTSSymbol.ToStringTag,
            new SharpTSPropertyDescriptor("Promise", writable: false, enumerable: false, configurable: true));
    }

    internal SharpTSObject SymbolProperties { get; } = new([]);

    internal ISharpTSCallable? RealmConstructor { get; init; }

    // An explicit null ends inheritance. An untouched prototype inherits
    // Object.prototype from its defining realm, even when borrowed elsewhere.
    internal bool HasExplicitPrototype { get; private set; }
    internal object? ExplicitPrototype { get; private set; }

    internal void SetExplicitPrototype(object? prototype)
    {
        ExplicitPrototype = prototype;
        HasExplicitPrototype = true;
    }

    private readonly PrototypePropertyOverlay _overlay = new(IsBuiltIn);
    private readonly Dictionary<string, ISharpTSCallable> _builtIns = [];

    public bool HasExtra(string name) => _overlay.HasExtra(name);
    public object? TryGetExtra(string name) => _overlay.GetProperty(name);
    public void SetExtra(string name, object? value) => _overlay.SetProperty(name, value);
    public bool DefineExtraProperty(string name, SharpTSPropertyDescriptor descriptor)
        => _overlay.DefinePropertyPreservingVirtualData(name, descriptor, GetMember);
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
        => _overlay.GetOwnPropertyDescriptor(name);
    public ISharpTSCallable? GetExtraGetter(string name) => _overlay.GetGetter(name);

    private static bool IsBuiltIn(string name)
        => name is "then" or "catch" or "finally" or "constructor";

    public bool HasOwnProperty(string name) => _overlay.HasOwnProperty(name);

    internal bool HasIntrinsicThenAndConstructor(ISharpTSCallable then)
        => _overlay.IsUnmodified("constructor") && _overlay.IsUnmodified("then")
            && _builtIns.TryGetValue("then", out var original) && ReferenceEquals(then, original);

    public bool DeleteProperty(string name) => _overlay.DeleteProperty(name);

    public IEnumerable<string> OwnEnumerableKeys() => _overlay.OwnEnumerableKeys();

    public object? GetMember(string name)
    {
        if (_overlay.TryGetOverride(name, out var value)) return value;
        if (name == "constructor" && RealmConstructor is not null) return RealmConstructor;
        // The unbound form: PromiseBuiltIns.GetMember binds each method to a concrete
        // promise, which is wrong for a read off the prototype itself.
        if (_builtIns.TryGetValue(name, out var cached)) return cached;
        var member = PromiseBuiltIns.GetPrototypeMethod(name);
        if (member is BuiltInMethod method && RealmConstructor is SharpTSBuiltInConstructor { PromiseRealm: { } realm })
            member = realm.LocalizeMethod(method);
        if (member is BuiltInAsyncMethod asyncMethod)
            asyncMethod.DefaultPromiseConstructor = RealmConstructor as SharpTSBuiltInConstructor;
        if (member != null) _builtIns[name] = member;
        return member;
    }

    public override string ToString() => "[object Promise]";
}
