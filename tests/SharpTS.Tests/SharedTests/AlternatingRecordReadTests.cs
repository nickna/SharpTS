using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class AlternatingRecordReadTests
{
    internal const string LoopSource = """
        type Point = { x: number; y: number };
        function reduce(n: number): number {
            const first: Point = { x: 1, y: 2 };
            const second: Point = { x: 3, y: 4 };
            const a: any = first;
            const b: any = second;
            a.extra = true;
            b.extra = true;
            const points: Point[] = [first, second];
            let total: number = 0;
            for (let i: number = 0; i < n; i++) {
                const { x, y } = points[i % 2];
                total = total + x + y;
            }
            return total;
        }
        """;

    [Theory, ModeData]
    public void OddTailsAndNonIntegerBounds(ExecutionMode mode)
    {
        var source = LoopSource + """

            console.log(reduce(0), reduce(1), reduce(2), reduce(3), reduce(5));
            console.log(reduce(-1), reduce(NaN), reduce(2.5));
            """;
        Assert.Equal("0 3 10 13 23\n0 0 13\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FractionalReadsKeepAdditionOrderAndNegativeZero(ExecutionMode mode)
    {
        var rounding = LoopSource.Replace("x: 1, y: 2", "x: 0, y: 1e16")
            .Replace("x: 3, y: 4", "x: -1e16, y: 0.5") + "\nconsole.log(reduce(2));";
        Assert.Equal("0.5\n", TestHarness.Run(rounding, mode));
        var zeros = LoopSource.Replace("x: 1, y: 2", "x: -0, y: -0")
            .Replace("x: 3, y: 4", "x: -0, y: -0")
            .Replace("total: number = 0", "total: number = -0")
            + "\nconsole.log(Object.is(reduce(0), -0), Object.is(reduce(3), -0));";
        Assert.Equal("true true\n", TestHarness.Run(zeros, mode));
    }

    [Theory, ModeData]
    public void DynamicWritesKeepStringAddition(ExecutionMode mode)
    {
        var source = LoopSource.Replace("b.extra = true;", "b.y = '4';")
            + "\nconsole.log(reduce(3), typeof reduce(3));";
        Assert.Equal("6412 string\n", TestHarness.Run(source, mode));
        var replacement = LoopSource.Replace("let total:", "const pair: any = points; pair[1] = { x: '3', y: 4 }; let total:")
            + "\nconsole.log(reduce(2), typeof reduce(2));";
        Assert.Equal("334 string\n", TestHarness.Run(replacement, mode));
        Assert.Equal("334 string\n", TestHarness.Run(replacement.Replace("const pair:", "let pair:"), mode));
        var splice = replacement.Replace("pair[1] = { x: '3', y: 4 };", "pair.splice(1, 1, { x: '3', y: 4 });");
        Assert.Equal("334 string\n", TestHarness.Run(splice, mode));
    }

    [Theory, ModeData]
    public void MissingFieldsAndAliasStoresStayLive(ExecutionMode mode)
    {
        var swapped = LoopSource.Replace("let total:", "a.x = 8; points.reverse(); let total:")
            + "\nconsole.log(reduce(3));";
        Assert.Equal("24\n", TestHarness.Run(swapped, mode));
        var missing = LoopSource.Replace("b.extra = true;", "delete b.y;")
            + "\nconsole.log(reduce(1), Number.isNaN(reduce(2)));";
        Assert.Equal("3 true\n", TestHarness.Run(missing, mode));
        var writes = LoopSource.Replace("const { x, y }", "b.y = i; const { x, y }")
            + "\nconsole.log(reduce(4));";
        Assert.Equal("16\n", TestHarness.Run(writes, mode));
        var replacement = LoopSource.Replace("const { x, y }",
            "points[1] = { x: i, y: 10 }; const { x, y }") + "\nconsole.log(reduce(4));";
        Assert.Equal("30\n", TestHarness.Run(replacement, mode));
    }

    [Theory, ModeData]
    public void AccessorsAndProxiesRunOnlyWhenSelected(ExecutionMode mode)
    {
        var getter = LoopSource.Replace("b.extra = true;", """
            Object.defineProperty(b, "x", { get() { console.log("get"); b.y++; return 3; } });
            """) + "\nconsole.log(reduce(0), reduce(1)); console.log(reduce(4));";
        Assert.Equal("0 3\nget\nget\n23\n", TestHarness.Run(getter, mode));
        var proxy = LoopSource.Replace("let total:", """
            points[1] = new Proxy(second, {
                get(target: any, key: string) { console.log(key); return target[key]; }
            });
            let total:
            """) + "\nconsole.log(reduce(1)); console.log(reduce(3));";
        Assert.Equal("3\nx\ny\n13\n", TestHarness.Run(proxy, mode));
    }
}
