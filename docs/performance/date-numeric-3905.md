# Numeric Date calls in the interpreter (#3905)

Reading a timestamp from each of 10,000 fresh dates saved **8.83 MB** of
managed allocation at the median. A Date now creates its extra property
storage on demand. An ordinary call to `getTime` or `setTime` supplies the
receiver directly once the interpreter checks the instance and the live
prototype. A detached read returns the realm's function. Accessors and
overrides still resolve before argument evaluation. See the
[behavior tests](../../tests/SharpTS.Tests/SharedTests/DateTests.cs)
and [allocation test](../../tests/SharpTS.Tests/InterpreterTests/DateAllocationTests.cs).

## Allocation controls

Windows x64, Core i7-14700T, .NET SDK 10.0.405, runtime 10.0.16, Release.
The base is `3e0b080e2`. The interpreter allocation build had SharpTS.dll
SHA-256 `AEC144222C84F9BA6559387816C56232011245784BC232A943529EC7A8B94A0A`.
Set `DOTNET_TieredCompilation=0`. Parse, check and resolve each guest once.
Pass a prepared argument of 10,000 through CallV2, warm twice and collect
three current-thread allocation deltas per process in three fresh processes.
All loops returned 49,995,000. The base fresh Date loop allocated 9,521,672
bytes on the first sample and 10,832,600 on the next two in each process.
All other samples agreed within each cell.

| Loop | Base median bytes | Updated median bytes |
| --- | ---: | ---: |
| Sum i | 1,672 | 1,672 |
| Sum new Date(i).getTime() | 10,832,600 | 2,001,672 |
| Set then read a single Date | 3,096 | 1,872 |

The [stock driver](../../benchmarks/cross-runtime/scripts/date-numeric.ts)
uses one Date and already reused bound methods on the base. The separate
construction loop exposes the per-receiver cost. The arithmetic control
isolates the loop from both Date operations.

## Three process comparisons

Use the stock driver and v3 harness `42c613c6909042c6bf7209be21d3372c434bc00d`
with default tiering, `SHARPTS_BENCH_WARMUP_MS=1500` and
`SHARPTS_BENCH_SAMPLE_MS=800`. Each row shows milliseconds per invocation.
The first round ran the two interpreters, Node v22.23.2 with type stripping,
then the two verified assemblies (the rows marked il). Rotate by two
positions per round. Candidate SharpTS.dll SHA-256 was
`31C0BA8FC41CDA95803F066F95B94C8A63CBC5DEC2E3BEDAACFBD5B6EC97CFF7`.
Replacing only the timing harness with a single callback invocation gave
4,950, 49,995,000 and 4,999,950,000 on all five runs.

| Engine | Input | Launch means | Median |
| --- | ---: | --- | ---: |
| base | 100 | 0.13660 / 0.11784 / 0.12972 | 0.12972 |
| base | 10000 | 11.844 / 10.753 / 10.771 | 10.771 |
| base | 100000 | 109.82 / 110.77 / 107.01 | 109.82 |
| candidate | 100 | 0.12054 / 0.078435 / 0.10050 | 0.10050 |
| candidate | 10000 | 13.400 / 7.5367 / 11.192 | 11.192 |
| candidate | 100000 | 71.575 / 68.811 / 188.61 | 71.575 |
| node | 100 | 0.0022966 / 0.0022078 / 0.0052634 | 0.0022966 |
| node | 10000 | 0.23595 / 0.35864 / 0.47289 | 0.35864 |
| node | 100000 | 2.1437 / 6.0625 / 4.8608 | 4.8608 |
| base-il | 100 | 0.0010176 / 0.00099520 / 0.0014969 | 0.0010176 |
| base-il | 10000 | 0.092882 / 0.091643 / 0.24167 | 0.092882 |
| base-il | 100000 | 1.1217 / 0.92428 / 1.5066 | 1.1217 |
| candidate-il | 100 | 0.00097980 / 0.0013762 / 0.00096020 | 0.00097980 |
| candidate-il | 10000 | 0.094662 / 0.097318 / 0.17969 | 0.097318 |
| candidate-il | 100000 | 0.89383 / 0.86007 / 2.5965 | 0.89383 |

At 100,000 iterations the interpreter median fell from 109.82 to 71.58 ms.
The third pair reversed direction. Compilation, concurrent generator probes
and tests shared the host. Use the allocation controls for a repeatable
comparison and recheck elapsed times in isolation for release decisions.
