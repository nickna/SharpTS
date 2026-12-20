# Interpreter async and typed-array performance

The revised interpreter had lower median times than main on all 14 targeted cases and won 41 of 42 paired rounds. At one million elements, indexed accumulation fell from 1.69 seconds to 70 ms, compared with 5.79 ms on Node.js. Node.js remained faster on every target. The [follow-up investigation](#follow-up-on-the-three-possible-regressions) compares the original PR and the revised loop dispatch separately.

Results compare [main at 98070e415](https://github.com/nickna/SharpTS/commit/98070e415176c0def9d7d4edf3b976949e96b04b) with [the revised interpreter at ceb67374a](https://github.com/nickna/SharpTS/commit/ceb67374aa4a2aaf88d65df17b4029f8d048f7f9). Each time is the median of three fresh process means in milliseconds. Negative changes mean less elapsed time. The last column divides updated time by Node.js time, with 1× at parity.

## Async and Promise workloads

Synchronous arithmetic and statement helpers now carry ValueTask results through dispatch. A simple async function returning its primitive parameter can settle a fresh intrinsic promise without a full activation. Promise.all still queues one job per fulfilled input, but it can skip the child promise for the intrinsic then method when no custom constructor or species is observable.

| Case | Input | Base ms | Updated ms | Node.js ms | Change | Updated / Node |
|---|---:|---:|---:|---:|---:|---:|
| `async-function-calls` | 100 | 0.30365 | 0.20526 | 0.0025987 | -32.4% | 78.99× |
| `async-function-calls` | 1,000 | 2.9627 | 1.9935 | 0.02468 | -32.7% | 80.77× |
| `async-resolved-await` | 100 | 0.27706 | 0.23244 | 0.0028259 | -16.1% | 82.25× |
| `async-resolved-await` | 1,000 | 2.6859 | 2.2663 | 0.026207 | -15.6% | 86.48× |
| `promise-all` | 100 | 0.37479 | 0.23333 | 0.0034606 | -37.7% | 67.42× |
| `promise-all` | 1,000 | 3.6908 | 2.2258 | 0.034526 | -39.7% | 64.47× |
| `promise-then-chain` | 100 | 0.32213 | 0.29349 | 0.0028414 | -8.9% | 103.29× |
| `promise-then-chain` | 1,000 | 3.1874 | 3.0126 | 0.027946 | -5.5% | 107.80× |

## Typed arrays

| Case | Input | Base ms | Updated ms | Node.js ms | Change | Updated / Node |
|---|---:|---:|---:|---:|---:|---:|
| `accumulate` | 100,000 | 157.89 | 7.4346 | 0.6651 | -95.3% | 11.18× |
| `accumulate` | 1,000,000 | 1689.3 | 69.954 | 5.7916 | -95.9% | 12.08× |
| `int32-kernel` | 100,000 | 87.389 | 12.355 | 0.31284 | -85.9% | 39.49× |
| `int32-kernel` | 1,000,000 | 899.86 | 109.27 | 2.9233 | -87.9% | 37.38× |
| `typed-arrays` | 100,000 | 87.887 | 12.009 | 0.42855 | -86.3% | 28.02× |
| `typed-arrays` | 1,000,000 | 919.58 | 126.83 | 3.1504 | -86.2% | 40.26× |

The interpreter checks the counted loop and all inputs before it starts. It specializes simple local stores, compound additions and reductions over one attached, non-shared Float64Array or Int32Array. Debugging, active cancellation tokens, pending callbacks, custom indexers, observable conversions and unproven bounds retain ordinary evaluation. The primitive async return shortcut also requires scope elision to be safe.

## Managed allocations

These are current-thread managed bytes per additional loop iteration, measured separately with tiered compilation disabled. Each slope is the difference between median allocations at 1,000 and 100 iterations divided by 900. Controls use the same arithmetic with a plain loop in an async function, optionally preceded by a single resolved await.

| Case | Base B/step | Updated B/step |
|---|---:|---:|
| `plainLoop` | 0 | 0 |
| `blockLoop` | 576 | 0 |
| `resumeThenLoop` | 576 | 0 |
| `asyncSequentialAwait` | 3,568 | 2,712 |
| `asyncFunctionCalls` | 4,632 | 2,664 |
| `promiseThenChain` | 4,616 | 4,040 |
| `promiseAllFanOut` | 3,408 | 776 |
| Aggregate repeated promises | 1,600 | 304 |
| Aggregate distinct promises | 1,696 | 304 |

The two aggregation rows subtract the corresponding input construction slopes from the Promise.all phase controls in [algorithms.ts](../../benchmarks/cross-runtime/scripts/lib/algorithms.ts). They include result storage and the final await. A direct call to `asyncIdentity` took 1,344 B before and 248 B after, including its fresh promise.

The synchronous control (`plainLoop`) stayed flat. In a separate check at 1,000 and 10,000 elements, `accumulate` allocated 8 bytes per element in both builds, including the Float64Array storage.

## Regression checks

These 11 controls ran in the same three rounds as the targets. The six-round comparison below used new processes and included the original PR as a third interpreter build.

| Case | Input | Base ms | Updated ms | Node.js ms | Change | Updated / Node |
|---|---:|---:|---:|---:|---:|---:|
| `bounded-arithmetic` | 100,000 | 27.791 | 25.776 | 0.062852 | -7.3% | 410.11× |
| `class-field-reuse` | 100,000 | 51.653 | 47.547 | 0.058651 | -8.0% | 810.67× |
| `class-method-reuse` | 100,000 | 100.17 | 99.377 | 0.058957 | -0.8% | 1685.60× |
| `class-construction` | 100,000 | 123.79 | 122.44 | 0.042844 | -1.1% | 2857.76× |
| `num-write` | 100,000 | 56.383 | 53.838 | 0.79052 | -4.5% | 68.10× |
| `num-read` | 100,000 | 28.86 | 27.298 | 0.048273 | -5.4% | 565.49× |
| `num-push` | 100,000 | 57.157 | 54.785 | 0.77326 | -4.1% | 70.85× |
| `array-methods` | 10,000 | 9.1186 | 9.2549 | 0.086004 | +1.5% | 107.61× |
| `closures` | 100,000 | 87.942 | 87.114 | 0.80225 | -0.9% | 108.59× |
| `count-primes` | 10,000 | 10.423 | 10.184 | 0.046576 | -2.3% | 218.66× |
| `fibonacci` | 20 | 0.059778 | 0.074149 | 0.047457 | +24.0% | 1.56× |

### Additional checks on the revised build

The two controls with higher medians in the table above each ran nine more times per interpreter build, alternating launch order. Across all 12 pairs, `array-methods` took 9.298 ms versus 9.716 ms on main (4.3% less, seven wins). The initial slowdown did not persist.

For `fibonacci(20)`, the revised median was 0.07370 ms versus 0.06951 ms on main (6.0% more, four wins). Process means varied from 0.0575 to 0.0797 ms on the revision and 0.0570 to 0.0827 ms on main. The function is recursive. The benchmark harness itself uses counted loops.

In six further rounds with all three builds, the revised Fibonacci median was 9.6% above main and 12.5% above the original PR. To isolate the function from the harness, I also ran eight warmed pairs against each build, using the method below with four groups of four batches and 1,200 calls per batch. The median paired change was −10.3% against main (six wins) and +5.3% against the original PR (three wins). The CLI slowdown remains unresolved. The direct calls did not consistently reproduce it across builds.

## Follow-up on the three possible regressions

The [original comparison](https://github.com/nickna/SharpTS/blob/3310a8f432e4be78fe1de5dc90e6022dbd89e9c7/docs/performance/interpreter-async-typed-loops.md#regression-checks) flagged three cases at 100,000 iterations. “Original change” compares the two builds’ median times over those seven rounds. For each follow-up, the table reports the median of the percentage changes **within pairs** and how often the original PR beat main.

| Case | Original change | Fresh CLI | Wins | Warmed calls | Wins |
|---|---:|---:|---:|---:|---:|
| `num-push` | +2.4% | -1.3% | 7/12 | -0.6% | 6/12 |
| `bounded-arithmetic` | +1.1% | +1.4% | 3/12 | -0.3% | 6/12 |
| `class-field-reuse` | +1.0% | -0.8% | 7/12 | -1.9% | 9/12 |

* **Fresh CLI** ran the stock benchmark 12 times per build, alternating which ran first. The first three rounds included Node.js. The remaining nine paired the two interpreter builds directly.
* **Warmed calls** used 12 fresh pairs of long-lived interpreter processes. Only the execution thread was pinned to the same performance core. Pinning the whole process in a pilot produced large timing swings, so those data are excluded. Each process parsed, checked and resolved the same workload functions once. After 1.8 seconds of warmup per case and build, the two processes took turns running five groups of four batches in ABBA or BAAB order. Batches used four calls for arithmetic and two for push or field access. Every result was checked. Each process contributed its median of ten batches to one pair. Median managed allocation per call matched between builds on all three workloads.

The arithmetic slowdown recurred in nine of 12 fresh CLI pairs. The warmed calls split evenly. Numeric push and class field access showed no consistent slowdown in either follow-up.

### Direct comparison of the fix

The interpreter checks typed-array eligibility once per loop. All three workloads take the ordinary `for` path and use a postfix step. The revised interpreter sends that step directly to `VisitPostfixIncrement`, skipping the general expression switch while retaining the same live operand lookup, conversions and writes. Other steps still use the general switch. The JIT listing for `ExecuteForSync` confirms a direct call to `EvaluatePostfixIncrement` on this path.

A separate trial ran main, the [original PR](https://github.com/nickna/SharpTS/commit/3310a8f432e4be78fe1de5dc90e6022dbd89e9c7) and the [revised PR](https://github.com/nickna/SharpTS/commit/ceb67374aa4a2aaf88d65df17b4029f8d048f7f9) in all six possible launch orders per case. These are median times in milliseconds from those six rounds. Changes compare the revised median to each earlier median.

| Case | Main | Original PR | Revised PR | vs main | vs original PR | Wins vs main | Wins vs original PR |
|---|---:|---:|---:|---:|---:|---:|---:|
| `num-push` | 55.750 | 56.224 | 53.618 | -3.8% | -4.6% | 5/6 | 6/6 |
| `bounded-arithmetic` | 27.705 | 26.949 | 24.391 | -12.0% | -9.5% | 6/6 | 6/6 |
| `class-field-reuse` | 47.722 | 49.646 | 46.324 | -2.9% | -6.7% | 6/6 | 6/6 |

The ranking of the original PR and main changed between batches, so these results do not establish that the typed-array change caused the earlier slowdowns. The revision beat the original PR in all 18 comparisons and main in 17 of 18. See the [individual launch times](interpreter-async-loop-trials.csv).

## Reproduction

Measurements used Windows x64, Intel Core i7-14700T, .NET SDK 10.0.405, .NET 10.0.16 and Node.js 22.23.2. The stock harness ran with 1,500 ms warmup and 800 ms sampling. The two interpreter builds and Node ran sequentially, rotating the first runtime each round. Process startup, compilation and validation are outside the timed samples. Short runs can vary with tiering and host load.

Build each revision separately. Use PowerShell 7 from the repository root and set the case and parameter for each row. The main workload names are `async-promises`, `int-arrays` and `typed-arrays`.

```powershell
dotnet build src/SharpTS/SharpTS.csproj -c Release
$env:SHARPTS_BENCH_WARMUP_MS = '1500'
$env:SHARPTS_BENCH_SAMPLE_MS = '800'
$env:SHARPTS_BENCH_CASE = 'async-function-calls'
$env:SHARPTS_BENCH_PARAM = '1000'
./benchmarks/cross-runtime/run-benchmarks.ps1 -NoBuild -NoSnapshot -Workloads async-promises -Runtimes interpreter,node -Launches 3
```

To replay the three-build trial, use `SHARPTS_BENCH_PARAM=100000` and the case names from the CSV. The scripts for `num-push`, `bounded-arithmetic` and `class-field-reuse` are `num-arrays.ts`, `arithmetic-loop.ts` and `classes.ts` respectively. For each row, run the three Release builds in the listed order, waiting for each process to exit. For example, with the paths to the three builds in PowerShell variables, the first row runs as follows.

```powershell
$env:SHARPTS_BENCH_CASE = 'num-push'
$env:SHARPTS_BENCH_PARAM = '100000'
foreach ($dll in $mainDll, $originalDll, $revisedDll) {
    dotnet $dll ./benchmarks/cross-runtime/scripts/num-arrays.ts
    if ($LASTEXITCODE) { throw "Benchmark failed for $dll" }
}
```

For allocations, parse, check and resolve the functions once, then call `ISharpTSCallable.CallV2` with prepared numeric arguments. Use the interpreter event-loop synchronization context, drain microtasks on the same thread and check the result. Measure `GC.GetAllocatedBytesForCurrentThread()` around each call and drain, with three warmups and five measured calls per input. See the [interpreter regression tests](../../tests/SharpTS.Tests/InterpreterTests) for focused allocation and behavior checks.
