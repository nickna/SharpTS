using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public class IntegerCounterEmissionTests
{
    [Fact]
    public void OnlyUnboundedNativeUpdatesNeedAnEndpointCheck()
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
            function largeStart(): number {
                let result = 0;
                for (let i = 9007199254740994; i < 9007199254740996; ++i) result = i;
                return result;
            }
            """;
        var assembly = StableNumericHotPathTests.Compile(source);
        var fixedRange = StableNumericHotPathTests.FindFunction(assembly, "fixedRange");
        var dynamicRange = StableNumericHotPathTests.FindFunction(assembly, "dynamicRange");
        var largeStart = StableNumericHotPathTests.FindFunction(assembly, "largeStart");
        Assert.Contains(fixedRange.GetMethodBody()!.LocalVariables, v => v.LocalType == typeof(long));
        Assert.DoesNotContain(StableNumericHotPathTests.ReadInstructions(fixedRange), i => i.OpCode == OpCodes.Beq);
        Assert.Contains(dynamicRange.GetMethodBody()!.LocalVariables, v => v.LocalType == typeof(long));
        Assert.Contains(StableNumericHotPathTests.ReadInstructions(dynamicRange), i => i.OpCode == OpCodes.Beq);
        Assert.DoesNotContain(largeStart.GetMethodBody()!.LocalVariables, v => v.LocalType == typeof(long));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }
}
