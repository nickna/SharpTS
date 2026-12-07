# Performance verification for #3899–#3911

* [Compiled replay against main and August](compiled-3911.md)
* [Final interpreter replay on 44 unchanged cases](cohort-3911.md)
* [Interpreter profiles, revision boundaries and queue controls](interpreter-3911.md)
* [Alternating replays of slower cases](recheck-3911.md)
* [Initial four-runtime run](matrix-3911.md)
* [Final four-runtime run and checksums](final-matrix-3911.md)

## Final production revision

Review exposed an additional compiler regression after the initial matrix.
A script can replace a function binding with an initialized `var`. The
saved program invoked the replacement, then converted its returned string
to `NaN` because the forwarding function had a CLR double return slot.
Commit `0333486bff28be27964a9ab2b7d7733af25c391c` invalidates the
original binding proof on that write (#3945). The script now prints
`string sentinel`, matching main, the interpreter and Node script mode.
The pre-initialization hoisting behavior is tracked in #3944.

The final Release build had zero warnings and zero errors. All 8,105
selected tests passed on the updated PR head. All 698 Test262 outcomes
still matched main. All 1,344 independent checksum observations passed
on the final production revision, including every worker case. Moving
output-only regressions into shared tests also exposed the pre-existing
interpreter error on `values.length++` (#3946).

All 48 benchmark drivers compiled to matching saved assemblies on the
initial and final production revisions when each compiler received the same
source path and assembly name. For each PE file the comparison zeroed
the four-byte COFF timestamp and the 16-byte module version identifier,
then hashed the entire file with SHA-256. The metadata GUID stream held
only that identifier. The [per-driver hashes](assemblies-3911.csv) cover
the generated programs. The engine itself changed. The paired timings,
allocations and interpreter profiles below identify the build used.

## Final release matrix

The final run produced **4,032 timing records** across 336 cases in 48
families. Each runtime recorded a mean for each case in all three launches.
The repository schema validator accepted the clean snapshot. The
[final matrix](final-matrix-3911.md) includes the launch means and all
1,344 observations from the independent checksum replay.

The table compares the same 315 case IDs with the November snapshot.
Each ratio divides the final median by the November median, and each case
has equal weight in the geometric mean. The adjusted ratio divides each
case's ratio by its corresponding Node ratio. The sessions used different
SDK patches.

| Mode | >5% faster | Within 5% | >5% slower | Final / November | Adjusted by Node |
|---|---:|---:|---:|---:|---:|
| Compiled | 299 | 11 | 5 | 0.199 | 0.209 |
| Interpreter | 287 | 20 | 8 | 0.708 | 0.744 |
| Node | 181 | 112 | 22 | 0.951 | 1.000 |
| Bun | 171 | 131 | 13 | 0.946 | 0.995 |

The full run took 2 h 26 min. Compiled Fibonacci(35) fell from 1,052
to 26.63 ms, the 100,000-element array pipeline from 26.68 to 0.333 ms,
and depth-16 trees from 43.45 to 1.439 ms. Draining 10,000 elements in
the interpreter fell from 17,174 to 13.12 ms. Each time is the median of
the three launch means in its respective full run.

Thirteen SharpTS cases took over 5% longer than November in this run.
Six already had alternating replays. The other seven ran in six new rounds
against main. Both factorial sizes, Math.max and both worker cases took
less time in the median pair. The repeated-stack-read workload took
11.9% longer (10.9% after Node adjustment) and includes the first read
tracked in #3941. Compiled regex at 10,000 took longer in four of twelve
rounds across two blocks. Its pooled median ratio was 0.899. See the
[rounds and Node controls](recheck-3911.md#final-matrix-follow-up).

## Initial release matrix

The unfiltered suite completed **336 cases in 48 families, with 4,032 of
4,032 timing records**. Every runtime completed launches 1, 2 and 3 for
every case. The exported snapshot passed the repository schema validator
and identifies a clean `d36547222` checkout. The run took 2 h 26 min.

The November site snapshot recorded 318 cases, including three invalid
worker-lifecycle timings. The corrected snapshot retained 315 valid cases
across 46 families. Its launch means match the original after excluding
worker-lifecycle. The table below compares those same 315 IDs in all four
modes. The 18 recovered worker-allocation-boundaries cases and the three
lifecycle cases with exit validation appear only in the new results.

| Mode | Cases | >5% faster | Within 5% | >5% slower | Candidate / November | Adjusted by Node |
|---|---:|---:|---:|---:|---:|---:|
| Compiled | 315 | 294 | 14 | 7 | 0.204 | 0.214 |
| Interpreter | 315 | 289 | 20 | 6 | 0.713 | 0.747 |
| Node | 315 | 151 | 139 | 25 | 0.954 | 1.000 |
| Bun | 315 | 128 | 161 | 26 | 0.960 | 1.007 |

For each case divide the candidate median by the November median. For the
adjusted column, also divide by that case's Node ratio before taking the
geometric mean. The comparison spans separate sessions and SDK patches.
The paired replays below isolate compiler and interpreter changes more
directly. The [November launch means](november-3911.csv) are included for
recalculation. They come from the local website snapshot at
`20a260c8d5843278c48ab6b3254182542c1e79f5`.

## Paired compiled results

Across the 192 selected cases the geometric mean of candidate/main elapsed
ratios was **0.173**. Of those cases, 172 were more than 5% faster, 15 were
within 5% and five were more than 5% slower. This selection concentrates on
the reported regressions. The full matrix has a different mix of workloads.

Medians below are ms per invocation. The [compiled appendix](compiled-3911.md)
includes each launch and the Node controls.

| Case | Input | August | Main | Candidate |
|---|---:|---:|---:|---:|
| Fibonacci | 35 | 29.02 | 1,050.85 | 27.47 |
| Math.max, one argument | 100,000 | 0.0408 | 2.642 | 0.0399 |
| Date numeric | 100,000 | 0.492 | 2.819 | 0.456 |
| Class method reuse | 100,000 | 0.0565 | 0.936 | 0.165 |
| Base method | 100,000 | 0.0560 | 2.204 | 0.166 |
| Inherited method | 100,000 | 0.0547 | 5.093 | 0.182 |
| Override | 100,000 | 0.0486 | 5.192 | 0.170 |
| Super | 100,000 | 0.0553 | 5.136 | 0.170 |
| Four-number rest | 100,000 | 0.0565 | 7.614 | 0.0582 |
| Float64 stencil | 1,000,000 | 2.241 | 98.04 | 5.105 |
| Int32 stencil | 1,000,000 | 2.132 | 100.0 | 2.146 |
| Indexed accumulation | 1,000,000 | 3.804 | 80.06 | 10.35 |
| Brainfuck | 5,000 | 21.29 | 264.0 | 22.17 |
| Combined sort | 10,000 | 2.415 | 8.484 | 2.505 |
| Array pipeline | 100,000 | 1.135 | 26.76 | 0.339 |
| Binary trees | depth 16 | 1.346 | 40.09 | 1.477 |
| Explicit identity awaits | 1,000 | excluded | 0.995 | 0.435 |
| Resolved awaits | 1,000 | excluded | 0.940 | 0.383 |
| Queue drain | 10,000 | 79.61 | 0.288 | 0.158 |
| Escaping spread | 100,000 | 148.2 | 2.730 | 1.662 |

The class methods improved in every launch against main. Keep #3899 open
for the remaining field checks. Direct field updates are a separate gap
(#3936). The Float64 stencil and indexed accumulation also remain slower
than August (#3903). Both large compiled gains singled out in #3911,
queue drain and escaping spread, held in the matched replay.

## Paired interpreter results

On the 44 unchanged cases the candidate took **0.894 times main's elapsed
time** by geometric mean. It improved by more than 5% in 27 cases, was within
5% in 11 and took more than 5% longer in six. All 44 checksums matched Node
on all three interpreter builds. Against August the candidate still took
**1.762 times as long**, with 41 cases more than 5% slower. Keep #3905 open.
The million-element string workload has no August comparison.

The two small controls both improved against main. Includes at 1,000 fell
from 12.405 to 5.791 ms and Date at 100 from 0.633 to 0.387 ms. The
[revision probes](interpreter-3911.md) identify separate costs. Lexical
reservation in `60e8982cd` added declaration walks even to expression-only
blocks. Indexed descriptor handling in `90cc646a9` raised construction
costs and disabled dense shifts. The latter change left Date and arithmetic
allocations unchanged. Neither boundary explains all 44 cases.

For #3901, the instrumented 1,000-item drain went from 1,000 generic
shifts to 1,000 dense shifts. The initial unfiltered 10,000-item drain took
14.093, 13.417 and 12.996 ms. The interpreter appendix gives all four
sizes, branch counts, allocations, alternating queue and unshift controls.

## What was measured

The comparison starts at main `f1486235bac8b1242dc28762b3efe7fadb81f47e`.
Its production code and benchmarks match the November snapshot at
`5bb1e8eb975ab96e0e0f5527a0e4fda1443d2738`. The only intervening change
updated a CI action. The initial performance candidate is `d3654722290dbcdd17f0639e2aea5dd37a4ee99a`.
This work started from main independently of the earlier local candidate
described in the tracker.

Windows x64, Intel Family 6 Model 183 Stepping 1, .NET SDK 10.0.404,
runtime 10.0.15, Node 22.23.2 and Bun 1.3.14. The SDK rolled forward from
10.0.400 on this machine. All builds used Release. The v3 harness
uses a 100 ms warm-up cap, 300 ms sampling target and three fresh launches.
The only driver edit checks worker exit codes. The timing harness is unchanged.

The paired runs give every compiler the same TypeScript files and imports.
The August compiler is `572a2e31be0e2a09be0138bc44501b34d6245b51`.
For compiled comparisons, run August, main, Node and the candidate in order,
reverse that order for round two, then repeat the first order. Omit August
for async. Each launch mean already includes the harness's batching and
slow-case rules. Take the median of those three means for a case. A ratio
below one means less elapsed time. Aggregate ratios weight each case equally.
The earlier diagnostic runs in the interpreter appendix shared the machine
with other work. Use the final replays for revision comparisons.

## Why the generated code changed

* **Scalar calls (#3902).** Appending `const v: any = 1; const x: number = v;`
  to the recursive Fibonacci example enabled program-wide numeric evidence.
  A recursive call was treated as a raw producer and an unknown call such as
  `console.log` could then widen every source parameter. The compiler now
  identifies functions referenced only as direct callees by checker binding,
  including named imports. A numeric self-call introduces no independent
  evidence. Actual raw inputs and returns still propagate, including aliased
  elements supplied by iteration, defaults and recursive base cases. The production
  Fibonacci body went from 128 to 75 IL bytes and has signature
  `double(double)`. In the same comparison the Math loop shrank from 188 to
  88 bytes and Date from 232 to 137. Both now take and return doubles.
* **Class calls and trees (#3899, #3908).** Exact receivers can use the typed
  implementation through inheritance, overrides and transparent super calls.
  The proof checks initialization, receiver lifetime and binding identity.
  The derived loops went from 228 to 138 IL bytes. The loop calls the typed
  step method and uses IL `add` in place of dynamic addition. Writes still
  check the field representation. Both recursive tree literal
  sites use the compact carrier. Traversal reads fields and adds numbers.
* **Rest calls (#3906).** The four-double companion can return a double even
  when the public function needs object storage. Its body fell from 62 to 18
  IL bytes. The caller shrank from 248 to 156 bytes. The public ABI still
  controls indirect native registration.
* **Arrays, sorting and dispatch (#3900, #3903, #3904, #3909).** Typed loads
  now feed numeric operations. The byte tape and guarded numeric jump reads
  survive in Brainfuck. Dense operations can use private numeric callback
  bodies while keeping the original callback for fallback. Record comparators
  guard their inputs. Generic sort converts the comparator result to a number.
  Prototype replacement and unproven indexed values require dynamic handling.
* **Promises (#3907).** The await-free identity leaf has a two-byte typed core.
  A fulfilled await queues its continuation directly and still suspends. The
  comparison uses main, which observes Promise jobs. The August implementation
  elided required suspension. The public leaf wrapper alone grew from 72 to
  96 bytes per call with a preboxed argument. Repeated explicit awaits allocate
  less overall. The tests include interleaving, rejection and pending work.
* **Interpreter and workers (#3901, #3905, #3898, #3912).** Ordinary pushes
  avoid redundant indexed descriptors, so eligible shifts use dense storage.
  Expression-only blocks, lexical lookup and built-in calls do less work.
  Reading an ordinary present element skips descriptor allocation (#3929).
  The probe went from 72,000 to zero bytes for 1,000 preboxed reads.
  Explicit descriptor queries, accessors and holes retain their full lookup.
  Suspended functions keep their lexical module path. Compiled termination
  exposes the numeric exit status to Promise consumers. The lifecycle driver
  rejects missing and invalid codes.

## Allocation checks

Bytes per warmed invocation, measured with the current-thread allocation
counter. These are diagnostic measurements including reflection overhead.
Arguments were prepared outside the counter. Tree construction and traversal,
the two sorts and the async cases were measured separately. The array pipeline
includes input construction. Small residuals include boxing the returned
checksum. Thread-local counts exclude work on other threads.

To repeat the allocation probes, load each saved driver in a fresh process
and invoke its static workload method on `$Program` by reflection. Use the
driver that actually calls the method, since a shared source file can have
different callers in each program. For scalar and #3910 rows, initialize
the module with a nonmatching case filter, warm four calls and average five.
For the array and Brainfuck rows, warm three calls and measure the next one.
For classes, trees and async, warm three calls, average 30 calls (12 for
depth 16) and pump queued jobs to completion for pending tasks. Inspect
`GetMethodBody().GetILAsByteArray()` on the same assembly. Tiny variations
in setup and reflection allocations are expected.

| Compiled operation | Input | Main bytes | Candidate bytes |
|---|---:|---:|---:|
| Fibonacci | 25 | 32,047,512 | 24 |
| Math.max, one argument | 100,000 | 7,200,048 | 24 |
| Date set/get | 100,000 | 7,200,104 | 80 |
| Four-number rest | 10,000 | 2,160,048 | 24 |
| Four-number rest | 100,000 | 21,600,048 | 24 |
| Inline rest control | 100,000 | 2,400,048 | 24 |
| Method reuse | 100,000 | 2,400,096 | 72 |
| Base method | 100,000 | 2,406,843 | 6,816 |
| Inherited method | 100,000 | 7,207,378 | 6,594 |
| Override | 100,000 | 7,207,793 | 7,208 |
| Super | 100,000 | 7,207,264 | 6,590 |
| Float64 stencil | 100,000 | 41,599,688 | 800,144 |
| Int32 stencil | 100,000 | 41,199,688 | 400,144 |
| Indexed accumulation | 100,000 | 20,000,480 | 800,144 |
| Brainfuck | 50 | 9,852,904 | 4,240 |
| Brainfuck | 500 | 97,020,184 | 4,240 |
| Brainfuck | 5,000 | 982,966,264 | 4,240 |
| Numeric sort | 10,000 | 9,908,080 | 160,296 |
| Record sort | 10,000 | 16,465,896 | 1,626,008 |
| Map/filter/reduce | 100,000 | 27,200,624 | 24 |
| Build tree | depth 8 | 124,496 | 16,352 |
| Traverse existing tree | depth 8 | 49,080 | 24 |
| Build tree | depth 12 | 1,998,416 | 262,112 |
| Traverse existing tree | depth 12 | 786,407 | 24 |
| Build tree | depth 16 | 31,981,149 | 4,194,274 |
| Traverse existing tree | depth 16 | 12,583,368 | 24 |
| Explicit awaits of identity | 1,000 | 384,345 | 192,393 |
| Resolved awaits | 1,000 | 384,200 | 168,248 |

Enqueuing and draining 1,000 copies of a prebuilt action alone used about
18 bytes on both revisions. This isolates queue overhead from the allocation
of each async result and continuation. The public identity wrapper can
still produce a rejected task. The fulfilled continuation joins the FIFO
queue even when the result is already available.

In the production drivers the Float64 stencil went from 724 to 515 IL bytes,
the Int32 stencil from 772 to 973 and accumulation from 791 to 619. The
larger Int32 body still avoids per-element boxing. Buffer, offset and length
checks remain visible. Brainfuck fell from 2,070 to 1,135 bytes. Its loop
uses `StringCharCodeAt`, integer conversions and guarded `GetDouble` reads
with a generic index fallback. The checksums at 50, 500 and 5,000 were
250, 196 and 168 on both compilers. Numeric sort fell from 554 to 402 IL
bytes and calls the receiver-aware numeric helper. The array pipeline fell
from 889 to 85 bytes.

## Additional compiled workloads (#3910)

| Case | Input | August ms | Main ms | Candidate ms | Disposition |
|---|---:|---:|---:|---:|---|
| Numeric push | 1,000,000 | 4.235 | 28.37 | 4.272 | Recovered. Fixed-capacity overwrite remains separate (#3937). |
| Closures | 100,000 | 0.156 | 3.385 | 0.171 | Numeric accumulator recovered under #3902. August and candidate launch ranges overlap. |
| Count primes | 100,000 | 0.257 | 2.557 | 0.251 | Recovered |
| Exact iterator | 100,000 | 0.199 | 1.113 | 0.972 | Still slower than August (#3934). The dynamic control improved from 4.566 to 3.588 ms against main. |
| Single spread | 100,000 | 0.0790 | 0.927 | 0.0805 | Recovered. Retaining all results remains expensive (#3938). |
| Objects | 100,000 | 0.0888 | 0.789 | 0.0798 | Recovered |
| Strings | 10,000 | 0.0473 | 0.511 | 0.0477 | Recovered |
| Accessor keys | 10,000 | 0.785 | 1.707 | 1.610 | Still slower than August (#3935) |

| Operation | Input | Main bytes | Candidate bytes | Remaining work in the measured path |
|---|---:|---:|---:|---|
| Numeric push | 1,000,000 | 64,777,809 | 16,777,752 | Growing the numeric backing buffer |
| Closures | 100,000 | 12,000,024 | 2,400,024 | Display object per iteration |
| Count primes | 100,000 | 7,143,096 | 100,080 | Boolean sieve storage |
| Exact iterator | 100,000 | 2,419,705 | 19,492 | Iterator setup and invocation |
| Dynamic iterator control | 100,000 | 10,420,668 | 8,020,644 | Dynamic next/result handling |
| Single spread | 100,000 | 2,400,048 | 24 | Scalar field reads |
| Escaping spread control | 100,000 | 7,200,048 | 4,800,024 | Materialized escaping records |
| Objects | 100,000 | 2,400,048 | 24 | Scalar field reads |
| Strings | 10,000 | 1,289,320 | 89,296 | Builder and final string |
| Accessor keys | 10,000 | 1,931,513 | 1,691,612 | Key result allocation, without invoking the getter |

The empty array factory plus numeric marking cost 64 bytes on both builds.
Calling `fillPush` separately on that receiver cost 40,777,680 bytes on main
and 16,777,640 on the candidate. Observing capacity after single appends
showed the same 19 buffer sizes, doubling from 4 to 1,048,576. Both versions
store unboxed elements with `PushDouble`. The old loop boxed for comparison
against an object bound, and the subsequent checksum loop also boxed.
An empty numeric slice has a different backing store and exposed #3933.

The closure still calls the display object directly. Its outer loop shrank
from 195 to 103 IL bytes. The sieve now takes a double bound and produces
9,592 primes without per-iteration boxes. The exact iterator invokes the
captured target, reads result fields and adds directly. The mutated iterator
still calls the dynamic next, done and value helpers. The escaping spread
materializes records. The single-source checksum can use scalar fields.
Accessor enumeration still calls `GetKeys` and performs dynamic operations
on the result. Its checksum includes a getter counter that must stay zero.

## Supporting microbenchmarks

The short BenchmarkDotNet run used the in-process toolchain during development,
two warm-ups, three measured iterations and four invocations per iteration.
These are component measurements. The small sample and wide timing intervals
make them unsuitable for estimating release speedups.

| Component | Elements | Mean µs | Allocated KiB |
|---|---:|---:|---:|
| ArrayHelpers map | 10,000 | 1,373 | 1,095 |
| ArrayHelpers filter | 10,000 | 1,643 | 392 |
| ArrayHelpers reduce | 10,000 | 1,267 | 236 |
| Slice numbers | 10,000 | 42 | 80 |
| Sort numbers | 10,000 | 1,801 | 158 |
| Slice records | 10,000 | 3,136 | 1,177 |
| Sort records | 10,000 | 7,493 | 1,590 |
| Combined sort | 10,000 | 9,465 | 1,746 |
| Float64 stencil | 100,000 | 1,695 | 783 |
| Int32 stencil | 100,000 | 874 | 393 |

The helper measurements exercise separate materialized operations. The compiled
pipeline can keep its intermediates private. The record sort still spends
substantial time and space copying records. The typed stencil allocations
scale with the element width. The accumulation workload in the paired table
exercises indexed compound writes as well as initialization and reads.

## Release decisions and follow-ups

The improvements justify review of these changes. The release tracker should
remain open. Six alternating same-host rounds did not reproduce the five
compiled slowdowns above 5% in the initial paired run. The corresponding
raw paired ratios ranged from 0.883 to 1.029. The direct class field case
still trails the older August implementation (#3936). The four interpreted
key-enumeration cases flagged in the 44-case replay also overlapped main in
the follow-up.

Small interpreted sorts show a reproducible remaining regression. For
100 elements, the candidate took longer in all six rounds, with a median
paired ratio of 1.663. At 1,000 elements it took longer in five of six
rounds, ratio 1.406. The ratios after division by adjacent Node times were
1.686 and 1.411. At 10,000 elements the direction reversed, ratio 0.902.
Lower indexed-read allocation alone cannot explain these timings. Track
this in [#3939](https://github.com/nickna/SharpTS/issues/3939) before a
release decision on #3905. See the [individual rounds](recheck-3911.md).

The million-item interpreter string launches took 262.9, 264.2 and 260.5
seconds per invocation. The append loop alone allocated 204.9 MB at
10,000 iterations and 809.8 MB at 20,000. A separate scan of the finished
strings allocated 11.7 and 20.8 MB. Repeated prefix copies are tracked
in [#3940](https://github.com/nickna/SharpTS/issues/3940).

The follow-up also covered all 13 SharpTS cases over 5% slower in the
initial full comparison with November. The small interpreted sort timings repeated as above.
The first error stack read at 100,000 iterations was slower in five of six
paired rounds, ratio 1.163 (1.196 with Node adjustment), tracked in #3941.
The other cases had raw median paired ratios under 1.05. The contended
worker atomic case was 1.036 raw and 1.146 after Node adjustment.

## Correctness checks

The clean Release solution build had zero warnings and zero errors. The
repository code quality gates passed. All 7,935 selected Release tests passed
in the initial run. The expanded selection passed all 8,105 tests after the
live-binding fix and shared regression tests.
All 129 worker and Promise emission tests also passed after updating the
staged-emission fixture to pass the Promise metadata used in production (#3943).
The 7,935-test selection covers affected compiler, interpreter, checker, worker and
runtime paths, excluding live network and load-sensitive categories.
Eight saved-program reproductions
from #3915, #3916, #3918, #3919, #3920, #3922 and #3925 matched Node.
The regression tests also exercise iteration and default arguments (#3928)
and the recursive case of #3932. The nonrecursive arrow case remains open.

The Test262 comparison used corpus
`d5e73fc8d2c663554fb72e2380a8c2bc1a318a33`. Run the top-level JS files
in `language/expressions/await`, `language/statements/for-of` and
`built-ins/Array/prototype/{slice,shift,sort}` with the SharpTS Test262
runner in both modes. All 698 individual outcomes matched main. There
were 479 passes, 34 assertion failures, 36 parse errors, 67 runtime
errors and 82 skips on each build. Existing limitations include async
generator and thenable behavior (#3923 and #3924).

The independent replay checked 1,344 results across 336 cases and 48
families. Of these cases, 237 also supply an expected value to the timing
harness. All 18 worker allocation boundary cases passed. With one, two
and four workers the lifecycle sums were 2, 4 and 8 in both SharpTS modes
and Node. Bun 1.3.14 returned 1, 2 and 4, consistent with numeric exit
status zero. No invalid status was accepted.

## Reproduction

Use PowerShell 7 from a clean checkout of the candidate with the tools above
on PATH. Leave the benchmark filters and timing overrides unset. Choose
fresh output directories. The checksum replay also needs Python 3.

```powershell
dotnet build SharpTS.sln -c Release
./benchmarks/cross-runtime/run-benchmarks.ps1 -NoBuild -Launches 3 -OutputDirectory "$PWD/artifacts/matrix"
./benchmarks/cross-runtime/validate-snapshot.ps1 "$PWD/artifacts/matrix/snapshot.json"
python docs/performance/checksums-3911.py artifacts/checks
```

For a paired row, build the other revisions in separate checkouts. From the
candidate checkout use each Release CLI with `--no-tsconfig --compile` on
the same file under `benchmarks/cross-runtime/scripts`. Give each compiler a
separate output directory. Run the saved assemblies with `dotnet` and the
same source with `node --experimental-strip-types --no-warnings`. The fourth
colon-separated field in each `BENCH` line is the launch mean in ms.

The checksum replay copies the drivers to a fresh directory. It inserts a
branch before timing to invoke each callback once, await async results,
check any supplied expectation and log the value. This leaves the measured
sources untouched. Compare the keys of `checksums.json` with the snapshot
case IDs. For deterministic cases all four values must match. Math uses
the recorded clock parity and an independent formula, including positive
infinity for zero-argument min. Stack text varies by engine, so only a
positive integral length is required. The lifecycle driver checks every
exit code before summing. The replay also checks the aggregate. Agreement
with Node and Bun cannot rule out a shared error in a driver.
