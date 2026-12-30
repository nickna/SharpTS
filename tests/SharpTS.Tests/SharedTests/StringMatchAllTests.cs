using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

/// <summary>
/// Tests for String.prototype.matchAll().
/// </summary>
public class StringMatchAllTests
{
    [Fact]
    public void RegExp_SymbolMatchAll_ReturnsIterator_InInterpreter()
    {
        var output = TestHarness.RunInterpreted("""
            const regexp: any = /a/g;
            const iterator: any = regexp[Symbol.matchAll]("aba");
            const first: any = iterator.next();
            const second: any = iterator.next();
            const done: any = iterator.next();
            console.log(first.value[0] + ":" + first.value.index);
            console.log(second.value[0] + ":" + second.value.index);
            console.log(done.done);
            """);

        Assert.Equal("a:0\na:2\ntrue\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_BasicGlobalRegex_ReturnsAllMatches(ExecutionMode mode)
    {
        var source = """
            const str = "test1 test2 test3";
            const matches = Array.from(str.matchAll(/test\d/g));
            console.log(matches.length);
            const m0 = matches[0];
            const m1 = matches[1];
            const m2 = matches[2];
            console.log(m0["0"]);
            console.log(m1["0"]);
            console.log(m2["0"]);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("3\ntest1\ntest2\ntest3\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_AccessIndexProperty(ExecutionMode mode)
    {
        var source = """
            const str = "hello world";
            const matches = Array.from(str.matchAll(/\w+/g));
            console.log(matches[0].index);
            console.log(matches[1].index);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("0\n6\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_AccessInputProperty(ExecutionMode mode)
    {
        var source = """
            const str = "abc 123";
            const matches = Array.from(str.matchAll(/\d+/g));
            console.log(matches[0].input);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("abc 123\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_CaptureGroups(ExecutionMode mode)
    {
        var source = """
            const str = "12-ab 34-cd";
            const matches = Array.from(str.matchAll(/(\d+)-(\w+)/g));
            console.log(matches.length);
            console.log(matches[0]["0"]);
            console.log(matches[0]["1"]);
            console.log(matches[0]["2"]);
            console.log(matches[1]["0"]);
            console.log(matches[1]["1"]);
            console.log(matches[1]["2"]);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("2\n12-ab\n12\nab\n34-cd\n34\ncd\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_NoMatches_ReturnsEmptyArray(ExecutionMode mode)
    {
        var source = """
            const str = "hello world";
            const matches = Array.from(str.matchAll(/\d+/g));
            console.log(matches.length);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("0\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_NonGlobalRegex_ThrowsTypeError(ExecutionMode mode)
    {
        var source = """
            try {
                const matches = "hello".matchAll(/hello/);
                console.log("no error");
            } catch (e) {
                console.log(e instanceof TypeError);
            }
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_NonGlobalRegexWithNullMatchMarker_MatchesOnce(ExecutionMode mode)
    {
        var source = """
            const regex: any = /b/;
            Object.defineProperty(regex, Symbol.match, { value: null });
            try {
                console.log([..."abcb".matchAll(regex)].length);
            } catch (e) {
                console.log(e instanceof TypeError ? "TypeError" : e);
            }
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("1\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_RegexWithNullMatchMarker_FollowsItsFlagsAndLastIndex(ExecutionMode mode)
    {
        var source = """
            const indexes = (flags: string, lastIndex: number): string => {
                const regex: any = new RegExp("b", flags);
                Object.defineProperty(regex, Symbol.match, { value: null });
                regex.lastIndex = lastIndex;
                try {
                    const matches: any = Array.from("abcb".matchAll(regex));
                    return matches.map((match: any) => match.index).join(",");
                } catch (e: any) { return e.name; }
            };
            console.log(`plain at 2: [${indexes("", 2)}]`);
            console.log(`sticky at 0: [${indexes("y", 0)}]`);
            console.log(`sticky at 1: [${indexes("y", 1)}]`);
            console.log(`global at 2: [${indexes("g", 2)}]`);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("plain at 2: [1]\nsticky at 0: []\nsticky at 1: [1]\nglobal at 2: [3]\n", output);
    }

    // iterate(flags) runs matchAll with whatever `matcher` holds as the species result; results(flags) drains it.
    private const string SpeciesResults = """
        let matcher: any;
        function Species(): any { return matcher; }
        const iterate = (flags: string, text: string = "abcb"): any => {
            const regex: any = new RegExp("b", flags);
            Object.defineProperty(regex, Symbol.match, { value: null });
            regex.constructor = { [Symbol.species]: Species };
            return text.matchAll(regex);
        };
        const results = (flags: string): string => {
            try {
                const matches: any = Array.from(iterate(flags));
                return `${matches.length} [${matches.map((match: any) => match[0]).join(",")}]`;
            } catch (e: any) { return e.name; }
        };

        """;

    [Theory, ModeData]
    public void MatchAll_SpeciesReturningOrdinaryObject_CallsItsExec(ExecutionMode mode)
    {
        var source = SpeciesResults + """
            matcher = { exec(): any { return null; } };
            console.log(`no result: ${results("")}`);
            let calls = 0;
            matcher = { exec(): any { calls++; return calls < 3 ? ["r" + calls] : null; } };
            console.log(`two results: ${results("g")}`, calls);
            let empties = 0;
            matcher = { exec(): any { empties++; return empties === 1 ? [""] : null; } };
            console.log(`empty result: ${results("g")}`, empties, matcher.lastIndex);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("no result: 0 []\ntwo results: 2 [r1,r2] 3\nempty result: 1 [] 2 1\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_CustomMatcher_CallsExecOncePerNext(ExecutionMode mode)
    {
        var output = TestHarness.Run(SpeciesResults + """
            let calls = 0;
            matcher = { exec(): any { calls++; return calls === 1 ? ["b"] : null; } };
            const iterator: any = iterate("g");
            console.log(calls);
            const first: any = iterator.next();
            console.log(calls, first.done, first.value[0]);
            """, mode);

        Assert.Equal("0\n1 false b\n", output);
    }

    // An Iterator<any> receiver and an `any` receiver compile next() to different runtime helpers.
    [Theory, ModeData]
    public void MatchAll_CustomMatcher_CompletesWithoutAValue(ExecutionMode mode)
    {
        var output = TestHarness.Run(SpeciesResults + """
            let calls = 0;
            let limit = 0;
            matcher = { exec(): any { calls++; return calls <= limit ? ["b"] : null; } };
            const state = (result: any): string => `${result.done}:${result.value === undefined}`;
            const report = (label: string, created: number, first: any, second: any, third: any): void =>
                console.log(label, created, state(first), state(second), state(third), calls);
            for (const flags of ["", "g"]) {
                limit = flags === "g" ? 1 : 5;
                calls = 0;
                const untyped: any = iterate(flags);
                report(`any [${flags}]`, calls, untyped.next(), untyped.next(), untyped.next());
                calls = 0;
                const typed: Iterator<any> = iterate(flags);
                report(`typed [${flags}]`, calls, typed.next(), typed.next(), typed.next());
            }
            """, mode);

        Assert.Equal(
            "any [] 0 false:false true:true true:true 1\n" +
            "typed [] 0 false:false true:true true:true 1\n" +
            "any [g] 0 false:false true:true true:true 2\n" +
            "typed [g] 0 false:false true:true true:true 2\n",
            output);
    }

    [Theory, ModeData]
    public void MatchAll_CustomMatcher_AdvancesPastAnEmptyMatchBeforeReturningIt(ExecutionMode mode)
    {
        var output = TestHarness.Run(SpeciesResults + """
            let calls = 0;
            matcher = { exec(): any { calls++; return calls <= 5 ? [""] : null; } };
            iterate("g").next();
            console.log(calls, matcher.lastIndex);
            """, mode);

        Assert.Equal("1 1\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_CustomMatcher_AdvancesByCodePointOnlyInUnicodeModes(ExecutionMode mode)
    {
        var output = TestHarness.Run(SpeciesResults + """
            for (const flags of ["g", "gu", "gv"]) {
                let calls = 0;
                matcher = { exec(): any { calls++; return calls === 1 ? [""] : null; } };
                iterate(flags, "😀").next();
                console.log(flags, matcher.lastIndex);
            }
            """, mode);

        Assert.Equal("g 1\ngu 2\ngv 2\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_CustomMatcher_AdvancesFromTheLargestInt(ExecutionMode mode)
    {
        var output = TestHarness.Run(SpeciesResults + """
            for (const flags of ["g", "gu", "gv"]) {
                let calls = 0;
                matcher = {
                    exec(): any {
                        calls++;
                        matcher.lastIndex = 2147483647;
                        return [""];
                    }
                };
                const first = iterate(flags).next();
                console.log(flags, first.done, calls, matcher.lastIndex);
            }
            """, mode);

        Assert.Equal("g false 1 2147483648\ngu false 1 2147483648\ngv false 1 2147483648\n", output);
    }

    // Compiled only: the interpreter keeps lastIndex as a 32-bit integer.
    [Fact]
    public void MatchAll_CompiledCustomMatcher_AdvancesPastTheIntRange()
    {
        var output = TestHarness.RunCompiled(SpeciesResults + """
            const advanced = (flags: string, lastIndex: number): any => {
                let calls = 0;
                matcher = {
                    exec(): any {
                        calls++;
                        if (calls > 1) return null;
                        matcher.lastIndex = lastIndex;
                        return [""];
                    }
                };
                try { iterate(flags).next(); return matcher.lastIndex; } catch { return "threw"; }
            };
            for (const flags of ["g", "gu", "gv"]) {
                console.log(flags, advanced(flags, 2147483647), advanced(flags, 4294967296), advanced(flags, Infinity));
                console.log(flags, advanced(flags, NaN), advanced(flags, -1), advanced(flags, 1.5));
            }
            """);

        const string expected = "2147483648 4294967297 9007199254740992\n";
        Assert.Equal($"g {expected}g 1 1 2\ngu {expected}gu 1 1 2\ngv {expected}gv 1 1 2\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_CustomMatcher_ContinuesAfterABreakAndAfterAnError(ExecutionMode mode)
    {
        var output = TestHarness.Run(SpeciesResults + """
            let calls = 0;
            matcher = { exec(): any { calls++; return calls <= 5 ? ["b"] : null; } };
            let iterator: any = iterate("g");
            iterator.next();
            iterator.next();
            console.log(calls);
            for (const match of iterator) break;
            console.log(calls);
            const last: any = iterator.next();
            console.log(calls, last.done);

            const attempt = (step: () => string): string => {
                try { return step(); } catch (error: any) { return `threw ${error.message}`; }
            };
            calls = 0;
            matcher = {
                exec(): any {
                    calls++;
                    if (calls === 1) throw new Error("exec");
                    return calls === 2 ? ["b"] : null;
                }
            };
            console.log(attempt(() => { iterator = iterate("g"); return "created"; }), calls);
            console.log(attempt(() => iterator.next().value[0]), calls);
            console.log(attempt(() => iterator.next().value[0]), calls);
            """, mode);

        Assert.Equal("2\n3\n4 false\ncreated 0\nthrew exec 1\nb 2\n", output);
    }

    // Symbol.match is assigned: Object.defineProperty anywhere in a program turns the direct array path of for...of off.
    private const string AssignedMarker = """
        let calls = 0;
        const matcher: any = { exec(): any { calls++; return calls <= 5 ? ["b"] : null; } };
        function Species(): any { return matcher; }
        const regex: any = /b/g;
        regex[Symbol.match] = null;
        regex.constructor = { [Symbol.species]: Species };

        """;

    [Theory, ModeData]
    public void MatchAll_CustomMatcher_ForOfCallsExecOncePerIteration(ExecutionMode mode)
    {
        var output = TestHarness.Run(AssignedMarker + """
            for (const match of "abcb".matchAll(regex)) { console.log("call", match[0], calls); break; }
            calls = 0;
            const matches = "abcb".matchAll(regex);
            for (const match of matches) { console.log("variable", match[0], calls); break; }
            """, mode);

        Assert.Equal("call b 1\nvariable b 1\n", output);
    }

    // A native RegExp clamps a number assigned to lastIndex but keeps a string, so only the string reaches matchAll whole.
    [Fact]
    public void MatchAll_CompiledCustomMatcher_ReceivesALastIndexPastTheIntRange()
    {
        var output = TestHarness.RunCompiled(AssignedMarker + """
            regex.lastIndex = "4294967296";
            "abcb".matchAll(regex);
            console.log(matcher.lastIndex, calls);
            """);

        Assert.Equal("4294967296 0\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_CustomMatcher_NextNeedsNoAnnotation(ExecutionMode mode)
    {
        var output = TestHarness.Run(AssignedMarker + """
            const matches = "abcb".matchAll(regex);
            const first = matches.next();
            console.log(first.value[0], first.done, calls);
            """, mode);

        Assert.Equal("b false 1\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_GlobalRegexWithSpecies_PassesTheWholeStringToItsExec(ExecutionMode mode)
    {
        var source = """
            let matcher: any;
            function Species(): any { return matcher; }
            const regex: any = /b/g;
            regex.constructor = { [Symbol.species]: Species };
            const seen: string[] = [];
            matcher = {
                exec(s: string): any {
                    seen.push(s);
                    return seen.length === 1 ? { 0: "b", index: 1 } : null;
                }
            };
            const matches: any = Array.from("abcb".matchAll(regex));
            console.log(matches.length, seen.join("|"));
            """;

        Assert.Equal("1 abcb|abcb\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MatchAll_SpeciesReturningNonGlobalRegex_RepeatsItsMatch(ExecutionMode mode)
    {
        var source = SpeciesResults + """
            matcher = /b/;
            const iterator: any = iterate("g");
            console.log([1, 2, 3].map(() => iterator.next().value.index).join(","));
            """;

        Assert.Equal("1,1,1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MatchAll_GlobalRegex_FollowsStickyAndLastIndex(ExecutionMode mode)
    {
        var source = """
            const indexes = (text: string, regex: RegExp, lastIndex: number): string => {
                regex.lastIndex = lastIndex;
                const found = Array.from(text.matchAll(regex)).map((match: any) => match.index).join(",");
                return `[${found}] ${regex.lastIndex}`;
            };
            console.log("sticky", indexes("abcb", /b/gy, 0), indexes("abcb", /b/gy, 1), indexes("bbab", /b/gy, 0));
            console.log("global", indexes("abcb", /b/g, 2), indexes("abcb", /b/g, 4), indexes("abcb", /b/g, 10));
            console.log("empty", indexes("ab", /x*/g, 0), indexes("\u{1F600}b", /x*/g, 0), indexes("\u{1F600}b", /x*/gu, 0));
            """;

        Assert.Equal(
            "sticky [] 0 [1] 1 [0,1] 0\nglobal [3] 2 [] 4 [] 10\nempty [0,1,2] 0 [0,1,2,3] 0 [0,2,3] 0\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MatchAll_GlobalRegexWithReplacedPrototypeExec_CallsIt(ExecutionMode mode)
    {
        var source = """
            const prototype: any = RegExp.prototype;
            const original = prototype.exec;
            let calls = 0;
            prototype.exec = function(): any { calls++; return null; };
            try { console.log(Array.from("abcb".matchAll(/b/g)).length, calls); }
            finally { prototype.exec = original; }
            """;

        Assert.Equal("0 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MatchAll_Result_IsConsumedOnceByEveryConsumer(ExecutionMode mode)
    {
        var source = """
            const matches: any = "a1b2c3".matchAll(/[a-z](?<digit>\d)/g);
            for (const match of matches) { console.log(match[0], match.groups.digit); break; }
            const [whole, digit] = matches.next().value;
            console.log(whole, digit);
            console.log([...matches].map((match: any) => match[0]).join(","), [...matches].length, matches.next().done);
            """;

        Assert.Equal("a1 1\nb2 2\nc3 0 true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MatchAll_GlobalMatcherWithReplacedExec_CallsIt(ExecutionMode mode)
    {
        var source = SpeciesResults + """
            let calls = 0;
            matcher = /b/g;
            matcher.exec = function(): any { calls++; return calls === 1 ? ["own"] : null; };
            console.log(`own: ${results("g")}`, calls);
            calls = 0;
            matcher = /b/g;
            const prototype: any = RegExp.prototype;
            const original = prototype.exec;
            prototype.exec = function(): any { calls++; return calls === 1 ? ["inherited"] : null; };
            try { console.log(`inherited: ${results("g")}`, calls); }
            finally { prototype.exec = original; }
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("own: 1 [own] 2\ninherited: 1 [inherited] 2\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_EmptyMatchAtNegativeLastIndex_AdvancesFromZero(ExecutionMode mode)
    {
        var source = SpeciesResults + """
            for (const flags of ["g", "gu"]) {
                let calls = 0;
                matcher = {
                    exec(): any {
                        calls++;
                        if (calls > 1) return null;
                        matcher.lastIndex = -1;
                        return [""];
                    }
                };
                console.log(`${flags}: ${results(flags)}`, calls, matcher.lastIndex);
            }
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("g: 1 [] 2 1\ngu: 1 [] 2 1\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_MatcherWithReadOnlyLastIndex_ThrowsTypeError(ExecutionMode mode)
    {
        var source = SpeciesResults + """
            let calls = 0;
            matcher = { exec(): any { calls++; return null; } };
            Object.defineProperty(matcher, "lastIndex", { value: 0 });
            console.log(`from the start: ${results("g")}`, calls);
            matcher = Object.freeze({ exec(): any { calls++; return null; } });
            console.log(`frozen: ${results("g")}`, calls);
            matcher = /b/g;
            Object.defineProperty(matcher, "lastIndex", { writable: false });
            console.log(`native: ${results("g")}`, calls);
            calls = 0;
            matcher = {
                lastIndex: 0,
                exec(): any {
                    calls++;
                    Object.defineProperty(matcher, "lastIndex", { writable: false });
                    return calls < 4 ? [""] : null;
                }
            };
            console.log(`after a match: ${results("g")}`, calls);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("from the start: TypeError 0\nfrozen: TypeError 0\nnative: TypeError 0\nafter a match: TypeError 1\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_RegexWithNullishMatchAllHook_MatchesItsString(ExecutionMode mode)
    {
        var source = """
            const indexes = (flags: string, hook: any): string => {
                const regex: any = new RegExp("b", flags);
                Object.defineProperty(regex, Symbol.match, { value: null });
                Object.defineProperty(regex, Symbol.matchAll, { value: hook });
                try {
                    const matches: any = Array.from(("abcb /b/" + flags).matchAll(regex));
                    return matches.map((match: any) => match.index).join(",");
                } catch (e: any) { return e.name; }
            };
            console.log(`null: [${indexes("", null)}] [${indexes("g", null)}]`);
            console.log(`undefined: [${indexes("", undefined)}] [${indexes("g", undefined)}]`);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("null: [5] [5]\nundefined: [5] [5]\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_RegExpLikeWithoutGlobalFlag_ThrowsBeforeMatchAllHook(ExecutionMode mode)
    {
        var source = """
            const pattern: any = {
                flags: "",
                [Symbol.match]: true,
                [Symbol.matchAll]() { console.log("hook"); return []; }
            };
            try {
                "abcb".matchAll(pattern);
                console.log("no error");
            } catch (e) {
                console.log(e instanceof TypeError);
            }
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_BorrowedReceiver_ValidatesFlagsBeforeHookAndConversion(ExecutionMode mode)
    {
        var source = """
            const matchAll: any = String.prototype.matchAll;
            const receiver: any = { toString() { console.log("receiver"); return "abcb"; } };
            const pattern: any = {
                flags: "",
                [Symbol.match]: true,
                [Symbol.matchAll]() { console.log("hook"); return []; }
            };
            try {
                matchAll.call(receiver, pattern);
                console.log("no error");
            } catch (e) {
                console.log(e instanceof TypeError);
            }
            console.log(Array.from(matchAll.call(receiver, /b/g)).length);
            console.log(Array.from(matchAll.call(receiver, "b")).length);
            console.log(Array.from(matchAll.call(String.prototype, /o/g)).length);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("true\nreceiver\n2\nreceiver\n2\n0\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_ShorterLength_RemovesTheCaptures(ExecutionMode mode)
    {
        var source = """
            const results: any[] = ["a".matchAll(/(a)/g).next().value, /(a)/.exec("a"), "a".match(/(a)/)];
            for (const m of results) {
                m.length = 1;
                console.log(m.length, m[1], m.index, m.input);
            }
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("1 undefined 0 a\n1 undefined 0 a\n1 undefined 0 a\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_WithoutNamedGroups_GroupsIsAnUndefinedOwnProperty(ExecutionMode mode)
    {
        var source = """
            const results: any[] = ["a".matchAll(/a/g).next().value, /a/.exec("a"), "a".match(/a/)];
            for (const match of results) {
                const { groups = {} } = match;
                console.log(match.groups === undefined, groups === null, "groups" in match);
            }
            const named: any = "a".matchAll(/(?<letter>a)/g).next().value;
            const { groups = {} } = named;
            console.log(groups.letter);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("true false true\ntrue false true\ntrue false true\na\n", output);
    }

    [Theory, ModeData]
    public void MatchResult_KeepsANullStoredOnIt(ExecutionMode mode)
    {
        var source = """
            const results: any[] = ["a".matchAll(/a/g).next().value, /a/.exec("a"), "a".match(/a/)];
            for (const m of results) {
                m.groups = null;
                m.extra = null;
                console.log(m.groups === null, m.extra === null, m["extra"] === null);
            }
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("true true true\ntrue true true\ntrue true true\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_CustomExec_YieldsTheSameResultObject(ExecutionMode mode)
    {
        var output = TestHarness.Run(SpeciesResults + """
            const own: any = { 0: "x", groups: null };
            let calls = 0;
            matcher = { exec(): any { calls++; return calls === 1 ? own : null; } };
            const result: any = iterate("g").next().value;
            console.log(result === own, result.groups === null);
            """, mode);

        Assert.Equal("true true\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_ForOfIteration(ExecutionMode mode)
    {
        var source = """
            const str = "a1 b2 c3";
            const results: string[] = [];
            for (const match of str.matchAll(/[a-z]\d/g)) {
                results.push(match["0"]);
            }
            console.log(results.join(","));
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("a1,b2,c3\n", output);
    }

    [Theory, ModeData]
    public void MatchAll_StringPattern_MatchesLiterally(ExecutionMode mode)
    {
        var source = """
            const str = "foo bar foo baz foo";
            const matches = Array.from(str.matchAll("foo"));
            console.log(matches.length);
            console.log(matches[0]["0"]);
            console.log(matches[0].index);
            console.log(matches[2].index);
            """;

        var output = TestHarness.Run(source, mode);
        Assert.Equal("3\nfoo\n0\n16\n", output);
    }

    [Fact]
    public void MatchAll_StringPattern_UsesRegExpGrammar_InInterpreter()
    {
        var source = """
            const matches = Array.from("abc".matchAll("."));
            console.log(matches.length);
            console.log(matches[0]["0"]);
            console.log(matches[2]["0"]);
            """;

        var output = TestHarness.RunInterpreted(source);
        Assert.Equal("3\na\nc\n", output);
    }
}
