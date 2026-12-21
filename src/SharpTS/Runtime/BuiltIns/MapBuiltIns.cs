using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Runtime.BuiltIns;

/// <summary>
/// Built-in methods for the Map type.
/// </summary>
/// <remarks>
/// Implements the JavaScript Map API, including the insertion methods shared with WeakMap.
/// forEach callback receives (value, key, map) to match JavaScript semantics.
/// </remarks>
public static class MapBuiltIns
{
    private static readonly BuiltInTypeMemberLookup<SharpTSMap> _lookup =
        BuiltInTypeBuilder<SharpTSMap>.ForInstanceType()
            .Property("size", map => (double)map.Size)
            .MethodV2("get", 1, GetV2)
            .MethodV2("set", 2, SetV2)
            .MethodV2("has", 1, HasV2)
            .MethodV2("delete", 1, DeleteV2)
            .MethodV2("clear", 0, ClearV2)
            .MethodV2("keys", 0, (_, map, _) => RuntimeValue.FromObject(map.Keys()))
            .MethodV2("values", 0, (_, map, _) => RuntimeValue.FromObject(map.Values()))
            .MethodV2("entries", 0, (_, map, _) => RuntimeValue.FromObject(map.Entries()))
            .MethodV2("forEach", 1, ForEachV2)
            .Build();

    private static readonly BuiltInStaticMemberLookup _staticLookup =
        BuiltInStaticBuilder.Create()
            .MethodV2("groupBy", 2, GroupByV2)
            .Build();

    public static object? GetStaticMethod(string name)
        => _staticLookup.GetMember(name);

    public static object? GetMember(SharpTSMap receiver, string name)
        => _lookup.GetMember(receiver, name);

    internal static BuiltInMethod CreateInsertionMethod(bool weak, bool computed)
    {
        string name = computed ? "getOrInsertComputed" : "getOrInsert";
        string owner = weak ? "WeakMap" : "Map";
        return BuiltInMethod.CreateV2(name, 0, int.MaxValue, (interp, receiver, args) =>
        {
            object? target = receiver.ToObject();
            if (weak ? target is not SharpTSWeakMap : target is not SharpTSMap)
                throw new ThrowException(new SharpTSTypeError($"{owner}.prototype.{name} called on incompatible receiver"));

            object? key = args.Length > 0 ? args[0].ToObject() : SharpTSUndefined.Instance;
            if (weak)
                key = WeakMapBuiltIns.RequireKey(interp, key);
            object? value = args.Length > 1 ? args[1].ToObject() : SharpTSUndefined.Instance;
            if (computed && (value is not ISharpTSCallable || value is SharpTSProxy { IsCallable: false }))
                throw new ThrowException(new SharpTSTypeError($"{owner}.prototype.{name} callback is not callable"));
            if (!weak)
                key = SharpTSMap.CanonicalizeKey(key);

            object? existing;
            if (weak ? ((SharpTSWeakMap)target).TryGetValue(key!, out existing)
                     : ((SharpTSMap)target).TryGetValue(key, out existing))
                return RuntimeValue.FromBoxed(existing);

            // A callback can insert or remove the same key. Commit only after a
            // normal return and overwrite any intervening insertion in place.
            if (computed)
                value = FunctionBuiltIns.CallWithThis(interp, (ISharpTSCallable)value!, SharpTSUndefined.Instance, [key]);
            if (weak)
                ((SharpTSWeakMap)target).Set(key!, value);
            else
                ((SharpTSMap)target).Set(key, value);
            return RuntimeValue.FromBoxed(value);
        }).WithSpecLength(2).AsNonConstructor().MarkRealmOwned();
    }

    private static RuntimeValue GetV2(Interpreter _, SharpTSMap map, ReadOnlySpan<RuntimeValue> args)
    {
        object? key = args[0].ToObject();
        return map.Has(key)
            ? RuntimeValue.FromBoxed(map.Get(key))
            : RuntimeValue.Undefined;
    }

    private static RuntimeValue SetV2(Interpreter _, SharpTSMap map, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromObject(map.Set(args[0].ToObject(), args[1].ToObject()));

    private static RuntimeValue HasV2(Interpreter _, SharpTSMap map, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoolean(map.Has(args[0].ToObject()));

    private static RuntimeValue DeleteV2(Interpreter _, SharpTSMap map, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoolean(map.Delete(args[0].ToObject()));

    private static RuntimeValue ClearV2(Interpreter _, SharpTSMap map, ReadOnlySpan<RuntimeValue> args)
    {
        map.Clear();
        return RuntimeValue.Undefined;
    }

    private static object? ForEach(Interpreter interp, SharpTSMap map, List<object?> args)
    {
        var callback = args[0] as ISharpTSCallable
            ?? throw new Exception("Runtime Error: forEach requires a function argument.");

        // JavaScript Map.forEach callback receives (value, key, map)
        var callbackArgs = new List<object?>(3) { null, null, map };
        foreach (var kvp in map.InternalEntries)
        {
            callbackArgs[0] = kvp.Value;
            callbackArgs[1] = kvp.Key;
            callback.Call(interp, callbackArgs);
        }
        return null;
    }

    private static object? GroupBy(Interpreter interp, List<object?> args)
    {
        var iterable = args[0];
        if (iterable is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError("Map.groupBy requires an iterable as first argument"));
        var callback = args[1] as ISharpTSCallable
            ?? throw new ThrowException(new SharpTSTypeError("Map.groupBy requires a function as second argument"));

        var result = new SharpTSMap();
        var callbackArgs = new List<object?> { null, null };

        var iterator = interp.GetIterableElements(iterable).GetEnumerator();
        bool preserveThrow = false;
        try
        {
            long index = 0;
            while (iterator.MoveNext())
            {
                var element = iterator.Current;
                callbackArgs[0] = element;
                callbackArgs[1] = (double)index++;
                var key = FunctionBuiltIns.CallWithThis(interp, callback, SharpTSUndefined.Instance, callbackArgs);

                var existing = result.Get(key);
                if (existing == null)
                {
                    existing = new SharpTSArray([]);
                    result.Set(key, existing);
                }
                ((SharpTSArray)existing).Add(element);
            }
        }
        catch
        {
            preserveThrow = true;
            throw;
        }
        finally
        {
            try { iterator.Dispose(); }
            catch when (preserveThrow)
            {
                // IteratorClose must preserve the grouping callback's throw.
            }
        }

        return result;
    }

    private static RuntimeValue ForEachV2(Interpreter interp, SharpTSMap map, ReadOnlySpan<RuntimeValue> args)
    {
        ForEach(interp, map, new List<object?> { args[0].ToObject() });
        return RuntimeValue.Undefined;
    }

    private static RuntimeValue GroupByV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
    {
        var list = new List<object?>(args.Length);
        foreach (var arg in args)
            list.Add(arg.ToObject());
        return RuntimeValue.FromBoxed(GroupBy(interp, list));
    }
}
