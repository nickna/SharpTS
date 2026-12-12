# Allocation checks for the December runtime follow-up

The largest reductions came from avoiding work inside loops. Selecting between two proven rest functions now allocates 48 bytes in 100,000 calls. A braced conditional that creates 98 errors in 100,000 iterations dropped from 48.2 MB to 3.4 MB. These results measure managed allocation. Elapsed time also depends on JIT tier and host load.

## Builds and controls

Windows x64, .NET SDK 10.0.405, runtime 10.0.16, Node 22.23.2. Both builds used the same [drivers](../../benchmarks/cross-runtime/scripts) and v3 harness (Git blob `42c613c6909042c6bf7209be21d3372c434bc00d`). The base was `38ec2dc2318c0d49e0c744817ced0626fe1d8244`. The integrated production commit was `fda9569dd8942e8821ef6508319f9bbfb62fa2e7`.

| Release CLI | SharpTS.dll SHA-256 |
|---|---|
| Base | `3A111662D9A0F2F77BDAE2F091911E3DF7EF0B46E68739DDE667F4A06481011E` |
| Development build before the conditional scope change | `607CC3C1965BAD9DAEC8E191F81E6E3A030F373F0889E1B0FD8CDEEA50FE47A3` |
| Integrated build | `E8C8DEC896BE6EEEF85FDA74B94210ED842F4F2FE3D208C936B7EF21AE9798B5` |

The first three sections compare base with the development build. The last section includes the integrated build. An experimental host error formatter in the development build was dropped after checking which path guest errors actually take.

## Compiled calls and proxy keys

The [rest probe](numeric-rest-and-throw-diagnostics.md#reproduce-the-counters) verified all 21 results per build. In `selectedNumericRest` the baseline resolved methods inside the loop and called generic Add at IL 017a. The new loop calls the selected companion at 00c3 or 00ef after polling for cancellation, adds doubles at 00f4 and boxes at 0101 on exit. The fallback still calls generic Add at 0247.

| Case | Input | Base bytes | Development bytes |
|---|---:|---:|---:|
| Selected declarations | 0 | 24 | 48 |
| Selected declarations | 10,000 | 1,440,024 | 48 |
| Selected declarations | 100,000 | 14,400,024 | 48 |
| One function parameter | 100,000 | 48 | 48 |
| Two pure parameters | 100,000 | 48 | 48 |
| One mutating target | 100,000 | 31,601,400 | 31,601,400 |

The extra box costs 24 bytes even when the loop never runs. At 100,000 calls the selected case returned 5,000,550,000.5. Both alternating cases returned 5,000,600,000.5. The mutating target still needs its own rest array and is tracked in #4087. The fixed and alias controls remained at 24 and 120 bytes.

Using the [proxy probe](proxy-and-generator-diagnostics.md#compiled-proxy-allocation), three fresh CLRs agreed on the following bytes per enumeration at 10,000 calls. Both guests passed IL verification. The target can change during trap lookup, so every key checks the current descriptor state. Old guests on the new host and new guests on the old host both reproduced the descriptor mutation trace `a,extra 4`.

| Receiver | Checksum | Base | Development |
|---|---:|---:|---:|
| Proxy with ownKeys | 30,000 | 2,112.48 | 1,040.36 |
| Forwarding proxy | 20,000 | 1,448.23 | 376.11 |
| Ordinary Reflect.ownKeys | 20,000 | 192.05 | 192.03 |

## Interpreted calls and generators

Parse and check once, then invoke the guest binding with `CallV2`. With tiering off and two warmups, subtract the current-thread allocation of the inline sum of `i & 1` from the same loop using an identity function. All three processes gave 472 → 392 bytes per call at both 1,000 and 10,000 iterations. The single-parameter environment dropped from 256 to 216 bytes and entering and restoring the scope from 216 to 176. Recursive Fibonacci(25) returned 75,025 and used 114,594,520 → 95,171,720 bytes. This leaves a substantial performance gap in #4028.

The [generator probe](proxy-and-generator-diagnostics.md#interpreted-generator-handoffs) warmed 1,000 items and checked 4,999,950,000 for 100,000 items. These are median process-wide bytes over three launches, including worker threads. The generator and the loop still advance one item at a time. The native path observes the captured next method and reads return on early exit. The public next method still produces distinct results.

| Consumer | Base | Development |
|---|---:|---:|
| Direct sum | 3,226,512 | 3,201,712 |
| for…of | 113,604,960 | 39,204,400 |
| Public next | 113,630,144 | 105,629,928 |
| Worker-only for…of | 116,830,848 | 42,430,176 |

## Interpreted string scaling

For #3940, the base already uses an append chain. The change stores the prefix and suffix in one object. After a warmup at each size, a checked call to the build-only loop returning length allocated the amounts below. The prebuilt scan at one million used 64,001,848 → 64,001,672 bytes. The complete unchanged `stringWork` returned 195,000,000 and used 164,008,488 → 140,004,216 bytes. This case has no August match.

| Appends | Base bytes | Development bytes |
|---|---:|---:|
| 1,000 | 98,712 | 75,304 |
| 5,000 | 482,712 | 363,304 |
| 10,000 | 962,712 | 723,304 |
| 20,000 | 1,922,712 | 1,443,304 |
| 1,000,000 | 96,002,992 | 72,003,320 |

## Separating stack reads from branch scopes

For #3941, [ordinary interpreted guest errors](../../src/SharpTS/Runtime/Types/SharpTSErrorClass.cs) store the stack at construction. Outside VM evaluation the value here is `Error: sparse`. Reading 98 preconstructed errors returned 1,274 on both first and repeated reads. Those two passes allocated the same amount within each build (53,312 bytes on base and 43,904 integrated). The earlier timing variation cannot be attributed to lazy stack formatting.

In [exceptions.ts](../../benchmarks/cross-runtime/scripts/exceptions.ts) the first read uses an expression branch. Construction and repeated reads declare variables in braced branches. To isolate the scope cost, replace construction with `const help = "sparse"` and sum its length. Use the same cadence of 1,024 over 100,000 iterations. Three warmed current-thread samples agreed for every row. The integrated change keeps branch bindings local while avoiding the empty outer environment on every iteration (#4086).

| Control | Result | Base bytes | Development bytes | Integrated bytes |
|---|---:|---:|---:|---:|
| Count hits | 98 | 3,202,184 | 3,202,008 | 3,202,008 |
| Braced constant | 588 | 48,046,088 | 40,038,072 | 3,238,072 |
| Construction and message length | 588 | 48,166,040 | 40,158,024 | 3,358,024 |
| First stack read | 1,274 | 3,322,136 | 3,321,960 | 3,321,960 |
| Repeated stack read | 1,274 | 48,241,304 | 40,233,288 | 3,433,288 |
