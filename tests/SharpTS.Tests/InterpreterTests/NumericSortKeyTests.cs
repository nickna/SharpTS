using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class NumericSortKeyTests
{
    [Fact]
    public void NumericKeysPreserveTiesAndOriginalReferences()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            const first = { key: Infinity };
            const second = { key: Infinity };
            const input = [first, { key: -0 }, second, { key: 0 }, { key: -Infinity }];
            const sorted = input.toSorted((a, b) => a.key - b.key);
            sorted[0].key === -Infinity && 1 / sorted[1].key === -Infinity
                && 1 / sorted[2].key === Infinity && sorted[3] === first
                && sorted[4] === second && input[0] === first;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal(true, interpreter.InterpretRepl(statements));
    }

    [Fact]
    public void LiveKeysAreReadOnlyDuringComparisons()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        int reads = 0;
        var live = new SharpTSObject(new() { ["key"] = 2d })
        {
            NamespaceDataReader = (_, value) => { reads++; return value; }
        };
        var low = new SharpTSObject(new() { ["key"] = 1d });
        var array = new SharpTSArray([live, low]);
        var compare = interpreter.InterpretRepl(TestHarness.ParseOrThrow("(a, b) => a.key - b.key;"));
        ArrayBuiltIns.SortArrayLike(interpreter, array, [compare]);
        Assert.Equal(1, reads);
        Assert.Same(low, array[0]);
        Assert.Same(live, array[1]);
    }

    [Fact]
    public void SortingPlainNumericRecordsAvoidsPerComparisonAllocations()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            const input: any[] = [];
            for (let i = 0; i < 1000; i++) input.push({key: (i * 13) % 1000});
            function run() {
                const copy = input.slice();
                copy.sort((a, b) => a.key - b.key);
                return copy[0].key + copy[999].key;
            }
            run;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var run = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        var samples = AllocationTestHelper.MeasureRunAllocations(
            () => run.CallV2(interpreter, []).AsNumber(), 999);
        Assert.True(samples.Min() < 40_000, $"Allocated {samples.Min()} bytes for 1,000 records");
    }
}
