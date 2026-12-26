using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class PromiseFieldCountTests
{
    private const string Setup = """
        const one = Promise.resolve(1);
        const two = Promise.resolve(2);
        class Holder { p: Promise<number> = one; read() { return this.p; } }
        const h = new Holder();

        """;

    private const string Counts = """
        function direct(n: number) {
            let count = 0;
            for (let i = 0; i < n; i++) if (h.p === one) count++;
            return count;
        }
        function method(n: number) {
            let count = 0;
            for (let i = 0; i < n; i++) if (h.read() === one) count++;
            return count;
        }
        function replace(n: number) {
            let count = 0;
            for (let i = 0; i < n; i++) {
                h.p = (i & 1) === 0 ? two : one;
                if (h.p === two) count++;
            }
            return count;
        }

        """;

    [Fact]
    public void SharedCountsAlsoCheckForMethodShadows()
    {
        foreach (var prefix in new[] { "", "const alias = h;" })
        {
            string source = Setup + prefix + Counts + "console.log(direct(3), method(3), replace(4));";
            Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
            var assembly = StableNumericHotPathTests.Compile(source);
            foreach (string name in new[] { "direct", "method", "replace" })
            {
                var method = StableNumericHotPathTests.FindFunction(assembly, name);
                var instructions = StableNumericHotPathTests.ReadInstructions(method);
                bool guarded = instructions.Any(i => i.Operand is { Name: "Truncate", DeclaringType.Name: "Math" });
                Assert.True(guarded, $"Missing reduction for {name} with '{prefix}'");
                Assert.Equal(prefix.Length != 0 && name == "method", instructions.Any(i => i.Operand?.Name == "HasOwn"));
            }
        }
    }

    [Theory, ModeData]
    public void CountsLoadTheCurrentFieldAndLeaveTheLastReference(ExecutionMode mode)
    {
        const string source = Setup + Counts + """
            const saved = h.p;
            console.log(direct(0), method(-1), replace(NaN), h.p === one);
            console.log(replace(1), h.p === two, direct(4), method(4));
            console.log(replace(4), h.p === one, direct(4), method(4));
            console.log(replace(4.5), h.p === two, saved === one);
            h.p = Promise.resolve(1);
            console.log(direct(3), method(3), h.p === saved);
            h.p = saved;
            console.log(direct(2.5), method(2.5));
            """;
        Assert.Equal("0 0 0 true\n1 true 0 0\n2 true 4 4\n3 true true\n0 0 false\n3 3\n",
            TestHarness.Run(source, mode));
    }

    [Fact]
    public void BothAlternativesCanHaveTheSameIdentity()
    {
        string source = Setup.Replace("Promise.resolve(2)", "one") + Counts + """
            console.log(replace(6), replace(5), direct(3), method(4), h.p === one);
            """;
        Assert.Equal("6 5 3 4 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void NonTaskOddValueResumesAfterTheFirstComparison()
    {
        string source = Setup.Replace("const one = Promise.resolve(1);",
            "const one: Promise<number> = (42 as any);") + Counts + """
            console.log(replace(4), h.p === one, direct(3), method(4));
            console.log(replace(3), h.p === two, direct(2));
            """;
        Assert.Equal("2 true 3 4\n2 true 0\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void OneTripSkipsTheUninitializedArmAndTwoTripsPreserveTheFirstWrite()
    {
        const string source = """
            const two = Promise.resolve(2);
            class Holder { p: Promise<number> = Promise.resolve(0); read() { return this.p; } }
            const h = new Holder();
            """ + Counts + """
            console.log(replace(1), h.p === two);
            h.p = Promise.resolve(0);
            try { replace(2); } catch (e) { console.log("caught", h.p === two); }
            const one = Promise.resolve(1);
            console.log(replace(2), h.p === one);
            """;
        Assert.Equal("1 true\ncaught true\n1 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void NegativeZeroAndSeedsBeyondTheExactIncrementRangeArePreserved()
    {
        const string source = Setup + """
            function miss(n: number) {
                let count = -0;
                for (let i = 0; i < n; i++) if (h.p !== one) count++;
                return count;
            }
            function big(n: number) {
                let count = 9007199254740992;
                for (let i = 0; i < n; i++) if (h.p === one) count++;
                return count;
            }
            console.log(1 / miss(4), big(3));
            h.p = two;
            console.log(miss(5));
            """;
        Assert.Equal("-Infinity 9007199254740992\n5\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void PendingObserversKeepTheSavedPromiseAndReactionOrder(ExecutionMode mode)
    {
        string source = Setup.Replace("const one = Promise.resolve(1);",
            "let settle: any; const one = new Promise<number>(resolve => { settle = resolve; });") +
            Counts + """
            const saved = h.p;
            async function watch() {
                console.log("await", await h.p, saved === one, h.p === two);
                console.log("next", await h.p, h.p === one);
            }
            one.then(v => console.log("first", v, method(3)));
            watch();
            saved.then(v => console.log("last", v, replace(4), h.p === one));
            console.log("sync", direct(3), replace(3), h.p === two);
            queueMicrotask(() => console.log("tick"));
            settle(7);
            queueMicrotask(() => console.log("tail"));
            """;
        Assert.Equal("sync 3 2 true\ntick\nfirst 7 0\nawait 7 true true\nlast 7 2 true\ntail\nnext 2 true\n",
            TestHarness.Run(source, mode));
    }
}
