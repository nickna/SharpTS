using SharpTS.Parsing;
using SharpTS.TypeSystem;
using SharpTS.TypeSystem.Exceptions;
using Xunit;
using Xunit.Abstractions;

namespace SharpTS.Tests.TypeCheckerTests;

public class TemplateLiteralGrowthTests(ITestOutputHelper output)
{
    private static List<Stmt> Parse(string source)
    {
        var result = new Parser(new Lexer(source).ScanTokens()).Parse();
        Assert.True(result.IsSuccess, string.Join(Environment.NewLine, result.Diagnostics));
        return result.Statements;
    }

    private static string Options(int count) =>
        string.Join(" | ", Enumerable.Range(0, count).Select(n => $"'{n}'"));

    [Theory]
    [InlineData(99, 101)]  // 9,999
    [InlineData(100, 100)] // 10,000
    public void SupportedProductsPreserveEveryLiteral(int left, int right)
    {
        var node = Parser.TryParseTypeFragment("`${" + Options(left) + "}:${" + Options(right) + "}`");
        Assert.NotNull(node);
        var union = Assert.IsType<TypeInfo.Union>(new TypeChecker().TryToTypeInfo(node));
        Assert.Equal(left * right, union.FlattenedTypes.Count);
        Assert.Equal("0:0", Assert.IsType<TypeInfo.StringLiteral>(union.Types[0]).Value);
        Assert.Equal($"{left - 1}:{right - 1}", Assert.IsType<TypeInfo.StringLiteral>(union.Types[^1]).Value);
    }

    [Fact]
    public void FirstUnsupportedProductIsDiagnosedAtTheUseSite()
    {
        var source = "type Left = " + Options(73) + ";\n" +
                     "type Right = " + Options(137) + ";\n" +
                     "type TooMany = `${Left}:${Right}`;\n" +
                     "let value: TooMany;"; // 10,001
        var diagnostic = Assert.Single(new TypeChecker().CheckWithRecovery(Parse(source)).Diagnostics);
        Assert.Equal("TS2590", diagnostic.TsCode);
        Assert.Contains("10000", diagnostic.Message);
        Assert.Equal(4, diagnostic.Location?.Line);
    }

    [Fact]
    public void ProductIsRejectedBeforeAllocatingPrefixesOrOverflowing()
    {
        var checker = new TypeChecker();
        static TemplateLiteralTypeNode Bits(int count) =>
            new(Enumerable.Repeat("", count + 1).ToList(),
                Enumerable.Repeat<TypeNode>(new UnionTypeNode(
                    [new LiteralTypeNode("a", 1), new LiteralTypeNode("b", 1)], 1), count).ToList(), 1);

        // Exercise a bounded case first, including when run against the old implementation.
        // Even the final 32,768 strings alone would need 983,040 bytes for their characters.
        var small = Bits(15);
        Assert.Throws<TypeCheckException>(() => checker.TryToTypeInfo(small));
        long before = GC.GetAllocatedBytesForCurrentThread();
        var error = Assert.Throws<TypeCheckException>(() => checker.TryToTypeInfo(small));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        output.WriteLine($"Rejected 2^15 product allocated {allocated} bytes on the checking thread.");
        Assert.True(allocated < 512_000, $"Preflight allocated {allocated} bytes.");
        Assert.Equal("TS2590", error.Diagnostic.TsCode);

        // Only run the much larger theoretical product after confirming early rejection.
        var huge = Bits(80);
        Assert.Equal("TS2590", Assert.Throws<TypeCheckException>(() =>
            checker.TryToTypeInfo(huge)).Diagnostic.TsCode);
    }

    [Theory]
    [InlineData("'x'", 21, "text")]
    [InlineData("string", 17, "placeholder")]
    [InlineData("`abcdefghij${string}abcdefghij` | 'x'", 16, "text")]
    public void SharedAliasDoublingReportsOnceAndCheckerRecovers(string seed, int depth, string limit)
    {
        var declarations = new List<string> { $"type T0 = {seed};" };
        for (int i = 1; i <= depth; i++)
        {
            string part = "${T" + (i - 1) + "}";
            declarations.Add($"type T{i} = `{part}{part}`;");
        }

        // Each level reuses a single cached child. Count both occurrences, even for open patterns.
        declarations.Add($"let supported: T{depth - 1};");
        declarations.Add($"let oversized: T{depth};");
        var checker = new TypeChecker();
        var diagnostic = Assert.Single(checker.CheckWithRecovery(Parse(string.Join("\n", declarations))).Diagnostics);
        Assert.Equal("TS2589", diagnostic.TsCode);
        Assert.Contains(limit, diagnostic.Message);
        Assert.Equal(declarations.Count, diagnostic.Location?.Line);
        Assert.Empty(checker.CheckWithRecovery(Parse("let ordinary: `ok-${'a' | 'b'}` = 'ok-b';")).Diagnostics);
    }

    [Fact]
    public void GenericAliasSubstitutionCountsEveryNestedPlaceholder()
    {
        const string source = """
            type Ten<T extends string> = `${T}${T}${T}${T}${T}${T}${T}${T}${T}${T}`;
            type Group = Ten<Ten<Ten<Ten<string>>>>;
            type AtLimit = Ten<Group>;
            let valid: AtLimit;
            let tooMany: `${AtLimit}${string}`;
            """;
        var diagnostic = Assert.Single(new TypeChecker().CheckWithRecovery(Parse(source)).Diagnostics);
        Assert.Equal("TS2589", diagnostic.TsCode);
        Assert.Contains("placeholder", diagnostic.Message);
        Assert.Equal(5, diagnostic.Location?.Line);
    }

    [Fact]
    public void RecursiveAliasReportsTemplateGrowthBeforeAliasDepth()
    {
        // Keep 18 outer aliases active so even the old 24-level recursion guard stops
        // doubling after six steps. Start large enough to exhaust the text budget first.
        var declarations = new List<string>
        {
            "type Grow<T> = Grow<`${T}${T}`>;",
            "type A0 = Grow<'" + new string('x', 32_768) + "'>;"
        };
        for (int i = 1; i < 18; i++)
            declarations.Add($"type A{i} = A{i - 1};");
        declarations.Add("let oversized: A17;");
        var diagnostic = Assert.Single(new TypeChecker().CheckWithRecovery(
            Parse(string.Join("\n", declarations))).Diagnostics);
        Assert.Equal("TS2589", diagnostic.TsCode);
        Assert.Contains("text", diagnostic.Message);
        Assert.Equal(declarations.Count, diagnostic.Location?.Line);
    }

    [Fact]
    public void TextLimitIncludesStaticSegmentsAcrossEveryResult()
    {
        string segment = new('x', 262_144);
        var choice = new UnionTypeNode([new LiteralTypeNode("a", 1), new LiteralTypeNode("b", 1)], 1);
        var node = new TemplateLiteralTypeNode([segment, segment], [choice], 7);
        var error = Assert.Throws<TypeCheckException>(() => new TypeChecker().TryToTypeInfo(node));
        Assert.Equal("TS2589", error.Diagnostic.TsCode);
        Assert.Equal(7, error.Diagnostic.Location?.Line);
    }

    [Fact]
    public void OrdinaryPatternInferencePreservesTheCapturedLiteral()
    {
        var statements = Parse("""
            type Tail<T> = T extends `key-${infer U}` ? U : never;
            let valid: Tail<'key-value'> = 'value';
            let invalid: Tail<'key-value'> = 'other';
            """);
        var diagnostic = Assert.Single(new TypeChecker().CheckWithRecovery(statements).Diagnostics);
        Assert.Equal("TS2322", diagnostic.TsCode);
        Assert.Equal(3, diagnostic.Location?.Line);
        Assert.Contains("value", diagnostic.Message);
    }
}
