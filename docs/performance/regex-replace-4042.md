# Interpreted RegExp replacement on short strings

The interpreter used **92% fewer managed bytes per replacement** in the fresh-literal diagnostic, from 2,298.9 to 176.3. Its median time fell from 3,435.9 to 971.6 ns per operation. All three process pairs improved for both fresh and reused receivers. The [stock driver](../../benchmarks/cross-runtime/scripts/regex-replace.ts) and [issue #4042](https://github.com/nickna/SharpTS/issues/4042) use the same 23-character input, three matches, literal and replacement.

The [interpreter](../../src/SharpTS/Runtime/BuiltIns/StringBuiltIns.cs) still resolves `Symbol.replace` on every call. When that lookup selects the intrinsic, it passes the receiver and arguments directly. The [RegExp implementation](../../src/SharpTS/Runtime/BuiltIns/RegExpBuiltIns.cs) checks the live getter for each flag in order and reuses the internal flag string when it matches. This also fixes the interpreter's missing prototype getter calls in [#4075](https://github.com/nickna/SharpTS/issues/4075). An unmodified instance starts with its own writable `lastIndex` of +0, so a global reset to +0 can leave that descriptor unmaterialized. Once a descriptor store exists, the strict write still checks writability. Only functional replacements need to capture callback state.

## Measurements

Each timing cell gives the process means or their median in nanoseconds per operation. Allocation columns show the median managed bytes per operation on the current thread. The rows overlap. For example, the string built-in includes symbol resolution and invocation. The short loop-only timings varied considerably between launches, so subtracting them from the replacement rows would give unreliable estimates.

| Probe | Main launches | Median | Candidate launches | Median | Main B/op | Candidate B/op |
|---|---:|---:|---:|---:|---:|---:|
| `native` | 129.2 / 114.6 / 122.8 | 122.8 | 124.8 / 106.5 / 120.3 | 120.3 | 72.0 | 72.0 |
| `new` | 18.0 / 18.9 / 16.9 | 18.0 | 17.4 / 16.1 / 16.4 | 16.4 | 72.0 | 72.0 |
| `method` | 8.7 / 9.6 / 9.1 | 9.1 | 9.3 / 8.9 / 8.7 | 8.9 | 0.0 | 0.0 |
| `resolve` | 81.6 / 73.9 / 84.0 | 81.6 | 85.2 / 73.8 / 86.0 | 85.2 | 0.0 | 0.0 |
| `flags` | 612.9 / 598.7 / 593.8 | 598.7 | 138.9 / 117.2 / 141.2 | 138.9 | 528.0 | 0.0 |
| `invoke-reused` | 1110.3 / 1146.3 / 1104.7 | 1110.3 | 337.2 / 340.5 / 350.7 | 340.5 | 984.0 | 72.0 |
| `invoke-fresh` | 1562.6 / 2007.9 / 1690.4 | 1690.4 | 347.8 / 339.6 / 377.2 | 347.8 | 1899.3 | 144.0 |
| `string-reused` | 1330.5 / 1382.3 / 1411.1 | 1382.3 | 498.7 / 486.0 / 484.1 | 486.0 | 1128.0 | 72.0 |
| `string-fresh` | 2498.9 / 2369.3 / 2277.0 | 2369.3 | 490.2 / 492.8 / 477.7 | 490.2 | 2265.8 | 144.0 |
| `guest-loop` | 658.3 / 715.2 / 258.7 | 658.3 | 254.9 / 259.4 / 253.8 | 254.9 | 32.3 | 32.3 |
| `guest-call` | 703.3 / 700.6 / 724.7 | 703.3 | 615.8 / 843.1 / 699.0 | 699.0 | 504.3 | 504.3 |
| `guest-reused` | 2124.0 / 2062.7 / 2166.5 | 2124.0 | 846.5 / 963.7 / 881.3 | 881.3 | 1160.4 | 104.3 |
| `guest-fresh` | 5012.5 / 3243.7 / 3435.9 | 3435.9 | 963.8 / 1108.1 / 971.6 | 971.6 | 2298.9 | 176.3 |

- `native` runs a reused .NET Regex. `new` constructs and publishes a fresh SharpTS object with a cached template. Each costs 72 bytes, accounting for the 144 bytes in the candidate's `string-fresh` row.
- `method` and `resolve` look up the string method and RegExp symbol respectively. `flags` reads the actual flags property. `invoke` calls the preselected symbol method. `string` calls the string built-in with a RegExp receiver for the replacement protocol.
- `guest` runs interpreted functions. The two controls sum the input length directly or through a guest identity function. Every replacement and control loop checks a sum of 230,000 over 10,000 iterations. The interpreter's ordinary loop and invocation bookkeeping remains in these figures. The separate [regression tests](../../tests/SharpTS.Tests/InterpreterTests/RegExpReplacementTests.cs) check the replacement text, callback arguments, frozen receivers and mutations during lookup.

## Reproduction

Run Release on Windows x64, Intel Core i7-14700T, .NET SDK 10.0.405 and runtime 10.0.16. The table identifies the measured binaries by content hash.

| Build | SharpTS.dll SHA-256 |
|---|---|
| Main `d15ce541e5b80826dae83505453cabc44f6eb41f` | `cc259a5b8b7df48e6a40c99a18b968a70ee051a7c3cf0bccd0f1b3300ac09776` |
| Development build with these RegExp changes | `046d2da07cb1bcb1963263f5f72dbf26ac54fc967f7d613bba1e006d7b90fc61` |

Compile the probe below in a separate net10.0 console project with implicit usings and nullable enabled, a DLL reference to the main Release build of SharpTS, and assembly name `SharpTS.Tests` for internal access. Make two copies of the probe output directory and put each build's SharpTS.dll next to its copy. Run `dotnet SharpTS.Tests.dll` one process at a time, alternating main then candidate, candidate then main, and main then candidate. Each row warms for at least 250 ms and measures for at least 250 ms in batches of 10,000. Parsing, checking and declaration setup happen outside the measured batches. A preliminary run overlapped other work and showed a 1,092 ns native control. The table reports the full second run.

<details>
<summary>Diagnostic source</summary>

```csharp
using System.Diagnostics;
using System.Text.RegularExpressions;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;

const int n = 10_000;
const string input = "foo bar foo baz foo qux";
using var interp = new Interpreter(stdout: TextWriter.Null, stderr: TextWriter.Null);
var regex = new SharpTSRegExp("foo", "g");
var managed = new Regex("foo", RegexOptions.ECMAScript | RegexOptions.Compiled);
var selected = (BuiltInMethod)interp.GetSymbolPropertyValue(regex, SharpTSSymbol.Replace)!;
var text = RuntimeValue.FromString(input);
var replacement = RuntimeValue.FromString("bar");
var strMethod = StringBuiltIns.GetPrototypeMethod("replace")!;
var definitions = new Dictionary<string, string> {
    ["loop"] = "input.length",
    ["call"] = "identity(input).length",
    ["reused"] = "input.replace(rx, 'bar').length",
    ["fresh"] = "input.replace(/foo/g, 'bar').length",
};
static List<Stmt> Parse(string src) => new Parser(new Lexer(src).ScanTokens()).ParseOrThrow();
var declarations = Parse("function identity(s: string): string { return s; }\n"
    + string.Join("\n", definitions.Select(d => $$"""
        function {{d.Key}}(input: string, n: number): number {
            const rx = /foo/g;
            let sum = 0;
            for (let i = 0; i < n; i++) sum = sum + {{d.Value}};
            return sum;
        }
        """)));
var map = new TypeChecker().Check(declarations);
interp.Interpret(declarations, map);

void Benchmark(string name, Func<int> test)
{
    int check = n * (name switch {
        "method" or "resolve" or "flags" => 1,
        "new" => 3,
        _ => input.Length
    });
    if (test() != check) throw new Exception(name);
    var start = Stopwatch.GetTimestamp();
    do { test(); } while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 250);

    int reps = 0;
    long bytes = GC.GetAllocatedBytesForCurrentThread();
    long t = Stopwatch.GetTimestamp();
    do
    {
        if (test() != check) throw new Exception(name);
        reps++;
    } while (Stopwatch.GetElapsedTime(t).TotalMilliseconds < 250);
    double ns = Stopwatch.GetElapsedTime(t).TotalNanoseconds / (n * reps);
    double alloc = (GC.GetAllocatedBytesForCurrentThread() - bytes) / (double)(n * reps);
    Console.WriteLine($"{name,-18} {ns,9:F1} ns/op {alloc,8:F1} bytes/op  check={check}");
}

void Repeat(string name, Func<int> step) => Benchmark(name, () =>
{
    int sum = 0;
    for (int i = 0; i < n; i++) sum += step();
    return sum;
});

Repeat("native", () => managed.Replace(input, "bar").Length);
SharpTSRegExp? sink = null;
Repeat("new", () =>
{
    var rx = new SharpTSRegExp("foo", "g");
    Volatile.Write(ref sink, rx);
    return rx.Source.Length;
});
Repeat("method", () => ReferenceEquals(
    interp.GetStringPrototype().GetUnmodifiedMethod("replace"), strMethod) ? 1 : 0);
Repeat("resolve", () => ReferenceEquals(
    interp.GetSymbolPropertyValue(regex, SharpTSSymbol.Replace), selected) ? 1 : 0);
Repeat("flags", () => ((string)interp.GetProperty(regex, "flags")!).Length);
Repeat("invoke-reused", () => selected.CallWithReceiverV2(
    interp, regex, [text, replacement]).AsString().Length);
Repeat("invoke-fresh", () => selected.CallWithReceiverV2(
    interp, new SharpTSRegExp("foo", "g"), [text, replacement]).AsString().Length);
Repeat("string-reused", () => strMethod.CallWithReceiverV2(
    interp, input, [RuntimeValue.FromObject(regex), replacement]).AsString().Length);
Repeat("string-fresh", () => strMethod.CallWithReceiverV2(
    interp, input, [RuntimeValue.FromObject(new SharpTSRegExp("foo", "g")), replacement])
    .AsString().Length);
foreach (var d in definitions.Keys)
{
    var call = Parse($"{d}(\"{input}\", {n});");
    Benchmark("guest-" + d, () => (int)(double)interp.InterpretRepl(call, map)!);
}
```

</details>
