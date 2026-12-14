using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class LoopMathConversionTests
{
    internal const string Kernel = """
        function minimum(a: any, b: any, n: number): number {
            let total: number = 0;
            for (let i = 0; i < n; i++) {
                const selected: any = (i % 2) === 0 ? a : b;
                total = total + Math.min(selected, 7);
            }
            return total;
        }

        """;

    [Theory, ModeData]
    public void PrimitiveStringsKeepNumberSemanticsAndActualValues(ExecutionMode mode)
    {
        const string source = Kernel + """
            console.log(minimum(8, "5", 3), minimum("  ", "0x4", 4));
            console.log(minimum(null, "2", 3), minimum("Infinity", "-Infinity", 2));
            console.log(Number.isNaN(minimum("!", "3", 4)), Number.isNaN(minimum(undefined, "2", 3)));
            function zeros(s: any) {
                let lo = 0;
                let hi = 0;
                for (let i = 0; i < 3; i++) {
                    lo = Math.min(s, 0);
                    hi = Math.max(-0, s);
                }
                console.log(Object.is(lo, -0), Object.is(hi, -0));
            }
            zeros("-0");
            zeros("0");
            const choices: any[] = ["2", "3", "4", "2", null, "5", "3"];
            let total = 0;
            for (let j = 0; j < choices.length; j++) total += Math.max(-1, choices[j]);
            console.log(total);
            """;
        Assert.Equal("19 8\n2 -Infinity\ntrue true\ntrue true\nfalse false\n19\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ObjectsStillConvertAtEachUseAfterArgumentsAreEvaluated(ExecutionMode mode)
    {
        const string source = Kernel + """
            let calls = 0;
            const changing: any = { valueOf() { calls++; return calls; } };
            console.log(minimum(changing, "3", 5), calls);
            const bad: any = { valueOf() { throw "boom"; } };
            console.log(minimum(bad, bad, 0), minimum("4", bad, 1));
            try { minimum("4", bad, 2); } catch (e) { console.log(e); }
            try { minimum(1n, 3, 1); } catch (e) { console.log(e instanceof TypeError); }
            try { minimum("1", Symbol("x"), 2); } catch (e) { console.log(e instanceof TypeError); }
            let trace = "";
            let input: any = "4";
            function next(): any {
                trace += "a";
                input = { valueOf() { trace += "b"; return 9; } };
                return "5";
            }
            for (let i = 0; i < 3; i++) console.log(Math.max(input, next()), trace);
            """;
        Assert.Equal("12 3\n0 4\nboom\ntrue\ntrue\n5 a\n9 aab\n9 aabab\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MutatedMathReceivesUnconvertedArguments(ExecutionMode mode)
    {
        const string source = Kernel + """
            (Math as any).min = function(a: any, b: any) {
                console.log(typeof a, a);
                return b;
            };
            console.log(minimum("5", 3, 3));
            """;
        Assert.Equal("string 5\nnumber 3\nstring 5\n21\n", TestHarness.Run(source, mode));
    }
}
