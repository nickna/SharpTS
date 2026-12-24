using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class PublishedPromiseScanTests
{
    private const string Producer = """
        let published: Promise<null>[] = [];
        async function empty() { return null; }
        function publish(n: number) {
            const items: Promise<null>[] = [];
            for (let i = 0; i < n; i++) items[i] = empty();
            published = items;
        }
        function whole() { return published; }

        """;

    private const string Counter = Producer + """
        function count(n: number): number {
            const batch = published;
            let distinct = 0;
            for (let i = 1; i < n; i++) {
                if (batch[i] !== batch[i - 1]) distinct++;
            }
            return distinct;
        }

        """;

    [Fact]
    public void ScanningANewBatchDoesNotAllocateTheBackingStoreOrTasks()
    {
        Assert.Empty(TestHarness.CompileAndVerifyOnly(Counter));
        var assembly = Compile(Counter);
        var entry = assembly.EntryPoint!;
        entry.Invoke(null, entry.GetParameters().Length == 0 ? null : [Array.Empty<string>()]);
        var publish = FindFunction(assembly, "publish");
        var count = FindFunction(assembly, "count").CreateDelegate<Func<double, double>>();
        publish.Invoke(null, [100d]);
        Assert.Equal(99d, count(100));
        publish.Invoke(null, [100d]);
        long before = GC.GetAllocatedBytesForCurrentThread();
        double result = count(100);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(99d, result);
        Assert.Equal(0, allocated);
    }

    [Theory, ModeData]
    public void AdjacentComparisonsUseTheCurrentContentsOfEachBatch(ExecutionMode mode)
    {
        const string source = Counter + """
            console.log(count(0));
            publish(1);
            console.log(count(1));
            publish(100);
            console.log(count(100));
            const exposed = whole();
            exposed[50] = exposed[49];
            console.log(count(100));
            """;
        Assert.Equal("0\n0\n99\n98\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MissingAndFractionalPairsCompareByValue(ExecutionMode mode)
    {
        const string source = Producer + """
            function compare(i: number) {
                publish(3);
                const batch = published;
                return batch[i] === batch[i - 1];
            }
            console.log(compare(0), compare(3), compare(4));
            console.log(compare(1.5), compare(4294967297), compare(NaN));
            """;
        Assert.Equal("false false true\ntrue true true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MidScanExposureAndOverwriteKeepTheOriginalSnapshotLive(ExecutionMode mode)
    {
        const string source = Producer + """
            function scan(n: number) {
                const batch = published;
                let matches = 0;
                for (let i = 1; i < n; i++) {
                    if (i === 2) {
                        const exposed = whole();
                        exposed[2] = exposed[1];
                        exposed.length = 3;
                        publish(1);
                    }
                    if (batch[i] === batch[i - 1]) matches += i;
                }
                console.log(matches, batch.length, published.length);
            }
            publish(5);
            scan(5);
            """;
        Assert.Equal("6 3 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RightKeyRunsOnceAfterTheLeftPromiseIsRead(ExecutionMode mode)
    {
        const string source = Producer + """
            let calls = 0;
            function change() {
                calls++;
                const all = whole();
                all[1] = all[0];
                return 0;
            }
            function observe() {
                const batch = published;
                console.log(batch[1] === batch[change()], batch[1] === batch[0], calls);
            }
            publish(3);
            observe();
            """;
        Assert.Equal("false true 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ScanningPreservesPreviouslyReadTasksAndReactionOrder(ExecutionMode mode)
    {
        const string source = Producer + """
            function observe(n: number) {
                publish(n);
                const batch = published;
                const first: any = batch[0];
                first.tag = 42;
                first.then((x: any) => console.log("first", x === null));
                queueMicrotask(() => console.log("middle"));
                if (batch.length !== n) throw new Error("length");
                for (let i = 1; i < n; i++) {
                    if (batch[i] === batch[i - 1]) throw new Error("identity");
                }
                const all = whole();
                console.log(first === all[0], Promise.resolve(first) === first, (all[0] as any).tag);
                all[0].then(x => console.log("again", x === null));
                const thenable: any = { then(resolve: any) { resolve(first); } };
                Promise.resolve(thenable).then(x => console.log("adopt", x === null));
            }
            observe(100);
            """;
        Assert.Equal("true true 42\nfirst true\nmiddle\nagain true\nadopt true\n", TestHarness.Run(source, mode));
    }
}
