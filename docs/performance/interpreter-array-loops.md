# Interpreter array growth, search and queue drains

A 10,000-element queue now uses 800,000 fewer bytes (#3901). Each growth check consulted Array.prototype and Object.prototype through an IEnumerable, boxing two 40-byte enumerators. The concrete collections preserve the same check. Ordinary sequential writes can use the same growth rules as push after the right-hand side has run (#4111). A hole, a nonwritable length, a prototype index, foreign storage or an explicit prototype still requires the full write algorithm.

For searches (#3905, #4112), the interpreter captures the live intrinsic before evaluating arguments. A present own data slot needs no property key. Each subsequent index is checked again because a getter or argument coercion can change the array. The [tests](../../tests/SharpTS.Tests/InterpreterTests/DenseArrayLoopTests.cs) distinguish holes from undefined, includes from strict equality and argument replacement from live element lookup.

## Managed allocations

Windows x64, Core i7-14700T, SDK 10.0.405, .NET 10.0.16. Compared Release `623daec84` (SharpTS.dll SHA-256 `5084de3c60c76efc3e2f35a9bb072015858254df1f4da4ee4b87ff9b0345aab9`) with the development build (`3986435c78020bac69c850a07d2907ee7c523d020a82c054f360457617999973`). These builds both precede the separate #4107 increment change.

| Guest | Input | Result | Base bytes | Updated bytes |
| --- | ---: | ---: | ---: | ---: |
| Indexed append | 10,000 | 10,000 | 11,765,376 | 504,360 |
| Push | 10,000 | 10,000 | 1,304,360 | 504,360 |
| Shift drain | 10,000 | 49,995,000 | 1,624,360 | 824,360 |
| Alternating queue | 10,000 | 49,995,064 | 1,372,608 | 567,488 |
| Unshift build | 10,000 | 19,999 | 1,624,360 | 824,360 |
| includes miss | 100 | 0 | 20,872 | 4,072 |
| indexOf miss | 100 | −100 | 2,270,472 | 6,472 |
| lastIndexOf miss | 100 | −100 | 2,270,472 | 6,472 |

Set `DOTNET_TieredCompilation=0`. Parse, check and resolve once with VariableResolver. Invoke each binding with CallV2 and a prepared numeric argument. Take the median of three current-thread allocation deltas after two warmups. Only the base indexed append varied, by 216 bytes. Use the [queue functions](../../benchmarks/cross-runtime/scripts/array-queue.ts), [append controls](https://github.com/nickna/SharpTS/issues/4111) and [search control](https://github.com/nickna/SharpTS/issues/4112). For includes, sum 1 on a match and 0 on a miss. The 1,000-element search input stays outside measurement.

## Elapsed time

Run each [driver](../../benchmarks/cross-runtime/scripts) unfiltered via `dotnet SharpTS.dll --no-tsconfig <driver.ts>` and `node --experimental-strip-types --no-warnings <driver.ts>` on Node 22.23.2. Use default tiering and v3 harness blob `42c613c6909042c6bf7209be21d3372c434bc00d`. Start with base, candidate and Node, then rotate by one position per round. Cells give three fresh process means in milliseconds with the median in parentheses. Other tests overlapped some launches.

With 100 ms warmup and 300 ms sampling, the 10,000-element drain fell from 5.37 to 4.78 ms. The synchronous while path now polls for scheduled work as the counted loop does and avoids the async evaluator. The small first cases vary widely.

| Case and input | Base | Candidate | Node |
| --- | --- | --- | --- |
| array-shift-drain 1000 | 3.1029 / 3.3061 / 3.1386 (**3.1386**) | 4.4239 / 2.5438 / 1.8014 (**2.5438**) | 0.046401 / 0.046657 / 0.048058 (**0.046657**) |
| array-unshift-build 1000 | 0.47127 / 0.66867 / 0.48515 (**0.48515**) | 0.47633 / 0.36067 / 0.29668 (**0.36067**) | 0.055343 / 0.057212 / 0.056646 (**0.056646**) |
| array-alternating-queue 1000 | 0.51866 / 0.46365 / 0.44704 (**0.46365**) | 0.45409 / 0.41976 / 0.41625 (**0.41976**) | 0.0094403 / 0.0092935 / 0.0092859 (**0.0092935**) |
| array-shift-drain 2500 | 1.3705 / 1.3706 / 1.2959 (**1.3705**) | 1.2207 / 1.2002 / 1.1655 (**1.2002**) | 0.12023 / 0.12174 / 0.12432 (**0.12174**) |
| array-unshift-build 2500 | 0.66096 / 0.63833 / 0.65461 (**0.65461**) | 0.63997 / 0.62061 / 0.63614 (**0.63614**) | 0.25731 / 0.2514 / 0.25649 (**0.25649**) |
| array-alternating-queue 2500 | 1.1578 / 1.1785 / 1.1471 (**1.1578**) | 1.1356 / 1.0698 / 1.0679 (**1.0698**) | 0.022132 / 0.023835 / 0.021424 (**0.022132**) |
| array-shift-drain 5000 | 2.7825 / 2.6899 / 2.8104 (**2.7825**) | 2.3406 / 2.4697 / 2.3861 (**2.3861**) | 0.25423 / 0.25088 / 0.24539 (**0.25088**) |
| array-unshift-build 5000 | 1.3018 / 1.2999 / 1.2674 (**1.2999**) | 1.2402 / 1.3374 / 1.265 (**1.265**) | 0.94337 / 0.9011 / 0.81732 (**0.9011**) |
| array-alternating-queue 5000 | 2.3121 / 2.374 / 2.1789 (**2.3121**) | 2.1019 / 2.0765 / 2.1954 (**2.1019**) | 0.047788 / 0.050176 / 0.049791 (**0.049791**) |
| array-shift-drain 10000 | 5.3682 / 5.4108 / 5.2679 (**5.3682**) | 4.8637 / 4.7034 / 4.7816 (**4.7816**) | 0.51581 / 0.54887 / 0.54018 (**0.54018**) |
| array-unshift-build 10000 | 3.398 / 3.5554 / 3.3484 (**3.398**) | 3.1373 / 3.2407 / 2.8181 (**3.1373**) | 4.5341 / 4.6188 / 4.742 (**4.6188**) |
| array-alternating-queue 10000 | 4.427 / 4.9511 / 4.6529 (**4.6529**) | 4.33 / 4.3065 / 4.1072 (**4.3065**) | 0.094335 / 0.098034 / 0.087386 (**0.094335**) |
| array-includes 1000 | 1.2247 / 1.4948 / 3.9753 (**1.4948**) | 1.8407 / 2.3867 / 1.6402 (**1.8407**) | 0.069161 / 0.070194 / 0.067486 (**0.069161**) |
| array-includes 10000 | 4.0369 / 3.9744 / 6.2919 (**4.0369**) | 4.2038 / 4.0888 / 3.676 (**4.0888**) | 0.70698 / 0.67076 / 0.71447 (**0.70698**) |
| date-numeric 100 | 0.38992 / 0.3456 / 0.35576 (**0.35576**) | 0.27289 / 0.41005 / 0.27484 (**0.27484**) | 0.0011713 / 0.0011838 / 0.001172 (**0.001172**) |
| date-numeric 10000 | 6.3533 / 6.4274 / 6.7641 (**6.4274**) | 6.3498 / 7.0429 / 7.7988 (**7.0429**) | 0.10993 / 0.10775 / 0.10825 (**0.10825**) |
| date-numeric 100000 | 59.468 / 56.559 / 56.592 (**56.592**) | 60.842 / 57.098 / 62.247 (**60.842**) | 1.0978 / 1.1527 / 1.1015 (**1.1015**) |

### Longer control runs

The initial includes median at 1,000 elements increased while the 10,000-element median changed by about 1%. Repeating with 1,500 ms warmup and 800 ms sampling reversed the smaller case. The includes and Date runs overlapped a compiler rebuild and tests. The compiler-only changes in the second candidate binary (`ac7ca1d0c7f9011bc9f68394eb0f31daf499a9c35b99c4217d7488695dc464a5`) leave the interpreter sources unchanged. Date at 10,000 iterations was slower by about 10% in both comparisons, with a much smaller difference at 100,000 after the longer warmup. These controls do not establish a general timing improvement.

| Case and input | Base | Candidate | Node |
| --- | --- | --- | --- |
| array-includes 1000 | 0.47695 / 0.37065 / 2.3013 (**0.47695**) | 0.36462 / 0.33068 / 0.37566 (**0.36462**) | 0.078437 / 0.079362 / 0.16558 (**0.079362**) |
| array-includes 10000 | 4.4785 / 4.1515 / 13.878 (**4.4785**) | 4.0276 / 3.9086 / 3.9043 (**3.9086**) | 0.76292 / 0.87369 / 1.6108 (**0.87369**) |
| date-numeric 100 | 0.063748 / 0.064397 / 0.066699 (**0.064397**) | 0.075953 / 0.069097 / 0.069774 (**0.069774**) | 0.0012724 / 0.0012246 / 0.0012134 (**0.0012246**) |
| date-numeric 10000 | 11.872 / 5.9266 / 5.738 (**5.9266**) | 6.6386 / 6.5024 / 6.5361 (**6.5361**) | 0.1127 / 0.11278 / 0.11015 (**0.1127**) |
| date-numeric 100000 | 114.43 / 61.344 / 58.644 (**61.344**) | 61.616 / 63.292 / 60.321 (**61.616**) | 1.1586 / 1.2407 / 1.1249 (**1.1586**) |

### Repeat after the local test run

At the same 1,500/800 ms budgets, a fresh set of launches of `623daec84`, the second build and Node did not reproduce the Date slowdown at 10,000. Includes improved at both sizes. The original runs and this set show substantial spread on the base and Node, so the allocation checks above are the more reliable signal.

| Case and input | Base | Candidate | Node |
| --- | --- | --- | --- |
| date-numeric 100 | 0.11892 / 0.0635 / 0.065216 (**0.065216**) | 0.070891 / 0.061186 / 0.06716 (**0.06716**) | 0.0011324 / 0.0011584 / 0.0012798 (**0.0011584**) |
| date-numeric 10000 | 11.461 / 6.6262 / 5.8106 (**6.6262**) | 6.861 / 5.9404 / 6.0151 (**6.0151**) | 0.1049 / 0.12291 / 0.10554 (**0.10554**) |
| date-numeric 100000 | 112.63 / 58.163 / 60.731 (**60.731**) | 60.697 / 60.116 / 61.547 (**60.697**) | 1.1098 / 2.1249 / 1.1123 (**1.1123**) |
| array-includes 1000 | 0.41538 / 0.57682 / 0.37467 (**0.41538**) | 0.3567 / 0.39001 / 0.32994 (**0.3567**) | 0.07351 / 0.079621 / 0.07343 (**0.07351**) |
| array-includes 10000 | 4.1593 / 4.4202 / 4.6056 (**4.4202**) | 3.4496 / 4.0813 / 3.5255 (**3.5255**) | 0.85848 / 0.71055 / 0.7579 (**0.7579**) |
