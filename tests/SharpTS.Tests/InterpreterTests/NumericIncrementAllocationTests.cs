using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class NumericIncrementAllocationTests
{
    [Theory]
    [InlineData("i++", 49_995_000)]
    [InlineData("++i", 50_005_000)]
    [InlineData("i--", -49_995_000)]
    [InlineData("--i", -50_005_000)]
    public void PrimitiveUpdatesDoNotAllocateAnInteropClosure(string update, double expected)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow($$"""
            function run(n: number): number {
                let total = 0;
                let i = 0;
                for (let j = 0; j < n; j = j + 1) total = total + ({{update}});
                return total;
            }
            run;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var run = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] arguments = [RuntimeValue.FromNumber(10_000)];
        var samples = AllocationTestHelper.MeasureRunAllocations(
            () => run.CallV2(interpreter, arguments).AsNumber(), expected);
        Assert.True(samples.Min() < 10_000, $"Allocated {samples.Min()} bytes for 10,000 updates");
    }
}
