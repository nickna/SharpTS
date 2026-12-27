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
            i.Operand is MethodInfo { Name: nameof(List<object>.Clear) } method &&
            method.DeclaringType == typeof(List<object>));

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
    public void SparseAndNonArrayReceiversUseOrdinaryAssignment(string access)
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
