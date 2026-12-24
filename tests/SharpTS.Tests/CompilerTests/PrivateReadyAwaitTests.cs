using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class PrivateReadyAwaitTests
{
    private const string Ready = """
        async function total(n: number): Promise<number> {
            const ready = Promise.resolve(7);
            let sum: number = 3;
            for (let i: number = 0; i < n; i++) sum = sum + await ready;
            return sum;
        }

        """;

    private const string Consumer = """
        async function consume(fn: () => Promise<number>): Promise<number> {
            return await fn();
        }

        """;

    [Fact]
    public void ConcurrentCallsTakeOneTurnPerIterationAndOneCallerTurn()
    {
        // The identity and the zero-trip loop have no callee suspension.
        const string source = Ready + Consumer + """
            async function identity(value: number): Promise<number> { return value; }
            function start(n: number) {
                consume(() => total(n)).then(value => console.log(value));
            }
            function direct(n: number) {
                consume(() => identity(n)).then(value => console.log(value));
            }
            start(0);
            start(1);
            start(2);
            direct(6.5);
            queueMicrotask(() => {
                console.log("A");
                queueMicrotask(() => {
                    console.log("B");
                    queueMicrotask(() => {
                        console.log("C");
                        queueMicrotask(() => console.log("D"));
                    });
                });
            });
            console.log("start");
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("start\nA\n3\n6.5\nB\n10\nC\n17\nD\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SameAwaitSiteCanSwitchBetweenLoopsIdentityAndOrdinaryResults()
    {
        const string source = Ready + """
            async function identity(n: number): Promise<number> { return n; }
            async function series(n: number): Promise<number> {
                let chain: Promise<number> = Promise.resolve(10);
                for (let i = 0; i < n; i++) chain = chain.then((v: number) => v + 1);
                return await chain;
            }
            async function consume(fn: () => Promise<number>, n: number) {
                for (let i = 0; i < 5; i++) {
                    console.log(await fn());
                    if (i === 0) fn = () => series(n);
                    if (i === 1) fn = () => identity(n);
                    if (i === 2) fn = () => Promise.resolve(42);
                    if (i === 3) fn = () => total(n);
                }
            }
            function start(n: number) { consume(() => total(n), n); }
            start(2);
            """;
        Assert.Equal("17\n12\n2\n42\n17\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void RepeatedNumericResultsRespectSignedZeroNaNAndChangingValues()
    {
        const string source = """
            async function read(value: number): Promise<number> { return await value; }
            async function zero(value: number): Promise<number> { return await (0 * (value - 1)); }
            async function run() {
                console.log(1 / (await zero(2)));
                console.log(1 / (await zero(0)));
                console.log(1 / (await zero(0)));
                console.log(1 / (await zero(2)));
                console.log(await read(NaN));
                console.log(await read(13), await read(13), await read(17));
            }
            const task = run();
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var machine = Compile(source).GetTypes().Single(t => t.Name.StartsWith("<run>d__", StringComparison.Ordinal));
        var instructions = ReadInstructions(machine.GetMethod("MoveNext")!);
        Assert.Contains(instructions, i => i.Operand is { Name: "GetBoxedResult", DeclaringType.Name: "$PrivateNumericAwaiter" });
        Assert.Contains(instructions, i => i.Operand is { Name: "GetResult", DeclaringType.Name: "$PrivateNumericAwaiter" });
        Assert.Equal("Infinity\n-Infinity\n-Infinity\nInfinity\nNaN\n13 13 17\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void IdentityStillAdoptsThenablesPassedThroughAny()
    {
        const string source = Consumer + """
            async function identity(n: number): Promise<number> { return n; }
            function start(n: number) {
                consume(() => identity(n)).then(value => console.log(value));
            }
            const input: any = { then(resolve: any) { console.log("then"); resolve(8); } };
            start(input);
            console.log("start");
            """;
        Assert.Equal("start\nthen\n8\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SiblingLoopsRetestDynamicBoundsAndKeepSeparateCounters()
    {
        const string source = Ready + """
            async function consume(fn: () => Promise<number>, limit: number) {
                let sum = 0;
                for (let k = 0; k < limit; k++) sum = sum + await fn();
                console.log(sum);
                let count = 2;
                for (let k = 0; k < count; k++) sum = sum + await fn();
                console.log(sum);
                for (let k = 0; k < count; k++) console.log(k, await fn());
            }
            let calls = 0;
            const bound: any = { valueOf() { console.log("check"); return ++calls === 1 ? 2 : 0; } };
            function start(n: number) { consume(() => total(n), bound); }
            start(1);
            console.log("start");
            """;
        Assert.Equal("check\nstart\ncheck\n10\n30\n0 10\n1 10\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void DynamicBoundIsCoercedAgainOnlyAfterTheAwait()
    {
        const string source = Ready + Consumer + """
            let checks = 0;
            const bound: any = {
                valueOf() { console.log("bound"); return ++checks === 1 ? 2 : 0; }
            };
            function start(n: number) {
                consume(() => total(n)).then(value => console.log(value));
            }
            start(bound);
            console.log("after");
            """;
        Assert.Equal("bound\nafter\nbound\n10\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData(0d, 3d)]
    [InlineData(-1d, 3d)]
    [InlineData(double.NaN, 3d)]
    [InlineData(2.5d, 24d)]
    public async Task NumericBoundsRetainLessThanSemantics(double n, double expected)
    {
        var (start, drain, _) = CompileCaller(Ready);
        var result = start(n);
        Assert.False(result.IsCompleted);
        drain();
        Assert.True(result.IsCompletedSuccessfully);
        Assert.Equal(expected, await result);
    }

    [Fact]
    public async Task EachAdditionRoundsBeforeTheNextAwait()
    {
        var (start, drain, _) = CompileCaller(Ready.Replace("= 3;", "= 9007199254740992;").Replace("resolve(7)", "resolve(1)"));
        var result = start(2d);
        drain();
        Assert.True(result.IsCompletedSuccessfully);
        Assert.Equal(9_007_199_254_740_992d, await result);
    }

    [Fact]
    public async Task FinalLoopConditionStillObservesCancellationAfterSuspension()
    {
        var (start, drain, runtime) = CompileCaller(Ready);
        var cancelled = runtime.GetField("_cancelRequested")!;
        var result = start(1d);
        Assert.False(result.IsCompleted);
        cancelled.SetValue(null, true);
        try { drain(); }
        finally { cancelled.SetValue(null, false); }
        Assert.True(result.IsCompleted);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => result);
    }

    private static (Func<object, Task<object>> Start, Action Drain, Type Runtime) CompileCaller(string producer)
    {
        var assembly = Compile(producer + Consumer + """
            async function start(n: number): Promise<number> {
                return await consume(() => total(n));
            }
            """);
        var runtime = assembly.GetType("$Runtime")!;
        return (FindFunction(assembly, "start").CreateDelegate<Func<object, Task<object>>>(),
            runtime.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>(), runtime);
    }

    [Theory]
    [InlineData(false, 17d)]
    [InlineData(true, 4d)]
    public async Task SerialCallsReuseThePrivateAwaiter(bool inlineIndex, double expected)
    {
        var producer = inlineIndex
            ? Ready.Replace("const ready = Promise.resolve(7);", "").Replace("await ready", "await Promise.resolve(i)")
            : Ready;
        var assembly = Compile(producer + """
            async function consume(fn: () => Promise<number>, count: number): Promise<number> {
                let answer: number = 0;
                for (let i: number = 0; i < count; i++) answer = await fn();
                return answer;
            }
            async function start(count: number) {
                const n = 2;
                return await consume(() => total(n), count);
            }
            """);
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
                var result = start(count);
                drain();
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.True(result.IsCompletedSuccessfully);
                Assert.Equal(expected, await result);
                if (i >= 0) minimum = Math.Min(minimum, bytes);
            }
            return minimum;
        }

        long shortRun = await Measure(10d);
        long longRun = await Measure(110d);
        // A fresh double box per repeated result would cost 24 bytes on x64/ARM64.
        Assert.True(longRun - shortRun <= 100 * 16, $"Allocated {longRun - shortRun} B for 100 more awaits.");
    }
}
