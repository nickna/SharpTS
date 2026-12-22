using SharpTS.Declaration;
using SharpTS.Parsing;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.ParserTests;

public sealed class ImportAttributesParserTests
{
    private static List<Stmt> Parse(string source) =>
        new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();

    private static string Emit(IEnumerable<Stmt> statements) =>
        SourceDeclarationEmitter.EmitSingleFile("library.ts", statements.ToList(), new TypeMap()).Content;

    [Theory]
    [InlineData("import './asset'")]
    [InlineData("import text from './asset'")]
    [InlineData("import text, { value as v } from './asset'")]
    [InlineData("import * as ns from './asset'")]
    [InlineData("import type { Item } from './asset'")]
    [InlineData("export { default as text } from './asset'")]
    [InlineData("export * from './asset'")]
    [InlineData("export * as ns from './asset'")]
    [InlineData("export type * from './asset'")]
    [InlineData("declare module '*.txt'")]
    public void PreservesDecodedKeysAndValuesThroughDeclarationEmit(string clause)
    {
        var source = clause + """ with { type: "text", "x-\u0061": "a\"b", default: "yes", };""";
        var statements = Parse(source);
        string declaration = Emit(statements);
        Assert.Contains("""with { type: "text", "x-a": "a\"b", default: "yes" }""", declaration);
        Assert.Equal(declaration, Emit(Parse(declaration)));
        foreach (var statement in new[] { Assert.Single(statements), Assert.Single(Parse(declaration)) })
        {
            var attributes = statement switch
            {
                Stmt.Import import => import.ImportAttributes,
                Stmt.Export export => export.ImportAttributes,
                Stmt.DeclareModule module => module.ImportAttributes,
                _ => null,
            };
            Assert.NotNull(attributes);
            Assert.Equal("text", attributes["type"]);
            Assert.Equal("a\"b", attributes["x-a"]);
            Assert.Equal("yes", attributes["default"]);
        }
    }

    [Fact]
    public void DistinguishesEmptyAndMissingClausesAndKeepsAmbientMemberAttributes()
    {
        var source = """
            import "./ordinary";
            import "./empty" with {};
            import "./repeated" with { type: "text", "type": "bytes" };
            declare module "*.bundle" with {
                type: "text";
                mode: "strict"
                optional: "false"
            } {
                import value from "asset" with { type: "text" };
                export * as raw from "asset" with { type: "bytes" };
                export { default as name } from "asset" with { type: "text" };
                export default value;
            }
            """;
        var statements = Parse(Emit(Parse(source)));
        Assert.Null(Assert.IsType<Stmt.Import>(statements[0]).ImportAttributes);
        Assert.Empty(Assert.IsType<Stmt.Import>(statements[1]).ImportAttributes!);
        Assert.Equal("bytes", Assert.IsType<Stmt.Import>(statements[2]).ImportAttributes!["type"]);
        var module = Assert.IsType<Stmt.DeclareModule>(statements[3]);
        Assert.Equal(3, module.ImportAttributes!.Count);
        Assert.Equal("text", Assert.IsType<Stmt.Import>(module.Members[0]).ImportAttributes!["type"]);
        Assert.Equal("bytes", Assert.IsType<Stmt.Export>(module.Members[1]).ImportAttributes!["type"]);
        Assert.Equal("text", Assert.IsType<Stmt.Export>(module.Members[2]).ImportAttributes!["type"]);
        Assert.Equal("value", Assert.IsType<Expr.Variable>(Assert.IsType<Stmt.Export>(module.Members[3]).DefaultExpr).Name.Lexeme);
    }

    [Theory]
    [InlineData("import a from 'a' with { type: true };", "TS2858")]
    [InlineData("export * from 'a' with { type: name };", "TS2858")]
    [InlineData("import 'a' with { 42: 'v' };", "TS1478")]
    [InlineData("import 'a' with { type: 'x'; other: 'y' };", "TS1005")]
    [InlineData("declare module '*' with { 1: 'x' } {}", "TS1554")]
    [InlineData("declare module '*' with { type() : 'x' } {}", "TS1552")]
    [InlineData("declare module '*' with { type } {}", "TS1553")]
    [InlineData("declare module '*' with { type: string } {}", "TS1555")]
    [InlineData("declare module '*' with { type: 'a' | 'b' } {}", "TS1555")]
    [InlineData("declare module '*' with { type?: 'x' } {}", "TS1556")]
    [InlineData("declare module '*' with { readonly type: 'x' } {}", "TS1558")]
    [InlineData("declare module '*' with { type: 'x', 'type': 'y' } {}", "TS2300")]
    public void RejectsInvalidAttributes(string source, string code)
    {
        var result = new Parser(new Lexer(source).ScanTokens()).Parse();
        Assert.Contains(result.Diagnostics, d => d.TsCode == code);
    }
}
