using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class CounterMinMaxLoweringTests
{
    [Fact]
    public void ComparesInt64RemaindersAndConvertsOnlyTheWinner()
    {
        const string source = SharedTests.CounterMinMaxTests.Kernel;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        foreach (var (name, fold) in new[] { ("minimum", "Min"), ("maximum", "Max") })
        {
            var code = ReadInstructions(FindFunction(assembly, name)).ToArray();
            var remainders = code.Select((i, index) => (i, index))
                .Where(pair => pair.i.OpCode == OpCodes.Rem_Un).Select(pair => pair.index).ToArray();
            Assert.Equal(2, remainders.Length);
            Assert.DoesNotContain(code[remainders[0]..remainders[1]], i => i.OpCode == OpCodes.Conv_R8);
            int compare = remainders[1] + 1;
            Assert.Equal(typeof(Math).GetMethod(fold, [typeof(long), typeof(long)]), code[compare].Operand);
            Assert.Equal(OpCodes.Conv_R8, code[compare + 1].OpCode);
            Assert.Contains(code, i => i.OpCode == OpCodes.Volatile);
            Assert.DoesNotContain(code, i => i.OpCode == OpCodes.Box || i.Operand is MethodBase { Name: "ToNumber" });
        }

        var run = FindFunction(assembly, "minimum").CreateDelegate<Func<double, double>>();
        Assert.Equal(3_037_862, run(100_000));
        var cancelled = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        cancelled.SetValue(null, true);
        try { Assert.Throws<OperationCanceledException>(() => run(100)); }
        finally { cancelled.SetValue(null, false); }
    }
}
