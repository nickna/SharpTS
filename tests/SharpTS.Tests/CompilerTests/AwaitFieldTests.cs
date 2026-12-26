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
        Assert.DoesNotContain(instructions, i => i.Operand is { Name: "InvalidatedFieldReads" });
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

    [Theory]
    [InlineData("class Holder { p: Promise<number> = first; read() { return this.p; } }", "new Holder()")]
    [InlineData("class Holder { p: Promise<number>; constructor(p: Promise<number>) { this.p = p; } }", "new Holder(first)")]
    [InlineData("class Holder { constructor(public p: Promise<number>) {} }", "new Holder(first)")]
    public void ParameterReloadsItsFieldAfterAnotherReferenceWritesIt(string declaration, string create)
    {
        string source = $$"""
            const first = Promise.resolve(1);
            const next = Promise.resolve(2);
            const last = Promise.resolve(4);
            {{declaration}}
            async function total(h: Holder, n: number) {
                let sum = 0;
                for (let i = 0; i < n; i++) sum += await h.p;
                return sum;
            }
            const h = {{create}};
            const alias = h;
            const a = total(h, 3);
            const b = total(h, 3);
            console.log(a !== b, h.p === first);
            alias.p = next;
            queueMicrotask(() => { alias.p = last; });
            a.then(v => console.log("a", v, h.p === last));
            b.then(v => console.log("b", v, h.p === last));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var instructions = StableNumericHotPathTests.ReadInstructions(TotalMachine(source).GetMethod("MoveNext")!);
        Assert.Contains(instructions, i => i.Operand is { Name: "get_P", DeclaringType.Name: "Holder" });
        Assert.Equal("true true\na 7 true\nb 7 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void AsyncMethodUsesLiveThisAndFallsBackForDerivedFields()
    {
        const string source = """
            const one = Promise.resolve(1);
            const two = Promise.resolve(2);
            class Holder {
                p: Promise<number> = one;
                async total(n: number) {
                    let sum = 0;
                    for (let i = 0; i < n; i++) sum += await this.p;
                    return sum;
                }
            }
            class Child extends Holder { p: Promise<number> = two; }
            const h = new Holder();
            const child = new Child();
            const a = h.total(3);
            const b = child.total(3);
            h.p = two;
            child.p = one;
            a.then(v => console.log(v, h.p === two));
            b.then(v => console.log(v, child.p === one));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var machines = StableNumericHotPathTests.Compile(source).GetTypes()
            .Where(t => t.Name.Contains("Holder_total", StringComparison.Ordinal) && t.Name.Contains(">d__")).ToArray();
        Assert.NotEmpty(machines);
        foreach (var machine in machines)
        {
            Assert.Equal(typeof(double), machine.GetField("i")!.FieldType);
            var instructions = StableNumericHotPathTests.ReadInstructions(machine.GetMethod("MoveNext")!);
            Assert.Contains(instructions, i => i.Operand is { Name: "get_P", DeclaringType.Name: "Holder" });
        }
        Assert.Equal("5 true\n4 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void MutableReceiverCanSwitchToAGetterThenBackDuringAwait(ExecutionMode mode)
    {
        string source = $$"""
            const one = Promise.resolve(1);
            const two = Promise.resolve(2);
            class Holder { p: Promise<number> = one; }
            const original = new Holder();
            let h: Holder = original;
            {{Loop}}
            let reads = 0;
            const other: any = {
                get p() {
                    reads++;
                    h = original;
                    return two;
                }
            };
            const a = total(3);
            h = other;
            queueMicrotask(() => console.log("tick", reads, h === original));
            a.then(v => console.log(v, reads, h.p === one));
            """;
        Assert.Equal("tick 1 true\n4 1 true\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void PublishedBeforeInitializationReadsMissingFieldAsUndefined()
    {
        const string source = """
            const first = Promise.resolve(1);
            class Holder {
                start = total(this, 2);
                p: Promise<number> = first;
                end = total(this, 2);
            }
            async function total(h: Holder, n: number) {
                let sum = 0;
                for (let i = 0; i < n; i++) sum += await h.p;
                return sum;
            }
            const h = new Holder();
            h.p = Promise.resolve(4);
            h.start.then(v => console.log("before", v));
            h.end.then(v => console.log("after", v));
            """;
        Assert.Equal("before NaN\nafter 5\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("Reflect.deleteProperty(h, 'p');", "NaN")]
    [InlineData("Object.defineProperty(h, 'p', { get() { return Promise.resolve(5); } });", "11")]
    public void DynamicChangesAfterSuspensionKeepOrdinaryLookup(string mutation, string expected)
    {
        string source = $$"""
            class Holder { p: Promise<number> = Promise.resolve(1); }
            async function total(h: Holder, n: number) {
                let sum = 0;
                for (let i = 0; i < n; i++) sum += await h.p;
                return sum;
            }
            const h = new Holder();
            const result = total(h, 3);
            {{mutation}}
            result.then(v => console.log(v));
            """;
        var instructions = StableNumericHotPathTests.ReadInstructions(TotalMachine(source).GetMethod("MoveNext")!);
        Assert.DoesNotContain(instructions, i => i.Operand is { Name: "get_P" });
        Assert.Equal(expected + "\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory]
    [InlineData("delete alias.p", "NaN")]
    [InlineData("Object.defineProperty(alias, 'p', change)", "7")]
    public void MutationInAnotherClassInitializerInvalidatesSuspendedRead(string mutation, string expected)
    {
        string source = $$"""
            const ready = Promise.resolve(1);
            class Holder { p: Promise<number> = ready; }
            async function total(h: Holder, n: number) {
                let sum = 0;
                for (let i = 0; i < n; i++) sum += await h.p;
                return sum;
            }
            const h = new Holder();
            const result = total(h, 3);
            const alias: any = h;
            const change = { get() { return Promise.resolve(3); } };
            class Change { accessor effect = {{mutation}}; }
            new Change();
            result.then(v => console.log(v));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal(expected + "\n", TestHarness.RunCompiledStandalone(source));
    }

    private static Type TotalMachine(string source) => StableNumericHotPathTests.Compile(source)
        .GetTypes().Single(t => t.Name.StartsWith("<total>d__", StringComparison.Ordinal));
}
