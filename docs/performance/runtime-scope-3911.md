# Interpreter scope allocations

The direct probe loaded the original guest function from each driver and checked its result on every invocation. It warmed and measured 50 calls per workload, except for the three-call shift control. The figures below are median current-thread bytes per invocation over three fresh processes with .NET tiering disabled. The historical builds and scope-only experiment ran during development. Timed comparisons use the separately replayed v3 drivers.

| Guest function | Checksum | August | Before execution frames | With execution frames | PR parent | Expression-only scope change | Integrated follow-up |
|---|---:|---:|---:|---:|---:|---:|---:|
| `scanIncludes(1000)` | 255 | 955,434 | 463,063 | 489,431 | 852,900 | 852,900 | 842,600 |
| `dateNumericLoop(100)` | 4950 | 89,002 | 36,722 | 62,889 | 65,035 | 16,235 | 15,547 |
| `boundedArithmetic(1000)` | 40748 | 841,480 | 321,200 | 577,712 | 602,920 | 114,920 | 114,312 |
| `shiftDrain(1000)` | 499500 | 117,238,792 | 951,368 | 1,463,880 | 2,372,312 | 1,396,312 | 1,395,544 |

The adjacent October commits are `cf7754c3d` and `4c2903613`. They bracket the change to immutable interpreter frames selected via an async-local value. Date and braced arithmetic each added about 256 bytes per loop iteration across that boundary. Unbraced 100-iteration expression, numeric coercion, Date member lookup and Date dispatch controls each added 512 bytes **per complete invocation** (9,200 to 9,712 bytes). Other changes landed in the same commit. This comparison locates the block-sensitive cost. It does not attribute every historical difference to frames.

At `58f1d10fa` the interpreter reuses the enclosing environment for an expression-only block and skips writing an unchanged frame. The resolver applies the same rule before computing lexical distances. An expression-only block still executes its statements through the ordinary cancellation, exception and debugger paths. Blocks that declare bindings retain distinct environments. Debugger scope inspection can omit an empty intermediate environment. Visible bindings and shadowing order are preserved.

The integrated array changes independently affect the includes, declaration and queue paths. The [array component study](runtime-array-interpreter-3911.md) isolates them. The [three-launch cohort](runtime-cohort-3911.md) compares the integrated interpreter with the PR parent and August under the standard timing budget.

## Expression, coercion, lookup and dispatch

Each control runs an unbraced loop for 100 iterations and returns 700. The expression control adds 7, coercion applies unary plus to the string `"7"`, lookup reads a Date method without calling it, and dispatch calls that method on the same prebuilt Date. Each cell gives median milliseconds and allocated bytes per guest function invocation from three fresh processes. These diagnostic timings come from separate runs per engine. The allocation counts identify the October boundary more precisely than the elapsed differences.

| Control | August ms / B | Before frames ms / B | With frames ms / B | PR parent ms / B | Scope change ms / B | Integrated ms / B |
|---|---:|---:|---:|---:|---:|---:|
| Expression | 0.076036 / 53,480 | 0.027665 / 9,200 | 0.030870 / 9,712 | 0.039130 / 6,120 | 0.038673 / 6,120 | 0.036776 / 5,512 |
| Coercion | 0.086442 / 53,480 | 0.037642 / 9,200 | 0.042906 / 9,712 | 0.055871 / 6,120 | 0.057185 / 6,120 | 0.048681 / 5,512 |
| Lookup | 0.110312 / 53,480 | 0.056544 / 9,200 | 0.065947 / 9,712 | 0.088807 / 6,120 | 0.094271 / 6,120 | 0.078309 / 5,512 |
| Dispatch | 0.185823 / 53,480 | 0.062326 / 9,200 | 0.068001 / 9,712 | 0.091874 / 6,120 | 0.110762 / 6,120 | 0.076059 / 5,512 |

## Reproduction

Use the `benchmarks/cross-runtime/scripts` tree from `95f46221b` for every run. Only the runtime changes between columns. The four driver functions use a new interpreter per function. The expression controls share one interpreter with their Date and array fixtures created before measurement. Both groups check every return value. They run in separate processes with tiered compilation disabled.

| Column | Runtime sources | Measured Release DLL SHA-256 |
|---|---|---|
| August | `572a2e31b` | `58fb7aebdf6275c3423666e365248c9e7b312e9ceb9911d9bf3c04e8b8b806be` |
| Before frames | `cf7754c3d` | `deaff36f7522d20c9848f5e99fcab0b27deb705926fe19cc0b23c67c9fb8bb2f` |
| With frames | `4c2903613` | `a1ff6e46f5818aca40363be0ce57fb60f478508bbd910b4410fbc18506d78124` |
| PR parent | `379b6de38`, same production source as `44251ba73` | `dda8aa06cbac9a8ead072de51173640188cca2791d87f0fae4a1093d4ce959d0` |
| Scope change | `58f1d10fa` | `1064d07e88f088267154e98099484293dd5fdb845ab240d96bb118ec96477f2b` |
| Integrated | `95f46221b` | `b8a91e8add7d982249ea500532a176eeb29bb80464da8d5001d7a7b8491553ee` |

In separate checkouts, build each engine with `dotnet build src/SharpTS/SharpTS.csproj -c Release -m:1` using SDK 10.0.404. Save the two blocks below as `ScopeProbe.csproj` and `Program.cs` in a separate directory. The project references the August runtime so the same probe executable can load every measured runtime.

<details>
<summary>Probe source</summary>

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="SharpTS" HintPath="$(SharpTSAssembly)" />
  </ItemGroup>
</Project>
```

```csharp
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;

string scripts = Path.Combine(args[0], "benchmarks", "cross-runtime", "scripts");
if (args[1] == "drivers")
{
    var cases = new[] {
        ("array-includes", "scanIncludes", 1000, 255),
        ("date-numeric", "dateNumericLoop", 100, 4950),
        ("lib/algorithms", "boundedArithmetic", 1000, 40748),
        ("array-queue", "shiftDrain", 1000, 499500)
    };
    foreach (var (file, name, n, expected) in cases)
    {
        string source = File.ReadAllText(Path.Combine(scripts, file + ".ts"));
        var match = Regex.Match(source, @"function " + name + @"\(.*?\n\}", RegexOptions.Singleline);
        if (!match.Success) throw new InvalidDataException(name);
        using var interpreter = Install(match.Value);
        Measure(interpreter, name, n, expected, name == "shiftDrain" ? 3 : 50);
    }
}
else if (args[1] == "controls")
{
    const string source = """
        const day = new Date(7);
        const nums: number[] = [];
        for (let i=0;i<1000;i++) nums.push(i);
        function expression(n:number): number { let s=0; for(let i=0;i<n;i++) s=s+7; return s; }
        function coerce(n:number): number { let s=0; for(let i=0;i<n;i++) s=s+(+"7"); return s; }
        function lookup(n:number): number { let s=0; for(let i=0;i<n;i++) s=s+(day.getTime ? 7 : 0); return s; }
        function dispatch(n:number): number { let s=0; for(let i=0;i<n;i++) s=s+day.getTime(); return s; }
        function includes(n:number): number { let s=0; for(let i=0;i<n;i++) s=s+(nums.includes(-1) ? 0 : 7); return s; }
        function fill(n:number): number { const a:number[]=[]; for(let i=0;i<n;i++) a.push(7); return a.length*7; }
        """;
    using var interpreter = Install(source);
    foreach (var name in new[] { "expression", "coerce", "lookup", "dispatch", "includes", "fill" })
        Measure(interpreter, name, 100, 700, 100);
}
else throw new ArgumentException("Select drivers or controls.");

static Interpreter Install(string source)
{
    var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
    var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
    interpreter.Interpret(statements, new TypeChecker().Check(statements));
    return interpreter;
}

static void Measure(Interpreter interpreter, string name, int size, int expected, int repeats)
{
    var property = typeof(Interpreter).GetProperty("Environment", BindingFlags.Instance | BindingFlags.NonPublic);
    var environment = (RuntimeEnvironment)property!.GetValue(interpreter)!;
    environment.TryGet(name, out var value);
    var function = (ISharpTSCallable)value.ToObject()!;
    RuntimeValue[] arguments = [RuntimeValue.FromNumber(size)];
    for (int i = 0; i < repeats; i++)
        if (function.CallV2(interpreter, arguments).AsNumber() != expected) throw new Exception(name);

    var watch = Stopwatch.StartNew();
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < repeats; i++)
        if (function.CallV2(interpreter, arguments).AsNumber() != expected) throw new Exception(name);
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    Console.WriteLine($"{name}({size}) {watch.Elapsed.TotalMilliseconds / repeats:F6} ms {(double)bytes / repeats:F2} B checksum {expected}");
}
```

</details>

In PowerShell, set `$driverCheckout` to the integrated checkout, `$augustDll` to the absolute path of the August Release DLL and `$engineCheckouts` to the six checkout paths in table order. From the probe project directory, run the following. Each per-engine directory receives that revision's runtime dependencies. The probe is built once and reused for all launches.

```powershell
dotnet build ScopeProbe.csproj -c Release "-p:SharpTSAssembly=$augustDll"
if ($LASTEXITCODE) { throw 'Probe build failed' }
$probeOutput = (Resolve-Path bin/Release/net10.0).Path
$env:DOTNET_TieredCompilation = '0'
foreach ($checkout in $engineCheckouts) {
    $revision = git -C $checkout rev-parse --short HEAD
    $engineOutput = Join-Path $checkout 'src/SharpTS/bin/Release/net10.0'
    $dest = New-Item -ItemType Directory -Path "replay-$revision" -Force
    Get-ChildItem $engineOutput -File | Copy-Item -Destination $dest.FullName
    Get-ChildItem $probeOutput -File -Filter 'ScopeProbe.*' | Copy-Item -Destination $dest.FullName
    $probeDll = Join-Path $dest.FullName 'ScopeProbe.dll'
    foreach ($group in 'drivers','controls') {
        foreach ($launch in 1..3) {
            dotnet $probeDll $driverCheckout $group
            if ($LASTEXITCODE) { throw "$revision $group $launch failed" }
        }
    }
}
```
