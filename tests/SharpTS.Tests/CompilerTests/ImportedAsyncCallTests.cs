using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Compilation;
using SharpTS.Modules;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class ImportedAsyncCallTests
{
    [Fact]
    public void ForwardingArrowRechecksTheLiveImportOnEachAwait()
    {
        var assembly = CompileModules("""
            export async function series(n: number): Promise<number> {
                let chain: Promise<number> = Promise.resolve(3);
                for (let i: number = 0; i < n; i++)
                    chain = chain.then((sum: number): number => sum + i);
                return await chain;
            }
            async function changed(n: number): Promise<number> { return 100 + n; }
            export function replace() { series = changed; }
            """, """
            import { series as live, replace } from './lib';
            async function consume(fn: () => Promise<number>) {
                for (let i = 0; i < 2; i++) {
                    console.log(await fn());
                    replace();
                }
            }
            function start(n: number) { consume(() => live(n)); }
            start(2);
            """);
        Assert.Equal("4\n102\n", TestHarness.RunCompiledWithTimeout(() => assembly, TestHarness.DefaultTimeout));
    }

    [Fact]
    public void DirectCallUsesTheLiveFunctionCapturedBeforeItsArgument()
    {
        var assembly = CompileModules("""
            export async function read(x: number): Promise<number> { return await Promise.resolve(x + 1); }
            async function changed(x: number): Promise<number> { return x + 10; }
            let count = 0;
            export function replace(): number { read = changed; count++; return count; }
            """, """
            import { read as live, replace } from './lib';
            function invokeLive() { return live(replace()); }
            async function run() {
                const n = 5;
                const callLater = () => live(n);
                console.log(await invokeLive());
                console.log(await invokeLive());
                console.log(await callLater());
            }
            run();
            """);
        var caller = ReadInstructions(FindFunction(assembly, "_invokeLive")).ToArray();
        var target = FindFunction(assembly, "_read");
        int direct = Array.FindIndex(caller, i => i.OpCode == OpCodes.Call && Equals(i.Operand, target));
        Assert.True(direct >= 0);
        Assert.Contains(caller.Take(direct), i => i.Operand?.Name == "CheckCancellation");
        Assert.Contains(caller.Take(direct), i => i.Operand?.Name == "TryEnsureSufficientExecutionStack");
        Assert.Contains(caller.Skip(direct), i => i.Operand?.Name == "InvokeMethodValue");
        Assert.Equal("2\n12\n15\n", TestHarness.RunCompiledWithTimeout(() => assembly, TestHarness.DefaultTimeout));
    }

    [Theory]
    [InlineData("return await Promise.resolve(arguments.length);", "1\n")]
    [InlineData("return await Promise.resolve(this === undefined ? x : 0);", "7\n")]
    public void CallsRequiringInvocationContextStayDynamic(string body, string expected)
    {
        var assembly = CompileModules(
            $"export async function read(x: number): Promise<number> {{ {body} }}",
            """
            import { read } from './lib';
            function invokeLive() { return read(7); }
            invokeLive().then(x => console.log(x));
            """);
        var caller = ReadInstructions(FindFunction(assembly, "_invokeLive")).ToArray();
        var target = FindFunction(assembly, "_read");
        Assert.DoesNotContain(caller, i => Equals(i.Operand, target));
        Assert.Contains(caller, i => i.Operand?.Name == "InvokeMethodValue");
        Assert.Equal(expected, TestHarness.RunCompiledWithTimeout(() => assembly, TestHarness.DefaultTimeout));
    }

    private static Assembly CompileModules(string library, string main)
    {
        string folder = Path.Combine(Path.GetTempPath(), $"async_import_{Guid.NewGuid():N}");
        string entry = Path.Combine(folder, "main.ts");
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Path.Combine(folder, "lib.ts")] = library,
            [entry] = main
        };
        var resolver = new ModuleResolver(entry, files);
        var modules = resolver.GetModulesInOrder(resolver.LoadModule(entry));
        var types = TestHarness.CheckModulesOrThrow(new TypeChecker(), modules, resolver);
        var compiler = new ILCompiler($"async_import_{Guid.NewGuid():N}");
        compiler.CompileModules(modules, resolver, types);
        var bytes = compiler.SaveToBytes();
        using var verifier = new ILVerifier(extraProbeDirectories: [AppContext.BaseDirectory]);
        using var stream = new MemoryStream(bytes);
        Assert.Empty(verifier.Verify(stream));
        return Assembly.Load(bytes);
    }
}
