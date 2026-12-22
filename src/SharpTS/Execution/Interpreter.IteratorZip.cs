using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    // Joint Iteration, Stage 4 (2026-05-29). Both factories acquire all
    // iterator records and padding now. Only row production is lazy.
    internal SharpTSIterator ZipIterators(ReadOnlySpan<RuntimeValue> args, bool keyed)
    {
        if (args.IsEmpty || !args[0].IsObject)
            throw new ThrowException(new SharpTSTypeError("Iterator zip requires an object"));
        object source = args[0].ToObject()!;
        string mode = "shortest";
        object? padding = null;
        if (args.Length > 1 && !args[1].IsUndefined)
        {
            if (!args[1].IsObject)
                throw new ThrowException(new SharpTSTypeError("Iterator zip options must be an object"));
            object options = args[1].ToObject()!;
            mode = GetPropertyValue(options, "mode") switch
            {
                SharpTSUndefined => "shortest",
                string name and ("shortest" or "longest" or "strict") => name,
                _ => throw new ThrowException(new SharpTSTypeError("Invalid iterator zip mode"))
            };
            if (mode == "longest" && GetPropertyValue(options, "padding") is not SharpTSUndefined and var value)
            {
                if (!RuntimeValue.FromBoxed(value).IsObject)
                    throw new ThrowException(new SharpTSTypeError("Iterator zip padding must be an object"));
                padding = value;
            }
        }

        List<SyncIteratorCursor> inputs = [];
        List<object>? keys = keyed ? [] : null;
        SyncIteratorCursor? outer = null;
        try
        {
            if (keys is not null)
            {
                foreach (object key in ObjectBuiltIns.EnumerableOwnKeysIncludingSymbols(this, source))
                {
                    object? value = ReadZipProperty(source, key);
                    if (value is SharpTSUndefined) continue;
                    keys.Add(key);
                    inputs.Add(OpenZipCursor(value, allowIterator: true));
                }
            }
            else
            {
                outer = OpenZipCursor(source, allowIterator: false);
                while (true)
                {
                    var value = StepSyncIterator(outer, readValue: true);
                    if (outer.Done) break;
                    inputs.Add(OpenZipCursor(value, allowIterator: true));
                }
            }

            var fill = padding is null ? null : ReadZipPadding(padding, inputs.Count, keys);
            return new SharpTSIteratorHelper(EnumerateZip(inputs, mode, fill, keys),
                GetIteratorHelperPrototype(), closeBeforeStart: () => CloseSyncIterators(inputs, false));
        }
        catch
        {
            CloseSyncIterators(inputs, preserveThrow: true);
            if (outer is not null) CloseSyncIterator(outer, preserveThrow: true);
            throw;
        }
    }

    private object? ReadZipProperty(object source, object key) => key is SharpTSSymbol symbol
        ? GetSymbolPropertyValue(source, symbol)
        : GetPropertyValue(source, (string)key);

    private SyncIteratorCursor OpenZipCursor(object? value, bool allowIterator)
    {
        if (!RuntimeValue.FromBoxed(value).IsObject)
            throw new ThrowException(new SharpTSTypeError("Iterator zip inputs must be objects"));
        // GetIteratorFlattenable permits a bare iterator only for a column.
        // Capture next once, checking callability on the first step.
        object iterator = TryAcquireSyncIterator(value)
            ?? (allowIterator ? value! : throw new ThrowException(new SharpTSTypeError("Expected an iterable")));
        return new(iterator, GetPropertyValue(iterator, "next"));
    }

    private object?[] ReadZipPadding(object padding, int count, List<object>? keys)
    {
        var fill = new object?[count];
        if (keys is not null)
        {
            for (int i = 0; i < count; i++)
                fill[i] = ReadZipProperty(padding, keys[i]);
        }
        else
        {
            var cursor = OpenZipCursor(padding, allowIterator: false);
            for (int i = 0; i < count; i++)
                fill[i] = StepSyncIterator(cursor, readValue: true);
            CloseSyncIterator(cursor, preserveThrow: false);
        }
        return fill;
    }

    private IEnumerable<object?> EnumerateZip(List<SyncIteratorCursor> inputs, string mode,
        object?[]? padding, List<object>? keys)
    {
        bool preserveThrow = false;
        try
        {
            while (inputs.Count > 0)
            {
                preserveThrow = true;
                var row = new object?[inputs.Count];
                bool hasValue = false;
                for (int i = 0; i < inputs.Count; i++)
                {
                    // If the first input is done in strict mode, probe only
                    // done on the others. A value getter must not run here.
                    bool probe = mode == "strict" && i > 0 && inputs[0].Done;
                    var cursor = inputs[i];
                    row[i] = StepSyncIterator(cursor, readValue: !probe);
                    if (cursor.Done && mode == "shortest")
                    {
                        preserveThrow = false;
                        yield break;
                    }
                    if (mode == "strict" && cursor.Done != inputs[0].Done)
                        throw new ThrowException(new SharpTSTypeError("Iterator.zip inputs must have the same length"));
                    if (!cursor.Done)
                        hasValue = true;
                    else if (padding is not null)
                        row[i] = padding[i];
                }

                preserveThrow = false;
                if (!hasValue) yield break;
                if (keys is null)
                    yield return new SharpTSArray(row) { IntrinsicPrototype = GetArrayPrototype() };
                else
                {
                    var result = new SharpTSObject([]) { IsNullPrototype = true };
                    for (int i = 0; i < keys.Count; i++)
                    {
                        if (keys[i] is SharpTSSymbol symbol) result.SetBySymbol(symbol, row[i]);
                        else result.SetProperty((string)keys[i], row[i]);
                    }
                    yield return result;
                }
            }
        }
        finally
        {
            CloseSyncIterators(inputs, preserveThrow);
        }
    }
}
