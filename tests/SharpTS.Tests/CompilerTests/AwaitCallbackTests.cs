using System.Reflection;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class AwaitCallbackTests
{
    private const string Batch = """
        async function batch(fn: () => Promise<number>, n: number) {
            let sum = 0;
            for (let i = 0; i < n; i++) sum = sum + await fn();
            return sum;
        }

        """;

    [Fact]
    public void RepeatedCallbacksKeepTheActualTaskAndEveryFifoTurn()
    {
        const string source = Batch + """
            const one = Promise.resolve(1);
            const two = Promise.resolve(2);
            let calls = 0;
            let turns = 0;
            function read() {
                if (turns !== calls) throw "missed a turn";
                calls++;
                queueMicrotask(() => { turns++; });
                return calls <= 20 ? one : two;
            }
            async function run() {
                const a = batch(read, 32);
                const b = batch(() => one, 32);
                console.log(a !== b, one !== a, Promise.resolve(one) === one, calls);
                console.log(await a, await b, calls, turns);
            }
            run();
            """;
        var machine = Compile(source).GetTypes().Single(t => t.Name.StartsWith("<batch>d__", StringComparison.Ordinal));
        Assert.Contains(machine.GetFields(BindingFlags.Instance | BindingFlags.NonPublic),
            f => f.FieldType == typeof(Func<object>));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true true true 1\n44 32 32 32\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void PrivateNumericForwarderUsesTheProvenArithmeticCore()
    {
        const string source = Batch + """
            async function result(n: number) { return n - 1; }
            function start(n: number) { return batch(() => result(n), 32); }
            const a = start(100);
            const b = start(2);
            console.log(a !== b);
            a.then(console.log);
            b.then(console.log);
            """;
        var assembly = Compile(source);
        Assert.Contains(assembly.GetTypes(), t => t.GetInterfaces().Any(i => i.Name == "$INumericAwaitSource"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true\n3168\n32\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SharedPromiseChecksItsConstructorOnEveryAwait()
    {
        const string source = Batch + """
            const ready = Promise.resolve(1);
            let calls = 0;
            let reads = 0;
            Object.defineProperty(ready, "constructor", {
                get() {
                    if (++reads === 24) throw "stop";
                    return Promise;
                }
            });
            function read() { ++calls; return ready; }
            batch(read, 32).catch(e => console.log(e, calls, reads));
            """;
        Assert.Equal("stop 24 24\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void StrictCallbacksAndBoundReceiversUseTheirOriginalThis()
    {
        const string source = "\"use strict\";\n" + Batch + """
            function read(this: any) {
                return Promise.resolve(this === undefined ? 1 : this.value);
            }
            async function run() {
                const obj = { value: 7, read };
                console.log(await batch(obj.read, 24), await batch(read.bind(obj), 24));
            }
            run();
            """;
        Assert.Equal("24 168\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void GenericCallbacksKeepTheirClosedInvocationTarget()
    {
        const string source = Batch + """
            const ready = Promise.resolve(3);
            function read<T>() { return ready; }
            async function fresh<T>() { return 3; }
            async function run() {
                console.log(await batch(read, 24), await batch(fresh, 32));
            }
            run();
            """;
        Assert.Equal("72 96\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void ReenteredLoopReadsTheCurrentSumAndCallback(ExecutionMode mode)
    {
        const string source = """
            const one = Promise.resolve(1);
            const two = Promise.resolve(2);
            async function run(fn: () => Promise<number>, n: number) {
                let sum: any = 0;
                for (let pass = 0; pass < 3; pass++) {
                    for (let i = 0; i < n; i++) sum += await fn();
                    console.log(sum);
                    fn = () => two;
                    sum = pass === 0 ? "x" : 10;
                }
            }
            run(() => one, 24);
            """;
        Assert.Equal("24\nx222222222222222222222222\n58\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CallbackChangesDuringSuspensionAndAbruptExitsRemainObservable(ExecutionMode mode)
    {
        const string source = Batch + """
            const ready = Promise.resolve(1);
            let calls = 0;
            function read() {
                calls++;
                if (calls === 20) return new Promise<number>(resolve => queueMicrotask(() => resolve(5)));
                if (calls === 21) throw "stop";
                return ready;
            }
            async function change(fn: () => Promise<number>, n: number) {
                let sum = 0;
                queueMicrotask(() => { fn = () => Promise.resolve(3); });
                for (let i = 0; i < n; i++) sum = sum + await fn();
                return sum;
            }
            async function run() {
                console.log(await batch(read, 20), calls);
                calls = 0;
                try { await batch(read, 25); } catch (e) { console.log(e, calls); }
                console.log(await change(() => ready, 25));
            }
            run();
            """;
        Assert.Equal("24 20\nstop 21\n73\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NumericForwarderPreservesFreshPublicPromisesAndLiveInput(ExecutionMode mode)
    {
        const string source = Batch + """
            async function result(n: number) { return n - 1; }
            async function run() {
                let n: any = 3;
                const fn = () => result(n);
                console.log(fn() !== fn());
                const pending = batch(fn, 3);
                queueMicrotask(() => { n = { valueOf() { console.log("convert"); return 8; } }; });
                console.log(await pending);
                n = 100;
                console.log(await batch(fn, 32));
            }
            run();
            """;
        Assert.Equal("true\nconvert\n11\n3168\n", TestHarness.Run(source, mode));
    }
}
