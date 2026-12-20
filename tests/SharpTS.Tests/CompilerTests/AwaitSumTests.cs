using System.Reflection;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using SharpTS.Tests.SharedTests;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class AwaitSumTests
{
    [Theory]
    [InlineData("Promise.resolve(i)")]
    [InlineData("identity(i)")]
    [InlineData("Promise.resolve(0.5)")]
    public void TwoFulfilledAwaits_TakeTwoFifoJobs(string producer)
    {
        string source = $$"""
            async function identity(value: number): Promise<number> { return value; }
            async function total(n: number): Promise<number> {
                let sum = 0;
                for (let i = 0; i < n; i++) sum = sum + await {{producer}};
                return sum;
            }
            const result = total(2).then((value) => console.log(value));
            queueMicrotask(() => {
                console.log("a");
                queueMicrotask(() => {
                    console.log("b");
                    queueMicrotask(() => console.log("c"));
                });
            });
            console.log("start");
            """;
        const string expected = "start\na\nb\n1\nc\n";
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Interpreted));
        Assert.Equal(expected, TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ComputedConstructorCanReplaceAnIdentityBeforeTheLoop()
    {
        const string source = """
            class C {}
            async function identity(x: number): Promise<number> { return x; }
            async function plus(x: number): Promise<number> { return x + 5; }
            async function total(n: number): Promise<number> {
                let sum = 0;
                for (let i = 0; i < n; i++) sum = sum + await identity(i);
                return sum;
            }
            new ((identity = plus), C)();
            total(2).then((value) => console.log(value));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("11\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("Promise.resolve(i)")]
    [InlineData("identity(i)")]
    public void PrivateSum_UsesDoubleAcrossSuspension(string expression)
    {
        string source = $$"""
            async function identity(x: number): Promise<number> { return x; }
            async function total(n: number): Promise<number> {
                let sum: number = 3;
                for (let i: number = 0; i < n; i++) {
                    sum = sum + await {{expression}};
                }
                return sum;
            }
            async function run(): Promise<void> {
                console.log(await total(0));
                console.log(await total(1000));
            }
            run();
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var machine = FindNumericSumStateMachine(source);
        Assert.NotNull(machine);
        Assert.DoesNotContain(machine.GetFields(InstanceFields),
            field => field.Name.StartsWith("<>s__spill", StringComparison.Ordinal));
        Assert.Equal("3\n499503\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void ThenableAndPendingPromise_CoerceOnceInOrderAndStayGeneric(ExecutionMode mode)
    {
        const string source = """
            function get(i: number): any {
                console.log("get" + i);
                if (i === 0) return new Promise<number>(resolve => queueMicrotask(() => resolve(2)));
                if (i === 1) return { then: (resolve: any) => {
                    console.log("then");
                    resolve({ valueOf: () => { console.log("convert"); return "x"; } });
                }};
                return Promise.resolve(4);
            }
            async function total(): Promise<any> {
                let sum: any = 1;
                for (let i = 0; i < 3; i++) sum = sum + await get(i);
                return sum;
            }
            total().then((s: any) => console.log(s));
            queueMicrotask(() => console.log("queued"));
            """;
        if (mode == ExecutionMode.Compiled) Assert.NotNull(FindNumericSumStateMachine(source));
        Assert.Equal("get0\nqueued\nget1\nthen\nconvert\nget2\n3x4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FulfilledAwaits_InterleaveIndependentAccumulators(ExecutionMode mode)
    {
        const string source = """
            function next(id: number, i: number): Promise<number> {
                console.log(id, i);
                return Promise.resolve(id + i);
            }
            async function total(id: number): Promise<number> {
                let sum = 0;
                for (let i = 0; i < 2; i++) sum = sum + await next(id, i);
                return sum;
            }
            total(1).then((s: number) => console.log(s));
            total(5).then((s: number) => console.log(s));
            queueMicrotask(() => console.log("queued"));
            """;
        Assert.Equal("1 0\n5 0\n1 1\n5 1\nqueued\n3\n11\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Rejection_StopsTheLoopAndRunsCallerCleanup(ExecutionMode mode)
    {
        const string source = """
            function get(i: number): any {
                console.log(i);
                if (i === 1) return Promise.reject("stop");
                return Promise.resolve(2);
            }
            async function total(): Promise<number> {
                let sum = 0;
                for (let i = 0; i < 3; i++) sum = sum + await get(i);
                return sum;
            }
            async function run(): Promise<void> {
                try { await total(); }
                catch (err) { console.log(err); }
                finally { console.log("cleanup"); }
            }
            run();
            """;
        if (mode == ExecutionMode.Compiled) Assert.NotNull(FindNumericSumStateMachine(source));
        Assert.Equal("0\n1\nstop\ncleanup\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void ThrowingCoercion_RejectsWithoutRepeatingAwait()
    {
        const string source = """
            function next(i: number): any {
                console.log(i);
                if (i === 0) return 3;
                return { valueOf: () => { console.log("convert"); throw "stop"; } };
            }
            async function total(): Promise<any> {
                let sum: any = 0;
                for (let i = 0; i < 3; i++) sum = sum + await next(i);
                return sum;
            }
            total().catch((e: any) => console.log(e));
            """;
        Assert.NotNull(FindNumericSumStateMachine(source));
        Assert.Equal("0\n1\nconvert\nstop\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void FinallyObservesPartialSumOnRejection()
    {
        const string source = """
            function next(i: number): any {
                if (i === 1) return Promise.reject("stop");
                return 3;
            }
            async function total(): Promise<number> {
                let sum = 1;
                try {
                    for (let i = 0; i < 3; i++) sum = sum + await next(i);
                } finally { console.log(sum); }
                return sum;
            }
            total().catch((e: any) => console.log(e));
            """;
        Assert.Null(FindNumericSumStateMachine(source));
        Assert.Equal("4\nstop\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void CapturedSum_PreservesPreAwaitValueAndObservableWrites()
    {
        const string source = """
            async function total(): Promise<number> {
                function next(): Promise<number> {
                    console.log(sum);
                    sum = 100;
                    return Promise.resolve(2);
                }
                let sum = 1;
                for (let i = 0; i < 2; i++) sum = sum + await next();
                return sum;
            }
            total().then((s: number) => console.log(s));
            """;
        Assert.Null(FindNumericSumStateMachine(source));
        Assert.Equal("1\n3\n5\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void LoopBoundReadsUpdatedSumAfterEachAwait()
    {
        const string source = """
            async function total(): Promise<number> {
                let sum = 4;
                for (let i = 0; i < sum; i++) sum = sum + await Promise.resolve(-1);
                return sum;
            }
            total().then((s: number) => console.log(s));
            """;
        Assert.Null(FindNumericSumStateMachine(source));
        Assert.Equal("2\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("Promise.resolve(sum + 1)", "return sum;", "7\n")]
    [InlineData("Promise.resolve(i)", "const read = () => sum; return read();", "3\n")]
    public void ObservableBinding_UsesOrdinaryStorage(string operand, string tail, string expected)
    {
        string source = $$"""
            async function total(): Promise<number> {
                let sum = 0;
                for (let i = 0; i < 3; i++) sum = sum + await {{operand}};
                {{tail}}
            }
            total().then((s: number) => console.log(s));
            """;
        Assert.Null(FindNumericSumStateMachine(source));
        Assert.Equal(expected, TestHarness.RunCompiledStandalone(source));
    }

    private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static Type? FindNumericSumStateMachine(string source)
    {
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var types = new TypeChecker().Check(statements);
        var compiler = new ILCompiler($"await_sum_{Guid.NewGuid():N}");
        compiler.Compile(statements, types, new DeadCodeAnalyzer(types).Analyze(statements));
        return Assembly.Load(compiler.SaveToBytes()).GetTypes().SingleOrDefault(type =>
            type.GetFields(InstanceFields).Any(field => field.FieldType == typeof(double)
                && field.Name.StartsWith("<>awaitSum", StringComparison.Ordinal)));
    }
}
