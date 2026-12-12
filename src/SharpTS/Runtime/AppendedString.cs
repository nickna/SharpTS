namespace SharpTS.Runtime;

/// <summary>
/// A primitive string built by successive appends. Each value retains its
/// own immutable prefix. Reading the text flattens the chain without recursion.
/// </summary>
internal sealed class AppendedString
{
    // The suffix is nonempty, so the prefix is always shorter than Length.
    // Flattening publishes a full-length string in place of the prefix. Each
    // reader takes one snapshot per node, including shared, already read prefixes.
    private volatile object _prefixOrText;
    private readonly string _suffix;
    internal int Length { get; }

    internal AppendedString(object prefix, int length, string suffix)
    {
        _prefixOrText = prefix;
        _suffix = suffix;
        Length = length;
    }

    internal string Materialize()
    {
        if (_prefixOrText is string text && text.Length == Length)
            return text;

        string result = string.Create(Length, this, static (remaining, node) =>
        {
            while (true)
            {
                object prefix = node._prefixOrText;
                if (prefix is string flat && flat.Length == remaining.Length)
                {
                    flat.AsSpan().CopyTo(remaining);
                    return;
                }
                int start = remaining.Length - node._suffix.Length;
                node._suffix.AsSpan().CopyTo(remaining[start..]);
                remaining = remaining[..start];
                if (prefix is string initial)
                {
                    initial.AsSpan().CopyTo(remaining);
                    return;
                }
                node = (AppendedString)prefix;
            }
        });
        _prefixOrText = result;
        return result;
    }
}
