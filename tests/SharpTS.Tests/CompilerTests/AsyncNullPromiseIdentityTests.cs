using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class AsyncNullPromiseIdentityTests
{
    [Fact]
    public void StrictComparisonCanDiscardOnlyUnobservableFreshIdentities()
    {
        const string source = """
            function compare(saved: any) {
                console.log(empty() !== empty(), empty() === saved, saved !== empty());
                console.log(side() === empty(), empty() !== side());
                try { console.log(empty() === fail()); } catch { console.log("caught"); }
            }
            async function empty() { return null; }
            async function side() { console.log("called"); return null; }
            function fail(): any { throw new Error("stop"); }
            const first = empty();
            const saved = [first, empty(), first];
            compare(first);
            console.log(saved[0] === saved[1], saved[0] === saved[2]);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var empty = FindFunction(assembly, "empty");
        var compare = FindFunction(assembly, "compare");
        Assert.DoesNotContain(ReadInstructions(compare), i => i.Operand?.Name == empty.Name);
        Assert.Equal("true false true\ncalled\ncalled\nfalse true\ncaught\nfalse true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void ReassignedFunctionCanReturnTheSamePromise(ExecutionMode mode)
    {
        const string source = """
            async function empty() { return null; }
            const original = empty();
            function check() { console.log(empty() === empty(), empty() === original); }
            check();
            empty = () => original;
            check();
            """;
        Assert.Equal("false false\ntrue true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ComparisonsRespectAliasesDefaultsAndShadowedFunctions(ExecutionMode mode)
    {
        const string source = """
            async function empty() { return null; }
            const saved = empty();
            function check(empty: () => Promise<any>) {
                console.log(empty() === saved, empty() !== empty());
            }
            function mark() { console.log("default"); return 1; }
            async function other(value = mark()) { return null; }
            check(() => saved);
            console.log(other() === other(), other(mark()) !== empty());
            """;
        Assert.Equal("true false\ndefault\ndefault\ndefault\nfalse true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ConditionalNullAwaitsInterleaveWithAlreadyQueuedReactions(ExecutionMode mode)
    {
        const string source = """
            async function empty() { return null; }
            async function count(n: number): Promise<number> {
                let hits = 0;
                for (let i = 0; i < n; i++) {
                    if (null === (await empty())) hits++;
                }
                return hits;
            }
            count(2).then(n => console.log("hits", n));
            empty().then(() => console.log("one")).then(() => console.log("two")).then(() => console.log("three"));
            console.log("sync");
            """;
        Assert.Equal("sync\none\ntwo\nhits 2\nthree\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void DirectNullAwaitsKeepEachFifoTurnAndOnlyElidePrivateCalls()
    {
        const string source = """
            async function read() {
                console.log("first", (await empty()) === null);
                console.log("second", (await empty()) === null);
            }
            async function empty() { return null; }
            const a = empty();
            const b = empty();
            const task = read();
            queueMicrotask(() => console.log("marker"));
            console.log("sync", a === b);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var empty = FindFunction(assembly, "empty");
        var machine = assembly.GetTypes().Single(t => t.Name.StartsWith("<read>d__", StringComparison.Ordinal));
        Assert.DoesNotContain(ReadInstructions(machine.GetMethod("MoveNext")!), i => i.Operand?.Name == empty.Name);
        Assert.Equal("sync false\nfirst true\nmarker\nsecond true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void NullAwaitHonorsShadowingArgumentEffectsAndParameterDefaults()
    {
        const string source = """
            async function empty() { return null; }
            function mark() { console.log("effect"); return 1; }
            async function withDefault(n: number = mark()) { return null; }
            async function read(empty: () => Promise<number>) {
                console.log(await empty());
                console.log((await withDefault()) === null);
                console.log((await withDefault(mark())) === null);
            }
            const task = read(async () => 7);
            """;
        Assert.Equal("7\neffect\ntrue\neffect\ntrue\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void NullResultsHaveIndependentPromisesAndOwnProperties(ExecutionMode mode)
    {
        const string source = """
            async function f() { return null; }
            const g = async () => null;
            class C { async read() { return null; } }
            const c = new C();
            const first: any = f();
            const second: any = g();
            const third: any = c.read();
            console.log(first === f(), second === g(), third === c.read());
            console.log(first === second, first === third, second === third);
            Object.defineProperty(first, "tag", { value: 7 });
            console.log(first.tag, second.tag, third.tag);
            first.then((x: any) => console.log(x === null));
            second.then((x: any) => console.log(x === null));
            third.then((x: any) => console.log(x === null));
            console.log("sync");
            """;
        Assert.Equal("false false false\nfalse false false\n7 undefined undefined\nsync\ntrue\ntrue\ntrue\n",
            TestHarness.Run(source, mode));
    }

    [Fact]
    public async Task NullCompletionKeepsSynchronousAndSuspendedTaskSemantics()
    {
        const string source = """
            async function empty() { return null; }
            async function read(value: any, delay: boolean) {
                if (delay) await 0;
                return value;
            }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var empty = FindFunction(assembly, "empty").CreateDelegate<Func<Task<object?>>>();
        var fresh = empty();
        Assert.NotSame(fresh, empty());
        Assert.True(fresh.IsCompletedSuccessfully);
        Assert.Null(await fresh);
        var read = FindFunction(assembly, "read").CreateDelegate<Func<object?, object, Task<object?>>>();
        var drain = assembly.GetType("$Runtime")!.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();
        var first = read(null, false);
        var second = read(null, false);
        var delayed = read(null, true);
        Assert.NotSame(first, second);
        Assert.True(first.IsCompletedSuccessfully);
        Assert.True(second.IsCompletedSuccessfully);
        Assert.False(delayed.IsCompleted);
        drain();
        Assert.True(delayed.IsCompletedSuccessfully);
        Assert.Null(await first);
        Assert.Null(await second);
        Assert.Null(await delayed);
    }
}
