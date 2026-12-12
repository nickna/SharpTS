# Bounded arithmetic

At 100,000 iterations, compiled SharpTS took 0.019537 ms for `result = (result + i) % 65536`, down from 0.46087 ms on merged main. Node took 0.059079 ms. All three engines returned 11,952. [Issue #4066](https://github.com/nickna/SharpTS/issues/4066) · [Benchmark source](../../../benchmarks/cross-runtime/scripts/arithmetic-loop.ts)

## Running sum

The stock driver calls the same function with 1,000, 10,000 and 100,000 iterations in that order. The isolated runs launch a separate process for each size and use 1,500 ms each for warmup and sampling. Cells report the median of three process means. Lower times are faster. [Stock scalar launches](scalar.csv) · [Isolated launches](bounded-isolated.csv)

| Workload | Merged ms | Candidate ms | Node ms | Candidate / merged | Candidate / Node |
|---|---:|---:|---:|---:|---:|
| Stock, 1,000 | 0.0046753 | 0.000311 | 0.0003872 | 0.067× | 0.803× |
| Stock, 10,000 | 0.04566 | 0.0020246 | 0.0058773 | 0.044× | 0.344× |
| Stock, 100,000 | 0.46087 | 0.019537 | 0.059079 | 0.042× | 0.331× |
| Isolated, 1,000 | 0.0045918 | 0.0002563 | 0.0003912 | 0.056× | 0.655× |
| Isolated, 10,000 | 0.046117 | 0.0020199 | 0.004052 | 0.044× | 0.498× |
| Isolated, 100,000 | 0.45867 | 0.019579 | 0.05838 | 0.043× | 0.335× |

The candidate finished ahead of both merged and Node in all nine matched comparisons at each budget. Against merged, it was 15.0–23.6 times faster with the stock budget and 17.9–23.4 times faster in isolation. At 10,000 iterations Node's median changed from 0.005877 ms in the stock driver to 0.004052 ms in isolation, so the relative advantage depends on the run configuration.

## Generated code

The merged x64 JIT listing computes a floating-point addition and remainder at each iteration. It multiplies by the reciprocal, truncates the quotient, computes the residual with fused multiply-add, checks its range and restores the sign. The slow floating-point remainder helper is present, but each of these inputs stays in the exact reciprocal path. V8's optimized code uses integer addition with an overflow guard and extracts the low 16 bits for positive dividends. Both runtimes check for cancellation or interrupts in the loop.

For this private running sum, SharpTS proves that the intermediate additions are exact and that the unreduced total fits in a signed 64-bit integer. The candidate checks the seed and bound, adds integers inside the loop and takes the remainder once at exit. When a guard fails it executes the original JavaScript arithmetic. It keeps the cancellation check on every iteration. [Reduction implementation](../../../src/SharpTS/Compilation/ILEmitter.RemainderReduction.cs)

The compiler applies `AggressiveOptimization` to the containing method when it emits this reduction. On the stock guest, this was the only method whose implementation flags changed. With default .NET settings the JIT immediately produced a single 325-byte optimized body with integer add, increment, bound and cancellation checks in the loop, followed by a low-16-bit mask on exit. With tiering disabled it produced a 328-byte body with the same operations. The flag applies to the entire method, including its fallback. The method gives up dynamic profile-guided optimization and optimizations based on initialized classes. It can also use more memory. [Microsoft's .NET 10 description](https://learn.microsoft.com/en-us/dotnet/api/system.runtime.compilerservices.methodimploptions?view=net-10.0#fields)

## Other workloads

The candidate beat Node on all 28 worker medians. Across six fixed-work CPU configurations the candidate/merged time ratio ranged from 0.998–1.005× and candidate/Node from 0.325–0.467×. Across 22 allocation configurations those ratios ranged from 0.988–1.145× and 0.152–0.568×, respectively. [All worker launches](stock.csv)

| Workload | Merged ms | Candidate ms | Node ms | Candidate / merged | Candidate / Node |
|---|---:|---:|---:|---:|---:|
| CPU direct, 200,000 items | 34.063 | 34.145 | 75.041 | 1.002× | 0.455× |
| CPU, eight workers | 5.6978 | 5.7101 | 12.328 | 1.002× | 0.463× |
| Allocation direct, 20,000 records | 0.079793 | 0.079881 | 0.51537 | 1.001× | 0.155× |
| Allocation, 1 worker | 0.11967 | 0.12075 | 0.38083 | 1.009× | 0.317× |
| Allocation, 2 workers | 0.072852 | 0.080208 | 0.19783 | 1.101× | 0.405× |
| Allocation, 4 workers | 0.065588 | 0.075126 | 0.13219 | 1.145× | 0.568× |

Each fixed-work allocation row processes 20,000 records in total. The other 18 allocation cases process 8,192, 8,193 or 20,000 records per partition on one, two or four partitions, both serially and on workers.

The fixed-work stock medians rose 10.1% at two workers and 14.5% at four. Each repeat ran just that worker count with a 1,500 ms warmup and 1,500 ms sampling budget. At two workers the candidate finished ahead of merged in all three repeats. At four workers its per-round time ratios against merged were 0.968, 1.033 and 0.999. The larger stock differences did not recur. [Isolated allocation launches](allocation-isolated.csv)

| Fixed total of 20,000 records | Isolated merged ms | Isolated candidate ms | Isolated Node ms | Candidate / merged |
|---|---:|---:|---:|---:|
| Two workers | 0.067172 | 0.066359 | 0.17258 | 0.988× |
| Four workers | 0.062103 | 0.063251 | 0.12412 | 1.018× |

The generated IL and method implementation flags matched for all 7,800 methods compared across the CPU host (1,702), fixed allocation host (1,762), partitioned allocation host (1,753), standalone CPU worker (1,261) and standalone allocation worker (1,322). Mono.Cecil matched methods by full signature and compared opcodes, resolved operands, branch targets, locals, exception regions and implementation flags. This comparison covers emitted methods. Native JIT decisions, scheduling and process timings can still vary.

| Workload | Merged ms | Candidate ms | Node ms | Candidate / merged | Candidate / Node |
|---|---:|---:|---:|---:|---:|
| Remainder, positive integer | 0.052292 | 0.052507 | 0.090041 | 1.004× | 0.583× |
| Remainder, positive fraction | 0.10438 | 0.10292 | 0.58838 | 0.986× | 0.175× |
| Remainder, negative fraction | 0.10508 | 0.10377 | 0.60841 | 0.988× | 0.171× |
| Remainder, starts at 2^53 | 0.10375 | 0.10384 | 0.60119 | 1.001× | 0.173× |
| Prime sieve, 1,000 | 0.0024068 | 0.0023847 | 0.0029947 | 0.991× | 0.796× |
| Prime sieve, 10,000 | 0.019535 | 0.019717 | 0.035962 | 1.009× | 0.548× |
| Prime sieve, 100,000 | 0.23424 | 0.23483 | 0.86061 | 1.003× | 0.273× |

## Reproduction

The Windows x64 host used an Intel Core i7-14700T, .NET SDK 10.0.405, runtime 10.0.16 and Node v22.23.2. Build the Release compilers at merged revision `171936814b5292780584aa3f595b7f6de0d315f2` and candidate `e93eb551023d2dca97161559f8f130e83ad05a39`. Both used the same stock benchmark tree `31c4c1c52232ed5f69bdb4243067a7b7fbae4d74` and the same four-case remainder control. All six drivers and both standalone worker entries passed IL verification.

From the report checkout, pass the two built CLI assemblies to the [reproduction script](reproduce.ps1). It prints the Node version and the temporary directory containing the compiled guests. The CSVs retain the process order, batch size, sample count, mean, minimum and standard deviation. The default command runs both stock suites and both sets of isolated repeats, using the same family order and runtime rotation as the published results.

```powershell
$merged = Read-Host 'Full path to the built merged SharpTS.dll'
$candidate = Read-Host 'Full path to the built candidate SharpTS.dll'
./docs/performance/bounded-arithmetic-4066/reproduce.ps1 -MergedCli $merged -CandidateCli $candidate
```

Use `-Group scalar` or `-Group stock` for the complete scalar or worker suite. Use `-Group bounded` or `-Group allocation` for the long-budget repeats. Stock runs use 100 ms warmup and 300 ms sampling with an eight-sample minimum. Each runtime uses a fresh process per family and round, and the second round reverses family order. Compilation, creation of worker pools, validation and teardown occur outside the measured calls.

For disassembly in a separate shell, set `DOTNET_JitDisasm=*boundedArithmetic*` and `DOTNET_JitStdOutFile` to an output path before running the corresponding guest. The candidate listing was captured at 1,000 iterations with zero warmup and a 1 ms sample budget. Repeat with tiered compilation disabled to compare optimized bodies. For V8, run `node --trace-opt --trace-deopt --print-opt-code --print-opt-code-filter=boundedArithmetic --experimental-strip-types --no-warnings benchmarks/cross-runtime/scripts/arithmetic-loop.ts`. These diagnostic runs are separate from the timing data.

Outside timing, all 38 callbacks were independently invoked on each of the three engines. The bounded reference uses integer `(n*(n-1)//2) % 65536`, returning 40,748, 56,568 and 11,952. The remaining checks use an integer CPU recurrence, closed-form allocation totals, floating-point remainder accumulation and independent trial-division prime counts. [All 114 observations](checksums.csv) · [Checksum reproduction](../integer-counter-4063/README.md#reproduction)
