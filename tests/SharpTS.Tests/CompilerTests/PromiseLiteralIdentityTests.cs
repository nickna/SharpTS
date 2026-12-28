using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class PromiseLiteralIdentityTests
{
    private const string Mixed = """
        const shared: Promise<number> = Promise.resolve(7);
        const alias: Promise<number> = shared;
        const other: Promise<number> = Promise.resolve(7);
        const n = 5;
        const pairs: Promise<number>[][] = [];
        const rows: { fresh: Promise<number>, cached: Promise<number> }[] = [];
        function compare() {
            for (let k = 0; k < n; k++) {
                pairs[k] = [shared, alias, other, Promise.resolve(7), Promise.resolve(7)];
            }
            let matches = 2;
            for (let j = 0; j < n; j++) {
                if (pairs[j][1] === pairs[j][0] && pairs[j][1] !== pairs[j][2] &&
                    pairs[j][3] === pairs[j][3] && pairs[j][3] !== pairs[j][4]) matches++;
            }
            return matches;
        }
        const scan = () => {
            for (let k = 0; k < 5; k++) rows[k] = { fresh: Promise.resolve(k), cached: shared };
            let found = 0;
            for (let j = 0; j < n; j++)
                if (alias === rows[j].cached && rows[j].fresh !== shared &&
                    (j === 0 || rows[j].fresh !== rows[j - 1].fresh)) found++;
            return found;
        };
        function repeat() {
            for (let k = 0; k < n; k++) rows[k] = { fresh: Promise.resolve(7), cached: other };
            let found = 0;
            for (let j = 1; j < 4; j++)
                if (rows[j].fresh === rows[j - 1].fresh || rows[j].cached === shared) found++;
            return found;
        }
        console.log(compare(), scan(), repeat(), scan());
        """;

    [Fact]
    public void DistinguishesRowsAndAllocationSitesButPreservesSharedAliases()
    {
        Assert.Equal(3, Projections(Mixed));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(Mixed));
        Assert.Equal("7 5 0 5\n", TestHarness.RunCompiledStandalone(Mixed));
    }

    [Theory]
    [InlineData("console.log(pairs[0][3] === pairs[1][3]);", "false")]
    [InlineData("const saved = pairs[1]; compare(); console.log(saved === pairs[1]);", "false")]
    [InlineData("const holder = { pairs }; console.log(holder.pairs.length);", "5")]
    [InlineData("function get() { return pairs; } console.log(get()[3][0] === shared);", "true")]
    public void AnyOtherUseKeepsTheWholeBindingMaterialized(string extra, string expected)
    {
        var source = Mixed + "\n" + extra;
        Assert.Equal(2, Projections(source));
        Assert.Equal($"7 5 0 5\n{expected}\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void FirstReadStillChecksInitializationBeforeReusingAPendingPromise()
    {
        const string source = """
            const list: Promise<number>[][] = [];
            try { console.log(count()); } catch (e) { console.log("early"); }
            const p: Promise<number> = new Promise<number>(() => {});
            function count() {
                for (let i = 0; i < 3; i++) list[i] = [p, p];
                let n = 0;
                for (let i = 0; i < 3; i++) if (list[i][0] === list[i][1]) n++;
                return n;
            }
            console.log(count());
            """;
        Assert.Equal(1, Projections(source));
        Assert.Equal("early\n3\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ComputedClassNamesCanObservePreviouslyFilledArrays()
    {
        var source = Mixed + """

            class Witness { [String(pairs.length)]() { return rows.length; } }
            console.log((new Witness() as any)["5"]());
            """;
        Assert.Equal(0, Projections(source));
        Assert.Equal("7 5 0 5\n5\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void OutOfBoundsOrInterveningWritesKeepOrdinaryReads()
    {
        var source = Mixed.Replace("j === 0 || ", "").Replace("let matches = 2;", """
            let matches = 2;
            pairs[3][0] = other;
            """).Replace("console.log(compare(), scan(), repeat(), scan());", """
            console.log(compare());
            try { scan(); } catch (e) { console.log("out of bounds"); }
            """);
        Assert.Equal(0, Projections(source));
        Assert.Equal("6\nout of bounds\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ShadowedResolveAndThenablesStillRunInOrder()
    {
        const string source = """
            const p: Promise<number> = Promise.resolve(1);
            const rows: { value: Promise<number> }[] = [];
            function fill(Promise: any) {
                for (let i = 0; i < 3; i++) rows[i] = { value: Promise.resolve(i) };
                let total = 0;
                for (let i = 0; i < 3; i++) if (rows[i].value === p) total++;
                return total;
            }
            const items: Promise<number>[][] = [];
            function effect() {
                const t: any = { then(r: any) { console.log("then"); r(1); } };
                for (let i = 0; i < 2; i++) items[i] = [Promise.resolve(t), p];
                let result = 0;
                for (let i = 0; i < 2; i++) if (items[i][0] === items[i][1]) result++;
                return result;
            }
            console.log(fill({ resolve(i: number) { console.log(i); return p; } }), effect());
            queueMicrotask(() => console.log("end"));
            """;
        Assert.Equal(0, Projections(source));
        Assert.Equal("0\n1\n2\n3 0\nthen\nthen\nend\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void RejectedInitializersRemainDistinctAndAreReportedAfterMicrotasks()
    {
        const string source = """
            const rows: Promise<number>[][] = [];
            process.on("unhandledRejection", (reason: any) => console.log("rejected", reason));
            function run() {
                for (let i = 0; i < 2; i++) rows[i] = [Promise.reject(i), Promise.resolve(i)];
                let total = 0;
                for (let i = 0; i < 2; i++) if (rows[i][0] !== rows[i][1]) total++;
                return total;
            }
            console.log(run());
            queueMicrotask(() => console.log("tick"));
            """;
        Assert.Equal(0, Projections(source));
        Assert.Equal("2\ntick\nrejected 0\nrejected 1\n", TestHarness.RunCompiledStandalone(source));
    }

    private static int Projections(string source)
    {
        var parsed = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var types = new TypeChecker().Check(parsed);
        var features = new RuntimeFeatureDetector().Detect(parsed, types);
        PromiseLiteralProjection.Register(parsed, types, features, _ => true);
        return features.PromiseLiteralFills.Count;
    }
}
