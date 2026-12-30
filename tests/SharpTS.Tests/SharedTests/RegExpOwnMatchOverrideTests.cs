using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class RegExpOwnMatchOverrideTests
{
    public static IEnumerable<object[]> Cases()
    {
        yield return new object[] { "native_own_null", """
            const value:any=/b/;value[Symbol.match]=null;console.log("abc".match(value)===null);
            """, "true\n" };
        yield return new object[] { "own-undefined", """
            const value:any=/b/;value[Symbol.match]=undefined;console.log("abc".match(value)===null);const result:any="/b/".match(value);console.log(result[0],result.index,result.input);
            """, "true\n/b/ 0 /b/\n" };
        yield return new object[] { "own-null-stringified-pattern", """
            const value:any=/b/g;value[Symbol.match]=null;value.lastIndex=2;console.log("abc".match(value)===null);const result:any="/b/g".match(value);console.log(result[0],result.index,value.lastIndex);
            """, "true\n/b/g 0 2\n" };
        yield return new object[] { "callable-and-removal", """
            const value:any=/b/;value[Symbol.match]=function(s:any){console.log(this===value,s);return "hook";};console.log("abc".match(value));delete value[Symbol.match];console.log("abc".match(value)![0]);
            """, "true abc\nhook\nb\n" };
        yield return new object[] { "noncallable-overrides", """
            const value:any=/b/;for(const method of [false,0,17,"x",{}]){value[Symbol.match]=method;try{"abc".match(value);}catch(e){console.log(e.name,e instanceof TypeError);}}
            """, "TypeError true\nTypeError true\nTypeError true\nTypeError true\nTypeError true\n" };
        yield return new object[] { "getter-and-fallback-order", """
            let order="";const value:any=/b/;Object.defineProperty(value,Symbol.match,{get(){order+="get>";return null;}});value.toString=function(){order+="string>";return "b";};console.log("abc".match(value)![0],order);
            """, "b get>string>\n" };
        yield return new object[] { "getter-call-receiver", """
            let order="";const value:any=/b/;Object.defineProperty(value,Symbol.match,{get(){order+="get>";return function(s:any){order+="call>";console.log(this===value);return s+"!";};}});value.toString=function(){throw "unexpected";};console.log("abc".match(value),order);
            """, "true\nabc! get>call>\n" };
        yield return new object[] { "abrupt-getter-and-coercion", """
            const original=new Error("original");const value:any=/b/;Object.defineProperty(value,Symbol.match,{get(){throw original;},configurable:true});try{"abc".match(value);}catch(e){console.log(e===original);}delete value[Symbol.match];value[Symbol.match]=null;value.toString=function(){throw original;};try{"abc".match(value);}catch(e){console.log(e===original);}
            """, "true\ntrue\n" };
        yield return new object[] { "prototype-replacement-observes-fresh-matcher", """
            const value:any=/b/;value[Symbol.match]=null;RegExp.prototype[Symbol.match]=function(s:any):any{console.log(this!==value,this.source.includes("/"),this.flags==="",s);return ["hook"];};console.log("abc".match(value)![0]);delete value[Symbol.match];console.log("abc".match(value)![0]);
            """, "true true true abc\nhook\nfalse false true abc\nhook\n" };
        yield return new object[] { "native-and-ordinary-fallback-controls", """
            console.log("aba".match(/a/g)!.join(","));const native:any="abc".match(/b/);console.log(native[0],native.index,native.input);const empty:any="abc".match(undefined);console.log(empty[0]==="",empty.index,empty.input);console.log("null".match(null)![0]);
            """, "a,a\nb 1 abc\ntrue 0 abc\nnull\n" };
        yield return new object[] { "undefined-pattern-prototype-receiver", """
            RegExp.prototype[Symbol.match]=function(s:any):any{console.log(this instanceof RegExp);return [typeof s,s];};console.log("abc".match(undefined)!.join("|"));
            """, "true\nstring|abc\n" };
        yield return new object[] { "borrowed-string-receiver", """
            const value:any=/b/;value[Symbol.match]=null;const match:any=String.prototype.match;console.log(match.call("abc",value)===null,match.apply("/b/",[value])[0],match.bind("/b/",value)()[0]);
            """, "true /b/ /b/\n" };
    }

    public static IEnumerable<object[]> SourceCases() => Cases().Select(row => row[1..]);
    public static IEnumerable<object[]> HostedCases() => Cases().Select(row => row[..2]);

    [Theory, MemberData(nameof(SourceCases))]
    public void MatchUsesRegExpCreateAfterNullishHooks(string source, string expected)
    {
        Assert.Equal(expected, TestHarness.Run(source, ExecutionMode.Compiled));
    }

    [Theory, ModeData]
    public void FactoryCopiesOnlyRegExpWithNullMatcher(ExecutionMode mode)
    {
        const string source = """
            const value: any = /b/gi;
            console.log(RegExp(value) === value);
            Object.defineProperty(value, Symbol.match, { value: null });
            const copy: any = RegExp(value);
            console.log(copy === value, copy instanceof RegExp, copy.source, copy.flags);
            """;
        Assert.Equal("true\nfalse true b gi\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FactoryReturnsRegExpUnlessItsMatcherIsFalsy(ExecutionMode mode)
    {
        const string source = """
            for (const matcher of [undefined, null, false, 0, "", true, "x"] as any[]) {
                const value: any = /b/g;
                Object.defineProperty(value, Symbol.match, { value: matcher });
                console.log(String(matcher), RegExp(value) === value, new RegExp(value) === value);
            }
            const plain: any = /b/g;
            Object.defineProperty(plain, Symbol.match, { value: undefined });
            console.log(RegExp(plain, undefined) === plain, RegExp(plain, "i") === plain, RegExp(plain, "i").flags);
            plain.constructor = Object;
            console.log(RegExp(plain) === plain);
            const like: any = { [Symbol.match]: undefined, constructor: RegExp };
            console.log(RegExp(like) === like, RegExp(like).source);
            """;
        const string expected = """
            undefined true false
            null false false
            false false false
            0 false false
             false false
            true true false
            x true false
            true false i
            false
            false [object Object]

            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NullFlagsAreInvalidAndMissingFlagsAreCopied(ExecutionMode mode)
    {
        const string source = """
            function attempt(run: () => any): void {
                try { const value: any = run(); console.log(value.source, value.flags); }
                catch (error: any) { console.log(error.name); }
            }
            const none: any = null;
            const global: any = /b/g;
            const like: any = { [Symbol.match]: true, source: "c", flags: "g", constructor: RegExp };
            attempt(() => RegExp(global, none));
            attempt(() => new RegExp(global, none));
            attempt(() => RegExp(like, none));
            attempt(() => new RegExp(like, none));
            const Alias: any = RegExp;
            attempt(() => new Alias(global, none));
            function copy(pattern: any, flags?: any): RegExp { return new RegExp(pattern, flags); }
            class Factory {
                make(pattern: any, flags?: any): RegExp { return RegExp(pattern, flags); }
            }
            attempt(() => copy(global));
            attempt(() => new Factory().make(global));
            attempt(() => new Factory().make(global, "i"));
            """;
        Assert.Equal(
            "SyntaxError\nSyntaxError\nSyntaxError\nSyntaxError\nSyntaxError\nb g\nb g\nb i\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FactoryReadsTheMatcherOnceWhateverTheFlags(ExecutionMode mode)
    {
        const string source = """
            let reads = 0;
            const throwing: any = /b/g;
            Object.defineProperty(throwing, Symbol.match, { get() { reads++; throw new Error("hook"); } });
            const like: any = { source: "c", flags: "g", constructor: Object };
            Object.defineProperty(like, Symbol.match, { get() { reads++; return true; } });
            const none: any = null;
            for (const flags of [none, "i", undefined] as any[]) {
                try { console.log(RegExp(throwing, flags).flags); }
                catch (error: any) { console.log(error.message, reads); }
            }
            reads = 0;
            console.log(RegExp(like, "i").flags, reads);
            """;
        Assert.Equal("hook 1\nhook 2\nhook 3\ni 1\n", TestHarness.Run(source, mode));
    }
}
