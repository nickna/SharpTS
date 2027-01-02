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
        export interface Limited<T extends number> { value: T; }
        export declare class Cell<T extends number> { value: T; }
        """;

    private static readonly Dictionary<string, string> AmbientUse = new()
    {
        ["types.d.ts"] = Types,
        ["ambient.d.ts"] = """
            export declare const utils: { calc: (opt?: import('./types').Options) => string; };
            export declare function takeHolder(holder: GlobalHolder): void;
            export declare const held: GlobalHolder['options'];
            """,
        ["global.d.ts"] = """
            interface EarlyOuter { holder: GlobalHolder; }
            type GlobalOptions = import('./types').Options;
            interface GlobalHolder { options: import('./types').Options; }
            interface GlobalHolder { [key: string]: unknown; count: number; }
            interface GlobalOuter { holder: GlobalHolder; }
            interface GlobalDerived extends GlobalHolder { size: number; }
            interface GlobalBox<T> { value: T; options: import('./types').Options; }
            interface GlobalBoxes { box: GlobalBox<number>; }
            declare const globalUtils: { calc: (opt?: import('./types').Options) => string; };
            declare function globalCalc(opt: import('./types').Options): string;
            """,
        ["relay.d.ts"] = "import { held } from './ambient'; export declare const relayed: typeof held;",
        ["holder.d.ts"] = "interface AliasHolder { options: GlobalOptions; }",
        ["assigned.d.ts"] = "declare class Assigned { a: number; } export = Assigned;",
        ["merged.d.ts"] = """
            declare class Merged { a: number; }
            declare namespace Merged { interface Deep { depth: number; } }
            export = Merged;
            """,
    };

    [Fact]
    public void LoadsADeclarationFileWithAnImportTypeInBothModes() =>
        AssertPrints("42\n", "console.log(42);", AmbientUse);

    [Fact]
    public void AcceptsARightUseOfAGlobalDeclarationFile() =>
        AssertPrints("42\n",
            "const a: GlobalOptions = { color: 'x' }; const b: GlobalHolder = { options: a, count: 1, more: true }; " +
            "const c: GlobalOuter = { holder: { options: a, count: 1, more: true } }; const d: EarlyOuter = c; " +
            "const e: GlobalDerived = { options: a, count: 1, size: 2, more: true }; " +
            "const g: GlobalBoxes = { box: { value: 1, options: a } }; " +
            "import type { takeHolder } from './ambient'; " +
            "const f = (take: typeof takeHolder) => { globalUtils.calc(a); globalCalc(b.options); take({ options: a, count: 1, more: true }); }; " +
            "console.log(typeof f === 'function' ? 42 : 0);",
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
    [InlineData("function f(kind?: import('./types').Kind.First) {} f(); const value = 1;")]
    [InlineData("type Unused = unknown extends import('./types').Limited<infer U extends number> ? U : never; const value = 1;")]
    [InlineData("type Value<T> = T extends import('./types').Limited<infer U extends number> ? U : never; const value: Value<import('./types').Limited<5>> = 5;")]
    [InlineData("type Value<T> = T extends import('./types').Cell<infer U extends number> ? U : never; const value: Value<import('./types').Cell<5>> = 5;")]
    [InlineData("function f(whole?: import('./assigned')) {} f(); const value = 1;")]
    [InlineData("function f(whole?: import('./merged')) {} f(); const value: import('./merged').Deep = { depth: 1 };")]
    public void ResolvesAnImportTypeInBothModes(string source) =>
        AssertPrints("42\n", source + " console.log(value ? 42 : 0);", AmbientUse);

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
    [InlineData("const value: import('./types').Kind.Missing = 1;", "has no exported member 'Missing'")]
    [InlineData("const value: import('./types').Kind.First = 'x';", "not assignable")]
    [InlineData("const value: import('./assigned').Nope = 1;", "has no exported member 'Nope'")]
    [InlineData("const value: import('./merged').Nope = 1;", "has no exported member 'Nope'")]
    [InlineData("const value: GlobalOuter = { holder: { options: { color: 1 }, count: 1 } };", "not assignable")]
    [InlineData("const value: EarlyOuter = { holder: { options: { color: 1 }, count: 1 } };", "not assignable")]
    [InlineData("const value: GlobalDerived = { options: { color: 1 }, count: 1, size: 1 };", "not assignable")]
    [InlineData("const value: GlobalBoxes = { box: { value: 1, options: { color: 1 } } };", "not assignable")]
    [InlineData("import { takeHolder } from './ambient'; takeHolder({ options: { color: 1 }, count: 1 });", "Argument 1 expected type")]
    [InlineData("import type { held } from './ambient'; const value: typeof held = { color: 1 };", "not assignable")]
    [InlineData("import type { relayed } from './relay'; const value: typeof relayed = { color: 1 };", "not assignable")]
    [InlineData("const value: import('./missing').Options = 1;", "Cannot find module './missing'")]
    [InlineData("const value: import('./types') = 1;", "does not refer to a type")]
    [InlineData("const value: import('./types').Box<Unknown> = {} as any;", "Cannot find name 'Unknown'")]
    [InlineData("type Value<T> = T extends import('./types').Limited<infer U extends number> ? U : never; const value: Value<import('./types').Limited<5>> = 6;", "not assignable")]
    [InlineData("type Value<T> = T extends import('./types').Cell<infer U extends number> ? U : never; const value: Value<import('./types').Cell<5>> = 6;", "not assignable")]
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
    public void ADynamicImportRunsAModuleThatATypeNamesToo() =>
        AssertPrints("tool ran\nx 1\n",
            "const value: import('./tool').Options = { color: 'x' }; const later = import('./tool'); " +
            "later.then(tool => console.log(value.color, tool.count));",
            new() { ["tool.ts"] = "console.log('tool ran'); export interface Options { color: string; } export const count = 1;" });

    [Fact]
    public void AModuleNamedOnlyInATypeDoesNotRunInAWorker() =>
        AssertPrints("x\n",
            "import { Worker } from 'worker_threads'; const worker = new Worker(__dirname + '/worker.ts'); " +
            "worker.on('message', (value: string) => console.log(value));",
            new()
            {
                ["worker.ts"] = "import { parentPort } from 'worker_threads'; " +
                    "const value: import('./tool').Options = { color: 'x' }; parentPort!.postMessage(value.color);",
                ["tool.ts"] = "console.log('tool ran'); export interface Options { color: string; }",
            });

    [Theory]
    [InlineData("1", "not assignable")]
    [InlineData("'x'", "done")]
    public void AWorkerWithoutImportsChecksAnImportType(string color, string expected)
    {
        using var dir = CreateProject(
            "import { Worker } from 'worker_threads'; const worker = new Worker(__dirname + '/worker.ts'); " +
            "worker.on('error', (error: any) => console.log(error.message)); worker.on('message', (value: string) => console.log(value));",
            new()
            {
                ["worker.ts"] = $"const value: import('./types').Options = {{ color: {color} }}; postMessage('done');",
                ["types.ts"] = "export interface Options { color: string; }",
            });

        // A compiled program runs every worker as a module.
        Assert.Contains(expected, CliTestHelper.RunCli("main.ts", dir.Path).StandardOutput);
    }

    [Fact]
    public void AWorkerWithAnImportTypeStillCallsMain()
    {
        using var dir = CreateProject(
            "import { Worker } from 'worker_threads'; const worker = new Worker(__dirname + '/worker.ts'); " +
            "worker.on('message', (value: string) => console.log(value));",
            new()
            {
                ["worker.ts"] = "type Options = import('./types').Options; function main() { postMessage('done'); }",
                ["types.ts"] = "export interface Options { color: string; }",
            });

        Assert.Equal("done\n", CliTestHelper.RunCli("main.ts", dir.Path).StandardOutput);
    }

    [Fact]
    public void AWorkerRunsAScriptThatItReferences() =>
        AssertPrints("helper ran\ndone\n",
            "import { Worker } from 'worker_threads'; const worker = new Worker(__dirname + '/worker.ts'); " +
            "worker.on('message', (value: string) => console.log(value));",
            new()
            {
                ["worker.ts"] = "/// <reference path=\"./helper.ts\" />\n" +
                    "import { parentPort } from 'worker_threads'; parentPort!.postMessage('done');",
                ["helper.ts"] = "console.log('helper ran');",
            });

    [Theory]
    [InlineData("const value: import('dual', { with: { 'resolution-mode': 'require' } }).Value = 'x';", null)]
    [InlineData("const value: import('dual', { with: { 'resolution-mode': 'import' } }).Value = 1;", null)]
    [InlineData("import type { Value } from 'dual' with { 'resolution-mode': 'require' }; const value: Value = 'x';", null)]
    [InlineData("const value: import('dual', { with: { 'resolution-mode': 'require' } }).Value = 1;", "not assignable")]
    [InlineData("const value: import('dual', { with: { 'resolution-mode': 'import' } }).Value = 'x';", "not assignable")]
    public void ResolutionModeSelectsTheDeclarationsOfAPackage(string source, string? message)
    {
        using var dir = CreateProject(source + " console.log(value ? 42 : 0);", new()
        {
            ["tsconfig.json"] = TsConfig.Replace("\"types\"", "\"module\": \"nodenext\", \"types\""),
            ["node_modules/dual/package.json"] = """
                { "name": "dual", "exports": { "import": { "types": "./esm.d.mts" }, "require": { "types": "./cjs.d.cts" } } }
                """,
            ["node_modules/dual/esm.d.mts"] = "export type Value = number;",
            ["node_modules/dual/cjs.d.cts"] = "export type Value = string;",
        });

        var result = CliTestHelper.RunCli("main.ts", dir.Path);

        Assert.Contains(message ?? "42", result.StandardOutput);
        Assert.Equal(message is null ? 0 : 1, result.ExitCode);
    }

    [Fact]
    public void TheSameImportTypeOfTwoFilesIsResolvedInEachFolder() =>
        AssertPrints("1 x\n",
            "import { first } from './a/use'; import { second } from './b/use'; console.log(first, second);",
            new()
            {
                ["a/types.d.ts"] = "export type Value = number;",
                ["a/use.ts"] = "type Local = import('./types').Value; type Wrapped = Local; const own: Local = 1; export const first: Wrapped = own;",
                ["b/types.d.ts"] = "export type Value = string;",
                ["b/use.ts"] = "type Local = import('./types').Value; type Wrapped = Local; const own: Local = 'x'; export const second: Wrapped = own;",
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
