using System.Runtime.CompilerServices;
using SharpTS.Runtime;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.RuntimeTests;

[Collection(GarbageCollectionTestsCollection.Name)]
public sealed class AppendedStringLifetimeTests
{
    [Fact]
    public void ConcurrentReadersRetainTheSameTextAcrossSharedPrefixes()
    {
        var prefix = RuntimeValue.FromString(new string('x', 64));
        var suffix = RuntimeValue.FromString("ab");
        var values = new RuntimeValue[512];
        for (int i = 0; i < values.Length; i++)
            values[i] = prefix = RuntimeValue.ConcatStrings(prefix, suffix);

        string expected = new string('x', 64) + string.Concat(Enumerable.Repeat("ab", values.Length));
        Parallel.For(0, values.Length * 2, i =>
        {
            int index = values.Length - 1 - i % values.Length;
            Assert.Equal(expected[..(64 + 2 * (index + 1))], values[index].AsString());
        });
    }

    [Fact]
    public void FlatteningReleasesTheOriginalSuffixWhileTheValueRemainsLive()
    {
        var (value, suffix) = Flatten();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        Assert.False(suffix.IsAlive);
        Assert.Equal(new string('x', 64) + new string('y', 100_000), value.AsString());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (RuntimeValue Value, WeakReference Suffix) Flatten()
    {
        string suffix = new('y', 100_000);
        var value = RuntimeValue.ConcatStrings(RuntimeValue.FromString(new string('x', 64)),
            RuntimeValue.FromString(suffix));
        Assert.Equal(100_064, value.AsString().Length);
        return (value, new WeakReference(suffix));
    }
}
