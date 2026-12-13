# Public generator results in the interpreter

Reading 100,000 yields and the final completion with `next()` saved **24 MB** in the [#4030](https://github.com/nickna/SharpTS/issues/4030) probe. The interpreter keeps a distinct object for every public result and reads its original `value` and `done` directly. Mutation, enumeration and descriptor operations can still request the full dictionary. Calling the original `next` also avoids binding a receiver after checking both prototypes and the method identity in the current realm.

## Where the allocation changed

Windows x64, SDK 10.0.405, .NET 10.0.16, Release. The base was `3e0b080e2`. The development build's SharpTS.dll SHA-256 was `31c0ba8fc41cda95803f066f95b94c8a63cbc5dec2e3bedaacfbd5b6ec97cff7`. Each process warmed up at 1,000 and measured 100,000. Each sum was 4,999,950,000. We used `GC.GetTotalAllocatedBytes(true)` before and after the measured section, including worker allocations. The table gives the median of three fresh launches per build with tiered compilation disabled and build order reversed in round two.

| Host operation | Base bytes | Updated bytes | Base ms | Updated ms |
| --- | ---: | ---: | ---: | ---: |
| Create 100,000 generators | 79,201,896 | 79,201,896 | 56.98 | 58.05 |
| Consume through public Next | 42,402,528 | 18,401,616 | 25.06 | 11.74 |
| Consume through IEnumerable | 2,400,272 | 2,400,272 | 5.33 | 4.12 |
| Same enumeration using a worker | 2,401,744 | 2,401,744 | 3,549.45 | 2,063.96 |

To reproduce the host measurements, use the [generator probe](proxy-and-generator-diagnostics.md#interpreted-generator-handoffs) with [variable resolution](numeric-runtime-4104.md#concurrent-generator-checks), invoking the producer `numericRange` directly through `CallV2` with a prepared argument array. For creation, count results distinct from a reference generator. For consumption, create one generator before starting the timer. Read `Next().Done` and the same result's `Value` on each step, or sum the boxed numbers with C# `foreach`. Appending a bare return to the producer forces the worker control. This measures the combined worker dispatch and synchronization cost. Its individual measurements ranged from 1.97 to 7.02 seconds.

## Interpreted consumers

The same probe with the ordinary tiered runtime used all four guest consumers. We also tested `manualReuse`, moving the declaration of `step` outside the loop in `manualNext` and assigning to it on each iteration. Each group starts after all processes signal readiness. The table gives medians of three round means per process. The test suite and other probes shared the machine during these runs.

| Consumer (processes) | Base bytes | Updated bytes | Base ms | Updated ms |
| --- | ---: | ---: | ---: | ---: |
| directLoop (1) | 26,336 | 1,712 | 260.63 | 233.28 |
| generatorRange (1) | 2,480 | 2,480 | 69.38 | 69.72 |
| manualNext (1) | 105,629,928 | 81,604,720 | 888.75 | 644.03 |
| manualReuse (1) | 79,229,664 | 55,229,080 | 645.94 | 397.50 |
| fallbackRange (1) | 2,428,496 | 2,428,496 | 1,593.70 | 1,939.89 |
| generatorRange (4) | 2,480 | 2,480 | 65.46 | 65.31 |
| generatorRange (8) | 2,480 | 2,480 | 70.10 | 78.03 |
| manualNext (4) | 105,629,928 | 81,623,188 | 719.49 | 589.25 |
| manualNext (8) | 105,623,772 | 81,623,188 | 862.64 | 771.68 |

With `DOTNET_TieredCompilation=0`, all six additional alternating pairs for `manualNext` allocated exactly 105,605,176 bytes on base and 81,604,592 bytes on the candidate. Elapsed milliseconds were 320.83 / 382.29 / 319.44 / 308.37 / 308.95 / 315.63 on base and 168.87 / 412.49 / 174.38 / 175.88 / 179.90 / 176.86 on the candidate. Five pairs were faster. The allocation saving was consistent across all pairs.

Three more rounds with tiered compilation rechecked the slower controls. The worker median changed direction, from 1,547.69 to 1,404.74 ms. The eight-process `generatorRange` difference narrowed to 70.64 versus 72.90 ms. Neither control uses public result objects, and their measured allocations stayed the same. These runs do not establish a change in worker handoff speed.
