# Array and interpreter performance follow-up for #3911

The follow-up uses the same benchmark source for every compiler and the same v3 harness for every interpreter. It builds on [PR #3985](https://github.com/nickna/SharpTS/pull/3985). The [object-array measurements](binding-objects-3911.md) and [numeric-array measurements](binding-arrays-3911.md) give each launch and its adjacent Node control.

## Compiled object destructuring

The compiler now distinguishes the loop's `points` parameter from the captured top-level variable of the same name. It hoists a receiver only when the binding cannot be replaced through a closure, mapped arguments or eval. The fast read checks current bounds and presence, then uses normal property lookup on a miss. The original `string[]` out-of-range reproducer now returns JavaScript `undefined`. [#3986](https://github.com/nickna/SharpTS/issues/3986) · [#3990](https://github.com/nickna/SharpTS/issues/3990)

At 10,000 iterations, destructuring took 0.105107 ms historically, 0.161311 ms on the regressed parent and 0.106067 ms on the follow-up. The follow-up beat the parent in all six rounds. Its within-round ratio against the historical build was 1.002 raw and 0.985 after adjustment by adjacent Node. With a 1,500 ms warm-up it was 1.001 raw and 1.027 adjusted. The 100,000-iteration control also returned close to its historical time. These results support resolving #3986 when the change lands.

The direct-property control at 10,000 iterations improved against the parent in all six rounds and remained 19.3% slower than its historical build by paired median (30.8% after Node adjustment). The historical loop performed an unchecked read. The current loop also handles out-of-bounds reads and holes correctly. The measurements identify the remaining workload gap. Attributing it to an individual guard needs a controlled experiment. [Direct-property follow-up #3997](https://github.com/nickna/SharpTS/issues/3997)

## Compiled numeric arrays

At 1,000 elements in the unfiltered family, the historical build took 26.113 µs, the parent took 16.154 µs and the follow-up took 3.387 µs. The follow-up beat both references in all six rounds with and without the case filter. Its full-family within-round ratio against the parent was 0.220 raw and 0.172 after adjustment by adjacent Node. Omitting the round with the slowest Node control gave 0.219 and 0.215. The 11 other cases all improved against the parent by both measures. These runs support resolving [#3973](https://github.com/nickna/SharpTS/issues/3973) when the change lands.

For eligible loops the compiler can fill a packed numeric prefix by multiplying each induction value by a literal, or accumulate a prefix in JavaScript addition order. The original loop handles receivers, indices and storage that fail the guards. Both helpers still poll cancellation before each iteration and the first condition check. The three compilers each used 8,112, 800,112 and 8,000,112 bytes per call at 1k, 100k and 1M elements across five measured calls per size. On this host the integrated fill and sum compiled to 210 and 222 native bytes, including their cancellation paths.

## Interpreter allocations

Removing numeric-key conversion on typed arrays saved 48 bytes per read/write pair, with no allocation change in the ordinary-array control. Keeping declaration values unboxed and storing an uninitialized marker directly in the lexical slot reduced allocation in interpreted block-heavy code. In the Brainfuck kernel at 50 snippets the three changes together saved 18,032,328 bytes per call and preserved the result of 250. A 1,000-iteration destructuring loop fell from 1,211,272 to 858,912 bytes. [Per-change measurements and probes](binding-allocations-3911.md) · [Numeric-index regression](https://github.com/nickna/SharpTS/issues/3984)

An intrinsic, non-global, non-sticky RegExp test now avoids constructing a match array solely to return a Boolean. A fresh RegExp materializes its descriptor store when needed. Ten thousand successful validations used 36,110,280 bytes on the parent, 9,959,648 with the regex change alone and 9,879,328 on the integrated follow-up. Replaced methods, accessor receivers and custom exec results retain observable behavior. The component fixes [#3987](https://github.com/nickna/SharpTS/issues/3987), [#3988](https://github.com/nickna/SharpTS/issues/3988) and [#3989](https://github.com/nickna/SharpTS/issues/3989). [RegExp probes and checks](binding-regexp-3911.md)

## Interpreter comparison with August

Three launches of each of the ten unchanged families gave a geometric-mean elapsed-time ratio of 0.9088 against the PR parent. Twenty-two cases improved by more than 5%, 17 were within 5% and five slowed by more than 5%. The parent took 1.3596 times August's time in this replay. The follow-up took 1.2356 times August's time. Five cases now beat August by more than 5%, two are within 5%, and 37 remain slower. The later million-item strings case is outside this comparison. [All 44 timing rows and checksums](binding-cohort-3911.md)

Regex validation took 0.449 times the parent's time and 0.655 times August's across its three sizes. Array destructuring went to 0.768 times parent and 1.166 times August. Brainfuck went to 0.865 and 1.314, and Date to 0.798 and 1.337. At the two small inputs used in #3905, elapsed time changed from 16.306 to 15.250 ms for `includes(1000)` and from 1.950 to 1.657 ms for `date-numeric(100)`. August measured 12.541 and 1.139 ms respectively.

Twelve string-intrinsic cases took 1.461 times August's time and ten `Object.keys` cases took 1.485 times August's time. Together they account for 91% of the net log elapsed-time gap across the 44 cases, including the offsets from faster families. The earlier October scope comparison isolated an extra 256 bytes per iteration in braced Date and arithmetic loops. A separate comparison isolated the allocation increase from introducing lexical reservation in declaration-heavy blocks. Neither comparison identifies the cause of the remaining string and object-key timings. [Date and arithmetic boundaries](runtime-scope-3911.md) · [Destructuring boundary](runtime-array-interpreter-3911.md) · [Interpreter tracker #3905](https://github.com/nickna/SharpTS/issues/3905) The narrower investigations track [string search and slicing](https://github.com/nickna/SharpTS/issues/3998) and [Object.keys receiver shapes](https://github.com/nickna/SharpTS/issues/3999).

## Release verification

The measured revision is `2eb089ed8f0f10e275869e34192ee818036f118e`, built on `407eb1f41b3dfed91f48e8b86e207ec15ed819a9`. The parent’s measured compiler came from `95f46221b43e27504e24933c14af669f42fd9728`, whose production sources match the PR base. The unmodified benchmark tree is `548fa39f3c91dd1a37d8f4e1bcf0148f346be77a`. The host was Windows x64 on an Intel Core i7-14700T, running .NET SDK 10.0.404, runtime 10.0.15, Node 22.23.2 and Bun 1.3.14. The final Release SharpTS.dll SHA-256 is `e4270b3c89406c08726c3bfff5b3e53ab24bfcf0b1328fde8bd2007b8cfad18e`.

The clean Release solution built with zero warnings and errors. All 932 targeted xUnit tests passed, including emitted metadata order in standalone and hosted programs. On Test262 revision `d5e73fc8d2c663554fb72e2380a8c2bc1a318a33`, all 774 case/mode outcomes on the 387 selected files matched the parent. The interpreted results were 264 passes, 31 failures, 14 runtime errors, 13 parse errors, 64 skips and one timeout. Compiled results were 265 passes, 44 runtime errors, 13 parse errors, 64 skips and one timeout. Coverage included blocks, `for`, `let`, `const`, lexical destructuring, RegExp test/exec and typed-array at. Full CI recorded 41 successful jobs and one skipped job. [CI run on the measured revision](https://github.com/nickna/SharpTS/actions/runs/47744324305)

The unfiltered Release run covers all 336 case IDs across 48 families in compiled SharpTS, interpreted SharpTS, Node and Bun, with three launches per runtime and 4,032 launch means. Independent checksum verification checked 1,344 runtime/case results, including the worker cases. The table compares medians to the matching 336 cases in the #3985 matrix. The focused same-host, alternating comparisons above establish the effects of individual fixes. [Per-case results and checksums](binding-matrix-3911.md)

| Runtime | Faster by >5% | Within 5% | Slower by >5% | Elapsed-time ratio vs parent | Ratio adjusted by Node |
|---|---:|---:|---:|---:|---:|
| Compiled | 188 | 99 | 49 | 0.991 | 0.978 |
| Interpreter | 221 | 70 | 45 | 0.978 | 0.965 |
| Node | 170 | 118 | 48 | 1.013 | 1.000 |
| Bun | 150 | 147 | 39 | 1.017 | 1.004 |

The full-suite screen flagged 14 compiled and 22 interpreted cases. Adding the small #3905 controls, the five historical-cohort rows that slowed against the parent and the two large compiled release controls yielded 43 distinct cases. Every case ran in six alternating pairs with adjacent Node controls. The six rows that still exceeded both timing thresholds ran in a second independent block. [Individual pairs, selection and full-family comparisons](binding-rechecks-3911.md)

The two large compiled release controls retained their previous gains. Queue drain at 10,000 took 0.12925 ms on the parent and 0.13098 ms on the candidate (paired ratio 1.009). Escaping spread at 100,000 had a paired ratio of 0.994. Compiled invariant-split destructuring at 10k and 100k had paired ratios of 1.033 and 1.044, below the screen. Across the historical, parent and follow-up assemblies, the 376-byte invariant-split kernel had identical decoded instructions, local types and exception regions.

In isolation the interpreter's `includes(1000)`, `date-numeric(100)` and `bounded-arithmetic(1000)` ratios were 0.923, 0.999 and 0.928 against the parent, respectively. These timings use fresh processes and the standard v3 timing budgets. They complement the allocation probes, which time already-parsed guest functions.

Of the six cases remeasured in a second six-pair block, only interpreted `array-shift-drain(1000)` again exceeded both the 15% raw and 10% Node-adjusted screening thresholds. The first block's ratios were 1.311 and 1.283 (five of six pairs slower), and the second's were 1.375 and 1.287 (four of six slower). With a 1,500 ms warm-up cap and 800 ms sampling budget, the same comparison measured 0.993 raw and 0.988 adjusted. The `unshift(1000)` control measured 1.006 and 1.001 at the longer budget. The small queue result is sensitive to the timing budget. Its cause remains open in [#3901](https://github.com/nickna/SharpTS/issues/3901).

Other independently reproduced issues cover RegExp [own-key reflection](https://github.com/nickna/SharpTS/issues/3991), [property deletion](https://github.com/nickna/SharpTS/issues/3992), [quantified captures](https://github.com/nickna/SharpTS/issues/3993), [Unicode matching](https://github.com/nickna/SharpTS/issues/3994) and the [Windows signing-test PID-file race](https://github.com/nickna/SharpTS/issues/3996).
