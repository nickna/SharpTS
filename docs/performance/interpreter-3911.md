# Interpreter and worker measurements

This report accompanies the [performance investigation](performance-3911.md). It covers [dense queues](https://github.com/nickna/SharpTS/issues/3901), [interpreter overhead](https://github.com/nickna/SharpTS/issues/3905), [worker module paths](https://github.com/nickna/SharpTS/issues/3898) and [termination promises](https://github.com/nickna/SharpTS/issues/3912).

The ordinary push path stopped creating redundant descriptors. Every eligible shift then used the dense branch. Shared interpreter changes reduced allocations in all four direct probes against main. A substantial gap remained against August in the 44-case replay. [Filtered follow-up measurements](#filtered-follow-up-measurements) on the integrated revision confirmed a sort slowdown and identified extra descriptor allocations during slice. The large regex gap varied sharply between runs. A [follow-up change](#follow-up-change-to-indexed-reads) removed the descriptor allocations for present data slots. The diagnostic 44-case replay here predates that change. See the [final paired replay](cohort-3911.md) for the complete candidate.

Windows x64 on Intel64 Family 6 Model 183 Stepping 1, .NET SDK 10.0.404, Node 22.23.2 and Bun 1.4.2. All timings are diagnostic. Other builds and tests used the same machine. Launch-to-launch variation is large, especially in the first round. Avoid interpreting small differences as regressions or gains.

The main baseline is `f1486235bac8b1242dc28762b3efe7fadb81f47e`. Its only change since November `5bb1e8eb975ab96e0e0f5527a0e4fda1443d2738` was the CI setup-dotnet action update. The historical baseline is August `572a2e31be0e2a09be0138bc44501b34d6245b51`. Here and in the historical tables, candidate means an intermediate Release build with the interpreter hot-path changes. Compiler and worker feature detection changes continued after this build.

Intermediate interpreter binary SHA-256 `0015d6efaa0322471c310eba803cc76bd2de29a0167282a815547ac86506baf1`.

## Allocation and revision boundaries

The probe extracts the named function verbatim from each current driver, parses and checks it once, then invokes its interpreter binding directly. Each fresh process warms and measures 50 calls per case, or 3 calls each for shift. Every invocation checks its result. Bytes are current-thread deltas divided by calls. Tiered compilation is disabled in the direct probes. The three rounds alternate revision order.

| Revision | Probe | ms per invocation, launches (median) | Median bytes | Checksum |
| --- | --- | --- | --- | --- |
| 71998f8f1 | scanIncludes(1000) | 3.46105, 2.12701, 1.98599 (2.12701) | 459,767 | 255 |
| 71998f8f1 | dateNumericLoop(100) | 0.1133, 0.15348, 0.09859 (0.1133) | 33,458 | 4950 |
| 71998f8f1 | boundedArithmetic(1000) | 0.6079, 0.44907, 0.41004 (0.44907) | 289,136 | 40748 |
| 71998f8f1 | shiftDrain(1000) | 4.08213, 1.53543, 1.47053 (1.53543) | 887,304 | 499500 |
| 6942894c6 | scanIncludes(1000) | 2.41964, 2.36757, 2.19302 (2.36757) | 463,063 | 255 |
| 6942894c6 | dateNumericLoop(100) | 0.13792, 0.10883, 0.19335 (0.13792) | 36,722 | 4950 |
| 6942894c6 | boundedArithmetic(1000) | 0.49033, 0.54309, 0.4954 (0.4954) | 321,200 | 40748 |
| 6942894c6 | shiftDrain(1000) | 4.0007, 3.11607, 1.7786 (3.11607) | 951,368 | 499500 |
| f30d0cc09 | scanIncludes(1000) | 2.86875, 2.49262, 2.18163 (2.49262) | 506,279 | 255 |
| f30d0cc09 | dateNumericLoop(100) | 0.15826, 0.13902, 0.13927 (0.13927) | 63,650 | 4950 |
| f30d0cc09 | boundedArithmetic(1000) | 0.86696, 0.61293, 0.72761 (0.72761) | 585,728 | 40748 |
| f30d0cc09 | shiftDrain(1000) | 3.59633, 3.26377, 4.03243 (3.59633) | 1,495,896 | 499500 |
| 60e8982cd | scanIncludes(1000) | 2.69276, 2.59428, 3.32903 (2.69276) | 524,471 | 255 |
| 60e8982cd | dateNumericLoop(100) | 0.26091, 0.30759, 0.15576 (0.26091) | 86,570 | 4950 |
| 60e8982cd | boundedArithmetic(1000) | 0.80688, 0.75007, 0.76929 (0.76929) | 754,192 | 40748 |
| 60e8982cd | shiftDrain(1000) | 3.82787, 2.89227, 2.35997 (2.89227) | 1,832,472 | 499500 |
| 6aeae6186 | scanIncludes(1000) | 2.80933, 2.63432, 2.56571 (2.63432) | 599,458 | 255 |
| 6aeae6186 | dateNumericLoop(100) | 0.32718, 0.27416, 0.26182 (0.27416) | 88,243 | 4950 |
| 6aeae6186 | boundedArithmetic(1000) | 0.83916, 0.78776, 0.87883 (0.83916) | 762,208 | 40748 |
| 6aeae6186 | shiftDrain(1000) | 3.80647, 2.7079, 2.52187 (2.7079) | 1,993,381 | 499500 |
| 90cc646a9 | scanIncludes(1000) | 5.40517, 5.0548, 5.48687 (5.40517) | 1,872,290 | 255 |
| 90cc646a9 | dateNumericLoop(100) | 0.37171, 0.16254, 0.19921 (0.19921) | 88,243 | 4950 |
| 90cc646a9 | boundedArithmetic(1000) | 0.84979, 0.77412, 0.69916 (0.77412) | 762,208 | 40748 |
| 90cc646a9 | shiftDrain(1000) | 868.79, 862.7, 724.498 (862.7) | 578,714,000 | 499500 |
| main | scanIncludes(1000) | 6.65264, 5.57283, 5.25795 (5.57283) | 2,270,728 | 255 |
| main | dateNumericLoop(100) | 0.88573, 0.37848, 0.24616 (0.37848) | 122,651 | 4950 |
| main | boundedArithmetic(1000) | 3.20019, 1.32105, 1.33209 (1.33209) | 1,098,936 | 40748 |
| main | shiftDrain(1000) | 799.005, 549.561, 559.472 (559.472) | 532,185,224 | 499500 |
| candidate | scanIncludes(1000) | 3.13941, 3.92205, 3.71715 (3.71715) | 900,267 | 255 |
| candidate | dateNumericLoop(100) | 0.1908, 0.33668, 0.28871 (0.28871) | 65,035 | 4950 |
| candidate | boundedArithmetic(1000) | 1.10843, 1.16464, 0.72177 (1.10843) | 602,920 | 40748 |
| candidate | shiftDrain(1000) | 4.84987, 3.23047, 5.22917 (4.84987) | 2,372,312 | 499500 |

The adjacent `6aeae6186` → `90cc646a9` pair isolates indexed descriptor bookkeeping. The latter routed indexed writes through inherited descriptor checks. The ordinary push path began storing redundant default flags. Every subsequent shift failed the dense guard and walked the remaining properties. Includes also spent more time and memory constructing its input. Date and arithmetic allocations stayed unchanged across this boundary. The storage regression test checks the dense guard before each of 1,000 shifts and verifies that changing a descriptor disables the optimization.

A separate `f30d0cc09` → `60e8982cd` boundary added lexical reservation for temporal dead zones, including declaration enumeration per expression-only loop block. Allocation rose in Date, arithmetic and drain. The earlier `71998f8f1` → `6942894c6` pair introduced shared async member-reference lookup. It is included as a control. These adjacent comparisons isolate specific costs and do not establish a single first bad commit for all 44 cases. The candidate avoids declaration enumeration in expression-only blocks, reuses the lexical assignment target, and skips the async lookup frame for synchronous named calls.

## Queue and common interpreter controls

The unchanged November v3 drivers use 100 ms warm-up and 300 ms sampling with their normal minimum sample and slow-case rules. Each cell gives three fresh-process launch means in milliseconds per invocation and their median in parentheses. Main, Node and the candidate interpreter alternated order across rounds. Queue and arithmetic validate expected results in the harness. The allocation probes and the separate Node comparison validate the remaining controls.

| Case | main | candidate | Node |
| --- | --- | --- | --- |
| array-shift-drain(1000) | 470.998, 381.797, 305.444 (381.797) | 43.07, 25.0551, 14.5061 (25.0551) | 0.143412, 0.101673, 0.101288 (0.101673) |
| array-unshift-build(1000) | 2.86069, 2.13923, 2.18396 (2.18396) | 10.4066, 8.41797, 2.8645 (8.41797) | 0.168723, 0.114477, 0.148459 (0.148459) |
| array-alternating-queue(1000) | 74.3428, 43.7531, 43.2524 (43.7531) | 34.1064, 2.1508, 1.83611 (2.1508) | 0.0381119, 0.0183355, 0.0243351 (0.0243351) |
| array-shift-drain(2500) | 2907.89, 2083.92, 2587.97 (2587.97) | 71.8723, 7.47431, 8.15751 (8.15751) | 0.466248, 0.251297, 0.344942 (0.344942) |
| array-unshift-build(2500) | 3.6217, 5.88772, 4.07306 (4.07306) | 18.3727, 3.19824, 3.87298 (3.87298) | 0.745023, 0.469504, 0.630729 (0.630729) |
| array-alternating-queue(2500) | 114.581, 134.396, 138.004 (134.396) | 20.2059, 5.71388, 5.38645 (5.71388) | 0.075903, 0.0566695, 0.0495455 (0.0566695) |
| array-shift-drain(5000) | 12991.7, 6823.92, 6313.99 (6823.92) | 30.3209, 13.2502, 12.1959 (13.2502) | 0.852965, 0.473783, 0.461965 (0.473783) |
| array-unshift-build(5000) | 13.4952, 6.96205, 6.034 (6.96205) | 10.2501, 7.15142, 7.53437 (7.53437) | 2.93388, 1.32953, 1.57414 (1.57414) |
| array-alternating-queue(5000) | 342.934, 160.57, 149.125 (160.57) | 18.9712, 13.565, 11.9297 (13.565) | 0.155751, 0.100845, 0.0744168 (0.100845) |
| array-shift-drain(10000) | 60697.3, 52568.5, 25999.3 (52568.5) | 60.0725, 36.6181, 31.843 (36.6181) | 1.36848, 1.04999, 0.878195 (1.04999) |
| array-unshift-build(10000) | 25.6787, 17.6476, 15.2158 (17.6476) | 33.9239, 15.48, 16.1237 (16.1237) | 12.9377, 7.63592, 7.85992 (7.85992) |
| array-alternating-queue(10000) | 759.871, 378.825, 327.655 (378.825) | 31.7965, 24.4287, 24.0664 (24.4287) | 0.322397, 0.306994, 0.202189 (0.306994) |
| array-includes(1000) | 21.4811, 57.8282, 22.6579 (22.6579) | 17.8944, 33.4786, 21.0868 (21.0868) | 0.198958, 0.43625, 0.191173 (0.198958) |
| array-includes(10000) | 37.5329, 150.805, 98.0829 (98.0829) | 46.2369, 116.229, 74.6331 (74.6331) | 2.03335, 1.83735, 1.50267 (1.83735) |
| date-numeric(100) | 1.25487, 1.4321, 1.46624 (1.4321) | 1.20263, 1.44307, 0.940244 (1.20263) | 0.0019707, 0.0052427, 0.0023695 (0.0023695) |
| date-numeric(10000) | 42.1494, 76.3323, 20.679 (42.1494) | 11.1441, 27.78, 18.3423 (18.3423) | 0.147459, 0.353026, 0.180398 (0.180398) |
| date-numeric(100000) | 149.17, 228.558, 187.809 (187.809) | 158.082, 174.746, 164.53 (164.53) | 1.58352, 2.17517, 2.16117 (2.16117) |
| bounded-arithmetic(1000) | 7.66873, 11.7452, 7.11231 (7.66873) | 3.35032, 6.39213, 4.56537 (4.56537) | 0.0004945, 0.0009736, 0.0007439 (0.0007439) |
| bounded-arithmetic(10000) | 37.7473, 64.9985, 17.8733 (37.7473) | 13.2244, 27.7306, 40.364 (27.7306) | 0.0075572, 0.016763, 0.0141115 (0.0141115) |
| bounded-arithmetic(100000) | 148.065, 143.013, 121.787 (143.013) | 66.636, 79.3309, 86.1629 (79.3309) | 0.107561, 0.224781, 0.146621 (0.146621) |

## Unchanged August cohort

The cohort intersects the August and November snapshot IDs and requires unchanged driver and dependencies except lib/bench.ts. All ten qualifying drivers import only that harness. Both interpreters use the same November v3 sources and budgets as above. The million-element string case has no August measurement and is excluded. August, Node and the candidate interpreter alternate order by round. Independent one-call checksum checks replace the timing harness in a temporary copy and compare each result against Node.

| Case | August | candidate | Node | Candidate / August |
| --- | --- | --- | --- | --- |
| array-destructure(10000) | 130.435, 74.0196, 47.4001 (74.0196) | 211.939, 176.053, 182.502 (182.502) | 0.052134, 0.0384257, 0.014334 (0.0384257) | 2.466 |
| array-destructure(100000) | 292.835, 169.271, 99.907 (169.271) | 442.543, 362.621, 315.432 (362.621) | 0.399471, 0.397484, 0.208808 (0.397484) | 2.142 |
| array-includes(1000) | 22.6595, 18.0863, 6.61019 (18.0863) | 16.626, 18.0485, 7.55041 (16.626) | 0.195023, 0.181241, 0.11401 (0.181241) | 0.919 |
| array-includes(10000) | 67.6152, 28.3589, 12.5783 (28.3589) | 165.498, 100.075, 23.3251 (100.075) | 1.5862, 1.74889, 0.865526 (1.5862) | 3.529 |
| brainfuck(50) | 193.969, 106.55, 74.0171 (106.55) | 281.48, 240.231, 170.064 (240.231) | 0.464411, 0.470527, 0.388246 (0.464411) | 2.255 |
| brainfuck(500) | 1720.84, 1241.58, 820.655 (1241.58) | 1895.32, 2132.63, 1490 (1895.32) | 4.39637, 3.67063, 3.03289 (3.67063) | 1.527 |
| brainfuck(5000) | 13039.8, 9444.48, 7096.06 (9444.48) | 20685.8, 21045.2, 13468.3 (20685.8) | 47.3109, 37.9685, 30.0067 (37.9685) | 2.190 |
| date-numeric(100) | 1.05834, 0.478642, 0.310059 (0.478642) | 1.80006, 0.556795, 0.485758 (0.556795) | 0.0051606, 0.0015551, 0.0015405 (0.0015551) | 1.163 |
| date-numeric(10000) | 17.6007, 8.2168, 7.10186 (8.2168) | 79.752, 10.0543, 10.8155 (10.8155) | 0.758216, 0.143958, 0.166399 (0.166399) | 1.316 |
| date-numeric(100000) | 203.608, 70.4805, 65.951 (70.4805) | 204.475, 111.206, 91.8743 (111.206) | 3.70668, 1.73999, 1.43678 (1.73999) | 1.578 |
| object-keys-accessor(10000) | 19.0079, 9.4923, 9.11459 (9.4923) | 48.1401, 18.4415, 22.5635 (22.5635) | 3.44009, 1.49427, 0.867633 (1.49427) | 2.377 |
| object-keys-accessor(100000) | 263.198, 157.2, 125.737 (157.2) | 528.857, 377.584, 225.261 (377.584) | 27.5401, 12.7208, 8.15164 (12.7208) | 2.402 |
| object-keys-exact(10000) | 100.785, 49.825, 47.8034 (49.825) | 181.11, 109.323, 74.153 (109.323) | 0.272571, 0.083913, 0.0929482 (0.0929482) | 2.194 |
| object-keys-exact(100000) | 233.272, 111.228, 92.3381 (111.228) | 656.665, 206.873, 209.999 (209.999) | 2.36946, 0.849356, 0.675102 (0.849356) | 1.888 |
| object-keys-mutated(10000) | 20.1728, 9.68239, 9.05283 (9.68239) | 38.5825, 19.4552, 20.6103 (20.6103) | 0.314297, 0.0668639, 0.0728016 (0.0728016) | 2.129 |
| object-keys-mutated(100000) | 266.671, 175.688, 131.507 (175.688) | 538.878, 337.617, 251.242 (337.617) | 2.92099, 0.921162, 0.600313 (0.921162) | 1.922 |
| object-keys-numeric(10000) | 45.866, 26.1473, 25.2104 (26.1473) | 108.473, 41.3017, 34.4335 (41.3017) | 8.12497, 2.59725, 2.57458 (2.59725) | 1.580 |
| object-keys-numeric(100000) | 803.642, 513.334, 364.846 (513.334) | 1346.09, 666.218, 727.542 (727.542) | 67.8393, 30.3027, 22.4436 (30.3027) | 1.417 |
| object-keys-proxy(10000) | 109.538, 54.553, 55.3965 (55.3965) | 226.729, 95.5949, 102.698 (102.698) | 31.1643, 12.2092, 11.0802 (12.2092) | 1.854 |
| object-keys-proxy(100000) | 1562.93, 686.036, 602.692 (686.036) | 2166.89, 1204.9, 1134.91 (1204.9) | 286.994, 137.179, 107.992 (137.179) | 1.756 |
| regex-replace(100) | 3.77878, 1.75572, 1.26232 (1.75572) | 5.03085, 7.04147, 1.74948 (5.03085) | 0.0381387, 0.0195509, 0.0130364 (0.0195509) | 2.865 |
| regex-replace(10000) | 94.1165, 42.9046, 33.4131 (42.9046) | 116.638, 90.9709, 39.0978 (90.9709) | 4.41299, 1.83135, 1.29964 (1.83135) | 2.120 |
| regex-replace(100000) | 1274.08, 871.015, 625.453 (871.015) | 1446.23, 1032.34, 748.199 (1032.34) | 38.2853, 18.0622, 12.6127 (18.0622) | 1.185 |
| regex-validator(100) | 2.19225, 0.885514, 0.774436 (0.885514) | 3.5989, 1.70835, 1.48268 (1.70835) | 0.0059497, 0.0024907, 0.0021955 (0.0024907) | 1.929 |
| regex-validator(10000) | 57.386, 27.4494, 27.8516 (27.8516) | 92.9381, 57.449, 39.9974 (57.449) | 0.576562, 0.257964, 0.208029 (0.257964) | 2.063 |
| regex-validator(100000) | 961.1, 585.075, 468.757 (585.075) | 2069.57, 1096.76, 1039.11 (1096.76) | 5.21087, 2.50718, 2.06121 (2.50718) | 1.875 |
| regex(100) | 0.615979, 0.443983, 0.295555 (0.443983) | 1.2139, 0.716137, 0.224615 (0.716137) | 0.0710245, 0.0385811, 0.0252642 (0.0385811) | 1.613 |
| regex(1000) | 2.18304, 0.613639, 0.438725 (0.613639) | 12.5252, 5.30215, 0.456434 (5.30215) | 0.586459, 0.302903, 0.27405 (0.302903) | 8.641 |
| regex(10000) | 7.24125, 8.72831, 3.95767 (7.24125) | 9.19494, 5.36612, 4.3871 (5.36612) | 7.70604, 4.65618, 3.54798 (4.65618) | 0.741 |
| sort(100) | 1.24543, 0.451438, 0.412216 (0.451438) | 1.28511, 1.11575, 0.792185 (1.11575) | 0.046244, 0.0127699, 0.0135785 (0.0135785) | 2.472 |
| sort(1000) | 6.27192, 1.78726, 1.10399 (1.78726) | 26.393, 11.2265, 6.52809 (11.2265) | 0.920529, 0.284145, 0.3097 (0.3097) | 6.281 |
| sort(10000) | 45.3203, 24.0026, 18.8624 (24.0026) | 83.5449, 48.7382, 44.5668 (48.7382) | 12.9678, 3.76378, 4.06959 (4.06959) | 2.031 |
| string-includes(100) | 0.953415, 0.401076, 0.0906554 (0.401076) | 2.53141, 0.513796, 0.323637 (0.513796) | 0.0048663, 0.002326, 0.002033 (0.002326) | 1.281 |
| string-includes(10000) | 24.2251, 8.98841, 8.21957 (8.98841) | 59.9645, 17.8632, 15.3943 (17.8632) | 0.781779, 0.223543, 0.195451 (0.223543) | 1.987 |
| string-includes(100000) | 205.602, 102.683, 86.9262 (102.683) | 293.241, 195.713, 144.963 (195.713) | 4.25659, 2.24794, 2.01858 (2.24794) | 1.906 |
| string-indexof(100) | 1.16915, 0.529443, 0.380984 (0.529443) | 2.365, 1.0218, 0.696873 (1.0218) | 0.0066367, 0.0021436, 0.0020562 (0.0021436) | 1.930 |
| string-indexof(10000) | 19.7933, 9.33716, 8.13951 (9.33716) | 45.7004, 13.7957, 12.2102 (13.7957) | 0.458903, 0.222, 0.200973 (0.222) | 1.478 |
| string-indexof(100000) | 224.684, 90.0433, 83.5364 (90.0433) | 222.061, 138.864, 121.868 (138.864) | 4.43179, 2.29295, 2.0136 (2.29295) | 1.542 |
| string-slice(100) | 0.327872, 0.127574, 0.0910906 (0.127574) | 5.04751, 0.175066, 0.143711 (0.175066) | 0.0012983, 0.0004747, 0.0003897 (0.0004747) | 1.372 |
| string-slice(10000) | 22.4429, 10.1069, 9.16055 (10.1069) | 38.3607, 15.3723, 13.5264 (15.3723) | 0.161655, 0.0643607, 0.0547089 (0.0643607) | 1.521 |
| string-slice(100000) | 308.67, 108.438, 93.4258 (108.438) | 362.499, 158.273, 139.365 (158.273) | 1.49657, 0.584991, 0.53907 (0.584991) | 1.460 |
| string-substring(100) | 0.226365, 0.11393, 0.0912762 (0.11393) | 10.146, 0.19002, 0.149025 (0.19002) | 0.001357, 0.0005508, 0.0004298 (0.0005508) | 1.668 |
| string-substring(10000) | 21.5717, 9.59023, 8.85219 (9.59023) | 35.6004, 16.0473, 13.572 (16.0473) | 0.166499, 0.0725041, 0.0682627 (0.0725041) | 1.673 |
| string-substring(100000) | 260.579, 105.545, 98.0633 (105.545) | 258.617, 163.867, 134.602 (163.867) | 1.67144, 0.71441, 0.625341 (0.71441) | 1.553 |

44/44 complete candidate/August pairs. Geometric mean elapsed ratio 1.877. 2 faster by over 5%, 0 within 5%, 42 slower by over 5%.

## Workers

The interpreter completed three unfiltered launches of `worker-allocation-boundaries` with all 18 built-in checksum validations per launch on an early build with lexical module paths. The independent `worker-lifecycle` probe retains the production `runLifecycle` implementation and prints each aggregate. Node, Bun, interpreted SharpTS and the saved compiled program all returned 2, 4 and 8. Some earlier Bun versions returned 1, 2 and 4, so the benchmark accepts numeric exit codes 0 and 1.

| Case | Interpreter launch means (median) |
| --- | --- |
| allocation-partitions-serial-1(8192) | 232.207, 89.6332, 151.974 (151.974) |
| allocation-partitions-workers-1(8192) | 59.9263, 53.148, 50.9267 (53.148) |
| allocation-partitions-serial-1(8193) | 54.3563, 54.8073, 65.8526 (54.8073) |
| allocation-partitions-workers-1(8193) | 58.5928, 55.0281, 122.938 (58.5928) |
| allocation-partitions-serial-1(20000) | 123.082, 132.002, 169.767 (132.002) |
| allocation-partitions-workers-1(20000) | 143.398, 138.657, 154.728 (143.398) |
| allocation-partitions-serial-2(8192) | 96.0226, 86.1351, 98.2462 (96.0226) |
| allocation-partitions-workers-2(8192) | 74.2774, 84.8471, 74.5209 (74.5209) |
| allocation-partitions-serial-2(8193) | 104.126, 99.6168, 257.128 (104.126) |
| allocation-partitions-workers-2(8193) | 96.6602, 74.2206, 189.378 (96.6602) |
| allocation-partitions-serial-2(20000) | 263.964, 215.762, 324.72 (263.964) |
| allocation-partitions-workers-2(20000) | 192.898, 160.652, 176.268 (176.268) |
| allocation-partitions-serial-4(8192) | 204.12, 174.041, 256.257 (204.12) |
| allocation-partitions-workers-4(8192) | 200.763, 112.645, 216.807 (200.763) |
| allocation-partitions-serial-4(8193) | 285.137, 187.654, 648.855 (285.137) |
| allocation-partitions-workers-4(8193) | 212.844, 106.921, 372.823 (212.844) |
| allocation-partitions-serial-4(20000) | 544.124, 797.027, 1537.01 (797.027) |
| allocation-partitions-workers-4(20000) | 330.627, 698.682, 872.269 (698.682) |

## Interpreter sort decomposition

The separate direct profile at 1,000 elements uses the declarations from sort.ts. Setup creates the seeded inputs outside timed sorts. Slice and sort each get the same unsorted input on every invocation. The simple comparator probe calls the actual internal fast path via a bound delegate on the same arrow shapes. The ordinary arrow calls are a separate control. The aggregate checksum is 2,149,745,202 on all builds and Node. Three process launches alternate revision order with tiering disabled. Each process warms and measures eight invocations of each constructor and sort, 50 slices, 10,000 ordinary calls and 100,000 simple comparator calls.

| Revision | Stage | ms per call (median) | Median bytes |
| --- | --- | --- | --- |
| August | makeNumbers | 3.0264, 3.40799, 2.78746 (3.0264) | 1,207,525 |
| August | makeRecords | 3.56422, 3.71132, 2.9147 (3.56422) | 1,575,525 |
| August | copyNumbers | 0.260474, 0.197434, 0.188166 (0.197434) | 86,080 |
| August | copyRecords | 0.204216, 0.14613, 0.171386 (0.171386) | 62,080 |
| August | numeric | 0.00044807, 0.00021944, 0.00035322 (0.00035322) | 400 |
| August | record | 0.00070433, 0.00056887, 0.00055065 (0.00056887) | 400 |
| August | sortNumbers | 2.17064, 1.66342, 1.53601 (1.66342) | 164,773 |
| August | sortRecords | 2.49331, 2.13152, 2.07777 (2.13152) | 140,696 |
| August | simple-numeric | 9.109e-05, 0.00011695, 6.844e-05 (9.109e-05) | 0 |
| August | simple-record | 0.00015543, 0.00017904, 0.00017302 (0.00017302) | 0 |
| main | makeNumbers | 5.25454, 7.23861, 6.29359 (6.29359) | 3,207,294 |
| main | makeRecords | 6.32622, 9.01716, 8.30314 (8.30314) | 3,591,294 |
| main | copyNumbers | 0.258448, 0.201562, 0.357704 (0.258448) | 135,408 |
| main | copyRecords | 0.23339, 0.15541, 0.227608 (0.227608) | 135,408 |
| main | numeric | 0.00054898, 0.00059613, 0.00059084 (0.00059084) | 744 |
| main | record | 0.00057237, 0.00071491, 0.00093377 (0.00071491) | 744 |
| main | sortNumbers | 1.09666, 1.36239, 1.31439 (1.31439) | 215,080 |
| main | sortRecords | 2.9502, 3.2791, 3.99397 (3.2791) | 215,080 |
| main | simple-numeric | 0.00010386, 0.00010579, 9.723e-05 (0.00010386) | 0 |
| main | simple-record | 0.00019779, 0.00028217, 0.00019831 (0.00019831) | 0 |
| candidate | makeNumbers | 4.06444, 3.69221, 3.2295 (3.69221) | 1,292,208 |
| candidate | makeRecords | 4.34029, 3.92645, 3.22487 (3.92645) | 1,676,208 |
| candidate | copyNumbers | 0.144016, 0.258414, 0.196676 (0.196676) | 135,384 |
| candidate | copyRecords | 0.145336, 0.222628, 0.270572 (0.222628) | 135,384 |
| candidate | numeric | 0.00085718, 0.00041209, 0.00044935 (0.00044935) | 752 |
| candidate | record | 0.00108073, 0.00108033, 0.00113433 (0.00108073) | 752 |
| candidate | sortNumbers | 3.13472, 1.08779, 1.59104 (1.59104) | 215,056 |
| candidate | sortRecords | 2.09095, 4.68825, 2.38183 (2.38183) | 215,056 |
| candidate | simple-numeric | 0.00010484, 0.00013686, 9.625e-05 (0.00010484) | 0 |
| candidate | simple-record | 0.0003706, 0.00023416, 0.00022211 (0.00023416) | 0 |

## Filtered alternating sort replay

Four rounds filter to `sort(1000)` and use the same v3 budgets, alternating main-first and candidate-first. Each interpreter launch is followed by its own fresh Node launch. The normalized ratio divides each interpreter time by its adjacent Node time before taking the candidate/main ratio.

| Round | main | Node | candidate | Node | Ratio | Normalized |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | 13.4476 | 0.490781 | 6.7129 | 0.380972 | 0.499189 | 0.643072 |
| 2 | 21.7145 | 0.484883 | 6.99451 | 0.365731 | 0.322113 | 0.427055 |
| 3 | 15.8114 | 0.406089 | 11.1876 | 0.32666 | 0.707566 | 0.879615 |
| 4 | 3.55074 | 0.282895 | 9.36183 | 0.321124 | 2.63659 | 2.32271 |

The candidate took less time in three of four rounds. Median paired elapsed ratio 0.603, or 0.761 after Node adjustment. The wide spread prevents a firm throughput conclusion. Direct profiles show lower setup allocation, while slice accounts for most of the remaining allocation increase per sort relative to August. The actual simple comparator path allocates zero bytes on all three builds.

## Queue branch verification

A separate probe reads the indexed descriptor count after construction. Immediately before each real ShiftArrayLike invocation it counts the result of that method’s exact dense predicate on the same receiver and expected length, then verifies FIFO order. The receiver is an ordinary array and its length read has no side effects.

| Build | Length | Construction | Descriptors | Dense | Generic |
| --- | --- | --- | --- | --- | --- |
| main | 1000 | fresh | 0 | 1000 | 0 |
| main | 1000 | pushed | 1000 | 0 | 1000 |
| candidate | 1000 | fresh | 0 | 1000 | 0 |
| candidate | 1000 | pushed | 0 | 1000 | 0 |
| candidate | 2500 | fresh | 0 | 2500 | 0 |
| candidate | 2500 | pushed | 0 | 2500 | 0 |
| candidate | 5000 | fresh | 0 | 5000 | 0 |
| candidate | 5000 | pushed | 0 | 5000 | 0 |
| candidate | 10000 | fresh | 0 | 10000 | 0 |
| candidate | 10000 | pushed | 0 | 10000 | 0 |

## Interpreter component probes

These synthetic controls separate costs inside the drivers. Each function executes 100 iterations. Expression adds seven. Coerce converts a string with unary plus. Lookup reads Date.getTime and checks that the method is truthy. Dispatch calls Date.getTime on a prebuilt Date instance. Includes repeatedly misses a prefilled 1,000-element array. Fill pushes into a fresh array. Each launch warms 100 function calls, measures another 100 and validates 700 on every result. The same typed declarations, direct CallV2 dispatch, current-thread allocation counter and disabled tiering are used on all revisions. The order alternates across three launches.

| Revision | Stage | ms per function (median) | Median bytes |
| --- | --- | --- | --- |
| August | expression | 0.051271, 0.053705, 0.051128 (0.051271) | 53,480 |
| August | coerce | 0.049456, 0.062732, 0.046681 (0.049456) | 53,480 |
| August | lookup | 0.103204, 0.064131, 0.090239 (0.090239) | 53,480 |
| August | dispatch | 0.067286, 0.085045, 0.061304 (0.067286) | 53,480 |
| August | includes | 1.12516, 1.09107, 1.05763 (1.09107) | 58,280 |
| August | fill | 0.111733, 0.150543, 0.087556 (0.111733) | 83,956 |
| main | expression | 0.041919, 0.044773, 0.045972 (0.044773) | 8,536 |
| main | coerce | 0.062337, 0.063607, 0.06011 (0.062337) | 8,536 |
| main | lookup | 0.115801, 0.098766, 0.121678 (0.115801) | 8,536 |
| main | dispatch | 0.124069, 0.10275, 0.105185 (0.105185) | 8,536 |
| main | includes | 1.50504, 1.38822, 1.40984 (1.40984) | 67,736 |
| main | fill | 0.271236, 0.382485, 0.353783 (0.353783) | 207,530 |
| candidate | expression | 0.038719, 0.039796, 0.045433 (0.039796) | 6,120 |
| candidate | coerce | 0.063391, 0.056682, 0.080442 (0.063391) | 6,120 |
| candidate | lookup | 0.089574, 0.092917, 0.099184 (0.092917) | 6,120 |
| candidate | dispatch | 0.092459, 0.093758, 0.105281 (0.093758) | 6,120 |
| candidate | includes | 1.34908, 1.49174, 1.28421 (1.34908) | 65,320 |
| candidate | fill | 0.159813, 0.156453, 0.12058 (0.156453) | 75,720 |

Fill accounts for the clearest allocation reduction. The isolated miss scan is still slower than August, and both Date lookup and calls still take longer than the plain expression. Coercion adds time with no additional measured allocation in this probe. These inclusive controls differ in their expression trees and cannot be summed into a driver total.

## Targeted conformance

Targeted Release verification passed all 763 selected tests, including queue fallbacks, lexical imports, eval, disposal, worker termination combinators, the alias-only worker import and collectible worker teardown. Another 581 numeric tests passed on an earlier development build. An exploratory broad run on an earlier build passed 3,706 of 3,709 tests. One failure exposed a [pre-existing collectible worker unload issue](https://github.com/nickna/SharpTS/issues/3921) when Promise support was emitted. The unload test passed in the targeted run. Worker imports now request Promise support when they can expose a Worker constructor. Both sandbox-blocked HTTP cases passed on rerun with listener access.

After the indexed read change, all 293 targeted Release tests passed. They include allocation checks, explicit descriptors, sparse and inherited elements, accessors with a distinct receiver, noncanonical keys, subclasses and queue behavior.

## Filtered follow-up measurements

These measurements use integrated revision `b61e544e0bfc0ccb680dd9d08e54d2b1b6ac9c22` (Release binary SHA-256 `c4287a450bee0e748dde1bf542f0a43c77458f1632f4022afb91c9a78dd3d53f`). The historical side is August. Each round launches one filtered case per fresh interpreter process using the same v3 source and 100/300 ms budgets. Node follows each launch on the same input. The interpreter order reverses each round. Ratios divide integrated time by August time. The normalized ratio first divides each interpreter time by its adjacent Node time.

| Case | Round | August ms | Node ms | Integrated ms | Node ms | Ratio | Normalized |
| --- | --- | --- | --- | --- | --- | --- | --- |
| regex(1000) | 1 | 1.47801 | 0.277585 | 3.24131 | 0.287074 | 2.19302 | 2.12053 |
| regex(1000) | 2 | 1.12454 | 0.395124 | 1.25728 | 0.290294 | 1.11805 | 1.52179 |
| regex(1000) | 3 | 2.08459 | 0.25531 | 0.95372 | 0.247545 | 0.45751 | 0.471861 |
| regex(1000) | 4 | 0.994279 | 0.263483 | 1.17731 | 0.267227 | 1.18408 | 1.16749 |
| sort(1000) | 1 | 4.62927 | 0.294913 | 12.7137 | 0.277416 | 2.74638 | 2.9196 |
| sort(1000) | 2 | 5.66367 | 0.357226 | 17.1853 | 0.367405 | 3.0343 | 2.95024 |
| sort(1000) | 3 | 3.08237 | 0.269159 | 5.09255 | 0.266172 | 1.65216 | 1.6707 |
| sort(1000) | 4 | 2.81392 | 0.247787 | 9.17277 | 0.272835 | 3.25978 | 2.96052 |

`regex(1000)` took longer on the integrated build in three of four rounds. Its median paired ratio was 1.151, or 1.345 after normalization. `sort(1000)` took longer on the integrated build in all four rounds. Its median paired ratio was 2.890, or 2.935 after normalization.

### Direct regex, sort and indexed read controls

Three rounds alternate the two revisions with tiering disabled. Each cell reports elapsed milliseconds per invocation over three launches, then the median in parentheses. Allocation is the median byte count per invocation. Sort uses the decomposition above. Regex builds the 1,000-row corpus once outside timing. The whole function and separate match, replace and test stages respectively validate 34,001, 1,000, 33,000 and 1. Warm and measured invocation counts are 40 for each stage except test, which uses 300.

Each indexed read control covers 1,000 precomputed index strings on a fresh dense array of boxed numbers or object references. Bind the interpreter methods once and run 100 warm and 100 measured passes. The has and get controls use `Interpreter.HasProperty(object, string)` and `Interpreter.GetPropertyValue(object, string)`. The direct index control uses the integer `SharpTSArray` indexer. Each pass must find all 1,000 elements.

| Probe | August ms | August bytes | Integrated ms | Integrated bytes |
| --- | --- | --- | --- | --- |
| regexWork | 0.62715, 0.36138, 0.463763 (0.463763) | 153,469 | 0.582878, 0.563075, 0.41154 (0.563075) | 157,152 |
| match | 0.22184, 0.17785, 0.204487 (0.204487) | 81,795 | 0.274498, 0.25279, 0.19594 (0.25279) | 83,131 |
| replace | 0.397527, 0.17522, 0.269143 (0.269143) | 68,835 | 0.279902, 0.231478, 0.170305 (0.231478) | 70,091 |
| test | 0.00884267, 0.00205533, 0.003281 (0.003281) | 2,929 | 0.00655233, 0.00533533, 0.010709 (0.00655233) | 4,358 |
| makeNumbers | 1.95281, 3.57869, 2.58771 (2.58771) | 1,207,525 | 3.40286, 3.62297, 4.52924 (3.62297) | 1,292,208 |
| makeRecords | 2.72631, 2.20301, 2.59316 (2.59316) | 1,575,525 | 4.13035, 3.70159, 4.2501 (4.13035) | 1,676,208 |
| copyNumbers | 0.167798, 0.167996, 0.150184 (0.167798) | 86,080 | 0.260206, 0.16886, 0.23909 (0.23909) | 135,384 |
| copyRecords | 0.119824, 0.146302, 0.15106 (0.146302) | 62,080 | 0.254996, 0.188694, 0.204034 (0.204034) | 135,384 |
| numeric | 0.00091833, 0.00027872, 0.00172423 (0.00091833) | 400 | 0.00075413, 0.00052987, 0.00050459 (0.00052987) | 752 |
| record | 0.00044265, 0.00044987, 0.0005027 (0.00044987) | 400 | 0.00101189, 0.00055502, 0.00129613 (0.00101189) | 752 |
| sortNumbers | 1.00018, 1.17039, 0.98785 (1.00018) | 164,773 | 2.76039, 1.02134, 1.20253 (1.20253) | 215,056 |
| sortRecords | 2.27345, 1.60823, 1.6285 (1.6285) | 140,696 | 5.91071, 1.83658, 2.77789 (2.77789) | 215,056 |
| simple-numeric | 7.74e-05, 7.023e-05, 6.282e-05 (7.023e-05) | 0 | 9.012e-05, 4.681e-05, 8.345e-05 (8.345e-05) | 0 |
| simple-record | 0.0001596, 0.00010794, 0.00010231 (0.00010794) | 0 | 0.00022191, 0.00017012, 0.00020003 (0.00020003) | 0 |
| has-number | 0.021503, 0.022149, 0.022112 (0.022112) | 0 | 0.027598, 0.025942, 0.034212 (0.027598) | 0 |
| get-number | 0.042325, 0.043325, 0.04305 (0.04305) | 24,000 | 0.083151, 0.074705, 0.087388 (0.083151) | 72,000 |
| index-number | 0.004062, 0.005811, 0.006387 (0.005811) | 0 | 0.008983, 0.005304, 0.00565 (0.00565) | 0 |
| has-object | 0.019146, 0.019022, 0.020461 (0.019146) | 0 | 0.025067, 0.025257, 0.024349 (0.025067) | 0 |
| get-object | 0.040478, 0.039263, 0.049161 (0.040478) | 0 | 0.067544, 0.053823, 0.058964 (0.058964) | 72,000 |
| index-object | 0.003989, 0.003945, 0.005921 (0.003989) | 0 | 0.006052, 0.005681, 0.006337 (0.006052) | 0 |

The 8.64× regex result from the full family did not repeat in the filtered comparison. The whole direct regex workload allocated about 2.4% more than August. Retain the launch spread when interpreting these short timings.

For sort, each call copies the original input using `slice()`. Generic indexed reads now allocate 72 bytes per element for either input type, up from 24 for numbers and zero for objects. Presence checks and raw index reads allocate zero. These deltas explain most of the additional 49,304 bytes per numeric copy and 73,304 bytes per record copy. They do not explain all of the sort timing difference.

The [array branch of the generic property reader](https://github.com/nickna/SharpTS/blob/b61e544e0/src/SharpTS/Execution/Interpreter.Properties.cs#L625-L631) began requesting an own descriptor in [c26b7229f](https://github.com/nickna/SharpTS/commit/c26b7229f). The [ordinary indexed descriptor path](https://github.com/nickna/SharpTS/blob/b61e544e0/src/SharpTS/Runtime/Types/SharpTSArray.cs#L1755-L1795) constructs an object on each hit. This attribution follows the source history. A separate timing bisect would be needed to identify the first sort regression. The follow-up change below deliberately retains the generic path for holes and accessors.

## Follow-up change to indexed reads

The [indexed read fix](https://github.com/nickna/SharpTS/issues/3929) (build SHA-256 `54d564afef971bf620bd4845ad2d62fe1c8dd4c59e8bad3613a381e2ddc6d036`) uses `TryGetPresentDataIndex` for canonical array indices on ordinary arrays. The caller still localizes returned built-ins to the current realm. Holes, accessors and special receivers keep the descriptor lookup. Public descriptor queries are unchanged. A shortened borrowed deque also falls back safely. In the repeated measurements, reads of 1,000 already-boxed values fell from 72,000 bytes to zero. Both slice and copy-plus-sort saved 72,000 bytes per 1,000-element array.

The same read and sort controls compare the integrated revision above with the follow-up build in three fresh processes each, reversing order in the middle round. Both preserve the 2,149,745,202 sort checksum. Times are milliseconds per call and parentheses give medians.

| Probe | Integrated ms | Integrated bytes | Follow-up ms | Follow-up bytes |
| --- | --- | --- | --- | --- |
| has-number | 0.026987, 0.032223, 0.028097 (0.028097) | 0 | 0.071959, 0.026779, 0.049342 (0.049342) | 0 |
| get-number | 0.079281, 0.110314, 0.079928 (0.079928) | 72,000 | 0.080698, 0.037986, 0.066155 (0.066155) | 0 |
| index-number | 0.005372, 0.008517, 0.007527 (0.007527) | 0 | 0.009371, 0.005421, 0.008082 (0.008082) | 0 |
| has-object | 0.024153, 0.039162, 0.027742 (0.027742) | 0 | 0.049165, 0.025454, 0.044437 (0.044437) | 0 |
| get-object | 0.057101, 0.059359, 0.057288 (0.057288) | 72,000 | 0.072408, 0.040551, 0.100203 (0.072408) | 0 |
| index-object | 0.005703, 0.008714, 0.00596 (0.00596) | 0 | 0.010237, 0.005421, 0.009397 (0.009397) | 0 |
| makeNumbers | 2.03667, 2.63258, 2.73117 (2.63258) | 1,292,208 | 2.34431, 3.05419, 3.10379 (3.05419) | 1,292,208 |
| makeRecords | 2.20291, 2.90671, 3.13112 (2.90671) | 1,676,208 | 2.09753, 3.21537, 2.65465 (2.65465) | 1,676,208 |
| copyNumbers | 0.135448, 0.157942, 0.195086 (0.157942) | 135,384 | 0.187692, 0.150618, 0.120766 (0.150618) | 63,384 |
| copyRecords | 0.128036, 0.130234, 0.2053 (0.130234) | 135,384 | 0.114256, 0.160754, 0.1441 (0.1441) | 63,384 |
| numeric | 0.0003843, 0.00061785, 0.00054718 (0.00054718) | 752 | 0.00035081, 0.00043385, 0.00039116 (0.00039116) | 752 |
| record | 0.00054642, 0.00057103, 0.00064288 (0.00057103) | 752 | 0.00056236, 0.00078137, 0.00056955 (0.00056955) | 752 |
| sortNumbers | 0.77575, 0.812675, 1.11429 (0.812675) | 215,056 | 1.19374, 1.47209, 1.16108 (1.19374) | 143,056 |
| sortRecords | 1.77238, 2.09979, 1.85862 (1.85862) | 215,056 | 2.71089, 2.17932, 2.17034 (2.17932) | 143,056 |
| simple-numeric | 4.665e-05, 5.14e-05, 7.227e-05 (5.14e-05) | 0 | 7.513e-05, 5.783e-05, 5.137e-05 (5.783e-05) | 0 |
| simple-record | 0.00013761, 0.00017921, 0.00015105 (0.00015105) | 0 | 0.00014479, 0.00014848, 0.00016442 (0.00014848) | 0 |

Four more filtered rounds compare `sort(1000)` with normal tiering and the same v3 settings. Node again follows each interpreter launch. Ratios divide the follow-up build by the integrated revision.

| Round | Integrated ms | Node ms | Follow-up ms | Node ms | Ratio | Normalized |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | 25.6516 | 0.692002 | 7.76778 | 0.283162 | 0.302819 | 0.74004 |
| 2 | 9.31217 | 0.3573 | 7.72956 | 0.351599 | 0.830049 | 0.843508 |
| 3 | 28.7724 | 0.480123 | 19.5968 | 0.392027 | 0.681099 | 0.834155 |
| 4 | 7.50324 | 0.302499 | 7.52162 | 0.414037 | 1.00245 | 0.732397 |

The follow-up build took less time in three of four rounds. Median paired elapsed ratio 0.756, or 0.787 after Node adjustment. The direct sort medians with tiering disabled moved in the opposite direction. The allocation result is more stable than the timing. The earlier 44-case replay predates this change.

## Reproduction

Build `src/SharpTS/SharpTS.csproj` in Release in separate checkouts of the revisions above. Use the same [November scripts](https://github.com/nickna/SharpTS/tree/5bb1e8eb9/benchmarks/cross-runtime/scripts) for each historical comparison. The intermediate binary identifies the original exploratory measurements. Use the integrated revision for a fresh run of the initial changes and the subsequent indexed read fix for the final comparison. Keep the production worker lifecycle validation from that revision.

For each launch, run the commands below from the benchmark checkout. Set `$cli` to the selected Release SharpTS.dll. Change `$family` for each driver. For a filtered follow-up set `SHARPTS_BENCH_CASE` to `regex` or `sort` and `SHARPTS_BENCH_PARAM` to `1000` after clearing the filters. Leave both filters unset for complete families, including all three interpreter launches of `worker-allocation-boundaries`.

```powershell
$env:SHARPTS_BENCH_WARMUP_MS = '100'
$env:SHARPTS_BENCH_SAMPLE_MS = '300'
Remove-Item Env:SHARPTS_BENCH_CASE, Env:SHARPTS_BENCH_PARAM -ErrorAction SilentlyContinue
$family = 'array-queue'
$script = "benchmarks/cross-runtime/scripts/$family.ts"
dotnet $cli $script
node --experimental-strip-types --no-warnings $script
```

For the main comparison run `array-queue`, `array-includes`, `date-numeric` and `arithmetic-loop`. For the August cohort run `array-destructure`, `array-includes`, `brainfuck`, `date-numeric`, `object-keys`, `regex`, `regex-replace`, `regex-validator`, `sort` and `string-intrinsics`. Take the median of three per-process means from the fourth field of each `BENCH` row. Compute the geometric mean over the 44 per-case ratios. To check results independently, replace only `bench` in a temporary copy of the cohort harness with a function that prints its case, size and one invocation of the callback. Compare every line across runtimes.

For direct probes, disable tiering with `DOTNET_TieredCompilation=0` in a separate process. Parse the declarations with `Lexer` and `Parser`, type-check once and install them with `Interpreter.Interpret`. Resolve the named callable from the interpreter environment before warm-up. Invoke `ISharpTSCallable.CallV2` with reusable `RuntimeValue` arguments. Divide the measured `Stopwatch` interval and `GC.GetAllocatedBytesForCurrentThread()` delta by the call count. The direct function sources are `array-includes.ts`, `date-numeric.ts`, `lib/algorithms.ts`, `array-queue.ts`, `sort.ts` and `regex.ts`. The stage counts, checksums and controls are listed above.
