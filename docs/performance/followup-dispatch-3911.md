# Dispatch and allocation measurements

The compiled accessor workload ran six alternating pairs at each size, using the same absolute object-keys.ts path. The only compiler change in the pair moves the dictionary case above the proxy type check, after the guest own-property protocol. In interpreter string-indexof, the first build includes segmented strings and the second also recognizes the primitive adapter returned by live string-method lookup. That comparison used three pairs. Each SharpTS launch had an adjacent Node run, with v3's default 100/300 ms budgets.

| Case | Before, ms | After, ms | Node paired with before, ms | Node paired with after, ms | Paired ratio | Node-adjusted |
|---|---|---|---|---|---:|---:|
| object-keys-accessor(10000) | 3.9287, 3.341, 3.1274, 3.0015, 3.5797, 3.9787 (**3.4604**) | 3.0938, 2.9711, 3.3721, 3.0958, 3.0973, 3.3036 (**3.0965**) | 0.76291, 0.68947, 0.70111, 0.70286, 0.66184, 0.65381 (**0.69529**) | 0.72621, 0.71079, 0.69657, 0.67549, 0.72664, 0.72245 (**0.71662**) | 0.877 | 0.845 |
| object-keys-accessor(100000) | 26.611, 7.5842, 7.3797, 6.4408, 7.3987, 26.797 (**7.4915**) | 6.6067, 6.7491, 6.8898, 6.9533, 7.1251, 6.8731 (**6.8814**) | 7.7325, 6.6876, 7.0847, 7.0809, 6.5212, 6.3833 (**6.8842**) | 6.8243, 7.5167, 6.8345, 6.4005, 6.7973, 7.2997 (**6.8294**) | 0.912 | 0.858 |
| string-indexof(100000) | 114.85, 104.67, 98.086 (**104.67**) | 91.393, 111.7, 87.14 (**91.393**) | 1.6303, 1.6115, 1.6258 (**1.6258**) | 1.6601, 1.6788, 1.652 (**1.6601**) | 0.888 | 0.874 |

For the key experiment, the after build was faster in four of six pairs at 10,000 and five of six at 100,000. Two pre-reorder launches at 100,000 took over 26 ms. The filtered absolute times differ from the full-family runs. The paired ratios above compare within the same launch configuration.

## Interpreter string allocation

Each run measured a build-only loop appending two characters per iteration and a separate scan of a prebuilt string. The columns give median allocated bytes per invocation across three rotating runs with tiered compilation disabled. The scan sums character codes. The build returns the final length. The release DLL was copied into the profile host and checked by SHA-256.

| Probe | Iterations | Checksum | Parent B/op | Segmented strings B/op | Final B/op |
|---|---:|---:|---:|---:|---:|
| build | 1,000 | 2,000 | 2,494,888 | 99,760 | 99,760 |
| build | 5,000 | 10,000 | 52,462,888 | 483,760 | 483,760 |
| build | 10,000 | 20,000 | 204,922,888 | 963,760 | 963,760 |
| build | 20,000 | 40,000 | 809,842,888 | 1,923,760 | 1,923,760 |
| scan | 1,000 | 195,000 | 1,042,944 | 994,920 | 114,920 |
| scan | 5,000 | 975,000 | 5,202,944 | 4,962,920 | 562,920 |
| scan | 10,000 | 1,950,000 | 10,402,944 | 9,922,920 | 1,122,920 |
| scan | 20,000 | 3,900,000 | 20,802,944 | 19,842,920 | 2,242,920 |

## Compiled iterator allocation and generated code

The probe initializes each saved assembly, warms the workload five times and invokes it five more times through a typed delegate. It checks the arithmetic sum and records current-thread allocated bytes. IL length includes the once-per-loop setup.

| Case | Input | Checksum | Parent B/op | Final B/op | Parent IL bytes | Final IL bytes |
|---|---:|---:|---:|---:|---:|---:|
| mutatedCustomIterator | 10,000 | 49,995,000 | 819,798 | 819,798 | 1177 | 1177 |
| mutatedCustomIterator | 100,000 | 4,999,950,000 | 8,020,158 | 8,020,158 | 1177 | 1177 |
| stableCustomIterator | 10,000 | 49,995,000 | 19,641 | 19,641 | 566 | 566 |
| stableCustomIterator | 100,000 | 4,999,950,000 | 19,216 | 19,216 | 566 | 566 |

The optimized parent loop calls the generated iterator step method. The final JIT inlines that call in Tier1-OSR. Both builds call the step in instrumented Tier0. For the call-site comparison set `DOTNET_JitDisasm=*stableCustomIterator*` and `DOTNET_JitStdOutFile` to a fresh path before launching each compiled custom-iterator.dll. Inspect the optimized Tier1-OSR listing separately from instrumented Tier0. The paired timings and source-level fallback control are in the [paired replay](followup-paired-3911.md).
