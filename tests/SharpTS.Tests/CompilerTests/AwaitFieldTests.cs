using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class AwaitFieldTests
{
    private const string Loop = """
        async function total(n: number) {
            let count = 0;
            for (let i = 0; i < n; i++) count += await h.p;
            return count;
        }
        """;

    [Theory]
    [InlineData("any")]
    [InlineData("number")]
    public void PrivateReceiverUsesLiveGetterAndNumericIndex(string element)
    {
        string source = $$"""
            const ready = Promise.resolve(1);
            const next = Promise.resolve(4);
            class Holder { p: Promise<{{element}}> = ready; }
            const h = new Holder();
            {{Loop}}
            async function run() {
                const saved = h.p;
                const result = total(3);
                h.p = next;
                console.log(saved === ready, h.p === next, await result);
            }
            run();
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var machine = TotalMachine(source);
        Assert.Equal(typeof(double), machine.GetField("i")!.FieldType);
        var instructions = StableNumericHotPathTests.ReadInstructions(machine.GetMethod("MoveNext")!).ToArray();
        Assert.Contains(instructions, i => i.Operand is { Name: "get_P", DeclaringType.Name: "Holder" });
        Assert.Contains(instructions, i => i.Operand is { Name: "AwaitValueToTask" });
        Assert.Equal("true true 9\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void PendingThenFulfilledFieldsKeepTheirPlaceAmongReactions(ExecutionMode mode)
    {
        string source = $$"""
            let settle: any;
            const first = new Promise<number>(resolve => { settle = resolve; });
            const second = Promise.resolve(2);
            const last = Promise.resolve(4);
            class Holder { p: Promise<number> = first; }
            const h = new Holder();
            {{Loop}}
            first.then(() => console.log("before", h.p === second));
            const result = total(3);
            result.then(v => console.log("sum", v, h.p === last));
            first.then(() => { console.log("after"); h.p = last; });
            h.p = second;
            settle(1);
            queueMicrotask(() => {
                console.log("tick");
                queueMicrotask(() => console.log("tail"));
            });
            console.log("sync", result !== first);
            """;
        Assert.Equal("sync true\nbefore true\nafter\ntick\ntail\nsum 7 true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RejectedReplacementStopsTheLoopInReactionOrder(ExecutionMode mode)
    {
        string source = $$"""
            let reject: any;
            const pending = new Promise<number>((ok, fail) => { reject = fail; });
            const first = Promise.resolve(1);
            class Holder { p: Promise<number> = first; }
            const h = new Holder();
            {{Loop}}
            pending.catch(e => console.log("early", e));
            const result = total(3);
            result.catch(e => console.log("await", e, h.p === first));
            h.p = pending;
            queueMicrotask(() => {
                pending.catch(e => console.log("late", e));
                h.p = first;
                reject("stop");
                queueMicrotask(() => console.log("tail"));
            });
            """;
        Assert.Equal("early stop\nlate stop\ntail\nawait stop true\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void GetterCanReplaceOrRejectOnEveryRead(ExecutionMode mode)
    {
        string source = $$"""
            let reads = 0;
            class Holder {
                get p(): Promise<number> {
                    reads++;
                    if (reads === 2) return Promise.reject("stop");
                    return Promise.resolve(reads);
                }
            }
            const h = new Holder();
            {{Loop}}
            total(4).catch(e => console.log(e, reads));
            console.log("sync", reads);
            queueMicrotask(() => console.log("tick", reads));
            """;
        Assert.Equal("sync 1\ntick 2\nstop 2\n", TestHarness.Run(source, mode));
    }

    [Theory]
    [InlineData("", "h")]
    [InlineData("function expose(): any { return h; }", "expose()")]
    public void EscapingReceiverCanLoseItsOwnPropertyAfterSuspension(string before, string escape)
    {
        string source = $$"""
            const ready = Promise.resolve(1);
            class Holder { p: Promise<any> = ready; }
            {{before}}
            const h = new Holder();
            {{Loop}}
            const result = total(2);
            const alias: any = {{escape}};
            console.log(delete alias.p);
            result.then(v => console.log(v));
            """;
        var instructions = StableNumericHotPathTests.ReadInstructions(TotalMachine(source).GetMethod("MoveNext")!);
        Assert.DoesNotContain(instructions, i => i.Operand is { Name: "get_P" });
        Assert.Equal("true\nNaN\n", TestHarness.RunCompiledStandalone(source));
    }

    private static Type TotalMachine(string source) => StableNumericHotPathTests.Compile(source)
        .GetTypes().Single(t => t.Name.StartsWith("<total>d__", StringComparison.Ordinal));
}
