# Interpreter startup cost for guarded numeric recursion

This report covers the first two revisions of PR #4251. See [interpreter dispatch in small numeric loops](numeric-loop-dispatch.md) for the subsequent changes and measurements.

[PR #4232](https://github.com/nickna/SharpTS/pull/4232) fixed batch selection after an isolated timing delay. The interpreter could still spend most of the first two Fibonacci measurements running code that .NET had yet to optimize.

The [follow-up measurements](#reducing-overhead-for-small-inputs) compare the current change with both the PR base and [the first revision of #4251](https://github.com/nickna/SharpTS/commit/009a5ecef54e0413d42dc666bcead57dd2f17f5a). The initial investigation below covers that first revision.

## Diagnosis

I traced the default Fibonacci script in four fresh interpreter processes using .NET EventPipe. The table shows the time from the first just-in-time (JIT) compilation of `NumericRecurrence.Evaluate` to its optimized Tier 1 compilation. The script runs inputs 10, 20, 30 and 35 in order. Each of the first two cases has 100 ms of warmup and a 300 ms sampling target.

| Harness | Time until Tier 1 | Case being measured at the switch |
|---|---:|---|
| v3 | 709 ms | 20 |
| v3 | 355 ms | 10 |
| v4 | 673 ms | 20 |
| v4 | 799 ms | 20 |

Both harnesses used the same Release binary. The earlier switch in one v3 launch explains how two correctly batched runs can measure different execution speeds. The traces do not establish that v4 always delays optimization. I kept tracing separate from the comparisons below.

The interpreter now asks .NET to optimize the recursive body on its first use. A small inlinable function checks each operand's base case. The resulting x64 code checks the guard before making another recursive call and retains the native stack check. It still evaluates both operands in order, checks the guest call depth and looks up the current self binding before taking the optimized path.

## Default warmup

Each cell is the median of eight fresh-process means in milliseconds per call. The first timing column uses the harness from before #4232. The other three use v4. Change compares the updated interpreter with [merged #4232](https://github.com/nickna/SharpTS/commit/09cd619c97ccaab318feb2b4bc5d9c178fb67907). The last column divides updated time by Node.js time.

| Input | Old harness | Merged | Updated | Node.js | Change | Updated / Node |
|---:|---:|---:|---:|---:|---:|---:|
| 10 | 0.046360 | 0.025572 | 0.020462 | 0.00073355 | −20.0% | 27.89× |
| 20 | 0.23967 | 0.52174 | 0.10347 | 0.090238 | −80.2% | 1.15× |
| 30 | 14.115 | 14.154 | 10.605 | 11.159 | −25.1% | 0.95× |
| 35 | 158.06 | 157.06 | 117.66 | 123.77 | −25.1% | 0.95× |

The updated interpreter was faster than merged #4232 in all 32 pairs. At input 10 the old harness chose a single call in five of eight launches. Both interpreter builds batched that input in every v4 launch. The smallest case still has substantial interpreter overhead compared with Node.js.

## Independent repeat at the default warmup

Host throughput changed during the regression checks. I repeated the default run in four more rounds and kept the results separate. The candidate won all 16 paired comparisons against the merged interpreter, but Node.js was faster at every input in this repeat. The small leads over Node.js at inputs 30 and 35 in the first series did not hold.

| Input | Merged ms | Updated ms | Node.js ms | Change | Updated / Node |
|---:|---:|---:|---:|---:|---:|
| 10 | 0.0091456 | 0.0069449 | 0.00037430 | −24.1% | 18.55× |
| 20 | 0.13922 | 0.064684 | 0.046444 | −53.5% | 1.39× |
| 30 | 8.3285 | 7.0473 | 5.7365 | −15.4% | 1.23× |
| 35 | 92.754 | 76.212 | 63.295 | −17.8% | 1.20× |

## Longer warmup

With a 1,500 ms warmup and the same 300 ms sample budget, the updated interpreter was faster in three of four rounds at each input. One updated launch and the following Node.js launch showed large timing spikes. All launches are included.

| Input | Merged ms | Updated ms | Node.js ms | Change | Updated / Node |
|---:|---:|---:|---:|---:|---:|
| 10 | 0.0024977 | 0.0021577 | 0.0007389 | −13.6% | 2.92× |
| 20 | 0.11952 | 0.081216 | 0.089798 | −32.0% | 0.90× |
| 30 | 14.082 | 9.722 | 10.856 | −31.0% | 0.90× |
| 35 | 159.96 | 109.38 | 121.64 | −31.6% | 0.90× |

I also measured direct calls to the parsed Fibonacci function at input 20. Each of five process pairs used the same logical processor for the measuring thread, warmed each build for 1.8 seconds and alternated the two builds in three groups of four batches of 1,200 calls. The median thread cycle count fell from 81,839 to 64,406 (−21.3%). All five pairs used fewer cycles. Both builds reported zero whole bytes allocated per call.

## Regression checks

These controls ran in isolated processes with 1,500 ms of warmup and a 300 ms sample budget. Times are medians of four launch means in milliseconds. The paired column shows the median change within rounds.

| Control | Merged | Updated | Node.js | Change | Paired |
|---|---:|---:|---:|---:|---:|
| Bounded arithmetic (100,000) | 25.963 | 28.258 | 0.066442 | +8.8% | +7.3% |
| Count primes (10,000) | 9.7016 | 9.5649 | 0.044547 | −1.4% | −0.4% |
| Await a resolved value (100) | 0.26261 | 0.26383 | 0.0049256 | +0.5% | +5.3% |
| Factorial (100) | 0.029780 | 0.023884 | 0.0000706 | −19.8% | +0.9% |

Bounded arithmetic was slower in all four initial pairs. In six additional interpreter pairs the difference fell to +2.9% between medians and +1.0% within pairs. Extending sampling to 1,000 ms reversed the result. The updated interpreter won five of eight pairs (−11.4% median paired change), with large spikes on both builds. In five direct comparisons on one logical processor, the updated loop took 2.3% fewer median thread cycles and 2.8% less median time. These checks found no consistent regression, though a small change could be lost in the timing variation.

Factorial was split two wins each, with large variation between launches.

## Reducing overhead for small inputs

For each outer call, the first revision walked the function body to recognize the same arithmetic and recursive calls. The callback `() => fibonacci(n)` also created a new environment on every invocation. At input 10 the script pays these costs for just 177 visits to the recursive function.

The interpreter now keeps the decoded operators, offsets, guard and recursive names in a weak table keyed by function. It discards the table when resolving references and checks each distinct recursive binding on every call. It still performs every recursive step. A parameterless arrow can forward a captured number without a new environment when both captures are plain slots and the target can return without executing arbitrary guest code. Accessors, uninitialized bindings, debugging and cancellable execution use the ordinary path.

Synchronous calls to variables also avoid an async reference lookup. Most calls with zero or one argument need no pooled buffer, and numeric loop counters initialized with a literal can use the environment's inline slot.

These changes alone reduced the default time for input 10 by 40%, but a 1,500 ms warmup exposed higher timings at 20 and 35 in all four pairs (+8.1% and +7.6% between medians). I inspected the generated x64 code. It dispatched through the comparison operator switch twice per internal node even though the operator is fixed for the whole recursion.

The interpreter now selects one of the four ordered comparisons at entry. The JIT can then emit the appropriate comparison for both operands. On this host the optimized recursive body for `<=` shrank from 655 to 443 bytes and kept its stack check. At this stage, before the async loop adjustment below, I measured five pairs of direct calls to the parsed function at input 20. The median fell from 65,194 to 43,447 thread cycles (−33.4%). All five pairs improved. Each build used the same logical processor, 1.8 seconds of warmup and three alternating groups of four batches of 1,200 calls.

### Default 100 ms warmup

I rotated four fresh processes per round for eight rounds, running all four inputs in order with the unmodified v4 harness and 300 ms sampling target. Times are medians of process means. Base is merged #4232, previous is `009a5ecef`, and change compares the new and previous medians. Wins count rounds faster than the previous revision.

| Input | Base | Previous | New | Node.js | Change | Wins | New / Node |
|---:|---:|---:|---:|---:|---:|---:|---:|
| 10 | 8.454 µs | 6.284 µs | 4.550 µs | 0.3652 µs | −27.6% | 7/8 | 12.46× |
| 20 | 119.93 µs | 60.23 µs | 37.37 µs | 44.83 µs | −37.9% | 8/8 | 0.83× |
| 30 | 8.370 ms | 6.602 ms | 4.161 ms | 5.569 ms | −37.0% | 8/8 | 0.75× |
| 35 | 91.32 ms | 73.16 ms | 44.75 ms | 61.61 ms | −38.8% | 8/8 | 0.73× |

The reduction at input 10 was 46.2% relative to the PR base. The new interpreter used 256 or 512 calls per batch. Its mean ranged from 2.23 to 5.08 µs per call, including a pair 0.4% slower than the previous revision. Node.js still led on that input. SharpTS took 17–27% less time than Node.js at the three larger inputs on this host.

An earlier eight-round run had given 2.540 µs for input 10 before the async loop adjustment. To check that difference, I ran eight more rounds with only `SHARPTS_BENCH_PARAM=10` set. In the same rounds, the previous revision took 7.386 µs, the intermediate build 4.683 µs, the final build 3.488 µs and Node.js 0.364 µs. The final build won all eight pairs against the previous revision (−52.8% between medians) and five against the intermediate build. The apparent cost of the async adjustment did not repeat. The magnitude of the gain at 100 ms remains sensitive to process startup and tiering.

### Repeat with 1,500 ms of warmup

All four inputs improved in every one of four rounds against the previous revision. The increases seen at 20 and 35 in the intermediate build disappeared. These measurements use the same 300 ms sampling target as the default run.

| Input | Previous | New | Node.js | Change | New / Node |
|---:|---:|---:|---:|---:|---:|
| 10 | 1.387 µs | 0.9881 µs | 0.3788 µs | −28.8% | 2.61× |
| 20 | 51.15 µs | 34.92 µs | 45.36 µs | −31.7% | 0.77× |
| 30 | 6.208 ms | 4.223 ms | 5.623 ms | −32.0% | 0.75× |
| 35 | 72.21 ms | 47.38 ms | 61.64 ms | −34.4% | 0.77× |

### Where the time goes at input 10

I timed three paths through the interpreter's `CallV2` API, checking the return value each time. Each of five process pairs ran on the same logical processor. After warming the loop for 1.8 seconds and the function for another 200 ms, I alternated four 175 ms batches per build for each path. The table shows medians across pairs of the per-process batch medians. The loop sums 1,000 callback results and divides elapsed time and allocation by 1,000.

| Path | Previous | New | Previous bytes/call | New bytes/call |
|---|---:|---:|---:|---:|
| Direct function | 0.563 µs | 0.320 µs | 0 | 0 |
| Arrow calling the function | 0.810 µs | 0.359 µs | 384 | 0 |
| Loop accumulating the callback result | 1.211 µs | 0.669 µs | 402.10 | 1.87 |

The forwarding callback no longer allocates in this probe. Executing the loop, reading and writing the accumulator, and dispatching the callback still take substantial time relative to the short recursion. Tiering and the surrounding script also affect the end-to-end result. The comparisons against Node.js all use the stock scripts.

### Checking other workloads

The resolved-`await` control took 6.0% longer in the first four rounds. It was also slower in five of six additional pairs with 1,000 ms sampling (+4.6% between medians). I made the shared slot lookup eligible for inlining and used the same inline counter storage in synchronous and asynchronous loops. Async loops can now evaluate a simple binary test of variables or literals and a variable's postfix increment without an async state machine. Both expressions still see the current bindings after suspension, including when the body continues to the next iteration.

Repeating the 1,000 ms samples on the final binary gave 0.2232 ms against 0.2306 ms for the previous revision (−3.2%). It was faster in four of six pairs. The difference is small enough that timing variation matters.

The six controls below ran in three fresh-process rounds per case with 1,500 ms of warmup and the standard 300 ms sampling target. All times are in milliseconds. All six medians fell compared with the previous revision. Node.js remained faster on all six. The empty callback measures the harness floor and can be optimized away by a runtime.

| Control | Previous | New | Node.js | Change | Wins |
|---|---:|---:|---:|---:|---:|
| Empty callback | 0.0004181 | 0.0003841 | 0.0000003 | −8.1% | 3/3 |
| Closures (1,000) | 0.8249 | 0.8069 | 0.007718 | −2.2% | 2/3 |
| Bounded arithmetic (100,000) | 26.944 | 23.565 | 0.06239 | −12.5% | 3/3 |
| Count primes (10,000) | 9.953 | 9.391 | 0.05176 | −5.6% | 2/3 |
| Await a resolved value (100) | 0.2447 | 0.2308 | 0.002864 | −5.7% | 3/3 |
| Factorial (100) | 0.02110 | 0.01929 | 0.0000541 | −8.6% | 3/3 |

## Reproducing the comparison

I used Windows x64, .NET SDK 10.0.405, runtime 10.0.16 and Node.js v22.23.2. I ran one process at a time, rotating the order within rounds. I used the same script path and Release interpreter binary for v3 and v4 because #4232 changed the harness only. For v3 I took `bench.ts` from `87fc34e29`. The candidate and Node.js always used the unmodified v4 harness. The same expected results were checked on every run.

For the default comparison, build each revision with the first command and alternate the remaining two commands with the same script path. Each invocation runs all four inputs. Leave the `SHARPTS_BENCH_*` variables unset. For the longer warmup, set only `SHARPTS_BENCH_WARMUP_MS=1500`.

```powershell
dotnet build src/SharpTS/SharpTS.csproj -c Release
dotnet src/SharpTS/bin/Release/net10.0/SharpTS.dll benchmarks/cross-runtime/scripts/fibonacci.ts
node --experimental-strip-types --no-warnings benchmarks/cross-runtime/scripts/fibonacci.ts
```
