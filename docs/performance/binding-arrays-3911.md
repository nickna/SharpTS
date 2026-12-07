# Compiled numeric-array growth at 1,000 elements

These six fresh rounds compared the same absolute TypeScript source and imports in three Release compilers. Each SharpTS process was followed immediately by Node running that source. Each row below shows the median of six process means. The paired columns give the median within-round elapsed-time ratio, followed by the median of that ratio after dividing each SharpTS time by its own adjacent Node time. Lower is faster.

| Run | Historical (µs) | Parent (µs) | Integrated (µs) | vs parent, raw / adjusted | vs historical, raw / adjusted | Faster rounds vs parent / historical |
|---|---:|---:|---:|---:|---:|---:|
| Full | 26.113 | 16.154 | 3.387 | 0.220 / 0.172 | 0.133 / 0.131 | 6/6 / 6/6 |
| Isolated | 25.529 | 7.281 | 3.234 | 0.450 / 0.439 | 0.128 / 0.126 | 6/6 / 6/6 |

## Individual launches

All times in this table are microseconds per invocation for the small growth case. The full family ran all 12 cases in their original order. The isolated processes reported only the selected case.

| Run | Build | SharpTS, rounds 1–6 | Adjacent Node, rounds 1–6 |
|---|---|---|---|
| Full | Historical | 25.2474, 30.9209, 26.978, 36.0459, 14.382, 23.946 | 5.3518, 6.2517, 5.3053, 7.0065, 6.1758, 5.7686 |
| Full | Parent | 16.6311, 25.9361, 15.6773, 11.1343, 23.8522, 15.0813 | 4.6533, 5.7179, 5.456, 6.0524, 5.3238, 5.272 |
| Full | Integrated | 3.9658, 3.1462, 3.4331, 3.6193, 3.1903, 3.3405 | 13.6281, 5.3952, 5.3196, 5.2356, 6.2589, 5.4373 |
| Isolated | Historical | 25.9295, 25.3578, 26.7096, 23.2142, 23.6278, 25.6996 | 5.6252, 5.2637, 5.7076, 5.6752, 5.3798, 5.3073 |
| Isolated | Parent | 10.1047, 11.9608, 6.2693, 6.7746, 7.4672, 7.0939 | 5.3312, 5.3898, 5.2731, 5.3471, 5.5318, 5.4364 |
| Isolated | Integrated | 3.1337, 3.2851, 3.2076, 3.1219, 3.2874, 3.2601 | 5.3091, 5.8193, 6.4119, 5.3605, 5.327, 5.4657 |

The longest adjacent Node control for the integrated build was 13.628 µs in full-family round 1. All six rounds are included above. Removing that whole round as a sensitivity check gives full-family raw / adjusted ratios of 0.219 / 0.215 versus the parent and 0.127 / 0.134 versus historical. The integrated build ran faster than both references in each full and isolated round. Absolute timings differ across sessions, so the comparison uses measurements taken in the same round.

## Full-family controls

Times are median milliseconds per invocation. The last two columns show the median paired ratio against the parent, before and after adjusting for each adjacent Node control.

| Case | Input | Historical ms | Parent ms | Integrated ms | Raw | Adjusted |
|---|---:|---:|---:|---:|---:|---:|
| `num-write` | 100,000 | 0.866043 | 0.537144 | 0.50871 | 0.917 | 0.890 |
| `num-write` | 1,000,000 | 7.2251 | 4.08472 | 3.4456 | 0.853 | 0.848 |
| `num-overwrite` | 1,000 | 0.0305254 | 0.00424795 | 0.00194755 | 0.467 | 0.483 |
| `num-read` | 1,000 | 0.0051661 | 0.00148465 | 0.0009324 | 0.630 | 0.619 |
| `num-overwrite` | 100,000 | 2.9109 | 0.282619 | 0.182215 | 0.651 | 0.644 |
| `num-read` | 100,000 | 0.500658 | 0.139914 | 0.0839454 | 0.598 | 0.588 |
| `num-overwrite` | 1,000,000 | 74.8524 | 2.81216 | 1.82414 | 0.651 | 0.649 |
| `num-read` | 1,000,000 | 5.22286 | 1.43364 | 0.848692 | 0.592 | 0.599 |
| `num-push` | 1,000 | 0.0118651 | 0.0101491 | 0.008919 | 0.889 | 0.894 |
| `num-push` | 100,000 | 1.0703 | 0.79901 | 0.683295 | 0.893 | 0.899 |
| `num-push` | 1,000,000 | 9.00236 | 7.1735 | 6.90094 | 0.962 | 0.929 |

<details>
<summary>Per-launch means and adjacent Node controls for the larger growth and other array cases</summary>

| Case and input | Build | SharpTS ms, rounds 1–6 | Node ms, rounds 1–6 |
|---|---|---|---|
| `num-write(100000)` | Historical | 0.867972, 0.924385, 0.864114, 0.890227, 0.840362, 0.847935 | 1.18536, 1.11947, 1.14709, 1.18996, 1.21174, 1.11606 |
| `num-write(100000)` | Parent | 0.521777, 0.55251, 0.51206, 0.519108, 0.569758, 0.570777 | 1.15464, 1.1986, 1.10474, 1.13173, 1.22414, 1.16847 |
| `num-write(100000)` | Integrated | 0.533601, 0.513111, 0.463504, 0.507075, 0.510345, 0.473839 | 1.15877, 1.10497, 1.14209, 1.22127, 1.25867, 1.11587 |
| `num-write(1000000)` | Historical | 7.32252, 7.19079, 7.30724, 7.19799, 7.25222, 7.11248 | 16.3937, 17.0032, 14.5646, 16.2924, 15.8345, 15.597 |
| `num-write(1000000)` | Parent | 4.17646, 4.15686, 4.05251, 4.11693, 3.84133, 4.00927 | 15.6481, 16.4762, 16.167, 16.1295, 15.0194, 16.1514 |
| `num-write(1000000)` | Integrated | 3.68952, 3.5486, 3.22849, 3.45918, 3.27511, 3.43201 | 16.0116, 16.0596, 16.4557, 15.909, 15.9208, 16.3769 |
| `num-overwrite(1000)` | Historical | 0.0342542, 0.0293445, 0.0301765, 0.0308744, 0.0309459, 0.0299022 | 0.0032284, 0.0032252, 0.0032964, 0.003213, 0.0032281, 0.0032442 |
| `num-overwrite(1000)` | Parent | 0.0042643, 0.0043607, 0.0043347, 0.0041426, 0.0039194, 0.0042316 | 0.0032409, 0.0031898, 0.0034183, 0.0033607, 0.0033182, 0.0033274 |
| `num-overwrite(1000)` | Integrated | 0.0019356, 0.0019375, 0.0020387, 0.0019181, 0.0019576, 0.002064 | 0.0032131, 0.0031942, 0.0032642, 0.0032808, 0.0032106, 0.0032243 |
| `num-read(1000)` | Historical | 0.0053933, 0.0052326, 0.0048864, 0.0052189, 0.0048254, 0.0051133 | 0.0010361, 0.0010518, 0.0009582, 0.0009839, 0.0009809, 0.000974 |
| `num-read(1000)` | Parent | 0.001516, 0.0014816, 0.0014773, 0.0014924, 0.0014877, 0.0014782 | 0.0010045, 0.0009787, 0.0009789, 0.0009916, 0.0010041, 0.0010188 |
| `num-read(1000)` | Integrated | 0.0009121, 0.0009298, 0.000935, 0.0009132, 0.0009505, 0.0009798 | 0.0010133, 0.0010002, 0.0010029, 0.0009788, 0.0010094, 0.0009818 |
| `num-overwrite(100000)` | Historical | 3.03326, 2.83596, 3.07077, 2.89384, 2.87202, 2.92795 | 0.342619, 0.324344, 0.333621, 0.329268, 0.323391, 0.320684 |
| `num-overwrite(100000)` | Parent | 0.285514, 0.282131, 0.279282, 0.283106, 0.258057, 0.283604 | 0.313276, 0.328267, 0.314464, 0.312622, 0.320212, 0.330311 |
| `num-overwrite(100000)` | Integrated | 0.186964, 0.181678, 0.180619, 0.180587, 0.182752, 0.188463 | 0.322951, 0.323422, 0.320741, 0.325342, 0.323191, 0.314801 |
| `num-read(100000)` | Historical | 0.501899, 0.500938, 0.477215, 0.500378, 0.474176, 0.509296 | 0.0918525, 0.100096, 0.091547, 0.0910398, 0.100561, 0.0901859 |
| `num-read(100000)` | Parent | 0.140498, 0.139329, 0.139192, 0.139086, 0.140641, 0.141402 | 0.0921023, 0.0904031, 0.0918101, 0.0999194, 0.0900734, 0.0988786 |
| `num-read(100000)` | Integrated | 0.0851673, 0.0828826, 0.0834769, 0.0865312, 0.0839738, 0.0839169 | 0.10534, 0.091466, 0.107335, 0.0922596, 0.0912184, 0.0999362 |
| `num-overwrite(1000000)` | Historical | 74.5128, 75.192, 77.9363, 73.7002, 70.4782, 76.8041 | 3.27503, 3.30825, 3.34729, 3.31768, 3.26703, 3.3267 |
| `num-overwrite(1000000)` | Parent | 2.79971, 2.78641, 2.82461, 2.8606, 2.52034, 2.91839 | 3.42221, 3.1652, 3.33372, 3.28633, 3.17131, 3.13002 |
| `num-overwrite(1000000)` | Integrated | 1.81629, 1.83066, 1.82055, 1.86681, 1.81948, 1.82773 | 3.16595, 3.20596, 3.31036, 3.49565, 3.14534, 3.29017 |
| `num-read(1000000)` | Historical | 5.24484, 5.25152, 5.06169, 5.23395, 4.83988, 5.21176 | 0.927395, 0.906906, 0.90749, 0.904511, 0.938178, 0.958691 |
| `num-read(1000000)` | Parent | 1.43902, 1.42826, 1.41344, 1.44533, 1.39246, 1.4602 | 0.913122, 0.930131, 0.902757, 0.920132, 0.982689, 0.909976 |
| `num-read(1000000)` | Integrated | 0.849822, 0.847562, 0.863456, 0.874929, 0.811309, 0.842363 | 0.908667, 0.915642, 0.926243, 0.908671, 0.917227, 0.949814 |
| `num-push(1000)` | Historical | 0.0117644, 0.012227, 0.0119658, 0.0115779, 0.0115355, 0.0122653 | 0.0053414, 0.0053787, 0.0057797, 0.0057168, 0.0054711, 0.0053052 |
| `num-push(1000)` | Parent | 0.0099997, 0.010074, 0.0102243, 0.0106422, 0.0104095, 0.0094794 | 0.005394, 0.0055109, 0.005572, 0.0054519, 0.0059146, 0.0054911 |
| `num-push(1000)` | Integrated | 0.0089932, 0.0088448, 0.009615, 0.0090238, 0.0087654, 0.0085546 | 0.0053442, 0.0054551, 0.0053736, 0.0053789, 0.0055294, 0.0059203 |
| `num-push(100000)` | Historical | 1.17264, 1.05343, 1.12501, 1.08716, 1.02746, 0.903102 | 1.13956, 1.08123, 1.12161, 1.10457, 1.08915, 1.15645 |
| `num-push(100000)` | Parent | 0.795133, 0.712935, 0.814185, 0.803655, 0.737214, 0.802887 | 1.08238, 1.09577, 1.12312, 1.09402, 1.09744, 1.11979 |
| `num-push(100000)` | Integrated | 0.702208, 0.64352, 0.651806, 0.762761, 0.721619, 0.664382 | 1.08378, 1.08015, 1.08404, 1.0769, 1.0812, 1.1021 |
| `num-push(1000000)` | Historical | 8.86792, 9.29983, 9.04009, 8.96464, 8.18254, 9.18675 | 15.5517, 15.4419, 15.4901, 16.1592, 15.3879, 15.4328 |
| `num-push(1000000)` | Parent | 7.21769, 7.19042, 7.37187, 7.08591, 7.15658, 7.0333 | 15.5768, 16.1928, 15.7232, 16.2837, 16.0123, 15.2066 |
| `num-push(1000000)` | Integrated | 8.45044, 6.73589, 6.88204, 7.59583, 6.72702, 6.91983 | 15.9774, 16.327, 15.8331, 16.2048, 16.2709, 16.0945 |

</details>

## Reproduction and verification

The historical compiler was `0333486bff28be27964a9ab2b7d7733af25c391c`. The parent compiler was `95f46221b43e27504e24933c14af669f42fd9728`, with identical compiler sources at release parent `407eb1f41b3dfed91f48e8b86e207ec15ed819a9`. The integrated compiler and the workload/harness source were `2eb089ed8f0f10e275869e34192ee818036f118e`.

Intel(R) Core(TM) i7-14700T, Windows-11-10.0.29639-SP0, .NET 10.0.15 (SDK 10.0.404), Node v22.23.2. The v3 harness used 100 ms warm-up and 300 ms sampling. All 234 compiled observations and their 234 adjacent Node observations completed successfully. The driver independently checks `1.5 × n × (n − 1)` before and after sampling. An untimed reflection replay invoked each of the four generated functions at all three sizes in every assembly and confirmed all 36 results. The three expected checksums were 1,498,500, 14,999,850,000 and 1,499,998,500,000.

Build each compiler in Release. From the integrated checkout, use the same absolute source path for each compiler and give every DLL a separate output directory. Run each saved DLL with its adjacent runtime configuration and run Node on the original TypeScript source after every compiled launch. Across six rounds the build orders were H→P→I, P→I→H, I→H→P, I→P→H, H→I→P, P→H→I (H historical, P parent, I integrated).

```powershell
$src = (Resolve-Path benchmarks/cross-runtime/scripts/num-arrays.ts).Path
dotnet $compiler --no-tsconfig --compile $src -o $savedDll --verify
$env:SHARPTS_BENCH_WARMUP_MS = '100'
$env:SHARPTS_BENCH_SAMPLE_MS = '300'
Remove-Item Env:SHARPTS_BENCH_CASE,Env:SHARPTS_BENCH_PARAM,Env:SHARPTS_BENCH_LIST_CASES -ErrorAction SilentlyContinue
dotnet $savedDll
node --experimental-strip-types --no-warnings $src
# Set both filters for the isolated rounds.
$env:SHARPTS_BENCH_CASE = 'num-write'
$env:SHARPTS_BENCH_PARAM = '1000'
dotnet $savedDll
node --experimental-strip-types --no-warnings $src
```

| Input | SHA-256 |
|---|---|
| TypeScript driver | `01bb63063cc1bb01e3f76806126c84d3d82956ec4f5812882148ca6293360f0d` |
| Imported timing harness | `bfc17e3b04319d089a596b7eafcf9ca01fd4cedbf7ed200469f2c75c88f7f452` |
| Historical Release compiler | `e1b9528a822cb7c778e7f8c946c2b04c0c529c2adbba116c1725e192b05469af` |
| Historical emitted assembly | `a8420c28bb9a05b4d7955444b88c5a03b883667a6ee319d35e97c56aa9eb2e1e` |
| Parent Release compiler | `b8a91e8add7d982249ea500532a176eeb29bb80464da8d5001d7a7b8491553ee` |
| Parent emitted assembly | `71b2a211e73f73133e502258d0ae3ed8d4667c08662f543bbb81cd84ef367121` |
| Integrated Release compiler | `e4270b3c89406c08726c3bfff5b3e53ab24bfcf0b1328fde8bd2007b8cfad18e` |
| Integrated emitted assembly | `3e50e178023f4745689dad94075413fbce4cdfaa570943702f6ecda74da98ff4` |

## Allocation and generated code

In separate fresh processes we invoked the emitted `numWrite` through a typed delegate, warmed each size four times, and measured five calls with `GC.GetAllocatedBytesForCurrentThread()`. Every build allocated 8,112, 800,112, and 8,000,112 bytes per call at the three sizes. The allocation checks returned the same checksums as the benchmark.

A separate Windows x64 FullOpts disassembly measured 210 bytes for the fill helper and 222 for the sum helper, including their cold exception paths. Both hot loops poll the cancellation flag and execute without a method call. Setting the flag before a zero-length invocation of each linked helper raised the expected `OperationCanceledException`. The timings above used the default tiering configuration.
