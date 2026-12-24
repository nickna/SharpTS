using System.Reflection;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class PendingAwaitTests
{
    private const string Source = """
        async function consume(p: Promise<number>): Promise<number> {
            return 1 + await p;
        }
        """;

    private delegate Task<object> Prepare(object value, out bool enqueue);

    [Fact]
    public async Task PrivateChainOnlyAcceptsItsOwnPendingTask()
    {
        var runtime = Compile(Source).GetType("$Runtime")!;
        var append = runtime.GetMethod("TryPromiseThenAddNumber")!
            .CreateDelegate<Func<Task<object>, double, Task<object>?>>();
        var drain = runtime.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();
        var fulfillmentOnly = runtime.GetMethod("IsFulfillmentOnly", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<Task<object>, bool>>();
        var chain = append(Task.FromResult<object>(1d), 2d)!;
        Assert.True(fulfillmentOnly(chain));
        Assert.Same(chain, append(chain, 3d));
        var other = new TaskCompletionSource<object>(chain.AsyncState);
        Assert.False(fulfillmentOnly(other.Task));
        Assert.Null(append(other.Task, 100d));
        drain();
        Assert.True(chain.IsCompletedSuccessfully);
        Assert.Equal(6d, await chain);

        var next = append(chain, 4d)!;
        Assert.NotSame(chain, next);
        drain();
        Assert.True(next.IsCompletedSuccessfully);
        Assert.Equal(10d, await next);
    }

    [Fact]
    public void NormalizationReusesSourceAndReportsWhetherToEnqueueImmediately()
    {
        var runtime = Compile(Source).GetType("$Runtime")!;
        var prepare = runtime.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Single(m => m.Name == "AwaitValueToTask" && m.GetParameters().Length == 2)
            .CreateDelegate<Prepare>();
        var observe = runtime.GetMethod("ObserveDiscardedPromiseResult")!.CreateDelegate<Action<object>>();
        var queued = runtime.GetMethod("HasMicrotasks")!.CreateDelegate<Func<bool>>();
        var loop = runtime.Assembly.GetType("$EventLoop")!;
        var instance = loop.GetMethod("GetInstance")!.Invoke(null, null);
        var pending = loop.GetMethod("HasPendingWork")!.CreateDelegate<Func<bool>>(instance);
        var ready = Task.FromResult<object>(2d);
        Assert.Same(ready, prepare(ready, out var enqueue));
        Assert.True(enqueue);

        // Overlapping handlers must both survive late observation, including
        // a repeated await and the case where rejection precedes the await.
        var sources = new[] { new TaskCompletionSource<object>(), new TaskCompletionSource<object>() };
        foreach (var source in sources)
        {
            Assert.Same(source.Task, prepare(source.Task, out enqueue));
            Assert.False(enqueue);
        }
        foreach (var source in sources)
        {
            source.SetException(new Exception("expected"));
            observe(source.Task);
            Assert.False(pending());
            Assert.Same(source.Task, prepare(source.Task, out enqueue));
            Assert.True(enqueue);
            Assert.NotNull(source.Task.Exception);
        }
        var rejected = Task.FromException<object>(new Exception("rejected"));
        Assert.Same(rejected, prepare(rejected, out enqueue));
        Assert.True(enqueue);
        observe(rejected);
        Assert.False(pending());
        Assert.NotNull(rejected.Exception);
        Assert.False(queued());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettlementResumesInOneFifoJob(bool rejected)
    {
        Assert.Empty(TestHarness.CompileAndVerifyOnly(Source));
        var assembly = Compile(Source);
        var consume = FindFunction(assembly, "consume").CreateDelegate<Func<object, Task<object>>>();
        var runtime = assembly.GetType("$Runtime")!;
        var enqueue = runtime.GetMethod("QueuePromiseJob")!.CreateDelegate<Action<Action>>();
        var drain = runtime.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();
        var source = new TaskCompletionSource<object>();
        var error = new Exception("expected");
        var context = SynchronizationContext.Current;
        try
        {
            // Use the standalone scheduler, without xUnit intercepting Task continuations.
            SynchronizationContext.SetSynchronizationContext(null);
            var result = consume(source.Task);
            Assert.False(result.IsCompleted);
            var completed = new List<bool>();
            enqueue(() => completed.Add(result.IsCompleted));
            if (rejected)
                source.SetException(error);
            else
                source.SetResult(2d);
            Assert.False(result.IsCompleted);
            enqueue(() => completed.Add(result.IsCompleted));
            drain();
            Assert.Equal(new[] { false, true }, completed);
            if (rejected)
                Assert.Same(error, result.Exception!.InnerException);
            else
                Assert.Equal(3d, await result);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public async Task WorkerSettlementPostsBackToGuestLoop(int observerCount)
    {
        var assembly = Compile(Source);
        var consume = FindFunction(assembly, "consume").CreateDelegate<Func<object, Task<object>>>();
        var runtime = assembly.GetType("$Runtime")!;
        var loop = assembly.GetType("$EventLoop")!;
        var instance = loop.GetMethod("GetInstance")!.Invoke(null, null);
        var context = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(
                (SynchronizationContext)Activator.CreateInstance(assembly.GetType("$EventLoopSyncContext")!)!);
            var source = new TaskCompletionSource<object>();
            var results = Enumerable.Range(0, observerCount).Select(_ => consume(source.Task)).ToArray();
            var worker = new Thread(() => source.SetResult(2d));
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(10)));
            Assert.All(results, result => Assert.False(result.IsCompleted));
            Assert.False((bool)runtime.GetMethod("HasMicrotasks")!.Invoke(null, null)!);
            Assert.True((bool)loop.GetMethod("HasPendingWork")!.Invoke(instance, null)!);
            loop.GetMethod("PumpOnce")!.Invoke(instance, null);
            runtime.GetMethod("ProcessMicrotasks")!.Invoke(null, null);
            foreach (var result in results)
            {
                Assert.True(result.IsCompletedSuccessfully);
                Assert.Equal(3d, await result);
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    [Fact]
    public async Task ForwardedAwaitWaitsForWorkerPublicationEvenAfterSettlement()
    {
        var assembly = Compile("""
            async function read(p: Promise<number>): Promise<number> { return await p; }
            async function consume(fn: () => Promise<number>): Promise<number> { return await fn(); }
            function start(p: Promise<number>) { return consume(() => read(p)); }
            """);
        var types = assembly.GetTypes();
        Assert.Contains(types, type => type.GetInterface("$INumericAwaitSource") != null);
        var consumer = types.Single(type => type.Name.StartsWith("<consume>d__", StringComparison.Ordinal));
        Assert.Contains(ReadInstructions(consumer.GetMethod("MoveNext")!), instruction => instruction.Operand is
            { Name: "TryStart", DeclaringType.Name: "$PrivateNumericAwaiter" });

        var start = FindFunction(assembly, "start");
        var drain = assembly.GetType("$Runtime")!.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();
        var loop = assembly.GetType("$EventLoop")!;
        var instance = loop.GetMethod("GetInstance")!.Invoke(null, null);
        var context = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(
                (SynchronizationContext)Activator.CreateInstance(assembly.GetType("$EventLoopSyncContext")!)!);
            var source = new TaskCompletionSource<object>();
            var early = (Task<object>)start.Invoke(null, [source.Task])!;
            var worker = new Thread(() => source.SetResult(7d));
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(10)));

            // #4286. The completed input still has an unpublished batch on the guest loop.
            var late = (Task<object>)start.Invoke(null, [source.Task])!;
            drain();
            Assert.False(early.IsCompleted);
            Assert.False(late.IsCompleted);

            loop.GetMethod("PumpOnce")!.Invoke(instance, null);
            drain();
            Assert.True(early.IsCompletedSuccessfully);
            Assert.True(late.IsCompletedSuccessfully);
            Assert.Equal(7d, await early);
            Assert.Equal(7d, await late);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    [Fact]
    public void ThenableSettlementPreservesOrderAcrossCatchAndFinally()
    {
        const string source = """
            async function run() {
                try {
                    const a: any = { then(resolve: any) {
                        queueMicrotask(() => console.log("before"));
                        resolve(2);
                        console.log("return");
                        queueMicrotask(() => console.log("after"));
                    }};
                    console.log(1 + await a);
                    const b: any = { then(resolve: any, reject: any) {
                        reject("failed");
                        console.log("rejected");
                    }};
                    await b;
                } catch (e) {
                    console.log(e);
                } finally {
                    console.log(await Promise.resolve("end"));
                }
            }
            const pending = run();
            console.log("start");
            """;
        // The interpreter still invokes a bare thenable inline (#3924).
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("start\nreturn\nbefore\n3\nafter\nrejected\nfailed\nend\n", TestHarness.RunCompiledStandalone(source));
    }
}
