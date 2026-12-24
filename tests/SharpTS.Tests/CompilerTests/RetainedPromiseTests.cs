using System.Reflection;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class RetainedPromiseTests
{
    private const string Fill = """
        async function empty() { return null; }
        async function measure(n: number): Promise<number> {
            const items: Promise<null>[] = [];
            for (let i = 0; i < n; i++) items[i] = empty();

        """;

    private const string Count = """
            let count = 0;
            for (let i = 1; i < n; i++) {
                if (items[i] !== items[i - 1]) count++;
            }
            return count;
        }
        """;

    private static bool EmitsPrivatePromises(string source)
    {
        var assembly = Compile(source);
        var core = assembly.GetType("$Program")!.GetMethod("$asyncCore$measure",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? assembly.GetTypes().Single(t => t.Name.StartsWith("<measure>d__", StringComparison.Ordinal))
                .GetMethod("MoveNext")!;
        return ReadInstructions(core).Any(i =>
            i.Operand is MethodInfo { Name: "Resolve", DeclaringType.Name: "$Promise" });
    }

    [Fact]
    public void DenseFillRetainsDistinctReferencesUntilTheComparison()
    {
        const string source = Fill + Count;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.True(EmitsPrivatePromises(source));
        Assert.Equal("0\n0\n0\n0\n1\n3\n99\n", TestHarness.RunCompiledStandalone(source + """

            measure(-1).then(console.log);
            measure(NaN).then(console.log);
            measure(0).then(console.log);
            measure(1).then(console.log);
            measure(2).then(console.log);
            measure(3.5).then(console.log);
            measure(100).then(console.log);
            """));
    }

    [Theory, ModeData]
    public void RepeatedMirroredAndMissingIndicesCompareTheActualSlots(ExecutionMode mode)
    {
        const string source = Fill + """
                let count = 0;
                for (let i = 1; i < n; i++) {
                    if (items[i] !== items[n - i]) count++;
                    if (items[i] === items[i]) count++;
                    if (items[i + 10] === items[i + 11]) count++;
                    if (items[i - 2] === items[i]) count++;
                }
                return count;
            }
            measure(6).then(n => console.log(n));
            """;
        Assert.Equal("14\n", TestHarness.Run(source, mode));
    }

    [Theory]
    [InlineData("const alias = items;")]
    [InlineData("const one = items[0];")]
    [InlineData("items[0] = items[1];")]
    [InlineData("items[1].then(x => x);")]
    [InlineData("const callback = () => items[0];")]
    [InlineData("console.log(items[0] == items[1]);")]
    public void AnyOtherUseKeepsThePublicTaskRepresentation(string use)
    {
        Assert.False(EmitsPrivatePromises(Fill + use + Count));
    }

    [Theory, ModeData]
    public void PublishedItemsPreserveAliasesOwnPropertiesAndReactionOrder(ExecutionMode mode)
    {
        const string source = """
            let published: Promise<null>[] = [];

            """ + Fill + "published = items;" + Count + """

            const result = measure(4);
            const first: any = published[0];
            const second: any = published[1];
            console.log(published.length, first === published[0], first === second);
            console.log(Promise.resolve(first) === first, new Set(published).size);
            first.tag = 7;
            console.log(first.tag, second.tag);
            first.then((x: any) => console.log("first", x === null));
            queueMicrotask(() => console.log("middle"));
            second.then((x: any) => console.log("second", x === null));
            result.then(n => console.log("count", n));
            console.log("sync");
            """;
        if (mode == ExecutionMode.Compiled)
        {
            var core = FindFunction(Compile(source), "$asyncCore$measure");
            Assert.Contains(ReadInstructions(core), i =>
                i.Operand is ConstructorInfo { DeclaringType.Name: "<>PublishedPromiseArray" });
            Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
            Assert.DoesNotContain(ReadInstructions(core), i =>
                i.Operand is MethodInfo { Name: "Resolve", DeclaringType.Name: "$Promise" });
        }
        Assert.Equal("4 true false\ntrue 4\n7 undefined\nsync\nfirst true\nmiddle\nsecond true\ncount 3\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PublicationSurvivesOverwritesAndKeepsEachAlias(ExecutionMode mode)
    {
        const string source = """
            let published: Promise<null>[] = [];
            function read() { return published; }

            """ + Fill + "published = items;" + Count + """

            console.log(read().length);
            measure(1);
            measure(3.5);
            const earlier = read();
            const saved = earlier[0];
            earlier[1] = saved;
            console.log(earlier === read(), read()[1] === saved, earlier.length);
            measure(4);
            console.log(earlier !== read(), saved !== read()[0], saved === earlier[0]);
            console.log(new Set(earlier).size, new Set(read()).size);
            const last = read();
            measure(0);
            console.log(read().length, last.length);
            measure(NaN);
            console.log(read().length);
            """;
        Assert.Equal("0\ntrue true 4\ntrue true true\n3 4\n0 4\n0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReadingDuringComparisonPreservesOperandOrderAndLaterMutations(ExecutionMode mode)
    {
        const string source = """
            let published: Promise<null>[] = [];
            function change() {
                published[1] = published[0];
                return 1;
            }

            """ + Fill + """
                published = items;
                if (items[0] !== items[0] || items[1] === items[0]) return -1;
                if (items[0] !== items[change()]) return -2;
                if (items[0] !== items[1]) return -3;
                published.length = 1;
                if (items[1] !== items[2]) return -4;
                return published.length;
            }
            measure(4).then(x => console.log(x));
            """;
        Assert.Equal("1\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public async Task ConsumerReceivesTheSameArrayOfDistinctCompletedTasks()
    {
        const string source = """
            let published: Promise<null>[] = [];
            function read() { return published; }

            """ + Fill + "published = items;" + Count;
        var assembly = Compile(source);
        var entry = assembly.EntryPoint!;
        entry.Invoke(null, entry.GetParameters().Length == 0 ? null : [Array.Empty<string>()]);
        var read = FindFunction(assembly, "read");
        var measure = FindFunction(assembly, "$asyncCore$measure");
        Assert.Equal(99d, measure.Invoke(null, [100d]));
        var readers = new object?[16];
        Parallel.For(0, readers.Length, i => readers[i] = read.Invoke(null, null));
        var first = Assert.IsAssignableFrom<List<object>>(readers[0]);
        Assert.All(readers, batch => Assert.Same(first, batch));
        Assert.Same(first, read.Invoke(null, null));
        Assert.Equal(100, first.Count);
        Assert.Equal(100, first.Distinct(ReferenceEqualityComparer.Instance).Count());
        foreach (var item in first)
        {
            var task = Assert.IsAssignableFrom<Task<object?>>(item);
            Assert.True(task.IsCompletedSuccessfully);
            Assert.Null(await task);
        }
    }

    [Theory, ModeData]
    public void AsyncConsumersObserveLivePublicationAndAdoptTheSelectedTask(ExecutionMode mode)
    {
        const string source = """
            let published: Promise<null>[] = [];
            async function check() {
                await 0;
                const batch = published;
                const first = batch[0];
                const thenable: any = { then(resolve: any) { resolve(first); } };
                console.log(batch.length, await thenable, first === published[0]);
            }

            """ + Fill + "published = items;" + Count + """

            check();
            measure(2);
            queueMicrotask(() => console.log("before adoption"));
            """;
        Assert.Equal("before adoption\n2 null true\n", TestHarness.Run(source, mode));
    }

    [Theory]
    [InlineData("return items.length;")]
    [InlineData("const alias = items; return alias.length;")]
    [InlineData("items[1] = items[0]; return 1;")]
    [InlineData("items[0].then(console.log); return 1;")]
    [InlineData("published = []; return 0;")]
    public void UntrackedUsesKeepOrdinaryStorage(string tail)
    {
        var source = "let published: Promise<null>[] = [];\n" + Fill + "published = items;" + tail + "}";
        var core = FindFunction(Compile(source), "$asyncCore$measure");
        Assert.DoesNotContain(ReadInstructions(core), i =>
            i.Operand is ConstructorInfo { DeclaringType.Name: "<>PublishedPromiseArray" });
    }

    [Theory, ModeData]
    public void PublishedSlotsPreserveMirroredAndMissingIndexChecks(ExecutionMode mode)
    {
        const string source = """
            let published: Promise<null>[] = [];

            """ + Fill + """
                published = items;
                let count = 0;
                for (let i = 1; i < n; i++) {
                    if (items[i] !== items[n - i]) count++;
                    if (items[i] === items[i]) count++;
                }
                if (items[0] === items[4294967296]) return -1;
                if (items[0] === items[0.5]) return -2;
                return count;
            }
            measure(6).then(n => console.log(n, published.length));
            """;
        Assert.Equal("9 6\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReturningOneElementPreservesThePublicPromise(ExecutionMode mode)
    {
        const string source = """
            async function empty() { return null; }
            function make(n: number): Promise<null> {
                const items: Promise<null>[] = [];
                for (let i = 0; i < n; i++) items[i] = empty();
                return items[0];
            }
            const first = make(2);
            const second = make(2);
            console.log(Promise.resolve(first) === first, first !== second);
            first.then(x => console.log(x === null));
            queueMicrotask(() => console.log("middle"));
            second.then(x => console.log(x === null));
            """;
        Assert.Equal("true true\ntrue\nmiddle\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PositionAndIndexEffectsArePreserved(ExecutionMode mode)
    {
        const string source = Fill + """
                let i = 0;
                if (items[i++] === items[i++]) return -1;
                if (items[0] === items[4294967296]) return -2;
                if (items[0] === items[0.5]) return -3;
                return i;
            }
            measure(4).then(n => console.log(n));
            """;
        Assert.Equal("2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void OffsetReadsPreserveMissingSlotsAndNegativeProperties(ExecutionMode mode)
    {
        const string source = """
            function read(values: string[], n: number) {
                for (let i = 0; i < n; i++) {
                    console.log(values[i - 1], values[i + 1]);
                }
            }
            const values = ["a", "b", "c"];
            const raw: any = values;
            raw[-1] = "before";
            delete raw[1];
            read(values, 3);
            """;
        Assert.Equal("before undefined\na c\nundefined undefined\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RebindingAndSideEffectsCannotBeElided(ExecutionMode mode)
    {
        const string source = Fill + Count + """

            const shared = empty();
            let calls = 0;
            empty = () => { calls++; return shared; };
            measure(4).then(n => console.log(n, calls));
            """;
        Assert.Equal("0 4\n", TestHarness.Run(source, mode));
    }
}
