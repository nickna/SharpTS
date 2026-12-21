using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    private BuiltInMethod? _iteratorConstructor;
    private SharpTSObject? _iteratorHelperPrototype;

    internal SharpTSObject GetIteratorHelperPrototype()
    {
        if (_iteratorHelperPrototype is not null) return _iteratorHelperPrototype;
        var prototype = new SharpTSObject([])
        {
            Prototype = GetIteratorPrototype(),
            PreserveCallableValueIdentity = true
        };
        foreach (string name in new[] { "next", "return" })
        {
            var method = BuiltInMethod.CreateV2(name, 0, int.MaxValue, (_, receiver, _) =>
            {
                if (receiver.ToObject() is not SharpTSIteratorHelper helper)
                    throw new ThrowException(new SharpTSTypeError("Incompatible iterator helper receiver"));
                return RuntimeValue.FromObject(name == "next" ? helper.Next() : helper.Return(SharpTSUndefined.Instance));
            });
            prototype.DefineProperty(name, SharpTSPropertyDescriptor.ForMethod(method.AsNonConstructor().MarkRealmOwned()));
        }
        prototype.DefineProperty(SharpTSSymbol.ToStringTag,
            new SharpTSPropertyDescriptor(value: "Iterator Helper", configurable: true));
        return _iteratorHelperPrototype = prototype;
    }

    // Capture each method once during validation. Only the lazy cursor calls
    // those methods, so later sources can remain unopened indefinitely.
    private readonly record struct ConcatInput(object Source, ISharpTSCallable? Factory);

    internal SharpTSIterator ConcatIterators(ReadOnlySpan<RuntimeValue> items)
    {
        var inputs = new ConcatInput[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            if (!items[i].IsObject)
                throw new ThrowException(new SharpTSTypeError("Iterator.concat requires iterable objects"));
            object source = items[i].ToObject()!;
            // Some native carriers have no exposed iterator method. Check
            // before Get so a self-deleting getter cannot restore this bridge.
            bool native = source is SharpTSTypedArray { HasExplicitPrototype: false }
                    or SharpTSBuffer or (SharpTSIterator and not SharpTSIteratorObject)
                && !HasSymbolProperty(source, SharpTSSymbol.Iterator);
            var method = GetSymbolPropertyValue(source, SharpTSSymbol.Iterator);
            if (method is SharpTSUndefined && native)
                inputs[i] = new(source, null);
            else if (method is ISharpTSCallable callable and not SharpTSProxy { IsCallable: false })
                inputs[i] = new(source, callable);
            else
                throw new ThrowException(new SharpTSTypeError("Iterator.concat requires a callable [Symbol.iterator]"));
        }
        return new SharpTSIteratorHelper(EnumerateConcat(inputs), GetIteratorHelperPrototype());
    }

    private IEnumerable<object?> EnumerateConcat(ConcatInput[] inputs)
    {
        foreach (var (source, factory) in inputs)
        {
            object? iterator = factory is not null
                ? FunctionBuiltIns.CallWithThis(this, factory, source, [])
                : source switch
                {
                    SharpTSTypedArray typed => new SharpTSIterator(
                        Enumerable.Range(0, typed.Length).Select(index => typed[index])),
                    SharpTSBuffer buffer => new SharpTSIterator(buffer.Data.Select(b => (object?)(double)b)),
                    _ => source
                };
            if (!RuntimeValue.FromBoxed(iterator).IsObject)
                throw new ThrowException(new SharpTSTypeError("Iterator must be an object"));
            if (GetPropertyValue(iterator, "next") is not ISharpTSCallable next)
                throw new ThrowException(new SharpTSTypeError("Iterator.next must be a function"));
            // EnumerateIteratorRecord closes only when a successful yield is
            // abandoned. Errors during next/done/value complete that record.
            foreach (var step in EnumerateIteratorRecord(new(iterator!, next)))
                yield return step.BoxedValue;
        }
    }
}
