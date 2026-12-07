# Compiled object-array reads

The unchanged object-destructure driver alternates reads between two records. The varying and direct-property cases each check a result of five times the input size. Timings below are elapsed milliseconds per invocation on Windows x64, .NET 10.0.15 and Node 22.23.2.

| Build | Revision | Release CLI SHA-256 | Saved driver SHA-256 |
|---|---|---|---|
| H — Historical, before the regression | `44251ba738da55aba92c501cad16f74cb897f745` | `dda8aa06cbac9a8ead072de51173640188cca2791d87f0fae4a1093d4ce959d0` | `33bd2e5a8dbf566b73028cdd7ac76d696955bbd4bab8cda9f226caf1b30e03f1` |
| P — Regressed parent | `95f46221b43e27504e24933c14af669f42fd9728` | `b8a91e8add7d982249ea500532a176eeb29bb80464da8d5001d7a7b8491553ee` | `fca384cba3889844670e606f1e5388edc8521b8ec46ae9b58871cb67de1e3b72` |
| C — Integrated candidate | `2eb089ed8f0f10e275869e34192ee818036f118e` | `e4270b3c89406c08726c3bfff5b3e53ab24bfcf0b1328fde8bd2007b8cfad18e` | `a2efe0eb738394875c07920adc2863c0b367d61e15701ac702a22e298ae68a52` |

## Matched timing

Each of the six rounds ran all three saved, IL-verified assemblies in fresh processes. Node ran the same filtered driver immediately after each assembly. All six build orders were used once. Absolute times are medians of per-launch means. Ratios are medians of within-round ratios. The adjusted ratio divides each build’s time by its adjacent Node time before comparing builds.

| Case and input | Warm-up / sample ms | H | P | C | P / H | C / P | C / P adjusted | C / H | C / H adjusted | C faster than P |
|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `object-destructure-varying(10000)` | 100/300 | 0.1051067 | 0.1613107 | 0.106067 | 1.480 | 0.633 | 0.650 | 1.002 | 0.985 | 6/6 |
| `object-direct-varying(10000)` | 100/300 | 0.1128061 | 0.1636843 | 0.1383009 | 1.390 | 0.847 | 0.861 | 1.193 | 1.308 | 6/6 |
| `object-destructure-varying(100000)` | 100/300 | 0.9967021 | 1.309279 | 1.032562 | 1.227 | 0.803 | 0.778 | 1.019 | 0.977 | 6/6 |
| `object-destructure-varying(10000)` | 1500/800 | 0.080914 | 0.1075626 | 0.08131805 | 1.316 | 0.764 | 0.750 | 1.001 | 1.027 | 6/6 |

At 10,000 iterations, the fixed destructuring kernel took 0.633 times the regressed parent and 1.002 times the historical build under the original budget. At the longer budget, those ratios were 0.764 and 1.001. The 100,000-iteration control also approached the historical build. The direct-property control improved over the parent in all six raw pairs while remaining slower than the historical build in all six raw and Node-adjusted pairs. [Direct-property residual #3997](https://github.com/nickna/SharpTS/issues/3997)

## Generated code and checksums

The historical, regressed and fixed `destructureVarying` methods contain 413, 404 and 512 IL bytes, respectively. The corresponding `directVarying` methods contain 295, 286 and 394. The 100-byte callback and the 5,077-byte benchmark harness have identical decoded instructions in all three saved assemblies.

The historical code cast the receiver to `List<object>` at loop entry and used the unchecked CLR indexer. The regressed code checked the array and integer conversion inside the loop and called `$Array.Get(Int64)`. The fix hoists the list check for the proven binding. It uses an unsigned comparison against the live list count before narrowing the native index, checks for a hole after retrieving the element, and takes the guest property path on a miss. All three still load the record’s two numeric fields directly. The fixed fallback includes guest null/undefined error handling.

An independent untimed invocation used each saved assembly’s own array and compact-record constructors with the driver’s points (1, 2) and (3, 4). Both varying functions returned 50,000 at 10,000 and 500,000 at 100,000 on each build, yielding 12 matching observations. The timed driver also checks its expected result for each case. [Reported regression #3986](https://github.com/nickna/SharpTS/issues/3986) · [Missing-index correctness #3990](https://github.com/nickna/SharpTS/issues/3990)

## Individual fresh launches

Each cell gives the compiled launch mean followed by its adjacent Node launch mean, both in milliseconds.

| Case and input | Warm-up / sample ms | Round | Order | H / Node | P / Node | C / Node |
|---|---|---:|---|---|---|---|
| `object-destructure-varying(10000)` | 100/300 | 1 | PCH | 0.0974629 / 0.0187021 | 0.1649129 / 0.0195008 | 0.1030532 / 0.0185372 |
| `object-destructure-varying(10000)` | 100/300 | 2 | CPH | 0.1096783 / 0.0182816 | 0.1682201 / 0.0187506 | 0.119701 / 0.0192114 |
| `object-destructure-varying(10000)` | 100/300 | 3 | HPC | 0.1069621 / 0.0200207 | 0.1401351 / 0.0195134 | 0.1281756 / 0.0197669 |
| `object-destructure-varying(10000)` | 100/300 | 4 | HCP | 0.1190434 / 0.0190702 | 0.1705512 / 0.0188842 | 0.1090809 / 0.018766 |
| `object-destructure-varying(10000)` | 100/300 | 5 | PHC | 0.1030374 / 0.0188844 | 0.1304803 / 0.0186453 | 0.081736 / 0.0184706 |
| `object-destructure-varying(10000)` | 100/300 | 6 | CHP | 0.1032514 / 0.0183232 | 0.1577085 / 0.0181777 | 0.0977845 / 0.020434 |
| `object-direct-varying(10000)` | 100/300 | 1 | PCH | 0.1103704 / 0.0208073 | 0.1889817 / 0.0181196 | 0.1637091 / 0.0194298 |
| `object-direct-varying(10000)` | 100/300 | 2 | CPH | 0.1081548 / 0.0213871 | 0.1426255 / 0.0202657 | 0.1170565 / 0.0184338 |
| `object-direct-varying(10000)` | 100/300 | 3 | HPC | 0.1152418 / 0.0200221 | 0.166308 / 0.0202893 | 0.151245 / 0.0184176 |
| `object-direct-varying(10000)` | 100/300 | 4 | HCP | 0.1073435 / 0.0183674 | 0.1667562 / 0.0219748 | 0.1379629 / 0.0188064 |
| `object-direct-varying(10000)` | 100/300 | 5 | PHC | 0.1344247 / 0.0215051 | 0.139929 / 0.0181424 | 0.1386389 / 0.0221374 |
| `object-direct-varying(10000)` | 100/300 | 6 | CHP | 0.1204507 / 0.0228946 | 0.1610605 / 0.0184289 | 0.132608 / 0.0185209 |
| `object-destructure-varying(100000)` | 100/300 | 1 | PCH | 0.929213 / 0.2344265 | 1.290793 / 0.2318959 | 0.9578182 / 0.2345359 |
| `object-destructure-varying(100000)` | 100/300 | 2 | CPH | 0.9691961 / 0.2578386 | 1.209273 / 0.2351183 | 1.043375 / 0.2599396 |
| `object-destructure-varying(100000)` | 100/300 | 3 | HPC | 0.9788381 / 0.2353491 | 1.42456 / 0.2549821 | 1.093363 / 0.2306342 |
| `object-destructure-varying(100000)` | 100/300 | 4 | HCP | 1.176832 / 0.2710328 | 1.327765 / 0.265041 | 1.113032 / 0.2862779 |
| `object-destructure-varying(100000)` | 100/300 | 5 | PHC | 1.014566 / 0.2364746 | 1.204847 / 0.2391252 | 1.021748 / 0.2577676 |
| `object-destructure-varying(100000)` | 100/300 | 6 | CHP | 1.103091 / 0.2386071 | 1.330266 / 0.2420406 | 0.9809958 / 0.2391513 |
| `object-destructure-varying(10000)` | 1500/800 | 1 | PCH | 0.0792482 / 0.0206694 | 0.1048432 / 0.0180795 | 0.0810714 / 0.0182565 |
| `object-destructure-varying(10000)` | 1500/800 | 2 | CPH | 0.0809076 / 0.018583 | 0.1051121 / 0.0181549 | 0.0798062 / 0.0184239 |
| `object-destructure-varying(10000)` | 1500/800 | 3 | HPC | 0.0802847 / 0.0206716 | 0.1121416 / 0.0182541 | 0.0815647 / 0.0185135 |
| `object-destructure-varying(10000)` | 1500/800 | 4 | HCP | 0.0809204 / 0.0189217 | 0.1073956 / 0.0195538 | 0.0824626 / 0.0182185 |
| `object-destructure-varying(10000)` | 1500/800 | 5 | PHC | 0.0822771 / 0.0182017 | 0.1077295 / 0.0182043 | 0.0807896 / 0.018154 |
| `object-destructure-varying(10000)` | 1500/800 | 6 | CHP | 0.0893703 / 0.0182486 | 0.1097254 / 0.0182287 | 0.0859072 / 0.020138 |

## Reproduction

The Git tree of `benchmarks/cross-runtime/scripts` was `31c4c1c52232ed5f69bdb4243067a7b7fbae4d74`. The SHA-256 hashes of `object-destructure.ts` and `lib/bench.ts` were `e87df11db0b20dbf4579a0ecdf717918c7053239586eac56c654e9f55e8e8346` and `bfc17e3b04319d089a596b7eafcf9ca01fd4cedbf7ed200469f2c75c88f7f452`. Use the same absolute driver path when compiling all three CLIs. H and P above reuse the exact binaries saved for the original #3986 rechecks. Rebuilt files may have different assembly hashes.

For each case and budget, use each of the six engine orders in the launch table. Start one new compiled process and then one new Node process for each build. Keep the default .NET JIT settings. The default v3 budgets are 100/300 ms. Repeat the primary case with 1,500/800 ms for the longer-budget row.

```powershell
$driver = (Resolve-Path benchmarks/cross-runtime/scripts/object-destructure.ts).Path
dotnet $releaseCli --no-tsconfig --compile $driver -o $savedDll --verify
$env:SHARPTS_BENCH_CASE = 'object-destructure-varying'
$env:SHARPTS_BENCH_PARAM = '10000'
$env:SHARPTS_BENCH_WARMUP_MS = '100'
$env:SHARPTS_BENCH_SAMPLE_MS = '300'
dotnet $savedDll
node --experimental-strip-types --no-warnings $driver
```
