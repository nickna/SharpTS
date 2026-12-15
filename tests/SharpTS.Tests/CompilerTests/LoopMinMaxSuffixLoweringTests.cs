using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class LoopMinMaxSuffixLoweringTests
{
    [Fact]
    public void ReducesAllStableArgumentsOnceAndPollsInsideTheAdditionLoop()
    {
        const string source = SharedTests.LoopMinMaxSuffixTests.InvariantKernel;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        foreach (var (name, op, count) in new[] { ("invariantMax", "Max", 3), ("invariantMin", "Min", 1) })
        {
            var code = ReadInstructions(FindFunction(assembly, name)).ToArray();
            var fold = typeof(Math).GetMethod(op, [typeof(double), typeof(double)])!;
            int guard = Array.FindIndex(code, i => i.OpCode == OpCodes.Bge_Un);
            int poll = Array.FindIndex(code, i => i.OpCode == OpCodes.Volatile);
            Assert.True(guard >= 0 && guard < poll);
            Assert.Equal(count, code[guard..poll].Count(i => fold.Equals(i.Operand)));
            Assert.DoesNotContain(code[poll..], i => fold.Equals(i.Operand) ||
                i.OpCode == OpCodes.Box || i.OpCode == OpCodes.Mul);
            Assert.Contains(code[poll..], i => i.OpCode == OpCodes.Add);
        }
        var run = FindFunction(assembly, "invariantMax").CreateDelegate<Func<double, double, double, double, double, double>>();
        Assert.Equal(700_000, run(7, 4, 2, 3, 100_000));
        var cancelled = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        cancelled.SetValue(null, true);
        try { Assert.Throws<OperationCanceledException>(() => run(1, 2, 3, 4, 5)); }
        finally { cancelled.SetValue(null, false); }
    }

    [Fact]
    public void ReducesTheSuffixAfterTheTripGuardAndKeepsOneComparisonPerIteration()
    {
        const string source = SharedTests.LoopMinMaxSuffixTests.Kernel;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        foreach (var (name, op, outside) in new[] { ("maximum", "Max", 2), ("minimum", "Min", 1) })
        {
            var code = ReadInstructions(FindFunction(assembly, name)).ToArray();
            var fold = typeof(Math).GetMethod(op, [typeof(double), typeof(double)])!;
            int guard = Array.FindIndex(code, i => i.OpCode == OpCodes.Bge_Un);
            int poll = Array.FindIndex(code, i => i.OpCode == OpCodes.Volatile);
            Assert.True(guard >= 0 && guard < poll);
            Assert.Equal(outside, code[guard..poll].Count(i => fold.Equals(i.Operand)));
            Assert.Single(code[poll..], i => fold.Equals(i.Operand));
            Assert.DoesNotContain(code, i => i.OpCode == OpCodes.Box ||
                i.Operand is MethodBase { Name: "ToNumber" });
        }

        var run = FindFunction(assembly, "maximum").CreateDelegate<Func<double, double, double, double, double, double>>();
        Assert.Equal(750_000, run(7, 4, 2, 3, 100_000));
        Assert.Equal(850_000, run(8, 5, 3, 4, 100_000));
        var cancelled = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        cancelled.SetValue(null, true);
        try { Assert.Throws<OperationCanceledException>(() => run(1, 2, 3, 4, 5)); }
        finally { cancelled.SetValue(null, false); }
    }
}
