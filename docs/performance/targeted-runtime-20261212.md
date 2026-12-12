# Targeted runtime comparisons for December 2026

The largest improvements were in loops that consume only the length of a fresh key array or update a field through an alias. In three longer launches, the mutated key count fell from 3.27 to 0.153 ms and the field update with destructuring fell from 2.80 to 0.089 ms. Both checksums still depend on the current object. Many interpreter workloads remain much slower than Node.

## Method

Windows x64, Intel Core i7-14700T, .NET SDK 10.0.405, runtime 10.0.16, Node 22.23.2. The table compares Release builds of `d15ce541e` and `2219d9b5d` using the unchanged [cross-runtime drivers](../../benchmarks/cross-runtime/scripts). The respective SharpTS.dll SHA-256 hashes are `cc259a5b8b7df48e6a40c99a18b968a70ee051a7c3cf0bccd0f1b3300ac09776` and `2905b5dbb5b337583836510c026434aad03428078d4c6476be19b50be5ee43c3`. This comparison predates the follow-up return and alias checks.

Compile `math-min-max.ts`, `object-keys.ts`, `object-destructure-materialized-controls.ts` and `worker-lifecycle.ts` once per build with `dotnet SharpTS.dll --no-tsconfig --compile <absolute-source> --verify -o <output.dll>`. Give each build its own directory. Run each DLL with dotnet. For the other rows run `dotnet SharpTS.dll --no-tsconfig <absolute-source>` on `regex-replace.ts`, `regex.ts`, `regex-validator.ts`, `int-arrays.ts` (accumulate and int32-kernel) and `typed-arrays.ts`. Use `node --experimental-strip-types --no-warnings <absolute-source>` throughout.

Set `SHARPTS_BENCH_CASE` and `SHARPTS_BENCH_PARAM` from the first column. Set `SHARPTS_BENCH_WARMUP_MS` and `SHARPTS_BENCH_SAMPLE_MS` to 100 and 300 for short runs or 1500 and 800 for longer ones. Start a fresh process for each cell and round. The launch order rotates through main/candidate/Node, candidate/Node/main, then Node/main/candidate. In a separate replay, [checksum instrumentation](checksums-3911.py) validated 62 inputs per engine, including the actual seed for each Math process and exit sums of 2, 4 and 8 for workers. The four compiled drivers passed IL verification on both builds.

Each cell gives three launch means in milliseconds with their **median** in parentheses. The change compares the two SharpTS medians. These are focused local measurements on a shared host. Short warm-ups in particular can mix JIT tiers. The longer rechecks appear at the end.

| Case (input) | Warm-up ms | Main | Candidate | Node | Change |
|---|---:|---:|---:|---:|---:|
| math-min-dynamic (100,000) | 100 | 10.452 / 12.163 / 12.594 (**12.163**) | 6.6936 / 5.9112 / 6.5363 (**6.5363**) | 0.69282 / 0.67012 / 0.64973 (**0.67012**) | -46.3% |
| math-min-two (100,000) | 100 | 0.23105 / 0.22968 / 0.23705 (**0.23105**) | 0.22102 / 0.23766 / 0.21087 (**0.22102**) | 0.17535 / 0.16912 / 0.1609 (**0.16912**) | -4.3% |
| math-max-spread (100,000) | 100 | 9.5497 / 5.3007 / 10.738 (**9.5497**) | 10.068 / 10.138 / 5.1605 (**10.068**) | 1.4963 / 1.4836 / 1.4542 (**1.4836**) | +5.4% |
| object-keys-mutated (100,000) | 1500 | 3.2246 / 3.3808 / 3.2695 (**3.2695**) | 0.15328 / 0.15073 / 0.15532 (**0.15328**) | 0.52434 / 0.51742 / 0.51178 (**0.51742**) | -95.3% |
| object-keys-accessor (10,000) | 1500 | 0.76333 / 0.74832 / 0.79282 (**0.76333**) | 0.64181 / 0.63546 / 0.64324 (**0.64181**) | 0.69568 / 0.75104 / 0.69787 (**0.69787**) | -15.9% |
| object-keys-exact (100,000) | 1500 | 2.557 / 2.4894 / 2.6925 (**2.557**) | 0.15406 / 0.15283 / 0.15771 (**0.15406**) | 0.62056 / 0.62354 / 0.62247 (**0.62247**) | -94.0% |
| object-keys-proxy (10,000) | 1500 | 11.765 / 11.77 / 11.423 (**11.765**) | 11.887 / 11.722 / 11.247 (**11.722**) | 9.9717 / 9.6787 / 9.5407 (**9.6787**) | -0.4% |
| object-materialized-mutated (100,000) | 100 | 19.052 / 20.462 / 18.899 (**19.052**) | 0.094445 / 0.092879 / 0.097445 (**0.094445**) | 0.085073 / 0.088638 / 0.088464 (**0.088464**) | -99.5% |
| object-materialized-direct (100,000) | 100 | 4.7007 / 11.616 / 5.6705 (**5.6705**) | 5.1263 / 5.3008 / 6.1372 (**5.3008**) | 0.053041 / 0.053086 / 0.054662 (**0.053086**) | -6.5% |
| object-materialized-hoisted (100,000) | 100 | 0.090325 / 0.096637 / 0.097626 (**0.096637**) | 0.090623 / 0.10005 / 0.092656 (**0.092656**) | 0.052956 / 0.057769 / 0.057515 (**0.057515**) | -4.1% |
| object-materialized-varying (100,000) | 100 | 1.9363 / 1.8325 / 1.9395 (**1.9363**) | 2.0187 / 1.9139 / 1.8104 (**1.9139**) | 0.1316 / 0.1326 / 0.1252 (**0.1316**) | -1.2% |
| object-materialized-fractional (100,000) | 100 | 0.088462 / 0.090399 / 0.090544 (**0.090399**) | 0.095277 / 0.09211 / 0.088322 (**0.09211**) | 0.09297 / 0.086446 / 0.083972 (**0.086446**) | +1.9% |
| worker-lifecycle (1) | 100 | 44.33 / 42.924 / 42.939 (**42.939**) | 36.588 / 34.968 / 34.511 (**34.968**) | 37.143 / 37.243 / 35.3 (**37.143**) | -18.6% |
| worker-lifecycle (2) | 100 | 46.151 / 46.953 / 46.124 (**46.151**) | 38.109 / 38.661 / 36.006 (**38.109**) | 40.622 / 41.808 / 40.573 (**40.622**) | -17.4% |
| worker-lifecycle (4) | 100 | 52.491 / 51.649 / 51.338 (**51.649**) | 43.47 / 45.142 / 44.943 (**44.943**) | 44.499 / 46.721 / 44.779 (**44.779**) | -13.0% |
| regex-replace (100,000) | 100 | 388.97 / 407.41 / 403.62 (**403.62**) | 104.53 / 110.81 / 105.82 (**105.82**) | 12.138 / 10.977 / 11.82 (**11.82**) | -73.8% |
| regex (10,000) | 100 | 15.036 / 36.359 / 31.726 (**31.726**) | 11.044 / 15.865 / 17.866 (**15.865**) | 2.8598 / 2.6418 / 3.0624 (**2.8598**) | -50.0% |
| regex-validator (10,000) | 100 | 53.597 / 30.983 / 37.277 (**37.277**) | 31.06 / 30.616 / 33.867 (**31.06**) | 0.14544 / 0.15232 / 0.15213 (**0.15213**) | -16.7% |
| accumulate (1,000,000) | 100 | 2362.5 / 2609.7 / 2629 (**2609.7**) | 1640.4 / 1747.6 / 1787.4 (**1747.6**) | 5.1684 / 5.4027 / 5.4495 (**5.4027**) | -33.0% |
| int32-kernel (1,000,000) | 100 | 1031.1 / 1000.2 / 996.06 (**1000.2**) | 946.53 / 922.54 / 928.45 (**928.45**) | 3.1612 / 3.4189 / 3.3269 (**3.3269**) | -7.2% |
| typed-arrays (1,000,000) | 100 | 1012.5 / 966.74 / 1034.4 (**1012.5**) | 974.25 / 915.46 / 957.61 (**957.61**) | 3.5974 / 3.4707 / 3.588 (**3.588**) | -5.4% |
| math-min-dynamic (100,000) | 1500 | 3.0798 / 3.2607 / 3.2105 (**3.2105**) | 1.7508 / 1.7203 / 1.5791 (**1.7203**) | 0.63568 / 0.7098 / 0.6767 (**0.6767**) | -46.4% |
| math-max-spread (100,000) | 1500 | 4.5578 / 5.4154 / 5.8664 (**5.4154**) | 5.3487 / 5.5451 / 6.0454 (**5.5451**) | 1.6066 / 1.6622 / 1.6585 (**1.6585**) | +2.4% |
| object-materialized-mutated (100,000) | 1500 | 2.702 / 2.8404 / 2.7985 (**2.7985**) | 0.084669 / 0.092184 / 0.08939 (**0.08939**) | 0.085015 / 0.092212 / 0.085352 (**0.085352**) | -96.8% |

## Compiled loops

* **Math (#4045).** The dynamic minimum loop fell from 300 to 187 IL bytes. It spills values in evaluation order and uses one `ToNumber`, native `Min` and native addition. At 100,000 iterations with inputs 8 and "5", the result was 600,000 and allocation fell from 11,200,024 to 24 bytes. The numeric pair returned 3,037,862 and used 24 bytes in both builds. The spread control was slightly slower in these samples. Its 229-byte method and 119-byte `MathMaxAdapter` each had byte-identical IL across builds.
* **Aliased field (#4044).** The 633-byte method grew to 971 bytes with a guard and fallback. The loop carries the stored counter in a numeric local, reads the unchanged companion field once and preserves the sequence of additions. A final write publishes the last value on exit, including cancellation. At 100,000 iterations the result was 5,000,150,000 and allocations fell from 2,400,312 to 336 bytes. Both this and the Math probe used reflection with prepared arguments, 15 warm-up calls and the median of five current-thread allocation deltas including the boxed return.
* **Key counts (#3935, #4047).** At 10,000 iterations, median managed bytes fell from 880,472 to 448 on the exact record and 1,280,336 to 312 after a property addition. The accessor used 1,371,064 then 891,016 bytes. The proxy used 21,604,216 then 21,124,192. Numeric keys used 4,880,376 in both. These measurements used three warm-ups and three reflected calls with tiering off. In a separate tiered run with `DOTNET_JitDisasm='*mutatedRecordKeys *accessorRecordKeys'`, the mutated method shrank from 487 to 342 IL bytes. Tier 1 OSR inlined the dictionary count and used `vaddsd` in place of boxed addition. Receivers with descriptors or traps still enumerate through `GetKeys`. This isolates the benefit of consuming a count and leaves the historical variance between older builds unattributed.

## Interpreted operations

[The replacement profile](regex-replace-4042.md) separates fresh and reused regular expressions, flag lookup, invocation, callback setup and the guest loop (#4042).

For #4041 the following probe prepared the interpreter, function and arrays before timing. Each array started with 100,000 elements set to their index. A pre-parsed `console.log(run())` supplied the checked result. Each cell is the median of five calls following three warm-ups, measured with `Stopwatch` and `GC.GetAllocatedBytesForCurrentThread`. The development build included unboxed returns (SharpTS.dll SHA-256 `15c56254c262dde84b493e14737bdfa3050408ccc5ef11e493adcacb97d6cd9f`).

| Loop | Main ms | Candidate ms | Main bytes | Candidate bytes |
|---|---:|---:|---:|---:|
| Sum indices | 18.96 | 21.18 | 3,202,576 | 3,202,552 |
| Packed fill | 20.70 | 20.82 | 5,602,384 | 5,602,360 |
| Packed read and sum | 27.16 | 26.74 | 3,202,576 | 3,202,552 |
| Float64 fill | 26.90 | 22.00 | 10,402,432 | 3,202,360 |
| Float64 read and sum | 26.34 | 27.64 | 8,002,576 | 3,202,552 |
| Four passes of `a[i] += i * 0.5` | 167.89 | 112.13 | 243,206,184 | 12,806,112 |

The allocation savings are clear even where read-only time did not improve. Each compound assignment retains the loaded value across the right operand and rechecks the buffer at the store.

For #4028, subtracting the inline sum of `i & 1` from the same loop calling a guest identity function gave 496 then 472 bytes per call at both 1,000 and 10,000 iterations in three processes with tiering off. At 10,000 the sums were 5,000. The current-thread allocation counter measured 256 bytes to create the call environment and 216 bytes to enter and restore the execution scope, also seen with an empty block. Argument binding, body preparation and inactive debug frames allocated zero. The return statement went from 24 to zero bytes. Environment lifetime and async scope isolation remain unchanged.

## Worker startup (#4043)

The stock rows above time whole groups. To locate the cost, a separate diagnostic instrumented the cached worker path with stopwatch timestamps and thread-local `System.Runtime.JitInfo` deltas. The experiment disabled optimization of the emitted runtime type initializer and the large one-time prototype initializers in worker realms. The final version applies the same policy to the remaining one-time setup helpers. Guest methods and the parent keep their usual JIT policy.

The first two columns of measurements cover each group, from first construction to last ready delivery and from first termination request to last join settlement. Other columns are per worker. Each cell shows the main and experimental medians in milliseconds over the last eight complete groups per size. Workers run concurrently, and JIT time overlaps bootstrap and guest execution.

| Workers | Ready | Termination | Assembly load | Bootstrap | Guest to enqueue | Worker JIT through enqueue |
|---:|---:|---:|---:|---:|---:|---:|
| 1 | 46.95 → 36.60 | 0.85 → 0.87 | 1.21 → 1.58 | 24.81 → 16.09 | 18.81 → 18.63 | 42.39 → 33.21 |
| 2 | 45.20 → 36.92 | 0.86 → 0.86 | 1.29 → 1.19 | 24.31 → 16.11 | 18.69 → 18.73 | 41.44 → 33.24 |
| 4 | 51.02 → 43.75 | 0.90 → 0.85 | 1.47 → 1.51 | 26.74 → 19.09 | 20.54 → 20.91 | 45.93 → 38.51 |

For one worker, graph validation was 0.148 → 0.159 ms and the artifact fetch 0.011 → 0.012 ms. Bootstrap JIT alone took 23.34 → 14.77 ms. Across sizes, the median method count through enqueue rose from 52 to 65 while compilation time fell. This points to compilation cost during bootstrap. The experiment retains graph validation, a separate collectible load context per worker, cancellation and join. Settlement measures when the parent can observe completion. Collection of the unloaded context can occur later.
