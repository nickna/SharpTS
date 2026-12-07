# Compiled arrays and Object.keys

At one million elements, the fixed-capacity overwrite fell from 44.109 to 3.019 ms. The first change reduced the Float64 stencil from 4.834 to 2.399 ms and the second reduced it to 2.254 ms in an adjacent replay. The Float64 four-pass update fell from 10.117 to 4.839 ms, then from 4.884 to 3.197 ms. The historical same-source August medians were 2.820, 2.210 and 3.666 ms respectively.

The base measurements use the compiler at `0333486bf`. A Git tree comparison with the head of the parent PR, `d91391d46398c7a35636696cce14624670d5f4c5`, found identical compiler sources and benchmark scripts. The first component candidate was `6b977e785b085ab343b4cdbc2399e9c8133d567e`. Its changes appear in commits `67f46d59c`, `ebee94048`, `a396d6331` and `98988816a` on this branch. The bounded Float64 change was measured at `9c7703c4a83e37c50418d20e141fae520b9be91b` and integrated as `250ddb136`. Each cohort has its own adjacent controls.

## Fixed-capacity overwrite and array guards

The benchmark creates the overwrite receiver before sampling. A direct probe used each driver's actual emitted receiver construction, fillIndex, checksum and numOverwrite. The baseline allocated an empty $Array in boxed mode. Its final element missed CanGetDouble after the initial fill and after repeated overwrites. The candidate marks the captured number[] literal numeric at construction. Its final element passed CanGetDouble before and after repeated overwrites. The baseline allocated about 24 MB per million writes, while the packed candidate allocated zero bytes. Both checksum reads allocated zero bytes and returned 1,499,998,500,000.

The Release test selection passed 449/449. It includes array strict/sloppy writes, descriptors and integrity, detached buffers, coercion order, canonical numeric keys, raw arguments, overflow rejection, missing elements, and the bounded fractional/oversized fallback. The capacity invariant and canonical numeric index checks cover #3961 and #3965. Frozen write behavior covers #3958.

## Fresh growth write at 1,000 elements

Six full-family launches of num-arrays.ts found 0.00666915 ms on the base and 0.0144684 ms on the first candidate. Each candidate launch was slower, with a matched ratio of 2.06419 and a Node-adjusted ratio of 2.06249. Adjacent Node medians were 0.00261975 and 0.00265200 ms.

An additional six alternating rounds used the *same source and same assemblies* with SHARPTS_BENCH_CASE=num-write and SHARPTS_BENCH_PARAM=1000. Every process used the default budgets and emitted exactly the selected case. Median launch means were 0.00702645 ms on the base and 0.00668280 ms on the first candidate. Two of six candidate launches were slower. The median matched ratio was 0.95136 and the Node-adjusted ratio was 0.95433. Adjacent Node medians were 0.00264340 and 0.00264600 ms.

| Mode | Six isolated launch means in ms |
|---|---|
| before | 0.0064451 / 0.0068805 / 0.0069406 / 0.0071123 / 0.0081289 / 0.0078167 |
| node-before | 0.0026612 / 0.0026089 / 0.0025850 / 0.0027471 / 0.0026256 / 0.0027046 |
| after | 0.0068211 / 0.0069374 / 0.0067549 / 0.0066107 / 0.0064300 / 0.0063005 |
| node-after | 0.0026087 / 0.0027628 / 0.0026301 / 0.0026164 / 0.0026619 / 0.0027081 |

Both builds emit identical numWrite (241 IL bytes) and fillIndex (199 IL bytes) instruction listings. Both call MarkNumeric on this fresh receiver. The family result depends on which other benchmark cases run in the same process. Its exact interaction with runtime tiering, allocation or scheduling remains unresolved.

## Object.keys on an accessor record

At 10,000 enumerations the first candidate reduces 1.567 to 1.346 ms, with August at 0.793 ms. At 100,000 enumerations it reduces 11.209 to 9.557 ms, with August at 6.433 ms. In the split probe, GetKeys alone fell from 1,200,000 to 880,000 B per 10,000 calls. Consuming one array's length and accumulating its checksum allocated about 492 KB on both builds. The full 10k case fell from about 1.692 to 1.372 MB. Enumerating the descriptor keys directly into the result removes one allocation per enumeration. The standalone split record has a getter that throws if invoked, and the checksum remained 20,000.

A separate default-budget six-round comparison of the first candidate with the earlier packed/descriptor commit `92444b9b9` isolated the boxed primitive Number addition change for this workload. Median per-launch means for object-keys-accessor(10000) were 3.710 and 3.164 ms. The first candidate was faster in five of six rounds, with median paired ratio 0.830. This filtered probe uses a different same-process workload history from the full-family runs. The compiled accessor loop still enters GetKeys, the dynamic length path and the boxed Add entry point. The exact, mutated, numeric and proxy controls are in the first table.

## Typed array diagnostics

The parameterized phase probe puts allocation at 0.420 ms in August and 0.413 ms on the first candidate. Fill-and-read with no updates measured 1.264 and 1.572 ms. The median paired per-pass estimates for four updates were 0.615 and 0.798 ms. Eight updates yielded 0.595 and 0.807 ms per pass. Most of the prior residual therefore comes from the repeated element update. This phase function produces the same 592-byte emitted body on the first and bounded compilers. The production driver uses a literal four-pass loop and emits the bounded update.

In the production hot loop, a proven integral bound no larger than the physical length selects a branch that reuses one managed reference for the read and write. Fractional, oversized and unknown bounds use ordinary lowering. Full-optimization JIT listings show the first candidate's independent byte-bound checks for load and store and the negative-index check between them. The bounded branch has one byte-bound check and uses the same address for both operations. The entire production method grew from 600 to 865 IL bytes and from 634 to 951 native bytes because both branches are present. All six 1M launches improved.

BenchmarkDotNet memory diagnostics on the first candidate used two warmups, three iterations, four invocations per iteration, unroll factor one and in-process Release execution. At one million elements the Float64 SharpTS and idiomatic C# kernels allocated 7,817.02 and 7,816.92 KiB per operation. Int32 allocated 3,911.59 and 3,911.49 KiB. The warm allocation overhead was approximately 100 bytes at this size. Use the multi-process results for wall-clock comparisons.

## Compiled array and object-key measurements

Same-source compiled replay, base `d91391d46398c7a35636696cce14624670d5f4c5`, candidate `6b977e785b085ab343b4cdbc2399e9c8133d567e`, six alternating rounds, SDK 10.0.404, Node v22.23.2. Each SharpTS launch had a separate adjacent Node launch. The historical column uses three new runs of the archived same-source August `572a2e31be0e2a09be0138bc44501b34d6245b51` assembly. Times are median launch means in milliseconds. Ratios use matched rounds. Drivers used their default 100 ms warm-up cap and 300 ms sample target.

| Case | N | August | Base | Node after base | Candidate | Node after candidate | Candidate/base | Node-adjusted | Faster rounds |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `typed-arrays` | 1,000 | 0.0034934 | 0.0065384 | 0.00391635 | 0.0038192 | 0.00403905 | 0.593148 | 0.560008 | 6/6 |
| `typed-arrays` | 100,000 | 0.344975 | 0.612972 | 0.39797 | 0.365414 | 0.398705 | 0.600873 | 0.606939 | 6/6 |
| `typed-arrays` | 1,000,000 | 2.20998 | 4.83413 | 2.88113 | 2.39902 | 2.87371 | 0.496084 | 0.50367 | 6/6 |
| `accumulate` | 1,000 | 0.0042978 | 0.0109824 | 0.0061167 | 0.00567655 | 0.0060422 | 0.514962 | 0.521995 | 6/6 |
| `accumulate` | 100,000 | 0.48825 | 1.14477 | 0.632057 | 0.607943 | 0.62075 | 0.530025 | 0.537575 | 6/6 |
| `accumulate` | 1,000,000 | 3.66566 | 10.1173 | 4.83808 | 4.8387 | 4.69581 | 0.477024 | 0.493951 | 6/6 |
| `int32-kernel` | 1,000 | 0.0033391 | 0.00328425 | 0.00305635 | 0.0030306 | 0.0030573 | 0.915525 | 0.915794 | 6/6 |
| `int32-kernel` | 100,000 | 0.265245 | 0.273728 | 0.296219 | 0.252738 | 0.299417 | 0.927279 | 0.921841 | 6/6 |
| `int32-kernel` | 1,000,000 | 1.99888 | 2.0878 | 2.39835 | 1.85437 | 2.36914 | 0.881839 | 0.882151 | 4/6 |
| `num-overwrite` | 1,000 | 0.003975 | 0.0130168 | 0.00149685 | 0.004073 | 0.00149575 | 0.323235 | 0.324882 | 6/6 |
| `num-overwrite` | 100,000 | 0.287554 | 1.43852 | 0.144385 | 0.295616 | 0.142321 | 0.206598 | 0.209803 | 6/6 |
| `num-overwrite` | 1,000,000 | 2.82043 | 44.1094 | 1.50701 | 3.01944 | 1.57406 | 0.0701521 | 0.0680446 | 6/6 |
| `num-push` | 1,000 | 0.0050851 | 0.0053644 | 0.0025322 | 0.00512685 | 0.0025234 | 0.954026 | 0.956431 | 6/6 |
| `num-push` | 100,000 | 0.365656 | 0.478704 | 0.697754 | 0.379592 | 0.699173 | 0.77375 | 0.764985 | 6/6 |
| `num-push` | 1,000,000 | 4.06983 | 3.95161 | 9.26846 | 4.06936 | 9.472 | 1.01339 | 1.00059 | 3/6 |
| `num-read` | 1,000 | 0.0015718 | 0.0022725 | 0.00050275 | 0.0015095 | 0.00050095 | 0.660515 | 0.657007 | 6/6 |
| `num-read` | 100,000 | 0.154199 | 0.227992 | 0.0467562 | 0.142356 | 0.0469407 | 0.626 | 0.634653 | 6/6 |
| `num-read` | 1,000,000 | 1.5443 | 2.55173 | 0.445381 | 1.48041 | 0.438595 | 0.580115 | 0.607657 | 6/6 |
| `num-write` | 1,000 | 0.0076606 | 0.00666915 | 0.00261975 | 0.0144684 | 0.002652 | 2.06419 | 2.06249 | 0/6 |
| `num-write` | 100,000 | 0.77796 | 0.479353 | 0.726201 | 0.46925 | 0.757374 | 0.977554 | 0.946017 | 4/6 |
| `num-write` | 1,000,000 | 5.46452 | 3.55482 | 9.49484 | 3.58585 | 9.74869 | 1.00144 | 0.982978 | 2/6 |
| `object-keys-accessor` | 10,000 | 0.79325 | 1.56724 | 0.669361 | 1.34593 | 0.67724 | 0.85543 | 0.879175 | 5/6 |
| `object-keys-accessor` | 100,000 | 6.43327 | 11.2095 | 6.73718 | 9.55688 | 6.71593 | 0.842719 | 0.8463 | 6/6 |
| `object-keys-exact` | 10,000 | 1.03142 | 1.22908 | 0.0576504 | 0.936884 | 0.0579996 | 0.753621 | 0.751357 | 5/6 |
| `object-keys-exact` | 100,000 | 3.38923 | 3.4075 | 0.48727 | 2.5467 | 0.513256 | 0.745157 | 0.712212 | 6/6 |
| `object-keys-mutated` | 10,000 | 0.316242 | 0.50208 | 0.04581 | 0.378892 | 0.0464216 | 0.757366 | 0.750623 | 6/6 |
| `object-keys-mutated` | 100,000 | 2.93366 | 4.86843 | 0.454551 | 3.55862 | 0.460109 | 0.738548 | 0.726879 | 6/6 |
| `object-keys-numeric` | 10,000 | 2.10444 | 2.00889 | 1.66304 | 2.06167 | 1.67774 | 1.03184 | 1.012 | 2/6 |
| `object-keys-numeric` | 100,000 | 13.7714 | 14.1853 | 16.6893 | 13.8793 | 16.8338 | 0.974784 | 0.963836 | 4/6 |
| `object-keys-proxy` | 10,000 | 31.8352 | 30.6672 | 8.17119 | 31.3236 | 8.16683 | 0.996495 | 1.0131 | 3/6 |
| `object-keys-proxy` | 100,000 | 141.691 | 162.665 | 81.6205 | 159.777 | 82.952 | 0.984631 | 0.961975 | 5/6 |

### Individual launch means

| Case | N | Base | Node after base | Candidate | Node after candidate |
|---|---:|---|---|---|---|
| `typed-arrays` | 1000000 | 4.86983 / 4.82192 / 4.82038 / 4.82536 / 4.84289 / 4.85705 | 2.86124 / 2.85059 / 2.92677 / 2.88552 / 2.87673 / 3.0056 | 2.83596 / 2.38142 / 2.35765 / 2.40444 / 2.42544 / 2.3936 | 2.95344 / 2.89466 / 2.86138 / 2.84569 / 2.86958 / 2.87784 |
| `accumulate` | 1000000 | 10.0941 / 10.1404 / 10.0615 / 10.1604 / 10.0051 / 11.8136 | 5.07485 / 4.83127 / 4.67587 / 4.84489 / 5.1818 / 4.6938 | 4.84269 / 4.84924 / 4.7806 / 4.83471 / 4.87515 / 4.79956 | 4.6408 / 4.61796 / 4.66363 / 4.728 / 4.83401 / 4.80333 |
| `int32-kernel` | 1000000 | 2.54768 / 2.67065 / 2.15261 / 1.9935 / 1.9822 / 2.02299 | 2.40447 / 2.36673 / 2.39663 / 2.40006 / 2.53697 / 2.38248 | 1.80156 / 1.84624 / 1.81468 / 2.32988 / 2.40362 / 1.8625 | 2.37904 / 2.37213 / 2.34058 / 2.36347 / 2.36615 / 2.43419 |
| `num-overwrite` | 1000000 | 38.5612 / 45.3656 / 49.3154 / 38.617 / 44.5489 / 43.6699 | 1.58702 / 1.50775 / 1.50789 / 1.41071 / 1.50627 / 1.42169 | 3.09008 / 2.96355 / 2.95985 / 2.95273 / 3.11316 / 3.07533 | 1.60816 / 1.4239 / 1.61774 / 1.87822 / 1.53995 / 1.47808 |
| `num-push` | 1000000 | 4.05752 / 3.93844 / 3.957 / 3.84281 / 4.03233 / 3.94622 | 9.81918 / 9.33707 / 9.15807 / 9.19986 / 9.39837 / 9.14475 | 3.82516 / 4.33294 / 4.31356 / 3.57939 / 4.37126 / 3.4499 | 9.46185 / 9.61295 / 9.76027 / 9.48214 / 9.37888 / 9.27514 |
| `num-read` | 1000000 | 2.37695 / 2.62409 / 2.71924 / 2.47938 / 2.68541 / 2.38173 | 0.430033 / 0.463871 / 0.442629 / 0.448134 / 0.552976 / 0.433715 | 1.71004 / 1.53468 / 1.42615 / 1.41301 / 1.54515 / 1.41909 | 0.42859 / 0.433686 / 0.455222 / 0.439019 / 0.48226 / 0.43817 |
| `num-write` | 1000000 | 3.55246 / 4.02366 / 3.53469 / 3.55717 / 3.56023 / 3.50142 | 9.39713 / 9.42822 / 9.79141 / 9.49093 / 9.75272 / 9.49875 | 3.44093 / 4.01873 / 3.53902 / 3.71315 / 3.56615 / 3.60555 | 9.48267 / 9.5958 / 10.0358 / 9.52077 / 9.9215 / 9.90157 |
| `object-keys-accessor` | 10000 | 1.57566 / 1.55253 / 1.55881 / 1.60947 / 1.53978 / 1.75522 | 0.673207 / 0.653861 / 0.665516 / 0.692909 / 0.685339 / 0.663239 | 1.41768 / 1.32249 / 1.62097 / 1.36517 / 1.32272 / 1.3267 | 0.680526 / 0.680434 / 0.676448 / 0.659651 / 0.678032 / 0.653993 |
| `object-keys-exact` | 10000 | 1.15875 / 1.15436 / 1.14547 / 1.29941 / 1.34542 / 1.3158 | 0.0573561 / 0.0570686 / 0.0577663 / 0.0590863 / 0.0575344 / 0.0582849 | 0.685315 / 1.15836 / 0.882831 / 0.862909 / 0.990938 / 1.09564 | 0.0594031 / 0.0583327 / 0.0580731 / 0.0579261 / 0.0575701 / 0.0579014 |
| `object-keys-mutated` | 10000 | 0.502964 / 0.497571 / 0.501197 / 0.494028 / 0.513271 / 0.616416 | 0.047809 / 0.0452423 / 0.0452662 / 0.0447799 / 0.0463538 / 0.0464837 | 0.384937 / 0.372877 / 0.433194 / 0.384906 / 0.363729 / 0.364994 | 0.0475214 / 0.0455047 / 0.0467095 / 0.0461387 / 0.0449355 / 0.0467046 |
| `object-keys-numeric` | 10000 | 2.01511 / 1.98125 / 1.92805 / 2.38774 / 2.24439 / 2.00267 | 1.67483 / 1.6625 / 1.69199 / 1.66098 / 1.65656 / 1.66358 | 2.06397 / 2.05938 / 2.78041 / 2.02832 / 2.38115 / 1.90283 | 1.74885 / 1.65663 / 1.66446 / 1.69087 / 1.66461 / 1.69449 |
| `object-keys-proxy` | 10000 | 32.505 / 30.5191 / 30.7959 / 30.5384 / 30.5046 / 32.7325 | 8.16986 / 8.15368 / 8.75029 / 8.13632 / 8.17253 / 8.29736 | 31.7798 / 38.9933 / 30.8674 / 31.8475 / 30.2199 / 30.4215 | 8.10049 / 8.41507 / 8.17593 / 8.15772 / 8.30866 / 8.1366 |

## Bounded Float64 replay

Same-source builds at first candidate `6b977e785b085ab343b4cdbc2399e9c8133d567e` and bounded candidate `9c7703c4a83e37c50418d20e141fae520b9be91b`, Windows x64 .NET SDK 10.0.404 and Node 22.23.2. Each SharpTS launch has an adjacent Node control. Default budgets and checksum validation are enabled. Each cell is the median of independent per-process means in milliseconds. The raw and Node-adjusted ratios use matched rounds.

### Production driver `int-arrays.ts`

| Case | N | First | Node first | Bounded | Node bounded | Bounded/first | Node-adjusted | Faster |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| int32-kernel | 1,000 | 0.00295145 | 0.0032045 | 0.002972 | 0.0030929 | 1.01664 | 1.06685 | 3/6 |
| int32-kernel | 100,000 | 0.250968 | 0.300165 | 0.24941 | 0.302727 | 0.977644 | 0.981502 | 4/6 |
| int32-kernel | 1,000,000 | 1.80206 | 2.37381 | 1.85713 | 2.41179 | 1.0275 | 1.01234 | 1/6 |
| accumulate | 1,000 | 0.00572905 | 0.00608235 | 0.0037928 | 0.00613965 | 0.66687 | 0.681754 | 6/6 |
| accumulate | 100,000 | 0.610164 | 0.62348 | 0.451053 | 0.625644 | 0.738509 | 0.735567 | 6/6 |
| accumulate | 1,000,000 | 4.88406 | 4.7521 | 3.19717 | 4.69541 | 0.656913 | 0.653213 | 6/6 |

| Case at 1M | First launch means | Adjacent Node | Bounded launch means | Adjacent Node |
|---|---|---|---|---|
| int32-kernel | 1.7939 / 1.7799 / 1.8103 / 2.4265 / 1.7926 / 1.8205 | 2.3526 / 2.4995 / 2.375 / 2.3726 / 2.6896 / 2.3521 | 1.8063 / 1.9248 / 1.9233 / 1.8062 / 1.796 / 1.9079 | 2.353 / 2.3914 / 2.8271 / 2.4126 / 2.411 / 2.4218 |
| accumulate | 4.8502 / 4.8235 / 5.7999 / 5.0284 / 4.9179 / 4.7992 | 4.7375 / 4.7667 / 4.7728 / 4.9428 / 4.6486 / 4.6889 | 3.2075 / 3.1729 / 3.2567 / 3.2987 / 3.1868 / 3.1786 | 4.7023 / 5.6385 / 4.8473 / 4.6653 / 4.6885 / 4.6776 |

### Production driver `typed-arrays.ts`

| Case | N | First | Node first | Bounded | Node bounded | Bounded/first | Node-adjusted | Faster |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| typed-arrays | 1,000 | 0.0039324 | 0.0039511 | 0.00336635 | 0.00394065 | 0.860232 | 0.857394 | 6/6 |
| typed-arrays | 100,000 | 0.369405 | 0.405433 | 0.351597 | 0.40249 | 0.964504 | 0.98011 | 5/6 |
| typed-arrays | 1,000,000 | 2.36833 | 2.92551 | 2.25407 | 2.95502 | 0.958289 | 0.939596 | 5/6 |

| Case at 1M | First launch means | Adjacent Node | Bounded launch means | Adjacent Node |
|---|---|---|---|---|
| typed-arrays | 2.3528 / 2.3625 / 2.3741 / 2.3963 / 2.3926 / 2.3463 | 2.9379 / 2.9221 / 2.9324 / 2.9082 / 2.9289 / 2.8577 | 2.2553 / 2.2229 / 2.2528 / 2.3102 / 2.4744 / 2.2478 | 2.848 / 2.927 / 3.0145 / 2.9831 / 2.8954 / 3.0007 |

### Allocation, initialization and accumulation at one million entries

Three fresh runs per revision, including August `572a2e31be0e2a09be0138bc44501b34d6245b51`. The script allocates a Float64Array, fills it, runs zero, four or eight arithmetic updates, and checks the sum. The per-pass estimates subtract zero-pass timing from the matching launch. These differences include measurement variation.

| Case | N | August | Node August | First | Node first | Bounded | Node bounded | Bounded/first | Node-adjusted | Faster |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| allocation | 1,000,000 | 0.420309 | 0.0180683 | 0.41341 | 0.0177906 | 0.410297 | 0.0177937 | 0.988613 | 0.975216 | 2/3 |
| fill | 1,000,000 | 0.807423 | 1.19538 | 0.922675 | 1.20749 | 0.884548 | 1.22535 | 0.991686 | 0.968832 | 2/3 |
| passes0 | 1,000,000 | 1.26391 | 1.8394 | 1.5723 | 1.87981 | 1.5097 | 1.87589 | 0.984599 | 1.01001 | 2/3 |
| passes4 | 1,000,000 | 3.71408 | 5.40793 | 4.76767 | 5.43383 | 4.81183 | 5.42435 | 1.01943 | 1.02121 | 1/3 |
| passes8 | 1,000,000 | 6.0226 | 8.70133 | 8.03177 | 8.77434 | 7.98094 | 9.39692 | 1.00186 | 0.927653 | 1/3 |
| ms per pass (4) | 1,000,000 | 0.614862 | 0.885445 | 0.798475 | 0.897034 | 0.825533 | 0.891855 | 1.04902 | 1.05511 | 1/3 |
| ms per pass (8) | 1,000,000 | 0.594836 | 0.858395 | 0.80725 | 0.86608 | 0.808905 | 0.93969 | 0.999926 | 0.907293 | 2/3 |

Additional overwrite and accessor probes report warmed per-invocation allocations. Their timings use five warm calls in one process, distinct from the cross-runtime replays.

#### before

```text
after setup: numeric=False, CanGetDouble(last)=False
fill: 24000006.4 bytes, 55.6896 ms, checksum=0
checksum: 0 bytes, 2.5905 ms, checksum=1499998500000
both: 24000009.6 bytes, 49.3528 ms, checksum=1499998500000
after repeated overwrites: numeric=False, CanGetDouble(last)=False
object-keys-accessor(10k): 1691908.8 bytes, 12.7611 ms, checksum=20000
GetKeys only(10k): 1200000 bytes, 4.0184 ms, checksum=20000
consume a single keys array(10k): 491660.8 bytes, 4.0389 ms, checksum=20000
```

#### after

```text
after setup: numeric=True, CanGetDouble(last)=True
fill: 0 bytes, 1.6516 ms, checksum=0
checksum: 0 bytes, 1.5906 ms, checksum=1499998500000
both: 0 bytes, 3.0663 ms, checksum=1499998500000
after repeated overwrites: numeric=True, CanGetDouble(last)=True
object-keys-accessor(10k): 1371953.6 bytes, 4.4395 ms, checksum=20000
GetKeys only(10k): 880000 bytes, 4.0597 ms, checksum=20000
consume a single keys array(10k): 491356.8 bytes, 0.7937 ms, checksum=20000
```
