using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public class RegExpReplacementTests
{
    [Fact]
    public void GlobalResetKeepsInitialLastIndexLazyUntilMutation()
    {
        using var interpreter = new Interpreter();
        var replace = StringBuiltIns.GetPrototypeMethod("replace")!;
        var regex = new SharpTSRegExp("foo", "g");
        string Replace() => replace.CallWithReceiverV2(interpreter, "foo foo",
            [RuntimeValue.FromObject(regex), RuntimeValue.FromString("bar")]).AsString();

        Assert.Equal("bar bar", Replace());
        Assert.True(regex.HasUnmaterializedLastIndex);
        regex.LastIndex = 4;
        Assert.Equal("bar bar", Replace());
        Assert.Equal(0, regex.LastIndex);
    }

    [Fact]
    public void FlagsReadLivePrototypeAccessorsAndObserveChangesToLaterFlags()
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
        Assert.Equal("true g yy 3\ndi undefined 3\nundefined\ncustom\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void ReplaceRechecksFlagsAndExecAfterObservableSymbolAndArgumentCoercion()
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
        Assert.Equal("aa symbol>value>global>exec\naab\na0a1\ntrue\n", TestHarness.RunInterpreted(source));
    }
}
