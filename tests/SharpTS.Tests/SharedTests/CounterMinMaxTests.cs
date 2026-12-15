using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class CounterMinMaxTests
{
    internal const string Kernel = """
        function minimum(n: number): number {
            let total = 0;
            for (let i = 0; i < n; i++) total = total + Math.min(i % 97, i % 89);
            return total;
        }
        function maximum(n: number): number {
            let total = 0;
            for (let i = 0; i < n; ++i) total = total + Math.max(i % 3, i % 5);
            return total;
        }

        """;

    [Theory, ModeData]
    public void ExactRemaindersKeepAllCounterBits(ExecutionMode mode)
    {
        const string source = Kernel + """
            function wide(): number {
                let sum = 0;
                for (let i = 4294967295; i < 4294967299; ++i)
                    sum = sum + Math.max(i % 4294967296, i % 4294967297);
                return sum;
            }
            function upper(): number {
                let sum = 0;
                for (let i = 9007199254740989; i < 9007199254740992; i++)
                    sum = sum + Math.min(i % 9007199254740991, i % 97);
                return sum;
            }
            console.log(minimum(0), minimum(100), maximum(7), maximum(NaN));
            console.log(wide(), upper());
            """;
        Assert.Equal("0 3947 13 0\n8589934594 59\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void UnsafeRemaindersPreserveSignedZeroAndConversionEffects(ExecutionMode mode)
    {
        const string source = """
            for (let i = -2; i < 0; i++)
                console.log(Object.is(Math.min(i % 1, i % 2), -0));
            for (let i = 1; i < 2; ++i) {
                console.log(Number.isNaN(Math.min(i % 3, i % 0)));
                console.log(Math.max(i % 1, i % 0.75), Math.min(i % Infinity, i % 3));
            }
            let calls = 0;
            const divisor: any = { valueOf() { calls++; return 2; } };
            for (let i = 0; i < 3; i++) console.log(Math.min(i % 3, i % divisor));
            console.log(calls);
            """;
        Assert.Equal("true\nfalse\ntrue\n0.25 1\n0\n1\n0\n3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReplacementStillReceivesBothRemainders(ExecutionMode mode)
    {
        const string source = Kernel + """
            (Math as any).min = (a: number, b: number) => a + b;
            console.log(minimum(4));
            """;
        Assert.Equal("12\n", TestHarness.Run(source, mode));
    }
}
