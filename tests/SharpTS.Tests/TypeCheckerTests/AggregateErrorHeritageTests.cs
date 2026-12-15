using SharpTS.Diagnostics;
using SharpTS.Modules;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public class AggregateErrorHeritageTests
{
    private const string OlderLibrary = "interface Error { name: string; message: string; }";
    private const string AggregateLibrary = OlderLibrary + """
        interface AggregateError extends Error { errors: any[]; readonly libraryCode: number; }
        interface AggregateErrorConstructor {
            new(errors: Iterable<any>, message?: string, options?: any): AggregateError;
        }
        declare var AggregateError: AggregateErrorConstructor;
        """;

    [Theory]
    [InlineData(null)]
    [InlineData(OlderLibrary)]
    [InlineData(AggregateLibrary)]
    public void InheritedConstructorsRetainIterableArgumentsAndInstanceMembers(string? library)
    {
        const string source = """
            const Expression = class extends AggregateError {};
            class Declared extends AggregateError {}
            class Nested extends Declared { constructor() { super("abc", undefined, { cause: 1 }); } }
            const tuple: [number, string] = [1, "two"];
            const child = new Expression(new Set([1, 2]), "message", { cause: "why" });
            const first: number = child.errors[0];
            const message: string = child.message;
            const expr: AggregateError = child;
            const declared: AggregateError = new Declared(tuple);
            const nested: AggregateError = new Nested();
            """;
        Assert.Empty(Check(source, library));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(OlderLibrary)]
    [InlineData(AggregateLibrary)]
    public void InvalidInheritedCallsAndMembersProduceTypedDiagnostics(string? library)
    {
        AssertDiagnostic("class Child extends AggregateError {} new Child();", "TS2554");
        AssertDiagnostic("const Child = class extends AggregateError {}; new Child(42);", "TS2345");
        AssertDiagnostic("class Child extends AggregateError { constructor() { super(42); } }", "TS2345");
        AssertDiagnostic("class Child extends AggregateError {} const n: number = new Child([]).message;", "TS2322");
        AssertDiagnostic("const Child = class extends AggregateError {}; const n: number = new Child([]).errors;", "TS2322");

        void AssertDiagnostic(string source, string expected) =>
            Assert.Contains(Check(source, library), diagnostic => diagnostic.TsCode == expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(OlderLibrary)]
    [InlineData(AggregateLibrary)]
    public void LocalClassRetainsItsOwnConstructor(string? library)
    {
        const string source = """
            function check() {
                class AggregateError { constructor(public code: number) {} }
                const Child = class extends AggregateError {};
                const code: number = new Child(3).code;
            }
            """;
        Assert.Empty(Check(source, library));
    }

    [Fact]
    public void LoadedLibraryKeepsItsAdditionalMembers()
    {
        const string source = "class Child extends AggregateError {} new Child([]).libraryCode = 1;";
        Assert.Contains(Check(source, AggregateLibrary), diagnostic => diagnostic.TsCode == "TS2540");
    }

    [Fact]
    public void OrdinaryErrorChildDoesNotSatisfyAggregateError()
    {
        const string source = "class Child extends Error {} const e: AggregateError = new Child();";
        Assert.Contains(Check(source, null), diagnostic => diagnostic.TsCode == "TS2322");
    }

    private static IReadOnlyList<Diagnostic> Check(string source, string? librarySource)
    {
        var checker = new TypeChecker(TypeCheckerOptions.Strict);
        var statements = TestHarness.ParseOrThrow(source);
        if (librarySource is null)
            return checker.CheckWithRecovery(statements).Diagnostics;

        string directory = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sharpts-aggregate-error-heritage"));
        var library = new ParsedModule(Path.Combine(directory, "lib.test.d.ts"), TestHarness.ParseOrThrow(librarySource))
        {
            IsDefaultLibrary = true,
            IsDeclarationFile = true,
        };
        var entry = new ParsedModule(Path.Combine(directory, "main.ts"), statements);
        checker.CheckModules([library, entry], new ModuleResolver(directory));
        return checker.GetDiagnostics();
    }
}
