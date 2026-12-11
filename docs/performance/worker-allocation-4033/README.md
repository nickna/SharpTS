# Compiled worker allocation against Node

At a fixed total of 20,000 records, one persistent worker went from **4.235 to 0.2653 ms** and four went from **0.8642 to 0.08537 ms**. Node took 0.4414 and 0.1323 ms respectively. Compiled SharpTS finished ahead of Node on all 22 stock allocation inputs, using **0.276–0.734× Node's elapsed time**. The earlier comparison measured 10.0× Node for one worker and 7.91× for four. [Merged baseline](https://github.com/nickna/SharpTS/commit/d784ee5acf1df843a8b79398d976c03892ae5d6a) · [Candidate](https://github.com/nickna/SharpTS/commit/a5c91d282202001422efd9b28f340eb925998d47) · [Earlier benchmarks](../node-parity-20261209.md)

## Allocation with 20,000 records total

| Execution | Merged ms | Candidate ms | Node ms | Candidate / Node |
|---|---:|---:|---:|---:|
| Direct | 2.777 | 0.1785 | 0.5788 | 0.308× |
| 1 worker | 4.235 | 0.2653 | 0.4414 | 0.601× |
| 2 workers | 1.178 | 0.1136 | 0.2085 | 0.545× |
| 4 workers | 0.8642 | 0.08537 | 0.1323 | 0.645× |

Each worker receives its share of the same total. For example, the four-worker case constructs 5,000 records per worker. [Per-launch stock timings](stock.csv)

## Allocation with 20,000 records per partition

| Execution | Merged ms | Candidate ms | Node ms | Candidate / Node |
|---|---:|---:|---:|---:|
| 1 partition, serial | 3.071 | 0.1907 | 0.6061 | 0.315× |
| 1 partition, workers | 4.542 | 0.2323 | 0.481 | 0.483× |
| 2 partitions, serial | 6.792 | 0.4016 | 1.112 | 0.361× |
| 2 partitions, workers | 8.652 | 0.3234 | 0.5132 | 0.63× |
| 4 partitions, serial | 15.14 | 0.8165 | 2.295 | 0.356× |
| 4 partitions, workers | 18.95 | 0.5285 | 0.7204 | 0.734× |

The last two rows process 80,000 records. Each serial case follows the same partition boundaries as the worker variant. The stock run also covers 8,192 and 8,193 records per partition. [All sizes and launches](stock.csv)

## Where the time and bytes went

| Execution | Engine | Construction ms | Traversal ms |
|---|---|---:|---:|
| Direct | Merged | 2.403 | 0.2966 |
| Direct | Candidate | 0.0693 | 0.1141 |
| Direct | Node | 0.4564 | 0.07059 |
| One worker | Merged | 4.046 | 0.3662 |
| One worker | Candidate | 0.1111 | 0.1231 |
| One worker | Node | 0.2842 | 0.0665 |

On one worker, construction accounted for 92% of merged kernel time. The merged compiler allocated the compact record, the nested JavaScript array and its four-double backing buffer, and a formatted label for each iteration. The published constructor experiment measured 48 bytes for the record, 120 for the array and backing buffer together, and 40 for the complete label. [Constructor measurements](../record-allocation-and-retained-spread.md#allocation-decomposition)

The candidate stores one double per row in a pre-sized list. It calculates only the fields used during traversal from that saved value, including a label obtained from its bounded remainder cache. Both the direct and worker numeric construction loops went from 66 IL instructions to 19. The worker's traversal went from 331 to 113. The phase counters include this shift of work into traversal. [Per-launch phase measurements](phases.csv)

| Build | Direct bytes/job | One worker bytes/job | Four workers bytes/job |
|---|---:|---:|---:|
| Merged | 4,320,372 | 4,325,782 | 4,335,116 |
| Bounded label cache only | 3,529,196 | 3,534,324 | 3,570,330 |
| Cache and inline value rows (pilot) | 809,164 | 814,626 | 852,062 |
| Cache and saved induction values (candidate) | 169,164 | 174,073 | 209,954 |

With four workers, the candidate allocated 95.2% fewer bytes per fixed-total job than merged main. In the 20 measured jobs the candidate had zero collections and zero recorded GC pause at this worker count. With four 20,000-record partitions the candidate allocated 690,537 bytes per 80,000-record job across the process, compared with 17,300,692 on merged main. [Raw all-thread GC counts](gc.csv)

## Literal and message bounds

| Execution | Merged ms | Candidate ms | Node ms | Candidate / Node |
|---|---:|---:|---:|---:|
| Direct, literal | 2.842 | 0.1757 | 0.5363 | 0.328× |
| Direct, message | 3.038 | 0.174 | 0.5531 | 0.315× |
| Worker, literal | 5.215 | 0.2566 | 0.4406 | 0.582× |
| Worker, message | 4.8 | 0.2632 | 0.4263 | 0.617× |

Each row checks 800,178,000. Both worker variants use one ready worker, an identical message and the unchanged kernel. The zero-record control measured the same pool completing an empty job in 24.1, 26.4 and 32.1 µs with one, two and four workers. Node took 16.6, 19.0 and 18.6 µs respectively. Compiled SharpTS was slower in all nine paired comparisons of this dispatch path. [Bounds and zero-work launches](controls.csv) · [Persistent worker dispatch #4052](https://github.com/nickna/SharpTS/issues/4052)

## CPU with 200,000 work items total

| Execution | Merged ms | Candidate ms | Node ms | Candidate / Node |
|---|---:|---:|---:|---:|
| Direct | 77.97 | 75.34 | 77.39 | 0.974× |
| 1 worker | 76.22 | 74.93 | 78.23 | 0.958× |
| 2 workers | 38.98 | 37.67 | 39.5 | 0.954× |
| 4 workers | 20.4 | 19.81 | 20.43 | 0.97× |
| 8 workers | 13.5 | 13.7 | 12.21 | 1.12× |
| 16 workers | 8.414 | 8.448 | 10.85 | 0.778× |

Eight-worker CPU was slower than Node in all three launches. An isolated repeat with 1,500 ms warmup and 1,500 ms sampling also found the candidate slower in all three pairs, at a median 14.08 ms against 12.48 ms. All 1,702 emitted CPU host methods and 1,261 CPU worker methods matched merged main in signature and normalized IL. [Isolated eight-worker launches](cpu-eight-workers.csv) · [Eight-worker CPU scaling #4053](https://github.com/nickna/SharpTS/issues/4053)

The six CPU inputs and 22 allocation inputs passed separate callback result checks on both the compiled candidate and Node. Integer arithmetic independently gave the CPU checksum 114,663,196 in every configuration. [Per-launch CPU and allocation timings](stock.csv)

## Measurement method

All timings used Windows x64 build 29639 on an Intel Core i7-14700T, .NET SDK 10.0.404, .NET runtime 10.0.15 and Node v22.23.2. Both checkouts used the same benchmark scripts at Git tree `31c4c1c52`. The stock drivers used their default 100 ms warmup and 300 ms sample budget, including the eight-sample minimum. Each row is the median of three fresh-process means. Each process ran a complete workload family in source order. Engine order rotated each round, and round two reversed family order. Processes ran sequentially. Benchmark time excludes compilation, pool startup, readiness and shutdown.

The allocation drivers check their results against an independent arithmetic oracle. A total of 20,000 records contributes 800,178,000. Four partitions of 20,000 contribute 12,800,712,000. The CPU driver checks the combined worker checksum against the direct calculation before timing. The allocation harness tests also check empty, offset and uneven ranges.

The candidate Release CLI SHA-256 was `b6b9a8cf1ae2207b66bac9f8fc7fb1e78452890262a40d5d4250bbae834c84bc`. The independently rebuilt merged CLI was `4cc25b1e5afdc415e567e5a1198802f4da899cce6f2abda277aab86c670417b2`. Node's executable was `0d0f5e39f9f3d9587bc19f73eab3c2c9c4903fd02d6dbf9c853dd81b3d95fad4`.

The phase diagnostic clocks construction and traversal in the same function. Each process makes 150 warmup calls followed by 150 measured calls. Every call checks the result. Three reads of a diagnostic getter access `process.hrtime()` before creating the list, after the build loop and after traversal. The clock collects totals inside the worker for message-bound runs and inside the parent for literal-bound runs. The intervals include GC during their respective phases. Generated loop instructions were compared against the stock driver after normalizing local slots, branch targets and compiler-generated carrier names. The zero-work diagnostic keeps the same persistent pools and message exchange, sets the total and expected checksum to zero, and runs the stock allocation driver. Its elapsed time includes dispatch, empty-kernel entry, result aggregation and the Promise chain.

The allocation probe uses the repository's GC startup hook to count all process threads over 20 checked jobs following at least one second of warmup. The fixed-total probe divides 20,000 records among the workers. The partition probe runs 20,000 records *per partition*, either serially or through a matching pool. Counts include marker and messaging overhead. Gen0/1/2 and pause columns cover all 20 jobs. Timed benchmark processes started without the hook. [GC diagnostic](../../../benchmarks/cross-runtime/diagnostics/allocation-gc/README.md)

## Reproduction

Build the two revisions separately in Release and use a fresh output directory for each compiler. This stock runner invocation covers all 28 CPU, fixed-allocation and partition-boundary inputs. The recorded measurements invoked each built guest DLL through `dotnet` and each Node source file through the pinned executable in the rotating order described above.

```powershell
$node22 = (Get-Command node -CommandType Application | Select-Object -First 1).Source
if ((& $node22 --version) -ne 'v22.23.2') { throw 'Select Node v22.23.2.' }
$out = Join-Path ([IO.Path]::GetTempPath()) ("worker-allocation-" + [guid]::NewGuid())
dotnet build src/SharpTS/SharpTS.csproj -c Release
./benchmarks/cross-runtime/run-benchmarks.ps1 -NoBuild -NoSnapshot -Launches 3 `
    -Workloads worker-scaling,worker-allocation-scaling,worker-allocation-boundaries `
    -Runtimes compiled,node -NodeExecutable $node22 -OutputDirectory "$out/stock"
& $node22 --experimental-strip-types --experimental-transform-types --no-warnings benchmarks/cross-runtime/test-worker-allocation.mjs
```

For the longer eight-worker check, run `worker-scaling` alone with `SHARPTS_BENCH_CASE=worker-cpu-fixed-work`, `SHARPTS_BENCH_PARAM=8`, `SHARPTS_BENCH_WARMUP_MS=1500` and `SHARPTS_BENCH_SAMPLE_MS=1500`. Alternate candidate and Node launch order across three pairs. Use the default environment for the stock results and other controls.

Generate the controls once from the checkout containing this report. The benchmark source tree is identical at the two revisions. Compile those shared inputs with the Release CLI from each revision into separate directories. Each `PHASE` row gives construction and traversal milliseconds per job. Each `BENCH` row contains a launch mean at field four. For the four isolated direct/worker, literal/message controls, the existing investigation contains the source generation and launch commands. [Bounds control reproduction](../record-allocation-and-retained-spread.md#reproduce-the-launches)

```powershell
$baseRoot = (Resolve-Path (Read-Host 'Path to the built d784ee5ac checkout')).Path
$candidateRoot = (Resolve-Path (Read-Host 'Path to the built a5c91d282 checkout')).Path
$roots = [ordered]@{ merged = $baseRoot; candidate = $candidateRoot }
python docs/performance/worker-allocation-4033/prepare-controls.py "$out/inputs"
foreach ($build in $roots.Keys) {
    $cli = Join-Path $roots[$build] 'src/SharpTS/bin/Release/net10.0/SharpTS.dll'
    foreach ($control in 'phase','zero/worker-allocation-scaling','boundary') {
        $directory = (New-Item -ItemType Directory -Force "$out/apps/$build/$control").FullName
        dotnet $cli --compile "$out/inputs/$control.ts" -o "$directory/guest.dll"
    }
}
foreach ($round in 1..3) {
    foreach ($count in 0,1) {
        $env:PROFILE_WORKERS = "$count"
        foreach ($build in $roots.Keys) { dotnet "$out/apps/$build/phase/guest.dll" }
        & $node22 --experimental-strip-types --no-warnings "$out/inputs/phase.ts"
    }
    dotnet "$out/apps/candidate/zero/worker-allocation-scaling/guest.dll"
    & $node22 --experimental-strip-types --no-warnings "$out/inputs/zero/worker-allocation-scaling.ts"
}
```

To measure bytes for one, two and four equal partitions, run the prepared `boundary` guest with the hook built as in the GC diagnostic. A negative worker count selects serial execution. Use the stock `worker-allocation-gc.ts` for the fixed-total values.

```powershell
$diag = 'benchmarks/cross-runtime/diagnostics/allocation-gc'
dotnet build "$diag/AllocationGcHook.csproj" -c Release
$oldHook = $env:DOTNET_STARTUP_HOOKS
$oldCount = $env:PROFILE_WORKERS
try {
    $env:DOTNET_STARTUP_HOOKS = (Resolve-Path "$diag/bin/Release/net10.0/AllocationGcHook.dll").Path
    foreach ($build in $roots.Keys) {
        foreach ($count in -1,1,-2,2,-4,4) {
            $env:PROFILE_WORKERS = "$count"
            dotnet "$out/apps/$build/boundary/guest.dll"
        }
    }
} finally {
    $env:DOTNET_STARTUP_HOOKS = $oldHook
    $env:PROFILE_WORKERS = $oldCount
}
```
