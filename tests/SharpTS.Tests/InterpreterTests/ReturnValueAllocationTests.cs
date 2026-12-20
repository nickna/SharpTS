using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class ReturnValueAllocationTests
{
    [Theory]
    [InlineData("return n;")]
    [InlineData("if (n <= 1) return n; return f(n - 1);")]
    [InlineData("if (n > 1) return 0; return n;")]
    public void PrimitiveReturnsNeedNoActivation(string body)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var declaration = Assert.IsType<Stmt.Function>(Assert.Single(
            TestHarness.ParseOrThrow($"function f(n: number): number {{ {body} }}")));
        var function = new SharpTSFunction(declaration, interpreter.Environment);
        RuntimeValue[] arguments = [RuntimeValue.One];
        long[] samples = AllocationTestHelper.MeasureRunAllocations(() =>
        {
            double sum = 0;
            for (int i = 0; i < 1_000; i++)
                sum += function.CallV2(interpreter, arguments).AsNumber();
            return sum;
        }, 1_000);
        Assert.True(samples.Min() < 1024, $"Allocated {samples.Min()} bytes during direct returns");
    }

    [Fact]
    public void GuardedArithmeticRecursionKeepsTheParameterOnTheStack()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function count(n: number): number {
                if (n <= 1) return n;
                return count(n - 1) + count(n - 2);
            }
            count;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var function = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] arguments = [RuntimeValue.FromNumber(20)];
        var samples = AllocationTestHelper.MeasureRunAllocations(
            () => function.CallV2(interpreter, arguments).AsNumber(), 6765);
        Assert.True(samples.Min() < 1024, $"Allocated {samples.Min()} bytes during recursion");
    }

    [Fact]
    public void ForwardedNumericCallsNeedNoActivationAfterWarmup()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function count(n: number): number {
                if (n <= 1) return n;
                return count(n - 1) + count(n - 2);
            }
            function wrap(n: number) { return () => count(n); }
            wrap(10);
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var callback = Assert.IsType<SharpTSArrowFunction>(interpreter.InterpretRepl(statements));
        var samples = AllocationTestHelper.MeasureRunAllocations(() =>
        {
            double sum = 0;
            for (int i = 0; i < 1_000; i++)
                sum += callback.CallV2(interpreter, []).AsNumber();
            return sum;
        }, 55_000);
        Assert.True(samples.Min() < 1024, $"Allocated {samples.Min()} bytes during forwarded calls");
    }

    [Fact]
    public void ForwardingRereadsTheCalleeArgumentAndBothRecursiveNames()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function f(n: number): number {
                if (n <= 1) return n;
                return f(n - 1) + alias(n - 2);
            }
            let alias = f;
            let n = 4;
            let target = f;
            const invoke = () => target(n);
            const first = invoke();
            n = 5;
            const second = invoke();
            alias = (x: number) => 100;
            const third = invoke();
            alias = f;
            f = (x: number) => 100;
            const fourth = invoke();
            let calls = 0;
            target = (x: number) => x + ++calls;
            [first, second, third, fourth, invoke(), calls].join(",");
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal("3,5,401,201,6,1", interpreter.InterpretRepl(statements));
    }

    [Fact]
    public void ForwardingFallsBackBeforeReadingAnAccessorOrSkippingADefault()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        int reads = 0;
        interpreter.Environment.DefineObjectBinding("input", () => RuntimeValue.FromNumber(++reads), (_, _) => { });
        var statements = TestHarness.ParseOrThrow("""
            function twice(n: number) { return n * 2; }
            const read = () => twice(input);
            let defaults = 0;
            const withDefault = (input = ++defaults) => twice(input);
            [read(), read(), withDefault(), withDefault(5), defaults].join(",");
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal("2,4,2,10,1", interpreter.InterpretRepl(statements));
        Assert.Equal(2, reads);
    }

    [Fact]
    public void SmallCallsPreserveArgumentOrderAndOptionalShortCircuiting()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            class C {}
            let calls = 0;
            let missing: any = undefined;
            missing?.(++calls);
            let threw = false;
            try { C(++calls); } catch (e) { threw = true; }
            function first(n: number) { return n; }
            let current = first;
            function swap() { current = (x: number) => 99; return ++calls; }
            [threw, current(swap()), current(0), first(...[++calls])].join(",");
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal("true,2,99,3", interpreter.InterpretRepl(statements));
    }

    [Fact]
    public void OrdinaryTwoParameterCallsDoNotAllocateABindingDictionary()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function increment(a: number, b: number) { b = b + a; return b; }
            increment;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var function = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] arguments = [RuntimeValue.One, RuntimeValue.FromNumber(4)];
        var samples = AllocationTestHelper.MeasureRunAllocations(() =>
        {
            double sum = 0;
            for (int i = 0; i < 1_000; i++)
                sum += function.CallV2(interpreter, arguments).AsNumber();
            return sum;
        }, 5_000);
        Assert.True(samples.Min() < 520_000, $"Allocated {samples.Min()} bytes for 1,000 calls");
    }

    [Fact]
    public void TwoParameterClosuresKeepSeparateLiveBindingsAndReceivers()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function make(a: number, b: number) {
                return () => { b = b + a; return this.offset + b; };
            }
            const f = make.call({ offset: 10 }, 1, 2);
            const g = make.call({ offset: 20 }, 3, 4);
            [f(), g(), f(), g()].join(",");
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal("13,27,14,30", interpreter.InterpretRepl(statements));
    }

    [Fact]
    public void TwoNumberReturnsDoNotAllocateActivations()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function distance(a: number, b: number): number { return (b - a) * (b - a); }
            distance;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var function = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] arguments = [RuntimeValue.One, RuntimeValue.FromNumber(4)];
        var samples = AllocationTestHelper.MeasureRunAllocations(() =>
        {
            double sum = 0;
            for (int i = 0; i < 1_000; i++)
                sum += function.CallV2(interpreter, arguments).AsNumber();
            return sum;
        }, 9_000);
        Assert.True(samples.Min() < 1024, $"Allocated {samples.Min()} bytes during two-argument returns");
    }

    [Fact]
    public void TwoParameterReturnsKeepRealBindingsAndCoercionsWhenRequired()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            let calls = 0;
            const offset = 5;
            function add(a: any, b: any): any { return a + b; }
            function increment(a: number, b = ++calls): number { return a + b; }
            function capture(a: number, b: number): number { return offset + b - a; }
            function useArgs(a: any, b: any): any { return a + arguments[2]; }
            const value = add(2, { valueOf() { ++calls; return 4; } });
            [value, add(2, "3"), increment(3), capture(3, 4), useArgs(1, 2, 9), calls].join(",");
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal("6,23,5,6,10,2", interpreter.InterpretRepl(statements));
    }

    [Theory]
    [InlineData("if (n <= 1) return n; return f(n - 1) - f(n - 2);", 4, -1)]
    [InlineData("if (n <= 0.5) return n; return f(n - 1.25) - f(n - 0.5);", 1.5, 1)]
    [InlineData("if (n > 2) return 5; return f(n + 1) - f(n + 2);", 1, -5)]
    [InlineData("if (n >= 3) return 2; return f(n + 1) * f(n + 2);", 0, 32)]
    [InlineData("if (n < 1) return 1; return f(n - 1) * n;", 5, 120)]
    [InlineData("if (n > 2) return n; return n - f(n + 0.5);", 1, -1)]
    public void ShiftedRecursionKeepsOperandOrderAndBaseCase(string body, double input, double expected)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow($"function f(n: number): number {{ {body} }} f;");
        new VariableResolver(interpreter).Resolve(statements);
        var function = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        Assert.Equal(expected, function.CallV2(interpreter, [RuntimeValue.FromNumber(input)]).AsNumber());
    }

    [Theory]
    [InlineData("descend(n - 1)")]
    [InlineData("n * descend(n - 1)")]
    [InlineData("descend(n - 1) + descend(n - 2)")]
    public void RecursiveCallsRespectTheGuestStackLimitEvenWhenTheJitReusesFrames(string recursiveReturn)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var declaration = Assert.IsType<Stmt.Function>(Assert.Single(TestHarness.ParseOrThrow($$"""
            function descend(n: number): number { if (n <= 0) return n; return {{recursiveReturn}}; }
            """)));
        var closure = interpreter.Environment;
        var function = new SharpTSFunction(declaration, closure);
        closure.Define("descend", function);
        var expression = Assert.IsType<Stmt.Return>(declaration.Body![1]).Value!;
        var error = Assert.Throws<ThrowException>(() => interpreter.TryEvaluateNumericReturn(
            expression, "n", 1_000_000, new Interpreter.NumericReturnGuard(SharpTS.Parsing.TokenType.LESS_EQUAL, 0, null),
            closure, function, out _));
        Assert.IsType<SharpTSRangeError>(error.Value);
    }

    [Fact]
    public void RecursiveCallsObserveReplacementBetweenInvocations()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function product(n: number): number {
                if (n < 2) return 1;
                return n * product(n - 1);
            }
            const saved = product;
            product;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var function = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        Assert.Equal(120, function.CallV2(interpreter, [RuntimeValue.FromNumber(5)]).AsNumber());
        var replacement = TestHarness.ParseOrThrow("""
            let calls = 0;
            product = (n: number) => ++calls + n;
            saved(5) + calls;
            """);
        new VariableResolver(interpreter).Resolve(replacement);
        Assert.Equal(26d, interpreter.InterpretRepl(replacement));
    }

    [Fact]
    public void ArithmeticFallbackDoesNotReplayGuestCodeOrCoerceStrings()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            let calls = 0;
            function sum(n: any): any {
                if (n <= 0) return 0;
                return sum(n - 1) + (++calls);
            }
            function append(n: any): any { return n + 2; }
            append("3") + ":" + sum(3) + ":" + calls;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal("32:6:3", interpreter.InterpretRepl(statements));
    }

    [Fact]
    public void DirectParameterReturnStillEvaluatesDefaultForMissingOrUndefinedInput()
    {
        // The shared harness installs a timeout, which disables activation elision.
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            let calls = 0;
            function identity(n = ++calls) { return n; }
            identity;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var function = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        Assert.True(interpreter.CanOmitSynchronousScope);
        Assert.Equal(1, function.CallV2(interpreter, []).AsNumber());
        Assert.Equal(7, function.CallV2(interpreter, [RuntimeValue.FromNumber(7)]).AsNumber());
        Assert.Equal(2, function.CallV2(interpreter, [RuntimeValue.Undefined]).AsNumber());
    }

    [Fact]
    public void DirectNumericGuardKeepsSignedZeroAndFallsBackForCoercion()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var declaration = Assert.IsType<Stmt.Function>(Assert.Single(TestHarness.ParseOrThrow("""
            function select(n: any): any { if (n <= 1) return n; return 7; }
            """)));
        var function = new SharpTSFunction(declaration, interpreter.Environment);
        Assert.True(interpreter.CanOmitSynchronousScope);
        var zero = function.CallV2(interpreter, [RuntimeValue.FromNumber(-0d)]);
        Assert.Equal(double.NegativeInfinity, 1 / zero.AsNumber());
        Assert.Equal(7, function.CallV2(interpreter, [RuntimeValue.FromNumber(double.NaN)]).AsNumber());
        Assert.Equal("1", function.CallV2(interpreter, [RuntimeValue.FromString("1")]).ToObject());
        Assert.Equal(7, function.CallV2(interpreter, [RuntimeValue.FromString("2")]).AsNumber());
    }

    [Fact]
    public void ParameterReturnsKeepHostNormalizationAndCancellationChecks()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var declaration = Assert.IsType<Stmt.Function>(Assert.Single(
            TestHarness.ParseOrThrow("function identity(n?: any): any { return n; }")));
        var function = new SharpTSFunction(declaration, interpreter.Environment);
        Assert.True(function.CallV2(interpreter, []).IsUndefined);
        Assert.Equal(2, function.CallV2(interpreter, [RuntimeValue.FromObject(2d)]).AsNumber());
        interpreter.SetWorkerTerminationToken(new CancellationToken(canceled: true));
        Assert.Throws<WorkerTerminatedException>(() => function.CallV2(interpreter, [RuntimeValue.One]));
    }

    [Fact]
    public void NumericReturnKeepsTheEvaluatedValueUnboxed()
    {
        using var interpreter = new Interpreter(stdout: TextWriter.Null, stderr: TextWriter.Null);
        var statement = new Stmt.Return(new Token(TokenType.RETURN, "return", null, 1), new Expr.Literal(1.5));
        Assert.Equal(ExecutionResult.ResultType.Return, interpreter.VisitReturn(statement).Type);

        long before = GC.GetAllocatedBytesForCurrentThread();
        double sum = 0;
        for (int i = 0; i < 1_000; i++)
            sum += interpreter.VisitReturn(statement).Value.AsNumber();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(1_500, sum);
        Assert.True(allocated < 1024, $"Allocated {allocated} bytes returning a numeric literal");
    }
}
