using SharpTS.Modules;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

// Checked against TypeScript 7.1.2 with --strict --module esnext.
public sealed class SourcePhaseImportTests
{
    [Theory]
    [InlineData("esnext")]
    [InlineData("es2026", "esnext.modulesource")]
    public void BothFormsUseTheDeclaredSourceInterfaceWithoutReadingTargets(params string[] libraries)
    {
        var (checker, entry) = Check("""
            import source mod from "./poison" with { type: "wasm" };
            export { mod };
            export const pending = import.source("./poison", { with: { type: "wasm" } });
            const source: AbstractModuleSource = mod;
            const promise: Promise<AbstractModuleSource> = pending;
            const tag: string = mod[Symbol.toStringTag];
            async function read(path: string, options?: ImportCallOptions): Promise<string> {
                const result = await import.source(path, options);
                return result[Symbol.toStringTag];
            }
            """, libraries);

        Assert.Empty(checker.GetDiagnostics());
        var source = Assert.IsType<TypeInfo.Interface>(entry.ExportedTypes["mod"]);
        Assert.Equal("AbstractModuleSource", source.Name);
        Assert.Same(source, Assert.IsType<TypeInfo.Promise>(entry.ExportedTypes["pending"]).ValueType);
        Assert.Empty(checker.DynamicImportPaths);
        Assert.Empty(checker.DynamicImportReferences);
        Assert.DoesNotContain(entry.Dependencies, d => d.Path.EndsWith("poison.ts", StringComparison.Ordinal));
    }

    [Fact]
    public void DynamicDiscoveryOnlyTracksEvaluationPhaseImports()
    {
        var (checker, entry) = Check("""
            import.source("./poison");
            import("./ordinary");
            """, "esnext");

        Assert.Empty(checker.GetDiagnostics());
        Assert.Equal("./ordinary", Assert.Single(checker.DynamicImportPaths));
        Assert.Equal(("./ordinary", entry.Path), Assert.Single(checker.DynamicImportReferences));
    }

    [Fact]
    public void AwaitedPromisePathsAreDiscoveredOnlyForOrdinaryImportsAndIntrinsicResolve()
    {
        var (checker, _) = Check("""
            async function load() {
                const ordinary = await Promise.resolve("./ordinary");
                const source = await Promise.resolve("./poison");
                await import(await Promise.resolve(ordinary));
                await import.source(await Promise.resolve(source));
            }
            async function shadowed(Promise: { resolve(path: string): string }) {
                await import(await Promise.resolve("./shadowed"));
            }
            """, "esnext");
        Assert.Empty(checker.GetDiagnostics());
        Assert.Equal("./ordinary", Assert.Single(checker.DynamicImportPaths));
    }

    [Fact]
    public void StaticAndAwaitedSourcesRejectUnknownMembersAndPreserveTheReadonlyStringTag()
    {
        var (checker, _) = Check("""
            import source mod from "./absent.wasm";
            mod.missing;
            const wrong: number = mod[Symbol.toStringTag];
            mod[Symbol.toStringTag] = "changed";
            const wrongPromise: Promise<number> = import.source("./absent.wasm");
            async function read() {
                const loaded = await import.source("./absent.wasm");
                return loaded.missing;
            }
            """, "esnext");

        Assert.Equal([("TS2339", 2), ("TS2322", 3), ("TS2540", 4), ("TS2322", 5), ("TS2339", 8)],
            checker.GetDiagnostics().Select(d => (d.TsCode, d.Line)));
    }

    [Theory]
    [InlineData("import source mod from './absent.wasm';")]
    [InlineData("import.source('./absent.wasm');")]
    [InlineData("import source first from './one'; import source second from './two'; import.source('./three');")]
    public void MissingGlobalTypeIsReportedOnceEvenForUnusedImports(string source)
    {
        var (checker, _) = Check(source, "es2026");
        var error = Assert.Single(checker.GetDiagnostics());
        Assert.Equal("TS2318", error.TsCode);
        Assert.Contains("AbstractModuleSource", error.Message);
        Assert.Null(error.Location);
    }

    [Fact]
    public void ModuleLocalInterfacesCannotReplaceTheGlobalType()
    {
        var (checker, _) = Check("""
            interface AbstractModuleSource { own: number; }
            import source mod from "./absent.wasm";
            mod.own;
            """, "esnext");

        Assert.Equal("TS2339", Assert.Single(checker.GetDiagnostics()).TsCode);
    }

    [Fact]
    public void SourceImportsAreReadonlyValuesAndLocalBindingsCanShadowThem()
    {
        var (checker, _) = Check("""
            import source mod from "./missing";
            mod = mod;
            new mod();
            const value: mod = mod;
            const same: typeof mod = mod;
            function shadowed(mod: string) {
                mod = "local";
                return mod;
            }
            """, "esnext");

        Assert.Equal([("TS2632", 2), ("TS2351", 3), ("TS2749", 4)],
            checker.GetDiagnostics().Select(d => (d.TsCode, d.Line)));
    }

    [Fact]
    public void LogicalAssignmentsAndLoopTargetsCannotOverwriteSourceImports()
    {
        var (checker, _) = Check("""
            import source mod from "./missing";
            mod &&= mod;
            mod ||= mod;
            mod ??= mod;
            for (mod of [mod]) {}
            for (mod in {}) {}
            for (const mod of [1]) {}
            for (let mod in {}) {}
            function shadowed(mod: string) {
                mod &&= "local";
                for (mod of ["ok"]) {}
                for (mod in {}) {}
            }
            """, "esnext");

        Assert.Equal([("TS2632", 2), ("TS2632", 3), ("TS2632", 4), ("TS2632", 5), ("TS2632", 6)],
            checker.GetDiagnostics().Select(d => (d.TsCode, d.Line)));
    }

    [Fact]
    public void GroupingAndNonNullAssertionsDoNotMakeSourceImportsConstructable()
    {
        var (checker, _) = Check("""
            import source mod from "./missing";
            new ((mod))();
            new (mod!)();
            new (mod as any)();
            function shadowed(mod: any) { new (mod)(); }
            """, "esnext");

        Assert.Equal([("TS2351", 2), ("TS2351", 3)],
            checker.GetDiagnostics().Select(d => (d.TsCode, d.Line)));
    }

    [Fact]
    public void AttributeBagsUseTheConstraintOfAGenericParameter()
    {
        var (checker, _) = Check("""
            function load<T extends ImportAttributes>(attrs: T) {
                return import.source("./missing", { with: attrs });
            }
            function bad<T extends { type: number }>(attrs: T) {
                return import.source("./missing", { with: attrs });
            }
            """, "esnext");

        Assert.Equal([("TS2322", 5)], checker.GetDiagnostics().Select(d => (d.TsCode, d.Line)));
    }

    [Fact]
    public void UnusedAliasesDistinguishSourceValuesFromTypeParameters()
    {
        var (checker, _) = Check("""
            import source mod from "./missing";
            type Wrong = mod;
            type AlsoWrong = Promise<mod>;
            type Valid = typeof mod;
            type Shadow<mod> = mod;
            """, "esnext");

        Assert.Equal([("TS2749", 2), ("TS2749", 3)],
            checker.GetDiagnostics().Select(d => (d.TsCode, d.Line)));
    }

    [Fact]
    public void ATypeDeclarationCanShareTheSourceImportName()
    {
        var (checker, _) = Check("""
            import source mod from "./missing";
            interface mod { y: number }
            const value: mod = { y: 1 };
            const tag: string = mod[Symbol.toStringTag];
            """, "esnext");

        Assert.Empty(checker.GetDiagnostics());
    }

    [Fact]
    public void DynamicSourceRequiresTheGlobalPromiseConstructor()
    {
        var (checker, _) = Check("import.source('./absent.wasm');", "es5", "esnext.modulesource");
        Assert.Equal(["TS2468", "TS2712"], checker.GetDiagnostics().Select(d => d.TsCode));
    }

    [Fact]
    public void DynamicSpecifierAndOptionsAreTypeChecked()
    {
        var (checker, _) = Check("""
            import.source(42);
            import.source("./file", 42);
            import.source("./file", { with: { type: 42 } });
            import.source("./file", { other: true });
            import.source("./file", null);
            import.source("./file", { assert: { type: "wasm" } });
            import.source("./file", undefined);
            import.source("./file", { with: { type: "wasm" } });
            """, "esnext");

        Assert.Equal([("TS7036", 1), ("TS2559", 2), ("TS2322", 3), ("TS2353", 4),
            ("TS2322", 5), ("TS2880", 6)], checker.GetDiagnostics().Select(d => (d.TsCode, d.Line)));
    }

    private static (TypeChecker Checker, ParsedModule Entry) Check(string source, params string[] libraries)
    {
        string path = Path.GetFullPath("source-phase/main.ts");
        var files = new Dictionary<string, string>
        {
            [path] = source,
            [Path.GetFullPath("source-phase/poison.ts")] = "invalid syntax ???",
        };
        var resolver = new ModuleResolver(path, files, TypeScriptProgramOptions.Default with { Lib = libraries });
        var entry = resolver.LoadProgram(path);
        var checker = new TypeChecker(TypeCheckerOptions.Strict);
        checker.CheckModules(resolver.GetModulesInOrder(entry), resolver);
        return (checker, entry);
    }
}
