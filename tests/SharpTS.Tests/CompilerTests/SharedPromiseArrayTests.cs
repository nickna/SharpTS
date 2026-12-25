using System.Reflection;
using System.Runtime.InteropServices;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class SharedPromiseArrayTests
{
    private const string Measure = """
        async function empty() { return null; }
        const shared = empty();
        async function measure(n: number): Promise<number> {
            const items: Promise<null>[] = [];
            for (let i = 0; i < n; i++) items[i] = shared;
            let count = 0;
            for (let i = 1; i < n; i++) {
                if (items[i] === items[i - 1]) count++;
            }
            return count;
        }

        """;

    private static bool UsesDenseFill(MethodInfo method) => ReadInstructions(method).Any(i =>
        i.Operand is MethodInfo { Name: nameof(CollectionsMarshal.SetCount) } call &&
        call.DeclaringType == typeof(CollectionsMarshal));

    [Fact]
    public void SharedFillAndScanPreserveFractionalBoundsAndFreshAsyncResults()
    {
        const string source = Measure + """
            const first = measure(100);
            const second = measure(100);
            console.log(first !== second);
            first.then(console.log);
            measure(-1).then(console.log);
            measure(NaN).then(console.log);
            measure(0).then(console.log);
            measure(1).then(console.log);
            measure(3.5).then(console.log);
            second.then(console.log);
            """;
        Assert.True(UsesDenseFill(FindFunction(Compile(source), "$asyncCore$measure")));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true\n99\n0\n0\n0\n0\n3\n99\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void PublishedArraysKeepTheOriginalPendingPromiseAndReactionOrder(ExecutionMode mode)
    {
        const string source = """
            let finish: any;
            const shared = new Promise<number>(resolve => { finish = resolve; });
            let batch: Promise<number>[] = [];
            function publish(n: number) {
                const items: Promise<number>[] = [];
                for (let i = 0; i < n; i++) items[i] = shared;
                batch = items;
                let count = 0;
                for (let i = 1; i < n; i++) if (items[i] === items[i - 1]) count++;
                return count;
            }
            console.log(publish(100), batch.length, new Set(batch).size, batch[0] === shared);
            const earlier = batch;
            console.log(publish(3.5), earlier !== batch, Promise.resolve(batch[3]) === shared);
            earlier[0].then(x => console.log("first", x));
            batch[3].then(x => console.log("second", x));
            batch[0] = Promise.resolve(0);
            console.log(earlier[0] === shared, batch[0] === shared);
            queueMicrotask(() => console.log("before"));
            finish(17);
            queueMicrotask(() => console.log("after"));
            earlier[99].then(x => console.log("last", x));
            """;
        if (mode == ExecutionMode.Compiled)
            Assert.True(UsesDenseFill(FindFunction(Compile(source), "publish")));
        Assert.Equal("99 100 1 true\n3 true true\ntrue false\nbefore\nfirst 17\nsecond 17\nafter\nlast 17\n",
            TestHarness.Run(source, mode));
    }

    [Fact]
    public void EmptyLoopDoesNotReadAnUninitializedBinding()
    {
        const string source = """
            console.log(fill(0), fill(-1), fill(NaN));
            try { fill(1); } catch (e) { console.log("uninitialized"); }
            const shared: Promise<number> = Promise.resolve(1);
            function fill(n: number) {
                const a: Promise<number>[] = [];
                for (let i = 0; i < n; i++) a[i] = shared;
                return a.length;
            }
            console.log(fill(2));
            """;
        Assert.True(UsesDenseFill(FindFunction(Compile(source), "fill")));
        Assert.Equal("0 0 0\nuninitialized\n2\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void PromiseAnnotationDoesNotGuaranteeReferenceEquality()
    {
        const string source = """
            const value: any = NaN;
            const shared: Promise<number> = value;
            function count(n: number) {
                const items: Promise<number>[] = [];
                for (let i = 0; i < n; i++) items[i] = shared;
                let same = 0;
                for (let i = 1; i < n; i++) if (items[i] === items[i - 1]) same++;
                return same;
            }
            console.log(count(100));
            """;
        Assert.True(UsesDenseFill(FindFunction(Compile(source), "count")));
        Assert.Equal("0\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void ReevaluateChangingSourcesAndReadReplacedSlots(ExecutionMode mode)
    {
        const string source = """
            const first: Promise<number> = Promise.resolve(1);
            const second = Promise.resolve(2);
            let current = first;
            function fill(n: number) {
                const items: Promise<number>[] = [];
                for (let i = 0; i < n; i++) items[i] = current;
                return items;
            }
            let calls = 0;
            const limit: any = { valueOf() { current = ++calls === 2 ? second : first; return 3; } };
            const a = fill(limit);
            console.log(calls, a[0] === first, a[1] === second, a[2] === first);
            function mutate(n: number) {
                const items: Promise<number>[] = [];
                for (let i = 0; i < n; i++) items[i] = first;
                items[1] = second;
                let same = 0;
                for (let i = 1; i < n; i++) if (items[i] === items[i - 1]) same++;
                return same;
            }
            console.log(mutate(5));
            """;
        if (mode == ExecutionMode.Compiled)
        {
            var assembly = Compile(source);
            // The coercible bound also generates a numeric specialization.
            var fills = assembly.GetType("$Program")!
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Where(m => m.Name.EndsWith("fill", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(fills);
            Assert.All(fills, method => Assert.False(UsesDenseFill(method)));
            Assert.True(UsesDenseFill(FindFunction(assembly, "mutate")));
        }
        Assert.Equal("4 true true true\n2\n", TestHarness.Run(source, mode));
    }
}
