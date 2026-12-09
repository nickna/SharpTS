# Compiled worker CPU and allocation benchmarks

The fix for [#4032](https://github.com/nickna/SharpTS/issues/4032) reduced one-worker CPU time from **736.34 ms to 77.21 ms**, alongside Node at **78.13 ms**. In the control that varied only the source of the bounds, the worker took 76.27 ms with message fields and 76.54 ms with numeric literals.

Four workers allocating 20,000 records each improved from **123.47 ms to 51.70 ms**, still **68.1× Node’s 0.760 ms**. Even literal bounds took 11.0× Node’s time in the one-worker allocation control. With message bounds the compiler still constructs a dictionary for each record and boxes its two numeric fields. These results narrow the remaining work in [#4033](https://github.com/nickna/SharpTS/issues/4033).

## Revisions and measurement

Windows x64, Intel Core i7-14700T, .NET SDK 10.0.404 and pinned Node v22.23.2. Main was `5bbfe7413`. Its frozen Release CLI embeds the merge-parent revision `520255140`, which has identical source, benchmark and build inputs. The candidate code was `91d951b0a`. The SHA-256 hashes of the compiler binaries were `ecedaceb28ef85dd75a3efb976503662d6b7a00ecf05099ef962cb68a5d97203` and `5a619d1a3e1cca42534fa780c9808b177de4d59283af4601ff37547f9d798d94`, respectively. Node’s SHA-256 was `0d0f5e39f9f3d9587bc19f73eab3c2c9c4903fd02d6dbf9c853dd81b3d95fad4`.

The stock run used the same three unmodified TypeScript drivers, imports and v3 harness for all three engines. Each runtime/case had three fresh process launches. Runtime order rotated main/candidate/Node, candidate/Node/main, Node/main/candidate. Round two reversed family order. Processes ran one at a time. All guest compilation, worker creation/readiness, warmup (100 ms), batch calibration and shutdown were outside sampling (300 ms target). Pooled cases include dispatch, computation and the result round trip. Each SharpTS guest requiring workers was checked against the SHA-256 of its own runtime closure.

## Stock results

Values are medians of three launch means in milliseconds per invocation. Candidate/main uses the median of the three within-round ratios. Candidate/Node divides the reported medians. The fixed allocation case splits 20,000 records in total. In the boundary cases, the parameter is the record count per partition and the case suffix gives the partition count.

| Workload | Input | Main ms | Candidate ms | Node ms | Candidate/main, paired | Candidate/Node |
|---|---:|---:|---:|---:|---:|---:|
| worker-cpu-direct | 200000 | 78.707 | 79.873 | 83.238 | 1.015× | 0.960× |
| worker-cpu-fixed-work | 1 | 736.34 | 77.206 | 78.125 | 0.105× | 0.988× |
| worker-cpu-fixed-work | 2 | 401.91 | 38.538 | 37.978 | 0.095× | 1.015× |
| worker-cpu-fixed-work | 4 | 238.4 | 21.686 | 20.958 | 0.089× | 1.035× |
| worker-cpu-fixed-work | 8 | 173.1 | 14.096 | 18.924 | 0.082× | 0.745× |
| worker-cpu-fixed-work | 16 | 173.29 | 8.7618 | 12.806 | 0.049× | 0.684× |
| allocation-partitions-serial-1 | 8192 | 0.59284 | 0.59108 | 0.17913 | 1.002× | 3.300× |
| allocation-partitions-workers-1 | 8192 | 5.578 | 2.944 | 0.17416 | 0.503× | 16.903× |
| allocation-partitions-serial-1 | 8193 | 0.42486 | 0.4902 | 0.16484 | 1.154× | 2.974× |
| allocation-partitions-workers-1 | 8193 | 11.459 | 2.6176 | 0.1568 | 0.199× | 16.693× |
| allocation-partitions-serial-1 | 20000 | 3.5963 | 3.6226 | 0.61164 | 1.003× | 5.923× |
| allocation-partitions-workers-1 | 20000 | 32.724 | 14.023 | 0.41949 | 0.446× | 33.429× |
| allocation-partitions-serial-2 | 8192 | 0.85663 | 0.83823 | 0.3353 | 0.979× | 2.500× |
| allocation-partitions-workers-2 | 8192 | 8.9129 | 3.5173 | 0.20859 | 0.412× | 16.862× |
| allocation-partitions-serial-2 | 8193 | 0.83285 | 0.81772 | 0.35184 | 0.982× | 2.324× |
| allocation-partitions-workers-2 | 8193 | 20.523 | 3.7534 | 0.18685 | 0.186× | 20.088× |
| allocation-partitions-serial-2 | 20000 | 7.615 | 7.727 | 1.1919 | 1.015× | 6.483× |
| allocation-partitions-workers-2 | 20000 | 57.392 | 25.759 | 0.55598 | 0.470× | 46.330× |
| allocation-partitions-serial-4 | 8192 | 1.7236 | 1.7841 | 0.69869 | 1.050× | 2.554× |
| allocation-partitions-workers-4 | 8192 | 39.33 | 7.1856 | 0.23397 | 0.178× | 30.711× |
| allocation-partitions-serial-4 | 8193 | 1.6729 | 1.582 | 0.65274 | 0.932× | 2.424× |
| allocation-partitions-workers-4 | 8193 | 41.583 | 7.9696 | 0.23736 | 0.192× | 33.576× |
| allocation-partitions-serial-4 | 20000 | 15.674 | 15.852 | 2.2728 | 1.035× | 6.975× |
| allocation-partitions-workers-4 | 20000 | 123.47 | 51.699 | 0.75961 | 0.402× | 68.060× |
| worker-allocation-direct | 20000 | 3.1628 | 3.1074 | 0.61655 | 0.982× | 5.040× |
| worker-allocation-fixed-work | 1 | 32.149 | 14.066 | 0.42729 | 0.438× | 32.918× |
| worker-allocation-fixed-work | 2 | 26.317 | 5.0933 | 0.21229 | 0.197× | 23.992× |
| worker-allocation-fixed-work | 4 | 9.8846 | 4.1623 | 0.14505 | 0.433× | 28.695× |

## Input controls

These eight separately compiled graphs reused the exact stock CPU and allocation kernels. The literal controls call the kernel with constants. The direct message control reads fields from a predecoded JSON object. Both one-worker controls send the identical request to the same stock one-worker pool. Only the source of the bounds inside its handler changes. The CPU checksum was 114,663,196 and the allocation checksum was 800,178,000. All 72 processes returned the expected value. At process exit the compiled-worker counter reported one execution in all 24 SharpTS one-worker runs and zero in all 24 direct runs.

| Workload | Main means, ms | Candidate means, ms | Node means, ms | Candidate/main, paired | Candidate/Node |
|---|---|---|---|---:|---:|
| cpu-direct-literal | 78.799 / 80.272 / 79.193 | 78.179 / 87.67 / 79.691 | 76.625 / 84.091 / 77.395 | 1.006× | 1.030× |
| cpu-direct-message | 584.41 / 701.63 / 594.41 | 79.165 / 82.126 / 78.49 | 78.668 / 77.471 / 76.897 | 0.132× | 1.022× |
| cpu-worker-literal | 78.383 / 79.878 / 76.565 | 76.145 / 76.536 / 78.568 | 78.239 / 84.209 / 93.234 | 0.971× | 0.909× |
| cpu-worker-message | 703.89 / 691.58 / 738.59 | 81.441 / 75.024 / 76.27 | 78.009 / 79.378 / 77.997 | 0.108× | 0.978× |
| allocation-direct-literal | 3.6029 / 3.7975 / 3.4203 | 3.2854 / 3.6803 / 3.5531 | 0.56259 / 0.67208 / 0.55643 | 0.969× | 6.316× |
| allocation-direct-message | 47.69 / 39.608 / 39.056 | 17.787 / 25.684 / 24.498 | 0.58157 / 0.59113 / 0.58845 | 0.627× | 41.631× |
| allocation-worker-literal | 5.799 / 5.0732 / 4.9847 | 5.0981 / 5.0662 / 5.4244 | 0.42745 / 0.46721 / 0.46526 | 0.999× | 10.958× |
| allocation-worker-message | 38.339 / 34.553 / 34.968 | 12.833 / 13.866 / 14.467 | 0.4402 / 0.60135 / 0.42154 | 0.401× | 31.499× |

All 84 stock engine/case results also passed a separate untimed checksum audit. It evaluated each callback once against an independent integer checksum. A worker count of 1, 2, 4, 8 or 16 had to return the same CPU checksum as the direct job. The allocation oracle sums the expected contribution across each record range.

<details>
<summary>Stock launch means in round order (ms)</summary>

| Workload | Input | Main | Candidate | Node |
|---|---:|---|---|---|
| worker-cpu-direct | 200000 | 78.492 / 78.707 / 89.961 | 94.674 / 79.873 / 79.838 | 83.238 / 86.99 / 76.193 |
| worker-cpu-fixed-work | 1 | 736.34 / 668.23 / 767.31 | 77.217 / 75.416 / 77.206 | 86.975 / 75.064 / 78.125 |
| worker-cpu-fixed-work | 2 | 390.8 / 401.91 / 446.65 | 38.538 / 38.367 / 39.658 | 38.939 / 37.978 / 37.871 |
| worker-cpu-fixed-work | 4 | 243.33 / 228.44 / 238.4 | 21.686 / 19.933 / 22.044 | 20.958 / 19.61 / 26.618 |
| worker-cpu-fixed-work | 8 | 186.38 / 170.87 / 173.1 | 16.127 / 14.096 / 13.856 | 20.18 / 12.389 / 18.924 |
| worker-cpu-fixed-work | 16 | 180.44 / 172.32 / 173.29 | 8.8721 / 8.7618 / 8.5381 | 13.185 / 11.026 / 12.806 |
| allocation-partitions-serial-1 | 8192 | 0.65653 / 0.55615 / 0.59284 | 0.59108 / 0.57326 / 0.5938 | 0.18585 / 0.17456 / 0.17913 |
| allocation-partitions-workers-1 | 8192 | 5.2989 / 5.578 / 5.8545 | 3.3005 / 2.7531 / 2.944 | 0.18892 / 0.15709 / 0.17416 |
| allocation-partitions-serial-1 | 8193 | 0.75684 / 0.41525 / 0.42486 | 0.42068 / 0.49269 / 0.4902 | 0.14738 / 0.16484 / 0.17844 |
| allocation-partitions-workers-1 | 8193 | 18.958 / 11.459 / 10.75 | 2.619 / 2.2852 / 2.6176 | 0.14233 / 0.16801 / 0.1568 |
| allocation-partitions-serial-1 | 20000 | 3.8919 / 3.5331 / 3.5963 | 3.6226 / 3.9551 / 3.6072 | 0.64729 / 0.61164 / 0.58856 |
| allocation-partitions-workers-1 | 20000 | 31.42 / 32.724 / 34.487 | 14.023 / 13.571 / 15.59 | 0.38415 / 0.41949 / 0.44418 |
| allocation-partitions-serial-2 | 8192 | 0.92416 / 0.85663 / 0.83696 | 0.79276 / 0.83823 / 0.9988 | 0.29858 / 0.3558 / 0.3353 |
| allocation-partitions-workers-2 | 8192 | 8.9129 / 8.4006 / 9.1273 | 3.5173 / 3.4585 / 4.0947 | 0.20859 / 0.22314 / 0.20031 |
| allocation-partitions-serial-2 | 8193 | 0.83285 / 0.81392 / 0.84555 | 0.81772 / 0.7568 / 0.87805 | 0.32357 / 0.37758 / 0.35184 |
| allocation-partitions-workers-2 | 8193 | 20.523 / 20.116 / 21.595 | 3.5858 / 3.7534 / 4.0238 | 0.18685 / 0.19107 / 0.184 |
| allocation-partitions-serial-2 | 20000 | 7.615 / 7.589 / 8.3403 | 7.727 / 8.335 / 7.5798 | 1.1919 / 1.1089 / 1.2121 |
| allocation-partitions-workers-2 | 20000 | 59.726 / 57.392 / 51.365 | 28.062 / 25.586 / 25.759 | 0.44272 / 0.6242 / 0.55598 |
| allocation-partitions-serial-4 | 8192 | 1.8626 / 1.7236 / 1.6997 | 1.982 / 1.5639 / 1.7841 | 0.63947 / 0.72462 / 0.69869 |
| allocation-partitions-workers-4 | 8192 | 43.055 / 39.33 / 30.981 | 7.1856 / 6.9929 / 7.7113 | 0.26421 / 0.23397 / 0.22911 |
| allocation-partitions-serial-4 | 8193 | 2.2476 / 1.6546 / 1.6729 | 1.582 / 1.5427 / 2.0739 | 0.65274 / 0.63314 / 0.72394 |
| allocation-partitions-workers-4 | 8193 | 45.109 / 39.361 / 41.583 | 6.7851 / 8.1575 / 7.9696 | 0.24011 / 0.21911 / 0.23736 |
| allocation-partitions-serial-4 | 20000 | 18.091 / 15.317 / 15.674 | 14.533 / 15.852 / 16.858 | 2.2728 / 2.1635 / 2.3139 |
| allocation-partitions-workers-4 | 20000 | 132.78 / 123.47 / 120.99 | 53.414 / 46.201 / 51.699 | 0.81417 / 0.69501 / 0.75961 |
| worker-allocation-direct | 20000 | 3.1599 / 3.1984 / 3.1628 | 3.1109 / 3.0649 / 3.1074 | 0.61655 / 0.56518 / 0.62251 |
| worker-allocation-fixed-work | 1 | 33.653 / 30.946 / 32.149 | 14.18 / 13.953 / 14.066 | 0.42729 / 0.48707 / 0.42592 |
| worker-allocation-fixed-work | 2 | 25.132 / 26.317 / 29.704 | 4.9476 / 5.0933 / 6.4408 | 0.27165 / 0.17956 / 0.21229 |
| worker-allocation-fixed-work | 4 | 9.6196 / 9.8846 / 10.228 | 4.1623 / 3.9569 / 4.6625 | 0.15248 / 0.14505 / 0.13361 |

</details>

## Code generation

Mono.Cecil inspection of the final emitted direct controls found the main message-bound CPU kernel had an object signature, 500 IL bytes and six boxing instructions. The candidate emits the two `isinst System.Double` guards in its public entry, followed by unboxing and a call to a 223-byte `double(double,double)` companion with no boxing instructions. The original literal-bound kernel also had 223 IL bytes and no boxing. Other arguments retain the original guest body in the public entry.

The candidate allocation companion has 1,590 IL bytes and six boxing instructions. It creates the per-record `Dictionary<string,object>` at IL_00bf and boxes both numeric fields on stores to `index` and `next` at IL_00cb and IL_00e6. The literal control has four boxing instructions across 1,540 IL bytes and builds a `$CompactObjectRecord3(double,double,string,object)` at IL_0144. The two additional sites are inside the construction loop.

The following code sizes come from a separate JIT-disassembly launch per control. Compiler arguments were primitive Numbers in each run. Generic entry bodies may also be compiled to perform their argument guards. For candidate message cases the table selects the guarded numeric companion when it has a separate listing. Other cells select the ordinary guest kernel. Reflection invocation stubs are excluded.

| Kernel | Location | Input | Main optimized body | Candidate optimized body |
|---|---|---|---|---|
| cpu | direct | literal | 370 B, Tier1-OSR | 370 B, Tier1-OSR |
| cpu | direct | message | 2,130 B, Tier1-OSR | 370 B, Tier1-OSR (guarded) |
| cpu | worker | literal | 336 B, FullOpts | 336 B, FullOpts |
| cpu | worker | message | 619 B, FullOpts | 336 B, FullOpts (guarded) |
| allocation | direct | literal | 6,369 B, Tier1-OSR | 6,369 B, Tier1-OSR |
| allocation | direct | message | 12,011 B, Tier1-OSR | 11,024 B, Tier1-OSR (guarded) |
| allocation | worker | literal | 3,605 B, FullOpts | 3,605 B, FullOpts |
| allocation | worker | message | 3,590 B, FullOpts | 3,723 B, FullOpts (guarded) |

## Serial 8,193-record recheck

In the full driver the single-partition 8,193-record serial control gave a 1.154× candidate/main paired median, with individual ratios of 0.55583 / 1.1865 / 1.1538. A separate five-pair replay selected only this stock case using a 1,500 ms warmup and an 800 ms sampling target. Each process still checked the guest checksum. The emitted direct allocation kernel on both builds has the same 1,540-byte IL instruction listing.

| Pair | First engine | Main ms | Candidate ms | Candidate/main |
|---:|---|---:|---:|---:|
| 1 | base | 0.6573 | 0.71776 | 1.092× |
| 2 | candidate | 0.50519 | 0.5186 | 1.027× |
| 3 | base | 1.4791 | 0.52462 | 0.355× |
| 4 | candidate | 0.49007 | 0.52707 | 1.076× |
| 5 | base | 0.50712 | 0.51026 | 1.006× |

The paired median was 1.027×, a signed median difference of +0.0134 ms. The candidate took longer in 4 of five pairs.

## Process-wide allocation

A separate run with the default workstation GC used a persistent pool and exactly 20 checksum-validated, warmed jobs per condition. Values include all process threads during the marked phase. There was one observation per condition on each engine. Startup, worker compilation, warmup and whole-process peak memory are outside the reported bytes per job. Collection counts cover all 20 jobs. [Diagnostic and reproduction commands](https://github.com/nickna/SharpTS/blob/5bbfe74134c6c64ae1885ceb9d8d708ac717aee6/benchmarks/cross-runtime/diagnostics/allocation-gc/README.md).

| Workers | Main B/job | Candidate B/job | Change | Main GC (0/1/2) | Candidate GC (0/1/2) |
|---:|---:|---:|---:|---|---|
| 0 | 4,320,372 | 4,320,372 | +0.0% | 5 / 5 / 2 | 4 / 4 / 2 |
| 1 | 18,611,504 | 10,886,276 | -41.5% | 30 / 30 / 10 | 17 / 17 / 6 |
| 2 | 18,615,528 | 10,888,892 | -41.5% | 30 / 30 / 10 | 13 / 12 / 0 |
| 4 | 18,620,846 | 10,895,404 | -41.5% | 22 / 20 / 0 | 13 / 12 / 0 |

## Reproduce the stock workloads

```powershell
./benchmarks/cross-runtime/run-benchmarks.ps1 -Workloads worker-scaling,worker-allocation-boundaries,worker-allocation-scaling -Runtimes compiled,node -Launches 3
```
