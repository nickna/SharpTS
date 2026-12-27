using System.Reflection;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class PromiseArrayLengthResetTests
{
    private static string Setup(string access) => $$"""
        const one = Promise.resolve(1);
        const two = Promise.resolve(1);
        function reset(log: Promise<number>[]) { log{{access}} = 0; }

        """;

    private static bool UsesClear(Assembly assembly, string name) =>
        ReadInstructions(FindFunction(assembly, name)).Any(i =>
            i.Operand is MethodInfo { Name: "ClearBoxedElements", DeclaringType.Name: "$Array" });

    [Theory]
    [InlineData(".length")]
    [InlineData("['length']")]
    public void ClearReusesTheSameArrayAndDoesNotExposeOldEntries(string access)
    {
        string source = Setup(access) + $$"""
            const log: Promise<number>[] = [one, two, one];
            const alias = log;
            reset(log);
            reset(log);
            console.log(alias === log, alias.length, 0 in alias);
            log.length = 3;
            console.log(1 in alias, alias[2] === undefined);
            reset(alias);
            log.push(two);
            console.log(alias.length, alias[0] === two, alias[0] !== one);
            function result(items: Promise<number>[]) { return items{{access}} = 0; }
            console.log(result(log), alias.length);
            """;
        var assembly = Compile(source);
        Assert.True(UsesClear(assembly, "reset"));
        Assert.False(UsesClear(assembly, "result"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true 0 false\nfalse true\n1 true true\n0 0\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ComputedResetEvaluatesGetterKeyAndRhsOnceInOrder()
    {
        const string source = """
            const p = Promise.resolve(7);
            const q = Promise.resolve(7);
            const first = [p];
            const second = [q];
            class Holder {
                log: Promise<number>[] = first;
                get items(): Promise<number>[] { console.log("get", this.log === first); return this.log; }
            }
            const h = new Holder();
            function key(): "length" { console.log("key"); h.log = second; return "length"; }
            function zero() { console.log("rhs", first.length, h.log[0] === q); first.push(q); return 0; }
            function reset() { return h.items[key()] = zero(); }
            console.log(reset());
            console.log(first.length, 0 in first, h.log.length, h.log[0] === q, p !== q);
            """;
        var assembly = Compile(source);
        Assert.True(UsesClear(assembly, "reset"));
        Assert.Contains(ReadInstructions(FindFunction(assembly, "reset")), i =>
            i.Operand is MethodInfo { Name: "get_Items" });
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("get true\nkey\nrhs 1 true\n0\n0 false 1 true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ComputedResetKeepsPendingReferencesAndReactionOrderAcrossIndexedReads()
    {
        const string source = """
            let finish: any;
            const p = new Promise<number>(resolve => { finish = resolve; });
            const q = Promise.resolve(5);
            const logs: Promise<number>[][] = [[p, p, q], [q]];
            const saved = logs[0][1];
            saved.then(v => console.log("early", v));
            let at = 0;
            function key(): "length" {
                at++;
                p.then(v => console.log("inside", v));
                return "length";
            }
            function rhs(): number {
                queueMicrotask(() => console.log("tick", logs[0].length, logs[0][0] === saved));
                finish(5);
                return 0;
            }
            function reset() { logs[at][key()] = rhs(); }
            reset();
            console.log(logs[0].length, logs[1].length, saved === p, saved !== q);
            logs[0].push(p);
            logs[0][0].then(v => console.log("late", v));
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("0 1 true true\ntick 1 true\nearly 5\ninside 5\nlate 5\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ComputedSizePreservesNegativeZeroAndRechecksStorageAfterEvaluation()
    {
        const string source = """
            const p = Promise.resolve(2);
            const log: Promise<number>[] = [p];
            function size(): number { log[1000001] = p; return 0; }
            function reset(k: "length", n: number) { return log[k] = n; }
            function key(): "length" { return "length"; }
            log[key()] = size();
            console.log(log.length, 1000001 in log);
            log.push(p);
            console.log(reset("length", 3), log.length, 1 in log, log[0] === p);
            try { reset("length", 0.5); } catch(e) { console.log(e instanceof RangeError); }
            console.log(log.length, log[0] === p);
            console.log(1 / reset("length", -0) === -Infinity, log.length);
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("0 false\n3 3 false true\ntrue\n3 true\ntrue 0\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("Promise<number>[]")]
    [InlineData("any")]
    public void ObjectAliasCanReplacePush(string assertedType)
    {
        string source = $$"""
            const p = Promise.resolve(1);
            const log: Promise<number>[] = [];
            const viaObject: object = log;
            function write(k: "length") { (viaObject as {{assertedType}})[k] = 0; }
            write("push" as any);
            try { log.push(p); } catch(e) { console.log(e instanceof TypeError); }
            console.log(log.length, typeof log.push);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true\n0 number\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void OptionalRefillOnlyLooksUpPushAndEvaluatesItsArgumentOnANonNullHolder()
    {
        const string source = """
            const p = Promise.resolve(7);
            class Holder { log: Promise<number>[] = []; }
            let calls = 0;
            function next() { calls++; return p; }
            function append(h: Holder, key: "length") {
                const other: Promise<number>[] = [];
                other[key] = 0;
                h?.log.push(next());
                h?.log!.push(next());
            }
            append(null as any, "length");
            append(undefined as any, "length");
            const holder = new Holder();
            append(holder, "length");
            console.log(calls, holder.log.length, holder.log[1] === p);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("2 2 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ComputedWriteThroughAnyStillObservesAReplacedPush()
    {
        const string source = """
            const p = Promise.resolve(7);
            const log: Promise<number>[] = [p];
            function reset(key: string, size: any) { return (log as any)[key] = size; }
            console.log(reset("length", 0), log.length);
            log.push(p);
            const replacement = function(value: Promise<number>) {
                console.log(this === log, value === p);
            };
            console.log(reset("push", replacement) === replacement);
            log.push(p);
            console.log(log.length, log[0] === p);
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("0 0\ntrue\ntrue true\n1 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ReceiverCallDefersKeyConversionUntilAfterEvaluatingTheRhs()
    {
        const string source = """
            const p = Promise.resolve(1);
            const log: Promise<number>[] = [p, p];
            let name = "0";
            const key: any = {toString() { console.log("convert", name); return name; }};
            const value: any = {valueOf() { console.log("value"); return 0; }};
            function target(): Promise<number>[] { console.log("base"); return log; }
            function index(): "length" { console.log("index"); return key; }
            function update(): number { console.log("rhs"); name = "length"; return 0; }
            console.log(target()[index()] = update(), log.length);
            log.push(p);
            console.log((target()[index()] = value) === value, log.length);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("base\nindex\nrhs\nconvert length\n0 0\nbase\nindex\nconvert length\nvalue\nvalue\ntrue 0\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void PromiseArrayGetterUsesGuestLookupForSubclassesAndStructuralReceivers()
    {
        const string source = """
            const p = Promise.resolve(7);
            const log: Promise<number>[] = [p];
            class Base {
                get entries(): Promise<number>[] { console.log("base"); return log; }
            }
            class Sub extends Base { set entries(value: Promise<number>[]) { console.log("set"); } }
            function reset(holder: Base, key: "length") { holder.entries[key] = 0; }
            try { reset(new Sub(), "length"); } catch(e) { console.log(e instanceof TypeError); }
            console.log(log[0] === p);
            const obj: any = { get entries() { console.log("object"); return log; } };
            reset(obj, "length");
            console.log(log.length);
            try { reset(null as any, "length"); } catch(e) { console.log(e instanceof TypeError); }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true\ntrue\nobject\n0\ntrue\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void AnOwnDescriptorShadowsThePromiseArrayGetter()
    {
        const string source = """
            const p = Promise.resolve(1);
            const left = [p], right = [p];
            class Holder { get entries(): Promise<number>[] { return left; } }
            const h = new Holder();
            Object.defineProperty(h, "entries", { get() { console.log("own"); return right; } });
            function reset(k: "length") { h.entries[k] = 0; }
            reset("length");
            console.log(left.length, left[0] === p, right.length);
            """;
        Assert.False(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("own\n1 true 0\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void MissingAndNonIntegralOuterIndicesUseOrdinaryPropertyAccess()
    {
        const string source = """
            const p = Promise.resolve(1);
            const other = Promise.resolve(1);
            const logs: Promise<number>[][] = [[p], [other]];
            delete logs[1];
            function reset(index: number, k: "length") { logs[index][k] = 0; }
            for (const n of [1, -1, 0.25, 4294967296, NaN]) {
                try { reset(n, "length"); } catch(e) { console.log(e instanceof TypeError); }
            }
            console.log(logs[0][0] === p, 1 in logs);
            reset(0, "length");
            console.log(logs[0].length);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true\ntrue\ntrue\ntrue\ntrue\ntrue false\n0\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void GetterAndRhsExceptionsPreventTheReset()
    {
        const string source = """
            const p = Promise.resolve(3);
            const log = [p];
            let calls = 0;
            class Holder {
                get entries(): Promise<number>[] { if (++calls === 2) throw "get"; return log; }
            }
            const h = new Holder();
            function key(): "length" { console.log("key"); return "length"; }
            function size() { console.log("rhs"); throw "value"; }
            try { h.entries[key()] = size() as any; } catch (e) { console.log(e); }
            try { h.entries[key()] = 0; } catch (e) { console.log(e); }
            console.log(calls, log[0] === p);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("key\nrhs\nvalue\nget\n2 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void LengthOnlyAliasCanReplacePush()
    {
        const string source = """
            const log: Promise<number>[] = [];
            function reset(items: {length: number}, key: "length") { items[key] = 0; }
            reset(log, "push" as any);
            try { log.push(Promise.resolve(1)); } catch (e) { console.log(e instanceof TypeError); }
            console.log(log.length, typeof log.push);
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true\n0 number\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void GenericResetRechecksTheActualKey()
    {
        const string source = """
            const p = Promise.resolve(5);
            const log: Promise<number>[] = [p];
            function reset<T extends Promise<number>[]>(items: T, key: "length") { return items[key] = 0; }
            console.log(reset(log, "length"), log.length);
            log.push(p);
            reset(log, "push" as any);
            try { log.push(p); } catch(e) { console.log(e instanceof TypeError); }
            console.log(log.length, log[0] === p);
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("0 0\ntrue\n1 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void MixedArrayUnionHonorsStructuralLengthSetters()
    {
        const string source = """
            const p = Promise.resolve(1);
            const log: Promise<number>[] = [p];
            class Sink {
                count = 4;
                get length(): number { console.log("get"); return this.count; }
                set length(v: number) { console.log("set", v, this.count); this.count = v + 2; }
            }
            function reset(target: Promise<number>[] | { length: number }, key: "length") {
                return target[key] = 0;
            }
            const sink = new Sink();
            console.log(reset(sink, "length"), sink.length);
            const plain = { length: 5, saved: p };
            console.log(reset(plain, "length"), plain.length, plain.saved === p);
            console.log(reset(log, "length"), log.length, 0 in log);
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("set 0 4\nget\n0 2\n0 0 true\n0 0 false\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void DynamicResetKeepsPendingIdentityAndCoercionOrder()
    {
        const string source = """
            let settle: any;
            const p = new Promise<number>(resolve => { settle = resolve; });
            const q = Promise.resolve(1);
            const log: Promise<number>[] = [p, q, p];
            const saved = log[2];
            const alias: any = log;
            saved.then(v => console.log("early", v));
            const key: any = { toString() {
                console.log("key");
                p.then(v => console.log("key then", v));
                return "length";
            } };
            function value() {
                console.log("rhs");
                queueMicrotask(() => console.log("tick", log.length, log[0] === saved));
                settle(1);
                return 0;
            }
            function reset(target: any) { target[key] = value(); }
            reset(alias);
            console.log(log.length, saved === p, saved !== q);
            log.push(saved);
            alias[0].then((v: number) => console.log("late", v));
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("rhs\nkey\n0 true true\ntick 1 true\nearly 1\nkey then 1\nlate 1\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void DynamicRefillResolvesTheMethodBeforeItsArgument()
    {
        const string source = """
            const p = Promise.resolve(7);
            function append(target: any, key: "length") {
                target[key] = 0;
                target.push(argument());
            }
            function argument() { console.log("arg"); return p; }
            const sink: any = {
                set length(x: number) { console.log("length", x); },
                get push() {
                    console.log("method");
                    return function(value: Promise<number>) { console.log(this === sink, value === p); };
                }
            };
            append(sink, "length");
            const items = [p];
            append(items, "length");
            console.log(items.length, items[0] === p);
            """;
        Assert.True(UsesClear(Compile(source), "append"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("length 0\nmethod\narg\ntrue true\narg\n1 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SparseResetRetainsPendingPromiseIdentityAndReactionOrder()
    {
        const string source = """
            let resolve: any;
            const p = new Promise<number>(r => { resolve = r; });
            const q = Promise.resolve(7);
            const log: Promise<number>[] = [p, q];
            const alias = log;
            log[1000001] = p;
            const kept = alias[1000001];
            kept.then(v => console.log("first", v));
            function key(): "length" {
                alias[0].then(v => console.log("second", v));
                queueMicrotask(() => console.log("tick", log.length, log[0] === kept, 1000001 in log));
                return "length";
            }
            function rhs(): number { resolve(7); return 0; }
            function reset() { log[key()] = rhs(); }
            reset();
            console.log(alias.length, kept === p, kept !== q, 1000001 in alias);
            alias.push(kept);
            log[0].then(v => console.log("late", v));
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("0 true true false\ntick 1 true false\nfirst 7\nsecond 7\nlate 7\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void NonConfigurableSparseIndexStopsTruncationWithoutReadingAccessors()
    {
        const string source = """
            "use strict";
            const p = Promise.resolve(3);
            const q = Promise.resolve(3);
            const log: Promise<number>[] = [p, q];
            log[4096] = q;
            log[8192] = p;
            log[1000000] = q;
            Object.defineProperty(log, "8192", { configurable: false });
            let reads = 0;
            Object.defineProperty(log, "1234567", { get() { reads++; return p; }, configurable: true });
            function reset(key: "length") { log[key] = 0; }
            try { reset("length"); } catch (e) { console.log(e instanceof TypeError); }
            console.log(log.length, reads, log[0] === p, log[4096] === q, log[8192] === p);
            console.log(1000000 in log, 1234567 in log);
            console.log(log.push(q), log[8193] === q);
            """;
        Assert.False(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true\n8193 0 true true true\nfalse false\n8194 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000001)]
    public void ComputedLegacySetterRunsAndIsRemovedOnReset(int index)
    {
        string source = $$"""
            const p = Promise.resolve(1);
            const log: Promise<number>[] = [p];
            function reset(key: "length") { log[key] = 0; }
            function install(name: string) {
                (log as any)[name]("{{index}}", (v: any) => console.log("setter", v === p));
            }
            install("__defineSetter__");
            log[{{index}}] = p;
            reset("length");
            console.log(log.length, {{index}} in log);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("setter true\n0 false\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SparseWritesRespectArrayIndexBoundsAndPreserveNamedProperties()
    {
        const string source = """
            const p: Promise<number> = Promise.resolve(1);
            const q = Promise.resolve(1);
            const log: Promise<number>[] = [q];
            function write(index: number) { return log[index] = p; }
            function reset(key: "length") { log[key] = 0; }
            write(-1);
            write(1.5);
            write(4294967295);
            console.log(log.length, log[0] === q);
            console.log(write(4294967294) === p, log.length, log[4294967294] === p);
            reset("length");
            console.log(log.length, 0 in log, 4294967294 in log);
            console.log(log[-1] === p, log[1.5] === p, log[4294967295] === p);
            log.push(q);
            console.log(log.length, log[0] === q);
            """;
        var assembly = Compile(source);
        Assert.True(UsesClear(assembly, "reset"));
        Assert.Contains(ReadInstructions(FindFunction(assembly, "write")), i =>
            i.Operand is MethodInfo { Name: "SetBoxedElement", DeclaringType.Name: "$Array" });
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("1 true\ntrue 4294967295 true\n0 false false\ntrue true true\n1 true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ImmediateResetStillEvaluatesTheStoreAndHonorsUnexpectedKeys()
    {
        const string source = """
            const p: Promise<number> = Promise.resolve(1);
            const q: Promise<number> = Promise.resolve(1);
            const log: Promise<number>[] = [q];
            let calls = 0;
            function item(): Promise<number> { calls++; return p; }
            function cycle(key: "length", pos: number) {
                log[pos] = item();
                log[key] = 0;
                console.log(calls, log.length, log[pos] === p, pos in log);
            }
            cycle("length", 64);
            cycle("length", 4294967295);
            cycle({ toString() {
                console.log("before", log.length, log[1000001] === p, log[1000001] !== q);
                return "length";
            } } as any, 1000001);
            cycle("tag" as any, 1023);
            """;
        var assembly = Compile(source);
        Assert.True(UsesClear(assembly, "cycle"));
        Assert.Contains(ReadInstructions(FindFunction(assembly, "cycle")), i =>
            i.Operand is MethodInfo { Name: "SetBoxedElement", DeclaringType.Name: "$Array" });
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("1 0 false false\n2 0 true true\nbefore 1000002 true true\n3 0 false false\n4 1024 true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ImmediateResetUsesTheKeyAfterTheStoredPromiseIsEvaluated()
    {
        const string source = """
            const p: Promise<number> = Promise.resolve(9);
            const log: Promise<number>[] = [];
            function run(key: "length") {
                function next(): Promise<number> {
                    key = "seen" as any;
                    return p;
                }
                log[1025] = next();
                log[key] = 0;
                console.log(log.length, log[1025] === p, (log as any).seen);
            }
            run("length");
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("1026 true 0\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ComputedLengthUsesTheOriginalReceiverEvenWhenTheKeyRebindsIt()
    {
        const string source = """
            const one = Promise.resolve(7);
            const two = Promise.resolve(7);
            let log: Promise<number>[] = [one];
            const alias = log;
            let calls = 0;
            function key(): "length" {
                if (++calls === 2) throw "key-error";
                log.push(two);
                log = [two];
                return "length";
            }
            function reset() { log[key()] = 0; }
            reset();
            console.log(calls, alias.length, 0 in alias, log.length, log[0] === two);
            try { reset(); } catch (e) { console.log(e); }
            console.log(calls, log.length, log[0] === two);
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("1 0 false 1 true\nkey-error\n2 1 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ComputedAssignmentUsesTheActualKeyAndReturnsZero()
    {
        const string source = """
            const one = Promise.resolve(7);
            const log: Promise<number>[] = [one, one];
            function reset(key: "length") { return log[key] = 0; }
            console.log(reset("0" as any), log.length, log[1] === one);
            const sym: any = Symbol("length");
            console.log(reset(sym), log.length, (log as any)[sym]);
            let calls = 0;
            const key: any = { toString() {
                if (++calls === 1) throw "stop";
                return "length";
            } };
            try { reset(key); } catch (e) { console.log(e, log.length); }
            console.log(reset(key), calls, log.length);
            log.push(one);
            console.log(reset(["len", "gth"].join("") as "length"), log.length);
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("0 2 true\n0 2 0\nstop 2\n0 2 0\n0 0\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData(".length")]
    [InlineData("['length']")]
    [InlineData("[lengthKey()]")]
    public void ResetClearsSparseEntriesAndHonorsNonArraySetters(string access)
    {
        string source = Setup(access) + """
            function lengthKey(): "length" { return "length"; }
            const sparse: Promise<number>[] = [one];
            sparse[1000001] = two;
            reset(sparse);
            sparse.push(two);
            console.log(sparse.length, sparse[0] === two, 1000001 in sparse);
            const obj: any = { length: 1, 0: one };
            reset(obj);
            console.log(obj.length, obj[0] === one);
            const missing: any = null;
            try { reset(missing); } catch (e) { console.log("null"); }
            try { reset(undefined as any); } catch (e) { console.log("undefined"); }
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Equal("1 true false\n0 true\nnull\nundefined\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("Object.freeze(log);", ".length")]
    [InlineData("Object.seal(log);", ".length")]
    [InlineData("Object.defineProperty(log, 'length', { writable: false });", ".length")]
    [InlineData("Object.defineProperty(log, '1', { configurable: false });", ".length")]
    [InlineData("Object.freeze(log);", "['length']")]
    [InlineData("Object.seal(log);", "['length']")]
    [InlineData("Object.defineProperty(log, 'length', { writable: false });", "['length']")]
    [InlineData("Object.defineProperty(log, '1', { configurable: false });", "['length']")]
    [InlineData("Object.seal(log);", "[lengthKey()]")]
    [InlineData("Object.defineProperty(log, '1', { configurable: false });", "[lengthKey()]")]
    public void ReadOnlyLengthOrElementsPreventDirectClear(string setup, string access)
    {
        string source = "\"use strict\";\n" + Setup(access) + $$"""
            function lengthKey(): "length" { return "length"; }
            const log: Promise<number>[] = [one, two];
            {{setup}}
            try { reset(log); } catch (e) { console.log("blocked"); }
            console.log(log.length, log[0] === one, log[1] === two);
            """;
        Assert.False(UsesClear(Compile(source), "reset"));
        Assert.Equal("blocked\n2 true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData(".length")]
    [InlineData("['length']")]
    [InlineData("[lengthKey()]")]
    public void ResetBetweenBatchesPreservesPendingReferencesAndReactionOrder(string access)
    {
        string source = Setup(access) + """
            function lengthKey(): "length" { return "length"; }
            let finish: any;
            const pending = new Promise<number>(resolve => { finish = resolve; });
            class Holder { p: Promise<number> = pending; }
            const h = new Holder();
            const log: Promise<number>[] = [];
            function read(cb: (p: Promise<number>) => void, n: number) {
                for (let i = 0; i < n; i++) cb(h.p);
            }
            const append = (p: Promise<number>) => { log.push(p); };
            read(append, 5);
            const saved = log[4];
            saved.then(v => console.log("first", v));
            reset(log);
            read(append, 3);
            queueMicrotask(() => console.log("tick"));
            log[0].then(v => console.log("second", v));
            finish(7);
            console.log(log.length, log[2] === saved, saved === pending);
            """;
        Assert.True(UsesClear(Compile(source), "reset"));
        Assert.Equal("3 true true\ntick\nfirst 7\nsecond 7\n", TestHarness.RunCompiledStandalone(source));
    }
}
