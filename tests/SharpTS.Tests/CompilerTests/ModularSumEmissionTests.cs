using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public class ModularSumEmissionTests
{
    [Theory]
    [InlineData("sum + i", "i++", 65536)]
    [InlineData("(i) + (sum)", "++i", 97)]
    [InlineData("sum + i", "++i", 2147483647)]
    public void ExactRunningSumReducesOnceAndRetainsNumberFallback(string add, string step, int divisor)
    {
        string source = $$"""
            function run(n: number, seed: number): number {
                let sum: number = seed;
                for (let i = 0; i < n; {{step}}) { sum = ({{add}}) % {{divisor}}; }
                return sum;
            }
            """;
        var method = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(source), "run");
        var instructions = StableNumericHotPathTests.ReadInstructions(method).ToArray();
        Assert.Single(instructions, i => i.OpCode == OpCodes.Rem_Un);
        Assert.Contains(instructions, i => i.OpCode == OpCodes.Rem);
        Assert.Contains(instructions.TakeWhile(i => i.OpCode != OpCodes.Rem_Un), i => i.OpCode == OpCodes.Volatile);
        var run = method.CreateDelegate<Func<double, double, double>>();
        double[] bounds = [-1, -0d, 0.5, 1, 4, 7.25, 100_000, double.NaN];
        double[] seeds = [-0d, 0, 1, int.MaxValue, 2147483648d, -divisor, -1.5, 0.25,
            9_007_199_254_740_992d, double.NaN, double.PositiveInfinity];
        foreach (double n in bounds)
        foreach (double seed in seeds)
        {
            double expected = seed;
            for (int i = 0; i < n; i++) expected = (expected + i) % divisor;
            double actual = run(n, seed);
            if (double.IsNaN(expected)) Assert.True(double.IsNaN(actual));
            else Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(actual));
        }
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Theory]
    [InlineData("let sum = 0; for (let i = 0; i < n; ++i) sum = (sum + i) % 97;")]
    [InlineData("let sum = 0; for (let i = 0; i < n; ++i) sum = (i + sum) % 97;")]
    public void UnreducedTotalStaysExactBeyondTheNumberPrecisionBoundary(string body)
    {
        string source = $$"""
            function run(n: number): number {
                {{body}}
                return sum;
            }
            """;
        var method = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(source), "run");
        Assert.Contains(StableNumericHotPathTests.ReadInstructions(method), i => i.OpCode == OpCodes.Rem_Un);
        // The triangular sum is odd and exceeds 2^53. Rounding it to double
        // before taking the remainder would produce 20 instead of Node's 21.
        Assert.Equal(21, method.CreateDelegate<Func<double, double>>()(134217730));
    }

    [Theory]
    [InlineData(2147483647)]
    [InlineData(97)]
    public void FixedLimitsAllowATotalBeyondInt32(int divisor)
    {
        string source = $$"""
            function run(): number {
                let sum = 2147483647;
                for (let i = 2147483645; i < 2147483647; ++i) sum = (sum + i) % {{divisor}};
                return sum;
            }
            """;
        var method = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(source), "run");
        Assert.Contains(StableNumericHotPathTests.ReadInstructions(method), i => i.OpCode == OpCodes.Rem_Un);
        Assert.Equal((2147483647d + 2147483645 + 2147483646) % divisor, method.CreateDelegate<Func<double>>()());
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Theory]
    [InlineData("let sum = 0; const read = () => sum; for (let i = 0; i < n; i++) sum = (sum + i) % 7; return read();")]
    [InlineData("let sum = n; for (let i = 0; i < sum; i++) sum = (sum + i) % 7; return sum;")]
    [InlineData("let sum = 0; for (let i = -1; i < n; i++) sum = (sum + i) % 7; return sum;")]
    [InlineData("let sum = 0; try { for (let i = 0; i < n; i++) sum = (sum + i) % 7; } finally { sum++; } return sum;")]
    public void CapturesMutableBoundsNegativeCountersAndHandlersSkipTheReduction(string body)
    {
        string source = $$"""
            function run(n: number): number { {{body}} }
            """;
        var method = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(source), "run");
        Assert.DoesNotContain(StableNumericHotPathTests.ReadInstructions(method), i => i.OpCode == OpCodes.Rem_Un);
    }

    [Theory]
    [InlineData("sum = (sum + i) % 0;")]
    [InlineData("sum = (sum + i) % 0.5;")]
    [InlineData("sum = (sum + i) % n;")]
    [InlineData("sum = (sum + i) % 2147483648;")]
    [InlineData("sum = (sum - i) % 7;")]
    [InlineData("sum = (sum + sum) % 7;")]
    [InlineData("sum = (sum + i) % 7; if (sum > 2) break;")]
    public void UnprovenRecurrencesRetainTheOrdinaryLoop(string body)
    {
        string source = $$"""
            function run(n: number): number {
                let sum: number = 0;
                for (let i = 0; i < n; i++) { {{body}} }
                return sum;
            }
            """;
        var method = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(source), "run");
        Assert.DoesNotContain(StableNumericHotPathTests.ReadInstructions(method), i => i.OpCode == OpCodes.Rem_Un);
    }
}
