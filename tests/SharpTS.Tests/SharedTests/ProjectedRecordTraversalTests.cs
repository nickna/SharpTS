using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public class ProjectedRecordTraversalTests
{
    internal const string LastRow = """
        interface Row { values: number[]; }
        function last(start: number, end: number): number {
            const rows: Row[] = [];
            for (let i: number = start; i < end; i++) rows.push({values: [i]});
            let result: number = -1;
            for (let j = 0; j < rows.length; j++) {
                const row = rows[j];
                result = row.values[0];
            }
            return result;
        }
        """;

    [Theory, ModeData]
    public void TraversalPreservesTheFirstRowAndSuccessiveNumberIncrements(ExecutionMode mode)
    {
        const string source = LastRow + "\n" + """
            console.log(Object.is(last(-0, 1), -0));
            // Adding 4 once to this seed rounds up, while four increments land on 4.
            const seed = 5.551115123125783e-16;
            console.log(seed + 4 > 4, last(seed, 5) === 4);
            console.log(last(-1.75, 2.5));
            console.log(last(NaN, 1), last(2, 2));
            """;
        Assert.Equal("true\ntrue true\n2.25\n-1 -1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ProjectedLengthCountsActualPushesWithAChangingBound(ExecutionMode mode)
    {
        const string source = """
            interface Row { value: number; }
            function collect(end: any): number {
                const rows: Row[] = [];
                for (let i: number = 1; i < end; i++) rows.push({value: i});
                let sum: number = 0;
                for (let j = 0; j < rows.length; j++) {
                    const row = rows[j];
                    sum = sum + row.value;
                }
                return sum;
            }
            let calls = 0;
            const bound = { valueOf(): number { calls++; return calls <= 3 ? 99 : 0; } };
            console.log(collect(bound), calls);
            """;
        Assert.Equal("6 4\n", TestHarness.Run(source, mode));
    }
}
