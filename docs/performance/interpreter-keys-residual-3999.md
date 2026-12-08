# Interpreter Object.keys and Reflect.ownKeys allocations

The proxy benchmark returns `Reflect.ownKeys(target)` from its trap. At 10,000 iterations, that two-name reflection loop allocated 24.0 MB on the previous PR build and 7.5 MB on the final candidate. The matching loop over a retained array saved 3.4 MB through the block-scope changes. The other 13.0 MB of savings includes the reduced cost of resolving the method on the live Reflect namespace and materializing its result. [Workload](../../benchmarks/cross-runtime/scripts/object-keys.ts) · [Issue #3999](https://github.com/nickna/SharpTS/issues/3999)

## Allocation controls

The first seven rows measure one invocation of a guest function with 10,000 iterations. The last four measure one call on a retained two-property input or one fresh two-element array. The direct reflection control resolves the built-in once in C# and supplies the same arguments every time. The direct proxy control still invokes a guest trap and resolves `Reflect.ownKeys` inside it.

| Workload | Checksum | August bytes | Previous PR bytes | Candidate bytes |
|---|---:|---:|---:|---:|
| Exact record | 40,000 | 18,802,544 | 11,123,072 | 7,683,032 |
| Numeric record with join | 10,000 | 27,261,120 | 22,221,648 | 18,890,800 |
| Mutated record | 30,000 | 18,722,424 | 11,042,928 | 7,602,888 |
| Accessor record | 20,000 | 18,644,584 | 10,964,512 | 7,524,472 |
| Proxy record | 30,000 | 92,485,893 | 45,039,650 | 27,764,562 |
| Retained array length | 20,000 | 10,242,280 | 8,562,864 | 5,122,824 |
| Reflect.ownKeys loop | 20,000 | 16,162,248 | 23,959,720 | 7,522,736 |
| Direct Object.keys on a record | 2 | 840 | 240 | 240 |
| Direct Reflect.ownKeys on a record | 2 | 496 | 568 | 240 |
| Direct Object.keys on a proxy | 2 | 8,200 | 3,560 | 2,264 |
| Fresh array with two appended strings | 2 | 184 | 256 | 256 |

For ordinary records, reflection now writes string keys and then symbol keys directly to its fresh result array. It sorts canonical array indices, retains nonenumerable properties and leaves accessors uninvoked. This removes 328 bytes per direct call on the measured two-name input. The direct proxy control saves 1,296 bytes per call. The namespace now retains one function per method and realm, avoiding repeated construction, binding and localization each time the trap reads `Reflect.ownKeys`. The direct Object.keys control already used the single-pass construction.

Native calls on the actual Object constructor now inspect its live property state before selecting its built-in implementation. Explicit overrides, accessors and deleted methods still use ordinary lookup. Repeated reads of a Reflect method now preserve its identity and properties within each realm, including a VM context. Assigning a replacement to a method on the Reflect namespace itself remains a separately reproducible interpreter bug. [Method identity #4015](https://github.com/nickna/SharpTS/issues/4015) · [Method assignment #4016](https://github.com/nickna/SharpTS/issues/4016)

## Adjacent revisions

| Revision | Reflect loop | Retained array length | Direct Reflect on record | Direct Object.keys on proxy |
|---|---:|---:|---:|---:|
| `906b680eb` | 18,963,016 | 12,483,104 | 552 | 7,080 |
| `f390c929f` | 19,283,016 | 12,483,104 | 552 | 7,112 |
| `462b14295` | 19,283,016 | 12,483,104 | 552 | 7,136 |
| `5fd843359` | 19,283,016 | 12,483,104 | 552 | 7,136 |
| `b0b453477` | 19,363,032 | 12,563,120 | 552 | 7,144 |
| `cb62fe72c` | 27,363,064 | 12,563,120 | 552 | 10,565 |

Per-realm native method property storage added 32 bytes per iteration to the guest reflection loop and 32 bytes per direct proxy call. Direct reflection and the retained-array control had the same counts on both revisions. Switching static built-in calls to live binding resolution produced identical counts across all eleven workloads. These controls measure allocations and do not quantify the CPU cost of those lookups. [Realm storage change](https://github.com/nickna/SharpTS/commit/f390c929f) · [Live binding change](https://github.com/nickna/SharpTS/commit/5fd843359)

The larger increase appeared when `cb62fe72c` gave Reflect a first-class namespace object so bare references and aliases could resolve. Calls through that object began constructing, binding and localizing the method returned by the registry on every lookup. The guest reflection loop added 8,000,032 bytes, about 800 per iteration. Direct reflection stayed at 552 bytes and the retained-length control stayed at 12,563,120. The original proxy workload rose from 84,805,680 to 93,679,762 bytes. All four original workloads without a proxy kept the same counts. [Reflect namespace change](https://github.com/nickna/SharpTS/commit/cb62fe72c)

## Reproduce

The probe loads the five guest functions directly from the benchmark. It parses and type-checks them once per process. Each full guest workload warms three invocations, measures three more with `GC.GetAllocatedBytesForCurrentThread` and verifies every checksum. The direct controls warm and measure 500 calls each. Tables give medians of three independent processes per build with tiering disabled. [Probe source](../../benchmarks/cross-runtime/probes/ObjectKeysAllocationProbe/Program.cs)

Run the following PowerShell commands from the repository root with .NET 10. Set `$engine` to a built Release CLI. The probe project references the DLL directly. To repeat with another compatible revision, copy that revision's `SharpTS.dll` into the probe output before starting the next process.

```powershell
$engine = (Resolve-Path 'src/SharpTS/bin/Release/net10.0/SharpTS.dll').Path
$probe = 'benchmarks/cross-runtime/probes/ObjectKeysAllocationProbe/ObjectKeysAllocationProbe.csproj'
$out = 'artifacts/keys-allocation-probe'
dotnet build $probe -c Release "-p:SharpTSDll=$engine" -o $out
$env:DOTNET_TieredCompilation = '0'
dotnet "$out/ObjectKeysAllocationProbe.dll"
```

All runs used the same driver blob `a3e8b8e5b7af919d4a2f8159bbb399aa92542e83` on Windows x64 with .NET SDK 10.0.404 and runtime 10.0.15. The SHA-256 hashes identify the measured Release CLIs.

| Engine | SharpTS.dll SHA-256 |
|---|---|
| August `572a2e31b` | `58fb7aebdf6275c3423666e365248c9e7b312e9ceb9911d9bf3c04e8b8b806be` |
| Previous PR `b5bac4f50` | `af20fd0c1246788c2a3a5460b431b3b11f785db56a6b2df009119d739a760b15` |
| Final candidate `17cb39ace` | `d2aceb5a2e6853ae9baeb35842878f6f0792044b82e80275358fbdeb78d7527d` |
| `906b680eb` | `6aba76f632592cb53fcc19cf503afa04ae744af0ea8ba6455d422805dde7c997` |
| `f390c929f` | `5b9735a405b88576c155caf3f3151f3acf35d17e486c9d179768ef338e4c98d6` |
| `462b14295` | `29db5b04d78474a5af301e4059f408ffb03b838f76b64ae560b3ef26f081b22e` |
| `5fd843359` | `ec8e9209ba662735453552936444ea7562652f94e9f883bd709277eeac898f90` |
| `b0b453477` | `bc7f95c25aad643e6c8e6d97d8072a84395e2a88a26dcb32f48b90d89340c120` |
| `cb62fe72c` | `a5ac137f079916e109793a13284e849e50345e7da91ee4ecb4915c915ff0b766` |
