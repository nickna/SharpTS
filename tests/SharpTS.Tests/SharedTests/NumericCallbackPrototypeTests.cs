using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class NumericCallbackPrototypeTests
{
    [Theory, ModeData]
    public void DirectStringCallStillReceivesRawAliasedElements(ExecutionMode mode)
    {
        const string source = """
            function read(s: string) { return s.charCodeAt(0); }
            const names: string[] = ["ok"];
            const alias: any = names;
            alias[0] = { charCodeAt: () => 777 };
            console.log(read(names[0]));
            const copy = names[0];
            console.log(read(copy));
            """;
        Assert.Equal("777\n777\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SortConvertsCallbackResultsBeforeComparing(ExecutionMode mode)
    {
        const string source = """
            const values = [3, 1, 2];
            values.sort((a: number, b: number): any => String(a - b));
            console.log(values.join(","));
            values.sort((a: number, b: number): any => ({ valueOf: () => b - a }));
            console.log(values.join(","));
            try {
                values.sort((a: number, b: number): any => 1n);
            } catch (e) {
                console.log(e instanceof TypeError);
            }
            """;
        Assert.Equal("1,2,3\n3,2,1\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReplacedMapRunsBeforeFilterAndReduce(ExecutionMode mode)
    {
        const string source = """
            (Array.prototype as any).map = function(cb: any) { return [12, 14]; };
            function pipeline(n: number): number {
                const data: number[] = [];
                for (let i: number = 0; i < n; i++) { data.push(i); }
                const mapped = data.map((x: number): number => x * 2);
                const filtered = mapped.filter((x: number): boolean => x % 4 === 0);
                return filtered.reduce((s: number, x: number): number => s + x, 0);
            }
            console.log(pipeline(10));
            console.log([1, 2].map((x: number) => x).join(","));
            """;
        Assert.Equal("12\n12,14\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReplacedCharCodeAtIsObservedByDirectStringCalls(ExecutionMode mode)
    {
        const string source = """
            (String.prototype as any).charCodeAt = function(i: number) { return "raw" + i; };
            function code(s: string): number { return s.charCodeAt(1); }
            function accumulated(): number {
                let text: string = "";
                text = text + "abc";
                return text.charCodeAt(2);
            }
            console.log(code("abc"));
            console.log(accumulated());
            """;
        Assert.Equal("raw1\nraw2\n", TestHarness.Run(source, mode));
    }
}
