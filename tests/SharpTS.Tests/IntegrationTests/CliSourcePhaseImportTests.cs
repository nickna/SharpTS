using System.Diagnostics;
using SharpTS.Testing;
using Xunit;

namespace SharpTS.Tests.IntegrationTests;

public sealed class CliSourcePhaseImportTests
{
    [Fact]
    public void CheckAndDeclarationEmitDoNotReadTheTargetOrItsExports()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("tsconfig.json", """
            {
                "compilerOptions": { "lib": ["esnext", "dom"], "module": "esnext", "strict": true },
                "files": ["entry.ts"]
            }
            """);
        // An ordinary import would have to parse this invalid source.
        dir.CreateFile("trap.ts", "export const = ? invalid");
        dir.CreateFile("entry.ts", """
            import source program from "./trap.ts" with { type: "wasm" };
            export { program };
            export const dynamic = import.source("./trap.ts", { with: { type: "wasm" } });
            export const tag: string = program[Symbol.toStringTag];
            """);

        foreach (string command in new[] { "-p .", "--noEmit entry.ts",
            "--compile entry.ts --emitDeclarationOnly --declarationDir types" })
        {
            var result = CliTestHelper.RunCli(command, dir.Path);
            Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        }
        Assert.False(File.Exists(dir.GetPath("entry.dll")));
        Assert.False(File.Exists(dir.GetPath("types/trap.d.ts")));
        string emitted = File.ReadAllText(dir.GetPath("types/entry.d.ts"));
        Assert.Contains("""import source program from "./trap.ts" with { type: "wasm" };""", emitted);
        Assert.Contains("dynamic: Promise<AbstractModuleSource>", emitted);

        string consumer = dir.CreateFile("consumer.ts", """
            import { program, dynamic, tag } from "./types/entry";
            const value: AbstractModuleSource = program;
            const loaded: Promise<AbstractModuleSource> = dynamic;
            const nameTag: string = tag;
            """);
        var valid = CliTestHelper.RunCli("--noEmit consumer.ts", dir.Path);
        Assert.True(valid.ExitCode == 0, valid.StandardOutput + valid.StandardError);
        File.AppendAllText(consumer, "\nconst bad: number = program;");
        var invalid = CliTestHelper.RunCli("--noEmit consumer.ts", dir.Path);
        Assert.Equal(1, invalid.ExitCode);
        Assert.Contains("AbstractModuleSource", invalid.StandardOutput + invalid.StandardError);
        Assert.Contains("not assignable", invalid.StandardOutput + invalid.StandardError);
    }

    [Theory]
    [InlineData("import source program from './target';")]
    [InlineData("import.source('./target');")]
    [InlineData("function load() { return import.source('./target'); } load();")]
    [InlineData("import.source((() => { console.log('ran specifier'); return './target'; })());")]
    public void ExecutionAndCompilationRejectSourceImportsBeforeSideEffects(string source)
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("target.ts", "console.log('ran target'); export default 1;");
        dir.CreateFile("main.ts", "console.log('ran entry');\n" + source);
        var check = CliTestHelper.RunCli("--no-tsconfig --lib esnext,dom --noEmit main.ts", dir.Path);
        Assert.True(check.ExitCode == 0, check.StandardOutput + check.StandardError);

        foreach (string command in new[] { "--lib esnext,dom main.ts", "--compile main.ts --declaration -o app.dll" })
        {
            var result = CliTestHelper.RunCli("--no-tsconfig " + command, dir.Path);
            string output = result.StandardOutput + result.StandardError;
            Assert.Equal(1, result.ExitCode);
            Assert.Contains("main.ts:2", output);
            Assert.Contains("Source-phase imports are not supported", output);
            Assert.DoesNotContain("ran entry", output);
            Assert.DoesNotContain("ran target", output);
            Assert.DoesNotContain("ran specifier", output);
            Assert.False(File.Exists(dir.GetPath("app.dll")));
            Assert.False(File.Exists(dir.GetPath("main.d.ts")));
        }
    }

    [Theory]
    [InlineData("import('./barrel');")]
    [InlineData("require('./barrel');")]
    public void LazilyDiscoveredDependencyCannotInstantiateASourceImport(string request)
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", request);
        dir.CreateFile("barrel.ts", "import './nested'; export const x = 1;");
        dir.CreateFile("nested.ts", "import source mod from './target'; console.log('ran nested');");
        dir.CreateFile("target.ts", "console.log('ran target'); export default 42;");
        var result = CliTestHelper.RunCli("--no-tsconfig --lib esnext,dom main.ts", dir.Path);
        var output = result.StandardOutput + result.StandardError;
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("Source-phase imports are not supported", output);
        Assert.DoesNotContain("ran nested", output);
        Assert.DoesNotContain("ran target", output);
    }

    [Theory]
    [InlineData("import source { x } from './missing';", "Named and namespace imports")]
    [InlineData("import source * as ns from './missing';", "Named and namespace imports")]
    [InlineData("import.foo('./missing');", "meta-property")]
    [InlineData("import.source(123);", "must be of type 'string'")]
    [InlineData("import source mod from './missing'; mod.exports;", "does not exist")]
    public void InvalidUsesReportTheImportErrorWithoutResolvingTheTarget(string source, string message)
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", source);
        var result = CliTestHelper.RunCli("--no-tsconfig --lib esnext --noEmit main.ts", dir.Path);
        Assert.Equal(1, result.ExitCode);
        var output = result.StandardOutput + result.StandardError;
        Assert.Contains(message, output);
        Assert.DoesNotContain("Cannot find module", output);
    }

    [Fact]
    public void CheckOnlyReportsMissingLibraryOnceForBothForms()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", """
            import source mod from "./missing.wasm";
            const pending = import.source("./missing.wasm");
            """);
        var older = CliTestHelper.RunCli("--no-tsconfig --lib es2026 --noEmit main.ts", dir.Path);
        Assert.Equal(1, older.ExitCode);
        var output = older.StandardOutput + older.StandardError;
        Assert.Single(output.Split('\n'), line => line.Contains("Cannot find global type 'AbstractModuleSource'"));
        Assert.DoesNotContain("Cannot find module", output);
        var selected = CliTestHelper.RunCli(
            "--no-tsconfig --lib es2026,esnext.modulesource --noEmit main.ts", dir.Path);
        Assert.True(selected.ExitCode == 0, selected.StandardOutput + selected.StandardError);
    }

    [Fact]
    public void SourceAsADefaultBindingDynamicImportAndImportMetaStillRun()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("normal.ts", "export default 21; export const n = 2;");
        dir.CreateFile("main.ts", """
            import source from "./normal";
            console.log(source, typeof import.meta.url);
            async function load() {
                const path = await Promise.resolve("./lazy");
                const result = await import(await Promise.resolve(path));
                console.log(result.n);
            }
            load();
            """);
        dir.CreateFile("lazy.ts", "export const n = 2;");
        var run = CliTestHelper.RunCli("--no-tsconfig --lib esnext,dom main.ts", dir.Path);
        Assert.True(run.ExitCode == 0, run.StandardOutput + run.StandardError);
        Assert.Equal("21 string\n2", run.StandardOutput.TrimEnd());
        var compile = CliTestHelper.RunCli(
            "--no-tsconfig --lib esnext,dom --compile main.ts --standalone --verify -o app.dll", dir.Path);
        Assert.True(compile.ExitCode == 0, compile.StandardOutput + compile.StandardError);
        var compiled = TestProcess.Run(new ProcessStartInfo("dotnet", "app.dll")
        {
            WorkingDirectory = dir.Path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        }, CliTestHelper.DefaultTimeout);
        Assert.True(compiled.ExitCode == 0, compiled.StandardError);
        Assert.Equal(run.StandardOutput, CliTestHelper.NormalizeOutput(compiled.StandardOutput));
    }
}
