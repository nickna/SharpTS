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
    public void DestructuringObservesRejectionsProducedByElementGetters(ExecutionMode mode)
    {
        const string source = """
            const values: any[] = [0, 0];
            Object.defineProperty(values, "0", { get() { return Promise.reject("first"); } });
            Object.defineProperty(values, "1", { get() { return Promise.reject("second"); } });
            const [a, b] = values;
            process.on("unhandledRejection", (reason: any, p: any) => console.log(reason, p === a));
            queueMicrotask(() => b.catch((e: any) => console.log("caught", e)));
            """;
        Assert.Equal("caught second\nfirst true\n", TestHarness.Run(source, mode));
    }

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
    public void StoredInitialRejectionReportsTheOriginalPromiseAfterMicrotasks(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.reject("bad");
            process.on("unhandledRejection", (e: any, v: any) => console.log("unhandled", e, v === p));
            console.log(p);
            queueMicrotask(() => console.log("tick", p));
            """;
        Assert.Equal("Promise { <rejected> 'bad' }\n" +
            "tick Promise { <rejected> 'bad' }\nunhandled bad true\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StoredPendingPromiseReportsOnceAcrossAliases(ExecutionMode mode)
    {
        const string source = """
            let fail: any;
            const p = new Promise((_, reject) => { fail = reject; });
            const alias = p;
            fail("first");
            const q = Promise.reject("second");
            process.on("unhandledRejection", (e: any, v: any) => console.log(e, v === p, v === alias, v === q));
            queueMicrotask(() => console.log("tick"));
            """;
        Assert.Equal("tick\nfirst true true false\nsecond false false true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ForwardingAdoptionAndSameTurnCatchConsumeStoredRejections(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.reject("first");
            const forwarded = p.then();
            const handled = Promise.reject("second");
            const adopted = Promise.reject("third");
            const reaction = Promise.resolve(1).then(() => adopted);
            process.on("unhandledRejection", (e: any, v: any) =>
                console.log(e, v === forwarded, v === reaction));
            queueMicrotask(() => queueMicrotask(() => handled.catch(e => console.log("caught", e))));
            """;
        Assert.Equal("caught second\nfirst true false\nthird false true\n", TestHarness.Run(source, mode));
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
    public void LiteralRejectionsKeepTheOriginalPromiseAndCreationOrder(ExecutionMode mode)
    {
        const string source = """
            const a = [Promise.reject("array")];
            const o = { v: Promise.reject("object") };
            process.on("unhandledRejection", (e: any, v: any) =>
                console.log(e, v === a[0] || v === o.v));
            queueMicrotask(() => console.log("tick"));
            """;
        Assert.Equal("tick\narray true\nobject true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LiteralObservationDistinguishesFreshFulfillmentsFromUserCalls(ExecutionMode mode)
    {
        const string source = """
            const source = { resolve(n: number) { return Promise.reject("custom"); } };
            function fail(p: Promise<number>) { return Promise.reject("outer"); }
            const a = [Promise.resolve(1), Promise.resolve(1), source.resolve(1), fail(Promise.resolve(1))];
            console.log(a[0] === a[1]);
            process.on("unhandledRejection", (e: any, v: any) => console.log(e, v === a[2], v === a[3]));
            """;
        Assert.Equal("false\ncustom true false\nouter false true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LiteralRejectionsAreObservedBeforeLaterWritesWithoutWalkingAccessors(ExecutionMode mode)
    {
        const string source = """
            const key = "item";
            const a = [0, ...[1], Promise.reject("handled")];
            const o: any = {
                [key]: Promise.reject("replaced"),
                get trap() { throw "getter"; },
                nested: [Promise.reject("nested")],
                item: 1
            };
            const again = [o.nested[0], o.nested[0]];
            process.on("unhandledRejection", (e: any, v: any) =>
                console.log(e, v === again[0] && v === again[1]));
            queueMicrotask(() => (a[2] as any).catch((e: any) => console.log(e)));
            """;
        Assert.Equal("handled\nreplaced false\nnested true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RejectionsInsideAsyncLiteralsAreObservedAcrossSuspension(ExecutionMode mode)
    {
        const string source = """
            let saved: any;
            process.on("unhandledRejection", (e: any, v: any) =>
                console.log(e, v === saved[0], v === saved[1].p));
            async function run() {
                saved = [Promise.reject("before"), { x: await 1, p: Promise.reject("after") }];
                console.log("ready");
            }
            run();
            """;
        Assert.Equal("ready\nbefore true false\nafter false true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ModuleImportPreservesRejectionsFromDynamicMethodCalls(ExecutionMode mode)
    {
        var files = new Dictionary<string, string>
        {
            ["main.ts"] = """
                import { EventEmitter } from "events";
                const p = Promise.reject("bad");
                process.on("unhandledRejection", (e: any, value: any) =>
                    console.log("unhandled", e, value === p));
                console.log(p);
                queueMicrotask(() => console.log("tick", p));
                """
        };
        Assert.Equal("Promise { <rejected> 'bad' }\ntick Promise { <rejected> 'bad' }\nunhandled bad true\n",
            TestHarness.RunModules(files, "main.ts", mode));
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
