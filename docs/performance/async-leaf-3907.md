# Await-free parameter returns (#3907, #4108)

A compiled async function that only returns its single parameter can reuse the incoming boxed number or boolean while returning a fresh Promise. The wrapper for `asyncIdentity` shrank from 50 to 25 IL bytes and no longer needs a separate two-byte typed method. The caller still awaits each result and queues its continuation. A runtime value that fails the primitive check uses ordinary resolution, including a synchronous read of `then` and a queued invocation for a thenable. [Regression tests](../../tests/SharpTS.Tests/CompilerTests/SuspensionFreePrimitiveAsyncTests.cs)

## Managed allocations

The [stock async driver](../../benchmarks/cross-runtime/scripts/async-promises.ts) passed IL verification on both Release builds. Windows x64, SDK 10.0.405, runtime 10.0.16. Base was `623daec84`. The SHA-256 digests of the base and candidate SharpTS.dll were `5084de3c60c76efc3e2f35a9bb072015858254df1f4da4ee4b87ff9b0345aab9` and `0687bec25c01993452d2e1c4fb0eae0e012025084fde7c0666dd81735bbbf039`.

| Guest | Input | Result | Base bytes | Candidate bytes |
| --- | ---: | ---: | ---: | ---: |
| asyncIdentity | 7 | 7 | 96 | 72 |
| asyncFunctionCalls | 10 | 45 | 2,168 | 1,928 |
| asyncFunctionCalls | 100 | 4,950 | 19,448 | 17,048 |
| asyncFunctionCalls | 1,000 | 499,500 | 192,248 | 168,248 |
| asyncSequentialAwait | 1,000 | 499,500 | 168,248 | 168,248 |
| promiseThenChain | 1,000 | 499,500 | 105,744 | 105,744 |
| promiseAllFanOut | 1,000 | 499,500 | 25,288 | 25,288 |

Compile each driver with `dotnet SharpTS.dll --no-tsconfig --compile benchmarks/cross-runtime/scripts/async-promises.ts --verify -o async.dll`. For the [allocation probe](guest-allocations-4087.md#compiled-guests), use a fresh .NET 10 console per DLL with `DOTNET_TieredCompilation=0`. Bind each `$Program.$M_algorithms_<name>` as `Func<object, Task<object>>` and `$Runtime.ProcessMicrotasks` as an `Action`. Prebox the double input. Invoke, drain microtasks for pending tasks, and verify each completed result. Measure the batch with `GC.GetAllocatedBytesForCurrentThread()` and divide by the batch size. The table gives the median of three batches after two warmup batches, each with 100,000 leaf calls or ten calls to a loop.

## Timings

Launch the verified DLLs with `SHARPTS_BENCH_PARAM=1000`, normal tiering and default v3 budgets (100 ms warmup, 300 ms sampling). Each cell lists the three launch means in ms per invocation. Order within each pair alternated, starting with the base. The 1,000-call loop removed 24,000 bytes, while the timing ranges overlapped.

| Case | Base | Candidate |
| --- | --- | --- |
| async-function-calls | 0.105005 / 0.108304 / 0.104303 | 0.105720 / 0.104811 / 0.103763 |
| async-resolved-await | 0.264278 / 0.299078 / 0.276006 | 0.302541 / 0.303851 / 0.289836 |
| promise-then-chain | 0.071850 / 0.072092 / 0.072579 | 0.070781 / 0.079284 / 0.073107 |
| promise-all | 0.011670 / 0.011218 / 0.013161 | 0.012511 / 0.012234 / 0.012224 |
