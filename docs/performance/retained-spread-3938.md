# Compiled retained spread after local numeric updates (#3938)

At 100,000 records the median launch mean fell from **100.91 to 83.80 ms**. Each of the five paired runs improved. At 10,000 records the timing ranges overlap. The compiler keeps fresh numeric fields in a local struct until the last statement of a loop iteration appends that row. A single dictionary then receives the updated fields in insertion order. The compiler skips this optimization if the result has an earlier alias, an opaque field initializer or an observable property definition before the append. [Regression tests](../../tests/SharpTS.Tests/CompilerTests/ObjectSpreadAllocationTests.cs)

## Allocations

| Rows | Checked sum | Base bytes | Candidate bytes |
| ---: | ---: | ---: | ---: |
| 10,000 | 100,030,000 | 5,702,512 | 5,462,512 |
| 100,000 | 10,000,300,000 | 56,501,272 | 54,099,712 |

The retained loop removes one boxed double per row, about 24 bytes. Each row still has its own dictionary and boxed fields after the append. The second pass still mutates the retained records. See the [earlier breakdown of construction and consumption](followup-classes-3911.md#retained-spread-and-escape-controls).

On Windows x64 with SDK 10.0.405 and runtime 10.0.16, compile the [unchanged driver](../../benchmarks/cross-runtime/scripts/object-spread.ts) on `623daec84` and the candidate with `dotnet SharpTS.dll --no-tsconfig --compile benchmarks/cross-runtime/scripts/object-spread.ts --verify -o spread.dll`. Both builds passed IL verification. The `$Program.$M_object_spread_spreadRetainedResults` method shrank from 962 to 758 bytes of IL. With `DOTNET_TieredCompilation=0`, load each DLL into a .NET 10 host and bind that method as `Func<double, object>`. Take the median of three current-thread allocation deltas after two warmup calls per input. Verify each returned double against `n * (n + 3)`.

## Timing

Use default tiering with `SHARPTS_BENCH_CASE=object-spread-retained`, `SHARPTS_BENCH_WARMUP_MS=1000`, `SHARPTS_BENCH_SAMPLE_MS=600` and `SHARPTS_BENCH_PARAM` set to the row count. Each cell lists fresh process means in ms per invocation. Order alternated within each pair, starting with the base. These development measurements overlapped other build and test activity.

| Rows | Base | Candidate |
| ---: | --- | --- |
| 10,000 | 4.7802 / 4.7417 / 4.6426 / 4.7582 / 4.4016 | 4.5185 / 3.8558 / 4.4871 / 5.6710 / 3.6369 |
| 100,000 | 100.9091 / 102.7207 / 100.2162 / 103.5176 / 99.6449 | 82.2426 / 84.5734 / 86.1738 / 83.8003 / 78.1130 |
