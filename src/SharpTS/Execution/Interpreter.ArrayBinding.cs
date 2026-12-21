using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    internal object? ExecuteArrayBinding(IReadOnlyList<object?> args)
    {
        switch ((string)args[0]!)
        {
            case "scope": return new List<SyncIteratorCursor>();
            case "start":
            {
                var scope = (List<SyncIteratorCursor>)args[1]!;
                object iterator = TryAcquireSyncIterator(args[2])
                    ?? throw new ThrowException(new SharpTSTypeError("source is not iterable"));
                // A noncallable next fails on stepping, not on acquisition (even []
                // acquires next before closing, but it does not invoke that value).
                var cursor = new SyncIteratorCursor(iterator, GetPropertyValue(iterator, "next"));
                scope.Add(cursor);
                return cursor;
            }
            case "next": return StepSyncIterator((SyncIteratorCursor)args[1]!, (bool)args[3]!);
            case "rest":
            {
                var cursor = (SyncIteratorCursor)args[1]!;
                var result = new List<object?>();
                while (!cursor.Done)
                {
                    object? value = StepSyncIterator(cursor, true);
                    if (!cursor.Done) result.Add(value);
                }
                return new SharpTSArray(result);
            }
            case "close": CloseSyncIterator((SyncIteratorCursor)args[1]!, false); break;
            case "abort": CloseSyncIterators((List<SyncIteratorCursor>)args[1]!, true); break;
            case "finish": CloseSyncIterators((List<SyncIteratorCursor>)args[1]!, false); break;
            default: throw new InvalidOperationException("Unknown array binding operation");
        }
        return SharpTSUndefined.Instance;
    }
}
