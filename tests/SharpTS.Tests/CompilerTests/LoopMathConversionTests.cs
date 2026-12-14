using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class LoopMathConversionTests
{
    [Fact]
    public void DynamicMinUsesGuardedStringSlotsAndNativeNumbers()
    {
        const string source = SharedTests.LoopMathConversionTests.Kernel;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var method = FindFunction(Compile(source), "minimum");
        var code = ReadInstructions(method).ToArray();
        Assert.Contains(code, i => i.OpCode == OpCodes.Volatile);
        Assert.Contains(code, i => i.OpCode == OpCodes.Unbox_Any && i.Operand == typeof(double));
        int check = Array.FindIndex(code, i => i.OpCode == OpCodes.Isinst && i.Operand == typeof(string));
        int convert = Array.FindIndex(code, i => i.Operand is MethodBase { Name: "ToNumber" });
        Assert.True(check >= 0 && convert > check);
        Assert.Equal(2, code[check..convert].Count(i => i.OpCode == OpCodes.Beq));
        Assert.DoesNotContain(code, i => i.OpCode == OpCodes.Box || i.OpCode == OpCodes.Newarr);

        var run = method.CreateDelegate<Func<object, object, double, double>>();
        // Trimming either input allocates, so this catches repeated conversions
        // even though parsing an already trimmed digit can be allocation-free.
        long small = AllocationTestHelper.MeasureRunAllocations(() => run(" 8 ", " 5 ", 100), 600).Min();
        long large = AllocationTestHelper.MeasureRunAllocations(() => run(" 8 ", " 5 ", 100_000), 600_000).Min();
        Assert.True(large <= small + 1024, $"Math.min allocated {small} vs {large} bytes.");
    }
}
