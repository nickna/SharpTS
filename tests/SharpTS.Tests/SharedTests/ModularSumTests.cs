using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public class ModularSumTests
{
    [Theory, ModeData]
    public void RunningRemainderPreservesNumberInputsAndEmptyLoops(ExecutionMode mode)
    {
        const string source = """
            function total(n: number, seed: number): number {
                let sum: number = seed;
                for (let i = 0; i < n; i++) sum = (sum + i) % 65536;
                return sum;
            }
            console.log(total(1000, 0), total(10000, 0), total(100000, 0));
            console.log(total(3.25, 0), total(4, 0.5), total(2, -3));
            console.log(total(4, 9007199254740992), total(2, Infinity));
            console.log(Object.is(total(0, -0), -0), Object.is(total(1, -0), -0));
            console.log(total(NaN, 70000), total(-1, 70000), total(1, 70000));
            """;
        Assert.Equal("40748 56568 11952\n6 6.5 -2\n6 NaN\ntrue false\n70000 70000 4464\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CoercibleBoundsAndEarlyExitsKeepTheirEffects(ExecutionMode mode)
    {
        const string source = """
            function run(limit: number): number {
                let sum = 0;
                for (let i = 0; i < limit; ++i) sum = (i + sum) % 7;
                return sum;
            }
            let reads = 0;
            const limit = { valueOf(): number { return ++reads < 5 ? 10 : 0; } };
            console.log(run(limit as any), reads);
            function partial(n: number): number {
                let sum = 2;
                for (let i = 1; i < n; i++) {
                    sum = (sum + i) % 5;
                    if (sum === 0) break;
                }
                return sum;
            }
            console.log(partial(8));
            """;
        Assert.Equal("6 5\n0\n", TestHarness.Run(source, mode));
    }
}
