using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class IteratorInstanceMethodsTests
{
    [Theory, ModeData]
    public void TypedGeneratorCallsReadTheirOwnPrototypeBeforeArguments(ExecutionMode mode)
    {
        const string source = """
            function* values() { yield 1; }
            const proto: any = (values as any).prototype;
            Object.defineProperty(proto, "map", {
                get() { console.log("get"); return () => "custom"; }
            });
            function argument() { console.log("argument"); return (n: number) => n; }
            console.log(values().map(argument()));
            """;
        Assert.Equal("get\nargument\ncustom\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void GeneratorPrototypeShadowsHelpersWithoutTheGlobalConstructor(ExecutionMode mode)
    {
        const string source = """
            function* values() { yield 1; }
            const proto: any = values.prototype;
            const it: any = values();
            proto.map = function () { return this === it ? "custom" : "wrong"; };
            Object.defineProperty(proto, "take", { get() { return this; } });
            proto.filter = undefined;
            console.log(it.map(), it.map === proto.map, it.take === it, typeof it.filter);
            console.log(values().map((n: number) => n));
            delete proto.map;
            console.log(it.map((n: number) => n + 1).next().value);
            """;
        Assert.Equal("custom true true undefined\nwrong\n2\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void PrototypeGettersRetainReflectReceiverOnAdaptersAndArrayIterators(ExecutionMode mode)
    {
        const string source = """
            const adapter = Iterator.from([1]);
            const array = [1].values();
            const marker = {};
            for (const name of ["chunks", "join", "includes", "return"]) {
                Object.defineProperty(Iterator.prototype, name, {
                    configurable: true, get() { return this; }
                });
                const obj: any = name === "return" ? array : adapter;
                console.log(Reflect.get(obj, name, marker) === marker, obj[name] === obj);
            }
            console.log(typeof Reflect.get(Iterator.concat([1]), "return", marker));
            """;
        Assert.Equal("true true\ntrue true\ntrue true\ntrue true\nfunction\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void CallbackFailureCompletesTheHelperBeforeClosingItsSource(ExecutionMode mode)
    {
        const string source = """
            function* values() { yield 1; yield 2; }
            const iter: any = values();
            iter.return = function () { console.log("return"); throw "cleanup"; };
            const helper: any = iter.map(() => { throw "callback"; });
            try { helper.next(); } catch (e) { console.log(e); }
            console.log(helper.next().done, helper.return().done);
            """;
        Assert.Equal("return\ncallback\ntrue true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void GeneratorCleanupPreservesCallbackErrorsAndPropagatesNormalCloseErrors(ExecutionMode mode)
    {
        const string source = """
            function* values() {
                try { yield 1; yield 2; }
                finally { console.log("closed"); throw "cleanup"; }
            }
            const fail = () => { throw "callback"; };
            try { values().map(fail).next(); } catch (e) { console.log(e); }
            try { values().filter(fail).next(); } catch (e) { console.log(e); }
            try { values().forEach(fail); } catch (e) { console.log(e); }
            const mapped = values().map((n: number) => n);
            console.log(mapped.next().value);
            try { mapped.return(); } catch (e) { console.log(e); }
            """;
        Assert.Equal("closed\ncallback\nclosed\ncallback\nclosed\ncallback\n1\nclosed\ncleanup\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void TypedAndDynamicIteratorsObservePrototypeReplacements(ExecutionMode mode)
    {
        const string source = """
            const existing = Iterator.concat([1]);
            const other: any = Iterator.from([2]);
            const proto: any = Iterator.prototype;
            const join = proto.join;
            proto.join = function() { return this === existing ? "same" : "custom"; };
            proto.includes = () => true;
            proto.chunks = () => Iterator.concat([["new"]]);
            console.log(existing.join(), other.join(), [1].values().join());
            console.log(existing.includes(9), other.includes(9), [1].values().includes(9));
            console.log(Iterator.concat([1]).chunks(1).next().value[0]);
            console.log(existing["join"] === proto.join, other["join"] === proto.join);
            proto.join = join;
            console.log(Iterator.concat([1, 2]).join());
            """;
        Assert.Equal("same custom custom\ntrue true true\nnew\ntrue true\n1,2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InheritedGetterSelectsTheMethodBeforeArgumentsRun(ExecutionMode mode)
    {
        const string source = """
            const receiver = Iterator.concat([1]);
            const proto: any = Iterator.prototype;
            const original = proto.join;
            function argument() {
                console.log("arg");
                delete proto.join;
                return "ok";
            }
            Object.defineProperty(proto, "join", {
                configurable: true,
                get() {
                    console.log("get", this === receiver);
                    return function(x: string) { return this === receiver ? x : "wrong"; };
                }
            });
            console.log(receiver.join(argument()));
            console.log(typeof receiver.join);
            proto.join = original;
            console.log(receiver.join());
            """;
        Assert.Equal("get true\narg\nok\nundefined\n1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void TypedHelperChainsWorkWithoutTheIteratorConstructor(ExecutionMode mode)
    {
        const string source = """
            const text: string = [1, 2, 3].values().chunks(2).map(a => a.join("-")).join("|");
            const matched: boolean = [1, 2, 3].values().includes(3, 1);
            console.log(text, matched);
            """;
        Assert.Equal("1-2|3 true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void EarlyMatchesCloseThroughMappedGenerators(ExecutionMode mode)
    {
        const string source = """
            function* values() {
                try { yield 1; console.log("extra"); yield 2; }
                finally { console.log("closed"); }
            }
            console.log(values().map(n => n + 1).includes(2));
            console.log(values().filter(n => n === 1).chunks(1).take(1).join());
            """;
        Assert.Equal("closed\ntrue\nclosed\n1\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void ChunksForOfBreakClosesGenerator(ExecutionMode mode)
    {
        const string source = """
            function* values() {
                try { yield 1; yield 2; console.log("extra"); yield 3; }
                finally { console.log("closed"); }
            }
            for (const pair of values().chunks(2)) { console.log(pair.join(",")); break; }
            """;
        Assert.Equal("1,2\nclosed\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void AliasedHelpersOnPlainAndNativeIteratorsAreUnbound(ExecutionMode mode)
    {
        const string source = """
            const from = Iterator.from([3, 4]);
            const join = from.join;
            console.log(join === Iterator.prototype.join);
            console.log(join.call([1, 2].values()));
            try { join(); } catch (e) { console.log(e instanceof TypeError); }
            console.log(from.join("/"));
            """;
        Assert.Equal("true\n1,2\ntrue\n3/4\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void ChunksPullOnlyOneBufferAtATimeAndYieldTheLastPartialBuffer(ExecutionMode mode)
    {
        const string source = """
            function* values() {
                try {
                    for (let i = 1; i <= 3; i++) { console.log("pull", i); yield i; }
                } finally { console.log("close"); }
            }
            const chunks = values().chunks(2);
            console.log("ready");
            const first = chunks.next().value;
            console.log(first.join(","));
            console.log(chunks.next().value.join(","), first.length);
            console.log(chunks.next().done, chunks.next().done);
            console.log([].values().chunks(2).next().done);
            console.log([4, 5].values().chunks(4294967295).next().value.length);
            """;
        Assert.Equal("ready\npull 1\npull 2\n1,2\npull 3\nclose\n3 2\ntrue true\ntrue\n2\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void EarlyReturnAndTakeCloseOnlyOnceWithoutPullingAhead(ExecutionMode mode)
    {
        const string source = """
            function* values() {
                try {
                    console.log("start");
                    yield 10;
                    yield 20;
                    console.log("extra"); yield 30;
                } finally { console.log("close"); }
            }
            const chunks = values().chunks(2);
            console.log(chunks.next().value.join(","));
            console.log(chunks.return().done, chunks.return().done, chunks.next().done);
            console.log(Iterator.concat(values()).chunks(2).take(1).map(a => a[0]).join("|"));
            const direct = {
                get next() { console.log("capture"); return () => { throw 42; }; },
                return() { console.log("return"); return {}; }
            };
            const method = Iterator.prototype.chunks;
            const unstarted = method.call(direct, 1);
            console.log("created");
            unstarted.return();
            unstarted.return();
            """;
        Assert.Equal("start\n10,20\nclose\ntrue true true\nstart\nclose\n10\ncapture\ncreated\nreturn\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void JoinPreservesSeparatorsForNullishElements(ExecutionMode mode)
    {
        const string source = """
            console.log("[" + Iterator.concat([]).join() + "]");
            console.log(Iterator.from([null, 2, undefined, 4, null]).join());
            console.log(Iterator.concat([1, 2], [3]).join(undefined));
            console.log([7, 8].values().join(null));
            console.log(Iterator.concat([0, 1, 2]).map(x => x + 1).join("|"));
            """;
        Assert.Equal("[]\n,2,,4,\n1,2,3\n7null8\n1|2|3\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void JoinConvertsBeforeAcquisitionAndPreservesAbruptConversion(ExecutionMode mode)
    {
        const string source = """
            const marker = {};
            const bad = { toString() { console.log("bad"); throw marker; } };
            const source = {
                get next() {
                    console.log("capture");
                    return () => ({ done: false, value: bad });
                },
                return() { console.log("return"); throw 42; }
            };
            const join = Iterator.prototype.join;
            const separator = { toString() { console.log("sep"); return "~"; } };
            try { join.call(source, bad); } catch (e) { console.log(e === marker); }
            try { join.call(source, separator); } catch (e) { console.log(e === marker); }
            function* values() {
                try { yield Symbol("no"); } finally { console.log("close"); }
            }
            try { values().join(""); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("bad\nreturn\ntrue\nsep\ncapture\nbad\nreturn\ntrue\nclose\ntrue\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void IncludesUsesSameValueZeroAndClosesOnlyOnMatches(ExecutionMode mode)
    {
        const string source = """
            function* values() {
                try { yield 1; yield NaN; console.log("tail"); yield 2; }
                finally { console.log("close"); }
            }
            console.log(values().includes(NaN, 1));
            console.log(values().includes(1, 1));
            const marker = {};
            console.log(Iterator.concat([marker]).includes({}), Iterator.concat([marker]).includes(marker));
            console.log([0].values().includes(-0), [undefined].values().includes());
            console.log(Iterator.from([1]).includes(1, Infinity), Iterator.concat([]).includes(2));
            const source = {
                next() { return { done: false, value: 2 }; },
                return() { throw marker; }
            };
            try { Iterator.prototype.includes.call(source, 2); } catch (e) { console.log(e === marker); }
            """;
        Assert.Equal("close\ntrue\ntail\nclose\nfalse\nfalse true\ntrue true\nfalse false\ntrue\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void CountsAreValidatedBeforeAcquisitionAndNeverCoerced(ExecutionMode mode)
    {
        const string source = """
            let closed = 0;
            const source = {
                get next() { throw "unexpected acquisition"; },
                return() { closed++; throw "cleanup"; }
            };
            const obj = { valueOf() { throw "coercion"; } };
            const chunks = Iterator.prototype.chunks, includes = Iterator.prototype.includes;
            for (const size of [undefined, "2", 1.5, NaN, Infinity, obj, 0, -1, 4294967296]) {
                try { chunks.call(source, size); }
                catch (e) { console.log(e instanceof RangeError ? "range" : e instanceof TypeError ? "type" : e); }
            }
            for (const skip of [null, "2", 1.5, NaN, obj, -1, -Infinity, 9007199254740992]) {
                try { includes.call(source, 2, skip); }
                catch (e) { console.log(e instanceof RangeError ? "range" : e instanceof TypeError ? "type" : e); }
            }
            console.log(closed);
            """;
        static string Lines(string kind, int count) => string.Concat(Enumerable.Repeat(kind + "\n", count));
        Assert.Equal(Lines("type", 6) + Lines("range", 3) + Lines("type", 5) + Lines("range", 3) + "17\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void DynamicCallsUseTheExplicitReceiverAndRejectPrimitives(ExecutionMode mode)
    {
        const string source = """
            function* values() { yield 3; yield 4; yield 5; }
            const name = "chu" + "nks", helper = values()[name];
            const result = helper.call(values(), 2);
            const join = result.join;
            console.log(join.call(result, ";"));
            const includes = values().includes;
            console.log(includes.call(values(), 4));
            for (const method of [helper, join, includes]) {
                try { method.call(1, 1); } catch (e) { console.log(e instanceof TypeError); }
                try { method(1); } catch (e) { console.log(e instanceof TypeError); }
            }
            """;
        Assert.Equal("3,4;5\ntrue\n" + string.Concat(Enumerable.Repeat("true\n", 6)),
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void FailedStepsCompleteTheHelperWithoutCallingReturn(ExecutionMode mode)
    {
        const string source = """
            const marker = {};
            const source = {
                next() { return { done: false, get value() { throw marker; } }; },
                return() { console.log("unexpected"); return {}; }
            };
            const chunks = Iterator.prototype.chunks.call(source, 2);
            try { chunks.next(); } catch (e) { console.log(e === marker); }
            console.log(chunks.next().done);
            try { Iterator.prototype.includes.call(source, 1, 2); } catch (e) { console.log(e === marker); }
            try { Iterator.prototype.join.call(source); } catch (e) { console.log(e === marker); }
            """;
        Assert.Equal("true\ntrue\ntrue\ntrue\n", TestHarness.RunUnchecked(source, mode));
    }
}
