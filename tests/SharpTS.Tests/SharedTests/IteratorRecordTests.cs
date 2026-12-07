using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public class IteratorRecordTests
{
    [Theory, ModeData]
    public void ForOfUsesTheIterableBoundByTheEnclosingLoop(ExecutionMode mode)
    {
        const string source = """
            function run() {
                let outerSteps = 0;
                const iterable = {
                    [Symbol.iterator]() { return this; },
                    next() { outerSteps++; return { value: 0, done: true }; }
                };
                let sum = 0;
                for (const iterable of [[7, 8]]) {
                    for (const value of iterable) sum += value;
                }
                for (const value of iterable) sum += value;
                console.log(sum, outerSteps);
            }
            run();
            """;
        Assert.Equal("15 1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ForOfUsesNextInstalledByTheLastComputedKey(ExecutionMode mode)
    {
        const string source = """
            function run() {
                const key = "ne" + "xt";
                let calls = 0;
                const iterable = {
                    [Symbol.iterator]() { return this; },
                    next() { return { value: 0, done: true }; },
                    [key]() { calls++; return { value: 9, done: calls > 1 }; }
                };
                let sum = 0;
                for (const v of iterable) sum = sum + v;
                console.log(sum, calls);
            }
            run();
            """;
        Assert.Equal("9 2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SumPreciseCapturesNextBeforeItReplacesItself(ExecutionMode mode)
    {
        const string source = """
            let index = 0;
            const iterator: any = {
                [Symbol.iterator]() { return this; },
                next() {
                    this.next = () => ({ value: 9, done: true });
                    return { value: index++, done: index > 3 };
                }
            };
            console.log(Math.sumPrecise(iterator));
            """;
        Assert.Equal("3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SpreadCapturesNextBeforeItReplacesItself(ExecutionMode mode)
    {
        const string source = """
            let index = 0;
            const iterator: any = {
                [Symbol.iterator]() { return this; },
                next() {
                    this.next = () => ({ value: 9, done: true });
                    return { value: index++, done: index > 3 };
                }
            };
            console.log([...iterator].join(","));
            """;
        Assert.Equal("0,1,2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SpreadCapturesNextGetterOncePerAcquisitionAndSkipsCompletedValue(ExecutionMode mode)
    {
        const string source = """
            let reads = 0;
            let current = 0;
            const iterator: any = {
                [Symbol.iterator]() { current = 0; return this; },
                get next() {
                    reads++;
                    return function() {
                        if (this !== iterator) throw new Error("receiver");
                        if (current === 3) {
                            return {
                                done: true,
                                get value() { throw new Error("completed value"); }
                            };
                        }
                        return { value: current++, done: false };
                    };
                }
            };
            function collect(...values: any[]): void {
                console.log(values.join(","));
            }
            console.log([...iterator].join(","));
            collect(...iterator);
            console.log(reads);
            """;
        Assert.Equal("0,1,2\n0,1,2\n2\n", TestHarness.Run(source, mode));
    }

    [Theory]
    [InlineData("[...iterator]")]
    [InlineData("collect(...iterator)")]
    public void SpreadCapturesNextGetterOncePerAcquisition(string expression)
    {
        string source = """
            let reads = 0;
            let current = 0;
            const iterator: any = {
                [Symbol.iterator]() { return this; },
                get next() {
                    reads++;
                    return function() {
                        if (this !== iterator || arguments.length !== 0) throw new Error("call contract");
                        if (current === 3) return { done: true, get value() { throw new Error("completed value"); } };
                        return { value: current++, done: false };
                    };
                }
            };
            function collect(...values: any[]): any[] { return values; }
            """ + "console.log(" + expression + ".join(',')); current = 0; console.log(" +
            expression + ".join(','), reads);";
        Assert.Equal("0,1,2\n0,1,2 2\n", TestHarness.Run(source, ExecutionMode.Interpreted));
        Assert.Equal("0,1,2\n0,1,2 2\n", TestHarness.RunCompiledStandalone(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void GenericIteratorRemainsStandalone()
    {
        const string source = """
            function run(n: number): number {
                let current: number = 0;
                const iterator: any = {
                    [Symbol.iterator]() { return this; },
                    next() { return { value: current++, done: current > n }; }
                };
                const alias: any = iterator;
                alias.next = alias.next;
                let sum = 0;
                for (const value of iterator) sum = sum + value;
                return sum;
            }
            console.log(run(10));
            """;
        Assert.Equal("45\n", TestHarness.RunCompiledStandalone(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Theory, ModeData]
    public void NextIsCapturedOnceAndReacquiredForEachLoop(ExecutionMode mode)
    {
        const string source = """
            let reads = 0;
            let current = 0;
            const iterator: any = {
                [Symbol.iterator]() { return this; },
                get next() {
                    reads++;
                    return function() {
                        if (this !== iterator) throw new Error("receiver");
                        return { value: current++, done: current > 3 };
                    };
                }
            };
            let sum = 0;
            for (const value of iterator) sum += value;
            for (const value of iterator) sum += value;
            console.log(sum, reads);
            """;
        Assert.Equal("3 2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReplacingNextDuringIterationDoesNotReplaceCapturedMethod(ExecutionMode mode)
    {
        const string source = """
            let current = 0;
            const iterator: any = {
                [Symbol.iterator]() { return this; },
                next() { return { value: current++, done: current > 3 }; }
            };
            let sum = 0;
            for (const value of iterator) {
                sum += value;
                iterator.next = () => ({ value: 999, done: true });
            }
            console.log(sum);
            console.log(iterator.next().value);
            """;
        Assert.Equal("3\n999\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReplacementBeforeAcquisitionIsHonored(ExecutionMode mode)
    {
        const string source = """
            const iterator: any = {
                [Symbol.iterator]() { return this; },
                next() { throw new Error("old method"); }
            };
            const alias: any = iterator;
            let current = 0;
            alias.next = () => ({ value: current++, done: current > 3 });
            let sum = 0;
            for (const value of iterator) sum += value;
            console.log(sum);
            """;
        Assert.Equal("3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StepFailureDoesNotCloseIterator(ExecutionMode mode)
    {
        const string source = """
            let closes = 0;
            const iterator: any = {
                [Symbol.iterator]() { return this; },
                next() { throw new Error("step"); },
                return() { closes++; return {}; }
            };
            try { for (const value of iterator) {} }
            catch (e: any) { console.log(e.message); }
            console.log(closes);
            """;
        Assert.Equal("step\n0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DonePrecedesValueAndCompletedValueIsNotRead(ExecutionMode mode)
    {
        const string source = """
            let step = 0;
            let log = "";
            const iterator: any = {
                [Symbol.iterator]() { return this; },
                next() {
                    step++;
                    return {
                        get done() { log += "d"; return step > 1; },
                        get value() { log += "v"; return 5; }
                    };
                }
            };
            let sum = 0;
            for (const value of iterator) sum += value;
            console.log(sum, log);
            """;
        Assert.Equal("5 dvd\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void PrimitiveResultIsTypeErrorWithoutClose(ExecutionMode mode)
    {
        const string source = """
            let closes = 0;
            const iterator: any = {
                [Symbol.iterator]() { return this; },
                next() { return 1; },
                return() { closes++; return {}; }
            };
            try { for (const value of iterator) { break; } }
            catch (e: any) { console.log(e.name); }
            console.log(closes);
            """;
        Assert.Equal("TypeError\n0\n", TestHarness.Run(source, mode));
    }
}
