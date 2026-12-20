using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public class IntegerCounterEmissionTests
{
    [Theory]
    [InlineData("n", """if (i === 0) eval("i = 2.5");""")]
    [InlineData("""n + eval("i === 0 ? (i = 2.5) : 0")""", "")]
    public void DirectEvalCanWriteFractionalCounters(string limit, string update)
    {
        string source = $$"""
            function run(n: number): number {
                let total = 0;
                for (let i: number = 0; i < {{limit}}; i++) {
                    {{update}}
                    total += i;
                    if (total > 20) break;
                }
                return total;
            }
            console.log(run(4));
            """;
        var (errors, output) = TestHarness.CompileVerifyAndRun(source);
        Assert.Empty(errors);
        Assert.Equal("6\n", output);
    }

    [Fact]
    public void ImmutableNumberLimitsAreConvertedOnceBeforeTheCancellationPoll()
    {
        const string source = """
            function fixedRange(): number {
                let sum = 0;
                for (let i = 0; i < 32; i++) sum += i;
                return sum;
            }
            function dynamicRange(limit: number): number {
                let sum = 0;
                for (let i = 0; i < limit; ++i) sum += i;
                return sum;
            }
            function changingRange(limit: number): number {
                let sum = 0;
                for (let i = 0; i < limit; ++i) {
                    sum += i;
                    limit--;
                }
                return sum;
            }
            function largeStart(): number {
                let result = 0;
                for (let i = 9007199254740994; i < 9007199254740996; ++i) result = i;
                return result;
            }
            console.log(dynamicRange(3), changingRange(4));
            """;
        var assembly = StableNumericHotPathTests.Compile(source);
        var fixedRange = StableNumericHotPathTests.FindFunction(assembly, "fixedRange");
        var dynamicRange = StableNumericHotPathTests.FindFunction(assembly, "dynamicRange");
        var largeStart = StableNumericHotPathTests.FindFunction(assembly, "largeStart");
        Assert.Contains(fixedRange.GetMethodBody()!.LocalVariables, v => v.LocalType == typeof(long));
        Assert.DoesNotContain(StableNumericHotPathTests.ReadInstructions(fixedRange), i => i.OpCode == OpCodes.Beq);
        Assert.Contains(dynamicRange.GetMethodBody()!.LocalVariables, v => v.LocalType == typeof(long));
        var code = StableNumericHotPathTests.ReadInstructions(dynamicRange).ToArray();
        int poll = Array.FindIndex(code, i => i.OpCode == OpCodes.Volatile);
        Assert.True(poll > 0);
        Assert.Single(code[..poll], i => i.Operand?.Name == nameof(Math.Ceiling));
        Assert.DoesNotContain(code[poll..], i => i.OpCode == OpCodes.Beq ||
            i.OpCode == OpCodes.Ldarg || i.OpCode == OpCodes.Ldarg_0 || i.OpCode == OpCodes.Ldarg_S);
        var changing = StableNumericHotPathTests.FindFunction(assembly, "changingRange");
        Assert.Contains(StableNumericHotPathTests.ReadInstructions(changing), i => i.OpCode == OpCodes.Beq);
        Assert.DoesNotContain(largeStart.GetMethodBody()!.LocalVariables, v => v.LocalType == typeof(long));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));

        var run = dynamicRange.CreateDelegate<Func<double, double>>();
        Assert.Equal(4_999_950_000d, run(100_000));
        Assert.Equal(1d, run(Math.BitIncrement(1d)));
        var cancelled = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        cancelled.SetValue(null, true);
        try
        {
            Assert.Throws<OperationCanceledException>(() => run(100));
            Assert.Throws<OperationCanceledException>(() => run(double.NaN));
        }
        finally { cancelled.SetValue(null, false); }
    }
}
