using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class AsyncLoopDispatchTests
{
    [Fact]
    public void SynchronousLoopInAsyncFunctionDoesNotAllocateTasksPerIteration()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            async function sum(n: number) {
                let total = 0;
                for (let i = 0; i < n; i++) { total = total + i; }
                return total;
            }
            sum;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        ISharpTSCallable sum = Assert.IsType<SharpTSAsyncFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] arguments = [RuntimeValue.FromNumber(1_000)];
        var samples = AllocationTestHelper.MeasureRunAllocations(() =>
        {
            var promise = (SharpTSPromise)sum.CallV2(interpreter, arguments).ToObject()!;
            Assert.True(promise.Task.IsCompletedSuccessfully);
            return (double)promise.Task.GetAwaiter().GetResult()!;
        }, 499_500);
        Assert.True(samples.Min() < 32_000, $"Allocated {samples.Min()} bytes for 1,000 iterations");
    }

    [Fact]
    public void AwaitInSingleExpressionBlockPreservesJobsCapturesAndAbruptCompletion()
    {
        const string source = """
            async function run() {
                const callbacks: (() => number)[] = [];
                let total: number = await Promise.resolve(0);
                outer: for (let i = 0; i < 4; ++i) {
                    try {
                        if (i === 1) continue outer;
                        callbacks.push(() => i);
                        if (i === 3) { total = total + await Promise.reject("stop"); }
                        { total = total + await Promise.resolve(i); }
                    } catch (e) { console.log(e); }
                    finally { console.log("finally", i); }
                }
                console.log(total, callbacks[0](), callbacks[1](), callbacks[2]());
            }
            const pending = run();
            queueMicrotask(() => console.log("queued"));
            """;
        Assert.Equal("queued\nfinally 0\nfinally 1\nfinally 2\nstop\nfinally 3\n2 0 2 3\n",
            TestHarness.RunInterpreted(source));
    }
}
