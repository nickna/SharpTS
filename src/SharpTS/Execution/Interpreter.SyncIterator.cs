using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    private sealed class SyncIteratorCursor(object iterator, object? next)
    {
        internal readonly object Iterator = iterator;
        internal readonly object? Next = next;
        internal bool Done;
    }

    // Array binding, Array.fromAsync and iterator helpers need the actual iterator object, including
    // its return method and final result. Only an absent factory allows array-like fallback.
    private object? TryAcquireSyncIterator(object? source)
    {
        // A getter may remove its own descriptor. Retain the guest claim
        // before lookup so that mutation cannot restore a native bridge.
        bool hasIteratorClaim = source is SharpTSTypedArray or SharpTSBuffer or SharpTSIterator
            && HasIteratorClaim(source);
        object? factory = source switch
        {
            bool => GetSymbolPropertyValue(GetBooleanPrototype(), SharpTSSymbol.Iterator, source),
            double => GetSymbolPropertyValue(GetNumberPrototype(), SharpTSSymbol.Iterator, source),
            string => GetSymbolPropertyValue(GetStringPrototype(), SharpTSSymbol.Iterator, source),
            null or SharpTSUndefined => SharpTSUndefined.Instance,
            _ => GetSymbolPropertyValue(source, SharpTSSymbol.Iterator)
        };
        if (factory is SharpTSUndefined && !hasIteratorClaim)
        {
            return source switch
            {
                SharpTSTypedArray typed => new SharpTSIterator(
                    Enumerable.Range(0, typed.Length).Select(index => typed[index])),
                SharpTSBuffer buffer => new SharpTSIterator(buffer.Data.Select(b => (object?)(double)b)),
                SharpTSIterator iterator => iterator,
                _ => null
            };
        }
        if (factory is null or SharpTSUndefined) return null;
        if (factory is not ISharpTSCallable callable)
            throw new ThrowException(new SharpTSTypeError("source is not iterable"));
        object? result = FunctionBuiltIns.CallWithThis(this, callable, source, []);
        if (!RuntimeValue.FromBoxed(result).IsObject)
            throw new ThrowException(new SharpTSTypeError("Iterator must be an object"));
        return result;
    }

    private bool HasIteratorClaim(object source)
    {
        object? owner = source;
        for (int depth = 0; depth < 64 && owner is not null and not SharpTSUndefined; depth++)
        {
            if (owner is SharpTSProxy || ObjectBuiltIns.RuntimeGetOwnPropertyDescriptorInRealm(
                    this, owner, SharpTSSymbol.Iterator) is not (null or SharpTSUndefined))
                return true;
            owner = ObjectBuiltIns.PrototypeOf(this, owner);
        }
        return false;
    }

    private object? StepSyncIterator(SyncIteratorCursor cursor, bool readValue)
    {
        if (cursor.Done) return SharpTSUndefined.Instance;
        // IteratorStepValue failures complete this cursor. Elisions and strict zip probes use
        // IteratorStep without observing the value getter.
        cursor.Done = true;
        ThrowIfExecutionCancelled();
        if (cursor.Next is not ISharpTSCallable callable)
            throw new ThrowException(new SharpTSTypeError("Iterator next must be callable"));
        object? result = FunctionBuiltIns.CallWithThis(this, callable, cursor.Iterator, []);
        if (!RuntimeValue.FromBoxed(result).IsObject)
            throw new ThrowException(new SharpTSTypeError("Iterator result must be an object"));
        if (IsTruthy(GetPropertyValue(result, "done"))) return SharpTSUndefined.Instance;
        object? value = readValue ? GetPropertyValue(result, "value") : SharpTSUndefined.Instance;
        cursor.Done = false;
        return value;
    }

    private void CloseSyncIterator(SyncIteratorCursor cursor, bool preserveThrow)
    {
        if (cursor.Done) return;
        cursor.Done = true;
        CloseIterator(cursor.Iterator, preserveThrow);
    }

    private void CloseSyncIterators(List<SyncIteratorCursor> scope, bool preserveThrow)
    {
        try
        {
            for (int index = scope.Count - 1; index >= 0; index--)
                CloseSyncIterator(scope[index], preserveThrow);
        }
        catch
        {
            // A close failure replaces a return completion. Finish closing the
            // enclosing cursors with that failure as the incoming throw.
            for (int index = scope.Count - 1; index >= 0; index--)
                CloseSyncIterator(scope[index], true);
            throw;
        }
    }
}
