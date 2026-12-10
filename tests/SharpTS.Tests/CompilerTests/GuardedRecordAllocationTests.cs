using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public class GuardedRecordAllocationTests
{
    [Theory]
    [InlineData("i + 1", "\"row\" + (i % 3)", "row1", true, true, "2 number", "11 string")]
    [InlineData("i + 1", "(i % 3) + \"row\"", "1row", true, true, "2 number", "11 string")]
    [InlineData("other.value", "\"row\" + (i % 3)", "row1", false, true, "raw string", "raw string")]
    [InlineData("i + 1", "\"row\" + (other.value + 1)", "rowraw1", false, false, "2 number", "11 string")]
    public void RecordConstructionPreservesTheRepresentationsOfEveryField(
        string next, string label, string expectedLabel, bool compact, bool formatsNumber, string numericNext, string stringNext)
    {
        string source = $$"""
            interface Row { index: number; next: number; label: string; values: number[]; }
            interface Other { value: number; }
            const other: Other = JSON.parse('{"value":"raw"}');
            function first(start: number, end: number): any {
                const rows: Row[] = [];
                for (let i: number = start; i < end; i++) {
                    rows.push({ index: i, next: {{next}}, label: {{label}}, values: [i, i + 1] });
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
        Assert.Equal(formatsNumber, ReadInstructions(numeric).Any(i => i.OpCode == OpCodes.Call &&
            i.Operand is MethodInfo { Name: "FormatNumber", DeclaringType.Name: "$Runtime" }));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal($"{numericNext}\n{expectedLabel} 1,2 number\n{stringNext}\n{expectedLabel} 1,11 string\n",
            TestHarness.RunCompiled(source));
    }

    private static bool ConstructsCompactRecord(MethodInfo method) =>
        ReadInstructions(method).Any(i => i.OpCode == OpCodes.Newobj &&
            i.Operand?.DeclaringType?.Name.StartsWith("$CompactObjectRecord", StringComparison.Ordinal) == true);
}
