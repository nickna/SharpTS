# Compiled numeric rest calls and primitive throws

These Windows x64, .NET 10 allocation and IL checks use the original `language-hot-paths.ts` and `exceptions.ts` drivers. Each sample invokes one compiled guest method after ten identical warmups in the same process. Bytes include the reflected call and returned value. The no-throw and inline controls each allocate 24 B per invocation. Each exception count comes from a separate invocation of the same method and counts first-chance events for the guest assembly’s `$ThrownValueException` type. [Rest workload](../../benchmarks/cross-runtime/scripts/language-hot-paths.ts) · [Exception workload](../../benchmarks/cross-runtime/scripts/exceptions.ts)

| Build used for diagnostics | Release CLI SHA-256 |
|---|---|
| Main `22220ab72` | `0ab0b80fdd95e619576253dca42ab3c077918548076cab5df3877060fa1e7641` |
| Intermediate, guarded call and throw forwarding | `b889cdc5b8a35503fcf2ce2b15d74ac36752035a02f1dfe8030f3afd30337659` |
| Final production source `14117f91f`, guarded loop and throw forwarding | `e45c553b14c0c9ce6e34025eeed836c0ece54ee6f75cf2b49d5f3308843ec9b2` |

The earlier combined CLI (`24e9444bd825e4d19aa233f0dc86a4a29438017f3316012d2be2b50a6a9126a5`) and production candidate `57af3b5b7` (`fa9426c0b8a6858d78d9531417e6e825fe0f314f6b43d0bcf74dc06cbe16efa6`) produced the same 33 allocation, checksum and event-count rows as the final replay. All inspected guest method signatures, attributes and instructions matched across these builds.

The review corrections in `551082140` also reproduced all 33 rows and all 18 Node completion/disposal traces. Both stock guest assemblies passed IL verification. Of the 16 rest methods inspected against `14117f91f`, three delegate entries grew from 11 to 16 bytes to poll for cancellation after the caller evaluates the arguments. All inspected caller instructions and six exception kernels matched. The delegate and generic fallback both observed argument effects `1234` before throwing `OperationCanceledException`. The reviewed rest and exception guest SHA-256 digests were `c9a5398a426ab15d070fa5dfa27101ba4e2e38f13586885c779dd6b3ea3c966d` and `d9277b0ea6fdac7aa72696653be70575e4e8e5a08889700e5443fbae3da9a511`. [Cancellation #4048](https://github.com/nickna/SharpTS/issues/4048) · [Shadowed parameters #4049](https://github.com/nickna/SharpTS/issues/4049)

## Numeric rest calls

Bytes per invocation at 100,000 calls, with `sum` initialized to 0.5 and four guest arguments `(i, 1, 2, 3)`. The alternating and mixed checksums were `5000600000.5`. All other checksums were `5000550000.5`. [Issue #4027](https://github.com/nickna/SharpTS/issues/4027)

| Stock case | Main | Guarded call | Final guarded loop |
|---|---:|---:|---:|
| `flattened-rest-control` | 24 | 24 | 24 |
| `stable-numeric-rest` | 24 | 24 | 24 |
| `indirect-numeric-rest` (immutable alias) | 120 | 120 | 120 |
| `unknown-target-numeric-rest` (parameter) | 46,402,088 | 4,800,024 | 48 |
| `selected-numeric-rest` (two declarations) | 56,002,088 | 14,400,024 | 14,400,024 |
| `alternating-target-numeric-rest` (two parameters) | 48,802,088 | 4,800,024 | 48 |
| `mixed-target-numeric-rest` (one mutating target) | 52,402,088 | 31,601,400 | 31,601,400 |

The public `add4`, `add4Alternative` and `add4Extra` all return `object` and take `List<object>`. Both candidates attach `$NumericRest4` for the proven `double (object, double, double, double, double)` entry. The ordinary public method still accepts short calls and nonnumeric values. The mutating `add4MutatingExtra` needs its observable fresh rest array and has no entry. The direct and immutable-alias controls call the existing four-double companion. [Producer](../../src/SharpTS/Compilation/ILCompiler.Functions.cs) · [Consumer](../../src/SharpTS/Compilation/ILEmitter.NumericIndirectCalls.cs)

The parameter and alternating guarded loops allocated 48 B at **0, 10,000 and 100,000** iterations. In `unknownTargetNumericRest(double, object)`, the guarded-loop guest DLL reads `_numericRest4` at `006e`, invokes the delegate at `00ba` and adds two native doubles at `00bf`. The ordinary loop still invokes `$Runtime.InvokeMethodValue` at `018c` and `$Runtime.Add` at `0197`. The alternating loop validates both entries before its back edge. [Loop emitter](../../src/SharpTS/Compilation/ILEmitter.NumericRestReduction.cs)

The selected case resolves the chosen declaration through `GetMethodFromHandle` and `$TSFunction.GetOrCreate` each iteration. Its guard and delegate call occur inside the loop, followed by boxing the result and JS addition. It allocates about 144 B per iteration. The mixed case takes the ordinary loop because its second target has no native entry. Half its iterations still take the per-call native entry and half construct the generic call arguments and mutable rest array. The measured average is about 316 B per iteration. The selected loop’s function wrapper cache preserves declaration identity.

## Primitive throws

Each row covers 100,000 iterations. Cadence 16 throws 6,250 guest values with checksum `312543750`. Cadence 1,024 throws 98 with checksum `4966974`. Both candidate builds produced the same allocation totals and exception counts. [Issue #4031](https://github.com/nickna/SharpTS/issues/4031)

| Guest path | Cadence | Main bytes | Candidate bytes | Main first-chance events | Candidate events |
|---|---:|---:|---:|---:|---:|
| Local throw | 16 | 150,024 | 150,024 | 0 | 0 |
| Callee throws | 16 | 1,406,576 | 150,024 | 6,250 | 0 |
| Throw through finally | 16 | 1,850,024 | 150,024 | 12,500 | 0 |
| Local throw | 1,024 | 2,376 | 2,376 | 0 | 0 |
| Callee throws | 1,024 | 22,080 | 2,376 | 98 | 0 |
| Throw through finally | 1,024 | 29,032 | 2,376 | 196 | 0 |
| Local, callee and finally no-throw controls (each) | Both | 24 | 24 | 0 | 0 |

The final build’s `void throwPrimitiveFromCallee(double)` retains `CreateException` and CLR `throw` when invoked normally. Its proven direct caller transfers the already evaluated number to a local catch with `leave` at `0073`. The `finally` case transfers at `0074`, executes the guest `finally` and resumes the pending completion at `00c4`. Two main first-chance events through `finally` reflect throwing and rethrowing the same guest carrier. All three candidate throwing cases allocate one 24 B boxed guest number per taken throw above the 24 B control. The final build matched Node on 15 completion traces (Node v22.23.2) and three disposal traces with `using` (Node v24.19.0). [Permanent exception and cleanup tests](../../tests/SharpTS.Tests/CompilerTests/Issue1486ThrowWrapperTests.cs)

## Reproduce the counters

From a clean checkout of the revision to measure, use a .NET 10 SDK and PowerShell. The `--verify` flag checks the actual guest assemblies used by the probe. `SHARPTS_BENCH_LIST_CASES=1` initializes the original driver and its guest module bindings without running its timing loop.

```powershell
dotnet build src/SharpTS/SharpTS.csproj -c Release
$cli = Resolve-Path src/SharpTS/bin/Release/net10.0/SharpTS.dll
$out = New-Item -Force -ItemType Directory artifacts/rest-throw-probe
foreach ($name in 'language-hot-paths','exceptions') {
    dotnet $cli --no-tsconfig --compile "benchmarks/cross-runtime/scripts/$name.ts" -o "$out/$name.dll" --verify
    if ($LASTEXITCODE) { throw "Guest compilation failed for $name" }
}
dotnet new console --framework net10.0 -o "$out/Probe"
```

Replace the generated `Probe/Program.cs` with the following. All callback wrappers and reflection argument arrays are created before the allocation interval. The probe checks each guest result and counts exceptions in a separate pass.

```csharp
using System.Reflection;
using System.Runtime.ExceptionServices;

var dll = Assembly.LoadFile(Path.GetFullPath(args[0]));
var methods = dll.GetType("$Program")!.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
MethodInfo Find(string name) => methods.Single(m => m.Name.EndsWith("_" + name, StringComparison.Ordinal));
Environment.SetEnvironmentVariable("SHARPTS_BENCH_LIST_CASES", "1");
var main = dll.EntryPoint!;
var output = Console.Out;
Console.SetOut(TextWriter.Null);
try { main.Invoke(null, main.GetParameters().Length == 0 ? null : [Array.Empty<string>()]); }
finally { Console.SetOut(output); }

void Sample(string name, double expected, object?[] values, bool count = false)
{
    var method = Find(name);
    for (int i = 0; i < 10; i++) method.Invoke(null, values);
    long before = GC.GetAllocatedBytesForCurrentThread();
    var result = method.Invoke(null, values);
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    if (!Equals(result, expected)) throw new Exception($"{name}: {result} != {expected}");
    int events = 0;
    if (count)
    {
        var wrapper = dll.GetType("$ThrownValueException", true)!;
        void Observe(object? sender, FirstChanceExceptionEventArgs e) { if (e.Exception.GetType() == wrapper) events++; }
        AppDomain.CurrentDomain.FirstChanceException += Observe;
        try { method.Invoke(null, values); }
        finally { AppDomain.CurrentDomain.FirstChanceException -= Observe; }
    }
    Console.WriteLine($"{name} {values[0]} {result} {bytes} B {events} events");
}

if (args[1] == "rest")
{
    var factory = dll.GetType("$TSFunction")!.GetMethod("GetOrCreate")!;
    object Wrap(string name) => factory.Invoke(null, [Find(name), name, 0])!;
    var add = Wrap("add4"); var extra = Wrap("add4Extra"); var mutating = Wrap("add4MutatingExtra");
    foreach (double n in new[] { 0d, 10_000d, 100_000d })
    {
        double sum = 0.5 + n * (n - 1) / 2 + 6 * n;
        foreach (var single in new[] { "flattenedRestControl", "stableNumericRest", "indirectNumericRest" })
            Sample(single, sum, [n]);
        Sample("unknownTargetNumericRest", sum, [n, add]);
        Sample("selectedNumericRest", sum, [n]);
        Sample("alternatingNumericRest", sum + n / 2, [n, add, extra]);
        Sample("alternatingNumericRest", sum + n / 2, [n, add, mutating]);
    }
}
else
{
    foreach (double cadence in new[] { 16d, 1024d })
        foreach (var method in new[] { "primitiveThrowLocal", "primitiveThrowCallee", "primitiveThrowThroughFinally",
            "tryCatchNoThrow", "calleeNoThrow", "finallyNoThrow" })
            Sample(method, cadence == 16 ? 312543750d : 4966974d, [100000d, cadence], count: true);
}
```

```powershell
dotnet build "$out/Probe" -c Release
$probe = "$out/Probe/bin/Release/net10.0/Probe.dll"
dotnet $probe "$out/language-hot-paths.dll" rest
dotnet $probe "$out/exceptions.dll" throws
```

For IL inspection, open `$Program` in either verified DLL in an IL reader. The final guest binaries used for the offsets above had SHA-256 `ec7e8bf9d8ed8039793e408b18f951eb81c46ea4c33be78c31649e4e43a4989f` (rest) and `4e431bebe59888820fa2a34475c5c8fafd9d0cdf76ffb6d0218c7fe2bfa4b5f2` (throws). Checkout and output paths can change emitted metadata and hashes.
