using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class NumericFinallyTests
{
    internal const string Kernel = """
        function guarded(n: number, every: number): number {
            let sum = 0;
            for (let i = 0; i < n; i++) {
                try {
                    try { sum = sum + ((i & (every - 1)) === 0 ? i : 1); }
                    finally { sum = sum + 0; }
                } catch (error) { sum = sum - 1; }
            }
            return sum;
        }

        """;

    [Theory, ModeData]
    public void KeepsNonzeroCleanupAndNormalizesNegativeZero(ExecutionMode mode)
    {
        const string source = Kernel + """
            function increment(): number {
                let total = 0.5;
                for (let i = 0; i < 4; ++i) {
                    try { total = total + i; } finally { total = total + 2; }
                }
                return total;
            }
            function zero(value: number): number {
                let sum = -0;
                try { sum = sum + value; } finally { sum = sum + 0; }
                return 1 / sum;
            }
            console.log(guarded(0, 16), guarded(5.5, 4), increment(), zero(-0));
            """;
        Assert.Equal("0 8 14.5 Infinity\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PreservesGuestEffectsAndAbruptCompletions(ExecutionMode mode)
    {
        const string source = """
            function branch(): number {
                let sum = 0;
                outer: for (let i = 0; i < 5; ++i) {
                    try {
                        if (i === 1) continue outer;
                        if (i === 3) break outer;
                        sum = sum + i;
                    } finally { sum = sum + 10; }
                }
                return sum;
            }
            function overrideResult(): number {
                try { return 1; } finally { return 2; }
            }
            function fail(value: any): void {
                let sum = -0;
                try {
                    try { sum = sum + value; } finally { sum = sum + 0; }
                } catch (error) { console.log(error, 1 / sum); }
            }
            fail({valueOf() { throw "conversion"; }});
            console.log(branch(), overrideResult());
            """;
        Assert.Equal("conversion Infinity\n42 2\n", TestHarness.Run(source, mode));
    }
}
