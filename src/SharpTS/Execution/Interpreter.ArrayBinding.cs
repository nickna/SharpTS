using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    private sealed class ArrayBindingCursor(object iterator, object? next)
    {
        internal readonly object Iterator = iterator;
        internal readonly object? Next = next;
        internal bool Done;
    }

    internal RuntimeValue ReadArrayBinding(object state, long index, bool readValue)
    {
        if (state is SharpTSArray array)
        {
            // Even an elision advances the native iterator and can run an index getter.
            if (!array.TryGetPresentDataIndexRV(index, out var value))
                value = GetArrayIndexValue(array, index);
            return readValue ? LocalizeBuiltInValue(value) : RuntimeValue.Undefined;
        }
        return RuntimeValue.FromBoxed(StepArrayBinding((ArrayBindingCursor)state, readValue));
    }

    internal object? ExecuteArrayBinding(string operation, object? state, object? source)
    {
        switch (operation)
        {
            case "scope": return new List<ArrayBindingCursor>();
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
                var cursor = new ArrayBindingCursor(iterator, GetPropertyValue(iterator, "next"));
                ((List<ArrayBindingCursor>?)state)?.Add(cursor);
                return cursor;
            }
            case "rest":
            {
                var cursor = (ArrayBindingCursor)state!;
                var result = new List<object?>();
                while (!cursor.Done)
                {
                    object? value = StepArrayBinding(cursor, true);
                    if (!cursor.Done) result.Add(value);
                }
                return new SharpTSArray(result);
            }
            case "close":
                if (state is ArrayBindingCursor active) CloseArrayBinding(active, false);
                break;
            case "abort": CloseArrayBindingScope((List<ArrayBindingCursor>)state!, true); break;
            case "finish": CloseArrayBindingScope((List<ArrayBindingCursor>)state!, false); break;
            default: throw new InvalidOperationException("Unknown array binding operation");
        }
        return SharpTSUndefined.Instance;
    }

    // Array binding and Array.fromAsync both need the actual iterator object, including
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

    private object? StepArrayBinding(ArrayBindingCursor cursor, bool readValue)
    {
        if (cursor.Done) return SharpTSUndefined.Instance;
        // IteratorStepValue failures complete this cursor. An elision executes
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

    private void CloseArrayBinding(ArrayBindingCursor cursor, bool preserveThrow)
    {
        if (cursor.Done) return;
        cursor.Done = true;
        CloseIterator(cursor.Iterator, preserveThrow);
    }

    private void CloseArrayBindingScope(List<ArrayBindingCursor> scope, bool preserveThrow)
    {
        try
        {
            for (int index = scope.Count - 1; index >= 0; index--)
                CloseArrayBinding(scope[index], preserveThrow);
        }
        catch
        {
            // A close failure replaces a return completion. Finish closing the
            // enclosing cursors with that failure as the incoming throw.
            for (int index = scope.Count - 1; index >= 0; index--)
                CloseArrayBinding(scope[index], true);
            throw;
        }
    }
}
