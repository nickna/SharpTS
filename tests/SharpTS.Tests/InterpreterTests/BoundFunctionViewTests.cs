using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class BoundFunctionViewTests
{
    [Fact]
    public void RebindingSharesPrototypePropertiesAndCalleeButKeepsTheReceiverLocal()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var declaration = Assert.IsType<Stmt.Function>(Assert.Single(TestHarness.ParseOrThrow("""
            function f(flag: boolean): any {
                if (flag) return arguments.callee;
                return this;
            }
            """)));
        var source = new SharpTSFunction(declaration, interpreter.Environment);
        var receiver = new SharpTSObject([]);
        var first = source.BindThis(receiver);
        var second = first.BindThis(null);
        var method = source.BindInstanceReceiver(receiver);
        Assert.True(source.TryGetProperty("prototype", out var prototype));
        Assert.NotNull(prototype);
        first.SetProperty("shared", receiver);
        foreach (var view in new[] { source, first, second, method })
        {
            Assert.Equal(1, view.Arity());
            Assert.True(view.TryGetProperty("prototype", out var observed));
            Assert.Same(prototype, observed);
            Assert.True(view.TryGetProperty("shared", out var property));
            Assert.Same(receiver, property);
            Assert.Same(source, view.CallV2(interpreter, [RuntimeValue.True]).ToObject());
        }
        Assert.Same(receiver, first.CallV2(interpreter, [RuntimeValue.False]).ToObject());
        Assert.True(second.CallV2(interpreter, [RuntimeValue.False]).IsNull);
        Assert.Same(receiver, method.CallV2(interpreter, [RuntimeValue.False]).ToObject());
    }

    [Fact]
    public void BindingSkipsFreshIntrinsicDescriptors()
    {
        var declaration = Assert.IsType<Stmt.Function>(Assert.Single(
            TestHarness.ParseOrThrow("function f(value: number) { return value; }")));
        var source = new SharpTSFunction(declaration, new RuntimeEnvironment());
        var receiver = new object();
        var views = new SharpTSFunction[1_000];
        long[] samples = AllocationTestHelper.MeasureRunAllocations(() =>
        {
            for (int i = 0; i < views.Length; i++) views[i] = source.BindThis(receiver);
            return views.Length;
        }, views.Length);
        Assert.NotSame(views[0], views[1]);
        Assert.True(samples.Min() < 256 * views.Length, $"Allocated {samples.Min()} bytes for 1,000 bindings");
    }
}
