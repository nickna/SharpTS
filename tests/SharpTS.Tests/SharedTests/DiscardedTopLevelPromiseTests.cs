using SharpTS.Runtime.BuiltIns;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

[Collection("ProcessLifecycleTests")]
public sealed class DiscardedTopLevelPromiseTests : IDisposable
{
    public DiscardedTopLevelPromiseTests() => ProcessBuiltIns.ResetProcessState();
    public void Dispose() => ProcessBuiltIns.ResetProcessState();

    [Theory, ModeData]
    public void CallsStartImmediatelyButResumeAfterTheScript(ExecutionMode mode)
    {
        const string source = """
            async function read(tag: string) {
                console.log("start", tag);
                await 1;
                console.log("after", tag);
            }
            read("a");
            queueMicrotask(() => console.log("marker"));
            read("b");
            console.log("sync");
            """;
        Assert.Equal("start a\nstart b\nsync\nafter a\nmarker\nafter b\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void AssignmentAliasAndPendingPromisesDoNotPumpDueTimers(ExecutionMode mode)
    {
        const string source = """
            let p: any;
            let release: any;
            async function run() {
                await new Promise<void>(resolve => { release = resolve; });
                console.log("released");
            }
            setTimeout(() => console.log("timer"), 0);
            p = run();
            p;
            new Promise<void>(() => {});
            console.log("sync");
            release();
            """;
        Assert.Equal("sync\nreleased\ntimer\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void TimerCanSettleDiscardedCallAfterTheScript(ExecutionMode mode)
    {
        const string source = """
            (async () => {
                await new Promise<void>(resolve => setTimeout(resolve, 0));
                console.log("after");
            })();
            console.log("sync");
            """;
        Assert.Equal("sync\nafter\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ScriptCheckpointPrecedesAlreadyQueuedMessages(ExecutionMode mode)
    {
        const string source = """
            const sender = new BroadcastChannel("script-checkpoint");
            const receiver = new BroadcastChannel("script-checkpoint");
            receiver.onmessage = (e: any) => {
                console.log(e.data);
                sender.close();
                receiver.close();
            };
            sender.postMessage("io");
            async function read() { await 1; console.log("after"); }
            read();
            console.log("sync");
            """;
        Assert.Equal("sync\nafter\nio\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FetchHoldsTheLoopUntilItsRejectionIsPublished(ExecutionMode mode)
    {
        // #4298. Keep a reference to the result so even the old implicit
        // expression-statement wait cannot keep the loop alive for fetch.
        const string source = """
            async function run() {
                try { await fetch("://invalid"); }
                catch (e) { console.log("caught"); }
            }
            const task = run();
            console.log("sync");
            """;
        Assert.Equal("sync\ncaught\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InspectingAnUnhandledReactionDoesNotMarkItHandled(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(1).then(() => { throw "bad"; });
            process.on("unhandledRejection", (e: any, v: any) => console.log("unhandled", e, v === p));
            queueMicrotask(() => console.log("tick", p));
            """;
        Assert.Equal("tick Promise { <rejected> 'bad' }\n" +
            "unhandled bad true\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RejectionWaitsForHandlersInTheSameCheckpoint(ExecutionMode mode)
    {
        const string source = """
            let unhandled: any;
            let handled: any;
            async function fail(reason: string) { await 0; throw reason; }
            unhandled = fail("first");
            handled = fail("second");
            process.on("unhandledRejection", (e: any, p: any) => console.log(e, p === unhandled));
            queueMicrotask(() => handled.catch((e: any) => console.log("caught", e)));
            setTimeout(() => console.log("timer"), 0);
            console.log("sync");
            """;
        Assert.Equal("sync\ncaught second\nfirst true\ntimer\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ModuleInitializationSharesOneSynchronousJob(ExecutionMode mode)
    {
        var files = new Dictionary<string, string>
        {
            ["dep.ts"] = """
                export async function read() { await 1; console.log("after"); }
                read();
                console.log("dep");
                """,
            ["main.ts"] = """
                import "./dep";
                console.log("entry");
                """
        };
        Assert.Equal("dep\nentry\nafter\n", TestHarness.RunModules(files, "main.ts", mode));
    }

    [Theory, ModeData]
    public void RequireReturnsBeforeDiscardedAsyncWorkResumes(ExecutionMode mode)
    {
        var files = new Dictionary<string, string>
        {
            ["dep.cjs"] = """
                async function read() { await 1; console.log("after"); }
                read();
                module.exports = 7;
                """,
            ["main.cjs"] = """
                const value = require("./dep.cjs");
                console.log("entry", value);
                """
        };
        Assert.Equal("entry 7\nafter\n", TestHarness.RunModules(files, "main.cjs", mode));
    }
}
