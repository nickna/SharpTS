# Isolated outlier replays

The release matrix had 24 case/mode combinations over 15% slower in raw elapsed time and over 10% slower after Node adjustment. The tables below cover every such case.

Parent `0333486bff28be27964a9ab2b7d7733af25c391c` and candidate `379b6de386f73b68ca10d6ec09bea842649e2e5f` used the same v3 sources, 100 ms warm-up cap, and 300 ms sample target. Each case ran in 6 alternating pairs of fresh processes. Each SharpTS process was followed by its own Node control. Times are in ms. Each summary time is the median of the per-process means. The raw ratio is candidate / parent. The adjusted ratio is (candidate / its Node control) / (parent / its Node control). Ratio columns summarize the within-pair ratios by median. Direction counts are slower / faster / tied.

| Mode / family / case / n | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted | Raw direction | Adjusted direction |
|---|---:|---:|---:|---:|---:|---:|---|---|
| `compiled/async-promises/promise-all/100` | 0.0034619 | 0.0031776 | 0.0033896 | 0.00314575 | 0.9841331 | 1.015912 | 1/5/0 | 3/3/0 |
| `compiled/date-numeric/date-numeric/100` | 0.00184735 | 0.0011532 | 0.0012375 | 0.00115065 | 0.6862513 | 0.6696549 | 0/6/0 | 0/6/0 |
| `compiled/json/json/100` | 0.02628015 | 0.02306825 | 0.02359185 | 0.0232162 | 0.9081072 | 0.9150788 | 0/6/0 | 0/6/0 |
| `compiled/num-arrays/num-write/1000` | 0.00647095 | 0.0026197 | 0.0063907 | 0.00261985 | 0.974153 | 0.9779843 | 2/4/0 | 3/3/0 |
| `compiled/object-keys/object-keys-numeric/10000` | 3.623198 | 1.715784 | 3.197165 | 1.723564 | 0.8776905 | 0.8668299 | 2/4/0 | 2/4/0 |
| `compiled/regex-replace/regex-replace/100` | 0.01780395 | 0.0107286 | 0.0317623 | 0.0106725 | 1.756644 | 1.768978 | 6/0/0 | 6/0/0 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/2` | 5.345388 | 1.726508 | 5.158193 | 1.806443 | 0.9917275 | 0.8620687 | 2/4/0 | 2/4/0 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/2` | 6.263546 | 0.3707561 | 4.671574 | 0.3667647 | 0.9880041 | 0.997438 | 2/4/0 | 3/3/0 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/1000` | 1.090694 | 0.4874031 | 1.045373 | 0.4772008 | 0.9546658 | 0.968513 | 2/4/0 | 2/4/0 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 0.8017349 | 0.00038755 | 0.6885424 | 0.00038705 | 0.9012873 | 0.9008293 | 1/5/0 | 1/5/0 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 9.011995 | 0.00588935 | 9.00068 | 0.0058897 | 1.028408 | 1.03322 | 4/2/0 | 4/2/0 |
| `interpreter/array-includes/array-includes/10000` | 35.55572 | 0.6625098 | 34.77154 | 0.6637518 | 0.9452492 | 0.9298763 | 2/4/0 | 2/4/0 |
| `interpreter/array-queue/array-shift-drain/1000` | 5.211116 | 0.04515565 | 5.469177 | 0.0453411 | 1.056841 | 1.052097 | 4/2/0 | 4/2/0 |
| `interpreter/array-queue/array-unshift-build/1000` | 2.72127 | 0.05215155 | 2.822475 | 0.0523399 | 1.117836 | 1.09623 | 3/3/0 | 3/3/0 |
| `interpreter/async-promises/async-function-calls/10` | 0.1408257 | 0.0003247 | 0.1438779 | 0.00031585 | 1.021706 | 1.026731 | 3/3/0 | 3/3/0 |
| `interpreter/exceptions/error-first-stack-read-every-1024/100000` | 74.96119 | 0.7842314 | 63.88441 | 0.7688301 | 0.9487242 | 0.9682629 | 2/4/0 | 2/4/0 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 67.57308 | 0.806461 | 55.46852 | 0.7961425 | 0.8905128 | 0.8791824 | 2/4/0 | 2/4/0 |
| `interpreter/fibonacci/fibonacci/10` | 0.492237 | 0.0003389 | 0.2322764 | 0.0003389 | 0.4848345 | 0.4853815 | 1/5/0 | 1/5/0 |
| `interpreter/map-set/map-iteration/100` | 0.6441177 | 0.0016805 | 0.6405749 | 0.00166435 | 0.9843304 | 0.9932938 | 2/4/0 | 2/4/0 |
| `interpreter/map-set/map-operations/100` | 1.40152 | 0.00184325 | 1.323159 | 0.00185035 | 0.8928005 | 0.8866557 | 2/4/0 | 1/5/0 |
| `interpreter/object-destructure-materialized-controls/object-materialized-direct/10000` | 8.361224 | 0.00313575 | 8.514308 | 0.00314955 | 1.031489 | 1.011456 | 4/2/0 | 3/3/0 |
| `interpreter/object-destructure-materialized-controls/object-materialized-hoisted/10000` | 6.006742 | 0.0031403 | 5.963182 | 0.0031929 | 0.9843928 | 0.9615511 | 2/4/0 | 2/4/0 |
| `interpreter/regex/regex/100` | 0.196588 | 0.01783085 | 0.2256616 | 0.0178265 | 1.071812 | 1.057161 | 3/3/0 | 3/3/0 |
| `interpreter/string-intrinsics/string-indexof/100` | 0.3940071 | 0.0016606 | 0.4744858 | 0.00165245 | 1.063197 | 1.049491 | 3/3/0 | 3/3/0 |

## Individual launch means and within-pair ratios

| Case | Round | First build | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| `compiled/async-promises/promise-all/100` | 1 | parent | 0.0034499 | 0.0030694 | 0.003409 | 0.0031222 | 0.9881446 | 0.9714339 |
| `compiled/async-promises/promise-all/100` | 2 | candidate | 0.0034648 | 0.0033147 | 0.0033452 | 0.0030445 | 0.9654814 | 1.051168 |
| `compiled/async-promises/promise-all/100` | 3 | parent | 0.0033705 | 0.0031589 | 0.0033035 | 0.003153 | 0.9801216 | 0.9819557 |
| `compiled/async-promises/promise-all/100` | 4 | candidate | 0.003459 | 0.0031594 | 0.0033702 | 0.0031385 | 0.9743278 | 0.9808161 |
| `compiled/async-promises/promise-all/100` | 5 | parent | 0.003489 | 0.0034057 | 0.0034795 | 0.0032351 | 0.9972772 | 1.049868 |
| `compiled/async-promises/promise-all/100` | 6 | candidate | 0.0034838 | 0.0031958 | 0.0038298 | 0.0031766 | 1.099317 | 1.105961 |
| `compiled/date-numeric/date-numeric/100` | 1 | parent | 0.0017085 | 0.0011554 | 0.0015861 | 0.0011874 | 0.9283582 | 0.9033393 |
| `compiled/date-numeric/date-numeric/100` | 2 | candidate | 0.0019551 | 0.001151 | 0.0008702 | 0.0011559 | 0.4450923 | 0.4432055 |
| `compiled/date-numeric/date-numeric/100` | 3 | parent | 0.0018493 | 0.0011416 | 0.0008831 | 0.0011447 | 0.477532 | 0.4762388 |
| `compiled/date-numeric/date-numeric/100` | 4 | candidate | 0.0019234 | 0.0011387 | 0.0016654 | 0.0012021 | 0.8658625 | 0.820196 |
| `compiled/date-numeric/date-numeric/100` | 5 | parent | 0.0018454 | 0.0011647 | 0.0016193 | 0.0011312 | 0.8774791 | 0.9034653 |
| `compiled/date-numeric/date-numeric/100` | 6 | candidate | 0.0017545 | 0.0011736 | 0.0008889 | 0.0011454 | 0.5066401 | 0.5191137 |
| `compiled/json/json/100` | 1 | parent | 0.0264923 | 0.0231659 | 0.0239378 | 0.0232215 | 0.9035758 | 0.9014123 |
| `compiled/json/json/100` | 2 | candidate | 0.0242966 | 0.023056 | 0.023735 | 0.023889 | 0.9768857 | 0.942822 |
| `compiled/json/json/100` | 3 | parent | 0.0261323 | 0.0238623 | 0.0233808 | 0.0229878 | 0.8947088 | 0.9287453 |
| `compiled/json/json/100` | 4 | candidate | 0.0269759 | 0.0230142 | 0.0232323 | 0.0232109 | 0.8612243 | 0.8539259 |
| `compiled/json/json/100` | 5 | parent | 0.0256933 | 0.0230805 | 0.0234487 | 0.0236376 | 0.9126387 | 0.8911293 |
| `compiled/json/json/100` | 6 | candidate | 0.026428 | 0.0230377 | 0.0247366 | 0.0231223 | 0.9359997 | 0.9325751 |
| `compiled/num-arrays/num-write/1000` | 1 | parent | 0.0067836 | 0.0026192 | 0.0060442 | 0.0026311 | 0.8910018 | 0.886972 |
| `compiled/num-arrays/num-write/1000` | 2 | candidate | 0.006425 | 0.0026037 | 0.0069165 | 0.0026335 | 1.076498 | 1.064317 |
| `compiled/num-arrays/num-write/1000` | 3 | parent | 0.0064476 | 0.0026202 | 0.0061199 | 0.0026273 | 0.9491749 | 0.9466098 |
| `compiled/num-arrays/num-write/1000` | 4 | candidate | 0.0064455 | 0.002635 | 0.0064399 | 0.0026083 | 0.9991312 | 1.009359 |
| `compiled/num-arrays/num-write/1000` | 5 | parent | 0.0064943 | 0.0026731 | 0.0068807 | 0.0026124 | 1.059498 | 1.084116 |
| `compiled/num-arrays/num-write/1000` | 6 | candidate | 0.0070212 | 0.0026125 | 0.0063415 | 0.0026101 | 0.9031932 | 0.9040237 |
| `compiled/object-keys/object-keys-numeric/10000` | 1 | parent | 3.626131 | 1.738224 | 2.894543 | 1.734827 | 0.7982456 | 0.7998084 |
| `compiled/object-keys/object-keys-numeric/10000` | 2 | candidate | 3.665429 | 1.711038 | 3.196472 | 1.751006 | 0.8720595 | 0.8521542 |
| `compiled/object-keys/object-keys-numeric/10000` | 3 | parent | 3.628487 | 1.709736 | 2.838749 | 1.722297 | 0.7823507 | 0.7766452 |
| `compiled/object-keys/object-keys-numeric/10000` | 4 | candidate | 3.583533 | 1.711823 | 3.615175 | 1.71002 | 1.00883 | 1.009894 |
| `compiled/object-keys/object-keys-numeric/10000` | 5 | parent | 3.309314 | 1.726884 | 3.806356 | 1.723841 | 1.150195 | 1.152225 |
| `compiled/object-keys/object-keys-numeric/10000` | 6 | candidate | 3.620264 | 1.719745 | 3.197857 | 1.723287 | 0.8833216 | 0.8815057 |
| `compiled/regex-replace/regex-replace/100` | 1 | parent | 0.0173256 | 0.0108142 | 0.0317726 | 0.0107532 | 1.833853 | 1.844256 |
| `compiled/regex-replace/regex-replace/100` | 2 | candidate | 0.0174259 | 0.0105654 | 0.0179814 | 0.0108066 | 1.031878 | 1.008847 |
| `compiled/regex-replace/regex-replace/100` | 3 | parent | 0.0178331 | 0.010643 | 0.0317344 | 0.0103584 | 1.779522 | 1.828415 |
| `compiled/regex-replace/regex-replace/100` | 4 | candidate | 0.0187042 | 0.0104009 | 0.0319349 | 0.0105918 | 1.707365 | 1.676593 |
| `compiled/regex-replace/regex-replace/100` | 5 | parent | 0.0177748 | 0.0109206 | 0.0327875 | 0.0104328 | 1.844606 | 1.930853 |
| `compiled/regex-replace/regex-replace/100` | 6 | candidate | 0.0183139 | 0.0109812 | 0.031752 | 0.0111368 | 1.733765 | 1.709541 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/2` | 1 | parent | 4.945315 | 1.73133 | 4.924705 | 1.852254 | 0.9958324 | 0.9308195 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/2` | 2 | candidate | 5.577874 | 1.285211 | 5.690885 | 1.652868 | 1.020261 | 0.7933179 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/2` | 3 | parent | 5.099473 | 1.547921 | 5.786173 | 1.681037 | 1.134661 | 1.04481 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/2` | 4 | candidate | 5.414382 | 1.721687 | 4.302416 | 1.810879 | 0.7946273 | 0.7554889 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/2` | 5 | parent | 5.276393 | 1.915421 | 5.211085 | 1.802007 | 0.9876225 | 1.049781 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/2` | 6 | candidate | 8.850171 | 1.986892 | 5.105302 | 2.075088 | 0.5768591 | 0.5523414 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/2` | 1 | parent | 4.794784 | 0.3750176 | 4.76346 | 0.3674899 | 0.9934671 | 1.013817 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/2` | 2 | candidate | 4.771851 | 0.3694713 | 4.688539 | 0.3668173 | 0.982541 | 0.9896499 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/2` | 3 | parent | 7.958829 | 0.3714031 | 4.646941 | 0.3692235 | 0.5838725 | 0.5873192 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/2` | 4 | candidate | 9.70619 | 0.3673543 | 9.737219 | 0.3666127 | 1.003197 | 1.005226 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/2` | 5 | parent | 7.732308 | 0.370109 | 4.653526 | 0.366712 | 0.6018289 | 0.6074039 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/2` | 6 | candidate | 4.56245 | 0.4307211 | 4.654609 | 0.3651278 | 1.020199 | 1.203473 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/1000` | 1 | parent | 1.235046 | 0.5043119 | 1.038467 | 0.4859702 | 0.8408327 | 0.8725678 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/1000` | 2 | candidate | 1.029013 | 0.4769347 | 1.128338 | 0.4903343 | 1.096524 | 1.066559 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/1000` | 3 | parent | 1.028631 | 0.4812151 | 0.998293 | 0.4796019 | 0.9705062 | 0.9737707 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/1000` | 4 | candidate | 1.060541 | 0.4976131 | 1.139574 | 0.4747997 | 1.074521 | 1.12615 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/1000` | 5 | parent | 1.150525 | 0.4923618 | 1.024238 | 0.4724344 | 0.890235 | 0.9277853 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/1000` | 6 | candidate | 1.120846 | 0.4824444 | 1.052279 | 0.4702087 | 0.9388254 | 0.9632554 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 1 | parent | 0.8093916 | 0.0003878 | 2.259596 | 0.000387 | 2.791722 | 2.797493 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 2 | candidate | 0.7504665 | 0.0003896 | 0.6791271 | 0.0003885 | 0.9049399 | 0.9075022 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 3 | parent | 0.7397613 | 0.000397 | 0.6935584 | 0.0004006 | 0.9375435 | 0.9291182 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 4 | candidate | 0.8727721 | 0.0003866 | 0.6835264 | 0.0003866 | 0.7831671 | 0.7831671 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 5 | parent | 1.766143 | 0.0003873 | 0.6726913 | 0.0003867 | 0.3808816 | 0.3814726 |
| `interpreter/arithmetic-loop/bounded-arithmetic/1000` | 6 | candidate | 0.7940783 | 0.0003856 | 0.7127922 | 0.0003871 | 0.8976347 | 0.8941563 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 1 | parent | 9.471744 | 0.0059193 | 8.582006 | 0.00589 | 0.906064 | 0.9105712 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 2 | candidate | 8.836297 | 0.0058946 | 9.161855 | 0.0058695 | 1.036843 | 1.041277 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 3 | parent | 9.150427 | 0.0058668 | 10.00991 | 0.0060873 | 1.093928 | 1.054302 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 4 | candidate | 9.438578 | 0.0058556 | 22.71849 | 0.0058699 | 2.406982 | 2.401118 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 5 | parent | 8.666411 | 0.0059658 | 8.839506 | 0.0059356 | 1.019973 | 1.025163 |
| `interpreter/arithmetic-loop/bounded-arithmetic/10000` | 6 | candidate | 8.873562 | 0.0058841 | 8.387061 | 0.0058894 | 0.9451741 | 0.9443236 |
| `interpreter/array-includes/array-includes/10000` | 1 | parent | 40.28263 | 0.6617172 | 38.86158 | 0.6622744 | 0.964723 | 0.9639113 |
| `interpreter/array-includes/array-includes/10000` | 2 | candidate | 37.52089 | 0.8035283 | 38.44577 | 0.6820709 | 1.02465 | 1.207111 |
| `interpreter/array-includes/array-includes/10000` | 3 | parent | 30.57409 | 0.6612896 | 27.39402 | 0.661398 | 0.895988 | 0.8958412 |
| `interpreter/array-includes/array-includes/10000` | 4 | candidate | 33.44232 | 0.6623789 | 27.5488 | 0.6621289 | 0.8237705 | 0.8240816 |
| `interpreter/array-includes/array-includes/10000` | 5 | parent | 33.59054 | 0.668752 | 31.0973 | 0.6974884 | 0.9257754 | 0.8876336 |
| `interpreter/array-includes/array-includes/10000` | 6 | candidate | 38.64305 | 0.6626407 | 41.92072 | 0.6652292 | 1.084819 | 1.080598 |
| `interpreter/array-queue/array-shift-drain/1000` | 1 | parent | 5.697028 | 0.0464515 | 5.692832 | 0.0452997 | 0.9992634 | 1.024671 |
| `interpreter/array-queue/array-shift-drain/1000` | 2 | candidate | 5.026365 | 0.0451089 | 5.46022 | 0.0453825 | 1.086316 | 1.079767 |
| `interpreter/array-queue/array-shift-drain/1000` | 3 | parent | 4.633745 | 0.0450085 | 5.010457 | 0.0450825 | 1.081298 | 1.079523 |
| `interpreter/array-queue/array-shift-drain/1000` | 4 | candidate | 5.395868 | 0.0465721 | 6.02909 | 0.0449054 | 1.117353 | 1.158825 |
| `interpreter/array-queue/array-shift-drain/1000` | 5 | parent | 4.854095 | 0.0444767 | 5.011292 | 0.0459404 | 1.032384 | 0.9994917 |
| `interpreter/array-queue/array-shift-drain/1000` | 6 | candidate | 9.617503 | 0.0452024 | 5.478135 | 0.0458832 | 0.5696005 | 0.5611489 |
| `interpreter/array-queue/array-unshift-build/1000` | 1 | parent | 2.685867 | 0.0521433 | 3.464908 | 0.0523939 | 1.290052 | 1.283882 |
| `interpreter/array-queue/array-unshift-build/1000` | 2 | candidate | 2.785637 | 0.0521598 | 2.728906 | 0.0536253 | 0.9796346 | 0.9528626 |
| `interpreter/array-queue/array-unshift-build/1000` | 3 | parent | 2.291191 | 0.0534547 | 3.415282 | 0.0518796 | 1.490614 | 1.53587 |
| `interpreter/array-queue/array-unshift-build/1000` | 4 | candidate | 2.756673 | 0.0521957 | 2.312257 | 0.0519959 | 0.8387852 | 0.8420083 |
| `interpreter/array-queue/array-unshift-build/1000` | 5 | parent | 2.858508 | 0.0518726 | 2.837252 | 0.0536491 | 0.9925641 | 0.959697 |
| `interpreter/array-queue/array-unshift-build/1000` | 6 | candidate | 2.25861 | 0.0518508 | 2.807697 | 0.0522859 | 1.243109 | 1.232764 |
| `interpreter/async-promises/async-function-calls/10` | 1 | parent | 0.1395919 | 0.0003303 | 0.160598 | 0.0003138 | 1.150482 | 1.210976 |
| `interpreter/async-promises/async-function-calls/10` | 2 | candidate | 0.1421241 | 0.0003184 | 0.1346605 | 0.0003282 | 0.9474853 | 0.9191936 |
| `interpreter/async-promises/async-function-calls/10` | 3 | parent | 0.1330401 | 0.0003392 | 0.1525889 | 0.0003163 | 1.146939 | 1.229977 |
| `interpreter/async-promises/async-function-calls/10` | 4 | candidate | 0.1420595 | 0.0003158 | 0.1556868 | 0.0003131 | 1.095927 | 1.105377 |
| `interpreter/async-promises/async-function-calls/10` | 5 | parent | 0.1395181 | 0.0003446 | 0.1304708 | 0.0003399 | 0.9351532 | 0.9480841 |
| `interpreter/async-promises/async-function-calls/10` | 6 | candidate | 0.1492525 | 0.0003191 | 0.1351668 | 0.0003154 | 0.905625 | 0.916249 |
| `interpreter/exceptions/error-first-stack-read-every-1024/100000` | 1 | parent | 78.71541 | 0.8028166 | 63.67176 | 0.7693149 | 0.8088856 | 0.8441105 |
| `interpreter/exceptions/error-first-stack-read-every-1024/100000` | 2 | candidate | 69.64935 | 0.7927647 | 64.09705 | 0.7677276 | 0.9202821 | 0.9502943 |
| `interpreter/exceptions/error-first-stack-read-every-1024/100000` | 3 | parent | 71.39838 | 0.7715359 | 82.52045 | 0.7683452 | 1.155775 | 1.160574 |
| `interpreter/exceptions/error-first-stack-read-every-1024/100000` | 4 | candidate | 54.08687 | 0.7708738 | 59.28581 | 0.7723574 | 1.096122 | 1.094016 |
| `interpreter/exceptions/error-first-stack-read-every-1024/100000` | 5 | parent | 79.0304 | 0.7762039 | 59.34278 | 0.7635246 | 0.7508854 | 0.7633548 |
| `interpreter/exceptions/error-first-stack-read-every-1024/100000` | 6 | candidate | 78.52401 | 0.7922589 | 76.73101 | 0.7849766 | 0.9771662 | 0.9862315 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 1 | parent | 64.75496 | 0.8100562 | 64.77939 | 0.806085 | 1.000377 | 1.005306 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 2 | candidate | 54.31139 | 0.7761363 | 54.31086 | 0.7862 | 0.9999903 | 0.98719 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 3 | parent | 60.22711 | 0.8252291 | 63.64964 | 0.809943 | 1.056827 | 1.076773 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 4 | candidate | 80.55036 | 0.8049545 | 55.32009 | 0.7758242 | 0.6867764 | 0.7125632 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 5 | parent | 70.39119 | 0.8079675 | 52.7221 | 0.7847214 | 0.7489872 | 0.7711748 |
| `interpreter/exceptions/error-repeated-stack-read-every-1024/100000` | 6 | candidate | 71.20928 | 0.7781718 | 55.61695 | 0.8068411 | 0.7810352 | 0.7532829 |
| `interpreter/fibonacci/fibonacci/10` | 1 | parent | 0.3236345 | 0.0003389 | 0.4737024 | 0.0003384 | 1.463696 | 1.465858 |
| `interpreter/fibonacci/fibonacci/10` | 2 | candidate | 0.5628574 | 0.0003389 | 0.2072482 | 0.0003394 | 0.3682073 | 0.3676649 |
| `interpreter/fibonacci/fibonacci/10` | 3 | parent | 0.5814986 | 0.0003384 | 0.2268191 | 0.0003375 | 0.3900596 | 0.3910997 |
| `interpreter/fibonacci/fibonacci/10` | 4 | candidate | 0.4262851 | 0.0003397 | 0.2214693 | 0.0003511 | 0.5195333 | 0.5026644 |
| `interpreter/fibonacci/fibonacci/10` | 5 | parent | 0.3216108 | 0.0003381 | 0.2377338 | 0.0003408 | 0.7391972 | 0.7333409 |
| `interpreter/fibonacci/fibonacci/10` | 6 | candidate | 0.5581888 | 0.0003518 | 0.2512607 | 0.0003383 | 0.4501357 | 0.4680985 |
| `interpreter/map-set/map-iteration/100` | 1 | parent | 0.6247504 | 0.0016564 | 0.6413684 | 0.0016534 | 1.026599 | 1.028462 |
| `interpreter/map-set/map-iteration/100` | 2 | candidate | 0.6457464 | 0.0016917 | 0.6282304 | 0.0016629 | 0.9728748 | 0.9897242 |
| `interpreter/map-set/map-iteration/100` | 3 | parent | 0.6661403 | 0.0016834 | 0.6342355 | 0.0016651 | 0.952105 | 0.9625689 |
| `interpreter/map-set/map-iteration/100` | 4 | candidate | 0.6424889 | 0.0016654 | 0.6397814 | 0.0016636 | 0.9957859 | 0.9968634 |
| `interpreter/map-set/map-iteration/100` | 5 | parent | 0.7188237 | 0.0016776 | 0.6559987 | 0.0016663 | 0.9126003 | 0.9187891 |
| `interpreter/map-set/map-iteration/100` | 6 | candidate | 0.6021147 | 0.0017208 | 0.644526 | 0.0016907 | 1.070437 | 1.089495 |
| `interpreter/map-set/map-operations/100` | 1 | parent | 1.513092 | 0.0018402 | 1.346476 | 0.0018374 | 0.8898837 | 0.8912398 |
| `interpreter/map-set/map-operations/100` | 2 | candidate | 1.351865 | 0.0018463 | 1.135001 | 0.0018509 | 0.8395815 | 0.8374949 |
| `interpreter/map-set/map-operations/100` | 3 | parent | 1.302067 | 0.0019345 | 1.432418 | 0.0018498 | 1.100111 | 1.150484 |
| `interpreter/map-set/map-operations/100` | 4 | candidate | 1.451174 | 0.0018358 | 1.299842 | 0.0018642 | 0.8957173 | 0.8820716 |
| `interpreter/map-set/map-operations/100` | 5 | parent | 1.196015 | 0.001849 | 1.431687 | 0.0023408 | 1.197047 | 0.9455484 |
| `interpreter/map-set/map-operations/100` | 6 | candidate | 1.711202 | 0.0018298 | 0.9938778 | 0.0018334 | 0.5808069 | 0.5796665 |
| `interpreter/object-destructure-materialized-controls/object-materialized-direct/10000` | 1 | parent | 8.626797 | 0.0031515 | 8.408025 | 0.0031422 | 0.9746404 | 0.9775251 |
| `interpreter/object-destructure-materialized-controls/object-materialized-direct/10000` | 2 | candidate | 9.741471 | 0.0031435 | 9.759487 | 0.0032652 | 1.001849 | 0.9645087 |
| `interpreter/object-destructure-materialized-controls/object-materialized-direct/10000` | 3 | parent | 7.910626 | 0.0031345 | 8.394197 | 0.0031817 | 1.061129 | 1.045388 |
| `interpreter/object-destructure-materialized-controls/object-materialized-direct/10000` | 4 | candidate | 8.369628 | 0.003137 | 8.181276 | 0.0031377 | 0.9774958 | 0.9772777 |
| `interpreter/object-destructure-materialized-controls/object-materialized-direct/10000` | 5 | parent | 8.352819 | 0.0031239 | 9.419234 | 0.0031534 | 1.127671 | 1.117122 |
| `interpreter/object-destructure-materialized-controls/object-materialized-direct/10000` | 6 | candidate | 7.70041 | 0.003131 | 8.620591 | 0.0031457 | 1.119498 | 1.114266 |
| `interpreter/object-destructure-materialized-controls/object-materialized-hoisted/10000` | 1 | parent | 6.007106 | 0.0031307 | 6.163594 | 0.0031423 | 1.02605 | 1.022263 |
| `interpreter/object-destructure-materialized-controls/object-materialized-hoisted/10000` | 2 | candidate | 15.60409 | 0.0031371 | 6.016806 | 0.0031495 | 0.3855915 | 0.3840733 |
| `interpreter/object-destructure-materialized-controls/object-materialized-hoisted/10000` | 3 | parent | 5.567209 | 0.0031428 | 13.05814 | 0.0032953 | 2.345546 | 2.236998 |
| `interpreter/object-destructure-materialized-controls/object-materialized-hoisted/10000` | 4 | candidate | 6.006378 | 0.0031378 | 5.909559 | 0.0032338 | 0.9838806 | 0.9546727 |
| `interpreter/object-destructure-materialized-controls/object-materialized-hoisted/10000` | 5 | parent | 4.932008 | 0.00318 | 4.85756 | 0.0032341 | 0.984905 | 0.9684295 |
| `interpreter/object-destructure-materialized-controls/object-materialized-hoisted/10000` | 6 | candidate | 14.38611 | 0.0031803 | 4.110956 | 0.003152 | 0.2857587 | 0.2883244 |
| `interpreter/regex/regex/100` | 1 | parent | 0.1748456 | 0.0178227 | 0.1729991 | 0.0177718 | 0.9894393 | 0.9922731 |
| `interpreter/regex/regex/100` | 2 | candidate | 0.1899184 | 0.0177446 | 0.2308839 | 0.0177681 | 1.215701 | 1.214093 |
| `interpreter/regex/regex/100` | 3 | parent | 0.2294217 | 0.017837 | 0.2226485 | 0.0176622 | 0.9704771 | 0.9800817 |
| `interpreter/regex/regex/100` | 4 | candidate | 0.1674977 | 0.0178247 | 0.1933234 | 0.0178812 | 1.154185 | 1.150538 |
| `interpreter/regex/regex/100` | 5 | parent | 0.2032575 | 0.019352 | 0.2428375 | 0.0206055 | 1.194728 | 1.122049 |
| `interpreter/regex/regex/100` | 6 | candidate | 0.3338656 | 0.0184945 | 0.2286748 | 0.0218635 | 0.6849307 | 0.5793881 |
| `interpreter/string-intrinsics/string-indexof/100` | 1 | parent | 0.5105866 | 0.0016088 | 0.4940456 | 0.0017225 | 0.9676039 | 0.9037336 |
| `interpreter/string-intrinsics/string-indexof/100` | 2 | candidate | 0.5085378 | 0.0016621 | 0.4695116 | 0.0016746 | 0.923258 | 0.9163664 |
| `interpreter/string-intrinsics/string-indexof/100` | 3 | parent | 0.3414102 | 0.0016546 | 0.3247457 | 0.0016303 | 0.9511892 | 0.9653669 |
| `interpreter/string-intrinsics/string-indexof/100` | 4 | candidate | 0.3973862 | 0.001675 | 0.4604874 | 0.0017122 | 1.158791 | 1.133614 |
| `interpreter/string-intrinsics/string-indexof/100` | 5 | parent | 0.3906281 | 0.0016616 | 0.47946 | 0.0016166 | 1.227408 | 1.261574 |
| `interpreter/string-intrinsics/string-indexof/100` | 6 | candidate | 0.3716788 | 0.0016596 | 0.5281894 | 0.0016168 | 1.421091 | 1.45871 |

## Longer-budget controls

Parent `0333486bff28be27964a9ab2b7d7733af25c391c` and candidate `379b6de386f73b68ca10d6ec09bea842649e2e5f` used the same v3 sources, 1,500 ms warm-up cap, and 800 ms sample target. Each case ran in 4 alternating pairs of fresh processes. Each SharpTS process was followed by its own Node control. Times are in ms. Each summary time is the median of the per-process means. The raw ratio is candidate / parent. The adjusted ratio is (candidate / its Node control) / (parent / its Node control). Ratio columns summarize the within-pair ratios by median. Direction counts are slower / faster / tied.

| Mode / family / case / n | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted | Raw direction | Adjusted direction |
|---|---:|---:|---:|---:|---:|---:|---|---|
| `compiled/regex-replace/regex-replace/100` | 0.0202608 | 0.0238902 | 0.02124755 | 0.0237801 | 1.040031 | 1.02842 | 3/1/0 | 2/2/0 |
| `compiled/num-arrays/num-write/1000` | 0.00700985 | 0.0052615 | 0.00698345 | 0.00526355 | 0.9983645 | 1.01656 | 2/2/0 | 3/1/0 |

### Longer-budget launch means and ratios

| Case | Round | First build | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| `compiled/regex-replace/regex-replace/100` | 1 | parent | 0.0199894 | 0.0237489 | 0.0201192 | 0.0249182 | 1.006493 | 0.9592632 |
| `compiled/regex-replace/regex-replace/100` | 2 | candidate | 0.0205322 | 0.0248641 | 0.0224729 | 0.02408 | 1.09452 | 1.13016 |
| `compiled/regex-replace/regex-replace/100` | 3 | parent | 0.0238708 | 0.0237751 | 0.0214231 | 0.0233778 | 0.8974605 | 0.9127126 |
| `compiled/regex-replace/regex-replace/100` | 4 | candidate | 0.019628 | 0.0240053 | 0.021072 | 0.0234802 | 1.073568 | 1.097577 |
| `compiled/num-arrays/num-write/1000` | 1 | parent | 0.0068483 | 0.0054112 | 0.0073079 | 0.0052798 | 1.067112 | 1.093669 |
| `compiled/num-arrays/num-write/1000` | 2 | candidate | 0.0072682 | 0.005065 | 0.0068922 | 0.0053609 | 0.9482678 | 0.8959272 |
| `compiled/num-arrays/num-write/1000` | 3 | parent | 0.0071714 | 0.0053118 | 0.0069996 | 0.0050856 | 0.9760437 | 1.019457 |
| `compiled/num-arrays/num-write/1000` | 4 | candidate | 0.0068261 | 0.0052112 | 0.0069673 | 0.0052473 | 1.020685 | 1.013663 |
