using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class TypedArrayLoopTests
{
    // The normal test harness installs a timeout, which deliberately selects
    // ordinary dispatch. Run both paths on the same source and live arguments.
    private static SharpTSFunction Parse(Interpreter interpreter, string body)
    {
        var statements = TestHarness.ParseOrThrow($$"""
            function run(a: any, n: number) {
                {{body}}
            }
            run;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        return Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
    }

    private static double Run(string body, SharpTSTypedArray array, double n, bool ordinary)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        using var cancellation = new CancellationTokenSource();
        if (ordinary) interpreter.SetWorkerTerminationToken(cancellation.Token);
        var run = Parse(interpreter, body);
        Assert.Equal(!ordinary, interpreter.CanOmitSynchronousScope);
        return run.CallV2(interpreter, [RuntimeValue.FromObject(array), RuntimeValue.FromNumber(n)]).AsNumber();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OffsetViewPreservesIntegerWrappingAndNeighborReads(bool ordinary)
    {
        var backing = new SharpTSArrayBuffer(24);
        var array = new SharpTSInt32Array(backing, 4, 4);
        var result = Run("""
            for (let i = 0; i < n; i++) { a[i] = i * 3 + (i % 3) + 4294967295; }
            for (let i = 0; i < n; i++) { a[i] += i * 0.5; }
            let sum = 0;
            for (let i = 1; i < n - 1; i++) sum = sum + (a[i - 1] - 2 * a[i] + a[i + 1]);
            return sum;
            """, array, 4, ordinary);
        var all = new SharpTSInt32Array(backing);
        Assert.Equal(new double[] { 0, -1, 3, 8, 9, 0 }, Enumerable.Range(0, 6).Select(all.ReadNumber));
        Assert.Equal(-3, result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NumericFillAndReductionKeepEvaluationOrder(bool ordinary)
    {
        var array = new SharpTSFloat64Array(4);
        var result = Run("""
            for (let i = 0; i < n; i++) a[i] = i * 1.5 + (i % 3);
            for (let i = 0; i < n; i++) a[i] += i * 0.5;
            let sum = 0;
            for (let i = 0; i < n; i++) sum = sum + a[i];
            return sum;
            """, array, 4, ordinary);
        Assert.Equal(15, result);

        array[0] = 1e20;
        array[1] = -1e20;
        array[2] = 1d;
        Assert.Equal(1, Run(Sum, array, 3, ordinary));
    }

    private const string Sum = """
        let sum = 0;
        for (let i = 0; i < n; i++) { sum = sum + a[i]; }
        return sum;
        """;

    [Fact]
    public void OutOfRangeFractionalAndChangingBoundsUseLiveSemantics()
    {
        var array = new SharpTSFloat64Array(3);
        array[0] = array[1] = array[2] = -1d;
        Assert.True(double.IsNaN(Run(Sum, array, 4, false)));
        Assert.Equal(-3, Run(Sum, array, 2.5, false));
        Assert.Equal(1, Run("""
            for (let i = 0; i < n; i++) n = n + a[i];
            return n;
            """, array, 3, false));
    }

    private sealed class CountingArray() : SharpTSFloat64Array(3)
    {
        public int Reads { get; private set; }
        public override object? this[int index]
        {
            get { Reads++; return 2d; }
            set => base[index] = value;
        }
    }

    [Fact]
    public void HostIndexersAndSideEffectingOperandsAreObservable()
    {
        var array = new CountingArray();
        Assert.Equal(6, Run(Sum, array, 3, false));
        Assert.Equal(3, array.Reads);
        Assert.Equal(1, Run("""
            function change() { n = 0; return 1; }
            for (let i = 0; i < n; i++) a[i] += change();
            return a[0] + a[1];
            """, new SharpTSFloat64Array(2), 2, false));
    }

    [Fact]
    public void PendingCallbacksObserveCompletedStepAndCanTerminateLoop()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var run = Parse(interpreter, Sum);
        var array = new SharpTSFloat64Array(4);
        array[0] = 5d;
        double? counter = null, total = null;
        interpreter.ScheduleTimer(0, 0, () =>
        {
            counter = interpreter.Environment.GetAt(0, "i").AsNumber();
            total = interpreter.Environment.GetAt(1, "sum").AsNumber();
            interpreter.SetWorkerTerminationToken(new CancellationToken(canceled: true));
        }, isInterval: false);
        Assert.Throws<WorkerTerminatedException>(() =>
            run.CallV2(interpreter, [RuntimeValue.FromObject(array), RuntimeValue.FromNumber(4)]));
        Assert.Equal(1d, counter);
        Assert.Equal(5d, total);
    }

    [Fact]
    public void NumericUpdatesDoNotAllocatePerTrip()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var run = Parse(interpreter, """
            for (let i = 0; i < n; i++) a[i] = i;
            for (let i = 0; i < n; i++) a[i] += i * 0.5;
            """ + Sum);
        RuntimeValue[] args = [RuntimeValue.FromObject(new SharpTSFloat64Array(10_000)), RuntimeValue.FromNumber(10_000)];
        var samples = AllocationTestHelper.MeasureRunAllocations(() => run.CallV2(interpreter, args).AsNumber(), 74_992_500);
        Assert.True(samples.Min() < 32_000, $"Allocated {samples.Min()} bytes for 30,000 iterations");
    }
}
