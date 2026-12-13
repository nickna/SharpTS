# Allocation measurements for rest updates, Promise chains and interpreter loops

A locally updated rest array now costs the same as two read-only callbacks in the alternating loop. The compiler keeps the four arguments in private double slots only when every read and write is in bounds and the body cannot expose the array. A separate regression in the ordinary method coerced string concatenation to a number at the indexed write. The public path now preserves the guest value.

The comparison uses Release builds of `e11a07fc1` and `8ab35ab8a` on Windows x64, Core i7-14700T, SDK 10.0.405, runtime 10.0.16. Both use the same [guest sources](../../benchmarks/cross-runtime/scripts) and v3 harness blob `42c613c6909042c6bf7209be21d3372c434bc00d`. The SharpTS.dll SHA-256 digests are `b07579bfa6b60b2ee3ee6d6202df6fef3787441c487446a1123a5cd450fe54c1` and `d925c50f1459cba67939021c07d791c6f3f823aa21a6237f150edad972166869`. The tables measure managed bytes per guest invocation on the calling thread.

## Compiled guests

Use the [rest probe](numeric-rest-and-throw-diagnostics.md#reproduce-the-counters) on each revision. Both `language-hot-paths.ts` and `async-promises.ts` passed IL verification. The rest probe warms each method ten times with prepared arguments. The second callback in the mixed case adds one to slot zero before summing the four slots. The ordinary method still builds a fresh array for escaping aliases and accepts short or nonnumeric input.

| Guest | Input | Result | Base bytes | Candidate bytes |
|---|---:|---:|---:|---:|
| Mixed rest targets | 10,000 | 50,060,000.5 | 3,160,712 | 48 |
| Mixed rest targets | 100,000 | 5,000,600,000.5 | 31,601,400 | 48 |
| Two pure targets | 100,000 | 5,000,600,000.5 | 48 | 48 |
| One parameter target | 100,000 | 5,000,550,000.5 | 48 | 48 |
| Selected declarations | 100,000 | 5,000,550,000.5 | 48 | 48 |
| Fixed target | 100,000 | 5,000,550,000.5 | 24 | 24 |
| Promise chain | 10 | 45 | 2,768 | 2,312 |
| Promise chain | 100 | 4,950 | 16,152 | 11,376 |
| Promise chain | 1,000 | 499,500 | 145,760 | 97,784 |

For the Promise rows, load each verified DLL in PowerShell 7.7 (.NET 11 host). Bind the emitted `$Program.$M_algorithms_promiseThenChain` as `Func<object, Task<object>>` and `$Runtime.ProcessMicrotasks` as an `Action`. Prepare the boxed input before measuring. Invoke the delegate, drain microtasks and read the completed task between calls to `GC.GetAllocatedBytesForCurrentThread()`. After 20 warmups, all three samples at each size agreed. The 1,000-link reduction of 47,976 bytes corresponds to two fewer 24-byte boxes at each of 999 intermediate boundaries. Each link retains its Promise job. The [tests](../../tests/SharpTS.Tests/CompilerTests/StablePrimitivePromiseThenTests.cs) check native arithmetic on captured snapshots, raw seeds, rebinding, later thenables and job order.

## Interpreter

Parse the guest functions once, type-check them and run `new VariableResolver(interpreter).Resolve(body)` before interpretation. Invoke the bindings through `CallV2` with a prepared numeric argument, two warmups and three measured calls, setting `DOTNET_TieredCompilation=0`. Resolving the local bindings matters for the loop optimization. All three samples agreed. The identity rows sum `i & 1` with and without an intervening guest identity call. The sort input uses the driver's two seeded arrays prepared before measurement.

| Guest | Input | Result | Base bytes | Candidate bytes |
|---|---:|---:|---:|---:|
| Inline loop | 10,000 | 5,000 | 321,672 | 321,672 |
| Identity call loop | 10,000 | 5,000 | 4,241,672 | 321,672 |
| Fibonacci | 25 | 75,025 | 95,171,704 | 47,585,648 |
| Generator range | 100,000 | 4,999,950,000 | 39,202,440 | 2,402,440 |
| Shift drain | 1,000 | 499,500 | 578,504 | 154,504 |
| Shift drain | 10,000 | 49,995,000 | 5,864,360 | 1,624,360 |
| Alternating queue | 10,000 | 49,995,064 | 5,627,968 | 1,372,608 |
| Unshift build | 10,000 | 19,999 | 4,024,360 | 1,624,360 |
| Copy both arrays | 1,000 | 2,000 | 17,112 | 17,000 |
| Copy and sort both | 1,000 | 2,149,745,202 | 176,360 | 111,304 |

The identity call now adds zero measured bytes. Fibonacci still creates an activation for each non-leaf call. A separate [binding control](../../tests/SharpTS.Tests/InterpreterTests/BoundFunctionViewTests.cs) preallocated storage for 10,000 receiver views. Reusing the original function's descriptors reduced allocation from 17,440,000 to 720,000 bytes across five warmed samples per build.

The generator measurement covers an arithmetic assignment to a resolved local. Every step still observes the current iterator value and accumulator. The array operations check the live method before argument evaluation and the storage shape afterwards. Sorting retains input order on ties through stable ordering and uses the generic property path for arrays from another VM realm. Compiled membership checks and writes on those foreign arrays remain a separate [VM issue](https://github.com/nickna/SharpTS/issues/4091).
