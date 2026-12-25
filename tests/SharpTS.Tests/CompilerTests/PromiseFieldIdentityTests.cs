using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class PromiseFieldIdentityTests
{
    [Fact]
    public void ReadsAndBoundMethodsReturnTheExactPromiseAfterReplacement()
    {
        const string source = """
            const first = Promise.resolve(1);
            const next = Promise.resolve(1);
            class Box {
                p: Promise<number> = first;
                count: number = 0;
                read() { return this.p; }
            }
            const box = new Box();
            const bound = box.read.bind(box);
            console.log(box.p === first, box.read() === first, bound() === first);
            box.p = next;
            console.log(box.p === next, box.read() === next, bound() === next, next !== first);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var box = StableNumericHotPathTests.Compile(source).GetTypes().Single(t => t.Name == "Box");
        Assert.Equal(typeof(object), box.GetProperty("P")!.PropertyType);
        Assert.Equal(typeof(double), box.GetProperty("Count")!.PropertyType);
        Assert.Equal("true true true\ntrue true true true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void ReplacingAPendingFieldKeepsItsObserversAndAwaitInOrder(ExecutionMode mode)
    {
        const string source = """
            let settle: any;
            const first = new Promise<number>(resolve => { settle = resolve; });
            const next = Promise.resolve(9);
            class Box {
                p: Promise<number> = first;
                read(): Promise<number> { return this.p; }
            }
            const box = new Box();
            const bound = box.read.bind(box);
            async function watch() {
                const saved = bound();
                console.log("await", await saved, saved === first, bound() === next);
                console.log("new", await box.p);
            }
            first.then(v => console.log("first", v));
            watch();
            box.p.then(v => console.log("last", v));
            box.p = next;
            queueMicrotask(() => console.log("queued", box.read() === next));
            settle(7);
            queueMicrotask(() => console.log("end"));
            """;
        Assert.Equal("queued true\nfirst 7\nawait 7 true true\nlast 7\nend\nnew 9\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RejectedVoidPromiseKeepsItsPlaceAmongReactions(ExecutionMode mode)
    {
        const string source = """
            const first: Promise<void> = Promise.reject("stop");
            const next = Promise.resolve();
            class Job { done: Promise<void> = first; }
            const job = new Job();
            async function watch() {
                const saved = job.done;
                try { await saved; }
                catch (e) { console.log("await", e, saved === first, job.done === next); }
            }
            first.catch(e => console.log("first", e));
            watch();
            job.done.catch(e => console.log("last", e));
            job.done = next;
            queueMicrotask(() => console.log("end"));
            """;
        Assert.Equal("first stop\nawait stop true true\nlast stop\nend\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StoringAThenableDoesNotAssimilateIt(ExecutionMode mode)
    {
        const string source = """
            const ready = Promise.resolve(4);
            let reads = 0;
            const value: any = {
                get then() {
                    reads++;
                    return (resolve: any) => resolve(8);
                }
            };
            class Box { p: Promise<number> = ready; }
            async function run() {
                const box = new Box();
                const alias: any = box;
                alias.p = value;
                console.log(box.p === value, reads);
                console.log(await box.p, reads);
                box.p = ready;
                console.log(alias.p === ready, await box.p);
            }
            run();
            """;
        Assert.Equal("true 0\n8 1\ntrue 4\n", TestHarness.Run(source, mode));
    }

    [Theory]
    [InlineData("class Box { constructor(public p: Promise<number>) {} }", "new Box(first)")]
    [InlineData("class Box { accessor p: Promise<number> = first; }", "new Box()")]
    [InlineData("const Box = class { p: Promise<number> = first; };", "new Box()")]
    [InlineData("type Result = Promise<number>; class Box { p: Result | null = first; }", "new Box()")]
    [InlineData("class Box<T> { p: Promise<T>; constructor(p: Promise<T>) { this.p = p; } }", "new Box<number>(first)")]
    public void FieldFormsStoreTheOriginalReference(string declaration, string construct)
    {
        string source = $$"""
            const first = Promise.resolve(1);
            const next = Promise.resolve(2);
            {{declaration}}
            const box = {{construct}};
            console.log(box.p === first);
            box.p = next;
            console.log(box.p === next);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true\ntrue\n", TestHarness.RunCompiledStandalone(source));
    }
}
