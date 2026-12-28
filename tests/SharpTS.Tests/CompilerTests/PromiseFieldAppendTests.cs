using System.Reflection;
using System.Runtime.InteropServices;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class PromiseFieldAppendTests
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
    public void AppendsKeepThePrefixAndEachReferenceAcrossOddAndEvenBatches(string argument)
    {
        string source = Setup.Replace("cb(h.p);", $"cb({argument});") + """
            function run() {
                const log: Promise<number>[] = [two, one, one];
                const append = (p: Promise<number>) => { log.push(p); };
                read(append, 0);
                replace(append, 65);
                read(append, 4);
                replace(append, 8);
                console.log(log.length, log[0] === two, log[1] === one, log[2] === one, h.p === one);
                let matches = 0;
                for (let i = 0; i < 77; i++) {
                    const expected = (i < 65 ? i : i < 69 ? 0 : i - 69) % 2 === 0 ? two : one;
                    if (log[3 + i] === expected) matches++;
                }
                console.log(matches);
                log.length = 0;
                replace(append, 2.5);
                console.log(log.length, log[0] === two, log[1] === one, log[2] === h.p);
            }
            run();
            """;
        var assembly = Compile(source);
        Assert.True(UsesBulkAppend(assembly, "read"));
        Assert.True(UsesBulkAppend(assembly, "replace"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("80 true true true true\n77\n3 true true true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void DifferentCallbackFormsPreserveTheOriginalReferences()
    {
        const string source = Setup + """
            const log: Promise<number>[] = [];
            function named(p: Promise<number>) { log.push(p); }
            function make(items: Promise<number>[]) {
                return (p: Promise<number>) => items.push(p);
            }
            const makeArrow = (items: Promise<number>[]) => (p: Promise<number>) => items.push(p);
            function run() {
                const items = new Array<Promise<number>>();
                function nested(p: Promise<number>) { return items.push(p); }
                const callbacks = [
                    (p: Promise<number>) => items.push(p),
                    (p: Promise<number>) => void items.push(p),
                    function(p: Promise<number>) { return items.push(p); },
                    (p: Promise<number>) => { items[items.length] = p; },
                    (p: Promise<number>) => { items["push"](p); },
                    nested, make(items), makeArrow(items)
                ];
                for (const cb of callbacks) {
                    replace(cb, 3);
                    read(cb, 2);
                }
                let matches = 0;
                for (let i = 0; i < items.length; i++) {
                    if (items[i] === (i % 5 === 1 ? one : two)) matches++;
                }
                replace(named, 4);
                console.log(items.length, matches, log.length, log[0] === two, log[3] === one, h.p === one);
                console.log(callbacks[0](one), callbacks[1](two), items.length);
            }
            run();
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("40 40 4 true true true\n41 undefined 42\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ReassignedLogIsReadFromTheCurrentClosureOnEveryCall()
    {
        const string source = Setup + """
            function run() {
                let log: Promise<number>[] = [one];
                const append = (p: Promise<number>) => log.push(p);
                const first = log;
                replace(append, 3);
                log = [];
                read(append, 2);
                const second = log;
                log = first;
                replace(append, 2);
                console.log(first.length, first[1] === two, first[2] === one, first[5] === one);
                console.log(second.length, second[0] === two, second[1] === two, h.p === one);
            }
            run();
            """;
        Assert.Equal("6 true true true\n2 true true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void IndexedWriteRequiresTheLengthOfTheSameBinding()
    {
        const string source = Setup + """
            const log: Promise<number>[] = [one];
            const other: Promise<number>[] = [two];
            replace((p: Promise<number>) => { log[other.length] = p; }, 5);
            console.log(log.length, log[0] === one, log[1] === two, h.p === two);
            """;
        Assert.False(UsesBulkAppend(Compile(source), "replace"));
        Assert.Equal("2 true true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ArrayLikeAndBoundCallbacksUseTheirOwnSemantics()
    {
        const string source = Setup + """
            function make(items: Promise<number>[]) {
                return (p: Promise<number>) => items.push(p);
            }
            const log: Promise<number>[] = [];
            const receiver: any = { push(p: Promise<number>) {
                console.log(this === receiver, p === h.p, p === two);
                return 0;
            }};
            const append = make(log);
            replace(make(receiver), 2);
            replace(append.bind(null, one), 3);
            read(append, 2);
            console.log(log.length, log[0] === one, log[2] === one, log[4] === two);
            """;
        Assert.Equal("true true true\ntrue true false\n5 true true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ClosuresFromOneFactoryAppendToTheirOwnArrays()
    {
        const string source = Setup + """
            const logs: Promise<number>[][] = [];
            function make() {
                const log: Promise<number>[] = [];
                logs.push(log);
                return (p: Promise<number>) => { log.push(p); };
            }
            const a = make();
            const b = make();
            const left = logs[0];
            const right = logs[1];
            right.push(one);
            replace(a, 5);
            read(b, 3);
            replace(b, 2);
            read(a, 2);
            console.log(left.length, left[4] === two, left[5] === one, left[6] === one);
            console.log(right.length, right[0] === one, right[1] === two, right[4] === two, right[5] === one);
            """;
        Assert.Equal("7 true true true\n6 true true true true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ReadingAnUninitializedLogThrowsAfterTheFirstReplacement()
    {
        const string source = Setup + """
            function run() {
                const append = (p: Promise<number>) => { log.push(p); };
                replace(append, 0);
                try { replace(append, 6); } catch (e) { console.log("early", h.p === two); }
                const log: Promise<number>[] = [];
                replace(append, 2);
                console.log(log.length, log[0] === two, log[1] === one);
            }
            run();
            """;
        Assert.Equal("early true\n2 true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void FirstAppendIsVisibleIfTheSecondReplacementThrows()
    {
        string source = Setup.Replace("const one = Promise.resolve(1);", "")
            .Replace("p: Promise<number> = one;", "p: Promise<number> = two;") + """
            const log: Promise<number>[] = [];
            const append = (p: Promise<number>) => { log.push(p); };
            try { replace(append, 4); } catch (e) { console.log(log.length, log[0] === two, h.p === two); }
            const one = Promise.resolve(1);
            replace(append, 2);
            console.log(log.length, log[1] === two, log[2] === one);
            """;
        Assert.Equal("1 true true\n3 true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void UnexpectedSecondInputResumesAfterTheFirstAppend()
    {
        const string source = Setup + """
            const log: Promise<number>[] = [one];
            const append = (p: Promise<number>) => { log.push(p); };
            function run(cb: (p: Promise<number>) => void, n: number, first: any, second: any) {
                for (let i = 0; i < n; i++) {
                    h.p = (i & 1) === 0 ? first : second;
                    cb(h.p);
                }
            }
            run(append, 7, two, null);
            run(append, 4, undefined, two);
            console.log(log.length, log[0] === one, log[1] === two, log[2] === null, log[7] === two);
            console.log(log[8] === undefined, log[9] === two, h.p === two);
            """;
        Assert.Equal("12 true true true true\ntrue true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SparseLogAppendsStartAtTheLogicalLength()
    {
        const string source = Setup + """
            const log: Promise<number>[] = [];
            const append = (p: Promise<number>) => { log.push(p); };
            log[1000001] = one;
            replace(append, 4);
            console.log(log.length, log[1000001] === one, log[1000002] === two, log[1000005] === one);
            """;
        Assert.Equal("1000006 true true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void NonExtensibleLogRejectsTheFirstAppendAfterReplacement()
    {
        const string source = Setup + """
            const log: Promise<number>[] = [];
            const append = (p: Promise<number>) => { log.push(p); };
            read(append, 3);
            Object.preventExtensions(log);
            try { replace(append, 2); } catch (e) { console.log("blocked", log.length, h.p === two); }
            """;
        Assert.Equal("blocked 3 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void MethodInstalledThroughAliasReceivesEveryOriginalReference()
    {
        const string source = Setup + """
            function run() {
                const log: Promise<number>[] = [];
                const append = (p: Promise<number>) => { log.push(p); };
                read(append, 2);
                const alias: any = log;
                alias.push = function(p: Promise<number>) {
                    console.log(this === log, p === h.p, p === two);
                    return 0;
                };
                replace(append, 3);
                console.log(log.length, log[0] === one);
            }
            run();
            """;
        Assert.Equal("true true true\ntrue true false\ntrue true true\n2 true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ChangingCallbacksPreservesArgumentEffectsAndTheThrowingIteration()
    {
        const string source = Setup + """
            const log: Promise<number>[] = [];
            const append = (p: Promise<number>) => { log.push(p); };
            function change(p: Promise<number>) {
                console.log(log.length, h.p === p);
                if (log.length === 3) throw p;
                h.p = p === one ? two : one;
                return p;
            }
            const observe = (p: Promise<number>) => { log.push(change(p)); };
            read(append, 2);
            try { read(observe, 5); } catch (e) { console.log(e === two, log[2] === one, log.length); }
            read(append, 3);
            console.log(log.length, log[3] === two, log[5] === two);
            """;
        Assert.Equal("2 true\n3 true\ntrue true 3\n6 true true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"use strict\";")]
    public void ComputedResetCanShadowPushBetweenBatches(string directive)
    {
        string source = directive + "\n" + Setup + """
            function reset(log: Promise<number>[], key: "length") { log[key] = 0; }
            function run() {
                const log: Promise<number>[] = [two];
                const append = (p: Promise<number>) => { log.push(p); };
                reset(log, "length");
                read(append, 5);
                console.log(log.length, log[0] === one);
                reset(log, "push" as any);
                try { read(append, 8); } catch (e) { console.log(e instanceof TypeError); }
                console.log(log.length, typeof log.push);
            }
            run();
            """;
        Assert.True(UsesBulkAppend(Compile(source), "read"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("5 true\ntrue\n5 number\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void DynamicAppendTargetObservesReplacedPushOnTheNextBatch()
    {
        const string source = """
            const p = Promise.resolve(7);
            class Holder { value: Promise<number> = p; }
            const h = new Holder();
            function read(append: (value: Promise<number>) => void, n: number) {
                for (let i = 0; i < n; i++) append(h.value);
            }
            function exercise(alias: any, key: "length") {
                const append = (value: Promise<number>) => { alias.push(value); };
                alias[key] = 0;
                read(append, 7);
                console.log(alias.length, alias[0] === p, alias[6] === p);
                function install(target: {length: number}, k: "length", value: any) { target[k] = value; }
                let count = 0;
                install(alias, "push" as any, function(item: Promise<number>) {
                    if (item === p && this === alias) count++;
                });
                alias[key] = 0;
                read(append, 7);
                console.log(alias.length, count);
            }
            exercise([], "length");
            """;
        Assert.True(UsesBulkAppend(Compile(source), "read"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("7 true true\n0 7\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ClassPrototypeDoesNotUseTheInstanceFieldDuringRefill()
    {
        const string source = """
            const p = Promise.resolve(1);
            const q = Promise.resolve(1);
            class Holder { value: Promise<number> = p; }
            function read(h: Holder, append: (value: Promise<number>) => void, n: number) {
                for (let i = 0; i < n; i++) append(h.value);
            }
            function run(alias: any, key: "length") {
                const append = (value: Promise<number>) => { alias.push(value); };
                const proto = Holder.prototype;
                alias[key] = 0;
                read(proto, append, 5);
                console.log(alias.length, alias[0] === undefined);
                proto.value = q;
                alias[key] = 0;
                read(proto, append, 5);
                console.log(alias.length, alias[0] === q);
                alias[key] = 0;
                read(new Holder(), append, 5);
                console.log(alias.length, alias[0] === p, alias[4] === p);
            }
            run([], "length");
            """;
        Assert.True(UsesBulkAppend(Compile(source), "read"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("5 true\n5 true\n5 true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ComputedWriteDuringArgumentEvaluationOnlyAffectsTheNextLookup()
    {
        const string source = """
            const p = Promise.resolve(7);
            const log: Promise<number>[] = [];
            function reset(a: Promise<number>[], key: "length") { a[key] = 0; }
            function next() { console.log("arg"); reset(log, "push" as any); return p; }
            log.push(next());
            console.log(log.length, log[0] === p);
            try { log.push(next()); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("arg\n1 true\narg\ntrue\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("log.length = 0;")]
    [InlineData("log[key] = 0;")]
    public void StructuralAliasCanReplacePushBeforeReset(string reset)
    {
        string source = $$"""
            function refill(log: Promise<number>[], key: "length") {
                {{reset}}
                log.push(Promise.resolve(1));
            }
            const items: Promise<number>[] = [];
            const alias: { push: any } = items as any;
            alias.push = function() { console.log(this === items); };
            refill(items, "length");
            console.log(items.length);
            """;
        Assert.Equal("true\n0\n", TestHarness.RunCompiledStandalone(source));
    }

    private static bool UsesBulkAppend(Assembly assembly, string name) =>
        ReadInstructions(FindFunction(assembly, name)).Any(instruction =>
            instruction.Operand is MethodInfo { Name: nameof(CollectionsMarshal.SetCount) } call &&
            call.DeclaringType == typeof(CollectionsMarshal));

    [Theory]
    [InlineData("const append = (p: Promise<number>) => { log.push(p); };")]
    [InlineData("const append = (p: Promise<number>) => log.push(p);")]
    [InlineData("const append = (p: Promise<number>) => { log[log.length] = p; };")]
    [InlineData("function append(p: Promise<number>) { log.push(p); }")]
    [InlineData("const append = function(p: Promise<number>) { return log.push(p); };")]
    public void PendingAndRejectedEntriesKeepTheirOriginalReactionOrder(string declaration)
    {
        string source = Setup.Replace("const one = Promise.resolve(1);",
            "let resolve: any; const one = new Promise<number>(r => { resolve = r; });")
            .Replace("const two = Promise.resolve(1);",
            "let reject: any; const two = new Promise<number>((r, f) => { reject = f; });") + $$"""
            const log: Promise<number>[] = [];
            {{declaration}}
            replace(append, 3);
            console.log(log[0] === two, log[1] === one, log[0] === log[2], h.p === two);
            log[0].catch(e => console.log("first", e));
            log[1].then(v => console.log("middle", v));
            log[2].catch(e => console.log("last", e));
            reject("no");
            queueMicrotask(() => console.log("tick"));
            resolve(7);
            console.log("sync");
            """;
        Assert.True(UsesBulkAppend(Compile(source), "replace"));
        Assert.Equal("true true true true\nsync\nfirst no\nlast no\ntick\nmiddle 7\n",
            TestHarness.RunCompiledStandalone(source));
    }
}
