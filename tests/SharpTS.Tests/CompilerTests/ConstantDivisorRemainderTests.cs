using System.Globalization;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class ConstantDivisorRemainderTests
{
    [Theory]
    [InlineData("x = x + 13; sum = sum + x % 31;")]
    [InlineData("x += 13; sum += x % 31;")]
    [InlineData("x = (x + 13); sum = (sum + (x % 31));")]
    public void BoundedProgressionGuardsSeedAndRoundsEveryAddition(string body)
    {
        string source = $$"""
            function run(seed: number, initial: number): number {
                let x: number = seed;
                let sum: number = initial;
                for (let i: number = 0; i < 23; i++) { {{body}} }
                return sum;
            }
            """;
        var method = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(source), "run");
        var run = method.CreateDelegate<Func<double, double, double>>();
        var instructions = StableNumericHotPathTests.ReadInstructions(method).ToArray();
        Assert.Contains(instructions, i => i.OpCode == OpCodes.Rem_Un);
        Assert.Contains(instructions, i => i.OpCode == OpCodes.Bge);

        const double last = int.MaxValue - 13 * 23;
        double[] seeds = [-0d, 1, 13.5, -299, last, Math.BitDecrement(last), last + 1,
            9_007_199_254_740_992d, double.NaN, double.PositiveInfinity, double.NegativeInfinity];
        foreach (double x in seeds)
        foreach (double initial in new[] { -0d, -0.25, 9_007_199_254_740_992d })
        {
            double value = x;
            double expected = initial;
            for (int i = 0; i < 23; i++)
            {
                value += 13;
                expected += value % 31;
            }
            double actual = run(x, initial);
            if (double.IsNaN(expected)) Assert.True(double.IsNaN(actual));
            else Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(actual));
        }
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Theory]
    [InlineData("x += 1; x += x % 7;")]
    [InlineData("x += 1; sum += sum % 7;")]
    [InlineData("x += 0.5; sum += x % 7;")]
    [InlineData("x += 1; sum += x % 0;")]
    [InlineData("x += 1; sum += x % 3.5;")]
    [InlineData("x += 1073741824; sum += x % 7;")]
    public void UnprovenProgressionsKeepTheGeneralLoop(string body)
    {
        string source = $$"""
            function run(seed: number): number {
                let x: number = seed;
                let sum: number = 0;
                for (let i = 0; i < 4; i++) { {{body}} }
                return x + sum;
            }
            """;
        var method = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(source), "run");
        Assert.DoesNotContain(StableNumericHotPathTests.ReadInstructions(method), i => i.OpCode == OpCodes.Rem_Un);
    }

    [Fact]
    public void ConstantDivisorsPreserveBinary64RemaindersAtQuotientBoundaries()
    {
        double[] moduli = [1, 3, 49, 67_108_859, 2_147_483_647, 4_503_599_627_370_495];
        string source = string.Join("\n", moduli.Select((modulus, index) =>
        {
            string literal = modulus.ToString("R", CultureInfo.InvariantCulture);
            string divisor = index % 2 == 0 ? "d" : literal;
            return $$"""
                function remainder{{index}}(x: number): number {
                    const d: number = {{literal}};
                    for (let i = 0; i < 1; i++) { return x % {{divisor}}; }
                    return 0;
                }
                """;
        }));
        var assembly = StableNumericHotPathTests.Compile(source);
        var random = new Random(4053);
        for (int i = 0; i < moduli.Length; i++)
        {
            double m = moduli[i];
            var method = StableNumericHotPathTests.FindFunction(assembly, $"remainder{i}");
            var remainder = method.CreateDelegate<Func<double, double>>();
            Assert.Contains(StableNumericHotPathTests.ReadInstructions(method),
                instruction => instruction.Operand?.Name == nameof(Math.FusedMultiplyAdd));

            double[] special = [0d, -0d, double.Epsilon, -double.Epsilon, double.NaN,
                double.PositiveInfinity, double.NegativeInfinity, double.MaxValue, -double.MaxValue,
                4_503_599_627_370_496d, Math.BitIncrement(4_503_599_627_370_496d)];
            foreach (double x in special) Check(x);
            for (int k = 0; k < 300; k++)
            {
                double multiple = m * random.NextInt64(1, 2 + (long)(4_503_599_627_370_496d / m));
                Check(multiple);
                Check(Math.BitDecrement(multiple));
                Check(Math.BitIncrement(multiple));
                Check(-multiple);
                Check(Math.ScaleB(random.NextDouble(), random.Next(-1074, 54)));
                double large = Math.ScaleB(1 + random.NextDouble(), random.Next(52, 1024));
                Check(large);
                Check(-large);
                double boundary = m * Math.ScaleB(1d, random.Next(0, 1024));
                Check(Math.BitDecrement(boundary));
                Check(Math.BitIncrement(boundary));
            }

            void Check(double x)
            {
                double expected = x % m;
                double actual = remainder(x);
                if (double.IsNaN(expected)) Assert.True(double.IsNaN(actual));
                else Assert.Equal(BitConverter.DoubleToInt64Bits(expected), BitConverter.DoubleToInt64Bits(actual));
            }
        }
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }
}
