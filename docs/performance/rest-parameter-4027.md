# Parameter-bound four-number rest calls

On Windows x64 with .NET SDK 10.0.405, the median time for 100,000 calls through
a parameter fell from **0.280 to 0.159 ms**. The longer warmup below gave **0.340
to 0.140 ms**. All six pairs improved. The gap to Node remains, and background
builds and tests contributed considerable noise. [Issue #4027](https://github.com/nickna/SharpTS/issues/4027)

The [compiler](../../src/SharpTS/Compilation/ILCompiler.Functions.cs) nominates
at most one eligible four-number declaration for a parameter from visible calls.
The [loop](../../src/SharpTS/Compilation/ILEmitter.NumericRestReduction.cs)
checks the actual wrapper's numeric entry and compares its method by reference
with the expected declaration before the first iteration. An exact match calls
the scalar companion directly. A different capable method keeps the delegate
loop. A missing capability or nonnumeric seed keeps ordinary JavaScript addition.

## Reproduction

Compile the unchanged [driver](../../benchmarks/cross-runtime/scripts/language-hot-paths.ts)
with the Release CLIs from `b0cace56e` and this change using
`--no-tsconfig --compile benchmarks/cross-runtime/scripts/language-hot-paths.ts -o <guest.dll> --verify`.
Both passed IL verification. Set `SHARPTS_BENCH_CASE` and `SHARPTS_BENCH_PARAM` per
row, `SHARPTS_BENCH_WARMUP_MS=500` and `SHARPTS_BENCH_SAMPLE_MS=300`. Run
`dotnet <guest.dll>` for each build and
`node --experimental-strip-types benchmarks/cross-runtime/scripts/language-hot-paths.ts`
with Node v22.23.2. Each cell gives three fresh-process means in ms per invocation.
The compiled order reversed in the second launch. Every driver checksum passed.

| Case | Calls | Main | Candidate | Node |
|---|---:|---|---|---|
| `unknown-target-numeric-rest` | 100,000 | 0.27966 / 0.31237 / 0.25930 | 0.18674 / 0.15914 / 0.10213 | 0.098875 / 0.058413 / 0.054388 |
| `stable-numeric-rest` | 10,000 | 0.0059606 / 0.0059835 / 0.0056904 | 0.0065709 / 0.0056981 / 0.0062663 | 0.0044327 / 0.0048508 / 0.0046942 |
| `stable-numeric-rest` | 100,000 | 0.063692 / 0.059417 / 0.061617 | 0.059987 / 0.066520 / 0.060948 | 0.051283 / 0.052638 / 0.055857 |
| `selected-numeric-rest` | 100,000 | 0.11258 / 0.18510 / 0.43923 | 0.11100 / 0.15897 / 0.40814 | 0.57371 / 1.7782 / 0.64889 |
| `alternating-target-numeric-rest` | 100,000 | 0.55626 / 0.36545 / 0.49033 | 0.98057 / 0.60529 / 0.38723 | 1.0183 / 0.50558 / 1.0546 |
| `mixed-target-numeric-rest` | 100,000 | 0.89697 / 0.78841 / 1.1759 | 0.37891 / 0.30832 / 0.36052 | 0.81909 / 1.5385 / 0.86303 |
| `indirect-numeric-rest` | 100,000 | 0.065118 / 0.061512 / 0.065138 | 0.059248 / 0.066909 / 0.063179 | 0.062448 / 0.056941 / 0.060983 |
| `flattened-rest-control` | 10,000 | 0.0070744 / 0.023943 / 0.025157 | 0.011760 / 0.025619 / 0.020458 | 0.021815 / 0.019758 / 0.028083 |
| `flattened-rest-control` | 100,000 | 0.22373 / 0.25024 / 0.18512 | 0.21850 / 0.23228 / 0.19756 | 0.20574 / 0.20947 / 0.16902 |

A second run with a 1,500 ms warmup and 800 ms sample rechecked the parameter
case and the apparent slowdown in the alternating control. The latter's median
difference narrowed to 0.007 ms.

| Case | Calls | Main | Candidate | Node |
|---|---:|---|---|---|
| `unknown-target-numeric-rest` | 100,000 | 0.38522 / 0.32492 / 0.33976 | 0.12381 / 0.14025 / 0.21082 | 0.062273 / 0.068609 / 0.074989 |
| `alternating-target-numeric-rest` | 100,000 | 0.66262 / 0.45769 / 0.39083 | 0.37348 / 0.49116 / 0.46495 | 0.74956 / 0.63347 / 0.55698 |

## Allocation and IL

The [allocation probe](numeric-rest-and-throw-diagnostics.md#reproduce-the-counters)
reported identical bytes per invocation on both builds at 0, 10,000 and 100,000
calls. The stable and flattened controls used 24 B each, the immutable alias used
120 B, and the parameter, selected, alternating and mixed cases used 48 B each.
Caching the expected method avoids 96 B of repeated handle resolution per
invocation measured in an intermediate build.

The parameter loop's method grew from 504 to 631 IL bytes. The candidate reads
`GetMethodInfo` at `0087`, calls the four-double companion at `00ef`, keeps the
delegate call at `0139` and retains `InvokeMethodValue` and `Add` at `020b` and
`0216`. The stable caller (171 bytes), companion (18), flattened control (157),
alias (222), selected (680) and alternating/mixed (641) had identical instruction
streams after resolving member and string tokens. Timing differences in those
controls cannot be attributed to different loop instructions. [Direct-call issue #3906](https://github.com/nickna/SharpTS/issues/3906)
