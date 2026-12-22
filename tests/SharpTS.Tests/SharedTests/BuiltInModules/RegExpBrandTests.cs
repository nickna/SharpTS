using SharpTS.Testing;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests.BuiltInModules;

public class RegExpBrandTests
{
    [Theory, ModeData]
    public void UtilRecognizesAndComparesDetachedMatchers(ExecutionMode mode)
    {
        const string source = """
            import { types, isDeepStrictEqual, inspect } from 'util';
            import { isRegExp } from 'node:util/types';
            const a = /abc/gi;
            const b = /abc/gi;
            const c = /def/gi;
            const d = /abc/i;
            for (const item of [a, b, c, d]) Object.setPrototypeOf(item, null);
            console.log(types.isRegExp(a), isRegExp(b), inspect(a));
            console.log(isRegExp(RegExp.prototype), isRegExp(Object.create(RegExp.prototype)));
            console.log(isDeepStrictEqual(a, b), isDeepStrictEqual(a, c), isDeepStrictEqual(a, d));
            b.lastIndex = 1;
            console.log(isDeepStrictEqual(a, b), isDeepStrictEqual(a, Object.create(null)));
            """;
        Assert.Equal("true true /abc/gi\nfalse false\ntrue false false\nfalse false\n", Run(source, mode));
    }

    [Theory, ModeData]
    public void V8PreservesStoredPatternAndFlags(ExecutionMode mode)
    {
        const string source = """
            import { serialize, deserialize } from 'v8';
            const rx = /abc/gi;
            Object.setPrototypeOf(rx, {
                get source() { throw new Error("read source"); },
                get flags() { throw new Error("read flags"); }
            });
            const restored: any = deserialize(serialize([rx, rx]));
            console.log(restored[0] === restored[1], restored[0] instanceof RegExp);
            console.log(restored[0].source, restored[0].flags, restored[0].test("ABC"));
            """;
        Assert.Equal("true true\nabc gi true\n", Run(source, mode));
    }

    [Theory, ModeData]
    public void AssertCallsTheSuppliedMatcherAfterPrototypeReplacement(ExecutionMode mode)
    {
        const string source = """
            import { match, doesNotMatch, rejects } from 'assert';
            const rx = /unused/;
            Object.setPrototypeOf(rx, {
                test(value) { console.log(value); return value === "yes"; }
            });
            match("yes", rx);
            doesNotMatch("no", rx);
            async function checkRejection() {
                try { await rejects(Promise.reject(new Error("wrong")), rx); }
                catch (error: any) { console.log(error.code); }
            }
            checkRejection();
            """;
        Assert.Equal("yes\nno\nwrong\nERR_ASSERTION\n", Run(source, mode));
    }

    private static string Run(string source, ExecutionMode mode) =>
        TestHarness.RunModules(new Dictionary<string, string> { ["main.ts"] = source }, "main.ts", mode);
}
