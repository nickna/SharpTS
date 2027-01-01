using System.Diagnostics;
using SharpTS.Testing;
using Xunit;

namespace SharpTS.Tests.IntegrationTests;

/// <summary><c>import("./types").Options</c> in a type loads the other module for its types only.</summary>
public class CliImportTypeTests
{
    private const string TsConfig = """
        { "compilerOptions": { "types": [], "target": "ES2022", "strict": true }, "include": ["*.ts"] }
        """;

    private const string Types = """
        export interface Options { color: string; }
        export interface Box<T> { value: T; }
        export declare class Pen { color: string; }
        export declare enum Kind { First = 1 }
        export declare namespace Inner { interface Deep { depth: number; } }
        export default class Main { main: boolean; }
        """;

    private static readonly Dictionary<string, string> AmbientUse = new()
    {
        ["types.d.ts"] = Types,
        ["ambient.d.ts"] = "export declare const utils: { calc: (opt?: import('./types').Options) => string; };",
        ["global.d.ts"] = """
            type GlobalOptions = import('./types').Options;
            interface GlobalHolder { options: import('./types').Options; }
            interface GlobalHolder { [key: string]: unknown; count: number; }
            declare const globalUtils: { calc: (opt?: import('./types').Options) => string; };
            declare function globalCalc(opt: import('./types').Options): string;
            """,
        ["holder.d.ts"] = "interface AliasHolder { options: GlobalOptions; }",
    };

    [Fact]
    public void LoadsADeclarationFileWithAnImportTypeInBothModes() =>
        AssertPrints("42\n", "console.log(42);", AmbientUse);

    [Fact]
    public void AcceptsARightUseOfAGlobalDeclarationFile() =>
        AssertPrints("42\n",
            "const a: GlobalOptions = { color: 'x' }; const b: GlobalHolder = { options: a, count: 1, more: true }; " +
            "const f = () => { globalUtils.calc(a); globalCalc(b.options); }; console.log(typeof f === 'function' ? 42 : 0);",
            AmbientUse);

    [Theory]
    [InlineData("const value: import('./types').Options = { color: 'x' };")]
    [InlineData("const value: import('./types').Box<number>[] = [{ value: 1 }];")]
    [InlineData("const value: Array<import('./types').Options> = [{ color: 'x' }];")]
    [InlineData("const value: import('./types').Inner.Deep | null = { depth: 1 };")]
    [InlineData("const value: import('./types').default = { main: true };")]
    [InlineData("const value: import('./types').Options['color'] = 'x';")]
    [InlineData("const value: import('./types', { with: { 'resolution-mode': 'import' } }).Options = { color: 'x' };")]
    [InlineData("type Local = import('./types').Options; const value: Local = { color: 'x' };")]
    [InlineData("function f(pen: import('./types').Pen | undefined, kind?: import('./types').Kind) {} f(undefined); const value = 1;")]
    public void ResolvesAnImportTypeInBothModes(string source) =>
        AssertPrints("42\n", source + " console.log(value ? 42 : 0);", new() { ["types.d.ts"] = Types });

    [Theory]
    [InlineData("import { utils } from './ambient'; utils.calc({ color: 1 });", "Argument 1 expected type")]
    [InlineData("const value: import('./types').Options = { color: 1 };", "not assignable")]
    [InlineData("const value: import('./types').Box<number> = { value: 'x' };", "not assignable")]
    [InlineData("const value: import('./types').Inner.Deep = { depth: 'x' };", "not assignable")]
    [InlineData("type Local = import('./types').Options; const value: Local = { color: 1 };", "not assignable")]
    [InlineData("type Local = import('./types').Options; export const value: Local = { color: 1 };", "not assignable")]
    [InlineData("type Local = import('./types').Options; type Pair = [Local, Local]; const value: Pair = [{ color: 'x' }, { color: 1 }];", "not assignable")]
    [InlineData("const value: GlobalOptions = { color: 1 };", "not assignable")]
    [InlineData("const value: GlobalHolder = { options: { color: 1 }, count: 1 };", "not assignable")]
    [InlineData("const value: GlobalHolder = { options: { color: 'x' }, count: 'x' };", "not assignable")]
    [InlineData("const value: AliasHolder = { options: { color: 1 } };", "not assignable")]
    [InlineData("interface Local { options: import('./types').Options; } const value: Local = { options: { color: 1 } };", "not assignable")]
    [InlineData("globalUtils.calc({ color: 1 });", "Argument 1 expected type")]
    [InlineData("const value: import('./types').Missing = 1;", "has no exported member 'Missing'")]
    [InlineData("type Local = import('./types').Missing;", "has no exported member 'Missing'")]
    [InlineData("const value: import('./missing').Options = 1;", "Cannot find module './missing'")]
    [InlineData("const value: import('./types') = 1;", "does not refer to a type")]
    public void ChecksAnImportType(string source, string message)
    {
        using var dir = CreateProject(source, AmbientUse);

        var result = CliTestHelper.RunCli("main.ts", dir.Path);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("main.ts", result.StandardOutput);
        Assert.Contains(message, result.StandardOutput);
    }

    [Fact]
    public void AModuleNamedOnlyInATypeDoesNotRun() =>
        AssertPrints("42\n",
            "const value: import('./tool').Options = { color: 'x' }; console.log(42);",
            new() { ["tool.ts"] = "console.log('tool ran'); export interface Options { color: string; }" });

    [Fact]
    public void TheSameImportTypeOfTwoFilesIsResolvedInEachFolder() =>
        AssertPrints("1 x\n",
            "import { first } from './a/use'; import { second } from './b/use'; console.log(first, second);",
            new()
            {
                ["a/types.d.ts"] = "export type Value = number;",
                ["a/use.ts"] = "type Local = import('./types').Value; export const first: Local = 1;",
                ["b/types.d.ts"] = "export type Value = string;",
                ["b/use.ts"] = "type Local = import('./types').Value; export const second: Local = 'x';",
            });

    private static void AssertPrints(string expected, string main, Dictionary<string, string> files)
    {
        using var dir = CreateProject(main, files);

        var interpreted = CliTestHelper.RunCli("main.ts", dir.Path);
        Assert.Equal((0, expected), (interpreted.ExitCode, interpreted.StandardOutput));

        var compiled = CliTestHelper.RunCli("--compile main.ts -o main.dll", dir.Path);
        Assert.True(compiled.ExitCode == 0, compiled.StandardOutput);
        var run = TestProcess.Run(new ProcessStartInfo("dotnet", "main.dll")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = dir.Path
        }, CliTestHelper.DefaultTimeout);
        Assert.Equal((0, expected), (run.ExitCode, CliTestHelper.NormalizeOutput(run.StandardOutput)));
    }

    private static TempTestDirectory CreateProject(string main, Dictionary<string, string> files)
    {
        var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("tsconfig.json", TsConfig);
        foreach (var (name, text) in files) dir.CreateFile(name, text);
        dir.CreateFile("main.ts", main);
        return dir;
    }
}
