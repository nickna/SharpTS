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
    public void TailCallsRespectTheGuestStackLimitEvenWhenTheJitReusesFrames()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var declaration = Assert.IsType<Stmt.Function>(Assert.Single(TestHarness.ParseOrThrow("""
            function descend(n: number): number { if (n <= 0) return n; return descend(n - 1); }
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
