using SharpTS.Parsing;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.RuntimeTests;

public sealed class SharpTSInstanceStorageTests
{
    [Fact]
    public void FirstFieldAndSubsequentWritesAllocateNoPerInstanceStorage()
    {
        var klass = new SharpTSClass("Counter", null, [], [], []);
        var name = new Token(TokenType.IDENTIFIER, "value", null, 1);
        object number = 42d;
        var kept = new SharpTSInstance[1_000];

        double Create(bool initialize)
        {
            for (int i = 0; i < kept.Length; i++)
            {
                var instance = kept[i] = new SharpTSInstance(klass);
                if (initialize)
                {
                    instance.SetRawField("value", null);
                    instance.Set(name, number);
                }
            }
            return kept.Length;
        }

        long empty = AllocationTestHelper.MeasureRunAllocations(() => Create(false), kept.Length).Min();
        long initialized = AllocationTestHelper.MeasureRunAllocations(() => Create(true), kept.Length).Min();
        // A preboxed first field previously added 272 bytes to each object (#4138).
        Assert.True(initialized <= empty + 1024, $"Empty: {empty}, one field: {initialized}");
        Assert.All(kept, instance => Assert.Same(number, instance.GetRawField("value")));
        kept[0].SetRawField("other", null);
        Assert.True(kept[0].HasField("other"));
        Assert.Same(number, kept[0].GetRawField("value"));
        Assert.False(kept[1].HasField("other"));
    }

    [Fact]
    public void InlineDeletionAndPromotionKeepAccessorsDistinctFromNullData()
    {
        var instance = new SharpTSInstance(new SharpTSClass("C", null, [], [], []));
        instance.SetRawField("", null);
        Assert.True(instance.HasField(""));
        Assert.True(instance.DeleteField(""));
        Assert.Empty(instance.GetFieldNames());
        Assert.True(instance.DefineProperty("first", new()
        {
            HasGet = true, HasEnumerable = true, Enumerable = true,
            HasConfigurable = true, Configurable = true,
        }));
        Assert.False(instance.HasField("first"));
        Assert.True(instance.HasProperty("first"));
        instance.SetRawField("second", null);
        instance.SetRawField("10", true);
        instance.SetRawField("2", true);
        Assert.True(instance.DefineProperty("first", new() { HasValue = true, Value = null }));
        Assert.True(instance.HasField("first"));
        Assert.Equal(["2", "10", "first", "second"], instance.GetFieldNames());
        Assert.True(instance.DeleteField("first"));
        instance.SetRawField("first", true);
        Assert.Equal(["2", "10", "second", "first"], instance.GetFieldNames());
    }
}
