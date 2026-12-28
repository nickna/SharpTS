using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpTS.Compilation;
using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Runtime.BuiltIns;

public static class ArrayBuiltIns
{
    private static readonly BuiltInTypeMemberLookup<SharpTSArray> _lookup =
        BuiltInTypeBuilder<SharpTSArray>.ForInstanceType()
            .Property("length", arr => (double)arr.LongLength)
            .MethodV2("push", 0, int.MaxValue, 1, PushV2)
            .MethodV2("pop", 0, PopV2)
            .MethodV2("shift", 0, ShiftV2)
            .MethodV2("unshift", 0, int.MaxValue, 1, UnshiftV2)
            // Spec lengths (ECMA-262 §23.1.3) differ from MinArity for
            // variadic / optional-trailing-arg methods. Pass explicit
            // specLength when (a) the spec mandates a value other than
            // MinArity, AND (b) MinArity isn't already that value.
            .MethodV2("slice", 0, 2, specLength: 2, SliceV2)
            // Callback-taking methods accept (callback, thisArg) per ECMA-262
            // §23.1.3. thisArg is forwarded as the callback's `this`.
            // CallbackIterator.Create reads args[1] and BindThis-es a
            // SharpTSFunction callback when present.
            .MethodV2("map", 0, int.MaxValue, specLength: 1, MapV2)
            .MethodV2("filter", 0, int.MaxValue, specLength: 1, FilterV2)
            .MethodV2("forEach", 0, int.MaxValue, specLength: 1, ForEachV2)
            .MethodV2("find", 0, int.MaxValue, specLength: 1, FindV2)
            .MethodV2("findIndex", 0, int.MaxValue, specLength: 1, FindIndexV2)
            .MethodV2("some", 0, int.MaxValue, specLength: 1, SomeV2)
            .MethodV2("every", 0, int.MaxValue, specLength: 1, EveryV2)
            .MethodV2("reduce", 0, int.MaxValue, specLength: 1, ReduceV2)
            .MethodV2("reduceRight", 0, int.MaxValue, specLength: 1, ReduceRightV2)
            .MethodV2("includes", 0, int.MaxValue, specLength: 1, IncludesV2)
            .MethodV2("indexOf", 0, 2, specLength: 1, IndexOfV2)
            .MethodV2("lastIndexOf", 0, 2, specLength: 1, LastIndexOfV2)
            .MethodV2("join", 0, 1, specLength: 1, JoinV2)
            // Array.prototype.toString = join() with ","; distinct from the debug ToString().
            .MethodV2("toString", 0, static (interp, arr, _) => RuntimeValue.FromString(ToJsString(interp, arr)))
            .MethodV2(
                "toLocaleString", 0, int.MaxValue, specLength: 0,
                static (interp, arr, _) => RuntimeValue.FromString(
                    ToLocaleStringArrayLike(interp, arr)))
            // Array.prototype.concat accepts any number of args (variadic).
            .MethodV2("concat", 0, int.MaxValue, specLength: 1, ConcatV2)
            .MethodV2("reverse", 0, ReverseV2)
            .MethodV2("flat", 0, 1, FlatV2)
            .MethodV2("flatMap", 0, int.MaxValue, specLength: 1, FlatMapV2)
            .MethodV2("sort", 0, 1, specLength: 1, SortV2)
            .MethodV2("toSorted", 0, 1, specLength: 1, ToSortedV2)
            .MethodV2("splice", 0, int.MaxValue, specLength: 2, SpliceV2)
            .MethodV2("toSpliced", 0, int.MaxValue, specLength: 2, ToSplicedV2)
            .MethodV2("findLast", 0, int.MaxValue, specLength: 1, FindLastV2)
            .MethodV2("findLastIndex", 0, int.MaxValue, specLength: 1, FindLastIndexV2)
            .MethodV2("toReversed", 0, ToReversedV2)
            .MethodV2("with", 2, WithV2)
            .MethodV2("at", 1, AtV2)
            .MethodV2("fill", 0, 3, specLength: 1, FillV2)
            .MethodV2("copyWithin", 0, 3, specLength: 2, CopyWithinV2)
            .MethodV2("entries", 0, (interp, arr, _) => CreateIterator(interp, arr, ArrayIterationKind.Entries))
            .MethodV2("keys", 0, (interp, arr, _) => CreateIterator(interp, arr, ArrayIterationKind.Keys))
            .MethodV2("values", 0, (interp, arr, _) => CreateIterator(interp, arr, ArrayIterationKind.Values))
            .Build();

    public static object? GetMember(SharpTSArray receiver, string name)
        => _lookup.GetMember(receiver, name);

    /// <summary>
    /// Returns the unbound <see cref="BuiltInMethod"/> for an Array.prototype
    /// method, or null if no such method exists. Used by
    /// <see cref="SharpTSArrayPrototype"/> to expose the full instance-method
    /// set — so <c>Array.prototype.every.call(arr, cb)</c> in user code
    /// resolves to the same implementation as <c>arr.every(cb)</c>.
    /// </summary>
    public static BuiltInMethod? GetPrototypeMethod(string name)
        => _lookup.GetMethod(name);

    private static object? Flat(Interpreter interp, SharpTSArray arr, List<object?> args)
    {
        // ECMA-262 23.1.3.13: skips holes.
        var depth = args.Count > 0 && args[0] is double d
            ? (double.IsPositiveInfinity(d) ? int.MaxValue : (int)d)
            : 1;

        var result = new List<object?>();
        FlattenArray(arr, result, depth);
        return new SharpTSArray(result) { IntrinsicPrototype = interp.GetArrayPrototype() };
    }

    private static void FlattenArray(SharpTSArray source, List<object?> result, int depth)
    {
        int len = source.Length;
        for (int i = 0; i < len; i++)
        {
            if (!source.HasIndex(i)) continue;  // skip holes per spec
            var item = source[i];
            if (depth > 0 && item is SharpTSArray nested)
                FlattenArray(nested, result, depth - 1);
            else
                result.Add(item);
        }
    }

    private static object? FlatMap(Interpreter interp, SharpTSArray arr, List<object?> args)
    {
        // ECMA-262 23.1.3.12: skips holes.
        using var iter = CallbackIterator.Create(args, arr, "flatMap");
        var result = new List<object?>();
        int len = arr.Length;
        for (int i = 0; i < len; i++)
        {
            if (!arr.HasIndex(i)) continue;
            var callResult = iter.InvokeRV(interp, arr[i], i).ToObject();
            // flatMap flattens by 1 level only
            if (callResult is SharpTSArray mappedArray)
            {
                // Spec: inner arrays also have their holes skipped during the
                // single-level flatten. (CreateDataPropertyOrThrow only fires
                // when kPresent is true.)
                int innerLen = mappedArray.Length;
                for (int j = 0; j < innerLen; j++)
                {
                    if (mappedArray.HasIndex(j))
                        result.Add(mappedArray[j]);
                }
            }
            else
            {
                result.Add(callResult);
            }
        }
        return new SharpTSArray(result) { IntrinsicPrototype = interp.GetArrayPrototype() };
    }

    private static object? ToSorted(Interpreter interp, SharpTSArray arr, List<object?> args)
    {
        ISharpTSCallable? compareFn = null;
        if (args.Count > 0 && args[0] is not SharpTSUndefined)
        {
            compareFn = args[0] as ISharpTSCallable
                ?? throw new ThrowException(new SharpTSTypeError(
                    "Array.prototype.toSorted compareFn must be a function"));
        }

        // Same logic but returns NEW array
        var defined = new List<object?>();
        int undefinedCount = 0;
        for (int i = 0; i < arr.Length; i++)
        {
            if (IsUndefined(arr[i]))
                undefinedCount++;
            else
                defined.Add(arr[i]);
        }

        var sorted = StableSort(defined, compareFn, interp);
        for (int i = 0; i < undefinedCount; i++)
            sorted.Add(SharpTSUndefined.Instance);

        return new SharpTSArray(sorted) { IntrinsicPrototype = interp.GetArrayPrototype() };
    }

    // Keep the original position as a tie-breaker, including for signed zeros
    // and equal infinities. The scratch array contains no guest references.
    private readonly record struct NumericSortKey(double Value, int Index) : IComparable<NumericSortKey>
    {
        public int CompareTo(NumericSortKey other)
            => Value < other.Value ? -1 : Value > other.Value ? 1 : Index.CompareTo(other.Index);
    }

    private static bool TrySortByNumericKey(Span<object?> items, string property)
    {
        var buffer = ArrayPool<NumericSortKey>.Shared.Rent(items.Length);
        try
        {
            var keys = buffer.AsSpan(0, items.Length);
            for (int i = 0; i < keys.Length; i++)
            {
                object? value = items[i];
                // Only snapshot ordinary own data. A getter, live namespace
                // binding or coercion can change the next comparison.
                if (property.Length != 0 && (value is not SharpTSObject { HasOrdinaryDataStorage: true } record
                    || !record.TryGetOrdinaryDataProperty(property, out value)))
                    return false;
                // Subtraction involving NaN compares equal to *every* value.
                // Preserve the ordinary comparison sequence in that case.
                if (value is not double number || double.IsNaN(number)) return false;
                keys[i] = new(number, i);
            }
            // Sort only the keys so swapping them doesn't also move guest
            // references at every comparison. Gather each reference once.
            keys.Sort();
            var sorted = ArrayPool<object?>.Shared.Rent(items.Length);
            try
            {
                var scratch = sorted.AsSpan(0, items.Length);
                for (int i = 0; i < keys.Length; i++)
                    scratch[i] = items[keys[i].Index];
                scratch.CopyTo(items);
            }
            finally
            {
                ArrayPool<object?>.Shared.Return(sorted, clearArray: true);
            }
            return true;
        }
        finally
        {
            ArrayPool<NumericSortKey>.Shared.Return(buffer);
        }
    }

    private static List<object?> StableSort(
        List<object?> items,
        ISharpTSCallable? compareFn,
        Interpreter interp)
    {
        if (items.Count <= 1)
            return items;

        if (interp.DebugController is null
            && compareFn is SharpTSArrowFunction { SimpleSortProperty: { } property }
            && TrySortByNumericKey(CollectionsMarshal.AsSpan(items), property))
            return items;

        try
        {
            // OrderBy preserves input order on ties. The collected values are
            // already in index order, even when the receiver contains holes.
            return compareFn is null
                ? items.OrderBy(x => CoerceToJsString(interp, x), StringComparer.Ordinal).ToList()
                : items.OrderBy(x => x, new CompareFnComparer(compareFn, interp)).ToList();
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Exceptions.ThrowException te)
        {
            // LINQ's sort wraps a comparator's guest throw in InvalidOperationException
            // ("Failed to compare two elements in the array."). Re-surface the original guest
            // throw so it reaches the guest catch (#921). Compiled mode's IL merge sort already
            // propagates it natively.
            throw te;
        }
    }

    /// <summary>
    /// Comparer that uses a user-provided comparison function.
    /// </summary>
    private sealed class CompareFnComparer : IComparer<object?>
    {
        private readonly ISharpTSCallable _fn;
        private readonly Interpreter _interp;
        private readonly List<object?> _compareArgs = new(2) { null, null };
        private readonly SharpTSArrowFunction? _simpleNumericArrow;

        public CompareFnComparer(ISharpTSCallable fn, Interpreter interp)
        {
            (_fn, _interp) = (fn, interp);
            // Keep ordinary invocation while debugging so comparator frames and
            // expression breakpoints remain visible.
            if (interp.DebugController is null
                && fn is SharpTSArrowFunction { SimpleSortProperty: not null } arrow)
                _simpleNumericArrow = arrow;
        }

        public int Compare(object? x, object? y)
        {
            double numericResult;
            if (_simpleNumericArrow?.TryEvaluateSimpleSortComparator(
                    _interp, x, y, out numericResult) != true)
            {
                _compareArgs[0] = x;
                _compareArgs[1] = y;
                // NOTE: deliberately stays on the legacy boxed Call rather than CallV2. For the
                // common trivial comparator (`(a,b)=>a-b`), eagerly converting both boxed args to
                // RuntimeValue here (FromBoxed) costs more than this near-free reference copy and
                // measured ~13% SLOWER on a 100k interpreter sort — the boxed Call lets the
                // comparator body unbox lazily. Revisit only with a non-boxing comparator path.
                var result = _fn.Call(_interp, _compareArgs);
                numericResult = _interp.ToNumberWithPrimitive(result);
            }
            if (!double.IsNaN(numericResult) && numericResult != 0)
                return numericResult < 0 ? -1 : 1;
            return 0;
        }
    }

    /// <summary>
    /// Implements JavaScript's ToIntegerOrInfinity algorithm (ECMA-262 7.1.5).
    /// Converts a value to an integer, handling NaN, Infinity, and null.
    /// </summary>
    internal static int ToIntegerOrInfinityAsInt(Interpreter interpreter, object? value)
    {
        double integer = ToIntegerOrInfinity(interpreter, value);
        if (double.IsPositiveInfinity(integer) || integer >= int.MaxValue)
            return int.MaxValue;
        if (double.IsNegativeInfinity(integer) || integer <= int.MinValue)
            return int.MinValue;
        return (int)integer;
    }

    private static object? Splice(Interpreter interpreter, SharpTSArray arr, List<object?> args)
    {
        int len = arr.Length;

        // Frozen/sealed arrays throw TypeError
        if (arr.IsFrozen || arr.IsSealed)
            throw new Exception("TypeError: Cannot modify a frozen or sealed array");

        // If no arguments, return empty array (no elements deleted or inserted)
        if (args.Count == 0)
            return new SharpTSArray([]) { IntrinsicPrototype = interpreter.GetArrayPrototype() };

        // Parse start with negative handling (RelativeIndex to ActualIndex)
        int relStart = ToIntegerOrInfinityAsInt(interpreter, args[0]);
        int actualStart = relStart < 0 ? Math.Max(len + relStart, 0) : Math.Min(relStart, len);

        // Parse deleteCount
        int actualDeleteCount;
        if (args.Count == 1)
        {
            // No deleteCount argument = delete to end
            actualDeleteCount = len - actualStart;
        }
        else
        {
            int dc = ToIntegerOrInfinityAsInt(interpreter, args[1]);
            actualDeleteCount = Math.Max(0, Math.Min(dc, len - actualStart));
        }

        // Collect deleted elements directly into a Deque (single allocation)
        var deleted = new Deque<object?>(arr.GetRange(actualStart, actualDeleteCount));

        // Remove then insert
        arr.RemoveRange(actualStart, actualDeleteCount);
        if (args.Count > 2)
        {
            // InsertRange accepts IEnumerable - no need to materialize to list
            arr.InsertRange(actualStart, args.Skip(2));
        }

        return new SharpTSArray(deleted) { IntrinsicPrototype = interpreter.GetArrayPrototype() };
    }

    #region V2 Implementations (RuntimeValue — no boxing)

    private static RuntimeValue PushV2(Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // Argument evaluation may have changed the array or its prototype.
        // Check the live shape here, after capturing the method and arguments.
        if (CanGrowDenseQueue(interpreter, arr, arr.LongLength, args.Length))
        {
            foreach (var item in args) arr.Add(item.ToObject());
            return RuntimeValue.FromNumber(arr.LongLength);
        }

        var items = new object?[args.Length];
        for (int i = 0; i < args.Length; i++)
            items[i] = args[i].ToObject();
        return RuntimeValue.FromNumber(PushArrayLike(interpreter, arr, items));
    }

    private static RuntimeValue PopV2(Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(PopArrayLike(interpreter, arr));

    private static RuntimeValue ShiftV2(Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(ShiftArrayLike(interpreter, arr));

    private static RuntimeValue UnshiftV2(Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        if (CanGrowDenseQueue(interpreter, arr, arr.LongLength, args.Length))
        {
            for (int i = args.Length - 1; i >= 0; i--) arr.AddFirst(args[i].ToObject());
            return RuntimeValue.FromNumber(arr.LongLength);
        }

        var items = new object?[args.Length];
        for (int i = 0; i < args.Length; i++)
            items[i] = args[i].ToObject();
        return RuntimeValue.FromNumber(UnshiftArrayLike(interpreter, arr, items));
    }

    private static RuntimeValue SliceV2(
        Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromObject(SliceArrayLike(
            interpreter, arr, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue IncludesV2(Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoolean(IncludesArrayLike(interpreter, arr,
            args.IsEmpty ? RuntimeValue.Undefined : args[0], args.Length > 1 ? args[1].ToObject() : null));

    internal static bool IncludesArrayLike(
        Interpreter interpreter, object receiver, RuntimeValue search, object? fromIndexValue)
    {
        var array = receiver.GetType() == typeof(SharpTSArray) ? (SharpTSArray)receiver : null;
        long length = array?.LongLength ?? ToLength(interpreter.GetPropertyValue(receiver, "length"), interpreter);
        if (length == 0) return false;
        double from = fromIndexValue is null ? 0 : ToIntegerOrInfinity(interpreter, fromIndexValue);
        if (from >= length) return false;
        long start = from < 0 ? (long)Math.Max(0, length + from) : (long)from;

        // A host-injected method template resolves to a different guest object
        // in each realm. Use ordinary Get when comparing method identities.
        if (search.IsObject && search.ToObject() is BuiltInMethod) array = null;

        // Validation follows fromIndex coercion, which may change length or install a getter.
        if (array is not null && array.TryGetPackedReadSegments(length, start, out var first, out var second))
            return Contains(first, search) || Contains(second, search);

        for (long i = start; i < length; i++)
        {
            if (array is null || !array.TryGetPresentDataIndexRV(i, out var item))
            {
                string key = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                item = RuntimeValue.FromBoxed(interpreter.GetPropertyValue(receiver, key));
            }
            if (SameValueZero(item, search)) return true;
        }
        return false;
    }

    private static bool Contains(ReadOnlySpan<object?> elements, RuntimeValue search)
    {
        if (search.Kind == ValueKind.Number)
        {
            double wanted = search.AsNumberUnsafe();
            foreach (var item in elements)
            {
                if (item is double number)
                {
                    if (number.Equals(wanted)) return true;
                }
                else if (SameValueZero(RuntimeValue.FromBoxed(item), search))
                    return true;
            }
            return false;
        }
        foreach (var item in elements)
            if (search.StrictEquals(RuntimeValue.FromBoxed(item))) return true;
        return false;
    }

    internal static bool SameValueZero(RuntimeValue item, RuntimeValue search) =>
        item.Kind == ValueKind.Number && search.Kind == ValueKind.Number
            ? item.AsNumberUnsafe().Equals(search.AsNumberUnsafe())
            : item.StrictEquals(search);

    private static RuntimeValue IndexOfV2(
        Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromNumber(SearchArrayLike(
            interpreter,
            arr,
            args.Length > 0 ? args[0].ToObject() : SharpTSUndefined.Instance,
            args.Length > 1,
            args.Length > 1 ? args[1].ToObject() : null,
            fromEnd: false));

    private static RuntimeValue LastIndexOfV2(
        Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromNumber(SearchArrayLike(
            interpreter,
            arr,
            args.Length > 0 ? args[0].ToObject() : SharpTSUndefined.Instance,
            args.Length > 1,
            args.Length > 1 ? args[1].ToObject() : null,
            fromEnd: true));

    /// <summary>
    /// ECMA-262 23.1.3.17/18 generic array-like search. Length is captured once,
    /// but HasProperty/Get are performed for every visited index so getters and
    /// mutations caused by <c>fromIndex</c> coercion or an earlier indexed getter
    /// remain observable.
    /// </summary>
    internal static double SearchArrayLike(
        Interpreter interpreter,
        object receiver,
        IReadOnlyList<object?> args,
        bool fromEnd)
        => SearchArrayLike(
            interpreter,
            receiver,
            args.Count > 0 ? args[0] : SharpTSUndefined.Instance,
            args.Count > 1,
            args.Count > 1 ? args[1] : null,
            fromEnd);

    private static double SearchArrayLike(
        Interpreter interpreter,
        object receiver,
        object? searchElement,
        bool hasFromIndex,
        object? fromIndexValue,
        bool fromEnd)
    {
        var array = receiver.GetType() == typeof(SharpTSArray) ? (SharpTSArray)receiver : null;
        long len = array?.LongLength ?? ToLength(interpreter.GetPropertyValue(receiver, "length"), interpreter);
        if (len == 0) return -1;

        double fromIndex = hasFromIndex
            ? ToIntegerOrInfinity(interpreter, fromIndexValue)
            : fromEnd ? len - 1 : 0;

        long index;
        if (fromEnd)
        {
            if (double.IsNegativeInfinity(fromIndex) || fromIndex < -len) return -1;
            index = double.IsPositiveInfinity(fromIndex) || fromIndex >= len
                ? len - 1
                : fromIndex >= 0
                    ? (long)fromIndex
                    : (long)(len + fromIndex);
        }
        else
        {
            if (double.IsPositiveInfinity(fromIndex) || fromIndex >= len) return -1;
            index = double.IsNegativeInfinity(fromIndex) || fromIndex < -len
                ? 0
                : fromIndex >= 0
                    ? (long)fromIndex
                    : (long)(len + fromIndex);
        }

        long step = fromEnd ? -1 : 1;
        for (; index >= 0 && index < len; index += step)
        {
            // Only present own data slots bypass HasProperty/Get. Probe on
            // each iteration because an earlier getter can change later slots.
            if (array is null || !array.TryGetPresentDataIndex(index, out var item))
            {
                string key = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!interpreter.HasProperty(receiver, key)) continue;
                item = interpreter.GetPropertyValue(receiver, key);
            }
            else if (item is BuiltInMethod)
            {
                item = interpreter.LocalizeBuiltInValue(item);
            }
            if (IsStrictlyEqual(item, searchElement)) return index;
        }
        return -1;
    }

    internal static long ToLength(object? value, Interpreter interpreter)
    {
        double number = interpreter.ToNumberWithPrimitive(value);
        if (double.IsNaN(number) || number <= 0) return 0;
        const long MaxSafeInteger = (1L << 53) - 1;
        if (double.IsPositiveInfinity(number)) return MaxSafeInteger;
        return (long)Math.Min(Math.Truncate(number), MaxSafeInteger);
    }

    /// <summary>
    /// ECMA-262 23.1.3.39 generic Array.prototype.with implementation. Indexed
    /// values are read directly from the original receiver so accessors remain
    /// observable, except at the replaced index, which the algorithm must not
    /// read at all.
    /// </summary>
    internal static object CopyWithArrayLike(
        Interpreter interpreter,
        object receiver,
        IReadOnlyList<object?> args)
    {
        long len = ToLength(interpreter.GetPropertyValue(receiver, "length"), interpreter);
        if (len > uint.MaxValue)
            throw new ThrowException(new SharpTSRangeError("Invalid array length."));

        object? indexValue = args.Count > 0
            ? args[0]
            : SharpTSUndefined.Instance;
        double relativeIndex = ToIntegerOrInfinity(interpreter, indexValue);
        double actualIndex = relativeIndex >= 0 ? relativeIndex : len + relativeIndex;
        if (actualIndex < 0 || actualIndex >= len)
            throw new ThrowException(new SharpTSRangeError("Invalid index for with()."));

        object? replacement = args.Count > 1
            ? args[1]
            : SharpTSUndefined.Instance;
        int materializedLength = (int)Math.Min(len, 1 << 20);
        var result = new List<object?>(materializedLength);
        for (int i = 0; i < materializedLength; i++)
        {
            if (i == actualIndex)
            {
                result.Add(replacement);
                continue;
            }

            string key = i.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            result.Add(interpreter.GetPropertyValue(receiver, key));
        }
        return new SharpTSArray(result) { IntrinsicPrototype = interpreter.GetArrayPrototype() };
    }

    /// <summary>
    /// ECMA-262 ArraySetLength steps 3-5. The descriptor value is converted
    /// separately for ToUint32 and ToNumber, so user conversion hooks run twice
    /// before descriptor attributes are validated.
    /// </summary>
    internal static double CoerceArrayLength(Interpreter interpreter, object? value)
    {
        uint newLength = ToUint32(interpreter.ToNumberWithPrimitive(value));
        double numberLength = interpreter.ToNumberWithPrimitive(value);
        if (newLength != numberLength)
            throw new ThrowException(new SharpTSRangeError("Invalid array length."));
        return newLength;
    }

    private static uint ToUint32(double number)
    {
        if (number == 0 || double.IsNaN(number) || double.IsInfinity(number))
            return 0;
        const double Modulus = 4294967296d;
        double integer = Math.Truncate(number);
        double modulo = integer % Modulus;
        if (modulo < 0) modulo += Modulus;
        return (uint)modulo;
    }

    internal static bool IsGenericCallbackMethod(string name)
        => name is "map" or "filter" or "flatMap" or "forEach"
            or "find" or "findIndex" or "findLast" or "findLastIndex"
            or "some" or "every" or "reduce" or "reduceRight";

    /// <summary>
    /// Runs a callback-based Array.prototype method against a generic array-like
    /// receiver. Unlike the fallback materialization used by read-only methods,
    /// indexed properties are queried live so mutations from getters/callbacks
    /// affect later iterations. The receiver itself is passed as the callback's
    /// final argument.
    /// </summary>
    internal static object? InvokeArrayLikeCallbackMethod(
        Interpreter interpreter,
        object receiver,
        string methodName,
        IReadOnlyList<object?> args)
    {
        long arrayLikeLength = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        if (methodName == "map" && arrayLikeLength > uint.MaxValue)
            throw new ThrowException(new SharpTSRangeError("Invalid array length."));
        int len = (int)Math.Min(arrayLikeLength, 1 << 20);

        if (methodName is "reduce" or "reduceRight")
            return ReduceArrayLike(interpreter, receiver, methodName, args, len);

        using var iter = CallbackIterator.CreateForArrayLike(args, receiver, methodName);
        switch (methodName)
        {
            case "map":
            {
                var result = new List<object?>(len);
                for (int i = 0; i < len; i++)
                {
                    if (TryGetPresentElement(interpreter, receiver, i, out var element))
                        result.Add(iter.Invoke(interpreter, element, i));
                    else
                        result.Add(ArrayHole.Instance);
                }
                return new SharpTSArray(result) { IntrinsicPrototype = interpreter.GetArrayPrototype() };
            }
            case "filter":
            {
                List<object?> result = [];
                for (int i = 0; i < len; i++)
                {
                    if (!TryGetPresentElement(interpreter, receiver, i, out var element)) continue;
                    if (iter.InvokeRV(interpreter, element, i).IsTruthy())
                        result.Add(element);
                }
                return new SharpTSArray(result) { IntrinsicPrototype = interpreter.GetArrayPrototype() };
            }
            case "flatMap":
            {
                List<object?> result = [];
                for (int i = 0; i < len; i++)
                {
                    if (!TryGetPresentElement(interpreter, receiver, i, out var element)) continue;
                    var mapped = iter.Invoke(interpreter, element, i);
                    if (mapped is SharpTSArray mappedArray)
                        AppendPresentElements(mappedArray, result);
                    else
                        result.Add(mapped);
                }
                return new SharpTSArray(result) { IntrinsicPrototype = interpreter.GetArrayPrototype() };
            }
            case "forEach":
                for (int i = 0; i < len; i++)
                {
                    if (TryGetPresentElement(interpreter, receiver, i, out var element))
                        iter.InvokeRV(interpreter, element, i);
                }
                return SharpTSUndefined.Instance;
            case "some":
                for (int i = 0; i < len; i++)
                {
                    if (TryGetPresentElement(interpreter, receiver, i, out var element)
                        && iter.InvokeRV(interpreter, element, i).IsTruthy())
                        return true;
                }
                return false;
            case "every":
                for (int i = 0; i < len; i++)
                {
                    if (TryGetPresentElement(interpreter, receiver, i, out var element)
                        && !iter.InvokeRV(interpreter, element, i).IsTruthy())
                        return false;
                }
                return true;
            case "find":
                for (int i = 0; i < len; i++)
                {
                    var element = GetElement(interpreter, receiver, i);
                    if (iter.InvokeRV(interpreter, element, i).IsTruthy())
                        return element;
                }
                return SharpTSUndefined.Instance;
            case "findIndex":
                for (int i = 0; i < len; i++)
                {
                    var element = GetElement(interpreter, receiver, i);
                    if (iter.InvokeRV(interpreter, element, i).IsTruthy())
                        return (double)i;
                }
                return -1d;
            case "findLast":
                for (long i = arrayLikeLength - 1; i >= 0; i--)
                {
                    var element = GetElement(interpreter, receiver, i);
                    if (iter.InvokeRV(interpreter, element, i).IsTruthy())
                        return element;
                }
                return SharpTSUndefined.Instance;
            case "findLastIndex":
                for (long i = arrayLikeLength - 1; i >= 0; i--)
                {
                    var element = GetElement(interpreter, receiver, i);
                    if (iter.InvokeRV(interpreter, element, i).IsTruthy())
                        return (double)i;
                }
                return -1d;
            default:
                throw new InvalidOperationException($"Unsupported array callback method: {methodName}");
        }
    }

    private static object? ReduceArrayLike(
        Interpreter interpreter,
        object receiver,
        string methodName,
        IReadOnlyList<object?> args,
        int len)
    {
        if (args.Count == 0 || args[0] is not ISharpTSCallable callback)
            throw TypeError($"{methodName} callback must be callable");

        bool fromEnd = methodName == "reduceRight";
        int step = fromEnd ? -1 : 1;
        int index = fromEnd ? len - 1 : 0;
        object? accumulator = null;

        if (args.Count > 1)
        {
            accumulator = args[1];
        }
        else
        {
            while (index >= 0 && index < len
                && !TryGetPresentElement(interpreter, receiver, index, out accumulator))
            {
                index += step;
            }
            if (index < 0 || index >= len)
                throw TypeError("Reduce of empty array with no initial value");
            index += step;
        }

        var callbackArgs = ArgumentListPool.Rent();
        try
        {
            callbackArgs.Add(null);
            callbackArgs.Add(null);
            callbackArgs.Add(null);
            callbackArgs.Add(receiver);
            for (; index >= 0 && index < len; index += step)
            {
                if (!TryGetPresentElement(interpreter, receiver, index, out var element)) continue;
                callbackArgs[0] = accumulator;
                callbackArgs[1] = element;
                callbackArgs[2] = (double)index;
                accumulator = callback.Call(interpreter, callbackArgs);
            }
            return accumulator;
        }
        finally
        {
            ArgumentListPool.Return(callbackArgs);
        }
    }

    private static object? GetElement(Interpreter interpreter, object receiver, long index)
        => interpreter.GetPropertyValue(receiver, index.ToString(
            System.Globalization.CultureInfo.InvariantCulture));

    private static void AppendPresentElements(SharpTSArray source, List<object?> destination)
    {
        for (int i = 0; i < source.Length; i++)
        {
            if (source.HasIndex(i)) destination.Add(source[i]);
        }
    }

    /// <summary>
    /// ECMA-262 7.1.5 ToIntegerOrInfinity. Full ToNumber coercion is required:
    /// strings may be hexadecimal and objects may run valueOf/toString or throw.
    /// </summary>
    private static double ToIntegerOrInfinity(Interpreter interpreter, object? value)
    {
        double number = interpreter.ToNumberWithPrimitive(value);
        if (double.IsNaN(number)) return 0;
        if (double.IsInfinity(number)) return number;
        return Math.Truncate(number);
    }

    private static RuntimeValue JoinV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // ECMA-262 23.1.3.16: holes (and null/undefined values) render as empty
        // string. Separator defaults to "," when absent OR explicitly
        // undefined — `arr.join(undefined)` is equivalent to `arr.join()` per
        // step 3 of the spec.
        long len = arr.LongLength;
        string separator = args.Length == 0 || args[0].Kind == ValueKind.Undefined
            ? "," : args[0].IsString ? args[0].AsString() : CoerceToJsString(interp, args[0].ToObject());
        if (len == 0) return RuntimeValue.EmptyString;
        if (arr.TryGetPackedReadSegments(len, 0, out var first, out var second)
            && ContainsOnlyStrings(first) && ContainsOnlyStrings(second))
        {
            // An outer getter may have replaced its receiver's elements with
            // strings before reentering join. A top-level packed join needs no entry.
            if (interp.IsJoiningArray(arr)) return RuntimeValue.EmptyString;
            // All values are own strings, so joining these spans cannot invoke a
            // getter or conversion that mutates the backing deque.
            var text = new DefaultInterpolatedStringHandler(0, 0, null, stackalloc char[256]);
            text.AppendLiteral((string)first[0]!);
            AppendJoinedStrings(ref text, first[1..], separator);
            AppendJoinedStrings(ref text, second, separator);
            return RuntimeValue.FromString(text.ToStringAndClear());
        }
        return JoinArrayElements(interp, arr, len, separator);
    }

    private static RuntimeValue JoinArrayElements(Interpreter interp, SharpTSArray arr, long len, string separator)
    {
        var active = interp.GetJoiningArrays();
        if (!active.Add(arr)) return RuntimeValue.EmptyString;
        try
        {
            var sb = new System.Text.StringBuilder();
            for (long i = 0; i < len; i++)
            {
                if (i > 0) sb.Append(separator);
                if (!arr.TryGetPresentDataIndex(i, out var v))
                {
                    if (!arr.HasExplicitPrototype
                        && (arr.IntrinsicPrototype is null || ReferenceEquals(arr.IntrinsicPrototype, interp.GetArrayPrototype()))
                        && !interp.GetArrayPrototype().HasIndexedExtra(len)
                        && !interp.GetObjectPrototype().HasIndexedExtra(len))
                    {
                        long next = arr.NextSparseDataIndex(i, len - 1);
                        long gap = next - i;
                        if (gap > 0 && separator.Length != 0)
                        {
                            if (gap * separator.Length + sb.Length > BufferModuleHelpers.MaxStringLength)
                                throw new ThrowException(new SharpTSRangeError("Invalid string length"));
                            sb.Insert(sb.Length, separator, (int)gap);
                        }
                        i = next;
                    }
                    v = GetElement(interp, arr, i);
                }
                if (v is null or SharpTSUndefined) continue;
                sb.Append(CoerceToJsString(interp, v));
            }
            return RuntimeValue.FromString(sb.ToString());
        }
        finally
        {
            active.Remove(arr);
        }
    }

    private static bool ContainsOnlyStrings(ReadOnlySpan<object?> values)
    {
        foreach (var value in values)
            if (value is not string) return false;
        return true;
    }

    private static void AppendJoinedStrings(ref DefaultInterpolatedStringHandler text,
        ReadOnlySpan<object?> values, string separator)
    {
        foreach (var value in values)
        {
            text.AppendLiteral(separator);
            text.AppendLiteral((string)value!);
        }
    }

    /// <summary>
    /// ECMA-262 23.1.3.36 Array.prototype.toString = join() with the default ","
    /// separator — the string an array coerces to in string contexts (<c>+</c>,
    /// template literals, <c>String()</c>), distinct from the console/debug
    /// <see cref="SharpTSArray.ToString"/> format ("[1, 2, 3]").
    /// </summary>
    internal static string ToJsString(Interpreter interp, SharpTSArray arr)
        => JoinV2(interp, arr, ReadOnlySpan<RuntimeValue>.Empty).AsString();

    private static RuntimeValue ConcatV2(
        Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        var result = new SharpTSArray() { IntrinsicPrototype = interpreter.GetArrayPrototype() };
        long nextIndex = 0;
        AppendConcatItem(interpreter, result, ref nextIndex, arr);
        for (int a = 0; a < args.Length; a++)
            AppendConcatItem(interpreter, result, ref nextIndex, args[a].ToObject());
        return RuntimeValue.FromObject(result);
    }

    /// <summary>
    /// ECMA-262 23.1.3.2 generic concat path used by
    /// <c>Array.prototype.concat.call(arrayLike, ...items)</c>. The receiver and
    /// every argument independently consult <c>Symbol.isConcatSpreadable</c>;
    /// absent indexed properties advance the output length without creating
    /// data properties, preserving holes.
    /// </summary>
    internal static object ConcatArrayLike(
        Interpreter interpreter, object receiver, IReadOnlyList<object?> args)
    {
        var result = new SharpTSArray() { IntrinsicPrototype = interpreter.GetArrayPrototype() };
        long nextIndex = 0;
        AppendConcatItem(interpreter, result, ref nextIndex, receiver);
        for (int i = 0; i < args.Count; i++)
            AppendConcatItem(interpreter, result, ref nextIndex, args[i]);
        return result;
    }

    /// <summary>
    /// ECMA-262 23.1.3.23 generic pop algorithm. It operates directly on the
    /// receiver so inherited indexed values, accessors, proxies, large lengths,
    /// and strict delete/set failures remain observable in specification order.
    /// </summary>
    internal static object? PopArrayLike(Interpreter interpreter, object receiver)
    {
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        if (length == 0)
        {
            interpreter.SetProperty(receiver, "length", 0d);
            return SharpTSUndefined.Instance;
        }

        long newLength = length - 1;
        string key = newLength.ToString(
            System.Globalization.CultureInfo.InvariantCulture);
        object? element = interpreter.GetPropertyValue(receiver, key);
        interpreter.DeleteProperty(receiver, key);
        interpreter.SetProperty(receiver, "length", (double)newLength);
        return element;
    }

    /// <summary>
    /// ECMA-262 23.1.3.23 generic push algorithm. Writes directly to the
    /// receiver and performs the 53-bit result-length check before any item is
    /// stored, while preserving partial writes when a later strict Set fails.
    /// </summary>
    internal static double PushArrayLike(
        Interpreter interpreter, object receiver, IReadOnlyList<object?> items)
    {
        const long MaxSafeInteger = (1L << 53) - 1;
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        if (items.Count > MaxSafeInteger - length)
            throw TypeError("Array.prototype.push result exceeds the maximum safe integer.");

        if (receiver is SharpTSArray dense && CanGrowDenseQueue(interpreter, dense, length, items.Count))
        {
            for (int i = 0; i < items.Count; i++) dense.Add(items[i]);
            return dense.LongLength;
        }

        for (int i = 0; i < items.Count; i++)
        {
            string key = (length + i).ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            interpreter.SetProperty(receiver, key, items[i]);
        }

        long newLength = length + items.Count;
        interpreter.SetProperty(receiver, "length", (double)newLength);
        return newLength;
    }

    /// <summary>
    /// ECMA-262 23.1.3.27 generic shift algorithm. Indexed properties are
    /// observed and moved one at a time on the original receiver so holes,
    /// inherited values, accessors, and abrupt completions remain visible.
    /// </summary>
    internal static object? ShiftArrayLike(Interpreter interpreter, object receiver)
    {
        if (receiver is SharpTSArray dense && dense.CanUseDenseQueueFastPath(dense.LongLength))
            return dense.LongLength == 0 ? SharpTSUndefined.Instance : dense.RemoveFirst();
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        if (length == 0)
        {
            interpreter.SetProperty(receiver, "length", 0d);
            return SharpTSUndefined.Instance;
        }

        object? first = interpreter.GetPropertyValue(receiver, "0");
        for (long from = 1; from < length; from++)
        {
            string fromKey = from.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            string toKey = (from - 1).ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            if (interpreter.HasProperty(receiver, fromKey))
            {
                interpreter.SetProperty(
                    receiver, toKey,
                    interpreter.GetPropertyValue(receiver, fromKey));
            }
            else
            {
                interpreter.DeleteProperty(receiver, toKey);
            }
        }

        long newLength = length - 1;
        interpreter.DeleteProperty(
            receiver,
            newLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
        interpreter.SetProperty(receiver, "length", (double)newLength);
        return first;
    }

    // Existing dense own data properties shadow prototypes. New tail indices
    // may encounter inherited setters, so check both intrinsic prototypes
    // before adding slots. These checks never scan array elements.
    internal static bool CanGrowDenseQueue(Interpreter interpreter, SharpTSArray dense, long length, int count) =>
        dense.CanUseDenseQueueFastPath(length)
        && length + count <= int.MaxValue
        && (dense.IntrinsicPrototype is null || ReferenceEquals(dense.IntrinsicPrototype, interpreter.GetArrayPrototype()))
        && !interpreter.GetArrayPrototype().HasIndexedExtra(length + count)
        && !interpreter.GetObjectPrototype().HasIndexedExtra(length + count);

    /// <summary>
    /// ECMA-262 23.1.3.29 generic unshift algorithm. Existing properties move
    /// from high to low indexes before new items are written, preserving holes
    /// and the observable ordering of getters, setters, and proxy traps.
    /// </summary>
    internal static double UnshiftArrayLike(
        Interpreter interpreter, object receiver, IReadOnlyList<object?> items)
    {
        const long MaxSafeInteger = (1L << 53) - 1;
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        if (items.Count > MaxSafeInteger - length)
            throw TypeError("Array.prototype.unshift result exceeds the maximum safe integer.");

        if (receiver is SharpTSArray dense && CanGrowDenseQueue(interpreter, dense, length, items.Count))
        {
            for (int i = items.Count - 1; i >= 0; i--) dense.AddFirst(items[i]);
            return dense.LongLength;
        }

        if (items.Count == 0)
        {
            interpreter.SetProperty(receiver, "length", (double)length);
            return length;
        }

        for (long from = length; from > 0; from--)
        {
            long sourceIndex = from - 1;
            long targetIndex = sourceIndex + items.Count;
            string fromKey = sourceIndex.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            string toKey = targetIndex.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            if (interpreter.HasProperty(receiver, fromKey))
            {
                interpreter.SetProperty(
                    receiver, toKey,
                    interpreter.GetPropertyValue(receiver, fromKey));
            }
            else
            {
                interpreter.DeleteProperty(receiver, toKey);
            }
        }

        for (int i = 0; i < items.Count; i++)
        {
            interpreter.SetProperty(
                receiver,
                i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                items[i]);
        }

        long newLength = length + items.Count;
        interpreter.SetProperty(receiver, "length", (double)newLength);
        return newLength;
    }

    /// <summary>
    /// ECMA-262 23.1.3.26 generic reverse algorithm. Each pair is queried and
    /// updated through the receiver's property operations, retaining holes and
    /// honoring inherited properties, accessors, proxies, and strict failures.
    /// </summary>
    internal static object ReverseArrayLike(Interpreter interpreter, object receiver)
    {
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        long middle = length / 2;
        for (long lower = 0; lower < middle; lower++)
        {
            long upper = length - lower - 1;
            string lowerKey = lower.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            string upperKey = upper.ToString(
                System.Globalization.CultureInfo.InvariantCulture);

            bool lowerExists = interpreter.HasProperty(receiver, lowerKey);
            object? lowerValue = lowerExists
                ? interpreter.GetPropertyValue(receiver, lowerKey)
                : null;
            bool upperExists = interpreter.HasProperty(receiver, upperKey);
            object? upperValue = upperExists
                ? interpreter.GetPropertyValue(receiver, upperKey)
                : null;

            if (lowerExists && upperExists)
            {
                interpreter.SetProperty(receiver, lowerKey, upperValue);
                interpreter.SetProperty(receiver, upperKey, lowerValue);
            }
            else if (!lowerExists && upperExists)
            {
                interpreter.SetProperty(receiver, lowerKey, upperValue);
                interpreter.DeleteProperty(receiver, upperKey);
            }
            else if (lowerExists)
            {
                interpreter.DeleteProperty(receiver, lowerKey);
                interpreter.SetProperty(receiver, upperKey, lowerValue);
            }
        }
        return receiver;
    }

    /// <summary>
    /// ECMA-262 23.1.3.6 generic fill algorithm. Length, start, and end are
    /// coerced in specification order even for an empty receiver, then each
    /// selected property is written strictly on the original object.
    /// </summary>
    internal static object FillArrayLike(
        Interpreter interpreter, object receiver, IReadOnlyList<object?> args)
    {
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        object? value = args.Count > 0 ? args[0] : SharpTSUndefined.Instance;

        double relativeStart = args.Count > 1
            ? ToIntegerOrInfinity(interpreter, args[1])
            : 0;
        long start = NormalizeRelativeIndex(relativeStart, length);

        double relativeEnd = args.Count > 2 && args[2] is not SharpTSUndefined
            ? ToIntegerOrInfinity(interpreter, args[2])
            : length;
        long end = NormalizeRelativeIndex(relativeEnd, length);

        for (long index = start; index < end; index++)
        {
            interpreter.SetProperty(
                receiver,
                index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                value);
        }
        return receiver;
    }

    /// <summary>
    /// ECMA-262 23.1.3.4 generic copyWithin algorithm. The source and target
    /// ranges are resolved from the captured length, then properties are moved
    /// directly on the original receiver so holes, accessors, proxies, and
    /// abrupt completions remain observable in specification order.
    /// </summary>
    internal static object CopyWithinArrayLike(
        Interpreter interpreter, object receiver, IReadOnlyList<object?> args)
    {
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);

        double relativeTarget = args.Count > 0
            ? ToIntegerOrInfinity(interpreter, args[0])
            : 0;
        long target = NormalizeRelativeIndex(relativeTarget, length);

        double relativeStart = args.Count > 1
            ? ToIntegerOrInfinity(interpreter, args[1])
            : 0;
        long start = NormalizeRelativeIndex(relativeStart, length);

        double relativeEnd = args.Count > 2 && args[2] is not SharpTSUndefined
            ? ToIntegerOrInfinity(interpreter, args[2])
            : length;
        long end = NormalizeRelativeIndex(relativeEnd, length);

        long count = Math.Min(end - start, length - target);
        long direction = 1;
        if (start < target && target < start + count)
        {
            direction = -1;
            start += count - 1;
            target += count - 1;
        }

        while (count > 0)
        {
            string fromKey = start.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            string toKey = target.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            if (interpreter.HasProperty(receiver, fromKey))
            {
                interpreter.SetProperty(
                    receiver, toKey,
                    interpreter.GetPropertyValue(receiver, fromKey));
            }
            else
            {
                interpreter.DeleteProperty(receiver, toKey);
            }

            start += direction;
            target += direction;
            count--;
        }

        return receiver;
    }

    /// <summary>
    /// ECMA-262 23.1.3.30 sort algorithm for arrays and generic array-like
    /// receivers. Indexed values are collected through HasProperty/Get, then
    /// written back with strict Set/Delete operations so holes and accessors
    /// retain their specified behavior.
    /// </summary>
    internal static object SortArrayLike(
        Interpreter interpreter, object receiver, IReadOnlyList<object?> args)
    {
        ISharpTSCallable? compareFn = null;
        if (args.Count > 0 && args[0] is not SharpTSUndefined)
        {
            compareFn = args[0] as ISharpTSCallable
                ?? throw TypeError("Array.prototype.sort comparator must be callable");
        }

        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        var denseArray = receiver as SharpTSArray;
        bool useDenseFastPath = denseArray is not null
            && CanUseDenseSortFastPath(
                interpreter, denseArray, length, checkForHoles: false);
        // A hole, undefined, a non-numeric key or any observable lookup
        // rejects the live span before the first write.
        if (useDenseFastPath && length > 1 && interpreter.DebugController is null
            && compareFn is SharpTSArrowFunction { SimpleSortProperty: { } property }
            && denseArray!.TryGetDenseSortSpan(out var items)
            && TrySortByNumericKey(items, property))
            return receiver;

        var defined = new List<object?>();
        long undefinedCount = 0;
        if (useDenseFastPath)
        {
            defined.EnsureCapacity((int)length);
            for (int index = 0; index < length; index++)
            {
                object? value = denseArray!.GetRaw(index);
                if (value is ArrayHole)
                    useDenseFastPath = false;
                else if (IsUndefined(value))
                    undefinedCount++;
                else
                    defined.Add(value);
            }
        }
        else
        {
            for (long index = 0; index < length; index++)
            {
                string key = index.ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
                if (!interpreter.HasProperty(receiver, key)) continue;

                object? value = interpreter.GetPropertyValue(receiver, key);
                if (IsUndefined(value))
                    undefinedCount++;
                else
                    defined.Add(value);
            }
        }

        List<object?> sorted = StableSort(defined, compareFn, interpreter);
        // Default string coercion and user comparators can mutate the receiver,
        // its indexed descriptors, or either intrinsic prototype. Revalidate
        // immediately before the direct rebuild; a changed shape resumes the
        // fully observable Set/Delete implementation below.
        if (useDenseFastPath
            && CanUseDenseSortFastPath(interpreter, denseArray!, length))
        {
            denseArray!.ReplaceDenseSortContents(sorted, undefinedCount);
            return receiver;
        }

        long nextIndex = 0;
        for (int index = 0; index < sorted.Count; index++, nextIndex++)
        {
            interpreter.SetProperty(
                receiver,
                nextIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                sorted[index]);
        }
        for (long index = 0; index < undefinedCount; index++, nextIndex++)
        {
            interpreter.SetProperty(
                receiver,
                nextIndex.ToString(System.Globalization.CultureInfo.InvariantCulture),
                SharpTSUndefined.Instance);
        }
        while (nextIndex < length)
        {
            interpreter.DeleteProperty(
                receiver,
                nextIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
            nextIndex++;
        }

        return receiver;
    }

    private static bool CanUseDenseSortFastPath(
        Interpreter interpreter,
        SharpTSArray array,
        long length,
        bool checkForHoles = true)
        => !array.HasExplicitPrototype
            && (array.IntrinsicPrototype is null || ReferenceEquals(array.IntrinsicPrototype, interpreter.GetArrayPrototype()))
            && array.CanUseDenseSortFastPath(length, checkForHoles)
            && !interpreter.GetArrayPrototype().HasIndexedExtra(length)
            && !interpreter.GetObjectPrototype().HasIndexedExtra(length);

    /// <summary>
    /// ECMA-262 23.1.3.28 generic slice algorithm. The result preserves holes,
    /// while start/end coercion and inherited indexed reads are performed in
    /// specification order against the original receiver.
    /// </summary>
    internal static SharpTSArray SliceArrayLike(
        Interpreter interpreter, object receiver, IReadOnlyList<object?> args)
    {
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        double relativeStart = args.Count > 0
            ? ToIntegerOrInfinity(interpreter, args[0])
            : 0;
        long start = NormalizeRelativeIndex(relativeStart, length);

        double relativeEnd = args.Count > 1 && args[1] is not SharpTSUndefined
            ? ToIntegerOrInfinity(interpreter, args[1])
            : length;
        long end = NormalizeRelativeIndex(relativeEnd, length);
        long count = Math.Max(end - start, 0);
        if (count > SharpTSArray.MaxLength)
            throw new ThrowException(new SharpTSRangeError("Invalid array length."));

        // Recheck after start/end coercion, which may mutate the receiver.
        // On a packed ordinary array every index is an own data property.
        if (receiver is SharpTSArray dense && dense.CanUseDenseQueueFastPath(length))
        {
            var copy = new SharpTSArray((int)count) { IntrinsicPrototype = interpreter.GetArrayPrototype() };
            for (long index = start; index < end; index++)
                copy.Add(interpreter.LocalizeBuiltInValue(dense.GetRaw(index)));
            return copy;
        }
        var result = new SharpTSArray() { IntrinsicPrototype = interpreter.GetArrayPrototype() };
        result.SetLength(count);
        for (long index = 0; index < count; index++)
        {
            string key = (start + index).ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            if (interpreter.HasProperty(receiver, key))
            {
                result.Set(index, interpreter.GetPropertyValue(receiver, key));
            }
        }
        return result;
    }

    /// <summary>
    /// ECMA-262 23.1.3.33 Array.prototype.toLocaleString. Each present value is
    /// read live and its own <c>toLocaleString</c> method is called with the
    /// value as receiver and no forwarded locale/options arguments.
    /// </summary>
    internal static string ToLocaleStringArrayLike(
        Interpreter interpreter, object receiver)
    {
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        var result = new System.Text.StringBuilder();
        for (long index = 0; index < length; index++)
        {
            if (index > 0) result.Append(',');
            object? element = interpreter.GetPropertyValue(
                receiver,
                index.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (element is null or SharpTSUndefined) continue;

            object? method = interpreter.GetPropertyValue(element, "toLocaleString");
            if (method is not ISharpTSCallable callable)
                throw TypeError("Array element toLocaleString is not callable");
            object? text = FunctionBuiltIns.CallWithThis(
                interpreter, callable, element, []);
            result.Append(interpreter.ToStringForBuiltInArgument(text));
        }
        return result.ToString();
    }

    /// <summary>
    /// ECMA-262 23.1.3.33 copying reverse algorithm. Length is captured once,
    /// then every source index is read from high to low with ordinary Get;
    /// absent properties therefore become explicit undefined result elements.
    /// </summary>
    internal static SharpTSArray ToReversedArrayLike(
        Interpreter interpreter, object receiver)
    {
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        if (length > SharpTSArray.MaxLength)
            throw new ThrowException(new SharpTSRangeError("Invalid array length."));

        var result = new SharpTSArray() { IntrinsicPrototype = interpreter.GetArrayPrototype() };
        result.SetLength(length);
        for (long index = 0; index < length; index++)
        {
            string fromKey = (length - index - 1).ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            result.Set(index, interpreter.GetPropertyValue(receiver, fromKey));
        }
        return result;
    }

    /// <summary>
    /// ECMA-262 23.1.3.35 copying splice algorithm. It supports the full
    /// ToLength range when most of that range is discarded, and performs live
    /// Get operations only for values retained in the dense result.
    /// </summary>
    internal static SharpTSArray ToSplicedArrayLike(
        Interpreter interpreter, object receiver, IReadOnlyList<object?> args)
    {
        const long MaxSafeInteger = (1L << 53) - 1;
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);
        double relativeStart = args.Count > 0
            ? ToIntegerOrInfinity(interpreter, args[0])
            : 0;
        long actualStart = NormalizeRelativeIndex(relativeStart, length);

        long actualSkipCount;
        if (args.Count == 0)
            actualSkipCount = 0;
        else if (args.Count == 1)
            actualSkipCount = length - actualStart;
        else
            actualSkipCount = (long)Math.Min(
                Math.Max(ToIntegerOrInfinity(interpreter, args[1]), 0),
                length - actualStart);

        long insertCount = Math.Max(args.Count - 2, 0);
        if (insertCount > MaxSafeInteger - length + actualSkipCount)
            throw TypeError("Array.prototype.toSpliced result exceeds the maximum safe integer.");
        long newLength = length + insertCount - actualSkipCount;
        if (newLength > SharpTSArray.MaxLength)
            throw new ThrowException(new SharpTSRangeError("Invalid array length."));

        var result = new SharpTSArray() { IntrinsicPrototype = interpreter.GetArrayPrototype() };
        result.SetLength(newLength);
        long destination = 0;
        for (long source = 0; source < actualStart; source++, destination++)
        {
            result.Set(destination, interpreter.GetPropertyValue(
                receiver,
                source.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        for (int index = 2; index < args.Count; index++, destination++)
            result.Set(destination, args[index]);
        for (long source = actualStart + actualSkipCount;
             source < length;
             source++, destination++)
        {
            result.Set(destination, interpreter.GetPropertyValue(
                receiver,
                source.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        return result;
    }

    /// <summary>
    /// ECMA-262 23.1.3.28 generic splice algorithm. The receiver is mutated
    /// through ordinary property operations so sparse objects, inherited
    /// properties, accessors, proxies, and abrupt completions remain observable.
    /// </summary>
    internal static object SpliceArrayLike(
        Interpreter interpreter, object receiver, IReadOnlyList<object?> args)
    {
        const long MaxSafeInteger = (1L << 53) - 1;
        long length = ToLength(
            interpreter.GetPropertyValue(receiver, "length"), interpreter);

        double relativeStart = args.Count > 0
            ? ToIntegerOrInfinity(interpreter, args[0])
            : 0;
        long actualStart = NormalizeRelativeIndex(relativeStart, length);

        long insertCount;
        long actualDeleteCount;
        if (args.Count == 0)
        {
            insertCount = 0;
            actualDeleteCount = 0;
        }
        else if (args.Count == 1)
        {
            insertCount = 0;
            actualDeleteCount = length - actualStart;
        }
        else
        {
            insertCount = args.Count - 2;
            double deleteCount = ToIntegerOrInfinity(interpreter, args[1]);
            actualDeleteCount = (long)Math.Min(
                Math.Max(deleteCount, 0), length - actualStart);
        }

        if (insertCount > MaxSafeInteger - length + actualDeleteCount)
            throw TypeError("Array.prototype.splice result exceeds the maximum safe integer.");
        if (actualDeleteCount > SharpTSArray.MaxLength)
            throw new ThrowException(new SharpTSRangeError("Invalid array length."));

        var deleted = new SharpTSArray() { IntrinsicPrototype = interpreter.GetArrayPrototype() };
        deleted.SetLength(actualDeleteCount);
        for (long index = 0; index < actualDeleteCount; index++)
        {
            string fromKey = (actualStart + index).ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            if (interpreter.HasProperty(receiver, fromKey))
            {
                deleted.Set(index, interpreter.GetPropertyValue(receiver, fromKey));
            }
        }

        if (insertCount < actualDeleteCount)
        {
            for (long index = actualStart;
                 index < length - actualDeleteCount;
                 index++)
            {
                string fromKey = (index + actualDeleteCount).ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
                string toKey = (index + insertCount).ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
                if (interpreter.HasProperty(receiver, fromKey))
                {
                    interpreter.SetProperty(
                        receiver, toKey,
                        interpreter.GetPropertyValue(receiver, fromKey));
                }
                else
                {
                    interpreter.DeleteProperty(receiver, toKey);
                }
            }

            for (long index = length;
                 index > length - actualDeleteCount + insertCount;
                 index--)
            {
                interpreter.DeleteProperty(
                    receiver,
                    (index - 1).ToString(
                        System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        else if (insertCount > actualDeleteCount)
        {
            for (long index = length - actualDeleteCount;
                 index > actualStart;
                 index--)
            {
                string fromKey = (index + actualDeleteCount - 1).ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
                string toKey = (index + insertCount - 1).ToString(
                    System.Globalization.CultureInfo.InvariantCulture);
                if (interpreter.HasProperty(receiver, fromKey))
                {
                    interpreter.SetProperty(
                        receiver, toKey,
                        interpreter.GetPropertyValue(receiver, fromKey));
                }
                else
                {
                    interpreter.DeleteProperty(receiver, toKey);
                }
            }
        }

        for (int index = 2; index < args.Count; index++)
        {
            interpreter.SetProperty(
                receiver,
                (actualStart + index - 2).ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                args[index]);
        }

        interpreter.SetProperty(
            receiver, "length", (double)(length - actualDeleteCount + insertCount));
        return deleted;
    }

    private static long NormalizeRelativeIndex(double relativeIndex, long length)
    {
        if (double.IsNegativeInfinity(relativeIndex)) return 0;
        if (relativeIndex < 0)
            return (long)Math.Max(length + relativeIndex, 0);
        return (long)Math.Min(relativeIndex, length);
    }

    private static void AppendConcatItem(
        Interpreter interpreter, SharpTSArray result, ref long nextIndex, object? item)
    {
        const long MaxSafeInteger = (1L << 53) - 1;
        var itemValue = RuntimeValue.FromBoxed(item);
        bool spreadable = false;
        if (itemValue.IsObject)
        {
            object? spreadability = interpreter.GetSymbolPropertyValue(
                item!, SharpTSSymbol.IsConcatSpreadable);
            spreadable = spreadability is SharpTSUndefined
                ? item is SharpTSArray
                    || item is SharpTSProxy proxy && proxy.HasArrayTarget()
                : RuntimeValue.FromBoxed(spreadability).IsTruthy();
        }

        if (!spreadable)
        {
            if (nextIndex >= MaxSafeInteger)
                throw TypeError("Array.prototype.concat result exceeds the maximum safe integer.");
            result.Set(nextIndex++, item);
            return;
        }

        long length = ToLength(
            interpreter.GetPropertyValue(item, "length"), interpreter);
        if (length > MaxSafeInteger - nextIndex)
            throw TypeError("Array.prototype.concat result exceeds the maximum safe integer.");
        if (length > SharpTSArray.MaxLength - nextIndex)
        {
            // Preserve the observable access to the first element before the
            // implementation's narrower array-length limit is reported. This
            // is significant when the property is an accessor that throws.
            if (length > 0 && interpreter.HasProperty(item, "0"))
            {
                result.Set(
                    nextIndex,
                    interpreter.GetPropertyValue(item, "0"));
            }

            throw new ThrowException(new SharpTSRangeError("Invalid array length."));
        }

        for (long sourceIndex = 0; sourceIndex < length; sourceIndex++)
        {
            string key = sourceIndex.ToString(
                System.Globalization.CultureInfo.InvariantCulture);
            if (interpreter.HasProperty(item, key))
            {
                result.Set(
                    nextIndex + sourceIndex,
                    interpreter.GetPropertyValue(item, key));
            }
        }
        nextIndex += length;
        result.SetLength(nextIndex);
    }

    private static RuntimeValue ReverseV2(Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromObject(ReverseArrayLike(interpreter, arr));

    private static RuntimeValue ToReversedV2(
        Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromObject(ToReversedArrayLike(interpreter, arr));

    private static RuntimeValue WithV2(Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // ECMA-262 23.1.3.39: produces a dense array with the modified element.
        // Holes in the source become undefined in the output.
        int len = arr.Length;
        double index = ToIntegerOrInfinity(interpreter, args[0].ToObject());
        double actualIndex = index < 0 ? len + index : index;
        if (actualIndex < 0 || actualIndex >= len)
            throw new ThrowException(new SharpTSRangeError("Invalid index for with()."));
        var result = new List<object?>(len);
        for (int i = 0; i < len; i++)
            result.Add(i == actualIndex ? args[1].ToObject() : arr[i]);
        return RuntimeValue.FromObject(new SharpTSArray(result) { IntrinsicPrototype = interpreter.GetArrayPrototype() });
    }

    private static RuntimeValue AtV2(Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        long len = arr.LongLength;
        double index = ToIntegerOrInfinity(interpreter, args[0].ToObject());
        double actualIndex = index < 0 ? len + index : index;
        if (actualIndex < 0 || actualIndex >= len)
            return RuntimeValue.Undefined;
        if (!arr.TryGetPresentDataIndex((long)actualIndex, out var value))
            value = GetElement(interpreter, arr, (long)actualIndex);
        return RuntimeValue.FromBoxed(interpreter.LocalizeBuiltInValue(value));
    }

    private static RuntimeValue FillV2(Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        var boxedArgs = new object?[args.Length];
        for (int i = 0; i < args.Length; i++)
            boxedArgs[i] = args[i].ToObject();
        return RuntimeValue.FromObject(FillArrayLike(interpreter, arr, boxedArgs));
    }

    private static RuntimeValue CopyWithinV2(
        Interpreter interpreter, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        var boxedArgs = new object?[args.Length];
        for (int i = 0; i < args.Length; i++)
            boxedArgs[i] = args[i].ToObject();
        return RuntimeValue.FromObject(
            CopyWithinArrayLike(interpreter, arr, boxedArgs));
    }

    // --- Callback-based V2 methods ---

    private static RuntimeValue MapV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // ECMA-262 23.1.3.18: skip holes (only invoke callback for present indices)
        // but preserve them in the output array at the same position.
        using var iter = CallbackIterator.CreateFromRV(args, arr, "map");
        int len = arr.Length;
        List<object?> result = new(len);
        for (int i = 0; i < len; i++)
        {
            if (TryGetPresentElement(interp, arr, i, out var element))
                result.Add(iter.Invoke(interp, element, i));
            else
                result.Add(ArrayHole.Instance);  // preserve hole
        }
        return RuntimeValue.FromObject(new SharpTSArray(result) { IntrinsicPrototype = interp.GetArrayPrototype() });
    }

    private static RuntimeValue FilterV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // ECMA-262 23.1.3.8: skip holes. Output is always dense.
        using var iter = CallbackIterator.CreateFromRV(args, arr, "filter");
        List<object?> result = [];
        int len = arr.Length;
        for (int i = 0; i < len; i++)
        {
            if (!TryGetPresentElement(interp, arr, i, out var element)) continue;
            if (iter.InvokeRV(interp, element, i).IsTruthy())
                result.Add(element);
        }
        return RuntimeValue.FromObject(new SharpTSArray(result) { IntrinsicPrototype = interp.GetArrayPrototype() });
    }

    private static RuntimeValue ForEachV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // ECMA-262 23.1.3.15: skip holes.
        using var iter = CallbackIterator.CreateFromRV(args, arr, "forEach");
        int len = arr.Length;
        for (int i = 0; i < len; i++)
        {
            if (!TryGetPresentElement(interp, arr, i, out var element)) continue;
            iter.InvokeRV(interp, element, i);
        }
        return RuntimeValue.Undefined;
    }

    private static RuntimeValue FindV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // ECMA-262 23.1.3.10: DOES call callback on holes (no HasProperty check).
        using var iter = CallbackIterator.CreateFromRV(args, arr, "find");
        int len = arr.Length;
        for (int i = 0; i < len; i++)
        {
            if (iter.InvokeRV(interp, arr[i], i).IsTruthy())
                return RuntimeValue.FromBoxed(arr[i]);
        }
        return RuntimeValue.Undefined;
    }

    private static RuntimeValue FindIndexV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // ECMA-262 23.1.3.11: DOES call callback on holes (no HasProperty check).
        using var iter = CallbackIterator.CreateFromRV(args, arr, "findIndex");
        int len = arr.Length;
        for (int i = 0; i < len; i++)
        {
            if (iter.InvokeRV(interp, arr[i], i).IsTruthy())
                return RuntimeValue.FromNumber(i);
        }
        return RuntimeValue.FromNumber(-1);
    }

    private static RuntimeValue SomeV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // ECMA-262 23.1.3.29: skip holes.
        using var iter = CallbackIterator.CreateFromRV(args, arr, "some");
        int len = arr.Length;
        for (int i = 0; i < len; i++)
        {
            if (!TryGetPresentElement(interp, arr, i, out var element)) continue;
            if (iter.InvokeRV(interp, element, i).IsTruthy())
                return RuntimeValue.True;
        }
        return RuntimeValue.False;
    }

    private static RuntimeValue EveryV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // ECMA-262 23.1.3.6: skip holes.
        using var iter = CallbackIterator.CreateFromRV(args, arr, "every");
        int len = arr.Length;
        for (int i = 0; i < len; i++)
        {
            if (!TryGetPresentElement(interp, arr, i, out var element)) continue;
            if (!iter.InvokeRV(interp, element, i).IsTruthy())
                return RuntimeValue.False;
        }
        return RuntimeValue.True;
    }

    private static RuntimeValue ReduceV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // ECMA-262 23.1.3.24: skip holes. Initial accumulator, if none supplied,
        // is the first PRESENT element. TypeError if the array has no present
        // elements and no initial value is provided.
        var callback = RequireCallable(args, "reduce");

        int len = arr.Length;
        int startIndex = 0;
        object? accumulator;

        if (args.Length > 1)
        {
            accumulator = args[1].ToObject();
        }
        else
        {
            // Find first present index.
            int firstPresent = -1;
            object? firstValue = null;
            for (int i = 0; i < len; i++)
            {
                if (TryGetPresentElement(interp, arr, i, out firstValue))
                {
                    firstPresent = i;
                    break;
                }
            }
            if (firstPresent < 0)
                throw TypeError("Reduce of empty array with no initial value");
            accumulator = firstValue;
            startIndex = firstPresent + 1;
        }

        var callbackArgs = ArgumentListPool.Rent();
        try
        {
            callbackArgs.Add(null);
            callbackArgs.Add(null);
            callbackArgs.Add(null);
            callbackArgs.Add(arr);
            for (int i = startIndex; i < len; i++)
            {
                if (!TryGetPresentElement(interp, arr, i, out var element)) continue;
                callbackArgs[0] = accumulator;
                callbackArgs[1] = element;
                callbackArgs[2] = (double)i;
                accumulator = callback.Call(interp, callbackArgs);
            }
            return RuntimeValue.FromBoxed(accumulator);
        }
        finally
        {
            ArgumentListPool.Return(callbackArgs);
        }
    }

    private static RuntimeValue ReduceRightV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        // ECMA-262 23.1.3.25: skip holes; symmetric to reduce.
        var callback = RequireCallable(args, "reduceRight");

        int len = arr.Length;
        int startIndex;
        object? accumulator;

        if (args.Length > 1)
        {
            accumulator = args[1].ToObject();
            startIndex = len - 1;
        }
        else
        {
            int lastPresent = -1;
            object? lastValue = null;
            for (int i = len - 1; i >= 0; i--)
            {
                if (TryGetPresentElement(interp, arr, i, out lastValue))
                {
                    lastPresent = i;
                    break;
                }
            }
            if (lastPresent < 0)
                throw TypeError("Reduce of empty array with no initial value");
            accumulator = lastValue;
            startIndex = lastPresent - 1;
        }

        var callbackArgs = ArgumentListPool.Rent();
        try
        {
            callbackArgs.Add(null);
            callbackArgs.Add(null);
            callbackArgs.Add(null);
            callbackArgs.Add(arr);
            for (int i = startIndex; i >= 0; i--)
            {
                if (!TryGetPresentElement(interp, arr, i, out var element)) continue;
                callbackArgs[0] = accumulator;
                callbackArgs[1] = element;
                callbackArgs[2] = (double)i;
                accumulator = callback.Call(interp, callbackArgs);
            }
            return RuntimeValue.FromBoxed(accumulator);
        }
        finally
        {
            ArgumentListPool.Return(callbackArgs);
        }
    }

    private static RuntimeValue FindLastV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        using var iter = CallbackIterator.CreateFromRV(args, arr, "findLast");
        for (int i = arr.Length - 1; i >= 0; i--)
        {
            if (iter.InvokeRV(interp, arr[i], i).IsTruthy())
                return RuntimeValue.FromBoxed(arr[i]);
        }
        // ECMA-262 23.1.3.11: return undefined when no element matches.
        return RuntimeValue.Undefined;
    }

    private static RuntimeValue FindLastIndexV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
    {
        using var iter = CallbackIterator.CreateFromRV(args, arr, "findLastIndex");
        for (int i = arr.Length - 1; i >= 0; i--)
        {
            if (iter.InvokeRV(interp, arr[i], i).IsTruthy())
                return RuntimeValue.FromNumber(i);
        }
        return RuntimeValue.FromNumber(-1);
    }

    #endregion

    private static bool IsUndefined(object? obj)
    {
        return obj is SharpTSUndefined;
    }

    private static ISharpTSCallable RequireCallable(
        ReadOnlySpan<RuntimeValue> args,
        string methodName)
    {
        if (args.Length > 0 && args[0].ToObject() is ISharpTSCallable callback)
            return callback;

        throw TypeError($"{methodName} callback must be callable");
    }

    private static ThrowException TypeError(string message)
        => new(new SharpTSTypeError(message));

    private static bool TryGetPresentElement(
        Interpreter interpreter, SharpTSArray array, int index, out object? value)
    {
        string key = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!interpreter.HasProperty(array, key))
        {
            value = null;
            return false;
        }
        value = interpreter.GetPropertyValue(array, key);
        return true;
    }

    private static bool TryGetPresentElement(
        Interpreter interpreter, object receiver, int index, out object? value)
    {
        string key = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!interpreter.HasProperty(receiver, key))
        {
            value = null;
            return false;
        }
        value = interpreter.GetPropertyValue(receiver, key);
        return true;
    }

    private static bool IsStrictlyEqual(object? a, object? b)
    {
        if (a == null && b == null) return true;
        if (a is SharpTSUndefined && b is SharpTSUndefined) return true;
        if (a == null || b == null || a is SharpTSUndefined || b is SharpTSUndefined)
            return false;
        if (a.GetType() != b.GetType()) return false;
        if (a is double da && b is double db
            && (double.IsNaN(da) || double.IsNaN(db)))
        {
            return false;
        }
        return a.Equals(b);
    }

    /// <summary>
    /// ECMA-262 ToString of an array element / separator / default-sort key (used by
    /// join, Array.prototype.toString and the default sort comparator). A nested array
    /// renders via its own join (recursive, default ","); every other value — class
    /// instances (incl. Errors, dispatching their <c>toString</c>), plain objects
    /// ("[object Object]"), boxed wrappers (unwrapped) and primitives — goes through the
    /// interpreter's ToString. Replaces a bare <c>obj.ToString()</c> that skipped
    /// <c>toString</c> and leaked the console/debug array/object format (#922 follow-up).
    /// </summary>
    private static string CoerceToJsString(Interpreter interp, object? v)
        => v is SharpTSArray a ? ToJsString(interp, a) : interp.ToStringForBuiltInArgument(v);

    #region Iterator Methods

    private enum ArrayIterationKind { Keys, Values, Entries }

    private static RuntimeValue CreateIterator(Interpreter interpreter, SharpTSArray array, ArrayIterationKind kind)
        => RuntimeValue.FromObject(new SharpTSArrayIterator(
            new ArrayIteratorCursor(interpreter, array, kind), interpreter.GetArrayIteratorPrototype()));

    // This is a single-use JS iterator. A C# yield iterator would permanently
    // complete if an indexed getter threw, but next() must be able to resume.
    private sealed class ArrayIteratorCursor(Interpreter interpreter, SharpTSArray array, ArrayIterationKind kind)
        : IEnumerable<object?>, IEnumerator<object?>
    {
        private long _index;
        private bool _done;
        public object? Current { get; private set; }

        public bool MoveNext()
        {
            if (_done) return false;
            long length = array is SharpTSArguments
                ? ToLength(interpreter.GetPropertyValue(array, "length"), interpreter)
                : array.LongLength;
            if (_index >= length)
            {
                _done = true;
                Current = null;
                return false;
            }

            // Advance before Get so a failed read consumes just this index.
            long index = _index++;
            if (kind == ArrayIterationKind.Keys)
            {
                Current = (double)index;
                return true;
            }

            var value = ReadIteratorValue(interpreter, array, index);
            Current = kind == ArrayIterationKind.Values
                ? value
                : new SharpTSArray([(double)index, value]) { IntrinsicPrototype = interpreter.GetArrayPrototype() };
            return true;
        }

        public IEnumerator<object?> GetEnumerator() => this;
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => this;
        public void Reset() => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static object? ReadIteratorValue(Interpreter interpreter, SharpTSArray arr, long index)
    {
        // ArrayIterator.next performs Get at the current index. An earlier
        // getter may replace later elements, change length or expose a prototype.
        if (arr.GetType() == typeof(SharpTSArray) && arr.TryGetPresentDataIndex(index, out var value))
            return interpreter.LocalizeBuiltInValue(value);
        return interpreter.GetPropertyValue(arr, index.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    #endregion

    private readonly struct CallbackIterator : IDisposable
    {
        private readonly ISharpTSCallable _callback;
        private readonly RuntimeValue[] _argsV2;
        private readonly bool _useDefaultGlobalThis;

        private CallbackIterator(
            ISharpTSCallable callback, RuntimeValue arrRV, bool useDefaultGlobalThis = false)
        {
            _callback = callback;
            _argsV2 = [default, default, arrRV];
            _useDefaultGlobalThis = useDefaultGlobalThis;
        }

        public static CallbackIterator Create(List<object?> args, SharpTSArray arr, string methodName)
        {
            var callback = args.Count > 0 ? args[0] as ISharpTSCallable : null;
            if (callback is null)
                throw TypeError($"{methodName} callback must be callable");

            // ECMA-262 §23.1.3 callback methods accept (cb, thisArg). If thisArg
            // is supplied, re-bind regular functions and function expressions.
            // Arrow functions (HasOwnThis=false) ignore the binding per spec.
            if (args.Count >= 2)
                callback = BindCallbackThis(callback, args[1]);
            else if (callback is SharpTSFunction { IsStrict: true })
                callback = BindCallbackThis(callback, SharpTSUndefined.Instance);
            else if (callback is SharpTSArrowFunction { HasOwnThis: true, IsStrict: true })
                callback = BindCallbackThis(callback, SharpTSUndefined.Instance);
            bool useDefaultGlobalThis = args.Count < 2
                && callback is SharpTSFunction { IsStrict: false };
            return new CallbackIterator(
                callback, RuntimeValue.FromObject(arr), useDefaultGlobalThis);
        }

        public static CallbackIterator CreateFromRV(ReadOnlySpan<RuntimeValue> args, SharpTSArray arr, string methodName)
        {
            var callback = RequireCallable(args, methodName);
            if (args.Length >= 2)
                callback = BindCallbackThis(callback, args[1].ToObject());
            else if (callback is SharpTSFunction { IsStrict: true })
                callback = BindCallbackThis(callback, SharpTSUndefined.Instance);
            else if (callback is SharpTSArrowFunction { HasOwnThis: true, IsStrict: true })
                callback = BindCallbackThis(callback, SharpTSUndefined.Instance);
            bool useDefaultGlobalThis = args.Length < 2
                && callback is SharpTSFunction { IsStrict: false };
            return new CallbackIterator(
                callback, RuntimeValue.FromObject(arr), useDefaultGlobalThis);
        }

        public static CallbackIterator CreateForArrayLike(
            IReadOnlyList<object?> args, object receiver, string methodName)
        {
            var callback = args.Count > 0 ? args[0] as ISharpTSCallable : null;
            if (callback is null)
                throw TypeError($"{methodName} callback must be callable");

            if (args.Count >= 2)
                callback = BindCallbackThis(callback, args[1]);
            else if (callback is SharpTSFunction { IsStrict: true })
                callback = BindCallbackThis(callback, SharpTSUndefined.Instance);
            else if (callback is SharpTSArrowFunction { HasOwnThis: true, IsStrict: true })
                callback = BindCallbackThis(callback, SharpTSUndefined.Instance);
            bool useDefaultGlobalThis = args.Count < 2
                && callback is SharpTSFunction { IsStrict: false };
            return new CallbackIterator(
                callback, RuntimeValue.FromObject(receiver), useDefaultGlobalThis);
        }

        public object? Invoke(Interpreter interp, object? element, int index)
        {
            _argsV2[0] = RuntimeValue.FromBoxed(element);
            _argsV2[1] = RuntimeValue.FromNumber(index);
            if (_useDefaultGlobalThis)
            {
                return FunctionBuiltIns.CallWithThis(
                    interp,
                    _callback,
                    interp.GlobalThis,
                    [element, (double)index, _argsV2[2].ToObject()]);
            }
            return _callback.CallV2(interp, _argsV2).ToObject();
        }

        /// <summary>
        /// V2-native invoke — returns RuntimeValue without boxing at return boundary.
        /// </summary>
        public RuntimeValue InvokeRV(Interpreter interp, object? element, long index)
        {
            _argsV2[0] = RuntimeValue.FromBoxed(element);
            _argsV2[1] = RuntimeValue.FromNumber(index);
            if (_useDefaultGlobalThis)
            {
                return RuntimeValue.FromBoxed(FunctionBuiltIns.CallWithThis(
                    interp,
                    _callback,
                    interp.GlobalThis,
                    [element, (double)index, _argsV2[2].ToObject()]));
            }
            return _callback.CallV2(interp, _argsV2);
        }

        public void Dispose() { }

        /// <summary>
        /// Re-binds the callback's `this` to <paramref name="thisValue"/> if the
        /// callback is a regular function (`SharpTSFunction`) or a function
        /// expression (`SharpTSArrowFunction` with HasOwnThis). True arrow
        /// functions (HasOwnThis=false) ignore the thisArg per ECMA-262 spec.
        /// Other callable shapes (BuiltInMethod etc.) are returned unchanged.
        /// </summary>
        private static ISharpTSCallable BindCallbackThis(ISharpTSCallable callback, object? thisValue)
        {
            return callback switch
            {
                SharpTSFunction fn => fn.BindThis(thisValue),
                SharpTSArrowFunction afn when afn.HasOwnThis
                    && (thisValue is not null || afn.IsStrict)
                    => afn.Bind(thisValue!),
                _ => callback,
            };
        }
    }

    // ===================== V2 Wrappers (RuntimeValue boundary) =====================

    private static RuntimeValue FlatV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(Flat(interp, arr, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue FlatMapV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(FlatMap(interp, arr, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue SortV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromObject(SortArrayLike(
            interp, arr, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue ToSortedV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(ToSorted(interp, arr, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue SpliceV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(Splice(interp, arr, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue ToSplicedV2(Interpreter interp, SharpTSArray arr, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromObject(ToSplicedArrayLike(
            interp, arr, CallableInterop.ToBoxedList(args)));
}
