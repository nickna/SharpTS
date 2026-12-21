using System.Diagnostics;
using SharpTS.Testing;
using Xunit;

namespace SharpTS.Tests.IntegrationTests;

public sealed class KeyedPromiseCliTests
{
    [Fact]
    public void EsNextProjectChecksAndRunsInBothEngines()
    {
        using var dir = CliTestHelper.CreateTempDirectory();
        dir.CreateFile("tsconfig.json", """
            { "compilerOptions": { "strict": true, "lib": ["esnext", "dom"] } }
            """);
        dir.CreateFile("main.ts", """
            const key = Symbol("key");
            const input = {
                text: Promise.resolve("ok"),
                count: 7,
                ready: { then(resolve: (value: boolean) => void) { resolve(true); } },
                [key]: Promise.resolve(9)
            } as const;
            interface Jobs { readonly count: Promise<number>; optional?: Promise<string> }
            async function run(jobs: Jobs) {
                const out = await Promise.allKeyed(input);
                const text: string = out.text;
                const count: number = out.count;
                const ready: boolean = out.ready;
                const id: number = out[key];
                out.text = "done";
                console.log(text, count, ready, id, out.text);
                const data = await Promise.allKeyed(jobs);
                data.count = 4;
                const missing: string | undefined = data.optional;
                console.log(data.count, missing);
                const settled = await Promise.allSettledKeyed(input);
                if (settled.text.status === "fulfilled" && settled.ready.status === "fulfilled") {
                    const label: string = settled.text.value;
                    const flag: boolean = settled.ready.value;
                    console.log(label, flag);
                }
                if (settled[key].status === "fulfilled") {
                    const n: number = settled[key].value;
                    console.log(n);
                }
                const failures = await Promise.allSettledKeyed({ failed: Promise.reject("failed") });
                if (failures.failed.status === "rejected") console.log(failures.failed.reason);
            }
            run({ count: Promise.resolve(1) });
            """);

        const string expected = "ok 7 true 9 done\n4 undefined\nok true\n9\nfailed\n";
        var interpreted = CliTestHelper.RunCli("main.ts", dir.Path);
        Assert.True(interpreted.ExitCode == 0, interpreted.StandardOutput + interpreted.StandardError);
        Assert.Equal(expected, interpreted.StandardOutput);

        var compile = CliTestHelper.RunCli("--compile main.ts --verify -o main.dll", dir.Path);
        Assert.True(compile.ExitCode == 0, compile.StandardOutput + compile.StandardError);
        var compiled = TestProcess.Run(new ProcessStartInfo("dotnet", "main.dll")
        {
            WorkingDirectory = dir.Path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        }, CliTestHelper.DefaultTimeout);
        Assert.True(compiled.ExitCode == 0, compiled.StandardOutput + compiled.StandardError);
        Assert.Equal(expected, CliTestHelper.NormalizeOutput(compiled.StandardOutput));
    }
}
