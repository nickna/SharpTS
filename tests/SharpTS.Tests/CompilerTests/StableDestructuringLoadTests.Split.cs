using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed partial class StableDestructuringLoadTests
{
    private const string SplitLoop = """
        type Point = { x: number; y: number };
        function split(n: number): number {
            const point: Point = { x: 1, y: 2 };
            let total: number = 0;
            for (let i: number = 0; i < n; i++) {
                const { x, y } = point;
                total = total + x;
                total = total + y;
            }
            return total;
        }

        """;

    [Fact]
    public void SplitUpdates_ReadEachFieldOnceBeforeThePolledNumericLoops()
    {
        Assert.Empty(TestHarness.CompileAndVerifyOnly(SplitLoop));
        var assembly = Compile(SplitLoop);
        var method = FindFunction(assembly, "split");
        var code = ReadInstructions(method).ToArray();
        var loops = code.Where(i => i.BranchTarget < i.Offset && i.OpCode == OpCodes.Br)
            .Select(edge => code.Where(i => i.Offset >= edge.BranchTarget && i.Offset <= edge.Offset).ToArray())
            .Take(2).ToArray();
        Assert.Equal(2, loops.Length);
        var before = code.TakeWhile(i => i.Offset < loops[0][0].Offset).ToArray();
        Assert.Contains(before, i => i.OpCode == OpCodes.Div);
        Assert.Equal(2, before.Count(i => i.OpCode == OpCodes.Ldfld &&
            i.Member?.DeclaringType?.Name.StartsWith("$CompactObjectRecord", StringComparison.Ordinal) == true));
        Assert.All(loops, loop =>
        {
            Assert.Contains(loop, i => i.OpCode == OpCodes.Volatile);
            Assert.DoesNotContain(loop, i => i.OpCode == OpCodes.Ldfld || i.OpCode == OpCodes.Isinst ||
                i.Member?.Name is "ShouldAutoAwaitPromise" or "GetProperty" or "TryGetValue");
        });
        // The floating loop has two ordered additions plus the counter update.
        Assert.Equal(3, loops[1].Count(i => i.OpCode == OpCodes.Add));
        var run = method.CreateDelegate<Func<double, double>>();
        Assert.Equal(300_003, run(100_001));
        var cancel = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        cancel.SetValue(null, true);
        try { Assert.Throws<OperationCanceledException>(() => run(100)); }
        finally { cancel.SetValue(null, false); }
    }

    [Theory, ModeData]
    public void SplitUpdates_PreserveEveryRoundingStepAndTheOrderOfRenamedFields(ExecutionMode mode)
    {
        const string source = SplitLoop + """
            function ordered(n: number, seed: number, a: number, b: number): number {
                const point: Point = { x: b, y: a };
                let total: number = seed;
                for (let i = 0; i < n; i++) {
                    const { x: second, y: first } = point;
                    total = total + first;
                    total = total + second;
                }
                return total;
            }
            function three(n: number): number {
                const point = { x: 1, y: 1e16, z: -1e16 };
                let total = 0;
                for (let i = 0; i < n; i++) {
                    const { x, y, z } = point;
                    total = total + y;
                    total = total + z;
                    total = total + x;
                }
                return total;
            }
            console.log(split(0), split(3), split(1.5), three(3));
            console.log(ordered(1, 1e16, -1e16, 1), ordered(2, 9007199254740991, 1, 2));
            console.log(ordered(3, 0.25, 1.25, 2.5), Object.is(ordered(0, -0, 1, 2), -0),
                Object.is(ordered(3, -0, -0, -0), -0));
            """;
        Assert.Equal("0 9 6 1\n1 9007199254740998\n11.5 true true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SplitUpdates_KeepInterveningWritesAndDistinctBindings(ExecutionMode mode)
    {
        string captured = SplitLoop.Replace("for (let", "const read = () => total; for (let")
            .Replace("return total;", "return read();") + "console.log(split(3));";
        Assert.Equal("9\n", TestHarness.Run(captured, mode));

        const string source = """
            function writes(n: number) {
                const point = { x: 1, y: 2 };
                const alias = point;
                let total = 0;
                const read = () => total;
                for (let i = 0; i < n; i++) {
                    const { x, y } = point;
                    total = total + x;
                    alias.x = read();
                    total = total + y;
                }
                return read();
            }
            function distinct(n: number) {
                const point = { x: 1, y: 2 };
                let total = 0;
                let other = 10;
                for (let i = 0; i < n; i++) {
                    const { x, y } = point;
                    other = other + x;
                    total = total + y;
                }
                console.log(total, other);
            }
            function shadow(n: number) {
                const point = { x: 1, y: 2 };
                let total = 5;
                for (let i = 0; i < n; i++) {
                    const { x, y } = point;
                    let total = 10;
                    total = total + x;
                    total = total + y;
                }
                return total;
            }
            console.log(writes(3), shadow(3));
            distinct(3);
            """;
        Assert.Equal("12 5\n6 13\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SplitUpdates_KeepDescriptorsProxiesAndStringAdditionObservable(ExecutionMode mode)
    {
        var materialized = SplitLoop.Replace("let total: number = 0;", """
            const other: any = point;
            other.y = "2";
            let total: number = 0;
            """) + "console.log(split(2));";
        Assert.Equal("1212\n", TestHarness.Run(materialized, mode));

        const string source = """
            function read(point: any, n: number) {
                let total: any = 0;
                for (let i = 0; i < n; i++) {
                    const { x, y } = point;
                    total = total + x;
                    total = total + y;
                }
                return total;
            }
            const point = { x: 1, y: 2 };
            let calls = 0;
            Object.defineProperty(point, "x", { get() { return ++calls; } });
            let log = "";
            const proxy = new Proxy(point, { get(t: any, k: string) { log += k; return t[k]; } });
            console.log(read(proxy, 0), calls, read(proxy, 2), calls, log);
            console.log(read({ x: 1, y: "2" }, 2));
            """;
        Assert.Equal("0 0 7 2 xyxy\n1212\n", TestHarness.Run(source, mode));
    }
}
