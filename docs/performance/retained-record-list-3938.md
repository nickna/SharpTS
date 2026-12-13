# Compiled private lists of retained rows (#3938)

The [retained spread driver](../../benchmarks/cross-runtime/scripts/object-spread.ts) allocated
**3,200,080 bytes** for 100,000 rows, down from **54,098,336** on `b0cace56e`. Each row now
occupies four doubles in a private list of generated value types. The first pass still creates
and updates each row. The second pass reads it, applies the numeric consumer in source order
and writes the updated row back for subsequent observations.

This requires an exact consumer and matching zero-based loops over the same unchanged
numeric parameter. A nonnumeric argument keeps the ordinary path so its coercion can
run on every condition. Escaping lists, other indexing patterns, observable descriptors
and array prototype mutation also keep ordinary objects. The
[tests](../../tests/SharpTS.Tests/CompilerTests/ObjectSpreadAllocationTests.cs) cover
independent rows, multiple traversals, aliases, getters and effectful bounds.

## Measurements

I built the base and the isolated compiler change in Release on Windows x64 with SDK
10.0.405. Both passed `dotnet SharpTS.dll --no-tsconfig --compile benchmarks/cross-runtime/scripts/object-spread.ts --verify -o spread.dll`.
With `DOTNET_TieredCompilation=0`, a .NET 10 host invoked the emitted methods as
`Func<double, object>` and measured current-thread allocation. Values are medians of
three calls after two warmups per size. Each call checked `n * (n + 3)`.

| Case | Rows | Checksum | Base bytes | Updated bytes | Base / updated IL bytes |
| --- | ---: | ---: | ---: | ---: | ---: |
| Retained | 10,000 | 100,030,000 | 5,462,512 | 320,080 | 758 / 472 |
| Retained | 100,000 | 10,000,300,000 | 54,098,336 | 3,200,080 | 758 / 472 |
| Immediately consumed | 100,000 | 10,000,300,000 | 24 | 24 | 311 / 311 |

The stock driver then ran with default tiering, `SHARPTS_BENCH_WARMUP_MS=1000`,
`SHARPTS_BENCH_SAMPLE_MS=600` and the case and size selected via `SHARPTS_BENCH_CASE`
and `SHARPTS_BENCH_PARAM`. Each cell shows three fresh process means in milliseconds.
Order was base, updated, Node in round one, the reverse in round two, then updated,
Node, base. Timings varied during concurrent builds and tests, especially in the two
slower runs at 100,000 rows. Every paired retained run improved. The immediate
consumer control had overlapping ranges.

| Case | Rows | Base | Updated | Node 22.23.2 |
| --- | ---: | --- | --- | --- |
| `object-spread-retained` | 10,000 | 3.542 / 4.354 / 5.490 | 0.114 / 0.146 / 0.226 | 0.155 / 0.178 / 0.284 |
| `object-spread-retained` | 100,000 | 135.264 / 91.662 / 207.954 | 1.256 / 1.057 / 1.110 | 5.055 / 5.840 / 12.290 |
| `object-spread-escape` | 100,000 | 0.0662 / 0.0638 / 0.0809 | 0.0788 / 0.0669 / 0.0673 | 3.669 / 1.340 / 1.387 |
