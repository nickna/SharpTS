# Follow-up performance verification for #3911

The parent is `d91391d46398c7a35636696cce14624670d5f4c5` on [PR #3942](https://github.com/nickna/SharpTS/pull/3942). Its compiler, interpreter and benchmark sources match the previous release measurement at `0333486bff28be27964a9ab2b7d7733af25c391c`. All follow-up measurements use the v3 cross-runtime harness tree `548fa39f3c91dd1a37d8f4e1bcf0148f346be77a` on Windows x64, Intel Family 6 Model 183 Stepping 1, .NET SDK 10.0.404, .NET 10.0.15 and Node 22.23.2. [Parent verification report](performance-3911.md)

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
