# Compiled class fields, method loops and retained object spread

At 100,000 iterations, the median direct class-field workload fell from 4.797 to 0.0481 ms. The inherited, overridden and `super` calls fell from 0.163–0.168 to 0.0548–0.0560 ms. Retaining 100,000 separate spread results fell from 3,520 to 99.15 ms and from 2.31 GB to 56.5 MB of allocated memory. Node’s median for the same retained workload was 4.12 ms. [Class-method regression #3899](https://github.com/nickna/SharpTS/issues/3899) · [Direct-field regression #3936](https://github.com/nickna/SharpTS/issues/3936) · [Retained spread #3938](https://github.com/nickna/SharpTS/issues/3938)

## What ran

The parent was `d91391d46398c7a35636696cce14624670d5f4c5`. The archived Release compiler from `0333486bf` has identical production sources. Both versions in a comparison compiled the same TypeScript files and imported benchmark harness. Windows x64 ran .NET SDK 10.0.404, runtime 10.0.15, and Node 22.23.2. Each driver used the default 100 ms warm-up and 300 ms sampling target, with validation of each result before and after sampling. The tables use the median of three fresh process means, in milliseconds per workload invocation. Within each driver, the three rounds ran parent/Node/candidate, candidate/Node/parent and parent/Node/candidate. [Class driver](https://github.com/nickna/SharpTS/blob/d91391d46398c7a35636696cce14624670d5f4c5/benchmarks/cross-runtime/scripts/classes.ts) · [Spread driver](https://github.com/nickna/SharpTS/blob/d91391d46398c7a35636696cce14624670d5f4c5/benchmarks/cross-runtime/scripts/object-spread.ts) · [Harness](https://github.com/nickna/SharpTS/blob/d91391d46398c7a35636696cce14624670d5f4c5/benchmarks/cross-runtime/scripts/lib/bench.ts)

| Measurement | Measured candidate | Corresponding integrated change | Processes | Validated case/size/engine/launch means |
|---|---|---|---:|---:|
| Field lowering and spread, both full drivers | `f6d16c5bc` | `8bc9b9089`, `4d48dc47a`, `3e3fc31da` | 18 | 297 |
| Whole-lifetime method lowering, full class driver repeated | `abe0d53b9` | `67bf3c3ce` | 9 | 189 |

## Class loops and construction control

The direct-field workload uses a private exact receiver whose updates can stay in native storage. The initial method change shortened a guarded numeric method core from 50 to 29 IL bytes, with 100,000-call medians still near 0.16 ms. The subsequent method change keeps the normal constructor, reads the private fields once and performs the summarized arithmetic in native double locals throughout the loop. The inherited, override and `super` cases exercise the actual source-class method chain. The class-construction workload constructs one instance per iteration and stayed near 0.039 ms.

| Workload | n | Parent ms | Candidate ms | Node ms | Parent / candidate | Candidate / Node |
|---|---:|---:|---:|---:|---:|---:|
| class-field-reuse | 100,000 | 4.79687 | 0.0481397 | 0.0544241 | 99.64× | 0.88× |
| class-method-reuse | 100,000 | 0.164638 | 0.0501044 | 0.0630831 | 3.29× | 0.79× |
| class-method-inheritance-base | 100,000 | 0.165281 | 0.0559386 | 0.0556412 | 2.95× | 1.01× |
| class-method-inherited | 100,000 | 0.167578 | 0.0559764 | 0.115132 | 2.99× | 0.49× |
| class-method-override | 100,000 | 0.167252 | 0.0547536 | 0.113686 | 3.05× | 0.48× |
| class-method-super | 100,000 | 0.163346 | 0.0556146 | 0.114382 | 2.94× | 0.49× |
| class-construction | 100,000 | 0.0394229 | 0.0391496 | 0.0394602 | 1.01× | 0.99× |

At 1,000 iterations, the fixed cost of the class setup still matters. For example, the inheritance-base median was 0.01094 ms against Node’s 0.000439 ms. The same two medians were 0.05594 ms and 0.05564 ms at 100,000 iterations.

<details>
<summary>Smaller class workloads and the three launch means at 100,000</summary>

| Workload | n | Parent ms | Candidate ms | Node ms | Parent / candidate | Candidate / Node |
|---|---:|---:|---:|---:|---:|---:|
| class-field-reuse | 1,000 | 0.0783949 | 0.0011491 | 0.000457 | 68.22× | 2.51× |
| class-field-reuse | 10,000 | 0.406101 | 0.0046811 | 0.006109 | 86.75× | 0.77× |
| class-method-reuse | 1,000 | 0.0025422 | 0.0006005 | 0.0004359 | 4.23× | 1.38× |
| class-method-reuse | 10,000 | 0.0165186 | 0.0048162 | 0.0059624 | 3.43× | 0.81× |
| class-method-inheritance-base | 1,000 | 0.0215835 | 0.010942 | 0.0004386 | 1.97× | 24.95× |
| class-method-inheritance-base | 10,000 | 0.0202686 | 0.009813 | 0.0059369 | 2.07× | 1.65× |
| class-method-inherited | 1,000 | 0.0255874 | 0.0108027 | 0.0010351 | 2.37× | 10.44× |
| class-method-inherited | 10,000 | 0.0201746 | 0.010441 | 0.01083 | 1.93× | 0.96× |
| class-method-override | 1,000 | 0.009514 | 0.0079769 | 0.0010356 | 1.19× | 7.70× |
| class-method-override | 10,000 | 0.0203085 | 0.0107554 | 0.0108487 | 1.89× | 0.99× |
| class-method-super | 1,000 | 0.0071759 | 0.005701 | 0.001027 | 1.26× | 5.55× |
| class-method-super | 10,000 | 0.0205915 | 0.0109915 | 0.0108235 | 1.87× | 1.02× |
| class-construction | 1,000 | 0.0006798 | 0.0007039 | 0.0004005 | 0.97× | 1.76× |
| class-construction | 10,000 | 0.0039717 | 0.003964 | 0.0049656 | 1.00× | 0.80× |

| Workload at 100,000 | Parent launch means (ms) | Candidate launch means (ms) | Node launch means (ms) |
|---|---:|---:|---:|
| class-field-reuse | 4.79687 / 4.57361 / 5.03299 | 0.0481397 / 0.0484343 / 0.0472004 | 0.0544241 / 0.0562053 / 0.0538224 |
| class-method-reuse | 0.164987 / 0.164638 / 0.163708 | 0.0483872 / 0.0521112 / 0.0501044 | 0.0596181 / 0.0743184 / 0.0630831 |
| class-method-inheritance-base | 0.165281 / 0.169585 / 0.164164 | 0.0559386 / 0.0580274 / 0.0551177 | 0.0556412 / 0.0770185 / 0.0534066 |
| class-method-inherited | 0.167578 / 0.162391 / 0.169386 | 0.0548412 / 0.0591863 / 0.0559764 | 0.114332 / 0.115635 / 0.115132 |
| class-method-override | 0.167252 / 0.168889 / 0.16045 | 0.054739 / 0.0547536 / 0.0551871 | 0.113665 / 0.113686 / 0.113818 |
| class-method-super | 0.176705 / 0.162558 / 0.163346 | 0.0566845 / 0.0556146 / 0.0554404 | 0.111824 / 0.11549 / 0.114382 |
| class-construction | 0.0475109 / 0.0392988 / 0.0394229 | 0.0392839 / 0.0390198 / 0.0391496 | 0.0407795 / 0.0394602 / 0.0394195 |

</details>

One current-thread allocation measurement per emitted function followed ten warm-ups at 100 iterations. Each measured call included the reflection boundary and validated its return value. The method caller grows by 14 IL bytes to initialize and use the per-field locals. Its hot loop has no calls or boxing.

| Emitted workload | Parent bytes at 100,000 | Candidate bytes at 100,000 | Parent / candidate caller IL bytes |
|---|---:|---:|---:|
| Direct field | 14,400,072 | 24 | 492 / 149 |
| Method reuse | 72 | 72 | 138 / 152 |
| Inheritance base | 7,152 | 7,152 | 138 / 152 |
| Inherited, override, super (each) | 6,416 | 6,416 | 138 / 152 |
| Construction | 24 | 24 | 111 / 111 |

The lifetime proof identifies the exact source class and checks all references to the receiver’s lexical binding in one pass over the complete token map. An escape through an alias, capture or default expression, an unknown method use or a source that mutates the class prototype keeps ordinary observable storage. The correctness tests cover raw constructor arguments, shadowed loop bindings, class static blocks, overridden accessors and mutating callers. A numeric annotation alone had allowed an unchecked string to become `NaN` during scalar replacement. The regression now preserves the string, including calls through a replaced source binding. [Raw constructor values #3957](https://github.com/nickna/SharpTS/issues/3957)

In the original comparison, 100,000 inherited calls rose from 0.0480 to 5.641 ms, override from 0.0484 to 5.830 ms and `super` from 0.0481 to 5.699 ms. The earlier PR had already brought all three down to about 0.16 ms. This follow-up’s 0.0548–0.0560 ms is about 13–17% above the original fast observations. The August median of 0.057 ms for direct-field reuse compares with 0.0481 ms here. These historical observations come from separate runs. [Original method comparison](https://github.com/nickna/SharpTS/issues/3899) · [Historical direct-field launches](https://github.com/nickna/SharpTS/issues/3936)

## Retained spread and escape controls

The retained workload saves all results in an array, then passes each saved result to a mutating consumer. For exact promoted spread sources and a fresh ordinary dictionary target, the emitter writes own data slots directly. The result objects remain independent and mutable. Unknown spread sources still take the general descriptor route. Computed keys, prototype setters and accessor definitions retain their existing literal handling.

| Workload | n | Parent ms | Candidate ms | Node ms | Parent / candidate | Candidate / Node |
|---|---:|---:|---:|---:|---:|---:|
| object-spread-one | 10,000 | 0.0098772 | 0.010236 | 0.109953 | 0.96× | 0.09× |
| object-spread-one | 100,000 | 0.0783415 | 0.0791265 | 0.890025 | 0.99× | 0.09× |
| object-spread-overwrite | 10,000 | 0.0169709 | 0.0176148 | 0.389232 | 0.96× | 0.05× |
| object-spread-overwrite | 100,000 | 0.157839 | 0.158195 | 3.3734 | 1.00× | 0.05× |
| object-spread-escape | 10,000 | 0.139667 | 0.141199 | 0.0941475 | 0.99× | 1.50× |
| object-spread-escape | 100,000 | 1.67789 | 1.38817 | 1.06012 | 1.21× | 1.31× |
| object-direct-escape | 10,000 | 0.142945 | 0.145275 | 0.0086545 | 0.98× | 16.79× |
| object-direct-escape | 100,000 | 1.64621 | 1.44785 | 0.179163 | 1.14× | 8.08× |
| object-spread-inline | 10,000 | 0.0067633 | 0.0069637 | 0.0913843 | 0.97× | 0.08× |
| object-spread-inline | 100,000 | 0.0549481 | 0.0553288 | 0.929034 | 0.99× | 0.06× |
| object-spread-retained | 10,000 | 147.236 | 5.13352 | 0.144716 | 28.68× | 35.47× |
| object-spread-retained | 100,000 | 3519.9 | 99.1502 | 4.11621 | 35.50× | 24.09× |

The escaping spread and direct-literal controls each allocate 4,800,024 bytes at 100,000 in both builds. They share the same mutating consumer. One-source, overwrite and inline cases stayed within about 1% of the parent median at 100,000. The escaping-case launch ranges show why their smaller timing changes deserve less weight than the retained improvement.

| Workload at 100,000 | Parent launch means (ms) | Candidate launch means (ms) | Node launch means (ms) |
|---|---:|---:|---:|
| object-spread-escape | 1.7948 / 1.45106 / 1.67789 | 1.38817 / 1.40065 / 1.33198 | 1.07783 / 1.06012 / 1.02797 |
| object-direct-escape | 1.96007 / 1.43873 / 1.64621 | 1.57547 / 1.40521 / 1.44785 | 0.179163 / 0.157356 / 0.18299 |
| object-spread-retained | 3010.02 / 4079.05 / 3519.9 | 99.1502 / 88.2943 / 101.429 | 4.1468 / 4.11621 / 3.89244 |

The 100,000-result parent exceeded the harness’s hard sample-time cap with one invocation in each launch. The three independent parent observations span 3.01–4.08 seconds. The earlier August retained launches were 195, 218 and 203 ms. The later main ran 3,929, 2,956 and 3,868 ms, and the previous candidate ran 3,118, 3,413 and 3,893 ms. This follow-up is faster than August’s 203 ms median, with a remaining 24.09× gap to the adjacent Node control. [Historical retained launches](https://github.com/nickna/SharpTS/issues/3938)

| Original driver | n | Parent allocated bytes | Candidate allocated bytes | Parent / candidate caller IL bytes |
|---|---:|---:|---:|---:|
| Retained | 10,000 | 231,551,048 | 5,703,216 | 1,048 / 752 |
| Retained | 100,000 | 2,312,320,600 | 56,500,520 | 1,048 / 752 |
| Escaping spread | 100,000 | 4,800,024 | 4,800,024 | 376 / 376 |
| Direct escape | 100,000 | 4,800,024 | 4,800,024 | 307 / 307 |

### Where the retained time and memory went

A diagnostic copy split the original allocation/push loop and the consumption loop into two functions. Both ran once at 100 records before measurement. Each measured process forced a full collection, built the array, forced another full collection with the records still reachable, then consumed the records. Live bytes are the change in managed heap size between the two collections. Current-thread allocation deltas and elapsed times cover each phase independently. Each result matched `n × (n + 3)`.

| n | Build | Construction bytes | Live bytes | Consumption bytes | Construction ms | Full GC ms | Consumption ms |
|---:|---|---:|---:|---:|---:|---:|---:|
| 10,000 | Parent | 230,566,248 | 12,310,712 | 962,576 | 251.8372 | 13.9377 | 9.6308 |
| 10,000 | Candidate | 4,744,912 | 4,372,080 | 962,576 | 11.9676 | 8.9286 | 8.6142 |
| 100,000 | Parent | 2,302,876,752 | 101,959,200 | 9,602,576 | 2,650.0299 | 102.4471 | 25.7342 |
| 100,000 | Candidate | 46,901,400 | 43,449,584 | 9,602,576 | 69.2943 | 27.3075 | 86.4634 |

The four generic property-definition calls disappear from the emitted retained workload. Construction allocation fell by 98.0% and the live heap difference fell by 57.4% at 100,000 records. Consumption still allocated 9.60 MB and took longer in that single diagnostic observation. The extra function boundary and explicit collections change the optimization and GC context, so the phase times cannot be added to reconstruct the original workload median.

## Reproduce the comparisons

Use PowerShell 7 with .NET SDK 10 and Node 22.23.2. From a checkout of the PR, create two worktrees and compile both drivers from the parent source. The integrated commits in the table above contain the same class/spread changes as the two measured candidates. The commands below select the class and spread revisions separately. Output files stay under `artifacts/class-spread-replay`. The timings above were taken with other build and benchmark activity paused.

```powershell
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Get-Location).Path
$out = Join-Path $root 'artifacts/class-spread-replay'
New-Item -ItemType Directory -Force $out | Out-Null
$parent = Join-Path $out 'parent-src'
$candidate = Join-Path $out 'candidate-src'
git worktree add --detach $parent d91391d46398c7a35636696cce14624670d5f4c5
git worktree add --detach $candidate 3e3fc31da
$driver = Join-Path $parent 'benchmarks/cross-runtime/scripts'
$cli = 'src/SharpTS/bin/Release/net10.0/SharpTS.dll'
function Build-Compiler($tree) {
    dotnet build (Join-Path $tree 'src/SharpTS/SharpTS.csproj') -c Release
}
function Emit-Driver($tree, $file, $target) {
    dotnet (Join-Path $tree $cli) --no-tsconfig --compile $file -o $target --verify
}
Build-Compiler $parent
Build-Compiler $candidate
foreach ($family in 'classes','object-spread') {
    Emit-Driver $parent "$driver/$family.ts" "$out/base-$family.dll"
    Emit-Driver $candidate "$driver/$family.ts" "$out/spread-candidate-$family.dll"
}
git -C $candidate switch --detach 67bf3c3ce
Build-Compiler $candidate
Emit-Driver $candidate "$driver/classes.ts" "$out/loop-candidate-classes.dll"

Get-ChildItem Env:SHARPTS_BENCH_* | ForEach-Object { Remove-Item -LiteralPath ("Env:" + $_.Name) }
function Run-Pairs($family, $revision, $expectedCount) {
    foreach ($round in 1..3) {
        $order = if ($round -eq 2) { $revision,'node','base' } else { 'base','node',$revision }
        foreach ($engine in $order) {
            $log = "$out/$revision-$family-$round-$engine.txt"
            if ($engine -eq 'node') {
                node --experimental-strip-types --no-warnings "$driver/$family.ts" *> $log
            } else {
                dotnet "$out/$engine-$family.dll" *> $log
            }
            if (@(Select-String '^BENCH:' $log).Count -ne $expectedCount) { throw "Incomplete $log" }
        }
    }
}
Run-Pairs 'classes' 'spread-candidate' 21
Run-Pairs 'object-spread' 'spread-candidate' 12
Run-Pairs 'classes' 'loop-candidate' 21
```

Each `BENCH` line contains the case, size and mean milliseconds in its second, third and fourth colon-separated fields. Take the median of the three means for the same case, size and engine. The original driver’s expected sums at 100,000 are 5,000,050,000 for reused class instances, 4,999,950,000 for class construction and 10,000,300,000 for retained spread.

<details>
<summary>Reproduce the allocation, emitted IL size and retained-phase measurements</summary>

Use the same PowerShell session and compiled files. Generate an adjacent diagnostic copy so that its relative harness import resolves unchanged. The two substitutions wrap the existing loops in the measured functions.

```powershell
$source = [IO.File]::ReadAllText("$driver/object-spread.ts")
$start = $source.IndexOf('function spreadRetainedResults(')
$end = $source.IndexOf('const sizes:', $start)
$region = $source.Substring($start, $end - $start)
$region = $region.Replace(
    'function spreadRetainedResults(n: number): number {',
    @'
function spreadRetainedResults(n: number): number { return consumeRetained(constructRetained(n), n); }
function constructRetained(n: number): any[] {
'@)
$region = $region.Replace(
    '    let total: number = 0;',
    @'
    return retained;
}
function consumeRetained(retained: any[], n: number): number {
    let total: number = 0;
'@)
$phaseSource = "$driver/replay-retained-phases.ts"
[IO.File]::WriteAllText($phaseSource, $source.Substring(0, $start) + $region + $source.Substring($end))
git -C $candidate switch --detach 3e3fc31da
Build-Compiler $candidate
Emit-Driver $parent $phaseSource "$out/base-phases.dll"
Emit-Driver $candidate $phaseSource "$out/spread-candidate-phases.dll"
```

Save the following as `components.ps1` next to the emitted DLLs. The C# measurement scope keeps PowerShell pipeline and formatting allocations outside the counters.

```powershell
param([string]$revision, [int]$n = 10000, [switch]$classesOnly)
$env:SHARPTS_BENCH_CASE = '__init__'
Add-Type @'
using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;

public static class Sample
{
    static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
    static void FullCollection() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
    static void Require(object actual, double expected) {
        if (!Equals(actual, expected)) throw new Exception($"Expected {expected}, got {actual}");
    }

    public static void Run(string path, int n, bool phases) {
        var asm = Assembly.LoadFile(path);
        var entry = asm.EntryPoint;
        entry.Invoke(null, entry.GetParameters().Length == 0 ? null : new object[] { Array.Empty<string>() });
        var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        var functions = asm.GetType("$Program").GetMethods(flags);
        MethodInfo Find(string name) => functions.Single(f => f.Name.EndsWith("_" + name, StringComparison.Ordinal));
        object[] args = { (double)n };

        if (phases) {
            var make = Find("constructRetained");
            var read = Find("consumeRetained");
            var warm = make.Invoke(null, new object[] { 100d });
            read.Invoke(null, new object[] { warm, 100d });
            FullCollection();

            long liveBefore = GC.GetTotalMemory(false);
            long start = GC.GetAllocatedBytesForCurrentThread();
            long t = Stopwatch.GetTimestamp();
            var records = make.Invoke(null, args);
            double buildMs = Ms(Stopwatch.GetTimestamp() - t);
            long buildBytes = GC.GetAllocatedBytesForCurrentThread() - start;

            t = Stopwatch.GetTimestamp();
            FullCollection();
            long liveBytes = GC.GetTotalMemory(false) - liveBefore;
            double gcMs = Ms(Stopwatch.GetTimestamp() - t);

            object[] readArgs = { records, (double)n };
            start = GC.GetAllocatedBytesForCurrentThread();
            t = Stopwatch.GetTimestamp();
            var result = read.Invoke(null, readArgs);
            long readBytes = GC.GetAllocatedBytesForCurrentThread() - start;
            double readMs = Ms(Stopwatch.GetTimestamp() - t);
            Require(result, (double)n * (n + 3));
            Console.WriteLine($"buildBytes={buildBytes} liveBytes={liveBytes} readBytes={readBytes} buildMs={buildMs:F4} fullGcMs={gcMs:F4} readMs={readMs:F4}");
            GC.KeepAlive(records);
            return;
        }

        var names = path.EndsWith("classes.dll", StringComparison.Ordinal)
            ? new[] { "classFieldReuse", "classMethodReuse", "classMethodInheritanceBase",
                      "classMethodInherited", "classMethodOverride", "classMethodSuper", "classConstruction" }
            : new[] { "spreadRetainedResults", "spreadMutationEscape", "directMutationEscape" };
        foreach (var name in names) {
            var method = Find(name);
            for (int i = 0; i < 10; ++i) method.Invoke(null, new object[] { 100d });
            long start = GC.GetAllocatedBytesForCurrentThread();
            var result = method.Invoke(null, args);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            double expected = name.StartsWith("class")
                ? (name == "classConstruction" ? (double)n * (n - 1) / 2 : (double)n * (n + 1) / 2)
                : (double)n * (n + 3);
            Require(result, expected);
            Console.WriteLine($"{name} n={n} bytes={bytes} IL={method.GetMethodBody().GetILAsByteArray().Length}");
        }
    }
}
'@
$names = if ($classesOnly) { @('classes') } else { @('classes','object-spread','phases') }
foreach ($name in $names) {
    $image = (Resolve-Path (Join-Path $PSScriptRoot "$revision-$name.dll")).Path
    [Sample]::Run($image, $n, $name -eq 'phases')
}
```

Run each profile in a fresh process.

```powershell
foreach ($n in 10000,100000) {
    pwsh -NoProfile -File "$out/components.ps1" base $n
    pwsh -NoProfile -File "$out/components.ps1" spread-candidate $n
    pwsh -NoProfile -File "$out/components.ps1" base $n -classesOnly
    pwsh -NoProfile -File "$out/components.ps1" loop-candidate $n -classesOnly
}
```

</details>

The class/spread Release test selection passed **107 of 107** at the measured class revision. It covered compiled IL, allocations and shared observable output for escaped receivers, object copying, descriptors and raw values. To rerun that selection on the PR checkout, use the following command.

```powershell
$fixtures = 'ObjectConsumerAllocationTests','ObjectSpreadAllocationTests','PrimitiveClassFieldGuestStorageTests',
    'StableClassFieldLoweringTests','StableClassScalarReplacementTests','StablePrimitiveClassMethodTests',
    'UnboxedNumberArrayReadTests','CliObjectSpreadLiveDescriptorTests','ObjectConsumerTests',
    'ObjectSpreadCopyTests','ObjectSpreadLiveDescriptorTests','PrimitiveClassFieldRawValueTests'
$filter = ($fixtures | ForEach-Object { "FullyQualifiedName~$_" }) -join '|'
dotnet test tests/SharpTS.Tests -c Release --filter $filter
```
