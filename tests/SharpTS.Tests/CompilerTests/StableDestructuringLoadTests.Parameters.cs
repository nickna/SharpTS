using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using SharpTS.Tests.SharedTests;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed partial class StableDestructuringLoadTests
{
    [Fact]
    public void ParameterPairs_CheckElementsBeforeBothPolledLoops()
    {
        const string source = ParameterRecordReadTests.Source;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var pair = FindFunction(assembly, "pair").Invoke(null, null)!;
        foreach (string name in new[] { "destructure", "direct" })
        {
            var method = FindFunction(assembly, name);
            var code = ReadInstructions(method).ToArray();
            var loops = code.Where(i => i.BranchTarget is { } target && target < i.Offset)
                .Select(edge => code.Where(i => i.Offset >= edge.BranchTarget && i.Offset <= edge.Offset).ToArray())
                .Where(loop => loop.Count(i => i.Member?.Name == "_cancelRequested") == 2)
                .ToArray();
            Assert.Equal(2, loops.Length);
            var before = code.TakeWhile(i => i.Offset < loops[0][0].Offset).ToArray();
            Assert.Equal(2, before.Count(i => i.Member?.DeclaringType?.Name == "$Array" && i.Member.Name == "Get"));
            Assert.All(loops, loop => Assert.DoesNotContain(loop, i =>
                i.OpCode == OpCodes.Isinst || i.OpCode == OpCodes.Rem || i.OpCode == OpCodes.Box ||
                i.Member?.Name is "Get" or "get_Item" or "GetIndex" or "GetProperty" or "TryGetValue" ||
                i.OpCode == OpCodes.Ldfld));
            var reduce = method.CreateDelegate<Func<object, double, object>>();
            double Run(double n) => (double)reduce(pair, n);
            Assert.Equal(500_003, Run(100_001));
            long small = MeasureMinimumLoopAllocations(Run, 10_000, 50_000);
            long large = MeasureMinimumLoopAllocations(Run, 100_000, 500_000);
            Assert.True(large <= small + 1024, $"Allocations grew from {small} to {large} bytes.");

            var cancel = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
            cancel.SetValue(null, true);
            try { Assert.Throws<OperationCanceledException>(() => Run(100)); }
            finally { cancel.SetValue(null, false); }
        }
    }
}
