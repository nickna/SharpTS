# Final interpreter replay for string methods and Object.keys

The shipping revision `662c13b23` took 0.802× main's time, 0.836× August time and 1.030× the pre-review build's time across all 44 cases. All 220 independently computed checksums matched. In the 10 Object.keys and 12 string cases, the shipping build took 0.572× and 0.835× main's elapsed time, respectively. [Post-review measurements](#review-fix-confirmation)

All ten Object.keys cases were within 5% of August or faster. The remaining historical short-budget string result was `indexOf(100)`, which took 1.087× August time in three additional stock-budget pairs. With a longer warm-up it took 0.923× by paired median. The initial `includes(100)` outlier returned to within 1% in its stock-budget recheck. [Shipping search rechecks](#short-string-searches-after-review)

## Performance measurements before review

The performance build at `8460c261b` ran all ten unfiltered drivers again in fresh processes against merged main, August and Node. The two target drivers also ran on the block-only build. The launch means, checksums and follow-up diagnostics in the sections below describe this revision. The post-review confirmation appears after them. The initial baseline column refers to the independent three main/August rounds published with the earlier candidate at `17cb39ace`. [First candidate, baseline and numeric-key rechecks](interpreter-residual-3998-3999.md)

In the initial replay, merged main used 1.228× August time for the ten Object.keys cases and 1.078× for the twelve string cases. Nine key cases and six string cases took over 5% longer. The component studies compare direct enumeration, retained arrays, fixed string positions and checksum-only controls. [Key enumeration profiles](interpreter-keys-residual-3999.md) · [String operation profiles](interpreter-string-residual-3998.md)

In the full replay the candidate used 0.810× main's time and 0.866× August time across the 44 cases. In the target families, 10 of 12 string cases and 10 of 10 key cases finished within 5% of August or faster. All ten Object.keys cases in #3999 beat August by over 5%, including numeric keys at 10,000 iterations (10.53 ms versus 18.29 ms).

The remaining #3998 result is `indexOf(100)` at the start of the short-budget driver. Across eleven stock-budget launches the final/August ratio of median means was 1.253×, with a 0.917× median paired ratio. At 1,500 ms warm-up and sampling budgets, it beat August in all six rounds (0.901× paired). The initial `includes(100)` outlier did not repeat across eleven launches. Its ratio of medians was 1.008× and its median paired ratio was 0.961×. Swapping the callbacks moved the much higher absolute launch means to the new first operation, `includes`. [Search rechecks and controls](#rechecks-of-100-iteration-string-searches)

## Timings by family

Each ratio divides the median candidate launch mean by the corresponding reference median. Family and combined figures are geometric means weighted equally by case. Counts give the number of cases faster by over 5%, within 5%, and slower by over 5%, respectively.

| Family | Cases | Candidate / main | Faster/within/slower | Candidate / August | Faster/within/slower |
|---|---:|---:|---:|---:|---:|
| object-keys | 10 | 0.498 | 10/0/0 | 0.614 | 10/0/0 |
| string-intrinsics | 12 | 0.877 | 11/1/0 | 0.946 | 9/1/2 |
| array-destructure | 2 | 1.020 | 0/2/0 | 1.998 | 0/0/2 |
| array-includes | 2 | 0.858 | 1/1/0 | 0.807 | 2/0/0 |
| brainfuck | 3 | 0.974 | 1/2/0 | 1.188 | 0/0/3 |
| date-numeric | 3 | 0.889 | 3/0/0 | 1.447 | 0/0/3 |
| regex | 3 | 1.141 | 0/1/2 | 1.255 | 0/1/2 |
| regex-replace | 3 | 0.980 | 0/3/0 | 1.118 | 0/0/3 |
| regex-validator | 3 | 0.889 | 2/1/0 | 0.482 | 3/0/0 |
| sort | 3 | 0.996 | 0/2/1 | 0.480 | 3/0/0 |
| All cases | 44 | 0.810 | 28/13/3 | 0.866 | 27/2/15 |

### Block-only control

The target-family rounds included a fifth interpreter with only the block entry and lexical storage changes. The final candidate also reduces receiver and method dispatch work and handles packed string arrays in the numeric-key join. The ratios compare medians case by case before taking the family geometric mean. [Matched join-only trial, allocations and checksums](interpreter-keys-residual-3999.md#numeric-keys-in-the-original-driver-order)

| Family | Block only / main | Candidate / block only |
|---|---:|---:|
| object-keys | 0.856 | 0.582 |
| string-intrinsics | 0.976 | 0.898 |

## Target cases

Times are median launch means in milliseconds. The initial main/August column is from the independent run before the candidate was frozen. The other columns are from the four-engine replay.

| Case | Initial main / August | August ms | Main ms | Candidate ms | Node ms | Candidate / main | Candidate / August |
|---|---:|---:|---:|---:|---:|---:|---:|
| `object-keys-exact?n=10000` | 0.972 | 40.215 | 39.796 | 23.449 | 0.060352 | 0.589 | 0.583 |
| `object-keys-numeric?n=10000` | 1.528 | 18.29 | 27.521 | 10.529 | 1.7184 | 0.383 | 0.576 |
| `object-keys-mutated?n=10000` | 1.179 | 7.3302 | 8.5656 | 6.1552 | 0.051232 | 0.719 | 0.840 |
| `object-keys-accessor?n=10000` | 1.174 | 7.1744 | 8.722 | 6.3601 | 0.75773 | 0.729 | 0.886 |
| `object-keys-proxy?n=10000` | 1.244 | 47.332 | 55.619 | 28.097 | 8.5376 | 0.505 | 0.594 |
| `object-keys-exact?n=100000` | 1.321 | 76.393 | 91.302 | 55.896 | 0.5109 | 0.612 | 0.732 |
| `object-keys-numeric?n=100000` | 1.180 | 263.21 | 379.56 | 86.345 | 17.052 | 0.227 | 0.328 |
| `object-keys-mutated?n=100000` | 1.267 | 92.727 | 107.93 | 60.595 | 0.47404 | 0.561 | 0.653 |
| `object-keys-accessor?n=100000` | 1.224 | 90.363 | 110.66 | 60.972 | 6.9927 | 0.551 | 0.675 |
| `object-keys-proxy?n=100000` | 1.262 | 409.96 | 543.06 | 198.52 | 85.458 | 0.366 | 0.484 |
| `string-indexof?n=100` | 1.326 | 0.16341 | 0.30488 | 0.26054 | 0.0016729 | 0.855 | 1.594 |
| `string-includes?n=100` | 1.202 | 0.069826 | 0.081919 | 0.075009 | 0.0016882 | 0.916 | 1.074 |
| `string-slice?n=100` | 1.058 | 0.075406 | 0.074936 | 0.066647 | 0.0003172 | 0.889 | 0.884 |
| `string-substring?n=100` | 1.030 | 0.077326 | 0.073435 | 0.065682 | 0.0003631 | 0.894 | 0.849 |
| `string-indexof?n=10000` | 1.041 | 6.5403 | 6.8342 | 5.676 | 0.16559 | 0.831 | 0.868 |
| `string-includes?n=10000` | 1.119 | 6.7512 | 7.3356 | 6.0253 | 0.16409 | 0.821 | 0.892 |
| `string-slice?n=10000` | 1.080 | 7.3537 | 7.3654 | 7.376 | 0.042977 | 1.001 | 1.003 |
| `string-substring?n=10000` | 1.050 | 7.4174 | 7.5567 | 6.6889 | 0.051852 | 0.885 | 0.902 |
| `string-indexof?n=100000` | 1.032 | 65.963 | 66.094 | 58.578 | 1.6961 | 0.886 | 0.888 |
| `string-includes?n=100000` | 1.024 | 66.043 | 70.211 | 57.663 | 1.6502 | 0.821 | 0.873 |
| `string-slice?n=100000` | 1.009 | 73.472 | 71.142 | 61.84 | 0.42703 | 0.869 | 0.842 |
| `string-substring?n=100000` | 1.001 | 73.071 | 73.122 | 63.63 | 0.5312 | 0.870 | 0.871 |

## Regex and sort control rechecks

The unfiltered stock replay put three control cases above main's time by over 5%. To test whether the differences persisted, run the original regex and sort drivers with all three sizes in their original order. Each launch used a 1,000 ms warm-up and 1,000 ms sample target. Three fresh main/candidate pairs ran for each family. The engine order reversed in round two. Main ran first for regex in rounds one and three, and the candidate ran first for sort. All six driver checksums matched the independent Node run.

| Driver and size | Stock candidate / main | Main launch means (ms) | Candidate launch means (ms) | Candidate / main medians | Median paired ratio |
|---|---:|---|---|---:|---:|
| `regex/regex?n=100` | 1.434 | 0.034863, 0.035603, 0.035488 | 0.0356, 0.034739, 0.034669 | 0.979 | 0.977 |
| `regex/regex?n=1000` | 1.073 | 0.30892, 0.29305, 0.28947 | 0.29142, 0.29924, 0.2938 | 1.003 | 1.015 |
| `sort/sort?n=10000` | 1.052 | 5.5531, 5.5146, 5.4062 | 5.2496, 5.2684, 5.425 | 0.955 | 0.955 |

## Rechecks of 100-iteration string searches

The full replay measured the final candidate at 1.594× August time for `indexOf` and 1.074× for `includes` at 100 iterations. These are the first two cases in the original driver. Six additional rounds ran all twelve cases with the unchanged v3 driver order and stock 100 ms warm-up and 300 ms sampling target. The rounds cover all six orders of August (A), intermediate `17cb39ace` (I) and the final candidate (C).

All launch means are milliseconds per invocation. Each process ran once in its indicated position.

| Round | Order | August indexOf | Final indexOf | August includes | Final includes | Intermediate indexOf | Intermediate includes |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | ACI | 0.1616801 | 0.2101640 | 0.0688411 | 0.0674059 | 0.2083979 | 0.0653422 |
| 2 | ICA | 0.1798983 | 0.1649673 | 0.0685855 | 0.0635416 | 0.1904758 | 0.0673977 |
| 3 | IAC | 0.1740956 | 0.2302863 | 0.0696097 | 0.0736850 | 0.2330216 | 0.0683442 |
| 4 | CAI | 0.3025110 | 0.2193882 | 0.0788016 | 0.0665634 | 0.2102283 | 0.0683189 |
| 5 | AIC | 0.3304286 | 0.2102459 | 0.0786431 | 0.0659686 | 0.2288551 | 0.0661393 |
| 6 | CIA | 0.1838420 | 0.2493391 | 0.0731199 | 0.0926878 | 0.2374155 | 0.0709170 |

For `indexOf`, the ratio of the final and August median launch means was 1.181×. The median of the six within-round ratios was 1.108×, with 3 rounds faster. The median final/intermediate within-round ratio was 0.998×.

For `includes`, the ratio of the final and August median launch means was 0.939×. The median of the six within-round ratios was 0.953×, with 4 rounds faster. The median final/intermediate within-round ratio was 1.015×.

### Longer warm-up at the same input size

A further six pairs alternated August and the final candidate and set only the parameter filter to 100. This preserved the order of the four 100-iteration operations, including the two searches. Each launch used a 1,500 ms warm-up and 1,500 ms sample target.

All launch means are milliseconds per invocation. Each process ran once in its indicated position.

| Round | Order | August indexOf | Final indexOf | August includes | Final includes |
|---:|---|---:|---:|---:|---:|
| 1 | AC | 0.0673814 | 0.0616985 | 0.0693138 | 0.0607405 |
| 2 | CA | 0.0675851 | 0.0591225 | 0.0686221 | 0.0608399 |
| 3 | AC | 0.0673464 | 0.0599460 | 0.0702828 | 0.0601796 |
| 4 | CA | 0.0670737 | 0.0599387 | 0.0682780 | 0.0599260 |
| 5 | AC | 0.0645444 | 0.0597689 | 0.0669292 | 0.0622482 |
| 6 | CA | 0.0656663 | 0.0596727 | 0.0665586 | 0.0592383 |

For `indexOf`, the ratio of the final and August median launch means was 0.891×. The median of the six within-round ratios was 0.901×, with 6 rounds faster.

For `includes`, the ratio of the final and August median launch means was 0.883×. The median of the six within-round ratios was 0.882×, with 6 rounds faster.

### Tiered compilation control

Two more paired rounds used the stock 100/300 ms budgets and the full unfiltered string driver. Both ordinary .NET defaults and `DOTNET_TieredCompilation=0` were tested. Round one ran the default pair first, then the pair with tiering disabled. Round two reversed both the pair order and the engine order within each pair. All values are fresh launch means in milliseconds.

| Round | Tiered compilation | First engine | August indexOf | Final indexOf | August includes | Final includes |
|---:|---|---|---:|---:|---:|---:|
| 1 | default | aug | 0.3578955 | 0.2633016 | 0.1084061 | 0.0741793 |
| 1 | off | candidate | 0.1091226 | 0.1088144 | 0.1136500 | 0.1162623 |
| 2 | off | aug | 0.1100836 | 0.1091906 | 0.1139355 | 0.1084466 |
| 2 | default | candidate | 0.3319627 | 0.2436249 | 0.0797078 | 0.0798729 |

The median paired ratio for `string-indexof` at 100 iterations was 0.735× at default tiering and 0.995× with tiering disabled.

The median paired ratio for `string-includes` at 100 iterations was 0.843× at default tiering and 0.987× with tiering disabled.

Across the three cohort rounds, six three-engine rounds and two default-tiering pairs, there were eleven original-order stock-budget launches per build. The groups used different engine orders. The table retains both the cohort's ratio of medians and the median within-round ratio.

| Case at 100 | Candidate / August medians | Median within-round ratio | Rounds candidate faster | August range ms | Candidate range ms |
|---|---:|---:|---:|---:|---:|
| `string-indexof` | 1.253 | 0.917 | 6/11 | 0.1584–0.3849 | 0.1650–0.2702 |
| `string-includes` | 1.008 | 0.961 | 7/11 | 0.0686–0.1084 | 0.0635–0.0927 |

### Order of the first two callbacks

A diagnostic copied the driver and exchanged its first two entire bench statements. The source bytes of each callback, its name and inputs, the other cases, and the v3 harness were unchanged. This made `includes` the first 100-iteration operation and `indexOf` the second. The three fresh August/final pairs used default JIT settings, a 100 ms warm-up, a 300 ms sample target and no filters. All twelve reordered checksums on August, the final candidate and Node matched the original driver.

SHA-256 was `700b7892438d99eb5143098ddcca2916477d8a690a346bfa6b28a630b7cbc86e` for the original source, `c5ace632f4eaafc5d69f3bb1751df0b1cc0340bd563d81887c2e681a2c7b5917` for the reordered source and `bfc17e3b04319d089a596b7eafcf9ca01fd4cedbf7ed200469f2c75c88f7f452` for the identical harness.

| Round | First engine | August includes (first) | Final includes (first) | August indexOf (second) | Final indexOf (second) |
|---:|---|---:|---:|---:|---:|
| 1 | August | 0.3365196 | 0.2345848 | 0.0772497 | 0.0681261 |
| 2 | Final | 0.3266029 | 0.2570697 | 0.0793948 | 0.0661063 |
| 3 | August | 0.1808654 | 0.2779228 | 0.0668683 | 0.0849142 |

For `includes`, the candidate/August ratio of median launch means was 0.787×. The median paired ratio was 0.787×.

For `indexOf`, the candidate/August ratio of median launch means was 0.882×. The median paired ratio was 0.882×.

### Sampling windows for the short string searches

Three additional August/final pairs ran the full string driver in its original order with stock 100 ms warm-up and 300 ms sampling budgets. The two CLIs alternated first position. After the normal benchmark line for each 100-iteration search, a diagnostic copy of the harness retained its existing samples and inner batch count. It printed both arrays after all twelve workloads finished. The timing loops, discarded calls and calculation of the ordinary benchmark means were unchanged. Keeping the arrays alive extends their lifetimes. In each of the six launches the reconstructed means, sample counts and elapsed work matched the harness output for both searches. The separate official checksum replay returned 500 for indexOf and 50 for includes on both CLIs and Node.

Each window contains whole samples covering the first or last 75 ms of timed work. The table gives milliseconds per 100-iteration guest call. Each entry is the median of the three launch-level statistics. The last column is the median within-pair ratio of the raw window means.

| Search | Window | August mean | Final mean | August sample median | Final sample median | Final/August |
|---|---|---:|---:|---:|---:|---:|
| indexOf | First 75 ms | 0.38552 | 0.31389 | 0.32873 | 0.30910 | 0.811× |
| indexOf | Last 75 ms | 0.16716 | 0.09682 | 0.14248 | 0.08606 | 0.579× |
| includes | First 75 ms | 0.08064 | 0.07057 | 0.08014 | 0.06824 | 0.824× |
| includes | Last 75 ms | 0.06939 | 0.06053 | 0.06887 | 0.05997 | 0.875× |

Both engines' indexOf means fell from the first to the last window in all three rounds. The August last-window means ranged from 0.07140 to 0.23101 ms and final from 0.08905 to 0.12397 ms. Within-pair final/August ratios for the complete indexOf series were 1.166×, 0.717× and 0.729×. The final build was faster in all three first windows but slower in the first round's last window. The timing of faster samples within this short measurement can therefore change the comparison. The windows alone cannot identify a particular JIT or GC event. For includes the final build was faster than August in both windows in all three pairs.

The original block-only allocation study explains the scope changes and gives the retained-array and string-checksum controls. The block-only elapsed times above are fresh measurements from the final session. [Block-only allocation measurements](interpreter-residual-3998-3999.md#what-the-block-change-saved)

## Reproduction

Run Windows x64 Release builds on an Intel Core i7-14700T with .NET SDK 10.0.404, .NET runtime 10.0.15 and Node v22.23.2. August was `572a2e31b` (CLI SHA-256 `58fb7aebdf6275c3423666e365248c9e7b312e9ceb9911d9bf3c04e8b8b806be`). Main was `bad1c2a91`, whose production sources match the saved `b5bac4f50` Release CLI (SHA-256 `af20fd0c1246788c2a3a5460b431b3b11f785db56a6b2df009119d739a760b15`). The candidate was `8460c261b` (CLI SHA-256 `66932c40800ef23dee4532301c8ef21032a9781b36426faf21cda26447935360`).

The ten workload drivers match the August Git blobs. Every revision ran the same absolute driver paths with v3 `lib/bench.ts` (Git blob `42c613c6909042c6bf7209be21d3372c434bc00d`). Clear `SHARPTS_BENCH_CASE`, `SHARPTS_BENCH_PARAM` and `SHARPTS_BENCH_LIST_CASES`. Use default JIT settings and set `SHARPTS_BENCH_WARMUP_MS=100` and `SHARPTS_BENCH_SAMPLE_MS=300`. Run each family in its original order with `dotnet <SharpTS.dll> --no-tsconfig <driver.ts>` or `node --experimental-strip-types --no-warnings <driver.ts>`. Keep the mean in every `BENCH` row.

For the initial two-family replay, start the first family with main, Node, August. Rotate this order left once per family and once more per round. For the full replay, start with main, Node, candidate, August and rotate left once per family in the order in the first table. Reverse each family's order for round two. Run the extra block-only interpreter after the four engines in rounds one and three and before them in round two, for the two target families only. Every launch was a separate process.

For the checksum check, run an otherwise identical copy of each driver with its single bench import replaced by the function below. All 176 engine/case results matched, including the independently run Node values. The 22 additional block-only checksums also matched.

```ts
export function bench(name: string, n: number, fn: () => number, expected?: number): void {
    console.log("CHECK:" + name + ":" + n + ":" + fn());
}
```

The original 22-case main/Node/August measurements underpin the initial baseline column. [Initial independent launch means](interpreter-residual-3998-3999.md#initial-replay-launch-means)

## Full replay launch means

| Case | Checksum | August | Main | Candidate | Node | Block only |
|---|---:|---|---|---|---|---|
| `object-keys/object-keys-exact?n=10000` | 40000 | 43.49185, 40.2150625, 37.810925 | 41.1032625, 39.536075, 39.7955125 | 23.4488077, 30.79906, 23.4171769 | 0.0634597, 0.060352, 0.0595787 | 46.1732125, 31.55094, 34.7402222 |
| `object-keys/object-keys-numeric?n=10000` | 10000 | 18.0848588, 20.57958, 18.2895059 | 27.5212545, 28.7444545, 26.0883583 | 10.507031, 13.8753591, 10.5292828 | 1.7184371, 1.7817947, 1.7015955 | 19.3713375, 19.3859812, 25.9203667 |
| `object-keys/object-keys-mutated?n=10000` | 30000 | 7.3826463, 7.3301643, 7.1127837 | 8.74216, 8.3891611, 8.5656056 | 6.1551918, 6.3830809, 6.1428367 | 0.0512323, 0.0558685, 0.047012 | 7.782359, 7.5449275, 7.638225 |
| `object-keys/object-keys-accessor?n=10000` | 20000 | 7.0781442, 7.2845643, 7.1743619 | 8.9767059, 8.7219829, 8.5867286 | 6.3254417, 6.3600708, 6.3681771 | 0.757728, 0.7634462, 0.740248 | 7.7460308, 8.1991757, 7.9681711 |
| `object-keys/object-keys-proxy?n=10000` | 30000 | 48.413525, 47.331925, 45.3475625 | 55.782125, 55.521775, 55.618775 | 28.0970182, 27.5984636, 28.1262 | 8.7459086, 8.5098694, 8.5376167 | 54.1435875, 54.6873375, 53.462725 |
| `object-keys/object-keys-exact?n=100000` | 400000 | 78.0538375, 73.0291, 76.3933875 | 93.3824125, 88.4607875, 91.30235 | 56.7968375, 55.1622, 55.89615 | 0.5094754, 0.5116003, 0.5108985 | 82.298625, 77.1462125, 77.3554125 |
| `object-keys/object-keys-numeric?n=100000` | 100000 | 224.7326375, 263.2072375, 287.076675 | 295.26365, 395.8681833, 379.5625 | 88.4975625, 86.0019375, 86.34525 | 17.8197118, 17.0378722, 17.0517889 | 322.1181429, 296.5683143, 314.8852571 |
| `object-keys/object-keys-mutated?n=100000` | 300000 | 91.5415, 93.4417125, 92.7274875 | 106.9708125, 107.9255875, 111.6760375 | 60.2214875, 60.5953, 61.4305625 | 0.4752445, 0.4740437, 0.4667121 | 89.4545125, 87.1205125, 86.4754375 |
| `object-keys/object-keys-accessor?n=100000` | 200000 | 88.264325, 91.7273, 90.36275 | 125.2997875, 108.4202, 110.6590375 | 60.619625, 60.9722875, 63.6034125 | 7.2776167, 6.9926767, 6.955475 | 87.5850125, 86.4857625, 86.74995 |
| `object-keys/object-keys-proxy?n=100000` | 300000 | 403.52414, 409.96474, 418.6042 | 545.919375, 535.164775, 543.063875 | 203.415975, 198.5168375, 195.491175 | 87.6574875, 83.935475, 85.457775 | 544.26825, 527.579775, 513.197 |
| `string-intrinsics/string-indexof?n=100` | 500 | 0.3848847, 0.1634132, 0.1583625 | 0.3509535, 0.3048821, 0.3040028 | 0.2605378, 0.2701587, 0.2119476 | 0.0016334, 0.0016729, 0.0017248 | 0.2586442, 0.2979266, 0.2956541 |
| `string-intrinsics/string-includes?n=100` | 50 | 0.0928499, 0.0698263, 0.0694814 | 0.0903234, 0.0795984, 0.0819191 | 0.0750088, 0.0810878, 0.0667548 | 0.0016882, 0.0016574, 0.0018037 | 0.0835642, 0.0816899, 0.0921395 |
| `string-intrinsics/string-slice?n=100` | 1450 | 0.0774996, 0.0754059, 0.0742762 | 0.074936, 0.0740338, 0.0757571 | 0.0650919, 0.0694823, 0.0666467 | 0.0003172, 0.0002996, 0.0003512 | 0.0737682, 0.0745745, 0.0741649 |
| `string-intrinsics/string-substring?n=100` | 1450 | 0.0773258, 0.075687, 0.083108 | 0.0734354, 0.0725475, 0.0753293 | 0.067305, 0.0656086, 0.0656821 | 0.0003899, 0.0003167, 0.0003631 | 0.0727517, 0.0760252, 0.0715552 |
| `string-intrinsics/string-indexof?n=10000` | 50000 | 6.5403239, 6.470683, 7.1495429 | 6.9426886, 6.8342205, 6.8331295 | 5.6759623, 5.6462778, 5.8533654 | 0.1655937, 0.1686855, 0.1635524 | 6.5179957, 6.5959217, 6.4961702 |
| `string-intrinsics/string-includes?n=10000` | 5000 | 6.7512, 6.6870733, 7.1183628 | 7.3355683, 7.0349791, 7.4131561 | 6.1911184, 6.025274, 5.9263961 | 0.1640925, 0.1632027, 0.1683087 | 6.6363913, 6.9090068, 6.6426196 |
| `string-intrinsics/string-slice?n=10000` | 145000 | 7.4267293, 7.235069, 7.3536976 | 7.3653537, 7.103714, 7.3902976 | 8.4595028, 6.2002265, 7.3759707 | 0.050647, 0.0429769, 0.0425765 | 6.9702955, 7.2760286, 7.0272233 |
| `string-intrinsics/string-substring?n=10000` | 145000 | 7.4174, 7.1957976, 7.4674439 | 7.660535, 7.5566625, 7.4478146 | 7.3356317, 6.2598917, 6.6888822 | 0.0542009, 0.0518515, 0.0517933 | 7.55418, 7.659035, 7.1548571 |
| `string-intrinsics/string-indexof?n=100000` | 500000 | 65.3182375, 68.5675, 65.962775 | 66.094125, 65.7254125, 71.62125 | 58.577975, 57.2050375, 61.3275375 | 1.7798432, 1.6303314, 1.6961412 | 66.771025, 64.8544, 66.0543125 |
| `string-intrinsics/string-includes?n=100000` | 50000 | 66.04335, 66.2418875, 65.158125 | 70.211475, 69.4092125, 72.6955125 | 56.5371375, 57.6631125, 62.4657875 | 1.6383321, 1.6502412, 1.751432 | 68.186175, 68.904475, 65.37165 |
| `string-intrinsics/string-slice?n=100000` | 1450000 | 73.4132, 74.2495125, 73.472425 | 71.14185, 69.7259375, 73.3965625 | 61.0252125, 61.8402, 64.929975 | 0.4257761, 0.4366084, 0.4270318 | 70.3089875, 70.3868875, 71.88465 |
| `string-intrinsics/string-substring?n=100000` | 1450000 | 76.2296375, 72.8900375, 73.0712125 | 70.885675, 73.1216375, 79.0111 | 63.6298, 63.5671, 63.8613 | 0.5424747, 0.5312025, 0.5305749 | 72.3761875, 71.455875, 69.851825 |
| `array-destructure/array-destructure?n=10000` | 30000 | 23.1538231, 13.0757174, 14.3911524 | 37.89585, 30.95191, 38.9583875 | 42.84955, 38.1278875, 39.529775 | 0.0086837, 0.0083938, 0.0082079 | — |
| `array-destructure/array-destructure?n=100000` | 300000 | 57.0547375, 51.1226625, 51.191975 | 90.0713375, 72.981425, 74.5982875 | 77.950075, 74.3663625, 71.6646375 | 0.1036221, 0.0974579, 0.0974882 | — |
| `array-includes/array-includes?n=1000` | 255 | 4.1704042, 2.4227452, 2.0587877 | 2.6560708, 2.326955, 2.8886452 | 1.6422459, 2.5425093, 1.93872 | 0.0705609, 0.0682538, 0.0673386 | — |
| `array-includes/array-includes?n=10000` | 255 | 8.9390647, 7.7728718, 7.7518256 | 6.2168469, 6.261714, 6.4595213 | 6.3192292, 6.4382426, 6.1457143 | 0.699993, 0.6697342, 0.6900936 | — |
| `brainfuck/brainfuck?n=50` | 250 | 58.0713, 54.91055, 52.5763625 | 64.5949875, 62.040675, 61.52935 | 62.3588, 65.6795, 59.964975 | 0.2531003, 0.2303548, 0.2525276 | — |
| `brainfuck/brainfuck?n=500` | 196 | 478.81532, 471.50896, 483.13644 | 632.398075, 609.16755, 606.927325 | 618.787375, 591.81135, 591.684625 | 1.3311805, 1.4499618, 1.3514359 | — |
| `brainfuck/brainfuck?n=5000` | 168 | 4949.2809, 4853.0825, 4835.1922 | 6178.1389, 6127.5752, 5999.5934 | 5790.6441, 5774.4077, 5810.9236 | 22.2527429, 22.7133214, 22.3926071 | — |
| `date-numeric/date-numeric?n=100` | 4950 | 0.1519132, 0.1524534, 0.3349893 | 0.4689545, 0.4120236, 0.4067281 | 0.3401183, 0.4379215, 0.3431871 | 0.0011874, 0.0011413, 0.0011575 | — |
| `date-numeric/date-numeric?n=10000` | 49995000 | 5.1556847, 4.7795238, 5.6230704 | 6.9225636, 6.3638021, 6.5228979 | 5.7456906, 6.2138776, 5.9438706 | 0.1101682, 0.1112804, 0.1040076 | — |
| `date-numeric/date-numeric?n=100000` | 4999950000 | 48.5832375, 47.4294625, 46.698625 | 59.736975, 59.01765, 60.3051 | 58.48535, 55.339275, 54.7588 | 1.0920567, 1.0912316, 1.0808058 | — |
| `regex/regex?n=100` | 3401 | 0.1454374, 0.1168388, 0.1201117 | 0.2212673, 0.1196667, 0.1494871 | 0.2142928, 0.2587593, 0.1332474 | 0.0189082, 0.0177714, 0.0177898 | — |
| `regex/regex?n=1000` | 34001 | 0.3003572, 0.2951172, 0.3062282 | 0.3394812, 0.3181015, 0.324433 | 0.3532594, 0.3482644, 0.3217113 | 0.1901107, 0.1919136, 0.1955688 | — |
| `regex/regex?n=10000` | 340001 | 3.8014203, 3.2480043, 3.400427 | 3.8003747, 3.3649626, 3.2265591 | 3.2518946, 3.3512711, 3.2131372 | 2.5706103, 2.5862181, 2.5130158 | — |
| `regex-replace/regex-replace?n=100` | 2300 | 0.7467015, 0.6639949, 0.7291665 | 0.8250332, 0.8306323, 0.8304301 | 0.8831941, 0.8035492, 0.7431517 | 0.0108817, 0.0109252, 0.0105891 | — |
| `regex-replace/regex-replace?n=10000` | 230000 | 26.5151417, 26.4431417, 24.7039 | 28.9221545, 28.5068818, 30.57184 | 30.81031, 28.5738545, 29.5675364 | 1.0609657, 1.0903112, 1.0461934 | — |
| `regex-replace/regex-replace?n=100000` | 2300000 | 378.31875, 368.0010833, 385.2280167 | 445.52696, 451.02454, 455.62482 | 426.87612, 434.2644, 429.116 | 10.2261133, 10.3227767, 10.8017536 | — |
| `regex-validator/regex-validator?n=100` | 100 | 0.4766371, 0.4401902, 0.3818308 | 0.4474146, 0.364934, 0.3167338 | 0.3462753, 0.3041741, 0.256023 | 0.0014993, 0.0014894, 0.0014978 | — |
| `regex-validator/regex-validator?n=10000` | 10000 | 21.0577267, 23.0822923, 22.1341571 | 11.2587607, 9.525375, 10.4177207 | 10.364, 9.0007294, 8.8861471 | 0.1513576, 0.1448539, 0.1479152 | — |
| `regex-validator/regex-validator?n=100000` | 100000 | 314.9101571, 330.5438, 332.0400714 | 132.54395, 137.108, 135.5861875 | 132.07715, 129.3219375, 134.5645625 | 1.6891208, 1.491551, 1.4518638 | — |
| `sort/sort?n=100` | 2204604455 | 0.1690093, 0.2957372, 0.1528227 | 0.0831485, 0.0914773, 0.0899039 | 0.0837909, 0.1068624, 0.0855009 | 0.0098459, 0.0091065, 0.0091614 | — |
| `sort/sort?n=1000` | 2149745202 | 0.7005933, 0.9119918, 0.7145176 | 0.4183403, 0.4414722, 0.4562401 | 0.4362387, 0.4909131, 0.4179958 | 0.26232, 0.2137109, 0.2146391 | — |
| `sort/sort?n=10000` | 2147240973 | 15.69855, 13.8672, 15.025295 | 5.069765, 5.5897463, 5.1135 | 5.6786981, 5.3813089, 5.1408627 | 3.0736286, 2.9218845, 3.0339838 | — |

## Review-fix confirmation

Release candidate `662c13b23` (CLI SHA-256 `cfba24f72e1fcdd19a3a58dcf7b8557f4809ac080e87a8478ce351174954437d`) was compared with the performance build `8460c261b`, merged main and August following review fixes. Every launched family used the original unfiltered v3 driver and stock 100 ms warm-up and 300 ms sampling target. Each engine ran in three fresh processes. Run the first family in the order main, Node, candidate, August, performance build. Rotate left once per family in full-replay table order and reverse the order for round two.

All 220 independently collected engine/case checksums matched. Ratios below are geometric means of case-level ratios of medians.

| Cases | Count | Review / performance build | Review / August | Review / main |
|---|---:|---:|---:|---:|
| Object.keys | 10 | 1.127 | 0.692 | 0.572 |
| String methods | 12 | 1.017 | 0.878 | 0.835 |
| Eight control families | 22 | 0.995 | 0.887 | 0.915 |
| Full cohort | 44 | 1.030 | 0.836 | 0.802 |

Against main, 35 cases were faster by over 5%, seven finished within 5%, and two took over 5% longer. The two were regex at 100 iterations (1.189× main) and sort at 10,000 iterations (1.077× main). Compared directly with the pre-review build, this shipping revision took 1.030× across all 44 cases and 1.127× for Object.keys.

In the original-order cohort, all ten key cases were within 5% of August or faster. The numeric 10,000-iteration case took 16.13 ms versus 17.86 ms on August. All 12 string cases beat merged main. The two short searches were slower than August by the ratio of medians, with `indexOf(100)` at 1.091× and `includes(100)` at 1.117×. The other ten string cases beat August by over 5%.

The shipping allocation probes measured 13,763,032 bytes for 10,000 iterations of numeric keys with a join and 27,924,578 bytes for the proxy loop. The fixed and fresh string controls each used 3,342,336 bytes per 4,096 calls. [Key allocation measurements](interpreter-keys-residual-3999.md) · [String allocation measurements](interpreter-string-residual-3998.md)

### Short string searches after review

Two additional paired comparisons used August and the shipping build. The stock set ran the full unfiltered driver in its original order with a 100 ms warm-up and a 300 ms sample target. The warmed set retained all four 100-iteration cases in their original order with a 1,500 ms warm-up and 1,500 ms sample target. Each set used three fresh pairs. August ran first in rounds one and three, and the shipping build ran first in round two. Times are milliseconds per 100-iteration callback.

| Warm-up / sample ms | Case | August launch means | Shipping launch means | Shipping / August medians | Median paired ratio |
|---|---|---|---|---:|---:|
| 100 / 300 | `string-indexof` | 0.1717115, 0.2212727, 0.2061159 | 0.2661615, 0.1540196, 0.2240005 | 1.087 | 1.087 |
| 100 / 300 | `string-includes` | 0.0676060, 0.0646377, 0.0652234 | 0.0875181, 0.0625788, 0.0656669 | 1.007 | 1.007 |
| 1500 / 1500 | `string-indexof` | 0.0614729, 0.0628925, 0.0646996 | 0.0587554, 0.0580598, 0.0584121 | 0.929 | 0.923 |
| 1500 / 1500 | `string-includes` | 0.0627391, 0.0619366, 0.0628935 | 0.0577446, 0.0584569, 0.0587569 | 0.932 | 0.934 |

The short `indexOf(100)` gap in #3998 repeated in the shipping recheck (1.087× median paired). With the larger timing budgets `indexOf` measured 0.923×, faster in 3 of three pairs. The stock `includes(100)` outlier returned to within 5% (1.007×), and the warmed ratio was 0.934×, faster in 3 of three. The earlier order, tiering and sample-window diagnostics used the pre-review build.

<details>
<summary>Three launch means for every case</summary>

| Family and case | Checksum | August means ms | Main means ms | Performance build means ms | Review build means ms | Node means ms | Review / performance build | Review / August |
|---|---:|---|---|---|---|---|---:|---:|
| `object-keys/object-keys-exact?n=10000` | 40000 | 38.3074, 40.60515, 38.305375 | 43.6335625, 42.4636375, 38.4734375 | 28.2350545, 23.4815231, 32.30465 | 32.06904, 27.9675727, 34.1072556 | 0.0623688, 0.0807076, 0.0683252 | 1.136 | 0.837 |
| `object-keys/object-keys-numeric?n=10000` | 10000 | 17.8630588, 18.2396294, 16.9286722 | 26.3017, 41.723575, 20.4630667 | 11.2738593, 10.2237233, 16.7081611 | 19.8119375, 11.7489423, 16.1303105 | 1.7363387, 1.8903906, 1.7548257 | 1.431 | 0.903 |
| `object-keys/object-keys-mutated?n=10000` | 30000 | 7.61551, 7.2726048, 8.3405889 | 8.86795, 9.4938125, 8.6834086 | 6.2069163, 6.2208633, 6.7549578 | 6.4244277, 6.4249809, 7.1503786 | 0.0529837, 0.0690423, 0.0475236 | 1.033 | 0.844 |
| `object-keys/object-keys-accessor?n=10000` | 20000 | 7.1453651, 7.1271326, 7.5915375 | 8.72856, 10.0459133, 8.4793444 | 6.3954191, 6.3356396, 6.5470717 | 6.6304652, 7.3244829, 7.2425881 | 0.6781633, 1.1749219, 0.7404882 | 1.132 | 1.014 |
| `object-keys/object-keys-proxy?n=10000` | 30000 | 47.2499625, 44.82605, 51.6450875 | 54.8155, 54.3229625, 54.468375 | 28.0681545, 30.19768, 27.9597909 | 28.5698273, 30.03763, 30.22792 | 8.4621667, 13.8836455, 8.4113389 | 1.070 | 0.636 |
| `object-keys/object-keys-exact?n=100000` | 400000 | 71.790425, 87.3458875, 74.0661375 | 92.3772, 113.3210125, 87.6120125 | 57.19985, 56.6667125, 57.4013125 | 58.6939625, 57.6542375, 60.5062625 | 0.5088232, 0.8526145, 0.502608 | 1.026 | 0.792 |
| `object-keys/object-keys-numeric?n=100000` | 100000 | 291.2146125, 235.583475, 358.4553833 | 299.7459857, 510.83246, 418.7149 | 84.70015, 86.2901875, 90.5449125 | 91.9095625, 86.6852125, 91.554575 | 17.0976222, 34.9082333, 17.1224778 | 1.061 | 0.314 |
| `object-keys/object-keys-mutated?n=100000` | 300000 | 93.5493625, 108.99665, 106.24565 | 104.475925, 116.543875, 105.0620875 | 61.7224125, 61.0574875, 63.9257875 | 71.5549375, 66.9054875, 63.3928375 | 0.4617081, 0.8650274, 0.4687728 | 1.084 | 0.630 |
| `object-keys/object-keys-accessor?n=100000` | 200000 | 87.84325, 96.967325, 108.4818625 | 107.1067375, 114.5226875, 105.89285 | 61.627425, 61.2996625, 66.2357125 | 69.5536625, 71.05145, 61.0092875 | 6.8270955, 14.740581, 7.8043385 | 1.129 | 0.717 |
| `object-keys/object-keys-proxy?n=100000` | 300000 | 420.95848, 463.57866, 475.6764 | 592.027625, 595.358575, 530.19155 | 202.587475, 207.6884625, 205.4639375 | 206.51985, 251.71425, 299.7685143 | 84.182225, 101.171425, 83.96625 | 1.225 | 0.543 |
| `string-intrinsics/string-indexof?n=100` | 500 | 0.2240185, 0.1954514, 0.2747504 | 0.2597029, 0.3167018, 0.3051784 | 0.1744268, 0.2381861, 0.2200227 | 0.2344492, 0.2700324, 0.2443314 | 0.0017976, 0.0016925, 0.001653 | 1.110 | 1.091 |
| `string-intrinsics/string-includes?n=100` | 50 | 0.0699956, 0.0700699, 0.0702553 | 0.0887987, 0.0954719, 0.0805089 | 0.0659878, 0.0730284, 0.0696044 | 0.0686115, 0.0782793, 0.0952495 | 0.0016798, 0.0017816, 0.0017138 | 1.125 | 1.117 |
| `string-intrinsics/string-slice?n=100` | 1450 | 0.0756148, 0.0768908, 0.0750879 | 0.0765347, 0.0767852, 0.0758199 | 0.0674611, 0.0695718, 0.0717716 | 0.0656269, 0.0725906, 0.0656667 | 0.0002995, 0.0003364, 0.0003019 | 0.944 | 0.868 |
| `string-intrinsics/string-substring?n=100` | 1450 | 0.0914916, 0.0821955, 0.0770451 | 0.0797934, 0.0738983, 0.0776158 | 0.0664133, 0.0684024, 0.0668843 | 0.0656774, 0.0677048, 0.0680276 | 0.0003347, 0.0003972, 0.000349 | 1.012 | 0.824 |
| `string-intrinsics/string-indexof?n=10000` | 50000 | 7.6388225, 6.7444067, 7.0256605 | 6.9896209, 6.79728, 6.7940244 | 5.7880635, 6.7490267, 5.8524269 | 5.8685192, 6.209002, 5.9258373 | 0.1690823, 0.1671868, 0.1815235 | 1.013 | 0.843 |
| `string-intrinsics/string-includes?n=10000` | 5000 | 7.64043, 8.4485135, 6.8816545 | 7.5624625, 8.1543135, 7.9991447 | 5.794975, 6.2548104, 5.9145843 | 5.7122736, 6.4499213, 5.7119113 | 0.166209, 0.1684596, 0.1678225 | 0.966 | 0.748 |
| `string-intrinsics/string-slice?n=10000` | 145000 | 7.51177, 13.2029458, 7.2742857 | 7.3870146, 13.7190955, 8.0381974 | 6.3211417, 6.4224979, 6.3023917 | 6.6447587, 6.7290822, 6.114656 | 0.0431824, 0.0430161, 0.0493067 | 1.051 | 0.885 |
| `string-intrinsics/string-substring?n=10000` | 145000 | 7.4906268, 16.4091, 7.3127857 | 7.7068795, 15.8610105, 7.5806525 | 6.3379583, 6.4223553, 6.6409174 | 6.9162386, 6.7507956, 6.2959708 | 0.0520111, 0.0519897, 0.0575179 | 1.051 | 0.901 |
| `string-intrinsics/string-indexof?n=100000` | 500000 | 65.519225, 189.7430875, 74.382175 | 67.5582875, 74.7183375, 68.18915 | 57.3667125, 59.6159, 66.8140875 | 60.941925, 59.75795, 57.0535875 | 1.7156251, 1.7069676, 1.7285241 | 1.002 | 0.803 |
| `string-intrinsics/string-includes?n=100000` | 50000 | 66.4396625, 68.0187, 66.612475 | 72.1430125, 73.9175625, 70.7160375 | 58.3296125, 111.8802375, 59.0624875 | 58.3705375, 58.0603375, 56.9791875 | 1.7867524, 1.6403202, 1.6535214 | 0.983 | 0.872 |
| `string-intrinsics/string-slice?n=100000` | 1450000 | 73.141825, 83.1581875, 76.6555875 | 82.0799375, 79.0625875, 72.2396625 | 62.5727625, 69.9229375, 62.932975 | 62.1834625, 62.459675, 64.084375 | 0.4347766, 0.4249825, 0.4395165 | 0.992 | 0.815 |
| `string-intrinsics/string-substring?n=100000` | 1450000 | 81.4508125, 75.4535875, 74.6445375 | 73.56175, 73.4611625, 73.8413625 | 65.129625, 67.2639375, 64.84595 | 66.355925, 63.513325, 62.03455 | 0.5368355, 0.5295155, 0.5315707 | 0.975 | 0.842 |
| `array-destructure/array-destructure?n=10000` | 30000 | 18.8366688, 25.4934417, 25.6219667 | 40.344325, 41.69275, 43.9278625 | 41.025575, 41.4597, 42.447675 | 30.54785, 41.4327125, 65.5740125 | 0.0081199, 0.0079868, 0.0087153 | 0.999 | 1.625 |
| `array-destructure/array-destructure?n=100000` | 300000 | 53.8955125, 53.091325, 54.40625 | 75.957525, 83.217125, 78.8864875 | 75.8842, 76.5300375, 84.8033 | 75.3329375, 78.4252, 81.1711375 | 0.0990473, 0.1006423, 0.1064347 | 1.025 | 1.455 |
| `array-includes/array-includes?n=1000` | 255 | 4.1315219, 2.4592377, 2.8052075 | 3.6768293, 3.496786, 3.2286645 | 1.9878066, 3.4569149, 3.4611943 | 3.1665937, 3.0965186, 2.4234161 | 0.0695756, 0.0700757, 0.0731577 | 0.896 | 1.104 |
| `array-includes/array-includes?n=10000` | 255 | 10.3081367, 8.401325, 8.1739892 | 7.7152795, 7.0442256, 8.1646757 | 6.3139771, 7.2744548, 6.9008409 | 7.7335692, 6.9391409, 6.73926 | 0.7527795, 0.6971806, 0.7109597 | 1.006 | 0.826 |
| `brainfuck/brainfuck?n=50` | 250 | 58.7522625, 55.8397125, 59.643225 | 65.9545875, 73.9338, 76.3284875 | 62.9580125, 66.549725, 62.9254625 | 62.165075, 60.9589875, 72.6673875 | 0.2381358, 0.283877, 0.3100205 | 0.987 | 1.058 |
| `brainfuck/brainfuck?n=500` | 196 | 491.20822, 524.7282, 526.873525 | 665.360375, 860.9386, 685.1718 | 621.38105, 610.883925, 612.811125 | 597.144675, 604.7587, 692.2838 | 1.4211637, 1.5831453, 1.6549555 | 0.987 | 1.153 |
| `brainfuck/brainfuck?n=5000` | 168 | 5039.9622, 4986.6306, 5585.1321 | 6435.6527, 6729.5752, 6560.4917 | 6115.816, 6769.7123, 7132.387 | 6032.4943, 6060.2921, 6847.6073 | 23.4680308, 25.6142, 25.5060833 | 0.895 | 1.202 |
| `date-numeric/date-numeric?n=100` | 4950 | 0.2577824, 0.2534946, 0.2232644 | 0.4198243, 0.4896195, 0.3887262 | 0.2605694, 0.4311766, 0.3333581 | 0.3642731, 0.3481568, 0.3490577 | 0.0011731, 0.0011865, 0.0011666 | 1.047 | 1.377 |
| `date-numeric/date-numeric?n=10000` | 49995000 | 5.4200607, 5.090522, 5.08617 | 7.575805, 7.3224537, 7.4337317 | 5.786925, 7.198319, 5.7566566 | 5.8912373, 7.1245093, 6.060414 | 0.111883, 0.1101983, 0.108111 | 1.047 | 1.191 |
| `date-numeric/date-numeric?n=100000` | 4999950000 | 49.633625, 48.768675, 51.760375 | 66.975625, 78.53945, 63.3719125 | 56.9819875, 66.4664, 55.411725 | 56.699675, 60.362875, 57.958975 | 1.1322721, 1.2533183, 1.2170328 | 1.017 | 1.168 |
| `regex/regex?n=100` | 3401 | 0.2255091, 0.2219835, 0.1256739 | 0.1968724, 0.1803124, 0.1596043 | 0.1990661, 0.2502999, 0.1984814 | 0.2143994, 0.2990565, 0.171251 | 0.0197953, 0.0185118, 0.0192434 | 1.077 | 0.966 |
| `regex/regex?n=1000` | 34001 | 0.3344982, 0.433604, 0.295829 | 0.3448791, 0.3481104, 0.3279762 | 0.3466886, 0.3569688, 0.3315461 | 0.3491036, 0.4105553, 0.327124 | 0.2055828, 0.2028556, 0.1987814 | 1.007 | 1.044 |
| `regex/regex?n=10000` | 340001 | 3.4095739, 3.5330741, 3.2458946 | 3.2648828, 3.5360576, 3.6009786 | 3.4093125, 3.6310205, 3.2389946 | 3.3185824, 3.5299447, 3.3925899 | 2.6311478, 2.6147086, 2.5946239 | 0.995 | 0.995 |
| `regex-replace/regex-replace?n=100` | 2300 | 0.8491023, 0.8594309, 0.6827889 | 0.9944563, 0.9526671, 0.8726715 | 0.8797477, 0.8892749, 0.8153212 | 0.8637822, 0.8630307, 0.8121673 | 0.010986, 0.0117441, 0.0105866 | 0.981 | 1.016 |
| `regex-replace/regex-replace?n=10000` | 230000 | 25.8769333, 27.7249364, 25.1798538 | 29.3591818, 30.43646, 30.19621 | 29.6839091, 29.1179909, 28.1774273 | 28.8951182, 30.51544, 28.0048818 | 1.0905942, 1.0878942, 1.0614873 | 0.992 | 1.117 |
| `regex-replace/regex-replace?n=100000` | 2300000 | 403.99802, 425.6417, 354.2233667 | 474.45288, 446.4744, 437.21756 | 461.49494, 496.49776, 454.51018 | 460.63896, 466.87672, 440.46446 | 10.4929931, 10.5949138, 10.3346467 | 0.998 | 1.140 |
| `regex-validator/regex-validator?n=100` | 100 | 0.5877086, 0.5457496, 0.4659314 | 0.4112713, 0.4671671, 0.3755351 | 0.3481639, 0.6904282, 0.3063165 | 0.3304932, 0.4373744, 0.2907304 | 0.0015505, 0.002048, 0.0014852 | 0.949 | 0.606 |
| `regex-validator/regex-validator?n=10000` | 10000 | 21.787, 26.0590833, 21.4343786 | 15.36165, 23.1406385, 9.3012091 | 10.0136563, 15.607745, 9.4108531 | 9.8528903, 10.7987276, 9.6968032 | 0.1506172, 0.3084415, 0.1513901 | 0.984 | 0.452 |
| `regex-validator/regex-validator?n=100000` | 100000 | 340.1671, 407.45082, 329.2383429 | 135.7670875, 142.14875, 137.6157625 | 124.9108375, 140.868125, 127.90015 | 128.4298875, 138.409825, 127.306425 | 1.4982423, 1.9546708, 1.4562638 | 1.004 | 0.378 |
| `sort/sort?n=100` | 2204604455 | 0.2979103, 0.3049376, 0.1686092 | 0.1245608, 0.1267609, 0.0961704 | 0.1050678, 0.1090888, 0.0992894 | 0.1103113, 0.150362, 0.0957829 | 0.0094737, 0.0095369, 0.0091731 | 1.050 | 0.370 |
| `sort/sort?n=1000` | 2149745202 | 0.7683434, 0.8070073, 0.6245898 | 0.511306, 0.5023595, 0.465904 | 0.5379016, 0.5179133, 0.4619572 | 0.4796045, 0.6392164, 0.4667944 | 0.2231252, 0.2979981, 0.2153156 | 0.926 | 0.624 |
| `sort/sort?n=10000` | 2147240973 | 15.1991905, 16.0215211, 14.0540682 | 5.3082842, 6.4519872, 5.2831105 | 5.3194474, 5.592437, 5.4708364 | 5.7193321, 6.3412375, 5.3043386 | 3.0338545, 4.8541968, 3.004552 | 1.045 | 0.376 |

</details>
