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

    private const string Repeat = """
        function repeat(fn: () => number, seed: any) {
            let total: any = seed;
            let times = 4;
            for (let i = 0; i < times; i++) total = total + fn();
            return total;
        }
        function run(n: number, seed: any) {
            return repeat(() => snapshot(n), seed);
        }

        """;

    [Fact]
    public void CallbackLoopChecksTheWrapperAndKeepsTheOrdinaryCall()
    {
        const string source = Scans + Repeat + """
            publish(8);
            expose();
            console.log(run(8, 0));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var instructions = ReadInstructions(FindFunction(assembly, "repeat")).ToList();
        Assert.Contains(instructions, i => i.Operand?.Name == "TrySum");
        Assert.Contains(instructions, i => i.Operand?.Name == "InvokeMethodValue");
        var method = assembly.GetTypes().SelectMany(t => t.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance))
            .Single(m => m.Name == "TrySum");
        Assert.Contains(ReadInstructions(method), i => i.Operand?.Name == "snapshot");
    }

    [Theory, ModeData]
    public void RepeatedCallbacksReadLiveCapturesAndFallBackForOtherValues(ExecutionMode mode)
    {
        const string source = Scans + Repeat + """
            function changing() {
                let n = 3;
                const next = () => { n++; };
                function step(size: number) { next(); return snapshot(size); }
                return repeat(() => step(n), 0);
            }
            publish(8);
            const batch = expose();
            console.log(run(8, 0), run(8, "a"), changing());
            batch[4] = batch[3];
            console.log(run(8, 0.5), run(4, 0));
            const other: any = () => "x";
            console.log(repeat(other, 1));
            """;
        Assert.Equal("28 a7777 14\n24.5 12\n1xxxx\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void BareCallbackCallsKeepTheReceiversSeparateAndPublishPartialSumsOnThrow(ExecutionMode mode)
    {
        const string source = """
            "use strict";
            let calls = 0;
            function value(this: any, n: number): number {
                if (this !== undefined) throw "receiver";
                if (++calls === 7) throw "stop";
                return n;
            }
            function make(n: number) { return () => value(n); }
            function sum(this: any, fn: () => number) {
                let total: any = 0;
                let times = 4;
                for (let i = 0; i < times; i++) total = total + fn();
                console.log(this.tag, total);
            }
            function guarded(this: any, fn: () => number) {
                let total: any = 0;
                let times = 4;
                try {
                    for (let i = 0; i < times; i++) total = total + fn();
                } catch (e) { console.log(this.tag, e, total); }
            }
            const owner = { tag: "caller" };
            sum.call(owner, make(17));
            guarded.call(owner, make(2));
            sum.call(owner, make(5));
            """;
        Assert.Equal("caller 68\ncaller stop 4\ncaller 20\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CapturedSizesAfterAwaitRetainIdentityAndFifoOrder(ExecutionMode mode)
    {
        const string source = Scans + Repeat + """
            async function check() {
                for (const n of [8, 32]) {
                    publish(n);
                    await Promise.resolve();
                    const all = expose();
                    const saved = all[2];
                    saved.then(() => console.log("first"));
                    queueMicrotask(() => console.log("middle"));
                    all[3] = saved;
                    console.log(repeat(() => snapshot(n), 0), all[2] === all[3],
                        Promise.resolve(all[3]) === saved);
                    all[3].then(() => console.log("last"));
                }
            }
            check();
            """;
        Assert.Equal("24 true true\nfirst\nmiddle\nlast\n120 true true\nfirst\nmiddle\nlast\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CountsPreserveSignedZeroAndRoundingAtEveryIncrement(ExecutionMode mode)
    {
        const string source = Scans + """
            function tally(batch: Promise<null>[], seed: number) {
                let total = seed;
                for (let i = 1; i < batch.length; i++) {
                    if (batch[i] === batch[i - 1]) total++;
                }
                return total;
            }
            publish(6);
            const a: any = expose();
            console.log(Object.is(tally(a, -0), -0));
            a[2] = a[1];
            a[3] = a[2];
            a[4] = 7;
            a[5] = 7;
            console.log(tally(a, -5), tally(a, 0.25), tally(a, 9007199254740992));
            """;
        Assert.Equal("true\n-2 3.25 9007199254740992\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RepeatedScansPreserveEffectsOfEachBoundConversion(ExecutionMode mode)
    {
        const string source = Scans + Repeat + """
            publish(6);
            const a = expose();
            let calls = 0;
            const n: any = { valueOf() {
                calls++;
                if (calls === 7) a[2] = a[1];
                if (calls === 17) throw "stop";
                return 6;
            } };
            try { console.log(run(n, 0)); } catch (e) { console.log(e, calls); }
            console.log(run(6, 0));
            """;
        Assert.Equal("stop 17\n16\n", TestHarness.Run(source, mode));
    }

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
