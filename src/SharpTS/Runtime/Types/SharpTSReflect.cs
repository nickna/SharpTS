using SharpTS.Runtime.BuiltIns;

namespace SharpTS.Runtime.Types;

/// <summary>
/// Canonical non-callable value for the JavaScript Reflect namespace.
/// </summary>
/// <remarks>
/// The interpreter creates a namespace per realm. Looking up a Reflect method
/// through any alias of that namespace returns the same function.
/// </remarks>
public sealed class SharpTSReflect
{
    public static readonly SharpTSReflect Instance = new();

    private readonly Dictionary<string, BuiltInMethod> _methods = [];

    internal SharpTSReflect() { }

    internal BuiltInMethod? GetMethod(string name)
    {
        if (_methods.TryGetValue(name, out var method)) return method;
        if (ReflectBuiltIns.GetStaticMethod(name) is not BuiltInMethod intrinsic) return null;
        // ReflectBuiltIns creates a fresh function. Give it this realm's owner
        // and retain it so subsequent property reads see the same function.
        return _methods[name] = intrinsic.Bind(this).MarkRealmOwned();
    }

    public override string ToString() => "[object Reflect]";
}
