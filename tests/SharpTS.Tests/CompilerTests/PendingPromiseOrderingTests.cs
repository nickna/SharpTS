using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class PendingPromiseOrderingTests
{
    [Fact]
    public void IndependentNumericChainCannotOvertakeObserversOfEarlierChain()
    {
        // #4284. Only the second chain can use the private numeric awaiter
        // because the first task escapes.
        const string source = """
            async function series(n: number): Promise<number> {
                let chain: Promise<number> = Promise.resolve(7);
                for (let i: number = 0; i < n; i++)
                    chain = chain.then((sum: number): number => sum + 1);
                return await chain;
            }
            async function consume(fn: () => Promise<number>, label: string) {
                const result = await fn();
                console.log(label, result);
            }
            function start(n: number) {
                const shared = series(n);
                shared.then(() => console.log("first"));
                consume(() => shared, "middle");
                shared.then(() => console.log("last"));
                consume(() => series(n), "other");
            }
            start(1);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("first\nmiddle 8\nlast\nother 8\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void OverlappingSourcesKeepTheirObserversWhenEarlierSlotsBecomeFree()
    {
        // The last source spills beyond the reusable slots. Attach observers
        // on either side of freeing a slot and mix in a fresh source.
        const string source = """
            const pending: any[] = [];
            for (let i = 0; i < 10; i++) {
                const pair = Promise.withResolvers<number>();
                pending.push(pair);
                pair.promise.then((value: number) => console.log(value));
            }
            pending[0].resolve(0);
            pending[9].promise.finally(() => console.log("finally"));
            const fresh = Promise.withResolvers<number>();
            fresh.promise.then(() => console.log("fresh"));
            pending[9].promise.then(() => console.log("last"));
            pending[9].resolve(9);
            fresh.resolve(20);
            for (let i = 8; i > 0; i--) pending[i].resolve(i);
            queueMicrotask(() => console.log("end"));
            """;
        Assert.Equal("0\n9\nfinally\nlast\nfresh\n8\n7\n6\n5\n4\n3\n2\n1\nend\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void SettlementQueuesAllPendingObserversBeforeLaterJobs()
    {
        const string source = """
            async function observe(p: Promise<number>, label: string) {
                const result = await p;
                console.log(label, result);
            }
            const a = Promise.withResolvers<number>();
            const b = Promise.withResolvers<number>();
            observe(b.promise, "other");
            observe(a.promise, "first");
            a.promise.then(() => {
                console.log("middle");
                queueMicrotask(() => console.log("nested"));
            });
            observe(a.promise, "last");
            a.resolve(1);
            b.resolve(2);
            a.promise.then(() => console.log("late"));
            console.log("sync");
            """;
        Assert.Equal("sync\nfirst 1\nmiddle\nlast 1\nother 2\nlate\nnested\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void RejectionQueuesCatchAndAwaitInRegistrationOrder()
    {
        const string source = """
            async function observe(p: Promise<number>) {
                try {
                    await p;
                } catch (reason) {
                    console.log("middle", reason);
                }
            }
            const pending = Promise.withResolvers<number>();
            pending.promise.catch(() => console.log("first"));
            observe(pending.promise);
            pending.promise.catch(() => console.log("last"));
            queueMicrotask(() => console.log("before"));
            pending.reject("boom");
            queueMicrotask(() => console.log("after"));
            """;
        Assert.Equal("before\nfirst\nmiddle boom\nlast\nafter\n", TestHarness.RunCompiledStandalone(source));
    }
}
