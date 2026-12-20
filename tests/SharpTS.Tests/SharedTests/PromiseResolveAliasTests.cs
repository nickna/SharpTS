using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class PromiseResolveAliasTests
{
    [Theory]
    [InlineData("const alias: any = Promise; alias.resolve = replacement;")]
    [InlineData("let alias: any; alias = Promise; alias.resolve = replacement;")]
    [InlineData("(globalThis as any).Promise.resolve = replacement;")]
    public void SerialAwait_ObservesLiveResolve(string mutation)
    {
        string source = $$"""
            async function total(n: number): Promise<number> {
                let sum: number = 0;
                for (let i: number = 0; i < n; i++)
                    sum = sum + await Promise.resolve(i);
                return sum;
            }
            async function replacement(value: number): Promise<number> {
                console.log("replacement", value);
                return value + 10;
            }
            {{mutation}}
            total(3).then((answer: number) => console.log("total", answer));
            """;
        const string expected = "replacement 0\nreplacement 1\nreplacement 2\ntotal 33\n";
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Interpreted));
        var (errors, output) = TestHarness.CompileVerifyAndRun(source);
        Assert.Empty(errors);
        Assert.Equal(expected, output);
    }
}
