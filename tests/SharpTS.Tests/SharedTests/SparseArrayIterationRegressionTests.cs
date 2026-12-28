using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class SparseArrayIterationRegressionTests
{
    [Theory, ModeData]
    public void SparseCallbacksPreservePromiseIdentityAndReactionOrder(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(5);
            const q = Promise.resolve(5);
            const log: Promise<number>[] = [];
            function reset(key: "length") { log[key] = 0; }
            reset("length");
            log[1026] = p;
            log.forEach((value, index, owner) => {
                console.log(index, value === p, owner === log);
                value.then(v => console.log("first", v));
            });
            queueMicrotask(() => console.log("tick"));
            const mapped = log.map((value, index, owner) => {
                console.log(index, value !== q, owner === log);
                value.then(v => console.log("last", v));
                return value;
            });
            reset("length");
            console.log(log.length, mapped.length, 0 in mapped, mapped[1026] === p);
            """;
        Assert.Equal("1026 true true\n1026 true true\n0 1027 false true\nfirst 5\ntick\nlast 5\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void UnaryCallbacksPreserveSparseResultsAndIgnoreHoles(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(1);
            const log: Promise<number>[] = [];
            log[2048] = p;
            const result = log.map(v => v);
            result.forEach(v => console.log(v === undefined));
            console.log(result.length, 0 in result, result[2048] === p);
            """;
        if (mode == ExecutionMode.Compiled) Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("false\n2049 false true\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void SparseCallbacksFindReplacementKeysAcrossTheFullIndexRange()
    {
        const string source = """
            const p = Promise.resolve(7);
            const q = Promise.resolve(7);
            const log: Promise<number>[] = [];
            log[4294967294] = p;
            log[2147483648] = q;
            const result = log.map((value, index, owner) => {
                console.log(index, value === p, owner === log);
                if (index === 2147483648) {
                    delete (owner as any)[4294967294];
                    owner[4294967293] = p;
                }
                return value;
            });
            console.log(result.length, 4294967294 in result, result[4294967293] === p);
            result.forEach((v, k) => console.log(k, v === p));
            """;
        // The subprocess timeout bounds a regression that visits every hole.
        Assert.Equal("2147483648 false true\n4294967293 true true\n4294967295 false true\n" +
            "2147483648 false\n4294967293 true\n", TestHarness.RunCompiledStandalone(source));
    }

    [Theory, ModeData]
    public void SnapshotLengthButReadLaterElementsAfterEachCallback(ExecutionMode mode)
    {
        const string source = """
            const p = Promise.resolve(1);
            const q = Promise.resolve(1);
            const log: Promise<number>[] = [p];
            log[1026] = p;
            const result = log.map((value, i, owner) => {
                if (i === 0) {
                    owner[512] = q;
                    delete (owner as any)[1026];
                    owner[2048] = p;
                }
                console.log(i, value === q);
                return value;
            });
            console.log(result.length, result[512] === q, 1026 in result, 2048 in result);
            Array.prototype.forEach.call(log, (value: any, i: number, owner: any) => {
                console.log(i, owner === log, value === p);
                if (i === 512) owner.length = 0;
            });
            """;
        Assert.Equal("0 false\n512 true\n1027 true false false\n0 true true\n512 true false\n",
            TestHarness.Run(source, mode));
    }
}
