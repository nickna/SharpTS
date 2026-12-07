# Interpreter array binding patterns and includes

In the previous 44-case replay, array destructuring took 2.5465 times its August execution time across the two benchmark sizes and `includes` took 1.6228 times. Direct measurements identified iterator allocations while reserving lexical names and repeated array storage dispatch during a search. The changes reduce both costs. [Previous cohort](followup-cohort-3911.md)

## Historical boundary and controls

The direct probe loads the untouched `destructureArray` and `scanIncludes` guest function declarations from the benchmark sources. It runs them at `n = 1000` to make allocations and timing comparable across all five engines. The published series uses 10,000 and 100,000 iterations for destructuring, and 1,000 and 10,000 elements for includes. The direct measurements exclude process startup, parsing, type checking, benchmark calibration and driver output.

Each cell gives median milliseconds and current-thread managed bytes per guest invocation over five fresh processes per engine. Within a process, each guest function runs 16 warm-up calls followed by 16 measured calls. The five engines rotated through all five launch-order positions. All 6,400 invocations returned the expected value. This diagnostic disables .NET tiering in all five engines. The shipping benchmarks use normal tiering. The host ran Windows x64 build 29639 and .NET SDK 10.0.404.

| Function | August ms / B | TDZ parent ms / B | TDZ change ms / B | #3972 ms / B | Candidate ms / B |
|---|---:|---:|---:|---:|---:|
| `destructureArray` | 0.8635 / 1,122,328 | 1.0324 / 898,632 | 1.5052 / 1,571,152 | 2.0371 / 2,083,960 | 1.6148 / 1,211,272 |
| `read` | 0.5347 / 890,328 | 0.5677 / 586,632 | 0.6516 / 755,152 | 0.6975 / 603,960 | 0.7114 / 603,272 |
| `declare` | 0.6475 / 1,122,328 | 0.7205 / 898,632 | 1.0846 / 1,355,152 | 1.4938 / 1,779,960 | 1.0902 / 1,171,272 |
| `alias` | 0.6933 / 1,122,328 | 0.7939 / 898,632 | 1.1613 / 1,411,152 | 1.6509 / 1,899,960 | 1.2298 / 1,211,272 |
| `arithmetic` | 0.4095 / 841,480 | 0.4276 / 585,728 | 0.5070 / 754,192 | 0.5198 / 602,920 | 0.5162 / 602,312 |
| `scanIncludes` | 1.7180 / 955,555 | 1.6883 / 506,373 | 1.7499 / 524,565 | 2.0186 / 852,878 | 1.1708 / 842,600 |
| `fill` | 0.7351 / 863,112 | 0.7814 / 439,416 | 0.7983 / 439,880 | 0.9700 / 723,728 | 0.9526 / 723,120 |
| `scan` | 0.9226 / 100,680 | 0.8784 / 75,328 | 0.9431 / 92,592 | 1.0492 / 127,720 | 0.2215 / 119,912 |

The immediate parent of `60e8982cd` is `f30d0cc09`. That change introduced lexical reservation before block execution. The exact destructuring function added 672,520 B per invocation across this single commit. Two explicit lexical declarations added 456,520 B. Destructuring is lowered to a sequence containing a generated temporary and the two bound names. The candidate walks the existing statement lists directly to reserve these names, keeping the temporal dead zone and lexical scope ownership. Using and export declarations use the shared declaration collector. The direct candidate still takes longer than August to destructure the pair.

The `scan` control passes an already-filled array into the function, isolating 100 full misses over 1,000 elements. The candidate examines packed own data slots through the deque's two contiguous spans. It captures length before coercing the start index, checks the array shape after coercion and reads live properties when the representation, accessor, hole or prototype requires it. The `fill` control isolates building the array by calling `push`. These controls distinguish construction time from the savings while searching. The historical series establishes a single-commit boundary for lexical reservation. The includes controls cover the cumulative August-to-#3972 change.

## Parent and candidate launches

Times are milliseconds per guest invocation, in launch order. The paired ratio is the median of the five within-round candidate/parent ratios. The allocation delta compares the median bytes per invocation.

| Function | #3972 | Candidate | Paired ratio | Allocation change, B |
|---|---|---|---:|---:|
| `destructureArray` | 2.090, 2.209, 2.037, 1.982, 1.985 | 1.532, 1.795, 1.676, 1.545, 1.615 | 0.813 | -872,688 |
| `read` | 0.740, 0.693, 0.697, 0.723, 0.681 | 0.715, 0.794, 0.705, 0.692, 0.711 | 1.011 | -688 |
| `declare` | 1.612, 1.536, 1.486, 1.438, 1.494 | 1.090, 1.229, 1.118, 1.089, 1.084 | 0.752 | -608,688 |
| `alias` | 1.651, 1.628, 1.725, 1.818, 1.630 | 1.254, 1.369, 1.195, 1.230, 1.200 | 0.736 | -688,688 |
| `arithmetic` | 0.516, 0.512, 0.583, 0.602, 0.520 | 0.516, 0.576, 0.510, 0.515, 0.523 | 1.000 | -608 |
| `scanIncludes` | 2.019, 1.985, 2.275, 1.969, 2.189 | 1.178, 1.251, 1.139, 1.171, 1.171 | 0.583 | -10,278 |
| `fill` | 0.947, 0.970, 1.133, 0.962, 1.105 | 0.954, 1.056, 0.915, 0.933, 0.953 | 0.970 | -608 |
| `scan` | 1.049, 1.027, 1.218, 1.044, 1.143 | 0.222, 0.241, 0.209, 0.219, 0.222 | 0.210 | -7,808 |

## Exact inputs and reproduction

`destructureArray` and `scanIncludes` come from `benchmarks/cross-runtime/scripts/array-destructure.ts` and `array-includes.ts`. Both files match August. At the diagnostic size, the checksums are 3,000 and 255. The `read` control uses the same pair and two direct indexed reads. The `declare` control introduces two lexical bindings for the indexed values. The `alias` control adds a third lexical binding for the source array. The `arithmetic` control adds the constants 1 and 2 per iteration. Each of those controls returns 3,000. `fill` returns 1,000 and `scan` returns 100.

| Engine | Source revision | Release DLL SHA-256 |
|---|---|---|
| August | `572a2e31b` | `58fb7aebdf6275c3423666e365248c9e7b312e9ceb9911d9bf3c04e8b8b806be` |
| TDZ-parent | `f30d0cc09` | `a67ad22e76a6e907beaa601da327498c3bb5827b95ee3e88324abbc024c94521` |
| TDZ | `60e8982cd` | `dd57b061c94034d149eea171dc3dc8fa5976e884f2a0d32527c7a064f6df1c76` |
| 3972 | `379b6de38` | `dda8aa06cbac9a8ead072de51173640188cca2791d87f0fae4a1093d4ce959d0` |
| candidate | `a203f4473` | `15d26ca4597985b9b6400136d1d337787773f1daa264b11878d9b215c559f6ff` |

`379b6de38` has the same production code as the #3972 evidence revision `44251ba73`. The measured component binary used the two isolated commits `f5afb3282` and `a203f4473` on top of #3972. To reproduce from public PR history, create a worktree at `44251ba73` and run `git cherry-pick d31333a9d f3bcb6e3d` there. Those PR commits have the same stable patch IDs as the two measured changes, respectively. Build that worktree for the component candidate. The DLL hash above identifies the original measurement. Build each revision with `dotnet build src/SharpTS/SharpTS.csproj -c Release -m:1` in a separate worktree. Save the following two blocks as `Direct.csproj` and `Program.cs` in a scratch directory. Build once using `dotnet build Direct.csproj -c Release -p:SharpTSAssembly=<absolute-August-SharpTS.dll>`. For each process, copy the selected engine DLL over `bin/Release/net10.0/SharpTS.dll`, set `DOTNET_TieredCompilation=0` and invoke `dotnet <scratch>/bin/Release/net10.0/Direct.dll` from the source checkout. Use the revision order from the table and rotate the starting engine by one per round.

<details>
<summary>Direct probe project and source</summary>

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

string ReadDeclaration(string family, string name)
{
    string file = $"benchmarks/cross-runtime/scripts/{family}.ts";
    return Regex.Match(File.ReadAllText(file), @"function " + name + @"\(.*?\n\}",
        RegexOptions.Singleline).Value;
}

string source = ReadDeclaration("array-destructure", "destructureArray") + "\n"
    + ReadDeclaration("array-includes", "scanIncludes") + "\n" + """
    function read(n: number): number {
        const pair: number[] = [1, 2];
        let sum = 0;
        for (let i = 0; i < n; i++) { sum = sum + pair[0] + pair[1]; }
        return sum;
    }
    function declare(n: number): number {
        const pair: number[] = [1, 2];
        let sum = 0;
        for (let i = 0; i < n; i++) {
            const left = pair[0]; const right = pair[1]; sum = sum + left + right;
        }
        return sum;
    }
    function alias(n: number): number {
        const pair: number[] = [1, 2];
        let sum = 0;
        for (let i = 0; i < n; i++) {
            const copy = pair; const left = copy[0]; const right = copy[1]; sum = sum + left + right;
        }
        return sum;
    }
    function arithmetic(n: number): number {
        let sum = 0;
        for (let i = 0; i < n; i++) { sum = sum + 1 + 2; }
        return sum;
    }
    function fill(n: number): number {
        const values: number[] = [];
        for (let i = 0; i < n; i++) values.push(i);
        return values.length;
    }
    function scan(values: number[]): number {
        let sum = 0;
        for (let i = 0; i < 100; i++) { if (!values.includes(-1)) sum++; }
        return sum;
    }
    function make(n: number): number[] {
        const values: number[] = [];
        for (let i = 0; i < n; i++) values.push(i);
        return values;
    }
    """;

var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
interpreter.Interpret(statements, new TypeChecker().Check(statements));
var property = typeof(Interpreter).GetProperty("Environment", BindingFlags.Instance | BindingFlags.NonPublic);
var environment = (RuntimeEnvironment)property!.GetValue(interpreter)!;
ISharpTSCallable GetFunction(string name)
{
    environment.TryGet(name, out var value);
    return (ISharpTSCallable)value.ToObject()!;
}

const int n = 1000;
const int repeats = 16;
RuntimeValue size = RuntimeValue.FromNumber(n);
RuntimeValue prefilled = GetFunction("make").CallV2(interpreter, [size]);
var cases = new[] {
    ("destructureArray", 3 * n, size), ("read", 3 * n, size), ("declare", 3 * n, size),
    ("alias", 3 * n, size), ("arithmetic", 3 * n, size), ("scanIncludes", 255, size),
    ("fill", n, size), ("scan", 100, prefilled)
};
foreach (var (name, expected, argument) in cases)
{
    var function = GetFunction(name);
    RuntimeValue[] arguments = [argument];
    for (int i = 0; i < repeats; i++)
        if (function.CallV2(interpreter, arguments).AsNumber() != expected) throw new Exception(name);

    var clock = Stopwatch.StartNew();
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < repeats; i++)
        if (function.CallV2(interpreter, arguments).AsNumber() != expected) throw new Exception(name);
    long bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / repeats;
    Console.WriteLine($"{name} {clock.Elapsed.TotalMilliseconds / repeats:F6} {bytes} {expected}");
}
```

</details>
