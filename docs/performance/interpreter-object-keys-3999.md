# Interpreter Object.keys allocation and controls

At 10,000 iterations the five guest workloads allocated 16–50% fewer bytes than main. An ordinary four-name result now costs the same 256 bytes as creating a fresh array and appending four existing strings. A proxy must still run its traps. Avoiding descriptor objects for the ordinary target in the benchmark saved about 44.6 MB per 10,000 iterations. [Issue #3999](https://github.com/nickna/SharpTS/issues/3999) · [Workload source](../../benchmarks/cross-runtime/scripts/object-keys.ts)

## Bytes per invocation

The full guest functions in the first table include record and proxy creation, mutation, trap execution, result consumption and the checksum. Every invocation returned the indicated checksum. Values are medians from three independent Release processes per revision.

| Guest function at 10,000 | Checksum | August | Main | Candidate |
|---|---:|---:|---:|---:|
| exactRecordKeys | 40,000 | 18,802,544 | 13,283,072 | 11,123,072 |
| numericRecordKeys | 10,000 | 27,261,120 | 27,716,296 | 22,221,648 |
| mutatedRecordKeys | 30,000 | 18,722,424 | 13,282,928 | 11,042,928 |
| accessorRecordKeys | 20,000 | 18,644,584 | 13,284,512 | 10,964,512 |
| proxyRecordKeys | 30,000 | 92,485,893 | 89,680,709 | 45,038,762 |

| Control | August | Main | Candidate |
|---|---:|---:|---:|
| Length and checksum loop, 10,000 iterations | 10,242,280 | 8,562,864 | 8,562,864 |
| Join, comparison and checksum loop, 10,000 iterations | 16,322,376 | 19,363,080 | 16,083,080 |
| One direct keys call, four ordinary names | 856 | 472 | 256 |
| One direct keys call, 512 ordinary names | 17,280 | 8,768 | 4,320 |
| One direct keys call, three array indices and one name | 976 | 592 | 376 |
| One direct keys call, one data and one accessor property | 840 | 472 | 240 |
| One direct keys call, two-key proxy | 8,200 | 8,024 | 3,560 |
| Create a fresh guest array and append four strings | 184 | 256 | 256 |

The new path fills the final array while scanning creation order once. It sorts just the canonical index keys and prepends them to the result. An object with explicit descriptors starts with a small result buffer because most keys may be hidden. A separate ordinary object with 100,000 nonenumerable names and one visible name returned the single key and allocated 256 bytes after warm-up, down from 472 on main.

The first component reduced the numeric workload to 25,501,648 bytes while the retained-array join control still allocated 19,363,080 bytes. The final lookup change saved exactly 3,280,000 more bytes in both the full workload and the join control, or 328 bytes per join. The pure length control and the direct numeric enumeration control had the same allocation across these two builds.

The numeric workload calls `join(",")` on each new keys array. On reading an unmodified virtual method from the array's actual prototype, the interpreter previously constructed an own-property descriptor and looked up the method a second time to fill its value. The final implementation reads the live method directly. Explicit properties still go through descriptor lookup so null, undefined and getters preserve their behavior. A static callback also removes an allocation on hits in the prototype's method cache.

For proxies the interpreter still looks up the descriptor trap for each string key. When the trap is absent and the target is an ordinary record, it reads the live enumerability flag directly. An extensible ordinary target with only default configurable descriptors also needs no target-descriptor walk to validate a unique, correctly typed trap result. The guard excludes live namespace bindings, wrappers and derived types. The general path retains duplicate, nonconfigurable and nonextensible target checks.

An isolated check called the built-in on a retained two-key proxy 10,000 times after 10,000 warm-ups. The three main process means were 7.209, 8.615 and 7.181 µs per call (median 7.209). The enumeration component means were 3.319, 3.488 and 3.481 µs (median 3.481). All six runs returned two keys per call.

## Isolated numeric-key timing

The unfiltered replay took 1.066× main's time at 10,000 iterations and 0.630× at 100,000, comparing medians across three launches. To recheck the smaller case, run the original driver with the same three Release CLIs and default JIT settings. Set `SHARPTS_BENCH_CASE=object-keys-numeric`, `SHARPTS_BENCH_PARAM=10000`, `SHARPTS_BENCH_WARMUP_MS=2000` and `SHARPTS_BENCH_SAMPLE_MS=2000`. The cohort used a 100 ms warm-up and 300 ms sampling target and ran every case in the driver. The separate checksum run returned 10,000 on all four engines. [Unfiltered replay and checksums](interpreter-cohort-3999.md)

Each cell gives a SharpTS launch mean followed by its immediately subsequent Node v22.23.2 launch mean, in milliseconds. Each launch used a fresh process. A, M and C denote August, main and the final candidate.

| Round | Order | August / Node | Main / Node | Candidate / Node |
|---|---|---:|---:|---:|
| 1 | MCA | 29.90551 / 1.79152 | 32.89200 / 1.70701 | 32.40091 / 1.71886 |
| 2 | CAM | 27.28975 / 1.77867 | 33.03619 / 1.75245 | 40.92974 / 1.71912 |
| 3 | AMC | 27.05361 / 1.69024 | 37.06136 / 1.69993 | 34.93581 / 1.78669 |
| Median | | 27.28975 / 1.77867 | 33.03619 / 1.70701 | 34.93581 / 1.71912 |

The isolated candidate took 1.058× main's time by the ratio of medians. It finished faster than main in two of three rounds. The median within-round ratio was 0.985×, or 0.978× after dividing each SharpTS mean by its adjacent Node mean. The comparison with main changes direction across rounds and estimators. August finished faster than the candidate in all three rounds.

## Historical allocation boundary

The adjacent revisions around lexical binding reservation show a cost shared by the guest loops. They also provide a control for changes in the underlying built-in.

| Bytes per invocation | Before `f30d0cc09` | After `60e8982cd` | Difference |
|---|---:|---:|---:|
| exactRecordKeys(10000) | 17,922,792 | 21,923,312 | +4,000,520 |
| numericRecordKeys(10000) | 26,436,016 | 30,436,536 | +4,000,520 |
| Length and checksum loop | 8,482,584 | 12,483,104 | +4,000,520 |
| Join and checksum loop | 14,562,680 | 18,563,200 | +4,000,520 |
| Retained four-key record | 944 | 944 | 0 |
| Retained mixed numeric record | 1,064 | 1,064 | 0 |

The original functions and controls each declare one block-local result per iteration. Both controls keep a single result array outside the loop. They reproduce the same 4,000,520-byte increase without enumerating a record. Later interpreter changes reduced this cost, and the remaining join-control allocation on main exceeds August by 3,040,704 bytes. Other contributions to the full-family elapsed-time gap remain unassigned. [Lexical reservation change](https://github.com/nickna/SharpTS/commit/60e8982cd) · [Previous block-scope analysis](runtime-array-interpreter-3911.md)

## Reproduction

Build Release on Windows x64, Intel Core i7-14700T, .NET SDK 10.0.404 and runtime 10.0.15. The August source was `572a2e31be0e2a09be0138bc44501b34d6245b51`. Main was `21e77db1b3a681e31fc7a12174a0cf9b8f70f335`. The enumeration component CLI had SHA-256 `3b0f6efe5d0de1904d3e7bd26246a0a6afb1f90d8dc1572aec11615c859f022c`. The final candidate was `b5bac4f5039b7db3f3bc09ad03f16c5b589411d9`, CLI SHA-256 `af20fd0c1246788c2a3a5460b431b3b11f785db56a6b2df009119d739a760b15`. All direct probes disabled .NET tiering and used the same driver blob, `a3e8b8e5b7af919d4a2f8159bbb399aa92542e83`.

1. Put the five original function declarations from the workload into one source string. Use `new Parser(new Lexer(source).ScanTokens()).ParseOrThrow()`, then `interpreter.Interpret(declarations, new TypeChecker().Check(declarations))` once per process. Resolve each function from the interpreter's environment and call its `ISharpTSCallable.CallV2` with a retained one-element argument array containing `RuntimeValue.FromNumber(10000)`.
2. For the length control replace the record with `["alpha","beta","gamma","delta"]`. For the join control use `["1","2","10","first"]`. Inside each loop bind the retained array to the same local variable as the original keys result and retain the original checksum expression.
3. For each guest function, warm three complete invocations, take `GC.GetAllocatedBytesForCurrentThread()` immediately before and after three more and divide the difference by three. Check each returned number against the table. For the controls the length and join checksums were 40,000 and 10,000 respectively.
4. For direct built-in controls, resolve `ObjectBuiltIns.GetStaticMethod("keys")` once, reuse the target and argument array, and consume the returned `SharpTSArray.Length`. Warm 500 calls and measure another 500. Use the benchmark keys for the four-name, numeric and accessor shapes and `field0` through `field511` for the larger record. The proxy handler returns `Reflect.ownKeys(target)` for a two-property target. The fresh-array control constructs `new SharpTSArray()` and calls `Add` on each of the four retained strings.
