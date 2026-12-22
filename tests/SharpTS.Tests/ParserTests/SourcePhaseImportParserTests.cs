using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using Xunit;

namespace SharpTS.Tests.ParserTests;

public sealed class SourcePhaseImportParserTests
{
    private static List<Stmt> Parse(string source) =>
        new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();

    [Theory]
    [InlineData("import source mod from './a.wasm';", "mod")]
    [InlineData("import source source from './a.wasm';", "source")]
    [InlineData("import source from from './a.wasm';", "from")]
    [InlineData("import source type from './a.wasm';", "type")]
    [InlineData("import source\nmodule from './a.wasm';", "module")]
    public void SourceModifierAllowsContextualBindings(string source, string binding)
    {
        var import = Assert.IsType<Stmt.Import>(Assert.Single(Parse(source)));
        Assert.True(import.IsSourcePhase);
        Assert.Equal(binding, import.DefaultImport!.Lexeme);
        Assert.False(import.IsTypeOnly);
        Assert.Equal("./a.wasm", import.ModulePath);
    }

    [Fact]
    public void SourceIsStillAnOrdinaryBindingInOtherImportForms()
    {
        var statements = Parse("""
            import source from "pkg";
            import source, { named } from "pkg";
            import source, * as ns from "pkg";
            import type source from "pkg";
            import { source } from "pkg";
            import source = require("pkg");
            """);
        Assert.All(statements.Take(5), statement => Assert.False(Assert.IsType<Stmt.Import>(statement).IsSourcePhase));
        Assert.Equal("source", Assert.IsType<Stmt.Import>(statements[0]).DefaultImport!.Lexeme);
        Assert.True(Assert.IsType<Stmt.Import>(statements[3]).IsTypeOnly);
        Assert.IsType<Stmt.ImportRequire>(statements[5]);
    }

    [Fact]
    public void SourceCallRetainsBothArgumentsAndDoesNotChangeOrdinaryImports()
    {
        var statements = Parse("""
            import.source(path, options,);
            import.source("a.wasm",);
            import(path);
            import.meta;
            """);
        var expressions = statements.Cast<Stmt.Expression>().Select(s => s.Expr).ToArray();
        var source = Assert.IsType<Expr.DynamicImport>(expressions[0]);
        Assert.True(source.IsSourcePhase);
        Assert.Equal("options", Assert.IsType<Expr.Variable>(source.Options).Name.Lexeme);
        var visitor = new Names();
        visitor.Visit(source);
        Assert.Equal(["path", "options"], visitor.Seen);
        Assert.Null(Assert.IsType<Expr.DynamicImport>(expressions[1]).Options);
        Assert.False(Assert.IsType<Expr.DynamicImport>(expressions[2]).IsSourcePhase);
        Assert.IsType<Expr.ImportMeta>(expressions[3]);
    }

    private sealed class Names : AstVisitorBase
    {
        public List<string> Seen { get; } = [];
        protected override void VisitVariable(Expr.Variable expr) => Seen.Add(expr.Name.Lexeme);
    }

    [Fact]
    public void LiftingGeneratorsInBothArgumentsPreservesThePhase()
    {
        var statements = Parse("""
            function load(value) {
                import.source(function* () { yield value; }, function* () { yield value; });
            }
            """);
        var body = Assert.IsType<Stmt.Function>(Assert.Single(statements)).Body!;
        var source = Assert.IsType<Expr.DynamicImport>(Assert.Single(body.OfType<Stmt.Expression>()).Expr);
        Assert.True(source.IsSourcePhase);
        Assert.Equal(2, body.OfType<Stmt.Function>().Count());
        Assert.IsType<Expr.Variable>(source.PathExpression);
        Assert.IsType<Expr.Variable>(source.Options);
    }

    [Theory]
    [InlineData("import source './m';", "TS18111")]
    [InlineData("import source { x } from './m';", "TS18112")]
    [InlineData("import source * as ns from './m';", "TS18112")]
    [InlineData("import source x, {} from './m';", "TS18112")]
    [InlineData("import source x, * as ns from './m';", "TS18112")]
    [InlineData("import type source mod from './m';", "TS1005")]
    [InlineData("import.source;", "TS1005")]
    [InlineData("import.source();", "TS1450")]
    [InlineData("import.source('./m', {}, {});", "TS1450")]
    [InlineData("import.source(...args);", "TS1325")]
    [InlineData("import.source('./m', ...args);", "TS1325")]
    [InlineData("import.source<string>('./m');", "TS1326")]
    [InlineData("import.source?.('./m');", "TS18114")]
    [InlineData("new import.source('./m');", "TS1109")]
    [InlineData("import.foo('./m');", "TS18061")]
    [InlineData("import.foo;", "TS17012")]
    public void InvalidFormsReportTypeScriptDiagnostics(string source, string code)
    {
        var result = new Parser(new Lexer(source).ScanTokens()).Parse();
        Assert.Contains(result.Diagnostics, diagnostic => diagnostic.TsCode == code);
    }
}
