using Xunit;

namespace SharpTS.Tests.IntegrationTests;

public sealed class ImportAttributeRuntimeTests
{
    [Fact]
    public void TypeOnlyRequestsNeedNoRuntimeLoader()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("tsconfig.json", """{ "files": ["assets.d.ts", "main.ts"] }""");
        dir.CreateFile("assets.d.ts", """
            declare module "*" with { type: "text" } { export type Text = string; }
            """);
        dir.CreateFile("main.ts", """
            import type { Text } from "./asset" with { type: "text" };
            import { type Text as T } from "./asset" with { type: "text" };
            export { type Text } from "./asset" with { type: "text" };
            const value: Text = "ready";
            const result: T = value;
            console.log(result);
            """);
        var run = CliTestHelper.RunCli("main.ts", dir.Path);
        Assert.True(run.ExitCode == 0, run.StandardOutput + run.StandardError);
        Assert.Equal("ready", run.StandardOutput.Trim());
        var compile = CliTestHelper.RunCli("--compile main.ts --verify -o app.dll", dir.Path);
        Assert.True(compile.ExitCode == 0, compile.StandardOutput + compile.StandardError);
    }

    [Theory]
    [InlineData("import text from './asset' with { type: 'text' }; console.log(text);")]
    [InlineData("export { default as text } from './asset' with { type: 'text' };")]
    [InlineData("import './asset' with { type: 'text' };")]
    [InlineData("import {} from './asset' with { type: 'text' };")]
    [InlineData("export {} from './asset' with { type: 'text' };")]
    public void AmbientDeclarationsAllowCheckingButDoNotCreateLoaders(string request)
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("tsconfig.json", """
            { "compilerOptions": { "lib": ["es2026", "dom"] }, "files": ["assets.d.ts", "main.ts"] }
            """);
        dir.CreateFile("assets.d.ts", """
            declare module "*" with { type: "text" } {
                const text: string;
                export default text;
            }
            """);
        dir.CreateFile("main.ts", "console.log('unexpected execution');\n" + request);
        var check = CliTestHelper.RunCli("--noEmit main.ts", dir.Path);
        Assert.True(check.ExitCode == 0, check.StandardOutput + check.StandardError);
        foreach (string command in new[] { "main.ts", "--compile main.ts -o app.dll" })
        {
            var result = CliTestHelper.RunCli(command, dir.Path);
            var output = result.StandardOutput + result.StandardError;
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("Loading './asset' with import attributes is not supported at runtime", output);
            Assert.DoesNotContain("unexpected execution", output);
            Assert.False(File.Exists(dir.GetPath("app.dll")));
        }
    }
}
