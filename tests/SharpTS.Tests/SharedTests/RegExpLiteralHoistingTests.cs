using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

/// <summary>
/// Guards the compiled-mode regex-literal hoisting optimization
/// (<c>RegexLiteralHoistAnalyzer</c> + <c>EmitRegexLiteral</c>). Hoisting shares
/// one <c>$RegExp</c> per literal site, so these tests pin the cases where that
/// must NOT change observable behavior. Each runs in both modes: the interpreter
/// (which never hoists) is the oracle, and compiled output must match it.
/// </summary>
public class RegExpLiteralHoistingTests
{
    [Theory, ModeData]
    public void TestInLoopChecksCurrentStringAndRepeatsCoercion(ExecutionMode mode)
    {
        const string source = """
            function scan(values: any[]): void {
                for (let i = 0; i < values.length; i++) {
                    const input: string = values[i];
                    try { console.log(/^(café|null)$/.test(input)); }
                    catch (e) { console.log(e instanceof TypeError ? "symbol" : "throw"); }
                }
            }
            let calls = 0;
            const obj: any = { toString() {
                calls++;
                if (calls === 2) throw "stop";
                return calls === 1 ? "café" : "";
            } };
            const s = Symbol("s");
            scan(["", "", "café", "café", "cafe", null, obj, obj, obj, s, s, "café"]);
            console.log(calls);
            """;

        Assert.Equal("false\nfalse\ntrue\ntrue\nfalse\ntrue\ntrue\nthrow\nfalse\nsymbol\nsymbol\ntrue\n3\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RepeatedTestsAtDistinctSitesDoNotShareResultsOrAffectLastIndex(ExecutionMode mode)
    {
        const string source = """
            const rx = /a/g;
            const alias = rx;
            const sticky = /a/y;
            const input = "aa";
            for (let i = 0; i < 3; i++) {
                console.log(/a/.test(input), /b/.test(input), alias.test(input), rx.lastIndex,
                    sticky.test(input), sticky.lastIndex);
            }
            """;
        Assert.Equal("true false true 1 true 1\ntrue false true 2 true 2\ntrue false false 0 false 0\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void TestUsesActualArgumentBehindStringAnnotation(ExecutionMode mode)
    {
        const string source = """
            function check(value: any): boolean {
                const input: string = value;
                return /^(café|undefined|null)$/.test(input);
            }
            console.log(check("café"), check("cafe"), check(""), check(null), check(undefined));
            let calls = 0;
            console.log(check({ toString() { calls++; return "café"; } }), calls);
            try { check({ toString() { calls++; throw "stop"; } }); }
            catch (e) { console.log(e, calls); }
            try { check(Symbol("s")); } catch (e) { console.log(e instanceof TypeError); }
            """;

        Assert.Equal("true false false true true\ntrue 1\nstop 2\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SymbolFromToStringThrowsBeforeValueOf(ExecutionMode mode)
    {
        const string source = """
            function check(value: any): boolean {
                const input: string = value;
                return /^ok$/.test(input);
            }
            let calls = 0;
            try {
                check({
                    toString() { return Symbol("s"); },
                    valueOf() { calls++; return "ok"; }
                });
            } catch (e) { console.log(e instanceof TypeError); }
            console.log(calls);
            """;
        Assert.Equal("true\n0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReplacedTestReceivesOriginalArgument(ExecutionMode mode)
    {
        const string source = """
            const original: any = (RegExp.prototype as any).test;
            const raw: any = { toString() { throw "unexpected"; } };
            const text: string = raw;
            let calls = 0;
            try {
                (RegExp.prototype as any).test = function(arg: any): boolean {
                    calls++;
                    return arg === raw;
                };
                for (let i = 0; i < 2; i++) console.log(/abc/.test(text));
                console.log(calls);
            } finally {
                (RegExp.prototype as any).test = original;
            }
            """;

        Assert.Equal("true\ntrue\n2\n", TestHarness.Run(source, mode));
    }

    // A global/sticky literal used as `.test` in a loop must NOT be hoisted: a
    // shared instance would advance lastIndex across evaluations. Fresh-per-eval
    // resets lastIndex each call, so every test of "aaa" matches → all true. A
    // shared instance would walk 0,1,2 then fail on the 4th.
    [Theory, ModeData]
    public void GlobalTestInLoop_NotHoisted_ResetsEachEvaluation(ExecutionMode mode)
    {
        var source = """
            function g(): boolean { return /a/g.test("aaa"); }
            console.log(g(), g(), g(), g());
            function y(): boolean { return /a/y.test("aaa"); }
            console.log(y(), y(), y(), y());
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("true true true true\ntrue true true true\n", output);
    }

    // A non-global, non-sticky literal as a `.test` receiver in a loop IS hoisted;
    // result must be unchanged (lastIndex is irrelevant without g/y).
    [Theory, ModeData]
    public void PlainTestInLoop_Hoisted_CountsCorrectly(ExecutionMode mode)
    {
        var source = """
            function count(n: number): number {
                let c = 0;
                for (let i = 0; i < n; i++) {
                    if (/^[a-z]+$/.test("abc")) c++;
                }
                return c;
            }
            console.log(count(5));
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("5\n", output);
    }

    // Stateless String.prototype consumers (match/replace/search/split) scan from
    // 0 and never read instance lastIndex, so the literal arg is hoisted even with
    // g — repeated calls must give identical results.
    [Theory, ModeData]
    public void StatelessStringConsumersInLoop_Hoisted_StableResults(ExecutionMode mode)
    {
        var source = """
            for (let i = 0; i < 3; i++) {
                console.log("a1b2".replace(/\d/g, "#"));
                console.log(("u1@h.com u2@h.com".match(/\w+@\w+\.\w+/g) || []).length);
                console.log("x,y,z".split(/,/).length);
                console.log("hello world".search(/world/));
            }
            """;

        var output = TestHarness.Run(source, mode);
        var line = "a#b#\n2\n3\n6\n";
        Assert.Equal(line + line + line, output);
    }

    [Theory, ModeData]
    public void PlainGlobalReplacementUsesOrdinalNonOverlappingMatches(ExecutionMode mode)
    {
        const string source = """
            console.log("aaaaa".replace(/aa/g, "xy"));
            console.log("a-⚡a-⚡".replace(/a-⚡/g, "!"));
            console.log("a\u0301á".replace(/á/g, "X"));
            console.log("no match".replace(/never/g, ""));
            console.log("aabaab".replace(/ab/g, ""));
            console.log("xy".replace(/x/g, "xx"));
            console.log("a.a".replace(/\./g, "$$"));
            console.log("Aa".replace(/a/gi, "x"));
            """;
        Assert.Equal("xyxya\n!!\na\u0301X\nno match\naa\nxxy\na$a\nxx\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReplacedStringMethodReceivesFreshRegExpAtEachEvaluation(ExecutionMode mode)
    {
        const string source = """
            let previous: any;
            let trace = "";
            Object.defineProperty(String.prototype, "replace", {
                get() {
                    trace += "get ";
                    return function(pattern: any, replacement: any): string {
                        trace += "call ";
                        const fresh = previous !== pattern;
                        previous = pattern;
                        return pattern.source + replacement + fresh;
                    };
                }
            });
            function replacement(): string { trace += "arg "; return "Q"; }
            function run(): string { return "abc".replace(/b/g, replacement()); }
            function generic(receiver: any): any { return receiver.replace(/b/g, replacement()); }
            console.log(run(), run(), generic("abc"), generic("abc"), trace);
            """;
        Assert.Equal("bQtrue bQtrue bQtrue bQtrue get arg call get arg call get arg call get arg call \n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void UserDefinedStringConsumerNameDoesNotShareRegExpArgument(ExecutionMode mode)
    {
        const string source = """
            let previous: any;
            const receiver = { replace(pattern: any) {
                const fresh = previous !== pattern;
                previous = pattern;
                return fresh;
            } };
            function run() { return receiver.replace(/ab/g); }
            console.log(run(), run());
            """;
        Assert.Equal("true true\n", TestHarness.Run(source, mode));
    }

    // An escaping literal that is value-equal to a hoisted one must stay a fresh,
    // independent instance (the analyzer keys by node identity, not value). Here
    // `/a/` is hoisted via `.test`; the value-equal `const r = /a/` is mutated and
    // must keep its own lastIndex.
    [Theory, ModeData]
    public void EscapingLiteral_ValueEqualToHoisted_StaysIndependent(ExecutionMode mode)
    {
        var source = """
            function uses(): boolean { return /a/.test("ba"); }
            const r = /a/;
            r.lastIndex = 7;
            console.log(uses());
            console.log(r.lastIndex);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\n7\n", output);
    }

    // Two evaluations of the same source literal are distinct objects (===
    // false). The literals appear in === position (not a consuming position), so
    // they are never hoisted — identity is preserved.
    [Theory, ModeData]
    public void RegexLiteralIdentity_NotHoistedInComparison(ExecutionMode mode)
    {
        var source = """
            console.log(/a/ === /a/);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("false\n", output);
    }
}
