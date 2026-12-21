using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class ArrayFromAsyncTests
{
    [Theory, ModeData]
    public void DirectDynamicAndDetachedCallsReturnPromises(ExecutionMode mode)
    {
        const string source = """
            async function run() {
                const values = Array.fromAsync([Promise.resolve(1), Promise.resolve(2)]);
                console.log(values instanceof Promise, (await values).join(","));
                const key: string = "fromAsync";
                const collect: any = (Array as any)[key];
                console.log(typeof collect, collect.length, collect.name);
                console.log((await collect("a😀b")).length);
                console.log((await (Array as any)[key](new Set([5, 6]))).join(","));
            }
            run();
            """;
        Assert.Equal("true 1,2\nfunction 1 fromAsync\n3\n5,6\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SyncIterationPullsLazilyAndAwaitsEachMapper(ExecutionMode mode)
    {
        const string source = """
            const log: string[] = [];
            function* input() {
                log.push("next0");
                yield Promise.resolve(3);
                log.push("next1");
                yield Promise.resolve(5);
                log.push("done");
            }
            async function run() {
                const result = Array.fromAsync(input(), async function(this: any, value: number, index: number) {
                    log.push("map" + index);
                    await Promise.resolve(0);
                    log.push("end" + index);
                    return this.base + value + index;
                }, { base: 10 });
                log.push("returned");
                console.log((await result).join(","));
                console.log(log.join(","));
            }
            run();
            """;
        Assert.Equal("13,16\nnext0,returned,map0,end0,next1,map1,end1,done\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void AsyncIteratorWinsAndItsValuesPassThroughUntilMapped(ExecutionMode mode)
    {
        const string source = """
            const promised = Promise.resolve(42);
            const source: any = {
                get [Symbol.iterator]() { throw new Error("unexpected sync lookup"); },
                [Symbol.asyncIterator]() {
                    let i = 0;
                    return { next() {
                        return Promise.resolve({ value: promised, done: i++ > 0 });
                    } };
                }
            };
            async function* more() { yield Promise.resolve(2); yield 4; }
            async function run() {
                const plain = await Array.fromAsync(source);
                console.log(plain.length, plain[0] === promised);
                const mapped = await Array.fromAsync(source, (value: any) => {
                    console.log(value === promised);
                    return value;
                });
                console.log(mapped[0]);
                console.log((await Array.fromAsync(more())).join(","));
            }
            run();
            """;
        Assert.Equal("1 true\ntrue\n42\n2,4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ArrayLikeSnapshotsLengthButReadsEachIndexAfterMapping(ExecutionMode mode)
    {
        const string source = """
            let reads = 0;
            const input: any = {
                get length() { reads++; return 3.9; },
                0: { then(resolve: any) { console.log("then"); resolve(1); } },
                1: 2
            };
            async function run() {
                const output = await Array.fromAsync(input, async (item: any, index: number) => {
                    if (index === 0) {
                        input[1] = Promise.resolve(8);
                        input[3] = 9;
                    }
                    return item;
                });
                console.log(reads, output.length, output.join(","), 2 in output, output[2] === undefined);
                const array = [4];
                const copy = Array.fromAsync(array);
                array[0] = 5;
                array.push(6);
                console.log((await copy).join(","));
            }
            run();
            """;
        Assert.Equal("then\n1 3 1,8, true true\n4,6\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SyncAdoptionAndIteratorConsumptionUseSeparatePromiseJobs(ExecutionMode mode)
    {
        const string source = """
            async function run() {
                const log: string[] = [];
                const result = Array.fromAsync([1], (value: number) => {
                    log.push("map");
                    return value;
                });
                Promise.resolve(0).then(() => log.push("tick")).then(() => log.push("tick2"));
                await result;
                console.log(log.join(","));
            }
            run();
            """;
        Assert.Equal("tick,map,tick2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ArrayLikePrimitiveAndStrictMapperUseCorrectReceivers(ExecutionMode mode)
    {
        const string source = """
            async function run() {
                const proto: any = Symbol.prototype;
                try {
                    proto.length = 1;
                    proto[0] = 7;
                    const result = await Array.fromAsync(Symbol() as any, async function(this: any, item: any) {
                        "use strict";
                        console.log(this === null);
                        return item;
                    }, null);
                    console.log(result.join(","));
                } finally {
                    delete proto.length;
                    delete proto[0];
                }
            }
            run();
            """;
        Assert.Equal("true\n7\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void BoundMapperKeepsNullAndSloppyMappersBoxPrimitiveReceivers(ExecutionMode mode)
    {
        const string source = """
            async function run() {
                const strict = async function(this: any, n: number) { "use strict"; return this === null; };
                const bound: any = strict.bind(null);
                console.log((await Array.fromAsync([1], bound, {}))[0]);
                const sloppy = function(this: any, n: number) { return typeof this; };
                const asyncSloppy = async function(this: any, n: number) { return typeof this; };
                console.log((await Array.fromAsync([1], sloppy, 1))[0]);
                console.log((await Array.fromAsync([1], asyncSloppy, 1))[0]);
            }
            run();
            """;
        Assert.Equal("true\nobject\nobject\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ConstructorReceivesLengthOnlyForArrayLikes(ExecutionMode mode)
    {
        const string source = """
            function Collector(...args) {
                console.log("construct", args.length, args[0]);
            }
            async function run() {
                const first = await Array.fromAsync.call(Collector, [1, 2]);
                console.log(first instanceof Collector, first.length, first[1]);
                const second = await Array.fromAsync.call(Collector, { 0: 3, length: 1 });
                console.log(second instanceof Collector, second.length, second[0]);
                console.log(Array.isArray(await Array.fromAsync.call({}, [])));
            }
            run();
            """;
        Assert.Equal("construct 0 undefined\ntrue 2 2\nconstruct 1 1\ntrue 1 3\ntrue\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void ValidationAndEarlyThrowsRejectThePromise(ExecutionMode mode)
    {
        const string source = """
            const marker = {};
            const input = { get [Symbol.asyncIterator]() { console.log("lookup"); throw marker; } };
            async function run() {
                const invalid = Array.fromAsync(input, null);
                console.log(invalid instanceof Promise);
                try { await invalid; } catch (e) { console.log(e instanceof TypeError); }
                const failed = Array.fromAsync(input);
                console.log(failed instanceof Promise);
                try { await failed; } catch (e) { console.log(e === marker); }
                try { await Array.fromAsync(null); } catch (e) { console.log(e instanceof TypeError); }
                try { await Array.fromAsync({ [Symbol.asyncIterator]: 1 }); }
                catch (e) { console.log(e instanceof TypeError); }
                try { await Array.fromAsync({ length: 4294967296 }); }
                catch (e) { console.log(e instanceof RangeError); }
            }
            run();
            """;
        Assert.Equal("true\ntrue\nlookup\ntrue\ntrue\ntrue\ntrue\ntrue\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void MappingFailuresCloseIteratorsAndKeepTheOriginalError(ExecutionMode mode)
    {
        const string source = """
            const marker = {};
            function* sync() {
                try { yield 1; console.log("extra pull"); }
                finally { console.log("sync close"); }
            }
            const asyncInput = {
                [Symbol.asyncIterator]() { return {
                    next() { return { done: false, value: 1 }; },
                    async return() {
                        await Promise.resolve(0);
                        console.log("async close");
                        throw new Error("cleanup");
                    }
                }; }
            };
            async function run() {
                try { await Array.fromAsync(sync(), () => { throw marker; }); }
                catch (e) { console.log(e === marker); }
                try { await Array.fromAsync(asyncInput, () => Promise.reject(marker)); }
                catch (e) { console.log(e === marker); }
            }
            run();
            """;
        Assert.Equal("sync close\ntrue\nasync close\ntrue\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void RejectedSyncValueClosesButRejectedAsyncStepDoesNot(ExecutionMode mode)
    {
        const string source = """
            const marker = {};
            function* input() {
                try { yield Promise.reject(marker); }
                finally { console.log("closed"); }
            }
            async function run() {
                try { await Array.fromAsync(input()); }
                catch (e) { console.log(e === marker); }
                try {
                    await Array.fromAsync({ [Symbol.asyncIterator]() { return {
                        next() { return Promise.reject(marker); },
                        return() { console.log("unexpected close"); return { done: true }; }
                    }; } });
                } catch (e) { console.log(e === marker); }
            }
            run();
            """;
        Assert.Equal("closed\ntrue\ntrue\n", TestHarness.RunUnchecked(source, mode));
    }
}
