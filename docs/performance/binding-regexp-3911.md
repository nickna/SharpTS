# Interpreted RegExp validator

The unchanged driver creates a fresh `/^[a-z]+$/` on every iteration and calls its Boolean `test` method with `"abcdefghij"`. On the parent, constructing the wrapper eagerly installs the own `lastIndex` descriptor. A successful intrinsic test builds the full exec result array, its capture properties and associated host Match, then consumes only whether the result was null. The August source also performs both operations.

In the candidate a fresh wrapper represents its initial writable, non-enumerable, non-configurable `lastIndex` directly. Mutations and descriptor queries create the instance's normal property store. A non-global, non-sticky intrinsic test reads and coerces `lastIndex` before asking the native matcher for a Boolean. An own or replacement exec, observable getter, or stateful regex keeps the protocol path. The method lookup observes the current prototype. Regression tests cover the receiver of own getters, getterless shadowing, generic test receivers and custom exec results. [#3987](https://github.com/nickna/SharpTS/issues/3987) · [#3988](https://github.com/nickna/SharpTS/issues/3988) · [#3989](https://github.com/nickna/SharpTS/issues/3989)

Each cell gives median milliseconds / current-thread managed bytes per full function call. Exact results were checked on every warm and measured invocation in all nine processes. All three byte measurements for each engine and row agreed.

| Guest operation | August | Parent | Candidate |
| --- | ---: | ---: | ---: |
| Exact driver, 100 successful tests | 0.5121 / 353,706 | 0.4800 / 367,671 | 0.2666 / 103,005 |
| Exact driver, 10,000 successful tests | 63.3014 / 34,817,616 | 56.5351 / 36,110,280 | 23.3177 / 9,959,648 |
| Exact driver, 1,000 misses | 4.4675 / 2,346,826 | 6.3689 / 2,552,151 | 2.7888 / 874,672 |
| Hoisted regex, 1,000 successful tests | 2.6745 / 1,721,840 | 3.5275 / 1,346,672 | 1.5758 / 138,672 |
| Hoisted regex, 1,000 misses | 1.7690 / 873,840 | 2.4597 / 386,672 | 1.5996 / 106,672 |
| Fresh literal only, 1,000 constructions | 1.3300 / 1,913,840 | 1.7213 / 1,962,672 | 1.6179 / 1,186,672 |
| Hoisted regex, 1,000 successful exec calls | 3.2418 / 2,041,840 | 3.1278 / 1,666,672 | 2.6351 / 1,426,672 |

The parent-to-candidate reduction was 2,615 bytes per successful validation at 10,000 iterations. The literal-only control saved 776 bytes per construction and the hoisted successful test saved 1,208 bytes per test. The controls have different interpreted loop bodies, so their deltas are independent measurements. Times varied across launches. In round order the exact 10,000 case recorded 42.86, 63.30 and 115.73 ms in August, 52.50, 56.54 and 247.98 ms on the parent, and 22.74, 23.32 and 33.80 ms on the candidate. The full v3 harness provides the release timing comparison.

The integrated Release build used 9,879,328 bytes per 10,000 successful validations. All three processes returned 10,000. The isolated RegExp patch accounts for most of the allocation reduction from 36,110,280 bytes on the parent. The [historical cohort](binding-cohort-3911.md) includes the integrated family timings.

## Component reproduction

The 46 focused xUnit cases passed. The interpreted Test262 comparison used corpus `d5e73fc8d2c663554fb72e2380a8c2bc1a318a33`, the repository feature skip list and the same Release Test262Runner on both engines. Every direct child `.js` in `built-ins/RegExp/prototype/test` and `exec` ran with a 20-second case timeout. All 124 outcomes and messages matched the parent. All 45 test cases passed. For exec the count was 72 passes, four failures and three skips. The four existing failures have minimized reproductions for stale quantified captures and Unicode surrogate handling. [#3993](https://github.com/nickna/SharpTS/issues/3993) · [#3994](https://github.com/nickna/SharpTS/issues/3994)

Use a .NET 10 Release build of SharpTS at `572a2e31b`, at the parent `407eb1f41`, and with the isolated RegExp patch. To reproduce the component on the public PR, cherry-pick `d6afcab17` onto `407eb1f41`. The August binary SHA-256 was `58fb7aebdf6275c3423666e365248c9e7b312e9ceb9911d9bf3c04e8b8b806be`. The measured parent used the same production sources as the documentation-only parent revision and hashed to `b8a91e8add7d982249ea500532a176eeb29bb80464da8d5001d7a7b8491553ee`. The isolated candidate hashed to `0b63c9474fd60f936ec47a4fb5050b2c5a8d216de13cfa558baa0f6a08e10124`. The host used Windows x64 and SDK 10.0.404.

Compile the console program below for net10.0 against the August Release SharpTS.dll with implicit usings enabled. For each launch copy the engine under test over the host's adjacent SharpTS.dll, set `DOTNET_TieredCompilation=0`, and invoke `dotnet <host>.dll` from a checkout containing the unchanged driver. Use three rotating process orders, August/parent/candidate, parent/candidate/August, candidate/August/parent. Each process parses and checks the declarations once and calls the guest function through its cached runtime handle. Every printed row is a complete guest call. Take the median of the three per-engine rows.

```csharp
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;

var driver = File.ReadAllText("benchmarks/cross-runtime/scripts/regex-validator.ts");
var exact = Regex.Match(driver, @"function regexValidatorLoop\(.*?\n\}", RegexOptions.Singleline).Value;
if (exact.Length == 0) throw new Exception("missing driver");
var statements = new Parser(new Lexer(exact + "\n" + """
    const cached = /^[a-z]+$/;
    function hoisted(s:string,n:number):number { let ok=0;for(let i=0;i<n;i++) if(cached.test(s)) ok++;return ok; }
    function literal(s:string,n:number):number { let ok=0;for(let i=0;i<n;i++) {const r=/^[a-z]+$/;if(r) ok++;}return ok; }
    function exec(s:string,n:number):number { let ok=0;for(let i=0;i<n;i++) if(cached.exec(s)!==null) ok++;return ok; }
    """).ScanTokens()).ParseOrThrow();
using var interpreter = new Interpreter(TextWriter.Null,TextWriter.Null);
interpreter.Interpret(statements,new TypeChecker().Check(statements));
var env = (RuntimeEnvironment)typeof(Interpreter)
    .GetProperty("Environment", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(interpreter)!;
foreach (var (id, function, valid, n) in new[] {
    ("exact100", "regexValidatorLoop", true, 100), ("exact10000", "regexValidatorLoop", true, 10000),
    ("exactMiss", "regexValidatorLoop", false, 1000), ("hoisted", "hoisted", true, 1000),
    ("hoistedMiss", "hoisted", false, 1000), ("literal", "literal", true, 1000), ("exec", "exec", true, 1000)
})
{
    if (!env.TryGet(function,out var value)) throw new Exception(function);
    var callable = (ISharpTSCallable)value.ToObject()!;
    RuntimeValue[] arguments = [RuntimeValue.FromString(valid ? "abcdefghij" : "abcdefghij!"), RuntimeValue.FromNumber(n)];
    int checksum = valid ? n : 0;
    int runs = n == 10000 ? 3 : 8;
    for (int i = 0; i < runs; i++)
        if (callable.CallV2(interpreter, arguments).AsNumber() != checksum) throw new Exception(id);
    var watch = Stopwatch.StartNew();
    long start = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < runs; i++)
        if (callable.CallV2(interpreter, arguments).AsNumber() != checksum) throw new Exception(id);
    long bytes = (GC.GetAllocatedBytesForCurrentThread() - start) / runs;
    Console.WriteLine($"{id} {watch.Elapsed.TotalMilliseconds/runs:F6} {bytes} {checksum}");
}

```
