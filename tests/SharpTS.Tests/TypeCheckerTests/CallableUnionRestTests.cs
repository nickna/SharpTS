using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class CallableUnionRestTests
{
    [Fact]
    public void ArrayAndStructuralPushAcceptTheSamePromise()
    {
        const string source = """
            type Sink = { length: number; push(p: Promise<number>): number };
            function append(log: Promise<number>[] | Sink, p: Promise<number>) {
                log.push(p);
            }
            """;
        var checker = new TypeChecker(TypeCheckerOptions.Strict);
        Assert.Empty(checker.CheckWithRecovery(TestHarness.ParseOrThrow(source)).Diagnostics);
    }

    [Theory]
    [InlineData("1, 2", true)]
    [InlineData("1, 'no'", false)]
    [InlineData("[1]", false)]
    public void EachArgumentMustMatchEveryRestElement(string arguments, bool ok)
    {
        string source = $$"""
            declare const f: ((...n: number[]) => number) | ((...n: (number|string)[]) => string);
            f({{arguments}});
            """;
        var checker = new TypeChecker(TypeCheckerOptions.Strict);
        var diagnostics = checker.CheckWithRecovery(TestHarness.ParseOrThrow(source)).Diagnostics;
        if (ok) Assert.Empty(diagnostics);
        else Assert.Equal("TS2345", Assert.Single(diagnostics).TsCode);
    }
}
