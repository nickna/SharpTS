using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class StablePrimitivePromiseAllTests
{
    private const string Gather = """
        async function gather(n: number): Promise<void> {
            const promises: Promise<number>[] = [];
            for (let i: number = 0; i < n; i++) promises.push(Promise.resolve(i));
            const values: number[] = await (Promise.all(promises) as Promise<number[]>);
            console.log(values.length, values[0]);
        }
        gather(3);
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyACarrierWithLaterPushesNeedsASnapshot(bool laterPush)
    {
        string source = laterPush
            ? Gather.Replace("console.log", "promises.push(Promise.resolve(9)); console.log")
            : Gather;
        var assembly = Compile(source);
        var caller = Assert.Single(FindAllCalls(assembly, "PromiseAllPrimitive"));
        var helper = assembly.GetType("$Runtime")!.GetMethod("PromiseAllPrimitive")!;
        var settlement = ReadInstructions(helper).ToArray();
        Assert.Single(settlement, i => i.Operand?.Name == "QueuePromiseJob");
        Assert.DoesNotContain(settlement, IsListCopy);
        Assert.Equal(laterPush, ReadInstructions(caller).Any(IsListCopy));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("3 0\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ARepeatedAwaitCannotTakeOwnershipOfTheInput()
    {
        const string source = """
            async function gather(): Promise<void> {
                const promises: Promise<number>[] = [];
                for (let i: number = 0; i < 2; i++) {
                    promises.push(Promise.resolve(i));
                    const values: number[] = await Promise.all(promises);
                    console.log(values.length);
                }
            }
            gather();
            """;
        var caller = Assert.Single(FindAllCalls(Compile(source), "PromiseAllPrimitive"));
        Assert.Contains(ReadInstructions(caller), IsListCopy);
        Assert.Equal("1\n2\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("const promises: Promise<number>[] = [Promise.resolve(3)];", "")]
    [InlineData("const promises: Promise<number>[] = []; promises.push(Promise.resolve(3));",
        "const alias = promises; alias.push(Promise.resolve(9));")]
    [InlineData("const promises: Promise<number>[] = []; promises.push(Promise.resolve(3));",
        "const change = () => promises.push(Promise.resolve(9)); change();")]
    public void NonemptyInitializersAndEscapesUseTheOrdinaryCombinator(string input, string after)
    {
        string source = $$"""
            async function gather(): Promise<void> {
                {{input}}
                const values: number[] = await (Promise.all(promises) as Promise<number[]>);
                {{after}}
                console.log(values.length, values[0]);
            }
            gather();
            """;
        var assembly = Compile(source);
        Assert.Empty(FindAllCalls(assembly, "PromiseAllPrimitive"));
        Assert.NotEmpty(FindAllCalls(assembly, "PromiseAll"));
        Assert.Equal("1 3\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void AShadowingArrayCannotSpecializeTheOuterParameter()
    {
        const string source = """
            async function gather(promises: Promise<number>[]): Promise<void> {
                {
                    const promises: Promise<number>[] = [];
                    promises.push(Promise.resolve(9));
                }
                const values: number[] = await (Promise.all(promises) as Promise<number[]>);
                console.log(values.length, values[0]);
            }
            gather([Promise.resolve(7)]);
            """;
        var assembly = Compile(source);
        Assert.Empty(FindAllCalls(assembly, "PromiseAllPrimitive"));
        Assert.NotEmpty(FindAllCalls(assembly, "PromiseAll"));
        Assert.Equal("1 7\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void QueuedJobsSeeDistinctResultsAndOriginalInputs(ExecutionMode mode)
    {
        const string source = """
            async function gather(): Promise<void> {
                const promises: Promise<number>[] = [];
                promises.push(Promise.resolve(7));
                const first = Promise.all(promises);
                promises.push(Promise.resolve(8));
                const second = Promise.all(promises);
                const a: any = await first;
                const b: any = await second;
                a[0] = 42;
                console.log(a === b, a.length, b.length, b[0], await promises[0]);
            }
            const pending = gather();
            queueMicrotask(() => console.log("queued"));
            """;
        Assert.Equal("queued\nfalse 1 2 7 7\n", TestHarness.Run(source, mode));
    }

    [Theory]
    [InlineData("for (promises of [[Promise.resolve(7)]]) {}", "", "1 7")]
    [InlineData("promises.push(Promise.resolve(2));", "for (values of [[7]]) {}", "1 7")]
    [InlineData("let n: number = 1; const list: any[] = ['X']; for (n of list) {} promises.push(Promise.resolve(n));", "", "1 X")]
    [InlineData("let n: number = 1; for (n in { X: 1 }) {} promises.push(Promise.resolve(n));", "", "1 X")]
    public void IterationTargetsInvalidateInputResultAndNumericSeedProofs(string before, string after, string expected)
    {
        string source = $$"""
            async function gather(): Promise<void> {
                let promises: Promise<number>[] = [];
                {{before}}
                let values: number[] = await (Promise.all(promises) as Promise<number[]>);
                {{after}}
                console.log(values.length, values[0]);
            }
            gather();
            """;
        var assembly = Compile(source);
        Assert.Empty(FindAllCalls(assembly, "PromiseAllPrimitive"));
        Assert.NotEmpty(FindAllCalls(assembly, "PromiseAll"));
        Assert.Equal(expected + "\n", TestHarness.RunCompiledWithTimeout(() => assembly, TimeSpan.FromSeconds(30)));
    }

    private static bool IsListCopy((OpCode OpCode, MemberInfo? Operand) instruction) =>
        instruction.OpCode == OpCodes.Newobj &&
        instruction.Operand is ConstructorInfo ctor && ctor.DeclaringType == typeof(List<double>) &&
        ctor.GetParameters() is [{ ParameterType: var parameter }] && parameter == typeof(IEnumerable<double>);

    private static IEnumerable<MethodInfo> FindAllCalls(Assembly assembly, string name) =>
        assembly.GetTypes().Where(t => t.Name != "$Runtime")
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.Name == "MoveNext" && m.GetMethodBody() != null &&
                ReadInstructions(m).Any(i => i.Operand?.Name == name));
}
