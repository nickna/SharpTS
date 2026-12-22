using SharpTS.Declaration;
using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.DeclarationTests;

public sealed class SourcePhaseImportDeclarationTests
{
    [Fact]
    public void GroupedDefaultKeepsTheSourceBindingWhenALocalInterfaceShadowsItsType()
    {
        var input = Check("library.ts", """
            import source mod from "./absent.wasm";
            interface AbstractModuleSource { local: number }
            export default ((mod));
            """);
        var declaration = Assert.Single(SourceDeclarationEmitter.EmitModules(
            [input.Module], input.Types, [input.Module.Path]));
        Assert.Contains("export default mod;", declaration.Content);
        Assert.DoesNotContain("_default", declaration.Content);
        Check("library.d.ts", declaration.Content);
    }

    [Fact]
    public void EmittedDeclarationsPreserveStaticSourceAndTypeTheDynamicResult()
    {
        const string source = """
            import source wasm from "./a.wasm" with { type: "binary" };
            export default wasm;
            export const pending = import.source("./b.wasm", { with: { type: "binary" } });
            """;
        var input = Check("library.ts", source);
        var declaration = Assert.Single(SourceDeclarationEmitter.EmitModules(
            [input.Module], input.Types, [input.Module.Path]));
        Assert.Contains("""import source wasm from "./a.wasm" with { type: "binary" };""", declaration.Content);
        Assert.Contains("export default wasm;", declaration.Content);
        Assert.Contains("export declare const pending: Promise<AbstractModuleSource>;", declaration.Content);

        var output = Check("library.d.ts", declaration.Content);
        var import = Assert.Single(output.Module.Statements.OfType<Stmt.Import>());
        Assert.True(import.IsSourcePhase);
        Assert.Equal("binary", import.ImportAttributes!["type"]);
    }

    private static (ParsedModule Module, TypeMap Types) Check(string file, string source)
    {
        string path = Path.GetFullPath(file);
        var resolver = new ModuleResolver(path, new Dictionary<string, string> { [path] = source },
            TypeScriptProgramOptions.Default with { Lib = ["lib.esnext.d.ts"] });
        var module = resolver.LoadProgram(path);
        Assert.Empty(module.ParseDiagnostics);
        var checker = new TypeChecker(TypeCheckerOptions.Strict with { RespectLoadedLibraries = true });
        var types = checker.CheckModules(resolver.GetModulesInOrder(module), resolver);
        Assert.Empty(checker.GetDiagnostics());
        return (module, types);
    }
}
