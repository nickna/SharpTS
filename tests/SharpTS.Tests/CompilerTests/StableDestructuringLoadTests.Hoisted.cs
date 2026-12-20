using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed partial class StableDestructuringLoadTests
{
    private const string HoistedLoop = """
        type Point = { x: number; y: number };
        function hoisted(n: number): number {
            const point: Point = { x: 1, y: 2 };
            const alias: any = point;
            alias.extra = true;
            const { x, y } = point;
            let total: number = 0;
            for (let i = 0; i < n; i++) total = total + x + y;
            return total;
        }

        """;

    [Fact]
    public void HoistedLocals_ReuseTheCheckedIntegerAndOrderedDoubleLoops()
    {
        Assert.Empty(TestHarness.CompileAndVerifyOnly(HoistedLoop));
        var assembly = Compile(HoistedLoop);
        var method = FindFunction(assembly, "hoisted");
        var code = ReadInstructions(method).ToArray();
        var loops = code.Where(i => i.OpCode == OpCodes.Br && i.BranchTarget < i.Offset)
            .Select(edge => code.Where(i => i.Offset >= edge.BranchTarget && i.Offset <= edge.Offset).ToArray())
            .Take(2).ToArray();
        Assert.Equal(2, loops.Length);
        var before = code.TakeWhile(i => i.Offset < loops[0][0].Offset).ToArray();
        Assert.Contains(before, i => i.OpCode == OpCodes.Div);
        Assert.Single(before, i => i.Member?.Name == "HasPropertyDescriptors");
        Assert.All(loops, loop =>
        {
            Assert.Contains(loop, i => i.Member?.Name == "_cancelRequested");
            Assert.DoesNotContain(loop, i => i.OpCode == OpCodes.Box ||
                i.Member?.Name is "GetProperty" or "TryGetValue" or "ConvertToNumber");
        });
        // One or two accumulator additions plus the counter increment.
        Assert.Equal(2, loops[0].Count(i => i.OpCode == OpCodes.Add));
        Assert.Equal(3, loops[1].Count(i => i.OpCode == OpCodes.Add));
        var run = method.CreateDelegate<Func<double, double>>();
        Assert.Equal(300_003, run(100_001));
        var cancel = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        cancel.SetValue(null, true);
        try { Assert.Throws<OperationCanceledException>(() => run(100)); }
        finally { cancel.SetValue(null, false); }
    }

    [Theory, ModeData]
    public void HoistedLocals_PreserveOriginalReadsAndRoundAfterEveryAddition(ExecutionMode mode)
    {
        const string source = HoistedLoop + """
            function ordered(n: number, seed: number, a: number, b: number): number {
                const point: Point = { x: a, y: b };
                const alias: any = point;
                alias.extra = true;
                const { x, y } = point;
                alias.x = 9;
                let total: number = seed;
                for (let i = 0; i < n; i++) total = total + x + y;
                return total;
            }
            function repeated(n: number): number {
                const point: Point = { x: 1, y: 2 };
                const { x: a, y: b } = point;
                let total = 0;
                for (let i = 0; i < n; i++) total = total + b + a + b;
                return total;
            }
            console.log(hoisted(0), hoisted(NaN), hoisted(-2), hoisted(2.5), repeated(3));
            console.log(ordered(3, 0, 1, 2), ordered(3, 0.25, 1.25, 2.5));
            console.log(ordered(1, 1e16, -1e16, 1), ordered(2, 9007199254740991, 1, 2));
            console.log(Object.is(ordered(0, -0, 1, 2), -0), Object.is(ordered(2, -0, -0, -0), -0),
                Number.isNaN(ordered(2, 1, NaN, 2)));
            """;
        Assert.Equal("0 0 0 9 15\n9 11.5\n1 9007199254740998\ntrue true true\n", TestHarness.Run(source, mode));
    }

    [Theory]
    [InlineData("let { x, y } = point;")]
    [InlineData("const { x, y } = point; const read = () => x;")]
    public void HoistedLocals_RejectMutableOrCapturedTerms(string declaration)
    {
        string source = HoistedLoop.Replace("const { x, y } = point;", declaration);
        var method = FindFunction(Compile(source), "hoisted");
        Assert.DoesNotContain(ReadInstructions(method), i => i.OpCode == OpCodes.Div);
    }

    [Fact]
    public void HoistedLocals_RejectACapturedAccumulator()
    {
        string source = HoistedLoop.Replace("let total: number = 0;",
            "let total: number = 0; const read = () => total;");
        var method = FindFunction(Compile(source), "hoisted");
        Assert.DoesNotContain(ReadInstructions(method), i => i.OpCode == OpCodes.Div);
    }

    [Theory, ModeData]
    public void HoistedLocals_KeepConversionsAndChangesInsideTheLoop(ExecutionMode mode)
    {
        const string source = """
            type Point = { x: number; y: number };
            let calls: number = 0;
            function convert(n: number): number {
                const point: Point = { x: 1, y: 2 };
                const alias: any = point;
                alias.x = { valueOf(): number { calls++; return 1; } };
                const { x, y } = point;
                let total: number = 0;
                for (let i = 0; i < n; i++) total = total + x + y;
                return total;
            }
            function update(n: number): number {
                let { x, y } = { x: 1, y: 2 };
                let total: number = 0;
                for (let i = 0; i < n; i++) {
                    eval("x = x + 1");
                    total = total + x + y;
                }
                return total;
            }
            console.log(convert(0), calls, convert(3), calls, update(3));
            """;
        Assert.Equal("0 0 9 3 15\n", TestHarness.Run(source, mode));
    }
}
