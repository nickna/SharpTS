using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class PrivateNumericAwaitTests
{
    private const string Series = """
        async function series(n: number): Promise<number> {
            let chain: Promise<number> = Promise.resolve(7);
            for (let i: number = 0; i < n; i++)
                chain = chain.then((sum: number): number => sum + 1);
            return await chain;
        }

        """;

    private const string Consumer = """
        async function consume(fn: () => Promise<number>): Promise<number> {
            return await fn();
        }
        function start(n: number) {
            consume(() => series(n)).then(value => console.log(value));
        }

        """;

    [Fact]
    public async Task SerialCallsReuseOnePrivateAwaiterPerCaller()
    {
        const string source = Series + """
            async function consume(fn: () => Promise<number>, count: number): Promise<number> {
                let answer: number = 0;
                for (let i: number = 0; i < count; i++) answer = await fn();
                return answer;
            }
            async function start(count: number) {
                const n = 2;
                return await consume(() => series(n), count);
            }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var machine = assembly.GetTypes().Single(t => t.Name.StartsWith("<consume>d__", StringComparison.Ordinal));
        Assert.Contains(ReadInstructions(machine.GetMethod("MoveNext")!), i => i.Operand is
            { Name: "TryStart", DeclaringType.Name: "$PrivateNumericAwaiter" });
        var start = FindFunction(assembly, "start").CreateDelegate<Func<object, Task<object>>>();
        var drain = assembly.GetType("$Runtime")!.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();

        async Task<long> Measure(object count)
        {
            long minimum = long.MaxValue;
            for (int i = -4; i < 5; ++i)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                var task = start(count);
                drain();
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.True(task.IsCompletedSuccessfully);
                Assert.Equal(9d, await task);
                if (i >= 0) minimum = Math.Min(minimum, bytes);
            }
            return minimum;
        }

        long shortRun = await Measure(10d);
        long longRun = await Measure(110d);
        // A fresh double box per repeated result would cost 24 bytes on x64/ARM64.
        Assert.True(longRun - shortRun <= 100 * 16, $"Allocated {longRun - shortRun} B for 100 more awaits.");
    }

    [Fact]
    public void ConcurrentCallsKeepEachLinkAndBothAwaitJobsInFifoOrder()
    {
        // A marker follows each round of jobs. The zero-link chain still
        // suspends in series and then consume before its observer runs.
        const string source = Series + Consumer + """
            start(0);
            start(1);
            start(2);
            queueMicrotask(() => {
                console.log("A");
                queueMicrotask(() => {
                    console.log("B");
                    queueMicrotask(() => {
                        console.log("C");
                        queueMicrotask(() => {
                            console.log("D");
                            queueMicrotask(() => console.log("E"));
                        });
                    });
                });
            });
            console.log("start");
            """;
        Assert.Equal("start\nA\nB\n7\nC\n8\nD\n9\nE\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void RepeatedAwaitsResetTheIndexAndPreserveTheSpilledAccumulator()
    {
        string source = Series.Replace("sum + 1", "sum + i") + """
            async function consume(fn: () => Promise<number>): Promise<number> {
                let total: number = 0;
                for (let k: number = 0; k < 3; k++) total = total + await fn();
                return total;
            }
            function start(n: number) {
                consume(() => series(n)).then(value => console.log(value));
            }
            start(3);
            start(2);
            """;
        Assert.Equal("24\n30\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void AlreadyObservedPromiseKeepsTheCallersPlaceAmongReactions()
    {
        const string source = Series + """
            async function consume(fn: () => Promise<number>) {
                const result = await fn();
                console.log("middle", result);
            }
            function start(n: number) {
                const shared = series(n);
                shared.then(() => console.log("first"));
                consume(() => shared);
                shared.then(() => console.log("last"));
                shared.then(() => consume(() => series(n)));
            }
            start(1);
            """;
        Assert.Equal("first\nmiddle 8\nlast\nmiddle 8\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ReassignedCallbackIsReadAgainAtTheSameAwaitSite()
    {
        const string source = Series + """
            async function consume(fn: () => Promise<number>) {
                for (let k: number = 0; k < 2; k++) {
                    console.log(await fn());
                    fn = () => Promise.resolve(42);
                }
            }
            function start(n: number) { consume(() => series(n)); }
            start(2);
            """;
        Assert.Equal("9\n42\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void BlockLocalCallbackShadowsTheParameter()
    {
        const string source = Series + """
            async function consume(fn: () => Promise<number>) {
                console.log(await fn());
                {
                    const fn = () => Promise.resolve(99);
                    console.log(await fn());
                }
                console.log(await fn());
            }
            function start(n: number) { consume(() => series(n)); }
            start(1);
            """;
        Assert.Equal("8\n99\n8\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void CapturedBoundIsReadAtEachCallBeforeJobsRun()
    {
        const string source = Series + Consumer + """
            function run() {
                let n: number = 0;
                const fn = () => series(n);
                consume(fn).then(value => console.log(value));
                n = 2;
                consume(fn).then(value => console.log(value));
                n = 10;
            }
            run();
            """;
        Assert.Equal("7\n9\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void CapturedBoundUsesTheSharedStorageOfAnAsyncParent()
    {
        const string source = Series + Consumer + """
            async function run() {
                let n = 0;
                const call = () => series(n);
                n = 2;
                console.log(await consume(call));
            }
            run();
            """;
        Assert.Equal("9\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void NonNumericBoundIsCoercedOnEveryComparisonBeforeSuspension()
    {
        const string source = Series + Consumer + """
            let count: number = 0;
            const bound: any = {
                valueOf() {
                    console.log("bound");
                    return ++count === 1 ? 2 : 0;
                }
            };
            start(bound);
            console.log("after");
            """;
        Assert.Equal("bound\nbound\nafter\n8\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SynchronousThrowAndRejectedPromiseReachTheCallerOnDifferentTurns()
    {
        const string source = Series + Consumer + """
            function fail(): Promise<number> { throw "sync"; }
            consume(fail).catch(error => console.log(error));
            consume(() => Promise.reject<number>("async")).catch(error => console.log(error));
            start(0);
            queueMicrotask(() => console.log("marker"));
            console.log("start");
            """;
        Assert.Equal("start\nsync\nmarker\nasync\n7\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ReplacedResolveRemainsObservableEvenAtZeroLinks()
    {
        const string source = Series + Consumer + """
            (Promise as any).resolve = (value: number) => {
                console.log("resolve", value);
                return Promise.reject("replaced");
            };
            function run(n: number) {
                consume(() => series(n)).catch(error => console.log(error));
            }
            run(0);
            console.log("after");
            """;
        Assert.Equal("resolve 7\nafter\nreplaced\n", TestHarness.RunCompiledStandalone(source));
    }
}
