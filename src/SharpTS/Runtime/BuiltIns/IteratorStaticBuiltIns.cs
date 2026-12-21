using SharpTS.Execution;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Runtime.BuiltIns;

/// <summary>
/// Static methods for the Iterator constructor.
/// </summary>
public static class IteratorStaticBuiltIns
{
    private static readonly BuiltInStaticMemberLookup _staticLookup =
        BuiltInStaticBuilder.Create()
            .MethodV2("from", 1, FromV2)
            .MethodV2("concat", 0, int.MaxValue, static (interp, _, args) =>
                RuntimeValue.FromObject(interp.ConcatIterators(args)))
            .MethodV2("zip", 0, int.MaxValue, 1, static (interp, _, args) =>
                RuntimeValue.FromObject(interp.ZipIterators(args, keyed: false)))
            .MethodV2("zipKeyed", 0, int.MaxValue, 1, static (interp, _, args) =>
                RuntimeValue.FromObject(interp.ZipIterators(args, keyed: true)))
            .Build();

    public static object? GetStaticMethod(string name)
        => _staticLookup.GetMember(name);

    internal static BuiltInMethod CreateConstructor(SharpTSObject prototype)
    {
        var constructor = BuiltInMethod.CreateV2(BuiltInNames.Iterator, 0, int.MaxValue, static (_, _, _) =>
                throw new ThrowException(new SharpTSTypeError("Iterator cannot be constructed directly")))
            .WithOwnProperties(new() { ["prototype"] = prototype })
            .MarkRealmOwned();
        foreach (var name in _staticLookup.MemberNames)
        {
            var method = (BuiltInMethod)_staticLookup.GetMember(name)!;
            constructor.OwnPropertyStorage.DefineProperty(name, SharpTSPropertyDescriptor.ForMethod(method.CloneForRealm()));
        }
        return constructor;
    }

    private static object? From(Interpreter interp, List<object?> args)
    {
        var value = args.Count > 0 ? args[0] : null;

        if (value is SharpTSIterator iter)
            return iter;

        if (value is SharpTSGenerator gen)
            return new SharpTSIterator(interp.GetIterableElements(gen));

        if (value is SharpTSArray arr)
            return new SharpTSIterator(arr);

        if (value is SharpTSSet set)
            return new SharpTSIterator(set.Values().Elements);

        if (value is SharpTSMap map)
            return new SharpTSIterator(map.Entries().Elements);

        throw new Exception("TypeError: Iterator.from requires an iterable or iterator-like argument.");
    }

    private static RuntimeValue FromV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
    {
        var list = new List<object?>(args.Length);
        foreach (var arg in args) list.Add(arg.ToObject());
        return RuntimeValue.FromBoxed(From(interp, list));
    }
}
