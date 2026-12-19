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
    public void SingleParameterMethodKeepsBothScopesWithoutBindingDictionaries()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function bump(n: number) { n = n + 1; return n; }
            bump;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var source = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        var receiver = new SharpTSObject([]);
        RuntimeValue[] arguments = [RuntimeValue.One];
        long[] samples = AllocationTestHelper.MeasureRunAllocations(() =>
        {
            double sum = 0;
            for (int i = 0; i < 1_000; i++)
                sum += source.BindInstanceReceiver(receiver).CallV2(interpreter, arguments).AsNumber();
            return sum;
        }, 2_000);
        // Two independent environments and the bound view still escape. Either
        // dictionary would add over 250 bytes to the per-call allocation.
        Assert.True(samples.Min() < 760_000, $"Allocated {samples.Min()} bytes for 1,000 method calls");
    }

    [Fact]
    public void CapturedParameterAndReceiverFollowTheCorrectInvocationAcrossSuper()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            const offset = 10;
            class Base {
                constructor(n: number) { return { value: n }; }
            }
            class Derived extends Base {
                constructor(n: number) {
                    const next = () => { n++; return this.value + n + offset; };
                    super(n);
                    this.next = next;
                }
            }
            const a = new Derived(1);
            const b = new Derived(3);
            const f = a.next;
            a.value = 20;
            [f(), b.next(), f(), b.next()].join(",");
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal("32,17,33,18", interpreter.InterpretRepl(statements));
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
