using System.Globalization;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class ConstantDivisorRemainderTests
{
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
