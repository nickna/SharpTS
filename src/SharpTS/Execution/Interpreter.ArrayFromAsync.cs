using System.Globalization;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    // ECMA-262 §23.1.2.2. Keep acquisition, construction and the first next()
    // synchronous. Each subsequent pull must wait for mapping and definition.
    internal async Task<object?> ArrayFromAsync(object? receiver, object? items, object? mapper, object? thisArg)
    {
        var mapFn = mapper as ISharpTSCallable;
        if (mapper is not SharpTSUndefined && (mapFn is null or SharpTSProxy { IsCallable: false }))
            throw new ThrowException(new SharpTSTypeError("Array.fromAsync mapper must be callable"));
        if (items is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError("Cannot convert undefined or null to object"));

        // CallWithThis preserves primitive receivers for synchronous functions.
        // An ordinary sloppy mapper gets a fresh wrapper on each invocation.
        bool boxThisArg = mapFn is SharpTSFunction { IsStrict: false }
            or SharpTSArrowFunction { HasOwnThis: true, IsStrict: false };
        var record = TryGetAsyncIterator(items);
        bool fromSync = record is null;
        if (fromSync && TryAcquireSyncIterator(items) is { } syncIterator)
            record = CaptureAsyncIterator(syncIterator);

        object? arrayLike = record is null ? BuiltInConstructorFactory.ToObject(items, this) : null;
        long length = record is null ? ArrayBuiltIns.ToLength(GetPropertyValue(arrayLike, "length"), this) : 0;
        List<object?> args = record is null ? [(double)length] : [];
        object result = ReflectBuiltIns.IsNotConstructor(receiver)
            ? GetArrayGlobal().Call(this, args)!
            : Construct(receiver, args)!;

        long index = 0;
        while (record is not null || index < length)
        {
            ThrowIfExecutionCancelled();
            string key = index.ToString(CultureInfo.InvariantCulture);
            object? value;
            if (record is { } iterator)
            {
                if (index >= (1L << 53) - 1)
                {
                    await CloseOnThrow(iterator.Iterator);
                    throw new ThrowException(new SharpTSTypeError("Too many elements for Array.fromAsync"));
                }
                // Async-from-sync first adopts the yielded value, then the consumer
                // awaits the step. A genuine async iterator's value passes through.
                object? step = fromSync
                    ? await AwaitPreservingEnvironment(QueueNativeAwait(SyncStep(iterator)))
                    : await AwaitAsyncIteratorStep(iterator.Iterator, iterator.Next, "next", []);
                if (IsTruthy(GetPropertyValue(step, "done"))) break;
                value = GetPropertyValue(step, "value");
            }
            else
            {
                value = await AwaitQueuedIterationValue(GetPropertyValue(arrayLike, key));
            }

            try
            {
                if (mapFn is not null)
                {
                    object? context = boxThisArg ? BuiltInConstructorFactory.ToObject(thisArg, this) : thisArg;
                    value = await AwaitQueuedIterationValue(
                        FunctionBuiltIns.CallWithThis(this, mapFn, context, [value, (double)index]));
                }
                ObjectBuiltIns.CreateDataPropertyOrThrow(this, result, key, value);
            }
            catch when (record is not null)
            {
                // A failed next() above does not close the iterator. A mapping or
                // property failure does, and wins over any error from return().
                await CloseOnThrow(record.Value.Iterator);
                throw;
            }
            index++;
        }
        SetProperty(result, "length", (double)index);
        return result;

        async Task<object?> SyncStep(AsyncIteratorRecord iterator)
        {
            object? step = InvokeAsyncIteratorMethod(iterator.Iterator, iterator.Next, "next", []);
            return await AwaitSyncIteratorResult(iterator.Iterator, step, closeOnRejection: true, queueAdoption: true);
        }

        Task CloseOnThrow(object iterator) => fromSync
            ? CloseAsyncFromSyncIterator(iterator, preserveThrow: true)
            : CloseAsyncIteratorOnEarlyExit(iterator, preserveThrow: true);
    }
}
