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

    private static Type Machine(string source) =>
        Compile(source).GetTypes().Single(t => t.Name.StartsWith("<total>d__", StringComparison.Ordinal));

    private static MethodInfo[] MoveNextCalls(Type machine) =>
        ReadInstructions(machine.GetMethod("MoveNext")!).Select(i => i.Operand).OfType<MethodInfo>().ToArray();

    private static MethodInfo[] MoveNextCalls(string source) => MoveNextCalls(Machine(source));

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
        var machine = Machine(source);
        Assert.Null(machine.GetField("ready", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        var calls = MoveNextCalls(machine);
        Assert.DoesNotContain(calls, m => m.Name is "AwaitValueToTask" or "FromResult" or "PromiseResolve");
        Assert.Single(calls, m => m.Name == "AwaitUnsafeOnCompleted" &&
            m.GetGenericArguments()[0].Name == "$PromiseJobAwaiter");
        const string expected = "start\na\nb\n14\nc\n";
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Interpreted));
        Assert.Equal(expected, TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public async Task PrivateConst_AllocatesNoMoreThanInlineLiteralBeforeDrain()
    {
        string inline = Function.Replace("total(", "inline(")
            .Replace("const ready = Promise.resolve(7);", "")
            .Replace("await ready", "await Promise.resolve(7)");
        var assembly = Compile(Function + inline);
        var drain = assembly.GetType("$Runtime")!.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();
        object count = 10d;

        async Task<long> Measure(string name)
        {
            var run = FindFunction(assembly, name).CreateDelegate<Func<object, Task<object>>>();
            long minimum = long.MaxValue;
            for (int i = 0; i < 9; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                var task = run(count);
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.False(task.IsCompleted);
                drain();
                Assert.True(task.IsCompletedSuccessfully);
                Assert.Equal(70d, await task);
                if (i >= 4) minimum = Math.Min(minimum, bytes);
            }
            return minimum;
        }

        long control = await Measure("inline");
        long actual = await Measure("total");
        Assert.True(actual <= control, $"Private initializer allocated {actual} B versus {control} B inline.");
    }

    [Theory, ModeData]
    public void ZeroTrips_StillCallsReplacedResolveOnce(ExecutionMode mode)
    {
        const string source = """
            (Promise as any).resolve = (x: number) => { console.log("resolve", x); return x; };
            """ + Function + """
            total(0).then(value => console.log(value));
            console.log("after");
            """;
        Assert.Equal("resolve 7\nafter\n0\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void DirectEval_KeepsInitializerAndHoistedPromise()
    {
        string source = Function.Replace("return sum;", "console.log(eval('1 + 2')); return sum;")
            + "total(2).then(value => console.log(value));";
        var machine = Machine(source);
        Assert.NotNull(machine.GetField("ready", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
        Assert.Contains(MoveNextCalls(machine), m => m.Name == "AwaitValueToTask");
        Assert.Equal("3\n14\n", TestHarness.RunCompiled(source));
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

    [Theory]
    [InlineData("Promise", "resolve")]
    [InlineData("Reflect", "has")]
    public void ComputedReceiverKey_CanExposeTheConstructor(string receiver, string member)
    {
        string source = $$"""
            function alter(p: any) {
                p.resolve = (x: number) => { console.log("replaced"); return x + 10; };
            }
            const ignored = (globalThis as any)[(alter(Promise), "{{receiver}}")].{{member}};
            """ + Function + """
            total(0).then(value => console.log(value));
            total(2).then(value => console.log(value));
            """;
        Assert.Contains(MoveNextCalls(source), m => m.Name == "AwaitValueToTask");
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("replaced\nreplaced\n0\n34\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("p.constructor")]
    [InlineData("Reflect.get(p, 'constructor')")]
    [InlineData("(Reflect as any)['g' + 'et'](p, 'constructor')")]
    [InlineData("(globalThis as any)['Prom' + 'ise']")]
    [InlineData("(globalThis as any)['Ref' + 'lect'].get(p, 'constructor')")]
    [InlineData("Object.getOwnPropertyDescriptor(Object.getPrototypeOf(p), 'constructor')!.value")]
    [InlineData("Object.getOwnPropertyDescriptor(globalThis, 'Promise')!.value")]
    public void PromiseInstanceConstructorAlias_CanReplaceTheProducer(string getConstructor)
    {
        string source = $$"""
            const p: any = Promise.resolve(1);
            const ctor: any = {{getConstructor}};
            ctor.resolve = (x: number) => { console.log("replaced"); return x + 10; };
            """ + Function + """
            total(2).then(value => console.log(value));
            """;
        Assert.Contains(MoveNextCalls(source), m => m.Name == "AwaitValueToTask");
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("replaced\n34\n", TestHarness.RunCompiledStandalone(source));
    }
}
