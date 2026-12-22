using SharpTS.Diagnostics;
using SharpTS.Modules;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class Es2026TypeGuardTests
{
    [Fact]
    public void DeclaredPredicatesNarrowUnknownPropertiesAndNegatedEarlyExits()
    {
        var diagnostics = Check("""
            function describe(box: { value: unknown }): string {
                if (JSON.isRawJSON(box.value)) return box.value.rawJSON;
                if (Error.isError(box.value)) return box.value.message;
                return "";
            }
            function errorMessage(value: unknown): string {
                if (!Error.isError(value)) return "";
                return value.message;
            }
            function rawText(value: unknown): string {
                if (!(JSON.isRawJSON(value))) return "";
                return value.rawJSON;
            }
            """);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void NestedUnionPropertiesKeepBothThePredicateAndItsExclusion()
    {
        var diagnostics = Check("""
            function describe(box: { nested: { value: RawJSON | Error } }): string {
                if (JSON.isRawJSON(box.nested.value)) {
                    const wrong: number = box.nested.value.rawJSON;
                } else {
                    const wrong: number = box.nested.value.message;
                }
                if (!Error.isError(box.nested.value)) return box.nested.value.rawJSON;
                return box.nested.value.message;
            }
            """);

        Assert.Equal([("TS2322", 3), ("TS2322", 5)], diagnostics.Select(d => (d.TsCode, d.Line)));
    }

    [Fact]
    public void PropertyWritesInvalidateGuardsAndShadowedMethodsFollowTheirOwnSignatures()
    {
        var diagnostics = Check("""
            function replaced(box: { v: unknown }) {
                if (!Error.isError(box.v)) return "";
                box.v = null;
                return box.v.message;
            }
            function shadowed(Error: { isError(v: unknown): boolean }, box: { v: unknown }) {
                if (Error.isError(box.v)) return box.v.message;
            }
            function custom(Error: { isError(v: unknown): v is RawJSON }, box: { v: unknown }) {
                if (Error.isError(box.v)) return box.v.rawJSON;
            }
            """);

        Assert.Equal([("TS18046", 4), ("TS18046", 7)], diagnostics.Select(d => (d.TsCode, d.Line)));
    }

    private static IReadOnlyList<Diagnostic> Check(string source)
    {
        string path = Path.GetFullPath("es2026-guards/main.ts");
        var resolver = new ModuleResolver(path, new Dictionary<string, string> { [path] = source },
            TypeScriptProgramOptions.Default with { Lib = ["es2026"] });
        var entry = resolver.LoadProgram(path);
        var checker = new TypeChecker(TypeCheckerOptions.Strict);
        checker.CheckModules(resolver.GetModulesInOrder(entry), resolver);
        return checker.GetDiagnostics();
    }
}
