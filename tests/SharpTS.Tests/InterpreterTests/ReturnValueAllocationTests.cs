using SharpTS.Execution;
using SharpTS.Parsing;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class ReturnValueAllocationTests
{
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
