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
    public void ParameterReturnsRespectArgumentsAndNestedFunctionBindings()
    {
        const string source = """
            function identity(arguments: any): any { return arguments; }
            function mask(value: any): any {
                if (value < 1) {
                    function value() { return "local"; }
                    return value;
                }
                return value;
            }
            function observed(value: any): any {
                if (value <= 1) return value;
                return arguments[0];
            }
            console.log(identity("parameter"), mask(0)(), mask(2), observed(5));
            """;
        Assert.Equal("parameter local 2 5\n", TestHarness.Run(source, ExecutionMode.Interpreted));
    }

    [Fact]
    public void NumericGuardsRetainCoercionsClosuresAndParameterInitializers()
    {
        const string source = """
            let calls: number = 0;
            function select(n: any): any {
                if (n <= 1) return n;
                return () => ++n;
            }
            function defaults(n = ++calls): number { return n; }
            const obj: any = { valueOf() { calls++; return 1; } };
            console.log(select(obj) === obj, calls, defaults(), calls);
            const a = select(2);
            const b = select(4);
            console.log(a(), b(), a(), 1 / select(-0), select(NaN)());
            """;
        Assert.Equal("true 1 2 2\n3 5 4 -Infinity NaN\n", TestHarness.Run(source, ExecutionMode.Interpreted));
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
