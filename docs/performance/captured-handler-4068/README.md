# Captured bindings in exception handlers

For [#4068](https://github.com/nickna/SharpTS/issues/4068), reading a captured `const` before its declaration must throw a JavaScript `ReferenceError`. The original example now prints `caught/true` in both SharpTS backends and Node. The [regression cases](../../../tests/SharpTS.Tests/SharedTests/HandlerLexicalScopeTests.cs) also exercise initialized reads, updates, async rejection, shadowing and closures retained across repeated block entries.

## Results against Node

Each build compiled 25 comparison programs with IL verification. Counts below are individual reported outcomes matching Node v22.23.2. A single program can check several distinct calls. The interpreter matched all 1,181 outcomes.

| Scope and reader | Merged | Fixed |
|---|---:|---:|
| Handler, synchronous | 239 / 521 | 521 / 521 |
| Handler, multiple closures sharing one binding | 168 / 336 | 336 / 336 |
| Handler, including calls to async arrows | 0 / 72 | 72 / 72 |
| Outside handlers | 238 / 252 | 238 / 252 |

The same 14 controls failed on both builds. Eight involved a named function reading a variable declared two functions further out ([#4070](https://github.com/nickna/SharpTS/issues/4070)). Six used an async arrow that exposed the compiler's uninitialized marker ([#4071](https://github.com/nickna/SharpTS/issues/4071)).

## CPU and allocation results

The fixed compiler beat Node on all 38 stock medians. The tables give the median of three process means per runtime. Lower elapsed times are faster. Each ratio divides the fixed time by the comparison time. The [worker observations](stock.csv) and [scalar observations](scalar.csv) include each launch, its sample count and the runtime order.

### Longer repeats

Four stock medians rose by more than 8% against main. The largest was two-worker allocation at 23.3%. Each repeat ran one case per process with 1.5 seconds each for warmup and sampling. In these repeats the two CPU cases came within 0.7% of main and the other two cases finished faster. The larger differences did not recur. [Worker repeats](worker-isolated.csv) · [Arithmetic repeats](bounded-isolated.csv)

| Workload | Main (ms) | Fixed (ms) | Node (ms) | Fixed / main | Fixed / Node |
|---|---:|---:|---:|---:|---:|
| CPU, 1 worker | 42.812 | 43.046 | 98.917 | 1.005× | 0.435× |
| CPU, 2 workers | 22.122 | 22.27 | 55.254 | 1.007× | 0.403× |
| Allocation, 2 workers | 0.090312 | 0.087597 | 0.24532 | 0.970× | 0.357× |
| Bounded sum, 10,000 | 0.0026824 | 0.0026245 | 0.0052255 | 0.978× | 0.502× |

### CPU, 200,000 items in total

| Workload | Main (ms) | Fixed (ms) | Node (ms) | Fixed / main | Fixed / Node |
|---|---:|---:|---:|---:|---:|
| Direct | 41.782 | 41.483 | 104.71 | 0.993× | 0.396× |
| 1 worker | 42.025 | 45.798 | 106.68 | 1.090× | 0.429× |
| 2 workers | 21.251 | 23.199 | 56.493 | 1.092× | 0.411× |
| 4 workers | 11.207 | 11.466 | 34.045 | 1.023× | 0.337× |
| 8 workers | 6.3826 | 6.6153 | 22.035 | 1.036× | 0.300× |
| 16 workers | 3.7347 | 3.8116 | 14.675 | 1.021× | 0.260× |

### Allocation, 20,000 records in total

| Workload | Main (µs) | Fixed (µs) | Node (µs) | Fixed / main | Fixed / Node |
|---|---:|---:|---:|---:|---:|
| Direct | 102.57 | 100.36 | 666.48 | 0.978× | 0.151× |
| 1 worker | 153.74 | 155.69 | 527.4 | 1.013× | 0.295× |
| 2 workers | 98.651 | 121.61 | 242.41 | 1.233× | 0.502× |
| 4 workers | 109.12 | 94.836 | 165.61 | 0.869× | 0.573× |

### Allocation, partitions × records per partition

| Workload | Main (µs) | Fixed (µs) | Node (µs) | Fixed / main | Fixed / Node |
|---|---:|---:|---:|---:|---:|
| Serial, 1 × 8,192 | 43.754 | 43.305 | 181.19 | 0.990× | 0.239× |
| Workers, 1 × 8,192 | 95.915 | 91.325 | 177.49 | 0.952× | 0.515× |
| Serial, 1 × 8,193 | 41.386 | 40.796 | 181.01 | 0.986× | 0.225× |
| Workers, 1 × 8,193 | 74.752 | 72.557 | 173.66 | 0.971× | 0.418× |
| Serial, 1 × 20,000 | 96.595 | 89.112 | 621.34 | 0.923× | 0.143× |
| Workers, 1 × 20,000 | 133.98 | 119.99 | 495.23 | 0.896× | 0.242× |
| Serial, 2 × 8,192 | 81.643 | 78.475 | 363.58 | 0.961× | 0.216× |
| Workers, 2 × 8,192 | 80.691 | 82.123 | 218.09 | 1.018× | 0.377× |
| Serial, 2 × 8,193 | 82.773 | 78.204 | 388.22 | 0.945× | 0.201× |
| Workers, 2 × 8,193 | 81.116 | 75.451 | 214.43 | 0.930× | 0.352× |
| Serial, 2 × 20,000 | 195.36 | 183.75 | 1269.5 | 0.941× | 0.145× |
| Workers, 2 × 20,000 | 157.09 | 140.22 | 565.2 | 0.893× | 0.248× |
| Serial, 4 × 8,192 | 167.73 | 161.98 | 749.76 | 0.966× | 0.216× |
| Workers, 4 × 8,192 | 105.53 | 106.38 | 290.91 | 1.008× | 0.366× |
| Serial, 4 × 8,193 | 164.32 | 153.85 | 748.8 | 0.936× | 0.205× |
| Workers, 4 × 8,193 | 108.49 | 109.83 | 306.61 | 1.012× | 0.358× |
| Serial, 4 × 20,000 | 372.57 | 367.72 | 2582.8 | 0.987× | 0.142× |
| Workers, 4 × 20,000 | 177.97 | 181.12 | 860.79 | 1.018× | 0.210× |

### Scalar benchmarks

| Workload | Main (µs) | Fixed (µs) | Node (µs) | Fixed / main | Fixed / Node |
|---|---:|---:|---:|---:|---:|
| Remainder, positive integer | 56.467 | 59.013 | 101.17 | 1.045× | 0.583× |
| Remainder, positive fraction | 121.52 | 116.33 | 667.56 | 0.957× | 0.174× |
| Remainder, negative fraction | 118.43 | 109.44 | 672.05 | 0.924× | 0.163× |
| Remainder, starts at 2^53 | 117.3 | 107.57 | 642.52 | 0.917× | 0.167× |
| Bounded sum, 1,000 | 0.3229 | 0.3224 | 0.4048 | 0.998× | 0.796× |
| Bounded sum, 10,000 | 2.1087 | 2.2915 | 6.1225 | 1.087× | 0.374× |
| Bounded sum, 100,000 | 20.368 | 20.721 | 61.35 | 1.017× | 0.338× |
| Prime sieve, 1,000 | 2.4674 | 2.4473 | 3.2139 | 0.992× | 0.761× |
| Prime sieve, 10,000 | 20.622 | 20.374 | 39.218 | 0.988× | 0.520× |
| Prime sieve, 100,000 | 244.12 | 247.12 | 955.89 | 1.012× | 0.259× |

## How to reproduce

Build the Release CLI at merged main `b98d2ba83184726dee1be311e2558385b8109b89` and the fix `612c17853b77ad77af3803b72abd588918b3ea1a`. The measured baseline reused the frozen CLI from `e93eb5510` after checking that all compiler inputs were identical to merged main. The host ran Windows x64, Intel Core i7-14700T, .NET SDK 10.0.405, runtime 10.0.16 and Node v22.23.2.

Run the [paired benchmark script](../bounded-arithmetic-4066/reproduce.ps1) from the checkout with the fix. Each suite rotates the engine order and reverses the family order in round two. Each process warms up for 100 ms per case and samples for at least 300 ms with a minimum of eight samples. Worker pool creation and compilation occur outside the measured calls.

```powershell
$main = Read-Host 'Path to the merged Release SharpTS.dll'
$fixed = Read-Host 'Path to the fixed Release SharpTS.dll'
foreach ($group in 'scalar', 'stock') {
    ./docs/performance/bounded-arithmetic-4066/reproduce.ps1 -MergedCli $main -CandidateCli $fixed -Group $group
}
```

All six benchmark drivers and both worker entry programs passed IL verification on both compiler builds. All [114 independent result checks](checksums.csv) matched. A normalized comparison of 13,724 emitted methods across the eight programs found only one change per program, the build version string in `$Runtime::ProcessGetVersions()`. The timed methods had identical IL and implementation flags.

For the four longer repeats, use the same runtime rotation in fresh processes. Set `SHARPTS_BENCH_WARMUP_MS` and `SHARPTS_BENCH_SAMPLE_MS` to `1500` when invoking the compiled guest and the corresponding Node script. Select one case and parameter per process.

| Script | `SHARPTS_BENCH_CASE` | `SHARPTS_BENCH_PARAM` |
|---|---|---|
| worker-allocation-scaling.ts | worker-allocation-fixed-work | 2 |
| worker-scaling.ts | worker-cpu-fixed-work | 1 or 2 |
| arithmetic-loop.ts | bounded-arithmetic | 10000 |
