using Xunit;

namespace SharpTS.Tests.IntegrationTests;

public sealed class TypeScriptLibraryCliTests
{
    [Theory]
    [InlineData("es7", "const includes: boolean = [1, 2].includes(1);")]
    [InlineData("es2026", "const total: number = Math.sumPrecise([1, 2]);")]
    [InlineData("es2026,dom", "document.title = Uint8Array.fromHex('ab').toHex();")]
    [InlineData("es2026,webworker", "const ctx: WorkerGlobalScope = self; importScripts('file.js');")]
    [InlineData("es2026.full", "document.title = Uint8Array.fromHex('ab').toHex(); importScripts('file.js');")]
    [InlineData("esnext", "const now: Temporal.Instant = Temporal.Now.instant(); const total: number = Math.sumPrecise([1]);")]
    [InlineData("es2025,esnext.array,esnext.collection,esnext.error,esnext.typedarrays", """
        const items: Promise<number[]> = Array.fromAsync([1]);
        const values = new Map<string, number>();
        const value: number = values.getOrInsert("key", 1);
        const bytes = Uint8Array.fromHex('ff');
        const check = Error.isError(1);
        """)]
    public void ExplicitLibrariesResolveWithoutInstalledTypeScript(string libraries, string source)
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", source);

        var result = CliTestHelper.RunCli($"--no-tsconfig --noEmit --lib {libraries} main.ts", dir.Path);

        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
    }

    [Fact]
    public void EsNextIteratorAliasesCanRunWithLoadedDeclarations()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", """
            console.log(Iterator.concat([1], [2]).toArray().join(","));
            const I = Iterator;
            const concat = I.concat;
            const items: (string | number)[] = concat(I.from([1]), ["text"]).toArray();
            console.log(items.join(","));
            """);

        var result = CliTestHelper.RunCli("--no-tsconfig --lib esnext,dom main.ts", dir.Path);
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        Assert.Equal("1,2\n1,text", result.StandardOutput.Trim());
    }

    [Fact]
    public void ProjectLibSelectsEs2026AndChecksItsSignatures()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("tsconfig.json", """
            { "files": ["main.ts"], "compilerOptions": { "lib": ["es2026"] } }
            """);
        dir.CreateFile("main.ts", "const sum: number = Math.sumPrecise([1, 2]);");

        var valid = CliTestHelper.RunCli("-p .", dir.Path);
        Assert.True(valid.ExitCode == 0, valid.StandardOutput + valid.StandardError);

        dir.CreateFile("main.ts", "const sum: string = Math.sumPrecise([1, 2]);");
        var invalid = CliTestHelper.RunCli("-p .", dir.Path);
        Assert.Equal(1, invalid.ExitCode);
        Assert.Contains("Type 'number' is not assignable to type 'string'", invalid.StandardOutput + invalid.StandardError);
    }

    [Theory]
    [InlineData("", "Math.sumPrecise([1]);", "sumPrecise")]
    [InlineData("--lib es5", "Uint8Array.fromHex('ff');", "fromHex")]
    [InlineData("--lib es6", "document.title = 'page';", "document")]
    [InlineData("--lib es2025", "Math.sumPrecise([1]);", "sumPrecise")]
    [InlineData("--lib es2026", "document.title = 'page';", "document")]
    [InlineData("--noLib", "document.title = 'page';", "document")]
    public void UnselectedDeclarationsStayUnavailable(string options, string source, string name)
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", source);

        var result = CliTestHelper.RunCli($"--no-tsconfig --noEmit {options} main.ts", dir.Path);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"'{name}'", result.StandardOutput + result.StandardError);
    }

    [Fact]
    public void CustomLibraryFallbackComplementsEmbeddedEs2026()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("node_modules/typescript/lib/lib.custom.d.ts", "declare const sample: number;");
        dir.CreateFile("main.ts", "const sum: number = Math.sumPrecise([sample]);");

        var result = CliTestHelper.RunCli("--no-tsconfig --noEmit --lib es2026,custom main.ts", dir.Path);

        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
    }

    [Fact]
    public void Es2026IsALibraryAndTargetSelectsDotNetOutput()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", "const sum: number = Math.sumPrecise([1, 2]);");

        var build = CliTestHelper.RunCli(
            "--no-tsconfig --lib es2026 --compile main.ts --target dll -o sample.dll --verify", dir.Path);
        Assert.True(build.ExitCode == 0, build.StandardOutput + build.StandardError);
        Assert.True(File.Exists(dir.GetPath("sample.dll")));

        var invalid = CliTestHelper.RunCli("--no-tsconfig --compile main.ts --target es2026", dir.Path);
        Assert.Equal(64, invalid.ExitCode);
        Assert.Contains("Invalid target 'es2026'", invalid.StandardOutput + invalid.StandardError);
    }
}
