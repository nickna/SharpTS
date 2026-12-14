using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using SharpTS.Tests.SharedTests;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class CounterMaskLoweringTests
{
    [Fact]
    public void HoistsMaskAfterTripGuardAndTestsLowCounterBitsInTheLoop()
    {
        const string source = CounterMaskTests.Kernel + """
            const n = 3;
            const captured = () => n;
            console.log(masked(captured(), 2));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var method = FindFunction(assembly, "masked");
        var code = ReadInstructions(method).ToArray();
        int convert = Array.FindIndex(code, i => i.Operand is MethodBase { Name: "JsNumberToInt32" });
        int poll = Array.FindIndex(code, i => i.OpCode == OpCodes.Volatile);
        int mask = Array.FindIndex(code, i => i.OpCode == OpCodes.And);
        Assert.True(convert > 0 && poll > convert && mask > poll);
        Assert.Contains(code[..convert], i => i.OpCode == OpCodes.Bge_Un);
        Assert.Contains(code[poll..mask], i => i.OpCode == OpCodes.Conv_I4);
        Assert.DoesNotContain(code[poll..], i => i.OpCode == OpCodes.Box ||
            i.Operand is MethodBase { Name: "JsNumberToInt32" or "JsToInt32" });
        Assert.Equal(OpCodes.Ldc_I4_0, code[mask + 1].OpCode);

        var run = method.CreateDelegate<Func<double, double, double>>();
        Assert.Equal(312_543_750d, run(100_000, 16));
        Assert.Equal(4_966_974d, run(100_000, 1024));
        var cancelled = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        cancelled.SetValue(null, true);
        try { Assert.Throws<OperationCanceledException>(() => run(100_000, 16)); }
        finally { cancelled.SetValue(null, false); }
    }
}
