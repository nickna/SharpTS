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
    public void GeneratorArithmeticAvoidsPerElementEnvironments()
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
        // Allow the boxed iterator values and fixed setup while catching an
        // environment allocated for every item.
        Assert.True(samples.Min() < 1_000_000, $"Allocated {samples.Min()} bytes for 10,000 items");
    }

    [Fact]
    public void GeneratorCanChangeBothOperandsBetweenYields()
    {
        const string source = """
            function consume(): any {
                let total: any = 1;
                function* values(): Generator<any> {
                    yield 2;
                    console.log(total);
                    total = 10;
                    yield 3;
                    yield "x";
                    yield 4;
                }
                for (const item of values()) total = total + item;
                return total;
            }
            console.log(consume());
            """;
        Assert.Equal("3\n13x4\n", TestHarness.Run(source, ExecutionMode.Interpreted));
    }

    [Fact]
    public void AssertedConstantUpdateStillThrowsAndClosesTheGenerator()
    {
        const string source = """
            function* values() {
                try { yield 1; yield 2; }
                finally { console.log("closed"); }
            }
            function consume() {
                const total: number = 0;
                for (const item of values()) (total as number) = total + item;
            }
            try { consume(); } catch (error) { console.log(error instanceof TypeError); }
            """;
        Assert.Equal("closed\ntrue\n", TestHarness.Run(source, ExecutionMode.Interpreted));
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
