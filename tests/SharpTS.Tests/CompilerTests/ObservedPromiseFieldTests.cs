using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class ObservedPromiseFieldTests
{
    private const string Setup = """
        const one = Promise.resolve(1);
        const two = Promise.resolve(1);
        class Holder { p: Promise<number> = one; read() { return this.p; } }
        const h = new Holder();

        """;

    private const string Observers = """
        let matches = 0;
        let last = two;
        function observe(p: Promise<number>) {
            last = p;
            if (p === one) matches++;
        }
        function change(p: Promise<number>) {
            if (p === one) {
                h.p = two;
                matches++;
            } else {
                h.p = one;
            }
            last = p;
        }
        function run(n: number) {
            for (let i = 0; i < n; i++) change(h.p);
        }
        function replace(n: number) {
            for (let i = 0; i < n; i++) {
                h.p = (i & 1) === 0 ? two : one;
                observe(h.read());
            }
        }

        """;

    private const string Snapshots = """
        const out: Promise<number>[] = [];
        function save(n: number) {
            for (let i = 0; i < n; i++) out[i] = h.read();
        }
        function replace(n: number) {
            for (let i = 0; i < n; i++) {
                h.p = (i & 1) === 0 ? two : one;
                out[i] = h.p;
            }
        }

        """;

    [Fact]
    public void AReplacementChangesTheNextArgumentOnly()
    {
        const string source = Setup + Observers + """
            run(0);
            console.log(matches, last === two, h.p === one);
            run(6.5);
            console.log(matches, last === one, h.p === two);
            replace(6);
            console.log(matches, last === one, h.p === one);
            replace(3);
            console.log(matches, last === two, h.p === two);
            run(1);
            console.log(matches, last === two, h.p === one);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = StableNumericHotPathTests.Compile(source);
        foreach (string name in new[] { "run", "replace" })
        {
            var method = StableNumericHotPathTests.FindFunction(assembly, name);
            Assert.Contains(StableNumericHotPathTests.ReadInstructions(method),
                i => i.Operand?.Name == "get_IsCompletedSuccessfully");
        }
        Assert.Equal("0 true true\n4 true true\n7 true true\n8 true true\n8 true true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void AShadowedNameNeverRedirectsTheObserversCaptures()
    {
        string source = Setup + Observers.Replace("function run(n: number) {",
            "function run(n: number) { let matches = 100; let two = one; let last = one;") + """
            run(3);
            console.log(matches, last === one, h.p === two);
            """;
        Assert.Equal("2 true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void UninitializedObserverOutputThrowsAfterEarlierEffects()
    {
        string source = Setup + Observers.Replace("let last = two;", "") + """
            try { run(6); } catch (e) { console.log("caught", h.p === two, matches); }
            let last = two;
            run(2);
            console.log(matches, h.p === two, last === one);
            """;
        Assert.Equal("caught true 1\n2 true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ReplacedAndThrowingObserversRunInOrder()
    {
        const string source = Setup + Observers + """
            const saved: Promise<number>[] = [];
            (observe as any) = function(p: Promise<number>) {
                saved.push(p);
                if (saved.length === 3) throw "stop";
            };
            try { replace(8); } catch (e) {
                console.log(e, saved.length, saved[1] === one, saved[2] === two, h.p === two, matches);
            }
            """;
        Assert.Equal("stop 3 true true true 0\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ReusedArrayKeepsTheExactPrefixAndUntouchedSuffix()
    {
        const string source = Setup + Snapshots + """
            for (let n = 0; n < 130; n++) {
                replace(n);
                for (let j = 0; j < n; j++) {
                    if (out[j] !== ((j & 1) === 0 ? two : one)) throw "wrong reference";
                }
            }
            console.log(out.length, out[128] === two, h.p === two);
            save(3.5);
            console.log(out[0] === two, out[3] === two, out[5] === one, out.length);
            out[200000] = two;
            replace(8);
            console.log(out.length, out[7] === one, out[200000] === two);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = StableNumericHotPathTests.Compile(source);
        foreach (string name in new[] { "save", "replace" })
        {
            var method = StableNumericHotPathTests.FindFunction(assembly, name);
            Assert.Contains(StableNumericHotPathTests.ReadInstructions(method), i => i.Operand?.Name == "CopyTo");
        }
        Assert.Equal("129 true true\ntrue true true 129\n200001 true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void FirstElementIsVisibleBeforeReadingTheSecondBinding()
    {
        string source = Setup.Replace("const one = Promise.resolve(1);", "").Replace("= one;", "= two;") +
            Snapshots + """
            try { replace(4); } catch (e) { console.log("caught", out.length, out[0] === two, h.p === two); }
            const one = Promise.resolve(1);
            replace(4);
            console.log(out.length, out[1] === one, h.p === one);
            """;
        Assert.Equal("caught 1 true true\n4 true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SnapshotDestinationIsEvaluatedBeforeTheRead()
    {
        string source = Setup.Replace("const h = new Holder();", "") + """
            function save(n: number) {
                for (let i = 0; i < n; i++) out[i] = h.p;
            }
            save(0);
            try { save(3); } catch (e: any) { console.log(e.message.includes("out")); }
            const out: Promise<number>[] = [];
            const h = new Holder();
            """;
        Assert.Equal("true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void ASetterCanReplaceTheNextRead()
    {
        const string source = Setup + Snapshots + """
            Object.defineProperty(out, "1", { configurable: true, set(p: Promise<number>) {
                console.log("setter", p === one, out[0] === h.p);
                h.p = two;
            } });
            save(4);
            console.log(out.length, out[0] === one, out[1] === undefined, out[2] === two, out[3] === two);
            """;
        Assert.Equal("setter true true\n4 true true true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void PendingSnapshotsKeepReactionOrderAcrossReplacement(ExecutionMode mode)
    {
        string source = Setup.Replace("const one = Promise.resolve(1);",
            "let resolve: any; const one = new Promise<number>(r => { resolve = r; });")
            .Replace("const two = Promise.resolve(1);",
            "let reject: any; const two = new Promise<number>((r, f) => { reject = f; });") +
            Snapshots + """
            replace(6);
            out[0].catch(e => console.log("first", e));
            async function watch() {
                try { await out[2]; } catch (e) { console.log("caught", e, out[4] === two); }
                console.log("next", await out[3], h.p === two);
            }
            watch();
            out[4].catch(e => console.log("last", e));
            out[1].then(v => console.log("then", v));
            h.p = two;
            console.log("sync", out[5] === one);
            reject("bad");
            queueMicrotask(() => console.log("tick"));
            resolve(7);
            """;
        Assert.Equal("sync true\nfirst bad\ncaught bad true\nlast bad\ntick\nthen 7\nnext 7 true\n",
            TestHarness.Run(source, mode));
    }
}
