using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class NumericIterationTests
{
    [Theory]
    [InlineData("+", 16)]
    [InlineData("-", 4)]
    [InlineData("*", 60)]
    [InlineData("/", 10d / 3 / 2)]
    [InlineData("%", 0)]
    public void PartlyConsumedDescendingRangePreservesOrderAndCompletes(string op, double expected)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow($$"""
            function* values() { for (let i = 4; i >= 1; --i) yield i; }
            function run() {
                const iter = values();
                iter.next();
                let total = 10;
                for (const item of iter) total = total {{op}} item;
                return iter.next().done ? total : -1;
            }
            run();
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.True(interpreter.CanOmitSynchronousScope);
        Assert.Equal(expected, interpreter.InterpretRepl(statements));
    }

    [Fact]
    public void OverriddenNextCanChangeTheAccumulatorWhileResumingANumericRange()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function* values() { for (let i = 1; i <= 3; i++) yield i; }
            function run() {
                const iter: any = values();
                const next = iter.next;
                let total = 0;
                iter.next = () => {
                    total = total * 10;
                    return next.call(iter);
                };
                for (const item of iter) total = total + item;
                return total;
            }
            run();
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal(1230d, interpreter.InterpretRepl(statements));
    }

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
    public void GeneratorArithmeticRechecksTheAccumulatorWithScopeElisionEnabled()
    {
        // The shared harness installs a timeout token that disables scope elision.
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow(SharedTests.GeneratorTests.GeneratorFactoryArithmetic + "\nsum;");
        new VariableResolver(interpreter).Resolve(statements);
        var sum = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        Assert.True(interpreter.CanOmitSynchronousScope);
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
