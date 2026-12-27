using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class SparsePopRegressionTests
{
    [Theory, ModeData]
    public void PopReturnsOriginalPromiseAndLeavesTrailingHoles(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(5);
            const q = Promise.resolve(5);
            const log: Promise<number>[] = [q];
            function reset(key: "length") { log[key] = 0; }
            reset("length");
            log[1026] = p;
            const kept = log.pop();
            console.log(kept === p, kept !== q, log.length, 1026 in log);
            console.log(log.pop() === undefined, log.length, 1024 in log);
            log.push(q);
            console.log(log.length, log[1025] === q, kept === p);
            """;
        Assert.Equal("true true 1026 false\ntrue 1025 false\n1026 true true\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PopUsesTheFullIndexRangeAndKeepsTheDensePrefix(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(4);
            const q = Promise.resolve(4);
            const a: Promise<number>[] = [p];
            a[4294967294] = q;
            console.log(a.pop() === q, a.length, 4294967294 in a);
            console.log(a.pop() === undefined, a.length, a[0] === p);
            a.length = 2;
            console.log(a.pop() === undefined, a.length, a.pop() === p, a.length);
            """;
        Assert.Equal("true 4294967294 false\ntrue 4294967293 true\ntrue 1 true 0\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PopChecksDeletionAndLengthAfterReadingTheElement(ExecutionMode mode)
    {
        const string source = """
            const log: any[] = [7];
            Object.preventExtensions(log);
            console.log(log.pop(), log.length);

            const holes: any[] = [];
            holes.length = 3;
            Object.seal(holes);
            console.log(holes.pop() === undefined, holes.length);

            const frozen: any[] = [1];
            let reads = 0;
            Object.defineProperty(frozen, "0", {
                get() { reads++; return 7; }, configurable: false
            });
            Object.freeze(frozen);
            try { frozen.pop(); } catch (e) { console.log(e instanceof TypeError, reads, frozen.length); }
            """;
        Assert.Equal("7 0\ntrue 2\ntrue 1 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PopUsesOriginalLengthWhenTheGetterInstallsABlocker(ExecutionMode mode)
    {
        const string source = """
            const a: any[] = [];
            Object.defineProperty(a, "4096", {
                get() {
                    Object.defineProperty(a, "5000", { value: 3, configurable: false });
                    return 7;
                },
                configurable: true
            });
            try { a.pop(); } catch (e) { console.log(e instanceof TypeError); }
            console.log(a.length, 4096 in a, a[5000]);
            """;
        Assert.Equal("true\n5001 false 3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PopReadsAccessorAndDeletesBeforeTheLengthWriteFails(ExecutionMode mode)
    {
        const string source = """
            const a: any[] = [];
            let reads = 0;
            Object.defineProperty(a, "4096", {
                get() { reads++; return 1; }, configurable: true
            });
            Object.defineProperty(a, "length", { writable: false });
            try { a.pop(); } catch (e) { console.log(e instanceof TypeError); }
            console.log(reads, 4096 in a, a.length);
            """;
        Assert.Equal("true\n1 false 4097\n", TestHarness.Run(source, mode));
    }
}
