# Interpreter stack and instance field reads (#3941)

Reading `error.stack` previously created a property descriptor even when the value was a string stored on the instance. Reading an ordinary class field created two descriptors. The interpreter now reads the value directly and calls accessors with the original receiver. It defers allocating lookup and setter caches until they are used. Guest errors still store their stack at construction. [Regression tests](../../tests/SharpTS.Tests/InterpreterTests/ErrorStackAllocationTests.cs) cover redefinition, alternate receivers, setter-only properties and deletion.

## Allocation per invocation

Each sparse [exceptions.ts](../../benchmarks/cross-runtime/scripts/exceptions.ts) case runs 100,000 iterations and takes its branch 98 times. A new error and one stack read cost **232 fewer bytes per hit**. The construction-only control saved 160 bytes per hit, and reading a prebuilt stack saved the remaining 72 bytes. The loop alone accounted for 96% of base allocation. [Prior measurements](runtime-allocations-4086.md#separating-stack-reads-from-branch-scopes) isolated the cost of braced branches.

| Interpreted operation | Result | Base bytes | Updated bytes |
| --- | ---: | ---: | ---: |
| Count branch hits | 98 | 3,202,008 | 3,202,008 |
| Construct and count the new errors | 98 | 3,314,904 | 3,299,224 |
| Read a prebuilt error's stack length | 1,274 | 3,209,064 | 3,202,008 |
| Construct and read message length | 588 | 3,358,024 | 3,335,288 |
| First stack read | 1,274 | 3,321,960 | 3,299,224 |
| Repeated stack read | 1,274 | 3,433,288 | 3,403,496 |
| Construct and read stack on every iteration, 10,000 times | 130,000 | 12,242,008 | 9,922,008 |
| Read a prebuilt error's stack length 10,000 times | 130,000 | 722,008 | 2,008 |
| Read a class field equal to 13 directly 10,000 times | 130,000 | 1,442,008 | 2,008 |

On Windows x64, .NET SDK 10.0.405, set `DOTNET_TieredCompilation=0`. Parse each declaration once, type-check, resolve with `VariableResolver` and call the interpreted function via `CallV2` with prepared arguments (iteration count, 1,024). All three current-thread allocation deltas after two warmups agreed. In `errorFirstStackRead`, substitute `1`, `(new Error("sparse") ? 1 : 0)` or `error.stack!.length` with a prebuilt error for the original stack length expression to obtain the first three controls. For the dense probes remove the branch, advance with `i = i + 1` to isolate the [increment cost](https://github.com/nickna/SharpTS/issues/4107), and sum the indicated expressions.

## Timing checks

Release builds compared `623daec84` (SharpTS.dll SHA-256 `5084DE3C60C76EFC3E2F35A9BB072015858254DF1F4DA4EE4B87FF9B0345AAB9`) and the development build (`0687BEC25C01993452D2E1C4FB0EAE0E012025084FDE7C0666DD81735BBBF039`). Run the unchanged driver with default tiering, `SHARPTS_BENCH_PARAM=100000` and each `SHARPTS_BENCH_CASE` below. Use `dotnet SharpTS.dll --no-tsconfig` and `node --experimental-strip-types --no-warnings` (22.23.2). Rotate the three engines by one position each round.

Each cell shows three fresh-process means in milliseconds, with a 100 ms warmup cap and a 300 ms sampling target. Other tests and builds shared the host. The timing spread precludes inferring an elapsed-time gain from the allocation saving.

| Case | Base | Updated | Node |
| --- | --- | --- | --- |
| `error-construct-no-stack-every-1024` | 78.92 / 95.25 / 91.08 | 43.58 / 39.21 / 77.42 | 0.3624 / 0.4073 / 0.4004 |
| `error-first-stack-read-every-1024` | 87.97 / 78.22 / 40.21 | 84.93 / 86.12 / 75.12 | 1.1785 / 0.9557 / 0.9759 |
| `error-repeated-stack-read-every-1024` | 71.54 / 70.08 / 88.98 | 40.96 / 80.17 / 93.51 | 0.9002 / 0.9322 / 0.9362 |
| `throw-branch-control-every-1024` | 67.16 / 67.20 / 51.68 | 55.11 / 55.21 / 75.90 | 0.0651 / 0.0646 / 0.0596 |

## Longer warmup

With the same case and input filters, a 1,500 ms warmup cap and an 800 ms sampling target, the first-read median fell slightly while construction and repeated-read medians increased. The two stack cases again varied widely on both runtimes, including Node. This check used the same base and the later development build described in the [array controls](interpreter-array-loops.md#longer-control-runs), with the same stack changes. Cells include the median in parentheses.

| Case and input | Base | Candidate | Node |
| --- | --- | --- | --- |
| throw-branch-control-every-1024 100000 | 48.788 / 45.161 / 46.285 (**46.285**) | 48.251 / 46.569 / 47.62 (**47.62**) | 0.067215 / 0.062503 / 0.060947 (**0.062503**) |
| error-construct-no-stack-every-1024 100000 | 28.549 / 29.025 / 28.51 (**28.549**) | 30.547 / 28.138 / 32.826 (**30.547**) | 0.34117 / 0.34549 / 0.34265 (**0.34265**) |
| error-first-stack-read-every-1024 100000 | 30.444 / 83.747 / 83.453 (**83.453**) | 78.687 / 72.152 / 101.21 (**78.687**) | 2.7716 / 2.0987 / 2.2263 (**2.2263**) |
| error-repeated-stack-read-every-1024 100000 | 80.378 / 37.717 / 32.553 (**37.717**) | 67.542 / 39.453 / 32.302 (**39.453**) | 3.2384 / 0.98793 / 0.93627 (**0.98793**) |
