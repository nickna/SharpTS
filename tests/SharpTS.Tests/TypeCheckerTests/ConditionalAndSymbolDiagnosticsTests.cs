using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class ConditionalAndSymbolDiagnosticsTests
{
    [Fact]
    public void MatchingInferBindingsRemainLocalToTheConditional()
    {
        var diagnostics = Check("""
            function compare<T>(
                a: T extends { value: infer U } ? [T, U] : never,
                b: T extends { value: infer U } ? [T, U] : never,
                c: T extends { value: infer U } ? [T, string] : never
            ) {
                a = b;
                b = a;
                a = c;
            }
            """);
        var error = Assert.Single(diagnostics);
        Assert.Equal("TS2322", error.TsCode);
        Assert.Equal(8, error.Line);
    }

    [Fact]
    public void ConditionalPropertyRetainsCheckTypeForReadsAndWrites()
    {
        var diagnostics = Check("""
            function update<T>(
                x: T extends object ? { inner: [T] extends [string] ? { t: T } : never } : never,
                y: [T] extends [string] ? { t: T } : never
            ) {
                x.inner = y;
                y = x.inner;
                x.inner = 1;
            }
            """);
        var error = Assert.Single(diagnostics);
        Assert.Equal("TS2322", error.TsCode);
        Assert.Equal(7, error.Line);
    }

    [Theory]
    [InlineData(": string", ": string")]
    [InlineData("(): string", ": string")]
    [InlineData(": string", "(): string")]
    public void SymbolPropertiesReportBothDeclarationSites(string first, string second)
    {
        var diagnostics = Check($$"""
            interface Duplicate {
                [Symbol.iterator]{{first}};
                [Symbol.iterator]{{second}};
            }
            """);
        Assert.Equal([2, 3], diagnostics.Where(d => d.TsCode == "TS2300").Select(d => d.Line));
    }

    [Fact]
    public void SymbolMethodOverloadsRemainValid() =>
        Assert.Empty(Check("""
            interface Overloaded {
                [Symbol.iterator](x: number): string;
                [Symbol.iterator](x: string): string;
            }
            """));

    private static IReadOnlyList<SharpTS.Diagnostics.Diagnostic> Check(string source) =>
        new TypeChecker(TypeCheckerOptions.Strict).CheckWithRecovery(TestHarness.ParseOrThrow(source)).Diagnostics;
}
