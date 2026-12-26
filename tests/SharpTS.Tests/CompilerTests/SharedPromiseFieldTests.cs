using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class SharedPromiseFieldTests
{
    private const string Setup = """
        const one = Promise.resolve(1);
        const two = Promise.resolve(1);
        class Holder {
            p: Promise<number> = one;
            read() { return this.p; }
            matches(n: number) {
                let count = 0;
                for (let i = 0; i < n; i++) if (this.p === one) count++;
                return count;
            }
        }
        const a = new Holder();
        const b = new Holder();

        """;

    private const string Loops = """
        function direct(h: Holder, expected: Promise<number>, n: number) {
            let count = 0;
            for (let i = 0; i < n; i++) if (h.p === expected) ++count;
            return count;
        }
        function method(h: Holder, n: number) {
            let count = 0;
            for (let i = 0; i < n; i++) if (h.read() === one) count++;
            return count;
        }
        function replace(writer: Holder, reader: Holder, n: number) {
            let count = 0;
            for (let i = 0; i < n; i++) {
                writer.p = (i & 1) === 0 ? two : one;
                if (reader.p === two) count++;
            }
            return count;
        }

        """;

    [Fact]
    public void ReaderAndWriterNeedNotBeTheSameObject()
    {
        const string source = Setup + Loops + """
            console.log(replace(a, a, 7), a.p === two, b.p === one);
            console.log(replace(a, b, 6), a.p === one, b.p === one);
            console.log(replace(a, b, 3), a.p === two, b.p === one);
            console.log(replace(b, a, 8), a.p === two, b.p === one);
            console.log(direct(a, two, 2.5), direct(b, two, 3), a.matches(3), b.matches(4));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = StableNumericHotPathTests.Compile(source);
        foreach (string name in new[] { "direct", "method", "replace" })
        {
            var method = StableNumericHotPathTests.FindFunction(assembly, name);
            Assert.Contains(StableNumericHotPathTests.ReadInstructions(method), i => i.Operand?.Name == "Truncate");
        }
        Assert.Equal("4 true true\n0 true true\n0 true true\n8 true true\n3 0 0 4\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void LastReadAndWriteFollowTheCurrentReceiver()
    {
        const string source = Setup + """
            let current = a;
            function last(n: number) {
                let result = two;
                for (let i = 0; i < n; i++) result = current.p;
                return result;
            }
            function alternate(x: Promise<number>, y: Promise<number>, n: number) {
                for (let i = 0; i < n; i++) current.p = (i & 1) === 0 ? x : y;
            }
            function repeat(x: Promise<number>, n: number) {
                for (let i = 0; i < n; i++) current.p = x;
            }
            console.log(last(0) === two, last(5) === one);
            alternate(two, one, 4.5);
            console.log(last(3) === two, a.p === two);
            current = b;
            alternate(two, one, 6);
            console.log(last(7) === one, a.p === two);
            repeat(two, 0);
            console.log(last(1) === one);
            repeat(two, 5);
            console.log(last(2) === two);
            alternate(one, 42 as any, 4);
            console.log(last(4) === (42 as any));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = StableNumericHotPathTests.Compile(source);
        foreach (string name in new[] { "last", "alternate", "repeat" })
        {
            var method = StableNumericHotPathTests.FindFunction(assembly, name);
            Assert.Contains(StableNumericHotPathTests.ReadInstructions(method), i => i.Operand?.Name == "GetType");
        }
        Assert.Equal("true true\ntrue true\ntrue true\ntrue\ntrue\ntrue\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void StructuralAccessorsAndOverridesRemainObservableEveryTrip()
    {
        const string source = Setup + Loops + """
            let reads = 0;
            let writes = 0;
            let current = one;
            const obj = {
                get p() { reads++; return current; },
                set p(v: Promise<number>) { writes++; current = v; },
                read() { return this.p; },
                matches(n: number) { return 0; }
            };
            console.log(direct(obj, one, 4), method(obj, 4), reads, writes);
            console.log(replace(obj, obj, 5), reads, writes, current === two);
            class Child extends Holder {
                read() { reads++; return two; }
            }
            console.log(method(new Child(), 3), reads);
            """;
        Assert.Equal("4 4 8 0\n3 13 5 true\n0 16\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void FirstAssignmentPrecedesTheReaderBindingCheck()
    {
        const string source = Setup + """
            function run(n: number) {
                let count = 0;
                for (let i = 0; i < n; i++) {
                    a.p = two;
                    if (later.p === two) count++;
                }
                return count;
            }
            console.log(run(0), a.p === one);
            try { run(3); } catch (e) { console.log("caught", a.p === two); }
            const later = a;
            console.log(run(5));
            """;
        Assert.Equal("0 true\ncaught true\n5\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void PartiallyInitializedReceiversDoNotHaveAnInstalledFieldYet()
    {
        const string source = """
            const one = Promise.resolve(1);
            const two = Promise.resolve(1);
            class Holder {
                before = direct(this, one, 4);
                changed = replace(this, this, 3);
                prior = direct(this, one, 5);
                p: Promise<number> = one;
                after = direct(this, one, 7);
                read() { return this.p; }
            }
            """ + Loops + """
            const h = new Holder();
            console.log(h.before, h.changed, h.prior, h.after, h.p === one);
            """;
        Assert.Equal("0 2 0 7 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void AwaitAndCatchKeepTheOriginalPendingReference(ExecutionMode mode)
    {
        string source = Setup.Replace("const one = Promise.resolve(1);",
            "let fail: any; const one = new Promise<number>((resolve, reject) => { fail = reject; });") +
            Loops + """
            const alias = a;
            async function watch() {
                try { await alias.p; } catch (e) { console.log("watch", e, a.p === two, direct(a, one, 4)); }
                console.log("after", await a.p, alias.p === one);
            }
            one.catch(e => console.log("before", e));
            watch();
            a.p.catch(e => console.log("later", e, replace(a, alias, 4), alias.p === one));
            console.log("sync", replace(alias, a, 7), a.p === two);
            fail("no");
            queueMicrotask(() => console.log("tail"));
            """;
        Assert.Equal("sync 4 true\nbefore no\nwatch no true 0\nlater no 2 true\ntail\nafter 1 true\n",
            TestHarness.Run(source, mode));
    }
}
