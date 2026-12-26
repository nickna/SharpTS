using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class PromiseFieldCallbackTests
{
    private const string Setup = """
        const one = Promise.resolve(1);
        const two = Promise.resolve(1);
        class Holder { p: Promise<number> = one; read() { return this.p; } }
        const h = new Holder();
        function read(cb: (p: Promise<number>) => void, n: number) {
            for (let i = 0; i < n; i++) cb(h.p);
        }
        function replace(cb: (p: Promise<number>) => void, n: number) {
            for (let i = 0; i < n; i++) {
                h.p = (i & 1) === 0 ? two : one;
                cb(h.p);
            }
        }

        """;

    [Theory]
    [InlineData("h.p")]
    [InlineData("h.read()")]
    public void ClosuresFromTheSameFactoryKeepTheirOwnTargets(string argument)
    {
        string source = Setup.Replace("cb(h.p);", $"cb({argument});") + """
            function make(label: string) {
                let calls = 0;
                return (p: Promise<number>) => {
                    console.log(label, ++calls, p === one);
                    h.p = p === one ? two : one;
                };
            }
            const a = make("a");
            const b = make("b");
            read(a, 0);
            read(a, 2.5);
            read(b, 2);
            read(a, 2);
            """;
        Assert.Equal("a 1 true\na 2 false\na 3 true\nb 1 false\nb 2 true\na 4 false\na 5 true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void RuntimeSelectionPreservesHistoryAndTheOriginalClosure()
    {
        const string source = Setup + """
            let previous = two;
            let last = one;
            function record(p: Promise<number>) { previous = last; last = p; }
            function forward(p: Promise<number>) { record(p); }
            function make(seed: Promise<number>) {
                let prior = seed;
                return (p: Promise<number>) => { previous = prior; prior = p; };
            }
            const a = make(one);
            const b = make(two);
            replace(record, 2);
            console.log(previous === two, last === one);
            replace(forward, 7);
            console.log(previous === one, last === two);
            replace(a, 9);
            console.log(previous === one, h.p === two);
            replace(b, 8);
            console.log(previous === two, h.p === one);
            read(a, 1);
            console.log(previous === two);
            read(b, 1);
            console.log(previous === one);
            let calls = 0;
            replace(p => { console.log(++calls, p === h.p); }, 3);
            """;
        Assert.Equal("true true\ntrue true\ntrue true\ntrue true\ntrue\ntrue\n1 true\n2 true\n3 true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ValidationUsesTheCurrentClosureAndLeavesTheFailingStoreVisible()
    {
        const string source = Setup + """
            function make(a: Promise<number>, b: Promise<number>) {
                return (p: Promise<number>) => {
                    if (p !== a && p !== b) throw p;
                };
            }
            const both = make(one, two);
            const onlyTwo = make(two, two);
            const onlyOne = make(one, one);
            replace(both, 7);
            console.log(h.p === two);
            try { replace(onlyTwo, 7); } catch (e) { console.log(e === one, h.p === one); }
            try { replace(onlyOne, 8); } catch (e) { console.log(e === two, h.p === two); }
            replace(both, 8);
            console.log(h.p === one);
            """;
        Assert.Equal("true\ntrue true\ntrue true\ntrue\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void OnlyOutputsIndependentOfTheirPreviousStateMaySkipFullPeriods()
    {
        const string source = Setup + """
            let recent = two;
            let previous = one;
            const remember = (p: Promise<number>) => {
                if (recent === one) previous = p;
                recent = p;
            };
            const feedback = (p: Promise<number>) => {
                if (previous === one) previous = two;
                else previous = p;
                recent = p;
            };
            replace(remember, 2);
            console.log(previous === one, recent === one);
            replace(remember, 9);
            console.log(previous === two, recent === two);
            read(remember, 5);
            console.log(previous === two, recent === two);
            h.p = one;
            read(feedback, 6);
            console.log(previous === two, recent === one);
            read(feedback, 5);
            console.log(previous === one, recent === one);
            """;
        Assert.Equal("true true\ntrue true\ntrue true\ntrue true\ntrue true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void AReentrantCallKeepsTheOuterArgumentAndItsOwnCallback()
    {
        const string source = Setup + """
            let calls = 0;
            function inner(p: Promise<number>) {
                console.log("inner", p === h.p, p === two);
            }
            function outer(p: Promise<number>) {
                if (++calls === 1) replace(inner, 2);
                console.log("outer", p === h.p, p === two);
            }
            replace(outer, 3);
            """;
        Assert.Equal("inner true true\ninner true false\nouter false true\nouter true false\nouter true true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void PushInAnOpaqueCallbackObservesArgumentEffectsAndKeepsEachReference()
    {
        const string source = Setup + """
            const log: Promise<number>[] = [];
            function save(p: Promise<number>) {
                if (log.length === 1) log.push(one);
                return p;
            }
            replace(p => { log.push(save(p)); }, 5);
            console.log(log.length, log[0] === two, log[1] === one, log[2] === one);
            console.log(log[3] === two, log[4] === one, log[5] === h.p);
            """;
        Assert.Equal("6 true true true\ntrue true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ThrowLeavesTheLastPublishedReferenceAndStopsTheLoop()
    {
        const string source = Setup + """
            const seen: Promise<number>[] = [];
            function stopEarly(p: Promise<number>) {
                seen.push(p);
                if (seen.length === 3) throw "stop";
            }
            try { replace(stopEarly, 8); } catch (e) {
                console.log(e, seen.length, seen[0] === two, seen[1] === one, seen[2] === h.p);
            }
            replace(p => { console.log("after", p === two); return p; }, 2);
            """;
        Assert.Equal("stop 3 true true true\nafter true\nafter false\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void CallbackDispatchPreservesThisDefaultParametersAndArguments()
    {
        const string source = "\"use strict\";\n" + Setup + """
            function inspect(this: any, p: Promise<number>, q: Promise<number> = h.p) {
                console.log(this === undefined, arguments.length, arguments[0] === p, q === p);
            }
            class Observer {
                count = 0;
                visit(p: Promise<number>) { this.count++; console.log(this.count, p === two); }
            }
            const o = new Observer();
            replace(o.visit.bind(o), 2);
            replace(inspect, 2);
            console.log(o.count);
            """;
        Assert.Equal("1 true\n2 false\ntrue 1 true true\ntrue 1 true true\n2\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ReassignedCallbackAndReceiverAreReadOnEachTrip()
    {
        string source = Setup.Replace("const h =", "let h =") + """
            const other = new Holder();
            other.p = two;
            function run(cb: (p: Promise<number>) => void, n: number) {
                function first(p: Promise<number>) {
                    console.log("first", p === one);
                    cb = next;
                    h = other;
                }
                cb = first;
                for (let i = 0; i < n; i++) cb(h.p);
            }
            function next(p: Promise<number>) { console.log("next", p === two); }
            run(next, 3);
            """;
        Assert.Equal("first true\nnext true\nnext true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void MethodReplacementAndDeletionAffectTheNextRead()
    {
        const string source = Setup + """
            function method(cb: (p: Promise<number>) => void, n: number) {
                for (let i = 0; i < n; i++) cb(h.read());
            }
            const alias: any = h;
            let calls = 0;
            method(p => {
                console.log(++calls, p === one);
                if (calls === 1) alias.read = function() { return two; };
                if (calls === 3) delete alias.read;
            }, 4);
            """;
        Assert.Equal("1 true\n2 false\n3 false\n4 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void AccessorInstalledByTheCallbackSeesSubsequentStoresInOrder()
    {
        const string source = Setup + """
            let stored = one;
            let calls = 0;
            replace(p => {
                console.log("call", ++calls, p === two);
                if (calls === 1) Object.defineProperty(h, "p", {
                    get() { console.log("get"); return stored; },
                    set(v: Promise<number>) { console.log("set", v === two); stored = v; }
                });
            }, 3);
            """;
        Assert.Equal("call 1 true\nset false\nget\ncall 2 false\nset true\nget\ncall 3 true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void AsyncCallbacksRetainEachOriginalArgumentAndReactionOrder()
    {
        string source = Setup.Replace("const one = Promise.resolve(1);",
            "let resolve: any; const one = new Promise<number>(r => { resolve = r; });")
            .Replace("const two = Promise.resolve(1);",
            "let reject: any; const two = new Promise<number>((r, f) => { reject = f; });") + """
            let calls = 0;
            async function watch(p: Promise<number>) {
                const index = calls++;
                queueMicrotask(() => console.log("tick", index));
                try { console.log("ok", index, await p, p === h.p); }
                catch (e) { console.log("bad", index, e, p === h.p); }
            }
            replace(watch, 3);
            console.log("sync", h.p === two);
            reject("no");
            queueMicrotask(() => console.log("between"));
            resolve(7);
            """;
        Assert.Equal("sync true\ntick 0\ntick 1\ntick 2\nbad 0 no true\nbad 2 no true\nbetween\nok 1 7 false\n",
            TestHarness.RunCompiledStandalone(source));
    }
}
