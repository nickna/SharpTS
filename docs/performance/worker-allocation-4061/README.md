# Worker allocation variance and garbage collection

For one worker processing 20,000 records, the candidate took **0.1015 ms** versus **0.1861 ms** on merged main and **0.3773 ms** on Node. The candidate reduced elapsed time by 45.5% relative to main and 73.1% relative to Node. These medians come from 12 fresh processes per compiled release and six Node processes. Each process kept its worker alive through 1,500 ms of warmup and at least 1,500 ms of sampling. [Issue #4061](https://github.com/nickna/SharpTS/issues/4061) · [Paired launches](paired-repeat.csv)

| Engine | Launches | Median ms | MAD ms | MAD / median (%) | Min ms | Max ms | Max / min |
|---|---:|---:|---:|---:|---:|---:|---:|
| Merged | 12 | 0.18614 | 0.0013183 | 0.70825 | 0.1845 | 0.19199 | 1.0406 |
| Candidate | 12 | 0.10151 | 0.0006768 | 0.66676 | 0.10065 | 0.10614 | 1.0545 |
| Node | 6 | 0.3773 | 0.0071776 | 1.9023 | 0.36497 | 0.40265 | 1.1033 |

MAD is the median absolute deviation of the per-process means. The absolute MAD fell from 0.00132 to 0.000677 ms, while relative MAD was similar (0.71% vs 0.67%). The max/min ratio rose from 1.041 to 1.055. Main used inner batch sizes 1, 4 and 8, the candidate used 16 throughout, and Node used 4 throughout. The separate per-job trace below measures individual requests without the stock harness batching.

Each round includes two matched merged/candidate pairs in opposite orders, with the Node position rotating. The two labels for each compiled release invoke the exact same guest file. An earlier set of 12 launches of the unchanged merged binary ranged from 0.1853 to 0.2254 ms (median 0.1900 ms, MAD 0.00244 ms). Its auto-selected inner batch ranged from 1 to 8. The earlier 7.7-fold spread reported in #4061 did not recur in that series. [Initial identical-binary repeats](baseline-repeat.csv) · [Earlier issue data](../positive-remainder-4057/allocation-isolated.csv)

## Allocation and pauses

For an eligible private record list, merged SharpTS saved a double for each appended row and reconstructed the row at traversal. At 20,000 rows the resulting buffer is large enough for the .NET large object heap. The candidate records the number of pushes and reconstructs the induction values by replaying the original increment in traversal order. It preserves the original numeric representation and uses a constant amount of space for these row values.

| Fixed 20,000 records | Merged bytes/job | Candidate bytes/job |
|---|---:|---:|
| Direct | 169,164 | 9,108 |
| One worker | 174,073 | 13,788 |
| Two workers | 185,970 | 25,724 |
| Four workers | 209,820 | 49,596 |

One worker allocated 92.1% fewer managed bytes per job. Each table entry is the median of three process-wide measurements over exactly 20 checked jobs. [All phase measurements](allocation-bytes.csv)

In each of three traced 4,000-job worker runs at 20,000 records, merged main triggered **200 blocking generation-2 collections**. The candidate triggered **zero**. GC suspension overlapped 27.0–27.4% of workload time on main and 0.4–0.5% on the candidate. The per-job 99th percentile fell from 1.638–1.655 ms to 0.193–0.208 ms. Increasing the workload from 10,500 to 10,750 records reproduced the transition to large allocations on main. These traces explain a recurring source of long jobs. The original 1.75 ms process mean had no trace to establish its cause. [Pause measurements and controls](gc-tracing.md)

## Stock CPU and allocation

| Workload | Merged ms | Candidate ms | Node ms |
|---|---:|---:|---:|
| CPU, 200,000 items direct | 34.024 | 34.053 | 75.256 |
| CPU, eight workers | 5.6644 | 5.6619 | 12.267 |
| Allocation, 20,000 records direct | 0.13086 | 0.079259 | 0.51225 |
| Allocation, 1 worker | 0.19881 | 0.11971 | 0.37263 |
| Allocation, 2 workers | 0.08263 | 0.072026 | 0.18646 |
| Allocation, 4 workers | 0.071312 | 0.061771 | 0.12962 |

The stock runs used a fixed total of 20,000 records for the direct and worker rows above. The partition suite also ran 8,192, 8,193 and 20,000 records per partition with 1, 2 and 4 partitions, both in serial and on workers. The candidate beat Node on all 6 CPU and 22 allocation medians. It also finished faster than merged main on every allocation median. All 2,963 emitted CPU host and worker methods matched merged main. Only the three emitted copies of the allocation checksum kernel changed across the five assemblies examined. [All stock launches](stock.csv)

## Reproduction

The tests used an Intel Core i7-14700T on Windows x64 with .NET SDK 10.0.405, runtime 10.0.16 and Node v22.23.2. Build merged main at `ef42994c297c55ac2855a2776e4551cd42457da5` and the candidate at `052e5f4dd2f977eab97060dfccf2a9199952dac3` in Release. Both use the same frozen source files at Git tree `31c4c1c52232ed5f69bdb4243067a7b7fbae4d74`.

The isolated allocation guest assemblies had SHA-256 digests `be50ce7ba4137cc9cb0554c5410e5016fb434c6bc737ff4dba7d8fb753fe2368` (merged) and `a73843ebd0da24fa0d35449936af2d152aa88f8467a2b3ff800c8a5c179dde14` (candidate). Each retained series checked its file hashes before and after running.

Use the [compile and round-robin setup](../worker-cpu-4053/README.md#verification-and-reproduction) through the end of the `Measure-Rounds` function. Run it from the checkout containing this report, selecting the two built revisions above. It compiles the common TypeScript sources into separate output directories and verifies the emitted IL. Use a fresh PowerShell session with all `SHARPTS_BENCH_*` settings, `DOTNET_EnableHWIntrinsic` and `DOTNET_STARTUP_HOOKS` unset.

For the 28 stock cases, run `Measure-Rounds $families` with its default 100 ms warmup and 300 ms sample budget, keeping all inputs in a family in stock order. For the isolated tests, set the case to `allocation-partitions-workers-1`, the parameter to `20000`, and both budgets to `1500` (milliseconds). Each launch creates a fresh process and one persistent worker. The reported per-process mean covers warmed jobs. Worker startup, readiness, checksum validation and shutdown happen outside the measured region.

```powershell
Measure-Rounds $families
function Measure-AllocationLaunch([string] $engine) {
    if ($engine -eq 'node') {
        & $node --experimental-strip-types --no-warnings $sources['worker-allocation-boundaries']
    } else {
        dotnet "$out/$engine/worker-allocation-boundaries/guest.dll"
    }
    if ($LASTEXITCODE) { throw "$engine allocation launch failed" }
}
try {
    $env:SHARPTS_BENCH_CASE = 'allocation-partitions-workers-1'
    $env:SHARPTS_BENCH_PARAM = '20000'
    $env:SHARPTS_BENCH_WARMUP_MS = '1500'
    $env:SHARPTS_BENCH_SAMPLE_MS = '1500'

    # Initial 12 identical merged launches and six Node controls
    $aa = @('merged','merged','node')
    foreach ($round in 0..5) {
        foreach ($i in 0..2) { Measure-AllocationLaunch $aa[($i + $round) % 3] }
    }

    # Paired 12 merged, 12 candidate, six Node. Within each round, both compiled orders run.
    $engines = @{ m = 'merged'; c = 'candidate'; n = 'node' }
    foreach ($round in 'mcncm','cmmcn','nmccm','cmnmc','mccmn','ncmmc') {
        foreach ($letter in $round.ToCharArray()) { Measure-AllocationLaunch $engines[[string]$letter] }
    }
} finally {
    $env:SHARPTS_BENCH_CASE = $null
    $env:SHARPTS_BENCH_PARAM = $null
    $env:SHARPTS_BENCH_WARMUP_MS = $null
    $env:SHARPTS_BENCH_SAMPLE_MS = $null
}
```

The stock tests and isolated comparisons ran without diagnostic hooks or tracing. For process-wide byte counts, build the [allocation hook](../../../benchmarks/cross-runtime/diagnostics/allocation-gc/README.md) with the .NET SDK and compile its 20-job verifier with each frozen SharpTS CLI. Run three fresh processes for each worker count. For pause attribution, use the [EventPipe tracing procedure](gc-tracing.md).

The independent audit invokes every stock callback outside timing and compares its actual return with an integer CPU reference calculation or a closed-form record checksum. It verified all six CPU and 22 allocation inputs on each of the three engines. [Expected and observed checksums](checksums.csv)
