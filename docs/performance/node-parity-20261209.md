# SharpTS performance against Node

## Reviewed build

The final revision, `86e843701`, finished ahead of Node on 140 of 336 compiled inputs and 3 of 336 interpreted inputs in a fresh unfiltered sweep. The geometric-mean elapsed-time ratios were **1.44× Node** for compiled SharpTS and **209.3×** for the interpreter. Main measured 1.75× and 217× respectively. Compilation and engine startup are outside the samples. These are single-launch results on one Windows x64 host. [Reviewed sweep with all 672 comparisons](node-parity-20261209/reviewed-sweep.csv)

| Mode and build | Over 5% faster than Node | Within 5% | Over 5% slower than Node |
|---|---:|---:|---:|
| Compiled, main | 122 | 23 | 191 |
| Compiled, reviewed | 125 | 27 | 184 |
| Interpreted, main | 3 | 0 | 333 |
| Interpreted, reviewed | 3 | 0 | 333 |

The repeated 16-case comparison uses three fresh launches of main, the reviewed build and Node per input. The CPU driver runs 200,000 units of work and the allocation driver builds 20,000 records. The rest driver makes 100,000 calls and the Promise chain has 1,000 links. Times are medians of three launch means. [Individual launches for all 16 cases](node-parity-20261209/reviewed-paired.csv)

| Compiled workload | Main, ms | Reviewed, ms | Node, ms | Reviewed / Node |
|---|---:|---:|---:|---:|
| CPU, direct | 76.49 | 79.82 | 78.33 | 1.02× |
| CPU, one worker | 81.04 | 76.02 | 77.67 | 0.979× |
| CPU, four workers | 19.69 | 21.9 | 19.83 | 1.1× |
| Allocation, direct | 3.303 | 3.203 | 0.6337 | 5.05× |
| Allocation, one worker | 17.96 | 5.357 | 0.5332 | 10× |
| Allocation, four workers | 5.234 | 1.069 | 0.1352 | 7.91× |
| Numeric rest, callable parameter | 24.41 | 0.3132 | 0.05923 | 5.29× |
| Numeric rest, alternating parameters | 24.96 | 0.4078 | 0.5461 | 0.747× |
| Numeric rest, selected declarations | 33.48 | 18.78 | 0.5423 | 34.6× |
| Numeric rest, one mutating target | 30.07 | 16.72 | 0.8782 | 19× |
| Promise.then chain | 6.819 | 0.09575 | 0.02789 | 3.43× |

The four-worker allocation median fell from 5.234 to 1.069 ms for 20,000 records. Node took 0.135 ms, leaving a 7.91× gap. For CPU work the reviewed build was 1.9% slower directly, 2.1% faster with one worker, 6.8% faster with two and 10.4% slower with four. The three four-worker CPU launch means were 22.93, 19.48 and 21.90 ms, against 21.75, 19.57 and 19.83 for Node. The pre-review four-worker CPU median was within 1% of Node. The results do not establish a consistent four-worker CPU lead.

Review exposed three inputs with incorrect behavior on the initial branch. The reviewed compiler preserves nested string addition in boxed Promise callbacks, reads the current body binding when default-parameter scopes split, and polls for cancellation after evaluating the arguments to an optimized rest call. The stock Promise state machine and callback matched the initial build across all 211 normalized signature, locals and instruction lines. The three optimized rest delegate entries gained a cancellation check. [Promise coercion](https://github.com/nickna/SharpTS/issues/4039) · [Cancellation](https://github.com/nickna/SharpTS/issues/4048) · [Shadowed parameters](https://github.com/nickna/SharpTS/issues/4049)

Rechecking the allocation worker after the Promise fix exposed an extra boxed remainder per record when formatting its label. The final revision reuses the numeric proof in the guarded loop for both `"row" + n` and `n + "row"`. The ordinary path still handles actual strings supplied through numeric annotations. All 6,047 method signatures and bodies across the final stock CPU and allocation worker and host assemblies matched `14117f91f`. This includes the unboxed remainder and native number formatting. The four-worker GC probe measured 4,335,114 managed bytes per job.

The final Release CLI SHA-256 was `6088c13df5af2ab6afc167f8790151a059083007feaf67d1911038c41513cda1`. It passed 802 targeted xUnit tests and all 1,008 benchmark result checks. A separate broad Windows run passed 38,716 tests with two existing skips and zero failures. The reviewed sources preserved the outcome of each of 560 Test262 files in each mode, plus 457 compiled arithmetic tests. The arithmetic subset had 437 passes, seven skips, six failures, six parse errors and one runtime error on both main and the reviewed build. The warmed ordinary-key slowdown remains under investigation. [Object.keys after a property addition #4047](https://github.com/nickna/SharpTS/issues/4047)

### Additional performance issues

These six issues include repeated comparisons or dedicated controls. The times below come from the final full sweep so they can be compared with the rest of the suite.

| Mode | Workload | Input | Reviewed, ms | Node, ms | Reviewed / Node |
|---|---|---:|---:|---:|---:|
| Interpreter | [Typed-array compound updates #4041](https://github.com/nickna/SharpTS/issues/4041) | 1,000,000 | 2408 | 4.84 | 498× |
| Interpreter | [Regex replacement #4042](https://github.com/nickna/SharpTS/issues/4042) | 100,000 | 449 | 10.47 | 42.9× |
| Compiled | [Worker startup and termination #4043](https://github.com/nickna/SharpTS/issues/4043) | 1 | 38.74 | 34.23 | 1.13× |
| Compiled | [Aliased record updates #4044](https://github.com/nickna/SharpTS/issues/4044) | 100,000 | 2.883 | 0.08357 | 34.5× |
| Compiled | [Math.min with mixed primitive inputs #4045](https://github.com/nickna/SharpTS/issues/4045) | 100,000 | 3.529 | 0.6799 | 5.19× |
| Compiled | [Object.keys after a property addition #4047](https://github.com/nickna/SharpTS/issues/4047) | 100,000 | 2.815 | 0.4723 | 5.96× |

## Measurements before review

The following results identify where the initial optimization changed performance. All tables below use the pre-review candidate `14117f91f` or the explicitly identified isolated builds. The reviewed worker, call and Promise timings are above.

Across 336 inputs, compiled SharpTS took **1.44× Node's elapsed time** by geometric mean, down from 1.75× on main. The interpreter went from **217× to 212×**. The candidate finished ahead of Node on 138 compiled inputs and three interpreted inputs. The sweep uses one launch per runtime and gives each input equal weight. Small differences in case counts can change between launches. [All 672 comparisons and elapsed times](node-parity-20261209/sweep.csv)

| Mode and build | Over 5% faster than Node | Within 5% | Over 5% slower than Node | Geometric-mean time / Node |
|---|---:|---:|---:|---:|
| Compiled, main | 122 | 23 | 191 | 1.75× |
| Compiled, candidate | 123 | 26 | 187 | 1.44× |
| Interpreted, main | 3 | 0 | 333 | 217× |
| Interpreted, candidate | 3 | 0 | 333 | 212× |

## CPU and allocation

With 200,000 units of fixed CPU work, compiled SharpTS and Node finished within 4% of each other directly and with one, two or four workers. For 20,000 records, the allocation fix reduced the four-worker time from 4.16 to 1.01 ms. Node took 0.134 ms. One worker still took 11.0× Node's time, and the direct literal-bound control took 5.43×. The remaining cost includes constructing records, their nested arrays and labels. [Message-field CPU bounds #4032](https://github.com/nickna/SharpTS/issues/4032) · [Allocation #4033](https://github.com/nickna/SharpTS/issues/4033)

| Compiled workload | Main, ms | Candidate, ms | Node, ms | Candidate / Node |
|---|---:|---:|---:|---:|
| CPU, direct | 77.57 | 76.61 | 77.01 | 0.995× |
| CPU, one worker | 74.73 | 74.67 | 77.20 | 0.967× |
| CPU, four workers | 19.97 | 20.10 | 20.24 | 0.993× |
| Allocation, direct literal bounds | 2.992 | 3.070 | 0.565 | 5.43× |
| Allocation, one worker | 12.84 | 4.759 | 0.432 | 11.0× |
| Allocation, four workers | 4.162 | 1.007 | 0.134 | 7.49× |

## Calls, exceptions and objects

Each time is the median of three launch means. Inputs are guest iterations except for Fibonacci, where 35 is the argument. The 1,000-link Promise chain fell from 7.00 to 0.082 ms. Alternating numeric callees and frequent primitive throws now beat Node. Selected and mutating numeric targets still incur per-call costs. Sparse throws through a callee or `finally` at a cadence of 1,024 still took 3.00× and 2.51× Node respectively. [Per-launch data for all 43 comparisons](node-parity-20261209/paired.csv)

| Workload | Input | Main, ms | Candidate, ms | Node, ms | Candidate / Node |
|---|---:|---:|---:|---:|---:|
| Numeric rest, callable parameter | 100,000 | 21.34 | 0.175 | 0.051 | 3.46× |
| Numeric rest, alternating parameters | 100,000 | 21.97 | 0.222 | 0.472 | 0.47× |
| Numeric rest, selected declarations | 100,000 | 34.61 | 18.12 | 0.490 | 37.0× |
| Numeric rest, one mutating target | 100,000 | 25.95 | 15.63 | 0.742 | 21.1× |
| Primitive throw from callee, every 16 | 100,000 | 5.711 | 0.271 | 1.100 | 0.25× |
| Primitive throw through finally, every 16 | 100,000 | 11.06 | 0.346 | 1.409 | 0.25× |
| Finally control, zero throws | 100,000 | 0.331 | 0.329 | 0.093 | 3.52× |
| Object.keys on a proxy | 100,000 | 158.6 | 105.4 | 85.11 | 1.24× |
| Promise.then chain | 1,000 | 7.001 | 0.082 | 0.028 | 2.92× |
| Retained object spread | 100,000 | 98.98 | 97.21 | 4.287 | 22.7× |
| Recursive Fibonacci, compiled | 35 | 34.92 | 34.41 | 58.51 | 0.59× |
| Recursive Fibonacci, interpreted | 35 | 14,720 | 13,160 | 58.65 | 224× |
| Numeric generator, interpreted | 100,000 | 1,072 | 55.96 | 1.147 | 48.8× |

Compiled worker construction through termination took 10–16% longer than Node across groups of one, two and four workers, with the same direction in all nine process pairs. Other repeatable gaps on main include interpreted typed-array compound updates and regex-literal replacement, compiled writes and reads through an alias to a materialized record, and compiled `Math.min` on mixed primitive inputs. Their issues include the relevant controls and raw timings. [Worker lifecycle #4043](https://github.com/nickna/SharpTS/issues/4043) · [Typed-array updates #4041](https://github.com/nickna/SharpTS/issues/4041) · [Regex replacement #4042](https://github.com/nickna/SharpTS/issues/4042) · [Aliased record access #4044](https://github.com/nickna/SharpTS/issues/4044) · [Mixed Math arguments #4045](https://github.com/nickna/SharpTS/issues/4045)

## August string baseline

The interpreted string driver beat the August revision (`572a2e31b`) by more than 5% on all 12 case medians. Its geometric-mean time was 0.862× August, 0.996× December main and 82.9× Node. Much of the historical recovery was already on main. The first short `indexOf(100)` case took 0.185 ms against August's 0.281 ms, with candidate/August ratios of 1.193, 0.659 and 0.449 in the individual rounds. The other short search, `includes(100)`, also beat August in two of three rounds. All ten other cases did so in every round. The replay preserved the original case order and verified all 48 untimed checksums and 144 launch means. [Raw historical replay](node-parity-20261209/strings-august.csv) · [Prior recovery and cold-start controls](interpreter-residual-3998-3999-final.md) · [Issue #3998](https://github.com/nickna/SharpTS/issues/3998)

## Longer-warmup controls

Three controls varied substantially at the stock 100 ms warmup. Repeating them in fresh processes with 1,500 ms warmup and 800 ms sampling gave the following launch means in milliseconds. The workload, input, binaries and engine rotation were identical to the focused suite.

| Control | Main, three launches | Candidate, three launches | Node, three launches |
|---|---|---|---|
| Interpreted numeric assignment, 100k | 20.371 / 20.746 / 20.892 | 22.440 / 20.881 / 21.307 | 0.04394 / 0.04199 / 0.04194 |
| Compiled exact-record keys, 10k | 0.2211 / 0.2361 / 0.2341 | 0.2427 / 0.2338 / 0.2307 | 0.05210 / 0.05112 / 0.05151 |
| Compiled mutated-record keys, 100k | 2.9996 / 2.8010 / 2.7322 | 3.2477 / 2.9396 / 2.8660 | 0.4768 / 0.5420 / 0.4743 |

The median paired candidate/main difference was +2.0% on numeric assignment, −1.0% on exact keys and +4.9% on mutated keys. Mutated keys was slower in all three steady pairs, with a 4.9–8.3% range. The full stock driver measured 2.982 ms on main and 3.053 ms on the candidate. The emitted guest function and all 43 instructions on the ordinary dictionary branch of `GetKeys` matched. The proxy changes grew the enclosing helper by 53 bytes. The separate strict property write runs once before the loop.

## Measurements

The two release snapshots use the same Windows x64 host (Intel Core i7-14700T), .NET SDK 10.0.404, .NET 10.0.15 and Node 22.23.2. The inputs are the unmodified cross-runtime workloads and their shared v3 harness. Compilation and engine process startup occur before sampling. Pooled worker timings start after readiness and include sending a job and receiving its result. The separate worker lifecycle driver times construction, readiness and termination.

| Engine | Source revision | SHA-256 of measured binary |
|---|---|---|
| Main | `22220ab72` | `0ab0b80fdd95e619576253dca42ab3c077918548076cab5df3877060fa1e7641` |
| Candidate | `14117f91f` | `e45c553b14c0c9ce6e34025eeed836c0ece54ee6f75cf2b49d5f3308843ec9b2` |
| Node | v22.23.2 | `0d0f5e39f9f3d9587bc19f73eab3c2c9c4903fd02d6dbf9c853dd81b3d95fad4` |

The full sweep runs the 48 drivers in their repository order, with one launch per runtime. It measures 336 case/input pairs in each SharpTS mode. This is a screen for larger gaps. A geometric mean gives each case equal weight. Counts of cases and the geometric mean describe this suite on one host.

The focused comparison runs 43 cases using fresh processes for each engine and case, with 100 ms of warmup and a 300 ms sampling target. Three rounds rotate main/candidate/Node, candidate/Node/main and Node/main/candidate. Round two reverses the case order. Times in milliseconds are medians of the three launch means. Candidate/main uses the median of the three within-round ratios. Candidate/Node divides the two medians. [Full sweep](node-parity-20261209/sweep.csv) · [Individual launch means and ratios](node-parity-20261209/paired.csv)

## Allocation and correctness

* **Ordinary interpreted calls.** Subtracting the inline-loop control from the call loop gives 776 bytes per guest call on main and 496 on the candidate, at both 1,000 and 10,000 calls. Each activation still owns its bindings when a closure escapes.
* **Numeric rest calls and exceptions.** At 100,000 calls the parameter case fell from 46,402,088 to 48 bytes per invocation. The alternating-target case also allocated 48 bytes. The mixed-target case still needs fresh guest rest arrays when its callee mutates them. At 6,250 taken throws, forwarding through the eligible leaf or through a `finally` produced zero first-chance CLR guest exceptions and matched the local catch's allocation. [Counter measurements, checksums and IL](numeric-rest-and-throw-diagnostics.md)
* **Allocation workers and retained spread.** Restoring compact records eliminated the extra dictionary allocation for numeric bounds read from messages. At a fixed total of 20,000 records the managed process allocated 10.90 MB with four workers on main and 4.34 MB on the candidate. The direct literal kernel still allocates about 4.32 MB. Backing arrays and their JavaScript array wrappers account for 2.40 MB. Isolating the ordinary-property write change gave a 3.4% median paired improvement for 100,000 retained spreads. [Isolated builds, raw timings and allocation breakdown](record-allocation-and-retained-spread.md)
* **Proxy enumeration and generators.** Compiled enumeration of the stock trapping proxy allocated 2,112 bytes per enumeration, down from 4,665. Nested target descriptors are still visited in observable order. The interpreter bypasses the worker handoff for the supported numeric range, returning to the ordinary worker when debugging, VM cancellation or pending callbacks require it. [Allocation controls, concurrent runs and host API checks](proxy-and-generator-diagnostics.md)
* **Promises.** For a proven linear chain, boxed arithmetic callbacks can bind directly to a delegate and run one reaction per queued Promise job. Raw values pass between links, including string concatenation, and callbacks that can return thenables retain adoption. The imported stock driver emits `PromiseThenLinearBoxedPrimitive`; the same loop on main constructs a `$TSFunction` via reflection and calls `PromiseThen`. [Promise performance](https://github.com/nickna/SharpTS/issues/4038) · [Coercion regression](https://github.com/nickna/SharpTS/issues/4039)

The pre-review Release build at `14117f91f` passed 796 targeted xUnit tests. For each of the 336 inputs, the untimed result audit checked compiled SharpTS, interpreted SharpTS and pinned Node separately. Of the 336 inputs, 310 have fixed reference checksums, 21 have a formula using the observed seed, three require every worker to signal ready and terminate with exit code 1, and two return a runtime-specific positive stack length. All 1,008 observations passed.

The Test262 comparison ran the same 560 files on main and candidate in each mode. It covered `ownKeys`, descriptors, `Object.keys`, calls, arrows, yields, returns, `try`/`throw`, `Promise.resolve` and `Promise.prototype.then`. Every file retained its baseline outcome in its respective mode. Each mode had 470 passes, 56 skips, 16 failures, 10 parse errors and 8 runtime errors.

## Reproduction

Build each revision in Release in its own checkout and point the stock runner at the same pinned Node executable. The benchmark source tree in both revisions is `31c4c1c52232ed5f69bdb4243067a7b7fbae4d74`. The measured runner used the release DLL from each checkout directly in place of `dotnet run --no-build`; all other runner logic and guest inputs were identical.

```powershell
$node22 = (Get-Command node -CommandType Application | Select-Object -First 1).Source
if ((& $node22 --version) -ne 'v22.23.2') { throw 'Select Node v22.23.2 before running the suite.' }
dotnet build SharpTS.sln -c Release
$revision = git rev-parse --short=12 HEAD
$sweepOutput = Join-Path ([IO.Path]::GetTempPath()) ("SharpTS-sweep-" + $revision + "-" + [guid]::NewGuid())
./benchmarks/cross-runtime/run-benchmarks.ps1 -NoBuild -NoSnapshot -Launches 1 -Runtimes compiled,node,interpreter -NodeExecutable $node22 -OutputDirectory $sweepOutput
```

For a focused row, use its family as the driver name and its case and input as the two environment variables. Compile each guest in a separate directory so worker dependencies stay with their matching compiler. Repeat the following invocations in the engine order specified above, running one process at a time.

```powershell
$mainCheckout = (Resolve-Path (Read-Host 'Path to the built main checkout')).Path
$candidateCheckout = (Resolve-Path (Read-Host 'Path to the built candidate checkout')).Path
$releaseCli = 'src/SharpTS/bin/Release/net10.0/SharpTS.dll'
$mainCli = (Resolve-Path (Join-Path $mainCheckout $releaseCli)).Path
$candidateCli = (Resolve-Path (Join-Path $candidateCheckout $releaseCli)).Path
$outputRoot = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString())
$mainOutput = (New-Item -ItemType Directory -Force (Join-Path $outputRoot 'main')).FullName
$candidateOutput = (New-Item -ItemType Directory -Force (Join-Path $outputRoot 'candidate')).FullName
$family = 'language-hot-paths'
$env:SHARPTS_BENCH_CASE = 'unknown-target-numeric-rest'
$env:SHARPTS_BENCH_PARAM = '100000'
$source = (Resolve-Path (Join-Path $candidateCheckout "benchmarks/cross-runtime/scripts/$family.ts")).Path
dotnet $mainCli --compile $source -o "$mainOutput/guest.dll"
dotnet $candidateCli --compile $source -o "$candidateOutput/guest.dll"
dotnet "$mainOutput/guest.dll"
dotnet "$candidateOutput/guest.dll"
& $node22 --experimental-strip-types --no-warnings $source
# For an interpreted row, use: dotnet $candidateCli $source
```
