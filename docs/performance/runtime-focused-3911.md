# Matched array, regex and arithmetic replays

Each pair ran the same absolute TypeScript driver and imports. Compiled programs were saved and IL-verified before timing. Node ran the driver immediately after each SharpTS launch. Engine order alternated each round. Times are launch means in milliseconds per invocation.

The default v3 budget was 100 ms warm-up and 300 ms sampling. The longer regex run used 1,500 ms and 800 ms. The full families used the original case order with both filters cleared. The isolated runs set both case and parameter filters. Array and arithmetic drivers check the expected numeric result. The independent checksum replay covers regex replacement.

The historical compiler is the pre-regression build at `0333486bf`. Its position rotates through each compiled round. The PR parent is `44251ba73`. Ratios below are elapsed times for the follow-up divided by the named reference.

| Run | Case and input | Historical median ms | Parent median ms | Follow-up median ms | Paired vs parent | Adjusted vs parent | Paired vs historical |
|---|---|---:|---:|---:|---:|---:|---:|
| array-full | num-overwrite/1000 | 0.0148775 | 0.0043418 | 0.0019128 | 0.443 | 0.450 | 0.130 |
| array-full | num-overwrite/100000 | 1.595992 | 0.3133934 | 0.1258487 | 0.402 | 0.392 | 0.079 |
| array-full | num-overwrite/1000000 | 43.61061 | 3.122189 | 1.265846 | 0.405 | 0.405 | 0.029 |
| array-full | num-push/1000 | 0.0056675 | 0.0056701 | 0.0047581 | 0.816 | 0.819 | 0.826 |
| array-full | num-push/100000 | 0.5369866 | 0.3867355 | 0.4056609 | 1.048 | 1.065 | 0.763 |
| array-full | num-push/1000000 | 4.274989 | 3.748823 | 3.917648 | 1.014 | 1.042 | 0.924 |
| array-full | num-read/1000 | 0.00243965 | 0.00156105 | 0.000789 | 0.502 | 0.511 | 0.320 |
| array-full | num-read/100000 | 0.2373729 | 0.1506196 | 0.0739778 | 0.491 | 0.490 | 0.311 |
| array-full | num-read/1000000 | 2.596244 | 1.505698 | 0.7374748 | 0.489 | 0.481 | 0.285 |
| array-full | num-write/1000 | 0.0071101 | 0.0136828 | 0.009672 | 0.659 | 0.667 | 1.413 |
| array-full | num-write/100000 | 0.4876578 | 0.508512 | 0.322358 | 0.638 | 0.629 | 0.657 |
| array-full | num-write/1000000 | 3.679685 | 3.716928 | 1.939649 | 0.521 | 0.519 | 0.518 |
| array-filter | num-write/1000 | 0.006953 | 0.0067317 | 0.0033018 | 0.499 | 0.492 | 0.472 |
| regex-small | regex-replace/100 | 0.0350963 | 0.0352364 | 0.00569285 | 0.163 | 0.161 | 0.163 |
| regex-long | regex-replace/100 | 0.01009315 | 0.00929725 | 0.0035064 | 0.376 | 0.379 | 0.343 |
| regex-full | regex-replace/100 | 0.034982 | 0.03452995 | 0.0056933 | 0.166 | 0.168 | 0.164 |
| regex-full | regex-replace/10000 | 0.9920526 | 0.9736892 | 0.3445934 | 0.353 | 0.357 | 0.346 |
| regex-full | regex-replace/100000 | 9.009818 | 9.045028 | 3.455247 | 0.382 | 0.386 | 0.385 |
| arithmetic | bounded-arithmetic/1000 | — | 1.011431 | 0.8992928 | 0.725 | 0.686 | — |
| arithmetic | bounded-arithmetic/10000 | — | 3.886024 | 3.008862 | 0.785 | 0.789 | — |
| arithmetic | bounded-arithmetic/100000 | — | 36.80774 | 29.72703 | 0.802 | 0.800 | — |

## Fresh launches

| Run | Case and input | Engine | Launch means | Adjacent Node |
|---|---|---|---|---|
| array-full | num-overwrite/1000 | Historical | 0.0145155, 0.0143224, 0.015036, 0.0186504, 0.0169893, 0.014719 | 0.0015991, 0.0015584, 0.0015821, 0.0016372, 0.0015607, 0.0015704 |
| array-full | num-overwrite/1000 | Parent | 0.004213, 0.0045373, 0.0043538, 0.0043298, 0.0043975, 0.0042011 | 0.0015767, 0.0015871, 0.0015959, 0.0016077, 0.0015838, 0.0015692 |
| array-full | num-overwrite/1000 | Follow-up | 0.0018987, 0.0018842, 0.0019284, 0.0019157, 0.0019099, 0.0020323 | 0.0015722, 0.0015944, 0.0015753, 0.001572, 0.0015753, 0.0015703 |
| array-full | num-overwrite/100000 | Historical | 1.491037, 1.553857, 1.638127, 1.659967, 1.650011, 1.50757 | 0.1525087, 0.1524943, 0.1517303, 0.1499704, 0.1492908, 0.1514897 |
| array-full | num-overwrite/100000 | Parent | 0.3132809, 0.3279881, 0.3146078, 0.3118832, 0.3135058, 0.3102427 | 0.1475966, 0.1502421, 0.1501221, 0.1505778, 0.1513533, 0.1494118 |
| array-full | num-overwrite/100000 | Follow-up | 0.1253668, 0.1250395, 0.1260719, 0.1256255, 0.1271525, 0.1264141 | 0.1482927, 0.1485144, 0.1506687, 0.1478324, 0.1624911, 0.1597071 |
| array-full | num-overwrite/1000000 | Historical | 43.83351, 44.07129, 42.13466, 43.51436, 41.26262, 43.70685 | 1.490086, 1.507214, 1.823553, 1.576204, 1.511555, 1.517826 |
| array-full | num-overwrite/1000000 | Parent | 3.114757, 3.134875, 3.129621, 3.107068, 3.112538, 3.160342 | 1.665451, 1.593999, 1.698908, 1.695502, 1.524751, 1.481002 |
| array-full | num-overwrite/1000000 | Follow-up | 1.263579, 1.24026, 1.274594, 1.241362, 1.268113, 1.275708 | 1.670329, 1.517112, 1.518871, 1.693018, 1.532425, 1.5894 |
| array-full | num-push/1000 | Historical | 0.0053757, 0.0056167, 0.0057183, 0.0055902, 0.0061456, 0.005819 | 0.002571, 0.0027348, 0.0026184, 0.0029629, 0.0027151, 0.0025406 |
| array-full | num-push/1000 | Parent | 0.0056374, 0.0055044, 0.0056144, 0.0060107, 0.0057028, 0.0060735 | 0.0026812, 0.0026616, 0.0026715, 0.0026141, 0.0026541, 0.0027093 |
| array-full | num-push/1000 | Follow-up | 0.0044535, 0.0043623, 0.004712, 0.0048042, 0.0050585, 0.0050572 | 0.0025883, 0.0025691, 0.0027335, 0.0025826, 0.002785, 0.0027729 |
| array-full | num-push/100000 | Historical | 0.61646, 0.5147574, 0.5427468, 0.4967811, 0.5371291, 0.5368441 | 0.7160721, 0.8268363, 0.7235043, 0.7271058, 0.726513, 0.7502573 |
| array-full | num-push/100000 | Parent | 0.367172, 0.3731948, 0.3801727, 0.4618678, 0.3932984, 0.5274211 | 0.7262092, 0.7201144, 0.7223418, 0.743196, 0.7521073, 0.7184919 |
| array-full | num-push/100000 | Follow-up | 0.4022713, 0.3939428, 0.4186526, 0.4366442, 0.4090505, 0.3128919 | 0.7442074, 0.714286, 0.7346388, 0.7178388, 0.7343476, 0.72368 |
| array-full | num-push/1000000 | Historical | 4.0632, 4.417984, 4.281317, 4.515722, 4.268662, 4.131606 | 9.820023, 10.48715, 9.608547, 9.779952, 9.708061, 9.875039 |
| array-full | num-push/1000000 | Parent | 3.735701, 3.669226, 3.628601, 4.571411, 3.761944, 4.630721 | 10.04009, 10.07184, 9.855032, 9.677413, 9.777791, 9.975123 |
| array-full | num-push/1000000 | Follow-up | 3.809858, 4.025439, 3.65833, 4.229573, 4.048092, 3.423325 | 9.677855, 9.622806, 9.68235, 9.828052, 9.571597, 10.0076 |
| array-full | num-read/1000 | Historical | 0.0024741, 0.002614, 0.0024052, 0.0025817, 0.0024039, 0.0024051 | 0.0005281, 0.0005287, 0.0005345, 0.0005294, 0.0005473, 0.0005229 |
| array-full | num-read/1000 | Parent | 0.0015485, 0.001562, 0.0015783, 0.0015601, 0.0015486, 0.0015653 | 0.0005298, 0.000537, 0.0005312, 0.0005349, 0.0005292, 0.0005309 |
| array-full | num-read/1000 | Follow-up | 0.000773, 0.0007806, 0.0007895, 0.0008021, 0.0008631, 0.0007885 | 0.0005263, 0.0005258, 0.0005326, 0.0005243, 0.0005252, 0.000523 |
| array-full | num-read/100000 | Historical | 0.2348086, 0.2354826, 0.2371912, 0.2375547, 0.2384752, 0.2398965 | 0.0465775, 0.0488732, 0.0490301, 0.0471996, 0.0470504, 0.0477146 |
| array-full | num-read/100000 | Parent | 0.1500191, 0.1505816, 0.1506576, 0.1561005, 0.1510757, 0.1499231 | 0.0468101, 0.0526806, 0.0475485, 0.0474337, 0.0478053, 0.0470551 |
| array-full | num-read/100000 | Follow-up | 0.0730166, 0.0743566, 0.0738232, 0.0741324, 0.0741929, 0.0737921 | 0.0465666, 0.0490026, 0.047074, 0.0496671, 0.0558403, 0.0471558 |
| array-full | num-read/1000000 | Historical | 2.543766, 2.552983, 2.595439, 2.59705, 2.628194, 2.684112 | 0.4806014, 0.4684433, 0.4628081, 0.5215175, 0.463929, 0.4711315 |
| array-full | num-read/1000000 | Parent | 1.492047, 1.535279, 1.630878, 1.476301, 1.505564, 1.505831 | 0.455898, 0.4624982, 0.4615463, 0.4638242, 0.4650176, 0.4599034 |
| array-full | num-read/1000000 | Follow-up | 0.7281333, 0.7257502, 0.7408453, 0.7438822, 0.738073, 0.7368765 | 0.4575215, 0.4599937, 0.4705722, 0.4589828, 0.4682772, 0.4739853 |
| array-full | num-write/1000 | Historical | 0.0073046, 0.0067708, 0.0073287, 0.007335, 0.0067422, 0.0069156 | 0.0027915, 0.0027723, 0.0030302, 0.0028905, 0.0028115, 0.0027974 |
| array-full | num-write/1000 | Parent | 0.0137145, 0.0144232, 0.0136511, 0.0127814, 0.0131016, 0.0151301 | 0.002759, 0.0028547, 0.0028247, 0.0027892, 0.0028123, 0.0028003 |
| array-full | num-write/1000 | Follow-up | 0.0084932, 0.0091973, 0.0108082, 0.0082854, 0.0106066, 0.0101467 | 0.0027709, 0.0027545, 0.0028544, 0.0028624, 0.0027749, 0.0027868 |
| array-full | num-write/100000 | Historical | 0.4890179, 0.4841723, 0.4989606, 0.4990907, 0.4853519, 0.4862977 | 0.7486858, 0.7790446, 0.8404978, 0.7637372, 0.7398686, 0.7660806 |
| array-full | num-write/100000 | Parent | 0.4990613, 0.5450551, 0.519124, 0.4907152, 0.5050742, 0.5119498 | 0.7452899, 0.7925863, 0.8053123, 0.7383806, 0.7400438, 0.7628293 |
| array-full | num-write/100000 | Follow-up | 0.3227462, 0.3167247, 0.3291329, 0.3219698, 0.3238788, 0.3158696 | 0.7657293, 0.7396667, 0.7821318, 0.781669, 0.7449354, 0.7481662 |
| array-full | num-write/1000000 | Historical | 3.703924, 3.903822, 3.727183, 3.655446, 3.628675, 3.633474 | 10.52263, 10.13389, 10.19919, 10.27704, 10.00664, 10.0328 |
| array-full | num-write/1000000 | Parent | 3.768858, 3.664785, 3.713516, 3.769297, 3.72034, 3.680613 | 10.34613, 10.30116, 10.30967, 10.10334, 9.803948, 10.12854 |
| array-full | num-write/1000000 | Follow-up | 1.947263, 1.988753, 1.877764, 2.001693, 1.850541, 1.932035 | 10.44096, 10.4809, 10.09593, 10.25556, 9.910403, 10.20261 |
| array-filter | num-write/1000 | Historical | 0.0068557, 0.0072344, 0.0066775, 0.0070097, 0.0071575, 0.0068963 | 0.0027585, 0.0027975, 0.0027665, 0.0028095, 0.002745, 0.0029405 |
| array-filter | num-write/1000 | Parent | 0.006837, 0.0064603, 0.0067657, 0.0066977, 0.0072182, 0.0064569 | 0.0027537, 0.0027792, 0.0028131, 0.0027531, 0.0028123, 0.002797 |
| array-filter | num-write/1000 | Follow-up | 0.0035264, 0.0033792, 0.003189, 0.0032244, 0.0031099, 0.0034021 | 0.0027716, 0.0028209, 0.0029083, 0.0028087, 0.0027401, 0.0027601 |
| regex-small | regex-replace/100 | Historical | 0.0351204, 0.0340001, 0.0350722, 0.0378214, 0.0345948, 0.0354325 | 0.0111185, 0.0115021, 0.0113402, 0.0116528, 0.0122982, 0.0109255 |
| regex-small | regex-replace/100 | Parent | 0.0353225, 0.0351772, 0.0352956, 0.0348655, 0.034906, 0.035461 | 0.0108963, 0.0110848, 0.01112, 0.0111216, 0.0111548, 0.0113938 |
| regex-small | regex-replace/100 | Follow-up | 0.0053917, 0.005668, 0.0057642, 0.0057177, 0.0056531, 0.0057951 | 0.0112688, 0.0113647, 0.0111294, 0.0112322, 0.0112501, 0.011057 |
| regex-long | regex-replace/100 | Historical | 0.0096298, 0.0094282, 0.0118929, 0.0105565 | 0.0107232, 0.0106777, 0.0121411, 0.0122539 |
| regex-long | regex-replace/100 | Parent | 0.0093052, 0.0093433, 0.0092893, 0.0091102 | 0.0107625, 0.010776, 0.0107612, 0.0114024 |
| regex-long | regex-replace/100 | Follow-up | 0.0035133, 0.0034995, 0.0036746, 0.0033955 | 0.0106919, 0.0106882, 0.0123308, 0.0110014 |
| regex-full | regex-replace/100 | Historical | 0.0352704, 0.0348881, 0.0350759, 0.0356101, 0.0343671, 0.034237 | 0.0108425, 0.0108591, 0.0110573, 0.0113106, 0.0111432, 0.0110569 |
| regex-full | regex-replace/100 | Parent | 0.0347295, 0.0342166, 0.0345474, 0.0336349, 0.0345125, 0.0346283 | 0.0114349, 0.0112264, 0.0111312, 0.0110181, 0.0111385, 0.0116185 |
| regex-full | regex-replace/100 | Follow-up | 0.0054947, 0.0062198, 0.0057176, 0.005587, 0.005669, 0.0059563 | 0.0110251, 0.0114811, 0.010963, 0.0117283, 0.0109247, 0.0111402 |
| regex-full | regex-replace/10000 | Historical | 0.9946483, 0.989457, 1.062643, 0.9955215, 0.9044211, 0.9462456 | 1.123325, 1.12024, 1.182917, 1.084018, 1.094696, 1.110144 |
| regex-full | regex-replace/10000 | Parent | 1.032422, 0.9149567, 1.188083, 0.8899183, 1.194416, 0.9047759 | 1.11526, 1.104275, 1.098971, 1.111053, 1.101195, 1.106762 |
| regex-full | regex-replace/10000 | Follow-up | 0.3392791, 0.3447521, 0.3589801, 0.3429017, 0.3444346, 0.3522399 | 1.09155, 1.099442, 1.122644, 1.110817, 1.137578, 1.11238 |
| regex-full | regex-replace/100000 | Historical | 9.042082, 8.939735, 8.977553, 9.828252, 8.967285, 9.138624 | 11.88983, 10.85669, 10.59417, 10.47011, 10.61666, 10.89167 |
| regex-full | regex-replace/100000 | Parent | 8.986856, 9.583791, 10.31863, 8.787269, 9.1032, 8.945118 | 10.8546, 10.54111, 11.13959, 10.89113, 10.96826, 12.16603 |
| regex-full | regex-replace/100000 | Follow-up | 3.4735, 3.449437, 3.376561, 3.377553, 3.461057, 3.555058 | 10.66004, 10.69649, 10.75806, 10.83864, 10.81435, 10.85502 |
| arithmetic | bounded-arithmetic/1000 | Parent | 1.961762, 1.011431, 0.8675714 | 0.0004068, 0.0004224, 0.0004237 |
| arithmetic | bounded-arithmetic/1000 | Follow-up | 0.8992928, 2.100534, 0.6291872 | 0.0004072, 0.0004086, 0.000448 |
| arithmetic | bounded-arithmetic/10000 | Parent | 4.314229, 3.886024, 3.831066 | 0.0061501, 0.0061736, 0.006212 |
| arithmetic | bounded-arithmetic/10000 | Follow-up | 2.883159, 3.323173, 3.008862 | 0.0063901, 0.0063788, 0.0061852 |
| arithmetic | bounded-arithmetic/100000 | Parent | 36.80774, 36.6616, 39.63601 | 0.0612929, 0.06148, 0.0629926 |
| arithmetic | bounded-arithmetic/100000 | Follow-up | 29.72703, 29.41857, 29.92206 | 0.0615221, 0.0616409, 0.0628242 |

## JIT publication during the first numeric array case

In both full-family launches, the historical build published normal Tier 1 entry code for `numWrite` about 123–126 ms before the first result. The parent and candidate published it 12–23 ms before that result. With `num-write(1000)` isolated, all three published it 118–133 ms before the result. This timing difference accompanied the higher full-family means on the parent and candidate. The traces contain no execution samples from which to attribute a share of those means to tiering.

Each cell shows round 1 / round 2. The first result was `num-write(1000)` in every launch. The mean is the benchmark's traced time per invocation. The `bench` column measures the first optimized on-stack replacement (OSR) load after the initial `numWrite` JIT start. The final three columns measure how many milliseconds **before receipt of the first BENCH row** the .NET runtime published each method's normal Tier 1 entry code. A larger number means earlier publication.

| Run | Build | Mean (µs) | `bench` OSR after start (ms) | Callback before row (ms) | `numWrite` before row (ms) | `fillIndex` before row (ms) |
|---|---|---:|---:|---:|---:|---:|
| Full family | Historical | 6.74 / 6.88 | 282.2 / 262.1 | 126.9 / 124.0 | 125.7 / 122.9 | 124.5 / 121.8 |
| Full family | Parent | 14.38 / 14.60 | 259.0 / 269.0 | 4.0 / 12.8 | 23.2 / 12.2 | 12.7 / 10.8 |
| Full family | Candidate | 10.91 / 9.77 | 199.8 / 199.7 | 19.9 / 21.7 | 16.6 / 18.9 | 7.1 / 10.7 |
| Isolated | Historical | 6.98 / 6.86 | 247.0 / 249.9 | 120.9 / 126.6 | 118.1 / 123.5 | 116.8 / 122.4 |
| Isolated | Parent | 6.70 / 6.51 | 256.4 / 247.0 | 133.3 / 124.5 | 129.8 / 133.4 | 127.9 / 132.1 |
| Isolated | Candidate | 3.52 / 3.48 | 202.9 / 199.1 | 126.8 / 122.2 | 123.2 / 118.6 | 121.2 / 117.0 |

All 12 launches published optimized OSR loop bodies early. The first `fillIndex` OSR load occurred 2.02–3.04 ms after the initial `numWrite` JIT start and the first `numWrite` OSR load occurred 2.58–3.78 ms after it. The candidate's first `fillIndex` OSR version occupied 154 native bytes in every launch, compared with 865 bytes for the historical build and parent. Thus even launches with late normal entry code already had optimized loop bodies available during the 100 ms warm-up. The trace leaves open which versions later calls and frames executed.

The observer timestamped the complete output line on the same Windows performance counter as EventPipe. Receipt is an upper bound on result emission. The initial `numWrite` JIT start preceded receipt by 406.75–409.95 ms. The first JIT start for the harness's output-formatting function `round` preceded it by 2.21–2.68 ms. The trace supplies no exact timed-sample boundaries. The uninstrumented paired replay remains the throughput measurement.

### Reproducing the trace on Windows

Use PowerShell 7 and the saved, IL-verified `num-arrays.dll` plus its adjacent runtime configuration for each compiler revision. Historical, parent and candidate were `0333486bf`, `44251ba73` and `95f46221b`. To recreate a DLL from a checkout, pass the same absolute path to `benchmarks/cross-runtime/scripts/num-arrays.ts` to each compiler with `--no-tsconfig --compile <source> -o <output.dll> --verify`.

Save the following as `capture-jit.ps1`. Run it once per DLL and fresh output directory, first in historical, parent, candidate order, then in reverse. Repeat with `-Isolated` for the filtered rows. For example, `./capture-jit.ps1 ./saved/parent/num-arrays.dll ./traces/full-1-parent` captures one full-family launch.

```powershell
param([Parameter(Mandatory)][string]$Dll, [Parameter(Mandatory)][string]$OutDir, [switch]$Isolated)
$ErrorActionPreference = 'Stop'
$dllPath = (Resolve-Path -LiteralPath $Dll).Path
$dir = (New-Item -ItemType Directory -Path $OutDir).FullName
$start = [Diagnostics.ProcessStartInfo]::new('dotnet')
$start.UseShellExecute = $false
$start.RedirectStandardOutput = $true
$start.ArgumentList.Add($dllPath)
foreach ($key in @($start.Environment.Keys)) {
    if ($key -match '^(SHARPTS_BENCH_|(DOTNET_|COMPLUS_)(JIT|TIERED|EVENTPIPE|ENABLEEVENTPIPE))') {
        [void]$start.Environment.Remove($key)
    }
}
$start.Environment['DOTNET_EnableEventPipe'] = '1'
$start.Environment['DOTNET_EventPipeConfig'] = 'Microsoft-Windows-DotNETRuntime:10:5'
$start.Environment['DOTNET_EventPipeCircularMB'] = '20'
$start.Environment['DOTNET_EventPipeOutputPath'] = Join-Path $dir 'jit.nettrace'
$start.Environment['SHARPTS_BENCH_WARMUP_MS'] = '100'
$start.Environment['SHARPTS_BENCH_SAMPLE_MS'] = '300'
if ($Isolated) {
    $start.Environment['SHARPTS_BENCH_CASE'] = 'num-write'
    $start.Environment['SHARPTS_BENCH_PARAM'] = '1000'
}
$marks = @{ frequency = [Diagnostics.Stopwatch]::Frequency; sha256 = (Get-FileHash $dllPath).Hash }
$lines = [Collections.Generic.List[string]]::new()
$process = [Diagnostics.Process]::Start($start)
$marks.pid = $process.Id
while ($null -ne ($line = $process.StandardOutput.ReadLine())) {
    $qpc = [Diagnostics.Stopwatch]::GetTimestamp()
    if (!$marks.first_row_qpc -and $line.StartsWith('BENCH:')) {
        $marks.first_row_qpc = $qpc
        $marks.first_row = $line
    }
    $lines.Add($line)
}
$process.WaitForExit()
$lines | Set-Content (Join-Path $dir 'stdout.txt')
$marks | ConvertTo-Json | Set-Content (Join-Path $dir 'marks.json')
if ($process.ExitCode -ne 0 -or $marks.first_row -notlike 'BENCH:num-write:1000:*') { throw 'Incomplete run' }
```

Decode `jit.nettrace` with `Microsoft.Diagnostics.Tracing.TraceEvent` (NuGet version 3.1.21). Open it with `EventPipeEventSource`, subscribe to `Clr.MethodJittingStarted` and `Clr.MethodLoadVerbose`, and call `Process()`. Keep the recorded PID and zero-loss traces. Read `TimeStampQPC`, `MethodNamespace`, `MethodName`, `MethodToken`, and, for loads, `OptimizationTier` and `MethodSize`. The generated methods are `$Program::$M_num_arrays_numWrite`, `$Program::$M_num_arrays_fillIndex`, and `$Program::$M_bench_bench`. In all three saved assemblies the callback was `<>c__DisplayClass9::Invoke`. For rebuilt assemblies identify the callback by its IL call to `numWrite`.

Keep events through `first_row_qpc`. The `bench` OSR column is the first `OptimizedTier1OSR` load QPC for `bench` minus the first JIT-start QPC for `numWrite`. Each entry-code column is `first_row_qpc` minus the first `OptimizedTier1` load QPC for its method. Convert each difference to milliseconds with `1000 / frequency`. The fourth colon-separated field of the first BENCH row is the mean in milliseconds. Multiply it by 1,000 for the table's microseconds.
