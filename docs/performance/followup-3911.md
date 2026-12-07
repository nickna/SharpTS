# Follow-up performance verification for #3911

The parent is `d91391d46398c7a35636696cce14624670d5f4c5` on [PR #3942](https://github.com/nickna/SharpTS/pull/3942). Its compiler, interpreter and benchmark sources match the previous release measurement at `0333486bff28be27964a9ab2b7d7733af25c391c`. All follow-up measurements use the v3 cross-runtime harness tree `548fa39f3c91dd1a37d8f4e1bcf0148f346be77a` on Windows x64, Intel Family 6 Model 183 Stepping 1, .NET SDK 10.0.404, .NET 10.0.15 and Node 22.23.2. [Parent verification report](performance-3911.md)

## Full release verification

The clean Release run at `379b6de386f73b68ca10d6ec09bea842649e2e5f` recorded **4,032 timings** across 336 cases and 48 families. Each case has three fresh launch means for each of the compiled, interpreter, Node and Bun runtimes. The repository snapshot validator passed. An independent replay checked 1,344 observations against the saved logs, including all 18 worker allocation boundary cases and all three lifecycle cases. [Launch means and checksums for every case](followup-matrix-3911.md)

At one million iterations the interpreter's string build-and-scan fell from **261.52 s to 1.544 s** (169.4× faster). The parent time is the median from the prior verified release matrix. All four runtimes returned 195,000,000. This input was added after August. In the fresh alternating 100,000-iteration replay the interpreter took 144 ms against the parent's 2,527 ms. At 20,000 appends the isolated build loop allocated 1,923,760 bytes, down from 809,842,888. [Paired workloads](followup-paired-3911.md) · [Dispatch and allocation probes](followup-dispatch-3911.md)

The following ratios use the median of three launch means per case. Each case has equal weight in the geometric mean. The Node-adjusted column divides each case's elapsed-time ratio by its Node ratio. The full-matrix comparisons come from separate sessions. The paired controls below used alternating build order on the same host.

| Comparison | Mode | >5% faster | Within 5% | >5% slower | Geometric mean | Node-adjusted |
|---|---|---:|---:|---:|---:|---:|
| Parent, 336 cases | Compiled | 122 | 179 | 35 | 0.838 | 0.845 |
| Parent, 336 cases | Interpreter | 147 | 161 | 28 | 0.910 | 0.918 |
| Parent, 336 cases | Node | 42 | 264 | 30 | 0.992 | 1.000 |
| Parent, 336 cases | Bun | 47 | 259 | 30 | 0.992 | 1.000 |
| November, 315 cases | Compiled | 301 | 9 | 5 | 0.165 | 0.175 |
| November, 315 cases | Interpreter | 299 | 8 | 8 | 0.641 | 0.681 |
| November, 315 cases | Node | 203 | 102 | 10 | 0.942 | 1.000 |
| November, 315 cases | Bun | 203 | 105 | 7 | 0.936 | 0.994 |

The November comparison excludes the 18 subsequently recovered worker cases and the three lifecycle cases whose earlier timings lacked exit validation. The parent comparison includes all 336 cases. Historical workload and SDK differences are described in the [parent report](performance-3911.md).

## The 44 unchanged interpreter cases

Three rounds rotated the August interpreter, parent interpreter, follow-up interpreter and Node on the same host and v3 harness. All ten workload files covering the 44 case IDs matched their August sources. Each imports only the shared harness. The four engines separately produced matching checksums for every case.

| Comparison | >5% faster | Within 5% | >5% slower | Geometric mean |
|---|---:|---:|---:|---:|
| parent / august | 2 | 0 | 42 | 1.6742 |
| candidate / parent | 32 | 9 | 3 | 0.8125 |
| candidate / august | 3 | 1 | 40 | 1.3602 |

See the [44-case replay](followup-cohort-3911.md) for the family ratios, individual launch means and checksums.

## Integrated paired checks

The stable custom iterator at 100,000 values fell from 0.904 to 0.219 ms. In the parent JIT listing the optimized Tier1-OSR loop calls the generated step method. The final optimized loop inlines it. Whole-call allocation stays at 19,216 bytes on both builds. The mutated control retains its generic protocol and allocates 8,020,158 bytes. Its median was 3.037 ms against 3.447 ms for the parent. The added binding and result proofs retain string yields, lexical errors and replaced methods.

Compiled queue drain at 10,000 fell from 0.318 to 0.138 ms, and immediate escaping spread at 100,000 fell from 2.465 to 1.118 ms. Brainfuck(5,000) measured 21.51 and 22.50 ms, a paired ratio of 1.043. Its allocation remains below the 8,192-byte budget. The final Float64 accumulation replay measured 10.42 and 3.36 ms. Both compilers received the same absolute input path and imports. All 14 saved assemblies passed IL verification. [All 12 paired cases](followup-paired-3911.md)

## Rechecking full-suite slowdowns

Twenty-four case/mode combinations took over 15% longer than the parent in the full suite and over 10% longer after adjustment by Node. Each ran again in six alternating filtered pairs with an adjacent Node control for each build (576 fresh processes). Only compiled regex-replace(100) still had a median paired ratio over 1.15. It took 1.757 times the parent time, or 1.769 times after Node adjustment. The larger regex-replace cases in the release matrix stayed within 5%. The 237 bytes of generated IL in the replacement callback match. In the callback, harness, helpers and their direct assembly-defined callees, 26 of the 27 inspected methods matched after resolving metadata tokens. The dynamic Add helper changed. A further four pairs with a 1,500 ms warm-up and 800 ms sample target gave 1.040× raw and 1.028× after adjustment. The magnitude depends on the timing budget. The cause remains open. [All paired outliers and longer-budget controls](followup-rechecks-3911.md) · [Small regex workload issue #3974](https://github.com/nickna/SharpTS/issues/3974)

The fresh-growth array workload at 1,000 elements retained a twofold full-family slowdown in the integrated matrix. Its filtered paired ratio was 0.974. Six earlier filtered pairs also gave near-parent results. The measured growth and fill functions have matching disassemblies. The workload-order effect is tracked separately from the fixed-capacity overwrite. In the final exception rechecks, first and repeated stack reads gave adjusted ratios of 0.968 and 0.879, despite both taking longer in the full release matrix. [Array growth issue #3973](https://github.com/nickna/SharpTS/issues/3973) · [First stack read issue #3941](https://github.com/nickna/SharpTS/issues/3941)

## Remaining release decisions

The array and class replays put the Float64 stencil and large method calls near their August measurements, and the Float64 accumulation and retained spread workloads improved on August. Compiled accessor key enumeration still has a historical gap. More work on it must preserve descriptor filtering, dynamic property mutation and proxy traps. The 44-case interpreter comparison above measures the remaining historical gap separately from the newer million-item string workload. Keep the release tracker open for those decisions and the two small-workload issues. [Accessor keys #3935](https://github.com/nickna/SharpTS/issues/3935) · [Interpreter cohort #3905](https://github.com/nickna/SharpTS/issues/3905) · [Release tracking #3911](https://github.com/nickna/SharpTS/issues/3911)

## Compiler

| Workload | Input | Parent ms | Follow-up ms | August ms |
|---|---:|---:|---:|---:|
| Direct class-field updates | 100,000 | 4.797 | 0.0481 | 0.057 |
| Inherited method | 100,000 | 0.1676 | 0.0560 | 0.0547 |
| Override | 100,000 | 0.1673 | 0.0548 | 0.0486 |
| Super call | 100,000 | 0.1633 | 0.0556 | 0.0553 |
| Retain spread results before consuming them | 100,000 | 3,520 | 99.15 | About 203 |
| Overwrite a fixed-size numeric array | 1,000,000 | 44.109 | 3.019 | 2.820 |
| Float64 stencil | 1,000,000 | 4.834 | 2.254 | 2.210 |
| Float64 accumulation | 1,000,000 | 10.117 | 3.197 | 3.666 |

These component replays used the same TypeScript source and imports for each compiler. The class and spread medians come from three fresh launches. The array medians come from six alternating rounds per change. Float64 stencil and accumulation include a second change that checks the bounds of an eligible loop once. Ineligible loops retain element checks. The August times come from the historical replays identified in the appendices. [Class and spread evidence](followup-classes-3911.md) · [Array and key enumeration evidence](followup-arrays-3911.md)

Direct class-field reuse at 100,000 iterations went from 14,400,072 to 24 allocated bytes per invocation. Retaining 100,000 spread results went from 2,312,320,600 to 56,500,520 bytes. One million fixed-size overwrites went from 24,000,006 bytes to zero. Constructing a fresh array and growing it by indexed writes is a different workload. Its small input slowed in all six full-family rounds, but the six filtered replays gave a paired ratio of 0.951. The two builds generated identical disassembly for both the write and the fill functions.

## Interpreter

On the integrated interpreter, the three sort sizes took 0.209, 0.330 and 0.234 times the parent's elapsed time in paired replays. Dense copies and ordinary record-property reads account for part of the gain. Sparse arrays, getters, proxies, BigInt and throwing conversions have regression coverage. First and repeated stack reads improved by 8% and 24% at default budgets, and by 23% and 24% with a longer warm-up. These are whole-workload measurements. The surrounding loop also sheds 47.2 MB of allocation in the control with no Error construction. The isolated and integrated first-read results differ at short warm-up. [Interpreter timings, allocations and controls](followup-interpreter-3911.md)

## Correctness issues found during the work

| Issue | Observable behavior covered by the fix |
|---|---|
| [#3957](https://github.com/nickna/SharpTS/issues/3957) | A class constructor receiving a dynamic value preserves it. |
| [#3958](https://github.com/nickna/SharpTS/issues/3958) | Strict writes to a frozen numeric array throw. |
| [#3959](https://github.com/nickna/SharpTS/issues/3959) | An iterator can yield a string through an annotated numeric path. |
| [#3960](https://github.com/nickna/SharpTS/issues/3960) | Reading a property of null in a comparator throws. |
| [#3961](https://github.com/nickna/SharpTS/issues/3961) | A typed-array constructor checks the required backing byte capacity. |
| [#3962](https://github.com/nickna/SharpTS/issues/3962) | Comparator subtraction observes both numeric conversions in order. |
| [#3963](https://github.com/nickna/SharpTS/issues/3963) | A compound assignment to a captured iterator counter produces verifiable IL. |
| [#3964](https://github.com/nickna/SharpTS/issues/3964) | A write before a captured lexical declaration throws. |
| [#3965](https://github.com/nickna/SharpTS/issues/3965) | A fractional typed-array index cannot overwrite an integer element. |
| [#3966](https://github.com/nickna/SharpTS/issues/3966) · [#3967](https://github.com/nickna/SharpTS/issues/3967) | Object.keys, values and entries evaluate all arguments before enumeration. |
| [#3968](https://github.com/nickna/SharpTS/issues/3968) | An Int32Array assignment expression preserves a negative-zero result. |
| [#3969](https://github.com/nickna/SharpTS/issues/3969) | Iteration calls a replacement next method installed through a computed key. |
| [#3970](https://github.com/nickna/SharpTS/issues/3970) | A shadowed loop variable uses the iterator of its own lexical binding. |
| [#3971](https://github.com/nickna/SharpTS/issues/3971) | Masked typed-array updates retain their unboxed setter in Brainfuck and bitwise loops. |

The full Windows and Ubuntu CI runs exposed #3971. On the affected build the million-update bitwise loop allocated 72,000,128 bytes and Brainfuck(5,000) allocated 185,051,704 bytes. After the fix, the existing Release allocation tests recorded **128 bytes** and **4,216 bytes** respectively in each of five measurements. The generated update calls the unboxed getter and setter. The IL check also verifies the absence of intermediate Number boxes. All 205 focused bitwise and typed-array tests passed locally.

## Verification and reproduction

The Release solution built with zero errors and warnings. All 279 integrated targeted tests passed. The shadowed iterator, computed-method replacement and signed-zero fixtures matched Node in both modes and passed saved-program IL verification. Across the Test262 subsets all 1,058 outcomes matched the parent, including 800 passes and 258 existing failures, errors or skips. The 698 release outcomes cover await, for-of, array slice, shift and sort. The 360 additional outcomes cover Object.keys, addition, String.prototype.indexOf and typed-array indexed assignment. Full hosted CI passed on the measured revision with 41 successful jobs and one skipped. The native generated-program checks passed across all six platforms, and the Desktop GUI gate passed. [Full CI](https://github.com/nickna/SharpTS/actions/runs/47696697444) · [Native programs](https://github.com/nickna/SharpTS/actions/runs/47697677267) · [Desktop GUI](https://github.com/nickna/SharpTS/actions/runs/47697677249)

The final CLI SHA-256 is `dda8aa06cbac9a8ead072de51173640188cca2791d87f0fae4a1093d4ce959d0`. Use Node 22.23.2 and Bun 1.3.14. From a clean checkout, run the following in PowerShell with a fresh output directory for each run. Set no case filters or timing overrides. The v3 defaults are a 100 ms warm-up cap and 300 ms sampling target.

```powershell
dotnet build SharpTS.sln -c Release -m:1
./benchmarks/cross-runtime/run-benchmarks.ps1 -NoBuild -Launches 3 -OutputDirectory ./artifacts/followup-matrix
./benchmarks/cross-runtime/validate-snapshot.ps1 ./artifacts/followup-matrix/snapshot.json
python docs/performance/checksums-3911.py ./artifacts/followup-checks
```
