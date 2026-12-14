using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class CounterMaskTests
{
    internal const string Kernel = """
        function masked(n: number, every: number): number {
            let sum = 0;
            for (let i = 0; i < n; i++) {
                sum = sum + ((i & (every - 1)) === 0 ? i : 1);
            }
            return sum;
        }

        """;

    [Theory, ModeData]
    public void ToInt32KeepsLowBitsAcrossSignedBoundaries(ExecutionMode mode)
    {
        const string source = Kernel + """
            function bits(n: number, mask: number): number {
                let sum = 0;
                for (let i = 0; i < n; ++i) sum = sum + (i & mask);
                return sum;
            }
            function edges(mask: number): number {
                let total = 0;
                for (let i = 2147483647; i < 2147483650; i++) total = total + (i & mask);
                for (let i = -2147483649; i < -2147483646; i++) total = total + (i & mask);
                return total;
            }
            console.log(bits(4, -1.9), bits(4, 2.75), bits(4, 4294967297), bits(4, -4294967294));
            console.log(bits(4, NaN), bits(4, Infinity), bits(4, -Infinity), bits(4, -0));
            console.log(edges(-1), edges(2147483648), edges(4294967296));
            console.log(masked(NaN, 3), masked(0, 4), masked(5.5, 4), masked(4, NaN));
            """;
        Assert.Equal("6 4 2 4\n0 0 0 0\n-4294967296 -8589934592 0\n0 0 8 6\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MutableMasksAndObservableConversionsRemainLive(ExecutionMode mode)
    {
        const string source = """
            function change(n: number, mask: number): number {
                let sum = 0;
                for (let i = 0; i < n; i++) {
                    sum = sum + (i & mask);
                    mask++;
                }
                return sum;
            }
            function read(n: number, mask: any): number {
                let sum = 0;
                for (let i = 0; i < n; i++) sum = sum + (i & mask);
                return sum;
            }
            function evaluated(n: number, mask: number): number {
                let sum = 0;
                for (let i = 0; i < n; i++) {
                    eval("mask = 2");
                    sum = sum + (i & mask);
                }
                return sum;
            }
            function shadow(n: number, mask: number): number {
                let sum = 0;
                for (let i = 0; i < n; i++) {
                    const mask = 2;
                    sum = sum + (i & mask);
                }
                return sum;
            }
            let calls = 0;
            const input = { valueOf() { calls++; if (calls === 3) throw "stop"; return 1; } };
            console.log(change(4, 0), shadow(4, 1), evaluated(4, 1), read(0, input), calls);
            try { read(4, input); } catch (e) { console.log(e, calls); }
            """;
        Assert.Equal("6 4 4 0 0\nstop 3\n", TestHarness.Run(source, mode));
    }
}
