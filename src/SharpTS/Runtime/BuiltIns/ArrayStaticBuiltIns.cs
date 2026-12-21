using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Runtime.BuiltIns;

/// <summary>
/// Static methods on the Array namespace (e.g., Array.isArray(), Array.from())
/// </summary>
public static class ArrayStaticBuiltIns
{
    private static readonly BuiltInStaticMemberLookup _staticLookup =
        BuiltInStaticBuilder.Create()
            .MethodV2("isArray", 1, int.MaxValue, static (_, _, args) =>
            {
                object? candidate = args[0].ToObject();
                bool isArray = candidate switch
                {
                    SharpTSProxy proxy => proxy.HasArrayTarget() || proxy.HasVmInputArrayTarget(),
                    SharpTSArray and not SharpTSArguments => true,
                    SharpTSArrayPrototype => true,
                    VmInputPropertyView { NativeRole: 1 } => true,
                    _ => false,
                };
                return RuntimeValue.FromBoolean(isArray);
            })
            .MethodV2("from", 1, 3, static (interpreter, _, args) =>
            {
                // ECMA-262 23.1.2.1: Array.from(null) and Array.from(undefined) throw TypeError
                // (via the GetMethod(@@iterator) → Get → ToObject(items) chain).
                if (args[0].IsNullish)
                    throw new ThrowException(new SharpTSTypeError(
                        "Cannot convert undefined or null to object"));
                var iterable = args[0].ToObject()!;

                // ECMA-262 23.1.2.1 step 3a: if mapfn is provided and not undefined,
                // it must be callable. `null` is NOT a stand-in for "no mapfn" — it
                // explicitly throws TypeError per spec (only `undefined` short-circuits).
                ISharpTSCallable? mapFn = null;
                if (args.Length > 1 && !args[1].IsUndefined)
                {
                    if (args[1].ToObject() is not ISharpTSCallable mapFnCallable)
                        throw new ThrowException(new SharpTSTypeError(
                            "Array.from mapFn argument must be a function"));
                    mapFn = mapFnCallable;
                }

                // ECMA-262 23.1.2.1: prefer the iterator protocol; a source without a usable
                // iterator (e.g. an array-like { length: n }) is read via its length +
                // indexed elements rather than throwing "not iterable".
                bool isIterable = interpreter.TryGetIterableElements(iterable, out var iterableElements);

                if (mapFn != null)
                {
                    object? thisArg = args.Length > 2
                        ? args[2].ToObject()
                        : SharpTSUndefined.Instance;
                    // Apply mapfn DURING iteration, not after materializing the
                    // whole source (ECMA-262 23.1.2.1 step 6.g: map each element as
                    // it is produced). For an iterator this is observable two ways:
                    // an infinite iterator whose mapfn throws on the first element
                    // must surface that throw immediately (materialize-first would
                    // spin forever); and the throw must trigger IteratorClose. The
                    // lazy iteration here gives both — when mapfn throws, the C#
                    // enumerator over the retained elements is disposed, which runs
                    // EnumerateWithIteratorProtocol's finally → the iterator's
                    // return(). Array-likes have no guest iterator
                    // to close, matching the spec.
                    var result = new List<object?>();
                    var callbackArgs = new List<object?>(2) { null, null };
                    var source = isIterable
                        ? iterableElements!
                        : interpreter.EnumerateArrayLikeElements(iterable);
                    long i = 0;
                    var enumerator = source.GetEnumerator();
                    bool abruptCompletion = false;
                    try
                    {
                        while (enumerator.MoveNext())
                        {
                            callbackArgs[0] = enumerator.Current;
                            callbackArgs[1] = (double)i++;
                            result.Add(FunctionBuiltIns.CallWithThis(
                                interpreter, mapFn, thisArg, callbackArgs));
                        }
                    }
                    catch
                    {
                        abruptCompletion = true;
                        throw;
                    }
                    finally
                    {
                        if (abruptCompletion)
                        {
                            // Array.from preserves an iteration/mapper throw
                            // even when IteratorClose's return lookup throws.
                            try { enumerator.Dispose(); }
                            catch { /* Preserve the original completion. */ }
                        }
                        else
                        {
                            enumerator.Dispose();
                        }
                    }
                    return RuntimeValue.FromObject(new SharpTSArray(result) { IntrinsicPrototype = interpreter.GetArrayPrototype() });
                }

                var elements = isIterable
                    ? iterableElements!.ToList()
                    : interpreter.ReadArrayLikeElements(iterable);
                return RuntimeValue.FromObject(new SharpTSArray(elements) { IntrinsicPrototype = interpreter.GetArrayPrototype() });
            })
            .MethodV2("fromAsync", 0, 3, 1, static (interpreter, receiver, args) =>
            {
                object? items = args.Length > 0 ? args[0].ToObject() : SharpTSUndefined.Instance;
                object? mapper = args.Length > 1 ? args[1].ToObject() : SharpTSUndefined.Instance;
                object? thisArg = args.Length > 2 ? args[2].ToObject() : SharpTSUndefined.Instance;
                // Validation and iterator acquisition run inside the async function so even
                // a throwing getter before the first await rejects the returned promise.
                return RuntimeValue.FromObject(SharpTSAsyncFunction.StartInvocation(interpreter,
                    () => interpreter.ArrayFromAsync(receiver.ToObject(), items, mapper, thisArg)));
            })
            .MethodV2("of", 0, int.MaxValue, static (interpreter, _, args) =>
            {
                // Array.of() creates an array from all arguments
                var items = new List<object?>(args.Length);
                foreach (var arg in args)
                    items.Add(arg.ToObject());
                return RuntimeValue.FromObject(new SharpTSArray(items) { IntrinsicPrototype = interpreter.GetArrayPrototype() });
            })
            .Build();

    public static object? GetStaticMethod(string name)
        => _staticLookup.GetMember(name);

    internal static IEnumerable<string> StaticMemberNames => _staticLookup.MemberNames;
}
