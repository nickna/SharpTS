# Interpreter dispatch in small numeric loops

The [previous revision of PR #4251](https://github.com/nickna/SharpTS/commit/39653b6707fdbb18a9b11443075f41eff89ded28) reduced the cost of recursion and forwarding a number through a callback. The largest remaining Fibonacci gap was at input 10. The script runs many calls per timed batch, so it also measures the interpreter's cost of testing and incrementing the loop counter, dispatching a callback and adding to an accumulator.

## Investigation

In two separate EventPipe traces of the previous build with input 10 and the default 100 ms warmup, the recursive body was optimized on first use. The assignment, variable lookup and call dispatcher were still running their initial JIT code during sampling. A further difference from a direct-call probe was that the script imported the recursive function. The interpreter represented that live import as a potential getter and had to use ordinary callback dispatch.

The interpreter now distinguishes a direct local export from a general accessor. It reads the current binding and checks both recursive names before entering a counted loop. A loop summing calls to a previously validated numeric function can reuse that validation until the next interruption. The argument can be the index, a fixed numeric binding or a captured number forwarded by a parameterless arrow.

Every iteration still evaluates the function and adds its result in order. The loop polls for interruptions and publishes completed additions before handing control back, including on a stack-limit exception. Cases with arbitrary guest effects, getters, a captured accumulator, unverified functions, debugging or cancellation retain ordinary dispatch.

An intermediate version shared mutable counter and accumulator storage with typed-array loops. Matched runs showed higher median thread cycles for the Int32 stencil (+6.9% within pairs) and Float64 accumulation (+6.7%). Separating the variables alone left the accumulation script 11% slower. The final version shares the eligibility checks but keeps typed-array execution in a separate method, where simple operands can be inlined. It also avoids looking for a forwarding target on arrows with no call expression and inlines the selected comparison directly in the recursive guard.

## Default warmup

Six rounds, 100 ms of warmup per input. Wins count paired runs faster than Node.js.

| Fibonacci | Previous | New | Node.js | Change | New / Node | Wins |
|---:|---:|---:|---:|---:|---:|---:|
| 10 | 7.939 µs | 0.4507 µs | 0.7229 µs | −94.3% | 0.62× | 5/6 |
| 20 | 69.62 µs | 53.90 µs | 87.44 µs | −22.6% | 0.62× | 5/6 |
| 30 | 7.041 ms | 6.639 ms | 10.82 ms | −5.7% | 0.61× | 5/6 |
| 35 | 78.29 ms | 71.75 ms | 120.81 ms | −8.4% | 0.59× | 5/6 |

At input 10 the new interpreter took 37.7% less time than Node.js. All six process means were between 0.441 and 0.468 µs per call. The stock harness chose 4,096 calls per batch in five rounds and 2,048 in the other. The previous interpreter used batches of 128 or 256.

The new build beat the previous one in all six pairs at 10, five at 20 and four each at 30 and 35. The host varied considerably in speed, so compare within each series. Node.js won all four inputs in round three, when it measured 0.410 µs at 10 versus 0.717–0.771 µs in its other launches. All launches are included.

## Independent repeats

Six runs of input 10 alone with the same 100 ms warmup gave 9.872 µs on the previous build, 0.5346 µs on the new build and 0.7879 µs on Node.js. The new interpreter won all six comparisons against its predecessor and five against Node.js. Node.js ranged from 0.431 to 1.670 µs. A single process is a poor estimate of the gap.

With a 1,500 ms warmup, the new build beat both the previous build and Node.js in all three rounds at each input.

| Fibonacci | Previous | New | Node.js | Change |
|---:|---:|---:|---:|---:|
| 10 | 1.765 µs | 0.4349 µs | 0.6639 µs | −75.4% |
| 20 | 57.13 µs | 51.33 µs | 84.39 µs | −10.1% |
| 30 | 6.821 ms | 6.173 ms | 10.74 ms | −9.5% |
| 35 | 73.14 ms | 65.49 ms | 110.76 ms | −10.5% |

## Isolating loop overhead

Two separate EventPipe traces of the final script showed `SumNumericCalls` optimized on first use. To separate the cost of dispatch from the recurrence, a direct interpreter probe measured the same function at 10, a local forwarding arrow and a loop summing 1,000 calls to that arrow. The measuring threads used the same logical processor, alternating four 175 ms batches per build in each of five process pairs after warmup.

| Path | Previous cycles per call | New cycles per call | Median change within pairs |
|---|---:|---:|---:|
| Direct call | 821 | 774 | −5.7% |
| Forwarding arrow | 1,032 | 966 | −6.4% |
| Loop including the arrow | 1,883 | 715 | −62.1% |

The loop used fewer cycles in every pair. The direct probe includes a host call boundary on every invocation. The loop pays that cost once per 1,000 calls. Both builds reported 1,872 allocated bytes per 1,000-call loop, so the reduction in cycles came without a reduction in allocations.

## Regression checks

The following controls used three rounds, 1,500 ms of warmup and a 300 ms sample target. Times are in milliseconds. The last column is the median of the percentage changes within each round.

| Control (input) | Previous | New | Node.js | Change | Paired |
|---|---:|---:|---:|---:|---:|
| Int32 stencil (100,000) | 20.605 | 18.411 | 0.6612 | −10.6% | −14.3% |
| Float64 stencil (100,000) | 23.763 | 19.065 | 0.9040 | −19.8% | −18.7% |
| Float64 accumulation (100,000) | 8.128 | 12.377 | 1.1303 | +52.3% | +33.7% |
| Empty callback (0) | 0.0007235 | 0.0007278 | 0.0000006 | +0.6% | +2.3% |
| Closures (1,000) | 1.7668 | 1.7220 | 0.01326 | −2.5% | −12.2% |
| Bounded arithmetic (100,000) | 51.100 | 47.205 | 0.1132 | −7.6% | −9.0% |
| Count primes (10,000) | 20.224 | 20.786 | 0.08490 | +2.8% | +2.5% |
| Await a resolved value (100) | 0.5333 | 0.4292 | 0.00595 | −19.5% | −19.5% |
| Factorial (100) | 0.03820 | 0.04262 | 0.0000974 | +11.6% | +22.0% |

Node.js led all nine controls. Timing variation was substantial. For example, the prior interpreter ranged from 50.8 to 105.8 ms on bounded arithmetic and from 7.86 to 15.46 ms on accumulation.

In five paired runs of direct interpreter calls on the same logical processor, the final build used fewer thread cycles every time for the Int32 stencil (−6.5% median paired change), the Float64 stencil (−8.4%) and Float64 accumulation (−10.5%). Fibonacci at 30 and 35 also used fewer cycles in every pair (−10.8% and −10.1%). The loop calling an empty callback was nearly flat (−0.3%). These checks used the same function bodies in a local scope, alternated four timed batches per build and checked each return value.

The +52.3% accumulation result did not repeat at that magnitude. Six more interpreter pairs with `SHARPTS_BENCH_SAMPLE_MS=1000` gave 11.316 ms previously and 11.509 ms now (+1.7% between medians, +3.7% within pairs). The new build was slower in four pairs. This prompted the [accumulation recheck](#accumulation-recheck) below.

For factorial and prime counting, five further same-processor pairs gave median paired time changes of −0.04% and −3.9%, with thread cycles changing by +0.16% and −2.3%. These checks did not reproduce the higher script medians.

## Accumulation recheck

The 1.7% slowdown did not reproduce. The recheck used the same Release binaries as the original comparison, [39653b670](https://github.com/nickna/SharpTS/commit/39653b6707fdbb18a9b11443075f41eff89ded28) and [d3dbe1aeb](https://github.com/nickna/SharpTS/commit/d3dbe1aebf3c425fe49df682d74128c32294f73b). Both builds already run the fill, four compound updates and final sum as typed-array loops. The new numeric callback path does not apply to this function.

In the original six pairs the second process took longer in five pairs, with a median difference of 6.5% between the second and first launches. Individual changes from the old to the new build ranged from −19.5% to +14.1%. That spread made a 1.7% difference between medians hard to interpret.

I repeated `int-arrays.ts` with `SHARPTS_BENCH_CASE=accumulate`, `SHARPTS_BENCH_PARAM=100000`, `SHARPTS_BENCH_WARMUP_MS=1500` and `SHARPTS_BENCH_SAMPLE_MS=1000`. Each of the six launch orders for the two builds and Node.js ran twice. The new build took **6.422 ms** versus 7.181 ms previously (−10.6% between medians, −10.2% within rounds). It beat the previous build in nine of 12 rounds. Node.js took 0.636 ms and won all 12. Individual paired changes ranged from −22.9% to +17.2%, so the precise margin remains uncertain.

A second check isolated accumulation from earlier array workloads that could influence JIT optimization. In each of 12 fresh pairs, both measuring threads used logical processor 12. Each interpreter warmed up only `accumulate(100000)` for 1,500 ms. The two builds then alternated eight 150 ms batches each, reversing the order after every pair of batches. Each call had to return 14,999,850,000. The new build used less time and fewer thread cycles in eight pairs. Median paired changes were −5.7% in time and −6.2% in cycles. Both allocated 807,184 bytes per call.

The [per-round measurements](numeric-loop-accumulation.csv) include every launch. The script rows use process means. The direct rows use each process's median across eight batches, with the first batch order shown. Absolute times varied between series, so comparisons use only builds measured together.

### Default warmup recheck

The full scripts ran in six fresh rounds each with the default 100 ms warmup and 300 ms sampling target. In `int-arrays.ts`, the Int32 stencil runs before accumulation. The new build completed accumulation faster in all 18 comparisons with the previous build. Node.js remained faster at every size.

| Case | Input | Previous | New | Node.js | Change | Faster than previous |
|---|---:|---:|---:|---:|---:|---:|
| Accumulation | 1,000 | 0.1328 ms | 0.1140 ms | 0.00637 ms | −14.1% | 6/6 |
| Accumulation | 100,000 | 11.182 ms | 10.255 ms | 0.6537 ms | −8.3% | 6/6 |
| Accumulation | 1,000,000 | 110.92 ms | 103.00 ms | 5.070 ms | −7.1% | 6/6 |
| Int32 stencil | 1,000 | 0.5240 ms | 0.3260 ms | 0.00328 ms | −37.8% | 3/6 |
| Int32 stencil | 100,000 | 13.877 ms | 11.985 ms | 0.3071 ms | −13.6% | 4/6 |
| Int32 stencil | 1,000,000 | 117.15 ms | 99.86 ms | 2.588 ms | −14.8% | 5/6 |
| Float64 stencil | 1,000 | 0.2222 ms | 0.4193 ms | 0.00433 ms | +88.7% | 2/6 |
| Float64 stencil | 100,000 | 12.287 ms | 11.078 ms | 0.4351 ms | −9.8% | 5/6 |
| Float64 stencil | 1,000,000 | 119.56 ms | 109.53 ms | 3.240 ms | −8.4% | 5/6 |
| Fibonacci | 10 | 4.307 µs | 0.293 µs | 0.379 µs | −93.2% | 6/6 |
| Fibonacci | 20 | 37.30 µs | 33.93 µs | 44.64 µs | −9.0% | 6/6 |
| Fibonacci | 30 | 4.100 ms | 4.138 ms | 5.742 ms | +0.9% | 3/6 |
| Fibonacci | 35 | 44.01 ms | 45.62 ms | 64.22 ms | +3.7% | 3/6 |

The new build beat Node.js in all 24 Fibonacci comparisons. Inputs 30 and 35 split evenly against the previous interpreter. Their median changes within pairs were +0.1% and +0.9%, respectively.

The 1,000-element Float64 stencil needed a separate check. In isolation (`SHARPTS_BENCH_PARAM=1000`), the difference between medians fell from +88.7% to +2.9% at both warmups. At 100 ms the new build was slower in eight of 12 pairs (0.430 vs 0.418 ms). At 1,500 ms it split six pairs evenly (0.125 vs 0.122 ms). In 12 same-processor pairs using the direct method above, the new build took less time and fewer cycles in 11 pairs (−10.1% and −11.0% within pairs).

Eight separate EventPipe traces of the short warmup showed substantial variation in when .NET optimized the expression evaluator. All four faster launches (0.240–0.270 ms) reached Tier 1 before exit, compared with none of the four slower launches (0.411–0.686 ms). Three of the faster launches used the previous build. This leaves some uncertainty about startup performance, but the large initial difference did not persist.

The other six controls used the same inputs and 1,500 ms warmup as the original regression checks. Across three rounds each, the new medians changed by −9.4% for the empty callback, −0.4% for closures, −1.4% for prime counting, +1.2% for bounded arithmetic, +1.2% for resolved awaits and +1.1% for factorial. Each of the three increases reversed direction in one round. Node.js remained faster on these controls.

## Method

The script runs used one Release process at a time on Windows x64 with .NET 10.0.16 and Node.js 22.23.2, rotating the order of the previous build, the new build and Node.js. Each time is the median of fresh-process means. Change compares the two interpreter medians. The scripts, input values, checksums, calibration and 300 ms sample target were unchanged. Tracing was separate from the timing runs.

Build each revision in its own checkout. Run the following commands against the same script path with `SHARPTS_BENCH_*` unset for the default run. Set only `SHARPTS_BENCH_PARAM=10` for the isolated repeat, or only `SHARPTS_BENCH_WARMUP_MS=1500` for the longer warmup.

```powershell
dotnet build src/SharpTS/SharpTS.csproj -c Release
dotnet src/SharpTS/bin/Release/net10.0/SharpTS.dll benchmarks/cross-runtime/scripts/fibonacci.ts
node --experimental-strip-types --no-warnings benchmarks/cross-runtime/scripts/fibonacci.ts
```

For each control set `SHARPTS_BENCH_WARMUP_MS=1500`, `SHARPTS_BENCH_PARAM` to the input above and `SHARPTS_BENCH_CASE` to the corresponding case. Run the matching script in place of `fibonacci.ts`.

| Script | Cases |
|---|---|
| `int-arrays.ts` | `int32-kernel`, `accumulate` |
| `typed-arrays.ts` | `typed-arrays` |
| `callback-control.ts` | `empty-callback` |
| `closures.ts` | `closures` |
| `arithmetic-loop.ts` | `bounded-arithmetic` |
| `count-primes.ts` | `count-primes` |
| `async-promises.ts` | `async-resolved-await` |
| `factorial.ts` | `factorial` |
