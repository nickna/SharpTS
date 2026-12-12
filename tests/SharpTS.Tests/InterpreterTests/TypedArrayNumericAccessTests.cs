using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class TypedArrayNumericAccessTests
{
    [Fact]
    public void NumberStorageDoesNotBoxEachReadOrWrite()
    {
        foreach (SharpTSTypedArray array in new SharpTSTypedArray[]
                 { new SharpTSFloat64Array(1), new SharpTSInt32Array(1) })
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
            Assert.Equal(499_500, sum);
            Assert.True(allocated < 1024, $"Allocated {allocated} bytes in the element loop");
        }
    }

    [Fact]
    public void CompoundWriteChecksForDetachmentAfterEvaluatingRightOperand()
    {
        const string source = """
            const a = new Float64Array([3.5]);
            function rhs(): number {
                a[0] = 50;
                structuredClone(a.buffer, {transfer: [a.buffer]});
                return 2;
            }
            console.log(a[-0] += rhs(), a.length, a[0]);
            """;
        Assert.Equal("5.5 0 undefined\n", TestHarness.Run(source, ExecutionMode.Interpreted));
    }

    [Fact]
    public void NumericSubviewRetainsReadAndReturnsValueBeforeNarrowing()
    {
        const string source = """
            const values = new Int32Array([7, 8, 9]);
            const view = new Int32Array(values.buffer, 4, 1);
            let calls = 0;
            const operand: any = {valueOf() { calls++; values[1] = 40; return 0.75; }};
            console.log(view[0] += operand, calls, values[0], values[1], values[2]);
            console.log(view[1] += 2, values[2]);
            """;
        Assert.Equal("8.75 1 7 8 9\nNaN 9\n", TestHarness.Run(source, ExecutionMode.Interpreted));
    }
}
