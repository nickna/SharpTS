using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class BoundedNumericRestTests
{
    [Fact]
    public void CounterRemainder_SelectsScalarCallsWithoutPerIterationAllocation()
    {
        const string source = """
            function add4(start: number, ...v: number[]): number {
                return v[start] + v[start + 1] + v[start + 2] + v[start + 3];
            }
            function run(n: number): number {
                let sum: number = 0.5;
                for (let i: number = 0; i < n; i++) sum = sum + add4(i % 2, i, i, i, i, i);
                return sum;
            }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var method = FindFunction(assembly, "run");
        var instructions = ReadInstructions(method).ToArray();
        Assert.Equal(2, instructions.Where(i => i.OpCode == OpCodes.Call &&
            i.Operand is MethodBase m && m.Name.Contains("add4$rest$arity5", StringComparison.Ordinal))
            .Select(i => i.Operand).Distinct().Count());
        Assert.DoesNotContain(instructions, i => i.OpCode == OpCodes.Newarr || i.OpCode == OpCodes.Box ||
            i.Operand is MethodBase { Name: "CreateNumericRest" or "AppendRest" or "PushDouble" });

        var run = method.CreateDelegate<Func<double, double>>();
        long small = AllocationTestHelper.MeasureRunAllocations(() => run(10_000), 199_980_000.5).Min();
        long large = AllocationTestHelper.MeasureRunAllocations(() => run(100_000), 19_999_800_000.5).Min();
        Assert.True(large <= small + 1024, $"Rest calls allocated {small} vs {large} bytes.");

        var cancelled = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        cancelled.SetValue(null, true);
        try { Assert.Throws<OperationCanceledException>(() => run(10)); }
        finally { cancelled.SetValue(null, false); }
    }

    [Fact]
    public void OffsetVariants_ReuseExistingArityAndNeverInstallPartialDispatch()
    {
        const string source = """
            function pick(k: number, ...v: number[]): number { return v[k]; }
            // Unrelated parameter remainders must not use the per-function budget.
            function unknown(k: number): number { return pick(k % 4, 1, 2, 3, 4); }
            function other(k: number): number { return pick(k % 4, 1, 2, 3, 4, 5); }
            function first(): number { return pick(0, 1, 2, 3); }
            function run(n: number): number {
                let sum = 0;
                for (let i = 0; i < n; i++) sum += pick(i % 3, 1, 2, 3);
                return sum;
            }
            function tooWide(n: number): number {
                let sum = 0;
                for (let i = 0; i < n; i++) sum += pick(i % 5, 1, 2, 3, 4, 5);
                return sum;
            }
            function missing(n: number): number {
                let sum = 0;
                for (let i = 0; i < n; i++) sum += pick(i % 3, 1, 2);
                return sum;
            }
            """;
        var assembly = Compile(source);
        Assert.Equal(3, assembly.GetType("$Program")!.GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Count(m => m.Name.Contains("pick$rest$arity", StringComparison.Ordinal)));
        var method = FindFunction(assembly, "run");
        Assert.DoesNotContain(ReadInstructions(method), i => i.Operand is MethodBase { Name: "CreateNumericRest" });
        Assert.Equal(12d, method.CreateDelegate<Func<double, double>>()(6));
        foreach (string name in new[] { "tooWide", "missing", "unknown" })
            Assert.Contains(ReadInstructions(FindFunction(assembly, name)), i =>
                i.Operand is MethodBase { Name: "CreateNumericRest" or "AppendRest" });
    }
}
