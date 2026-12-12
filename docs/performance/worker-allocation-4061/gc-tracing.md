# GC pauses in the allocation benchmark

The timed operation starts immediately before the parent calls the stock pool and ends as soon as the combined checksum is available. Each launch warms the same persistent worker for 2,000 jobs, then records 4,000 jobs of the same size. The direct case calls the same kernel in the parent. Every result is checked against the independent arithmetic oracle. The parent stores timestamps in two preallocated arrays and prints them after the pool closes. [Operation driver](operation-timing.ts) · [One row per launch](gc-pauses.csv)

At 20,000 records, each of three merged worker launches recorded 200 blocking generation-2 collections attributed to large allocations. GC pauses overlapped 122 of the 123 operations at or above the three launches’ 99th percentiles. In the verbose trace, exactly one large `System.Double[]` allocation occurred during each of the 4,000 measured worker jobs. The candidate recorded zero large allocation ticks and zero full collections over the same workload. The earlier 1.75 ms process mean remains unattributed. [Original variance report](https://github.com/nickna/SharpTS/issues/4061)

| Case | Merged p99, ms | Candidate p99, ms | Merged GC share | Candidate GC share | Merged full GCs | Candidate full GCs |
|---|---:|---:|---:|---:|---:|---:|
| Worker, 0 records | 0.072 | 0.050 | 0.0% | 2.4% | 0 | 0 |
| Worker, 10,500 records | 0.211 | 0.128 | 1.4% | 0.7% | 0 | 0 |
| Worker, 10,750 records | 1.544 | 0.136 | 24.3% | 0.7% | 108 | 0 |
| Worker, 20,000 records | 1.638–1.655 | 0.193–0.208 | 27.0–27.4% | 0.4–0.5% | 200 | 0 |
| Direct, 20,000 records | 0.584 | 0.108 | 15.7% | 0.2% | 200 | 0 |

Ranges give the three separate 20,000-record worker launches. Other rows use one fresh process per build. Each row uses 4,000 post-warm-up jobs. In the unchanged stock driver, the two merged launches spent 19.33% and 19.77% of whole process wall time in GC suspension. The candidate spent 0.56% and 0.49%.

The stock driver runs its ordinary automatic batching. Its CSV rows report stock timings and the fraction of the **whole process trace** spent suspended, including setup and warm-up. In the fixed-count driver, `gc_share_pct` is the sum of the overlap with each measured job divided by the sum of those job durations. The runtime interval begins when suspension is requested and ends when managed execution restarts. It includes the time needed for threads to reach a safe point. `gen0`, `gen1`, and `gen2_AllocLarge` count collection starts in the corresponding scope. Start timestamps come from the trace header in UTC. Blank trace fields denote an untraced comparison. `work20a` and `work20b` use ordinary GC tracing, `work20detail` adds verbose allocation events and external CPU sampling, and `work20nat` runs the same operation driver with tracing off.

## Reproduce

Build the merged and candidate Release compilers as described in the main report and retain both compiler directories. From the checkout containing this report, compile the same operation driver with each frozen CLI to a separate temporary directory. Run both resulting guests from that checkout's root so their worker paths and source files match. The example uses `$cli` for one frozen compiler. Repeat with the other compiler and a fresh `$dir`.

```powershell
$dir = Join-Path ([IO.Path]::GetTempPath()) ("allocation-gc-" + [guid]::NewGuid())
New-Item -ItemType Directory $dir | Out-Null

$cli = (Resolve-Path 'src/SharpTS/bin/Release/net10.0/SharpTS.dll').Path  # or the frozen merged CLI
dotnet $cli --compile docs/performance/worker-allocation-4061/operation-timing.ts --verify -o "$dir/driver.dll"
if ($LASTEXITCODE) { throw 'Probe compilation failed' }
$probe = $env:PROBE_MODE, $env:PROBE_ITEMS, $env:PROBE_WARM, $env:PROBE_TRIALS
$trace = $env:DOTNET_EnableEventPipe, $env:DOTNET_EventPipeConfig, $env:DOTNET_EventPipeOutputPath
try {
    $env:PROBE_MODE = 'worker'
    $env:PROBE_ITEMS = '20000'
    $env:PROBE_WARM = '2000'
    $env:PROBE_TRIALS = '4000'
    $env:DOTNET_EnableEventPipe = '1'
    $env:DOTNET_EventPipeConfig = 'Microsoft-Windows-DotNETRuntime:0x1:4'
    $env:DOTNET_EventPipeOutputPath = "$dir/run.nettrace"
    dotnet "$dir/driver.dll" > "$dir/jobs.log"
    if ($LASTEXITCODE) { throw 'Probe failed' }
} finally {
    $env:PROBE_MODE, $env:PROBE_ITEMS, $env:PROBE_WARM, $env:PROBE_TRIALS = $probe
    $env:DOTNET_EnableEventPipe, $env:DOTNET_EventPipeConfig, $env:DOTNET_EventPipeOutputPath = $trace
}
```

Repeat with fresh output files for worker sizes 0, 10,500 and 10,750, and `PROBE_MODE=direct` for 20,000. Run the same 20,000-record guest with tracing unset to measure the instrumentation control. The verbose allocation trace uses `Microsoft-Windows-DotNETRuntime:0x1:5,Microsoft-Windows-DotNETRuntimePrivate:0x1:5`, which additionally records sampled allocation types and sizes. Its companion external CPU sampler used 50 ms windows. Windows thread CPU accounting on this host increments in 15.625 ms units, too coarse to attribute descheduling to individual sub-millisecond jobs.

To trace the unchanged stock driver, compile `benchmarks/cross-runtime/scripts/worker-allocation-boundaries.ts` using the stock setup in the main report. Apply the same EventPipe environment to its guest with `SHARPTS_BENCH_CASE=allocation-partitions-workers-1`, `SHARPTS_BENCH_PARAM=20000`, and both `SHARPTS_BENCH_WARMUP_MS` and `SHARPTS_BENCH_SAMPLE_MS` set to 1500. The stock log contains one `BENCH:` line.

For a portable offline check, save the following as `read-pauses.cs` in the temporary directory and run `dotnet run --file "$dir/read-pauses.cs" -- "$dir/run.nettrace" "$dir/jobs.log"` on the trace host. The file-based .NET app uses the TraceEvent reader. EventPipe event timestamps and compiled `process.hrtime()` are both based on the host’s monotonic Stopwatch clock. A standalone forced-GC check on Windows matched all three suspension intervals to their enclosing operation timestamps. The offline reader reports the collection generation, type and trigger reason.

```csharp
#:package Microsoft.Diagnostics.Tracing.TraceEvent@3.1.21
using System.Diagnostics;
using System.Globalization;
using Microsoft.Diagnostics.Tracing;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
using var trace = new EventPipeEventSource(args[0]);
var pauses = new List<(double start, double end)>();
var collections = new List<(double time, string kind)>();
double? suspended = null;
#pragma warning disable CS0618 // Absolute QPC samples align with the guest's process.hrtime().
double Milliseconds(TraceEvent e) => e.TimeStampQPC * 1000.0 / Stopwatch.Frequency;
trace.Clr.GCSuspendEEStart += e => {
    if (e.Reason.ToString().StartsWith("SuspendForGC")) suspended = Milliseconds(e);
};
trace.Clr.GCRestartEEStop += e => {
    if (suspended.HasValue) pauses.Add((suspended.Value, Milliseconds(e)));
    suspended = null;
};
trace.Clr.GCStart += e => collections.Add((Milliseconds(e), $"{e.Depth}/{e.Type}/{e.Reason}"));
trace.Process();
if (trace.EventsLost != 0 || suspended.HasValue) throw new Exception("Incomplete trace");
double pauseMs = pauses.Sum(p => p.end - p.start);
Console.WriteLine($"Whole process: {pauses.Count} pauses, {pauseMs:F3} ms, {100 * pauseMs / trace.SessionDuration.TotalMilliseconds:F2}% of trace");
var jobs = File.ReadLines(args[1]).Where(s => s.StartsWith("op,")).Select(s => s.Split(','))
    .Where(f => int.Parse(f[1]) >= 0).Select(f => (start: double.Parse(f[2]), end: double.Parse(f[3]))).ToArray();
if (jobs.Length > 0) {
    double total = jobs.Sum(j => j.end - j.start);
    double overlap = jobs.Sum(j => pauses.Sum(p => Math.Max(0, Math.Min(j.end, p.end) - Math.Max(j.start, p.start))));
    Console.WriteLine($"Measured operations: {jobs.Length}, mean {total/jobs.Length:F6} ms, GC overlap {overlap:F3} ms ({100*overlap/total:F2}%)");
    collections.RemoveAll(x => x.time < jobs[0].start || x.time > jobs[^1].end);
}
foreach (var g in collections.GroupBy(x => x.kind)) Console.WriteLine($"{g.Key}: {g.Count()}");
```
