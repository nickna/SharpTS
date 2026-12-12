# Where the eight-worker CPU time went

Before the remainder optimization, eight compiled workers took 13.99 ms for 200,000 items and Node took 12.41 ms. The longest worker partition accounted for 13.83 ms and 12.29 ms respectively. The remaining time between the parent sending work and receiving the last result was small in both runtimes. [Original issue](https://github.com/nickna/SharpTS/issues/4053) · [36 individual process measurements](kernel-profile.csv)

| Workers | Engine | Parent elapsed, ms | Longest partition, ms | Median partition, ms | Parent minus longest, ms | Process CPU, ms/job |
|---:|---|---:|---:|---:|---:|---:|
| 4 | SharpTS | 19.752 | 19.649 | 19.396 | 0.094 | 79.06 |
| 4 | Node | 19.663 | 19.560 | 19.498 | 0.085 | 81.41 |
| 8 | SharpTS | 13.992 | 13.825 | 12.890 | 0.178 | 100.16 |
| 8 | Node | 12.411 | 12.293 | 11.009 | 0.138 | 93.91 |
| 16 | SharpTS | 8.558 | 8.201 | 7.118 | 0.348 | 120.00 |
| 16 | Node | 10.621 | 10.487 | 7.555 | 0.122 | 122.50 |

Each launch used a fresh process and a persistent pool. Each wall-time cell is the median of three launch medians. Within a launch, the parent, longest partition, median partition and difference were calculated separately for each job before taking their medians. The per-launch CSV also provides means, for which longest partition time and time outside that partition add to parent elapsed time. Process CPU sums time on all process threads over the measured phase and divides by the number of jobs.

The eight-worker result varied across launches. Node's three parent medians were 17.48, 12.40 and 12.41 ms. Its longest partition tracked the same change, at 17.34, 12.27 and 12.29 ms. Its CPU usage also rose in the slow launch, to 110.16 CPU-ms/job from 93.91 and 90.31 in the other two. SharpTS's three parent medians were 12.82, 14.20 and 13.99 ms. The [individual partition results](profiling/partition-profile.csv) give elapsed times and how often each partition finished its computation with the longest duration.

## Core type and warm-up

Windows reported eight performance cores with two logical processors each and twelve efficiency cores on this Core i7-14700T. For the performance-core control, each process could use one logical processor per core. For the efficiency-core control, all twelve efficiency cores were available. Eight workers processed the same partitions with either mask.

| Allowed logical processors | Engine | Parent elapsed, ms | Median partition, ms | Process CPU, ms/job |
|---|---|---:|---:|---:|
| One per performance core | SharpTS | 14.06 | 13.72 | 111.25 |
| One per performance core | Node | 11.12 | 11.00 | 87.19 |
| Efficiency cores | SharpTS | 19.78 | 14.64 | 118.13 |
| Efficiency cores | Node | 47.71 | 37.44 | 297.19 |

The relative cost of computing the checksum changed with core type. Each mask applied to the entire process, including the parent and runtime threads. Unrestricted runs recorded time per partition. They did not record the core on which a given partition executed.

Before the fix, the first eight-worker job after pool readiness took 85.13 ms on SharpTS and 16.95 ms on Node in the instrumented probe. A separate pre-fix series with 120 warm-up jobs and 120 measured jobs took 14.24 ms with default CLR tiering and 14.18 ms with tiering disabled. The persistent gap remained after warm-up with either setting.

Repeating the first-job check at `591fe33e7` with the unchanged worker and result callback gave **15.56 ms on SharpTS and 17.55 ms on Node**. Adding the two worker clocks, returning their timestamps and recording both fields in the callback changed the first request to 76.04 and 16.95 ms, respectively. The median delay before the earliest worker timestamp was 48.90 ms on SharpTS and 0.17 ms on Node. After 100 warm-up jobs the instrumented runs took 5.16 and 12.41 ms. Each comparison used three fresh launches per engine after all eight workers reported ready. [First-request measurements and reproducer](https://github.com/nickna/SharpTS/issues/4058)

## Measurement and reproduction

The diagnostic used Windows x64, .NET 10.0.15, Node v22.23.2 and the Release compiler from merged commit `1bd3a2b2b`. It copies the stock pool and the original `cpu-kernel.ts`. Each worker reads `process.hrtime()` immediately before and after its original `cpuRangeChecksum(message.start, message.end)` call and returns both timestamps with its checksum. The parent records elapsed time around `await pool.run(200000)` and validates 114663196 on every job, including warm-up. This instrumentation adds two numeric fields to the result message. Use the stock driver for the end-to-end comparison. [Stock kernel](../../../benchmarks/cross-runtime/scripts/workers/cpu-kernel.ts)

CPU time comes from Windows process counters sampled on stdout phase markers. A 120 ms timer follows each marker so the external collector can read the counters. The phase includes result decoding, out-of-sample bookkeeping and runtime activity. A worker's clock measures wall time and therefore includes any descheduling inside its kernel call. The difference between parent elapsed and the longest partition includes the parts of dispatch and result processing outside that partition. The processor masks came from `GetSystemCpuSetInformation`. On this host they were `0x5555` (one logical processor per performance core), `0xfff0000` (efficiency cores) and `0xfffffff` (unrestricted).

From the repository root, use PowerShell 7 on Windows, Python 3.10 or newer, .NET SDK 10.0.404 and Node v22.23.2. The following builds the pre-fix compiler in a temporary directory and prepares the instrumented program.

```powershell
$probe = (Resolve-Path 'docs/performance/worker-cpu-4053/profiling').Path
$dir = Join-Path ([IO.Path]::GetTempPath()) ("sharpts-cpu-" + [Guid]::NewGuid())
New-Item -ItemType Directory $dir | Out-Null
git archive --format=zip "--output=$dir/base.zip" 1bd3a2b2b
Expand-Archive "$dir/base.zip" "$dir/source"
dotnet build "$dir/source/src/SharpTS/SharpTS.csproj" -c Release
python "$probe/prepare.py" "$dir/source" "$dir/guest"
dotnet "$dir/source/src/SharpTS/bin/Release/net10.0/SharpTS.dll" --compile "$dir/guest/main.ts" -o "$dir/guest/main.dll"
```

For a three-launch comparison, run each engine sequentially and alternate order. This example measures eight unrestricted workers. The other unrestricted cases used four and sixteen workers. The affinity series used eight workers, 90 warm-up jobs and 100 measured jobs. Its two masks must be chosen for the measured machine. The tiering series used eight unrestricted workers, 120 warm-up jobs and 120 measured jobs with engines `compiled` and `notier`.

```powershell
foreach ($round in 1..3) {
    $engines = if ($round % 2) { 'node','compiled' } else { 'compiled','node' }
    foreach ($engine in $engines) {
        & "$probe/run.ps1" -GuestDirectory "$dir/guest" -OutputDirectory "$dir/default" -Engine $engine -Workers 8 -Round $round
    }
}
python "$probe/summarize.py" "$dir/summary" "$dir/default"
```

Pass `-AffinityMask` and `-Group` to the sampler for a restricted run, and `-Warm` and `-Trials` to set its budgets. The summarizer accepts additional suite directories after the first one. Its CSVs give milliseconds for wall and CPU measures, zero-based partition numbers and a count of the jobs for which each partition had the longest duration.
