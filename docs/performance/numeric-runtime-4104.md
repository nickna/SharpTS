# Numeric calls, iteration, sorting and local throws

Interpreting Fibonacci at input 25 eliminated 47,585,648 bytes of allocation with the new numeric call path. The generator sum dropped one box per step. For compiled throws, local transfer through a combined catch and finally eliminated 6,250 CLR exceptions per 100,000 iterations. The earlier [rest and throw measurements](numeric-rest-and-throw-diagnostics.md) cover direct calls and nested finally blocks.

## Allocation and semantics

Compared Windows x64 Release builds at `623daec84` and `b659e6e31` on a Core i7-14700T, .NET SDK 10.0.405 and runtime 10.0.16. The SharpTS.dll SHA-256 digests were `6cac84c208b4b19c67dffc316df3bceb324f7de9598b6d21ef90f55a24bc2413` and `44925b7aa6d4e6fbaadcf55fc8bf16f94fcad5e852fc7d1b697973e6cabcbc2f`.

The host parsed each function once, ran TypeChecker and VariableResolver, and called the interpreted binding via CallV2 with an existing numeric argument array. Set `DOTNET_TieredCompilation=0`. All three deltas from `GC.GetAllocatedBytesForCurrentThread()` after two warmups agreed. The sort input was prepared once using the two seeded generators in [sort.ts](../../benchmarks/cross-runtime/scripts/sort.ts). Each invocation sliced and sorted both arrays.

| Guest | Input | Result | Base bytes | Updated bytes |
| --- | ---: | ---: | ---: | ---: |
| Sum of i & 1 | 10,000 | 5,000 | 321,672 | 321,672 |
| Sum through an identity function | 10,000 | 5,000 | 321,672 | 321,672 |
| Recursive Fibonacci | 25 | 75,025 | 47,585,648 | 0 |
| Range generator sum | 100,000 | 4,999,950,000 | 2,402,440 | 2,440 |
| Number and record sorts | 1,000 | 2,149,745,202 | 111,304 | 53,416 |

- **Calls (#4028).** Arithmetic can use the input directly when the only calls in a guarded return expression resolve to the same function in ordinary storage. Real argument binding remains necessary for defaults, user-defined coercion, other call targets, debugging and cancellable execution. The interpreter checks both native stack availability and a limit of 8,192 guest activations in this path. Optimized tail calls can reuse a native frame (#4106).
- **Iteration (#4030).** The iterator record retains the actual receiver and next method. The intrinsic numeric range exposes a double to the loop. Public next calls still produce separate result objects. Replaced iterator factories and mixed values have [direct tests](../../tests/SharpTS.Tests/InterpreterTests/NumericIterationTests.cs).
- **Sort (#3939).** A plain numeric subtraction comparator can order keys once per input. Original indices break ties. NaN can compare equal to every value under subtraction and takes the ordinary comparator path. Live module bindings, accessors, proxies and unknown inputs also retain observable comparisons.
- **Exceptions (#4031, #4099).** In a warmed typed delegate the combined catch/finally loop in [#4099](https://github.com/nickna/SharpTS/issues/4099) returned 312,543,750 on both builds. Allocation dropped from 1,400,000 bytes to zero and first-chance guest carriers fell from 6,250 to zero. Strict comparisons with proven numbers need no boxed catch value. Tests cover replacement throws, object identity and [conditional void returns through cleanup](../../tests/SharpTS.Tests/CompilerTests/Issue1486ThrowWrapperTests.cs).
- **Bytes (#3900, #4098, #4100).** The compiled dispatch loop shrank from 1,179 to 1,059 IL bytes. A masked update to a private byte array can share a checked index and use native low bits. The full masked number remains the assignment result. Replacing only the benchmark call in [brainfuck.ts](../../benchmarks/cross-runtime/scripts/brainfuck.ts) with a print of runBF gave 250, 196 and 168 for 50, 500 and 5,000 repetitions on Node and both verified DLLs. Separate boundary probes matched Node across 210 lines in each SharpTS mode.

## Development timings

Each cell contains fresh process means in milliseconds with the **median** in parentheses. The [drivers](../../benchmarks/cross-runtime/scripts) used the unchanged v3 harness blob `42c613c6909042c6bf7209be21d3372c434bc00d`, 100 ms warmup and 300 ms sample target. Node was 22.23.2. The development builds preceded the final dictionary-comparer guard, generator step representation, DataView changes and depth and void-return checks. Tests and builds overlapped some runs. The large spread in timings, including Node, makes the allocation data more useful for estimating repeatable gains.

Run `dotnet SharpTS.dll --no-tsconfig <driver.ts>` for interpreter rows. For compiled rows add `--compile` before the driver, then `--verify -o <output.dll>` and run the resulting DLL. Use `node --experimental-strip-types --no-warnings <driver.ts>` for controls. Only the generator used case and input filters, set to `generator-range` and `100000` in language-hot-paths.ts. Each round rotated the base, candidate and Node order by one place. Fibonacci used separate unfiltered runs with Node following each base process. The driver validates 832,040 and 9,227,465 before and after sampling.

### Interpreter

| Guest (input) | Base | Development | Node |
| --- | ---: | ---: | ---: |
| fibonacci (30) | 1091.61 / 1209.19 / 1057.96 (**1091.61**) | 94.58 / 217.24 / 101.41 (**101.41**) | 8.453 / 6.686 / 6.467 (**6.686**) |
| fibonacci (35) | 27533 / 20812 / 15815 (**20812**) | 1139.77 / 903.80 / 1008.06 (**1008.06**) | 97.765 / 80.903 / 77.673 (**80.903**) |
| sort (100) | 0.15811 / 0.13884 / 0.18071 / 0.19259 / 0.1015 / 0.27308 (**0.16941**) | 0.108 / 0.10839 / 0.096817 / 0.055509 / 0.09375 / 0.12267 (**0.10241**) | 0.024065 / 0.035989 / 0.014213 / 0.010658 / 0.011144 / 0.022497 (**0.018355**) |
| sort (1,000) | 0.79423 / 2.2415 / 1.9235 / 0.89082 / 0.73553 / 5.3305 (**1.4072**) | 0.29932 / 1.1203 / 0.30503 / 0.13793 / 0.32282 / 0.56839 (**0.31392**) | 0.31903 / 0.67046 / 0.2928 / 0.25893 / 0.33687 / 0.60491 (**0.32795**) |
| sort (10,000) | 8.3718 / 13.39 / 8.8977 / 6.7715 / 8.5784 / 58.229 (**8.738**) | 2.1662 / 13.697 / 1.4053 / 1.2993 / 1.3462 / 1.2948 (**1.3758**) | 4.581 / 15.445 / 3.7883 / 3.4496 / 4.2195 / 6.8372 (**4.4003**) |
| generator-range (100,000) | 24.223 / 21.996 / 20.911 (**21.996**) | 18.928 / 12.67 / 8.4068 (**12.67**) | 1.2231 / 1.316 / 1.1726 (**1.2231**) |

### Compiler

The three strict primitive catches all allocated zero bytes under warmed typed delegates. The launch timings for exception loops were noisy, including the matching no-throw cases. These timings alone do not establish an elapsed-time improvement for the catches.

| Guest (input) | Base | Development | Node |
| --- | ---: | ---: | ---: |
| brainfuck (50) | 0.29238 / 0.25974 / 0.25502 (**0.25974**) | 0.22498 / 0.20642 / 0.21345 (**0.21345**) | 0.25877 / 0.28251 / 0.26319 (**0.26319**) |
| brainfuck (500) | 2.4289 / 2.6389 / 2.536 (**2.536**) | 2.1392 / 2.0142 / 2.1279 (**2.1279**) | 1.4593 / 1.3748 / 1.5388 (**1.4593**) |
| brainfuck (5,000) | 25.83 / 25.951 / 23.499 (**25.83**) | 21.666 / 21.274 / 19.526 (**21.274**) | 24.541 / 24.347 / 25.156 (**24.541**) |
| throw-try-catch-no-throw-every-16 (100,000) | 0.27289 / 0.29394 / 0.29428 (**0.29394**) | 0.23199 / 0.27443 / 0.61768 (**0.27443**) | 0.062035 / 0.058053 / 0.096239 (**0.062035**) |
| throw-primitive-local-every-16 (100,000) | 0.26373 / 0.28027 / 0.28383 (**0.28027**) | 0.25049 / 0.26808 / 0.40827 (**0.26808**) | 1.1456 / 0.78243 / 1.416 (**1.1456**) |
| throw-callee-no-throw-every-16 (100,000) | 0.24358 / 0.30501 / 0.2655 (**0.2655**) | 0.27692 / 0.28646 / 0.62771 (**0.28646**) | 0.083265 / 0.069686 / 0.10982 (**0.083265**) |
| throw-primitive-callee-every-16 (100,000) | 0.25542 / 0.28934 / 0.31153 (**0.28934**) | 0.26206 / 0.27952 / 0.95806 (**0.27952**) | 1.4127 / 1.2234 / 3.5731 (**1.4127**) |
| throw-finally-no-throw-every-16 (100,000) | 0.34741 / 0.37969 / 0.38342 (**0.37969**) | 0.38021 / 0.38534 / 0.95989 (**0.38534**) | 0.11908 / 0.1003 / 0.32145 (**0.11908**) |
| throw-primitive-through-finally-every-16 (100,000) | 0.33312 / 0.43757 / 0.38429 (**0.38429**) | 0.37371 / 0.374 / 0.90102 (**0.374**) | 1.911 / 1.4153 / 5.1172 (**1.911**) |
| throw-try-catch-no-throw-every-1024 (100,000) | 0.22636 / 0.26915 / 0.25569 (**0.25569**) | 0.26113 / 0.29556 / 1.0819 (**0.29556**) | 0.083477 / 0.073483 / 0.15766 (**0.083477**) |
| throw-primitive-local-every-1024 (100,000) | 0.23462 / 0.29634 / 0.25964 (**0.25964**) | 0.26079 / 0.26871 / 0.82685 (**0.26871**) | 0.13363 / 0.11195 / 0.43012 (**0.13363**) |
| throw-callee-no-throw-every-1024 (100,000) | 0.22239 / 0.27495 / 0.24623 (**0.24623**) | 0.2826 / 0.26221 / 0.94028 (**0.2826**) | 0.081395 / 0.070114 / 0.28085 (**0.081395**) |
| throw-primitive-callee-every-1024 (100,000) | 0.22452 / 0.29212 / 0.26767 (**0.26767**) | 0.26087 / 0.26778 / 0.78757 (**0.26778**) | 0.10935 / 0.089274 / 0.21253 (**0.10935**) |
| throw-finally-no-throw-every-1024 (100,000) | 0.32034 / 0.37247 / 0.37215 (**0.37215**) | 0.37093 / 0.3919 / 1.1919 (**0.3919**) | 0.076797 / 0.071363 / 0.090384 (**0.076797**) |
| throw-primitive-through-finally-every-1024 (100,000) | 0.31798 / 0.40298 / 0.36816 (**0.36816**) | 0.39161 / 0.38777 / 0.50547 (**0.39161**) | 0.16313 / 0.15144 / 0.17662 (**0.16313**) |

## Control replay

At `b659e6e31` the same allocation probe reproduced all five updated results from the previous snapshot at `298662a60`. We also ran 87 driver cases in three fresh processes per runtime. Each row below gives all three means in milliseconds for one control. Engine order was SharpTS then Node, Node then SharpTS, SharpTS then Node. These absolute timings use the same short windows as above. Each compiled driver passed IL verification. Fibonacci used the input filter 35, and the selected generator used both filters. Interpreted sort and string-intrinsics ran all sizes in order. Compiled Brainfuck and exceptions ran as full families. The remaining compiled rows used the input filter shown for each family.

The generator time varied across runs despite the repeatable removal of one box per item. Retained spread and Promise-heavy workloads still lag Node. The numeric class methods, exact iterator, overwrite and callback pipeline no longer exhibit their original large regressions in these checks.

### Interpreter controls

| Guest (input) | SharpTS | Node |
| --- | ---: | ---: |
| fibonacci (35) | 747.52 / 846.55 / 748.95 (**748.95**) | 75.105 / 71.033 / 67.541 (**71.033**) |
| generator-range (100,000) | 20.711 / 22.042 / 24.087 (**22.042**) | 1.1223 / 1.081 / 1.4688 (**1.1223**) |
| sort (100) | 0.081728 / 0.05792 / 0.067498 (**0.067498**) | 0.011991 / 0.010998 / 0.011755 (**0.011755**) |
| sort (1,000) | 0.17289 / 0.12732 / 0.1456 (**0.1456**) | 0.25543 / 0.24653 / 0.2551 (**0.2551**) |
| sort (10,000) | 1.3931 / 1.2994 / 1.2966 (**1.2994**) | 3.6392 / 3.7567 / 3.6193 (**3.6392**) |

### Compiled controls

| Guest (input) | SharpTS | Node |
| --- | ---: | ---: |
| brainfuck (50) | 0.21751 / 0.21235 / 0.20833 (**0.21235**) | 0.29917 / 0.31684 / 0.26705 (**0.29917**) |
| brainfuck (500) | 2.0643 / 2.0588 / 2.0022 (**2.0588**) | 1.4661 / 1.737 / 1.4859 (**1.4859**) |
| brainfuck (5,000) | 19.574 / 20.45 / 21.284 (**20.45**) | 26.278 / 26.7 / 24.617 (**26.278**) |
| throw-primitive-through-finally-every-16 (100,000) | 0.35018 / 0.36489 / 0.47719 (**0.36489**) | 1.3924 / 1.557 / 1.5723 (**1.557**) |
| num-write (1,000,000) | 1.7666 / 1.7283 / 1.5987 (**1.7283**) | 10.01 / 9.8714 / 9.6409 (**9.8714**) |
| num-overwrite (1,000,000) | 0.91601 / 0.85441 / 0.8434 (**0.85441**) | 2.0803 / 1.8015 / 1.9617 (**1.9617**) |
| num-push (1,000,000) | 4.0049 / 3.2349 / 3.0172 (**3.2349**) | 10.39 / 9.9731 / 9.7268 (**9.9731**) |
| typed-arrays (1,000,000) | 2.4924 / 2.8595 / 2.6664 (**2.6664**) | 3.0791 / 3.0367 / 3.0163 (**3.0367**) |
| int32-kernel (1,000,000) | 2.4223 / 2.7964 / 2.6206 (**2.6206**) | 3.1129 / 3.3391 / 3.3656 (**3.3391**) |
| accumulate (1,000,000) | 3.4661 / 3.9911 / 3.7756 (**3.7756**) | 5.2186 / 5.9417 / 5.9939 (**5.9417**) |
| class-field-reuse (100,000) | 0.055455 / 0.054927 / 0.05225 (**0.054927**) | 0.11323 / 0.1054 / 0.1022 (**0.1054**) |
| class-method-inherited (100,000) | 0.065535 / 0.060357 / 0.066596 (**0.065535**) | 0.12497 / 0.12038 / 0.11504 (**0.12038**) |
| class-method-override (100,000) | 0.060581 / 0.06063 / 0.057617 (**0.060581**) | 0.12116 / 0.11867 / 0.12343 (**0.12116**) |
| class-method-super (100,000) | 0.059793 / 0.061911 / 0.060019 (**0.060019**) | 0.11075 / 0.12278 / 0.11542 (**0.11542**) |
| stable-numeric-rest (100,000) | 0.057112 / 0.059155 / 0.061089 (**0.059155**) | 0.051236 / 0.053126 / 0.053136 (**0.053126**) |
| unknown-target-numeric-rest (100,000) | 0.24181 / 0.27287 / 0.2537 (**0.2537**) | 0.051801 / 0.05233 / 0.056795 (**0.05233**) |
| selected-numeric-rest (100,000) | 0.10117 / 0.10755 / 0.11051 (**0.10755**) | 0.4645 / 0.45505 / 0.52115 (**0.4645**) |
| alternating-target-numeric-rest (100,000) | 0.29491 / 0.32483 / 0.29137 (**0.29491**) | 0.47062 / 0.44247 / 0.57149 (**0.47062**) |
| mixed-target-numeric-rest (100,000) | 0.27094 / 0.34851 / 0.2764 (**0.2764**) | 0.72074 / 0.71287 / 0.75822 (**0.72074**) |
| custom-iterator (100,000) | 0.24372 / 0.24256 / 0.23334 (**0.24256**) | 0.41163 / 0.34584 / 0.34236 (**0.34584**) |
| custom-iterator-dynamic-control (100,000) | 5.3573 / 4.4425 / 5.1085 (**5.1085**) | 0.35677 / 0.3287 / 0.34419 (**0.34419**) |
| object-spread-escape (100,000) | 0.64992 / 0.61996 / 0.68631 (**0.64992**) | 1.1399 / 1.1345 / 1.139 (**1.139**) |
| object-spread-retained (100,000) | 95.392 / 86.63 / 81.97 (**86.63**) | 4.2417 / 4.2071 / 4.4173 (**4.2417**) |
| array-methods (100,000) | 0.37259 / 0.3811 / 0.36995 (**0.37259**) | 2.0344 / 2.3373 / 2.0919 (**2.0919**) |
| binary-trees (16) | 1.9239 / 1.7053 / 1.8014 (**1.8014**) | 1.1708 / 1.1189 / 1.1379 (**1.1379**) |
| sort (10,000) | 5.5895 / 5.9211 / 4.1138 (**5.5895**) | 3.048 / 3.2467 / 3.132 (**3.132**) |
| async-function-calls (1,000) | 0.10364 / 0.10227 / 0.11637 (**0.10364**) | 0.0268 / 0.027699 / 0.026489 (**0.0268**) |
| promise-then-chain (1,000) | 0.067248 / 0.063133 / 0.071161 (**0.067248**) | 0.027801 / 0.031468 / 0.030505 (**0.030505**) |

## Loop update follow-up

At `0e1a33cb7` the interpreter allocates the closure used to map exceptions from reflected operators only after finding an overload (#4107). Using the same probe and base as above with updated DLL SHA-256 `3381d0541e01ce2bb22aa316b6839e49e9b27087c7285dea5a329262507b512e`, each ordinary increment or decrement saves 32 bytes. The Fibonacci, generator and sort counts were unchanged.

| Guest | Input | Result | Base bytes | Updated bytes |
| --- | ---: | ---: | ---: | ---: |
| Sum of i & 1 with i = i + 1 | 10,000 | 5,000 | 1,672 | 1,672 |
| Same sum with i++ or ++i | 10,000 | 5,000 | 321,672 | 1,672 |
| Same sum descending with i-- | 10,000 | 5,000 | 321,672 | 1,672 |
| Identity call loop with i++ | 10,000 | 5,000 | 321,672 | 1,672 |
| Count hits every 1,024 iterations | 100,000 | 98 | 3,201,672 | 1,672 |
| First stack length every 1,024 iterations | 100,000 | 1,274 | 3,321,624 | 121,624 |

The last two controls use a constant mask of 1,023. The second adds the length of `new Error("sparse").stack` on each hit. The difference between those two loops stays at 119,952 bytes. The shared allocation came from the loop update, leaving the historical first-read timing question (#3941) open.

### Longer warmup

We compared `623daec84` with `0e1a33cb7` in three more launches per engine, rotating the order with a 1,500 ms warmup and 800 ms sampling target. Set `SHARPTS_BENCH_PARAM` to the input below and `SHARPTS_BENCH_CASE` to the case name except for sort, which used only the input filter. Sort used verified compiled code. The other rows used the interpreter.

| Guest (input) | Base | Updated | Node |
| --- | ---: | ---: | ---: |
| error-first-stack-read-every-1024 (100,000) | 71.825 / 29.697 / 28.16 (**29.697**) | 62.033 / 29.003 / 67.364 (**62.033**) | 0.96931 / 0.90169 / 0.9804 (**0.96931**) |
| sort (10,000) | 2.4854 / 2.8452 / 2.5108 (**2.5108**) | 2.7191 / 2.6867 / 2.78 (**2.7191**) | 3.0915 / 2.9324 / 3.4809 (**3.0915**) |
| numeric-assignment-control (100,000) | 20.85 / 22.375 / 21.002 (**21.002**) | 21.452 / 21.785 / 21.359 (**21.452**) | 0.040509 / 0.040576 / 0.046057 (**0.040576**) |
| generator-range (100,000) | 3.2622 / 3.1976 / 3.0873 (**3.1976**) | 3.2931 / 3.2517 / 3.6488 (**3.2931**) | 0.94512 / 0.81083 / 0.95834 (**0.94512**) |

The first stack read produced two distinct timing ranges on both builds, with more slow launches on the updated build. The generator and assignment controls had similar times across builds. The compiled sort median increased by about 8%, within the range of the base launches. These runs do not establish a throughput gain for these four cases.

## Concurrent generator checks

We ran the generator portion of the [earlier probe](proxy-and-generator-diagnostics.md) against `623daec84` and `0e1a33cb7`, first unchanged and then with `new VariableResolver(interpreter).Resolve(body);` between type checking and interpretation. The second variant supplies the lexical distances used to optimize the sum in the CLI. All 192 processes returned 4,999,950,000 after 100,000 iterations. Each process warmed up with 1,000 items and waited for its group to start. We alternated build order across three rounds. Times are means across concurrent processes in each round, in milliseconds. Bytes are median round means per process from `GC.GetTotalAllocatedBytes(true)`, including the stopwatch and any worker.

### With variable resolution

| Consumer (processes) | Base ms | Updated ms | Base bytes | Updated bytes |
| --- | ---: | ---: | ---: | ---: |
| directLoop (1) | 103.48 / 101.22 / 101.19 | 104.33 / 95.31 / 93.61 | 3,201,712 | 1,712 |
| generatorRange (1) | 36.68 / 35.17 / 37.54 | 35.07 / 35.52 / 37.44 | 2,402,480 | 2,480 |
| manualNext (1) | 376.43 / 391.93 / 373.12 | 388.83 / 389.03 / 414.59 | 105,629,928 | 105,629,928 |
| fallbackRange (1) | 1071.22 / 1065.87 / 1016.79 | 1190.80 / 894.64 / 895.49 | 5,628,736 | 2,428,736 |
| generatorRange (4) | 44.03 / 41.21 / 39.96 | 41.72 / 42.03 / 40.97 | 2,402,480 | 2,480 |
| generatorRange (8) | 49.70 / 49.33 / 48.57 | 46.74 / 47.36 / 46.30 | 2,402,480 | 2,480 |

### Original probe without variable resolution

| Consumer (processes) | Base ms | Updated ms | Base bytes | Updated bytes |
| --- | ---: | ---: | ---: | ---: |
| directLoop (1) | 98.68 / 106.96 / 105.76 | 101.83 / 94.54 / 106.09 | 3,201,712 | 1,712 |
| generatorRange (1) | 105.20 / 101.33 / 117.39 | 99.57 / 94.81 / 100.12 | 39,204,400 | 36,804,400 |
| manualNext (1) | 397.96 / 376.37 / 395.18 | 385.67 / 383.87 / 426.53 | 105,629,928 | 105,629,928 |
| fallbackRange (1) | 1055.36 / 1116.71 / 1144.82 | 883.74 / 1022.65 / 1235.41 | 42,430,416 | 39,230,416 |
| generatorRange (4) | 119.65 / 124.04 / 115.70 | 121.88 / 119.87 / 122.31 | 39,204,400 | 36,804,400 |
| generatorRange (8) | 142.38 / 131.87 / 156.46 | 124.37 / 137.77 / 159.08 | 39,204,400 | 36,804,400 |

The intrinsic iterator saved 24 bytes per yield in both hosts. The explicit `.next()` loop still creates observable result objects. The fallback producer still runs on a worker, with the same 32-byte saving per increment as the direct loop. These checks exercise concurrent generators on this host. They do not simulate an entire test suite running alongside them.

## Other performance trackers

The [historical matrix](binding-matrix-3911.md), [class and retained-spread controls](followup-classes-3911.md), [array studies](followup-arrays-3911.md) and [dispatch measurements](followup-dispatch-3911.md) already show recovery from the reported regressions for numeric class calls and fields (#3899, #3936), scalar and array loops (#3902–#3904, #3937), trees and callbacks (#3908, #3909) and custom iteration (#3934). Retained spread (#3938) still incurs costs for independent mutable records. The original 3.5-second result had already fallen below 100 ms at 100,000 items.

The [earlier allocation checks](guest-allocations-4087.md) cover numeric rest dispatch (#3906, #4027), Promise continuations (#3907) and interpreted queues (#3901). Keep observable Promise jobs in all comparisons. The [44-case replay](interpreter-residual-3998-3999-final.md) recovered the aggregate interpreter and string gaps (#3905, #3998). Individual short-budget cases vary. [Stack construction and access](runtime-allocations-4086.md) remain timing-sensitive (#3941).

The compiled attribution work (#3910) feeds the wider release comparison (#3911). The packaged .NET 11 comparisons (#3947, #3955) depend on the SDK and distribution work in #3948, #3951 and #3952.
