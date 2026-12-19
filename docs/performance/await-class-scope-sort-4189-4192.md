# Async sums, class receivers, interpreter scopes and record sorting

The largest improvement came from skipping construction of private class instances. At 1,000 calls the inherited method took 0.53 µs, down from 5.54 µs, versus 1.08 µs on Node.js. The base implementation still took 19% longer than Node. The interpreter remains the largest gap even after removing 16.9 MB of allocation per call in the dispatch workload.

## Focused results

Values are milliseconds per invocation. Each cell is the median of three fresh process means, extended to nine for sort. Change compares the two SharpTS medians. The last column divides the new median by Node’s median, so 1.00× is parity. The `brainfuck` row uses the interpreter. All other rows use compiled SharpTS.

| Case | Input | [Base](https://github.com/nickna/SharpTS/commit/b7e5e098523bd25326a3420061a2c1f573c7381c) | Updated | Node.js | Change | Updated / Node |
|---|---:|---:|---:|---:|---:|---:|
| async-function-calls | 100 | 0.0089961 | 0.0083228 | 0.0024867 | −7.5% | 3.35× |
| async-function-calls | 1,000 | 0.064321 | 0.0569791 | 0.0245267 | −11.4% | 2.32× |
| async-resolved-await | 100 | 0.008995 | 0.0080827 | 0.002622 | −10.1% | 3.08× |
| async-resolved-await | 1,000 | 0.0619344 | 0.056342 | 0.0257306 | −9.0% | 2.19× |
| class-method-inheritance-base | 1,000 | 0.0055467 | 0.0005365 | 0.0004513 | −90.3% | 1.19× |
| class-method-inherited | 1,000 | 0.0055398 | 0.0005313 | 0.0010834 | −90.4% | 0.49× |
| class-method-override | 1,000 | 0.0055422 | 0.0005371 | 0.0011163 | −90.3% | 0.48× |
| class-method-super | 1,000 | 0.0055538 | 0.0005251 | 0.0011503 | −90.5% | 0.46× |
| class-method-reuse | 1,000 | 0.0005387 | 0.0005326 | 0.0004555 | −1.1% | 1.17× |
| brainfuck | 50 | 56.14452 | 51.569725 | 0.0807383 | −8.1% | 638.73× |
| sort | 100 | 0.0121842 | 0.0118175 | 0.008885 | −3.0% | 1.33× |
| sort | 1,000 | 0.1761145 | 0.1748642 | 0.2239362 | −0.7% | 0.78× |
| sort | 10,000 | 2.5486971 | 2.5325089 | 2.997918 | −0.6% | 0.84× |

The updated build won 48 of the 57 matched rounds in this table against the base build. The 100-element sort improved in eight of nine rounds, though its range of 10.75–12.22 µs overlaps the original 11.28–12.74 µs. The first three rounds suggested gains of 3–7% for the two larger sorts. The nine-round medians show less than 1% change at both sizes, preserving the lead over Node.

## Regression checks

One default-budget pass over 48 workloads produced 336 matched inputs. Compiled SharpTS met or beat Node on 236 of them. The geometric mean of the time ratios was 0.615× and the median was 0.736×. The original three-launch run had 228 wins and a geometric mean of 0.656×. Different launch counts and normal variation limit the precision of this comparison. Use the paired rows above to assess the changes.

The default 100 ms warmup and 300 ms sample sometimes include changes of JIT tier. For example, the full pass measured 0.448 ms for 1,000 resolved awaits, 7% above the previous baseline. Three new rounds of the entire async driver with the same short budgets gave 0.477 ms for the original and 0.261 ms for the update, with the update ahead in all three rounds. The longer isolated measurements above had much less variation.

I flagged each input where the updated time exceeded the slowest of the three original measurements by more than 10%. Of 17 flags, three still had a median slowdown above 10% in three fresh, isolated rounds at the default budgets. Those differences disappeared in three rounds with 1,500 ms warmup and 800 ms sampling. The threshold is a screening rule. Smaller changes and differences specific to short runs remain possible.

| Case | Input | Short change | Longer base ms | Longer updated ms | Longer change |
|---|---:|---:|---:|---:|---:|
| set-operations | 100 | +15.7% | 0.0023411 | 0.0023401 | −0.04% |
| allocation-partitions-workers-1 | 8,193 | +13.7% | 0.0606901 | 0.0576197 | −5.1% |
| worker-atomics-contended | 1 | +11.4% | 0.5760346 | 0.5687806 | −1.3% |

The Release regression selection covered async functions, promises, sort, classes, closures, loops and lexical scopes. It passed 12,025 of 12,027 tests on the first run. The two failures exercised `child_process.execSync("sort")` in both execution modes. The inherited Windows PATH was over 13,000 characters and `cmd.exe` could not locate `sort.exe`. Both passed alongside the 201 focused tests with a shorter PATH scoped to that test process.

## What changed

### [#4189](https://github.com/nickna/SharpTS/issues/4189) · Numeric sums across await

Both [async loops](../../benchmarks/cross-runtime/scripts/lib/algorithms.ts) now keep the sum in a double field across suspension. The emitted `MoveNext` methods have no left-operand spill for the update. A non-double result restores the previous value to the ordinary local and uses JavaScript addition for that iteration and every remaining one. The await still schedules a continuation. Captured bindings and loops with observable intermediate reads keep the original path.

Both loops returned 4,950 at 100 and 499,500 at 1,000. Per-call allocation fell from 17,048 to 14,672 bytes at 100 and from 168,248 to 144,272 bytes at 1,000. That removes 24 bytes per step at a fixed cost of 24 bytes per call. The remaining growth is 144 bytes per step.

### [#4190](https://github.com/nickna/SharpTS/issues/4190) · Private class receivers

For a proven numeric field-copy constructor and a private receiver, the emitted loop initializes its field locals directly from literal arguments. The [class driver](../../benchmarks/cross-runtime/scripts/classes.ts) no longer emits receiver construction, constructor return resolution or field getters in the five method workloads. Cancellation polling remains in the loop. Dynamic arguments, constructor effects, overrides with observable behavior and escaping receivers require ordinary construction.

| Receiver | Calls | Base bytes | Updated bytes |
|---|---:|---:|---:|
| Base | 0 / 1 / 1,000 | 6,408 / 6,408 / 7,792 | 24 / 24 / 24 |
| Inherited | 0 / 1 / 1,000 | 6,416 / 6,416 / 6,416 | 24 / 24 / 24 |
| Reuse | 0 / 1 / 1,000 | 72 / 72 / 72 | 24 / 24 / 24 |

These are medians. The original receiver setup occasionally allocated extra storage. The remaining 24 bytes are the boxed reflection result. All five updated methods also allocated 24 bytes at 100,000. They returned 0 and 1 for zero and one trip, 500,500 for 1,000 trips and 5,000,050,000 for 100,000.

The same longer runs at 100,000 calls put all five medians ahead of both the original and Node. Construction is a fixed cost, so the proportional gain was smaller than at 1,000 calls. The original super and reuse runs had particularly wide timing ranges.

| Case at 100,000 | Base ms | Updated ms | Node.js ms | Updated / Node |
|---|---:|---:|---:|---:|
| class-method-inheritance-base | 0.0518885 | 0.0487565 | 0.056163 | 0.87× |
| class-method-inherited | 0.0526591 | 0.0486883 | 0.1204241 | 0.40× |
| class-method-override | 0.0536242 | 0.0479168 | 0.1318699 | 0.36× |
| class-method-super | 0.0675059 | 0.0478037 | 0.128353 | 0.37× |
| class-method-reuse | 0.0655022 | 0.056591 | 0.0643622 | 0.88× |

### [#4191](https://github.com/nickna/SharpTS/issues/4191) · Nested branches in the interpreter

The resolver and interpreter share the block classification. A nested conditional can now coexist with a fresh single-binding scope. Braced branches own their declarations. Uncertain or very large branch trees retain the general path.

At 50 repetitions the [dispatch loop](../../benchmarks/cross-runtime/scripts/brainfuck.ts) executed 64,200 instructions. It allocated 23,632,752 bytes, down from 40,581,552. The savings are 264 bytes per dispatch. A diagnostic version with the binding moved outside the loop used 7,152 bytes on the updated build. Fresh environments still account for 368 bytes per dispatch. A separate replay printed 250, 196 and 168 for 50, 500 and 5,000 repetitions on both interpreters and Node.

### [#4192](https://github.com/nickna/SharpTS/issues/4192) · Dense record sort

Guarded dense inputs now use the first merge buffer as the snapshot. Undefined values stay out of comparisons. A hole switches to ordinary property collection before any observable read. Write-back rechecks the receiver after comparisons and uses the sorted snapshot even if the comparator changed the receiver.

| Input | Numeric bytes, both builds | Record bytes, base | Record bytes, updated |
|---:|---:|---:|---:|
| 100 | 1,872 | 9,456 | 7,264 |
| 1,000 | 16,272 | 126,272 | 109,672 |
| 10,000 | 160,272 | 1,625,984 | 1,363,528 |

The [driver](../../benchmarks/cross-runtime/scripts/sort.ts) slices both inputs on every invocation. The table measures each half separately, including its slice. Record sorting saved 2,192 bytes per call at 100. The numeric control was unchanged at all three sizes.

The short-warmup results were mixed. In nine rounds of the entire sort driver at the default budgets, the updated build won four rounds at 100 items, five at 1,000 and six at 10,000. Comparing medians gave 2.3% and 6.1% higher times at the two smaller sizes and 6.8% lower time at 10,000. At 1,000 items individual process means ranged from 0.249 to 2.894 ms on the base build and 0.244 to 0.522 ms on the update. Small differences are hard to distinguish from this variation.

To isolate the two sorts, a diagnostic copy of the driver called `sortNumbers(nums)` and `sortRecords(recs)` separately. The slice control returned `nums.slice().length + recs.slice().length`. Each measurement used fresh inputs from the same seeded generators. The results at 100 items were 2,172,069,514 for numbers, 32,534,941 for records and 200 for the slice control. These timings use nine rounds with the longer warmup. The slice control only consumes lengths, so engines can optimize it differently. The rows cannot be added to predict the combined time.

| Diagnostic at 100 | Base µs | Updated µs | Node.js µs |
|---|---:|---:|---:|
| Two slices, lengths only | 5.3288 | 5.3629 | 0.0847 |
| Slice and sort numbers | 2.6925 | 2.7076 | 4.8971 |
| Slice and sort records | 9.5804 | 9.4244 | 4.0833 |

## Reproduction

Windows x64, Core i7-14700T, .NET SDK 10.0.405 and runtime 10.0.16, Node.js 22.23.2. Use the same [benchmark scripts](../../benchmarks/cross-runtime/scripts) for both Release builds. For each input, set `SHARPTS_BENCH_CASE` and `SHARPTS_BENCH_PARAM` to the values in the table, without thousands separators. Set `SHARPTS_BENCH_WARMUP_MS=1500` and `SHARPTS_BENCH_SAMPLE_MS=800`. Leave tiering at its default for time measurements.

1. Compile `async-promises.ts`, `classes.ts` and `sort.ts` once per build using `dotnet SharpTS.dll --no-tsconfig --compile <source> --verify -o <guest.dll>`. Use separate output directories.
2. Run each compiled DLL with `dotnet`. For the interpreter use `dotnet SharpTS.dll --no-tsconfig <path-to-brainfuck.ts>`. Run Node with `node --experimental-strip-types --no-warnings <source>`.
3. Rotate the order through base/updated/Node, updated/Node/base and Node/base/updated. For nine rounds, alternate forward and reverse rotations in batches of three. Start a fresh process for each measurement. The driver excludes process startup, compilation and fixture preparation.

To repeat the full screen, build Release, clear the four benchmark environment variables, then run `./benchmarks/cross-runtime/run-benchmarks.ps1 -NoBuild -Runtimes compiled,node -Launches 1 -OutputDirectory artifacts/node-screen` in PowerShell. The interpreter measurements here cover the targeted dispatch workload only.

For allocation checks only, set `DOTNET_TieredCompilation=0` and measure deltas of `GC.GetAllocatedBytesForCurrentThread()`. Initialize the guest with a nonmatching case selector. Use preboxed inputs and four warmups followed by five checks for classes and async calls. Invoke the class methods by reflection. Bind the async methods as `Func<object, Task<object>>` and drain `$Runtime.ProcessMicrotasks` before reading each result. For sorting, bind the two guest sort functions as delegates, prepare their seeded inputs once, warm eight times and measure five batches of `50000 / n` invocations. For the interpreter, parse, check and resolve once, then invoke a wrapper with the prepared program and jump table using `CallV2`. Measure three calls after one warmup.
