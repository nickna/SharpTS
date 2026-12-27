using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class ArrayLengthCoercionTests
{
    [Theory]
    [InlineData("")]
    [InlineData("\"use strict\";")]
    public void ComputedLengthChecksBothConversionsBeforeRemovingEntries(string directive)
    {
        string source = directive + "\n" + """
            const first = Promise.resolve(1);
            const log: Promise<number>[] = [first];
            const key = "length";
            let calls = 0;
            const mismatch: any = { valueOf() { return calls++; } };
            try { log[key] = mismatch; } catch (e) { console.log(e instanceof RangeError); }
            console.log(calls, log.length, log[0] === first);

            calls = 0;
            const throwing: any = { valueOf() {
                if (++calls === 2) throw "second";
                return 0;
            } };
            try { log[key] = throwing; } catch (e) { console.log(e); }
            console.log(calls, log.length, log[0] === first);

            calls = 0;
            const wrapped: any = { valueOf() { return ++calls === 1 ? 4294967296 : 0; } };
            const result = (log[key] = wrapped);
            console.log(result === wrapped, calls, log.length, 0 in log);
            """;
        Assert.Equal("true\n2 1 true\nsecond\n2 1 true\ntrue 2 0 false\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("", 0, "")]
    [InlineData("\"use strict\";", 0, "true\n")]
    [InlineData("\"use strict\";", 1, "")]
    public void CoercionCanMakeLengthReadOnly(string directive, int requested, string error)
    {
        string source = directive + "\n" + $$"""
            const first = Promise.resolve(1);
            const log: Promise<number>[] = [first];
            const key = "length";
            let calls = 0;
            const rhs: any = { valueOf() {
                if (++calls === 1) Object.defineProperty(log, "length", { writable: false });
                return {{requested}};
            } };
            try { log[key] = rhs; } catch (e) { console.log(e instanceof TypeError); }
            console.log(calls, log.length, log[0] === first);
            """;
        Assert.Equal(error + "2 1 true\n", TestHarness.RunCompiledStandalone(source));
    }
}
