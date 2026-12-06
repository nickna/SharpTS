namespace SharpTS.Runtime;

/// <summary>
/// A primitive string built by successive appends. Each value retains its
/// own immutable prefix. Reading the text flattens the chain without recursion.
/// </summary>
internal sealed class AppendedString
{
    private sealed class Segment(object prefix, string suffix)
    {
        internal readonly object Prefix = prefix;
        internal readonly string Suffix = suffix;
    }

    // Either a chain of segments ending in a string, or the entire flat string.
    // Sharing a chain never mutates the value observed by an earlier assignment.
    private volatile object _content;
    internal int Length { get; }

    internal AppendedString(object prefix, int length, string suffix)
    {
        _content = new Segment(prefix is AppendedString appended ? appended._content : prefix, suffix);
        Length = length;
    }

    internal string Materialize()
    {
        object content = _content;
        if (content is string text)
            return text;

        string result = string.Create(Length, content, static (remaining, prefix) =>
        {
            while (prefix is Segment segment)
            {
                int start = remaining.Length - segment.Suffix.Length;
                segment.Suffix.AsSpan().CopyTo(remaining[start..]);
                remaining = remaining[..start];
                prefix = segment.Prefix;
            }
            ((string)prefix).AsSpan().CopyTo(remaining);
        });
        _content = result;
        return result;
    }
}
