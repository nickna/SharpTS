using System.Collections.Frozen;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class CheckerOptimizationTests
{
    [Theory]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(32)]
    public void StringLiteralUnionsUseOrdinalSubsetSemantics(int size)
    {
        var members = Enumerable.Range(0, size).Select(i => $"'k{i}'").ToArray();
        string source = string.Join(" | ", members);
        string reversed = string.Join(" | ", members.Reverse());
        string differentCase = source.Replace("'k0'", "'K0'", StringComparison.Ordinal);

        Assert.Empty(Check(reversed, source + " | 'extra'"));
        Assert.Equal("TS2322", Assert.Single(Check(source + " | 'extra'", reversed)).TsCode);
        Assert.Equal("TS2322", Assert.Single(Check(differentCase, source)).TsCode);
        // A broad target arm can still cover a missing literal.
        Assert.Empty(Check(differentCase, source + " | string"));
        Assert.Equal("TS2322", Assert.Single(Check(source + " | number", reversed)).TsCode);
    }

    private static IReadOnlyList<SharpTS.Diagnostics.Diagnostic> Check(string source, string target)
    {
        var statements = TestHarness.ParseOrThrow($$"""
            declare const value: {{source}};
            const result: {{target}} = value;
            """);
        return new TypeChecker(TypeCheckerOptions.Strict).CheckWithRecovery(statements).Diagnostics;
    }

    [Fact]
    public void RecordSubstitutionSharesOnlyUnchangedFieldsAcrossInstantiations()
    {
        var fixedFields = new Dictionary<string, TypeInfo> { ["id"] = TypeInfo.String.Shared }.ToFrozenDictionary();
        var fields = new Dictionary<string, TypeInfo>
        {
            ["fixed"] = new TypeInfo.Record(fixedFields),
            ["value"] = new TypeInfo.TypeParameter("T")
        }.ToFrozenDictionary();
        var first = Substitute(fields, TypeInfo.String.Shared);
        var second = Substitute(fields, TypeInfo.Primitive.Number);
        Assert.Same(fixedFields, Assert.IsType<TypeInfo.Record>(first.Fields["fixed"]).Fields);
        Assert.Same(fixedFields, Assert.IsType<TypeInfo.Record>(second.Fields["fixed"]).Fields);
        Assert.Same(TypeInfo.String.Shared, first.Fields["value"]);
        Assert.Equal(TypeInfo.Primitive.Number, second.Fields["value"]);
        Assert.IsType<TypeInfo.TypeParameter>(fields["value"]);
    }

    [Fact]
    public void RecordSubstitutionKeepsPropertyLookupCaseSensitive()
    {
        var fields = new Dictionary<string, TypeInfo> { ["Name"] = TypeInfo.String.Shared }
            .ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        var result = Substitute(fields, TypeInfo.Primitive.Number);
        Assert.True(result.Fields.ContainsKey("Name"));
        Assert.False(result.Fields.ContainsKey("name"));
    }

    private static TypeInfo.Record Substitute(FrozenDictionary<string, TypeInfo> fields, TypeInfo argument)
    {
        var conditional = new TypeInfo.ConditionalType(TypeInfo.String.Shared, TypeInfo.String.Shared,
            new TypeInfo.Record(fields), TypeInfo.Never.Shared);
        return Assert.IsType<TypeInfo.Record>(
            new TypeChecker().EvaluateConditionalType(conditional, new() { ["T"] = argument }));
    }
}
