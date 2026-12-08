# Interpreter benchmark replay for #3998 and #3999

Across the 44 equally weighted cases, the candidate used 11.8% less time than main and 2.5% more than August. Relative to main, 29 cases improved by over 5%, 13 stayed within 5%, and two took longer. The slower cases were numeric keys at 10,000 iterations (+6.6%) and regex validation at 100 iterations (+15.4%). Both ran faster at larger inputs.

All twelve string cases improved against main. Seven returned to within 5% of August. At 100 iterations, the candidate took 0.344 ms for `indexOf` and 0.099 ms for `includes`, compared with 0.172 ms and 0.066 ms on August. The ten Object.keys cases still took 12–58% longer than August. [String allocation study](interpreter-string-intrinsics-3998.md) · [Object.keys allocation study](interpreter-object-keys-3999.md)

Each Release interpreter ran the same ten unfiltered drivers as Node v22.23.2. The 44 cases use the same driver source as the August build. Each launch used the v3 harness with a 100 ms warm-up and 300 ms sampling target on Windows x64 (Intel Core i7-14700T, .NET SDK 10.0.404, runtime 10.0.15). The order rotated by family and reversed in round two. Each engine ran in a fresh process. A separate invocation of every case, with the timing harness replaced by a call that printed the result, checked all 176 engine/case checksums against Node.

August is `572a2e31b`, main is `21e77db1b`, and the candidate is `b5bac4f50`. The benchmark harness Git blob is `42c613c6909042c6bf7209be21d3372c434bc00d`. Ratios divide the candidate median by the reference median. The family and combined ratios give equal weight to each case in a geometric mean. Counts show cases faster by more than 5%, within 5%, and slower by more than 5%.

| Family | Cases | vs main | Faster/within/slower | vs August | Faster/within/slower |
|---|---:|---:|---:|---:|---:|
| object-keys | 10 | 0.851 | 9/0/1 | 1.225 | 0/0/10 |
| string-intrinsics | 12 | 0.847 | 12/0/0 | 1.121 | 0/7/5 |
| array-destructure | 2 | 0.995 | 0/2/0 | 1.375 | 0/0/2 |
| array-includes | 2 | 0.637 | 2/0/0 | 0.876 | 2/0/0 |
| brainfuck | 3 | 0.892 | 3/0/0 | 1.236 | 0/0/3 |
| date-numeric | 3 | 1.019 | 0/3/0 | 1.445 | 0/0/3 |
| regex | 3 | 0.929 | 1/2/0 | 0.813 | 3/0/0 |
| regex-replace | 3 | 0.994 | 0/3/0 | 1.137 | 0/0/3 |
| regex-validator | 3 | 0.875 | 2/0/1 | 0.524 | 3/0/0 |
| sort | 3 | 0.968 | 0/3/0 | 0.476 | 3/0/0 |
| Combined | 44 | 0.882 | 29/13/2 | 1.025 | 11/7/26 |


## Rechecks of the two slower cases

The 10,000-iteration numeric-key case beat main in two of three isolated pairs with a 2 s warm-up and 2 s sample. August was faster in every pair. [Individual launches and checksums](interpreter-object-keys-3999.md)

Regex validation at 100 iterations also showed mixed results when repeated. Six additional rounds alternated main-first and candidate-first, launching Node immediately after each SharpTS process. They used the original unfiltered driver and the same 100 ms warm-up and 300 ms sample target. The candidate/main ratios were 1.1481, 1.1983, 0.8516, 0.9983, 0.7786 and 0.9796. The median paired ratio was 0.9890, or 0.9902 after normalizing each launch to its adjacent Node run. The larger inputs remained faster at 0.8659 and 0.7400 for 10,000 and 100,000 iterations. All three checksums matched Node.

## Reproduction

Build the three CLI revisions in Release. Run each CLI with `dotnet <SharpTS.dll> --no-tsconfig <driver.ts>` against the same absolute path under `benchmarks/cross-runtime/scripts`. Run Node with `node --experimental-strip-types --no-warnings <driver.ts>`. Clear case and parameter filters. Set `SHARPTS_BENCH_WARMUP_MS=100` and `SHARPTS_BENCH_SAMPLE_MS=300`. Retain the mean from each `BENCH` row. The measured interpreter DLL SHA-256 values were `58fb7aebdf6275c3423666e365248c9e7b312e9ceb9911d9bf3c04e8b8b806be` (August), `8961ab92659324314a92c5452d4ec2b03e7d79b4e02d6ced77281bcff4aeb19d` (main) and `af20fd0c1246788c2a3a5460b431b3b11f785db56a6b2df009119d739a760b15` (candidate).

Start the first family with main, Node, candidate, August. Rotate that order left by one position for each subsequent family in table order. Reverse each family's order for its second round. To verify checksums separately, copy each driver unchanged to a temporary directory. Replace its sole import, `lib/bench.ts`, with the function below, and run each driver once on each engine.

```ts
export function bench(name: string, n: number, fn: () => number, expected?: number): void {
    console.log("CHECK:" + name + ":" + n + ":" + fn());
}
```
## Per-launch means

All timings are milliseconds per invocation, in round order.

| Case | Checksum | August | Main | Candidate | Node |
|---|---:|---|---|---|---|
| `object-keys/object-keys-accessor?n=10000` | 20000 | 6.8968205, 7.0242209, 6.9818186 | 9.3343091, 9.3107152, 9.4454375 | 8.3040865, 8.4448389, 8.1961784 | 0.6715654, 0.6588638, 0.6878091 |
| `object-keys/object-keys-accessor?n=100000` | 200000 | 85.3690875, 85.226775, 85.1817 | 122.433475, 114.664775, 115.5502 | 107.7853125, 102.186775, 104.043 | 6.6060043, 6.5556413, 6.8250636 |
| `object-keys/object-keys-exact?n=10000` | 40000 | 40.55595, 35.2485, 33.9254778 | 44.604875, 44.2862125, 44.40615 | 39.380675, 39.767225, 40.09455 | 0.0580277, 0.0579201, 0.0591982 |
| `object-keys/object-keys-exact?n=100000` | 400000 | 68.0552125, 68.449175, 69.5147875 | 101.4285375, 92.8171375, 98.417625 | 80.77095, 79.5690125, 85.2570625 | 0.4910261, 0.5177364, 0.4919964 |
| `object-keys/object-keys-mutated?n=10000` | 30000 | 7.2705, 7.1858976, 6.9570273 | 9.0376147, 8.9038, 9.3228424 | 8.0420816, 8.2821351, 8.4217139 | 0.0466588, 0.0459491, 0.0466308 |
| `object-keys/object-keys-mutated?n=100000` | 300000 | 90.724075, 84.69635, 87.109675 | 117.344575, 116.1276625, 117.0100125 | 107.5465375, 102.3653875, 104.0952625 | 0.4672761, 0.4654176, 0.4515663 |
| `object-keys/object-keys-numeric?n=10000` | 10000 | 16.0678474, 14.6526095, 19.4125562 | 22.4521357, 24.3421462, 23.8396 | 25.4023917, 25.0170833, 27.3365909 | 1.68795, 1.6923882, 1.6804061 |
| `object-keys/object-keys-numeric?n=100000` | 100000 | 255.36165, 263.089, 271.8941625 | 466.1739, 339.5151286, 508.845825 | 288.6773625, 293.8044875, 372.7542333 | 16.8470056, 16.8841889, 16.8458167 |
| `object-keys/object-keys-proxy?n=10000` | 30000 | 46.6825125, 44.20785, 43.69 | 67.780775, 72.3487, 67.100475 | 54.1981875, 54.2288625, 53.374975 | 8.3099514, 8.2436, 8.2091919 |
| `object-keys/object-keys-proxy?n=100000` | 300000 | 393.3328167, 365.55225, 387.8150333 | 656.640525, 668.723875, 657.040875 | 510.3362, 502.413325, 513.8658 | 84.397275, 82.5919125, 81.3833125 |
| `string-intrinsics/string-includes?n=100` | 50 | 0.0911562, 0.0661938, 0.0644503 | 0.1416094, 0.1208351, 0.1289916 | 0.0992429, 0.0731809, 0.1028914 | 0.001659, 0.0016198, 0.0016531 |
| `string-intrinsics/string-includes?n=10000` | 5000 | 6.3765146, 6.3743271, 6.3655271 | 8.7464057, 8.9659206, 8.9422412 | 6.9245545, 6.8819841, 7.048614 | 0.1639879, 0.1606393, 0.1685368 |
| `string-intrinsics/string-includes?n=100000` | 50000 | 63.4306375, 62.6416125, 62.3824625 | 87.57515, 89.868925, 88.966575 | 70.2030125, 69.133775, 69.9430875 | 1.6489786, 1.6153866, 1.7168674 |
| `string-intrinsics/string-indexof?n=100` | 500 | 0.3380655, 0.1606963, 0.1717328 | 0.4395243, 0.4171247, 0.417016 | 0.3441249, 0.1791257, 0.3830136 | 0.0016771, 0.001634, 0.0016102 |
| `string-intrinsics/string-indexof?n=10000` | 50000 | 6.4348149, 6.4787638, 6.3090938 | 7.63875, 7.640305, 7.5887575 | 6.6430478, 6.67936, 6.7003533 | 0.1681351, 0.1710993, 0.1631417 |
| `string-intrinsics/string-indexof?n=100000` | 500000 | 64.034125, 63.02905, 62.40405 | 75.1424875, 75.6769125, 75.9668625 | 64.8172875, 66.1881, 68.3643375 | 1.6467448, 1.6326652, 1.6986254 |
| `string-intrinsics/string-slice?n=100` | 1450 | 0.07551, 0.0746705, 0.0752891 | 0.0870755, 0.0842665, 0.0837109 | 0.0743803, 0.0737971, 0.0738914 | 0.0003316, 0.0002913, 0.0002984 |
| `string-intrinsics/string-slice?n=10000` | 145000 | 7.2347548, 7.037914, 7.0420977 | 8.3166757, 8.1576865, 8.1748189 | 7.095593, 7.1647881, 7.1416721 | 0.0435746, 0.0413904, 0.0422959 |
| `string-intrinsics/string-slice?n=100000` | 1450000 | 73.2672375, 70.2623, 70.9456 | 82.3588125, 82.5772625, 81.4007375 | 71.368225, 72.7147125, 72.092675 | 0.4275898, 0.4227501, 0.4246463 |
| `string-intrinsics/string-substring?n=100` | 1450 | 0.0747994, 0.0745257, 0.0714904 | 0.0835214, 0.088235, 0.0834494 | 0.0738139, 0.074926, 0.0744153 | 0.0003117, 0.0003472, 0.0003506 |
| `string-intrinsics/string-substring?n=10000` | 145000 | 7.2853952, 7.263181, 6.9964047 | 8.1426514, 8.1865838, 8.5014111 | 7.1080302, 7.1231953, 7.2984119 | 0.0514142, 0.0521206, 0.0522844 |
| `string-intrinsics/string-substring?n=100000` | 1450000 | 72.87135, 72.3481, 70.876225 | 82.7015875, 81.553675, 81.4369875 | 72.6046875, 72.538875, 72.0484875 | 0.5535814, 0.5215068, 0.5438471 |
| `array-destructure/array-destructure?n=10000` | 30000 | 25.2591333, 25.4074917, 23.3532154 | 37.7674125, 34.3207333, 30.06937 | 33.4388444, 40.43095, 33.5348556 | 0.007896, 0.0079472, 0.0078748 |
| `array-destructure/array-destructure?n=100000` | 300000 | 50.9397875, 53.2816375, 52.183975 | 73.2061, 75.543725, 73.3169875 | 73.78735, 75.5054, 74.3047375 | 0.0993032, 0.0995883, 0.0984791 |
| `array-includes/array-includes?n=1000` | 255 | 1.9279269, 2.2909756, 4.1868125 | 3.874259, 4.077727, 3.8603859 | 2.0719621, 2.1750239, 3.5402788 | 0.0683128, 0.072768, 0.0679556 |
| `array-includes/array-includes?n=10000` | 255 | 7.9506684, 7.3659707, 9.00535 | 8.8459971, 8.8772235, 9.1141758 | 6.4211787, 6.07837, 7.0718442 | 0.6655412, 0.6792602, 0.6695473 |
| `brainfuck/brainfuck?n=50` | 250 | 54.951175, 57.42395, 55.0109 | 70.8646125, 70.30045, 69.405275 | 62.294025, 63.17805, 61.6623375 | 0.2587927, 0.2478818, 0.2337096 |
| `brainfuck/brainfuck?n=500` | 196 | 474.73672, 486.6068, 471.59112 | 694.1696667, 694.3662, 690.6702333 | 626.535, 620.336025, 613.8781 | 1.3582367, 1.390556, 1.3745498 |
| `brainfuck/brainfuck?n=5000` | 168 | 4775.8009, 4861.6338, 4790.8184 | 6832.8211, 6885.869, 6777.9804 | 6119.1445, 6163.2816, 6021.9054 | 22.6299786, 22.8152286, 23.9212154 |
| `date-numeric/date-numeric?n=100` | 4950 | 0.1187072, 0.2831232, 0.2560449 | 0.430327, 0.4243083, 0.4541908 | 0.4440044, 0.4310371, 0.4191889 | 0.0011703, 0.0011824, 0.0011691 |
| `date-numeric/date-numeric?n=10000` | 49995000 | 4.9920475, 6.2084061, 5.0684167 | 7.2353619, 6.7712022, 6.5379413 | 7.2017357, 7.0788488, 6.7588067 | 0.1095436, 0.1125687, 0.108419 |
| `date-numeric/date-numeric?n=100000` | 4999950000 | 50.4636375, 47.5789375, 47.3197375 | 61.7931625, 60.26385, 60.4218 | 63.02825, 61.1098, 60.7619 | 1.1188699, 1.1871047, 1.1342808 |
| `regex/regex?n=100` | 3401 | 0.2588766, 0.2528434, 0.2614884 | 0.2536307, 0.2461062, 0.1194857 | 0.1126868, 0.2095503, 0.237441 | 0.0178854, 0.0179058, 0.017969 |
| `regex/regex?n=1000` | 34001 | 0.4734237, 0.4691069, 0.4830275 | 0.3460785, 0.3442304, 0.3160377 | 0.3194149, 0.337349, 0.3427747 | 0.1934628, 0.1916114, 0.1927746 |
| `regex/regex?n=10000` | 340001 | 3.1862326, 3.3798303, 3.375882 | 3.2760326, 3.2740413, 3.2442323 | 3.1287115, 3.1432635, 3.377082 | 2.5818316, 2.5282558, 2.5716769 |
| `regex-replace/regex-replace?n=100` | 2300 | 0.8088441, 0.6944572, 0.8169755 | 0.8637336, 0.9045627, 0.8694806 | 0.8402506, 0.8793439, 0.8620716 | 0.0110255, 0.0108016, 0.0108635 |
| `regex-replace/regex-replace?n=10000` | 230000 | 25.5329083, 25.2096417, 26.335725 | 29.6746091, 28.9624182, 27.9357182 | 29.0241273, 28.9453182, 28.9977455 | 1.0508629, 1.0534972, 1.0879728 |
| `regex-replace/regex-replace?n=100000` | 2300000 | 376.8396167, 399.4370667, 375.6416167 | 457.97476, 465.25196, 461.8597 | 454.4434, 457.10942, 464.4578 | 10.3247367, 10.3924207, 10.33828 |
| `regex-validator/regex-validator?n=100` | 100 | 0.5666372, 0.4426656, 0.4522956 | 0.2643208, 0.2943779, 0.3114075 | 0.2831825, 0.3395742, 0.412781 | 0.0014063, 0.0015385, 0.0015206 |
| `regex-validator/regex-validator?n=10000` | 10000 | 23.7767385, 20.4140467, 21.4276067 | 12.1554308, 12.0786308, 12.0252538 | 9.7574935, 9.2287424, 14.5626667 | 0.1415292, 0.1469036, 0.1468331 |
| `regex-validator/regex-validator?n=100000` | 100000 | 301.8981143, 339.0407286, 345.3561714 | 206.0644125, 198.4965625, 198.0518875 | 142.8475125, 142.564775, 139.2074375 | 1.4470389, 1.4617291, 1.4868277 |
| `sort/sort?n=100` | 2204604455 | 0.2461331, 0.2374699, 0.3007156 | 0.1195135, 0.1099652, 0.1569975 | 0.122148, 0.113922, 0.0933779 | 0.0094922, 0.0092039, 0.0087142 |
| `sort/sort?n=1000` | 2149745202 | 0.7526318, 0.6881968, 1.4715176 | 0.5218432, 0.5119462, 0.8196781 | 0.5730105, 0.5059184, 0.4429563 | 0.2187566, 0.2162367, 0.2143564 |
| `sort/sort?n=10000` | 2147240973 | 15.084015, 15.0283238, 14.8575048 | 5.344807, 5.3154754, 5.2424707 | 5.2684018, 5.0895712, 5.2121121 | 2.9829733, 3.0823847, 2.9290165 |
