using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class DirectRecordReadTests
{
    internal const string DirectLoopSource = """
        type Point = { x: number; y: number };
        function reduce(n: number): number {
            const point: Point = { x: 1, y: 2 };
            const alias: any = point;
            alias.extra = true;
            let total: number = 0;
            for (let i = 0; i < n; i++) total = total + point.x + point.y;
            return total;
        }
        """;

    [Theory, ModeData]
    public void DirectReads_RespectRoundingOrderAndNegativeZero(ExecutionMode mode)
    {
        var source = DirectLoopSource.Replace("x: 1, y: 2", "x: -1e16, y: 0.5")
            .Replace("total: number = 0", "total: number = 1e16") + "\nconsole.log(reduce(1));";
        Assert.Equal("0.5\n", TestHarness.Run(source, mode));
        var negative = DirectLoopSource.Replace("x: 1, y: 2", "x: -0, y: -0")
            .Replace("total: number = 0", "total: number = -0") + "\nconsole.log(Object.is(reduce(2), -0));";
        Assert.Equal("true\n", TestHarness.Run(negative, mode));
    }

    [Theory, ModeData]
    public void DirectReads_KeepLiveEffectsAndZeroTripBehavior(ExecutionMode mode)
    {
        var source = DirectLoopSource.Replace("alias.extra = true;", """
            delete alias.x;
            Object.setPrototypeOf(alias, {
                get x(): number { console.log("read"); alias.y++; return 1; }
            });
            """) + "\nconsole.log(reduce(0)); console.log(reduce(2));";
        Assert.Equal("0\nread\nread\n9\n", TestHarness.Run(source, mode));
        var writes = DirectLoopSource.Replace("total = total + point.x + point.y;",
            "{ alias.y = i; total = total + point.x + point.y; }") + "\nconsole.log(reduce(3));";
        Assert.Equal("6\n", TestHarness.Run(writes, mode));
    }

    public static IEnumerable<object[]> StringWrites()
    {
        foreach (var mode in ExecutionModes.All)
        {
            yield return [mode[0], "alias.y = '2';"];
            yield return [mode[0], "alias.y &&= '2';"];
            yield return [mode[0], "alias['y'] += '';"];
            yield return [mode[0], "Object.defineProperty(alias, 'y', { get() { return '2'; } });"];
        }
    }

    [Theory, MemberData(nameof(StringWrites))]
    public void DirectReads_DynamicStringStillConcatenates(ExecutionMode mode, string write)
    {
        var source = DirectLoopSource.Replace("alias.extra = true;", write)
            + "\nconsole.log(reduce(2), typeof reduce(2));";
        Assert.Equal("1212 string\n", TestHarness.Run(source, mode));
    }
}
