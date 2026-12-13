using SharpTS.Parsing;
using Xunit;

namespace SharpTS.Tests.ParserTests;

public sealed class ClassMemberParsingTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FieldsKeepWrittenNamesTypesAndStaticOrder(bool expression, bool editor)
    {
        string source = Wrap(expression, """
            protected static readonly 'item-count': Box< number > = make();
            static { }
            7?: number;
            plain: string;
            """);
        var document = new SourceDocument("members.ts", source);
        var parser = new Parser(new Lexer(source).ScanTokens()).WithSourceDocument(document);
        if (editor) parser.WithEditorSyntax();
        var statement = Assert.Single(parser.ParseOrThrow());
        var (fields, initializers) = statement switch
        {
            Stmt.Class declaration => (declaration.Fields, declaration.StaticInitializers),
            Stmt.Const { Initializer: Expr.ClassExpr value } => (value.Fields, value.StaticInitializers),
            _ => throw new InvalidOperationException("Expected a class declaration or expression.")
        };

        Assert.Equal(3, fields.Count);
        Assert.Equal(AccessModifier.Protected, fields[0].Access);
        Assert.True(fields[0].IsStatic);
        Assert.True(fields[0].IsReadonly);
        Assert.True(fields[0].IsLiteralName);
        Assert.True(fields[1].IsLiteralName);
        Assert.True(fields[1].IsOptional);
        Assert.False(fields[2].IsLiteralName);
        Assert.Collection(initializers!,
            initializer => Assert.Same(fields[0], initializer),
            initializer => Assert.IsType<Stmt.StaticBlock>(initializer));
        if (editor)
        {
            var range = Assert.Single(document.EditorSyntax!.GetRecords(initializers![1]),
                record => record.Role == EditorSyntaxRole.Body);
            Assert.Equal("{ }", source[range.Span.Start..range.Span.End]);
        }

        CheckField(fields[0], "'item-count'", "item-count", "Box", "Box< number >");
        CheckField(fields[1], "7", "7", "number", "number");
        CheckField(fields[2], "plain", "plain", "string", "string");

        void CheckField(Stmt.Field field, string writtenName, string name, string typeName, string writtenType)
        {
            Assert.Equal(name, field.Name.Lexeme);
            var annotation = Assert.IsType<NamedTypeNode>(field.TypeAnnotationNode);
            Assert.Equal(typeName, annotation.Name);
            if (!editor) return;

            var syntax = Assert.IsType<EditorSyntaxIndex>(document.EditorSyntax);
            var key = Assert.Single(syntax.GetRecords(field), record => record.Kind == EditorSyntaxKind.Name);
            var type = Assert.Single(syntax.GetRecords(annotation), record => record.Role == EditorSyntaxRole.Annotation);
            Assert.True(key.IsAuthoritative);
            Assert.True(type.IsAuthoritative);
            Assert.Equal(field.IsLiteralName ? EditorSyntaxRole.LiteralKey : EditorSyntaxRole.MemberName, key.Role);
            Assert.Equal(writtenName, source[key.Span.Start..key.Span.End]);
            Assert.Equal(writtenType, source[type.Span.Start..type.Span.End]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidStaticBlockDoesNotHideFollowingMembers(bool expression)
    {
        var source = Wrap(expression, "public static { if (true) {} } kept = 2;");
        var result = new Parser(new Lexer(source).ScanTokens()).Parse();
        Assert.Contains("Static blocks cannot have access modifiers", Assert.Single(result.Diagnostics).Message);
        var statement = Assert.Single(result.Statements);
        var fields = expression
            ? Assert.IsType<Expr.ClassExpr>(Assert.IsType<Stmt.Const>(statement).Initializer).Fields
            : Assert.IsType<Stmt.Class>(statement).Fields;
        Assert.Equal("kept", Assert.Single(fields).Name.Lexeme);
    }

    [Theory]
    [InlineData("public #value: number;", "cannot have access modifiers")]
    [InlineData("*value = 1;", "Generator marker")]
    [InlineData("value?!: number;", "both optional")]
    public void InvalidFieldModifiersReportTheSameError(string member, string message)
    {
        foreach (bool expression in new[] { false, true })
        {
            var result = new Parser(new Lexer(Wrap(expression, member)).ScanTokens()).Parse();
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Message.Contains(message, StringComparison.Ordinal));
        }
    }

    [Fact]
    public void OnlyDeclarationMembersConsumeDecorators()
    {
        const string member = "@track value = 1;";
        var declaration = new Parser(new Lexer(Wrap(false, member)).ScanTokens(), DecoratorMode.Stage3);
        var expression = new Parser(new Lexer(Wrap(true, member)).ScanTokens(), DecoratorMode.Stage3);

        var parsed = Assert.IsType<Stmt.Class>(Assert.Single(declaration.ParseOrThrow()));
        Assert.Single(Assert.Single(parsed.Fields).Decorators!);
        Assert.NotEmpty(expression.Parse().Diagnostics);
    }

    [Fact]
    public void AmbientSignaturesAndExpressionNamesStayLocalToTheirClasses()
    {
        const string source = """
            declare class Contract {
                value: string
                [k: number]: string
                read?<T>(x: T): T
            }
            const C = class Local { read() { return Local; } };
            """;
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var declaration = Assert.IsType<Stmt.Class>(statements[0]);
        Assert.True(declaration.IsDeclare);
        Assert.Equal("string", Assert.Single(declaration.Fields).TypeAnnotation);
        Assert.Single(declaration.IndexSignatures!);
        Assert.True(Assert.Single(declaration.Methods).IsOptional);

        var expression = Assert.IsType<Expr.ClassExpr>(Assert.IsType<Stmt.Const>(statements[1]).Initializer);
        Assert.Equal("Local", expression.Name!.Lexeme);
        var method = Assert.Single(expression.Methods);
        Assert.False(method.IsDeclare);
        Assert.NotEmpty(method.Body!);
    }

    private static string Wrap(bool expression, string body) =>
        expression ? $"const C = class {{ {body} }};" : $"class C {{ {body} }}";
}
