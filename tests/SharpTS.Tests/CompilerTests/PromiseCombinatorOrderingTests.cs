using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class PromiseCombinatorOrderingTests
{
    [Fact]
    public void PrimitiveLoopOnlyNeedsAnInputJobForNonemptyResults()
    {
        const string source = """
            async function gather(n: number): Promise<void> {
                const promises: Promise<number>[] = [];
                for (let i: number = 0; i < n; i++) promises.push(Promise.resolve(i));
                const values: number[] = await (Promise.all(promises) as Promise<number[]>);
                console.log(values.length);
            }
            gather(0);
            gather(1);
            queueMicrotask(() => console.log("tick"));
            """;
        Assert.Equal("0\ntick\n1\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void DenseSnapshotPreservesIdentitiesAndObservesNewThenOverrides()
    {
        const string source = """
            const value = { code: 1 };
            const p: any = Promise.resolve(value);
            const inputs = [p, p];
            const first = Promise.all(inputs);
            inputs.length = 0;
            Object.defineProperty(p, "then", { value: (done: any) => {
                console.log("override");
                done(42);
            } });
            const second = Promise.all([p]);
            console.log(first === second);
            first.then(x => console.log("first", x[0] === value, x[1] === value));
            second.then(x => console.log("second", x[0]));
            queueMicrotask(() => console.log("tick"));
            """;
        Assert.Equal("override\nfalse\nsecond 42\ntick\nfirst true true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SettledInputsTakeExactlyOneJobBeforeTheResultReaction()
    {
        const string source = """
            process.on("unhandledRejection", () => console.log("unexpected"));
            const bad = Promise.reject("bad");
            Promise.all([bad]).catch(e => console.log("caught", e));
            Promise.all([Promise.resolve(1)]).then(x => console.log("resolved", x[0]));
            Promise.allSettled([bad]).then(x => console.log("settled", x[0].status));
            Promise.race([bad]).catch(x => console.log("race", x));
            Promise.any([bad, Promise.resolve(2)]).then(x => console.log("any", x));
            queueMicrotask(() => {
                console.log("tick");
                queueMicrotask(() => console.log("tock"));
            });
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("tick\ncaught bad\nresolved 1\nsettled rejected\nrace bad\nany 2\ntock\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void PendingInputsShareTheQueueWithEarlierAndLaterObservers()
    {
        const string source = """
            let release: any;
            const p = new Promise<number>(r => { release = r; });
            p.then(() => queueMicrotask(() => console.log("before")));
            Promise.all([p, p]).then(x => console.log("all", x[0], x[1]));
            Promise.allSettled([p]).then(x => console.log("settled", x[0].status));
            Promise.race([p]).then(x => console.log("race", x));
            Promise.any([p]).then(x => console.log("any", x));
            p.then(() => queueMicrotask(() => console.log("after")));
            release(42);
            queueMicrotask(() => console.log("tick"));
            """;
        Assert.Equal("tick\nbefore\nall 42 42\nsettled fulfilled\nrace 42\nany 42\nafter\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void AllRejectsOnFirstReactionEvenWhenOtherInputsNeverSettle()
    {
        const string source = """
            process.on("unhandledRejection", () => console.log("unexpected"));
            let fail: any;
            let failLater: any;
            const p = new Promise<number>((r, j) => { fail = j; });
            const q = new Promise<number>((r, j) => { failLater = j; });
            const forever = new Promise<number>(r => {});
            const reason = { code: "first" };
            Promise.all([forever, p]).catch(x => console.log("early", x === reason));
            Promise.all([q, p]).catch(x => console.log("first", x === reason));
            fail(reason);
            failLater("second");
            queueMicrotask(() => console.log("tick"));
            """;
        Assert.Equal("tick\nearly true\nfirst true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void EmptyAndThenableInputsRespectTheirOwnJobBoundaries()
    {
        const string source = """
            Promise.all([]).then(() => console.log("all"));
            Promise.allSettled([]).then(() => console.log("settled"));
            Promise.any([]).catch(() => console.log("any"));
            Promise.race([]).then(() => console.log("unexpected"));
            const t: any = { then(done: any) { console.log("call"); done(1); } };
            Promise.all([t]).then(x => console.log("thenable", x[0]));
            queueMicrotask(() => {
                console.log("tick");
                queueMicrotask(() => console.log("tock"));
            });
            """;
        Assert.Equal("all\nsettled\nany\ncall\ntick\ntock\nthenable 1\n",
            TestHarness.RunCompiledStandalone(source));
    }
}
