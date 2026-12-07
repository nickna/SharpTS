# Isolated outlier replays

Parent `44251ba738da55aba92c501cad16f74cb897f745` and candidate `95f46221b43e27504e24933c14af669f42fd9728` used the same v3 sources, 100 ms warm-up cap, and 300 ms sample target. Each case ran in 6 alternating pairs of fresh processes. Each SharpTS process was followed by its own Node control. Times are in ms. Each summary time is the median of the per-process means. The raw ratio is candidate / parent. The adjusted ratio is (candidate / its Node control) / (parent / its Node control). Ratio columns summarize the within-pair ratios by median. Direction counts are slower / faster / tied.

## Selection and full-family comparison

The screen compares the medians of three unfiltered launches on each build. An entry qualified when the raw candidate/parent time exceeded 1.15 and the ratio adjusted by the corresponding suite's Node median exceeded 1.10. The other entries are the three interpreter cases more than 5% slower in the August cohort comparison against the parent, and the two release controls requested in #3911.

| Mode / family / case / n | Selected by | Full-suite ratio | Full-suite adjusted | Isolated paired ratio | Isolated adjusted |
|---|---|---:|---:|---:|---:|
| `compiled/array-queue/array-shift-drain/10000` | control | 1.111 | 1.009 | 0.983 | 0.992 |
| `compiled/count-primes/count-primes/10000` | matrix | 1.344 | 1.254 | 1.021 | 1.022 |
| `compiled/custom-iterator-dynamic-control/custom-iterator-dynamic-control/10000` | matrix | 1.278 | 1.130 | 1.090 | 1.062 |
| `compiled/int-arrays/accumulate/1000000` | matrix | 1.186 | 1.110 | 0.993 | 1.030 |
| `compiled/int-arrays/int32-kernel/1000000` | matrix | 1.368 | 1.217 | 1.015 | 1.013 |
| `compiled/object-destructure/object-destructure-varying/10000` | matrix | 1.253 | 1.184 | 1.384 | 1.392 |
| `compiled/object-spread/object-spread-escape/100000` | control | 1.057 | 1.080 | 0.986 | 1.008 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/1` | matrix | 1.304 | 1.220 | 1.024 | 1.046 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/4` | matrix | 2.309 | 2.067 | 0.830 | 0.827 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/100` | matrix | 1.195 | 1.111 | 0.935 | 0.963 |
| `interpreter/binary-trees/binary-trees/8` | matrix | 1.411 | 1.362 | 0.756 | 0.744 |
| `interpreter/callback-control/empty-callback/0` | matrix | 1.166 | 1.166 | 0.970 | 0.970 |
| `interpreter/classes/class-field-reuse/1000` | matrix | 1.695 | 1.599 | 1.001 | 1.071 |
| `interpreter/classes/class-method-reuse/1000` | matrix | 1.632 | 1.549 | 0.895 | 0.910 |
| `interpreter/closures/closures/1000` | matrix | 1.408 | 1.374 | 0.664 | 0.666 |
| `interpreter/count-primes/count-primes/1000` | matrix | 1.514 | 1.431 | 1.105 | 1.074 |
| `interpreter/date-numeric/date-numeric/100` | matrix, cohort | 1.328 | 1.254 | 1.006 | 1.013 |
| `interpreter/factorial/factorial/10` | matrix | 1.663 | 1.530 | 1.013 | 0.887 |
| `interpreter/factorial/factorial/20` | matrix | 2.491 | 2.353 | 1.064 | 1.045 |
| `interpreter/language-hot-paths/numeric-compound/1000` | matrix | 1.671 | 1.558 | 1.087 | 1.070 |
| `interpreter/math-min-max/math-max-one/100` | matrix | 2.931 | 2.732 | 0.918 | 0.932 |
| `interpreter/math-min-max/math-min-two/100` | matrix | 1.174 | 1.125 | 1.092 | 1.015 |
| `interpreter/object-keys/object-keys-exact/10000` | matrix | 1.159 | 1.127 | 0.988 | 0.999 |
| `interpreter/object-keys/object-keys-numeric/100000` | cohort | 1.096 | 1.044 | 0.816 | 0.796 |
| `interpreter/objects/objects/1000` | matrix | 1.473 | 1.384 | 0.983 | 1.011 |
| `interpreter/regex-validator/regex-validator/100` | matrix | 1.167 | 1.131 | 0.981 | 0.978 |
| `interpreter/regex-validator/regex-validator/10000` | cohort | 1.098 | 1.053 | 0.984 | 0.995 |
| `interpreter/sort/sort/1000` | matrix | 1.178 | 1.114 | 1.068 | 1.039 |
| `interpreter/worker-message-port-throughput/worker-message-port-from-worker/100` | matrix | 1.398 | 1.300 | 0.949 | 0.968 |

## Isolated launch summaries

| Mode / family / case / n | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted | Raw direction | Adjusted direction |
|---|---:|---:|---:|---:|---:|---:|---|---|
| `compiled/array-queue/array-shift-drain/10000` | 0.1449598 | 0.5122701 | 0.1411563 | 0.5115985 | 0.9827311 | 0.9924785 | 3/3/0 | 3/3/0 |
| `compiled/count-primes/count-primes/10000` | 0.02013235 | 0.03899 | 0.02075635 | 0.0386517 | 1.021222 | 1.021676 | 3/3/0 | 3/3/0 |
| `compiled/custom-iterator-dynamic-control/custom-iterator-dynamic-control/10000` | 1.159897 | 0.02990495 | 1.254733 | 0.0308882 | 1.090459 | 1.062247 | 4/2/0 | 5/1/0 |
| `compiled/int-arrays/accumulate/1000000` | 3.695621 | 5.754659 | 3.64688 | 5.729635 | 0.9932318 | 1.029692 | 2/4/0 | 4/2/0 |
| `compiled/int-arrays/int32-kernel/1000000` | 2.503566 | 3.287521 | 2.551101 | 3.247158 | 1.015313 | 1.01328 | 4/2/0 | 3/3/0 |
| `compiled/object-destructure/object-destructure-varying/10000` | 0.05213035 | 0.00935725 | 0.0735104 | 0.00938245 | 1.384405 | 1.392281 | 6/0/0 | 6/0/0 |
| `compiled/object-spread/object-spread-escape/100000` | 1.23269 | 1.160252 | 1.199494 | 1.129781 | 0.9859628 | 1.007582 | 3/3/0 | 3/3/0 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/1` | 3.385411 | 0.7355391 | 3.462941 | 0.7353608 | 1.023689 | 1.045577 | 4/2/0 | 5/1/0 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/4` | 4.004904 | 0.2458848 | 3.052102 | 0.2459229 | 0.8301231 | 0.8274804 | 2/4/0 | 2/4/0 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/100` | 0.1538618 | 0.07530915 | 0.1425193 | 0.0735277 | 0.9348631 | 0.9629038 | 1/5/0 | 3/3/0 |
| `interpreter/binary-trees/binary-trees/8` | 6.432213 | 0.0039493 | 4.955973 | 0.00405065 | 0.7560464 | 0.7438212 | 0/6/0 | 0/6/0 |
| `interpreter/callback-control/empty-callback/0` | 0.003991 | 3e-07 | 0.00398675 | 3e-07 | 0.9701862 | 0.9701862 | 2/4/0 | 2/4/0 |
| `interpreter/classes/class-field-reuse/1000` | 3.59825 | 0.0004931 | 3.890342 | 0.00047865 | 1.000811 | 1.071177 | 3/3/0 | 4/2/0 |
| `interpreter/classes/class-method-reuse/1000` | 8.680396 | 0.0004785 | 7.697818 | 0.0004786 | 0.8948806 | 0.9097995 | 2/4/0 | 1/5/0 |
| `interpreter/closures/closures/1000` | 6.618398 | 0.00828565 | 5.02016 | 0.00830565 | 0.6636365 | 0.6661622 | 1/5/0 | 1/5/0 |
| `interpreter/count-primes/count-primes/1000` | 7.552774 | 0.00324495 | 9.10391 | 0.0032768 | 1.104752 | 1.074039 | 4/2/0 | 3/3/0 |
| `interpreter/date-numeric/date-numeric/100` | 0.45342 | 0.0012329 | 0.4423031 | 0.0012207 | 1.005614 | 1.01251 | 3/3/0 | 3/3/0 |
| `interpreter/factorial/factorial/10` | 0.0242832 | 5.3e-06 | 0.02433155 | 5.55e-06 | 1.012772 | 0.8870451 | 4/2/0 | 2/4/0 |
| `interpreter/factorial/factorial/20` | 0.05133655 | 8.4e-06 | 0.05102 | 8.65e-06 | 1.063977 | 1.045143 | 4/2/0 | 4/2/0 |
| `interpreter/language-hot-paths/numeric-compound/1000` | 2.511417 | 0.0003839 | 2.639263 | 0.00038515 | 1.086937 | 1.069941 | 4/2/0 | 3/3/0 |
| `interpreter/math-min-max/math-max-one/100` | 0.4971805 | 5.185e-05 | 0.4586646 | 5.145e-05 | 0.9179484 | 0.9320909 | 2/4/0 | 2/4/0 |
| `interpreter/math-min-max/math-min-two/100` | 0.6605585 | 0.0001548 | 0.6543745 | 0.0001583 | 1.092022 | 1.014908 | 4/2/0 | 3/3/0 |
| `interpreter/object-keys/object-keys-exact/10000` | 76.24384 | 0.0811707 | 78.98909 | 0.0812869 | 0.9883326 | 0.9992671 | 3/3/0 | 3/3/0 |
| `interpreter/object-keys/object-keys-numeric/100000` | 450.5733 | 22.79911 | 369.1241 | 22.8133 | 0.8157306 | 0.7960564 | 0/6/0 | 0/6/0 |
| `interpreter/objects/objects/1000` | 5.734323 | 0.00076275 | 5.156132 | 0.00076745 | 0.9832962 | 1.011171 | 3/3/0 | 3/3/0 |
| `interpreter/regex-validator/regex-validator/100` | 1.193209 | 0.00199435 | 1.18012 | 0.00200245 | 0.980949 | 0.9781606 | 2/4/0 | 2/4/0 |
| `interpreter/regex-validator/regex-validator/10000` | 86.36086 | 0.1972731 | 85.12451 | 0.2001397 | 0.9843722 | 0.9948196 | 3/3/0 | 3/3/0 |
| `interpreter/sort/sort/1000` | 1.576408 | 0.2871578 | 1.513666 | 0.2825696 | 1.068251 | 1.03864 | 3/3/0 | 3/3/0 |
| `interpreter/worker-message-port-throughput/worker-message-port-from-worker/100` | 1.837011 | 0.08851415 | 1.644569 | 0.08644225 | 0.9492985 | 0.9683267 | 1/5/0 | 1/5/0 |

## Individual launch means and within-pair ratios

| Case | Round | First build | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| `compiled/array-queue/array-shift-drain/10000` | 1 | parent | 0.1439 | 0.5067738 | 0.1454403 | 0.5111083 | 1.010704 | 1.002133 |
| `compiled/array-queue/array-shift-drain/10000` | 2 | candidate | 0.1415416 | 0.5064101 | 0.1485264 | 0.506148 | 1.049348 | 1.049891 |
| `compiled/array-queue/array-shift-drain/10000` | 3 | parent | 0.1408448 | 0.5377147 | 0.1421861 | 0.5181683 | 1.009523 | 1.047605 |
| `compiled/array-queue/array-shift-drain/10000` | 4 | candidate | 0.1554908 | 0.5137505 | 0.1389066 | 0.5120888 | 0.8933429 | 0.8962417 |
| `compiled/array-queue/array-shift-drain/10000` | 5 | parent | 0.1465851 | 0.5213892 | 0.1401264 | 0.5071264 | 0.9559389 | 0.9828244 |
| `compiled/array-queue/array-shift-drain/10000` | 6 | candidate | 0.1460196 | 0.5107898 | 0.139063 | 0.5132481 | 0.9523585 | 0.9477969 |
| `compiled/count-primes/count-primes/10000` | 1 | parent | 0.0221745 | 0.0393434 | 0.0198889 | 0.0386426 | 0.8969266 | 0.9131928 |
| `compiled/count-primes/count-primes/10000` | 2 | candidate | 0.0206891 | 0.0386903 | 0.0206023 | 0.0386749 | 0.9958046 | 0.9962011 |
| `compiled/count-primes/count-primes/10000` | 3 | parent | 0.0175791 | 0.0392897 | 0.0226064 | 0.0391774 | 1.285982 | 1.289668 |
| `compiled/count-primes/count-primes/10000` | 4 | candidate | 0.0196074 | 0.0393913 | 0.0218076 | 0.038634 | 1.112213 | 1.134014 |
| `compiled/count-primes/count-primes/10000` | 5 | parent | 0.0202861 | 0.0381567 | 0.0173646 | 0.0386608 | 0.8559851 | 0.8448239 |
| `compiled/count-primes/count-primes/10000` | 6 | candidate | 0.0199786 | 0.0384666 | 0.0209104 | 0.0384478 | 1.04664 | 1.047152 |
| `compiled/custom-iterator-dynamic-control/custom-iterator-dynamic-control/10000` | 1 | parent | 1.327677 | 0.0294986 | 1.311723 | 0.0346625 | 0.9879829 | 0.8407966 |
| `compiled/custom-iterator-dynamic-control/custom-iterator-dynamic-control/10000` | 2 | candidate | 1.134104 | 0.0299222 | 1.212763 | 0.0310713 | 1.069358 | 1.02981 |
| `compiled/custom-iterator-dynamic-control/custom-iterator-dynamic-control/10000` | 3 | parent | 0.8833215 | 0.0298877 | 1.204524 | 0.0307051 | 1.36363 | 1.327329 |
| `compiled/custom-iterator-dynamic-control/custom-iterator-dynamic-control/10000` | 4 | candidate | 1.310136 | 0.0309766 | 1.296702 | 0.0304114 | 0.9897465 | 1.008141 |
| `compiled/custom-iterator-dynamic-control/custom-iterator-dynamic-control/10000` | 5 | parent | 1.185689 | 0.0294538 | 1.317965 | 0.0299079 | 1.11156 | 1.094683 |
| `compiled/custom-iterator-dynamic-control/custom-iterator-dynamic-control/10000` | 6 | candidate | 0.9931743 | 0.0303768 | 1.177449 | 0.0311925 | 1.185541 | 1.154538 |
| `compiled/int-arrays/accumulate/1000000` | 1 | parent | 3.624635 | 6.177174 | 3.61657 | 5.727343 | 0.997775 | 1.076141 |
| `compiled/int-arrays/accumulate/1000000` | 2 | candidate | 3.705922 | 6.364413 | 3.530511 | 5.876927 | 0.9526673 | 1.03169 |
| `compiled/int-arrays/accumulate/1000000` | 3 | parent | 3.721673 | 5.709343 | 3.766071 | 5.621763 | 1.01193 | 1.027694 |
| `compiled/int-arrays/accumulate/1000000` | 4 | candidate | 3.69279 | 5.616876 | 3.651019 | 5.662048 | 0.9886885 | 0.9808007 |
| `compiled/int-arrays/accumulate/1000000` | 5 | parent | 3.698452 | 5.698075 | 3.642741 | 5.731926 | 0.9849366 | 0.9791198 |
| `compiled/int-arrays/accumulate/1000000` | 6 | candidate | 3.588073 | 5.799975 | 3.903501 | 5.7747 | 1.08791 | 1.092672 |
| `compiled/int-arrays/int32-kernel/1000000` | 1 | parent | 2.476009 | 3.304778 | 2.58402 | 3.261202 | 1.043623 | 1.057568 |
| `compiled/int-arrays/int32-kernel/1000000` | 2 | candidate | 2.453231 | 3.171209 | 2.470406 | 3.430766 | 1.007001 | 0.9308157 |
| `compiled/int-arrays/int32-kernel/1000000` | 3 | parent | 2.551346 | 3.301547 | 2.518182 | 3.291051 | 0.9870016 | 0.9901495 |
| `compiled/int-arrays/int32-kernel/1000000` | 4 | candidate | 2.476843 | 3.396927 | 2.60026 | 3.166232 | 1.049829 | 1.12632 |
| `compiled/int-arrays/int32-kernel/1000000` | 5 | parent | 2.53029 | 3.227812 | 2.465744 | 3.201133 | 0.9744908 | 0.9826124 |
| `compiled/int-arrays/int32-kernel/1000000` | 6 | candidate | 2.54546 | 3.273495 | 2.605597 | 3.233114 | 1.023625 | 1.03641 |
| `compiled/object-destructure/object-destructure-varying/10000` | 1 | parent | 0.0539239 | 0.0092436 | 0.0733826 | 0.0094048 | 1.360855 | 1.33753 |
| `compiled/object-destructure/object-destructure-varying/10000` | 2 | candidate | 0.0521199 | 0.0094565 | 0.0771618 | 0.0093698 | 1.480467 | 1.494166 |
| `compiled/object-destructure/object-destructure-varying/10000` | 3 | parent | 0.0507747 | 0.009258 | 0.0736089 | 0.0094787 | 1.449716 | 1.415961 |
| `compiled/object-destructure/object-destructure-varying/10000` | 4 | candidate | 0.0521408 | 0.0096497 | 0.0734119 | 0.0092888 | 1.407955 | 1.462659 |
| `compiled/object-destructure/object-destructure-varying/10000` | 5 | parent | 0.0520059 | 0.0096018 | 0.0685275 | 0.0092446 | 1.317687 | 1.368601 |
| `compiled/object-destructure/object-destructure-varying/10000` | 6 | candidate | 0.0553949 | 0.0092478 | 0.0750292 | 0.0093951 | 1.354442 | 1.333207 |
| `compiled/object-spread/object-spread-escape/100000` | 1 | parent | 1.229791 | 1.117932 | 1.169666 | 1.138939 | 0.95111 | 0.9335674 |
| `compiled/object-spread/object-spread-escape/100000` | 2 | candidate | 1.235588 | 1.148342 | 1.197606 | 1.126797 | 0.9692596 | 0.987792 |
| `compiled/object-spread/object-spread-escape/100000` | 3 | parent | 1.159314 | 1.13035 | 1.201381 | 1.12844 | 1.036286 | 1.03804 |
| `compiled/object-spread/object-spread-escape/100000` | 4 | candidate | 1.863784 | 1.178252 | 1.187143 | 1.131122 | 0.636953 | 0.6634926 |
| `compiled/object-spread/object-spread-escape/100000` | 5 | parent | 1.216466 | 1.172163 | 1.263659 | 1.123203 | 1.038795 | 1.084075 |
| `compiled/object-spread/object-spread-escape/100000` | 6 | candidate | 1.280605 | 1.200288 | 1.284019 | 1.171423 | 1.002666 | 1.027373 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/1` | 1 | parent | 3.261225 | 0.72547 | 3.448569 | 0.7320617 | 1.057446 | 1.047924 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/1` | 2 | candidate | 3.414808 | 0.7627442 | 3.517524 | 0.7239846 | 1.03008 | 1.085227 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/1` | 3 | parent | 3.265276 | 0.7236029 | 3.477314 | 0.7386598 | 1.064937 | 1.043229 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/1` | 4 | candidate | 3.458172 | 0.7378292 | 3.517994 | 0.7472567 | 1.017299 | 1.004464 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/1` | 5 | parent | 3.356014 | 0.7986561 | 3.29862 | 0.7298371 | 0.982898 | 1.075579 |
| `compiled/worker-atomics-scaling/worker-atomics-contended/1` | 6 | candidate | 3.651087 | 0.733249 | 3.441955 | 0.7634566 | 0.9427206 | 0.90542 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/4` | 1 | parent | 4.482348 | 0.2464894 | 3.236209 | 0.2475331 | 0.7219896 | 0.7189454 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/4` | 2 | candidate | 3.495789 | 0.2452802 | 3.279948 | 0.2458675 | 0.9382567 | 0.9360155 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/4` | 3 | parent | 4.3687 | 0.249487 | 2.303995 | 0.2405994 | 0.527387 | 0.5468683 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/4` | 4 | candidate | 3.76302 | 0.242201 | 3.948388 | 0.2459783 | 1.04926 | 1.033148 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/4` | 5 | parent | 4.246789 | 0.2468085 | 2.867996 | 0.2414217 | 0.6753329 | 0.6904015 |
| `compiled/worker-atomics-scaling/worker-atomics-disjoint/4` | 6 | candidate | 2.486926 | 0.2432847 | 2.732394 | 0.2493045 | 1.098703 | 1.072173 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/100` | 1 | parent | 0.1443545 | 0.1168863 | 0.140034 | 0.0743517 | 0.9700702 | 1.525021 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/100` | 2 | candidate | 0.1446897 | 0.0720452 | 0.149128 | 0.0734953 | 1.030675 | 1.010339 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/100` | 3 | parent | 0.1740485 | 0.0785731 | 0.1447268 | 0.0713689 | 0.8315314 | 0.9154688 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/100` | 4 | candidate | 0.1616914 | 0.0700035 | 0.1539043 | 0.0735601 | 0.9518397 | 0.9058187 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/100` | 5 | parent | 0.1548594 | 0.0842302 | 0.1401327 | 0.0743772 | 0.9049028 | 1.024778 |
| `compiled/worker-message-port-throughput/worker-message-port-from-worker/100` | 6 | candidate | 0.1528641 | 0.071125 | 0.1403119 | 0.0722106 | 0.9178865 | 0.9040872 |
| `interpreter/binary-trees/binary-trees/8` | 1 | parent | 6.935402 | 0.003898 | 6.423228 | 0.0043381 | 0.9261507 | 0.8321928 |
| `interpreter/binary-trees/binary-trees/8` | 2 | candidate | 6.321217 | 0.0039332 | 4.4932 | 0.0039315 | 0.7108125 | 0.7111199 |
| `interpreter/binary-trees/binary-trees/8` | 3 | parent | 6.325546 | 0.0044638 | 4.185843 | 0.0041943 | 0.6617363 | 0.7042554 |
| `interpreter/binary-trees/binary-trees/8` | 4 | candidate | 6.248355 | 0.0041689 | 5.45648 | 0.0039963 | 0.8732666 | 0.910983 |
| `interpreter/binary-trees/binary-trees/8` | 5 | parent | 6.53888 | 0.0039654 | 4.001565 | 0.0040557 | 0.6119649 | 0.5983395 |
| `interpreter/binary-trees/binary-trees/8` | 6 | candidate | 6.762611 | 0.0039206 | 5.418746 | 0.0040456 | 0.8012802 | 0.7765224 |
| `interpreter/callback-control/empty-callback/0` | 1 | parent | 0.0036524 | 3e-07 | 0.0035302 | 3e-07 | 0.9665425 | 0.9665425 |
| `interpreter/callback-control/empty-callback/0` | 2 | candidate | 0.0042453 | 3e-07 | 0.0040569 | 3e-07 | 0.9556215 | 0.9556215 |
| `interpreter/callback-control/empty-callback/0` | 3 | parent | 0.0038173 | 3e-07 | 0.003578 | 3e-07 | 0.9373117 | 0.9373117 |
| `interpreter/callback-control/empty-callback/0` | 4 | candidate | 0.0040326 | 3e-07 | 0.0044806 | 3e-07 | 1.111095 | 1.111095 |
| `interpreter/callback-control/empty-callback/0` | 5 | parent | 0.0041039 | 3e-07 | 0.0039965 | 3e-07 | 0.9738298 | 0.9738298 |
| `interpreter/callback-control/empty-callback/0` | 6 | candidate | 0.0039494 | 4e-07 | 0.003977 | 3e-07 | 1.006988 | 1.342651 |
| `interpreter/classes/class-field-reuse/1000` | 1 | parent | 3.531851 | 0.000478 | 2.68538 | 0.0004815 | 0.7603324 | 0.7548056 |
| `interpreter/classes/class-field-reuse/1000` | 2 | candidate | 3.664649 | 0.0005039 | 4.586932 | 0.0004928 | 1.25167 | 1.279863 |
| `interpreter/classes/class-field-reuse/1000` | 3 | parent | 4.517797 | 0.0005323 | 4.352075 | 0.0004731 | 0.9633181 | 1.08386 |
| `interpreter/classes/class-field-reuse/1000` | 4 | candidate | 2.174018 | 0.0004823 | 2.257291 | 0.0004731 | 1.038304 | 1.058495 |
| `interpreter/classes/class-field-reuse/1000` | 5 | parent | 2.835758 | 0.0004719 | 4.243148 | 0.000496 | 1.496301 | 1.423598 |
| `interpreter/classes/class-field-reuse/1000` | 6 | candidate | 4.738664 | 0.0005087 | 3.537535 | 0.0004758 | 0.7465259 | 0.7981457 |
| `interpreter/classes/class-method-reuse/1000` | 1 | parent | 8.936957 | 0.0004784 | 7.6044 | 0.0004738 | 0.8508936 | 0.8591547 |
| `interpreter/classes/class-method-reuse/1000` | 2 | candidate | 7.723797 | 0.0005027 | 6.522272 | 0.0004835 | 0.8444385 | 0.8779715 |
| `interpreter/classes/class-method-reuse/1000` | 3 | parent | 8.521597 | 0.0004786 | 8.773989 | 0.000476 | 1.029618 | 1.035242 |
| `interpreter/classes/class-method-reuse/1000` | 4 | candidate | 8.298546 | 0.0004776 | 7.791236 | 0.0004724 | 0.9388676 | 0.9492023 |
| `interpreter/classes/class-method-reuse/1000` | 5 | parent | 8.839194 | 0.0004724 | 8.844751 | 0.000502 | 1.000629 | 0.9416275 |
| `interpreter/classes/class-method-reuse/1000` | 6 | candidate | 10.23849 | 0.0005013 | 6.849248 | 0.0004812 | 0.6689707 | 0.696914 |
| `interpreter/closures/closures/1000` | 1 | parent | 5.825711 | 0.0082537 | 6.680998 | 0.0089617 | 1.146812 | 1.056211 |
| `interpreter/closures/closures/1000` | 2 | candidate | 6.75238 | 0.0082544 | 3.911587 | 0.007975 | 0.5792901 | 0.5995852 |
| `interpreter/closures/closures/1000` | 3 | parent | 7.54619 | 0.0083806 | 5.087825 | 0.0083981 | 0.6742244 | 0.6728194 |
| `interpreter/closures/closures/1000` | 4 | candidate | 7.583654 | 0.0082128 | 4.952495 | 0.0081324 | 0.6530487 | 0.659505 |
| `interpreter/closures/closures/1000` | 5 | parent | 6.0466 | 0.0083169 | 5.459118 | 0.0082132 | 0.902841 | 0.9142403 |
| `interpreter/closures/closures/1000` | 6 | candidate | 6.484417 | 0.0084803 | 4.016728 | 0.0087488 | 0.6194432 | 0.6004325 |
| `interpreter/count-primes/count-primes/1000` | 1 | parent | 7.718136 | 0.003274 | 9.291742 | 0.0032959 | 1.203884 | 1.195885 |
| `interpreter/count-primes/count-primes/1000` | 2 | candidate | 10.06466 | 0.0032598 | 8.916077 | 0.0032577 | 0.8858796 | 0.8864507 |
| `interpreter/count-primes/count-primes/1000` | 3 | parent | 7.35589 | 0.0033111 | 11.66848 | 0.0033088 | 1.586277 | 1.58738 |
| `interpreter/count-primes/count-primes/1000` | 4 | candidate | 9.651416 | 0.0032158 | 6.698604 | 0.0032042 | 0.6940541 | 0.6965667 |
| `interpreter/count-primes/count-primes/1000` | 5 | parent | 7.387412 | 0.0032301 | 9.438113 | 0.0032027 | 1.277594 | 1.288524 |
| `interpreter/count-primes/count-primes/1000` | 6 | candidate | 7.026574 | 0.0032277 | 7.066058 | 0.0034088 | 1.005619 | 0.9521935 |
| `interpreter/date-numeric/date-numeric/100` | 1 | parent | 0.4477845 | 0.0012239 | 0.4400845 | 0.001226 | 0.9828042 | 0.9811208 |
| `interpreter/date-numeric/date-numeric/100` | 2 | candidate | 0.4222993 | 0.0012173 | 0.4370192 | 0.001214 | 1.034857 | 1.03767 |
| `interpreter/date-numeric/date-numeric/100` | 3 | parent | 0.4480336 | 0.001214 | 0.4607681 | 0.0012645 | 1.028423 | 0.9873512 |
| `interpreter/date-numeric/date-numeric/100` | 4 | candidate | 0.4588063 | 0.0012419 | 0.436833 | 0.0012154 | 0.9521077 | 0.972867 |
| `interpreter/date-numeric/date-numeric/100` | 5 | parent | 0.4660045 | 0.0013586 | 0.4445217 | 0.001194 | 0.9539 | 1.085401 |
| `interpreter/date-numeric/date-numeric/100` | 6 | candidate | 0.5369487 | 0.0013607 | 0.7473988 | 0.0013902 | 1.391937 | 1.3624 |
| `interpreter/factorial/factorial/10` | 1 | parent | 0.0203231 | 5.1e-06 | 0.0329724 | 5.4e-06 | 1.62241 | 1.532276 |
| `interpreter/factorial/factorial/10` | 2 | candidate | 0.0187712 | 4.8e-06 | 0.017571 | 5.7e-06 | 0.9360616 | 0.7882624 |
| `interpreter/factorial/factorial/10` | 3 | parent | 0.0187671 | 4.8e-06 | 0.0197953 | 7.4e-06 | 1.054787 | 0.6841864 |
| `interpreter/factorial/factorial/10` | 4 | candidate | 0.0344123 | 5.6e-06 | 0.0345304 | 5.7e-06 | 1.003432 | 0.9858278 |
| `interpreter/factorial/factorial/10` | 5 | parent | 0.0338238 | 5.5e-06 | 0.0138816 | 5.3e-06 | 0.4104092 | 0.4258964 |
| `interpreter/factorial/factorial/10` | 6 | candidate | 0.0282433 | 5.9e-06 | 0.0288678 | 4.8e-06 | 1.022111 | 1.256345 |
| `interpreter/factorial/factorial/20` | 1 | parent | 0.0523361 | 8.9e-06 | 0.0561685 | 8.9e-06 | 1.073227 | 1.073227 |
| `interpreter/factorial/factorial/20` | 2 | candidate | 0.050337 | 8.4e-06 | 0.064449 | 8.9e-06 | 1.28035 | 1.208421 |
| `interpreter/factorial/factorial/20` | 3 | parent | 0.0248197 | 8.4e-06 | 0.0463603 | 8.1e-06 | 1.867883 | 1.937064 |
| `interpreter/factorial/factorial/20` | 4 | candidate | 0.0527906 | 8.1e-06 | 0.0556797 | 8.4e-06 | 1.054728 | 1.017059 |
| `interpreter/factorial/factorial/20` | 5 | parent | 0.0613277 | 8.9e-06 | 0.0314939 | 9.6e-06 | 0.5135347 | 0.4760894 |
| `interpreter/factorial/factorial/20` | 6 | candidate | 0.0476656 | 7.9e-06 | 0.0286805 | 8e-06 | 0.6017023 | 0.594181 |
| `interpreter/language-hot-paths/numeric-compound/1000` | 1 | parent | 2.467324 | 0.0003805 | 2.535687 | 0.0003955 | 1.027707 | 0.9887295 |
| `interpreter/language-hot-paths/numeric-compound/1000` | 2 | candidate | 2.519736 | 0.0003804 | 2.888037 | 0.0003813 | 1.146166 | 1.143461 |
| `interpreter/language-hot-paths/numeric-compound/1000` | 3 | parent | 2.823014 | 0.0003934 | 2.74284 | 0.0003836 | 0.9715999 | 0.9964218 |
| `interpreter/language-hot-paths/numeric-compound/1000` | 4 | candidate | 2.693421 | 0.0003843 | 4.300626 | 0.0003867 | 1.596715 | 1.586805 |
| `interpreter/language-hot-paths/numeric-compound/1000` | 5 | parent | 1.926334 | 0.0003862 | 2.465686 | 0.0003827 | 1.279989 | 1.291695 |
| `interpreter/language-hot-paths/numeric-compound/1000` | 6 | candidate | 2.503097 | 0.0003835 | 2.335954 | 0.0003923 | 0.9332255 | 0.9122915 |
| `interpreter/math-min-max/math-max-one/100` | 1 | parent | 0.458148 | 5.2e-05 | 0.4701833 | 5.14e-05 | 1.026269 | 1.038249 |
| `interpreter/math-min-max/math-max-one/100` | 2 | candidate | 0.5035857 | 5.17e-05 | 0.4372395 | 5.21e-05 | 0.8682524 | 0.8615864 |
| `interpreter/math-min-max/math-max-one/100` | 3 | parent | 0.4907753 | 5.14e-05 | 0.4629567 | 5.16e-05 | 0.943317 | 0.9396608 |
| `interpreter/math-min-max/math-max-one/100` | 4 | candidate | 0.5090552 | 5.21e-05 | 0.4543724 | 5.03e-05 | 0.8925798 | 0.924521 |
| `interpreter/math-min-max/math-max-one/100` | 5 | parent | 0.5721027 | 4.89e-05 | 0.3857414 | 4.95e-05 | 0.674252 | 0.6660793 |
| `interpreter/math-min-max/math-max-one/100` | 6 | candidate | 0.4824439 | 5.22e-05 | 0.5091757 | 5.15e-05 | 1.055409 | 1.069755 |
| `interpreter/math-min-max/math-min-two/100` | 1 | parent | 0.6591763 | 0.0001622 | 0.566357 | 0.0001481 | 0.859189 | 0.9409889 |
| `interpreter/math-min-max/math-min-two/100` | 2 | candidate | 0.6619406 | 0.0001461 | 0.4835439 | 0.0001462 | 0.7304944 | 0.7299947 |
| `interpreter/math-min-max/math-min-two/100` | 3 | parent | 0.5152332 | 0.0001474 | 0.5752008 | 0.0001474 | 1.116389 | 1.116389 |
| `interpreter/math-min-max/math-min-two/100` | 4 | candidate | 0.7004683 | 0.0001739 | 0.9347816 | 0.0001879 | 1.334509 | 1.235078 |
| `interpreter/math-min-max/math-min-two/100` | 5 | parent | 0.6447343 | 0.0001463 | 0.7653082 | 0.0001685 | 1.187013 | 1.030623 |
| `interpreter/math-min-max/math-min-two/100` | 6 | candidate | 0.6870646 | 0.0001693 | 0.7335483 | 0.0001809 | 1.067656 | 0.9991933 |
| `interpreter/object-keys/object-keys-exact/10000` | 1 | parent | 74.55617 | 0.0896321 | 65.7555 | 0.0870777 | 0.8819591 | 0.9078312 |
| `interpreter/object-keys/object-keys-exact/10000` | 2 | candidate | 70.03732 | 0.0806113 | 93.4757 | 0.0786164 | 1.334655 | 1.368523 |
| `interpreter/object-keys/object-keys-exact/10000` | 3 | parent | 71.71266 | 0.0807129 | 78.50429 | 0.0796544 | 1.094706 | 1.109253 |
| `interpreter/object-keys/object-keys-exact/10000` | 4 | candidate | 101.5984 | 0.0841854 | 79.47389 | 0.079511 | 0.7822354 | 0.8282225 |
| `interpreter/object-keys/object-keys-exact/10000` | 5 | parent | 86.02056 | 0.0775706 | 63.21458 | 0.0829194 | 0.7348775 | 0.6874735 |
| `interpreter/object-keys/object-keys-exact/10000` | 6 | candidate | 77.93151 | 0.0816285 | 89.76629 | 0.0862056 | 1.151861 | 1.090703 |
| `interpreter/object-keys/object-keys-numeric/100000` | 1 | parent | 420.9651 | 22.54348 | 330.7207 | 22.75614 | 0.785625 | 0.7782831 |
| `interpreter/object-keys/object-keys-numeric/100000` | 2 | candidate | 448.3753 | 22.90452 | 349.5182 | 22.38146 | 0.7795214 | 0.7977389 |
| `interpreter/object-keys/object-keys-numeric/100000` | 3 | parent | 452.7713 | 23.59278 | 404.7721 | 22.87045 | 0.893988 | 0.9222232 |
| `interpreter/object-keys/object-keys-numeric/100000` | 4 | candidate | 443.6264 | 21.26654 | 363.4754 | 22.94827 | 0.8193277 | 0.7592844 |
| `interpreter/object-keys/object-keys-numeric/100000` | 5 | parent | 461.4671 | 22.71129 | 374.7729 | 23.21904 | 0.8121336 | 0.7943739 |
| `interpreter/object-keys/object-keys-numeric/100000` | 6 | candidate | 458.644 | 22.88693 | 392.1646 | 21.99877 | 0.8550522 | 0.8895733 |
| `interpreter/objects/objects/1000` | 1 | parent | 4.769048 | 0.0008021 | 4.853263 | 0.0007466 | 1.017659 | 1.093308 |
| `interpreter/objects/objects/1000` | 2 | candidate | 6.448185 | 0.0007645 | 4.183361 | 0.0007943 | 0.6487657 | 0.6244257 |
| `interpreter/objects/objects/1000` | 3 | parent | 5.02046 | 0.0007605 | 6.406953 | 0.0007774 | 1.276169 | 1.248426 |
| `interpreter/objects/objects/1000` | 4 | candidate | 6.773207 | 0.000761 | 6.427323 | 0.0007773 | 0.9489336 | 0.9290344 |
| `interpreter/objects/objects/1000` | 5 | parent | 4.868176 | 0.0007463 | 5.459002 | 0.0007576 | 1.121365 | 1.104639 |
| `interpreter/objects/objects/1000` | 6 | candidate | 6.568159 | 0.0007646 | 3.806916 | 0.0007537 | 0.5796018 | 0.587984 |
| `interpreter/regex-validator/regex-validator/100` | 1 | parent | 1.159626 | 0.002001 | 1.217973 | 0.0020318 | 1.050315 | 1.034394 |
| `interpreter/regex-validator/regex-validator/100` | 2 | candidate | 1.262898 | 0.0019473 | 1.168007 | 0.0019229 | 0.9248623 | 0.936598 |
| `interpreter/regex-validator/regex-validator/100` | 3 | parent | 1.165991 | 0.0020397 | 1.297125 | 0.0020114 | 1.112466 | 1.128118 |
| `interpreter/regex-validator/regex-validator/100` | 4 | candidate | 1.311319 | 0.0019993 | 1.133386 | 0.0020072 | 0.8643101 | 0.8609083 |
| `interpreter/regex-validator/regex-validator/100` | 5 | parent | 1.194038 | 0.0019894 | 1.192234 | 0.001991 | 0.9984888 | 0.9976864 |
| `interpreter/regex-validator/regex-validator/100` | 6 | candidate | 1.192379 | 0.0019878 | 1.148749 | 0.0019977 | 0.9634092 | 0.9586348 |
| `interpreter/regex-validator/regex-validator/10000` | 1 | parent | 84.50625 | 0.2038147 | 90.72209 | 0.1986091 | 1.073555 | 1.101693 |
| `interpreter/regex-validator/regex-validator/10000` | 2 | candidate | 85.69539 | 0.1956888 | 85.7189 | 0.2055234 | 1.000274 | 0.9524098 |
| `interpreter/regex-validator/regex-validator/10000` | 3 | parent | 85.82971 | 0.1976026 | 90.1168 | 0.1986992 | 1.049949 | 1.044154 |
| `interpreter/regex-validator/regex-validator/10000` | 4 | candidate | 87.12004 | 0.1969435 | 84.37315 | 0.2015802 | 0.9684701 | 0.9461936 |
| `interpreter/regex-validator/regex-validator/10000` | 5 | parent | 89.06379 | 0.1943589 | 84.53012 | 0.1778443 | 0.9490965 | 1.037229 |
| `interpreter/regex-validator/regex-validator/10000` | 6 | candidate | 86.89201 | 0.201401 | 80.9015 | 0.2061698 | 0.931058 | 0.9095222 |
| `interpreter/sort/sort/1000` | 1 | parent | 2.288586 | 0.2830988 | 1.466678 | 0.2807471 | 0.6408662 | 0.6462344 |
| `interpreter/sort/sort/1000` | 2 | candidate | 1.478832 | 0.3107777 | 1.33584 | 0.284392 | 0.9033075 | 0.9871158 |
| `interpreter/sort/sort/1000` | 3 | parent | 1.673984 | 0.3334676 | 2.519269 | 0.3262105 | 1.504954 | 1.538434 |
| `interpreter/sort/sort/1000` | 4 | candidate | 2.485369 | 0.2904575 | 2.483141 | 0.2948855 | 0.9991034 | 0.9841009 |
| `interpreter/sort/sort/1000` | 5 | parent | 1.372125 | 0.2654849 | 1.560654 | 0.2769882 | 1.137399 | 1.090163 |
| `interpreter/sort/sort/1000` | 6 | candidate | 1.185857 | 0.2838581 | 1.396849 | 0.2792321 | 1.177924 | 1.197438 |
| `interpreter/worker-message-port-throughput/worker-message-port-from-worker/100` | 1 | parent | 1.581633 | 0.0902644 | 1.509517 | 0.0876654 | 0.954404 | 0.982699 |
| `interpreter/worker-message-port-throughput/worker-message-port-from-worker/100` | 2 | candidate | 1.867293 | 0.0886819 | 1.578744 | 0.0888832 | 0.845472 | 0.8435572 |
| `interpreter/worker-message-port-throughput/worker-message-port-from-worker/100` | 3 | parent | 1.865515 | 0.0883464 | 1.761406 | 0.0853565 | 0.944193 | 0.9772666 |
| `interpreter/worker-message-port-throughput/worker-message-port-from-worker/100` | 4 | candidate | 1.808508 | 0.0874571 | 1.370361 | 0.0868259 | 0.75773 | 0.7632385 |
| `interpreter/worker-message-port-throughput/worker-message-port-from-worker/100` | 5 | parent | 1.772065 | 0.0855404 | 1.710395 | 0.0860586 | 0.9651988 | 0.9593869 |
| `interpreter/worker-message-port-throughput/worker-message-port-from-worker/100` | 6 | candidate | 2.067926 | 0.0911501 | 2.138399 | 0.0845391 | 1.034079 | 1.114944 |

## Extended warm-up for varying object reads

Parent `44251ba738da55aba92c501cad16f74cb897f745` and candidate `95f46221b43e27504e24933c14af669f42fd9728` used the same v3 sources, 1,500 ms warm-up cap, and 800 ms sample target. Each case ran in 4 alternating pairs of fresh processes. Each SharpTS process was followed by its own Node control. Times are in ms. Each summary time is the median of the per-process means. The raw ratio is candidate / parent. The adjusted ratio is (candidate / its Node control) / (parent / its Node control). Ratio columns summarize the within-pair ratios by median. Direction counts are slower / faster / tied.

| Mode / family / case / n | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted | Raw direction | Adjusted direction |
|---|---:|---:|---:|---:|---:|---:|---|---|
| `compiled/object-destructure/object-destructure-varying/10000` | 0.0433339 | 0.0113671 | 0.05881915 | 0.01147635 | 1.350954 | 1.346474 | 4/0/0 | 4/0/0 |
| `compiled/object-destructure/object-direct-varying/10000` | 0.05020035 | 0.0113517 | 0.06478385 | 0.0112914 | 1.264811 | 1.287103 | 4/0/0 | 4/0/0 |
| `compiled/object-destructure/object-destructure-varying/100000` | 0.4332149 | 0.151298 | 0.59155 | 0.1507712 | 1.355857 | 1.361952 | 4/0/0 | 4/0/0 |

### Extended individual launch means and within-pair ratios

| Case | Round | First build | Parent | Node after parent | Candidate | Node after candidate | Raw ratio | Node-adjusted |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| `compiled/object-destructure/object-destructure-varying/10000` | 1 | parent | 0.0448377 | 0.0113577 | 0.060359 | 0.0115426 | 1.346166 | 1.324602 |
| `compiled/object-destructure/object-destructure-varying/10000` | 2 | candidate | 0.0424894 | 0.0118177 | 0.0592054 | 0.0114101 | 1.393416 | 1.443192 |
| `compiled/object-destructure/object-destructure-varying/10000` | 3 | parent | 0.0428362 | 0.0113765 | 0.0580748 | 0.0112717 | 1.355741 | 1.368346 |
| `compiled/object-destructure/object-destructure-varying/10000` | 4 | candidate | 0.0438316 | 0.0112947 | 0.0584329 | 0.0130649 | 1.333123 | 1.152494 |
| `compiled/object-destructure/object-direct-varying/10000` | 1 | parent | 0.0501958 | 0.011391 | 0.0661704 | 0.0113727 | 1.318246 | 1.320367 |
| `compiled/object-destructure/object-direct-varying/10000` | 2 | candidate | 0.0495901 | 0.0113124 | 0.0634008 | 0.0112101 | 1.278497 | 1.290164 |
| `compiled/object-destructure/object-direct-varying/10000` | 3 | parent | 0.0502049 | 0.0112478 | 0.0624758 | 0.0114149 | 1.244416 | 1.2262 |
| `compiled/object-destructure/object-direct-varying/10000` | 4 | candidate | 0.0528859 | 0.0114028 | 0.0661669 | 0.0111105 | 1.251126 | 1.284041 |
| `compiled/object-destructure/object-destructure-varying/100000` | 1 | parent | 0.433145 | 0.1507316 | 0.5781109 | 0.1478289 | 1.334682 | 1.360889 |
| `compiled/object-destructure/object-destructure-varying/100000` | 2 | candidate | 0.4392851 | 0.1510632 | 0.597061 | 0.1506366 | 1.359165 | 1.363014 |
| `compiled/object-destructure/object-destructure-varying/100000` | 3 | parent | 0.4310426 | 0.1526226 | 0.6139183 | 0.1550775 | 1.424264 | 1.401717 |
| `compiled/object-destructure/object-destructure-varying/100000` | 4 | candidate | 0.4332848 | 0.1515328 | 0.5860391 | 0.1509057 | 1.352549 | 1.35817 |
