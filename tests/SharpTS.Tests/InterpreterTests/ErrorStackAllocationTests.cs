using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class ErrorStackAllocationTests
{
    [Theory]
    [InlineData("const error = new Error(\"sparse\");", "error.stack!.length")]
    [InlineData("class C { value = 13; } const instance = new C();", "instance.value")]
    public void OwnDataReadsDoNotAllocateDescriptors(string setup, string read)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow($$"""
            {{setup}}
            function run(n: number): number {
                let sum = 0;
                for (let i = 0; i < n; i = i + 1) sum = sum + {{read}};
                return sum;
            }
            run;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var run = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] arguments = [RuntimeValue.FromNumber(10_000)];
        long[] samples = AllocationTestHelper.MeasureRunAllocations(
            () => run.CallV2(interpreter, arguments).AsNumber(), 130_000);
        Assert.True(samples.Min() < 10_000, $"Allocated {samples.Min()} bytes reading 10,000 properties");
    }

    [Fact]
    public void RedefinedStackReadsFollowTheCurrentDescriptorAndReceiver()
    {
        const string source = """
            const error: any = new Error("sparse");
            console.log(error.stack, error.stack, Object.keys(error).length);
            error.stack = null;
            console.log(error.stack === null, Object.keys(error).length);
            let reads = 0;
            Object.defineProperty(error, "stack", {
                configurable: true,
                get: function(this: any) { reads++; return this.message; }
            });
            console.log(error.stack, Reflect.get(error, "stack", { message: "other" }), reads);
            Object.defineProperty(error, "stack", { get: undefined, set(value: any) {} });
            console.log(error.stack === undefined, reads);
            delete error.stack;
            Object.defineProperty(Error.prototype, "stack", { get() { return "fallback"; } });
            console.log(error.stack, reads);
            """;
        Assert.Equal("Error: sparse Error: sparse 0\ntrue 0\nsparse other 2\ntrue 2\nfallback 2\n",
            TestHarness.RunInterpreted(source));
    }
}
