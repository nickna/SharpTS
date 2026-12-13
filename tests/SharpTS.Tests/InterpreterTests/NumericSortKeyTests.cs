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
        // The slice owns its elements. Sorting shouldn't allocate another
        // 1,000-element array for either collection or writeback.
        Assert.True(samples.Min() < 18_000, $"Allocated {samples.Min()} bytes for 1,000 records");
    }

    [Fact]
    public void NumericSortKeepsTiedReferencesAcrossContiguousAndWrappedStorage()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var compare = interpreter.InterpretRepl(TestHarness.ParseOrThrow("(a, b) => a.key - b.key;"));
        var a = new SharpTSObject(new() { ["key"] = 0d });
        var b = new SharpTSObject(new() { ["key"] = -0d });
        var c = new SharpTSObject(new() { ["key"] = double.NegativeInfinity });
        var d = new SharpTSObject(new() { ["key"] = double.NegativeInfinity });
        foreach (int capacity in new[] { 4, 6 })
        {
            var array = new SharpTSArray(capacity);
            array.Add(42d);
            array.Add(a);
            array.Add(c);
            array.Add(b);
            array.RemoveFirst();
            array.Add(d);
            Assert.Same(array, ArrayBuiltIns.SortArrayLike(interpreter, array, [compare]));
            Assert.Same(c, array[0]);
            Assert.Same(d, array[1]);
            Assert.Same(a, array[2]);
            Assert.Same(b, array[3]);
        }
    }

    [Fact]
    public void LateGetterSeesOriginalArrayBeforeAnySortWrites()
    {
        const string source = """
            const first = { key: 3 };
            const second = { key: 1 };
            const third = { get key() {
                if (input[0] !== first || input[1] !== second) throw "early write";
                return 2;
            }};
            const input: any[] = [first, second, third];
            input.sort((a, b) => a.key - b.key);
            console.log(input[0] === second, input[1] === third, input[2] === first);
            """;
        Assert.Equal("true true true\n", TestHarness.RunInterpreted(source));
    }
}
