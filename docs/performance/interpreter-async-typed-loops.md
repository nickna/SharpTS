# Interpreter async and typed-array performance

All 14 targeted cases had lower median times. The updated interpreter was faster in 41 of 42 paired rounds. At one million elements, indexed accumulation fell from 1.82 seconds to 75.7 ms, compared with 6.29 ms on Node.js. The largest async gain was 40.9% on Promise.all at 1,000 inputs. The interpreter still took 64–106 times as long as Node.js across these async workloads.

Results compare [main at 98070e415](https://github.com/nickna/SharpTS/commit/98070e415176c0def9d7d4edf3b976949e96b04b) with the updated Release interpreter. Each time is the median of three fresh process means per case and input. Negative changes mean less elapsed time. The last column divides updated time by Node.js time, with 1× at parity.

## Async and Promise workloads

Synchronous arithmetic and statement helpers now carry ValueTask results through dispatch. A simple async function returning its primitive parameter can settle a fresh intrinsic promise without a full activation. Promise.all still queues one job per fulfilled input, but it can skip the child promise for the intrinsic then method when no custom constructor or species is observable.

| Case | Input | Base ms | Updated ms | Node.js ms | Change | Updated / Node |
|---|---:|---:|---:|---:|---:|---:|
| `async-function-calls` | 100 | 0.34851 | 0.23607 | 0.0029696 | -32.3% | 79.50× |
| `async-function-calls` | 1,000 | 2.9815 | 2.0463 | 0.025075 | -31.4% | 81.61× |
| `async-resolved-await` | 100 | 0.28428 | 0.23004 | 0.0028888 | -19.1% | 79.63× |
| `async-resolved-await` | 1,000 | 2.7168 | 2.4104 | 0.028289 | -11.3% | 85.21× |
| `promise-all` | 100 | 0.41211 | 0.26225 | 0.0037693 | -36.4% | 69.57× |
| `promise-all` | 1,000 | 3.6988 | 2.1859 | 0.033974 | -40.9% | 64.34× |
| `promise-then-chain` | 100 | 0.34156 | 0.31806 | 0.0030131 | -6.9% | 105.56× |
| `promise-then-chain` | 1,000 | 3.2511 | 2.9851 | 0.028518 | -8.2% | 104.67× |

## Typed arrays

| Case | Input | Base ms | Updated ms | Node.js ms | Change | Updated / Node |
|---|---:|---:|---:|---:|---:|---:|
| `accumulate` | 100,000 | 166.74 | 7.8797 | 0.7641 | -95.3% | 10.31× |
| `accumulate` | 1,000,000 | 1816.6 | 75.698 | 6.2851 | -95.8% | 12.04× |
| `int32-kernel` | 100,000 | 99.449 | 12.253 | 0.33516 | -87.7% | 36.56× |
| `int32-kernel` | 1,000,000 | 975.31 | 135.19 | 3.1747 | -86.1% | 42.58× |
| `typed-arrays` | 100,000 | 97.944 | 13.382 | 0.45427 | -86.3% | 29.46× |
| `typed-arrays` | 1,000,000 | 993.1 | 138.11 | 3.3972 | -86.1% | 40.65× |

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

| Case | Input | Base ms | Updated ms | Node.js ms | Change | Updated / Node |
|---|---:|---:|---:|---:|---:|---:|
| `bounded-arithmetic` | 100,000 | 30.246 | 30.778 | 0.069988 | +1.8% | 439.76× |
| `class-field-reuse` | 100,000 | 54.608 | 55.276 | 0.065536 | +1.2% | 843.45× |
| `class-method-reuse` | 100,000 | 111.64 | 111.35 | 0.063627 | -0.3% | 1749.99× |
| `class-construction` | 100,000 | 138.66 | 137.11 | 0.047732 | -1.1% | 2872.50× |
| `num-write` | 100,000 | 62.832 | 62.014 | 0.8514 | -1.3% | 72.84× |
| `num-read` | 100,000 | 35.356 | 32.376 | 0.0538 | -8.4% | 601.79× |
| `num-push` | 100,000 | 61.539 | 62.856 | 0.83145 | +2.1% | 75.60× |
| `array-methods` | 10,000 | 14.294 | 13.226 | 0.14547 | -7.5% | 90.92× |
| `closures` | 100,000 | 107.21 | 98.641 | 0.90864 | -8.0% | 108.56× |
| `count-primes` | 10,000 | 11.483 | 11.463 | 0.048735 | -0.2% | 235.21× |
| `fibonacci` | 20 | 0.076814 | 0.077275 | 0.05041 | +0.6% | 1.53× |

An earlier version passed the loop completion by reference to the typed-array helper. The resulting JIT code stored the completion on the stack during ordinary loops. The final version passes a separate result back, allowing the JIT to keep the ordinary completion in registers. I verified the change with `DOTNET_JitDisasm=SharpTS.Execution.Interpreter:ExecuteForSync` and repeated the timings above.

I ran four more pairs for the five controls flagged during development and for every control with a higher median time in the final three rounds. The two builds alternated which ran first. The table below uses all seven launches per build.

| Case | Base median ms | Updated median ms | Change | Updated wins | Base range ms | Updated range ms |
|---|---:|---:|---:|---:|---:|---:|
| `bounded-arithmetic` | 29.786 | 30.119 | +1.1% | 1/7 | 28.387–31.258 | 29.266–31.379 |
| `class-field-reuse` | 54.707 | 55.276 | +1.0% | 3/7 | 54.293–56.869 | 53.462–55.867 |
| `closures` | 97.892 | 96.317 | -1.6% | 5/7 | 95.003–162.82 | 94.905–102.13 |
| `fibonacci` | 0.076814 | 0.075839 | -1.3% | 4/7 | 0.07354–0.081511 | 0.073296–0.08003 |
| `num-push` | 61.403 | 62.856 | +2.4% | 2/7 | 59.678–61.806 | 60.301–109.88 |
| `num-read` | 32.938 | 32.393 | -1.7% | 3/7 | 31.455–40.084 | 31.589–34.013 |
| `num-write` | 63.024 | 62.014 | -1.6% | 5/7 | 60.342–63.804 | 61.068–63.177 |

Four of the seven controls had lower medians. Numeric array push took 2.4% longer, bounded arithmetic 1.1% longer and class field access 1.0% longer. The ranges overlap, but the updated arithmetic loop lost six of seven pairs. Treat these as possible small regressions. The samples are too small to establish their cause.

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

For allocations, parse, check and resolve the functions once, then call `ISharpTSCallable.CallV2` with prepared numeric arguments. Use the interpreter event-loop synchronization context, drain microtasks on the same thread and check the result. Measure `GC.GetAllocatedBytesForCurrentThread()` around each call and drain, with three warmups and five measured calls per input. See the [interpreter regression tests](../../tests/SharpTS.Tests/InterpreterTests) for focused allocation and behavior checks.
