# First interpreter replay for string methods and Object.keys

This report measures the intermediate candidate at `17cb39ace`. The performance build at `8460c261b` and shipping revision `662c13b23` each have a separate replay of the same 44 cases. [Final measurements](interpreter-residual-3998-3999-final.md)

Three independent fresh-process replays compared merged main with August before the change. A second three-round replay compared the candidate, merged main, August and Node across all 44 unchanged cases. [String performance issue](https://github.com/nickna/SharpTS/issues/3998) · [Key enumeration performance issue](https://github.com/nickna/SharpTS/issues/3999)

In the initial replay, merged main used 1.228× August time for the ten Object.keys cases and 1.078× for the twelve string cases. Nine key cases and six string cases took over 5% longer. The component studies compare direct enumeration, retained arrays, fixed string positions and checksum-only controls. [Key enumeration profiles](interpreter-keys-residual-3999.md) · [String operation profiles](interpreter-string-residual-3998.md)

In the full replay the candidate used 0.839× main's time and 0.848× August time across the 44 cases. All twelve string cases finished within 5% of August or faster. Nine of the ten key cases beat August by over 5%. The remaining case joined an array of numeric keys at 10,000 iterations.

## Timings by family

Each ratio divides the median candidate launch mean by the corresponding reference median. Family and combined figures are geometric means weighted equally by case. Counts give the number of cases faster by over 5%, within 5%, and slower by over 5%, respectively.

| Family | Cases | Candidate / main | Faster/within/slower | Candidate / August | Faster/within/slower |
|---|---:|---:|---:|---:|---:|
| object-keys | 10 | 0.597 | 10/0/0 | 0.710 | 9/0/1 |
| string-intrinsics | 12 | 0.889 | 11/1/0 | 0.892 | 11/1/0 |
| array-destructure | 2 | 0.978 | 0/2/0 | 1.491 | 0/0/2 |
| array-includes | 2 | 0.914 | 1/1/0 | 0.753 | 2/0/0 |
| brainfuck | 3 | 0.949 | 2/1/0 | 1.159 | 0/0/3 |
| date-numeric | 3 | 0.860 | 3/0/0 | 1.182 | 0/0/3 |
| regex | 3 | 0.994 | 1/1/1 | 1.093 | 0/1/2 |
| regex-replace | 3 | 0.976 | 0/3/0 | 1.086 | 0/1/2 |
| regex-validator | 3 | 0.852 | 3/0/0 | 0.487 | 3/0/0 |
| sort | 3 | 1.091 | 0/1/2 | 0.514 | 3/0/0 |
| All cases | 44 | 0.839 | 31/10/3 | 0.848 | 28/3/13 |

### Block-only control

The target-family rounds also ran an interpreter with only the block entry and lexical storage changes. The full candidate adds receiver and method dispatch changes. Ratios below compare the same unfiltered driver, case by case, before taking the family geometric mean.

| Family | Block only / main | Candidate / block only |
|---|---:|---:|
| object-keys | 0.889 | 0.671 |
| string-intrinsics | 1.015 | 0.876 |

## Target cases

Times are median launch means in milliseconds. The initial main/August column is from the independent run before the candidate was frozen. The other columns are from the four-engine replay.

| Case | Initial main / August | August ms | Main ms | Candidate ms | Node ms | Candidate / main | Candidate / August |
|---|---:|---:|---:|---:|---:|---:|---:|
| `object-keys-exact?n=10000` | 0.972 | 40.738 | 40.222 | 25.023 | 0.060257 | 0.622 | 0.614 |
| `object-keys-numeric?n=10000` | 1.528 | 20.211 | 32.215 | 22.25 | 1.7835 | 0.691 | 1.101 |
| `object-keys-mutated?n=10000` | 1.179 | 7.9983 | 8.4366 | 6.6869 | 0.051405 | 0.793 | 0.836 |
| `object-keys-accessor?n=10000` | 1.174 | 8.1633 | 8.5061 | 7.3471 | 0.69287 | 0.864 | 0.900 |
| `object-keys-proxy?n=10000` | 1.244 | 49.036 | 56.371 | 28.644 | 8.5443 | 0.508 | 0.584 |
| `object-keys-exact?n=100000` | 1.321 | 72.143 | 89.24 | 58.377 | 0.53227 | 0.654 | 0.809 |
| `object-keys-numeric?n=100000` | 1.180 | 314.16 | 355.08 | 149.3 | 17.212 | 0.420 | 0.475 |
| `object-keys-mutated?n=100000` | 1.267 | 90.835 | 108.31 | 65.52 | 0.47343 | 0.605 | 0.721 |
| `object-keys-accessor?n=100000` | 1.224 | 87.758 | 111.62 | 65.258 | 6.8686 | 0.585 | 0.744 |
| `object-keys-proxy?n=100000` | 1.262 | 408.42 | 549.33 | 216.41 | 84.211 | 0.394 | 0.530 |
| `string-indexof?n=100` | 1.326 | 0.26247 | 0.21877 | 0.22462 | 0.0017541 | 1.027 | 0.856 |
| `string-includes?n=100` | 1.202 | 0.069539 | 0.075487 | 0.066105 | 0.0017275 | 0.876 | 0.951 |
| `string-slice?n=100` | 1.058 | 0.074582 | 0.076309 | 0.06703 | 0.0003394 | 0.878 | 0.899 |
| `string-substring?n=100` | 1.030 | 0.075425 | 0.074584 | 0.066968 | 0.000347 | 0.898 | 0.888 |
| `string-indexof?n=10000` | 1.041 | 6.589 | 6.6572 | 6.0398 | 0.17128 | 0.907 | 0.917 |
| `string-includes?n=10000` | 1.119 | 6.7717 | 7.1455 | 6.078 | 0.18033 | 0.851 | 0.898 |
| `string-slice?n=10000` | 1.080 | 7.351 | 7.2787 | 6.4298 | 0.047251 | 0.883 | 0.875 |
| `string-substring?n=10000` | 1.050 | 7.3468 | 7.3101 | 6.3887 | 0.059936 | 0.874 | 0.870 |
| `string-indexof?n=100000` | 1.032 | 65.961 | 68.865 | 58.64 | 1.658 | 0.852 | 0.889 |
| `string-includes?n=100000` | 1.024 | 64.63 | 70.582 | 60.195 | 1.659 | 0.853 | 0.931 |
| `string-slice?n=100000` | 1.009 | 73.313 | 72.092 | 62.222 | 0.4126 | 0.863 | 0.849 |
| `string-substring?n=100000` | 1.001 | 73.762 | 71.137 | 65.147 | 0.53287 | 0.916 | 0.883 |

## Numeric key enumeration at 10,000 iterations

The unfiltered driver took 1.101× August time at 10,000 iterations and 0.475× at 100,000. At 10,000 the candidate launch means were 22.250, 17.119, 39.740 ms, versus 20.666, 16.449, 20.211 ms on August. The candidate/main ratio of medians was 0.691.

Two isolated rechecks used the original driver with `SHARPTS_BENCH_CASE=object-keys-numeric` and `SHARPTS_BENCH_PARAM=10000`. Each alternated August-first and candidate-first over six rounds. A fresh Node process immediately followed every SharpTS process. The longer run used 1,500 ms for both warm-up and sampling. The shorter run used the same 100/300 ms budgets as the unfiltered driver. Both builds and Node returned 10,000 in the independent checksum check.

| Warm-up / sample ms | Candidate / August median times | Median within-round ratio | Median Node-adjusted within-round ratio | Rounds candidate faster |
|---|---:|---:|---:|---:|
| 1500 / 1500 | 0.701 | 0.707 | 0.717 | 6/6 |
| 100 / 300 | 0.961 | 0.968 | 0.936 | 5/6 |

The times below are launch means in milliseconds, with that launch's adjacent Node mean after the slash.

| Warm-up / sample ms | Round | First | August / Node | Candidate / Node |
|---|---:|---|---:|---:|
| 1500 / 1500 | 1 | August | 27.41505 / 1.71578 | 19.51196 / 1.72009 |
| 1500 / 1500 | 2 | Candidate | 34.12850 / 1.70705 | 21.59627 / 1.73348 |
| 1500 / 1500 | 3 | August | 33.12413 / 1.75850 | 23.23424 / 1.70492 |
| 1500 / 1500 | 4 | Candidate | 31.01738 / 1.71860 | 21.62798 / 1.68870 |
| 1500 / 1500 | 5 | August | 22.70481 / 1.70845 | 19.78491 / 1.72683 |
| 1500 / 1500 | 6 | Candidate | 30.63355 / 1.69577 | 22.50957 / 1.67761 |
| 100 / 300 | 1 | August | 58.56099 / 1.74216 | 60.03965 / 1.84361 |
| 100 / 300 | 2 | Candidate | 63.37671 / 1.88242 | 62.37870 / 2.08575 |
| 100 / 300 | 3 | August | 61.84555 / 1.78208 | 57.41620 / 1.82495 |
| 100 / 300 | 4 | Candidate | 61.88287 / 1.76851 | 59.27772 / 1.83271 |
| 100 / 300 | 5 | August | 59.95934 / 1.86908 | 58.32289 / 1.81389 |
| 100 / 300 | 6 | Candidate | 61.64826 / 1.76010 | 59.43796 / 1.78926 |

### Original driver order

Six additional pairs used the original unfiltered `object-keys.ts` driver with the stock 100 ms warm-up and 300 ms sampling target. Both processes ran all ten cases in the original order. August ran first in odd rounds and the candidate ran first in even rounds. The table shows only the 10,000-iteration numeric-key case.

| Round | August mean ms | Candidate mean ms | Candidate / August |
|---:|---:|---:|---:|
| 1 | 17.36161 | 17.75170 | 1.022 |
| 2 | 18.16812 | 18.35951 | 1.011 |
| 3 | 17.45251 | 17.65216 | 1.011 |
| 4 | 18.20001 | 25.19327 | 1.384 |
| 5 | 19.23429 | 35.44881 | 1.843 |
| 6 | 17.77162 | 25.87351 | 1.456 |

The candidate finished faster in 0 of six rounds. The ratio of median launch means was 1.212× (21.776 ms versus 17.970 ms). The median within-round ratio was 1.203×.

Pooling the three full-cohort rounds with the six reruns gives nine original-order, stock-budget launches per build. The ratio of their median means was 1.225×. Across the nine within-round ratios the median was 1.077×. The original three rounds included main, Node and the block-only interpreter, while the six additional pairs ran just August and the candidate.

## Regex and sort control rechecks

The unfiltered stock replay put three control cases above main's time by over 5%. To test whether the differences persisted, run the original regex and sort drivers with all three sizes in their original order. Each launch used a 1,000 ms warm-up and 1,000 ms sample target. Three fresh main/candidate pairs ran for each family. The engine order reversed in round two. Main ran first for regex in rounds one and three, and the candidate ran first for sort. All six driver checksums matched the independent Node run.

| Driver and size | Stock candidate / main | Main launch means (ms) | Candidate launch means (ms) | Candidate / main medians | Median paired ratio |
|---|---:|---|---|---:|---:|
| `regex/regex?n=100` | 1.080 | 0.034699, 0.038148, 0.034246 | 0.035907, 0.034049, 0.034156 | 0.984 | 0.997 |
| `sort/sort?n=100` | 1.122 | 0.023929, 0.022888, 0.021612 | 0.024709, 0.022093, 0.022351 | 0.977 | 1.033 |
| `sort/sort?n=1000` | 1.118 | 0.35306, 0.33532, 0.32638 | 0.35776, 0.35195, 0.33777 | 1.050 | 1.035 |

## What the block change saved

A separate Release build contains just the block-entry and lexical-storage changes on top of merged main. Each invocation ran 10,000 guest iterations. Values below are median current-thread managed bytes from three fresh processes per revision, with tiering disabled and every result checked. The string controls replace the method with arithmetic or a comparison, retaining the same loop, branch and checksum. The key controls reuse one array rather than calling Object.keys.

| Callback or control | Checksum | August | Main | Block changes only |
|---|---:|---:|---:|---:|
| String indexOf | 50,000 | 8,881,504 | 1,121,992 | 321,952 |
| String includes | 5,000 | 10,601,504 | 1,521,992 | 321,952 |
| String includes replaced by comparison | 5,000 | 10,361,504 | 1,521,992 | 321,952 |
| String slice or substring | 145,000 | 9,921,504 | 1,681,992 | 881,952 |
| Object.keys, four ordinary keys | 40,000 | 18,802,544 | 11,123,072 | 7,683,032 |
| Retained-array length and checksum | 40,000 | 10,242,280 | 8,562,864 | 5,122,824 |
| Retained-array join and comparison | 10,000 | 16,322,376 | 16,083,080 | 12,643,040 |
| Direct Object.keys, four ordinary keys | 4 | 856 | 256 | 256 |

In the `includes` workload the comparison control saved the same 1,200,040 bytes as the real search. The loop enters one expression block on every iteration and another whenever the search succeeds. These blocks now skip declaration scans and create a disposal tracker only when a using declaration executes. The four-key workload and both array controls each saved 3,440,040 bytes. Their loop body declares one lexical binding per iteration. That binding still gets a fresh environment with an initially uninitialized slot. Storing the value directly in that environment avoids creating its dictionary. A `using` declaration reached by direct eval still finds the current disposal scope.

The August interpreter already allocated a disposal tracker per block, scanned blocks for hoisted functions and allocated a dictionary for each new environment. In September, dictionaries became lazy, but defining one ordinary lexical binding still allocated its dictionary. October added a pass to reserve lexical declarations before hoisting. The combined block improvement therefore includes work that already cost time in August. The isolated build measures the combined cost and the matched controls show where it was paid. [August block entry](https://github.com/nickna/SharpTS/blob/572a2e31b/src/SharpTS/Execution/Interpreter.Statements.cs#L174-L187) · [Lazy environment dictionaries](https://github.com/nickna/SharpTS/commit/b6ea25e3a) · [Lexical reservation change](https://github.com/nickna/SharpTS/commit/60e8982cd)

To reproduce the isolated build, start at `bad1c2a91` and take `Execution/Interpreter.Statements.cs`, `Execution/Interpreter.UsingAsync.cs`, `Parsing/AST.cs` and `Runtime/RuntimeEnvironment.cs` under `src/SharpTS` from `17cb39ace`. The measured component DLL SHA-256 was `ee2dd135e543cca67d4f530d27b179c01a8f6b4e20a49fe73270bbdead2ca9f6`. The [string callback probe](interpreter-string-intrinsics-3998.md#reproduction) and [key and retained-array controls](interpreter-object-keys-3999.md#reproduction) document the driver extraction, warm-up, iteration counts and allocation counter.

## Reproduction

Run Windows x64 Release builds on an Intel Core i7-14700T with .NET SDK 10.0.404, .NET runtime 10.0.15 and Node v22.23.2. August was `572a2e31b` (CLI SHA-256 `58fb7aebdf6275c3423666e365248c9e7b312e9ceb9911d9bf3c04e8b8b806be`). Main was `bad1c2a91`, whose production sources match the saved `b5bac4f50` Release CLI (SHA-256 `af20fd0c1246788c2a3a5460b431b3b11f785db56a6b2df009119d739a760b15`). The candidate was `17cb39ace` (CLI SHA-256 `d2aceb5a2e6853ae9baeb35842878f6f0792044b82e80275358fbdeb78d7527d`).

The ten workload drivers match the August Git blobs. Every revision ran the same absolute driver paths with v3 `lib/bench.ts` (Git blob `42c613c6909042c6bf7209be21d3372c434bc00d`). Clear `SHARPTS_BENCH_CASE`, `SHARPTS_BENCH_PARAM` and `SHARPTS_BENCH_LIST_CASES`. Use default JIT settings and set `SHARPTS_BENCH_WARMUP_MS=100` and `SHARPTS_BENCH_SAMPLE_MS=300`. Run each family in its original order with `dotnet <SharpTS.dll> --no-tsconfig <driver.ts>` or `node --experimental-strip-types --no-warnings <driver.ts>`. Keep the mean in every `BENCH` row.

For the initial two-family replay, start the first family with main, Node, August. Rotate this order left once per family and once more per round. For the full replay, start with main, Node, candidate, August and rotate left once per family in the order in the first table. Reverse each family's order for round two. Run the extra block-only interpreter after the four engines in rounds one and three and before them in round two, for the two target families only. Every launch was a separate process.

For the checksum check, run an otherwise identical copy of each driver with its single bench import replaced by the function below. All 176 engine/case results matched, including the independently run Node values. The 22 additional block-only checksums also matched.

```ts
export function bench(name: string, n: number, fn: () => number, expected?: number): void {
    console.log("CHECK:" + name + ":" + n + ":" + fn());
}
```

## Initial replay launch means

Each cell gives milliseconds per invocation in round order.

| Case | August | Main | Node |
|---|---|---|---|
| `object-keys/object-keys-exact?n=10000` | 41.5016375, 38.8461625, 39.410325 | 38.3136, 37.5897, 39.201275 | 0.0598296, 0.0640511, 0.0653187 |
| `object-keys/object-keys-numeric?n=10000` | 25.40645, 18.5868529, 20.1035 | 31.73751, 30.72612, 26.2112 | 1.7267259, 1.7330983, 1.7242305 |
| `object-keys/object-keys-mutated?n=10000` | 9.0473765, 7.1047884, 6.8289023 | 9.8260742, 8.3771556, 7.9980842 | 0.0473288, 0.0487697, 0.0457217 |
| `object-keys/object-keys-accessor?n=10000` | 7.2517262, 7.2374381, 6.7331222 | 9.6126344, 8.4966667, 8.2101541 | 0.7199541, 0.7974563, 0.6512994 |
| `object-keys/object-keys-proxy?n=10000` | 41.442575, 43.4692, 44.5146625 | 56.5583, 54.0863625, 53.0694375 | 8.9035, 8.9683324, 9.1331727 |
| `object-keys/object-keys-exact?n=100000` | 75.45305, 69.393625, 67.9371625 | 91.6730375, 94.2432875, 76.557175 | 0.5102986, 0.5561885, 0.620915 |
| `object-keys/object-keys-numeric?n=100000` | 238.0758, 319.1310571, 211.0724125 | 409.5789333, 274.19195, 280.9229125 | 17.4189944, 17.5426333, 20.889 |
| `object-keys/object-keys-mutated?n=100000` | 107.410475, 89.638225, 85.5771125 | 118.280475, 113.5651875, 100.9569375 | 0.5009573, 0.4788086, 0.4847865 |
| `object-keys/object-keys-accessor?n=100000` | 93.73325, 85.8240375, 85.6961125 | 111.96795, 105.013425, 101.2634125 | 7.1516905, 7.507822, 6.6482478 |
| `object-keys/object-keys-proxy?n=100000` | 510.9387, 406.43514, 370.4086 | 550.15695, 509.9009, 513.052225 | 86.4747375, 83.4552375, 85.7584125 |
| `string-intrinsics/string-indexof?n=100` | 0.3167088, 0.1964401, 0.18707 | 0.2605008, 0.3610221, 0.2411978 | 0.0016823, 0.001709, 0.0017524 |
| `string-intrinsics/string-includes?n=100` | 0.0866886, 0.0730963, 0.0682942 | 0.0878341, 0.1027774, 0.0776248 | 0.0016862, 0.0016426, 0.0016346 |
| `string-intrinsics/string-slice?n=100` | 0.0809625, 0.0934756, 0.0728929 | 0.0918037, 0.071229, 0.0856556 | 0.0003413, 0.0003104, 0.0003202 |
| `string-intrinsics/string-substring?n=100` | 0.0789781, 0.0782065, 0.0723464 | 0.0928242, 0.0718031, 0.0805779 | 0.0003706, 0.0003414, 0.0003231 |
| `string-intrinsics/string-indexof?n=10000` | 6.5397152, 6.3390812, 6.2690271 | 7.8684923, 6.5578957, 6.5993261 | 0.1833712, 0.1604239, 0.1654308 |
| `string-intrinsics/string-includes?n=10000` | 7.089214, 6.3242104, 6.4474894 | 7.5088875, 6.8793636, 7.21645 | 0.1641757, 0.1681084, 0.165335 |
| `string-intrinsics/string-slice?n=10000` | 8.9432176, 7.0859465, 7.1919881 | 7.7661154, 6.8914386, 9.3023303 | 0.0438717, 0.0413888, 0.0443073 |
| `string-intrinsics/string-substring?n=10000` | 9.9249548, 7.4633098, 7.1365302 | 7.9366658, 7.0097977, 7.8386718 | 0.0532834, 0.0526288, 0.0499995 |
| `string-intrinsics/string-indexof?n=100000` | 76.159475, 63.4077375, 63.6468875 | 74.010625, 64.7099625, 65.679675 | 1.7085585, 1.6673756, 1.6802207 |
| `string-intrinsics/string-includes?n=100000` | 80.2783875, 67.3213375, 63.3262 | 74.3254, 68.923175, 68.7478 | 1.6527286, 1.6646785, 1.7309282 |
| `string-intrinsics/string-slice?n=100000` | 82.8162875, 70.45745, 71.5909375 | 77.9222, 69.2538625, 72.231975 | 0.4405433, 0.4340679, 0.4442555 |
| `string-intrinsics/string-substring?n=100000` | 73.65745, 72.0936625, 71.165325 | 74.656575, 69.5511375, 72.163375 | 0.5414897, 0.6279324, 0.5213231 |

## Full replay launch means

| Case | Checksum | August | Main | Candidate | Node | Block only |
|---|---:|---|---|---|---|---|
| `object-keys/object-keys-exact?n=10000` | 40000 | 40.737525, 35.1887444, 45.990675 | 38.522425, 42.296375, 40.222075 | 25.0229583, 23.3685231, 35.1757444 | 0.0599299, 0.0602571, 0.0614605 | 35.0663333, 33.3565333, 37.70475 |
| `object-keys/object-keys-numeric?n=10000` | 10000 | 20.6655, 16.4485789, 20.21098 | 35.3470889, 25.1242, 32.2155 | 22.2503643, 17.11915, 39.739525 | 1.9328583, 1.7737682, 1.7834852 | 25.5982917, 34.0938111, 23.7819308 |
| `object-keys/object-keys-mutated?n=10000` | 30000 | 8.3185568, 7.4841195, 7.9983 | 9.4737188, 8.436625, 8.1080632 | 6.6869489, 6.5523565, 7.6108 | 0.054272, 0.0474925, 0.0514049 | 8.0644, 7.6738275, 7.6922375 |
| `object-keys/object-keys-accessor?n=10000` | 20000 | 8.6664257, 8.1632568, 7.7767179 | 8.5894829, 8.5061361, 8.1821432 | 6.4710596, 7.3471049, 7.7678923 | 0.6928737, 0.6701587, 0.7236495 | 9.244903, 7.6729975, 8.0636737 |
| `object-keys/object-keys-proxy?n=10000` | 30000 | 49.7003625, 46.5141125, 49.035725 | 59.1783875, 56.370825, 55.1143875 | 28.4816364, 28.6442182, 33.9892333 | 8.4825, 8.5443444, 9.3027818 | 53.442975, 61.5218875, 57.1669125 |
| `object-keys/object-keys-exact?n=100000` | 400000 | 76.2044125, 72.14265, 70.363975 | 91.7682625, 80.8470375, 89.2403625 | 58.37665, 57.9979625, 60.47775 | 0.5322702, 0.5136978, 0.6086239 | 82.776025, 78.197075, 146.5900875 |
| `object-keys/object-keys-numeric?n=100000` | 100000 | 242.400225, 314.1648429, 339.893 | 402.8142333, 304.3473125, 355.0820667 | 147.2979125, 149.29595, 229.0487375 | 17.9482882, 17.2115944, 16.6909222 | 301.4462571, 283.4488375, 299.3463857 |
| `object-keys/object-keys-mutated?n=100000` | 300000 | 103.0575375, 90.8354875, 76.418475 | 111.4654, 108.3124875, 107.23295 | 62.2576875, 65.5200375, 70.2240625 | 0.4734278, 0.468116, 0.5025688 | 89.9511375, 90.4973, 84.7756625 |
| `object-keys/object-keys-accessor?n=100000` | 200000 | 98.06445, 87.758175, 76.0497875 | 115.4387375, 103.984125, 111.6227125 | 65.257925, 64.209975, 73.92815 | 6.9085205, 6.7840867, 6.8685909 | 91.8023, 97.725725, 89.593125 |
| `object-keys/object-keys-proxy?n=100000` | 300000 | 445.25506, 408.42496, 367.72095 | 549.325275, 553.982425, 538.1575 | 216.405475, 215.0254, 240.9906875 | 84.2112125, 83.60735, 92.6778625 | 513.33915, 521.219775, 527.94225 |
| `string-intrinsics/string-indexof?n=100` | 500 | 0.2624691, 0.3205312, 0.1958617 | 0.2187686, 0.3721379, 0.2096334 | 0.2246191, 0.2535803, 0.1318572 | 0.0017803, 0.0017541, 0.001656 | 0.2460802, 0.3382239, 0.2622431 |
| `string-intrinsics/string-includes?n=100` | 50 | 0.069539, 0.0737055, 0.0681515 | 0.0745008, 0.1151463, 0.0754869 | 0.0661046, 0.0690273, 0.0659755 | 0.001761, 0.0017275, 0.0016556 | 0.0833779, 0.0852937, 0.0825038 |
| `string-intrinsics/string-slice?n=100` | 1450 | 0.0745823, 0.0749381, 0.0735465 | 0.0747018, 0.076512, 0.0763092 | 0.0656474, 0.0670296, 0.0699735 | 0.0003394, 0.0003107, 0.0003674 | 0.0746661, 0.0800176, 0.0751972 |
| `string-intrinsics/string-substring?n=100` | 1450 | 0.075643, 0.0754249, 0.0704224 | 0.0735204, 0.0764148, 0.0745845 | 0.0649506, 0.0669681, 0.0688811 | 0.0003311, 0.000347, 0.0003759 | 0.0750196, 0.0720009, 0.0737383 |
| `string-intrinsics/string-indexof?n=10000` | 50000 | 6.5890196, 6.6800667, 6.3549313 | 6.6218674, 6.9800432, 6.6571652 | 5.7678, 6.4581043, 6.03981 | 0.1681255, 0.1864929, 0.1712813 | 7.2272143, 6.5924717, 7.2476857 |
| `string-intrinsics/string-includes?n=10000` | 5000 | 6.7716622, 6.85185, 6.1634592 | 7.0656116, 7.1455214, 7.3458024 | 5.8231077, 6.094402, 6.078004 | 0.1876633, 0.1760219, 0.1803329 | 6.67232, 6.6415478, 7.1332535 |
| `string-intrinsics/string-slice?n=10000` | 145000 | 7.3510073, 7.5589225, 6.8936727 | 7.1032581, 8.1722892, 7.2787357 | 6.3544167, 6.4297809, 6.5142128 | 0.0492204, 0.0472513, 0.0413031 | 7.0723884, 6.9408455, 7.567535 |
| `string-intrinsics/string-substring?n=10000` | 145000 | 7.3467805, 7.3892, 7.2166214 | 7.3100738, 7.3105524, 7.066607 | 6.2329347, 6.3887213, 6.451166 | 0.059936, 0.0600033, 0.0504082 | 7.1645619, 6.9631136, 7.2689595 |
| `string-intrinsics/string-indexof?n=100000` | 500000 | 63.907625, 65.961275, 66.4218375 | 69.9774375, 68.864525, 65.590175 | 57.7295625, 60.5134875, 58.6400875 | 1.9448981, 1.6579801, 1.6531753 | 65.5837875, 67.833625, 64.3595125 |
| `string-intrinsics/string-includes?n=100000` | 50000 | 64.630075, 67.9162875, 61.5576625 | 71.3020375, 70.58215, 70.01585 | 60.1951375, 56.9540375, 61.3369875 | 1.9515026, 1.636844, 1.6590055 | 69.8261, 66.7160875, 70.1639375 |
| `string-intrinsics/string-slice?n=100000` | 1450000 | 73.6207, 73.3125125, 69.3948125 | 70.5731125, 78.7662, 72.09225 | 62.22165, 60.5895, 65.257375 | 0.4750014, 0.4092671, 0.4126048 | 76.0482, 70.6107875, 72.114525 |
| `string-intrinsics/string-substring?n=100000` | 1450000 | 73.6985375, 73.9657625, 73.7620375 | 71.1365375, 73.392, 70.5961 | 67.938525, 61.8664375, 65.146775 | 0.5328739, 0.5087988, 0.5391222 | 72.0498625, 74.7154875, 70.8603125 |
| `array-destructure/array-destructure?n=10000` | 30000 | 25.8190417, 25.3945583, 25.3249667 | 33.3879667, 40.3384875, 40.2776875 | 39.639, 40.173, 40.708175 | 0.0092606, 0.0079788, 0.0079748 | — |
| `array-destructure/array-destructure?n=100000` | 300000 | 51.5345, 54.910325, 53.968175 | 76.425825, 78.9644, 79.69985 | 75.6473625, 75.7911875, 78.403825 | 0.1064829, 0.0992112, 0.0994339 | — |
| `array-includes/array-includes?n=1000` | 255 | 4.5564742, 4.0185853, 4.1199068 | 2.4597328, 3.962125, 3.4494966 | 1.6768374, 3.3462433, 3.3458978 | 0.0691283, 0.0700765, 0.0724533 | — |
| `array-includes/array-includes?n=10000` | 255 | 9.4533844, 9.2589788, 9.8062323 | 6.125258, 7.8364718, 7.6557575 | 6.026642, 7.2396143, 6.6002674 | 0.6951676, 0.7190603, 0.6783079 | — |
| `brainfuck/brainfuck?n=50` | 250 | 59.9354375, 57.74475, 57.416275 | 66.4337375, 65.2161125, 66.9891 | 61.8772375, 62.281725, 61.9936375 | 0.2412177, 0.2626578, 0.2789906 | — |
| `brainfuck/brainfuck?n=500` | 196 | 508.2539, 497.71684, 530.9168 | 670.010825, 641.53715, 638.7679 | 618.07725, 620.964875, 609.64345 | 1.4106352, 1.3930491, 1.458735 | — |
| `brainfuck/brainfuck?n=5000` | 168 | 5086.6877, 5069.8582, 4906.6617 | 6367.7289, 6495.0576, 6298.2954 | 6100.5714, 6048.647, 6026.2058 | 22.8908357, 22.52285, 23.0066071 | — |
| `date-numeric/date-numeric?n=100` | 4950 | 0.2759574, 0.2918337, 0.2875623 | 0.4277219, 0.4600172, 0.4589188 | 0.3481635, 0.4422769, 0.369582 | 0.0013302, 0.0011933, 0.0011725 | — |
| `date-numeric/date-numeric?n=10000` | 49995000 | 5.3226439, 5.5418236, 5.4295607 | 7.7661179, 6.7932178, 7.1430476 | 6.1359612, 5.9540608, 6.032152 | 0.110336, 0.1139297, 0.114484 | — |
| `date-numeric/date-numeric?n=100000` | 4999950000 | 51.299875, 51.5622625, 49.518375 | 64.844725, 63.356625, 59.7909875 | 58.8683, 59.2715375, 62.387675 | 1.2102359, 1.1909933, 1.2700277 | — |
| `regex/regex?n=100` | 3401 | 0.1537468, 0.2443326, 0.1121213 | 0.2301475, 0.1781996, 0.1491115 | 0.189611, 0.1924188, 0.2219773 | 0.0184286, 0.0184372, 0.0193915 | — |
| `regex/regex?n=1000` | 34001 | 0.3160144, 0.4110201, 0.3124172 | 0.3444557, 0.3409391, 0.3279165 | 0.3546406, 0.3409312, 0.3379238 | 0.210674, 0.2064527, 0.2080037 | — |
| `regex/regex?n=10000` | 340001 | 3.4764724, 3.3108176, 3.3919742 | 3.6012286, 3.6008381, 3.3427978 | 3.1318719, 3.585319, 3.2789413 | 2.61006, 2.5715644, 2.9455804 | — |
| `regex-replace/regex-replace?n=100` | 2300 | 0.9468528, 0.8164834, 1.0156878 | 0.9341807, 0.9508215, 1.041675 | 0.9214518, 0.9710284, 0.8970289 | 0.0116843, 0.0111906, 0.0106084 | — |
| `regex-replace/regex-replace?n=10000` | 230000 | 26.6409583, 25.4143333, 28.2342 | 31.1325, 29.6979455, 32.67909 | 29.2649182, 30.13519, 30.41343 | 1.2362317, 1.0803518, 1.1211821 | — |
| `regex-replace/regex-replace?n=100000` | 2300000 | 407.2253167, 390.7605833, 392.4918167 | 445.96864, 460.87178, 460.31304 | 486.82606, 451.64368, 456.20836 | 12.430744, 10.8215214, 10.4982069 | — |
| `regex-validator/regex-validator?n=100` | 100 | 0.4478704, 0.5691241, 0.4726138 | 0.4088482, 0.4219449, 0.3372179 | 0.3659813, 0.3520629, 0.3871357 | 0.0016987, 0.0015295, 0.0015076 | — |
| `regex-validator/regex-validator?n=10000` | 10000 | 20.22532, 25.1786462, 23.8887692 | 12.8128, 14.4781762, 9.8615387 | 9.4159969, 9.1993727, 9.9373563 | 0.1646905, 0.1491326, 0.1519499 | — |
| `regex-validator/regex-validator?n=100000` | 100000 | 355.5466, 313.2831429, 341.3138714 | 135.487675, 137.6944, 144.8740125 | 128.580425, 130.668075, 129.2921875 | 1.7823663, 1.5379883, 1.6349321 | — |
| `sort/sort?n=100` | 2204604455 | 0.3083876, 0.2501285, 0.1757338 | 0.0993765, 0.1003126, 0.1586237 | 0.1125159, 0.1226901, 0.0872416 | 0.0095085, 0.0094927, 0.0091991 | — |
| `sort/sort?n=1000` | 2149745202 | 0.7943373, 0.6702011, 0.6713375 | 0.4696728, 0.4762238, 0.774007 | 0.5326328, 0.616492, 0.4440839 | 0.2174908, 0.2205144, 0.228729 | — |
| `sort/sort?n=10000` | 2147240973 | 14.1006136, 14.4288571, 14.0005091 | 5.181831, 5.2511793, 5.1179153 | 5.3690089, 5.6654226, 5.3613321 | 3.0565283, 3.009599, 3.1380292 | — |
