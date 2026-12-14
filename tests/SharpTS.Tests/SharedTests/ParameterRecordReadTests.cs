using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class ParameterRecordReadTests
{
    internal const string Source = """
        type Point = { x: number; y: number };
        function pair(): Point[] { return [{ x: 1, y: 2 }, { x: 3, y: 4 }]; }
        function destructure(points: Point[], n: number): number {
            let total: number = 0;
            for (let i = 0; i < n; i++) {
                const { x, y } = points[i % 2];
                total = total + x + y;
            }
            return total;
        }
        function direct(points: Point[], n: number): number {
            let total: number = 0;
            for (let i = 0; i < n; i++) {
                const p: Point = points[i % 2];
                total = total + p.x + p.y;
            }
            return total;
        }

        """;

    [Theory, ModeData]
    public void ReadsCurrentArgumentsAndKeepsTheAdditionOrder(ExecutionMode mode)
    {
        const string source = Source + """
            const points = pair();
            console.log(destructure(points, 5), direct(points, 5), direct(points, 2.5));
            const alias = points[1];
            alias.y = 8;
            console.log(destructure(points, 3), direct(points, 3));
            const fractional = [{ x: 0, y: 1e16 }, { x: -1e16, y: 0.5 }];
            console.log(destructure(fractional, 2), direct(fractional, 2));
            """;
        Assert.Equal("23 23 13\n17 17\n0.5 0.5\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ForeignFieldValuesStillUseJavaScriptAddition(ExecutionMode mode)
    {
        const string foreign = Source + """
            const points: any = [{ x: 1, y: 2 }, { x: 3, y: "4" }];
            console.log(destructure(points, 3), direct(points, 3));
            """;
        Assert.Equal("6412 6412\n", TestHarness.Run(foreign, mode));

        const string source = Source + """
            const points: any = pair();
            points[1].y = "4";
            console.log(destructure(points, 3), typeof destructure(points, 3));
            console.log(direct(points, 3), typeof direct(points, 3));
            delete points[1].y;
            console.log(Number.isNaN(destructure(points, 2)), Number.isNaN(direct(points, 2)));
            """;
        Assert.Equal("6412 string\n6412 string\ntrue true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ProxiesAndHolesAreObservedOnlyOnSelectedIterations(ExecutionMode mode)
    {
        const string source = Source + """
            const points = pair();
            points[1] = new Proxy(points[1], {
                get(target: any, key: string) {
                    console.log(key);
                    points[0].y = 10;
                    return target[key];
                }
            });
            console.log(direct(points, 0), destructure(points, 1));
            console.log(direct(points, 3));
            delete (points as any)[1];
            console.log(direct(points, 1));
            try { destructure(points, 2); } catch (e) { console.log("hole"); }
            """;
        Assert.Equal("0 3\nx\ny\n21\n11\nhole\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void IndexedAccessorsAndMappedParametersRetainOrdinaryReads(ExecutionMode mode)
    {
        const string source = Source + """
            const points = pair();
            let calls = 0;
            Object.defineProperty(points, "1", { get() { calls++; return { x: calls, y: 0 }; } });
            console.log(direct(points, 1), calls, destructure(points, 4), calls);
            """;
        Assert.Equal("3 0 9 2\n", TestHarness.Run(source, mode));
        var mapped = Source.Replace("let total:", "arguments[0] = [{ x: 10, y: 0 }, { x: 2, y: 0 }]; let total:")
            + "console.log(direct(pair(), 3), destructure(pair(), 3));";
        Assert.Equal("22 22\n", TestHarness.Run(mapped, mode));
    }
}
