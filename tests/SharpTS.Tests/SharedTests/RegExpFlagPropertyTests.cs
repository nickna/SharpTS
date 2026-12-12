using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

/// <summary>
/// Tests for the newer RegExp flag accessor properties on instances
/// (sticky/dotAll/hasIndices/unicode/unicodeSets — issue #212).
/// Runs against both interpreter and compiler.
/// </summary>
public class RegExpFlagPropertyTests
{
    [Theory, ModeData]
    public void FlagProperties_SetFlags_ReadTrue(ExecutionMode mode)
    {
        var source = """
            console.log(/a/y.sticky);
            console.log(/a/s.dotAll);
            console.log(/a/d.hasIndices);
            console.log(/a/u.unicode);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\ntrue\ntrue\ntrue\n", output);
    }

    [Theory, ModeData]
    public void FlagProperties_UnsetFlags_ReadFalse(ExecutionMode mode)
    {
        var source = """
            console.log(/a/.sticky);
            console.log(/a/.dotAll);
            console.log(/a/.hasIndices);
            console.log(/a/.unicode);
            console.log(/a/.unicodeSets);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("false\nfalse\nfalse\nfalse\nfalse\n", output);
    }

    [Theory, ModeData]
    public void FlagsString_IncludesHasIndicesAndSticky(ExecutionMode mode)
    {
        var source = """
            console.log(/a/d.flags);
            console.log(/a/y.flags);
            console.log(/a/s.flags);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("d\ny\ns\n", output);
    }

    [Theory, ModeData]
    public void OwnAndInheritedGettersRespectBoundReceivers(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/g;
            let calls = 0;
            const receiver = { value: "bound" };
            function read(this: any) { calls++; return this.value; }
            Object.defineProperty(RegExp.prototype, "foo", { get: read.bind(receiver), configurable: true });
            Object.defineProperty(rx, "own", { get: read.bind(receiver) });
            console.log(rx.foo, rx.own, calls);
            Object.defineProperty(RegExp.prototype, "global", { get: read.bind({ value: true }), configurable: true });
            console.log(rx.global, rx.flags, calls);
            """;
        Assert.Equal("bound bound 2\ntrue g 4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FlagsReadLivePrototypeAccessorsAndObserveChangesToLaterFlags(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /x/g;
            const proto: any = RegExp.prototype;
            const original = Object.getOwnPropertyDescriptor(proto, "global")!.get!;
            let calls = 0;
            Object.defineProperty(proto, "global", { configurable: true, get() {
                calls++;
                return original.call(this);
            } });
            console.log(rx.global, rx.flags, "xx".replace(rx, "y"), calls);
            Object.defineProperty(rx, "hasIndices", { get() {
                delete proto.global;
                Object.defineProperty(proto, "ignoreCase", { value: true });
                return true;
            } });
            console.log(rx.flags, rx.global, calls);
            delete proto.flags;
            console.log(rx.flags);
            Object.defineProperty(proto, "flags", { get() { return this === rx ? "custom" : "wrong"; } });
            console.log(rx.flags);
            """;
        Assert.Equal("true g yy 3\ndi undefined 3\nundefined\ncustom\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void TypedAndBorrowedFlagsRespectOwnAndInheritedGetters(ExecutionMode mode)
    {
        const string source = """
            const rx: RegExp = /a/g;
            const readFlags = Object.getOwnPropertyDescriptor(RegExp.prototype, "flags")!.get!;
            let calls = 0;
            Object.defineProperty(rx, "global", { get() { calls++; return false; } });
            Object.defineProperty(RegExp.prototype, "ignoreCase", { get() { return this === rx; } });
            console.log(rx.global, rx.ignoreCase, rx.flags, readFlags.call(rx), calls);
            """;
        Assert.Equal("false true i i 3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReplaceAdvancesEmptyMatchesOverUnicodeCodePoints(ExecutionMode mode)
    {
        const string source = """
            const text = "😀";
            console.log(text.replace(new RegExp("(?:)", "gu"), "."));
            console.log(text.replace(new RegExp("(?:)", "gv"), "."));
            """;
        Assert.Equal(".😀.\n.😀.\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReplaceRechecksFlagsAndExecAfterObservableSymbolAndArgumentCoercion(ExecutionMode mode)
    {
        const string source = """
            const rx: any = /a/g;
            const intrinsic: any = RegExp.prototype[Symbol.replace];
            let order = "";
            Object.defineProperty(rx, Symbol.replace, { get() {
                order += "symbol>";
                return intrinsic;
            } });
            const replacement: any = { toString() {
                order += "value>";
                Object.defineProperty(rx, "global", { get() {
                    order += "global>";
                    rx.exec = function (): any { order += "exec"; return null; };
                    return true;
                } });
                return "x";
            } };
            console.log("aa".replace(rx, replacement), order);
            console.log("ab".replace(/(a)/g, "$1$&"));
            console.log("aa".replace(/a/g, (value: string, i: number) => value + i));
            const frozen: any = Object.freeze(/x/g);
            try { "x".replace(frozen, "y"); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("aa symbol>value>global>exec\naab\na0a1\ntrue\n", TestHarness.Run(source, mode));
    }
}
