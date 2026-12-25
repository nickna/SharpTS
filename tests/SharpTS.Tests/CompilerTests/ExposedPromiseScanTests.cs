using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class ExposedPromiseScanTests
{
    private const string Scans = """
        let published: Promise<null>[] = [];
        async function empty() { return null; }
        function publish(n: number) {
            const items: Promise<null>[] = [];
            for (let i = 0; i < n; i++) items[i] = empty();
            published = items;
        }
        function expose() { return published; }
        function snapshot(n: number): number {
            const batch = published;
            let count = 0;
            for (let i = 1; i < n; i++) {
                if (batch[i] !== batch[i - 1]) count++;
            }
            return count;
        }
        function parameter(batch: Promise<null>[], n: number): number {
            let count = 0;
            for (let i = 1; i < n; i++) {
                if (batch[i] !== batch[i - 1]) count++;
            }
            return count;
        }
        function byLength(): number {
            const batch = published;
            let count = 0;
            for (let i = 1; i < batch.length; i++) {
                if (batch[i - 1] === batch[i]) count++;
            }
            return count;
        }

        """;

    [Fact]
    public void NumericDispatchForALoopBoundAlsoUsesTheGuardedScan()
    {
        const string source = Scans + """
            for (const n of [4, 6]) {
                publish(n);
                expose();
                console.log(snapshot(n));
            }
            """;
        var program = Compile(source).GetType("$Program")!;
        var methods = program.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        var entry = Assert.Single(methods, method => method.Name == "snapshot");
        var numeric = Assert.Single(methods, method => method.Name == "<>numberBounds_snapshot");
        Assert.Contains(ReadInstructions(entry), i => i.OpCode == OpCodes.Call && i.Operand == numeric);
        Assert.Contains(ReadInstructions(numeric), i => i.Operand?.Name == "AsSpan");
    }

    [Fact]
    public void OnlyReadOnlyPairsUseTheGuardedScan()
    {
        const string source = Scans + """
            function mutable(batch: Promise<null>[], n: number) {
                let count = 0;
                for (let i = 1; i < n; i++) {
                    if (batch[i] !== batch[i - 1]) count++;
                    batch[i] = batch[0];
                }
                return count;
            }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        foreach (string name in new[] { "snapshot", "parameter", "byLength" })
            Assert.Contains(ReadInstructions(FindFunction(assembly, name)), i => i.Operand?.Name == "AsSpan");
        Assert.DoesNotContain(ReadInstructions(FindFunction(assembly, "mutable")), i => i.Operand?.Name == "AsSpan");
    }

    [Theory, ModeData]
    public void MutatingAnExposedBatchOnlyChangesScansOfThatArray(ExecutionMode mode)
    {
        const string source = Scans + """
            publish(8);
            const old = expose();
            console.log(snapshot(8), parameter(old, 8));
            old[2] = old[1];
            old[3] = old[1];
            console.log(snapshot(8), parameter(old, 8));
            publish(8);
            const current = expose();
            old[7] = old[6];
            console.log(snapshot(8), parameter(current, 8), parameter(old, 8));
            """;
        Assert.Equal("7 7\n5 5\n7 7 4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void BoxedLimitsKeepObservableConversionsOnEveryTest(ExecutionMode mode)
    {
        const string source = Scans + """
            function dynamicCount(n: any) {
                const batch = published;
                let count = 0;
                for (let i = 1; i < n; i++) {
                    if (batch[i] !== batch[i - 1]) count++;
                }
                return count;
            }
            let calls = 0;
            for (const n of [4, 6]) {
                publish(n);
                const a = expose();
                const limit = { valueOf() {
                    calls++;
                    a[2] = a[1];
                    return n;
                } };
                console.log(snapshot(n), dynamicCount(n), dynamicCount(limit), calls);
            }
            """;
        Assert.Equal("3 3 2 4\n5 5 4 10\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LateDuplicateThrowsAtTheFirstMatchingIndex(ExecutionMode mode)
    {
        const string source = Scans + """
            function checkSnapshot(n: number) {
                const batch = published;
                for (let i = 1; i < n; i++) {
                    if (batch[i] === batch[i - 1]) throw i;
                }
            }
            function checkParameter(batch: Promise<null>[], n: number) {
                for (let i = 1; i < n; i++) {
                    if (batch[i] === batch[i - 1]) throw i;
                }
            }
            publish(100);
            const all = expose();
            const saved = all[97];
            checkSnapshot(100);
            checkParameter(all, 100);
            all[97] = all[96];
            all[98] = all[96];
            try { checkSnapshot(100); } catch (i) { console.log("snapshot", i); }
            try { checkParameter(all, 100); } catch (i) { console.log("parameter", i); }
            all[97] = saved;
            all[98] = saved;
            try { checkSnapshot(100); } catch (i) { console.log("snapshot", i); }
            try { checkParameter(all, 100); } catch (i) { console.log("parameter", i); }
            """;
        Assert.Equal("snapshot 97\nparameter 97\nsnapshot 98\nparameter 98\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FixedRangeChecksHolesAndEvaluatesTheReturnValueOnce(ExecutionMode mode)
    {
        const string source = Scans + """
            let calls = 0;
            function mark(i: number) { calls++; return i; }
            function find(batch: Promise<null>[]) {
                for (let i = 1; i < 6; i++) {
                    if (batch[i - 1] === batch[i]) return mark(i);
                }
                return -1;
            }
            publish(6);
            const all: any = expose();
            console.log(find(all), calls);
            delete all[4];
            all[5] = undefined;
            console.log(find(all), calls);
            all[2] = all[1];
            console.log(find(all), calls);
            """;
        Assert.Equal("-1 0\n5 1\n2 2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MixedValuesAndHolesPreserveTheCountBeforeTheFirstNonPromise(ExecutionMode mode)
    {
        const string source = Scans + """
            publish(12);
            const all: any = expose();
            all[2] = all[1];
            all[4] = NaN;
            all[5] = all[4];
            all[6] = "hello";
            all[7] = ["he", "llo"].join("");
            delete all[8];
            all[9] = undefined;
            delete all[10];
            console.log(snapshot(12), parameter(all, 12));
            """;
        Assert.Equal("7 7\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FractionalBoundsAndShrinkingArraysUseTheCurrentLength(ExecutionMode mode)
    {
        const string source = Scans + """
            publish(6);
            const all = expose();
            console.log(snapshot(3.5), parameter(all, 3.5), snapshot(NaN), parameter(all, 1));
            all.length = 3;
            console.log(snapshot(6), parameter(all, 6), byLength());
            all.length = 6;
            all[5] = all[0];
            console.log(snapshot(6), parameter(all, 6), byLength());
            all.length = 0;
            console.log(byLength());
            """;
        Assert.Equal("3 3 0 0\n3 3 0\n4 4 1\n0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RepeatedScansKeepTheOriginalTaskAndItsReactionOrder(ExecutionMode mode)
    {
        const string source = Scans + """
            publish(6);
            const all = expose();
            const saved = all[4];
            saved.then(x => console.log("first", x === null));
            all[5] = saved;
            const thenable: any = { then(resolve: any) { resolve(all[5]); } };
            Promise.resolve(thenable).then(x => console.log("adopted", x === null));
            queueMicrotask(() => console.log("middle"));
            console.log(snapshot(6), parameter(all, 6), Promise.resolve(all[5]) === saved);
            all[5].then(x => console.log("last", x === null));
            """;
        Assert.Equal("4 4 true\nfirst true\nmiddle\nlast true\nadopted true\n", TestHarness.Run(source, mode));
    }
}
