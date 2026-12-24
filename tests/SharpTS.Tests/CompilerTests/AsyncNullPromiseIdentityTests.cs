using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class AsyncNullPromiseIdentityTests
{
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
