using System.Diagnostics;
using SharpTS.Testing;
using Xunit;

namespace SharpTS.Tests.IntegrationTests;

public sealed class Es2026BuiltInCliTests
{
    private static TempTestDirectory Project(string library, string source)
    {
        var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("tsconfig.json", $$"""
            {
                "compilerOptions": { "lib": ["{{library}}", "dom"], "strict": true },
                "files": ["main.ts"]
            }
            """);
        dir.CreateFile("main.ts", source);
        return dir;
    }

    [Fact]
    public void Es2026ExamplesCheckAndRunIdenticallyInBothEngines()
    {
        using var dir = Project("es2026", """
            const sum: number = Math.sumPrecise([1e20, 1, -1e20]);
            const map = new Map<string, number>();
            const n: number = map.getOrInsert("a", 1);
            const count: number = map.getOrInsertComputed("beta", key => key.length);
            const weak = new WeakMap<object, number>();
            const key = {};
            const first: number = weak.getOrInsert(key, 2);
            const same: number = weak.getOrInsertComputed(key, () => 0);
            console.log(sum, n, count, first, same);

            const bytes: Uint8Array = Uint8Array.fromHex("00FF");
            const text: string = bytes.toBase64();
            const copy = new Uint8Array(2);
            const written: number = copy.setFromBase64(text).written;
            console.log(bytes.toHex(), text, copy.toHex(), written);

            function describe(x: unknown): string {
                if (JSON.isRawJSON(x)) return x.rawJSON;
                if (Error.isError(x)) return x.message;
                return "other";
            }
            const raw: RawJSON = JSON.rawJSON("9007199254740993");
            const branded: boolean = JSON.isRawJSON(raw);
            const error: boolean = Error.isError(new Error("ok"));
            console.log(branded, error, describe(raw), describe(new Error("ok")), JSON.stringify(raw));
            JSON.parse("1.20e3", (key, value, context) => {
                const source: string | undefined = context.source;
                console.log(source);
                return value;
            });
            const mixed: (number | string)[] = Iterator.concat([1], ["a"]).toArray();
            console.log(mixed.join(","));
            const collected: Promise<number[]> = Array.fromAsync([1, 2], (x, i) => x + i);
            collected.then(values => console.log(values.join(",")));
            """);
        const string expected = """
            1 1 4 2 2
            00ff AP8= 00ff 2
            true true 9007199254740993 ok 9007199254740993
            1.20e3
            1,a
            1,3
            """;
        var check = CliTestHelper.RunCli("-p .", dir.Path);
        Assert.True(check.ExitCode == 0, check.StandardOutput + check.StandardError);
        var interpreted = CliTestHelper.RunCli("main.ts", dir.Path);
        Assert.True(interpreted.ExitCode == 0, interpreted.StandardOutput + interpreted.StandardError);
        Assert.Equal(CliTestHelper.NormalizeOutput(expected), interpreted.StandardOutput.TrimEnd());

        var compile = CliTestHelper.RunCli("--compile main.ts --standalone --verify -o app.dll", dir.Path);
        Assert.True(compile.ExitCode == 0, compile.StandardOutput + compile.StandardError);
        var run = TestProcess.Run(new ProcessStartInfo("dotnet", "app.dll")
        {
            WorkingDirectory = dir.Path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }, CliTestHelper.DefaultTimeout);
        Assert.True(run.ExitCode == 0, run.StandardError);
        Assert.Equal(interpreted.StandardOutput, CliTestHelper.NormalizeOutput(run.StandardOutput));
    }

    [Theory]
    [InlineData("es2026", "Math.sumPrecise(['1']);", "Iterable<number>")]
    [InlineData("es2026", "const bad: string = Math.sumPrecise([1]);", "number")]
    [InlineData("es2026", "const bad: number = Error.isError('error');", "boolean")]
    [InlineData("es2026", "Error.isError();", "argument")]
    [InlineData("es2026", "JSON.rawJSON(123);", "string")]
    [InlineData("es2026", "JSON.rawJSON('1').rawJSON = '2';", "read-only")]
    [InlineData("es2026", "const fake: RawJSON = { rawJSON: '1' };", "RawJSON")]
    [InlineData("es2026", "function f(x: unknown) { if (JSON.isRawJSON(x)) { const n: number = x.rawJSON; } }", "string")]
    [InlineData("es2026", "function f(x: unknown) { if (Error.isError(x)) { const n: number = x.message; } }", "string")]
    [InlineData("es2026", "JSON.parse('1', (k, v, ctx) => { const s: string = ctx.source; return v; });", "undefined")]
    [InlineData("es2026", "JSON.parse('1', (k, v, ctx) => ctx.missing);", "missing")]
    [InlineData("es2026", "const P = Promise; P['allKeyed']({value: 1});", "allKeyed")]
    [InlineData("es2026", "Promise['allSettledKeyed']({value: 1});", "allSettledKeyed")]
    [InlineData("es2026", "const n: string = new Map([['a', 1]]).getOrInsert('b', 2);", "number")]
    [InlineData("es2026", "new WeakMap([[{}, 'x']]).getOrInsert({}, 2);", "string")]
    [InlineData("es2025", "const J = JSON; J['rawJSON']('1');", "rawJSON")]
    [InlineData("es2025", "Iterator['concat']([1]);", "concat")]
    [InlineData("es2025", "Error['isError']({});", "isError")]
    [InlineData("es2025", "Math['sumPrecise']([1]);", "sumPrecise")]
    [InlineData("es2025", "JSON.parse('1', (k, v, ctx) => ctx.source);", "Argument 2")]
    [InlineData("es2025", "JSON.isRawJSON({});", "isRawJSON")]
    [InlineData("es2025", "JSON.rawJSON('42');", "rawJSON")]
    [InlineData("es2025", "Error.isError({});", "isError")]
    [InlineData("es2025", "new Map<string, number>().getOrInsert('a', 1);", "getOrInsert")]
    [InlineData("es2025", "new WeakMap<object, number>().getOrInsertComputed({}, () => 1);", "getOrInsertComputed")]
    [InlineData("es2025", "new Uint8Array(1).toHex();", "toHex")]
    [InlineData("es2025", "Array.fromAsync([1]);", "fromAsync")]
    [InlineData("es2025", "Iterator.concat([1]);", "concat")]
    public void ProjectRejectsInvalidTypesAndUnavailableMembers(string library, string source, string expected)
    {
        using var dir = Project(library, source);
        var result = CliTestHelper.RunCli("-p .", dir.Path);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains(expected, result.StandardOutput + result.StandardError);
    }
}
