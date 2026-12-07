# Compiled reads from alternating records

The loop in `object-direct-varying(10000)` alternates between two records, reads their numeric fields, and checks that their sum is 50,000. The candidate reduced the median launch mean from 56.8 to 36.9 µs per call. It ran faster than both main and the historical compiler in all six paired rounds, including after normalization to the adjacent Node launch. [Issue #3997](https://github.com/nickna/SharpTS/issues/3997)

## Paired measurements

H is the historical compiler at `44251ba738da55aba92c501cad16f74cb897f745`. P is main at `21e77db1b3a681e31fc7a12174a0cf9b8f70f335`. C is the candidate with the promise carrier check and the nullish-record fix. Each cell shows the compiled launch mean followed by the adjacent Node mean, in milliseconds per call.

| Round | Order | H / Node | P / Node | C / Node |
|---:|---|---:|---:|---:|
| 1 | PCH | 0.0555305 / 0.0094772 | 0.0521220 / 0.0099971 | 0.0401765 / 0.0091220 |
| 2 | CPH | 0.0546843 / 0.0092025 | 0.0706189 / 0.0116098 | 0.0370049 / 0.0091414 |
| 3 | HPC | 0.0565069 / 0.0098241 | 0.0565209 / 0.0088099 | 0.0358045 / 0.0094581 |
| 4 | HCP | 0.0524189 / 0.0089271 | 0.0550065 / 0.0091295 | 0.0368525 / 0.0091012 |
| 5 | PHC | 0.0591827 / 0.0092933 | 0.0571090 / 0.0090247 | 0.0379799 / 0.0088398 |
| 6 | CHP | 0.0637888 / 0.0125816 | 0.0591911 / 0.0108763 | 0.0368215 / 0.0093485 |
| Median | | 0.0560187 / 0.0093853 | 0.0568150 / 0.0095633 | 0.0369287 / 0.0091317 |

Elapsed-time ratios are medians of within-round ratios. For the adjusted result, each compiled time is first divided by its own adjacent Node time.

| Comparison | Raw | Node-adjusted |
|---|---:|---:|
| Main / historical | 0.983× | 1.025× |
| Candidate / main | 0.649× | 0.676× |
| Candidate / historical | 0.659× | 0.685× |

The ticket reported a 19% raw historical gap. Main and the historical compiler were within 3% of one another on both paired measures in this replay.

## Generated code and correctness

Main tests every boxed value assigned to `const point` for promise rejection observation. Its `ShouldAutoAwaitPromise` helper probes a weak table even for an ordinary record. The candidate first checks the two carriers that the observer and wait paths recognize, `Task<object>` and the emitted `$Promise`. Ordinary records return immediately. Both promise carriers still consult the capability marker on the original object.

A separate build with only the promise optimization in the generated driver retained main’s identical 394-byte `directVarying` instructions. In six paired rounds it took 0.631× main’s time (0.658× Node-adjusted). The final kernel contains 506 IL bytes. The extra instructions throw the guest TypeError in the cold property-read fallback when an element is missing or explicitly null. The array read still checks the live count and hole sentinel, falls back to guest indexing, and loads both numeric fields directly on a compact record. [Nullish record reads #4005](https://github.com/nickna/SharpTS/issues/4005)

The parent and candidate drivers passed IL verification. All three drivers validated their checksum before and after sampling. In a separate untimed check, each assembly’s own array and compact-record constructors supplied `{x:1,y:2}` and `{x:3,y:4}` to its emitted `directVarying` function. All three returned 50,000 at 10,000 iterations and 500,000 at 100,000.

## Reproduction

Use Release builds on Windows x64, Intel Core i7-14700T, .NET SDK 10.0.404, runtime 10.0.15, and Node 22.23.2. Compile the same absolute path to the unchanged driver and imports in all builds. This replay reused the historical assembly identified by SHA-256 `33bd2e5a8dbf566b73028cdd7ac76d696955bbd4bab8cda9f226caf1b30e03f1`. The driver SHA-256 was `e87df11db0b20dbf4579a0ecdf717918c7053239586eac56c654e9f55e8e8346` and the shared v3 harness SHA-256 was `bfc17e3b04319d089a596b7eafcf9ca01fd4cedbf7ed200469f2c75c88f7f452`. The measured candidate CLI SHA-256 was `0cbf42528068c561b03bf2603c09c0611957ba3c0ff8b066c4b33451b9970e95`. The final Release compiler at `b5bac4f50` (CLI SHA-256 `af20fd0c1246788c2a3a5460b431b3b11f785db56a6b2df009119d739a760b15`) emitted the same verified driver. Both assemblies have SHA-256 `5015f286253c449787241ac73982a2a80620e9d7a907f8fb5fe478219c754e29` after zeroing the four-byte COFF timestamp and the 16-byte module version ID.

```powershell
$driver = (Resolve-Path benchmarks/cross-runtime/scripts/object-destructure.ts).Path
dotnet $releaseCli --no-tsconfig --compile $driver -o $savedDll --verify
$env:SHARPTS_BENCH_CASE = 'object-direct-varying'
$env:SHARPTS_BENCH_PARAM = '10000'
$env:SHARPTS_BENCH_WARMUP_MS = '100'
$env:SHARPTS_BENCH_SAMPLE_MS = '300'
dotnet $savedDll
node --experimental-strip-types --no-warnings $driver
```

Use default JIT settings. In each round, launch the compiled driver and Node in fresh processes for each build in the order shown.

## Compiled accessor key enumeration

The compiled `object-keys-accessor(10000)` loop also passes each fresh `Object.keys` result to `ShouldAutoAwaitPromise`, then passes its updated checksum to that helper. Under the same filtered 100/300 ms protocol, the candidate took 1.014× main's time by paired median and 1.072× after Node adjustment. This experiment shows no consistent accessor speedup from the promise check. The August slowdown reported in the ticket also did not reproduce in these filtered launches. [Issue #3935](https://github.com/nickna/SharpTS/issues/3935)

Here A is August `572a2e31be0e2a09be0138bc44501b34d6245b51`, P is main `21e77db1b`, and C is `54c66555f`. All three Release compilers received the same absolute path to `benchmarks/cross-runtime/scripts/object-keys.ts` (SHA-256 `8c215253b3a9c4a0b823227db243c45280501667395bb96ca69b6cc6e32b9931`) with the v3 harness above. The emitted programs passed IL verification. The final compiler at `b5bac4f50` emitted the same driver as C, with normalized SHA-256 `61367f1aa61cd19248297fb5cf0dce412a8edad102ed57fc05814c0f0bcf04a4` under the procedure above. This driver also carries a `SharpTS.dll` dependency for its proxy case. With the final runtime, its accessor, exact and mutated kernels returned 20,000, 40,000 and 30,000 at 10,000 iterations. To reproduce, substitute that driver and the indicated case name in the preceding commands and retain the 10,000 parameter.

| Case | Rounds | A median ms | P median ms | C median ms | C/P raw | C/P adjusted | C/A raw | C/A adjusted |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| object-keys-accessor | 6 | 3.227 | 3.109 | 3.154 | 1.014× | 1.072× | 0.944× | 0.963× |
| object-keys-exact | 3 | 1.092 | 0.893 | 0.860 | 0.963× | 1.064× | 0.734× | 0.724× |
| object-keys-mutated | 3 | 0.997 | 0.779 | 0.734 | 0.947× | 0.945× | 0.823× | 0.820× |

Each cell below contains one compiled launch mean and the adjacent Node mean in milliseconds.

| Case | Order | A / Node | P / Node | C / Node |
|---|---|---:|---:|---:|
| accessor | PCA | 3.44004 / 0.77521 | 2.63614 / 0.74143 | 3.30327 / 0.73781 |
| accessor | CPA | 3.21279 / 0.70312 | 3.95303 / 0.67405 | 3.33792 / 0.74860 |
| accessor | APC | 3.24168 / 0.69263 | 3.12547 / 0.66387 | 2.88688 / 0.71627 |
| accessor | ACP | 3.20871 / 0.66248 | 3.30520 / 0.78817 | 3.49285 / 0.69443 |
| accessor | PAC | 3.10886 / 0.71778 | 2.61102 / 0.72468 | 2.88722 / 0.70213 |
| accessor | CAP | 3.24642 / 0.65191 | 3.09341 / 0.69942 | 3.00460 / 0.67748 |
| exact | PCA | 1.09162 / 0.05866 | 0.88510 / 0.06073 | 0.90952 / 0.05863 |
| exact | APC | 1.63966 / 0.06327 | 0.89291 / 0.06781 | 0.85969 / 0.05923 |
| exact | CAP | 1.04310 / 0.05853 | 0.94044 / 0.05898 | 0.76578 / 0.05935 |
| mutated | PCA | 1.16785 / 0.05405 | 0.77936 / 0.05328 | 0.71151 / 0.05341 |
| mutated | APC | 0.89129 / 0.05340 | 0.77533 / 0.05355 | 0.73387 / 0.05365 |
| mutated | CAP | 0.99717 / 0.05404 | 0.84042 / 0.05393 | 0.88537 / 0.05429 |

Both main and the candidate emit an identical 647-byte accessor kernel. The candidate helper skips promise bookkeeping for the list and numeric checksum, but key materialization, dynamic length handling and the call to boxed `Add` remain. The August kernel has 397 IL bytes and uses native addition. Calling all three kernels directly in each saved assembly returned 20,000 for accessor (the checksum includes getter calls), 40,000 for exact and 30,000 for mutated, matching Node. This replay leaves the relative cost of key production and consumption unresolved.
