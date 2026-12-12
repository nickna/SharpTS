using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class MathLiveDispatchTests
{
    [Theory, ModeData]
    public void PassedMathObjectMayAcquireReplacementReturningAString(ExecutionMode mode)
    {
        const string source = """
            function change(o: any) { o.min = () => "custom"; }
            change(Math);
            console.log(Math.min("3" as any, 2));
            """;
        Assert.Equal("custom\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MixedCalls_EvaluateAllArgumentsBeforeOrderedConversions(ExecutionMode mode)
    {
        const string source = """
            const log: string[] = [];
            function arg(name: string, value: any): any {
                log.push("eval " + name);
                return { valueOf() {
                    log.push("convert " + name);
                    if (name === "bad") throw "failed";
                    return value;
                } };
            }
            console.log(Math.min(arg("a", "3"), 5, arg("b", 4)));
            console.log(log.join(","));
            log.length = 0;
            try { Math.max(NaN, arg("bad", 2), arg("c", 3)); }
            catch (error) { console.log(error); }
            console.log(log.join(","));
            const zero: any = "-0";
            console.log(Object.is(Math.min(0, zero), -0), Object.is(Math.max(zero, 0), 0));
            console.log(Number.isNaN(Math.max("x" as any, 2)));
            """;
        Assert.Equal("3\neval a,eval b,convert a,convert b\nfailed\neval bad,eval c,convert bad\ntrue true\ntrue\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LaterAwaitPreservesEarlierArguments(ExecutionMode mode)
    {
        const string source = """
            async function run() {
                const value: any = "6";
                console.log(Math.min(value, await Promise.resolve(8)));
                console.log(Math.max(7, await Promise.resolve(5)));
            }
            run();
            """;
        Assert.Equal("6\n7\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void AsyncGenerator_CatchesEarlierArgumentFailureBeforeYield(ExecutionMode mode)
    {
        const string source = """
            function fail(): any { throw "failed"; }
            async function* g() {
                try { Math.min(fail(), yield 1); }
                catch (e) { yield "caught"; }
            }
            async function run() {
                const it = g();
                console.log((await it.next()).value);
                console.log((await it.next()).done);
            }
            run();
            """;
        Assert.Equal("caught\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DirectAndLiveCalls_PreserveNumericEdgesAndConvertAfterNaN(ExecutionMode mode)
    {
        const string source = """
            console.log(Number.isNaN(Math.pow(1, NaN)), Number.isNaN(Math.pow(-1, Infinity)),
                Number.isNaN(Math.pow(1, -Infinity)));
            console.log(Math.pow(NaN, 0), Math.pow(-2, 3));
            console.log(Object.is(Math.log1p(-0), -0), Object.is(Math.expm1(-0), -0));
            console.log(Math.min(), Math.max(), Object.is(Math.min(0, -0), -0), Object.is(Math.max(-0, 0), 0));
            const later: any = { valueOf() { console.log("converted"); return 4; } };
            console.log(Number.isNaN(Math.min(NaN, 2, later)));
            try { Math.max(1, NaN, Symbol("x") as any); }
            catch (e) { console.log(e instanceof TypeError); }
            """;
        const string expected = "true true true\n1 -8\ntrue true\nInfinity -Infinity true true\nconverted\ntrue\ntrue\n";
        Assert.Equal(expected, TestHarness.Run(source, mode));
        Assert.Equal(expected, TestHarness.Run("function keep(value: any): void {} keep(Math);\n" + source, mode));
        Assert.Equal(expected, TestHarness.Run("(Math as any).custom = 1;\n" + source, mode));
    }
}
