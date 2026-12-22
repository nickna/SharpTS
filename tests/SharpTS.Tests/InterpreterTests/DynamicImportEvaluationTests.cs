using SharpTS.Execution;
using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class DynamicImportEvaluationTests
{
    [Fact]
    public void AwaitInSpecifierSuspendsTheCallerBeforeItReceivesTheImportPromise()
    {
        var files = new Dictionary<string, string>
        {
            ["main.ts"] = """
                let release: any;
                const gate = new Promise(resolve => { release = resolve; });
                async function load() {
                    const pending = import((await gate, console.log("path"), "./lazy"));
                    console.log("after");
                    console.log((await pending).value);
                }
                load();
                console.log("release");
                release(0);
                """,
            ["lazy.ts"] = "export const value = 42;"
        };
        Assert.Equal("release\npath\nafter\n42\n",
            TestHarness.RunModules(files, "main.ts", ExecutionMode.Interpreted));
    }

    [Theory]
    [InlineData("fail()")]
    [InlineData("await Promise.reject('reason')")]
    [InlineData("null as any")]
    public void OperandFailureRejectsTheImportPromise(string operand)
    {
        string source = $$"""
            function fail(): string { throw "reason"; }
            async function load() {
                try {
                    const pending = import({{operand}});
                    console.log("received");
                    await pending;
                } catch (e) { console.log("rejected"); }
            }
            load();
            """;
        Assert.Equal("received\nrejected\n", TestHarness.RunInterpreted(source));
    }

    [Fact]
    public void CallerSuppliedModuleRejectsUnusedSourceImportBeforeExecuting()
    {
        const string source = """
            console.log("ran");
            function unused() { return import.source("./missing"); }
            """;
        string path = Path.GetFullPath("caller.ts");
        var module = new ParsedModule(path, new Parser(new Lexer(source).ScanTokens()).ParseOrThrow());
        using var output = new StringWriter();
        using var interpreter = new Interpreter(output, TextWriter.Null);
        var error = Assert.Throws<NotSupportedException>(() =>
            interpreter.InterpretModules([module], new ModuleResolver(path)));
        Assert.Contains("caller.ts:2", error.Message);
        Assert.Contains("Source-phase imports are not supported", error.Message);
        Assert.Empty(output.ToString());
    }

    [Fact]
    public void ScriptWorkerRejectsUnusedSourceImportBeforePostingMessages()
    {
        var files = new Dictionary<string, string>
        {
            ["main.ts"] = """
                import { Worker } from "worker_threads";
                const worker = new Worker(__dirname + "/worker.ts");
                worker.on("message", (value: any) => console.log(value));
                worker.on("error", (error: any) => console.log(error.message));
                """,
            ["worker.ts"] = """
                postMessage("ran worker");
                function unused() { return import.source("./missing"); }
                """
        };
        string output = TestHarness.RunModules(files, "main.ts", ExecutionMode.Interpreted);
        Assert.Contains("worker.ts:2", output);
        Assert.Contains("Source-phase imports are not supported", output);
        Assert.DoesNotContain("ran worker", output);
    }
}
