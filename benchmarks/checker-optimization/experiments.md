# Checker experiments for #4209

Each [trial patch](trials) changes one thing relative to `ca4af5e35`. See the [benchmark
guide](README.md) for workloads, controls and the uninstrumented comparisons.

## Profile

A separate [instrumented build](trials/profile.patch) counts calls and assigns elapsed ticks and
current-thread allocations to the innermost instrumented method during a single-threaded `CheckModules`.
For example, time spent in `Substitute` under `EvaluateConditionalType` belongs to `Substitute`. This
excludes constructing the checker. Probe overhead, JIT and scheduling can affect timings, especially on
short or frequently called paths. Use the profile to identify costs and the uninstrumented runs to
evaluate changes.

These are selected scopes on the large workloads. Each column shows the median of the last three checks
after a cold check and four warmups. Percentages use each check's total ticks and bytes as the
denominators. Counts include speculative passes and recursive calls.

| Workload | Scope | Calls | Elapsed share | Bytes | Allocation share |
| --- | --- | ---: | ---: | ---: | ---: |
| union | IsCompatible | 460,552 | 92.6% | 144,823,216 | 93.7% |
| union | Flatten | 4 | 0.1% | 217,536 | 0.1% |
| switch | CheckSwitch | 3 | 43.2% | 1,456,640 | 57.0% |
| switch | Split | 144 | 9.3% | 183,168 | 7.2% |
| equality | IsCompatible | 96,917 | 77.2% | 33,994,784 | 75.1% |
| equality | Flatten | 280 | 5.5% | 3,441,376 | 7.6% |
| equality | Split | 141 | 0.3% | 109,632 | 0.2% |
| conditional | Substitute | 7,920 | 38.7% | 3,289,168 | 34.8% |
| conditional | Conditional | 1,440 | 13.8% | 1,690,560 | 17.9% |
| conditional | Flatten | 721 | 10.6% | 1,009,544 | 10.7% |
| generic-repeat | CheckExpr | 2,526 | 45.3% | 1,031,704 | 18.7% |
| generic-repeat | CheckCall | 360 | 12.3% | 1,558,080 | 28.3% |
| generic-repeat | Substitute | 2,880 | 8.8% | 700,264 | 12.7% |
| generic-repeat | Infer | 360 | 1.1% | 181,440 | 3.3% |
| generic-distinct | CheckExpr | 2,526 | 44.1% | 1,021,728 | 18.9% |
| generic-distinct | CheckCall | 360 | 12.8% | 1,558,080 | 28.8% |
| generic-distinct | Substitute | 2,880 | 7.9% | 700,264 | 12.9% |
| generic-distinct | Infer | 360 | 1.4% | 181,440 | 3.4% |
| project | IsCompatible | 3,595 | 38.0% | 15,337,072 | 55.5% |
| project | CheckExpr | 4,610 | 30.0% | 5,696,792 | 20.6% |
| project | Flatten | 171 | 4.1% | 1,618,984 | 5.9% |

`Flatten` counts union flattening cache misses. `Split` partitions a discriminated union. `Conditional`
and `Infer` instrument `EvaluateConditionalType` and `InferTypeArguments`. The switch and equality
examples each visit about 140 partitions, yet splitting accounts for a much smaller share of equality
checks. Inference consumes about 1% of generic call workload time for both repeated and distinct types.

### Reproducing the profile

Use the guide's `$d/base.zip` archive and an empty destination from the repository root in PowerShell 7.

```powershell
$bench = 'benchmarks/checker-optimization'
[IO.Compression.ZipFile]::ExtractToDirectory([IO.Path]::GetFullPath("$d/base.zip"), [IO.Path]::GetFullPath("$d/profile"))
git apply --directory="$d/profile" "$bench/trials/profile.patch"
& "$bench/run.ps1" -CompilerRoots "$d/profile" -OutputDirectory "$d/profile-results" -VerifyOnly
$runner = "$d/profile-results/profile/bin/CheckerOptimization.dll"
$oldTiering, $oldProfile = $env:DOTNET_TieredCompilation, $env:CHECKER_PROFILE
try {
    $env:DOTNET_TieredCompilation = '0'
    foreach ($name in 'union','switch','equality','conditional','generic-repeat','generic-distinct','project') {
        $env:CHECKER_PROFILE = "$d/profile-results/$name.csv"
        dotnet $runner $name "$d/profile-results/$name.json" 3
    }
} finally {
    $env:DOTNET_TieredCompilation = $oldTiering
    $env:CHECKER_PROFILE = $oldProfile
}
```

Each CSV appends eleven rows per check, in the order `scope,calls,elapsedTicks,allocatedBytes` without a
header. For each of the final three blocks, divide each row's ticks and bytes by the corresponding
column total, then take the median per scope. File output happens after the final charge and before
returning to the runner. Ignore the instrumented runner's JSON timings.

## Decisions

The [individual trials](results.csv) compare one patch at a time with the same baseline. These are
medians across 27 warm samples. Negative changes indicate less work per check.

| Trial | Workload | Baseline ms | Trial ms | Time change | Allocated bytes change |
| --- | --- | ---: | ---: | ---: | ---: |
| literals | union | 172.625 | 89.956 | -47.9% | -41.7% |
| substitute | conditional | 6.059 | 4.921 | -18.8% | -18.4% |
| substitute | generic-repeat | 7.710 | 7.768 | 0.7% | -10.5% |
| substitute | generic-distinct | 8.523 | 7.818 | -8.3% | -10.7% |
| flatten | union | 172.625 | 165.509 | -4.1% | -0.1% |
| flatten | equality | 43.208 | 38.144 | -11.7% | -2.3% |
| flatten | conditional | 6.059 | 6.228 | 2.8% | -3.3% |
| switch | switch | 1.894 | 1.683 | -11.1% | -6.6% |

**Keep [literals](trials/literals.patch).** For unions containing at least 16 distinct string literals
on both sides and no other types, a subset test replaces pairwise compatibility checks. The local
ordinal set lasts for one comparison. Mixed unions, smaller inputs and the recursion limit retain the
existing relation. The size guard leaves small controls alone and is a conservative heuristic. Each
round's warm median fell from 165–176 ms to about 90 ms, and the median cold time fell from 318 to 238
ms.

**Keep [substitute](trials/substitute.patch).** Substitution still visits every record field in its
current context. The result can reuse the original immutable field dictionary if every field type is
reference-identical and key comparison is ordinal. A changed field or another comparer causes a copy
with the original substitution path's default key comparison. The enclosing record, signatures and index
types retain their normal substitution behavior. All three conditional rounds improved. Both generic
cases allocated about 582 KB less per check. Repeated calls showed no reliable time change.

**Decline [flatten](trials/flatten.patch).** An explicit loop and preallocated set remove singleton
enumerables while preserving order and type equality. Flattening is already cached on each union. The
large union saved 148 KB out of 155 MB, while the smaller allocation improvements on equality and
conditional checks did not consistently reduce time. Reserving capacity for every input member also
risks retaining excess space on duplicate-heavy unions.

**Decline [switch](trials/switch.patch).** Skipping the unused nonmatching branch for literal switch
cases saved 170 KB per large check and less than 1% on the small control. The time reduction was close
to that seen with unrelated trials on the same workload. The change adds a new mode to a shared
narrowing helper and leaves the per-case scan intact. The narrower allocation benefit does not justify
that complexity here.

**Defer broader caches.** Neither change adds a cache. Caching generic results by argument shape alone
would overlook changing constraints, library options, contextual result types and speculative checks.
The profile found little exclusive work in inference itself. The repeated conditional workload already
benefits from avoiding redundant field copies without reusing branch decisions.

## Combined results

The [paired run](selected.csv) used a single logical processor for both builds. It checks the selected
patches together on the baseline, isolating these changes from the concurrent conformance work. All
trials and the selected pair matched the baseline [semantic snapshot](snapshot.json).

| Workload | Cold ms, baseline → selected | Warm ms, baseline → selected | Warm allocation change |
| --- | ---: | ---: | ---: |
| union | 289.71 → 241.64 | 165.79 → 90.10 | -41.7% |
| conditional | 192.06 → 196.88 | 6.30 → 4.47 | -18.4% |
| generic-repeat | 315.95 → 296.04 | 7.67 → 7.48 | -10.5% |
| generic-distinct | 318.28 → 286.89 | 8.54 → 7.20 | -10.7% |
| project | 632.16 → 624.70 | 22.70 → 21.59 | <0.01% |

Large union and conditional checks improved in every warm round. The individual literals run had slower
medians on conditional and repeated generic calls, where the subset path cannot apply. Allocations there
were unchanged and timings moved in both directions across rounds. Those slowdowns did not recur in the
paired run. Project timings overlap, so these measurements support no general project speedup claim.

Cold checks vary more. The paired conditional cold median rose by 4.82 ms with overlapping ranges. Among
the small controls, the warm equality median rose by 0.012 ms with unchanged allocations. One small
union round rose from 0.099 to 0.161 ms, while the other two rounds were within 0.005 ms of baseline.
Both small workloads fall below the subset threshold and perform no record substitutions. These results
warrant tracking across future runs.
