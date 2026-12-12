using System.Reflection;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.TypeSystem;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public class LocalRecordNumericArrayTests
{
    private const string Kernel = """
        interface Item { value: number; values: number[]; }
        function checksum(n: number): number {
            const items: Item[] = [];
            for (let i: number = 0; i < n; i++) items.push({ value: i, values: [i, i+1, i+2, i+3] });
            let sum: number = 0;
            for (let i: number = 0; i < items.length; i++) {
                const item: Item = items[i];
                sum = sum + item.value + item.values[0] + item.values[3];
            }
            return sum;
        }
        """;

    [Fact]
    public void LocalRecordKernel_ReducesAllocationWithoutChangingWork()
    {
        var statements = new Parser(new Lexer(Kernel).ScanTokens()).ParseOrThrow();
        var map = new TypeChecker().Check(statements);
        var compiler = new ILCompiler("NumericRecords" + Guid.NewGuid().ToString("N"));
        compiler.Compile(statements, map, new DeadCodeAnalyzer(map).Analyze(statements));
        var assembly = Assembly.Load(compiler.SaveToBytes());
        var fn = assembly.GetType("$Program")!.GetMethod("checksum")!.CreateDelegate<Func<double, double>>();
        for (int i = 0; i < 20; i++) Assert.Equal(1501500, fn(1000));
        long start = GC.GetAllocatedBytesForCurrentThread();
        double sum = fn(20_000);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(600_030_000, sum);
        // A double per row would allocate a 160 KB large object on every call.
        Assert.InRange(allocated, 0, 1_024);
        Assert.Empty(TestHarness.CompileAndVerifyOnly(Kernel));
    }

    [Fact]
    public void ProjectionReplaysSuccessiveNumberIncrementsFromTheActualFirstRow()
    {
        const string source = """
            interface Row { values: number[]; }
            function last(start: number, end: number): number {
                const rows: Row[] = [];
                for (let i: number = start; i < end; i++) rows.push({values: [i]});
                let result: number = -1;
                for (let j = 0; j < rows.length; j++) {
                    const row = rows[j];
                    result = row.values[0];
                }
                return result;
            }
            """;
        var method = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(source), "last");
        var last = method.CreateDelegate<Func<double, double, double>>();
        Assert.DoesNotContain(method.GetMethodBody()!.LocalVariables, v => v.LocalType == typeof(List<double>));
        Assert.Equal(BitConverter.DoubleToInt64Bits(-0d), BitConverter.DoubleToInt64Bits(last(-0d, 1)));
        // A single addition would round to the next double above 4.
        double seed = Math.ScaleB(5, -53);
        Assert.NotEqual(4d, seed + 4);
        Assert.Equal(4d, last(seed, 5));
        Assert.Equal(2.25, last(-1.75, 2.5));
        Assert.Equal(-1d, last(double.NaN, 1));
        Assert.Equal(-1d, last(2, 2));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Theory, ModeData]
    public void ProjectedLengthCountsActualPushesWithAChangingBound(ExecutionMode mode)
    {
        const string source = """
            interface Row { value: number; }
            function collect(end: any): number {
                const rows: Row[] = [];
                for (let i: number = 1; i < end; i++) rows.push({value: i});
                let sum: number = 0;
                for (let j = 0; j < rows.length; j++) {
                    const row = rows[j];
                    sum = sum + row.value;
                }
                return sum;
            }
            let calls = 0;
            const bound = { valueOf(): number { calls++; return calls <= 3 ? 99 : 0; } };
            console.log(collect(bound), calls);
            """;
        Assert.Equal("6 4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void TraversalPreservesRawBoundsAndRowFieldOrder(ExecutionMode mode)
    {
        const string source = """
            interface Row { label: string; offsets: number[]; first: number; }
            function first(start: number, end: number): any {
                const rows: Row[] = [];
                for (let k: number = start; k < end; k++) {
                    rows.push({label: "k" + k, offsets: [k + 1, k], first: k});
                }
                for (let k: number = 0; k < rows.length; k++) {
                    const row = rows[k];
                    return row.label + "/" + row.first + "/" + row.offsets[0] + "/" + k;
                }
                return "empty";
            }
            console.log(first(1.5, 3), first("1" as any, 3), first(9, 3));
            """;
        Assert.Equal("k1.5/1.5/2.5/0 k1/1/11/0 empty\n", TestHarness.Run(source, mode));
    }

    [Theory]
    [InlineData("i <= items.length", "i", "0")]
    [InlineData("i < items.length", "i + 1", "0")]
    [InlineData("i < items.length", "i", "4")]
    [InlineData("i < items.length", "i", "n - 1")]
    public void ProjectedTraversalRequiresInBoundsRowAndElement(string condition, string rowIndex, string fieldIndex)
    {
        string source = Kernel.Replace("i < items.length", condition)
            .Replace("= items[i]", $"= items[{rowIndex}]")
            .Replace("item.values[0]", $"item.values[{fieldIndex}]");
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var map = new TypeChecker().Check(statements);
        Assert.Empty(new RuntimeFeatureDetector().Detect(statements, map).ProjectedRecordLists);
    }

    [Theory, ModeData]
    public void ProjectionUsesTheProducerEvenWhenItShadowsAParameter(ExecutionMode mode)
    {
        const string source = """
            const k: number = 10000;
            interface Row { values: number[]; }
            function sum(k: number, start: number, end: number): number {
                const rows: Row[] = [];
                for (let k: number = start; k < end; k++) rows.push({values: [k, k % 4]});
                let result: number = k;
                for (let k: number = 0; k < rows.length; k++) {
                    const row = rows[k];
                    result = result + row.values[0] + row.values[1] + k;
                }
                return result + k;
            }
            console.log(sum(100, -1.5, 1), k);
            """;
        Assert.Equal("200 10000\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NumericAnnotation_DoesNotCoerceOpaqueLiteralElements(ExecutionMode mode)
    {
        const string source = """
            interface Input { value: number; }
            interface Item { value: number; values: number[]; }
            function read(input: Input): any {
                const items: Item[] = [];
                items.push({ value: 0, values: [input.value, 2] });
                const item = items[0];
                return item.values[0];
            }
            const input: any = { value: "changed" };
            console.log(read(input), typeof read(input));
            """;
        Assert.Equal("changed string\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void WidePrivateRecordReadsALateElementAndReusesIt()
    {
        const string source = """
            interface Row { x: number; cells: number[]; }
            function total(n: number): number {
                const rows: Row[] = [];
                for (let i: number = 0; i < n; i++) {
                    rows.push({ x: i, cells: [0,1,2,3,4,5,6,7,8,i+10] });
                }
                let sum: number = 0;
                for (let j: number = 0; j < rows.length; j++) {
                    const row = rows[j];
                    sum = sum + row.x + row.cells[9] + row.cells[9];
                }
                return sum;
            }
            console.log(total(3));
            """;
        var method = StableNumericHotPathTests.Compile(source).GetType("$Program")!.GetMethod("total")!;
        Assert.DoesNotContain(method.GetMethodBody()!.LocalVariables, v => v.LocalType == typeof(List<double>));
        Assert.Equal("69\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Theory]
    [InlineData("const value: number = 'changed' as any;", "changed string\n")]
    [InlineData("let value: number = 1; value = 'changed' as any;", "changed string\n")]
    [InlineData("let value: number = 1; value = undefined as any;", "undefined undefined\n")]
    [InlineData("for (let value: number = 0; value < 1; value++) {} const value: number = 'changed' as any;", "changed string\n")]
    public void BoxedNumericLocal_PreservesItsRuntimeValue(string declaration, string expected)
    {
        string source = "interface Item { value: number; values: number[]; } function read(): any {" + declaration + """
                const items: Item[] = [];
                items.push({ value: 0, values: [value, 2] });
                const item = items[0];
                return item.values[0];
            }
            console.log(read(), typeof read());
            """;
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Interpreted));
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Compiled));
    }

    [Theory]
    [InlineData("delete item.values[0];", "undefined\n")]
    [InlineData("item.values[0]++;", "2\n")]
    [InlineData("++item.values[0];", "2\n")]
    public void MutationTargets_AreNotMistakenForIndexedReads(string mutation, string expected)
    {
        string source = """
            interface Item { value: number; values: number[]; }
            function read(): any {
                const items: Item[] = [];
                items.push({ value: 0, values: [1, 2] });
                const item = items[0];
            """ + mutation + "return item.values[0]; } console.log(read());";
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var map = new TypeChecker().Check(statements);
        Assert.Empty(new RuntimeFeatureDetector().Detect(statements, map).LocalRecordNumericArrays);
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Interpreted));
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Compiled));
    }

    [Theory, ModeData]
    public void EscapingArray_PreservesIdentityAndDynamicMutation(ExecutionMode mode)
    {
        const string source = """
            interface Item { value: number; values: number[]; }
            function make(): number[] {
                const items: Item[] = [];
                items.push({ value: 1, values: [1, 2, 3, 4] });
                const item = items[0];
                return item.values;
            }
            const a = make(); const b: any = a;
            b[0] = "changed";
            console.log(a === b, a[0], a.length);
            delete b[1]; b.length = 6;
            console.log(1 in a, a[1], a.length);
            console.log(JSON.stringify(a));
            """;
        Assert.Equal("true changed 4\nfalse undefined 6\n[\"changed\",null,3,4,null,null]\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NumericReads_PreserveSpecialNumbersAndInvalidIndices(ExecutionMode mode)
    {
        const string source = """
            interface Item { value: number; values: number[]; }
            function read(index: number): any {
                const items: Item[] = [];
                items.push({ value: 0, values: [-0, 0 / 0, 1 / 0, 3] });
                const item = items[0];
                return item.values[index];
            }
            console.log(Object.is(read(0), -0), Number.isNaN(read(1)), read(2));
            console.log(read(-1), read(0.5), read(4), read(4294967296), read(NaN), read(Infinity));
            """;
        Assert.Equal("true true Infinity\nundefined undefined undefined undefined undefined undefined\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CapturedOrMutatedRecords_RetainGeneralArrayBehavior(ExecutionMode mode)
    {
        const string source = """
            interface Item { value: number; values: number[]; }
            function run(): number {
                const items: Item[] = [];
                items.push({ value: 1, values: [1, 2, 3] });
                const item = items[0];
                const mutate = () => { item.values[0] = 9; };
                mutate();
                const mapped = item.values.map((v: number) => v + 1);
                Object.defineProperty(item.values, "1", { get: () => 8 });
                return item.values[0] + item.values[1] + mapped[0];
            }
            console.log(run());
            """;
        Assert.Equal("27\n", TestHarness.Run(source, mode));
    }
}
