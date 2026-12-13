#pragma warning disable SHARPTS_HOSTING001

using SharpTS.Hosting;
using SharpTS.Tests.IntegrationTests;
using Xunit;

namespace SharpTS.Tests.Hosting;

[Collection("ProcessLifecycleTests")]
public sealed class SharpTSProgramLoaderTests
{
    [Fact]
    public void NestedImportsResolvePerImporterAndKeepEachModuleOnce()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        string Write(string path, string source) => Path.GetFullPath(dir.CreateFile(path, source));

        Write("tsconfig.json", """
            {
              "files": ["main.ts"],
              "compilerOptions": { "noLib": true, "typeRoots": ["types"], "types": ["app"] }
            }
            """);
        string declarations = Write("types/app/index.d.ts", "declare const appName: string;");
        string entry = Write("main.ts", "import('./left/start'); import('./left/start'); export {};");
        string left = Write("left/start.ts", "import('./leaf'); export {};");
        string leftLeaf = Write("left/leaf.ts", "import('../right/start'); export {};");
        string right = Write("right/start.ts", "import('./leaf'); export {};");
        string rightLeaf = Write("right/leaf.ts", "import './dependency'; import('../left/start');");
        string dependency = Write("right/dependency.ts", "export const value = 42;");

        var program = SharpTSProgramLoader.Load(entry);

        // Each discovery round adds one root. The last root's static dependency precedes it.
        string[] runtime = [left, leftLeaf, right, dependency, rightLeaf, entry];
        Assert.Equal(runtime, program.RuntimeModules.Select(module => module.Path));
        Assert.Equal(runtime.Prepend(declarations), program.TypeModules.Select(module => module.Path));
        Assert.All(program.RuntimeModules.SkipLast(1), module => Assert.True(module.IsDynamicImportOnly));
        Assert.False(program.RuntimeModules[^1].IsDynamicImportOnly);
    }

    [Fact]
    public void NestedImportReportsTheFailingSourceOnce()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        string entry = dir.CreateFile("main.ts", "import('./feature/start'); export {};");
        dir.CreateFile("feature/start.ts", "import('./bad'); import('./bad'); export {};");
        string bad = dir.CreateFile("feature/bad.ts", "export const value: number = 'wrong';");

        var failure = Assert.Throws<SharpTSProgramLoadException>(() =>
            SharpTSProgramLoader.Load(entry, new SharpTSProgramLoadOptions
            {
                DiscoverTsConfig = false,
                TypeScriptProgramOptions = new() { NoLib = true, Types = [] },
            }));

        var error = Assert.Single(failure.Diagnostics);
        Assert.Equal("TS2322", error.TsCode);
        Assert.Equal(Path.GetFullPath(bad), error.FilePath);
    }
}
