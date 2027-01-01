using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Compilation;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

// Assembly scans in parallel tests can keep the worker's collectible assembly
// alive through an entire unload assertion. Isolate only the tests that force GC.
[Collection(GarbageCollectionTestsCollection.Name)]
public sealed class CompiledWorkerThreadsTests
{
    [Fact]
    public async Task CompiledWorker_TerminateDuringRealmBootstrap_DoesNotMissCancellation()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"sharpts_compiled_worker_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string workerPath = Path.Combine(directory, "worker.ts");
        File.WriteAllText(workerPath, "while (true) { }");

        try
        {
            // Populate the artifact cache so the worker proceeds directly into its realm-load
            // window. CompiledRealmReference is published after the initial token check but
            // before the emitted cancellation bridge, which recreates the cold-start race.
            CompiledWorkerCompilationService.Compile(workerPath);

            using var worker = SharpTSWorker.CreateForCompiledLoop(
                workerPath, options: null, static () => { }, static () => { }, static action => action());
            Assert.True(
                SpinWait.SpinUntil(
                    () => worker.CompiledRealmReference is not null || !worker.IsRunning,
                    TimeSpan.FromSeconds(30)),
                "Compiled worker did not begin loading its isolated realm.");

            SharpTSPromise termination = worker.Terminate();
            object? exitCode = await termination.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(SpinWait.SpinUntil(() => !worker.IsRunning, TimeSpan.FromSeconds(1)),
                "Compiled worker remained running after terminate().");
            Assert.Equal(1d, exitCode);
            AssertRealmUnloaded(Assert.IsType<WeakReference>(worker.CompiledRealmReference),
                "The compiled realm remained rooted after termination during bootstrap.");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompiledWorker_CollectibleRealmUnloadsAfterExit(bool usePromise)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"sharpts_compiled_worker_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string workerPath = Path.Combine(directory, "worker.ts");
        string workerSource = """
            import { isMainThread, parentPort } from "worker_threads";
            if (isMainThread) throw new Error("worker context was not configured");
            """;
        if (usePromise)
            workerSource += "Promise.resolve(1);\n";
        workerSource += """
            parentPort!.on("message", (value: any) => {
                if (value !== "stop") throw new Error("unexpected worker message");
                parentPort!.close();
            });
            """;
        File.WriteAllText(workerPath, workerSource);

        WeakReference realm;
        try
        {
            byte[] firstArtifact = CompiledWorkerCompilationService.Compile(workerPath);
            byte[] cachedArtifact = CompiledWorkerCompilationService.Compile(workerPath);
            Assert.Same(firstArtifact, cachedArtifact);

            using (var worker = SharpTSWorker.CreateForCompiledLoop(
                       workerPath, options: null, static () => { }, static () => { }, static action => action()))
            {
                // Populate RuntimeCallableDispatcher's emitted-function caches before
                // teardown; those caches must not pin the collectible worker realm.
                worker.PostMessage("stop");
                Assert.True(SpinWait.SpinUntil(() => !worker.IsRunning, TimeSpan.FromSeconds(30)),
                    "Compiled worker did not exit.");
                realm = worker.CompiledRealmReference
                    ?? throw new Xunit.Sdk.XunitException("Compiled worker did not create an isolated realm.");
            }

            AssertRealmUnloaded(realm, "The compiled worker AssemblyLoadContext remained rooted after exit.");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CompiledWorker_TransferredMessagePortDoesNotRootRealmAfterExit()
    {
        string directory = Path.Combine(
            Path.GetTempPath(), $"sharpts_compiled_worker_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string workerPath = Path.Combine(directory, "worker.ts");
        File.WriteAllText(workerPath, """
            const port: any = workerData.port;
            port.on("message", () => {});
            port.close();
            """);

        WeakReference realm;
        try
        {
            object emittedPort = CreateEmittedMessagePortStub();
            var options = new Dictionary<string, object?>
            {
                ["workerData"] = new Dictionary<string, object?> { ["port"] = emittedPort },
                ["transferList"] = new List<object?> { emittedPort },
            };

            using (var worker = SharpTSWorker.CreateForCompiledLoop(
                       workerPath, options, static () => { }, static () => { },
                       static action => action()))
            {
                Assert.True(SpinWait.SpinUntil(() => !worker.IsRunning, TimeSpan.FromSeconds(30)),
                    "Compiled transferred-port worker did not exit.");
                realm = worker.CompiledRealmReference
                    ?? throw new Xunit.Sdk.XunitException(
                        "Compiled transferred-port worker did not create an isolated realm.");
            }

            AssertRealmUnloaded(realm,
                "The transferred MessagePort bridge retained the compiled worker realm after exit.");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { }
        }
    }

    private static void AssertRealmUnloaded(WeakReference realm, string message)
    {
        for (int i = 0; i < 10 && realm.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Thread.Sleep(20);
        }

        Assert.False(realm.IsAlive, message);
    }

    private static object CreateEmittedMessagePortStub()
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName($"SharpTS.MessagePortStub.{Guid.NewGuid():N}"),
            AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("main");
        var type = module.DefineType("$MessagePort", TypeAttributes.Public | TypeAttributes.Class);
        var pending = type.DefineField(
            "_pending", typeof(ConcurrentQueue<object>), FieldAttributes.Private);
        type.DefineField("_onEnqueue", typeof(Action), FieldAttributes.Private);

        var ctor = type.DefineConstructor(
            MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
        var ctorIl = ctor.GetILGenerator();
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
        ctorIl.Emit(OpCodes.Ldarg_0);
        ctorIl.Emit(OpCodes.Newobj,
            typeof(ConcurrentQueue<object>).GetConstructor(Type.EmptyTypes)!);
        ctorIl.Emit(OpCodes.Stfld, pending);
        ctorIl.Emit(OpCodes.Ret);

        var postMessage = type.DefineMethod(
            "PostMessage", MethodAttributes.Public, typeof(void), [typeof(object)]);
        postMessage.GetILGenerator().Emit(OpCodes.Ret);
        var markTransferred = type.DefineMethod(
            "MarkTransferredAcrossThreads", MethodAttributes.Public, typeof(void), Type.EmptyTypes);
        markTransferred.GetILGenerator().Emit(OpCodes.Ret);

        return Activator.CreateInstance(type.CreateType())!;
    }
}
