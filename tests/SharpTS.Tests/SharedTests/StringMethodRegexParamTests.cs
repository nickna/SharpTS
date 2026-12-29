using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

/// <summary>
/// Regression for a type-check gap surfaced by the Phase 3i util migration:
/// <c>String.prototype.replace / replaceAll / split</c> were declared as
/// <c>(string, string) =&gt; string</c>, which rejected the RegExp overload
/// (<c>s.replace(/pat/, 'x')</c>) that JavaScript has always supported.
/// </summary>
public class StringMethodRegexParamTests
{
    [Theory, ModeData]
    public void Replace_WithRegex(ExecutionMode mode)
    {
        var source = @"
            const s = 'hello world';
            console.log(s.replace(/o/g, 'X'));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("hellX wXrld\n", output);
    }

    [Theory, ModeData]
    public void ReplaceAll_WithRegex(ExecutionMode mode)
    {
        var source = @"
            const s = 'a,b,c';
            console.log(s.replaceAll(/,/g, '-'));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("a-b-c\n", output);
    }

    [Theory, ModeData]
    public void Split_WithRegex(ExecutionMode mode)
    {
        var source = @"
            const s = 'one-two--three';
            const parts = s.split(/-+/);
            console.log(parts.length);
            console.log(parts[0]);
            console.log(parts[1]);
            console.log(parts[2]);
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("3\none\ntwo\nthree\n", output);
    }

    [Theory, ModeData]
    public void Replace_StringSecondArg_StillWorks(ExecutionMode mode)
    {
        // Make sure the widened signature didn't break the plain string form.
        var source = @"
            console.log('abc'.replace('b', 'B'));
        ";
        var output = TestHarness.Run(source, mode);
        Assert.Equal("aBc\n", output);
    }

    [Theory, ModeData]
    public void Replace_ReplacementObjectWhoseToStringReturnsObject_ThrowsTypeError(
        ExecutionMode mode)
    {
        var source = """
            const replacement: any = {
                toString() { return function() {}; }
            };
            const receiver: any = new Number(1100.00777001);
            (Number.prototype as any).replace = String.prototype.replace;
            try {
                receiver.replace(/77/, replacement);
                console.log("no throw");
            } catch (error: any) {
                console.log(error instanceof TypeError);
            }
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\n", output);
    }

    [Fact]
    public void Replace_OmittedReplacementUsesUndefined_InInterpreter()
    {
        var output = TestHarness.RunInterpreted("console.log('abc'.replace(/b/));");

        Assert.Equal("aundefinedc\n", output);
    }

    [Theory, ModeData]
    public void Search_OnBoxedStringReceiver(ExecutionMode mode)
    {
        var output = TestHarness.Run("""
            const value: any = new String("test string");
            console.log(value.search(/String/i));
            """, mode);

        Assert.Equal("5\n", output);
    }

    [Theory, ModeData]
    public void StringSearch_InterpretsNullMatchMarkerAsFalse(ExecutionMode mode)
    {
        var output = TestHarness.Run("""
            const needle: any = /abc/;
            const prototype: any = RegExp.prototype;
            const original = Object.getOwnPropertyDescriptor(prototype, Symbol.match)!;
            const attempt = (search: () => boolean): any => {
                try { return search(); }
                catch (e) { return e instanceof TypeError ? "TypeError" : e; }
            };
            const searchAll = () => console.log(attempt(() => "/abc/".includes(needle)),
                attempt(() => "/abc/".startsWith(needle)), attempt(() => "/abc/".endsWith(needle)));
            try {
                Object.defineProperty(prototype, Symbol.match, { value: null });
                console.log(needle[Symbol.match] === null);
                searchAll();
                Object.defineProperty(needle, Symbol.match, { value: undefined, configurable: true });
                console.log(needle[Symbol.match] === undefined);
                searchAll();
            } finally { Object.defineProperty(prototype, Symbol.match, original); }
            Object.defineProperty(needle, Symbol.match, { value: null });
            console.log(needle[Symbol.match] === null);
            searchAll();
            """, mode);
        Assert.Equal("true\ntrue true true\ntrue\nTypeError TypeError TypeError\ntrue\ntrue true true\n", output);
    }

    [Theory, ModeData]
    public void ReplaceAll_NonGlobalRegex_ThrowsTypeError(ExecutionMode mode)
    {
        var output = TestHarness.Run("""
            try { console.log("abcb".replaceAll(/b/, "x")); }
            catch (e) { console.log(e instanceof TypeError); }
            """, mode);
        Assert.Equal("true\n", output);
    }

    [Theory, ModeData]
    public void ReplaceAll_NonGlobalRegexWithNullMatchMarker_ReplacesOnce(ExecutionMode mode)
    {
        var output = TestHarness.Run("""
            const regex: any = /b/;
            Object.defineProperty(regex, Symbol.match, { value: null });
            try { console.log("abcb".replaceAll(regex, "x")); }
            catch (e) { console.log(e instanceof TypeError ? "TypeError" : e); }
            """, mode);
        Assert.Equal("axcb\n", output);
    }

    [Theory, ModeData]
    public void ReplaceAll_RegexInheritingNullReplaceHook_SearchesForItsString(ExecutionMode mode)
    {
        var output = TestHarness.Run("""
            const regex: any = /b/;
            Object.defineProperty(regex, Symbol.match, { value: null });
            const prototype: any = RegExp.prototype;
            const original = prototype[Symbol.replace];
            prototype[Symbol.replace] = null;
            try {
                console.log("abcb /b/".replaceAll(regex, "x"));
                console.log("abcb /b/".replaceAll(regex, () => "x"));
                console.log("abcb /b/g".replaceAll(/b/g, "x"));
            } catch (e: any) { console.log(e.name); }
            finally { prototype[Symbol.replace] = original; }
            """, mode);
        Assert.Equal("abcb x\nabcb x\nabcb x\n", output);
    }

    [Theory, ModeData]
    public void ReplaceAll_RegExpLikeWithoutGlobalFlag_ThrowsBeforeReplaceHook(ExecutionMode mode)
    {
        var output = TestHarness.Run("""
            const search: any = {
                flags: "",
                [Symbol.match]: true,
                [Symbol.replace]() { console.log("hook"); return "replaced"; }
            };
            try { console.log("abcb".replaceAll(search, "x")); }
            catch (e) { console.log(e instanceof TypeError); }
            """, mode);
        Assert.Equal("true\n", output);
    }
}
