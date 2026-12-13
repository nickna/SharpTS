using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class GuardedAtomicIncrementTests
{
    private const string Kernel = """
        function incrementCounter(message: any): void {
            const buffer = new SharedArrayBuffer(12);
            const all = new Int32Array(buffer);
            const view = new Int32Array(buffer, 4, 2);
            const count: number = message.count;
            const index: number = message.index;
            for (let i: number = 0; i < count; i++) {
                Atomics.add(view, index, 1);
            }
            console.log(all[0], all[1], all[2]);
        }

        """;

    [Fact]
    public void MessageNumbersHaveAPolledLoopWithoutPerIterationBoxing()
    {
        const string source = Kernel + "incrementCounter({ count: 3, index: 1 });";
        var code = ReadInstructions(FindFunction(Compile(source), "incrementCounter")).ToArray();
        var hot = code.TakeWhile(i => i.Operand is not MethodBase { Name: "AtomicsIncrementInt32Discarded" }).ToArray();
        Assert.Equal(2, code.Count(i => i.Operand is MethodBase { Name: "AtomicsIncrementInt32Discarded" }));
        Assert.Contains(hot, i => i.OpCode == OpCodes.Isinst && i.Operand == typeof(double));
        Assert.Contains(hot, i => i.OpCode == OpCodes.Volatile);
        Assert.DoesNotContain(hot.SkipWhile(i => i.OpCode != OpCodes.Volatile), i =>
            i.OpCode == OpCodes.Box || i.Operand is MethodBase { Name: "JsLessThan" or "ConvertToNumber" });
        Assert.Contains(code, i => i.Operand is MethodBase { Name: "JsLessThan" });
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void ViewOffsetsBoundsAndEmptyLoopsPreserveTheOriginalAccesses()
    {
        const string source = Kernel + """
            incrementCounter({ count: 3, index: 1 });
            incrementCounter({ count: 0, index: 2 });
            incrementCounter({ count: NaN, index: -1 });
            incrementCounter({ count: 1.5, index: 0 });
            try { incrementCounter({ count: 1, index: 2 }); }
            catch (e) { console.log(e instanceof RangeError); }
            try { incrementCounter({ count: 1, index: -1 }); }
            catch (e) { console.log(e instanceof RangeError); }
            """;
        Assert.Equal("0 0 3\n0 0 0\n0 0 0\n0 2 0\ntrue\ntrue\n", TestHarness.Run(source, ExecutionMode.Compiled));
    }

    [Fact]
    public void ObservableConversionsStayInsideTheLoopAndInSourceOrder()
    {
        const string source = Kernel + """
            let trace = "";
            let next = 0;
            const message: any = {};
            Object.defineProperty(message, "count", { get() {
                trace += "C";
                return { valueOf() { trace += "c"; return 2; } };
            } });
            Object.defineProperty(message, "index", { get() {
                trace += "I";
                return { valueOf() { trace += "i"; return next++; } };
            } });
            incrementCounter(message);
            console.log(trace);
            incrementCounter({ count: 0, index: { valueOf() { throw "unused"; } } });
            """;
        Assert.Equal("0 1 1\nCIcicic\n0 0 0\n", TestHarness.Run(source, ExecutionMode.Compiled));
    }

    [Fact]
    public void LocalAtomicsBindingOverridesTheIntrinsic()
    {
        const string source = """
            function runShadow(Atomics: any, message: any): void {
                const view = new Int32Array(new SharedArrayBuffer(4));
                const count: number = message.count;
                const index: number = message.index;
                for (let i = 0; i < count; ++i) Atomics.add(view, index, 1);
                console.log(view[0]);
            }
            runShadow({ add: (view: Int32Array, index: number, value: number) => {
                view[index] = view[index] + 5;
            } }, { count: 2, index: 0 });
            """;
        Assert.Equal("10\n", TestHarness.Run(source, ExecutionMode.Compiled));
    }

    [Fact]
    public void UnsignedFixedIndexWrapsAndConsumedAddsStillReturnTheOldValue()
    {
        const string source = """
            function wrapCounter(message: any): void {
                const view = new Uint32Array(new SharedArrayBuffer(4));
                const count: number = message.count;
                Atomics.store(view, 0, -2);
                for (let i = 0; i < count; ++i) Atomics.add(view, 0, 1);
                for (let j = 0; j < count; ++j) console.log(Atomics.add(view, 0, 1));
                console.log(Atomics.load(view, 0));
            }
            wrapCounter({ count: 3 });
            """;
        Assert.Equal("1\n2\n3\n4\n", TestHarness.Run(source, ExecutionMode.Compiled));
        var code = ReadInstructions(FindFunction(Compile(source), "wrapCounter")).ToArray();
        Assert.Equal(2, code.Count(i => i.Operand is MethodBase { Name: "AtomicsIncrementInt32Discarded" }));
        Assert.Single(code, i => i.Operand is MethodBase { Name: "AtomicsAddInt32" });
    }
}
