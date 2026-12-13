using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using SharpTS.Tests.SharedTests;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class GuardedAtomicIncrementTests
{
    [Fact]
    public void MessageNumbersHaveAPolledLoopWithoutPerIterationBoxing()
    {
        const string source = AtomicIncrementTests.Kernel + "incrementCounter({ count: 3, index: 1 });";
        var code = ReadInstructions(FindFunction(Compile(source), "incrementCounter")).ToArray();
        var hot = code.TakeWhile(i => i.Operand is not MethodBase { Name: "AtomicsIncrementInt32Discarded" }).ToArray();
        Assert.Equal(2, code.Count(i => i.Operand is MethodBase { Name: "AtomicsIncrementInt32Discarded" }));
        Assert.Contains(hot, i => i.OpCode == OpCodes.Isinst && i.Operand == typeof(double));
        Assert.Contains(hot, i => i.OpCode == OpCodes.Volatile);
        Assert.DoesNotContain(hot.SkipWhile(i => i.OpCode != OpCodes.Volatile), i =>
            i.OpCode == OpCodes.Box || i.Operand is MethodBase { Name: "JsLessThan" or "ConvertToNumber" });
        Assert.Contains(code, i => i.Operand is MethodBase { Name: "JsLessThan" });
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void OnlyDiscardedIncrementsUseTheGuardedLoop()
    {
        var code = ReadInstructions(FindFunction(Compile(AtomicIncrementTests.UnsignedKernel), "wrapCounter")).ToArray();
        Assert.Equal(2, code.Count(i => i.Operand is MethodBase { Name: "AtomicsIncrementInt32Discarded" }));
        Assert.Single(code, i => i.Operand is MethodBase { Name: "AtomicsAddInt32" });
    }
}
