using System.Text;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    // Preserve return() through a preceding map/filter/take when a terminal
    // helper finds a match or a chunks consumer abandons its first buffer.
    internal SharpTSIterator WrapGeneratorForHelpers(SharpTSGenerator generator)
    {
        var cursor = new SyncIteratorCursor(generator, GetPropertyValue(generator, "next"));
        return new SharpTSIteratorHelper(Values(), GetIteratorHelperPrototype(),
            closeBeforeStart: () => CloseSyncIterator(cursor, false));

        IEnumerable<object?> Values()
        {
            try
            {
                while (true)
                {
                    var value = StepSyncIterator(cursor, true);
                    if (cursor.Done) yield break;
                    yield return value;
                }
            }
            finally { CloseSyncIterator(cursor, false); }
        }
    }

    // Validate before reading next. The proposals require integral Numbers
    // without coercion, and the original error wins over a failing return().
    private double IteratorCount(object iterator, RuntimeValue argument, bool chunks)
    {
        if (!chunks && argument.IsUndefined) return 0;
        if (!argument.IsNumber || (!double.IsInteger(argument.AsNumberUnsafe()) &&
            (chunks || !double.IsInfinity(argument.AsNumberUnsafe()))))
        {
            CloseIterator(iterator, preserveThrow: true);
            throw new ThrowException(new SharpTSTypeError(chunks
                ? "Chunk size must be an integer" : "Skip count must be an integer or Infinity"));
        }
        double count = argument.AsNumberUnsafe();
        if (chunks ? count < 1 || count > uint.MaxValue
                   : count < 0 || double.IsFinite(count) && count > 9007199254740991d)
        {
            CloseIterator(iterator, preserveThrow: true);
            throw new ThrowException(new SharpTSRangeError(chunks
                ? "Chunk size out of range" : "Skip count out of range"));
        }
        return count;
    }

    internal SharpTSIterator IteratorChunks(object iterator, RuntimeValue size)
    {
        double count = IteratorCount(iterator, size, chunks: true);
        var cursor = new SyncIteratorCursor(iterator, GetPropertyValue(iterator, "next"));
        return new SharpTSIteratorHelper(Chunks(), GetIteratorHelperPrototype(),
            closeBeforeStart: () => CloseSyncIterator(cursor, false));

        IEnumerable<object?> Chunks()
        {
            try
            {
                while (!cursor.Done)
                {
                    // Grow as values arrive. A valid size can exceed Int32.MaxValue.
                    var buffer = new List<object?>();
                    while (buffer.Count < count)
                    {
                        var value = StepSyncIterator(cursor, true);
                        if (cursor.Done) break;
                        buffer.Add(value);
                    }
                    if (buffer.Count != 0)
                        yield return new SharpTSArray(buffer) { IntrinsicPrototype = GetArrayPrototype() };
                }
            }
            finally { CloseSyncIterator(cursor, false); }
        }
    }

    internal string IteratorJoin(object iterator, RuntimeValue separator)
    {
        string ConvertValue(object? value)
        {
            try { return ToStringForBuiltInArgument(value); }
            catch
            {
                CloseIterator(iterator, preserveThrow: true);
                throw;
            }
        }

        var sep = separator.IsUndefined ? "," : ConvertValue(separator.ToObject());
        var cursor = new SyncIteratorCursor(iterator, GetPropertyValue(iterator, "next"));
        var result = new StringBuilder();
        bool first = true;
        while (true)
        {
            var value = StepSyncIterator(cursor, true);
            if (cursor.Done) return result.ToString();
            if (!first) result.Append(sep);
            first = false;
            if (value is not (null or SharpTSUndefined)) result.Append(ConvertValue(value));
        }
    }

    internal bool IteratorIncludes(object iterator, RuntimeValue search, RuntimeValue skipped)
    {
        double remaining = IteratorCount(iterator, skipped, chunks: false);
        var cursor = new SyncIteratorCursor(iterator, GetPropertyValue(iterator, "next"));
        while (true)
        {
            var value = StepSyncIterator(cursor, true);
            if (cursor.Done) return false;
            if (remaining > 0) remaining--;
            else if (ArrayBuiltIns.SameValueZero(RuntimeValue.FromBoxed(value), search))
            {
                CloseSyncIterator(cursor, false);
                return true;
            }
        }
    }
}
