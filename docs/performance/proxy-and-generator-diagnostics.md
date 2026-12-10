# Compiled proxy enumeration and interpreted generator handoffs

Compiled `Object.keys` on a two-key proxy used **55% fewer managed bytes per enumeration**. Consuming 100,000 yields from the interpreted numeric generator dropped from **1,402 to 124 ms** in a single-process diagnostic. The main report measures the unmodified workload against Node with the stock v3 warmup and sampling budgets. [Stock Node comparison](node-parity-20261209.md) · [Proxy issue #4029](https://github.com/nickna/SharpTS/issues/4029) · [Generator issue #4030](https://github.com/nickna/SharpTS/issues/4030)

Measurements used Windows x64 and Release builds from .NET SDK 10.0.404. Main was `22220ab72`, CLI SHA-256 `0ab0b80fdd95e619576253dca42ab3c077918548076cab5df3877060fa1e7641`. The development measurements used an uncommitted working tree, CLI SHA-256 `d4c8bbef038ce6734d722357734975b0306f5c06a45b697612f497bbeee7c214`. Commit `57af3b5b7` is the first revision containing the measured proxy and generator changes. Use that revision to reproduce the diagnostic behavior. The stock Node comparison in the main report identifies the exact measured commit and binary. Both builds ran on the same host.

## Compiled proxy allocation

The stock guest creates one proxy before its loop. Its trap increments a counter and returns `Reflect.ownKeys(target)`. The guest sums the lengths of the fresh `Object.keys` results and returns that sum plus the trap counter. A forwarding proxy with an empty handler and a direct `Reflect.ownKeys` call use the same two string keys. [Stock guest](../../benchmarks/cross-runtime/scripts/object-keys.ts)

| Operation | Check per 10,000 | Main bytes/enumeration | Candidate bytes/enumeration | Change |
|---|---:|---:|---:|---:|
| Stock proxy with ownKeys trap | 30,000 | 4,664.70 | 2,112.48 | −54.7% |
| Proxy with empty handler | 20,000 | 2,400.26 | 1,448.23 | −39.7% |
| Reflect.ownKeys on ordinary object | 20,000 | 192.05 | 192.05 | 0.0% |

Each of three fresh CLRs produced the same byte count per build and case. A startup hook called the emitted guest function three times to warm it, then measured three more invocations with `GC.GetAllocatedBytesForCurrentThread()`. Each invocation performed 10,000 enumerations and its checksum was checked. Tiering was disabled for this allocation diagnostic. The counts include the host's reflection call and result boxing once per 10,000 enumerations.

For the two-key receiver, main's emitted bridge constructs 12 delegates and three argument arrays and looks up three reflected methods on each enumeration. The candidate initializes seven static callbacks and one argument array per emitted runtime and calls one cached reflected method per enumeration. It also avoids constructing invariant-check descriptors for keys already present in the trap result on an exact dictionary with a standard string comparer. The measurement includes both changes. Guest trap lookup stays live for each operation. A proxied target still receives every descriptor read in order. [Emitted bridge](../../src/SharpTS/Compilation/RuntimeEmitter.Proxy.EnumerableKeys.cs) · [Proxy operations](../../src/SharpTS/Runtime/Types/SharpTSProxy.cs)

## Interpreted generator handoffs

Each process parsed and type-checked its guest once, called the selected function with 1,000 items to warm it, signalled readiness and waited for the start request. The measured call consumed 100,000 items and verified the sum **4,999,950,000**. The parent started the ready processes in each group together. Engine order alternated across three rounds. Every one of the 96 processes produced the expected sum. [Stock producer and consumer](../../benchmarks/cross-runtime/scripts/language-hot-paths.ts)

| Consumer or control | Concurrent processes | Main round times, ms | Candidate round times, ms | Median paired candidate/main | Main → candidate bytes/item |
|---|---:|---|---|---:|---:|
| Direct summation | 1 | 90.36 / 95.39 / 95.18 | 93.26 / 118.29 / 93.52 | 1.032× | 32.02 → 32.02 |
| Stock for…of | 1 | 1,413.12 / 1,402.37 / 1,004.22 | 124.30 / 146.16 / 123.38 | 0.104× | 1,784.32 → 1,136.05 |
| Public .next() | 1 | 1,418.20 / 1,435.79 / 1,269.50 | 369.08 / 388.32 / 373.80 | 0.270× | 1,797.12 → 1,136.30 |
| Stock for…of with worker-only producer | 1 | 1,155.31 / 1,560.66 / 999.19 | 944.78 / 1,049.42 / 1,009.46 | 0.818× | 1,784.31 → 1,168.31 |
| Stock for…of | 4 | 1,756.85 / 1,545.40 / 1,512.43 | 150.29 / 149.01 / 143.62 | 0.095× | 1,784.25 → 1,136.05 |
| Stock for…of | 8 | 2,136.85 / 1,757.60 / 1,741.88 | 240.70 / 175.67 / 198.59 | 0.113× | 1,784.25 → 1,136.05 |

Each time is the mean across the simultaneous processes in that round. Bytes/item uses the median of the three round means and includes both threads when a worker runs. The direct control had a wider timing spread on the candidate. The four- and eight-process controls exercise concurrent generators on this host. They do not reproduce the full test-suite load that originally motivated zero-spin handoffs. [Previous contention investigation](https://github.com/nickna/SharpTS/pull/1848)

The candidate advances a simple numeric range on the caller thread, keeping its current double between yields. The worker-only control appends one `return;` after the stock producer loop. The additional statement keeps both builds on the worker path and leaves the per-item guest work identical. This control saved **616 bytes/item** by retaining the worker's logical interpreter frame across yields. Its three elapsed-time ratios ranged from **0.672× to 1.010×**. The public iterator-result objects still contribute to the allocation counts. [Range eligibility](../../src/SharpTS/Runtime/Types/NumericGeneratorRange.cs) · [Worker and cursor resume](../../src/SharpTS/Runtime/Types/SharpTSGenerator.cs)

## Correctness and reproduction

Commit `14117f91f` restricts the cursor to parameter environments created by the generator function call. A host using the public generator constructor can retain and modify its supplied environment between yields. A regression test changes the bound from 3 to 1 after receiving 0 and expects immediate completion. The measured stock and public-next cases both call the generator from JavaScript.

The development candidate passed all 371 focused generator and proxy tests. The shipping CLI at `14117f91f` (SHA-256 `e45c553b14c0c9ce6e34025eeed836c0ece54ee6f75cf2b49d5f3308843ec9b2`) matched main on the public-constructor reproducer. Seven independent guest fixtures matched Node v22.23.2 in both SharpTS modes on the development and shipping builds, including the order of nested extensibility and descriptor traps, the identity of an exception from the last descriptor read, and keeping a child iterator's receiver when a call argument yields. Runtime tests also schedule a timer or attach a debugger between yields and enable VM cancellation on a suspended cursor. [Proxy tests](../../tests/SharpTS.Tests/SharedTests/ProxyTests.cs) · [Generator protocol tests](../../tests/SharpTS.Tests/SharedTests/GeneratorTests.cs) · [Generator lifetime tests](../../tests/SharpTS.Tests/RuntimeTests/GeneratorLifetimeTests.cs)

Run from the checkout root with .NET 10 and Node 22.23.2. To repeat on main, use its checkout as the working directory.

```powershell
$revision = git rev-parse --short=12 HEAD
$sweepOutput = Join-Path ([IO.Path]::GetTempPath()) ("SharpTS-proxy-generator-" + $revision + "-" + [guid]::NewGuid())
./benchmarks/cross-runtime/run-benchmarks.ps1 -Workloads object-keys,language-hot-paths -Runtimes compiled,interpreter,node -Launches 3 -NoSnapshot -OutputDirectory $sweepOutput
dotnet test tests/SharpTS.Tests/SharpTS.Tests.csproj -c Release --filter 'FullyQualifiedName~SharedTests.GeneratorTests|FullyQualifiedName~RuntimeTests.GeneratorLifetimeTests|FullyQualifiedName~SharedTests.ProxyTests|FullyQualifiedName~SharedTests.JSONProxyTests'
```

<details>
<summary>Reproduce the auxiliary controls from a fresh checkout</summary>

Build main and the candidate in separate checkouts with `dotnet build src/SharpTS/SharpTS.csproj -c Release`. Keep their Release directories intact. Use the root of the checkout containing this report as the working directory for the following block (for example, `27c5eec01`). The block reads the probe sources and stock benchmark inputs from that checkout. Supply the absolute path of each separately built SharpTS.dll when prompted. Python 3 is required. It extracts the probe sources embedded below and prints every checked result. Each generator result gives its elapsed milliseconds and total allocated bytes. Proxy lines give bytes per enumeration.

```powershell
$baseDll = (Resolve-Path -LiteralPath (Read-Host 'Path to SharpTS.dll built at 22220ab72')).Path
$candidateDll = (Resolve-Path -LiteralPath (Read-Host 'Path to SharpTS.dll built at 57af3b5b7')).Path
$d = 'artifacts/proxy-generator-diagnostic'
New-Item -ItemType Directory -Force $d | Out-Null
$report = Get-Content docs/performance/proxy-and-generator-diagnostics.md -Raw
$pattern = '(?ms)^<!-- source ([\w.]+) -->\r?\n```\w+\r?\n(.*?)^```\r?$'
foreach ($entry in [regex]::Matches($report, $pattern)) {
    Set-Content -Encoding utf8 (Join-Path $d $entry.Groups[1].Value) $entry.Groups[2].Value
}
python "$d/run.py" "$baseDll" "$candidateDll"
```

<!-- source Program.cs -->
```csharp
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;

string name = args[0];
int n = int.Parse(args[1], CultureInfo.InvariantCulture);
string stock = File.ReadAllText("benchmarks/cross-runtime/scripts/language-hot-paths.ts");
string generator = stock[stock.IndexOf("function* numericRange(", StringComparison.Ordinal)..];
generator = generator[..(generator.IndexOf("return sum;", StringComparison.Ordinal) + "return sum;".Length)] + " }";
var split = generator.IndexOf("function generatorRange(", StringComparison.Ordinal);
string fallbackProducer = generator[..split].TrimEnd();
fallbackProducer = fallbackProducer[..^1].Replace("function* numericRange(", "function* workerRange(", StringComparison.Ordinal)
    + "\n return;\n}\n";
string fallbackConsumer = generator[split..].Replace("function generatorRange(", "function fallbackRange(", StringComparison.Ordinal)
    .Replace("of numericRange(", "of workerRange(", StringComparison.Ordinal);
string source = generator + "\n" + fallbackProducer + fallbackConsumer + """

    function manualNext(n: number): number {
        let sum = 0;
        const iter = numericRange(n);
        while (true) {
            const step = iter.next();
            if (step.done) break;
            sum = sum + (step.value as number);
        }
        return sum;
    }
    function directLoop(n: number): number {
        let sum = 0;
        for (let i = 0; i < n; i++) sum = sum + i;
        return sum;
    }
    """;
var body = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
interpreter.Interpret(body, new TypeChecker().Check(body));
var env = (RuntimeEnvironment)typeof(Interpreter).GetProperty("Environment",
    BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(interpreter)!;
if (!env.TryGet(name, out var callee)) throw new InvalidOperationException(name);
var fn = (ISharpTSCallable)callee.ToObject()!;
void Run(int size) {
    var sum = fn.CallV2(interpreter, [RuntimeValue.FromNumber(size)]).AsNumber();
    if (sum != size * ((size - 1.0) / 2)) throw new InvalidOperationException("Invalid checksum " + sum);
}
Run(1000);
Console.WriteLine("READY");
Console.Out.Flush();
if (Console.ReadLine() != "RUN") throw new InvalidOperationException("Missing start signal");
long before = GC.GetTotalAllocatedBytes(precise: true);
var clock = Stopwatch.StartNew();
Run(n);
clock.Stop();
long bytes = GC.GetTotalAllocatedBytes(precise: true) - before;
Console.WriteLine(FormattableString.Invariant($"RESULT,{name},{n},{n * ((n - 1.0) / 2)},{clock.Elapsed.TotalMilliseconds:F6},{bytes}"));
```

<!-- source StartupHook.cs -->
```csharp
using System.Reflection;

public static class StartupHook
{
    public static void Initialize()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            var entry = Assembly.GetEntryAssembly()!;
            var program = entry.GetType("$Program", throwOnError: true)!;
            var methods = program.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            foreach (var (name, factor) in new[] { ("proxyRecordKeys", 3), ("traplessProxyKeys", 2), ("ordinaryReflectKeys", 2) })
            {
                var method = methods.Single(m => (m.Name == name || m.Name.EndsWith("_" + name, StringComparison.Ordinal)) &&
                    m.GetParameters().Length == 1);
                const int n = 10000;
                object?[] args = [(double)n];
                double Call() => Convert.ToDouble(method.Invoke(null, args));
                for (int i = 0; i < 3; i++)
                    if (Call() != n * factor) throw new InvalidOperationException(method.Name);
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 3; i++)
                    if (Call() != n * factor) throw new InvalidOperationException(method.Name);
                long delta = GC.GetAllocatedBytesForCurrentThread() - before;
                Console.WriteLine($"ALLOC,{name},{n},{n * factor},{delta},{delta / (3.0 * n):F4}");
            }
        };
    }
}
```

<!-- source run.py -->
```python
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import os
import shutil
import subprocess
import sys

root = Path.cwd()
work = Path(__file__).resolve().parent
clis = [Path(arg).resolve(strict=True) for arg in sys.argv[1:]]
if len(clis) != 2:
    raise SystemExit("Supply the main and candidate CLI paths")
env = os.environ.copy()
env.pop("DOTNET_STARTUP_HOOKS", None)
stock = (root / "benchmarks/cross-runtime/scripts/object-keys.ts").read_text()
proxy = stock[stock.index("function proxyRecordKeys"):stock.index("const sizes:")]
source = proxy + """
function traplessProxyKeys(n: number): number {
    const record: any = new Proxy({ first: 1, second: 2 }, {});
    let checksum: number = 0;
    for (let i: number = 0; i < n; i++) {
        const keys: string[] = Object.keys(record);
        checksum = checksum + keys.length;
    }
    return checksum;
}
function ordinaryReflectKeys(n: number): number {
    const record: any = { first: 1, second: 2 };
    let checksum: number = 0;
    for (let i: number = 0; i < n; i++) {
        const keys = Reflect.ownKeys(record);
        checksum = checksum + keys.length;
    }
    return checksum;
}
console.log(proxyRecordKeys(1), traplessProxyKeys(1), ordinaryReflectKeys(1));
"""
project = root / "benchmarks/cross-runtime/probes/ObjectKeysAllocationProbe/ObjectKeysAllocationProbe.csproj"
shutil.copyfile(project, work / "Probe.csproj")
hosts = []
for idx, cli in enumerate(clis):
    folder = work / str(idx)
    folder.mkdir(exist_ok=True)
    host = folder / "Probe.dll"
    subprocess.run(["dotnet", "build", str(work / "Probe.csproj"), "-t:Rebuild", "-c", "Release",
                    "-p:SharpTSDll=" + str(cli), "-o", str(folder)], env=env, check=True)
    for dll in cli.parent.glob("*.dll"):
        shutil.copy2(dll, folder / dll.name)
    hosts.append(host)
    guest = folder / "driver.ts"
    guest.write_text(source, encoding="utf8")
    app = folder / "guest.dll"
    subprocess.run(["dotnet", str(cli), "--compile", str(guest), "-o", str(app)], env=env, check=True)
    proxy_env = dict(env, DOTNET_STARTUP_HOOKS=str(host), DOTNET_TieredCompilation="0")
    for rnd in range(3):
        print("proxy", idx, rnd, flush=True)
        subprocess.run(["dotnet", str(app)], env=proxy_env, check=True, timeout=60)

cases = [("directLoop", 1), ("generatorRange", 1), ("manualNext", 1),
         ("fallbackRange", 1), ("generatorRange", 4), ("generatorRange", 8)]
for rnd in (1, 2, 3):
    for case, count in cases:
        for idx in ((0, 1) if rnd % 2 else (1, 0)):
            procs = []
            pool = ThreadPoolExecutor(max_workers=count)
            try:
                for _ in range(count):
                    procs.append(subprocess.Popen(["dotnet", str(hosts[idx]), case, "100000"],
                        cwd=root, env=env, text=True, stdin=subprocess.PIPE, stdout=subprocess.PIPE))
                ready = [pool.submit(p.stdout.readline) for p in procs]
                if any(f.result(timeout=60).strip() != "READY" for f in ready):
                    raise RuntimeError("Generator setup failed")
                for p in procs:
                    p.stdin.write("RUN\n")
                    p.stdin.flush()
                for lane, p in enumerate(procs):
                    output, _ = p.communicate(timeout=90)
                    if p.returncode or not output.startswith("RESULT,"):
                        raise RuntimeError(output)
                    print("generator", idx, rnd, count, lane, output.strip(), flush=True)
            finally:
                for p in procs:
                    if p.poll() is None:
                        p.kill()
                    p.wait()
                pool.shutdown(wait=True)
```

</details>
