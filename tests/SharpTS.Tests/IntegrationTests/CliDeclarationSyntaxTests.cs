using System.Diagnostics;
using SharpTS.Testing;
using Xunit;

namespace SharpTS.Tests.IntegrationTests;

/// <summary>Declaration files of a project that no module imports are loaded in both modes.</summary>
public class CliDeclarationSyntaxTests
{
    private const string TsConfig = """
        { "compilerOptions": { "types": [], "target": "ES2022", "strict": true }, "include": ["*.ts"] }
        """;

    public static TheoryData<string, string> Projects => new()
    {
        { "declare const endRuleId = -1;", "console.log(42);" },
        {
            """
            export {};
            declare global {
                const limit = 10;
                namespace Names { const first = "a"; }
            }
            """,
            "function use(ten: typeof limit, first: typeof Names.first) {} use(10, 'a'); console.log(42);"
        },
        { "export declare enum Kind { First = 1 } export declare const first = Kind.First;", "console.log(42);" },
        { "export declare const first = Kind.First; export declare enum Kind { First = 1 }", "console.log(42);" },
        {
            """
            interface Source { message: string; }
            export {};
            declare global { namespace Helpers { export type { Source as Failure }; } }
            """,
            "const failure: Helpers.Failure = { message: 'x' }; console.log(failure.message === 'x' ? 42 : 0);"
        },
    };

    [Theory]
    [MemberData(nameof(Projects))]
    public void LoadsTheDeclarationFileInBothModes(string ambient, string main)
    {
        using var dir = CreateProject(ambient, main);

        var interpreted = CliTestHelper.RunCli("main.ts", dir.Path);
        Assert.Equal((0, "42\n"), (interpreted.ExitCode, interpreted.StandardOutput));

        var compiled = CliTestHelper.RunCli("--compile main.ts -o main.dll", dir.Path);
        Assert.True(compiled.ExitCode == 0, compiled.StandardOutput);
        var run = TestProcess.Run(new ProcessStartInfo("dotnet", "main.dll")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = dir.Path
        }, CliTestHelper.DefaultTimeout);
        Assert.Equal("42\n", CliTestHelper.NormalizeOutput(run.StandardOutput));
    }

    [Theory]
    [InlineData("declare let id = 1;", "Initializers are not allowed in ambient contexts.")]
    [InlineData("export const id: number = 1;", "Initializers are not allowed in ambient contexts.")]
    [InlineData("declare const id = 1 + 1;", "must be a string or numeric literal or literal enum reference.")]
    [InlineData("declare const box: { value: number }; declare const id = box.value;",
        "must be a string or numeric literal or literal enum reference.")]
    [InlineData("declare module \"ids\" { const id = 1 + 1; }",
        "must be a string or numeric literal or literal enum reference.")]
    [InlineData("export {}; declare global { namespace Ids { const id = 1 + 1; } }",
        "must be a string or numeric literal or literal enum reference.")]
    public void ReportsAWrongInitializerInADeclarationFile(string ambient, string message)
    {
        using var dir = CreateProject(ambient, "console.log(42);");

        var result = CliTestHelper.RunCli("main.ts", dir.Path);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains(message, result.StandardOutput);
    }

    [Theory]
    [InlineData("export {}; declare global { const limit = 10; }", "const wrong: string = limit;")]
    [InlineData("""
        interface Source { message: string; }
        export {};
        declare global { namespace Helpers { export type { Source as Failure }; } }
        """, "const wrong: Helpers.Failure = { message: 1 };")]
    public void TheDeclaredTypeIsChecked(string ambient, string main)
    {
        using var dir = CreateProject(ambient, main);

        var result = CliTestHelper.RunCli("main.ts", dir.Path);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("main.ts", result.StandardOutput);
        Assert.Contains("not assignable", result.StandardOutput);
    }

    private static TempTestDirectory CreateProject(string ambient, string main)
    {
        var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("tsconfig.json", TsConfig);
        dir.CreateFile("ambient.d.ts", ambient);
        dir.CreateFile("main.ts", main);
        return dir;
    }
}
