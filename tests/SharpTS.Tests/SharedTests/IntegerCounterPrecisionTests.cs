using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public class IntegerCounterPrecisionTests
{
    [Theory, ModeData]
    public void StrictLimitsKeepZeroTripsFractionalTailsAndStalledCounters(ExecutionMode mode)
    {
        const string source = """
            function count(limit: number): number {
                let trips = 0;
                for (let i = 0; i < limit; ++i) trips++;
                return trips;
            }
            function end(limit: number): number {
                let total = 0;
                for (let i = 9007199254740991; i < limit; i++) {
                    total += i === 9007199254740992 ? 10 : 1;
                    if (total === 11) continue;
                    if (total > 11) break;
                }
                return total;
            }
            console.log(count(NaN), count(-Infinity), count(-0), count(-0.1), count(0.1), count(2.01));
            console.log(end(9007199254740992), end(9007199254740994), end(Infinity));
            """;
        Assert.Equal("0 0 0 0 1 3\n1 21 21\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LoopTestsObserveParameterWritesAndDynamicCoercions(ExecutionMode mode)
    {
        const string source = """
            function captured(n: number) {
                const stop = () => { n = 1; };
                let calls = 0;
                for (let i = 0; i < n; ++i) { calls++; stop(); }
                return calls;
            }
            function evaluated(n: number) {
                let calls = 0;
                for (let i = 0; i < n; ++i) { calls++; eval("n = 2"); }
                return calls;
            }
            function mapped(n: number) {
                let calls = 0;
                for (let i = 0; i < n; ++i) { calls++; arguments[0] = 3; }
                return calls;
            }
            class C {}
            function construct(n: number) {
                let calls = 0;
                for (let i = 0; i < n; ++i) { calls++; new ((n = 1), C)(); }
                return calls;
            }
            function live(n: any) {
                let calls = 0;
                for (let i = 0; i < n; ++i) calls++;
                return calls;
            }
            let reads = 0;
            const limit = { valueOf() { reads++; return reads < 3 ? 5 : 0; } };
            console.log(captured(6), evaluated(6), mapped(6), construct(6), live(limit), reads);
            """;
        Assert.Equal("1 2 3 1 2 3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void UnitStepsRoundAfterEveryUpdateInBothDirections(ExecutionMode mode)
    {
        // The counters stall at either end of the consecutive Number integers.
        // Always cap the observations independently of the loop condition.
        const string source = """
            function walk(limit: number): void {
                let calls: number = 0;
                for (let i: number = 9007199254740990; i < limit; i++) {
                    calls++;
                    if (calls === 2) continue;
                    console.log(i);
                    if (calls === 5) break;
                }
                calls = 0;
                for (let i = -9007199254740990; i >= -9007199254740992; --i) {
                    if (++calls === 5) { console.log(i); break; }
                }
                console.log(calls);
                calls = 0;
                for (let i = 9007199254740992; ; i--) {
                    if (++calls === 2) { console.log(i); break; }
                }
                calls = 0;
                for (let i = -9007199254740992; ; ++i) {
                    if (++calls === 2) { console.log(i); break; }
                }
            }
            walk(9007199254741000);
            """;
        Assert.Equal("9007199254740990\n9007199254740992\n9007199254740992\n9007199254740992\n" +
            "-9007199254740992\n5\n9007199254740991\n-9007199254740991\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StartsOutsideTheConsecutiveRangeRoundInEitherDirection(ExecutionMode mode)
    {
        const string source = """
            function run(): void {
                let calls = 0;
                for (let i = 9007199254740994; ; ++i) {
                    console.log(i);
                    if (++calls === 4) break;
                }
                calls = 0;
                for (let i = -9007199254740994; i > -9007199254741000; i--) {
                    console.log(i);
                    if (++calls === 4) break;
                }
                for (let i = 9223372036854775808; ; i++) {
                    console.log(i === 9223372036854775808);
                    break;
                }
            }
            run();
            """;
        Assert.Equal("9007199254740994\n9007199254740996\n9007199254740996\n9007199254740996\n" +
            "-9007199254740994\n-9007199254740996\n-9007199254740996\n-9007199254740996\ntrue\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NegativeZeroSurvivesInitialization(ExecutionMode mode)
    {
        const string source = """
            function run(): void {
                for (let i: number = -0; i < 2; i++) console.log(Object.is(i, -0));
            }
            run();
            """;
        Assert.Equal("true\nfalse\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CounterOffsetsRoundBeforeDecimalFormatting(ExecutionMode mode)
    {
        const string source = """
            function run(): void {
                for (let i = 1; i < 2; i++) {
                    console.log("x" + (i + 9007199254740992), (i + 9007199254740992).toString());
                }
                for (let i = 9007199254740992; ; i++) {
                    console.log((i + 1) + "x", (i + 1).toString());
                    break;
                }
            }
            run();
            """;
        Assert.Equal("x9007199254740992 9007199254740992\n9007199254740992x 9007199254740992\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ProjectedRowsReplayStalledUpdatesAndRecheckTheBound(ExecutionMode mode)
    {
        const string source = """
            interface Row { value: number; }
            function last(limit: any): number {
                const rows: Row[] = [];
                for (let i = 9007199254740990; i < limit; i++) rows.push({ value: i });
                let result = 0;
                for (let j = 0; j < rows.length; j++) {
                    const row = rows[j];
                    result = row.value;
                }
                return result;
            }
            let reads = 0;
            const bound = { valueOf(): number { reads++; return reads <= 5 ? 9007199254741000 : 0; } };
            console.log(last(bound), reads);
            """;
        Assert.Equal("9007199254740992 6\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StridedBooleanWritesPreserveFractionalBoundsAndArrayGrowth(ExecutionMode mode)
    {
        const string source = """
            function mark(n: number): number {
                const bits: boolean[] = [];
                for (let i = 0; i < 10; i++) bits.push(false);
                for (let i = 2; i < 3; i++) {
                    for (let j: number = i * i; j < n; j = j + i) bits[j] = true;
                }
                let count = 0;
                for (let k = 0; k < bits.length; k++) {
                    if (bits[k]) count++;
                }
                return bits.length * 10 + count;
            }
            console.log(mark(9), mark(6.5), mark(NaN), mark(12));
            """;
        Assert.Equal("103 102 100 114\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NestedCountersRoundTheSquareAndEachStride(ExecutionMode mode)
    {
        const string source = """
            function run(): void {
                for (let i = 100000001; i < 100000002; ++i) {
                    let calls = 0;
                    for (let j: number = i * i; j < 10000000500000000; j = j + i) {
                        if (++calls === 2) { console.log(j === 10000000300000000); break; }
                    }
                }
                for (let i = 4000000000; i < 4000000001; ++i) {
                    for (let j = i * i; ; j++) {
                        console.log(j === 16000000000000000000);
                        break;
                    }
                }
                for (let i = 1; i < 2; i++) {
                    let calls = 0;
                    for (let j = 9007199254740992; ; j = j + i) {
                        if (++calls === 3) { console.log(j); break; }
                    }
                }
            }
            run();
            """;
        Assert.Equal("true\ntrue\n9007199254740992\n", TestHarness.Run(source, mode));
    }
}
