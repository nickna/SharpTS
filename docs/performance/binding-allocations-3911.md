# Interpreter allocations by change

The columns follow the implementation order. For each engine, an already-built host parsed the same guest source, warmed the function and verified its return value on every invocation. Numbers are median current-thread managed bytes per complete function call across three fresh processes with tiered compilation disabled. The [v3 interpreter cohort](binding-cohort-3911.md) gives elapsed-time comparisons with default tiering.

| Guest function | Result | Parent | Numeric indices | Declarations | Lexical slots | Integrated |
|---|---:|---:|---:|---:|---:|---:|
| Brainfuck on a prebuilt program, 50 snippets | 250 | 88,147,936 | 86,140,816 | 82,031,592 | 70,115,608 | 70,115,608 |
| 10,000 typed-array read/write pairs | 1273080 | 12,722,672 | 12,242,672 | 11,602,544 | 9,762,352 | 9,762,352 |
| 10,000 ordinary-array read/write pairs | 1273080 | 11,282,672 | 11,282,672 | 10,642,544 | 8,802,352 | 8,802,352 |
| 1,000 array destructurings | 3000 | 1,211,272 | 1,211,272 | 1,043,104 | 858,912 | 858,912 |
| Two direct array reads per iteration | 3000 | 115,272 | 115,272 | 115,104 | 114,912 | 114,912 |
| Two local declarations per iteration | 3000 | 1,171,272 | 1,171,272 | 1,043,104 | 858,912 | 858,912 |
| Array alias and two local declarations | 3000 | 1,211,272 | 1,211,272 | 1,043,104 | 858,912 | 858,912 |
| Plain arithmetic loop | 3000 | 114,312 | 114,312 | 114,184 | 113,992 | 113,992 |
| Array includes, 1,000 | 255 | 842,600 | 842,600 | 842,288 | 841,096 | 841,096 |
| Date get/set, 100 | 4950 | 15,547 | 15,547 | 15,379 | 15,295 | 15,295 |
| Bounded arithmetic, 1,000 | 40748 | 114,312 | 114,312 | 114,184 | 113,992 | 113,992 |
| Queue drain, 1,000 | 499500 | 1,395,544 | 1,395,544 | 1,395,376 | 1,395,184 | 1,395,184 |

The numeric-index change saves 48 bytes per typed read/write pair. An ordinary array running the same code shows no change at that step. Removing the declaration conversion and storing the initialization marker directly in the binding reduce allocation in both paths. A lexical declaration inside a repeated block still creates a distinct scope. Initializing one binding leaves other declarations in their temporal dead zones. The integrated Brainfuck kernel saves about 18.0 MB per call against the parent.

| Source revision | Release SharpTS.dll SHA-256 |
|---|---|
| `95f46221b` | `b8a91e8add7d982249ea500532a176eeb29bb80464da8d5001d7a7b8491553ee` |
| `e0530fa3c` | `971bd059f8a58774415442da0ed65f3d1d9937273ea3a239235573e3a9e56587` |
| `8aec9c3c2` | `bbc9cf0caa57cf6f228c6d2a9bce7f83f4ffbfe8c35f69ed5d43d8743a40924a` |
| `27a4d3abb` | `84472d1d3529b67fadf14b68d1466b719fcfd4d362a44afebe381ebade532008` |
| `2eb089ed8` | `e4270b3c89406c08726c3bfff5b3e53ab24bfcf0b1328fde8bd2007b8cfad18e` |

The PR parent at `407eb1f41` contains the same production code as its measured `95f46221b` binary. The [array binding probe](runtime-array-interpreter-3911.md#exact-inputs-and-reproduction) uses 16 warm-up and 16 measured calls at 1,000 iterations. The [Date, includes and arithmetic probes](runtime-scope-3911.md#reproduction) supply the original sources and invocation counts. The [typed-array comparison](https://github.com/nickna/SharpTS/issues/3984) identifies the historical numeric-key change. For the tape probe, use SDK 10.0.404 and the same project/reference procedure described for the other probes. It executes six warm-up and six measured calls on buffers and a jump table built once.

<details>
<summary>Tape probe source</summary>

```csharp
using System.Diagnostics;
using System.Reflection;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;

var driver = File.ReadAllText("benchmarks/cross-runtime/scripts/brainfuck.ts");
int first = driver.IndexOf("const SNIPPET:", StringComparison.Ordinal);
int last = driver.IndexOf("const params:", StringComparison.Ordinal);
var source = driver[first..last] + """
    function numericIndex(buffer: any, n: number): number {
        let checksum = 0;
        for (let i = 0; i < n; i++) {
            const index = i & 255;
            buffer[index] = i & 255;
            checksum = checksum + buffer[index];
        }
        return checksum;
    }
    function typedBuffer(): Uint8Array { return new Uint8Array(256); }
    function plainBuffer(): number[] {
        const buffer: number[] = [];
        for (let i = 0; i < 256; i++) buffer.push(0);
        return buffer;
    }
    """;
var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
interpreter.Interpret(statements, new TypeChecker().Check(statements));
var property = typeof(Interpreter).GetProperty("Environment", BindingFlags.Instance | BindingFlags.NonPublic)!;
var environment = (RuntimeEnvironment)property.GetValue(interpreter)!;
ISharpTSCallable Fn(string name)
{
    environment.TryGet(name, out var value);
    return (ISharpTSCallable)value.ToObject()!;
}
var program = Fn("buildProgram").CallV2(interpreter, [RuntimeValue.FromNumber(50)]);
var jumps = Fn("buildJumps").CallV2(interpreter, [program]);
var typed = Fn("typedBuffer").CallV2(interpreter, []);
var plain = Fn("plainBuffer").CallV2(interpreter, []);
var count = RuntimeValue.FromNumber(10_000);
Measure("runBF", Fn("runBF"), [program, jumps], 250);
Measure("typed", Fn("numericIndex"), [typed, count], 1_273_080);
Measure("ordinary", Fn("numericIndex"), [plain, count], 1_273_080);

void Measure(string label, ISharpTSCallable fn, RuntimeValue[] args, int expected)
{
    const int iterations = 6;
    void Invoke()
    {
        double result = fn.CallV2(interpreter, args).AsNumber();
        if (result != expected) throw new InvalidOperationException($"{label}: {result} != {expected}");
    }
    for (int i = 0; i < iterations; i++) Invoke();
    var clock = Stopwatch.StartNew();
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < iterations; i++) Invoke();
    long delta = GC.GetAllocatedBytesForCurrentThread() - before;
    clock.Stop();
    Console.WriteLine($"{label} {clock.Elapsed.TotalMilliseconds / iterations:F6} {(double)delta / iterations:F1} {expected}");
}
```

</details>
