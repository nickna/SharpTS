using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class PublishedPromiseReadTests
{
    private const string Producer = """
        let published: Promise<null>[] = [];
        async function empty() { return null; }
        function publish(n: number) {
            const items: Promise<null>[] = [];
            for (let i = 0; i < n; i++) items[i] = empty();
            published = items;
        }
        function selected(i: number): Promise<null> {
            const batch = published;
            return batch[i];
        }
        function whole() { return published; }

        """;

    [Theory, ModeData]
    public void EndpointsUseActualLengthAndIndexIdentity(ExecutionMode mode)
    {
        const string source = Producer + """
            function observe(n: number) {
                publish(n);
                const batch = published;
                console.log(batch.length, batch[0] === batch[n - 1], batch[0] === batch[0]);
            }
            observe(0);
            observe(1);
            observe(100);
            console.log(selected(0.5) === undefined, selected(4294967296) === undefined);
            """;
        if (mode == ExecutionMode.Compiled)
        {
            var observe = FindFunction(Compile(source), "observe");
            Assert.Contains(ReadInstructions(observe), i => i.Operand?.Name == "TryReadSlot");
        }
        Assert.Equal("0 true true\n1 true true\n100 false true\ntrue true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SelectedPromisesSurviveIterationAndRetainReactionOrder(ExecutionMode mode)
    {
        const string source = Producer + """
            publish(8);
            const first: any = selected(0);
            const last = selected(7);
            first.tag = 42;
            console.log(Promise.resolve(first) === first, first === selected(0), first !== last);
            first.then((x: any) => console.log("first", x === null));
            queueMicrotask(() => console.log("middle"));
            const all = whole();
            console.log(new Set(all).size, all[0] === first, all[7] === last);
            console.log((all[0] as any).tag, (all[7] as any).tag);
            all[7].then(x => console.log("last", x === null));
            """;
        Assert.Equal("true true true\n8 true true\n42 undefined\nfirst true\nmiddle\nlast true\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LocalAliasSurvivesPublicationOverwrite(ExecutionMode mode)
    {
        const string source = Producer + """
            function observe() {
                const batch = published;
                const saved = batch[2];
                publish(5);
                console.log(batch.length, batch[2] === saved, batch[2] !== selected(2));
                console.log(batch[0] !== selected(0), batch[3] === undefined);
            }
            publish(3);
            observe();
            """;
        Assert.Equal("3 true true\ntrue true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MutationThroughWholeArrayChangesSubsequentPartialReads(ExecutionMode mode)
    {
        const string source = Producer + """
            function observe() {
                const batch = published;
                const saved = batch[2];
                const all = whole();
                all[1] = saved;
                all.length = 2;
                console.log(batch.length, batch[1] === saved, batch[1] === selected(1));
                console.log(batch[2] === undefined, selected(2) === undefined);
            }
            publish(4);
            observe();
            """;
        Assert.Equal("2 true true\ntrue true\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public async Task ConcurrentFirstReadsReturnTheTaskLaterSeenInTheArray()
    {
        const string source = Producer + "publish(8);";
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var entry = assembly.EntryPoint!;
        entry.Invoke(null, entry.GetParameters().Length == 0 ? null : [Array.Empty<string>()]);
        var selected = FindFunction(assembly, "selected");
        Assert.Contains(ReadInstructions(selected), i => i.Operand?.Name == "TryReadSlot");
        var readers = new object?[16];
        Parallel.For(0, readers.Length, i => readers[i] = selected.Invoke(null, [4d]));
        var task = Assert.IsAssignableFrom<Task<object?>>(readers[0]);
        Assert.All(readers, value => Assert.Same(task, value));
        Assert.True(task.IsCompletedSuccessfully);
        Assert.Null(await task);
        // Race readers of a second, untouched slot against full exposure.
        var whole = FindFunction(assembly, "whole");
        Parallel.For(0, readers.Length, i =>
            readers[i] = i % 2 == 0 ? selected.Invoke(null, [5d]) : whole.Invoke(null, null));
        var all = Assert.IsAssignableFrom<List<object>>(readers[1]);
        for (int i = 0; i < readers.Length; i++)
            Assert.Same(i % 2 == 0 ? all[5] : all, readers[i]);
        Assert.Same(task, all[4]);
        Assert.Equal(8, all.Distinct(ReferenceEqualityComparer.Instance).Count());
    }

    [Theory, ModeData]
    public void NegativeKeysUseNamedPropertiesAndNegativeZeroStillSelectsTheFirstSlot(ExecutionMode mode)
    {
        const string source = Producer + """
            publish(4);
            const first = selected(0);
            const array: any = whole();
            array[-1] = first;
            console.log(selected(-1) === first, selected(-0) === first, array.length);
            """;
        Assert.Equal("true true 4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void KeyEffectsRunOnceAndCannotChangeTheCapturedReceiver(ExecutionMode mode)
    {
        const string source = Producer + """
            let calls = 0;
            function key() { calls++; publish(5); return 1; }
            function observe() {
                const batch = published;
                const old = batch[1];
                const current = batch[key()];
                console.log(calls, old === current, current !== selected(1), batch.length, published.length);
            }
            publish(3);
            observe();
            """;
        Assert.Equal("1 true true 3 5\n", TestHarness.Run(source, mode));
    }
}
