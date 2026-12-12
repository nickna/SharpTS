# Integer loop counter performance

The compiler preserves JavaScript Number rounding for loop counters. It beat Node on all 28 stock worker medians. Across six CPU workloads its median time relative to merged SharpTS ranged from 0.982–1.021×. Across 22 allocation workloads it ranged from 0.947–1.122×. [Counter precision issue #4063](https://github.com/nickna/SharpTS/issues/4063) · [All worker observations](stock.csv)

| Workload | Merged ms | Candidate ms | Node ms | Candidate / merged |
|---|---:|---:|---:|---:|
| CPU, 200,000 items direct | 34.18 | 34.12 | 75.46 | 0.998× |
| CPU, eight workers | 5.395 | 5.503 | 12.62 | 1.020× |
| Allocation, 20,000 records direct | 0.08107 | 0.08014 | 0.5292 | 0.989× |
| Allocation, 1 worker | 0.1201 | 0.1214 | 0.378 | 1.011× |
| Allocation, 2 workers | 0.07206 | 0.07546 | 0.1831 | 1.047× |
| Allocation, 4 workers | 0.06832 | 0.06998 | 0.1315 | 1.024× |

The eight- and sixteen-worker CPU medians rose 2.0% and 2.1% against merged. The candidate took 0.8–2.3% longer at eight workers and 0.7–3.0% longer at sixteen workers across the three matched rounds. Its median time was 44% and 34% of Node's, respectively.

Each allocation row above uses a fixed total of 20,000 records. The 22-case allocation suite also covers 8,192, 8,193 and 20,000 records per partition with one, two and four partitions, serially and on workers.

### Allocation repeats

The largest stock difference was 12.2% at four workers × 8,192 records. We isolated that size, its 8,193 neighbor and the two-worker fixed-work case in three fresh launches per engine with 1,500 ms warmup and 1,500 ms sampling. For four × 8,192 the candidate/merged ratios were 1.034, 0.977 and 1.004 across paired launches. Both SharpTS builds exceeded 0.21 ms in the second round and stayed below 0.085 ms in the others. [All isolated allocation launches](allocation-isolated.csv)

| Allocation workload | Stock candidate / merged | Isolated merged ms | Isolated candidate ms | Isolated Node ms | Isolated candidate / merged |
|---|---:|---:|---:|---:|---:|
| 4 workers × 8,192 records | 1.122× | 0.081285 | 0.084016 | 0.71413 | 1.034× |
| 4 workers × 8,193 records | 1.067× | 0.083419 | 0.080936 | 0.21262 | 0.970× |
| 2 workers, 20,000 records total | 1.047× | 0.068405 | 0.067728 | 0.1991 | 0.990× |

## Scalar controls

| Workload | Merged ms | Candidate ms | Node ms | Candidate / merged |
|---|---:|---:|---:|---:|
| Remainder, positive integer | 0.05251 | 0.05217 | 0.09182 | 0.994× |
| Remainder, positive fraction | 0.102 | 0.1037 | 0.5855 | 1.018× |
| Remainder, negative fraction | 0.1031 | 0.1033 | 0.5885 | 1.002× |
| Remainder, starts at 2^53 | 0.1023 | 0.1038 | 0.5851 | 1.015× |
| Bounded arithmetic, 1,000 | 0.004658 | 0.004698 | 0.0003858 | 1.008× |
| Bounded arithmetic, 10,000 | 0.04534 | 0.04556 | 0.005843 | 1.005× |
| Bounded arithmetic, 100,000 | 0.4525 | 0.4563 | 0.0584 | 1.008× |
| Prime sieve, 1,000 | 0.002254 | 0.002363 | 0.002968 | 1.048× |
| Prime sieve, 10,000 | 0.0203 | 0.02006 | 0.03636 | 0.989× |
| Prime sieve, 100,000 | 0.2487 | 0.2363 | 0.8499 | 0.950× |

Both compilers took 7.8–12.2 times as long as Node for bounded arithmetic, which accumulates a running sum to a runtime numeric limit. That gap predates this change. The prime sieve exercises nested loops with a variable step. [Bounded arithmetic #4066](https://github.com/nickna/SharpTS/issues/4066) · [All scalar observations](scalar.csv)

## Isolated prime sieve

With the first precision fix (`01d68acb7`), the non-unit inner counter used floating-point arithmetic on every iteration. The guarded stride (`05046bfeb`) uses an integer counter for the bounded Boolean-array writes in this sieve and retains the floating-point path when its guards fail. Both paths poll for cancellation. Each row below uses three new processes per engine, a single sieve size and 1,500 ms for both warmup and sampling. The merged and Node controls ran again alongside each compiler revision. [Individual isolated launches](sieve-isolated.csv)

| Version | Limit | Merged ms | Candidate ms | Node ms | Candidate / merged |
|---|---:|---:|---:|---:|---:|
| First precision fix | 1,000 | 0.0013183 | 0.0017988 | 0.0029467 | 1.364× |
| First precision fix | 100,000 | 0.24266 | 0.32634 | 0.88743 | 1.345× |
| Guarded stride | 1,000 | 0.0016694 | 0.0015818 | 0.0030278 | 0.948× |
| Guarded stride | 100,000 | 0.24344 | 0.24965 | 0.86817 | 1.026× |

The guarded sieve beat Node in every isolated launch. Relative to merged, the short and long budgets gave opposite directions for both sizes. At 1,000 the long-budget paired candidate/merged ratios ranged from 0.71 to 1.23. At 100,000 the three ratios were 1.00, 1.04 and 1.03. The longer run found a much smaller difference than the first precision fix.

## Reproduction

Both release builds IL-verified the six drivers and both standalone worker entries. The Windows host used a Core i7-14700T, .NET SDK 10.0.405, .NET runtime 10.0.16 and Node v22.23.2. Build Release compilers for merged commit `b54be4ee20d4d4d73d57851903883ab4a498341f` and candidate `05046bfeb73b75228768b3e9f6721392c523d63e`. Both used the same benchmark files in Git tree `31c4c1c52232ed5f69bdb4243067a7b7fbae4d74` and the unchanged [four-case remainder source](../worker-cpu-4053/remainder-control.ts).

Use the [two-compiler setup](../worker-cpu-4053/README.md#verification-and-reproduction) through the `Measure-Rounds` function with these revisions. Before the compiler loop that iterates over `$sources.Keys`, add the following two stock drivers to `$sources`.

```powershell
$sources['arithmetic-loop'] = "$source/arithmetic-loop.ts"
$sources['count-primes'] = "$source/count-primes.ts"
```

Run from a fresh PowerShell session with `SHARPTS_*` overrides and .NET startup hooks, JIT, tiering and hardware-intrinsic overrides unset. Use `Measure-Rounds @('remainder','arithmetic-loop','count-primes')` for the scalar cases and `Measure-Rounds $families` for the stock suite. All three engines run in rotating order, with a fresh process for each family and round. The harness uses 100 ms warmup and 300 ms sampling budgets and keeps validation outside the timed region. Tables report the median of three process means.

To repeat the isolated cases after the stock runs, use the same fresh session.

```powershell
try {
    $env:SHARPTS_BENCH_CASE = 'count-primes'
    $env:SHARPTS_BENCH_WARMUP_MS = '1500'
    $env:SHARPTS_BENCH_SAMPLE_MS = '1500'
    foreach ($limit in @('1000','100000')) {
        $env:SHARPTS_BENCH_PARAM = $limit
        Measure-Rounds @('count-primes')
    }
    $env:SHARPTS_BENCH_CASE = 'allocation-partitions-workers-4'
    foreach ($size in @('8192','8193')) {
        $env:SHARPTS_BENCH_PARAM = $size
        Measure-Rounds @('worker-allocation-boundaries')
    }
    $env:SHARPTS_BENCH_CASE = 'worker-allocation-fixed-work'
    $env:SHARPTS_BENCH_PARAM = '2'
    Measure-Rounds @('worker-allocation-scaling')
} finally {
    Remove-Item Env:SHARPTS_BENCH_CASE,Env:SHARPTS_BENCH_PARAM,Env:SHARPTS_BENCH_WARMUP_MS,Env:SHARPTS_BENCH_SAMPLE_MS -ErrorAction SilentlyContinue
}
```

For the separate checksum run, make a temporary copy of the complete workload tree. In that copy only, invoke each callback once at the start of the two timing helpers, await the result in `benchAsync`, print the case name, parameter and return value, then return immediately. Compile and run those sources for each engine. Compare the printed values with the reference column in the CSV.

All 38 callbacks were separately checked once on each of merged SharpTS, the candidate and Node. Their results matched an integer CPU recurrence, a closed-form allocation checksum, binary64 `fmod` accumulation, triangular summation modulo 65,536, or an independent trial-division prime count. [All 114 expected and observed returns](checksums.csv)
