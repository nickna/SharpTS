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

    private const string Sum = """
        async function identity(value: number): Promise<number> { return value; }
        async function run(n: number): Promise<number> {
            let sum = 0;
            for (let i = 0; i < n; i++) sum = sum + await PRODUCER;
            return sum;
        }
        """;

    [Theory]
    [InlineData("Promise.resolve(i)")]
    [InlineData("identity(i)")]
    [InlineData("Promise.resolve(7)")]
    public Task PrivateSum_AllocationDoesNotGrowWithJobCount(string producer) =>
        CheckAllocationAsync(Sum.Replace("PRODUCER", producer), 0,
            n => producer == "Promise.resolve(7)" ? 7 * n : n * (n - 1) / 2);

    [Theory]
    [InlineData(Counter, 0)]
    [InlineData(CounterAndMember, 48)]
    public Task ReusedPromise_AvoidsTemporaryNumberBoxes(string source, int bytesPerTrip) =>
        CheckAllocationAsync(source, bytesPerTrip, n => source == Counter ? 7d : n);

    private static async Task CheckAllocationAsync(string source, int bytesPerTrip, Func<double, double> expected)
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
            Assert.Equal(expected((double)n), await task);
            return allocated;
        }

        await Measure(1_000d);
        long small = await Measure(100d);
        long large = await Measure(1_000d);
        // Only the general two-increment case needs one stored Number box per update.
        Assert.True(large <= small + 900 * bytesPerTrip + 4_096,
            $"Allocated {small} bytes for 100 iterations and {large} for 1,000.");
    }
}
