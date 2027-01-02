using SharpTS.Runtime.Exceptions;
using SharpTS.TypeSystem;

namespace SharpTS.Runtime.Types;

/// <summary>
/// Runtime wrapper for iterators returned by Map/Set keys(), values(), entries() methods.
/// Also supports ES2025 Iterator Helpers: map, filter, take, drop, flatMap, reduce, toArray, forEach, some, every, find.
/// </summary>
/// <remarks>
/// Wraps an IEnumerable&lt;object?&gt; to allow iteration via for...of loops.
/// Each call to keys/values/entries creates a new iterator with its own enumeration state.
/// The Next()/Return() protocol methods allow manual iteration.
/// </remarks>
public class SharpTSIterator : ITypeCategorized
{
    /// <inheritdoc />
    public TypeCategory RuntimeCategory => TypeCategory.Iterator;
    private readonly IEnumerable<object?> _source;
    private IEnumerator<object?>? _enumerator;
    private bool _done;

    public SharpTSIterator(IEnumerable<object?> source)
    {
        _source = source;
    }

    /// <summary>
    /// Gets the underlying enumerable for for...of iteration.
    /// </summary>
    public virtual IEnumerable<object?> Elements => _source;

    /// <summary>
    /// Gets an enumerator for manual iteration.
    /// </summary>
    public IEnumerator<object?> GetEnumerator() => Elements.GetEnumerator();

    /// <summary>
    /// Advances the iterator and returns the next result.
    /// </summary>
    public virtual SharpTSIteratorResult Next()
    {
        if (_done)
            return new SharpTSIteratorResult(SharpTSUndefined.Instance, true);

        _enumerator ??= _source.GetEnumerator();
        if (_enumerator.MoveNext())
            return new SharpTSIteratorResult(_enumerator.Current, false);

        _done = true;
        return new SharpTSIteratorResult(SharpTSUndefined.Instance, true);
    }

    /// <summary>
    /// Closes the iterator and returns the given value.
    /// </summary>
    public virtual SharpTSIteratorResult Return(object? value)
    {
        _done = true;
        if (_enumerator is IDisposable d)
            d.Dispose();
        return new SharpTSIteratorResult(value, true);
    }

    public override string ToString() => "[object Iterator]";
}

/// <summary>An iterator with guest properties and its creation realm's prototype.</summary>
internal abstract class SharpTSIteratorObject(IEnumerable<object?> source, object prototype)
    : SharpTSIterator(source), ISharpTSOwnPropertyObject
{
    public object? Prototype { get; set; } = prototype;
    private SharpTSObject? _ownProperties;
    SharpTSObject ISharpTSOwnPropertyObject.OwnProperties => _ownProperties ??= new([]);
}

internal sealed class SharpTSArrayIterator(IEnumerable<object?> source, object prototype)
    : SharpTSIteratorObject(source, prototype);

/// <summary>
/// %RegExpStringIterator%: each step runs the matcher's exec once, and all consumers share its position.
/// </summary>
/// <param name="nextMatch">Returns the next match, or null after the last one.</param>
internal sealed class SharpTSRegExpStringIterator(Func<object?> nextMatch, bool global) : SharpTSIterator([])
{
    private bool _done;

    public override IEnumerable<object?> Elements
    {
        get
        {
            while (Advance() is { } match)
                yield return match;
        }
    }

    public override SharpTSIteratorResult Next()
    {
        var match = Advance();
        return new SharpTSIteratorResult(match ?? SharpTSUndefined.Instance, match is null);
    }

    // An exception from exec leaves _done unset, so the next call tries again.
    private object? Advance()
    {
        var match = _done ? null : nextMatch();
        _done |= match is null || !global;
        return match;
    }

    // %RegExpStringIteratorPrototype% has no return method, so leaving a for...of keeps the iterator usable.
    public override SharpTSIteratorResult Return(object? value) => new(value, true);
}

/// <summary>All consumers of a helper share a single, non-reentrant cursor.</summary>
internal sealed class SharpTSIteratorHelper(IEnumerable<object?> source, object prototype,
    SharpTSIterator? underlying = null, Action? closeBeforeStart = null)
    : SharpTSIteratorObject(source, prototype)
{
    private bool _running;

    public override IEnumerable<object?> Elements
    {
        get
        {
            bool active = false;
            try
            {
                while (true)
                {
                    active = false;
                    var step = Next();
                    if (step.Done) yield break;
                    active = true;
                    yield return step.Value;
                }
            }
            finally
            {
                if (active) Return(SharpTSUndefined.Instance);
            }
        }
    }

    public override SharpTSIteratorResult Next() => Resume(close: false);
    public override SharpTSIteratorResult Return(object? value) => Resume(close: true);

    private SharpTSIteratorResult Resume(bool close)
    {
        if (_running)
            throw new ThrowException(new SharpTSTypeError("Iterator helper is already running"));
        _running = true;
        try
        {
            // Before the first pull, helpers may already own one or more
            // iterators, but no enumerator finally block is active yet.
            var initialSource = underlying;
            underlying = null;
            var initialClose = closeBeforeStart;
            closeBeforeStart = null;
            if (!close) return base.Next();
            var result = base.Return(SharpTSUndefined.Instance);
            initialSource?.Return(SharpTSUndefined.Instance);
            initialClose?.Invoke();
            return result;
        }
        finally
        {
            _running = false;
        }
    }
}
