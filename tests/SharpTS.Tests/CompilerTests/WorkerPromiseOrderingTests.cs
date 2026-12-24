using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class WorkerPromiseOrderingTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 8)]
    [InlineData(true, 8)]
    public void LateObserversWaitForWorkerPublication(bool reject, int otherSources)
    {
        const string source = """
            function createOrder(): string[] { return []; }
            function readOrder(order: string[]) { return order.join(""); }
            function watchThen(p: Promise<number>, label: string, order: string[]) {
                p.then(() => { order.push(label); }, () => { order.push(label + "!"); });
            }
            function watchArray(p: Promise<number>, label: string, order: string[]) {
                Array.fromAsync({ 0: p, length: 1 }, (value: any) => {
                    order.push(label);
                    return value;
                });
            }
            async function watchAwait(p: Promise<number>, label: string, order: string[]) {
                try {
                    await p;
                    order.push(label);
                } catch {
                    order.push(label + "!");
                }
            }
            """;
        var assembly = Compile(source);
        var runtime = assembly.GetType("$Runtime")!;
        var drain = runtime.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();
        var loop = assembly.GetType("$EventLoop")!;
        var instance = loop.GetMethod("GetInstance")!.Invoke(null, null);
        var watchArray = FindFunction(assembly, "watchArray");
        var watchThen = FindFunction(assembly, "watchThen");
        var watchAwait = FindFunction(assembly, "watchAwait");
        var readOrder = FindFunction(assembly, "readOrder");
        var context = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(
                (SynchronizationContext)Activator.CreateInstance(assembly.GetType("$EventLoopSyncContext")!)!);
            var order = FindFunction(assembly, "createOrder").Invoke(null, null);

            // With enough outstanding sources the shared task uses overflow storage.
            var others = Enumerable.Range(0, otherSources).Select(_ => new TaskCompletionSource<object>()).ToArray();
            foreach (var other in others)
                watchAwait.Invoke(null, [other.Task, "", order]);
            var shared = new TaskCompletionSource<object>();
            watchThen.Invoke(null, [shared.Task, "A", order]);
            if (!reject) watchArray.Invoke(null, [shared.Task, "1", order]);
            watchAwait.Invoke(null, [shared.Task, "B", order]);
            var worker = new Thread(() =>
            {
                if (reject) shared.SetException(new Exception("expected"));
                else shared.SetResult(2d);
            });
            worker.Start();
            Assert.True(worker.Join(TimeSpan.FromSeconds(10)));
            Assert.False((bool)runtime.GetMethod("HasMicrotasks")!.Invoke(null, null)!);

            // #4286. The CLR task is settled, but its post has not run yet.
            // Free earlier slots before the late observers look up the same task.
            foreach (var other in others)
                other.SetResult(1d);
            watchAwait.Invoke(null, [shared.Task, "C", order]);
            if (!reject) watchArray.Invoke(null, [shared.Task, "2", order]);
            watchThen.Invoke(null, [shared.Task, "D", order]);
            watchAwait.Invoke(null, [Task.FromResult<object>(3d), "X", order]);
            Assert.Equal("", readOrder.Invoke(null, [order]));
            drain();
            Assert.Equal("X", readOrder.Invoke(null, [order]));

            loop.GetMethod("PumpOnce")!.Invoke(instance, null);
            drain();
            Assert.Equal(reject ? "XA!B!C!D!" : "XA1BC2D", readOrder.Invoke(null, [order]));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }
}
