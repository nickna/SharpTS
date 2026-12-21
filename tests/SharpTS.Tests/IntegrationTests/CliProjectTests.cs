using Xunit;

namespace SharpTS.Tests.IntegrationTests;

public class CliProjectTests
{
    [Fact]
    public void ProjectCommandChecksEveryIncludedRoot()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/ok.ts", "export const ok: number = 1;");
        dir.CreateFile("src/bad.ts", """export const bad: number = "wrong";""");
        dir.CreateFile("ignored/bad.ts", """export const ignored: number = "wrong";""");
        dir.CreateFile("tsconfig.json", """
            { "include": ["src"], "exclude": ["ignored"] }
            """);

        var result = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("src", result.StandardOutput);
        Assert.DoesNotContain("ignored", result.StandardOutput);
    }

    [Fact]
    public void IncludedAmbientRootsReportInvalidImportAttributePatterns()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/assets.d.ts", """
            declare module "plain" with { type: "text" } {}
            declare module "*.*" with { type: "bytes" } {}
            """);
        dir.CreateFile("tsconfig.json", """{ "include": ["src"] }""");

        var result = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("must use a pattern name with an '*' character", result.StandardOutput);
        Assert.Contains("can have at most one '*' character", result.StandardOutput);
    }

    [Fact]
    public void ExcludeDoesNotBlockImportedDependencies()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/main.ts", """import { bad } from "../generated/bad"; console.log(bad);""");
        dir.CreateFile("generated/bad.ts", """export const bad: number = "wrong";""");
        dir.CreateFile("tsconfig.json", """
            { "include": ["src"], "exclude": ["generated"] }
            """);

        var result = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("bad.ts", result.StandardOutput);
    }

    [Fact]
    public void ProjectCommandUsesBaseUrlPaths()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/main.ts", """import { value } from "@app/value"; const n: number = value;""");
        dir.CreateFile("src/lib/value.ts", "export const value: number = 42;");
        dir.CreateFile("tsconfig.json", """
            {
              "files": ["src/main.ts"],
              "compilerOptions": {
                "baseUrl": ".",
                "paths": { "@app/*": ["src/lib/*"] },
                "moduleResolution": "bundler"
              }
            }
            """);

        var result = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("checked 1 root file(s)", result.StandardOutput);
    }

    [Fact]
    public void ScriptExecutionUsesProjectPaths()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile(
            "main.ts",
            """import { value } from "@app/value"; console.log(value);""");
        dir.CreateFile("src/value.ts", "export const value: number = 42;");
        dir.CreateFile("tsconfig.json", """
            {
              "files": ["main.ts"],
              "compilerOptions": {
                "baseUrl": ".",
                "paths": { "@app/*": ["src/*"] },
                "moduleResolution": "bundler"
              }
            }
            """);

        var result = CliTestHelper.RunCli("main.ts", dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("42\n", result.StandardOutput);
    }

    [Fact]
    public void TypesAddsGlobalDeclarationPackages()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("types/custom/index.d.ts", "declare const projectName: string;");
        dir.CreateFile("main.ts", "const name: string = projectName;");
        dir.CreateFile("tsconfig.json", """
            {
              "files": ["main.ts"],
              "compilerOptions": {
                "typeRoots": ["types"],
                "types": ["custom"]
              }
            }
            """);

        var result = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void TypesCanDeclareAnAmbientModule()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("types/virtual-package/index.d.ts", """
            declare module "virtual-package" {
              export function greet(name: string): string;
            }
            """);
        dir.CreateFile("main.ts", """
            import { greet } from "virtual-package";
            const message: string = greet("SharpTS");
            """);
        dir.CreateFile("tsconfig.json", """
            {
              "files": ["main.ts"],
              "compilerOptions": {
                "typeRoots": ["types"],
                "types": ["virtual-package"]
              }
            }
            """);

        var result = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void LibLoadsDeclarationsFromInstalledTypeScript()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile(
            "node_modules/typescript/lib/lib.custom.d.ts",
            "declare const libGlobal: number;");
        dir.CreateFile("main.ts", "const value: number = libGlobal;");
        dir.CreateFile("tsconfig.json", """
            {
              "files": ["main.ts"],
              "compilerOptions": { "lib": ["custom"] }
            }
            """);

        var result = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public void BuildChecksReferencesInDependencyOrderAndReusesState()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("packages/core/core.ts", "export const core: number = 1;");
        string coreConfig = dir.CreateFile(
            "packages/core/tsconfig.json",
            """{ "files": ["core.ts"], "compilerOptions": { "composite": true } }""");
        dir.CreateFile("app.ts", "export const app: number = 1;");
        string appConfig = dir.CreateFile("tsconfig.json", """
            {
              "files": ["app.ts"],
              "references": [{ "path": "packages/core" }]
            }
            """);

        var first = CliTestHelper.RunCli("--build .", dir.Path);
        var second = CliTestHelper.RunCli("--build .", dir.Path);

        Assert.Equal(0, first.ExitCode);
        Assert.True(
            first.StandardOutput.IndexOf(coreConfig, StringComparison.OrdinalIgnoreCase) <
            first.StandardOutput.IndexOf(appConfig, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, second.ExitCode);
        Assert.Equal(2, second.StandardOutput.Split("up to date").Length - 1);
        Assert.True(File.Exists(dir.GetPath("packages/core/tsconfig.sharptsbuildinfo")));
        Assert.True(File.Exists(dir.GetPath("tsconfig.sharptsbuildinfo")));
    }

    [Fact]
    public void IncrementalProjectInvalidatesWhenAnInputChanges()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", "export const value: number = 1;");
        dir.CreateFile("tsconfig.json", """
            { "files": ["main.ts"], "compilerOptions": { "incremental": true } }
            """);

        var first = CliTestHelper.RunCli("-p .", dir.Path);
        var second = CliTestHelper.RunCli("-p .", dir.Path);
        dir.CreateFile("main.ts", "export const value: number = 2;");
        var third = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(0, first.ExitCode);
        Assert.Contains("up to date", second.StandardOutput);
        Assert.DoesNotContain("up to date", third.StandardOutput);
        Assert.Contains("checked", third.StandardOutput);
    }

    [Fact]
    public void IncrementalProjectInvalidatesWhenIncludeFindsANewRoot()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/main.ts", "export const value: number = 1;");
        dir.CreateFile("tsconfig.json", """
            { "include": ["src"], "compilerOptions": { "incremental": true } }
            """);

        Assert.Equal(0, CliTestHelper.RunCli("-p .", dir.Path).ExitCode);
        Assert.Contains("up to date", CliTestHelper.RunCli("-p .", dir.Path).StandardOutput);
        dir.CreateFile("src/new.ts", "export const added: number = 2;");
        var afterNewRoot = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(0, afterNewRoot.ExitCode);
        Assert.DoesNotContain("up to date", afterNewRoot.StandardOutput);
        Assert.Contains("checked 2 root file(s)", afterNewRoot.StandardOutput);
    }

    [Fact]
    public void IncrementalProjectInvalidatesWhenCliCheckingOptionsChange()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", "const value: number = null;");
        dir.CreateFile("tsconfig.json", """
            { "files": ["main.ts"], "compilerOptions": { "incremental": true } }
            """);

        var loose = CliTestHelper.RunCli("--strictNullChecks=false -p .", dir.Path);
        var strict = CliTestHelper.RunCli("--strictNullChecks=true -p .", dir.Path);

        Assert.Equal(0, loose.ExitCode);
        Assert.Equal(1, strict.ExitCode);
        Assert.DoesNotContain("up to date", strict.StandardOutput);
        Assert.Contains("not assignable", strict.StandardOutput);
    }

    [Fact]
    public void IncrementalProjectEmitsDeclarationsAfterCachedNoEmitCheck()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", "export const value: number = 1;");
        dir.CreateFile("tsconfig.json", """
            { "files": ["main.ts"], "compilerOptions": { "incremental": true, "declaration": true } }
            """);

        Assert.Equal(0, CliTestHelper.RunCli("--noEmit -p .", dir.Path).ExitCode);
        Assert.Contains("up to date", CliTestHelper.RunCli("--noEmit -p .", dir.Path).StandardOutput);
        Assert.False(File.Exists(dir.GetPath("main.d.ts")));

        var emit = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(0, emit.ExitCode);
        Assert.Contains("emitted 1 declaration file", emit.StandardOutput);
        Assert.True(File.Exists(dir.GetPath("main.d.ts")));
        // Restating a configured option doesn't change the effective build.
        Assert.Contains("up to date", CliTestHelper.RunCli("--declaration -p .", dir.Path).StandardOutput);
    }

    [Fact]
    public void IncrementalProjectInvalidatesWhenJsxModeChanges()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.tsx", "const view = <div />;");
        dir.CreateFile("tsconfig.json", """
            { "files": ["main.tsx"], "compilerOptions": { "incremental": true } }
            """);

        Assert.Equal(0, CliTestHelper.RunCli("--jsx react-jsx -p .", dir.Path).ExitCode);
        Assert.Contains("up to date", CliTestHelper.RunCli("--jsx react-jsx -p .", dir.Path).StandardOutput);
        var disabled = CliTestHelper.RunCli("--jsx none -p .", dir.Path);

        Assert.Equal(1, disabled.ExitCode);
        Assert.Contains("Cannot use JSX", disabled.StandardOutput);
    }

    [Theory]
    [InlineData("--typeRoots b,a", "not assignable")]
    [InlineData("--typeRoots a,b --types=", "Undefined variable 'projectName'")]
    public void IncrementalProjectInvalidatesWhenTypeDiscoveryChanges(string options, string diagnostic)
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("a/custom/index.d.ts", "declare const projectName: string;");
        dir.CreateFile("b/custom/index.d.ts", "declare const projectName: number;");
        dir.CreateFile("main.ts", "const value: string = projectName;");
        dir.CreateFile("tsconfig.json", """
            { "files": ["main.ts"], "compilerOptions": { "incremental": true } }
            """);

        Assert.Equal(0, CliTestHelper.RunCli("--typeRoots a,b -p .", dir.Path).ExitCode);
        var changed = CliTestHelper.RunCli($"{options} -p .", dir.Path);

        Assert.Equal(1, changed.ExitCode);
        Assert.Contains(diagnostic, changed.StandardOutput);
    }

    [Theory]
    [InlineData("-p .")]
    [InlineData("--noEmit main.ts")]
    public void CliTypeRootsLoadsOnlyTheMatchingTypesVersionsEntry(string target)
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("tsconfig.json", """{ "files": ["main.ts"] }""");
        dir.CreateFile("main.ts", "const version: number = packageVersion;");
        dir.CreateFile("types/example/package.json", """
            {
              "types": "index.d.ts",
              "typesVersions": { ">=7.1.2 <7.1.3": { "*": ["versioned/*"] } }
            }
            """);
        dir.CreateFile("types/example/index.d.ts", """/// <reference path="missing.d.ts" />""");
        dir.CreateFile("types/example/versioned/index.d.ts", "declare const packageVersion: number;");

        var result = CliTestHelper.RunCli($"--typeRoots types {target}", dir.Path);

        Assert.Equal(0, result.ExitCode);
    }

    [Theory]
    [InlineData("-p .")]
    [InlineData("--noEmit main.ts")]
    public void EmptyCliTypesOverridesConfiguredDeclarations(string target)
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("types/custom/index.d.ts", "declare const projectName: string;");
        dir.CreateFile("main.ts", "const value: string = projectName;");
        dir.CreateFile("tsconfig.json", """
            { "files": ["main.ts"], "compilerOptions": { "typeRoots": ["types"], "types": ["custom"] } }
            """);

        Assert.Equal(0, CliTestHelper.RunCli(target, dir.Path).ExitCode);
        var result = CliTestHelper.RunCli($"--types= {target}", dir.Path);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("Undefined variable 'projectName'", result.StandardOutput);
    }

    [Theory]
    [InlineData("-p .")]
    [InlineData("main.ts")]
    public void ExplicitFalseOverridesProjectStrictNullChecksForBothEntryPoints(string target)
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", "const value: number = null;");
        dir.CreateFile("tsconfig.json", """
            { "files": ["main.ts"], "compilerOptions": { "strictNullChecks": true } }
            """);

        var result = CliTestHelper.RunCli($"--strictNullChecks=false --noEmit {target}", dir.Path);

        Assert.Equal(0, result.ExitCode);
    }
}
