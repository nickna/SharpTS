using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public class JSONCyclesTests
{
    [Theory, ModeData]
    public void CycleThrowsBeforeReadingTheSameGetterAgain(ExecutionMode mode)
    {
        const string source = """
            let reads = 0;
            const obj: any = { get self() { reads++; return obj; } };
            try { JSON.stringify(obj); }
            catch (e) { console.log(e instanceof TypeError, reads); }
            try { JSON.stringify(obj, null, 2); }
            catch (e) { console.log(e instanceof TypeError, reads); }
            try { JSON.stringify(obj, ["self"]); }
            catch (e) { console.log(e instanceof TypeError, reads); }
            console.log(JSON.stringify(obj, (k: string, v: any) => k === "self" ? null : v), reads);
            """;
        if (mode == ExecutionMode.Compiled) Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true 1\ntrue 2\ntrue 3\n{\"self\":null} 4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DetectsArrayAncestorsAfterToJsonAndReplacer(ExecutionMode mode)
    {
        const string source = """
            let calls = 0;
            const a: any[] = [];
            a.push({ toJSON() { calls++; return a; } });
            try { JSON.stringify(a); } catch (e) { console.log(e instanceof TypeError, calls); }
            console.log(JSON.stringify(a, (k: string, v: any) => k === "0" ? 1 : v), calls);
            const root = [0];
            let changes = 0;
            try {
                JSON.stringify(root, (k: string, v: any) => {
                    if (k === "0") { changes++; return root; }
                    return v;
                });
            } catch (e) { console.log(e instanceof TypeError, changes); }
            """;
        Assert.Equal("true 1\n[1] 2\ntrue 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DeepSiblingsAndReentrantStringifyUseIndependentPaths(ExecutionMode mode)
    {
        const string source = """
            let reads = 0;
            let cyclic = true;
            const child: any = { get self() { reads++; return cyclic ? child : 1; } };
            const tree: any = [[[[child, child]]]];
            try { JSON.stringify(tree); } catch (e) { console.log(e instanceof TypeError, reads); }
            cyclic = false;
            console.log(JSON.stringify(tree), reads);
            let nested = false;
            const item: any = {
                get x() {
                    if (!nested) {
                        nested = true;
                        console.log(JSON.stringify(item));
                    }
                    return 2;
                }
            };
            console.log(JSON.stringify([item, item]));
            """;
        Assert.Equal("true 1\n[[[[{\"self\":1},{\"self\":1}]]]] 3\n{\"x\":2}\n[{\"x\":2},{\"x\":2}]\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PromiseCyclesKeepReceiverIdentityAndReactionOrder(ExecutionMode mode)
    {
        const string source = """
            let reads = 0;
            const p: any = Promise.resolve(42);
            Object.defineProperty(p, "self", {
                enumerable: true,
                get() { reads++; return this; }
            });
            p.then(() => console.log("first"));
            queueMicrotask(() => console.log("tick"));
            try { JSON.stringify(p); } catch (e) { console.log(e instanceof TypeError, reads); }
            console.log(JSON.stringify(p, (k: string, v: any) => k === "self" ? v === p : v), reads);
            p.then(() => console.log("last"));
            """;
        Assert.Equal("true 1\n{\"self\":true} 2\nfirst\ntick\nlast\n", TestHarness.Run(source, mode));
    }
}
