using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    internal RuntimeValue ReadArrayBinding(object state, long index, bool readValue)
    {
        if (state is SharpTSArray array)
        {
            // Even an elision advances the native iterator and can run an index getter.
            if (!array.TryGetPresentDataIndexRV(index, out var value))
                value = GetArrayIndexValue(array, index);
            return readValue ? LocalizeBuiltInValue(value) : RuntimeValue.Undefined;
        }
        return RuntimeValue.FromBoxed(StepSyncIterator((SyncIteratorCursor)state, readValue));
    }

    internal object? ExecuteArrayBinding(string operation, object? state, object? source)
    {
        switch (operation)
        {
            case "scope": return new List<SyncIteratorCursor>();
            case "start":
            {
                // Unmodified arrays can use positional reads without constructing
                // an iterator. An exposed iterator prototype may override next or return.
                if (state is null && source is SharpTSArray array && _arrayIteratorPrototype is null
                    && !RequiresArrayIteratorProtocol(array))
                    return array;
                object iterator = TryAcquireSyncIterator(source)
                    ?? throw new ThrowException(new SharpTSTypeError("source is not iterable"));
                // A noncallable next fails on stepping, not on acquisition (even []
                // acquires next before closing, but it does not invoke that value).
                var cursor = new SyncIteratorCursor(iterator, GetPropertyValue(iterator, "next"));
                ((List<SyncIteratorCursor>?)state)?.Add(cursor);
                return cursor;
            }
            case "rest":
            {
                var cursor = (SyncIteratorCursor)state!;
                var result = new List<object?>();
                while (!cursor.Done)
                {
                    object? value = StepSyncIterator(cursor, true);
                    if (!cursor.Done) result.Add(value);
                }
                return new SharpTSArray(result);
            }
            case "close":
                if (state is SyncIteratorCursor active) CloseSyncIterator(active, false);
                break;
            case "abort": CloseSyncIterators((List<SyncIteratorCursor>)state!, true); break;
            case "finish": CloseSyncIterators((List<SyncIteratorCursor>)state!, false); break;
            default: throw new InvalidOperationException("Unknown array binding operation");
        }
        return SharpTSUndefined.Instance;
    }
}
