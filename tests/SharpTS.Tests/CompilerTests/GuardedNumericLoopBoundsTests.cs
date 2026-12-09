using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class GuardedNumericLoopBoundsTests
{
    private const string Kernel = """
        function sumRange(start: number, end: number): number {
            let checksum: number = 0;
            for (let item: number = start; item < end; item++) {
                let value: number = item + 1;
                checksum = (checksum + value * 2) % 97;
            }
            return checksum;
        }

        """;

    [Fact]
    public void DynamicBoundsDispatchToANativeDoubleLoop()
    {
        const string source = Kernel + """
            const message: any = JSON.parse('{"start":1,"end":3}');
            console.log(sumRange(message.start, message.end));
            """;
        var entry = FindBoxedBoundsEntry(Compile(source), "sumRange");
        Assert.Equal(new[] { typeof(object), typeof(object) },
            entry.GetParameters().Select(parameter => parameter.ParameterType));
        var entryIL = ReadInstructions(entry).ToArray();
        Assert.Equal(2, entryIL.Count(i => i.OpCode == OpCodes.Isinst && i.Operand == typeof(double)));
        var numericBody = Assert.Single(entryIL
            .Where(i => i.OpCode == OpCodes.Call)
            .Select(i => i.Operand)
            .OfType<MethodInfo>(), method => method.DeclaringType == entry.DeclaringType
                && method.ReturnType == typeof(double)
                && method.GetParameters().Select(p => p.ParameterType).SequenceEqual([typeof(double), typeof(double)]));
        Assert.True(numericBody.IsDefined(typeof(System.Diagnostics.StackTraceHiddenAttribute), inherit: false));
        var numericIL = ReadInstructions(numericBody).ToArray();
        Assert.Contains(numericIL, i => i.OpCode == OpCodes.Mul);
        Assert.Contains(numericIL, i => i.OpCode == OpCodes.Rem);
        Assert.DoesNotContain(numericIL, i => i.OpCode == OpCodes.Box ||
            i.Operand is MethodBase { Name: "JsLessThan" or "Add" or "NumericBinary" or "UpdateNumeric" });
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Theory]
    [InlineData("let i: number = 0; bound > i; i++", true, "12\n12\n")]
    [InlineData("let i: number = bound; i < 5; i++", true, "18\n72\n")]
    [InlineData("let i: number = 1; i % bound; i++", false, "10\n10\n")]
    public void OnlyOrderedCounterBoundsSelectTheNumericBody(string loop, bool guarded, string expected)
    {
        string source = $$"""
            function collect(bound: number): number {
                let sum: number = 0;
                for ({{loop}}) { sum = sum + (i + 1) * 2; }
                return sum;
            }
            const input: any = JSON.parse('{"value":3}');
            console.log(collect(input.value));
            input.value = "3";
            console.log(collect(input.value));
            """;
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Compiled));
        var entry = FindBoxedBoundsEntry(Compile(source), "collect");
        Assert.Equal(guarded, ReadInstructions(entry).Any(i => i.OpCode == OpCodes.Isinst && i.Operand == typeof(double)));
    }

    [Fact]
    public void NumericArgumentsPreserveLaterRawLocalStoresAndCopies()
    {
        const string source = """
            let reads: number = 0;
            const source: any = {};
            Object.defineProperty(source, "value", { get: () => { reads++; return "s"; } });
            function collect(start: number, end: number): number {
                let value: number = start;
                let copy: number = value;
                let result: number = 0;
                for (let i: number = start; i < end; i++) {
                    if (i === start) {
                        value = source.value;
                        let copy: number = 7;
                        result = result + copy;
                    }
                    copy = value;
                    result = result + (copy + 1);
                }
                return result;
            }
            const message: any = JSON.parse('{"start":1,"end":3}');
            console.log(collect(message.start, message.end), reads);
            """;
        Assert.Equal("7s1s1 1\n", TestHarness.Run(source, ExecutionMode.Compiled));
        var entry = FindBoxedBoundsEntry(Compile(source), "collect");
        Assert.Contains(ReadInstructions(entry), i => i.OpCode == OpCodes.Isinst && i.Operand == typeof(double));
    }

    [Theory, ModeData]
    public void MixedBoundsEvaluateBothGettersOnceAndKeepCoercionInTheLoop(ExecutionMode mode)
    {
        var modules = new Dictionary<string, string>
        {
            ["kernel.ts"] = "export " + Kernel,
            ["main.ts"] = """
                import { sumRange } from "./kernel";
                let trace: string = "";
                let start: any = 1;
                let end: any = 3;
                let failEnd: boolean = false;
                const message: any = {};
                Object.defineProperty(message, "start", { get: () => { trace += "L"; return start; } });
                Object.defineProperty(message, "end", { get: () => {
                    trace += "R";
                    if (failEnd) throw "stop";
                    return end;
                } });
                function run(): void {
                    trace = "";
                    const result = sumRange(message.start, message.end);
                    console.log(result, trace);
                }

                run();
                start = "1";
                run();
                start = { valueOf(): number { trace += "s"; return 1; } };
                end = { valueOf(): number { trace += "e"; return 3; } };
                run();
                start = 1;
                run();
                start = 0.5;
                end = 2;
                run();
                end = NaN;
                run();
                start = { valueOf(): number { trace += "s"; return 1; } };
                failEnd = true;
                try { run(); } catch (error) { console.log(error, trace); }
                """
        };
        Assert.Equal("10 LR\n28 LR\n10 LRsessee\n10 LReee\n8 LR\n0 LR\nstop LR\n",
            TestHarness.RunModules(modules, "main.ts", mode));
    }

    [Theory, ModeData]
    public void NumericBoundsPreserveSignedZeroAndDoNotNarrowFractionsOrNaN(ExecutionMode mode)
    {
        const string source = """
            function reciprocalRange(start: number, end: number): number {
                let total: number = 0;
                for (let i: number = start; i < end; i++) {
                    total = total + 1 / i;
                }
                return total;
            }
            function run(message: any): number { return reciprocalRange(message.start, message.end); }
            console.log(run({ start: -0, end: 1 }), run({ start: 0, end: 1 }));
            console.log(run({ start: 0.5, end: 1 }), run({ start: NaN, end: 1 }));
            """;
        Assert.Equal("-Infinity Infinity\n2 0\n", TestHarness.Run(source, mode));
    }

    private static MethodInfo FindBoxedBoundsEntry(Assembly assembly, string name) =>
        Assert.Single(assembly.GetType("$Program")!.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static),
            method => method.Name.EndsWith(name, StringComparison.Ordinal)
                && method.GetParameters().All(p => p.ParameterType == typeof(object)));
}
