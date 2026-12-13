# Compiled calls on private numeric records (#4117)

The [direct and spread loops](../../benchmarks/cross-runtime/scripts/object-spread.ts) already used typed fields and inlined the helper's mutation. A dynamic argument elsewhere in the program made the compiler box the helper result and use JavaScript addition at each accumulation. The direct loop emitted `box Double` at offset 00d6 and `Add(object,object)` at 00e1.

For a function with native or runtime-guarded number parameters, the compiler now recognizes the numeric result of the exact inlined call on a promoted local. Every assignment to the accumulator must preserve its numeric value. The direct loop shrank from 322 to 242 IL bytes and boxes once at return. The spread loop shrank from 391 to 311 bytes. [Tests](../../tests/SharpTS.Tests/CompilerTests/ObjectConsumerAllocationTests.cs) cover a separate dynamic call to the same helper, a string assigned to the accumulator and repeated coercion of a nonnumeric bound in the ordinary fallback.

## Checked comparisons

Both Release builds compiled the unchanged driver with `--no-tsconfig --compile benchmarks/cross-runtime/scripts/object-spread.ts --verify -o spread.dll`. Windows x64, SDK 10.0.405, runtime 10.0.16. The base was `623daec84`. Guest DLL SHA-256 digests were `ccba0692b6db7f2945879fdcdc1a0e8bfe50ad74bddaf5a46fde6c3f414bb5e4` and `61603bed24a0d85ced08f81845326c1e772c9b104705679c167325c33588039e`.

With `DOTNET_TieredCompilation=0`, invoke the entry point once with `SHARPTS_BENCH_CASE=disabled`. Use `MethodInfo.Invoke` on each static workload with a prepared one-element array containing the boxed double. The table reports the median current-thread allocation in bytes over three calls after three warmups. All cases returned 100,030,000 at 10,000 rows and 10,000,300,000 at 100,000. The retained case includes the separate change for #3938.

| Case | Base 10k | Candidate 10k | Base 100k | Candidate 100k |
| --- | ---: | ---: | ---: | ---: |
| object-direct-escape | 480,024 | 24 | 4,800,024 | 24 |
| object-spread-escape | 480,024 | 24 | 4,800,024 | 24 |
| object-spread-inline | 24 | 24 | 24 | 24 |
| object-spread-retained | 5,702,512 | 5,462,512 | 56,500,456 | 54,099,008 |

Fresh process means in ms at `SHARPTS_BENCH_PARAM=100000`, with normal tiering and the default v3 100 ms warmup and 300 ms sampling target. Order alternated across three pairs, beginning with the base. Tests ran concurrently, so the allocation deltas are more repeatable than these timings.

| Case | Base | Candidate |
| --- | --- | --- |
| object-direct-escape | 0.87185 / 0.61545 / 0.73983 | 0.06346 / 0.06011 / 0.05982 |
| object-spread-escape | 0.88504 / 0.77962 / 0.69716 | 0.06974 / 0.05901 / 0.06030 |
| object-spread-inline | 0.10672 / 0.06541 / 0.06134 | 0.06502 / 0.06707 / 0.05967 |
| object-spread-retained | 146.55 / 100.64 / 97.89 | 87.97 / 96.71 / 87.32 |
