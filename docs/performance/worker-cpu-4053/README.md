# Eight-worker CPU performance against Node

Compiled SharpTS took **5.353 ms** to process 200,000 CPU work items on eight persistent workers, down from **14.47 ms** on merged main. Node v22.23.2 took **12.37 ms**. The candidate used 43.3% of Node's elapsed time and 37.0% of merged main's time with the 1,500 ms warmup and 1,500 ms sampling budgets from the issue. Each candidate launch beat both matching comparison launches. [Windows paired launches](windows-eight-workers.csv) · [Original report #4053](https://github.com/nickna/SharpTS/issues/4053)

## What changed

The instrumentation placed most of the original difference inside the numerical kernel. Eight compiled workers spent a median 13.83 ms completing the longest partition of a 13.99 ms job. For Node it was 12.29 ms of 12.41 ms. The median parent time outside the longest partition was 0.178 ms for SharpTS and 0.138 ms for Node. Pinning workers and their parent to homogeneous groups of logical processors also changed their relative times. [Timing, process CPU and topology measurements](profiling.md)

The stock recurrence performs two remainders on each of 32 inner iterations. The previous optimized machine code invoked a floating-point remainder helper at both sites. On hardware supporting fused multiply-add, the candidate estimates an integer quotient from the dividend magnitude and the reciprocal of the positive constant divisor. One fused operation subtracts the product of that quotient and the divisor from the magnitude. The generated code checks the remainder's range and restores the dividend's sign, including negative zero. If the check fails or the execution host lacks the required instruction, the guest uses the original remainder operation. [Compiler change](https://github.com/nickna/SharpTS/commit/2afba33ae5d5b3c0362c716d0639e57cf2fb2271)

Across the five stock host and worker assemblies, the changes in emitted IL were confined to the numeric CPU or allocation kernel in each assembly and the embedded SharpTS version in `ProcessGetVersions`. The allocation kernel also uses a constant divisor when forming record labels.

## Windows CPU results

| Execution | Merged ms | Candidate ms | Node ms | Candidate / Node |
|---|---:|---:|---:|---:|
| Direct | 76.9 | 34.75 | 75.1 | 0.463× |
| 1 worker | 74.36 | 35.31 | 75.15 | 0.47× |
| 2 workers | 38.16 | 18.08 | 37.68 | 0.48× |
| 4 workers | 19.89 | 9.054 | 19.6 | 0.462× |
| 8 workers | 15.02 | 5.424 | 12.28 | 0.442× |
| 16 workers | 8.256 | 3.593 | 10.76 | 0.334× |

The stock workload uses 100 ms warmup and 300 ms sampling budgets. Across the six CPU and 22 allocation configurations, the candidate finished ahead of Node on 28 of 28 medians and ahead of merged main on 27 of 28. The separate eight-worker repeat at the top uses the longer budgets. An earlier independent long-warm comparison illustrates launch-to-launch variation. Merged main took 14.1 ms and Node took 16.38 ms by median. Node's three process means there were 17.66, 12.48 and 16.38 ms. [Stock launches](stock.csv) · [Earlier same-machine repeat](baseline-repeat.csv)

## Ubuntu CPU results

On Ubuntu 26.04 under WSL2 on the same i7-14700T, eight workers took **6.7 ms** on the candidate, **15.28 ms** on merged main and **12.68 ms** on Node. The candidate finished ahead of both engines in all three rounds. The Linux run used .NET 10.0.11, the Linux Node v22.23.2 executable and the same 1,500 ms warmup and sampling budgets. The frozen CLIs compiled and IL-verified separate guest assemblies from a Linux filesystem copy of the benchmark sources. The engines ran serially in rotating order. [Ubuntu paired launches](ubuntu-eight-workers.csv)

## Allocation

| Execution | Merged ms | Candidate ms | Node ms | Candidate / Node |
|---|---:|---:|---:|---:|
| Direct | 0.1667 | 0.1317 | 0.5318 | 0.248× |
| 1 worker | 0.2323 | 0.2119 | 0.3671 | 0.577× |
| 2 workers | 0.105 | 0.08023 | 0.19 | 0.422× |
| 4 workers | 0.08576 | 0.0681 | 0.1312 | 0.519× |

All rows above split a **fixed total** of 20,000 records. The stock partition suite also ran 1, 2 and 4 equal partitions at 8,192, 8,193 and 20,000 records per partition, both serially and with workers. The candidate finished ahead of Node on 22 of 22 allocation medians, using 0.222–0.652× Node's elapsed time. The 80,000-record worker case took 0.4381 ms against Node's 0.6723 ms. [All partition sizes and launch means](stock.csv) · [Record allocation changes in #4054](../worker-allocation-4033/README.md)

The four-worker, 80,000-record case was the one stock median slower than merged main. In ordinary suite order the candidate took 0.438, 0.176 and 0.482 ms against 0.223, 0.217 and 0.234 ms on main. The candidate had lower within-launch minima in all three rounds, but much higher dispersion in two of them. Running only this case with 1,500 ms each for warmup and sampling gave medians of **0.434 ms** for the candidate, **0.516 ms** for main and **0.650 ms** for Node. The candidate beat main in two of those three rounds and Node in all three. The relative slowdown in the short-budget suite did not repeat under the isolated protocol. [Isolated allocation launches](windows-80k-allocation.csv)

## Remainder controls

| Execution | Merged ms | Candidate ms | Node ms | Candidate / Node |
|---|---:|---:|---:|---:|
| Positive integers | 0.2795 | 0.109 | 0.08987 | 1.21× |
| Positive fractions | 0.2675 | 0.1106 | 0.5851 | 0.189× |
| Negative fractions | 0.2691 | 0.1101 | 0.5848 | 0.188× |
| Starting at 2^53 | 0.266 | 0.1091 | 0.5853 | 0.186× |

Each case accumulates the remainders of 100,000 successive values with a divisor of 97. Only the initial value changes. All four checksums matched independent floating-point calculations. The remaining positive-integer accumulation gap is tracked separately. [Control source](remainder-control.ts) · [Individual launch means](remainder.csv) · [Positive integer accumulation #4057](https://github.com/nickna/SharpTS/issues/4057)

An earlier implementation optimized only positive dividends up to 2^52. In a direct development comparison, its eight-worker CPU call took 4.907 ms and the fused implementation took 5.400 ms, with Node at 12.51 ms. This timing is a single launch per engine. In the three-launch scalar comparison, negative inputs took 0.2885 ms with the earlier implementation and 0.1186 ms with fused multiply-add. Inputs above 2^52 took 0.3075 and 0.1091 ms, respectively. The fused version removed both regressions against merged main, which took 0.2662 and 0.2672 ms. [Development measurements](development-comparison.csv)

With `DOTNET_EnableHWIntrinsic=0` on both builds, the candidate used the floating-point remainder fallback and took 0.998–1.01× merged main's time across the four scalar cases. [Disabled-intrinsics controls](disabled-intrinsics.csv)

## Verification and reproduction

The merged baseline was `1bd3a2b2b5470bc1e8a74824d970a1de5ab6d449` and the candidate was `2afba33ae5d5b3c0362c716d0639e57cf2fb2271`. Both used the unmodified benchmark sources at Git tree `31c4c1c52232ed5f69bdb4243067a7b7fbae4d74`. The two frozen Release CLIs had SHA-256 hashes `3f534766297aa83ea5331135166c5dad42c378b0269dcc46333043074d2955ca` and `e59ca3a730238ffc645021698506b38828c8e7cae7dc52ffaca69e574f6ff176`, respectively.

The Windows machine ran build 29639 on an Intel Core i7-14700T, with .NET SDK 10.0.405, runtime 10.0.16 and pinned Node v22.23.2. Both SharpTS versions used the same installed runtime. Each stock workload family ran in its own fresh process with all its inputs in source order. Each round rotated the order of merged, candidate and Node. Round two reversed family order. Runs were sequential and excluded compilation, worker startup, readiness, validation and shutdown from timing. The stock harness used its 100 ms warmup and 300 ms sample budgets with an eight-sample minimum. The tables use medians of three per-launch means.

The stock audit invoked every callback once outside timing. An integer reference implementation independently produced the CPU checksum 114,663,196 for all six CPU inputs. A closed-form oracle gave every allocation checksum, including 800,178,000 at 20,000 records and 12,800,712,000 at four partitions of 20,000. All 28 checks passed separately on merged, candidate and Node, totalling 84 observations. The remainder controls also check an independent result before and after timing.

Use two separate Release builds and the same copy of the benchmark sources. The commands below compile both revisions' host assemblies against those sources and run one fresh process per engine and family in rotating order. Run from the repository root of the checkout containing this report. PowerShell 7 works on Windows and Linux. A variant using the maintained runner is `./benchmarks/cross-runtime/run-benchmarks.ps1 -NoBuild -NoSnapshot -Launches 3 -Workloads worker-scaling,worker-allocation-scaling,worker-allocation-boundaries -Runtimes compiled,node` from each built checkout.

```powershell
$node = (Get-Command node -CommandType Application | Select-Object -First 1).Source
if ((& $node --version) -ne 'v22.23.2') { throw 'Select Node v22.23.2.' }
$main = (Resolve-Path (Read-Host 'Built merged checkout, 1bd3a2b2b')).Path
$fix = (Resolve-Path (Read-Host 'Built candidate checkout, 2afba33ae')).Path
$source = (Resolve-Path benchmarks/cross-runtime/scripts).Path
$out = Join-Path ([IO.Path]::GetTempPath()) ("worker-cpu-" + [guid]::NewGuid())
$clis = @{ merged = "$main/src/SharpTS/bin/Release/net10.0/SharpTS.dll"
           candidate = "$fix/src/SharpTS/bin/Release/net10.0/SharpTS.dll" }
$families = @('worker-scaling', 'worker-allocation-scaling', 'worker-allocation-boundaries')
$sources = @{}
foreach ($family in $families) { $sources[$family] = "$source/$family.ts" }
$sources.remainder = (Resolve-Path docs/performance/worker-cpu-4053/remainder-control.ts).Path
foreach ($engine in $clis.Keys) {
    foreach ($family in $sources.Keys) {
        $target = (New-Item -ItemType Directory -Force "$out/$engine/$family").FullName
        dotnet $clis[$engine] --compile $sources[$family] --verify -o "$target/guest.dll"
        if ($LASTEXITCODE) { throw "Could not compile $family" }
    }
}
function Measure-Rounds([string[]] $drivers, [string[]] $engines = @('merged','candidate','node')) {
    foreach ($round in 0..2) {
        $ordered = @($drivers)
        if ($round -eq 1) { [array]::Reverse($ordered) }
        foreach ($family in $ordered) {
            foreach ($index in 0..($engines.Count - 1)) {
                $engine = $engines[($index + $round) % $engines.Count]
                if ($engine -eq 'node') {
                    & $node --experimental-strip-types --no-warnings $sources[$family]
                } else {
                    dotnet "$out/$engine/$family/guest.dll"
                }
                if ($LASTEXITCODE) { throw "$engine failed for $family" }
            }
        }
    }
}
$previousIntrinsics = $env:DOTNET_EnableHWIntrinsic
$previousListCases = $env:SHARPTS_BENCH_LIST_CASES
$previousCase = $env:SHARPTS_BENCH_CASE
$previousParam = $env:SHARPTS_BENCH_PARAM
$previousWarmup = $env:SHARPTS_BENCH_WARMUP_MS
$previousSample = $env:SHARPTS_BENCH_SAMPLE_MS
try {
    $env:DOTNET_EnableHWIntrinsic = $null
    $env:SHARPTS_BENCH_LIST_CASES = $null
    $env:SHARPTS_BENCH_CASE = 'worker-cpu-fixed-work'
    $env:SHARPTS_BENCH_PARAM = '8'
    $env:SHARPTS_BENCH_WARMUP_MS = '1500'
    $env:SHARPTS_BENCH_SAMPLE_MS = '1500'
    Measure-Rounds @('worker-scaling')
    $env:SHARPTS_BENCH_CASE = 'allocation-partitions-workers-4'
    $env:SHARPTS_BENCH_PARAM = '20000'
    Measure-Rounds @('worker-allocation-boundaries')
    Remove-Item Env:SHARPTS_BENCH_CASE,Env:SHARPTS_BENCH_PARAM,Env:SHARPTS_BENCH_WARMUP_MS,Env:SHARPTS_BENCH_SAMPLE_MS
    Measure-Rounds $families
    Measure-Rounds @('remainder')
    $env:DOTNET_EnableHWIntrinsic = '0'
    Measure-Rounds @('remainder') @('merged','candidate')
} finally {
    $env:DOTNET_EnableHWIntrinsic = $previousIntrinsics
    $env:SHARPTS_BENCH_LIST_CASES = $previousListCases
    $env:SHARPTS_BENCH_CASE = $previousCase
    $env:SHARPTS_BENCH_PARAM = $previousParam
    $env:SHARPTS_BENCH_WARMUP_MS = $previousWarmup
    $env:SHARPTS_BENCH_SAMPLE_MS = $previousSample
}
```
