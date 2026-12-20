using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class AsyncLoopIncrementAllocationTests
{
    private const string Counter = """
        async function run(n: number): Promise<number> {
            const ready = Promise.resolve(7);
            let last: number = 0;
            for (let i = 0; i < n; i++) last = await ready;
            return last;
        }
        """;

    private const string CounterAndMember = """
        async function run(n: number): Promise<number> {
            const ready = Promise.resolve(7);
            const obj = { i: 0 };
            for (let i = 0; i < n; i++) {
                await ready;
                obj.i++;
            }
            return obj.i;
        }
        """;

    [Theory]
    [InlineData(Counter, 24)]
    [InlineData(CounterAndMember, 48)]
    public async Task ReusedPromise_AllocatesAtMostOneNumberBoxPerIncrement(string source, int bytesPerTrip)
    {
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var run = FindFunction(assembly, "run").CreateDelegate<Func<object, Task<object>>>();
        var drain = assembly.GetType("$Runtime")!.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();

        async Task<long> Measure(object n)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            var task = run(n);
            drain();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(task.IsCompletedSuccessfully);
            Assert.Equal(source == Counter ? 7d : n, await task);
            return allocated;
        }

        await Measure(1_000d);
        long small = await Measure(100d);
        long large = await Measure(1_000d);
        // A stored Number takes one box on x64. Neither update should
        // allocate temporary boxes for converting a value that's already numeric.
        Assert.True(large <= small + 900 * bytesPerTrip + 4_096,
            $"Allocated {small} bytes for 100 iterations and {large} for 1,000.");
    }
}
