using SharpTS.Runtime.BuiltIns;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

[Collection("ProcessLifecycleTests")]
public sealed class ConsolePromiseTests : IDisposable
{
    public ConsolePromiseTests() => ProcessBuiltIns.ResetProcessState();
    public void Dispose() => ProcessBuiltIns.ResetProcessState();

    [Theory, ModeData]
    public void DisplaysCurrentOwnFieldsWithoutChangingIdentityOrHandlingRejections(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(42);
            p.memo = "ok";
            console.log(p);
            p.memo = "changed";
            p.self = p;
            console.dir(p);
            delete p.memo;
            delete p.self;
            console.log(p);
            const q: any = new Promise<number>(() => {});
            q.field = { value: "hi" };
            console.log(q);
            const r: any = Promise.reject("bad");
            r.status = false;
            process.on("unhandledRejection", (e: any, v: any) => console.log("unhandled", e, v === r));
            console.log(r);
            queueMicrotask(() => console.log("tick"));
            """;
        if (mode == ExecutionMode.Compiled) Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("Promise { 42, memo: 'ok' }\n" +
            "<ref *1> Promise { 42, memo: 'changed', self: [Circular *1] }\n" +
            "Promise { 42 }\n" +
            "Promise { <pending>, field: { value: 'hi' } }\n" +
            "Promise { <rejected> 'bad', status: false }\ntick\nunhandled bad true\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InspectsOwnAccessorsWithoutReadingThenOrHiddenFields(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(null);
            let calls = 0;
            Object.defineProperty(p, "then", { enumerable: true, get() { calls++; throw "read"; } });
            Object.defineProperty(p, "x", { enumerable: true, set(v: any) { calls++; } });
            Object.defineProperty(p, "y", {
                enumerable: true, set(v: any) { calls++; }, get() { calls++; return 1; }
            });
            Object.defineProperty(p, "secret", { value: 2 });
            console.log(p);
            const r: any = Promise.resolve(undefined);
            Object.defineProperty(r, Symbol("key"), { enumerable: true, get() { calls++; return 2; } });
            console.log(r, calls);
            """;
        Assert.Equal("Promise { null, then: [Getter], x: [Setter], y: [Getter/Setter] }\n" +
            "Promise { undefined, [Symbol(key)]: [Getter] } 0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DisplaysAbsentGettersAndSettersAsUndefined(ExecutionMode mode)
    {
        const string source = """
            const obj: any = {};
            Object.defineProperty(obj, "none", { get: undefined, enumerable: true });
            const p: any = Promise.resolve(obj);
            Object.defineProperty(p, "empty", { get: undefined, enumerable: true });
            console.log(p);
            const a: any[] = [1];
            Object.defineProperty(a, "0", { get: undefined, enumerable: true });
            console.log(Promise.resolve(a));
            """;
        Assert.Equal("Promise { { none: undefined }, empty: undefined }\n" +
            "Promise { [ undefined ] }\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void OrdersAndQuotesOwnKeysAndTracksNestedBackReferences(ExecutionMode mode)
    {
        const string source = """
            const p: any = Promise.resolve(true);
            p[Symbol("tag")] = 8;
            p["x y"] = "ok";
            p[2] = true;
            p[1] = null;
            console.log(p);
            const q: any = Promise.resolve("ok");
            q.nested = { q };
            console.log(q);
            const value = { x: 1 };
            const r: any = Promise.resolve(value);
            r.again = value;
            console.log(r);
            """;
        Assert.Equal("Promise { true, '1': null, '2': true, 'x y': 'ok', [Symbol(tag)]: 8 }\n" +
            "<ref *1> Promise { 'ok', nested: { q: [Circular *1] } }\n" +
            "Promise { { x: 1 }, again: { x: 1 } }\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DisplaysPendingAndFulfilledPromisesWithoutWaiting(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(42);
            const q = new Promise<number>(() => {});
            console.log(p, q);
            """;
        if (mode == ExecutionMode.Compiled) Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("Promise { 42 } Promise { <pending> }\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PreservesQueueOrderAndTheReturnValueOfAnExpressionCallback(ExecutionMode mode)
    {
        const string source = """
            let finish: any;
            const p = new Promise<number>(resolve => { finish = resolve; });
            const saved = [p, p];
            const a = p.then(n => { console.log("first", n, p === saved[0]); return n + 1; });
            console.log(p, a, saved[0] === saved[1]);
            queueMicrotask(() => { console.log("tick", p, a); });
            finish(5);
            console.log("settled", p, a);
            const b = saved[1].then(n => console.log("last", n, a));
            queueMicrotask(() => { console.log("tail", p, a, b); });
            """;
        Assert.Equal("Promise { <pending> } Promise { <pending> } true\n" +
            "settled Promise { 5 } Promise { <pending> }\n" +
            "tick Promise { 5 } Promise { <pending> }\n" +
            "first 5 true\n" +
            "last 5 Promise { 6 }\n" +
            "tail Promise { 5 } Promise { 6 } Promise { undefined }\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DisplaysPrimitiveValuesWithInspectionFormatting(ExecutionMode mode)
    {
        const string source = """
            console.log(Promise.resolve(0), Promise.resolve(-0));
            console.log(Promise.resolve(255), Promise.resolve(256), Promise.resolve(0.5));
            console.log(Promise.resolve(-1), Promise.resolve(255), Promise.resolve(0));
            console.log(Promise.resolve(null), Promise.resolve(undefined));
            console.log(Promise.resolve(true), Promise.resolve(false));
            console.log(Promise.resolve(NaN), Promise.resolve(Infinity), Promise.resolve(-Infinity));
            console.log(Promise.resolve("hello"), Promise.resolve(""), Promise.resolve("a'b"));
            console.log(Promise.resolve("a\nb\\c"), Promise.resolve("q\"uote"));
            """;
        Assert.Equal("Promise { 0 } Promise { -0 }\n" +
            "Promise { 255 } Promise { 256 } Promise { 0.5 }\n" +
            "Promise { -1 } Promise { 255 } Promise { 0 }\n" +
            "Promise { null } Promise { undefined }\n" +
            "Promise { true } Promise { false }\n" +
            "Promise { NaN } Promise { Infinity } Promise { -Infinity }\n" +
            "Promise { 'hello' } Promise { '' } Promise { \"a'b\" }\n" +
            "Promise { 'a\\nb\\\\c' } Promise { 'q\"uote' }\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DoesNotInvokeGuestConversionHooks(ExecutionMode mode)
    {
        const string source = """
            let calls = 0;
            const p: any = Promise.resolve(1);
            Object.defineProperty(p, "toString", { value: function() { calls++; return "custom"; } });
            Object.defineProperty(p, Symbol.toPrimitive, { value: function(hint: string) { calls++; return hint; } });
            console.log(p, calls);
            console.log(calls);
            console.log(String(p), [p].join(","), calls);
            console.log(p, calls);
            console.log(calls);
            """;
        Assert.Equal("Promise { 1 } 0\n" +
            "0\n" +
            "string string 2\n" +
            "Promise { 1 } 2\n" +
            "2\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InspectsTheReasonWithoutConsumingTheRejection(ExecutionMode mode)
    {
        const string source = """
            const rejected = Promise.reject("bad");
            const caught = rejected.catch((reason: any) => { console.log("caught", reason); return 11; });
            console.log(rejected, caught);
            queueMicrotask(() => console.log("later", rejected, caught));
            const rejectedNumber = Promise.reject(12);
            const handled = rejectedNumber.catch((e: any) => console.log("number", e));
            console.log(rejectedNumber);
            """;
        Assert.Equal("Promise { <rejected> 'bad' } Promise { <pending> }\n" +
            "Promise { <rejected> 12 }\n" +
            "caught bad\n" +
            "later Promise { <rejected> 'bad' } Promise { 11 }\n" +
            "number 12\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InspectsAsyncFunctionResultsAtTheTimeOfTheCall(ExecutionMode mode)
    {
        const string source = """
            async function value() { return 8; }
            async function later() { const n = await Promise.resolve(3); return n + 1; }
            const a = value();
            const b = later();
            console.log(a, b);
            queueMicrotask(() => console.log("tick", a, b));
            """;
        Assert.Equal("Promise { 8 } Promise { <pending> }\n" +
            "tick Promise { 8 } Promise { 4 }\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void HandlesSingleMultipleAndFormattedArguments(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(42);
            const q = new Promise<number>(()=>{});
            console.dir(p);
            console.dir(q);
            console.log("%o %O", p, q);
            console.log("label %s", "xyz", p, q);
            """;
        Assert.Equal("Promise { 42 }\n" +
            "Promise { <pending> }\n" +
            "Promise { 42 } Promise { <pending> }\n" +
            "label xyz Promise { 42 } Promise { <pending> }\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InspectsObjectsPackedArraysAndNestedPromises(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve({ x: 7, text: "ok" });
            const q = Promise.resolve([1, 2, 3]);
            console.log(p);
            console.log(q);
            console.log(Promise.resolve({inner: Promise.resolve("nested")}));
            """;
        Assert.Equal("Promise { { x: 7, text: 'ok' } }\n" +
            "Promise { [ 1, 2, 3 ] }\n" +
            "Promise { { inner: Promise { 'nested' } } }\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NumbersReferencesToAPromiseThroughItsResult(ExecutionMode mode)
    {
        const string source = """
            const result: any = {};
            const p = Promise.resolve(result);
            result.p = p;
            console.log(p);
            console.dir(p);
            console.log(result.p === p);
            """;
        if (mode == ExecutionMode.Compiled) Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        const string display = "<ref *1> Promise { { p: [Circular *1] } }\n";
        Assert.Equal(display + display + "true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NumbersOnlyActiveAncestorsInFirstCycleOrder(ExecutionMode mode)
    {
        const string source = """
            const value: any = {};
            const p = Promise.resolve(value);
            value.self = value;
            value.p = p;
            console.log(p);
            const a: any[] = [];
            const q = Promise.resolve(a);
            a.push(q, q);
            console.log(q);
            const child = { x: 2 };
            console.log(Promise.resolve([child, child]));
            const deep: any = {};
            const r = Promise.resolve({ deep });
            deep.r = r;
            console.log(r);
            """;
        Assert.Equal("<ref *2> Promise { <ref *1> { self: [Circular *1], p: [Circular *2] } }\n" +
            "<ref *1> Promise { [ [Circular *1], [Circular *1] ] }\n" +
            "Promise { [ { x: 2 }, { x: 2 } ] }\n" +
            "<ref *1> Promise { { deep: { r: [Circular *1] } } }\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RejectedCyclesKeepTheOriginalReasonAndReactionOrder(ExecutionMode mode)
    {
        const string source = """
            const reason: any = {};
            const p = Promise.reject(reason);
            reason.p = p;
            queueMicrotask(() => console.log("first"));
            const result = p.catch((r: any) => console.log("caught", r === reason, r.p === p));
            console.log(p);
            queueMicrotask(() => console.log("last"));
            """;
        Assert.Equal("<ref *1> Promise { <rejected> { p: [Circular *1] } }\nfirst\ncaught true true\nlast\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InspectsCurrentContentsOfTheSameFulfilledObject(ExecutionMode mode)
    {
        const string source = """
            const result = { value: 1 };
            const p = Promise.resolve(result);
            console.log(p);
            result.value = 2;
            console.log(p);
            p.then(v => console.log(v === result, v.value));
            """;
        Assert.Equal("Promise { { value: 1 } }\nPromise { { value: 2 } }\ntrue 2\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InspectsAccessorsWithoutCallingThem(ExecutionMode mode)
    {
        const string source = """
            let reads = 0;
            const obj = {get x(){reads++;return 4;}};
            console.log(Promise.resolve(obj),reads);
            const a = [1,2];
            Object.defineProperty(a, "0", {get(){reads++;return 8;}});
            console.log(Promise.resolve(a),reads);
            """;
        Assert.Equal("Promise { { x: [Getter] } } 0\n" +
            "Promise { [ [Getter], 2 ] } 0\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InspectsSparseAndEmptyContainersAndPrimitiveBrands(ExecutionMode mode)
    {
        const string source = """
            console.log(Promise.resolve({}), Promise.resolve([]));
            console.log(Promise.resolve(42n));
            console.log(Promise.resolve(Symbol("key")));
            const a: any[] = [];
            a[1026] = 5;
            console.log(Promise.resolve(a));
            """;
        Assert.Equal("Promise { {} } Promise { [] }\n" +
            "Promise { 42n }\n" +
            "Promise { Symbol(key) }\n" +
            "Promise { [ <1026 empty items>, 5 ] }\n",
            TestHarness.Run(source, mode));
    }
}
