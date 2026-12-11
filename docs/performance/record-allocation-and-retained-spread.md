# Compiled record allocation and retained object spread

Reusing the compact record in the guarded numeric loop lowered the 20,000-record dynamic-bound median from **15.99 to 2.85 ms** in the direct call and from **13.08 to 4.80 ms** through one worker. A separate change to ordinary dictionary writes lowered retained spread at 100,000 records from **95.84 to 92.55 ms**. [Allocation issue #4033](https://github.com/nickna/SharpTS/issues/4033) · [Retained spread issue #3938](https://github.com/nickna/SharpTS/issues/3938)

## Bounds and carrier controls

Each cell contains the three launch means in milliseconds. All 48 processes checked **800,178,000**. Direct message bounds came from a JSON object decoded before timing. Both worker variants sent the same jobs to a single ready worker and awaited its replies. The literal worker substituted constants at the kernel call inside the handler. Each process used the stock 100 ms warmup and 300 ms sampling target. Runs were serial, engine order rotated each round, and round two reversed case order. [Kernel](../../benchmarks/cross-runtime/scripts/workers/allocation-kernel.ts) · [Pool](../../benchmarks/cross-runtime/scripts/lib/worker-pool.ts) · [Earlier bounds investigation](guarded-numeric-worker-bounds-4032.md)

| Site and bounds | Main | Carrier only | Experimental append + carrier | Node |
|---|---|---|---|---|
| Direct, literal | 3.20970 / 3.11742 / 2.88616 | 2.77879 / 2.86403 / 2.78046 | 2.80824 / 2.85817 / 3.66759 | 0.53021 / 0.52942 / 0.52711 |
| Direct, message | 15.39782 / 15.98616 / 18.61301 | 3.57371 / 2.78363 / 2.84740 | 3.02789 / 3.23270 / 2.86806 | 0.61783 / 0.52919 / 0.52084 |
| Worker, literal | 5.06142 / 4.81319 / 4.94619 | 4.47870 / 5.51526 / 4.80418 | 4.24888 / 4.55212 / 4.84161 | 0.41616 / 0.41605 / 0.54934 |
| Worker, message | 13.00654 / 13.07507 / 14.74199 | 4.80053 / 4.71540 / 5.15598 | 5.37130 / 4.48989 / 5.20287 | 0.46174 / 0.49555 / 0.50705 |

The direct carrier-only message median was 5.38× Node and the worker message median was 9.69× Node. The literal kernel produced the same 1,540 bytes of IL on main and carrier-only, yet their launch times differed. The append experiment showed no consistent incremental gain and was removed. Its column measures a development build that also contained concurrent changes. Only the main/carrier-only pair isolates the carrier change.

Main's message-bound numeric companion constructed a dictionary at decimal IL offset 191, with six boxing sites across 1,590 bytes of IL. Carrier-only emitted a `double[4]` at 268, `$Array(double[])` at 319 and `$CompactObjectRecord3(double,double,string,object)` at 324. This matched the literal kernel, including four boxing sites in the full body. The public entry for nonnumeric arguments retained its dictionary at 138.

## Allocation decomposition

The direct literal kernel allocated **4,320,088 bytes per 20,000-record job** using the current-thread allocation counter. Constructor probes used the generated types from that guest. Each probe warmed up for 200 calls, then stored 20,000 results in a static field so the objects escaped. The whole-kernel measurement used five checked calls following one warmup. The probe ran inside PowerShell 7.7.0 on .NET 11.0.0. A separate stock .NET 10 process-wide diagnostic on main measured 4,320,372 bytes/job across 20 warmed direct jobs. [Process-wide diagnostic](../../benchmarks/cross-runtime/diagnostics/allocation-gc/README.md)

| Component | Bytes/record | Bytes per 20,000 |
|---|---:|---:|
| Four-element double buffer | 56 | 1,120,000 |
| JavaScript array wrapping the buffer | 64 | 1,280,000 |
| Compact record | 48 | 960,000 |
| Complete label string | 40 | 800,000 |
| Numeric suffix alone, already included in label measurement | 0 | 0 |

The measured objects account for 4,160,000 bytes. Twenty thousand eight-byte references in the outer list account for another 160,000 bytes. The nested buffer and wrapper together account for 55.6% of the total. The per-component allocation counts do not attribute elapsed time or estimate V8 heap size.

## Retained spread controls

The write-only build changes the emitted strict dictionary writer after prototype, frozen, sealed and extensibility handling. It consults the descriptor once on the ordinary-entry path. The accessor and read-only paths keep their observable behavior. The retained workload keeps the result dictionaries alive and mutates them through a separate consumer. Each launch used a 1,000 ms warmup and 600 ms sampling target. The stock harness checks `n × (n + 3)`, or 100,030,000 and 10,000,300,000, before and after sampling. [Driver](../../benchmarks/cross-runtime/scripts/object-spread.ts) · [Earlier phase and allocation measurements](followup-classes-3911.md)

| Case | n | Main, ms | Write only, ms | Node, ms | Paired write/main ratios |
|---|---:|---|---|---|---|
| Retained | 10,000 | 4.77293 / 4.14357 / 4.58944 | 4.59103 / 4.14099 / 4.00586 | 0.17312 / 0.13728 / 0.13775 | 0.962 / 0.999 / 0.873 |
| Retained | 100,000 | 95.83954 / 86.43984 / 96.80505 | 92.55328 / 82.30091 / 96.41601 | 4.21234 / 4.61703 / 4.20222 | 0.966 / 0.952 / 0.996 |
| Escaping, immediately consumed | 100,000 | 0.59511 / 0.58048 / 0.57650 | 0.62025 / 0.58031 / 0.57973 | 1.12927 / 1.09698 / 1.09901 | 1.042 / 1.000 / 1.006 |

The median within-round improvement at 100,000 retained records was 3.4%, with an observed range of 0.4–4.8%. The write-only median remained 22.0× Node. Per-record dictionaries, four boxed initial fields, and dynamic reads and additions in the consumer remain. The ranges describe three process pairs on this host.

## Reproduce the launches

The host was Windows x64 (build 29639) on an Intel Core i7-14700T, .NET SDK 10.0.404 with .NET 10.0.15 installed, and Node v22.23.2. The measured compiler SHA-256 prefixes were `0ab0b80fdd95` (main), `8a0d465e1631` (carrier-only), `b889cdc5b8a3` (development build) and `fd9d00173342` (write-only). The Node executable SHA-256 was `0d0f5e39f9f3d9587bc19f73eab3c2c9c4903fd02d6dbf9c853dd81b3d95fad4`.

Run these PowerShell 7 blocks in the same session from a checkout containing this PR's commits, with startup hooks, JIT diagnostics and unrelated benchmark overrides cleared. The source snapshots isolate each retained change on the measured main. The append variant reconstructs the experimental kernel change on the same base. Build metadata can differ between archived sources and a Git checkout.

<details>
<summary>Build the source variants and launch the four allocation controls and three spread cases</summary>

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$out = (New-Item -ItemType Directory -Force artifacts/record-spread-replay).FullName
$base = '22220ab72fa737c2f0e32c1b144312ade43c8642'
$carrier = '2e32265abea9351163d1278540d9f7f3e0610b39'
$append = 'f1baebd3a1aab3aaf88850b948c127df5b53b0ca'
$write = '8fcb9c2487d9d8b914578c9ae15ece6823ee246b'
$files = @('GuardedNumericLoopBounds.cs','ILEmitter.Properties.Literals.cs','JsonSerializationShape.cs')
$push = @('LocalRecordArrayAnalyzer.cs','RuntimeFeatureSet.cs','ILEmitter.Calls.MethodDispatch.cs')
$node = (Get-Command node).Source
if ((Get-FileHash $node).Hash -ne '0d0f5e39f9f3d9587bc19f73eab3c2c9c4903fd02d6dbf9c853dd81b3d95fad4') { throw 'Select pinned Node' }
git archive --format=zip "--output=$out/base.zip" $base
foreach ($variant in 'main','carrier','append','write') {
    $snapshot = "$out/source-$variant"
    Expand-Archive "$out/base.zip" $snapshot -Force
    $replacements = @{}
    if ($variant -in 'carrier','append') { $replacements[$carrier] = $files }
    if ($variant -eq 'append') { $replacements[$append] = $push }
    if ($variant -eq 'write') { $replacements[$write] = @('RuntimeEmitter.Objects.SetProperty.cs') }
    foreach ($revision in $replacements.Keys) {
        $paths = @($replacements[$revision] | ForEach-Object { "src/SharpTS/Compilation/$_" })
        git archive --format=zip "--output=$out/delta.zip" $revision -- $paths
        Expand-Archive "$out/delta.zip" $snapshot -Force
    }
    dotnet build "$snapshot/src/SharpTS/SharpTS.csproj" -c Release -o "$out/bin-$variant" -p:NuGetAudit=false --nologo
}
$stock = "$out/source-main/benchmarks/cross-runtime/scripts"
$cases = 'allocation-direct-literal','allocation-direct-message','allocation-worker-literal','allocation-worker-message'
foreach ($case in $cases) {
    $d = (New-Item -ItemType Directory -Force "$out/source/$case").FullName
    Copy-Item "$stock/lib/bench.ts","$stock/lib/worker-pool.ts" $d
    Copy-Item "$stock/workers/allocation-kernel.ts" "$d/kernel.ts"
    $bounds = if ($case.EndsWith('literal')) { '0, 20000' } else { 'message.start, message.end' }
    if ($case.Contains('-direct-')) {
        @"
import { bench } from "./bench.ts";
import { allocationChecksum } from "./kernel.ts";
const message: any = JSON.parse('{"kind":"run","start":0,"end":20000}');
function run(): number { return allocationChecksum($bounds); }
bench("$case", 20000, run, 800178000);
console.log("CHECKSUM:" + run());
"@ | Set-Content "$d/main.ts"
    } else {
        (Get-Content -Raw "$stock/workers/allocation-worker.ts").Replace('./allocation-kernel.ts','./kernel.ts').Replace('message.start, message.end',$bounds) | Set-Content "$d/worker.ts"
        @"
import { benchAsync } from "./bench.ts";
import { createWorkerPool } from "./worker-pool.ts";
const moduleMeta: any = import.meta;
const pool: any = createWorkerPool(1, moduleMeta.dirname + "/worker.ts");
pool.ready.then(() => benchAsync("$case", 20000, () => pool.run(20000), 800178000))
    .then(() => pool.run(20000)).then((value: number) => {
        console.log("CHECKSUM:" + value); return pool.close();
    }).catch((error: any) => { console.error(error); process.exitCode = 1; return pool.close(); });
"@ | Set-Content "$d/main.ts"
    }
}
foreach ($v in 'main','carrier','append','write') {
    $drivers = if ($v -eq 'write') { @('spread') } elseif ($v -eq 'main') { $cases + 'spread' } else { $cases }
    foreach ($c in $drivers) {
        $d = (New-Item -ItemType Directory -Force "$out/apps/$v/$c").FullName
        $source = if ($c -eq 'spread') { "$stock/object-spread.ts" } else { "$out/source/$c/main.ts" }
        dotnet "$out/bin-$v/SharpTS.dll" --compile $source --verify -o "$d/guest.dll"
    }
}
```

Each launch runs in a fresh process. The harness reports its mean milliseconds as field four of each `BENCH` line.

```powershell
function Run-Rounds($engines, $rows, $warm, $sample) {
    $env:SHARPTS_BENCH_WARMUP_MS = "$warm"
    $env:SHARPTS_BENCH_SAMPLE_MS = "$sample"
    foreach ($round in 0..2) {
        $order = if ($round -eq 1) { @($rows[($rows.Count-1)..0]) } else { $rows }
        foreach ($row in $order) {
            $case, $n, $app = $row.Split(',')
            $env:SHARPTS_BENCH_CASE = $case
            $env:SHARPTS_BENCH_PARAM = $n
            for ($i=0; $i -lt $engines.Count; $i++) {
                $v = $engines[($i+$round) % $engines.Count]
                $log = "$out/$case-$n-$v-$round.log"
                if ($v -eq 'node') {
                    $ts = if ($app -eq 'spread') { "$stock/object-spread.ts" } else { "$out/source/$app/main.ts" }
                    & $node --experimental-strip-types --no-warnings $ts | Tee-Object $log
                } else {
                    dotnet "$out/apps/$v/$app/guest.dll" | Tee-Object $log
                }
                if ($LASTEXITCODE -ne 0) { throw "Failed $case / $v" }
                if ($app -ne 'spread' -and !(Select-String '^CHECKSUM:800178000$' $log -Quiet)) { throw 'Allocation checksum mismatch' }
            }
        }
    }
}
Run-Rounds @('main','carrier','append','node') @($cases | ForEach-Object { "$_,20000,$_" }) 100 300
Run-Rounds @('main','write','node') @('object-spread-retained,10000,spread','object-spread-retained,100000,spread','object-spread-escape,100000,spread') 1000 600
```

</details>

<details>
<summary>Measure the generated constructors and the whole allocation kernel</summary>

Run this in PowerShell 7.7 after compiling the carrier-only direct literal guest above. The constructor delegates avoid per-call reflection and argument-array allocations.

```powershell
Add-Type @'
using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

public static class AllocationParts {
    static object sink;
    static T Constructor<T>(ConstructorInfo ctor) where T : Delegate {
        var parameters = ctor.GetParameters().Select(p => p.ParameterType).ToArray();
        var method = new DynamicMethod("New", typeof(object), parameters, typeof(AllocationParts), true);
        var il = method.GetILGenerator();
        for (int i = 0; i < parameters.Length; i++) il.Emit(OpCodes.Ldarg, i);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<T>();
    }
    static void Measure(string name, Action<int> job) {
        for (int i = 0; i < 200; i++) job(i);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20000; i++) job(i);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"{name} {bytes / 20000.0:F2} bytes/item");
    }
    public static void Run(string path) {
        var asm = Assembly.LoadFile(path);
        var kernel = asm.GetType("$Program").GetMethod("$M_kernel_allocationChecksum").CreateDelegate<Func<double,double,double>>();
        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var array = Constructor<Func<double[],object>>(asm.GetType("$Array").GetConstructor(flags,null,new[]{typeof(double[])},null));
        var signature = new[]{typeof(double),typeof(double),typeof(string),typeof(object)};
        var ctor = asm.GetTypes().Where(t => t.Name.StartsWith("$CompactObjectRecord"))
            .SelectMany(t => t.GetConstructors(flags)).Single(c => c.GetParameters().Select(p => p.ParameterType).SequenceEqual(signature));
        var record = Constructor<Func<double,double,string,object,object>>(ctor);
        var format = asm.GetType("$Runtime").GetMethod("FormatNumber").CreateDelegate<Func<double,string>>();
        var buffer = new double[4];
        Measure("buffer", i => sink = new double[4]);
        Measure("wrapper", i => sink = array(buffer));
        Measure("record", i => sink = record(i, i+1, "label", buffer));
        Measure("suffix", i => sink = format(i%100));
        Measure("label", i => sink = string.Concat("item-",format(i%100)));
        if (kernel(0,20000) != 800178000d) throw new Exception("warmup");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 5; i++) if (kernel(0,20000) != 800178000d) throw new Exception("checksum");
        long total = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"{total / 5.0:F2} bytes/job");
    }
}
'@
[AllocationParts]::Run((Resolve-Path "$out/apps/carrier/allocation-direct-literal/guest.dll").Path)
```

</details>
