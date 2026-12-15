using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class LoopMinMaxSuffixTests
{
    internal const string InvariantKernel = """
        function invariantMax(a: number, b: number, c: number, d: number, n: number): number {
            let total: number = 0;
            for (let i: number = 0; i < n; i++) total = total + Math.max(a, b, c, d);
            return total;
        }
        function invariantMin(a: number, b: number, n: number): number {
            let total: number = 0;
            for (let i = 0; i < n; ++i) total += Math.min(a, b);
            return total;
        }

        """;

    [Theory, ModeData]
    public void InvariantCallsKeepEachAdditionAndSignedZeroTies(ExecutionMode mode)
    {
        const string source = InvariantKernel + """
            function zeros(b: number) {
                let hi = 1, lo = 1;
                for (let i = 0; i < 2; i++) hi = Math.max(-0, b);
                for (let i = 0; i < 2; i++) lo = Math.min(0, b);
                console.log(Object.is(hi, -0), Object.is(lo, -0));
            }
            console.log(invariantMax(3, 4, 9, 1, 2.5), invariantMin(4, -2, 3));
            console.log(invariantMax(1, NaN, 3, 4, 0), invariantMin(-Infinity, 1, NaN));
            console.log(invariantMax(1, 2, 3, Infinity, 1), Number.isNaN(invariantMin(NaN, 2, 1)));
            console.log(invariantMin(0.1, 2, 10) === 0.9999999999999999);
            zeros(-0);
            zeros(0);
            """;
        Assert.Equal("27 -6\n0 0\nInfinity true\ntrue\ntrue true\nfalse false\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StableLookingReadsAndConversionsStillRunInOrder(ExecutionMode mode)
    {
        const string source = """
            let log = "";
            const input = {
                get first(): any { log += "a"; return { valueOf() { log += "A"; return 1; } }; },
                get second(): any { log += "b"; return { valueOf() { log += "B"; return 2; } }; }
            };
            function observe(n: number) {
                let total = 0;
                for (let i = 0; i < n; i++) total = total + Math.max(input.first, input.second);
                return total;
            }
            function changed(a: number, b: number) {
                let total = 0;
                for (let i = 0; i < 3; i++) {
                    total = total + Math.min(a, b);
                    a++;
                }
                return total;
            }
            console.log(observe(0), log.length, observe(2), log, changed(1, 4));
            """;
        Assert.Equal("0 0 4 abABabAB 6\n", TestHarness.Run(source, mode));
    }

    internal const string Kernel = """
        function maximum(a: number, b: number, c: number, d: number, n: number): number {
            let total: number = 0;
            for (let i = 0; i < n; i++) {
                total = total + Math.max(a + (i % 2), b, c, d);
            }
            return total;
        }
        function minimum(b: number, c: number, n: number): number {
            let total = 0;
            for (let i = 0; i < n; ++i) total += Math.min(i, b, c);
            return total;
        }

        """;

    [Theory, ModeData]
    public void VaryingAndStableWinnersKeepTripCountsAndNumberSemantics(ExecutionMode mode)
    {
        const string source = Kernel + """
            function lastMax(a: number, b: number, c: number): number {
                let last = 1;
                for (let i = 0; i < 1; i++) last = Math.max(a * i, b, c);
                return last;
            }
            function lastMin(a: number, b: number, c: number): number {
                let last = 1;
                for (let i = 0; i < 1; i++) last = Math.min(a * i, b, c);
                return last;
            }
            console.log(maximum(7, 4, 2, 3, 5), maximum(1, 2, 6, 4, 3), minimum(4, 2, 4.1));
            console.log(maximum(1, NaN, 2, 3, 0), minimum(3, 2, NaN), maximum(1, 2, 3, 4, -1));
            console.log(maximum(1, 2, 3, Infinity, 1), minimum(-Infinity, 1, 2));
            console.log(Number.isNaN(maximum(NaN, 1, 2, 3, 2)), Number.isNaN(minimum(2, NaN, 1)));
            console.log(Object.is(lastMax(-1, -0, 0), 0), Object.is(lastMax(-1, -0, -0), -0));
            console.log(Object.is(lastMin(1, 0, -0), -0), Object.is(lastMin(1, 0, 0), 0));
            """;
        Assert.Equal("37 18 7\n0 0 0\nInfinity -Infinity\ntrue true\ntrue true\ntrue true\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void EarlierWritesCapturedArgumentsAndCoercionsStayLive(ExecutionMode mode)
    {
        const string source = """
            function update(b: number, c: number) {
                let total = 0;
                for (let i = 0; i < 3; i++) total = total + Math.max(i + 0 * (b = b + 1), b, c);
                return total;
            }
            function captured(b: number, c: number) {
                const bump = () => { b++; return 0; };
                let total = 0;
                for (let i = 0; i < 3; i++) total = total + Math.max(i + bump(), b, c);
                return total;
            }
            function assigned(b: number, c: number) {
                for (let i = 0; i < 3; i++) b = Math.min(i, b, c);
                return b;
            }
            function convert(b: any, c: number, n: number) {
                let total = 0;
                for (let i = 0; i < n; i++) total = total + Math.max(i, b, c);
                return total;
            }
            let calls = 0;
            const input = { valueOf() { calls++; return calls; } };
            console.log(update(2, 0), captured(2, 0), convert(input, 0, 0), calls);
            console.log(convert(input, 0, 3), calls, assigned(5, 6));
            """;
        Assert.Equal("12 12 0 0\n6 3 0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ShadowedAndReplacedMethodsReceiveAllArguments(ExecutionMode mode)
    {
        const string shadowed = """
            function shadow(Math: any, b: number, c: number) {
                let total = 0;
                for (let i = 0; i < 2; i++) total = total + Math.min(i, b, c);
                return total;
            }
            function stableShadow(Math: any, b: number, c: number) {
                let total = 0;
                for (let i = 0; i < 2; i++) total = total + Math.max(b, c);
                return total;
            }
            console.log(shadow({ min(i: number, b: number, c: number) { return i + b + c; } }, 2, 3));
            let calls = 0;
            console.log(stableShadow({ max() { return ++calls; } }, 2, 3), calls);
            """;
        const string replaced = Kernel + InvariantKernel + """
            (Math as any).max = (x: number, y: number, z: number, w: number) => x + y + z + w;
            console.log(maximum(1, 2, 3, 4, 2), invariantMax(1, 2, 3, 4, 2));
            """;
        Assert.Equal("11\n3 2\n", TestHarness.Run(shadowed, mode));
        Assert.Equal("21 20\n", TestHarness.Run(replaced, mode));
    }
}
