# Small compiled async workloads

These runs compare the [previous compiler](https://github.com/nickna/SharpTS/commit/a52122291df7901213764b04bbe95e5f43d42cef), the [updated compiler](https://github.com/nickna/SharpTS/commit/b1212eef412801d5f7a2401396f29ae70eff1745) and Node.js. Times are microseconds per completed call, including the driver's await. Each cell is the median of three fresh process means. A ratio below 1 means SharpTS completed the call faster than Node. [Raw process means in milliseconds](small-compiled-async-trials.csv) show the variation between launches.

## Time per call

| Workload | Input | Previous µs | Updated µs | Node.js µs | Time saved | Updated / Node |
|---|---:|---:|---:|---:|---:|---:|
| async-reused | 10 | 1.6717 | 0.4092 | 0.3275 | 75.5% | 1.25× |
| async-reused | 100 | 4.5457 | 1.7056 | 2.4176 | 62.5% | 0.71× |
| async-reused | 1000 | 37.5626 | 14.1439 | 24.1676 | 62.3% | 0.59× |
| then-literal | 10 | 3.8253 | 0.5700 | 0.3418 | 85.1% | 1.67× |
| then-literal | 100 | 7.2583 | 1.7385 | 2.5101 | 76.0% | 0.69× |
| then-literal | 1000 | 37.1558 | 12.5566 | 27.1856 | 66.2% | 0.46× |
| async-resolved-await | 10 | 1.6278 | 0.4200 | 0.3873 | 74.2% | 1.08× |
| async-resolved-await | 100 | 2.2658 | 1.8212 | 2.7875 | 19.6% | 0.65× |
| async-resolved-await | 1000 | 14.9213 | 14.8865 | 29.2106 | 0.2% | 0.51× |
| async-function-calls | 10 | 1.5889 | 0.4191 | 0.3455 | 73.6% | 1.21× |
| async-function-calls | 100 | 2.5203 | 1.8055 | 2.7099 | 28.4% | 0.67× |
| async-function-calls | 1000 | 14.7304 | 14.8898 | 26.2939 | -1.1% | 0.57× |
| promise-then-chain | 10 | 3.8036 | 0.5497 | 0.3536 | 85.5% | 1.55× |
| promise-then-chain | 100 | 5.4217 | 1.7965 | 2.9080 | 66.9% | 0.62× |
| promise-then-chain | 1000 | 23.5088 | 12.6395 | 29.2951 | 46.2% | 0.43× |
| promise-all | 10 | 3.1817 | 0.4799 | 0.5304 | 84.9% | 0.90× |
| promise-all | 100 | 4.3030 | 0.9345 | 3.6936 | 78.3% | 0.25× |
| promise-all | 1000 | 10.4873 | 4.5215 | 35.6714 | 56.9% | 0.13× |

At 10 operations the updated compiler reduced median time by 73.6–85.5% across these six workloads. It led Node on Promise.all. Node led on both chains and the three serial cases, with resolved awaits closest at 1.08× Node time. At 100 and 1,000 operations all six compiled medians were lower than Node's. The changes of +1.1% for 1,000 async function calls and −0.2% for 1,000 resolved awaits are smaller than the variation between launches. These are local measurements of numeric microbenchmarks.

## Pending awaits

The two-argument `$Runtime.AwaitValueToTask` now returns the normalized source task. The second argument says whether the async caller can queue its reaction immediately. When the task is pending, settlement posts one reaction to the same FIFO. Only that job restores spills and consumes the result. A worker settling a task posts through the captured event-loop context. Hosted callers, generators and iterator helpers retain their task-based scheduling contract.

The following probe isolates [#4244](https://github.com/nickna/SharpTS/issues/4244). Values are managed bytes for **1,000 inputs**, split between preparation and settlement plus draining. The helper-only rows exclude caller registration. The caller rows include registration, the emitted state machine, and guest arithmetic.

| Probe | Previous bytes | Updated bytes |
|---|---:|---:|
| Helper, already fulfilled | 0 + 0 | 0 + 0 |
| Helper, pending | 192,000 + 64,000 | 0 + 0 |
| Helper, pending with handler already marked | 152,000 + 64,000 | 0 + 0 |
| Full caller, already fulfilled | 216,000 + 24,000 | 216,000 + 24,000 |
| Full caller, pending | 344,000 + 88,000 | 152,000 + 88,000 |

Use a fresh array of 1,000 preconstructed `TaskCompletionSource<object>` instances, a preboxed number and preallocated result storage per sample. For the marked control, call `NotifyPromiseRejectionHandler` before sampling. For the caller, compile the following function and invoke it once per input. After all calls, fulfill any pending sources, verify the caller tasks are still pending, drain once and check every result.

```ts
async function consume(p: Promise<number>): Promise<number> {
    return 1 + await p;
}
```

The helper-only numbers describe warmed managed allocation. They exclude weak table growth outside the sample and do not measure native storage. With one outstanding caller at a time and a drain after every settlement, 1,000 full calls used 497,792 bytes previously and 240,000 after the change. This serial case can reuse a weak handle once the preceding task succeeds. Pending and rejected tasks must remain marked if subsequently observed.

## Guest allocations

The following per-call figures exclude the driver's handling of the returned promise. The first number is allocation through returning the task, the second is allocation during the drain. The literal callback now matches the captured callback at every size. The private reused Promise still costs 104 more bytes per invocation than the in-loop producer.

| Guest method | Input | Previous bytes | Updated bytes |
|---|---:|---:|---:|
| asyncSequentialAwait | 10 | 224 + 24 | 224 + 24 |
| asyncSequentialAwait | 100 | 224 + 24 | 224 + 24 |
| asyncSequentialAwait | 1000 | 224 + 24 | 224 + 24 |
| asyncFunctionCalls | 10 | 224 + 24 | 224 + 24 |
| asyncFunctionCalls | 100 | 224 + 24 | 224 + 24 |
| asyncFunctionCalls | 1000 | 224 + 24 | 224 + 24 |
| promiseThenChain | 10 | 1216 + 88 | 760 + 88 |
| promiseThenChain | 100 | 3080 + 88 | 2624 + 88 |
| promiseThenChain | 1000 | 17488 + 88 | 17032 + 88 |
| promiseAllFanOut | 10 | 848 + 112 | 656 + 112 |
| promiseAllFanOut | 100 | 2712 + 112 | 2520 + 112 |
| promiseAllFanOut | 1000 | 17120 + 112 | 16928 + 112 |
| awaitReady | 10 | 328 + 24 | 328 + 24 |
| awaitReady | 100 | 328 + 24 | 328 + 24 |
| awaitReady | 1000 | 328 + 24 | 328 + 24 |
| thenLiteral | 10 | 1480 + 88 | 760 + 88 |
| thenLiteral | 100 | 5504 + 88 | 2624 + 88 |
| thenLiteral | 1000 | 41512 + 88 | 17032 + 88 |

## Reproduction

Windows x64, .NET SDK 10.0.405, runtime 10.0.16 and Node.js 22.23.2. Build each compiler in Release. Compile [async-promises.ts](../../benchmarks/cross-runtime/scripts/async-promises.ts) and the controls below using `--compile` with `--verify`. Use [benchAsync](../../benchmarks/cross-runtime/scripts/lib/bench.ts) unchanged. Run each compiled DLL with `dotnet` and the TypeScript with `node --no-warnings --experimental-strip-types`. Set `SHARPTS_BENCH_CASE` and `SHARPTS_BENCH_PARAM` to one row per launch, `SHARPTS_BENCH_WARMUP_MS=1500` and `SHARPTS_BENCH_SAMPLE_MS=800`. Rotate the starting runtime each round. The driver checks the result before and after sampling. Process startup and compilation are outside the timed region.

For the controls, save this driver beside `async-promises.ts`.

```ts
import { benchAsync } from "./lib/bench.ts";

async function awaitReady(n: number): Promise<number> {
    const ready = Promise.resolve(7);
    let sum: number = 0;
    for (let i: number = 0; i < n; i++) sum = sum + await ready;
    return sum;
}

async function thenLiteral(n: number): Promise<number> {
    let chain: Promise<number> = Promise.resolve(0);
    for (let i: number = 0; i < n; i++) chain = chain.then((sum: number): number => sum + 1);
    return await chain;
}

async function main(): Promise<void> {
    const params: number[] = [10, 100, 1000];
    for (let p: number = 0; p < params.length; p++) {
        const n: number = params[p];
        await benchAsync("async-reused", n, () => awaitReady(n), n * 7);
        await benchAsync("then-literal", n, () => thenLiteral(n), n);
    }
}
main();
```

For the allocation probes only, set `DOTNET_TieredCompilation=0`. Load each verified guest assembly without running its entry point. Bind the methods by delegate, prebox inputs and take `GC.GetAllocatedBytesForCurrentThread()` deltas before the call, on return and after `$Runtime.ProcessMicrotasks()`. Check completion and checksums outside the sample. Use four warmups and the median of five measurements.
