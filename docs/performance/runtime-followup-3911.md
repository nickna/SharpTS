# Runtime follow-up for #3911

All three compiler builds received identical TypeScript inputs. The 44-case interpreter comparison also uses identical drivers and a single harness for August, the PR parent and the follow-up. The [paired timings](runtime-focused-3911.md) and [historical interpreter cohort](runtime-cohort-3911.md) include individual launches and adjacent or interleaved Node controls.

| Workload | Input | Pre-regression ms | PR parent ms | Follow-up ms | Paired follow-up / parent |
|---|---:|---:|---:|---:|---:|
| Compiled fresh growth, full family | 1000 | 0.0071101 | 0.0136828 | 0.009672 | 0.659 |
| Compiled fresh growth, filtered | 1000 | 0.006953 | 0.0067317 | 0.0033018 | 0.499 |
| Compiled regex replacement, filtered | 100 | 0.0350963 | 0.0352364 | 0.00569285 | 0.163 |
| Compiled regex replacement, 1,500 ms warm-up | 100 | 0.01009315 | 0.00929725 | 0.0035064 | 0.376 |
| Compiled regex replacement, full family | 10000 | 0.9920526 | 0.9736892 | 0.3445934 | 0.353 |
| Compiled regex replacement, full family | 100000 | 9.009818 | 9.045028 | 3.455247 | 0.382 |
| Interpreted arithmetic | 1000 | — | 1.011431 | 0.8992928 | 0.725 |

## Compiled arrays and regex replacement

For a counted loop writing a pure numeric expression of its native induction variable, the compiler checks the bound and packed storage before entering a direct write loop. It publishes length at each write and keeps the cancellation check. A packed read accepts the native counter after an unsigned bounds check. Guard failures go through ordinary property access. Receivers that can be shadowed or rebound use live lookup. [Fresh-growth slowdown](https://github.com/nickna/SharpTS/issues/3973) · [Receiver-cache correctness](https://github.com/nickna/SharpTS/issues/3983)

Five direct allocation samples at each size returned the same result on both builds. Creating and reading 1,000, 100,000 and 1,000,000 elements used 8,112, 800,112 and 8,000,112 bytes per call, respectively. On the component build the fully optimized native code for `numWrite` shrank from 483 to 400 bytes. The reported full-family effect varied with JIT settings and workload order. Lowering the cost of the guarded loop addresses this workload without identifying a single historical tier transition as its cause.

For a proven primitive string, a global plain-text regex literal and a literal replacement without substitution tokens, the compiler emits ordinal string replacement. Regex metacharacters, other flags and substitution tokens keep their regex behavior. Live string methods and regex arguments that can escape retain ordinary dispatch and fresh identity. The unchanged benchmark callback shrank from 237 to 201 IL bytes. At 100,000 replacements, the direct probe retained its 2,300,000 checksum and used 7,200,000 bytes versus 7,200,256 on the parent. [Small regex slowdown](https://github.com/nickna/SharpTS/issues/3974) · [Prototype dispatch](https://github.com/nickna/SharpTS/issues/3975) · [Literal identity](https://github.com/nickna/SharpTS/issues/3977)

The six full-family pairs still put the follow-up at 1.413× historical elapsed time (1.420× with adjacent Node adjustment). The candidate beat the parent in all six pairs and trailed the historical build in all six. In isolation it beat the historical build in all six. The candidate used 128 invocations per batch in both configurations. The historical build published normal Tier 1 entry code for `numWrite` 123–126 ms before the first full-family result, versus 17–19 ms on the follow-up. All builds published optimized loop bodies within 4 ms of initial JIT start. The traces do not identify how much of the measured interval ran at each tier. The full-family gap remains open in #3973. [Trace table and reproduction](runtime-focused-3911.md#jit-publication-during-the-first-numeric-array-case)

The pre-regression and PR-parent small-regex medians were within 1% in this replay. The follow-up beat both with the standard and extended timing budgets, and improved the two larger original inputs. These measurements support closing #3974 when the change lands.

## Interpreter comparisons

The scope change avoids a fresh environment and async-local frame transitions in expression-only blocks. A separate change reserves lexical names directly from repeated statement lists while preserving the temporal dead zone. Packed `includes` traverses contiguous storage and falls back to live property reads when required. Its new Test262 passes cover indexed getters and observable length boundaries. [Scope allocation and historical boundary](runtime-scope-3911.md) · [Array component probes](runtime-array-interpreter-3911.md) · [Observable array reads](https://github.com/nickna/SharpTS/issues/3976)

| Comparison | Faster by >5% | Within 5% | Slower by >5% | Geometric mean elapsed-time ratio |
|---|---:|---:|---:|---:|
| parent / august | 4 | 1 | 39 | 1.3399 |
| candidate / parent | 28 | 13 | 3 | 0.9269 |
| candidate / august | 4 | 2 | 38 | 1.2419 |

Across its two input sizes, `array-includes` was within 4.0% of August by geometric mean. Destructuring remained 1.87× August, regex validation 1.68× and Brainfuck 1.63×. The Date family took 5.5% less time than the parent overall and remained 1.48× August. The smallest Date case moved in the opposite direction in the cohort. The matched [rechecks](runtime-rechecks-3911.md) cover it and the two other cases more than 5% slower than the parent.

An additional historical check isolated the numeric typed-array indexing change at `57a3f5d34` against parent `27ccc4f65`. Across four matched launches, 10,000 read/write pairs added 80,000 bytes, and an ordinary-array control had no allocation change. Running the unedited Brainfuck kernel at 50 on a prebuilt program added 434,848 bytes (0.24%) and returned 250 on both engines. This accounts for a small index-handling cost. The broader Brainfuck time gap still needs attribution. [Typed-array boundary, controls and individual results](https://github.com/nickna/SharpTS/issues/3984)

The 44-case geometric mean fell from 1.3399× August elapsed time on the PR parent to 1.2419× on the follow-up. There are 38 cases still more than 5% slower than August. #3905 remains open for the historical costs that the component probes have yet to explain.

## Verification

The candidate is `95f46221b43e27504e24933c14af669f42fd9728`, based on `44251ba738da55aba92c501cad16f74cb897f745` from [PR #3972](https://github.com/nickna/SharpTS/pull/3972). The pre-regression compiled reference is `0333486bff28be27964a9ab2b7d7733af25c391c` and the historical interpreter is `572a2e31be0e2a09be0138bc44501b34d6245b51`. The unchanged benchmark tree is `548fa39f3c91dd1a37d8f4e1bcf0148f346be77a`. The integrated Release CLI has SHA-256 `b8a91e8add7d982249ea500532a176eeb29bb80464da8d5001d7a7b8491553ee`.

Windows x64 build 29639, Intel Family 6 Model 183 Stepping 1, .NET SDK 10.0.404, .NET 10.0.15, Node 22.23.2 and Bun 1.3.14. The v3 default is 100 ms warm-up and 300 ms sampling. The full unfiltered suite measured three fresh launches in each of four runtimes for 336 cases across 48 families. The snapshot validator checked the result and a separate untimed run verified 1,344 checksum observations, including 18 worker allocation cases and three worker lifecycle cases. Processes ran full families in their original case order. The broad comparison baseline is `379b6de386f73b68ca10d6ec09bea842649e2e5f`, the measured production revision of #3972. Only documentation changed between that revision and the focused parent `44251ba73`. [Full launch means and checksums](runtime-matrix-3911.md)

| Runtime | Faster by >5% | Within 5% | Slower by >5% | Geometric mean vs #3972 | Adjusted by Node |
|---|---:|---:|---:|---:|---:|
| Compiled | 23 | 72 | 241 | 1.040 | 0.971 |
| Interpreter | 138 | 123 | 75 | 0.975 | 0.910 |
| Node | 5 | 89 | 242 | 1.071 | 1.000 |
| Bun | 6 | 99 | 231 | 1.067 | 0.996 |

The Release solution build passed and 1043 targeted tests passed. The separate Test262 run compared 544 case/mode outcomes with the parent using the repository feature skip list. Of these, 542 were unchanged and two interpreter failures became passes. Full hosted CI passed on the measured production commit. [CI run](https://github.com/nickna/SharpTS/actions/runs/47721873282)

Additional correctness reports cover [raw ordinary-array assignment](https://github.com/nickna/SharpTS/issues/3978), [surplus arguments in compiled `includes`](https://github.com/nickna/SharpTS/issues/3979), [destructuring helper shadowing](https://github.com/nickna/SharpTS/issues/3980), [destructuring after replacing the intrinsic iterator](https://github.com/nickna/SharpTS/issues/3981) and [unchecked array-key coercion](https://github.com/nickna/SharpTS/issues/3982).

Across separately timed full matrices, compiled time was 4.0% higher than on #3972 and interpreted time was 2.5% lower. Node took 7.1% longer and Bun 6.7% longer. With the corresponding per-case Node adjustment, compiled and interpreted time were 2.9% and 9.0% lower. The filtered pairs below provide same-session controls.

Against the November release snapshot (`5bb1e8eb975ab96e0e0f5527a0e4fda1443d2738`), 315 comparable case IDs across 46 families gave geometric elapsed-time ratios of 0.1714 compiled, 0.6257 interpreted, 1.0081 Node and 1.0004 Bun. The 18 recovered allocation-boundary worker cases and three lifecycle cases whose earlier timings lacked validated exit status are excluded here. All 21 are included above against #3972. The November SDK was 10.0.400 on the same host, with the same Node and Bun versions. [Prior comparison and exclusions](followup-3911.md)

## Targeted rechecks

The full matrix flagged 25 case/mode comparisons above both thresholds (15% raw and 10% after Node adjustment). The union with the three historical cohort slowdowns and two release controls contained 29 comparisons. Each ran in six alternating, isolated pairs with its own adjacent Node runs. [Screening ratios, isolated ratios and individual launches](runtime-rechecks-3911.md)

Only compiled `object-destructure-varying(10000)` still exceeded both screening thresholds in isolation. All six pairs took longer on the candidate, with paired ratios of 1.384 raw and 1.392 after Node adjustment. Both builds returned 50,000. In the saved IL, the parent checked the array once before the loop and cached the result. The candidate checks it inside each iteration. The guard for stale receivers also rejects a parameter when a distinct captured variable has the same name. A binding-specific proof is needed to recover the hoist while preserving the shadowing and reassignment fixes. [New performance issue #3986 and IL comparison](https://github.com/nickna/SharpTS/issues/3986)

Four additional pairs with a 1,500 ms warm-up cap and 800 ms sample target reproduced the slowdown. Varying destructuring at 10,000 took 1.351× the parent time (1.346× after Node adjustment), its direct-property control took 1.265× (1.287× adjusted), and varying destructuring at 100,000 took 1.356× (1.362× adjusted). Every raw and adjusted pair took longer. [Extended rechecks](runtime-rechecks-3911.md#extended-warm-up-for-varying-object-reads)

The other 24 full-suite flags fell below at least one of the thresholds with the case and input filtered. Execution order and calibration differ in the unfiltered family. In the three historical cohort cases that slowed against the parent, isolated paired candidate/parent ratios were 1.006 for `date-numeric(100)`, 0.816 for `object-keys-numeric(100000)` and 0.984 for `regex-validator(10000)`. The corresponding Node-adjusted ratios were 1.013, 0.796 and 0.995.

The large compiled release controls retained their earlier gains. Queue drain at 10,000 measured 0.1450 ms on the parent and 0.1412 ms on the follow-up (paired ratio 0.983). Escaping spread at 100,000 measured 1.2327 and 1.1995 ms (0.986). The preceding release comparison had measured 0.318 ms for queue drain and 2.465 ms for escaping spread on its older reference. [Earlier paired measurements](followup-paired-3911.md)

## Reproducing the release measurements

Use a clean checkout of the measured revision and the tool versions above. Clear `SHARPTS_BENCH_*` and any JIT overrides. Give each run fresh output directories.

```powershell
dotnet build SharpTS.sln -c Release -m:1
./benchmarks/cross-runtime/run-benchmarks.ps1 -NoBuild -Launches 3 -OutputDirectory ./artifacts/runtime-matrix
./benchmarks/cross-runtime/validate-snapshot.ps1 ./artifacts/runtime-matrix/snapshot.json
python docs/performance/checksums-3911.py ./artifacts/runtime-checks
```

For isolated comparisons, build the CLIs in separate checkouts and pass each the same absolute TypeScript path in the measured workload tree. Set `SHARPTS_BENCH_CASE` and `SHARPTS_BENCH_PARAM` to the case name and input in the tables. For compiled runs, first use `dotnet <cli> --no-tsconfig --compile <driver.ts> -o <program.dll> --verify`, then run `dotnet <program.dll>` in a fresh process. For interpreted runs, use `dotnet <cli> --no-tsconfig <driver.ts>`. Run the same driver through `node --experimental-strip-types --no-warnings <driver.ts>` immediately after each process. Alternate which build runs first. Clear both filters to replay the full family.
