# Positive integer remainder accumulation

Compiled SharpTS took **0.05263 ms** to add 100,000 positive integer remainders, versus **0.09648 ms** for Node and **0.1098 ms** on merged main. Before the fix, a separate three-launch reproduction measured 0.1099 ms on main against 0.09013 ms on Node. [Original issue #4057](https://github.com/nickna/SharpTS/issues/4057) · [Initial reproduction](initial-control.csv)

| Workload | Merged ms | Candidate ms | Node ms | Candidate / Node |
|---|---:|---:|---:|---:|
| Positive integers | 0.1098 | 0.05263 | 0.09648 | 0.545× |
| Positive fractions | 0.1088 | 0.1028 | 0.6318 | 0.163× |
| Negative fractions | 0.111 | 0.1036 | 0.6142 | 0.169× |
| Starting at 2^53 | 0.1095 | 0.1028 | 0.6312 | 0.163× |
| Positive integers, isolated | 0.1124 | 0.05105 | 0.09042 | 0.565× |

The first four rows ran in source order in every fresh process. The last row ran only the positive case, with 1,500 ms each for warmup and sampling. [Four scalar controls](scalar.csv) · [Isolated positive launches](positive-isolated.csv)

## Why the loop sped up

With the positive seed first, V8 compiled the dividend to a signed integer and used integer multiply-high, shifts and subtraction for `% 97`. Introducing a fractional seed triggered a `not a Smi` deoptimization. Merged SharpTS kept the dividend and remainder in floating-point form and converted its integer loop counter to double on each bound check. The prior reciprocal calculation produced the correct quotient for all 100,000 positive inputs, so fallback calls did not account for the gap.

The candidate checks once whether the starting value is a nonnegative integer and the whole fixed progression fits in a signed 32-bit integer. Inside the specialized loop it computes an unsigned integer remainder and converts the result to double for each addition. Other seeds use the floating-point implementation. The general integer counter can also compare directly against a fixed integer bound. In a separate three-pair experiment, replacing only `conv.r8; ldc.r8 100000` with `nop; ldc.i8 100000` in the merged guest's loop condition reduced the median from 0.1096 to 0.1014 ms. [Counter comparison measurements](bound-only.csv) · [Compiler changes](https://github.com/nickna/SharpTS/commit/4a2ea88d7132288c1b50834e5b8d7e84ccc797f2)

## Worker CPU and allocation

| Workload | Merged ms | Candidate ms | Node ms | Candidate / Node |
|---|---:|---:|---:|---:|
| CPU, 200,000 items direct | 39.05 | 36.09 | 78.78 | 0.458× |
| CPU, eight workers, isolated | 5.388 | 5.256 | 12.58 | 0.418× |
| Allocation, 20,000 records direct | 0.1372 | 0.1483 | 0.5546 | 0.267× |
| Allocation, 20,000 records, 1 worker | 0.2093 | 0.2162 | 0.3871 | 0.559× |
| Allocation, 20,000 records, 2 workers | 0.09619 | 0.08583 | 0.1791 | 0.479× |
| Allocation, 20,000 records, 4 workers | 0.08341 | 0.0796 | 0.1456 | 0.547× |

The candidate beat Node on all 6 stock CPU medians and all 22 allocation medians. Allocation included 1, 2 and 4 serial or worker partitions with 8,192, 8,193 and 20,000 records per partition. The isolated eight-worker CPU run used the same 1,500 ms budgets as the isolated scalar control. [All 28 stock cases](stock.csv) · [Isolated eight-worker CPU](eight-workers.csv)

Four-worker CPU took 9.666 ms on the candidate and 9.151 ms on merged main in the stock run. The isolated long-warm repeat measured 9.827 and 10.15 ms, respectively, versus 20.04 ms on Node. The three isolated candidate process means were 9.827, 9.611 and 20.09 ms. [Isolated four-worker CPU](four-workers.csv)

Allocation timings varied between runs despite identical emitted allocation methods. The candidate took longer than merged main on 18 of 22 stock medians. After reversing the order of the two compiled engines within each round and repeating the complete allocation suite, it took longer on 14 of 22. The largest stock increase came from one worker processing a partition of 20,000 records. That case took 0.2319 vs 0.1971 ms in the stock sequence, 0.2171 vs 0.1922 ms in the reverse sequence and 0.2625 vs 0.257 ms in a separate 1,500 ms warmup and sampling run. Node took 0.8867 ms in the isolated run. The three isolated candidate process means ranged from 0.216 to 0.503 ms, and merged main ranged from 0.227 to 1.755 ms. [Reversed allocation suite](allocation-reverse.csv) · [Isolated allocation repeat](allocation-isolated.csv)

## Reproduction

Build Release CLIs for merged revision `1a75351c42290d635b6da2d86755738d635feae8` and candidate `9e86f13496614f5af9a7092a9d698f8b50260a12`. This run used Windows on a Core i7-14700T, .NET SDK 10.0.405, .NET runtime 10.0.16 and Node v22.23.2. Both compilers used the same stock benchmark source tree (`31c4c1c52232ed5f69bdb4243067a7b7fbae4d74`) and unchanged scalar input (`0c68ea9158a76ad790c3fe9b33187a0423d6efe3`).

The two frozen CLIs had SHA-256 hashes `877d79356f3e9373fe10376d409d0addc5135306e0e73ea7d704d29abd7fe4f5` and `a2b1b8f77fcf2c2ce9db750eecc172e43471d18ced4eb49978d18f2df51d5b64`, respectively. Normalized method-by-method IL comparison found changes only in the scalar `total` function and three emitted copies of the CPU checksum kernel across six assemblies. All 4,837 methods in the three allocation assemblies matched.

Follow the earlier report's PowerShell setup through the end of the `Measure-Rounds` function, selecting the two revisions above. It separately compiles and IL-verifies the same TypeScript sources for both CLIs. In a fresh shell leave `SHARPTS_BENCH_*` and `DOTNET_EnableHWIntrinsic` unset. The ordinary scalar suite uses its original case order, then the filtered checks run in fresh processes with longer budgets. The three engines rotate in each round. The tables report the median of three process means. [Compilation and round-robin setup](../worker-cpu-4053/README.md#verification-and-reproduction) · [Scalar input](../worker-cpu-4053/remainder-control.ts)

```powershell
Measure-Rounds @('remainder')
Measure-Rounds $families
try {
    $env:SHARPTS_BENCH_WARMUP_MS = '1500'
    $env:SHARPTS_BENCH_SAMPLE_MS = '1500'
    $env:SHARPTS_BENCH_CASE = 'remainder-positive'
    $env:SHARPTS_BENCH_PARAM = '100000'
    Measure-Rounds @('remainder')
    $env:SHARPTS_BENCH_CASE = 'worker-cpu-fixed-work'
    foreach ($count in '8','4') {
        $env:SHARPTS_BENCH_PARAM = $count
        Measure-Rounds @('worker-scaling')
    }
    $env:SHARPTS_BENCH_CASE = 'allocation-partitions-workers-1'
    $env:SHARPTS_BENCH_PARAM = '20000'
    Measure-Rounds @('worker-allocation-boundaries')
} finally {
    $env:SHARPTS_BENCH_CASE = $null
    $env:SHARPTS_BENCH_PARAM = $null
    $env:SHARPTS_BENCH_WARMUP_MS = $null
    $env:SHARPTS_BENCH_SAMPLE_MS = $null
}
Measure-Rounds @('worker-allocation-scaling','worker-allocation-boundaries') @('candidate','merged')
```

The ordinary harness warms for 100 ms and samples for at least 300 ms and eight observations. It runs each expected value check before and after measurement. An independent double-precision `fmod` loop reproduced all four scalar checksums, including 4,800,041 for positive integers. A separate audit invoked all 28 stock callbacks once per engine. An integer recurrence gave 114,663,196 for each CPU configuration, and a closed-form calculation verified all 22 allocation sums, including 12,800,712,000 for four partitions of 20,000 records. [Independent checksums](checksums.csv)
