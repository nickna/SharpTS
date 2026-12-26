using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class DeletedPromiseFieldTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("delete alias.other;", false)]
    [InlineData("delete alias.p;", true)]
    [InlineData("delete alias[key];", true)]
    public void DirectReadOnlyNeedsAGuardForPotentiallyAffectedNames(string mutation, bool guarded)
    {
        string source = $$"""
            class Holder { p: Promise<number> = Promise.resolve(1); }
            function readField(h: Holder) { return h.p; }
            const h = new Holder();
            const alias: any = h;
            const key = "p";
            {{mutation}}
            console.log(readField(h));
            """;
        var assembly = StableNumericHotPathTests.Compile(source);
        var read = StableNumericHotPathTests.FindFunction(assembly, "readField");
        var body = StableNumericHotPathTests.ReadInstructions(read).ToArray();
        Assert.Contains(body, i => i.Operand?.Name == "get_P");
        Assert.Equal(guarded, body.Any(i => i.OpCode == OpCodes.Volatile));
    }

    [Theory]
    [InlineData("class Eraser { accessor removed = delete alias.p; }")]
    [InlineData("const Eraser = class { accessor removed = delete alias.p; };")]
    [InlineData("class Eraser { accessor removed = Reflect.deleteProperty(alias, 'p'); }")]
    public void TypedAndAliasedReadsAgreeAfterAutoAccessorDeletion(string declaration)
    {
        string source = $$"""
            const ready = Promise.resolve(1);
            class Holder { p: Promise<number> = ready; }
            const h = new Holder();
            const alias: any = h;
            {{declaration}}
            const e = new Eraser();
            console.log(e.removed, h.p === undefined, alias.p === undefined, h.p === ready);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true true true false\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("class Eraser { accessor removed = delete (h as any).p; }")]
    [InlineData("const Eraser = class { accessor removed = delete (h as any).p; };")]
    [InlineData("class Eraser { static removed = false; static { Eraser.removed = delete (h as any).p; } }")]
    public void InlineReceiverInAnotherClassNeedsObservableStorage(string declaration)
    {
        string source = $$"""
            const ready = Promise.resolve(1);
            class Holder { p: Promise<number> = ready; }
            const h = new Holder();
            {{declaration}}
            new Eraser();
            console.log(h.p === undefined, h.p === ready);
            """;
        Assert.Equal("true false\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void EarlierClosureCanDeleteAFieldOfALaterBinding()
    {
        const string source = """
            const ready = Promise.resolve(1);
            class Holder { p: Promise<number> = ready; }
            function erase() { return delete (h as any).p; }
            const h = new Holder();
            console.log(erase(), h.p === undefined, h.p === ready);
            """;
        Assert.Equal("true true false\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void IndirectDefinitionCanReplaceAFieldWithoutDeletingItFirst()
    {
        const string source = """
            const ready = Promise.resolve(1);
            const next = Promise.resolve(2);
            class Holder { p: Promise<number> = ready; }
            const h = new Holder();
            const empty: any = {};
            const C = empty.constructor;
            C.defineProperty(h, "p", { get() { return next; } });
            console.log(h.p === next, h.p === ready);
            """;
        Assert.Equal("true false\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void ReinstatedInheritedFieldKeepsIdentityAndObserverOrder(ExecutionMode mode)
    {
        const string source = """
            let settle: any;
            const ready = new Promise<number>(resolve => { settle = resolve; });
            const next = Promise.resolve(2);
            class Base { p: Promise<number> = ready; }
            class Holder extends Base { read() { return this.p; } }
            const h = new Holder();
            const sibling = new Holder();
            const alias: any = h;
            const saved = h.p;
            const read = h.read.bind(h);
            async function watch() {
                console.log("watch", await saved, saved === ready, h.p === next);
                console.log("now", await h.p);
            }
            ready.then(v => console.log("first", v));
            watch();
            saved.then(v => console.log("last", v));
            console.log(delete alias.p, h.p === undefined, h.read() === undefined, read() === undefined);
            alias.p = next;
            console.log(h.p === next, read() === next, sibling.p === ready);
            queueMicrotask(() => console.log("tick"));
            settle(7);
            queueMicrotask(() => console.log("tail"));
            """;
        Assert.Equal("true true true true\ntrue true true\ntick\nfirst 7\nwatch 7 true true\nlast 7\ntail\nnow 2\n",
            TestHarness.Run(source, mode));
    }

    [Fact]
    public void ReplacementGetterIsInvokedOncePerReadOnTheOriginalReceiver()
    {
        const string source = """
            const ready = Promise.resolve(1);
            const next = Promise.resolve(2);
            class Holder { constructor(public p: Promise<number>) {} }
            const h = new Holder(ready);
            const alias: any = h;
            let calls = 0;
            let reads = 0;
            function receiver() { calls++; return h; }
            const change = {
                get() { reads++; return reads === 1 ? next : ready; }
            };
            class Change {
                accessor removed = delete alias.p;
                accessor installed = Object.defineProperty(alias, "p", change);
            }
            const e = new Change();
            console.log(e.removed, e.installed === h, receiver().p === next, calls, reads);
            console.log(h.p === ready, reads);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true true true 1 1\ntrue 2\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("class Change { accessor removed = Reflect.deleteProperty(target, 'p'); }")]
    [InlineData("const Change = class { accessor removed = Reflect.deleteProperty(target, 'p'); };")]
    public void AutoAccessorInitializerAloneRetainsReflect(string declaration)
    {
        string source = $$"""
            const target: any = { p: 1 };
            {{declaration}}
            const c = new Change();
            console.log(c.removed, target.p === undefined);
            """;
        Assert.Equal("true true\n", TestHarness.RunCompiledStandalone(source));
    }
}
