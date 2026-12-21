# SharpTS checker experiments for #4209

[Measurements](results.csv) cover the baseline and four independent changes.
The [paired comparison](selected.csv) checks the two selected changes together.
See the [profile](experiments.md#profile) and [decisions](experiments.md#decisions) for the
costs, tradeoffs and changes selected for the checker.

## Run the current checkout

Use the .NET 10 SDK and PowerShell 7.3 or later from the repository root. Close other CPU-intensive
tasks before collecting timings.

```powershell
./benchmarks/checker-optimization/run.ps1
```

This builds the compiler and runner in Release and writes `results.csv`, `snapshot.json`
and per-process JSON samples to `obj/checker-optimization`. Use `-VerifyOnly` for semantic
checks alone. Supply `-CompilerRoots @('path/to/base','path/to/trial')` to compare multiple
compiler source trees with distinct directory names. The first is the reference. A changed
snapshot stops the run before timing and leaves both files for inspection.

## Reproduce the independent trials

The baseline is `ca4af5e35c6d10ab9c47619944f844fa08612a10`. Each trial applies
one patch to that revision, with the runner and SharpPaint sample from this checkout.
Use an unused directory under `obj` to keep the builds separate from the working tree.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$env:DOTNET_PROCESSOR_COUNT = '6'
$d = 'obj/4209-trials'
New-Item -ItemType Directory -Path $d | Out-Null
git archive --format=zip --output="$d/base.zip" ca4af5e35 src eng Directory.Build.props Directory.Packages.props
$variants = 'base', 'flatten', 'switch', 'substitute', 'literals'
$roots = foreach ($variant in $variants) {
    $root = "$d/$variant"
    [IO.Compression.ZipFile]::ExtractToDirectory([IO.Path]::GetFullPath("$d/base.zip"), [IO.Path]::GetFullPath($root))
    if ($variant -ne 'base') {
        git apply --directory=$root "benchmarks/checker-optimization/trials/$variant.patch"
    }
    $root
}
./benchmarks/checker-optimization/run.ps1 -CompilerRoots $roots -OutputDirectory "$d/measurements" -Rounds 3 -Samples 9
```

The recorded run used already-built compiler trees and added `-SkipCompilerBuild`. The build
command for each tree was `dotnet build "$root/src/SharpTS/SharpTS.csproj" -c Release --nologo -p:MinVerVersionOverride=0.0.0-benchmark -p:NuGetAudit=false -v:q`.
The host was an Intel Core i7-14700T running Windows 10.0.29639, x64 .NET 10.0.16 and
PowerShell 7.7.0. The runner uses `DOTNET_TieredCompilation=0` during timing.

### Validate the selected changes together

Apply both patches to one more fresh copy. To reduce scheduling noise on this hybrid CPU,
the paired comparison limited its PowerShell process and child runners to logical processor 2.
Compare the paired rows with each other. Use an available processor on another Windows host
or omit the affinity setup and restoration elsewhere.

```powershell
$root = "$d/selected"
[IO.Compression.ZipFile]::ExtractToDirectory([IO.Path]::GetFullPath("$d/base.zip"), [IO.Path]::GetFullPath($root))
foreach ($variant in 'literals', 'substitute') {
    git apply --directory=$root "benchmarks/checker-optimization/trials/$variant.patch"
}
dotnet build "$root/src/SharpTS/SharpTS.csproj" -c Release --nologo -p:MinVerVersionOverride=0.0.0-benchmark -p:NuGetAudit=false -v:q
$process = [Diagnostics.Process]::GetCurrentProcess()
$mask = $process.ProcessorAffinity
try {
    $process.ProcessorAffinity = [IntPtr]4
    ./benchmarks/checker-optimization/run.ps1 -CompilerRoots @("$d/base","$d/selected") -OutputDirectory "$d/combined" -SkipCompilerBuild -Rounds 3 -Samples 9
} finally {
    $process.ProcessorAffinity = $mask
}
```

## Workloads

| Workload | Main input | Small control |
| --- | --- | --- |
| union | Four rotated 256-string unions with assignments from the first alias | Two 8-string aliases |
| switch | 48 tagged records and a switch with one literal-typed property read per case | 4 records |
| equality | Same union with early-return equality branches | 4 records |
| conditional | 180 applications of a distributive conditional with `infer` over a three-way union | 4 applications |
| generic-repeat | 180 calls with one input shape, an inferred type parameter and nested return records | 4 calls |
| generic-distinct | Same declarations and calls, each using a different input shape | 4 calls |
| project | Three [SharpPaint](../../samples/SharpPaint) modules rooted at `document.tests.ts` | — |

All timed graphs use in-memory resolution, disabled declaration libraries and LF-normalized
sources. The CSV includes each input's UTF-16 character count. The project measures application
code without default declaration processing. The separate verification includes explicit libraries.

## Reading the numbers

Each process prepares its graphs before timing. The interval covers construction of a fresh
`TypeChecker` and `CheckModules` on a fresh parsed graph. It excludes loading, lexing, parsing,
resolution, explicit full GC, diagnostics inspection and snapshot generation. No IL is emitted
and no TypeScript runs. A nonempty diagnostic list fails any timed workload.

Each of three rounds starts one process per workload per compiler, rotating which compiler
goes first. **Cold** is the first check, including remaining JIT costs after graph preparation.
**Warm** follows four untimed batches and measures nine batches in that process. Warm checks
use separate checker instances and graphs, so their speedup reflects a warmed runtime.
Small controls batch 16 independent warm checks per sample, all others use one. Full GC runs
before each sample. Times use `Stopwatch` and bytes use `GC.GetAllocatedBytesForCurrentThread`
on the synchronous checker thread, divided by batch size. Bytes measure allocations during
checking and exclude other threads and retained-heap estimates.

`ColdMs`, `ColdBytes`, `WarmMs` and `WarmBytes` are medians of 3 cold and 27 warm observations
per row. The min and max columns show timing spread and `RoundMediansMs` gives the warm
median in each process, in order. Compare changes across rounds, with particular care around
sub-millisecond controls and JIT-sensitive cold checks.

## Correctness checks

Outside timing, every workload compares ordinary checking with editor-enabled checking.
The runner records diagnostics with positions, codes and messages, expression type
presentations with source spans, and editor declarations, hovers, call candidates, selected
signatures, result types and receiver members. It hashes observable presentations, excluding
internal identities. These checks cover rendered types up to the renderer's bounds and include
availability and truncation flags.

A reused strict checker is also compared with a fresh checker at each of ten steps. The probes
change a generic constraint, edit its argument, undo the edit, assign positive, case-mismatched
and mixed string/number unions, then revisit `Iterator.zip` with `es2026`, `esnext` and
`es2026`. Expected failures exercise TS2345, TS2322 and TS2339. The baseline, four individual
trials and selected pair produced the same [snapshot](snapshot.json) for all 23 inputs.
