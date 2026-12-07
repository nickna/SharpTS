# Isolated outlier replays

Parent `407eb1f41b3dfed91f48e8b86e207ec15ed819a9` and candidate `2eb089ed8f0f10e275869e34192ee818036f118e` used the same v3 sources, 100 ms warm-up cap, and 300 ms sample target. Each case ran in 6 alternating pairs of fresh processes. Each SharpTS process was followed by its own Node control. Times are in ms. Each summary time is the median of the per-process means. The raw ratio is candidate / parent. The adjusted ratio is (candidate / its Node control) / (parent / its Node control). Ratio columns summarize the within-pair ratios by median. Direction counts are slower / faster / tied.

| Mode / family / case / n | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted | Raw direction | Adjusted direction |
|---|---:|---:|---:|---:|---:|---:|---|---|
| `compiled/arithmetic-loop/bounded-arithmetic/1000` | 0.00268485 | 0.0003919 | 0.0027014 | 0.000394 | 1.004375 | 1.00142 | 3/3/0 | 3/3/0 |
| `compiled/array-queue/array-shift-drain/10000` | 0.1292454 | 0.4860845 | 0.1309754 | 0.4858859 | 1.008627 | 0.9959262 | 4/2/0 | 2/4/0 |
| `compiled/array-queue/array-unshift-build/1000` | 0.0026475 | 0.05223385 | 0.0025049 | 0.05228625 | 0.9467533 | 0.9447775 | 2/4/0 | 2/4/0 |
| `compiled/array-queue/array-unshift-build/2500` | 0.00651265 | 0.2377866 | 0.0060674 | 0.2381291 | 0.9573264 | 0.9638375 | 1/5/0 | 2/4/0 |
| `compiled/async-promises/async-function-calls/10` | 0.00287735 | 0.000329 | 0.00334515 | 0.0003282 | 1.151901 | 1.142729 | 4/2/0 | 5/1/0 |
| `compiled/async-promises/async-resolved-await/10` | 0.00285025 | 0.00034235 | 0.0028747 | 0.00035175 | 1.039487 | 0.9927046 | 4/2/0 | 3/3/0 |
| `compiled/async-promises/promise-then-chain/10` | 0.0704503 | 0.00035215 | 0.0718869 | 0.00034765 | 1.002453 | 1.023804 | 3/3/0 | 5/1/0 |
| `compiled/binary-trees/binary-trees/12` | 0.0673038 | 0.06652435 | 0.0667244 | 0.0652035 | 1.009325 | 1.004091 | 3/3/0 | 3/3/0 |
| `compiled/binary-trees/binary-trees/16` | 1.643349 | 1.160661 | 1.694063 | 1.171042 | 1.013759 | 1.011762 | 3/3/0 | 3/3/0 |
| `compiled/object-destructure/object-destructure-invariant-split/10000` | 0.041998 | 0.00313645 | 0.04260325 | 0.0031666 | 1.032552 | 1.007068 | 4/2/0 | 3/3/0 |
| `compiled/object-destructure/object-destructure-invariant-split/100000` | 0.3937935 | 0.04941425 | 0.413446 | 0.04907145 | 1.043506 | 1.053391 | 4/2/0 | 4/2/0 |
| `compiled/object-destructure/object-destructure-varying/100000` | 0.6092663 | 0.1183983 | 0.4761378 | 0.1187397 | 0.7806181 | 0.7778334 | 0/6/0 | 0/6/0 |
| `compiled/object-destructure/object-direct-varying/10000` | 0.0736822 | 0.0090154 | 0.05498985 | 0.0088668 | 0.7463375 | 0.7638709 | 0/6/0 | 0/6/0 |
| `compiled/object-destructure/object-direct-varying/100000` | 0.6793081 | 0.1185169 | 0.4965509 | 0.1182589 | 0.7343586 | 0.7611378 | 0/6/0 | 0/6/0 |
| `compiled/object-keys/object-keys-exact/10000` | 0.7867053 | 0.05863625 | 0.7619457 | 0.05946795 | 1.028383 | 1.007531 | 3/3/0 | 3/3/0 |
| `compiled/object-spread/object-spread-escape/100000` | 1.098264 | 1.088912 | 1.104598 | 1.08008 | 0.9943218 | 1.008961 | 2/4/0 | 3/3/0 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 1.238851 | 0.0003902 | 0.6053336 | 0.00039005 | 0.9280323 | 0.9508142 | 3/3/0 | 3/3/0 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 14.2719 | 0.00595595 | 13.82999 | 0.00588965 | 1.300793 | 1.285734 | 3/3/0 | 3/3/0 |
| `interpreter/array-includes/array-includes/1000` | 3.234952 | 0.0677308 | 2.886496 | 0.06770635 | 0.9227979 | 0.9225776 | 2/4/0 | 2/4/0 |
| `interpreter/array-includes/array-includes/10000` | 21.8451 | 0.6723755 | 27.5609 | 0.6721545 | 1.271218 | 1.236258 | 5/1/0 | 5/1/0 |
| `interpreter/array-methods/array-methods/1000` | 7.048368 | 0.004669 | 5.795313 | 0.0046206 | 0.7988007 | 0.8085716 | 2/4/0 | 2/4/0 |
| `interpreter/array-queue/array-shift-drain/1000` | 4.568604 | 0.04541685 | 6.563958 | 0.0456314 | 1.310619 | 1.282869 | 5/1/0 | 5/1/0 |
| `interpreter/array-queue/array-unshift-build/1000` | 2.162384 | 0.0526489 | 3.215064 | 0.05226525 | 1.317758 | 1.331249 | 5/1/0 | 5/1/0 |
| `interpreter/async-promises/async-function-calls/10` | 0.1532669 | 0.0003272 | 0.1322555 | 0.0003263 | 0.8465166 | 0.8329549 | 1/5/0 | 2/4/0 |
| `interpreter/async-promises/async-function-calls/100` | 1.206737 | 0.0026415 | 1.218828 | 0.0026437 | 0.969408 | 0.9753171 | 2/4/0 | 2/4/0 |
| `interpreter/async-promises/async-function-calls/1000` | 10.86355 | 0.025193 | 11.09178 | 0.02526725 | 1.012249 | 1.015344 | 3/3/0 | 3/3/0 |
| `interpreter/async-promises/async-resolved-await/10` | 0.1300876 | 0.0003429 | 0.1213769 | 0.0003451 | 0.9044407 | 0.9080033 | 2/4/0 | 2/4/0 |
| `interpreter/async-promises/async-resolved-await/100` | 1.123635 | 0.0030159 | 1.138026 | 0.00283865 | 1.018259 | 1.033801 | 3/3/0 | 5/1/0 |
| `interpreter/async-promises/async-resolved-await/1000` | 8.914919 | 0.0269121 | 10.77192 | 0.0268433 | 1.189071 | 1.185179 | 4/2/0 | 4/2/0 |
| `interpreter/async-promises/promise-all/10` | 0.2036398 | 0.0004681 | 0.2123043 | 0.00046955 | 1.037732 | 1.081651 | 4/2/0 | 4/2/0 |
| `interpreter/async-promises/promise-then-chain/10` | 0.1261018 | 0.00034685 | 0.1330904 | 0.00034405 | 1.055676 | 1.049 | 4/2/0 | 4/2/0 |
| `interpreter/async-promises/promise-then-chain/1000` | 10.70778 | 0.02675325 | 9.699882 | 0.02808065 | 0.9418182 | 0.8768363 | 1/5/0 | 0/6/0 |
| `interpreter/date-numeric/date-numeric/100` | 0.4071166 | 0.00115595 | 0.3713091 | 0.0011547 | 0.9988578 | 0.9782108 | 3/3/0 | 2/4/0 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 63.57699 | 0.783952 | 63.29281 | 0.7863758 | 1.021634 | 1.046689 | 3/3/0 | 3/3/0 |
| `interpreter/fibonacci/fibonacci/10` | 0.2565475 | 0.00034115 | 0.2262876 | 0.00034435 | 0.9784695 | 0.9698675 | 3/3/0 | 2/4/0 |
| `interpreter/language-hot-paths/generator-range/10000` | 114.8912 | 0.08894585 | 114.8463 | 0.08779975 | 1.00082 | 1.008525 | 3/3/0 | 3/3/0 |
| `interpreter/language-hot-paths/generator-range/100000` | 1129.708 | 1.11926 | 1129.682 | 1.097184 | 0.9914584 | 0.9534302 | 1/5/0 | 2/4/0 |
| `interpreter/regex-replace/regex-replace/10000` | 75.88334 | 1.07875 | 74.54698 | 1.079293 | 1.00076 | 1.014621 | 3/3/0 | 4/2/0 |
| `interpreter/regex/regex/100` | 0.1651284 | 0.0179667 | 0.1501407 | 0.0180756 | 0.8607763 | 0.8784202 | 0/6/0 | 0/6/0 |
| `interpreter/regex/regex/1000` | 1.155876 | 0.2012912 | 0.7889523 | 0.1973817 | 0.6785091 | 0.7125605 | 1/5/0 | 1/5/0 |
| `interpreter/string-intrinsics/string-includes/100` | 0.4752041 | 0.00173935 | 0.4838822 | 0.00165235 | 1.032252 | 1.046357 | 5/1/0 | 5/1/0 |
| `interpreter/string-intrinsics/string-indexof/100` | 0.4255131 | 0.00167365 | 0.411796 | 0.00163735 | 0.967275 | 0.983258 | 3/3/0 | 2/4/0 |
| `interpreter/string-intrinsics/string-slice/100` | 0.4445024 | 0.0003372 | 0.437359 | 0.00033135 | 0.9396104 | 0.9122812 | 2/4/0 | 2/4/0 |

## Selection and full-family comparison

The screen compares the medians of three unfiltered launches on each build. An entry qualified when the raw candidate/parent time exceeded 1.15 and the ratio adjusted by the corresponding suite's Node median exceeded 1.10. The other entries are the interpreter cases more than 5% slower in the August cohort comparison against the parent, and the three small #3905 probes and two #3911 release controls.

| Mode / family / case / n | Selected by | Full-suite ratio | Full-suite adjusted | Isolated paired ratio | Isolated adjusted |
|---|---|---:|---:|---:|---:|
| `compiled/arithmetic-loop/bounded-arithmetic/1000` | matrix | 2.400 | 1.539 | 1.004 | 1.001 |
| `compiled/array-queue/array-shift-drain/10000` | control | 1.693 | 0.901 | 1.009 | 0.996 |
| `compiled/array-queue/array-unshift-build/1000` | matrix | 2.140 | 1.111 | 0.947 | 0.945 |
| `compiled/array-queue/array-unshift-build/2500` | matrix | 2.170 | 1.190 | 0.957 | 0.964 |
| `compiled/async-promises/async-function-calls/10` | matrix | 2.248 | 1.266 | 1.152 | 1.143 |
| `compiled/async-promises/async-resolved-await/10` | matrix | 4.163 | 2.302 | 1.039 | 0.993 |
| `compiled/async-promises/promise-then-chain/10` | matrix | 2.282 | 1.288 | 1.002 | 1.024 |
| `compiled/binary-trees/binary-trees/12` | matrix | 1.350 | 1.120 | 1.009 | 1.004 |
| `compiled/binary-trees/binary-trees/16` | matrix | 1.316 | 1.112 | 1.014 | 1.012 |
| `compiled/object-destructure/object-destructure-invariant-split/10000` | matrix | 1.542 | 1.571 | 1.033 | 1.007 |
| `compiled/object-destructure/object-destructure-invariant-split/100000` | matrix | 2.230 | 2.205 | 1.044 | 1.053 |
| `compiled/object-destructure/object-destructure-varying/100000` | matrix | 1.462 | 1.506 | 0.781 | 0.778 |
| `compiled/object-destructure/object-direct-varying/10000` | matrix | 1.196 | 1.196 | 0.746 | 0.764 |
| `compiled/object-destructure/object-direct-varying/100000` | matrix | 1.431 | 1.522 | 0.734 | 0.761 |
| `compiled/object-keys/object-keys-exact/10000` | matrix | 1.242 | 1.357 | 1.028 | 1.008 |
| `compiled/object-spread/object-spread-escape/100000` | control | 0.970 | 0.944 | 0.994 | 1.009 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | matrix, control | 4.827 | 3.094 | 0.928 | 0.951 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | matrix | 2.675 | 1.106 | 1.301 | 1.286 |
| `interpreter/array-includes/array-includes/1000` | matrix, control | 3.818 | 2.940 | 0.923 | 0.923 |
| `interpreter/array-includes/array-includes/10000` | matrix | 2.501 | 1.912 | 1.271 | 1.236 |
| `interpreter/array-methods/array-methods/1000` | matrix | 4.335 | 2.043 | 0.799 | 0.809 |
| `interpreter/array-queue/array-shift-drain/1000` | matrix | 3.795 | 1.988 | 1.311 | 1.283 |
| `interpreter/array-queue/array-unshift-build/1000` | matrix | 8.015 | 4.162 | 1.318 | 1.331 |
| `interpreter/async-promises/async-function-calls/10` | matrix | 6.319 | 3.558 | 0.847 | 0.833 |
| `interpreter/async-promises/async-function-calls/100` | matrix | 2.185 | 1.184 | 0.969 | 0.975 |
| `interpreter/async-promises/async-function-calls/1000` | matrix | 2.137 | 1.137 | 1.012 | 1.015 |
| `interpreter/async-promises/async-resolved-await/10` | matrix | 3.500 | 1.936 | 0.904 | 0.908 |
| `interpreter/async-promises/async-resolved-await/100` | matrix | 2.544 | 1.339 | 1.018 | 1.034 |
| `interpreter/async-promises/async-resolved-await/1000` | matrix | 2.129 | 1.156 | 1.189 | 1.185 |
| `interpreter/async-promises/promise-all/10` | matrix | 3.980 | 2.160 | 1.038 | 1.082 |
| `interpreter/async-promises/promise-then-chain/10` | matrix | 5.182 | 2.925 | 1.056 | 1.049 |
| `interpreter/async-promises/promise-then-chain/1000` | matrix | 1.972 | 1.207 | 0.942 | 0.877 |
| `interpreter/date-numeric/date-numeric/100` | control | 0.949 | 0.991 | 0.999 | 0.978 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | matrix | 1.406 | 1.493 | 1.022 | 1.047 |
| `interpreter/fibonacci/fibonacci/10` | matrix | 1.218 | 1.290 | 0.978 | 0.970 |
| `interpreter/language-hot-paths/generator-range/10000` | matrix | 1.380 | 1.450 | 1.001 | 1.009 |
| `interpreter/language-hot-paths/generator-range/100000` | matrix | 1.304 | 1.393 | 0.991 | 0.953 |
| `interpreter/regex-replace/regex-replace/10000` | cohort | 1.004 | 1.066 | 1.001 | 1.015 |
| `interpreter/regex/regex/100` | matrix | 1.352 | 1.425 | 0.861 | 0.878 |
| `interpreter/regex/regex/1000` | cohort | 0.904 | 0.932 | 0.679 | 0.713 |
| `interpreter/string-intrinsics/string-includes/100` | matrix, cohort | 1.206 | 1.217 | 1.032 | 1.046 |
| `interpreter/string-intrinsics/string-indexof/100` | cohort | 1.129 | 1.151 | 0.967 | 0.983 |
| `interpreter/string-intrinsics/string-slice/100` | cohort | 0.924 | 0.879 | 0.940 | 0.912 |

## Individual launch means and within-pair ratios

| Case | Round | First build | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| `compiled/arithmetic-loop/bounded-arithmetic/1000` | 1 | parent | 0.0026574 | 0.0003915 | 0.0026406 | 0.0003899 | 0.993678 | 0.9977557 |
| `compiled/arithmetic-loop/bounded-arithmetic/1000` | 2 | candidate | 0.0029025 | 0.000394 | 0.0026466 | 0.0004101 | 0.9118346 | 0.8760372 |
| `compiled/arithmetic-loop/bounded-arithmetic/1000` | 3 | parent | 0.002617 | 0.0003976 | 0.0027545 | 0.0003946 | 1.052541 | 1.060543 |
| `compiled/arithmetic-loop/bounded-arithmetic/1000` | 4 | candidate | 0.0027084 | 0.0003903 | 0.0027447 | 0.0003909 | 1.013403 | 1.011847 |
| `compiled/arithmetic-loop/bounded-arithmetic/1000` | 5 | parent | 0.0026613 | 0.0003903 | 0.0026581 | 0.0003938 | 0.9987976 | 0.9899205 |
| `compiled/arithmetic-loop/bounded-arithmetic/1000` | 6 | candidate | 0.0027532 | 0.0003923 | 0.0027806 | 0.0003942 | 1.009952 | 1.005084 |
| `compiled/array-queue/array-shift-drain/10000` | 1 | parent | 0.1295435 | 0.4866045 | 0.1284296 | 0.4844361 | 0.9914013 | 0.995839 |
| `compiled/array-queue/array-shift-drain/10000` | 2 | candidate | 0.1313325 | 0.4829233 | 0.1330056 | 0.491033 | 1.012739 | 0.9960134 |
| `compiled/array-queue/array-shift-drain/10000` | 3 | parent | 0.127716 | 0.4804849 | 0.1282925 | 0.488659 | 1.004514 | 0.9877108 |
| `compiled/array-queue/array-shift-drain/10000` | 4 | candidate | 0.1360458 | 0.4913882 | 0.1293769 | 0.4862108 | 0.9509805 | 0.961107 |
| `compiled/array-queue/array-shift-drain/10000` | 5 | parent | 0.1289473 | 0.4855645 | 0.1325739 | 0.485561 | 1.028125 | 1.028132 |
| `compiled/array-queue/array-shift-drain/10000` | 6 | candidate | 0.128871 | 0.4929124 | 0.1345517 | 0.4853415 | 1.044081 | 1.060367 |
| `compiled/array-queue/array-unshift-build/1000` | 1 | parent | 0.0027387 | 0.0526396 | 0.0023124 | 0.052154 | 0.8443422 | 0.8522038 |
| `compiled/array-queue/array-unshift-build/1000` | 2 | candidate | 0.0024594 | 0.0522567 | 0.0025479 | 0.0527685 | 1.035984 | 1.025936 |
| `compiled/array-queue/array-unshift-build/1000` | 3 | parent | 0.0025757 | 0.052211 | 0.002497 | 0.0524185 | 0.9694452 | 0.9656076 |
| `compiled/array-queue/array-unshift-build/1000` | 4 | candidate | 0.0031095 | 0.0564319 | 0.0024651 | 0.0525147 | 0.7927641 | 0.8518983 |
| `compiled/array-queue/array-unshift-build/1000` | 5 | parent | 0.0027193 | 0.0518746 | 0.0025128 | 0.051881 | 0.9240613 | 0.9239473 |
| `compiled/array-queue/array-unshift-build/1000` | 6 | candidate | 0.0024999 | 0.0522027 | 0.00289 | 0.0519353 | 1.156046 | 1.161998 |
| `compiled/array-queue/array-unshift-build/2500` | 1 | parent | 0.0064399 | 0.2385877 | 0.0060779 | 0.2373918 | 0.9437879 | 0.9485424 |
| `compiled/array-queue/array-unshift-build/2500` | 2 | candidate | 0.0069038 | 0.2370163 | 0.0060569 | 0.238693 | 0.8773284 | 0.8711656 |
| `compiled/array-queue/array-unshift-build/2500` | 3 | parent | 0.0065488 | 0.2646116 | 0.006358 | 0.2361123 | 0.9708649 | 1.088051 |
| `compiled/array-queue/array-unshift-build/2500` | 4 | candidate | 0.0058938 | 0.235986 | 0.0060269 | 0.2375652 | 1.022583 | 1.015785 |
| `compiled/array-queue/array-unshift-build/2500` | 5 | parent | 0.0069022 | 0.2369444 | 0.0058613 | 0.2680865 | 0.849193 | 0.750547 |
| `compiled/array-queue/array-unshift-build/2500` | 6 | candidate | 0.0064765 | 0.238557 | 0.006369 | 0.2395971 | 0.9834015 | 0.9791325 |
| `compiled/async-promises/async-function-calls/10` | 1 | parent | 0.0029234 | 0.0003302 | 0.0034597 | 0.0003289 | 1.183451 | 1.188128 |
| `compiled/async-promises/async-function-calls/10` | 2 | candidate | 0.0030761 | 0.0003278 | 0.0035768 | 0.0003229 | 1.162771 | 1.180416 |
| `compiled/async-promises/async-function-calls/10` | 3 | parent | 0.0030564 | 0.0003905 | 0.0028739 | 0.0003275 | 0.9402892 | 1.121169 |
| `compiled/async-promises/async-function-calls/10` | 4 | candidate | 0.0027795 | 0.0003202 | 0.0035541 | 0.0003802 | 1.278683 | 1.076892 |
| `compiled/async-promises/async-function-calls/10` | 5 | parent | 0.0028313 | 0.0003304 | 0.0032306 | 0.0003238 | 1.141031 | 1.164288 |
| `compiled/async-promises/async-function-calls/10` | 6 | candidate | 0.0027905 | 0.0003197 | 0.00264 | 0.0003634 | 0.946067 | 0.8322995 |
| `compiled/async-promises/async-resolved-await/10` | 1 | parent | 0.0027461 | 0.0003391 | 0.0027719 | 0.00034 | 1.009395 | 1.006723 |
| `compiled/async-promises/async-resolved-await/10` | 2 | candidate | 0.0027148 | 0.000342 | 0.0029102 | 0.0003746 | 1.071976 | 0.9786859 |
| `compiled/async-promises/async-resolved-await/10` | 3 | parent | 0.0026456 | 0.0003444 | 0.0028392 | 0.0003476 | 1.073178 | 1.063298 |
| `compiled/async-promises/async-resolved-await/10` | 4 | candidate | 0.0051158 | 0.0003427 | 0.0029387 | 0.0003456 | 0.5744361 | 0.5696159 |
| `compiled/async-promises/async-resolved-await/10` | 5 | parent | 0.0029544 | 0.0003383 | 0.0027081 | 0.0003559 | 0.9166328 | 0.8713034 |
| `compiled/async-promises/async-resolved-await/10` | 6 | candidate | 0.0030929 | 0.0003601 | 0.0033081 | 0.0003691 | 1.069579 | 1.043498 |
| `compiled/async-promises/promise-then-chain/10` | 1 | parent | 0.072011 | 0.0003535 | 0.0713303 | 0.000344 | 0.9905473 | 1.017903 |
| `compiled/async-promises/promise-then-chain/10` | 2 | candidate | 0.0701747 | 0.0003433 | 0.0688579 | 0.0003281 | 0.9812354 | 1.026693 |
| `compiled/async-promises/promise-then-chain/10` | 3 | parent | 0.0704411 | 0.0003508 | 0.0646061 | 0.000351 | 0.9171648 | 0.9166422 |
| `compiled/async-promises/promise-then-chain/10` | 4 | candidate | 0.0704595 | 0.0003596 | 0.0724435 | 0.000355 | 1.028158 | 1.041481 |
| `compiled/async-promises/promise-then-chain/10` | 5 | parent | 0.0701501 | 0.0003371 | 0.0731469 | 0.0003443 | 1.04272 | 1.020914 |
| `compiled/async-promises/promise-then-chain/10` | 6 | candidate | 0.0715775 | 0.0003874 | 0.0726053 | 0.0003647 | 1.014359 | 1.077496 |
| `compiled/binary-trees/binary-trees/12` | 1 | parent | 0.0700196 | 0.0664695 | 0.0716739 | 0.0639814 | 1.023626 | 1.063433 |
| `compiled/binary-trees/binary-trees/12` | 2 | candidate | 0.0667851 | 0.0665792 | 0.0664528 | 0.0651069 | 0.9950243 | 1.017525 |
| `compiled/binary-trees/binary-trees/12` | 3 | parent | 0.0678225 | 0.0659854 | 0.0648119 | 0.0653001 | 0.9556106 | 0.9656394 |
| `compiled/binary-trees/binary-trees/12` | 4 | candidate | 0.0641477 | 0.0634286 | 0.066996 | 0.0668697 | 1.044402 | 0.9906575 |
| `compiled/binary-trees/binary-trees/12` | 5 | parent | 0.0643095 | 0.0667905 | 0.0682133 | 0.0684978 | 1.060703 | 1.034265 |
| `compiled/binary-trees/binary-trees/12` | 6 | candidate | 0.069438 | 0.0666807 | 0.0660868 | 0.0649047 | 0.9517382 | 0.9777808 |
| `compiled/binary-trees/binary-trees/16` | 1 | parent | 1.616594 | 1.160658 | 1.695406 | 1.168393 | 1.048752 | 1.04181 |
| `compiled/binary-trees/binary-trees/16` | 2 | candidate | 1.747495 | 1.177496 | 1.685604 | 1.175566 | 0.9645834 | 0.9661665 |
| `compiled/binary-trees/binary-trees/16` | 3 | parent | 1.759706 | 1.153002 | 1.722339 | 1.149538 | 0.9787649 | 0.9817144 |
| `compiled/binary-trees/binary-trees/16` | 4 | candidate | 1.604996 | 1.160665 | 1.69681 | 1.13699 | 1.057205 | 1.079219 |
| `compiled/binary-trees/binary-trees/16` | 5 | parent | 1.607655 | 1.254102 | 1.692719 | 1.20499 | 1.052912 | 1.095826 |
| `compiled/binary-trees/binary-trees/16` | 6 | candidate | 1.670105 | 1.130248 | 1.632228 | 1.173691 | 0.9773204 | 0.9411459 |
| `compiled/object-destructure/object-destructure-invariant-split/10000` | 1 | parent | 0.042557 | 0.0031494 | 0.0407265 | 0.0031647 | 0.9569871 | 0.9523605 |
| `compiled/object-destructure/object-destructure-invariant-split/10000` | 2 | candidate | 0.0440767 | 0.0031313 | 0.0435153 | 0.0031358 | 0.9872631 | 0.9858463 |
| `compiled/object-destructure/object-destructure-invariant-split/10000` | 3 | parent | 0.0388381 | 0.003125 | 0.0389523 | 0.0032066 | 1.00294 | 0.9774181 |
| `compiled/object-destructure/object-destructure-invariant-split/10000` | 4 | candidate | 0.0388246 | 0.0031682 | 0.0416912 | 0.0031685 | 1.073835 | 1.073733 |
| `compiled/object-destructure/object-destructure-invariant-split/10000` | 5 | parent | 0.0418046 | 0.0031402 | 0.0453576 | 0.0031624 | 1.084991 | 1.077374 |
| `compiled/object-destructure/object-destructure-invariant-split/10000` | 6 | candidate | 0.0421914 | 0.0031327 | 0.0448142 | 0.0032359 | 1.062164 | 1.02829 |
| `compiled/object-destructure/object-destructure-invariant-split/100000` | 1 | parent | 0.4349688 | 0.0487938 | 0.4662053 | 0.0494264 | 1.071813 | 1.058095 |
| `compiled/object-destructure/object-destructure-invariant-split/100000` | 2 | candidate | 0.3890538 | 0.0507058 | 0.3734929 | 0.0490862 | 0.9600032 | 0.9916785 |
| `compiled/object-destructure/object-destructure-invariant-split/100000` | 3 | parent | 0.4361539 | 0.0494409 | 0.4268027 | 0.0495709 | 0.9785599 | 0.9759936 |
| `compiled/object-destructure/object-destructure-invariant-split/100000` | 4 | candidate | 0.3985332 | 0.049242 | 0.4242275 | 0.0489633 | 1.064472 | 1.070531 |
| `compiled/object-destructure/object-destructure-invariant-split/100000` | 5 | parent | 0.3849299 | 0.0501193 | 0.4026645 | 0.0490567 | 1.046072 | 1.068731 |
| `compiled/object-destructure/object-destructure-invariant-split/100000` | 6 | candidate | 0.3847492 | 0.0493876 | 0.4005011 | 0.0490228 | 1.040941 | 1.048687 |
| `compiled/object-destructure/object-destructure-varying/100000` | 1 | parent | 0.6025245 | 0.1177877 | 0.4778312 | 0.1235644 | 0.7930486 | 0.7559731 |
| `compiled/object-destructure/object-destructure-varying/100000` | 2 | candidate | 0.6215897 | 0.1215048 | 0.4757125 | 0.1182983 | 0.7653159 | 0.78606 |
| `compiled/object-destructure/object-destructure-varying/100000` | 3 | parent | 0.609813 | 0.1174196 | 0.4765068 | 0.1185718 | 0.7813982 | 0.7738051 |
| `compiled/object-destructure/object-destructure-varying/100000` | 4 | candidate | 0.5986534 | 0.1186763 | 0.4647228 | 0.1203683 | 0.7762802 | 0.7653682 |
| `compiled/object-destructure/object-destructure-varying/100000` | 5 | parent | 0.6087196 | 0.1181203 | 0.4911712 | 0.118603 | 0.8068924 | 0.8036084 |
| `compiled/object-destructure/object-destructure-varying/100000` | 6 | candidate | 0.6100868 | 0.1191849 | 0.4757688 | 0.1188764 | 0.7798379 | 0.7818617 |
| `compiled/object-destructure/object-direct-varying/10000` | 1 | parent | 0.0734324 | 0.0090201 | 0.0553751 | 0.0089124 | 0.7540963 | 0.763209 |
| `compiled/object-destructure/object-direct-varying/10000` | 2 | candidate | 0.0729833 | 0.0090107 | 0.0563403 | 0.0088239 | 0.7719615 | 0.7883038 |
| `compiled/object-destructure/object-direct-varying/10000` | 3 | parent | 0.0765487 | 0.0089672 | 0.0520194 | 0.0088949 | 0.6795595 | 0.6850832 |
| `compiled/object-destructure/object-direct-varying/10000` | 4 | candidate | 0.0725334 | 0.0090209 | 0.0596085 | 0.0096967 | 0.8218076 | 0.7645327 |
| `compiled/object-destructure/object-direct-varying/10000` | 5 | parent | 0.0753588 | 0.0088802 | 0.0544292 | 0.0088387 | 0.7222673 | 0.7256586 |
| `compiled/object-destructure/object-direct-varying/10000` | 6 | candidate | 0.073932 | 0.0091995 | 0.0546046 | 0.0088037 | 0.7385787 | 0.771784 |
| `compiled/object-destructure/object-direct-varying/100000` | 1 | parent | 0.6733978 | 0.1182849 | 0.525697 | 0.1183178 | 0.7806634 | 0.7804463 |
| `compiled/object-destructure/object-direct-varying/100000` | 2 | candidate | 0.7016886 | 0.1183065 | 0.5397523 | 0.1182 | 0.7692191 | 0.7699122 |
| `compiled/object-destructure/object-direct-varying/100000` | 3 | parent | 0.6715424 | 0.1218674 | 0.4740147 | 0.1178261 | 0.7058597 | 0.7300699 |
| `compiled/object-destructure/object-direct-varying/100000` | 4 | candidate | 0.6675187 | 0.1173436 | 0.5012198 | 0.1171107 | 0.7508701 | 0.7523633 |
| `compiled/object-destructure/object-direct-varying/100000` | 5 | parent | 0.6852185 | 0.1363418 | 0.4918821 | 0.1210459 | 0.7178471 | 0.8085574 |
| `compiled/object-destructure/object-direct-varying/100000` | 6 | candidate | 0.6918804 | 0.1187274 | 0.4831942 | 0.1258255 | 0.6983782 | 0.6589811 |
| `compiled/object-keys/object-keys-exact/10000` | 1 | parent | 0.7835013 | 0.058503 | 0.9147732 | 0.0654049 | 1.167545 | 1.044339 |
| `compiled/object-keys/object-keys-exact/10000` | 2 | candidate | 0.7501523 | 0.0589263 | 0.7374096 | 0.0596724 | 0.9830132 | 0.9707223 |
| `compiled/object-keys/object-keys-exact/10000` | 3 | parent | 0.8722169 | 0.0587695 | 0.7775845 | 0.0598781 | 0.8915036 | 0.874998 |
| `compiled/object-keys/object-keys-exact/10000` | 4 | candidate | 0.7899092 | 0.0602839 | 0.8481675 | 0.0583662 | 1.073753 | 1.109033 |
| `compiled/object-keys/object-keys-exact/10000` | 5 | parent | 0.6852434 | 0.0582052 | 0.746307 | 0.0584172 | 1.089112 | 1.08516 |
| `compiled/object-keys/object-keys-exact/10000` | 6 | candidate | 0.8572309 | 0.0584873 | 0.7412519 | 0.0592635 | 0.8647051 | 0.8533796 |
| `compiled/object-spread/object-spread-escape/100000` | 1 | parent | 1.120616 | 1.100141 | 1.116675 | 1.07599 | 0.9964826 | 1.018849 |
| `compiled/object-spread/object-spread-escape/100000` | 2 | candidate | 1.101152 | 1.085936 | 1.09252 | 1.083947 | 0.9921609 | 0.993981 |
| `compiled/object-spread/object-spread-escape/100000` | 3 | parent | 1.112402 | 1.157367 | 1.182424 | 1.076213 | 1.062948 | 1.143102 |
| `compiled/object-spread/object-spread-escape/100000` | 4 | candidate | 1.095375 | 1.084699 | 1.083697 | 1.074131 | 0.9893387 | 0.9990727 |
| `compiled/object-spread/object-spread-escape/100000` | 5 | parent | 1.073222 | 1.07789 | 1.128225 | 1.087201 | 1.05125 | 1.042247 |
| `compiled/object-spread/object-spread-escape/100000` | 6 | candidate | 1.093563 | 1.091888 | 1.071822 | 1.092745 | 0.9801193 | 0.9793505 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 1 | parent | 0.5918345 | 0.0004005 | 0.6494026 | 0.0003913 | 1.097271 | 1.123069 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 2 | candidate | 2.180109 | 0.000388 | 1.729542 | 0.0003876 | 0.7933286 | 0.7941473 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 3 | parent | 1.671165 | 0.0003924 | 1.833804 | 0.0003888 | 1.097321 | 1.107481 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 4 | candidate | 0.5230303 | 0.0004067 | 0.5558431 | 0.0003883 | 1.062736 | 1.113095 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 5 | parent | 0.8065368 | 0.0003868 | 0.5612645 | 0.0004121 | 0.6958945 | 0.6531715 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 6 | candidate | 1.731877 | 0.0003868 | 0.5396236 | 0.0004123 | 0.3115831 | 0.2923123 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 1 | parent | 20.35055 | 0.0059458 | 6.296635 | 0.0058851 | 0.3094086 | 0.3125999 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 2 | candidate | 9.098673 | 0.0061095 | 19.18127 | 0.005934 | 2.10814 | 2.170489 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 3 | parent | 19.44513 | 0.0059668 | 16.01418 | 0.005868 | 0.8235575 | 0.8374238 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 4 | candidate | 6.549841 | 0.0058741 | 11.64581 | 0.0060231 | 1.778029 | 1.734044 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 5 | parent | 6.392868 | 0.0059661 | 16.86135 | 0.0058942 | 2.637525 | 2.669699 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 6 | candidate | 20.37645 | 0.005906 | 8.856088 | 0.0058504 | 0.4346238 | 0.4387543 |
| `interpreter/array-includes/array-includes/1000` | 1 | parent | 3.346242 | 0.0685979 | 2.858963 | 0.0675562 | 0.8543801 | 0.8675545 |
| `interpreter/array-includes/array-includes/1000` | 2 | candidate | 2.780381 | 0.0674916 | 2.54486 | 0.0678565 | 0.915292 | 0.91037 |
| `interpreter/array-includes/array-includes/1000` | 3 | parent | 2.404432 | 0.0704637 | 3.42089 | 0.0682431 | 1.422743 | 1.469039 |
| `interpreter/array-includes/array-includes/1000` | 4 | candidate | 3.707997 | 0.0675772 | 2.705968 | 0.0713708 | 0.7297652 | 0.6909757 |
| `interpreter/array-includes/array-includes/1000` | 5 | parent | 3.337563 | 0.0676273 | 4.594514 | 0.0674847 | 1.376607 | 1.379516 |
| `interpreter/array-includes/array-includes/1000` | 6 | candidate | 3.132341 | 0.0678343 | 2.914028 | 0.0675091 | 0.9303037 | 0.9347851 |
| `interpreter/array-includes/array-includes/10000` | 1 | parent | 20.02126 | 0.6660071 | 25.16734 | 0.6829655 | 1.257031 | 1.225818 |
| `interpreter/array-includes/array-includes/10000` | 2 | candidate | 23.32245 | 0.6616813 | 30.00707 | 0.6615487 | 1.286617 | 1.286875 |
| `interpreter/array-includes/array-includes/10000` | 3 | parent | 23.43404 | 0.6803966 | 27.76407 | 0.6683762 | 1.184775 | 1.206083 |
| `interpreter/array-includes/array-includes/10000` | 4 | candidate | 20.36775 | 0.6787439 | 27.71186 | 0.6759329 | 1.360575 | 1.366234 |
| `interpreter/array-includes/array-includes/10000` | 5 | parent | 30.4312 | 0.6842339 | 27.40993 | 0.6675271 | 0.9007179 | 0.923261 |
| `interpreter/array-includes/array-includes/10000` | 6 | candidate | 20.15935 | 0.6626264 | 25.91292 | 0.6831993 | 1.285405 | 1.246698 |
| `interpreter/array-methods/array-methods/1000` | 1 | parent | 6.132141 | 0.0047462 | 7.147883 | 0.0046229 | 1.165642 | 1.196732 |
| `interpreter/array-methods/array-methods/1000` | 2 | candidate | 7.376437 | 0.0046455 | 6.067072 | 0.0045697 | 0.8224936 | 0.8361367 |
| `interpreter/array-methods/array-methods/1000` | 3 | parent | 7.171836 | 0.0046316 | 5.558946 | 0.004735 | 0.7751079 | 0.7581815 |
| `interpreter/array-methods/array-methods/1000` | 4 | candidate | 7.833159 | 0.0046842 | 6.03168 | 0.0046183 | 0.7700188 | 0.7810065 |
| `interpreter/array-methods/array-methods/1000` | 5 | parent | 4.568112 | 0.0046844 | 5.198615 | 0.0046072 | 1.138023 | 1.157092 |
| `interpreter/array-methods/array-methods/1000` | 6 | candidate | 6.9249 | 0.0046538 | 4.637168 | 0.0049186 | 0.6696368 | 0.6335859 |
| `interpreter/array-queue/array-shift-drain/1000` | 1 | parent | 3.860333 | 0.0449604 | 6.680384 | 0.045566 | 1.73052 | 1.70752 |
| `interpreter/array-queue/array-shift-drain/1000` | 2 | candidate | 5.276875 | 0.0458358 | 6.447532 | 0.0456968 | 1.221847 | 1.225563 |
| `interpreter/array-queue/array-shift-drain/1000` | 3 | parent | 3.03126 | 0.0457965 | 6.836823 | 0.0453751 | 2.25544 | 2.276386 |
| `interpreter/array-queue/array-shift-drain/1000` | 4 | candidate | 6.399972 | 0.0449551 | 6.270919 | 0.0459282 | 0.9798353 | 0.9590751 |
| `interpreter/array-queue/array-shift-drain/1000` | 5 | parent | 6.397945 | 0.0455585 | 8.940527 | 0.0477217 | 1.397406 | 1.334062 |
| `interpreter/array-queue/array-shift-drain/1000` | 6 | candidate | 3.45966 | 0.0452752 | 4.234045 | 0.0449869 | 1.223833 | 1.231676 |
| `interpreter/array-queue/array-unshift-build/1000` | 1 | parent | 2.364404 | 0.0570604 | 3.45873 | 0.0522491 | 1.462834 | 1.597537 |
| `interpreter/array-queue/array-unshift-build/1000` | 2 | candidate | 2.115604 | 0.0530428 | 2.480931 | 0.0521219 | 1.172683 | 1.193402 |
| `interpreter/array-queue/array-unshift-build/1000` | 3 | parent | 3.493822 | 0.0537945 | 3.19211 | 0.0529261 | 0.913644 | 0.9286349 |
| `interpreter/array-queue/array-unshift-build/1000` | 4 | candidate | 2.209165 | 0.0516178 | 3.238018 | 0.0514992 | 1.46572 | 1.469096 |
| `interpreter/array-queue/array-unshift-build/1000` | 5 | parent | 1.613176 | 0.0515536 | 3.297958 | 0.0522814 | 2.044388 | 2.015928 |
| `interpreter/array-queue/array-unshift-build/1000` | 6 | candidate | 2.115228 | 0.052255 | 2.161679 | 0.0529461 | 1.02196 | 1.008621 |
| `interpreter/async-promises/async-function-calls/10` | 1 | parent | 0.1485437 | 0.0003508 | 0.1443207 | 0.0003256 | 0.9715707 | 1.046766 |
| `interpreter/async-promises/async-function-calls/10` | 2 | candidate | 0.1463107 | 0.0003266 | 0.1124229 | 0.0003291 | 0.7683847 | 0.7625477 |
| `interpreter/async-promises/async-function-calls/10` | 3 | parent | 0.129247 | 0.0003278 | 0.1367782 | 0.0003299 | 1.05827 | 1.051533 |
| `interpreter/async-promises/async-function-calls/10` | 4 | candidate | 0.1616345 | 0.0003292 | 0.1277329 | 0.000327 | 0.7902576 | 0.7955744 |
| `interpreter/async-promises/async-function-calls/10` | 5 | parent | 0.1579901 | 0.0003139 | 0.1426296 | 0.0003256 | 0.9027756 | 0.8703355 |
| `interpreter/async-promises/async-function-calls/10` | 6 | candidate | 0.1694751 | 0.0003246 | 0.1241831 | 0.0003202 | 0.7327513 | 0.7428203 |
| `interpreter/async-promises/async-function-calls/100` | 1 | parent | 1.156886 | 0.0026488 | 1.116636 | 0.0025852 | 0.9652082 | 0.9889539 |
| `interpreter/async-promises/async-function-calls/100` | 2 | candidate | 1.407995 | 0.0028729 | 1.360729 | 0.0026056 | 0.96643 | 1.065573 |
| `interpreter/async-promises/async-function-calls/100` | 3 | parent | 1.256587 | 0.0026342 | 1.321019 | 0.002726 | 1.051275 | 1.015873 |
| `interpreter/async-promises/async-function-calls/100` | 4 | candidate | 1.080081 | 0.0025464 | 1.050255 | 0.0026355 | 0.9723859 | 0.9395119 |
| `interpreter/async-promises/async-function-calls/100` | 5 | parent | 1.40945 | 0.0025762 | 1.503181 | 0.002857 | 1.066501 | 0.9616803 |
| `interpreter/async-promises/async-function-calls/100` | 6 | candidate | 1.154098 | 0.0026777 | 0.9975425 | 0.0026519 | 0.8643478 | 0.8727569 |
| `interpreter/async-promises/async-function-calls/1000` | 1 | parent | 13.48025 | 0.0258137 | 11.74728 | 0.0254228 | 0.8714434 | 0.8848427 |
| `interpreter/async-promises/async-function-calls/1000` | 2 | candidate | 10.09322 | 0.0251066 | 12.05387 | 0.0251366 | 1.194254 | 1.192829 |
| `interpreter/async-promises/async-function-calls/1000` | 3 | parent | 9.376516 | 0.0252794 | 11.4161 | 0.025645 | 1.217521 | 1.200163 |
| `interpreter/async-promises/async-function-calls/1000` | 4 | candidate | 11.63388 | 0.0258394 | 10.76746 | 0.0253979 | 0.9255258 | 0.9416145 |
| `interpreter/async-promises/async-function-calls/1000` | 5 | parent | 12.05656 | 0.0247204 | 10.36973 | 0.0242113 | 0.8600906 | 0.8781761 |
| `interpreter/async-promises/async-function-calls/1000` | 6 | candidate | 9.264303 | 0.0248458 | 10.18121 | 0.0250716 | 1.098972 | 1.089074 |
| `interpreter/async-promises/async-resolved-await/10` | 1 | parent | 0.1073902 | 0.0003412 | 0.1384045 | 0.0003428 | 1.2888 | 1.282785 |
| `interpreter/async-promises/async-resolved-await/10` | 2 | candidate | 0.1086204 | 0.0003355 | 0.1471906 | 0.0003474 | 1.355092 | 1.308674 |
| `interpreter/async-promises/async-resolved-await/10` | 3 | parent | 0.1379699 | 0.0003424 | 0.1131572 | 0.0003372 | 0.8201586 | 0.8328064 |
| `interpreter/async-promises/async-resolved-await/10` | 4 | candidate | 0.1491671 | 0.0003494 | 0.121068 | 0.0003408 | 0.8116267 | 0.8321079 |
| `interpreter/async-promises/async-resolved-await/10` | 5 | parent | 0.1293561 | 0.0003434 | 0.1136648 | 0.0003772 | 0.8786969 | 0.7999589 |
| `interpreter/async-promises/async-resolved-await/10` | 6 | candidate | 0.1308191 | 0.0003672 | 0.1216859 | 0.0003474 | 0.9301845 | 0.9832002 |
| `interpreter/async-promises/async-resolved-await/100` | 1 | parent | 1.151437 | 0.0031838 | 1.255602 | 0.0027891 | 1.090464 | 1.244782 |
| `interpreter/async-promises/async-resolved-await/100` | 2 | candidate | 1.599063 | 0.0041856 | 1.196163 | 0.0030573 | 0.74804 | 1.024105 |
| `interpreter/async-promises/async-resolved-await/100` | 3 | parent | 3.974912 | 0.005656 | 3.83989 | 0.0058226 | 0.9660315 | 0.9383908 |
| `interpreter/async-promises/async-resolved-await/100` | 4 | candidate | 0.988723 | 0.0027737 | 1.039216 | 0.0028031 | 1.051069 | 1.040045 |
| `interpreter/async-promises/async-resolved-await/100` | 5 | parent | 1.095833 | 0.002848 | 1.079889 | 0.0026912 | 0.9854494 | 1.042866 |
| `interpreter/async-promises/async-resolved-await/100` | 6 | candidate | 0.9155341 | 0.002751 | 0.9828938 | 0.0028742 | 1.073574 | 1.027556 |
| `interpreter/async-promises/async-resolved-await/1000` | 1 | parent | 8.893579 | 0.0273267 | 10.40294 | 0.0275157 | 1.169714 | 1.161679 |
| `interpreter/async-promises/async-resolved-await/1000` | 2 | candidate | 11.99648 | 0.026887 | 9.175379 | 0.0271139 | 0.7648392 | 0.7584387 |
| `interpreter/async-promises/async-resolved-await/1000` | 3 | parent | 10.76141 | 0.0260092 | 10.74501 | 0.0266422 | 0.998476 | 0.9747529 |
| `interpreter/async-promises/async-resolved-await/1000` | 4 | candidate | 8.936259 | 0.026396 | 10.79883 | 0.0263905 | 1.208428 | 1.20868 |
| `interpreter/async-promises/async-resolved-await/1000` | 5 | parent | 8.609731 | 0.0269372 | 11.7062 | 0.0270444 | 1.359648 | 1.354258 |
| `interpreter/async-promises/async-resolved-await/1000` | 6 | candidate | 8.856294 | 0.0299542 | 10.97401 | 0.0260283 | 1.23912 | 1.426018 |
| `interpreter/async-promises/promise-all/10` | 1 | parent | 0.2093981 | 0.0004721 | 0.2626111 | 0.0004702 | 1.254124 | 1.259191 |
| `interpreter/async-promises/promise-all/10` | 2 | candidate | 0.200534 | 0.0004657 | 0.230754 | 0.0004747 | 1.150698 | 1.128881 |
| `interpreter/async-promises/promise-all/10` | 3 | parent | 0.2255805 | 0.0004685 | 0.2074694 | 0.0004694 | 0.9197134 | 0.91795 |
| `interpreter/async-promises/promise-all/10` | 4 | candidate | 0.1907168 | 0.0005131 | 0.1955212 | 0.000468 | 1.025191 | 1.123986 |
| `interpreter/async-promises/promise-all/10` | 5 | parent | 0.1924453 | 0.0004677 | 0.1906869 | 0.0004674 | 0.9908629 | 0.9914988 |
| `interpreter/async-promises/promise-all/10` | 6 | candidate | 0.2067455 | 0.0004648 | 0.2171392 | 0.0004697 | 1.050273 | 1.039316 |
| `interpreter/async-promises/promise-then-chain/10` | 1 | parent | 0.1353085 | 0.0003341 | 0.1233214 | 0.0003462 | 0.9114091 | 0.8795545 |
| `interpreter/async-promises/promise-then-chain/10` | 2 | candidate | 0.1267079 | 0.0003508 | 0.1270268 | 0.0003488 | 1.002517 | 1.008265 |
| `interpreter/async-promises/promise-then-chain/10` | 3 | parent | 0.1451598 | 0.0003373 | 0.1212114 | 0.0003401 | 0.8350204 | 0.8281458 |
| `interpreter/async-promises/promise-then-chain/10` | 4 | candidate | 0.1244053 | 0.0003457 | 0.1589784 | 0.0003419 | 1.277907 | 1.29211 |
| `interpreter/async-promises/promise-then-chain/10` | 5 | parent | 0.1254956 | 0.000348 | 0.139154 | 0.0003541 | 1.108836 | 1.089734 |
| `interpreter/async-promises/promise-then-chain/10` | 6 | candidate | 0.1238177 | 0.0003641 | 0.1508238 | 0.0003378 | 1.218112 | 1.31295 |
| `interpreter/async-promises/promise-then-chain/1000` | 1 | parent | 9.19477 | 0.0255886 | 9.376312 | 0.0289608 | 1.019744 | 0.901005 |
| `interpreter/async-promises/promise-then-chain/1000` | 2 | candidate | 12.2547 | 0.0261949 | 10.85308 | 0.0259939 | 0.8856261 | 0.8924743 |
| `interpreter/async-promises/promise-then-chain/1000` | 3 | parent | 11.80657 | 0.0274224 | 10.07699 | 0.0271775 | 0.8535073 | 0.8611984 |
| `interpreter/async-promises/promise-then-chain/1000` | 4 | candidate | 9.698477 | 0.0268196 | 9.679181 | 0.0318963 | 0.9980103 | 0.8391643 |
| `interpreter/async-promises/promise-then-chain/1000` | 5 | parent | 11.67745 | 0.0281755 | 9.499241 | 0.0314847 | 0.813469 | 0.7279693 |
| `interpreter/async-promises/promise-then-chain/1000` | 6 | candidate | 9.738116 | 0.0266869 | 9.720584 | 0.0272005 | 0.9981996 | 0.9793516 |
| `interpreter/date-numeric/date-numeric/100` | 1 | parent | 0.4104037 | 0.0011779 | 0.4183821 | 0.0011539 | 1.01944 | 1.040644 |
| `interpreter/date-numeric/date-numeric/100` | 2 | candidate | 0.4038294 | 0.001146 | 0.3950563 | 0.0011242 | 0.9782752 | 0.9972455 |
| `interpreter/date-numeric/date-numeric/100` | 3 | parent | 0.3351847 | 0.0011325 | 0.3475619 | 0.0012243 | 1.036927 | 0.9591761 |
| `interpreter/date-numeric/date-numeric/100` | 4 | candidate | 0.3794129 | 0.0011439 | 0.3249677 | 0.0011414 | 0.8565015 | 0.8583774 |
| `interpreter/date-numeric/date-numeric/100` | 5 | parent | 0.4366839 | 0.001182 | 0.3292534 | 0.0011658 | 0.7539857 | 0.7644631 |
| `interpreter/date-numeric/date-numeric/100` | 6 | candidate | 0.4126516 | 0.0011659 | 0.449704 | 0.0011555 | 1.089791 | 1.0996 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 1 | parent | 60.84784 | 0.7858686 | 52.25824 | 0.8252173 | 0.8588348 | 0.8178831 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 2 | candidate | 66.30615 | 0.7752245 | 59.29576 | 0.7876351 | 0.8942724 | 0.8801816 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 3 | parent | 57.64317 | 0.7954968 | 53.91734 | 0.7749812 | 0.9353638 | 0.9601251 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 4 | candidate | 86.74976 | 0.8006543 | 96.11046 | 0.7827456 | 1.107905 | 1.133253 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 5 | parent | 78.26377 | 0.7820354 | 90.04569 | 0.7851164 | 1.150541 | 1.146026 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 6 | candidate | 51.51375 | 0.7818094 | 67.28985 | 0.8685223 | 1.30625 | 1.175835 |
| `interpreter/fibonacci/fibonacci/10` | 1 | parent | 0.2286752 | 0.0003424 | 0.2316612 | 0.0003489 | 1.013058 | 0.9941846 |
| `interpreter/fibonacci/fibonacci/10` | 2 | candidate | 0.5554172 | 0.0003379 | 0.2095059 | 0.0003398 | 0.3772046 | 0.3750954 |
| `interpreter/fibonacci/fibonacci/10` | 3 | parent | 0.451966 | 0.000372 | 0.5717013 | 0.0003524 | 1.264921 | 1.335274 |
| `interpreter/fibonacci/fibonacci/10` | 4 | candidate | 0.2445157 | 0.0003353 | 0.1976391 | 0.0003348 | 0.808288 | 0.8094951 |
| `interpreter/fibonacci/fibonacci/10` | 5 | parent | 0.2340484 | 0.0003399 | 0.2209139 | 0.0003393 | 0.9438813 | 0.9455504 |
| `interpreter/fibonacci/fibonacci/10` | 6 | candidate | 0.2685793 | 0.0003504 | 0.2898612 | 0.0003601 | 1.079239 | 1.050167 |
| `interpreter/language-hot-paths/generator-range/10000` | 1 | parent | 136.4966 | 0.1098121 | 115.6256 | 0.089807 | 0.8470952 | 1.035791 |
| `interpreter/language-hot-paths/generator-range/10000` | 2 | candidate | 114.039 | 0.0847468 | 125.1516 | 0.0855445 | 1.097445 | 1.087212 |
| `interpreter/language-hot-paths/generator-range/10000` | 3 | parent | 121.1595 | 0.0850543 | 108.4988 | 0.0862059 | 0.8955041 | 0.8835413 |
| `interpreter/language-hot-paths/generator-range/10000` | 4 | candidate | 115.7434 | 0.0972626 | 126.2593 | 0.0844947 | 1.090855 | 1.255693 |
| `interpreter/language-hot-paths/generator-range/10000` | 5 | parent | 113.994 | 0.0884446 | 113.0579 | 0.0893936 | 0.9917882 | 0.9812594 |
| `interpreter/language-hot-paths/generator-range/10000` | 6 | candidate | 112.9542 | 0.0894471 | 114.067 | 0.0927018 | 1.009852 | 0.9743967 |
| `interpreter/language-hot-paths/generator-range/100000` | 1 | parent | 1086.355 | 0.994754 | 1142.788 | 1.106531 | 1.051947 | 0.9456839 |
| `interpreter/language-hot-paths/generator-range/100000` | 2 | candidate | 1149.286 | 1.119506 | 1141.483 | 0.9250431 | 0.9932099 | 1.202002 |
| `interpreter/language-hot-paths/generator-range/100000` | 3 | parent | 1129.507 | 0.9211997 | 1117.881 | 1.088582 | 0.9897068 | 0.8375281 |
| `interpreter/language-hot-paths/generator-range/100000` | 4 | candidate | 1158.91 | 1.132689 | 1156.734 | 0.8523295 | 0.9981221 | 1.326438 |
| `interpreter/language-hot-paths/generator-range/100000` | 5 | parent | 1119.845 | 1.12577 | 1057.262 | 1.105786 | 0.9441146 | 0.9611766 |
| `interpreter/language-hot-paths/generator-range/100000` | 6 | candidate | 1129.909 | 1.119015 | 1107.862 | 1.170084 | 0.9804875 | 0.9376934 |
| `interpreter/regex-replace/regex-replace/10000` | 1 | parent | 76.64732 | 1.100432 | 81.04727 | 1.087087 | 1.057405 | 1.070386 |
| `interpreter/regex-replace/regex-replace/10000` | 2 | candidate | 75.88944 | 1.090778 | 76.4187 | 1.079019 | 1.006974 | 1.017948 |
| `interpreter/regex-replace/regex-replace/10000` | 3 | parent | 67.94652 | 1.07325 | 71.13391 | 1.056488 | 1.04691 | 1.063521 |
| `interpreter/regex-replace/regex-replace/10000` | 4 | candidate | 75.87725 | 1.08425 | 75.46341 | 1.066292 | 0.994546 | 1.011295 |
| `interpreter/regex-replace/regex-replace/10000` | 5 | parent | 76.36599 | 1.072861 | 70.6168 | 1.079568 | 0.9247153 | 0.9189711 |
| `interpreter/regex-replace/regex-replace/10000` | 6 | candidate | 75.48505 | 1.050124 | 73.63054 | 1.083734 | 0.9754321 | 0.9451807 |
| `interpreter/regex/regex/100` | 1 | parent | 0.1974188 | 0.0181408 | 0.1399625 | 0.0178942 | 0.7089624 | 0.7187326 |
| `interpreter/regex/regex/100` | 2 | candidate | 0.1420604 | 0.0182067 | 0.1286912 | 0.018257 | 0.9058907 | 0.9033949 |
| `interpreter/regex/regex/100` | 3 | parent | 0.1628003 | 0.0177926 | 0.13279 | 0.0182677 | 0.8156619 | 0.7944484 |
| `interpreter/regex/regex/100` | 4 | candidate | 0.1620219 | 0.0173516 | 0.160319 | 0.0189077 | 0.9894897 | 0.9080549 |
| `interpreter/regex/regex/100` | 5 | parent | 0.1674564 | 0.0177171 | 0.163137 | 0.0178503 | 0.9742058 | 0.9669362 |
| `interpreter/regex/regex/100` | 6 | candidate | 0.2266463 | 0.0191781 | 0.1804163 | 0.0178878 | 0.7960258 | 0.8534455 |
| `interpreter/regex/regex/1000` | 1 | parent | 1.396294 | 0.191542 | 0.7126841 | 0.1967551 | 0.5104114 | 0.4968878 |
| `interpreter/regex/regex/1000` | 2 | candidate | 1.409746 | 0.1913658 | 0.7062875 | 0.193662 | 0.5010034 | 0.4950631 |
| `interpreter/regex/regex/1000` | 3 | parent | 0.9783182 | 0.2093895 | 0.6871192 | 0.1986257 | 0.7023474 | 0.7404085 |
| `interpreter/regex/regex/1000` | 4 | candidate | 1.321611 | 0.2040666 | 0.8652205 | 0.1951132 | 0.6546708 | 0.6847125 |
| `interpreter/regex/regex/1000` | 5 | parent | 0.7287194 | 0.2055224 | 0.9749565 | 0.2032578 | 1.337904 | 1.35281 |
| `interpreter/regex/regex/1000` | 6 | candidate | 0.9901399 | 0.1985159 | 0.9631064 | 0.1980083 | 0.9726973 | 0.9751908 |
| `interpreter/string-intrinsics/string-includes/100` | 1 | parent | 0.4750101 | 0.0020424 | 0.5121 | 0.0021266 | 1.078082 | 1.035397 |
| `interpreter/string-intrinsics/string-includes/100` | 2 | candidate | 0.4753981 | 0.0016128 | 0.5069177 | 0.0017071 | 1.066301 | 1.007399 |
| `interpreter/string-intrinsics/string-includes/100` | 3 | parent | 0.4747093 | 0.0017615 | 0.4753729 | 0.0016302 | 1.001398 | 1.082053 |
| `interpreter/string-intrinsics/string-includes/100` | 4 | candidate | 0.4552697 | 0.001694 | 0.4732945 | 0.0016656 | 1.039591 | 1.057317 |
| `interpreter/string-intrinsics/string-includes/100` | 5 | parent | 0.5075201 | 0.0017172 | 0.479889 | 0.0016391 | 0.9455566 | 0.9906106 |
| `interpreter/string-intrinsics/string-includes/100` | 6 | candidate | 0.4760168 | 0.0018286 | 0.4878753 | 0.0016122 | 1.024912 | 1.162482 |
| `interpreter/string-intrinsics/string-indexof/100` | 1 | parent | 0.4199689 | 0.0016244 | 0.4218534 | 0.0016397 | 1.004487 | 0.9951144 |
| `interpreter/string-intrinsics/string-indexof/100` | 2 | candidate | 0.4319477 | 0.0016724 | 0.4017385 | 0.0016414 | 0.9300628 | 0.9476283 |
| `interpreter/string-intrinsics/string-indexof/100` | 3 | parent | 0.4638537 | 0.0016585 | 0.2337407 | 0.0016329 | 0.5039104 | 0.5118105 |
| `interpreter/string-intrinsics/string-indexof/100` | 4 | candidate | 0.4310573 | 0.0016944 | 0.4417957 | 0.001712 | 1.024912 | 1.014375 |
| `interpreter/string-intrinsics/string-indexof/100` | 5 | parent | 0.4127471 | 0.0017278 | 0.3794086 | 0.001635 | 0.9192278 | 0.9714017 |
| `interpreter/string-intrinsics/string-indexof/100` | 6 | candidate | 0.4147912 | 0.0016749 | 0.4439364 | 0.0016038 | 1.070265 | 1.117712 |
| `interpreter/string-intrinsics/string-slice/100` | 1 | parent | 0.5511905 | 0.0003441 | 0.335066 | 0.0003302 | 0.6078951 | 0.6334849 |
| `interpreter/string-intrinsics/string-slice/100` | 2 | candidate | 0.4502093 | 0.0003342 | 0.4405557 | 0.0003434 | 0.9785575 | 0.9523411 |
| `interpreter/string-intrinsics/string-slice/100` | 3 | parent | 0.4387955 | 0.0003651 | 0.5516237 | 0.0003274 | 1.257132 | 1.40189 |
| `interpreter/string-intrinsics/string-slice/100` | 4 | candidate | 0.4336546 | 0.0003123 | 0.3791561 | 0.0003461 | 0.8743274 | 0.7889409 |
| `interpreter/string-intrinsics/string-slice/100` | 5 | parent | 0.4191918 | 0.0003402 | 0.4382923 | 0.0003238 | 1.045565 | 1.098521 |
| `interpreter/string-intrinsics/string-slice/100` | 6 | candidate | 0.4845602 | 0.000322 | 0.4364256 | 0.0003325 | 0.9006633 | 0.8722213 |

## Independent second block

All six rows whose first block exceeded both timing thresholds ran in six additional alternating pairs.

Parent `407eb1f41b3dfed91f48e8b86e207ec15ed819a9` and candidate `2eb089ed8f0f10e275869e34192ee818036f118e` used the same v3 sources, 100 ms warm-up cap, and 300 ms sample target. Each case ran in 6 alternating pairs of fresh processes. Each SharpTS process was followed by its own Node control. Times are in ms. Each summary time is the median of the per-process means. The raw ratio is candidate / parent. The adjusted ratio is (candidate / its Node control) / (parent / its Node control). Ratio columns summarize the within-pair ratios by median. Direction counts are slower / faster / tied.

| Mode / family / case / n | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted | Raw direction | Adjusted direction |
|---|---:|---:|---:|---:|---:|---:|---|---|
| `compiled/async-promises/async-function-calls/10` | 0.0031221 | 0.000329 | 0.00304285 | 0.0003318 | 0.9723175 | 0.9907436 | 2/4/0 | 3/3/0 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 10.83304 | 0.00614125 | 10.10247 | 0.006202 | 1.004103 | 0.9627073 | 3/3/0 | 3/3/0 |
| `interpreter/array-includes/array-includes/10000` | 31.23086 | 0.6786809 | 26.08369 | 0.6950669 | 0.8361703 | 0.8041131 | 2/4/0 | 1/5/0 |
| `interpreter/array-queue/array-shift-drain/1000` | 4.878586 | 0.0457969 | 6.297399 | 0.04716155 | 1.37512 | 1.287297 | 4/2/0 | 4/2/0 |
| `interpreter/array-queue/array-unshift-build/1000` | 2.258501 | 0.05318575 | 2.326468 | 0.0525266 | 1.112501 | 1.112826 | 4/2/0 | 4/2/0 |
| `interpreter/async-promises/async-resolved-await/1000` | 9.912245 | 0.02671365 | 10.42991 | 0.02687265 | 0.9768146 | 1.002225 | 2/4/0 | 3/3/0 |

### Second block individual launch means and within-pair ratios

| Case | Round | First build | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| `compiled/async-promises/async-function-calls/10` | 1 | parent | 0.0032302 | 0.0003956 | 0.0031426 | 0.0003302 | 0.9728809 | 1.165571 |
| `compiled/async-promises/async-function-calls/10` | 2 | candidate | 0.0031509 | 0.0003303 | 0.0030619 | 0.0003334 | 0.9717541 | 0.9627186 |
| `compiled/async-promises/async-function-calls/10` | 3 | parent | 0.0031514 | 0.0003301 | 0.0029622 | 0.0003301 | 0.9399632 | 0.9399632 |
| `compiled/async-promises/async-function-calls/10` | 4 | candidate | 0.0030933 | 0.0003245 | 0.002924 | 0.0003367 | 0.9452688 | 0.9110179 |
| `compiled/async-promises/async-function-calls/10` | 5 | parent | 0.002976 | 0.0003279 | 0.0034274 | 0.0003255 | 1.15168 | 1.160172 |
| `compiled/async-promises/async-function-calls/10` | 6 | candidate | 0.0029085 | 0.000327 | 0.0030238 | 0.0003337 | 1.039642 | 1.018769 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 1 | parent | 8.8511 | 0.0062832 | 9.470287 | 0.005927 | 1.069956 | 1.134258 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 2 | candidate | 11.61053 | 0.0059934 | 8.111246 | 0.0061751 | 0.6986111 | 0.6780547 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 3 | parent | 21.04077 | 0.006257 | 23.75048 | 0.0062289 | 1.128784 | 1.133876 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 4 | candidate | 10.00553 | 0.0059922 | 9.387694 | 0.006809 | 0.9382505 | 0.825699 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 5 | parent | 19.74592 | 0.0062492 | 10.73464 | 0.0059499 | 0.5436386 | 0.5709854 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 6 | candidate | 10.05554 | 0.0060333 | 11.59655 | 0.006327 | 1.153249 | 1.099716 |
| `interpreter/array-includes/array-includes/10000` | 1 | parent | 30.95217 | 0.6823934 | 34.39631 | 0.676491 | 1.111273 | 1.120969 |
| `interpreter/array-includes/array-includes/10000` | 2 | candidate | 31.44133 | 0.6814581 | 21.71568 | 0.6969382 | 0.690673 | 0.6753321 |
| `interpreter/array-includes/array-includes/10000` | 3 | parent | 31.02039 | 0.6732803 | 30.45171 | 0.7084807 | 0.9816675 | 0.932894 |
| `interpreter/array-includes/array-includes/10000` | 4 | candidate | 33.92947 | 0.6759036 | 34.30196 | 0.6931956 | 1.010978 | 0.9857591 |
| `interpreter/array-includes/array-includes/10000` | 5 | parent | 34.22621 | 0.7083111 | 20.00305 | 0.6996198 | 0.5844367 | 0.5916971 |
| `interpreter/array-includes/array-includes/10000` | 6 | candidate | 30.16706 | 0.6727043 | 20.17917 | 0.68769 | 0.6689142 | 0.6543376 |
| `interpreter/array-queue/array-shift-drain/1000` | 1 | parent | 6.03406 | 0.047864 | 4.943702 | 0.0477673 | 0.8192994 | 0.820958 |
| `interpreter/array-queue/array-shift-drain/1000` | 2 | candidate | 6.435791 | 0.0474568 | 3.577855 | 0.0465558 | 0.5559308 | 0.5666898 |
| `interpreter/array-queue/array-shift-drain/1000` | 3 | parent | 4.560294 | 0.0460205 | 7.053709 | 0.0507624 | 1.546766 | 1.402277 |
| `interpreter/array-queue/array-shift-drain/1000` | 4 | candidate | 5.196878 | 0.0454177 | 6.690564 | 0.049877 | 1.28742 | 1.172317 |
| `interpreter/array-queue/array-shift-drain/1000` | 5 | parent | 4.238799 | 0.0455733 | 6.2006 | 0.045057 | 1.46282 | 1.479582 |
| `interpreter/array-queue/array-shift-drain/1000` | 6 | candidate | 3.200567 | 0.0449112 | 6.394198 | 0.045312 | 1.997833 | 1.980161 |
| `interpreter/array-queue/array-unshift-build/1000` | 1 | parent | 2.681796 | 0.0568652 | 2.209971 | 0.0558592 | 0.8240641 | 0.8389051 |
| `interpreter/array-queue/array-unshift-build/1000` | 2 | candidate | 1.785908 | 0.0526349 | 2.071313 | 0.0540732 | 1.15981 | 1.12896 |
| `interpreter/array-queue/array-unshift-build/1000` | 3 | parent | 2.098037 | 0.0517422 | 2.885988 | 0.0515622 | 1.375566 | 1.380368 |
| `interpreter/array-queue/array-unshift-build/1000` | 4 | candidate | 2.223551 | 0.0537366 | 3.451123 | 0.0516192 | 1.552077 | 1.615743 |
| `interpreter/array-queue/array-unshift-build/1000` | 5 | parent | 2.293452 | 0.054346 | 2.442965 | 0.052785 | 1.065191 | 1.096692 |
| `interpreter/array-queue/array-unshift-build/1000` | 6 | candidate | 2.830214 | 0.0523976 | 1.925789 | 0.0522682 | 0.6804393 | 0.6821239 |
| `interpreter/async-promises/async-resolved-await/1000` | 1 | parent | 8.860853 | 0.0258069 | 8.431281 | 0.0272758 | 0.9515202 | 0.9002774 |
| `interpreter/async-promises/async-resolved-await/1000` | 2 | candidate | 9.323024 | 0.0272343 | 12.57699 | 0.0256337 | 1.349025 | 1.43326 |
| `interpreter/async-promises/async-resolved-await/1000` | 3 | parent | 10.924 | 0.0272615 | 10.85417 | 0.0255602 | 0.9936078 | 1.059743 |
| `interpreter/async-promises/async-resolved-await/1000` | 4 | candidate | 10.80224 | 0.026981 | 8.941923 | 0.0276721 | 0.8277845 | 0.8071109 |
| `interpreter/async-promises/async-resolved-await/1000` | 5 | parent | 10.50147 | 0.0264463 | 10.08163 | 0.026875 | 0.9600215 | 0.9447075 |
| `interpreter/async-promises/async-resolved-await/1000` | 6 | candidate | 9.166367 | 0.0260387 | 10.77818 | 0.0268703 | 1.17584 | 1.139449 |

## Longer-budget queue sensitivity

Parent `407eb1f41b3dfed91f48e8b86e207ec15ed819a9` and candidate `2eb089ed8f0f10e275869e34192ee818036f118e` used the same v3 sources, 1,500 ms warm-up cap, and 800 ms sample target. Each case ran in 6 alternating pairs of fresh processes. Each SharpTS process was followed by its own Node control. Times are in ms. Each summary time is the median of the per-process means. The raw ratio is candidate / parent. The adjusted ratio is (candidate / its Node control) / (parent / its Node control). Ratio columns summarize the within-pair ratios by median. Direction counts are slower / faster / tied.

| Mode / family / case / n | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted | Raw direction | Adjusted direction |
|---|---:|---:|---:|---:|---:|---:|---|---|
| `interpreter/array-queue/array-shift-drain/1000` | 1.030622 | 0.0445462 | 1.02117 | 0.04371605 | 0.9926139 | 0.9879452 | 1/5/0 | 2/4/0 |
| `interpreter/array-queue/array-unshift-build/1000` | 0.5051236 | 0.05208565 | 0.5134869 | 0.05254525 | 1.006057 | 1.001034 | 3/3/0 | 3/3/0 |

### Longer-budget individual launch means and within-pair ratios

| Case | Round | First build | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| `interpreter/array-queue/array-shift-drain/1000` | 1 | parent | 1.001532 | 0.0444063 | 1.018 | 0.043685 | 1.016443 | 1.033226 |
| `interpreter/array-queue/array-shift-drain/1000` | 2 | candidate | 1.029806 | 0.0446861 | 1.029166 | 0.0452952 | 0.9993785 | 0.9859395 |
| `interpreter/array-queue/array-shift-drain/1000` | 3 | parent | 1.029634 | 0.043793 | 1.015116 | 0.0436138 | 0.9858999 | 0.9899508 |
| `interpreter/array-queue/array-shift-drain/1000` | 4 | candidate | 1.040268 | 0.0450238 | 1.033618 | 0.0436427 | 0.9936072 | 1.025051 |
| `interpreter/array-queue/array-shift-drain/1000` | 5 | parent | 1.054318 | 0.0437493 | 1.019545 | 0.0437471 | 0.9670191 | 0.9670678 |
| `interpreter/array-queue/array-shift-drain/1000` | 6 | candidate | 1.031437 | 0.0447036 | 1.022794 | 0.0462159 | 0.9916205 | 0.9591722 |
| `interpreter/array-queue/array-unshift-build/1000` | 1 | parent | 0.5299098 | 0.0520623 | 0.5081312 | 0.0530199 | 0.9589013 | 0.9415825 |
| `interpreter/array-queue/array-unshift-build/1000` | 2 | candidate | 0.5265362 | 0.0526755 | 0.5124717 | 0.0523999 | 0.9732886 | 0.9784077 |
| `interpreter/array-queue/array-unshift-build/1000` | 3 | parent | 0.5024563 | 0.0519608 | 0.4990993 | 0.0518982 | 0.9933188 | 0.994517 |
| `interpreter/array-queue/array-unshift-build/1000` | 4 | candidate | 0.5019489 | 0.051945 | 0.516299 | 0.0527597 | 1.028589 | 1.012706 |
| `interpreter/array-queue/array-unshift-build/1000` | 5 | parent | 0.5050102 | 0.052109 | 0.5145022 | 0.0526906 | 1.018796 | 1.00755 |
| `interpreter/array-queue/array-unshift-build/1000` | 6 | candidate | 0.505237 | 0.0524649 | 0.5147395 | 0.0518741 | 1.018808 | 1.030411 |
