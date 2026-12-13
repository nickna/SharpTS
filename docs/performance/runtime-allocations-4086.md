# Allocation checks for the December runtime follow-up

The largest reductions came from avoiding work inside loops. Selecting between two proven rest functions now allocates 48 bytes in 100,000 calls. A braced conditional that creates 98 errors in 100,000 iterations dropped from 48.2 MB to 3.4 MB. These results measure managed allocation. Elapsed time also depends on JIT tier and host load.

## Builds and controls

Windows x64, .NET SDK 10.0.405, runtime 10.0.16, Node 22.23.2. Both builds used the same [drivers](../../benchmarks/cross-runtime/scripts) and v3 harness (Git blob `42c613c6909042c6bf7209be21d3372c434bc00d`). The base was `38ec2dc2318c0d49e0c744817ced0626fe1d8244`. The integrated production commit was `fda9569dd8942e8821ef6508319f9bbfb62fa2e7`.

| Release CLI | SharpTS.dll SHA-256 |
|---|---|
| Base | `3A111662D9A0F2F77BDAE2F091911E3DF7EF0B46E68739DDE667F4A06481011E` |
| Development build before the conditional scope change | `607CC3C1965BAD9DAEC8E191F81E6E3A030F373F0889E1B0FD8CDEEA50FE47A3` |
| Integrated build | `E8C8DEC896BE6EEEF85FDA74B94210ED842F4F2FE3D208C936B7EF21AE9798B5` |

The first three sections compare base with the development build. The last section includes the integrated build. An experimental host error formatter in the development build was dropped after checking which path guest errors actually take.

## Compiled calls and proxy keys

The [rest probe](numeric-rest-and-throw-diagnostics.md#reproduce-the-counters) verified all 21 results per build. In `selectedNumericRest` the baseline resolved methods inside the loop and called generic Add at IL 017a. The new loop calls the selected companion at 00c3 or 00ef after polling for cancellation, adds doubles at 00f4 and boxes at 0101 on exit. The fallback still calls generic Add at 0247.

| Case | Input | Base bytes | Development bytes |
|---|---:|---:|---:|
| Selected declarations | 0 | 24 | 48 |
| Selected declarations | 10,000 | 1,440,024 | 48 |
| Selected declarations | 100,000 | 14,400,024 | 48 |
| One function parameter | 100,000 | 48 | 48 |
| Two pure parameters | 100,000 | 48 | 48 |
| One mutating target | 100,000 | 31,601,400 | 31,601,400 |

The extra box costs 24 bytes even when the loop never runs. At 100,000 calls the selected case returned 5,000,550,000.5. Both alternating cases returned 5,000,600,000.5. The mutating target still needs its own rest array and is tracked in #4087. The fixed and alias controls remained at 24 and 120 bytes.

Using the [proxy probe](proxy-and-generator-diagnostics.md#compiled-proxy-allocation), three fresh CLRs agreed on the following bytes per enumeration at 10,000 calls. Both guests passed IL verification. The target can change during trap lookup, so every key checks the current descriptor state. Old guests on the new host and new guests on the old host both reproduced the descriptor mutation trace `a,extra 4`.

| Receiver | Checksum | Base | Development |
|---|---:|---:|---:|
| Proxy with ownKeys | 30,000 | 2,112.48 | 1,040.36 |
| Forwarding proxy | 20,000 | 1,448.23 | 376.11 |
| Ordinary Reflect.ownKeys | 20,000 | 192.05 | 192.03 |

## Interpreted calls and generators

Parse and check once, then invoke the guest binding with `CallV2`. With tiering off and two warmups, subtract the current-thread allocation of the inline sum of `i & 1` from the same loop using an identity function. All three processes gave 472 → 392 bytes per call at both 1,000 and 10,000 iterations. The single-parameter environment dropped from 256 to 216 bytes and entering and restoring the scope from 216 to 176. Recursive Fibonacci(25) returned 75,025 and used 114,594,520 → 95,171,720 bytes. This leaves a substantial performance gap in #4028.

The [generator probe](proxy-and-generator-diagnostics.md#interpreted-generator-handoffs) warmed 1,000 items and checked 4,999,950,000 for 100,000 items. These are median process-wide bytes over three launches, including worker threads. The generator and the loop still advance one item at a time. The native path observes the captured next method and reads return on early exit. The public next method still produces distinct results.

| Consumer | Base | Development |
|---|---:|---:|
| Direct sum | 3,226,512 | 3,201,712 |
| for…of | 113,604,960 | 39,204,400 |
| Public next | 113,630,144 | 105,629,928 |
| Worker-only for…of | 116,830,848 | 42,430,176 |

## Interpreted string scaling

For #3940, the base already uses an append chain. The change stores the prefix and suffix in one object. After a warmup at each size, a checked call to the build-only loop returning length allocated the amounts below. The prebuilt scan at one million used 64,001,848 → 64,001,672 bytes. The complete unchanged `stringWork` returned 195,000,000 and used 164,008,488 → 140,004,216 bytes. This case has no August match.

| Appends | Base bytes | Development bytes |
|---|---:|---:|
| 1,000 | 98,712 | 75,304 |
| 5,000 | 482,712 | 363,304 |
| 10,000 | 962,712 | 723,304 |
| 20,000 | 1,922,712 | 1,443,304 |
| 1,000,000 | 96,002,992 | 72,003,320 |

## Separating stack reads from branch scopes

For #3941, [ordinary interpreted guest errors](../../src/SharpTS/Runtime/Types/SharpTSErrorClass.cs) store the stack at construction. Outside VM evaluation the value here is `Error: sparse`. Reading 98 preconstructed errors returned 1,274 on both first and repeated reads. Those two passes allocated the same amount within each build (53,312 bytes on base and 43,904 integrated). The earlier timing variation cannot be attributed to lazy stack formatting.

In [exceptions.ts](../../benchmarks/cross-runtime/scripts/exceptions.ts) the first read uses an expression branch. Construction and repeated reads declare variables in braced branches. To isolate the scope cost, replace construction with `const help = "sparse"` and sum its length. Use the same cadence of 1,024 over 100,000 iterations. Three warmed current-thread samples agreed for every row. The integrated change keeps branch bindings local while avoiding the empty outer environment on every iteration (#4086).

| Control | Result | Base bytes | Development bytes | Integrated bytes |
|---|---:|---:|---:|---:|
| Count hits | 98 | 3,202,184 | 3,202,008 | 3,202,008 |
| Braced constant | 588 | 48,046,088 | 40,038,072 | 3,238,072 |
| Construction and message length | 588 | 48,166,040 | 40,158,024 | 3,358,024 |
| First stack read | 1,274 | 3,322,136 | 3,321,960 | 3,321,960 |
| Repeated stack read | 1,274 | 48,241,304 | 40,233,288 | 3,433,288 |

## Paired elapsed times

The final recheck compares `38ec2dc23` with `fc73fcfc8` (CLI SHA-256 `D941B96ECD06EB6C05FEE3A742CD2525E226ED2B5EEC085056D21C2C83CC4A47`). The only later production change since the integrated allocation check above was releasing the suffix after flattening (#4089). A collection test keeps the combined value alive and checks that the original suffix is collectible. A second test reads overlapping prefixes concurrently.

Each cell lists three fresh-process means and their **median** in milliseconds. Order rotates from base/candidate/Node to candidate/Node/base and Node/base/candidate. These are local measurements on a shared host during testing. The default windows were 100 ms warm-up and 300 ms sample target. The process-to-process spread is large, especially for proxy enumeration. The allocation counts are more repeatable.

Use `SHARPTS_BENCH_CASE` and `SHARPTS_BENCH_PARAM` from each row. Run `dotnet SharpTS.dll --no-tsconfig <driver.ts>` for interpreter rows and `node --experimental-strip-types --no-warnings <driver.ts>` for Node. For compiled rows, use `dotnet SharpTS.dll --no-tsconfig --compile <driver.ts> -o <driver.dll> --verify` once per build, then run the output using dotnet. Use separate output directories for the two builds.

The first two rows are compiled. The last two use the interpreter. The rest and generator cases use `language-hot-paths.ts`, the proxy uses `object-keys.ts` and the append and scan use `string-scaling.ts`. The generator and proxy improved in two pairs each. The earlier development sweep had a slower string median (1,097 vs 1,015 ms), so the change in elapsed time for that workload is inconclusive.

| Case and size | Base (ms) | Candidate (ms) | Node (ms) |
|---|---:|---:|---:|
| selected-numeric-rest 100000 | 21.774 / 22.33 / 34.013 (**22.33**) | 0.14547 / 0.13211 / 0.22619 (**0.14547**) | 0.53025 / 0.86405 / 0.88914 (**0.86405**) |
| object-keys-proxy 100000 | 109.78 / 119.01 / 123.76 (**119.01**) | 87.727 / 91.603 / 181.87 (**91.603**) | 174.45 / 110.79 / 99.049 (**110.79**) |
| generator-range 100000 | 92.258 / 105.65 / 75.214 (**92.258**) | 56.539 / 85.232 / 80.216 (**80.216**) | 1.1061 / 1.1624 / 1.4759 (**1.1624**) |
| string-scaling 1000000 | 1169.6 / 1004.6 / 936.23 (**1004.6**) | 1023.4 / 957.6 / 947.07 (**957.6**) | 35.481 / 32.449 / 34.047 (**34.047**) |

### Fibonacci

The unfiltered `fibonacci.ts` comparison used the development build identified above. Both interpreters checked 832,040 and 9,227,465. Runtime fell in each pair, while the gap to Node remains large.

| Case and size | Base (ms) | Candidate (ms) | Node (ms) |
|---|---:|---:|---:|
| fibonacci 30 | 1378.8 / 1321.9 / 1592.9 (**1378.8**) | 1276.9 / 1161.4 / 1294.4 (**1276.9**) | 5.7522 / 6.0837 / 9.9475 (**6.0837**) |
| fibonacci 35 | 13940 / 17813 / 18975 (**17813**) | 12357 / 14342 / 16399 (**14342**) | 63.685 / 67.255 / 104.1 (**67.255**) |

### Error controls

Short-window `exceptions.ts` results were slower for both braced controls in all three pairs despite their lower allocation.

| Case and size | Base (ms) | Candidate (ms) | Node (ms) |
|---|---:|---:|---:|
| error-first-stack-read-every-1024 100000 | 86.899 / 82.937 / 95.093 (**86.899**) | 89.56 / 87.578 / 53.363 (**87.578**) | 0.88042 / 0.86462 / 0.85153 (**0.86462**) |
| error-repeated-stack-read-every-1024 100000 | 63.068 / 57.16 / 75.388 (**63.068**) | 115.87 / 73.555 / 88.252 (**88.252**) | 0.81218 / 0.86967 / 0.97867 (**0.86967**) |
| error-construct-no-stack-every-1024 100000 | 40.671 / 43.865 / 36.963 (**40.671**) | 64.427 / 62.646 / 59.623 (**62.646**) | 0.43107 / 0.34483 / 0.34609 (**0.34609**) |
| throw-branch-control-every-1024 100000 | 62.047 / 102.64 / 51.013 (**62.047**) | 72.017 / 64.572 / 55.055 (**64.572**) | 0.065123 / 0.068204 / 0.063717 (**0.065123**) |

With `SHARPTS_BENCH_WARMUP_MS=1500` and `SHARPTS_BENCH_SAMPLE_MS=800`, repeated reads improved in every pair. Construction improved in two pairs. First-read timing still warrants investigation. This comparison does not establish the cause of the historical regression.

| Case and size | Base (ms) | Candidate (ms) | Node (ms) |
|---|---:|---:|---:|
| error-repeated-stack-read-every-1024 100000 | 35.639 / 39.525 / 40.525 (**39.525**) | 31.162 / 29.182 / 31.657 (**31.162**) | 0.90682 / 0.95715 / 0.95176 (**0.95176**) |
| error-construct-no-stack-every-1024 100000 | 39.096 / 37.901 / 38.426 (**38.426**) | 31.554 / 29.654 / 84.582 (**31.554**) | 0.37895 / 0.41446 / 0.40784 (**0.40784**) |
| error-first-stack-read-every-1024 100000 | 30.085 / 27.721 / 28.574 (**28.574**) | 30 / 29.251 / 31.253 (**30**) | 0.83006 / 0.80448 / 0.81716 (**0.81716**) |

### Other interpreter checks

These comparisons used all inputs of `sort.ts` and `string-intrinsics.ts` in driver order, and only the size filter for `array-queue.ts`. The small sort and queue results vary across launches. The 12 string inputs include nine lower candidate medians and three higher ones. This is a base-to-candidate check, separate from the [historical matched cohort](interpreter-residual-3998-3999-final.md).

| Case and size | Base (ms) | Candidate (ms) | Node (ms) |
|---|---:|---:|---:|
| sort 100 | 0.11257 / 0.10382 / 0.18093 (**0.11257**) | 0.12759 / 0.13343 / 0.10165 (**0.12759**) | 0.010528 / 0.0097583 / 0.0094045 (**0.0097583**) |
| sort 1000 | 0.54465 / 0.60277 / 0.87107 (**0.60277**) | 0.55392 / 0.68624 / 0.50976 (**0.55392**) | 0.24503 / 0.22158 / 0.21869 (**0.22158**) |
| sort 10000 | 6.7916 / 5.7801 / 5.6433 (**5.7801**) | 6.0093 / 5.7379 / 6.2693 (**6.0093**) | 3.0494 / 3.2817 / 3.0414 (**3.0494**) |
| array-shift-drain 1000 | 6.4298 / 6.0721 / 3.3033 (**6.0721**) | 6.5432 / 5.7847 / 7.036 (**6.5432**) | 0.051227 / 0.049568 / 0.054325 (**0.051227**) |
| array-unshift-build 1000 | 0.81645 / 0.76991 / 0.51628 (**0.76991**) | 0.77948 / 0.92777 / 1.0051 (**0.92777**) | 0.056893 / 0.059772 / 0.062922 (**0.059772**) |
| array-alternating-queue 1000 | 0.94918 / 0.90483 / 0.90885 (**0.90885**) | 0.87891 / 0.91577 / 1.1025 (**0.91577**) | 0.010833 / 0.0097383 / 0.010055 (**0.010055**) |
| string-indexof 100 | 0.30757 / 0.79695 / 0.6734 (**0.6734**) | 0.66098 / 0.52642 / 0.18615 (**0.52642**) | 0.0021167 / 0.0019509 / 0.0017946 (**0.0019509**) |
| string-includes 100 | 0.084633 / 0.23978 / 0.98014 (**0.23978**) | 0.47029 / 0.16582 / 0.080262 (**0.16582**) | 0.0024621 / 0.0019566 / 0.001799 (**0.0019566**) |
| string-slice 100 | 0.10689 / 0.17058 / 0.23512 (**0.17058**) | 0.11014 / 0.12874 / 0.075242 (**0.11014**) | 0.0004595 / 0.0003544 / 0.0003473 (**0.0003544**) |
| string-substring 100 | 0.13915 / 0.14188 / 0.14956 (**0.14188**) | 0.090243 / 0.12909 / 0.077344 (**0.090243**) | 0.0003771 / 0.0004042 / 0.000399 (**0.000399**) |
| string-indexof 10000 | 7.8048 / 11.785 / 13.455 (**11.785**) | 6.6899 / 18.095 / 6.7118 (**6.7118**) | 0.20499 / 0.20035 / 0.21018 (**0.20499**) |
| string-includes 10000 | 7.1338 / 12.095 / 10.542 (**10.542**) | 6.7056 / 8.6624 / 6.6004 (**6.7056**) | 0.21137 / 0.23214 / 0.19758 (**0.21137**) |
| string-slice 10000 | 7.5285 / 12.254 / 13.691 (**12.254**) | 7.3064 / 7.5022 / 6.4997 (**7.3064**) | 0.04945 / 0.064435 / 0.048889 (**0.04945**) |
| string-substring 10000 | 8.2069 / 11.426 / 31.028 (**11.426**) | 7.824 / 7.5183 / 6.6905 (**7.5183**) | 0.062587 / 0.07787 / 0.061041 (**0.062587**) |
| string-indexof 100000 | 84.406 / 114.66 / 129.96 (**114.66**) | 68.013 / 63.281 / 63.193 (**63.281**) | 1.9496 / 2.6894 / 1.9121 (**1.9496**) |
| string-includes 100000 | 74.202 / 67.897 / 63.236 (**67.897**) | 82.991 / 68.064 / 59.826 (**68.064**) | 1.9203 / 2.0791 / 1.8731 (**1.9203**) |
| string-slice 100000 | 78.68 / 67.87 / 69.049 (**69.049**) | 76.5 / 73.782 / 69.401 (**73.782**) | 0.42516 / 0.45848 / 0.4335 (**0.4335**) |
| string-substring 100000 | 93.064 / 68.501 / 74.362 (**74.362**) | 94.481 / 75.088 / 65.228 (**75.088**) | 0.51394 / 0.59631 / 0.58193 (**0.58193**) |
