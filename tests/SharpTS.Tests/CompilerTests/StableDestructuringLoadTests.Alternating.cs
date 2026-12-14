using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using SharpTS.Tests.SharedTests;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed partial class StableDestructuringLoadTests
{
    [Fact]
    public void AlternatingRecords_HoistBothSnapshotsAndPollEachIteration()
    {
        const string source = AlternatingRecordReadTests.LoopSource;
        var assembly = Compile(source);
        var method = FindFunction(assembly, "reduce");
        var instructions = ReadInstructions(method).ToArray();
        var loops = instructions.Where(i => i.BranchTarget is { } target && target < i.Offset)
            .Select(edge => instructions.Where(i => i.Offset >= edge.BranchTarget && i.Offset <= edge.Offset).ToArray())
            .Where(loop => loop.Count(i => i.Member?.Name == "_cancelRequested") == 2)
            .ToArray();
        Assert.Equal(2, loops.Length);
        Assert.All(loops, loop =>
        {
            Assert.Contains(loop, i => i.OpCode == OpCodes.Add);
            Assert.DoesNotContain(loop, i => i.OpCode == OpCodes.Box || i.OpCode == OpCodes.Rem ||
                i.Member?.Name is "Get" or "GetIndex" or "GetProperty" or "ConvertToNumber" or "TryGetValue"
                    or "HasPropertyDescriptors" or "TryGetMaterializedDictionary");
        });
        var preamble = instructions.TakeWhile(i => i.Offset < loops[0][0].Offset).ToArray();
        Assert.True(preamble.Count(i => i.Member?.Name == "TryGetValue") >= 4);
        Assert.Contains(instructions, i => i.Member?.Name == "GetProperty");
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));

        var reduce = method.CreateDelegate<Func<double, double>>();
        Assert.Equal(500_003, reduce(100_001));
        long small = MeasureMinimumLoopAllocations(reduce, 10_000, 50_000);
        long large = MeasureMinimumLoopAllocations(reduce, 100_000, 500_000);
        Assert.True(large <= small + 1_024, $"Allocations scaled: {small} -> {large}");

        var cancel = assembly.GetType("$Runtime")!.GetField("_cancelRequested",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        cancel.SetValue(null, true);
        Assert.Throws<OperationCanceledException>(() => reduce(3));
        cancel.SetValue(null, false);
        Assert.Equal(13, reduce(3));
    }
}
