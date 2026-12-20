# Compiled async jobs and allocations

These measurements compare [the preceding numeric-loop PR](https://github.com/nickna/SharpTS/commit/f8e8b4ad55466c81aa42125059933b5f6cbe85ae), [the follow-up compiler](https://github.com/nickna/SharpTS/commit/8ae54e419a77ad3a63e593ee44c82fef4c7113b3) and Node.js. Each time is the median of three process means in milliseconds per invocation. The saving is the reduction in compiled time. A ratio below 1 means the compiled workload took less time than Node.

| Workload | Input | Previous | Updated | Node.js | Time saved | Updated / Node |
|---|---:|---:|---:|---:|---:|---:|
| async-resolved-await | 10 | 0.0032713 | 0.0020103 | 0.0006405 | 38.5% | 3.14× |
| async-resolved-await | 100 | 0.012632 | 0.0044197 | 0.0057731 | 65.0% | 0.77× |
| async-resolved-await | 1000 | 0.1012806 | 0.0328433 | 0.0535682 | 67.6% | 0.61× |
| async-function-calls | 10 | 0.0032733 | 0.0020185 | 0.0006123 | 38.3% | 3.30× |
| async-function-calls | 100 | 0.0124085 | 0.0046945 | 0.0050341 | 62.2% | 0.93× |
| async-function-calls | 1000 | 0.0981811 | 0.0350492 | 0.0484867 | 64.3% | 0.72× |
| promise-then-chain | 10 | 0.026359 | 0.004611 | 0.0005487 | 82.5% | 8.40× |
| promise-then-chain | 100 | 0.0530823 | 0.0087192 | 0.004423 | 83.6% | 1.97× |
| promise-then-chain | 1000 | 0.1522862 | 0.0456377 | 0.0486149 | 70.0% | 0.94× |
| promise-all | 10 | 0.004187 | 0.0041399 | 0.0009207 | 1.1% | 4.50× |
| promise-all | 100 | 0.0066789 | 0.0058075 | 0.006509 | 13.0% | 0.89× |
| promise-all | 1000 | 0.0193087 | 0.01688 | 0.0607099 | 12.6% | 0.28× |

The updated compiler had a lower median than Node in 7 of 12 rows, including all four at 1,000. Node led all four at 10 and the 100-link chain. At 10, the 1.1% change for Promise.all is smaller than the variation across launches. See the [per-process means](compiled-async-jobs-trials.csv). These local results are sensitive to machine load, JIT warmup and GC.

## Controls

The controls use the same `benchAsync` driver and sequential sampling. In `async-reused`, declare `const ready = Promise.resolve(7)` before initializing the sum and use `sum = sum + await ready`. In `then-literal`, change the callback to `(sum: number): number => sum + 1`. The checksums are 7 × n and n respectively.

| Control | Input | Previous | Updated | Node.js | Time saved | Updated / Node |
|---|---:|---:|---:|---:|---:|---:|
| async-reused | 100 | 0.0203095 | 0.0079967 | 0.0046363 | 60.6% | 1.72× |
| async-reused | 1000 | 0.1067121 | 0.0675009 | 0.0470644 | 36.7% | 1.43× |
| then-literal | 100 | 0.0488704 | 0.0117182 | 0.0038487 | 76.0% | 3.04× |
| then-literal | 1000 | 0.1543286 | 0.0681968 | 0.0438303 | 55.8% | 1.56× |

## Managed allocations

Each entry gives the median bytes allocated **before returning the task + while draining microtasks**, measured on the calling thread. The final two methods correspond to the two controls above.

| Guest method | Input | Previous bytes | Updated bytes |
|---|---:|---:|---:|
| asyncSequentialAwait | 100 | 320 + 9,552 | 224 + 24 |
| asyncSequentialAwait | 1000 | 320 + 95,952 | 224 + 24 |
| asyncFunctionCalls | 100 | 320 + 9,552 | 224 + 24 |
| asyncFunctionCalls | 1000 | 320 + 95,952 | 224 + 24 |
| promiseThenChain | 100 | 11,984 + 152 | 3,080 + 88 |
| promiseThenChain | 1000 | 105,592 + 152 | 17,488 + 88 |
| promiseAllFanOut | 100 | 3,568 + 112 | 2,712 + 112 |
| promiseAllFanOut | 1000 | 25,176 + 112 | 17,120 + 112 |
| awaitReady | 100 | 456 + 2,424 | 328 + 24 |
| awaitReady | 1000 | 456 + 24,024 | 328 + 24 |
| thenLiteral | 100 | 12,008 + 152 | 5,504 + 88 |
| thenLiteral | 1000 | 105,616 + 152 | 41,512 + 88 |

The two serial loops each use 248 bytes at both sizes. In the 1,000-link chain the synchronous prefix saves 88,104 bytes. Transferring the private Promise.all list saves 8,056 bytes at 1,000 items. The settlement job still costs 112 bytes.

A separate tiering-disabled diagnostic timed the same phases with `Stopwatch.GetTimestamp()`. Five-sample medians for building and draining 100 links went from 14.3 + 2.3 µs to 6.3 + 2.0 µs. At 1,000 links they went from 102.3 + 12.0 µs to 53.5 + 10.6 µs. For Promise.all at 1,000 items, setup went from 19.9 to 11.4 µs and draining took 1.6 µs on both builds. These short probes help locate the changes. Use the warmed process measurements above for end-to-end comparisons.

## Remaining costs

* [#4244](https://github.com/nickna/SharpTS/issues/4244) tracks the forwarding task for pending awaits. The emitted await helper allocated 192 bytes to register and 64 bytes to settle each prebuilt pending task. A pre-fulfilled task needed no allocation in that helper. This fixed cost is relevant to short calls, though the probe cannot attribute the full gap.
* [#4245](https://github.com/nickna/SharpTS/issues/4245) tracks the boxed counter in the noncapturing control. The literal callback uses the same optimized addition helper, but its counter costs an extra 24,024 bytes at 1,000 links.
* [#4246](https://github.com/nickna/SharpTS/issues/4246) tracks the repeated checks for an already existing Promise. The reused control has flat allocations but continues to normalize its operand on every iteration.

## What changed

* The serial sums carry a private counter and accumulator in double fields. An immediate `await Promise.resolve(i)` or `await identity(i)` queues a continuation and reloads the unchanged counter on resume. Numeric literals also qualify. Each iteration still polls cancellation and compares the actual bound. A non-number bound takes the ordinary relational comparison. An override, a live capture or a potentially throwing leaf keeps its ordinary call and await.
* A proven linear chain with a single `value => value + i` site stores the number captured at each registration. Each queued reaction performs one floating-point addition. A pending or rejected seed takes the ordinary callback path. An already successful task needs no rejection tracker or report.
* `Promise.all` can settle with its private numeric list when all pushes are finished and no other use can observe it. A live input still needs a snapshot. Escapes and ambiguous bindings use the general combinator.

## Reproduction

Windows x64, .NET SDK 10.0.405, runtime 10.0.16, Node.js 22.23.2. From the repository root, set `$previous` and `$updated` to the paths of the Release `SharpTS.dll` builds linked above. Compile [async-promises.ts](../../benchmarks/cross-runtime/scripts/async-promises.ts) once per build. For each row, run a fresh process per runtime per round, rotating the first runtime each round. The harness checks the triangular sum before and after sampling. The measured interval includes awaiting the result of each call. It excludes process startup and compilation.

```powershell
$driver = (Resolve-Path ./benchmarks/cross-runtime/scripts/async-promises.ts).Path
$out = New-Item -ItemType Directory -Path ./artifacts/async-jobs -Force
dotnet $previous --no-tsconfig --compile $driver --verify -o "$out/previous.dll"
if ($LASTEXITCODE) { throw 'Previous compilation failed' }
dotnet $updated --no-tsconfig --compile $driver --verify -o "$out/updated.dll"
if ($LASTEXITCODE) { throw 'Updated compilation failed' }

$env:SHARPTS_BENCH_CASE = 'async-resolved-await'
$env:SHARPTS_BENCH_PARAM = '1000'
$env:SHARPTS_BENCH_WARMUP_MS = '1500'
$env:SHARPTS_BENCH_SAMPLE_MS = '800'
foreach ($round in 0..2) {
    foreach ($offset in 0..2) {
        $runtime = @('previous', 'updated', 'node')[($round + $offset) % 3]
        Write-Host "Round $($round + 1) $runtime"
        if ($runtime -eq 'node') { node --no-warnings --experimental-strip-types $driver }
        else { dotnet "$out/$runtime.dll" }
        if ($LASTEXITCODE) { throw "$runtime failed" }
    }
}
```

For the allocation probe, disable tiering (`DOTNET_TieredCompilation=0`), load the guest assembly without running its entry point and bind each function to a `Func<object, Task<object>>`. Prepare the boxed argument before sampling. Record current-thread bytes just before the call, on return and after `$Runtime.ProcessMicrotasks()`. Verify successful completion and the checksum outside the sample. Use four warmups and five samples. The split measures the synchronous prefix and all work during queue draining. It excludes the benchmark driver's call and await overhead.
