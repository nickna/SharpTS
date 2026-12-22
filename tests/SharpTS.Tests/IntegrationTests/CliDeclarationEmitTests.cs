using Xunit;

namespace SharpTS.Tests.IntegrationTests;

public class CliDeclarationEmitTests
{
    [Fact]
    public void DeclarationEmitKeepsSourceNamesResemblingDestructuringTemporaries()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("library.ts", """
            export let _dest0: number = 7;
            export var _destination: string = "home";
            const [a, b] = [1, 2];
            """);

        var result = CliTestHelper.RunCli(
            "--no-tsconfig --compile library.ts --emitDeclarationOnly --declarationDir types", dir.Path);

        Assert.Equal(0, result.ExitCode);
        var declaration = File.ReadAllText(dir.GetPath("types/library.d.ts"));
        Assert.Contains("export declare let _dest0: number;", declaration);
        Assert.Contains("export declare var _destination: string;", declaration);
        Assert.DoesNotContain("<dest:", declaration);
    }

    [Fact]
    public void DeclarationEmitPreservesExportedDeclaratorsAndNestedDestructuringBindings()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("library.ts", """
            export let _dest0 = 1, other = 2;
            export const [first, , second] = [3, 4, 5];
            export const { nested: { ["value"]: _dest1 } } = { nested: { value: "ok" } };
            export declare var extA: string, extB: number;
            """);

        var result = CliTestHelper.RunCli(
            "--no-tsconfig --compile library.ts --emitDeclarationOnly --declarationDir types", dir.Path);

        Assert.Equal(0, result.ExitCode);
        var declaration = File.ReadAllText(dir.GetPath("types/library.d.ts"));
        Assert.Contains("export declare let _dest0: number;", declaration);
        Assert.Contains("export declare let other: number;", declaration);
        Assert.Contains("export declare const first: number;", declaration);
        Assert.Contains("export declare const second: number;", declaration);
        Assert.Contains("export declare const _dest1:", declaration);
        Assert.Contains("export declare var extA: string;", declaration);
        Assert.Contains("export declare var extB: number;", declaration);
        Assert.DoesNotContain("<dest:", declaration);

        dir.CreateFile("consumer.ts", """
            import { _dest0, other, first, second, _dest1 } from "./types/library";
            const sum: number = _dest0 + other + first + second;
            const text: string = _dest1;
            """);
        var roundTrip = CliTestHelper.RunCli("--no-tsconfig --noLib --strict --noEmit consumer.ts", dir.Path);
        Assert.Equal(0, roundTrip.ExitCode);
    }

    [Fact]
    public void DeclarationEmitUsesCheckedTypesForLocalAndRenamedExports()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("library.ts", """
            let a = 1, b = 2, exact: 42 = 42;
            let single = 4;
            const k = 3, tag = "ok";
            export { a, b as renamed, exact, single, k, tag };
            """);

        var result = CliTestHelper.RunCli(
            "--no-tsconfig --compile library.ts --emitDeclarationOnly --declarationDir types", dir.Path);

        Assert.Equal(0, result.ExitCode);
        var declaration = File.ReadAllText(dir.GetPath("types/library.d.ts"));
        Assert.Contains("declare let a: number;", declaration);
        Assert.Contains("declare let b: number;", declaration);
        Assert.Contains("declare let single: number;", declaration);
        Assert.Contains("declare let exact: 42;", declaration);
        Assert.Contains("declare const k: 3;", declaration);
        Assert.Contains("declare const tag: \"ok\";", declaration);
        Assert.Contains("export { a, b as renamed, exact, single, k, tag };", declaration);
    }

    [Fact]
    public void DeclarationEmitKeepsNamespaceVariablesPrivateAndPreservesAmbientAndExportedBindings()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("library.ts", """
            export namespace Values {
                const [hidden, needed] = [3, 4];
                let secret = 4, otherSecret = 5;
                export const [shown] = [6];
                export let a = 1, b = 2;
                export function read(): typeof needed { return needed; }
            }
            export declare namespace Ambient {
                const first: number, second: string;
            }
            export namespace Aliases {
                let local = 7, hiddenAlias = 8;
                export { local as visible };
            }
            """);

        var result = CliTestHelper.RunCli(
            "--no-tsconfig --compile library.ts --emitDeclarationOnly --declarationDir types", dir.Path);

        Assert.Equal(0, result.ExitCode);
        var declaration = File.ReadAllText(dir.GetPath("types/library.d.ts"));
        Assert.Contains("export const shown: number;", declaration);
        Assert.Contains("export let a: number;", declaration);
        Assert.Contains("export let b: number;", declaration);
        Assert.Contains("export function read(): typeof needed;", declaration);
        Assert.Contains("const needed: number;", declaration);
        Assert.Contains("export {};", declaration);
        Assert.Contains("const first: number;", declaration);
        Assert.Contains("const second: string;", declaration);
        Assert.Contains("let local: number;", declaration);
        Assert.Contains("export { local as visible };", declaration);

        dir.CreateFile("consumer.ts", """
            import { Values, Ambient, Aliases } from "./types/library";
            const sum: number = Values.shown + Ambient.first + Values.read() + Aliases.visible;
            Values.a = 4;
            """);
        Assert.Equal(0, CliTestHelper.RunCli("--no-tsconfig --noLib --strict --noEmit consumer.ts", dir.Path).ExitCode);
        dir.CreateFile("invalid.ts", """
            import { Values } from "./types/library";
            const value = Values.hidden;
            """);
        var invalid = CliTestHelper.RunCli("--no-tsconfig --noLib --strict --noEmit invalid.ts", dir.Path);
        Assert.NotEqual(0, invalid.ExitCode);
        Assert.Contains("Property 'hidden' does not exist", invalid.StandardError + invalid.StandardOutput);
    }

    [Fact]
    public void CompileEmitDeclarationOnlyWritesDtsWithoutAssembly()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/library.ts", """
            export interface Box<T> {
              value: T;
              map<U>(fn: (value: T) => U): Box<U>;
            }

            export class Service {
              private secret: number = 1;
              run(value: string) {
                return value.length;
              }
            }

            export const answer = 42;
            export function identity<T>(value: T) {
              return value;
            }
            """);

        var result = CliTestHelper.RunCli(
            "--no-tsconfig --compile src/library.ts --emitDeclarationOnly " +
            "--declarationDir types -o library.dll",
            dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.False(File.Exists(dir.GetPath("library.dll")));
        string declaration = File.ReadAllText(dir.GetPath("types/library.d.ts"));
        Assert.Contains("export interface Box<T>", declaration);
        Assert.Contains("map<U>(fn: (value: T) => U): Box<U>;", declaration);
        Assert.Contains("export declare class Service", declaration);
        Assert.Contains("public run(value: string): number;", declaration);
        Assert.Contains("private secret: number;", declaration);
        Assert.Contains("export declare const answer: 42;", declaration);
        Assert.Contains("export declare function identity<T>(value: T): T;", declaration);
    }

    [Fact]
    public void DeclarationEmitKeepsPrivateAccessorSyntax()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/library.ts", """
            export class Service {
                get #value() { return 3; }
                set #value(next) {}
                static get #tag() { return "service"; }
                read() { return this.#value; }
            }
            """);
        var result = CliTestHelper.RunCli(
            "--no-tsconfig --compile src/library.ts --emitDeclarationOnly --declarationDir types", dir.Path);

        Assert.Equal(0, result.ExitCode);
        string declaration = File.ReadAllText(dir.GetPath("types/library.d.ts"));
        Assert.Contains("get #value(): number;", declaration);
        Assert.Contains("set #value(next: number);", declaration);
        Assert.Contains("static get #tag(): string;", declaration);
        dir.CreateFile("consumer.ts", """
            import type { Service } from "./types/library";
            declare const service: Service;
            const value: number = service.read();
            """);
        var roundTrip = CliTestHelper.RunCli("--no-tsconfig --noLib --strict --noEmit consumer.ts", dir.Path);
        Assert.Equal(0, roundTrip.ExitCode);
    }

    [Fact]
    public void DeclarationEmitRoundTripsAnAmbientModuleWithAQuotedEnumMember()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/library.ts", """
            declare module "fixture" {
                export enum Status { "remote-ready" = 4 }
                export function read(): Status;
            }
            """);
        var result = CliTestHelper.RunCli(
            "--no-tsconfig --compile src/library.ts --emitDeclarationOnly --declarationDir types", dir.Path);

        Assert.Equal(0, result.ExitCode);
        string declaration = File.ReadAllText(dir.GetPath("types/library.d.ts"));
        Assert.Contains("export enum Status", declaration);
        Assert.Contains("\"remote-ready\" = 4", declaration);
        Assert.Contains("export function read(): Status;", declaration);
        Assert.Equal(0, CliTestHelper.RunCli("--no-tsconfig --noEmit types/library.d.ts", dir.Path).ExitCode);
    }

    [Fact]
    public void DeclarationEmitRoundTripsAttributeSelectedAmbientDefaultsAndReExports()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/assets.ts", """
            declare module "*" with { type: "text" } {
                const text: string;
                export default text;
            }
            declare module "*" with { type: "bytes" } {
                const bytes: Uint8Array;
                export default bytes;
            }
            """);
        dir.CreateFile("src/index.ts", """
            import text from "./asset" with { type: "text", "x-mode": "raw" };
            export { text };
            export { default as bytes } from "./asset" with { type: "bytes" };
            """);
        dir.CreateFile("tsconfig.json", """
            {
                "files": ["src/index.ts", "src/assets.ts"],
                "compilerOptions": {
                    "declaration": true,
                    "emitDeclarationOnly": true,
                    "rootDir": "src",
                    "declarationDir": "types",
                    "module": "esnext",
                    "target": "esnext",
                    "strict": true
                }
            }
            """);
        var result = CliTestHelper.RunCli("-p .", dir.Path);
        Assert.True(result.ExitCode == 0, result.StandardOutput + result.StandardError);
        string declarations = File.ReadAllText(dir.GetPath("types/assets.d.ts"));
        Assert.Contains("""declare module "*" with { type: "text" }""", declarations);
        Assert.Contains("const text: string;", declarations);
        Assert.Contains("export default text;", declarations);
        Assert.Contains("""declare module "*" with { type: "bytes" }""", declarations);
        Assert.Contains("export default bytes;", declarations);
        string index = File.ReadAllText(dir.GetPath("types/index.d.ts"));
        Assert.Contains("""import text from "./asset" with { type: "text", "x-mode": "raw" };""", index);
        Assert.Contains("""export { default as bytes } from "./asset" with { type: "bytes" };""", index);

        dir.CreateFile("recheck.json", """
            {
                "files": ["types/assets.d.ts", "types/index.d.ts", "consumer.ts"],
                "compilerOptions": { "strict": true, "noEmit": true, "module": "esnext", "target": "esnext" }
            }
            """);
        dir.CreateFile("consumer.ts", """
            import { text, bytes } from "./types/index";
            const s: string = text;
            const b: Uint8Array = bytes;
            """);
        var rechecked = CliTestHelper.RunCli("-p recheck.json", dir.Path);
        Assert.True(rechecked.ExitCode == 0, rechecked.StandardOutput + rechecked.StandardError);
        File.AppendAllText(dir.GetPath("consumer.ts"), "\nconst wrong: string = bytes;");
        var invalid = CliTestHelper.RunCli("-p recheck.json", dir.Path);
        Assert.NotEqual(0, invalid.ExitCode);
        Assert.Contains("is not assignable to type 'string'", invalid.StandardOutput + invalid.StandardError);
    }

    [Fact]
    public void ProjectDeclarationEmitUsesRootDirAndDeclarationDir()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/models/user.ts", "export interface User { name: string; }");
        dir.CreateFile("src/index.ts", """
            export { User } from "./models/user";
            export const version: string = "1.0";
            """);
        dir.CreateFile("tsconfig.json", """
            {
              "include": ["src"],
              "compilerOptions": {
                "declaration": true,
                "emitDeclarationOnly": true,
                "rootDir": "src",
                "declarationDir": "types"
              }
            }
            """);

        var result = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("emitted 2 declaration file(s)", result.StandardOutput);
        Assert.True(File.Exists(dir.GetPath("types/index.d.ts")));
        Assert.True(File.Exists(dir.GetPath("types/models/user.d.ts")));
    }

    [Fact]
    public void DeclarationEmitPreservesTypeOnlyImportsAndExports()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/types.ts", """
            export interface Box<T> { value: T; }
            export const runtime = 1;
            """);
        dir.CreateFile("src/index.ts", """
            import type { Box } from "./types";
            export type { Box } from "./types";
            export { type Box as RenamedBox } from "./types";
            export function wrap<T>(value: T): Box<T> {
              return { value };
            }
            """);
        dir.CreateFile("tsconfig.json", """
            {
              "files": ["src/index.ts", "src/types.ts"],
              "compilerOptions": {
                "declaration": true,
                "rootDir": "src",
                "declarationDir": "types"
              }
            }
            """);

        var result = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(0, result.ExitCode);
        string declaration = File.ReadAllText(dir.GetPath("types/index.d.ts"));
        Assert.Contains("""import type { Box } from "./types";""", declaration);
        Assert.Contains("""export type { Box } from "./types";""", declaration);
        Assert.Contains("""export { type Box as RenamedBox } from "./types";""", declaration);
    }

    [Fact]
    public void TypeOnlyExportsHaveNoRuntimeBinding()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("types.ts", """
            export interface Box<T> { value: T; }
            export const value = 42;
            """);
        dir.CreateFile("main.ts", """
            import { value } from "./types";
            interface LocalOnly { name: string; }
            export { type LocalOnly };
            export type { Box } from "./types";
            console.log(value);
            """);

        var result = CliTestHelper.RunCli("main.ts", dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("42\n", result.StandardOutput);
    }

    [Fact]
    public void ProjectEmitUsesModuleSpecificDeclarationExtensions()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("src/esm.mts", "export const esm = true;");
        dir.CreateFile("src/common.cts", "export const common = true;");
        dir.CreateFile("tsconfig.json", """
            {
              "include": ["src"],
              "compilerOptions": {
                "declaration": true,
                "rootDir": "src",
                "declarationDir": "types"
              }
            }
            """);

        var result = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(0, result.ExitCode);
        Assert.True(File.Exists(dir.GetPath("types/esm.d.mts")));
        Assert.True(File.Exists(dir.GetPath("types/common.d.cts")));
    }

    [Fact]
    public void IncrementalProjectInvalidatesWhenDeclarationOutputIsDeleted()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", "export const value = 1;");
        dir.CreateFile("tsconfig.json", """
            {
              "files": ["main.ts"],
              "compilerOptions": {
                "declaration": true,
                "incremental": true
              }
            }
            """);

        var first = CliTestHelper.RunCli("-p .", dir.Path);
        var second = CliTestHelper.RunCli("-p .", dir.Path);
        File.Delete(dir.GetPath("main.d.ts"));
        var third = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(0, first.ExitCode);
        Assert.Contains("up to date", second.StandardOutput);
        Assert.Equal(0, third.ExitCode);
        Assert.DoesNotContain("up to date", third.StandardOutput);
        Assert.True(File.Exists(dir.GetPath("main.d.ts")));
    }

    [Fact]
    public void DeclarationEmitDoesNotWritePartialOutputWhenCheckingFails()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", """export const value: number = "wrong";""");
        dir.CreateFile("tsconfig.json", """
            {
              "files": ["main.ts"],
              "compilerOptions": { "declaration": true }
            }
            """);

        var result = CliTestHelper.RunCli("-p .", dir.Path);

        Assert.Equal(1, result.ExitCode);
        Assert.False(File.Exists(dir.GetPath("main.d.ts")));
    }

    [Fact]
    public void DeclarationEmitRejectsClrTypesInPublicSurface()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("main.ts", """
            import { StringBuilder } from "dotnet:System.Text";
            export function makeBuilder(): StringBuilder {
              return new StringBuilder();
            }
            """);

        var result = CliTestHelper.RunCli(
            "--no-tsconfig --compile main.ts --emitDeclarationOnly",
            dir.Path);

        Assert.Equal(1, result.ExitCode);
        // Compile errors print to stderr (release smokes and MSBuild both parse it there).
        Assert.Contains("is not portable to TypeScript consumers", result.StandardError);
        Assert.False(File.Exists(dir.GetPath("main.d.ts")));
    }
}
