using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class AsyncNullPromiseIdentityTests
{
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
            async function read(value: any, delay: boolean) {
                if (delay) await 0;
                return value;
            }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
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
