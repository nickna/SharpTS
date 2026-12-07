# Interpreter string search and slicing allocations

At 10,000 iterations, the interpreter saves 240,000 managed bytes for `indexOf`, 5,040,000 for `includes` and 480,000 for each slicing callback relative to the PR parent. The string changes eliminate boxing of numeric positions at 24 bytes per argument. The conditional block change eliminates an empty scope on each iteration of the `includes` loop. Named calls check the realm's string prototype for overrides or deletions before dispatching the intrinsic. [Issue #3998](https://github.com/nickna/SharpTS/issues/3998)

## Exact driver callbacks

Each cell gives current-thread managed bytes per callback. The harness captured the original callbacks with the driver's declarations, positions, conditional branches and checksum consumption. For every build, all three fresh processes produced identical byte counts and the expected checksums.

| Method | Checksum | August | Before October change | After October change | PR parent | String changes | With conditional block change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| indexOf | 50,000 | 8,881,504 | 8,562,272 | 12,562,272 | 1,361,992 | 1,121,992 | 1,121,992 |
| includes | 5,000 | 10,601,504 | 12,042,272 | 16,042,272 | 6,561,992 | 6,321,992 | 1,521,992 |
| slice | 145,000 | 9,921,504 | 9,602,272 | 13,602,272 | 2,161,992 | 1,681,992 | 1,681,992 |
| substring | 145,000 | 9,921,504 | 9,602,272 | 13,602,272 | 2,161,992 | 1,681,992 | 1,681,992 |

Using the bound method from a CLR loop isolates the intrinsic and result consumption. Both searches fell from 240,000 bytes per 10,000 calls to zero. Both slicing methods fell from 1,040,000 to 560,000 bytes, including the returned UTF-16 strings. Holding the driver position fixed produced the same allocation deltas as alternating it.

Only the `includes` driver has an `if` inside the loop. Its outer block used to allocate a fresh lexical environment on every iteration. The interpreter and resolver now reuse the enclosing scope when a block contains only expressions and conditionals with expression-only arms. The same change saves 480 bytes per iteration when the search is replaced with a comparison that yields the same Boolean. The fixed-position control takes the branch 10,000 times and falls from 6,721,992 to 1,921,992 bytes. The alternating control takes the branch 5,000 times and falls from 6,321,992 to 1,521,992 bytes. Both new CLI fixtures matched Node, including direct eval, per-iteration closure capture and async shadowing across suspension.

The adjacent October revisions locate a historical allocation increase. Resolving primitive methods from the live prototype added 400 bytes per iteration across all four exact callbacks and all fixed-position controls. Reading only the method property added 96 bytes per iteration for every method. The intrinsic-only and bookkeeping controls had identical counts on those revisions. Subsequent changes had already recovered this allocation increase by the PR parent. This boundary measures allocation and does not date the full elapsed-time regression. [October change](https://github.com/nickna/SharpTS/commit/72a9526a161f245ac70e83d9bc9b4e4dd1d1b3d2)

## Reproduction

Use Windows x64 with SDK 10.0.404. Build each revision in Release. The October source inputs differ in two interpreter files. The benchmark driver Git blob is `e573312a1d5f564a894c8e0e0abd2889000652f9`. The parent is `21e77db1b`. The measured DLLs had these SHA-256 digests.

| Build | SHA-256 |
| --- | --- |
| August `572a2e31b` | `58fb7aebdf6275c3423666e365248c9e7b312e9ceb9911d9bf3c04e8b8b806be` |
| Before `c7d2d9e12` | `89ffdf47c89c90f02328d95c231ce447c9edd618f6622c29fc15e7476b2cd720` |
| After `72a9526a1` | `28b14b9defc3428aa57d090798e73581e52c816e304aa96de65885934dff361c` |
| PR parent | `8961ab92659324314a92c5452d4ec2b03e7d79b4e02d6ced77281bcff4aeb19d` |
| String changes | `db13ab06fa8c580c27f16ef12f9b4ccf78e61c0cd575a6926890d8489e283a53` |
| With conditional block change | `3e840fa7528a0a5b407181a62bfb459b3dde7b010d96ae11af82b03339e4bb94` |

The first string allocation build predates the correction to null-valued RegExp symbol reads. The measured workloads pass a primitive string as the search argument. The conditional component includes the RegExp correction and adds only the scope change to production revision `54c66555f`. The CLI distinguishes an own null marker, an own undefined marker and a prototype null marker in the separate correctness fixture. [Issue #4001](https://github.com/nickna/SharpTS/issues/4001)

Compile the program below in a net10.0 Release console project with implicit usings and a DLL reference to the August SharpTS build. Copy each engine's SharpTS.dll alongside the probe executable before launching it. Use the candidate checkout as the working directory so every engine reads the same driver. Set `DOTNET_TieredCompilation=0`. Run three rounds rotating August, the PR parent and the string changes, then three rounds alternating the two October revisions. Run the same program in three fresh processes on the conditional component. Each launch checks four warm-up and four measured invocations of every workload. The byte count excludes parsing, type checking and capturing the callback. Use the full benchmark harness for elapsed-time comparisons.

<details>
<summary>Allocation probe source</summary>

```csharp
using System.Diagnostics;
using System.Reflection;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;

// Keep the loop, closure, declarations, driver order and checksum bookkeeping.
// Substitute the harness alone so a host can repeatedly invoke the exact callback.
var driver = File.ReadAllText("benchmarks/cross-runtime/scripts/string-intrinsics.ts");
driver = driver[(driver.IndexOf('\n') + 1)..];
const string recorder = """
    const kernels: any = {};
    function bench(name: string, n: number, callback: () => number) {
        if (n === 10000) kernels[name] = callback;
    }

    """;
const string swapSearch = "currentPosition = currentPosition === position ? 12 : position;";
const string swapSlice = "currentStart = currentStart === start ? start + 1 : start;";
var fixedPosition = driver.Replace(swapSearch, "").Replace(swapSlice, "");
var bookkeeping = driver
    .Replace("input.indexOf(needle, currentPosition)", "(currentPosition === position ? 11 : -1)")
    .Replace("input.includes(needle, currentPosition)", "currentPosition === position")
    .Replace("input.slice(currentStart, end).length", "(end - currentStart)")
    .Replace("input.substring(currentStart, end).length", "(end - currentStart)");
var lookup = driver
    .Replace("input.indexOf(needle, currentPosition)", "(input.indexOf ? 1 : 0)")
    .Replace("input.includes(needle, currentPosition)", "input.includes")
    .Replace("input.slice(currentStart, end).length", "(input.slice ? 1 : 0)")
    .Replace("input.substring(currentStart, end).length", "(input.substring ? 1 : 0)");
string[] names = ["indexof","includes","slice","substring"];
foreach (var (kind, body, expected) in new (string, string, int[])[]
{
    ("exact", driver, [50000,5000,145000,145000]),
    ("fixed", fixedPosition, [110000,10000,150000,150000]),
    ("bookkeeping", bookkeeping, [50000,5000,145000,145000]),
    ("lookup", lookup, [10000,10000,10000,10000]),
})
{
    var ast = new Parser(new Lexer(recorder + body).ScanTokens()).ParseOrThrow();
    using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
    interpreter.Interpret(ast,new TypeChecker().Check(ast));
    var env = (RuntimeEnvironment)typeof(Interpreter).GetProperty("Environment",BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(interpreter)!;
    if (!env.TryGet("kernels", out var handle)) throw new Exception("no kernels");
    var kernels = (SharpTSObject)handle.ToObject()!;
    for (int index = 0; index < names.Length; index++)
    {
        var name = names[index];
        var callback = (ISharpTSCallable)kernels.GetProperty("string-" + name)!;
        if (callback == null) throw new Exception(name);
        const int calls = 4;
        for (int i = 0; i < calls; i++) if (callback.CallV2(interpreter, []).AsNumber() != expected[index]) throw new Exception(name);
        var clock = Stopwatch.StartNew();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < calls; i++) if (callback.CallV2(interpreter, []).AsNumber() != expected[index]) throw new Exception(name);
        var bytes = (GC.GetAllocatedBytesForCurrentThread() - start) / calls;
        Console.WriteLine($"{kind},{name},{clock.Elapsed.TotalMilliseconds/calls:F6},{bytes},{expected[index]}");
    }
}

// Bypass guest lookup, binding and loop evaluation; the actual intrinsic still
// receives alternating RuntimeValues and the host consumes the result each time.
using var directInterpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
foreach (var (name, methodName, expected) in new[] {
    ("indexof", "indexOf", 50000), ("includes", "includes", 5000),
    ("slice", "slice", 145000), ("substring", "substring", 145000)})
{
    var method = StringBuiltIns.GetPrototypeMethod(methodName)!.Bind("alpha-beta-gamma-delta");
    RuntimeValue needle = RuntimeValue.FromString("gamma");
    RuntimeValue[] arguments = new RuntimeValue[2];
    int Kernel()
    {
        int total = 0;
        for (int i=0; i<10000; i++)
        {
            if (name is "includes" or "indexof")
            {
                arguments[0] = needle;
                arguments[1] = RuntimeValue.FromNumber((i & 1) == 0 ? 2 : 12);
            }
            else
            {
                arguments[0] = RuntimeValue.FromNumber((i & 1) == 0 ? 3 : 4);
                arguments[1] = RuntimeValue.FromNumber(18);
            }
            var result = method.CallV2(directInterpreter, arguments);
            total += name switch { "includes" => result.AsBoolean() ? 1 : 0, "indexof" => (int)result.AsNumber(), _ => result.AsString().Length };
        }
        return total;
    }
    for (int i=0; i<4; i++) if (Kernel() != expected) throw new Exception(name);
    var watch = Stopwatch.StartNew();
    long start = GC.GetAllocatedBytesForCurrentThread();
    for (int i=0; i<4; i++) if (Kernel() != expected) throw new Exception(name);
    long bytes = (GC.GetAllocatedBytesForCurrentThread() - start)/4;
    Console.WriteLine($"intrinsic,{name},{watch.Elapsed.TotalMilliseconds/4:F6},{bytes},{expected}");
}
```

</details>
