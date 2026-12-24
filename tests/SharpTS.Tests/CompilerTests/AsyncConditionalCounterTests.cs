using System.Reflection;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class AsyncConditionalCounterTests
{
    private const string Source = """
        async function empty() { return null; }
        async function countMatches(n: number): Promise<number> {
            let matches = 0;
            for (let i = 0; i < n; i++) {
                if ((await empty()) === null) matches++;
            }
            return matches;
        }

        """;

    private static Type Machine(string source) =>
        Compile(source).GetTypes().Single(t => t.Name.StartsWith("<countMatches>d__", StringComparison.Ordinal));

    [Theory]
    [InlineData("(await empty()) === null")]
    [InlineData("(await Promise.resolve(i)) > 1")]
    public void PrivateCountersPersistAsNumbersAcrossConditionalAwaits(string predicate)
    {
        string source = Source.Replace("(await empty()) === null", predicate);
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var machine = Machine(source);
        Assert.Equal(typeof(double), machine.GetField("i")!.FieldType);
        Assert.Equal(typeof(double), machine.GetField("matches")!.FieldType);
        Assert.Equal(typeof(object), machine.GetField("n")!.FieldType);
        Assert.DoesNotContain(ReadInstructions(machine.GetMethod("MoveNext")!),
            i => i.Operand is MethodBase { Name: "ToNumeric" or "UpdateNumeric" });
    }

    [Theory]
    [InlineData("let matches: any = 0;", "matches++;")]
    [InlineData("let matches = 0;", "matches++; else matches--;")]
    [InlineData("let matches = 0;", "{ matches++; i++; }")]
    public void DynamicOrAdditionalWritesKeepObjectStorage(string declaration, string update)
    {
        var machine = Machine(Source.Replace("let matches = 0;", declaration).Replace("matches++;", update));
        Assert.Equal(typeof(object), machine.GetField("matches")!.FieldType);
    }

    [Theory, ModeData]
    public void EachIterationReadsTheBoundAndAwaitsTheActualResult(ExecutionMode mode)
    {
        const string source = """
            let calls = 0;
            async function read(): Promise<any> {
                calls++;
                return calls === 2 ? undefined : null;
            }
            async function countMatches(n: number): Promise<number> {
                let matches = 3;
                for (let i = 0; i < n; i++) {
                    if ((await read()) === null) { matches++; }
                }
                return matches;
            }
            let checks = 0;
            const bound: any = { valueOf() { checks++; return 2.5; } };
            countMatches(bound).then(count => console.log(count, calls, checks));
            """;
        Assert.Equal("5 3 4\n", TestHarness.Run(source, mode));
    }
}
