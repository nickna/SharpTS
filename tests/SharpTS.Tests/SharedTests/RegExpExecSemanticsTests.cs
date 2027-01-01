using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

/// <summary>
/// Regression coverage for RegExpBuiltinExec argument coercion, capture
/// materialization, and observable lastIndex operations.
/// </summary>
public class RegExpExecSemanticsTests
{
    [Theory, ModeData]
    public void Test_CapturesTestBeforeArgumentsButResolvesExecAfterwards(ExecutionMode mode)
    {
        var source = """
            const proto: any = RegExp.prototype;
            const rx: any = /a/;
            const original: any = proto.test;
            function change(): string {
                proto.test = function (): string { return this === rx ? "replaced" : "wrong"; };
                rx.exec = function (s: string): any { return this === rx && s === "x" ? {} : null; };
                return "x";
            }
            console.log(rx.test(change()), rx.test("x"));
            let gets = 0;
            Object.defineProperty(rx, "test", {
                configurable: true,
                get: function (): any { gets++; return this === rx ? original : null; }
            });
            console.log(rx.test("x"), rx.test("a"), gets);
            delete rx.test;
            delete proto.test;
            try { rx.test("x"); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("true replaced\ntrue false 2\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Test_UsesLivePrototypeAndOwnAccessorsWithTheOriginalReceiver(ExecutionMode mode)
    {
        var source = """
            const proto: any = RegExp.prototype;
            const original: any = proto.test;
            const rx: any = /a/;
            proto.test = function (): any { return this === rx ? "replacement" : "wrong"; };
            console.log(rx.test("miss"));
            delete proto.test;
            console.log(typeof rx.test);
            Object.defineProperty(proto, "test", {
                configurable: true,
                get: function (): any { console.log(this === rx); return original; }
            });
            Object.defineProperty(rx, "exec", {
                get: function (): any { console.log(this === rx); return function (): any { return {}; }; }
            });
            console.log(rx.test("miss"));
            Object.defineProperty(rx, "test", { set: function (value: any) {} });
            console.log(typeof rx.test);
            """;
        Assert.Equal("replacement\nundefined\ntrue\ntrue\ntrue\nundefined\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Test_AcceptsCustomExecOnObjectsAndRejectsPrimitiveResults(ExecutionMode mode)
    {
        var source = """
            const test: any = RegExp.prototype.test;
            let value: any = /x/;
            const rx: any = { exec: function (): any { return value; } };
            console.log(test.call(rx, "x"));
            value = function () {};
            console.log(test.call(rx, "x"));
            value = null;
            console.log(test.call(rx, "x"));
            value = undefined;
            try { test.call(rx, "x"); } catch (e) { console.log(e instanceof TypeError); }
            value = 4;
            try { test.call(rx, "x"); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("true\ntrue\nfalse\ntrue\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RegExpLiteral_ReflectsLastIndexAndKeepsEachInstancesStorageIndependent(ExecutionMode mode)
    {
        var source = """
            function fresh(): any { return /a/; }
            const first = fresh(), second = fresh();
            console.log(first !== second, first.lastIndex, second.lastIndex);
            const d = Object.getOwnPropertyDescriptor(first, "lastIndex")!;
            console.log(d.value, d.writable, d.enumerable, d.configurable);
            const index = { valueOf: function (): number { return 2; } };
            first.lastIndex = index;
            second.extra = 1;
            console.log(first.lastIndex === index, second.lastIndex, typeof first.extra);
            console.log(Object.keys(second).join(","), Object.hasOwn(second, "lastIndex"));
            Object.freeze(first);
            console.log(Object.getOwnPropertyDescriptor(first, "lastIndex")!.writable, second.test("a"));
            """;
        Assert.Equal("true 0 0\n0 true false false\ntrue 0 undefined\nextra true\nfalse true\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LastIndex_AssignedInStrictModeStartsTheNextExec(ExecutionMode mode)
    {
        var source = """
            "use strict";
            const dotted = /b/g;
            dotted.lastIndex = 2;
            console.log(dotted.lastIndex, dotted.exec("abcb")!.index, dotted.lastIndex);
            const indexed: any = /b/g;
            indexed["lastIndex"] = 2;
            console.log(indexed.exec("abcb").index);
            const locked: any = /b/g;
            Object.defineProperty(locked, "lastIndex", { value: 2, writable: false });
            try { locked.lastIndex = 0; } catch (e) { console.log(e instanceof TypeError); }
            console.log(locked.lastIndex);
            """;
        Assert.Equal("2 3 4\n3\ntrue\n2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LastIndex_StaysOneValueOnceItHasADescriptor(ExecutionMode mode)
    {
        var source = """
            const re: any = /b/y;
            Object.defineProperty(re, "lastIndex", { value: 0, writable: true });
            re.lastIndex = 1;
            console.log(re.exec("abcb").index, re.lastIndex, Object.getOwnPropertyDescriptor(re, "lastIndex")!.value);
            Object.defineProperty(re, "lastIndex", { value: 3 });
            console.log(re.exec("abcb").index, re.lastIndex);
            console.log(re.exec("abcb"), re.lastIndex);
            re.lastIndex = 1;
            Object.defineProperty(re, "lastIndex", { writable: false });
            console.log(re.lastIndex);
            try { re.exec("abcb"); } catch (e) { console.log(e instanceof TypeError, re.lastIndex); }
            const reflected: any = /b/g;
            console.log(Reflect.set(reflected, "lastIndex", 2), reflected.exec("abcb").index);
            """;
        Assert.Equal("1 2 2\n3 4\nnull 0\n1\ntrue 1\ntrue 3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LastIndex_KeepsAnyNumberUntilExecReadsIt(ExecutionMode mode)
    {
        var source = """
            for (const value of [4294967296, 2147483648, 2147483647, -1, 1.5, NaN, -0, 1]) {
                const re = /b/g;
                re.lastIndex = value;
                const kept = Object.is(re.lastIndex, value);
                const match = re.exec("abcb");
                console.log(kept, match === null ? "no match" : match.index, re.lastIndex);
            }
            """;
        var beyond = "true no match 0\n";
        var inside = "true 1 2\n";
        Assert.Equal(beyond + beyond + beyond + inside + inside + inside + inside + inside,
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LastIndex_KeepsNullUntilExecReadsIt(ExecutionMode mode)
    {
        var body = """
            const re: any = /b/g;
            re.lastIndex = null;
            console.log(re.lastIndex === null, re.lastIndex, Object.getOwnPropertyDescriptor(re, "lastIndex")!.value);
            console.log(re.exec("abcb").index, re.lastIndex, re.exec("abcb").index, re.lastIndex);
            re.lastIndex = null;
            console.log(re.exec("a"), re.lastIndex);
            const plain: any = /b/;
            plain.lastIndex = null;
            console.log(plain.test("abcb"), plain.lastIndex, "abcb".search(plain), plain.lastIndex);
            const described: any = /b/g;
            Object.defineProperty(described, "lastIndex", { value: null });
            console.log(described.lastIndex, described.exec("abcb").index, described.lastIndex);
            """;
        var expected = "true null null\n1 2 3 4\nnull 0\ntrue null 1 null\nnull 1 2\n";
        Assert.Equal(expected, TestHarness.Run(body, mode));
        Assert.Equal(expected, TestHarness.Run("\"use strict\";\n" + body, mode));
    }

    [Theory, ModeData]
    public void LastIndex_SearchTellsNegativeZeroFromZero(ExecutionMode mode)
    {
        var source = """
            const re: any = /b/;
            re.lastIndex = -0;
            console.log("ab".search(re), Object.is(re.lastIndex, -0));
            let after: any = undefined;
            re.exec = function (): any {
                console.log(Object.is(re.lastIndex, 0));
                if (after !== undefined) re.lastIndex = after;
                return null;
            };
            console.log("ab".search(re), Object.is(re.lastIndex, -0));
            re.lastIndex = 0;
            after = -0;
            console.log("ab".search(re), Object.is(re.lastIndex, 0));
            re.lastIndex = NaN;
            after = NaN;
            console.log("ab".search(re), re.lastIndex);
            """;
        Assert.Equal("1 true\ntrue\n-1 true\ntrue\n-1 true\ntrue\n-1 NaN\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Test_CoercesLastIndexOnceAndPreservesItOnSuccessAndFailure(ExecutionMode mode)
    {
        var source = """
            const re: any = /(a)\1/;
            let reads = 0;
            const index = { valueOf: function (): number { reads++; return 99; } };
            re.lastIndex = index;
            console.log(re.test("aa"), re.test("ab"), reads, re.lastIndex === index);
            re.lastIndex = { valueOf: function (): number { throw "coercion"; } };
            try { re.test("aa"); } catch (e) { console.log(e); }
            """;
        Assert.Equal("true false 2 true\ncoercion\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Test_ResolvesExecAfterInputCoercionAndBeforeLastIndexCoercion(ExecutionMode mode)
    {
        var source = """
            const re: any = /a/;
            let order = "";
            const input = { toString: function (): string {
                order += "input>";
                Object.defineProperty(re, "exec", {
                    configurable: true,
                    get: function (): any {
                        order += "get>";
                        return function (s: string): any { order += s; return {}; };
                    }
                });
                return "miss";
            } };
            console.log(re.test(input), order);

            const late: any = /a/;
            late.lastIndex = { valueOf: function (): number {
                late.exec = function (s: string): any { return null; };
                return 0;
            } };
            console.log(late.test("a"), late.test("a"));
            """;
        Assert.Equal("true input>get>miss\ntrue false\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Test_ObservesPrototypeExecAndRetainsGlobalAndStickyIndexUpdates(ExecutionMode mode)
    {
        var source = """
            const proto: any = RegExp.prototype;
            const original: any = proto.exec;
            let gets = 0;
            Object.defineProperty(proto, "exec", {
                configurable: true,
                get: function (): any { gets++; return original; }
            });
            console.log(/a/.test("a"), /a/.test("b"), gets);
            const global: any = /a/g;
            console.log(global.test("ba"), global.lastIndex, global.test("ba"), global.lastIndex);
            const sticky: any = /a/y;
            sticky.lastIndex = 1;
            console.log(sticky.test("ba"), sticky.lastIndex, sticky.test("ba"), sticky.lastIndex);
            """;
        Assert.Equal("true false 2\ntrue 2 false 0\ntrue 2 false 0\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void IntrinsicGlobalMatchBuffer_BecomesArrayBackingWithoutCopy()
    {
        var regexp = new SharpTSRegExp("[a-z]+", "g");
        var matches = regexp.MatchAll("alpha beta gamma");
        var result = new SharpTSArray(matches);

        Assert.Same(matches, result.Elements);
        Assert.Equal(new object?[] { "alpha", "beta", "gamma" }, result);
    }

    [Theory, ModeData]
    public void Exec_ReturnsUndefinedForUnmatchedCaptures(
        ExecutionMode mode)
    {
        var source = """
            let match: any = /((1)|(12))((3)|(23))/.exec("123");
            console.log(match[0] + ":" + match.index + ":" + match.input);
            console.log(match[3] === undefined);
            """;
        Assert.Equal("123:0:123\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Exec_ReadsRawLastIndexOnceAndPreservesItForNonGlobalRegExp(
        ExecutionMode mode)
    {
        var source = """
            let reads = 0;
            let counter: any = { valueOf: function (): any { reads++; return 0; } };
            let re: any = /./;
            re.lastIndex = counter;
            let match = re.exec("abc");
            console.log(match[0] + ":" + reads + ":" + (re.lastIndex === counter));
            """;
        Assert.Equal("a:1:true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Exec_GlobalRegExpWritesNumericLastIndexAfterCoercion(ExecutionMode mode)
    {
        var source = """
            let reads = 0;
            let re: any = /./g;
            re.lastIndex = { valueOf: function (): any { reads++; return 1; } };
            let match = re.exec("abc");
            console.log(match[0] + ":" + reads + ":" + re.lastIndex);
            """;
        Assert.Equal("b:1:2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Exec_MissingArgumentUsesUndefinedAndMethodIsNotConstructable(
        ExecutionMode mode)
    {
        var source = """
            console.log((/undefined/).exec()[0]);
            let exec: any = RegExp.prototype.exec;
            try {
                new exec();
                console.log("constructed");
            } catch (e) {
                console.log(e instanceof TypeError);
            }
            """;
        Assert.Equal("undefined\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Exec_CoercesExplicitNullAndReturnsAnArray(ExecutionMode mode)
    {
        var source = """
            let regexp: any = /ll|l/;
            let match: any = regexp.exec(null);
            console.log(match instanceof Array);
            console.log(match[0] + ":" + match.index + ":" + match.input);
            """;
        Assert.Equal("true\nll:2:null\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StringMatchAndReplace_IntrinsicGlobalRegExpResetLastIndex(
        ExecutionMode mode)
    {
        var source = """
            const matcher: any = /a/g;
            matcher.lastIndex = 2;
            const matches: any = "aba".match(matcher);
            console.log(matches.join(",") + ":" + matcher.lastIndex);

            const replacer: any = /a/g;
            replacer.lastIndex = 2;
            console.log("aba".replace(replacer, "x") + ":" + replacer.lastIndex);
            """;

        Assert.Equal("a,a:0\nxbx:0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StringMatch_ObservesSymbolAccessorBeforeCustomExec(
        ExecutionMode mode)
    {
        var source = """
            const intrinsicMatch: any = RegExp.prototype[Symbol.match];
            const intrinsicExec: any = RegExp.prototype.exec;
            const regexp: any = /a/g;
            let order: string = "";

            Object.defineProperty(regexp, Symbol.match, {
                configurable: true,
                get: function (): any {
                    order = order + "symbol>";
                    return intrinsicMatch;
                }
            });
            regexp.exec = function (input: string): any {
                order = order + "exec>";
                return intrinsicExec.call(this, input);
            };

            console.log("aba".match(regexp).join(","));
            console.log(order);
            """;

        Assert.Equal(
            "a,a\nsymbol>exec>exec>exec>\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StringReplace_InvokesPrototypeExecAccessorForEveryAttempt(
        ExecutionMode mode)
    {
        var source = """
            const intrinsicExec: any = RegExp.prototype.exec;
            let gets: number = 0;
            let calls: number = 0;
            Object.defineProperty(RegExp.prototype, "exec", {
                configurable: true,
                get: function (): any {
                    gets = gets + 1;
                    return function (input: string): any {
                        calls = calls + 1;
                        return intrinsicExec.call(this, input);
                    };
                }
            });

            console.log("aba".replace(/a/g, "x") + ":" + gets + ":" + calls);
            """;

        Assert.Equal("xbx:3:3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StringReplace_CustomExecDistinguishesNullAndUndefinedGroups(
        ExecutionMode mode)
    {
        const string source = """
            const withNull: any = /x/;
            withNull.exec = function(input: string): any {
                return { 0: "x", length: 1, index: 0, input: input, groups: null };
            };
            console.log("x".replace(withNull, function(): string {
                console.log(arguments.length, arguments[3] === null);
                return "present";
            }));

            const withoutGroups: any = /x/;
            withoutGroups.exec = function(input: string): any {
                return { 0: "x", length: 1, index: 0, input: input };
            };
            console.log("x".replace(withoutGroups, function(): string {
                console.log(arguments.length, arguments[3] === undefined);
                return "absent";
            }));

            try {
                console.log("x".replace(withNull, "$<name>"));
            } catch (error) {
                console.log(error instanceof TypeError);
            }
            """;

        Assert.Equal(
            "4 true\npresent\n3 true\nabsent\ntrue\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StringMatchAndReplace_InvokePrototypeSymbolOverrides(
        ExecutionMode mode)
    {
        var source = """
            RegExp.prototype[Symbol.match] = function (input: string): any {
                console.log("match:" + input + ":" + (this instanceof RegExp));
                return "custom-match";
            };
            RegExp.prototype[Symbol.replace] = function (
                input: string, replacement: any): any {
                console.log("replace:" + input + ":" + replacement + ":" +
                    (this instanceof RegExp));
                return "custom-replace";
            };

            console.log("aba".match(/a/g));
            console.log("aba".replace(/a/g, "x"));
            """;

        Assert.Equal(
            "match:aba:true\ncustom-match\n" +
            "replace:aba:x:true\ncustom-replace\n",
            TestHarness.Run(source, mode));
    }
}
