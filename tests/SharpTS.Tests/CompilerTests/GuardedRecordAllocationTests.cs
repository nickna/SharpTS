using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public class GuardedRecordAllocationTests
{
    [Theory]
    [InlineData("i + 1", true, "2 number", "11 string")]
    [InlineData("other.value", false, "raw string", "raw string")]
    public void RecordConstructionPreservesTheRepresentationsOfEveryField(
        string next, bool compact, string numericNext, string stringNext)
    {
        string source = $$"""
            interface Row { index: number; next: number; label: string; values: number[]; }
            interface Other { value: number; }
            const other: Other = JSON.parse('{"value":"raw"}');
            function first(start: number, end: number): any {
                const rows: Row[] = [];
                for (let i: number = start; i < end; i++) {
                    rows.push({ index: i, next: {{next}}, label: "row" + (i % 3), values: [i, i + 1] });
                }
                return rows[0];
            }
            const input: any = JSON.parse('{"start":1,"end":2}');
            const numeric: any = first(input.start, input.end);
            console.log(numeric.next, typeof numeric.next);
            console.log(numeric.label, numeric.values.join(","), typeof numeric.index);
            input.start = "1";
            const mixed: any = first(input.start, input.end);
            console.log(mixed.next, typeof mixed.next);
            console.log(mixed.label, mixed.values.join(","), typeof mixed.index);
            """;
        var program = Compile(source).GetType("$Program")!;
        var entry = program.GetMethod("first", BindingFlags.Public | BindingFlags.Static)!;
        var numeric = Assert.Single(ReadInstructions(entry).Where(i => i.OpCode == OpCodes.Call)
            .Select(i => i.Operand).OfType<MethodInfo>(), method => method.IsPrivate &&
                method.DeclaringType == program && method.GetParameters().Select(p => p.ParameterType)
                    .SequenceEqual([typeof(double), typeof(double)]));
        Assert.Equal(compact, ConstructsCompactRecord(numeric));
        Assert.False(ConstructsCompactRecord(entry));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal($"{numericNext}\nrow1 1,2 number\n{stringNext}\nrow1 1,11 string\n",
            TestHarness.RunCompiled(source));
    }

    private static bool ConstructsCompactRecord(MethodInfo method) =>
        ReadInstructions(method).Any(i => i.OpCode == OpCodes.Newobj &&
            i.Operand?.DeclaringType?.Name.StartsWith("$CompactObjectRecord", StringComparison.Ordinal) == true);

    [Fact]
    public void OnlyAPrivateDenseRecordListAppendsDirectly()
    {
        const string source = """
            interface Row { value: number; }
            function privateRows(n: number): number {
                const rows: Row[] = [];
                for (let i = 0; i < n; i++) rows.push({value: i});
                const first = rows[0];
                return first.value + rows.length;
            }
            function extend(rows: any): void { rows.length = 3; }
            function escapedRows(n: number): number {
                const rows: Row[] = [];
                extend(rows);
                for (let i = 0; i < n; i++) rows.push({value: i});
                const first = rows[3];
                return first.value + rows.length;
            }
            console.log(privateRows(2), escapedRows(2));
            """;
        var assembly = Compile(source);
        var privateInstructions = ReadInstructions(FindFunction(assembly, "privateRows")).ToArray();
        Assert.Contains(privateInstructions, i => i.Operand is MethodBase { Name: "ArrayPush" });
        Assert.DoesNotContain(privateInstructions, i => i.Operand is MethodBase { Name: "ArrayPushOneDiscarded" });
        Assert.Contains(ReadInstructions(FindFunction(assembly, "escapedRows")),
            i => i.Operand is MethodBase { Name: "ArrayPushOneDiscarded" });
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("2 5\n", TestHarness.RunCompiled(source));
    }

    [Theory]
    [InlineData("rows.length = 4294967295;")]
    [InlineData("Object.defineProperty(Array.prototype, '0', {set(value: any) {}});")]
    [InlineData("(Array.prototype as any).push = function(value: any) { return 0; };")]
    public void ArrayShapeAndPrototypeChangesRetainGenericDispatch(string mutation)
    {
        string source = $$"""
            interface Row { value: number; }
            function collect(n: number): number {
                const rows: Row[] = [];
                {{mutation}}
                for (let i = 0; i < n; i++) rows.push({value: i});
                const item = rows[0];
                return item.value + rows.length;
            }
            """;
        Assert.DoesNotContain(ReadInstructions(FindFunction(Compile(source), "collect")),
            i => i.Operand is MethodBase { Name: "ArrayPush" });
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }
}
