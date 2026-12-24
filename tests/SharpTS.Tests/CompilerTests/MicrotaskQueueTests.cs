using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class MicrotaskQueueTests
{
    [Fact]
    public void ClockReadDoesNotReenterTheCurrentPromiseDrain()
    {
        // #4291. Date.now() normally pumps timers, which also drain Promise jobs.
        const string source = """
            Promise.resolve().then(() => {
                console.log("before");
                Date.now();
                console.log("after");
            });
            Promise.resolve().then(() => console.log("other"));
            """;
        Assert.Equal("before\nafter\nother\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void JobsAddedDuringADrainFollowTheEntireBacklog()
    {
        const string source = """
            queueMicrotask(() => {
                console.log("first");
                Promise.resolve(0).then(() => console.log("fourth"));
            });
            Promise.resolve(0).then(() => {
                console.log("second");
                queueMicrotask(() => console.log("fifth"));
            });
            queueMicrotask(() => console.log("third"));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("first\nsecond\nthird\nfourth\nfifth\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void RepeatedDelegateKeepsEveryTurnAndYieldsToOlderJobs()
    {
        var runtime = Compile("queueMicrotask(() => {});").GetType("$Runtime")!;
        var enqueue = runtime.GetMethod("QueuePromiseJob")!.CreateDelegate<Action<Action>>();
        var drain = runtime.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();
        var order = new List<int>();
        int calls = 0;
        Action repeat = null!;
        repeat = () =>
        {
            order.Add(++calls);
            if (calls == 1) enqueue(repeat);
            if (calls == 2)
            {
                enqueue(() => order.Add(10));
                enqueue(repeat);
                enqueue(repeat);
            }
        };

        enqueue(repeat);
        drain();
        Assert.Equal([1, 2, 10, 3, 4], order);
    }

    [Fact]
    public void QueueReportsOnlyWaitingJobsAcrossRepeatedDrainsAndExceptions()
    {
        var runtime = Compile("queueMicrotask(() => {});").GetType("$Runtime")!;
        var enqueue = runtime.GetMethod("QueuePromiseJob")!.CreateDelegate<Action<Action>>();
        var drain = runtime.GetMethod("ProcessMicrotasks")!.CreateDelegate<Action>();
        var pending = runtime.GetMethod("HasMicrotasks")!.CreateDelegate<Func<bool>>();
        var seen = new List<(int Job, bool Pending)>();

        // The drain catches exceptions from jobs. Record observations here
        // and assert outside it so a failed assertion cannot be swallowed.
        for (int pass = 0; pass < 2; ++pass)
        {
            seen.Clear();
            Assert.False(pending());
            enqueue(() =>
            {
                seen.Add((1, pending()));
                enqueue(() => seen.Add((3, pending())));
                throw new InvalidOperationException("expected");
            });
            Assert.True(pending());
            enqueue(() => seen.Add((2, pending())));
            drain();
            Assert.Equal([(1, true), (2, true), (3, false)], seen);
            Assert.False(pending());

            enqueue(() =>
            {
                seen.Add((4, pending()));
                enqueue(() => seen.Add((5, pending())));
            });
            drain();
            Assert.Equal([(4, false), (5, false)], seen.Skip(3));
            Assert.False(pending());
        }
    }
}
