# Interpreter Object.keys and Reflect.ownKeys allocations

The proxy benchmark returns `Reflect.ownKeys(target)` from its trap. At 10,000 iterations, that two-name reflection loop allocated 24.0 MB on the previous PR build and 7.6 MB on the reviewed build. The matching loop over a retained array saved 3.4 MB through the block-scope changes. The other 13.0 MB of savings includes the reduced cost of resolving the method on the live Reflect namespace and materializing its result. [Workload](../../benchmarks/cross-runtime/scripts/object-keys.ts) · [Issue #3999](https://github.com/nickna/SharpTS/issues/3999)

## Allocation controls

The first seven rows measure one invocation of a guest function with 10,000 iterations. The last four measure one call on a retained two-property input or one fresh two-element array. The direct reflection control resolves the built-in once in C# and supplies the same arguments every time. The direct proxy control still invokes a guest trap and resolves `Reflect.ownKeys` inside it.

| Workload | Checksum | August bytes | Previous PR bytes | Before review `8460c261b` | Reviewed `662c13b23` |
|---|---:|---:|---:|---:|---:|
| Exact record | 40,000 | 18,802,544 | 11,123,072 | 7,683,032 | 7,763,048 |
| Numeric record with join | 10,000 | 27,261,120 | 22,221,648 | 13,683,016 | 13,763,032 |
| Mutated record | 30,000 | 18,722,424 | 11,042,928 | 7,602,888 | 7,682,904 |
| Accessor record | 20,000 | 18,644,584 | 10,964,512 | 7,524,472 | 7,604,488 |
| Proxy record | 30,000 | 92,485,893 | 45,039,650 | 27,764,562 | 27,924,578 |
| Retained array length | 20,000 | 10,242,280 | 8,562,864 | 5,122,824 | 5,202,840 |
| Reflect.ownKeys loop | 20,000 | 16,162,248 | 23,959,720 | 7,522,736 | 7,602,752 |
| Direct Object.keys on a record | 2 | 840 | 240 | 240 | 240 |
| Direct Reflect.ownKeys on a record | 2 | 496 | 568 | 240 | 240 |
| Direct Object.keys on a proxy | 2 | 8,200 | 3,560 | 2,264 | 2,272 |
| Fresh array with two appended strings | 2 | 184 | 256 | 256 | 256 |

For ordinary records, reflection now writes string keys and then symbol keys directly to its fresh result array. It sorts canonical array indices, retains nonenumerable properties and leaves accessors uninvoked. This removes 328 bytes per direct call on the measured two-name input. The direct proxy control saves 1,288 bytes per call. The namespace now retains one function per method and realm, avoiding repeated construction, binding and localization each time the trap reads `Reflect.ownKeys`. The direct Object.keys control already used the single-pass construction.

Review added resource ownership to lexical environments and cycle detection for nested array joins. In three fresh processes the reviewed build added 80,016 bytes per 10,000-iteration guest invocation, or 160,016 bytes for the guest proxy loop with its additional trap calls. Among the direct controls, only the proxy with a guest trap allocated more, an increase of 8 bytes per call. All eleven checksums passed on every launch. Packed string keys concatenate without registering their arrays for cycle detection.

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

## Numeric keys in the original driver order

The numeric workload joins every fresh array of keys and compares the result with `"1,2,10,first"`. The stock driver runs ordinary exact keys immediately before numeric keys. On the intermediate build, filtering out that preceding workload changed the comparison with August. The following controls retained the preceding workload and separated result creation from consumption. [Original and filtered replays](interpreter-residual-3998-3999.md)

| Numeric loop at 10,000 | August median ms | Intermediate median ms | Median paired intermediate/August | Pair range |
|---|---:|---:|---:|---:|
| Fresh keys, join | 17.763 | 24.244 | 1.366× | 1.085–2.484× |
| Retained keys, join | 18.706 | 22.065 | 1.214× | 0.643–2.296× |
| Fresh keys, length | 9.387 | 11.557 | 1.229× | 1.159–1.693× |
| Retained keys, length | 4.819 | 5.804 | 1.192× | 0.946–1.594× |

To reproduce the four controls, copy the original numeric function for each cell. Fresh cells use `const keys = Object.keys(record)` inside the loop. Retained cells create `const retained = Object.keys(record)` before the loop and bind `const keys = retained` inside it. Keep the original join comparison in two cells and use `if (keys.length === 4) checksum = checksum + 1` in the other two. This gives the retained array the same numeric ordering and storage layout as a fresh result. Verify the key order once before timing. In each process, run `bench` on the original exact-keys function, followed by the selected cell with expected checksum 10,000. Use default tiering, 100 ms of warm-up and a 300 ms sample budget. Each cell ran in four consecutive-engine pairs. The leading engine alternated across rounds, and the cell order rotated by one position each round.

The first implementation resolved the actual named array property before evaluating the separator and passed the receiver directly to the native join. Once separator conversion had finished, packed arrays containing only own string elements could join both deque segments directly. This reduced the numeric workload from 18,890,800 to 13,683,016 bytes per 10,000 iterations. All three allocation processes gave identical counts. The direct numeric enumeration path had already improved in the previous PR. [Earlier enumeration study](interpreter-object-keys-3999.md)

The implementation at `8460c261b` checks ordinary array own properties and the actual realm prototype's override and deletion state to identify an unchanged native join. Other receivers, overrides and spread arguments retain their general dispatch paths. Mixed arrays and indexed accessors use live element reads. Calls to native methods with a single nonspread argument can pass the evaluated argument directly. All eleven allocation counts matched the first implementation at this revision. Tests also cover an override installed during separator evaluation, a result longer than the stack buffer, inherited elements and an indexed getter that deletes a later element. The interpreter now captures length before separator coercion. The compiled backend is still tracked separately. [Join coercion order #4012](https://github.com/nickna/SharpTS/issues/4012)

Both implementations were compared with August and the same intermediate candidate in separate three-round runs of the unchanged ten-case driver. Each engine ran in its own process. Launch order rotated from August/intermediate/trial to intermediate/trial/August to trial/August/intermediate. Ratios below are medians of within-round ratios. Each trial has its own matched comparator launches.

| Trial | Iterations | August median ms | Intermediate median ms | Trial median ms | Trial/August | Trial/intermediate |
|---|---:|---:|---:|---:|---:|---:|
| Direct invocation and packed strings | 10,000 | 17.790 | 20.497 | 16.932 | 1.089× | 0.826× |
| Direct invocation and packed strings | 100,000 | 270.363 | 138.678 | 95.892 | 0.362× | 0.703× |
| Before review, `8460c261b` | 10,000 | 17.091 | 28.126 | 13.678 | 0.845× | 0.565× |
| Before review, `8460c261b` | 100,000 | 276.527 | 216.598 | 89.739 | 0.329× | 0.406× |

The 10,000-iteration candidate/August pair ratios for `8460c261b` were 0.845×, 1.033× and 0.582×. August was faster in the middle round. This candidate was faster in all three 100,000-iteration rounds. The independent full-cohort replay uses fresh launches. [Cohort results](interpreter-residual-3998-3999-final.md#target-cases)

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
| Intermediate candidate `17cb39ace` | `d2aceb5a2e6853ae9baeb35842878f6f0792044b82e80275358fbdeb78d7527d` |
| Direct join invocation and packed strings | `28c8802d5553cfcf906489fc86fef564fce787f6df20259de1d360607a8c6faa` |
| Before review `8460c261b` | `66932c40800ef23dee4532301c8ef21032a9781b36426faf21cda26447935360` |
| Reviewed build `662c13b23` | `cfba24f72e1fcdd19a3a58dcf7b8557f4809ac080e87a8478ce351174954437d` |
| `906b680eb` | `6aba76f632592cb53fcc19cf503afa04ae744af0ea8ba6455d422805dde7c997` |
| `f390c929f` | `5b9735a405b88576c155caf3f3151f3acf35d17e486c9d179768ef338e4c98d6` |
| `462b14295` | `29db5b04d78474a5af301e4059f408ffb03b838f76b64ae560b3ef26f081b22e` |
| `5fd843359` | `ec8e9209ba662735453552936444ea7562652f94e9f883bd709277eeac898f90` |
| `b0b453477` | `bc7f95c25aad643e6c8e6d97d8072a84395e2a88a26dcb32f48b90d89340c120` |
| `cb62fe72c` | `a5ac137f079916e109793a13284e849e50345e7da91ee4ecb4915c915ff0b766` |
