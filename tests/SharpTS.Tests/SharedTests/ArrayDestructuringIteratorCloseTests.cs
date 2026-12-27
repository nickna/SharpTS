using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class ArrayDestructuringIteratorCloseTests
{
    [Theory, ModeData]
    public void AwaitedSourceIsEvaluatedOnceAndClosedAfterTheLastBinding(ExecutionMode mode)
    {
        const string source = """
            function* items() {
                try { yield 3; yield 4; console.log("extra"); }
                finally { console.log("close"); }
            }
            async function source() {
                console.log("source");
                return items();
            }
            async function main() {
                const [left, right] = await source();
                console.log(left, right);
            }
            main();
            """;
        Assert.Equal("source\nclose\n3 4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void YieldedSourceBindsTheResumedValue(ExecutionMode mode)
    {
        const string source = """
            function* read() {
                const [first] = yield "send";
                yield first;
            }
            const iterator = read();
            console.log(iterator.next().value);
            console.log(iterator.next([7, 8]).value);
            """;
        Assert.Equal("send\n7\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FixedBindingsCloseAfterTheLastYieldWhileRestExhaustsTheGenerator(ExecutionMode mode)
    {
        const string source = """
            const log: any[] = [];
            const pair: any = [1, 2];
            pair[Symbol.iterator] = function*() {
                try {
                    yield 6;
                    yield 7;
                    log.push("extra");
                } finally { log.push("close"); }
            };
            { const [left, right] = pair; log.push(left, right); }
            console.log(log.join(","));
            log.length = 0;
            { const [first, ...rest] = pair; log.push(first, rest.join(",")); }
            console.log(log.join(","));
            """;
        Assert.Equal("close,6,7\nextra,close,6,7\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RepeatedBindingsUseTheLiveIteratorAndCaptureFreshLocals(ExecutionMode mode)
    {
        const string source = """
            const pair: any = [1, 2];
            const saved: (() => number)[] = [];
            let reads = 0;
            let closes = 0;
            function source() { reads++; return pair; }
            for (let i = 0; i < 3; i++) {
                const [left, right] = source();
                saved.push(() => left * 10 + right);
                if (i === 0) pair[0] = 3;
                if (i === 1) {
                    pair[Symbol.iterator] = function*() {
                        try { yield 6; yield 7; }
                        finally { closes++; }
                    };
                }
            }
            console.log(saved[0](), saved[1](), saved[2](), reads, closes);
            """;
        Assert.Equal("12 32 67 3 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LaterIteratorStepsSeeEarlierBindingsBeforeClose(ExecutionMode mode)
    {
        const string source = """
            function run() {
                const pair: any = [1, 2];
                const log: number[] = [];
                pair[Symbol.iterator] = function*() {
                    try { yield 4; yield left + 1; }
                    finally { log.push(right); }
                };
                const [left, right] = pair;
                console.log(left, right, log.join(","));
            }
            run();
            """;
        Assert.Equal("4 5 5\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void TypedParameterFallsBackToTheActualIterable(ExecutionMode mode)
    {
        const string source = """
            function read(pair: number[]) {
                const [left, right] = pair;
                console.log(left, right);
            }
            function* items() {
                try { yield 3; yield 4; console.log("extra"); }
                finally { console.log("close"); }
            }
            read([1, 2]);
            read(items() as any);
            """;
        Assert.Equal("1 2\nclose\n3 4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void TypedBindingUsesTheRuntimeIteratorAndRunsDefaultsBeforeClosing(ExecutionMode mode)
    {
        const string source = """
            const log: any[] = [];
            function fallback() { log.push("default"); return 9; }
            function read(pair: number[]) {
                const [left, right = fallback()] = pair;
                log.push(left, right);
            }
            read([1, 2]);
            const pair = [3, 4];
            const alias: any = pair;
            alias[Symbol.iterator] = function*() {
                try { yield 6; yield undefined; log.push("extra"); }
                finally { log.push("close"); }
            };
            read(pair);
            console.log(log.join(","));
            """;
        Assert.Equal("1,2,default,close,6,9\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void AssignmentSkipsElidedValuesAndClosesOnceWithoutProbingForDone(ExecutionMode mode)
    {
        const string source = """
            const log: string[] = [];
            const pair: any = [1, 2];
            let steps = 0;
            pair[Symbol.iterator] = () => ({
                next() {
                    const step = ++steps;
                    log.push("next" + step);
                    return {
                        done: step > 2,
                        get value() { log.push("value" + step); return step; }
                    };
                },
                return() { log.push("return"); return {}; }
            });
            let second = 0;
            const result = [, second] = pair;
            console.log(result === pair, second, log.join(","));
            """;
        Assert.Equal("true 2 next1,next2,value2,return\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void EmptyPatternClosesWithoutSteppingAndExhaustedIteratorIsNotClosed(ExecutionMode mode)
    {
        const string source = """
            const source: any = [1];
            let steps = 0;
            let closes = 0;
            source[Symbol.iterator] = () => ({
                next() { steps++; return { value: 6, done: steps > 1 }; },
                return() { closes++; return {}; }
            });
            const [] = source;
            console.log(steps, closes);
            const [first, second = 7, third = 8] = source;
            console.log(first, second, third, steps, closes);
            """;
        Assert.Equal("0 1\n6 7 8 2 1\n", TestHarness.Run(source, mode));
    }
}
