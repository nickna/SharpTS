using System.Reflection;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class PrivateResolvedAwaitTests
{
    private const string Function = """
        async function total(n: number): Promise<number> {
            const ready = Promise.resolve(7);
            let sum: number = 0;
            for (let i: number = 0; i < n; i++) sum = sum + await ready;
            return sum;
        }

        """;

    private static MethodInfo[] MoveNextCalls(string source)
    {
        var machine = Compile(source).GetTypes().Single(t => t.Name.StartsWith("<total>d__", StringComparison.Ordinal));
        return ReadInstructions(machine.GetMethod("MoveNext")!).Select(i => i.Operand).OfType<MethodInfo>().ToArray();
    }

    [Fact]
    public void PrivateConst_ReusesNumberAndQueuesOneJobPerIteration()
    {
        const string source = Function + """
            total(2).then(value => console.log(value));
            queueMicrotask(() => {
                console.log("a");
                queueMicrotask(() => {
                    console.log("b");
                    queueMicrotask(() => console.log("c"));
                });
            });
            console.log("start");
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var calls = MoveNextCalls(source);
        Assert.DoesNotContain(calls, m => m.Name == "AwaitValueToTask");
        Assert.Single(calls, m => m.Name == "AwaitUnsafeOnCompleted" &&
            m.GetGenericArguments()[0].Name == "$PromiseJobAwaiter");
        const string expected = "start\na\nb\n14\nc\n";
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Interpreted));
        Assert.Equal(expected, TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("let ready = Promise.resolve(7);")]
    [InlineData("const ready = Promise.resolve(7); const alias = ready;")]
    [InlineData("const ready = Promise.resolve(7); const read = () => ready;")]
    [InlineData("const ready = Promise.resolve(n);")]
    [InlineData("const ready = Promise.reject<number>('stop');")]
    public void MutableEscapedOrUnprovenSources_KeepNormalization(string declaration)
    {
        var source = Function.Replace("const ready = Promise.resolve(7);", declaration);
        Assert.Contains(MoveNextCalls(source), m => m.Name == "AwaitValueToTask");
    }

    [Theory, ModeData]
    public void EscapingThroughBound_ObservesLiveConstructorOnEachAwait(ExecutionMode mode)
    {
        string source = """
            let escaped: any;
            function expose(value: any): number { escaped = value; return 3; }
            """ + Function.Replace("i < n", "i < expose(ready)") + """
            const pending = total(3);
            const intrinsic = escaped.constructor;
            let reads = 0;
            Object.defineProperty(escaped, "constructor", {
                get() {
                    console.log("read", this === escaped);
                    if (++reads === 2) throw "stop";
                    return intrinsic;
                }
            });
            pending.then(value => console.log(value), error => console.log(error));
            """;
        if (mode == ExecutionMode.Compiled)
            Assert.Contains(MoveNextCalls(source), m => m.Name == "AwaitValueToTask");
        Assert.Equal("read true\nread true\nstop\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void ShadowedResolve_UsesThenableAgainOnEveryAwait()
    {
        string source = Function.Replace("total(n: number)", "total(n: number, Promise: any)") + """
            const replacement = {
                resolve(value: number): any {
                    console.log("resolve");
                    return { then(done: any) { console.log("then"); done(value + 1); } };
                }
            };
            total(2, replacement).then(value => console.log(value));
            """;
        Assert.Contains(MoveNextCalls(source), m => m.Name == "AwaitValueToTask");
        Assert.Equal("resolve\nthen\nthen\n16\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void MutatedResolve_PreservesRejection()
    {
        const string source = """
            (Promise as any).resolve = (value: number) => Promise.reject("stop");
            """ + Function + """
            total(2).then(value => console.log(value), error => console.log(error));
            """;
        Assert.Contains(MoveNextCalls(source), m => m.Name == "AwaitValueToTask");
        Assert.Equal("stop\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void PromiseInstanceConstructorAlias_CanReplaceTheProducer()
    {
        const string source = """
            const p: any = Promise.resolve(1);
            const ctor: any = p.constructor;
            ctor.resolve = (x: number) => x + 10;
            """ + Function + """
            total(2).then(value => console.log(value));
            """;
        Assert.Contains(MoveNextCalls(source), m => m.Name == "AwaitValueToTask");
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("34\n", TestHarness.RunCompiledStandalone(source));
    }
}
