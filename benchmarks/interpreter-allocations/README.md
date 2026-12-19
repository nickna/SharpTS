# Interpreter allocations in class, destructuring and RegExp loops

The interpreter now stores the first own string property on the instance. A second
key moves both descriptors to one ordered dictionary. Data and accessor properties
retain their creation order. A bound receiver and a simple method parameter each
use the inline slot of their existing scope. This preserves both lexical distances
when a closure escapes or `super()` replaces the receiver.
See [#4138](https://github.com/nickna/SharpTS/issues/4138) and
[#4216](https://github.com/nickna/SharpTS/issues/4216).

For [#4139](https://github.com/nickna/SharpTS/issues/4139), a block of expressions
and two or three distinct lexical declarations can share a cached layout of names.
Each entry still creates fresh uninitialized slots. A destructured pair uses three
slots including its source temporary. A single name uses the existing path.
Larger or unsupported declaration groups retain general scope preparation.

For [#4140](https://github.com/nickna/SharpTS/issues/4140), a small immediate
`rx.test(...)` call can supply the receiver directly. The interpreter selects
the live method before evaluating arguments. Own properties, prototype accessors,
replacements and extension methods keep normal dispatch. The selected intrinsic
still looks up `exec` after input conversion. A boxed call no longer changes how
the interpreter recognizes an intrinsic ([#4218](https://github.com/nickna/SharpTS/issues/4218)).

## Reproduce the allocation measurements

Run from the repository root with the .NET 10 SDK. The probe references an
already built CLI. To measure a different checkout, set `$library` to its full
Release output directory and use a fresh artifacts directory for that build.

```powershell
dotnet build src/SharpTS/SharpTS.csproj -c Release
$library = (Resolve-Path src/SharpTS/bin/Release/net10.0).Path
dotnet build benchmarks/interpreter-allocations/InterpreterAllocations.csproj -c Release `
    -p:LibraryDirectory="$library" --artifacts-path artifacts/allocations
$env:DOTNET_TieredCompilation = '0'
dotnet artifacts/allocations/bin/InterpreterAllocations/release/InterpreterAllocations.dll
```

[Program.cs](Program.cs) reads the stock guest declarations, parses, type-checks
and resolves them once, and prepares the arguments before calling `CallV2`.
The CSV reports managed bytes on the calling thread for a complete run.
Each run checks its result. The median, minimum and maximum exclude four warmups
and include five measurements. These synchronous probes exclude startup and parsing.

## Managed bytes

The baseline was [719018019](https://github.com/nickna/SharpTS/commit/719018019c24528f1c8990b3653a745d9e4d6520).
Both builds used Release on Windows x64, Intel Core i7-14700T, SDK 10.0.405 and
.NET 10.0.16. The host controls below divide the median by 10,000 operations.

| Host operation | Baseline bytes | Updated bytes |
| --- | ---: | ---: |
| Empty instance | 264 | 112 |
| One preboxed field | 536 | 112 |
| Two preboxed fields | 536 | 392 |
| Bind receiver and retain the view | 528 | 264 |
| Zero parameters, plain or already bound | 352 | 352 |
| One parameter, plain | 376 | 376 |
| One parameter, already bound | 616 | 352 |
| Bind and call with one parameter | 1,144 | 616 |

The first field no longer needs a separate allocation. Binding and calling saves
two 264-byte dictionaries. The guest measurements below include the whole loop,
so these component savings are already reflected in the totals.

| Guest workload | 10,000 baseline | 10,000 updated | 100,000 baseline | 100,000 updated |
| --- | ---: | ---: | ---: | ---: |
| classConstruction | 34,721,672 | 20,001,672 | 347,201,672 | 200,001,672 |
| retained | 31,305,216 | 16,585,216 | 312,500,432 | 165,300,360 |
| classFieldReuse | 1,124,776 | 243,304 | 11,204,776 | 2,403,304 |
| classMethodReuse | 10,084,776 | 6,563,304 | 100,804,776 | 65,603,304 |
| destructureArray | 6,322,232 | 4,242,232 | 63,202,232 | 42,402,232 |
| direct | 2,232 | 2,232 | 2,232 | 2,232 |
| single | 3,682,232 | 3,682,232 | 36,802,232 | 36,802,232 |
| regexValidatorLoop-hit | 2,001,704 | 721,704 | 22,623,248 | 7,201,704 |
| regexValidatorLoop-miss | 2,001,704 | 721,704 | 22,623,248 | 7,201,704 |
| cached-hit | 1,904 | 1,776 | 1,904 | 1,776 |
| cached-miss | 1,904 | 1,776 | 1,904 | 1,776 |

The class loop returns 49,995,000 and 4,999,950,000. The retained control
keeps every instance in an array until a second pass reads all the fields.
Both loops save about 1,472 bytes per construction. Field and method reuse
return 50,005,000 and 5,000,050,000. The three pair loops each return 30,000
and 300,000. Destructuring saves 208 bytes per iteration, with an unchanged
one-name control. It still needs a scope on each entry.

Fresh expressions match every `abcdefghij` input and reject every `abcdefghij!`
input. The 10,000-operation comparison saves 128 bytes per test. Baseline
allocations can vary as the weak table of bound methods resizes. The cached
control moves the literal before the loop.

## Stock driver timings

Run in a new PowerShell session with default tiering. Use the same driver path
for both Release CLIs. Set the case and size to each table entry. The three class
cases use `classes.ts`. The others use `array-destructure.ts` and `regex-validator.ts`.

```powershell
$env:SHARPTS_BENCH_CASE = 'class-construction'
$env:SHARPTS_BENCH_PARAM = '100000'
$env:SHARPTS_BENCH_WARMUP_MS = '1500'
$env:SHARPTS_BENCH_SAMPLE_MS = '800'
$driver = (Resolve-Path benchmarks/cross-runtime/scripts/classes.ts).Path
dotnet $before --no-tsconfig $driver
dotnet $after --no-tsconfig $driver
node --experimental-strip-types --no-warnings $driver
```

Each row uses three fresh launches per engine, rotating the first engine each
round. Times are median process means in milliseconds per invocation, with
the range of the three SharpTS means in parentheses. Ratios divide the
corresponding SharpTS median by the Node 22.23.2 median. The
[shared harness](../cross-runtime/scripts/lib/bench.ts) excludes process startup,
warmup and calibration. The allocation probe separately checks both hit and miss
counts and the sums for both input sizes.

| Case | Iterations | Baseline ms | Updated ms | Node ms | Baseline / Node | Updated / Node |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| class-construction | 10,000 | 13.72 (13.71–14.42) | 12.87 (11.68–13.51) | 0.003337 | 4,112× | 3,858× |
| class-construction | 100,000 | 137.4 (136.2–137.5) | 117.2 (115.5–128.2) | 0.04202 | 3,269× | 2,790× |
| class-field-reuse | 10,000 | 5.229 (5.168–5.87) | 4.747 (4.611–4.763) | 0.004845 | 1,079× | 980× |
| class-field-reuse | 100,000 | 52.36 (51.15–56.17) | 47.42 (46.08–48.14) | 0.05499 | 952.2× | 862.3× |
| class-method-reuse | 10,000 | 10.33 (10.29–10.46) | 9.589 (9.191–10.45) | 0.004815 | 2,145× | 1,991× |
| class-method-reuse | 100,000 | 104.3 (102.7–104.8) | 96.82 (94.89–98.41) | 0.05495 | 1,898× | 1,762× |
| array-destructure | 10,000 | 7.674 (7.354–8.38) | 6.636 (6.491–6.651) | 0.008105 | 946.9× | 818.8× |
| array-destructure | 100,000 | 75.67 (75.06–77.86) | 66.8 (65.57–69.67) | 0.1014 | 745.9× | 658.5× |
| regex-validator | 10,000 | 8.922 (8.865–9.597) | 4.355 (4.343–4.643) | 0.1507 | 59.19× | 28.89× |
| regex-validator | 100,000 | 93.55 (93.22–94.57) | 43.07 (42.99–43.73) | 1.491 | 62.72× | 28.87× |

All ten medians decreased on this machine. For 100,000 iterations, elapsed
time fell by 15% for construction, 12% for pair destructuring and 54% for
the validator. Node remains faster. In particular, the stock construction
loop immediately discards each instance, so its time ratio does not predict
the cost when objects escape. The retained control measures allocations
with every object still reachable.
