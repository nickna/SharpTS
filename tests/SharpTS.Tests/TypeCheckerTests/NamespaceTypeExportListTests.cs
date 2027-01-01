using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

/// <summary>An export list of an ambient namespace also exports types, under their new name.</summary>
public class NamespaceTypeExportListTests
{
    public static TheoryData<string> Declarations => new()
    {
        "interface Source { message: string } declare namespace Helpers { export type { Source as Failure }; }",
        "interface Source { message: string } declare namespace Helpers { export { type Source as Failure }; }",
        "interface Source { message: string } declare namespace Helpers { export { Source as Failure }; }",
        "type Source = { message: string }; declare namespace Helpers { export type { Source as Failure }; }",
        "declare namespace Helpers { export type { Source as Failure }; interface Source { message: string } }",
        "declare namespace Helpers { class Source { message: string } export type { Source as Failure }; }",
    };

    [Theory]
    [MemberData(nameof(Declarations))]
    public void TheNewNameIsTheType(string declarations)
    {
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const value: Helpers.Failure = { message: 'x' };"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const value: Helpers.Failure = { message: 1 };")).TsCode);
    }

    [Fact]
    public void ANestedNamespaceCanBeExportedAsAType()
    {
        const string declarations = """
            declare namespace Helpers {
                namespace Inner { interface Source { message: string } }
                export type { Inner as Outer };
            }
            """;
        Assert.Empty(AmbientInitializerTests.Check(
            declarations + " const value: Helpers.Outer.Source = { message: 'x' };"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const value: Helpers.Outer.Source = { message: 1 };")).TsCode);
    }

    [Theory]
    [InlineData("interface Source { message: string } export type { Source as Failure }; export const item: Helpers.Failure;", "")]
    [InlineData("export const item: Helpers.Failure; export type { Source as Failure }; interface Source { message: string }", "")]
    [InlineData("export type { Source as Failure }; export const item: Helpers.Failure;", "interface Source { message: string }")]
    [InlineData("interface Box { item: Helpers.Failure } export const item: Box['item']; export type { Source as Failure };",
        "interface Source { message: string }")]
    [InlineData("interface Source { message: string } interface Box { item: Helpers.Failure } export const item: Box['item']; export type { Source as Failure };", "")]
    public void AMemberCanUseTheNewName(string members, string outer)
    {
        string declarations = $"{outer} declare namespace Helpers {{ {members} }}";
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const right: string = Helpers.item.message;"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const wrong: number = Helpers.item.message;")).TsCode);
    }

    [Theory]
    [InlineData("export { Missing as Failure };")]
    [InlineData("export type { Missing as Failure };")]
    public void AnUnknownNameIsReported(string exports) => Assert.Equal("TS2304",
        Assert.Single(AmbientInitializerTests.Check($"declare namespace Helpers {{ {exports} }}")).TsCode);
}
