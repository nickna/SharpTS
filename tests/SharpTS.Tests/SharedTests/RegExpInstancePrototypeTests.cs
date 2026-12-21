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
}
