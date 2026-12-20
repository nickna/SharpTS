# Interpreter startup cost for guarded numeric recursion

[PR #4232](https://github.com/nickna/SharpTS/pull/4232) fixed batch selection after an isolated timing delay. The interpreter could still spend most of the first two Fibonacci measurements running code that .NET had yet to optimize.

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

## Reproducing the comparison

I used Windows x64, .NET SDK 10.0.405, runtime 10.0.16 and Node.js v22.23.2. I ran one process at a time, rotating the order within rounds. I used the same script path and Release interpreter binary for v3 and v4 because #4232 changed the harness only. For v3 I took `bench.ts` from `87fc34e29`. The candidate and Node.js always used the unmodified v4 harness. The same expected results were checked on every run.

For the default comparison, build each revision with the first command and alternate the remaining two commands with the same script path. Each invocation runs all four inputs. Leave the `SHARPTS_BENCH_*` variables unset. For the longer warmup, set only `SHARPTS_BENCH_WARMUP_MS=1500`.

```powershell
dotnet build src/SharpTS/SharpTS.csproj -c Release
dotnet src/SharpTS/bin/Release/net10.0/SharpTS.dll benchmarks/cross-runtime/scripts/fibonacci.ts
node --experimental-strip-types --no-warnings benchmarks/cross-runtime/scripts/fibonacci.ts
```
