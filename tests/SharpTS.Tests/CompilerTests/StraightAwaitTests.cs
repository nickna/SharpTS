using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class StraightAwaitTests
{
    private const string Consumer = """
        async function consume(fn: () => Promise<number>): Promise<number> {
            return await fn();
        }

        """;

    private const string Forward = Consumer + """
        async function read(n: number): Promise<number> { return await n; }
        function start(n: any) { return consume(() => read(n)); }

        """;

    [Fact]
    public void DirectAwaitEvaluatesItsArgumentOnceAndFallsBackForThenables()
    {
        const string source = """
            let count = 0;
            function next(value: any) { count++; return value; }
            async function run(n: number) {
                const a = await twice(next(n));
                const b = await twice(next({ then(resolve: any) { console.log("then"); resolve(10); } }));
                console.log(a, b, count);
            }
            async function twice(n: number): Promise<number> {
                const value = await n;
                return await (value + 1);
            }
            const running = run(2);
            queueMicrotask(() => console.log(count));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var machine = Compile(source).GetTypes().Single(t => t.Name.StartsWith("<run>d__", StringComparison.Ordinal));
        Assert.Contains(ReadInstructions(machine.GetMethod("MoveNext")!), i =>
            i.Operand?.Name.EndsWith("__PrepareAwait", StringComparison.Ordinal) == true);
        Assert.Equal("1\nthen\n3 11 2\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void DirectAwaitRespectsShadowedCalleesAndObservableArithmetic()
    {
        const string source = """
            async function read(n: number): Promise<number> { return await n; }
            async function increment(n: number): Promise<number> { return (await n) + 1; }
            async function run(read: (n: number) => Promise<number>) {
                console.log(await read(5));
                const input: any = { valueOf() { console.log("coerce"); return 10; } };
                console.log(await increment(input));
                try {
                    const rejected: any = Promise.reject("caught");
                    await increment(rejected);
                } catch (e) { console.log(e); }
            }
            const running = run(increment);
            console.log("start");
            """;
        Assert.Equal("start\n6\ncoerce\n11\ncaught\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void EachExplicitAwaitAndTheCallerKeepTheirOwnFifoTurn()
    {
        const string source = Forward + """
            async function twice(n: number): Promise<number> {
                const x = await Promise.resolve(n);
                return await x;
            }
            async function sum(n: number): Promise<number> {
                let total = 0;
                for (let i = 0; i < n; i++) total = total + await i;
                return total;
            }
            async function literal(n: number): Promise<number> {
                let total = 0;
                for (let i = 0; i < n; i++) total = total + await 7;
                return total;
            }
            function run(n: number) {
                start(n).then(x => console.log("one", x));
                consume(() => twice(n)).then(x => console.log("two", x));
                consume(() => sum(n)).then(x => console.log("sum", x));
                consume(() => literal(n)).then(x => console.log("literal", x));
            }
            run(3);
            let turn = 0;
            function tick() {
                console.log(++turn);
                if (turn < 5) queueMicrotask(tick);
            }
            queueMicrotask(tick);
            console.log("start");
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("start\n1\n2\none 3\n3\ntwo 3\n4\nsum 3\nliteral 21\n5\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void OneAwaitSiteCanSwitchBetweenNumbersTasksAndOrdinaryCallbacks()
    {
        const string source = """
            async function read(n: number): Promise<number> { return await n; }
            async function consume(fn: () => Promise<number>, next: () => Promise<number>) {
                const first = fn;
                for (let k = 0; k < 4; k++) {
                    console.log(await fn());
                    if (k === 0) fn = next;
                    if (k === 1) fn = () => Promise.resolve(42);
                    if (k === 2) fn = first;
                }
            }
            function start(n: number, p: any) { consume(() => read(n), () => read(p)); }
            start(7, Promise.resolve(11));
            """;
        Assert.Equal("7\n11\n42\n7\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void PendingRejectedAndThenableInputsRetainResolutionOrder()
    {
        const string source = Forward + """
            const p = new Promise<number>(resolve => queueMicrotask(() => resolve(5)));
            p.then(() => console.log("first"));
            start(p).then(x => console.log("pending", x));
            p.then(() => console.log("last"));
            start(Promise.reject("stop")).catch(error => console.log(error));
            start({ then(resolve: any) { console.log("then"); resolve(8); } })
                .then(x => console.log("adopted", x));
            queueMicrotask(() => console.log("marker"));
            console.log("start");
            """;
        Assert.Equal("start\nthen\nmarker\nfirst\nlast\nstop\npending 5\nadopted 8\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void RepeatedAwaitReadsTheLiveConstructorAfterSuspension()
    {
        const string source = Forward + """
            async function twice(p: Promise<number>): Promise<number> {
                const x = await p;
                const y = await p;
                return x + y;
            }
            function run(p: Promise<number>) { return consume(() => twice(p)); }
            const shared: any = Promise.resolve(3);
            run(shared).catch(error => console.log("second", error));
            Object.defineProperty(shared, "constructor", {
                get() { console.log("get"); throw "poison"; }
            });
            start(shared).catch(error => console.log("first", error));
            console.log("after");
            """;
        Assert.Equal("get\nafter\nget\nfirst poison\nsecond poison\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void NumericResultsPreserveNegativeZeroAndRoundEachAddition()
    {
        const string source = Consumer + """
            async function twice(n: number): Promise<number> {
                let value = n;
                value = await Promise.resolve(value);
                value = await value;
                return value;
            }
            async function add(n: number): Promise<number> {
                let value = await n;
                value = value + await 1;
                return value + await 1;
            }
            function run(n: number, big: number) {
                consume(() => twice(n)).then(x => console.log(Object.is(x, -0)));
                consume(() => add(big)).then(x => console.log(x === big));
            }
            run(-0, 9007199254740992);
            """;
        Assert.Equal("true\ntrue\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void FulfilledInputWithNonNumericValueKeepsDynamicAddition()
    {
        const string source = Consumer + """
            async function add(p: Promise<number>): Promise<number> {
                const x = await p;
                return x + 1;
            }
            function run(p: any) { consume(() => add(p)).then(x => console.log(x)); }
            run(Promise.resolve({ valueOf() { console.log("coerce"); return 7; } }));
            console.log("start");
            """;
        Assert.Equal("start\ncoerce\n8\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void PublicCallsHaveIndependentPromisesAndUnsafeBodiesStillRun()
    {
        const string source = Forward + """
            async function update(n: number): Promise<number> {
                const x = await n;
                console.log("side effect", x);
                return x + 1;
            }
            function run(n: number) {
                const a = read(n);
                const b = read(n);
                console.log(a === b);
                consume(() => update(n)).then(x => console.log("result", x));
                a.then(x => console.log("a", x));
                b.then(x => console.log("b", x));
            }
            run(3);
            """;
        Assert.Equal("false\nside effect 3\na 3\nb 3\nresult 4\n", TestHarness.RunCompiledStandalone(source));
    }
}
