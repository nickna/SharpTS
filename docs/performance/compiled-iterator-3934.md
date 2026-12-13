# Compiled custom iterator setup and reduction (#3934, #3910)

An empty [exact iterator](../../benchmarks/cross-runtime/scripts/custom-iterator.ts)
allocated **19,216 bytes** on `3e0b080e2`, the same as a run with 100,000 values.
The updated compiler brings both to **2,856 bytes**. The
[dynamic control](../../benchmarks/cross-runtime/scripts/custom-iterator-dynamic-control.ts)
also saves 24 bytes per numeric addition after the first.

| Steps | Checked sum | Exact base bytes | Exact updated bytes | Dynamic base bytes | Dynamic updated bytes |
| ---: | ---: | ---: | ---: | ---: | ---: |
| 0 | 0 | 19,216 | 2,856 | 19,248 | 2,888 |
| 10,000 | 49,995,000 | 19,216 | 2,856 | 579,248 | 322,912 |
| 100,000 | 4,999,950,000 | 19,216 | 2,856 | 5,619,248 | 3,202,912 |

## Where the savings come from

The computed `[Symbol.iterator]` key previously sent both method definitions
through `ObjectDefineProperty` (#4127). That path constructs a descriptor
dictionary for each key and a temporary object to validate the symbol
descriptor. The compiler now fills a fresh literal's ordinary string slots
directly and creates the symbol descriptor with the usual writable, enumerable
and configurable defaults. It still converts each key before evaluating its
value. Spreads, prototype setters and accessors retain their existing paths.
[Literal tests](../../tests/SharpTS.Tests/SharedTests/OrderedObjectLiteralDefinitionTests.cs)
check replacement, key order, inherited setters and descriptor flags.

For the exact loop, emitted IL shrank from 566 to 459 bytes. With
`DOTNET_JitDisasm=*stableCustomIterator*` and tiering disabled, native code
shrank from 1,112 to 821 bytes. The optimized loop on both builds inlines
`next`, updates the captured counter and keeps the sum in a register. The
cancellation poll remains and there is no per-step close call.

The dynamic method went from 1,276 to 1,193 IL bytes. To isolate the
reduction, a development build with only the iterator change still allocated
19,248 bytes at zero steps and 3,219,272 bytes at 100,000. Each step still
creates its own 32-byte result. The compiler now holds an uncaptured local sum
in a double across consecutive compact numeric results, then boxes it once
on exit or before resuming ordinary addition. The loop retains its captured
`next` method and checks the result representation every time.
[Iterator tests](../../tests/SharpTS.Tests/CompilerTests/StableCustomIteratorTests.cs)
cover replacement, getter order, mixed values, empty loops and a surrounding
catch or finally observing the partial sum. Errors reading the step value
leave the iterator open (#4119). A throw during addition still closes it.

## Reproduction

On Windows x64, .NET SDK 10.0.405 and runtime 10.0.16, compile both drivers
with Release builds using `dotnet SharpTS.dll --no-tsconfig --compile <file.ts> --verify -o <file.dll>`.
Both drivers passed IL verification on both builds. The updated compiler's
SHA-256 was `31C0BA8FC41CDA95803F066F95B94C8A63CBC5DEC2E3BEDAACFBD5B6EC97CFF7`.

For allocation, set `DOTNET_TieredCompilation=0` and
`SHARPTS_BENCH_CASE=disabled`. In a .NET 10 host load the guest assembly and
invoke its entry point, then invoke `stableCustomIterator` or
`mutatedCustomIterator` by reflection on `$Program`, reusing an argument
array with a boxed double. In ascending input order warm up three times per
input, then take the minimum of ten current-thread allocation deltas, checking
each returned sum outside the measurement.

## Timing control

The unmodified v3 drivers used default tiering, `SHARPTS_BENCH_PARAM=100000`,
`SHARPTS_BENCH_WARMUP_MS=1000` and `SHARPTS_BENCH_SAMPLE_MS=600`. Each round
ran the base, Node v22.23.2 and updated guest in fresh processes, reversing
order on even rounds. Both drivers verified their checksums. Each entry is
the mean time per invocation in milliseconds.

| Driver | Build | Five launch means | Median |
| --- | --- | --- | ---: |
| Exact | Base | 1.2183 / 0.4040 / 0.4220 / 0.8429 / 0.4573 | 0.4573 |
| Exact | Updated | 0.7252 / 1.1472 / 0.3935 / 0.3647 / 0.4068 | 0.4068 |
| Exact | Node | 3.5363 / 2.5234 / 0.5918 / 0.7646 / 0.7141 | 0.7646 |
| Dynamic | Base | 18.7870 / 5.8284 / 5.3635 / 4.5401 / 4.0713 | 5.3635 |
| Dynamic | Updated | 12.9630 / 5.5568 / 3.7122 / 3.6331 / 3.9505 | 3.9505 |
| Dynamic | Node | 0.9666 / 2.5488 / 0.6361 / 0.6209 / 0.5505 | 0.6361 |

The dynamic control improved in all five pairs and the exact loop in four.
Concurrent local builds and tests affected the timings, especially the first
two rounds. The allocation deltas and code size changes are more reliable
than the estimated speedups.
