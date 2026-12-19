using SharpTS.Execution;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class FulfilledPromiseAllTests
{
    [Fact]
    public void RepeatedFulfilledInputsUseCompactQueuedReactions()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            const p = Promise.resolve(7);
            const inputs: Promise<number>[] = [];
            for (let i = 0; i < 256; i++) inputs.push(p);
            function collect() { return Promise.all(inputs); }
            collect;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var collect = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        var samples = AllocationTestHelper.MeasureRunAllocations(() =>
        {
            var result = (SharpTSPromise)collect.CallV2(interpreter, []).ToObject()!;
            Assert.False(result.Task.IsCompleted);
            interpreter.ProcessMicrotasks();
            Assert.True(result.Task.IsCompletedSuccessfully);
            return ((SharpTSArray)result.Task.GetAwaiter().GetResult()!).Length;
        }, 256);
        // Ordinary then calls and their discarded child promises cost over 1,500 B per input.
        Assert.True(samples.Min() < 256_000, $"Allocated {samples.Min()} bytes for 256 inputs");
    }

    [Fact]
    public void RepeatedInputsAndPendingSlotsKeepOrderAndSettleAfterQueuedJobs()
    {
        const string source = """
            const p = Promise.resolve(7);
            const result = Promise.all([p, p]);
            const done = result.then((values: any) => console.log(values.join(",")));
            queueMicrotask(() => console.log("queued"));
            async function check() {
                const later = new Promise<number>(resolve => queueMicrotask(() => resolve(2)));
                const values: any = await Promise.all([p, later, p]);
                console.log(values.join(","));
                try { await Promise.all([p, Promise.reject("rejected"), p]); }
                catch (e) { console.log(e); }
            }
            const pending = check();
            """;
        Assert.Equal("queued\n7,7\n7,2,7\nrejected\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void ResultThenGetterRuntimeErrorRejectsWithoutInterruptingCheckpoint()
    {
        const string source = """
            const big: any = 1n;
            Object.defineProperty(Array.prototype, "then", { configurable: true, get: () => +big });
            const result = Promise.all([Promise.resolve(1)]);
            const handled = result.catch((error: any) => console.log(error.name));
            queueMicrotask(() => console.log("tick"));
            """;
        Assert.Equal("tick\nTypeError\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void SpeciesChangeDuringIterationIsObservedAndClosesIterator()
    {
        const string source = """
            const p = Promise.resolve(1);
            function* inputs() {
                try {
                    yield p;
                    Object.defineProperty(Promise, Symbol.species, {
                        configurable: true,
                        get() { console.log("species"); throw "stop"; }
                    });
                    yield p;
                    console.log("past");
                } finally {
                    console.log("closed");
                    delete (Promise as any)[Symbol.species];
                }
            }
            async function check() {
                try { await Promise.all(inputs() as any); }
                catch (e) { console.log(e); }
            }
            check();
            """;
        Assert.Equal("species\nclosed\nstop\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void LaterOwnThenIsInvokedOnceAndOnlyItsFirstResolutionCounts()
    {
        const string source = """
            const p: any = Promise.resolve(1);
            function* inputs() {
                yield p;
                p.then = function(resolve: any) {
                    console.log("override");
                    resolve(2);
                    resolve(3);
                };
                yield p;
            }
            async function check() {
                const values: any = await Promise.all(inputs() as any);
                console.log(values.join(","));
            }
            check();
            """;
        Assert.Equal("override\n1,2\n", TestHarness.RunInterpreted(source));
    }
}
