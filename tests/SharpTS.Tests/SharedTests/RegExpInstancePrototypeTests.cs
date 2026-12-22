using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class RegExpInstancePrototypeTests
{
    [Theory, ModeData]
    public void ReplacementMethodIsUsedForReadsAndCallsOnOneInstance(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/;
            const base: any = {
                test: function (s: string) { return this === rx ? "custom" : "wrong"; }
            };
            Object.setPrototypeOf(rx, base);
            console.log(Object.getPrototypeOf(rx) === base, rx.test("x"));
            const detached = rx["test"];
            console.log(detached === base.test, detached.call(rx, "x"), detached.call(base, "x"));
            console.log(/a/.test("x"));
            """;
        Assert.Equal("true custom\ntrue custom wrong\nfalse\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NullPrototypeHidesMethodsAndAccessorsUntilRestored(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/g;
            const original = Object.getPrototypeOf(rx);
            rx.lastIndex = 1;
            Object.setPrototypeOf(rx, null);
            console.log(Object.getPrototypeOf(rx) === null, typeof rx.test, typeof rx.exec);
            console.log(typeof rx.source, typeof rx.global, rx.lastIndex);
            try { rx.test("ba"); } catch (e) { console.log(e instanceof TypeError); }
            Object.setPrototypeOf(rx, original);
            console.log(rx.test === original.test, rx.source, rx.global, rx.test("ba"), rx.lastIndex);
            """;
        Assert.Equal("true undefined undefined\nundefined undefined 1\ntrue\ntrue a true true 2\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PrototypeMembershipAndBorrowedTestUseDifferentChecks(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/;
            const original = Object.getPrototypeOf(rx);
            const test = rx.test;
            Object.setPrototypeOf(rx, null);
            console.log(rx instanceof RegExp, "test" in rx, Reflect.has(rx, "exec"), "lastIndex" in rx);
            console.log(test.call(rx, "a"));
            const derived: any = Object.create(original);
            derived.exec = function (s: string) { return null; };
            Object.setPrototypeOf(rx, derived);
            console.log(rx instanceof RegExp, "test" in rx, Reflect.has(rx, "exec"), rx.test("a"));
            """;
        Assert.Equal("false false false true\ntrue\ntrue true true false\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void TypedCallSelectsTestBeforeArgumentsAndExecOnTheNewPrototype(ExecutionMode mode)
    {
        const string source = """
            const rx: RegExp = /a/;
            const base = {
                test: function () { return "replacement"; },
                exec: function (s: string) { return this === rx && s === "x" ? {} : null; }
            };
            function change(): string {
                Object.setPrototypeOf(rx, base);
                return "x";
            }
            console.log(rx.test(change()), rx.test("x"));
            """;
        Assert.Equal("true replacement\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InheritedGetterReceivesTheRegExpAndOwnDataTakesPrecedence(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/;
            const base: any = {};
            let reads = 0;
            Object.defineProperty(base, "test", {
                get: function () {
                    reads++;
                    console.log(this === rx);
                    return function () { return this === rx ? "inherited" : "wrong"; };
                }
            });
            Object.setPrototypeOf(rx, Object.create(base));
            console.log(Object.getOwnPropertyDescriptor(rx, "test") === undefined, reads);
            console.log(rx.test("x"), reads);
            Object.defineProperty(rx, "test", { value: function () { return "own"; } });
            console.log(rx.test("x"), reads);
            """;
        Assert.Equal("true 0\ntrue\ninherited 1\nown 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InheritedToStringReadsSourceAndFlagsFromTheCurrentPrototype(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/gi;
            const base: any = Object.create(RegExp.prototype);
            Object.defineProperty(base, "source", { get() { return this === rx ? "custom" : "wrong"; } });
            Object.defineProperty(base, "ignoreCase", { value: false });
            Object.setPrototypeOf(rx, base);
            console.log(rx.source, rx.flags, rx.toString());
            Object.setPrototypeOf(rx, RegExp.prototype);
            console.log(rx.toString());
            """;
        Assert.Equal("custom g /custom/g\n/a/gi\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StringMethodsObserveInheritedExecAndSymbolReplacements(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/g;
            const base: any = Object.create(RegExp.prototype);
            let calls = 0;
            base.exec = function () { calls++; return null; };
            Object.setPrototypeOf(rx, base);
            console.log("aa".match(rx), "aa".replace(rx, "x"), calls);
            const replacement: any = {};
            replacement[Symbol.match] = function () { return this === rx ? "custom" : "wrong"; };
            Reflect.setPrototypeOf(rx, replacement);
            console.log("aa".match(rx), typeof rx[Symbol.search]);
            """;
        Assert.Equal("null aa 2\ncustom undefined\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NonExtensibleRegExpAllowsOnlyItsCurrentPrototype(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/;
            const original = Object.getPrototypeOf(rx);
            Object.preventExtensions(rx);
            console.log(Reflect.setPrototypeOf(rx, original), Reflect.setPrototypeOf(rx, {}));
            try { Object.setPrototypeOf(rx, null); } catch (e) { console.log(e instanceof TypeError); }
            console.log(Object.getPrototypeOf(rx) === original, rx.test("a"));
            """;
        Assert.Equal("true false\ntrue\ntrue true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void BorrowedTestUsesCallableWrappersAndFallsBackForNonCallableExec(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/;
            let calls = 0;
            rx.exec = (function (s: string) {
                console.log(this === rx, s);
                calls++;
                return null;
            }).bind(rx);
            console.log(RegExp.prototype.test.call(rx, "a"), calls);
            rx.exec = 42;
            console.log(RegExp.prototype.test.call(rx, "a"), calls);
            """;
        Assert.Equal("true a\nfalse 1\ntrue 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void GenericToStringCoercesBothValuesWithTheStringHint(ExecutionMode mode)
    {
        const string source = """
            const inner: any = /a/;
            Object.setPrototypeOf(inner, { toString() { return "custom"; } });
            const flag: any = /b/;
            flag[Symbol.toPrimitive] = function (hint: string) { return hint; };
            console.log(RegExp.prototype.toString.call({ source: inner, flags: flag }));
            console.log(RegExp.prototype.toString.call({ source: flag, flags: inner }));
            const proto: any = Object.getPrototypeOf(inner);
            proto[Symbol.toPrimitive] = function () { return this === inner ? "inherited" : "wrong"; };
            console.log(RegExp.prototype.toString.call({ source: inner, flags: "" }));
            flag[Symbol.toPrimitive] = function () { return Symbol(); };
            try { RegExp.prototype.toString.call({ source: "x", flags: flag }); }
            catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("/custom/string\n/string/custom\n/inherited/\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MembershipTraversesLongChainsAndStopsAtRepeatedProxyLinks(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/;
            let base: any = RegExp.prototype;
            for (let i = 0; i < 80; i++) base = Object.create(base);
            Object.setPrototypeOf(rx, base);
            console.log(rx instanceof RegExp);
            let calls = 0;
            const proxy: any = new Proxy({}, {
                getPrototypeOf() {
                    if (++calls > 4) throw new Error("cycled");
                    return proxy;
                }
            });
            Object.setPrototypeOf(rx, proxy);
            console.log(rx instanceof RegExp);
            """;
        Assert.Equal("true\nfalse\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ClassInstancePrototypeGettersKeepTheirReceiverAndAreNotReadByHas(ExecutionMode mode)
    {
        const string source = """
            class Base {}
            const base: any = new Base();
            const rx: any = /a/;
            const key = Symbol("key");
            let reads = 0;
            Object.defineProperty(base, "custom", { get() { reads++; return this === rx; } });
            Object.defineProperty(base, key, { get() { reads++; return this === rx; } });
            Object.setPrototypeOf(rx, base);
            console.log(Reflect.has(rx, "custom"), Reflect.has(rx, key), reads);
            console.log(rx.custom, rx[key], reads);
            """;
        Assert.Equal("true true 0\ntrue true 2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ProxyAndReflectPreventionLockTheSameRegExpAndEnforceTrapInvariants(ExecutionMode mode)
    {
        const string source = """
            const first: any = /a/;
            const second: any = /b/;
            Object.preventExtensions(new Proxy(first, {}));
            Reflect.preventExtensions(second);
            for (const rx of [first, second]) {
                console.log(Object.isExtensible(rx), Reflect.isExtensible(rx));
                console.log(Reflect.setPrototypeOf(rx, RegExp.prototype), Reflect.setPrototypeOf(rx, null));
                const proxy = new Proxy(rx, {
                    getPrototypeOf() { return null; },
                    setPrototypeOf() { return true; }
                });
                try { Object.getPrototypeOf(proxy); } catch (e) { console.log(e instanceof TypeError); }
                try { Reflect.setPrototypeOf(proxy, null); } catch (e) { console.log(e instanceof TypeError); }
            }
            """;
        const string expected = "false false\ntrue false\ntrue\ntrue\n";
        Assert.Equal(expected + expected, TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void BorrowedSplitReadsCustomSplitterBeforeCoercionOnlyOnce(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/;
            let reads = 0;
            const base: any = { toString() { return ","; } };
            const receiver: any = { toString() { return "one,two"; } };
            Object.defineProperty(base, Symbol.split, {
                get() {
                    if (++reads === 1) return undefined;
                    return function (arg: any) { return [this === rx, arg === receiver]; };
                }
            });
            Object.setPrototypeOf(rx, base);
            console.log(String.prototype.split.call(receiver, rx).join("|"), reads);
            console.log(String.prototype.split.call(receiver, rx).join("|"), reads);
            """;
        Assert.Equal("one|two 1\ntrue|true 2\n", TestHarness.Run(source, mode));
    }
}
