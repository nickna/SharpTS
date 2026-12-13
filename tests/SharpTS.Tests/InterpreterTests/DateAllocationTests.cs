using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class DateAllocationTests
{
    [Fact]
    public void FreshDatesAvoidPerReceiverMethodAndPropertyTables()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function sum(n: number): number {
                let total = 0;
                for (let i = 0; i < n; i++) total = total + new Date(i).getTime();
                return total;
            }
            sum;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var function = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] arguments = [RuntimeValue.FromNumber(1_000)];
        var samples = AllocationTestHelper.MeasureRunAllocations(
            () => function.CallV2(interpreter, arguments).AsNumber(), 499_500);
        // The dates and constructor arguments still allocate. A bound method
        // and empty property tables used to bring this above 900 KB.
        Assert.True(samples.Min() < 350_000, $"Allocated {samples.Min()} bytes");
    }
}
