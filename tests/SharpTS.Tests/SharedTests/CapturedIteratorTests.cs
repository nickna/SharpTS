using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class CapturedIteratorTests
{
    internal const string StableSource = """
        function iterate(n: number): number {
            let current: number = 0;
            const iterable = {
                [Symbol.iterator]() { return this; },
                next() {
                    if (current < n) {
                        const value: number = current;
                        current = current + 1;
                        return { value, done: false };
                    }
                    return { value: 0, done: true };
                }
            };
            let total: number = 0;
            for (const value of iterable) total = total + value;
            return total;
        }
        """;

    [Theory, ModeData]
    public void GuardedRangeUsesTheCapturedClosureAndPublishesItsCounter(ExecutionMode mode)
    {
        string source = "let saved: any;\n" + StableSource.Replace("let total: number = 0;", """
            const alias: any = iterable;
            if (n === 4) {
                saved = alias.next;
                return -1;
            }
            if (n === 2) alias.next = saved;
            let total: number = 0;
            """).Replace("return total;", """
            console.log(current, alias.next().done);
            return total;
            """);
        source += "\niterate(4); console.log(iterate(2)); console.log(iterate(3));";
        Assert.Equal("0 true\n6\n3 true\n3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void GuardedRangeFallsBackBeforeFirstStepAndKeepsTheCapturedReplacement(ExecutionMode mode)
    {
        string source = StableSource.Replace("const iterable =", "const iterable: any =")
            .Replace("let total: number = 0;", """
            const alias: any = iterable;
            const original = alias.next;
            alias[Symbol.iterator] = function(this: any) {
                console.log("acquire");
                this.next = function(this: any) {
                    if (this !== alias) throw "receiver";
                    this.next = original;
                    const part = original.call(this);
                    console.log("step", part.value);
                    return part;
                };
                return this;
            };
            let total: number = 0;
            """);
        Assert.Equal("acquire\nstep 0\nstep 1\nstep 2\nstep 0\n3\n",
            TestHarness.Run(source + "\nconsole.log(iterate(3));", mode));
    }

    [Theory, ModeData]
    public void GuardedRangePreservesStringAdditionAndResultKeys(ExecutionMode mode)
    {
        string source = StableSource.Replace("const iterable =", "const iterable: any =")
            .Replace("let total: number = 0;", """
            const alias: any = iterable;
            alias.next = alias.next;
            let total: any = "seed";
            """).Replace("iterate(n: number): number", "iterate(n: number): any");
        Assert.Equal("seed012\n", TestHarness.Run(source + "\nconsole.log(iterate(3));", mode));
        source = source.Replace("let total: any = \"seed\";", "let total: any = 0;")
            .Replace("return { value, done: false };", "return { other: value, done: false };");
        Assert.Equal("NaN\n", TestHarness.Run(source + "\nconsole.log(iterate(3));", mode));
    }
}
