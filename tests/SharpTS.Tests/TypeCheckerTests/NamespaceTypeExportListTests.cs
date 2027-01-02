using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

/// <summary>An export list of an ambient namespace also exports types, under their new name.</summary>
public class NamespaceTypeExportListTests
{
    public static TheoryData<string> Declarations => new()
    {
        "export {}; declare global { interface Source { message: string } namespace Helpers { export { type Source as Failure }; } }",
        "export {}; declare global { type Source = { message: string }; namespace Helpers { export type { Source as Failure }; } }",
        "interface Source { message: string } declare namespace Helpers { export type { Source as Failure }; }",
        "interface Source { message: string } declare namespace Helpers { export { type Source as Failure }; }",
        "interface Source { message: string } declare namespace Helpers { export { Source as Failure }; }",
        "type Source = { message: string }; declare namespace Helpers { export type { Source as Failure }; }",
        "type Source = number; declare namespace Helpers { interface Source { message: string } export { type Source as Failure }; }",
        "type Source = number; declare namespace Helpers { interface Source { message: string } export type { Source as Failure }; }",
        "declare namespace Helpers { type Source = { message: string }; namespace Source { const tag: string } export { type Source as Failure }; }",
        "type Source = number; declare namespace Helpers { type Source = { message: string }; namespace Source { const tag: string } export type { Source as Failure }; }",
        "declare namespace Helpers { export type { Source as Failure }; interface Source { message: string } }",
        "declare namespace Helpers { class Source { message: string } export type { Source as Failure }; }",
        "declare namespace Types { interface Source { message: string } } declare namespace Helpers { import Source = Types.Source; export type { Source as Failure }; }",
        "declare namespace Types { interface Source { message: string } } declare namespace Helpers { export type { Source as Failure }; import Source = Types.Source; }",
        "declare namespace Types { interface Source { message: string } } declare namespace Helpers { import Source = Types.Source; export { Source as Failure }; }",
        "declare namespace Types { interface Source { message: string } } import Source = Types.Source; declare namespace Helpers { export type { Source as Failure }; }",
        "declare namespace Types { interface Source { message: string } export const Source: number; } declare namespace Helpers { import Alias = Types.Source; export type { Alias as Failure }; }",
        "declare namespace Types { interface Source { message: string } export function Source(): number; } declare namespace Helpers { export import Failure = Types.Source; }",
        "interface Source { other: number } declare namespace Types { interface Source { message: string } } declare namespace Helpers { import Source = Types.Source; export type { Source as Failure }; }",
    };

    [Theory]
    [MemberData(nameof(Declarations))]
    public void TheNewNameIsTheType(string declarations)
    {
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const value: Helpers.Failure = { message: 'x' };"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const value: Helpers.Failure = { message: 1 };")).TsCode);
    }

    [Theory]
    [InlineData("declare namespace Helpers { namespace Inner { interface Source { message: string } } export type { Inner as Outer }; }")]
    [InlineData("declare namespace Types { namespace Inner { interface Source { message: string } } } declare namespace Helpers { import Alias = Types.Inner; export type { Alias as Outer }; }")]
    public void ANestedNamespaceCanBeExportedAsAType(string declarations)
    {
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
    [InlineData("import Source = Types.Source; export type { Source as Failure }; export const item: Helpers.Failure;",
        "declare namespace Types { interface Source { message: string } }")]
    public void AMemberCanUseTheNewName(string members, string outer)
    {
        string declarations = $"{outer} declare namespace Helpers {{ {members} }}";
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const right: string = Helpers.item.message;"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const wrong: number = Helpers.item.message;")).TsCode);
    }

    [Fact]
    public void AnInterfaceCanExtendAReExportedClassDeclaredLater()
    {
        const string declarations = """
            export {};
            declare namespace Helpers {
                export type { Source as Failure };
                export interface Box extends Helpers.Failure {}
            }
            class Source { message: string = "x"; }
            """;
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const value: Helpers.Box = { message: 'x' };"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const value: Helpers.Box = { message: 1 };")).TsCode);
    }

    [Fact]
    public void AnAliasKeepsTheValueBesideTheType()
    {
        const string declarations =
            "declare namespace Types { interface Source { message: string } export const Source: number; } import Alias = Types.Source;";
        Assert.Empty(AmbientInitializerTests.Check(
            declarations + " const number: number = Alias; const value: Alias = { message: 'x' };"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const wrong: string = Alias;")).TsCode);
    }

    [Theory]
    [InlineData("export import Alias = Types.Source;", "Helpers")]
    [InlineData("export import Alias = Types.Source;", "Again")]
    [InlineData("import Source = Types.Source; export { Source as Alias };", "Helpers")]
    public void AnExportedAliasKeepsTheValueBesideTheType(string members, string name)
    {
        string declarations =
            "declare namespace Types { interface Source { message: string } export const Source: number; } " +
            $"declare namespace Helpers {{ {members} }} declare namespace Again {{ export import Alias = Helpers.Alias; }}";
        Assert.Empty(AmbientInitializerTests.Check(
            declarations + $" const number: number = {name}.Alias; const value: {name}.Alias = {{ message: 'x' }};"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + $" const wrong: string = {name}.Alias;")).TsCode);
    }

    [Theory]
    [InlineData("export type { Source as Only };")]
    [InlineData("export { type Source as Only };")]
    public void ATypeOnlyClassExportCannotBeReadAsAValue(string export)
    {
        string declarations = $"declare namespace H {{ class Source {{}} {export} }}";
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const item: H.Only = {};"));
        Assert.Equal("TS2339", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const value = H.Only;")).TsCode);
        Assert.Equal("TS7053", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const value = H['Only'];")).TsCode);
    }

    [Theory]
    [InlineData("declare namespace H { const x = 1; export type { x as y }; }")]
    [InlineData("declare namespace H { export { type x as y }; const x = 1; }")]
    [InlineData("declare namespace H { const y = 1; export type { y }; }")]
    [InlineData("declare namespace H { const x = 1; export type { x as y }; } declare namespace H { export const z: number; }")]
    [InlineData("declare namespace H { export const x: 1; } declare namespace H { export type { x as y }; }")]
    [InlineData("const x = 2; declare namespace H { export const x: 1; } declare namespace H { export { type x as y }; }")]
    public void ATypeQueryKeepsTheLiteralOfATypeOnlyConstant(string declarations)
    {
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const exact: typeof H.y = 1;"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const wrong: typeof H.y = 2;")).TsCode);
        Assert.Equal("TS2339", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const value = H.y;")).TsCode);
    }

    [Theory]
    [InlineData("const x = 1; export type { x as y }; export const z: typeof H.y;")]
    [InlineData("export const x = 1; export type { x as y }; export const z: typeof H.y;")]
    [InlineData("export type { x as y }; export const z: typeof H.y; const x = 1;")]
    [InlineData("export const z: typeof H.y; export { type x as y }; export const x: 1;")]
    [InlineData("export type { x as y }; export const z: typeof H.y; const a = 4, x = 1;")]
    public void ATypeQueryInTheNamespaceUsesTheCheckedConstant(string members)
    {
        string declarations = $"declare namespace H {{ {members} }}";
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const exact: 1 = H.z;"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const wrong: 2 = H.z;")).TsCode);
    }

    [Fact]
    public void AnEarlierInterfaceCanQueryTheExportedConstant()
    {
        const string declarations =
            "declare namespace H { export type { x as y }; export interface Box { z: typeof H.y } const x = 1; }";
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const item: H.Box = { z: 1 };"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const item: H.Box = { z: 2 };")).TsCode);
    }

    [Theory]
    [InlineData("string", "H.z")]
    [InlineData("{ message: string }", "H.z.message")]
    public void AnEarlierQueryUsesTheSourceAnnotation(string annotation, string read)
    {
        string declarations =
            $"declare namespace H {{ export type {{ x as y }}; export const z: typeof H.y; const x: {annotation}; }}";
        Assert.Empty(AmbientInitializerTests.Check(declarations + $" const exact: string = {read};"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + $" const wrong: number = {read};")).TsCode);
    }

    [Fact]
    public void ALocalTypeShadowsAValueFromAnEarlierNamespaceBlock() =>
        Assert.Equal("TS2339", Assert.Single(AmbientInitializerTests.Check(
            "declare namespace H { export const x: 1; } " +
            "declare namespace H { interface x {} export type { x as y }; } const value: typeof H.y = 1;")).TsCode);

    [Fact]
    public void ACompositeQueryUsesTheLaterSourceAnnotation()
    {
        const string declarations = """
            declare namespace H {
                export type { x as y };
                export const box: { item: typeof H.y };
                export interface Box { z: typeof H.y }
                const x: { message: string };
            }
            """;
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const ok: H.Box = { z: H.box.item };"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const wrong: number = H.box.item.message;")).TsCode);
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const wrong: H.Box = { z: { message: 2 } };")).TsCode);
    }

    [Fact]
    public void AnEarlierQueryKeepsTheEnumMemberType()
    {
        const string declarations = """
            declare namespace H {
                export type { x as y };
                export const z: typeof H.y;
                const x = Kind.First;
                export enum Kind { First = 1 }
            }
            """;
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const exact: H.Kind = H.z;"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " enum Other { First = 1 } const wrong: Other = H.z;")).TsCode);
    }

    [Fact]
    public void ATypeOnlyExportDoesNotBorrowAnEnclosingValue()
    {
        const string declarations = """
            const Source = 1;
            declare namespace H {
                interface Source { a: string; }
                export type { Source as Only };
                export const tag: 0;
            }
            """;
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const item: H.Only = { a: 'x' };"));
        Assert.Equal("TS2339", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const value: typeof H.Only = 1;")).TsCode);
    }

    [Fact]
    public void ATypeOnlyExportKeepsTheValueFromTheSameScope()
    {
        const string declarations = """
            const Source = 1;
            declare namespace H {
                interface Source { a: string; }
                const Source: 2;
                export type { Source as Only };
            }
            """;
        Assert.Empty(AmbientInitializerTests.Check(
            declarations + " const item: H.Only = { a: 'x' }; const value: typeof H.Only = 2;"));
        Assert.Equal("TS2322", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const wrong: typeof H.Only = 1;")).TsCode);
    }

    [Fact]
    public void AFunctionExportedOnlyAsATypeIsNotAnImplicitValue() =>
        Assert.Equal("TS2339", Assert.Single(AmbientInitializerTests.Check(
            "declare namespace H { function f(): string; export type { f }; } const value = H.f;")).TsCode);

    [Fact]
    public void APlainExportOfTheSameClassRemainsAValue()
    {
        const string declarations =
            "declare namespace H { class Source {} export { type Source as Only, Source as Both }; }";
        Assert.Empty(AmbientInitializerTests.Check(declarations + " const value = H.Both;"));
        Assert.Equal("TS2339", Assert.Single(AmbientInitializerTests.Check(
            declarations + " const value = H.Only;")).TsCode);
    }

    [Theory]
    [InlineData("class Source {} export type { Source as Only };", "H.Only")]
    [InlineData("namespace Source { export const x: number; } export type { Source as Only };", "H.Only.x")]
    public void AnImportAliasCannotExposeATypeOnlyExport(string members, string path) =>
        Assert.Equal("TS1379", Assert.Single(AmbientInitializerTests.Check(
            $"declare namespace H {{ {members} }} import Alias = {path};")).TsCode);

    [Theory]
    [InlineData("export { Missing as Failure };")]
    [InlineData("export type { Missing as Failure };")]
    public void AnUnknownNameIsReported(string exports) => Assert.Equal("TS2304",
        Assert.Single(AmbientInitializerTests.Check($"declare namespace Helpers {{ {exports} }}")).TsCode);
}
