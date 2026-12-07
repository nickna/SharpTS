using SharpTS.Execution;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.RuntimeTests;

public class ArrayPropertyReadTests
{
    [Fact]
    public void OrdinaryIndexedReadsDoNotCreateDescriptors()
    {
        using var interpreter = new Interpreter();
        object value = new object();
        var array = new SharpTSArray([value]);
        double Read()
        {
            int hits = 0;
            for (int i = 0; i < 1000; i++)
                if (ReferenceEquals(value, interpreter.GetPropertyValue(array, "0"))) hits++;
            return hits;
        }

        Assert.Equal(0, AllocationTestHelper.MeasureRunAllocations(Read, 1000).Min());
        Assert.Same(value, array.GetOwnPropertyDescriptor("0")!.Value);
    }

    [Fact]
    public void ShortenedBorrowedStorageFallsBackToAbsentProperty()
    {
        using var interpreter = new Interpreter();
        var array = new SharpTSArray([1d]);
        array.Elements.Clear();
        Assert.Same(SharpTSUndefined.Instance, interpreter.GetPropertyValue(array, "0"));
    }
}
