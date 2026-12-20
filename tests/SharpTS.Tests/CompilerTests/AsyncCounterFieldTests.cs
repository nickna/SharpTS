using System.Reflection;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class AsyncCounterFieldTests
{
    private const string Loop = """
        async function total(n: number): Promise<number> {
            let sum: number = 0;
            for (let i: number = 0; i < n; i++) sum = sum + await Promise.resolve(i);
            return sum;
        }

        """;

    private static Type Machine(Assembly assembly) =>
        assembly.GetTypes().Single(t => t.Name.StartsWith("<total>d__", StringComparison.Ordinal));

    [Theory]
    [InlineData("Promise.resolve(i)")]
    [InlineData("identity(i)")]
    public void PrivateCounter_PersistsAsDoubleAcrossJobs(string producer)
    {
        string source = "async function identity(x: number): Promise<number> { return x; }\n" +
            Loop.Replace("Promise.resolve(i)", producer);
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var machine = Machine(Compile(source));
        Assert.Equal(typeof(double), machine.GetField("i")!.FieldType);
        Assert.Equal(typeof(object), machine.GetField("n")!.FieldType);
        var code = ReadInstructions(machine.GetMethod("MoveNext")!);
        Assert.DoesNotContain(code, i => i.Operand is MethodBase { Name: "ToNumeric" or "UpdateNumeric" });
    }

    [Theory]
    [InlineData("let i: any = 0", "sum = sum + await Promise.resolve(i);")]
    [InlineData("let i: number = 0", "i = await Promise.resolve(i);")]
    [InlineData("let i: number = 0", "sum = sum + await Promise.resolve(i++);")]
    [InlineData("let i: number = 0", "{ const read = () => i; sum = sum + await Promise.resolve(read()); }")]
    [InlineData("let i: number = 0", "{ eval('i = i + 1'); sum = sum + await Promise.resolve(i); }")]
    public void DynamicOrObservableCounters_KeepObjectStorage(string declaration, string body)
    {
        string source = Loop.Replace("let i: number = 0", declaration)
            .Replace("sum = sum + await Promise.resolve(i);", body);
        var machine = Machine(Compile(source));
        Assert.Equal(typeof(object), machine.GetField("i")!.FieldType);
    }

    [Theory, ModeData]
    public void RawBounds_PreserveRelationalComparisonAndRepeatedConversions(ExecutionMode mode)
    {
        const string source = Loop + """
            async function run(): Promise<void> {
                let calls = 0;
                const bound: any = { valueOf() { calls++; return 2.5; } };
                console.log(await total(bound), calls);
                console.log(await total(3n as any), await total("4" as any), await total(NaN));
                try { await total(Symbol() as any); } catch (e) { console.log((e as any).name); }
            }
            run();
            """;
        Assert.Equal("3 4\n3 6 0\nTypeError\n", TestHarness.Run(source, mode));
    }
}
