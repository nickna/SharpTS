using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class NumericIterationTests
{
    [Fact]
    public void GeneratorArithmeticAvoidsPerElementEnvironmentsAndNumberBoxes()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function* values(end: number) {
                for (let i = 0; i < end; i++) yield i;
            }
            function sum(end: number) {
                let total = 0;
                for (const item of values(end)) { total = total + item; }
                return total;
            }
            sum;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var sum = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] arguments = [RuntimeValue.FromNumber(10_000)];
        long[] samples = AllocationTestHelper.MeasureRunAllocations(
            () => sum.CallV2(interpreter, arguments).AsNumber(), 49_995_000);
        // A single boxed double per element costs 240,000 bytes.
        Assert.True(samples.Min() < 64_000, $"Allocated {samples.Min()} bytes for 10,000 items");
    }

    [Fact]
    public void GeneratorArithmeticUsesTheFactoryResultAndItsCapturedNext()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function* values() { for (let i = 0; i < 5; i++) yield i; }
            function sum() {
                let total: any = 0;
                const source: any = values();
                let calls = 0;
                const actual: any = {
                    next() {
                        if (this !== actual) throw "receiver";
                        this.next = () => { throw "next looked up twice"; };
                        calls++;
                        if (calls === 1) return { done: false, value: 3 };
                        if (calls === 2) return { done: false, value: "x" };
                        if (calls === 3) return { done: false, value: 4 };
                        return { done: true };
                    }
                };
                source[Symbol.iterator] = function() {
                    if (this !== source) throw "factory receiver";
                    return actual;
                };
                for (const item of source) total = total + item;
                return total;
            }
            sum;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var sum = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        Assert.Equal("3x4", sum.CallV2(interpreter, []).ToObject());
    }

    [Fact]
    public void ScopeElisionRechecksTheAccumulatorAfterANonnumericElement()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function sum() {
                let total: any = 0;
                for (const item of [1, 2, "x", 4]) total = total + item;
                return total;
            }
            sum;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var sum = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        Assert.True(interpreter.CanOmitSynchronousScope);
        Assert.Equal("3x4", sum.CallV2(interpreter, []).ToObject());
    }

    [Fact]
    public void PendingTimerSeesTheIterationBinding()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function product() {
                let total = 1;
                for (const item of [2, 3, 4]) total = total * item;
                return total;
            }
            product();
            """);
        new VariableResolver(interpreter).Resolve(statements);
        RuntimeEnvironment? captured = null;
        interpreter.ScheduleTimer(0, 0, () => captured = interpreter.Environment, isInterval: false);
        Assert.Equal(24d, interpreter.InterpretRepl(statements));
        Assert.NotNull(captured);
        Assert.Equal(2d, captured.GetAt(0, "item").AsNumber());

        interpreter.ScheduleTimer(0, 0, () =>
            interpreter.SetWorkerTerminationToken(new CancellationToken(canceled: true)), isInterval: false);
        Assert.Throws<WorkerTerminatedException>(() => interpreter.InterpretRepl(statements));
    }
}
