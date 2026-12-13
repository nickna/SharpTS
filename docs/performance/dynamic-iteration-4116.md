# Compiled dynamic iterator values (#4116)

A loop that adds each item to an uncaptured local can save one **24-byte box per step**. The compiler still acquires the iterator and captures `next` once. After each call and `done` check, it checks for a live compact result with a double field and a numeric accumulator. If either check fails, the ordinary value read and body execute inside the same iterator close region. [Regression tests](../../tests/SharpTS.Tests/CompilerTests/StableCustomIteratorTests.cs) cover method replacement, receiver identity, mixed values, getter order and abrupt completion.

## Allocation profile

| Steps | Verified sum | Dynamic before (bytes) | Dynamic after (bytes) | Exact, both builds (bytes) |
| ---: | ---: | ---: | ---: | ---: |
| 10,000 | 49,995,000 | 819,248 | 579,248 | 19,216 |
| 100,000 | 4,999,950,000 | 8,019,248 | 5,619,672 | 19,216 |

To isolate costs, bind delegates to the generated closure's `Invoke` and the runtime helpers. Set captured `n` to positive infinity and wrap the same closure in a `$TSFunction` for the captured call. Reuse one result for the reads and two boxed doubles for addition. After 10,000 warmups, three batches of 100,000 calls each agreed.

| Operation | Bytes per call |
| --- | ---: |
| Direct `next` producing a fresh result | 32 |
| `InvokeCapturedIteratorNext`, including that result | 32 |
| `GetIteratorDone` | 0 |
| `GetIteratorValue` | 24 |
| `Add` | 24 |

The result and boxed sum still cost 56 bytes per numeric step. The generated dynamic method grew from 1,177 to 1,276 IL bytes. Exact iteration stayed at 566.

## Reproduction

On Windows x64, SDK 10.0.405 and runtime 10.0.16, compile the unchanged [dynamic](../../benchmarks/cross-runtime/scripts/custom-iterator-dynamic-control.ts) and [exact](../../benchmarks/cross-runtime/scripts/custom-iterator.ts) drivers with Release builds before and after the change using `dotnet SharpTS.dll --no-tsconfig --compile <file.ts> --verify -o <file.dll>`. Both drivers passed IL verification. With `DOTNET_TieredCompilation=0`, load each DLL in a .NET 10 host and invoke its entry point with `SHARPTS_BENCH_CASE=disabled`. Invoke the generated static `mutatedCustomIterator` or `stableCustomIterator` via reflection with a prebuilt array containing the boxed input. Report the minimum of three current-thread allocation deltas after three warmups per input.

For elapsed time, run five pairs of fresh processes with default tiering and driver timings, `SHARPTS_BENCH_CASE=custom-iterator-dynamic-control` and `SHARPTS_BENCH_PARAM=100000`. Alternate launch order starting with the baseline. The median launch mean fell from 5.686 to 4.251 ms. Only three pairs improved and other builds and tests overlapped these measurements, so timing is inconclusive.

| Build | Launch means in ms |
| --- | --- |
| Before | 5.686 / 3.810 / 5.837 / 5.204 / 5.825 |
| After | 4.251 / 4.130 / 3.392 / 4.291 / 8.628 |
