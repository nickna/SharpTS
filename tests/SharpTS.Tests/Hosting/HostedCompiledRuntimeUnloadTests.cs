#pragma warning disable SHARPTS_HOSTING001
#pragma warning disable xUnit1031

using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using SharpTS.Compilation;
using SharpTS.Hosting;
using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.References;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.Hosting;

[Collection(GarbageCollectionTestsCollection.Name)]
public sealed class HostedCompiledRuntimeUnloadTests
{
    [Fact]
    public void CollectibleLoadContextUnloadsAfterPromiseInitialization()
    {
        WeakReference context = RunHostedProgramAndUnload();
        for (int i = 0; i < 10 && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(20);
        }

        Assert.False(context.IsAlive, "The collectible load context remained rooted after shutdown.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunHostedProgramAndUnload()
    {
        const string source = """
            const descriptor: any = Object.getOwnPropertyDescriptor(Promise, Symbol.species);
            console.log(typeof descriptor.get, descriptor.get.call(1) === 1);
            Promise.resolve(1);
            export {};
            """;
        string root = Path.Combine(Path.GetTempPath(), $"sharpts_hosted_collectible_{Guid.NewGuid():N}");
        string entryPath = Path.Combine(root, "main.ts");
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [entryPath] = source };
        var resolver = new ModuleResolver(entryPath, files);
        var entry = resolver.LoadProgram(entryPath, DecoratorMode.Stage3);
        var checker = new TypeChecker();
        checker.EnableHostedTopLevelAwait();
        var graph = new ModuleGraph(resolver, entry, [], DecoratorMode.Stage3);
        var checkedProgram = graph.CheckStaticImports(checker);
        Assert.True(checkedProgram.IsSuccess, string.Join(Environment.NewLine, checkedProgram.Errors));
        var program = new SharpTSProgram(
            entryPath, configuration: null, DecoratorMode.Stage3, ReferenceSet.Empty, resolver,
            checkedProgram.RuntimeModules, checkedProgram.TypeModules, checkedProgram.TypeMap,
            checkedProgram.Diagnostics);
        var compiler = new ILCompiler($"hosted_collectible_{Guid.NewGuid():N}");
        compiler.EnableHostedOutput();
        compiler.CompileModules(program.RuntimeModules.ToList(), program.Resolver, program.TypeMap);
        byte[] bytes = compiler.SaveToBytes();

        var context = new AssemblyLoadContext($"hosted_collectible_{Guid.NewGuid():N}", isCollectible: true);
        try
        {
            var dispatcher = new DeterministicHostDispatcher();
            using var output = AsyncLocalConsoleRedirector.Capture();
            using (var stream = new MemoryStream(bytes))
            {
                Assembly assembly = context.LoadFromStream(stream);
                using ISharpTSHostedRuntime runtime = SharpTSHostedAssembly.CreateRuntime(
                    assembly, dispatcher, new RecordingLifetime(), new RecordingErrorSink());
                Task initialization = runtime.InitializeAsync();
                dispatcher.RunUntil(() => initialization.IsCompleted);
                initialization.GetAwaiter().GetResult();
                Assert.Equal("function true\n", output.GetOutput().Replace("\r\n", "\n"));
                Task shutdown = runtime.ShutdownAsync();
                dispatcher.RunUntil(() => shutdown.IsCompleted);
                shutdown.GetAwaiter().GetResult();
            }
            context.Unload();
        }
        catch
        {
            context.Unload();
            throw;
        }

        return new WeakReference(context);
    }
}
