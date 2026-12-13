# Interpreted numeric calls (#4028)

The interpreter now avoids 632 bytes of allocation per call to a two-argument
numeric addition. At input 35, recursive Fibonacci dropped from 699.75 to
93.43 ms in the longer runs. Node took 57.08 ms. These are medians of
three launch means for the [unchanged driver](../../benchmarks/cross-runtime/scripts/fibonacci.ts).

## What changed

The [earlier optimization](numeric-runtime-4104.md) eliminated allocations
for unary identity calls and guarded numeric recursion. Each recursive step
still walked the AST to find its operator and compute its arguments. When
the operands are the parameter or self-calls on that parameter plus or minus
a constant, the interpreter now reads those offsets and the operator once per
outer invocation. It verifies the live function binding first. The calculation
retains every recursive call, operand order, the base case, the guest depth
limit and the native stack check.

A direct arithmetic return can also use two distinct simple parameters
when both values are numbers. Defaults, rest parameters, coercible objects,
captured variables, guest effects, debugging and cancellation use ordinary
binding. [Regression tests](../../tests/SharpTS.Tests/InterpreterTests/ReturnValueAllocationTests.cs)
cover fallback, binding replacement, stack exhaustion and allocation.
A separate differential check matched Node on 40 guarded expressions and
210 binary arithmetic inputs, using `Object.is(value, -0)` to distinguish zeros.

## Allocation

The host parsed, type-checked and resolved each guest once. It called the
interpreted binding through `CallV2` with a prepared numeric argument array.
With `DOTNET_TieredCompilation=0`, all three current-thread allocation deltas
after two warmups agreed across three fresh processes per build.

| Guest | Input | Result | Base bytes | Updated bytes |
| --- | ---: | ---: | ---: | ---: |
| `sum = sum + (i & 1)` | 10,000 | 5,000 | 1,672 | 1,672 |
| `sum = sum + identityValue(i & 1)` | 10,000 | 5,000 | 1,672 | 1,672 |
| `sum = combine(sum, i & 1)` with `return a + b` | 10,000 | 5,000 | 6,321,672 | 1,672 |
| Fibonacci | 20 | 6,765 | 0 | 0 |
| Fibonacci | 25 | 75,025 | 0 | 0 |

To separate the components, a second host called the ordinary activation
methods directly via prepared delegates with an outer environment active.
It read `GC.GetAllocatedBytesForCurrentThread()` between phases over 10,000
calls, repeating each batch three times after warmup. Both builds produced
the same counts. The optimized calls above bypass these phases.

| Ordinary path, bytes per call | CreateCallEnvironment | BindAndPrepareBodyRV | Debug frame entry and disposal, debugger off | ExecuteBlock |
| --- | ---: | ---: | ---: | ---: |
| Unary identity | 216 | 0 | 0 | 176 |
| Binary addition | 456 | 0 | 0 | 176 |

## Timings

Windows x64, Core i7-14700T, .NET SDK 10.0.405, runtime 10.0.16 and Node
22.23.2. The Release builds used base `3e0b080e2` and a development snapshot
with the numeric changes. Their SharpTS.dll SHA-256 digests were
`1e73fced3f37250ee16e9604d1301eb6164ba020060744ded69e16776aa4119f` and
`25e80414a34169b0d853ef5eb9f3d32328257dc9a55e6a4dc899a915653ded86`.

Run `dotnet SharpTS.dll --no-tsconfig benchmarks/cross-runtime/scripts/fibonacci.ts`
and `node --no-warnings --experimental-strip-types benchmarks/cross-runtime/scripts/fibonacci.ts`.
The first round used base, updated, Node. Each subsequent round moved the first
engine to the end. The first four rows used the full driver. The last two
set `SHARPTS_BENCH_PARAM` to the input, `SHARPTS_BENCH_WARMUP_MS=1500`
and `SHARPTS_BENCH_SAMPLE_MS=800`. All checksums passed before and after
timing. Each cell lists three process means in milliseconds. Concurrent builds
and tests contributed load, particularly during the short runs.

| Input | Result | Warmup / sample ms | Base | Updated | Node |
| ---: | ---: | ---: | --- | --- | --- |
| 10 | 55 | 100 / 300 | 0.02235 / 0.02214 / 0.01504 | 0.00866 / 0.01835 / 0.00420 | 0.00035 / 0.00122 / 0.00039 |
| 20 | 6,765 | 100 / 300 | 1.0847 / 1.7451 / 0.5006 | 0.1310 / 0.4022 / 0.0637 | 0.0691 / 0.1612 / 0.0445 |
| 30 | 832,040 | 100 / 300 | 63.201 / 57.404 / 65.130 | 8.662 / 21.730 / 7.364 | 10.110 / 6.588 / 5.557 |
| 35 | 9,227,465 | 100 / 300 | 867.47 / 673.69 / 720.74 | 96.95 / 261.92 / 79.28 | 135.13 / 64.56 / 60.20 |
| 30 | 832,040 | 1,500 / 800 | 71.824 / 62.468 / 88.611 | 9.938 / 10.496 / 8.756 | 5.895 / 7.217 / 5.440 |
| 35 | 9,227,465 | 1,500 / 800 | 699.75 / 677.12 / 701.48 | 93.54 / 93.43 / 90.66 | 57.08 / 58.13 / 56.90 |

The updated compiler also produced a verified DLL for the same driver.
Three separate launches at the short settings passed all checksums. The
compiled medians for inputs 10, 20, 30 and 35 were 0.000305, 0.02039, 2.870
and 26.30 ms.
