using SharpTS.Execution;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class AsyncPrimitiveReturnTests
{
    [Fact]
    public async Task IdentityReturnsNewIntrinsicPromisesWithoutFullActivation()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            async function identity(x: any) { return x; }
            identity;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var identity = Assert.IsType<SharpTSAsyncFunction>(interpreter.InterpretRepl(statements));
        Assert.True(interpreter.CanOmitSynchronousScope);
        ISharpTSCallable callable = identity;
        var first = Assert.IsType<SharpTSPromise>(callable.Call(interpreter, [null]));
        var second = Assert.IsType<SharpTSPromise>(callable.Call(interpreter, [null]));
        Assert.NotSame(first, second);
        Assert.Same(interpreter.PromiseGlobalValue, first.IntrinsicConstructor);
        Assert.Null(await first.Task);
        Assert.Same(SharpTSUndefined.Instance, await identity.CallAsync(interpreter, []));

        List<object?> arguments = [42d];
        var samples = AllocationTestHelper.MeasureRunAllocations(() =>
        {
            var result = identity.CallAsync(interpreter, arguments);
            Assert.True(result.IsCompletedSuccessfully);
            return (double)result.GetAwaiter().GetResult()!;
        }, 42);
        Assert.True(samples.Min() < 512, $"Allocated {samples.Min()} bytes per primitive return");
    }

    [Fact]
    public void PrimitiveReturnPreservesFifoWhileDefaultsAndThenablesUseTheFullCall()
    {
        using var output = new StringWriter { NewLine = "\n" };
        using var interpreter = new Interpreter(output, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            async function identity(x: any) { return x; }
            async function fallback(x: any = "default") { return x; }
            async function check() {
                console.log(await identity(1));
                console.log(await identity(await identity("nested")));
                console.log(await fallback());
                try { await identity({ get then() { throw "poison"; } }); }
                catch (e) { console.log(e); }
            }
            (Promise as any).resolve = () => { throw "replaced"; };
            const pending = check();
            queueMicrotask(() => console.log("queued"));
            """);
        interpreter.Interpret(statements);
        Assert.Equal("1\nqueued\nnested\ndefault\npoison\n", output.ToString());
    }
}
