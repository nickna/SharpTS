using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using SharpTS.Tests.SharedTests;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class NumericFinallyLoweringTests
{
    [Fact]
    public void KeepsNonzeroCleanupAndRejectsUnknownAddends()
    {
        var assembly = Compile("""
            function increment(n: number): number {
                let sum = 0;
                for (let i = 0; i < n; ++i) {
                    try { sum = sum + i; } finally { sum = sum + 2; }
                }
                return sum;
            }
            function normalize(value: number): number {
                let sum = -0;
                try { sum = sum + value; } finally { sum = sum + 0; }
                return sum;
            }
            """);
        var increment = FindFunction(assembly, "increment");
        Assert.Empty(increment.GetMethodBody()!.ExceptionHandlingClauses);
        Assert.Equal(3, ReadInstructions(increment).Count(i => i.OpCode == OpCodes.Add));
        Assert.Single(FindFunction(assembly, "normalize").GetMethodBody()!.ExceptionHandlingClauses);
    }

    [Fact]
    public void EliminatesOnlyTheInnerHandlerAndRedundantAddition()
    {
        const string source = NumericFinallyTests.Kernel + """
            console.log(guarded(3, 2));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var method = FindFunction(assembly, "guarded");
        Assert.Single(method.GetMethodBody()!.ExceptionHandlingClauses);
        var code = ReadInstructions(method).ToArray();
        Assert.Equal(2, code.Count(i => i.OpCode == OpCodes.Add)); // sum and counter
        var run = method.CreateDelegate<Func<double, double, double>>();
        Assert.Equal(312_543_750d, run(100_000, 16));
        Assert.Equal(4_966_974d, run(100_000, 1024));
        var cancelled = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        cancelled.SetValue(null, true);
        try { Assert.Throws<OperationCanceledException>(() => run(100_000, 16)); }
        finally { cancelled.SetValue(null, false); }
    }
}
