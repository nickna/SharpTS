using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class AtomicIncrementTests
{
    internal const string Kernel = """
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

    internal const string UnsignedKernel = """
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

    [Theory, ModeData]
    public void ViewOffsetsBoundsAndEmptyLoopsPreserveTheOriginalAccesses(ExecutionMode mode)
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
        Assert.Equal("0 0 3\n0 0 0\n0 0 0\n0 2 0\ntrue\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ConvertedIndicesMapNaNToZeroAndRejectOversizedValues(ExecutionMode mode)
    {
        const string source = Kernel + """
            incrementCounter({ count: 1, index: { valueOf() { return NaN; } } });
            incrementCounter({ count: 1, index: { valueOf() { return 1.9; } } });
            try { incrementCounter({ count: 1, index: { valueOf() { return 4294967296; } } }); }
            catch (e) { console.log(e instanceof RangeError); }
            """;
        Assert.Equal("0 1 0\n0 0 1\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ObservableConversionsStayInsideTheLoopAndInSourceOrder(ExecutionMode mode)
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
        Assert.Equal("0 1 1\nCIcicic\n0 0 0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LocalAtomicsBindingOverridesTheIntrinsic(ExecutionMode mode)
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
        Assert.Equal("10\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void UnsignedFixedIndexWrapsAndConsumedAddsStillReturnTheOldValue(ExecutionMode mode)
    {
        Assert.Equal("1\n2\n3\n4\n", TestHarness.Run(UnsignedKernel, mode));
    }
}
