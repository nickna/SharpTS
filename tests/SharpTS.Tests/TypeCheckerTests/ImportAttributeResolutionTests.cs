using SharpTS.Diagnostics;
using SharpTS.Modules;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

// Multi-file expectations checked against TypeScript 7.1.2 with --module esnext.
public sealed class ImportAttributeResolutionTests
{
    private const string Assets = """
        declare module "*" with { type: "text" } { const text: string; export default text; }
        declare module "*" with { type: "bytes" } { const data: Uint8Array; export default data; }
        """;

    [Fact]
    public void SameAssetCanHaveDifferentTypesWithoutAPhysicalFile()
    {
        var diagnostics = Check("""
            import text from "./asset" with { type: "text" };
            import bytes from "./asset" with { type: "bytes" };
            import again from "./asset" with { lang: "en", type: "text" };
            const a: string = text;
            const b: Uint8Array = bytes;
            const c: string = again;
            const wrong: number = text;
            const wrongBytes: string = bytes;
            const wrongAgain: number = again;
            """, ("assets.d.ts", Assets));

        AssertErrors(diagnostics, ("TS2322", 7), ("TS2322", 8), ("TS2322", 9));
        Assert.Contains("Uint8Array", diagnostics[1].Message);
    }

    [Theory]
    [InlineData("index.ts")]
    [InlineData("index.d.ts")]
    public void ImportsAndReExportsCarryTheirAttributesThroughABarrel(string barrel)
    {
        var diagnostics = Check("""
            import { text, bytes } from "./index";
            const a: string = text;
            const b: Uint8Array = bytes;
            const wrong: number = text;
            const wrongBytes: string = bytes;
            """, ("assets.d.ts", Assets), (barrel, """
            import text from "./asset" with { type: "text", "x-mode": "raw" };
            export { text };
            export { default as bytes } from "./asset" with { type: "bytes" };
            """));

        AssertErrors(diagnostics, ("TS2322", 4), ("TS2322", 5));
    }

    [Fact]
    public void WrongMissingAndCaseMismatchedAttributesDoNotReuseAMatchedModule()
    {
        var diagnostics = Check("""
            import text from "./asset" with { type: "text" };
            import wrong from "./asset" with { type: "other" };
            import missing from "./asset";
            import empty from "./asset" with {};
            import key from "./asset" with { Type: "text" };
            export { default as value } from "./asset" with { type: "Text" };
            const useWrong: string = wrong;
            const useMissing: string = missing;
            """, ("assets.d.ts", Assets));

        AssertErrors(diagnostics, ("TS2307", 2), ("TS2307", 3), ("TS2307", 4),
            ("TS2307", 5), ("TS2307", 6));
    }

    [Fact]
    public void MatchingPrefersStrictSupersetsThenLongestPrefixThenFirstDeclaration()
    {
        const string declarations = """
            declare module "*.css" with { type: "text" } { const css: number; export default css; }
            declare module "resource/*" with { type: "text" } { const resource: boolean; export default resource; }
            declare module "*" with { type: "text", extra: "ok" } { const opts: number; export default opts; }
            declare module "resource/*" with { tag: "yes" } { const tagged: boolean; export default tagged; }
            declare module "resource/raw" { const raw: number; export default raw; }
            declare module "*.css" { const sheet: number; export default sheet; }
            """;
        var diagnostics = Check("""
            import css from "./asset.css" with { type: "text" };
            import resource from "resource/raw" with { type: "text" };
            import opts from "resource/raw" with { type: "text", extra: "ok" };
            import tagged from "resource/raw" with { type: "text", extra: "ok", tag: "yes" };
            import raw from "resource/raw";
            import sheet from "./asset.css";
            const a: string = css;
            const b: boolean = resource;
            const c: number = opts;
            const d: boolean = tagged;
            const e: number = raw;
            const f: number = sheet;
            const wrong: number = css;
            const wrongResource: number = resource;
            const wrongOpts: boolean = opts;
            const wrongTagged: number = tagged;
            const wrongRaw: string = raw;
            const wrongSheet: string = sheet;
            """, ("assets.d.ts", Assets + "\n" + declarations));

        AssertErrors(diagnostics, ("TS2322", 13), ("TS2322", 14), ("TS2322", 15),
            ("TS2322", 16), ("TS2322", 17), ("TS2322", 18));
    }

    [Fact]
    public void EmptyAttributesPreserveExactAndPhysicalModulesWhileNonemptyOnesPreferMatchingPatterns()
    {
        var diagnostics = Check("""
            import plain from "pkg";
            import exact from "pkg" with {};
            import replacement from "pkg" with { x: "x" };
            import physical from "./file";
            import empty from "./file" with {};
            import text from "./file" with { type: "text" };
            import fallback from "./file" with { type: "unknown" };
            import missing from "./unknown";
            const a: boolean = plain;
            const b: boolean = exact;
            const c: number = replacement;
            const d: boolean = physical;
            const e: boolean = empty;
            const f: string = text;
            const g: number = fallback;
            const h: number = missing;
            """, ("assets.d.ts", """
            declare module "pkg" { const data: boolean; export default data; }
            declare module "*" with { type: "text" } { const data: string; export default data; }
            declare module "*" { const data: number; export default data; }
            """), ("file.ts", "export default true;"));

        Assert.Empty(diagnostics);
    }

    [Fact]
    public void MergeAcrossFilesIgnoresKeyOrderAndKeepsDifferentRequirementsSeparate()
    {
        var diagnostics = Check("""
            import { title as text, count } from "asset/file" with { type: "text", lang: "en" };
            import { title as bytes } from "asset/file" with { type: "bytes" };
            import { count as missing } from "asset/file" with { type: "bytes" };
            const a: string = text;
            const b: number = bytes;
            const c: number = count;
            const wrong: number = text;
            const wrongBytes: string = bytes;
            const wrongCount: string = count;
            """, ("first.d.ts", """
            declare module "asset/*" with { type: "text", lang: "en" } { export const title: string; }
            declare module "asset/*" with { type: "bytes" } { export const title: number; }
            """), ("second.d.ts", """
            declare module "asset/*" with { lang: "en", type: "text" } { export const count: number; }
            """));

        AssertErrors(diagnostics, ("TS2305", 3), ("TS2322", 7), ("TS2322", 8), ("TS2322", 9));
    }

    [Fact]
    public void ExplicitDeclarationRootsDiagnoseInvalidPatternsAndAttributedExactNames()
    {
        var diagnostics = Check("", ("bad.d.ts", """
            declare module "pkg" with { type: "text" } {}
            declare module "a*b*c" with { type: "text" } {}
            """));

        AssertErrors(diagnostics, ("TS1550", 1), ("TS5061", 2));
    }

    [Fact]
    public void RegisteredPatternsRemainTypeOnlyAndDoNotSurviveCacheReset()
    {
        string entry = Path.GetFullPath("attribute-cache/main.ts");
        string declarations = Path.GetFullPath("attribute-cache/assets.d.ts");
        var resolver = new ModuleResolver(entry, new Dictionary<string, string> { [declarations] = Assets },
            new TypeScriptProgramOptions { NoLib = true, PreferDeclarationFiles = true });
        var assets = resolver.LoadModule(declarations);
        resolver.RegisterAmbientModuleDeclarations([assets, assets]);
        var attributes = new Dictionary<string, string> { ["type"] = "text" };
        string path = resolver.ResolveModulePath("./asset", entry, importAttributes: attributes);
        Assert.True(resolver.LoadModule(path).IsAmbientModule);
        Assert.Equal(2, assets.Dependencies.Count);
        Assert.Throws<ModuleResolutionException>(() => resolver.ResolveRuntimeModulePath("./asset", entry));

        resolver.ClearCache();
        Assert.Null(resolver.GetCachedModule(path));
        Assert.Throws<ModuleResolutionException>(() =>
            resolver.ResolveModulePath("./asset", entry, importAttributes: attributes));
    }

    private static IReadOnlyList<Diagnostic> Check(string entry, params (string Name, string Source)[] sources)
    {
        string directory = Path.GetFullPath("import-attribute-resolution");
        string entryPath = Path.Combine(directory, "main.ts");
        var files = sources.ToDictionary(s => Path.Combine(directory, s.Name), s => s.Source,
            StringComparer.OrdinalIgnoreCase);
        files.Add(entryPath, entry);
        var resolver = new ModuleResolver(entryPath, files,
            new TypeScriptProgramOptions { NoLib = true, PreferDeclarationFiles = true });
        var declarations = files.Keys.Where(path => path.EndsWith(".d.ts", StringComparison.Ordinal))
            .Select(path => resolver.LoadModule(path)).ToArray();
        foreach (var declaration in declarations)
            declaration.ReportDeclarationDiagnostics = true;
        resolver.RegisterAmbientModuleDeclarations(declarations);
        var main = resolver.LoadProgram(entryPath);
        var checker = new TypeChecker(strictNullChecks: true, maxErrors: 30);
        checker.CheckModules(resolver.GetModulesInOrder(declarations.Append(main)), resolver);
        return checker.GetDiagnostics();
    }

    private static void AssertErrors(IReadOnlyList<Diagnostic> diagnostics, params (string? Code, int Line)[] expected)
        => Assert.Equal(expected, diagnostics.Select(d => (d.TsCode, d.Line)));
}
