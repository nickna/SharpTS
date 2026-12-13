using SharpTS.Runtime.Types;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class TypedArrayNumericAccessTests
{
    [Fact]
    public void NumberStorageDoesNotBoxEachReadOrWrite()
    {
        foreach (SharpTSTypedArray array in new SharpTSTypedArray[]
                 { new SharpTSFloat64Array(1), new SharpTSInt32Array(1), new SharpTSUint8Array(1) })
        {
            array.WriteNumericIndex(0, 1);
            Assert.Equal(1, array.ReadNumericIndex(0).AsNumber());
            long before = GC.GetAllocatedBytesForCurrentThread();
            double sum = 0;
            for (int i = 0; i < 1_000; i++)
            {
                array.WriteNumericIndex(0, i);
                sum += array.ReadNumericIndex(0).AsNumber();
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(array is SharpTSUint8Array ? 124_716 : 499_500, sum);
            Assert.True(allocated < 1024, $"Allocated {allocated} bytes in the element loop");
        }
    }
}
