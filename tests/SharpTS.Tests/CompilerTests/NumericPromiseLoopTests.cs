using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class NumericPromiseLoopTests
{
    private const string Literal = """
        async function run(n: number): Promise<number> {
            let chain: Promise<number> = Promise.resolve(3.25);
            for (let i: number = 0; i < n; i++) {
                chain = chain.then((sum: number): number => sum + 2.5);
            }
            return await chain;
        }
        """;

    private static string Source(bool capture) => capture
        ? Literal.Replace("3.25", "6.5").Replace("sum + 2.5", "sum + i")
        : Literal;

    private static bool UsesNumericLoop(MethodInfo method) =>
        ReadInstructions(method).Any(i => i.Operand is MethodBase
            { DeclaringType.Name: "$NumericPromiseLoop", Name: "Start" });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryLinkAndTheFinalAwaitTakeSeparateFifoTurns(bool capture)
    {
        string source = Source(capture);
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var method = FindFunction(assembly, "run");
        Assert.True(UsesNumericLoop(method));
        var run = method.CreateDelegate<Func<object, Task<object>>>();
        var runtime = assembly.GetType("$Runtime")!;
        var queue = runtime.GetMethod("QueuePromiseJob")!.CreateDelegate<Action<Action>>();
        var drain = runtime.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();

        foreach (var (bound, links) in new[] { (0d, 0), (-1d, 0), (double.NaN, 0), (1d, 1), (2.5d, 3) })
        {
            var first = run(bound);
            var second = run(bound);
            Assert.NotSame(first, second);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);

            // Queue one observer behind both reactions in each round. Keep
            // assertions outside the queue because it catches callback errors.
            List<(bool, bool)> observed = [];
            void Observe()
            {
                observed.Add((first.IsCompleted, second.IsCompleted));
                if (observed.Count <= links) queue(Observe);
            }
            queue(Observe);
            drain();
            Assert.Equal(Enumerable.Repeat((false, false), links).Append((true, true)), observed);
            double expected = capture ? 6.5 + links * (links - 1) / 2 : 3.25 + 2.5 * links;
            Assert.Equal(expected, await first);
            Assert.Equal(expected, await second);
        }
    }

    [Fact]
    public async Task PublicTaskCannotBeExtendedOrImpersonatedBySharingItsState()
    {
        var assembly = Compile(Literal);
        var run = FindFunction(assembly, "run").CreateDelegate<Func<object, Task<object>>>();
        var runtime = assembly.GetType("$Runtime")!;
        var fulfillmentOnly = runtime.GetMethod("IsFulfillmentOnly", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<Task<object>, bool>>();
        var append = runtime.GetMethod("TryPromiseThenAddNumber")!.CreateDelegate<Func<Task<object>, double, Task<object>?>>();
        var result = run(2d);
        Assert.True(fulfillmentOnly(result));
        Assert.False(fulfillmentOnly(new TaskCompletionSource<object>(result.AsyncState).Task));
        Assert.Null(append(result, 1));
        runtime.GetMethod("ProcessMicrotasks")!.Invoke(null, null);
        Assert.True(result.IsCompletedSuccessfully);
        Assert.Equal(8.25d, await result);
    }

    [Fact]
    public async Task LiteralAdditionRoundsAfterEachReaction()
    {
        var assembly = Compile(Literal.Replace("3.25", "9007199254740992").Replace("2.5", "1"));
        var method = FindFunction(assembly, "run");
        Assert.True(UsesNumericLoop(method));
        var run = method.CreateDelegate<Func<object, Task<object>>>();
        var drain = assembly.GetType("$Runtime")!.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();
        var result = run(2d);
        drain();
        Assert.True(result.IsCompletedSuccessfully);
        Assert.Equal(9_007_199_254_740_992d, await result);
    }

    [Theory]
    [InlineData(false, 28.25, 2503.25)]
    [InlineData(true, 51.5, 499506.5)]
    public async Task AllocationIncludingDrainDoesNotGrowWithLinkCount(bool capture, double shortSum, double longSum)
    {
        var assembly = Compile(Source(capture));
        var run = FindFunction(assembly, "run").CreateDelegate<Func<object, Task<object>>>();
        var drain = assembly.GetType("$Runtime")!.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();
        object small = 10d, large = 1_000d;

        async Task<long> Measure(object n, double expected)
        {
            long[] samples = new long[5];
            for (int i = -4; i < samples.Length; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                var task = run(n);
                drain();
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.True(task.IsCompletedSuccessfully);
                Assert.Equal(expected, await task);
                if (i >= 0) samples[i] = bytes;
            }
            Array.Sort(samples);
            return samples[2];
        }

        long shortBytes = await Measure(small, shortSum);
        long longBytes = await Measure(large, longSum);
        Assert.True(longBytes <= shortBytes + 128, $"Allocated {shortBytes} B for 10 links and {longBytes} B for 1,000.");
    }

    [Fact]
    public async Task CancellationUsesAsyncFailureAndNonNumberBoundsUseNormalComparison()
    {
        var assembly = Compile(Literal);
        var method = FindFunction(assembly, "run");
        Assert.True(UsesNumericLoop(method));
        Assert.Contains(ReadInstructions(method), i => i.OpCode == OpCodes.Volatile);
        var run = method.CreateDelegate<Func<object, Task<object>>>();
        var runtime = assembly.GetType("$Runtime")!;
        var cancelled = runtime.GetField("_cancelRequested")!;
        var drain = runtime.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();
        cancelled.SetValue(null, true);
        Task<object> interrupted;
        try { interrupted = run(10d); }
        finally { cancelled.SetValue(null, false); }
        Assert.True(interrupted.IsCompleted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => interrupted);

        var result = run("2.5");
        Assert.False(result.IsCompleted);
        drain();
        Assert.True(result.IsCompletedSuccessfully);
        Assert.Equal(10.75d, await result);
    }

    [Theory]
    [InlineData("resolve(3.25)", "resolve(n)")]
    [InlineData("i < n", "i <= n")]
    [InlineData("i: number = 0", "i: number = 1")]
    [InlineData("sum + 2.5", "sum + sum")]
    [InlineData("sum + 2.5", "sum + (i * 2)")]
    [InlineData("return await chain", "return chain")]
    [InlineData("for (", "const escaped = chain; for (")]
    [InlineData("async function", "(Promise as any).resolve = (x: number) => x; async function")]
    public void UnsupportedChainsRetainTheOrdinaryEntry(string original, string replacement)
    {
        var assembly = Compile(Literal.Replace(original, replacement));
        Assert.False(UsesNumericLoop(FindFunction(assembly, "run")));
    }
}
