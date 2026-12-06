# Interpreter sort, Error.stack and Object.keys

In six paired Release runs, the integrated interpreter took 21–33% of the parent’s time on the three sort sizes. The first stack-read workload took 92% of the parent’s time at the default warm-up and 77% after a longer warm-up. A separate comparison isolating ordinary-object enumeration measured 85% of the parent’s time for `Object.keys` on an exact record.

## Integrated sort and stack timings

The parent binary was built at `0333486bf`, which has the same production sources as the follow-up base `d91391d46`. The candidate included integration commit `6538196f3` and a pending compiler-only key-routing change. The paired interpreter runs used the two frozen DLLs below, Node 22.23.2, .NET SDK 10.0.404 and Windows 11 build 29639.

| Release DLL | SHA-256 |
|---|---|
| Parent | `e1b9528a822cb7c778e7f8c946c2b04c0c529c2adbba116c1725e192b05469af` |
| Integrated candidate | `6e97601bd1f7cfc4d845ebb6960293b3d6ca9f92f85ca0adfa7c278579c0b8f1` |

Each pair alternated which interpreter ran first. A fresh Node process ran immediately after each interpreter with the same driver and filters. Sort ran all three sizes in source order. Each exception workload ran in its own process at 100,000 iterations with a 1,024-iteration cadence. All 152 launches produced their expected v3 rows.

Times are medians of per-process means, in milliseconds per workload invocation. The paired column is the median of the candidate/parent ratios within each round. The adjusted column divides each interpreter time by its adjacent Node time before taking that ratio. Ratios below one favor the candidate.

| Case | Warm-up / sampling, ms | Pairs | Parent ms | Candidate ms | Paired | Node-adjusted |
|---|---:|---:|---:|---:|---:|---:|
| `sort(100)` | 100 / 300 | 6 | 0.4871 | 0.1077 | 0.209 | 0.204 |
| `sort(1000)` | 100 / 300 | 6 | 1.4033 | 0.4778 | 0.330 | 0.330 |
| `sort(10000)` | 100 / 300 | 6 | 22.1623 | 5.1751 | 0.234 | 0.232 |
| `error-first-stack-read-every-1024` | 100 / 300 | 6 | 67.0170 | 61.7288 | 0.916 | 0.918 |
| `error-repeated-stack-read-every-1024` | 100 / 300 | 6 | 73.9230 | 54.7300 | 0.757 | 0.779 |
| `throw-branch-control-every-1024` | 100 / 300 | 6 | 53.5629 | 52.3452 | 0.977 | 0.971 |
| `error-construct-no-stack-every-1024` | 100 / 300 | 6 | 45.1655 | 34.9847 | 0.780 | 0.780 |
| `error-first-stack-read-every-1024` | 1,500 / 800 | 4 | 43.9204 | 33.8510 | 0.773 | 0.773 |
| `error-repeated-stack-read-every-1024` | 1,500 / 800 | 4 | 45.3251 | 34.1911 | 0.758 | 0.750 |

The first-read timing is sensitive to warm-up. In an earlier four-pair run of the isolated loop/sort change (`3ba09edde`), its default-budget ratio was 1.122 and its longer-budget ratio was 0.751. The six integrated default-budget pairs all improved, with parent times of 56.28, 63.28, 68.83, 65.20, 71.34 and 78.56 ms and corresponding candidate times of 55.37, 53.77, 63.83, 59.62, 65.47 and 70.46 ms. These measurements cover this host, the ordinary guest Error constructor and these workload shapes.

## What changed in the interpreter

**Sort.** Each v3 invocation copies and sorts two seeded arrays, one containing numbers and one containing records. The interpreter copies packed ordinary arrays into pre-sized results after checking the shape again following bound coercion. Holes, indexed descriptors and other observable property operations use their existing lookup path. The comparator shortcut can read ordinary own data properties directly and subtract numeric operands. Other operands retain ordered property reads, primitive conversion and abrupt completion.

**Error workloads.** The ordinary Error constructor already provides a stack string. The sparse Error cases spend much of their time executing the surrounding loop. The interpreter now skips lexical declaration setup for blocks with no declarations to hoist and can test an unboxed condition directly. A matched loop that never constructed an Error eliminated exactly the same 47,200,000 bytes per 100,000 iterations as the construction, fresh-stack, repeated-stack and cached-stack cases. The v3 branch control uses a ternary expression and had a different allocation profile before the change.

The direct diagnostics below compare the parent to the isolated loop/sort implementation (`3ba09edde`, integrated as `1c554696a`). Three alternating Release runs used `DOTNET_TieredCompilation=0`. Each probe parsed and type-checked the original function declarations once, reused the receiver and argument array, and measured warmed `ISharpTSCallable.CallV2` calls. Bytes/op is the median change in current-thread managed allocations per complete invocation. The seeded sort checksums matched across builds at both sizes.

| Direct call | Parent B/op | Candidate B/op |
|---|---:|---:|
| Copy packed numbers or records, 100 elements | 4,176 | 2,352 |
| Copy packed numbers or records, 1,000 elements | 63,384 | 9,552 |
| Copy and sort numbers or records, 100 elements | 15,504 | 14,128 |
| Copy and sort numbers or records, 1,000 elements | 143,056 | 89,672 |
| Sparse loop, no Error | 107,203,280 | 60,003,280 |
| v3 branch control | 60,003,280 | 60,003,280 |
| Construct Error and read its message | 107,480,032 | 60,280,032 |
| First stack read | 107,325,584 | 60,125,584 |
| Repeated stack read | 107,552,944 | 60,352,944 |
| Read stack from one existing Error | 107,213,960 | 60,013,960 |

## Ordinary Object.keys

The isolated comparison used `1e8e0e450` and `b55ab7609`. The latter introduced the enumeration change integrated as `de993a315`. For ordinary records the interpreter reads the ordered enumerable names directly into the result array, avoiding a descriptor allocation per property and intermediate list copies. Proxies still observe key and descriptor traps. Live module namespaces retain binding checks that can throw during enumeration. Subsequent fixes preserve surplus argument evaluation, spread and abrupt completion in both modes for `Object.keys`, `Object.values` and `Object.entries`.

Each v3 row below used three alternating pairs, adjacent Node controls, 100 ms warm-up and 300 ms sampling. The parent and candidate columns show all three interpreter process means in round order.

| Case | Parent ms | Candidate ms | Paired | Node-adjusted |
|---|---|---|---:|---:|
| `object-keys-exact(100000)` | 118.096, 116.673, 114.255 | 103.166, 97.198, 96.668 | 0.846 | 0.835 |
| `object-keys-accessor(10000)` | 61.792, 65.605, 52.231 | 52.032, 59.632, 47.606 | 0.909 | 0.879 |

The direct probe used the same allocation method as the sort and Error diagnostics. Each guest function enumerated records 1,000 times per invocation. Each retained-record row measures one complete call to the built-in. All measured calls produced the expected checksum. The proxy control allocated the same number of bytes in both builds.

| Direct workload | Parent B/op | Candidate B/op | Paired time ratio | Checksum |
|---|---:|---:|---:|---:|
| `exactRecordKeys` | 2,932,120 | 2,084,120 | 0.842 | 4,000 |
| `numericRecordKeys` | 4,368,610 | 3,541,090 | 0.889 | 1,000 |
| `mutatedRecordKeys` | 2,852,056 | 2,084,056 | 0.843 | 3,000 |
| `accessorRecordKeys` | 2,773,704 | 2,085,704 | 0.862 | 2,000 |
| `proxyRecordKeys` | 9,686,526 | 9,686,526 | 1.004 | 3,000 |
| Retained ordinary record, 4 keys | 1,320 | 472 | 0.487 | 4 |
| Retained ordinary record, 512 keys | 54,320 | 8,768 | 0.601 | 512 |

## Reproducing the paired workloads

Build the parent and candidate CLI projects in separate checkouts with `dotnet build src/SharpTS/SharpTS.csproj -c Release -m:1`. In PowerShell, set `$parentDll` and `$candidateDll` to their respective Release `SharpTS.dll` paths. Run the following from one checkout so all engines use the same benchmark source. For the isolated Object.keys comparison, use its component builds for those two variables.

```powershell
function Invoke-BenchPairs($script, $case, $size, $rounds, $warmup, $sample) {
    $env:SHARPTS_BENCH_WARMUP_MS = "$warmup"
    $env:SHARPTS_BENCH_SAMPLE_MS = "$sample"
    $env:SHARPTS_BENCH_CASE = $case
    $env:SHARPTS_BENCH_PARAM = $size
    foreach ($round in 1..$rounds) {
        $order = if ($round % 2) { $parentDll, $candidateDll } else { $candidateDll, $parentDll }
        foreach ($dll in $order) {
            Write-Output "Round $round, $dll"
            dotnet $dll $script
            if ($LASTEXITCODE) { throw "SharpTS failed" }
            node --experimental-strip-types --no-warnings $script
            if ($LASTEXITCODE) { throw "Node failed" }
        }
    }
}
$env:DOTNET_TieredCompilation = $null
$env:COMPlus_TieredCompilation = $null
$env:SHARPTS_BENCH_LIST_CASES = $null
$dir = 'benchmarks/cross-runtime/scripts'
Invoke-BenchPairs "$dir/sort.ts" $null $null 6 100 300
$stackCases = 'error-first-stack-read-every-1024', 'error-repeated-stack-read-every-1024'
$controls = 'throw-branch-control-every-1024', 'error-construct-no-stack-every-1024'
foreach ($case in ($stackCases + $controls)) {
    Invoke-BenchPairs "$dir/exceptions.ts" $case '100000' 6 100 300
}
foreach ($case in $stackCases) {
    Invoke-BenchPairs "$dir/exceptions.ts" $case '100000' 4 1500 800
}
# Set $parentDll and $candidateDll to the Object.keys component builds.
Invoke-BenchPairs "$dir/object-keys.ts" 'object-keys-exact' '100000' 3 100 300
Invoke-BenchPairs "$dir/object-keys.ts" 'object-keys-accessor' '10000' 3 100 300
```

For direct allocation measurements, use `GC.GetAllocatedBytesForCurrentThread()` around calls to the already-installed functions. Warm and measure four calls per Error workload, 50 per sort, 120 per copy, eight per guest Object.keys workload and 100 per retained-record built-in. Use the seeded inputs from `sort.ts` and the original declarations in `exceptions.ts` and `object-keys.ts`. The sparse control adds 13 on every 1,024th iteration. The cached-stack control constructs its one Error before the loop. The checked-in allocation guard and public enumeration regressions can also be run directly.

```powershell
dotnet test tests/SharpTS.Tests/SharpTS.Tests.csproj -c Release --filter 'FullyQualifiedName~ObjectKeyEnumerationTests|FullyQualifiedName~ObjectEnumerationArgumentTests'
```
