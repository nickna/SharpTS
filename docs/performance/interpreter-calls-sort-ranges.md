# Interpreter call, sort and generator measurements

The interpreter saves **208 bytes per ordinary two-parameter call** and **32,272 bytes per pair of 1,000-element sorts** on this host. Summing 100,000 generator yields took **0.314 ms**, down from **3.931 ms** at the median. These are focused Windows x64 comparisons with `b0cace56e`, SDK 10.0.405, .NET 10.0.16 and Node 22.23.2. Builds used Release.

## Managed allocation

Each row reports current-thread bytes from a .NET 10 host with `DOTNET_TieredCompilation=0`. Parse once, check with TypeChecker, resolve with VariableResolver and call each interpreted binding via CallV2 with a prepared argument array. After two warmups, all three deltas from `GC.GetAllocatedBytesForCurrentThread()` agreed. The updated build includes all three changes.

| Guest operation | Calls | Result or sum | Base bytes | Updated bytes |
| --- | ---: | ---: | ---: | ---: |
| `increment(1, 4)` with body `b = b + a; return b;` | 10,000 | 50,000 | 6,160,000 | 4,080,000 |
| Unary identity of 1 | 10,000 | 10,000 | 0 | 0 |
| `sortNumbers(nums) + sortRecords(recs)` | 1 | 2,149,745,202 | 53,072 | 20,800 |
| Sum the first 100,000 nonnegative integers via a generator | 1 | 4,999,950,000 | 2,440 | 2,440 |

For #4028, the assignment in the first row requires an ordinary activation. A distinct environment still holds each call's receiver and both parameters so a closure can observe later assignments. Default values, destructuring, duplicate names and mapped arguments keep their existing binding paths. The [direct return and recursion measurements](numeric-calls-4028.md) cover calls that can omit the activation altogether.

For #3939, use the two seeded arrays from [sort.ts](../../benchmarks/cross-runtime/scripts/sort.ts), each prepared once at length 1,000. Every invocation slices both inputs. On a contiguous, ordinary array the interpreter validates all keys before writing. It sorts numeric keys with original positions as tie breakers, gathers the corresponding values into a pooled buffer and clears that buffer on return. Accessors, NaN, holes and mutations still go through the existing collection and comparison paths. [Sort tests](../../tests/SharpTS.Tests/InterpreterTests/NumericSortKeyTests.cs) exercise ties, wrapped storage and late getters.

## Stock timing runs

Run `dotnet SharpTS.dll --no-tsconfig <driver.ts>` and `node --experimental-strip-types --no-warnings <driver.ts>` with default tiering. These comparisons used the sort and generator changes before adding the second inline parameter slot. Other builds and tests ran on the same host, so the control timings in particular vary widely.

The unfiltered sort driver ran in six fresh pairs with the stock 100 ms warmup and 300 ms sample target. Launch the base first in odd rounds, the candidate first in even rounds, and Node after each SharpTS launch. Each cell gives the launch means in milliseconds, with their median in parentheses. The last column is the median of all twelve Node launches.

| Elements | Base | Updated | Node |
| ---: | --- | --- | ---: |
| 100 | 0.06056 / 0.05700 / 0.06368 / 0.08588 / 0.05521 / 0.05723 (**0.05889**) | 0.06590 / 0.03551 / 0.06801 / 0.04286 / 0.03891 / 0.03449 (**0.04088**) | 0.00974 |
| 1,000 | 0.12777 / 0.10372 / 0.30509 / 0.32283 / 0.12192 / 0.11620 (**0.12484**) | 0.15081 / 0.06565 / 0.14465 / 0.07284 / 0.07331 / 0.06774 (**0.07308**) | 0.24192 |
| 10,000 | 1.20869 / 1.15802 / 1.13908 / 1.22885 / 1.50081 / 1.10491 (**1.18336**) | 1.09807 / 1.03097 / 1.27817 / 1.09047 / 1.18313 / 0.95956 (**1.09427**) | 3.28676 |

For #4030, [language-hot-paths.ts](../../benchmarks/cross-runtime/scripts/language-hot-paths.ts) checks 4,999,950,000 before and after timing. Set `SHARPTS_BENCH_CASE` to each row, `SHARPTS_BENCH_PARAM=100000`, `SHARPTS_BENCH_WARMUP_MS=1500` and `SHARPTS_BENCH_SAMPLE_MS=800`. Rotate base, updated and Node one position per round.

| Case | Base ms | Updated ms | Node ms |
| --- | --- | --- | --- |
| generator-range | 3.381 / 3.931 / 7.227 | 0.314 / 0.265 / 0.593 | 0.964 / 0.994 / 1.155 |
| numeric-assignment-control | 26.174 / 46.503 / 22.325 | 23.492 / 111.296 / 23.856 | 0.0496 / 0.0474 / 0.0510 |

Only a captured intrinsic next method and a numeric range already suspended at a yield can advance the local reduction directly. Each step checks for pending callbacks, debugging, cancellation and shutdown. The interpreter publishes the accumulator before the ordinary enumerator resumes. The [public next and worker measurements](generator-next-4030.md) cover the other resume paths, which this optimization leaves unchanged.

## Concurrent generator runs

With the integrated Release build, launch groups of one, four and eight interpreter processes back to back using the same generator case and budgets. Wait for all processes in each group before starting the next. Alternate the two builds, starting with the base in rounds one and three. Each entry is the arithmetic mean of the group's process means in milliseconds. All 78 processes passed the driver's checks. Tests ran concurrently, so compare the two builds within each round. These samples do not isolate the effect of increasing concurrency.

| Processes | Base | Updated |
| ---: | --- | --- |
| 1 | 3.719 / 12.711 / 10.905 | 0.319 / 1.278 / 0.836 |
| 4 | 5.773 / 4.465 / 4.831 | 0.468 / 0.772 / 0.394 |
| 8 | 5.656 / 5.649 / 5.121 | 0.483 / 0.431 / 0.412 |
