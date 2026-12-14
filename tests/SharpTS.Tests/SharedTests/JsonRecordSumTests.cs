using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class JsonRecordSumTests
{
    internal const string Kernel = """
        type Row = { label: string; amount: number };
        function encode(n: number): string {
            const rows: Row[] = [];
            for (let k = 0; k < n; k++) rows.push({ label: "row", amount: k + 1 });
            return JSON.stringify({ rows: rows });
        }
        function total(input: any, seed: any): any {
            const rows: Row[] = input.rows;
            let sum: number = seed;
            for (let i = 0; i < rows.length; ++i) sum = sum + rows[i].amount;
            return sum;
        }

        """;

    [Theory, ModeData]
    public void PreservesAdditionOrderActualTypesAndObjectIdentity(ExecutionMode mode)
    {
        const string source = Kernel + """
            const text = encode(3);
            const a: any = JSON.parse(text);
            const b: any = JSON.parse(text);
            const copy: any = { rows: a.rows.slice() };
            console.log(total(a, 0.25), total(copy, "s"), Object.is(total(JSON.parse(encode(0)), -0), -0));
            console.log(total(a, 9007199254740992) === 9007199254740996);
            a.rows[1].amount = "x";
            console.log(total(a, 0), total(copy, 0), total(b, 0));
            delete a.rows[1].amount;
            console.log(Number.isNaN(total(a, 0)));
            const revived = JSON.parse(text, (key: string, value: any): any =>
                key === "amount" && value === 2 ? "r" : value);
            console.log(total(revived, 0));
            """;
        Assert.Equal("6.25 s123 true\ntrue\n1x3 1x3 6\ntrue\n1r3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ResumesAtChangedRowAndObservesLaterMutations(ExecutionMode mode)
    {
        const string source = Kernel + """
            const data: any = JSON.parse(encode(3));
            let calls = 0;
            Object.defineProperty(data.rows[1], "amount", { get() {
                calls++;
                data.rows[0].amount = 50;
                data.rows[2] = { amount: 9 };
                return 7;
            } });
            console.log(total(data, 0), calls);
            Object.defineProperty(data.rows, "1", { get() { calls++; throw "stop"; } });
            try { total(data, 0); } catch (e) { console.log(e, calls); }
            const sparse: any = JSON.parse(encode(3));
            delete sparse.rows[1];
            try { total(sparse, 0); } catch (e) { console.log("hole"); }
            """;
        Assert.Equal("17 1\nstop 2\nhole\n", TestHarness.Run(source, mode));
    }
}
