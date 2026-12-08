# Interpreter string call allocations for #3998

Calling `indexOf` on 4,096 distinct, equal primitive string receivers allocated 852,072 fewer managed bytes when the interpreter passed the receiver directly to the selected method. The same change saved zero bytes when all calls used the same receiver, which already hit the bound-method cache. The original `string-intrinsics.ts` driver uses one fixed string. The fresh-receiver control isolates a cost that the driver can hide. [Issue #3998](https://github.com/nickna/SharpTS/issues/3998) · [Original allocation study](interpreter-string-intrinsics-3998.md)

## Allocation controls

Each cell is the total allocated by the current thread over 4,096 checked guest calls after 4,096 warmup calls. Fresh CLR strings were constructed outside the measurement and stayed live throughout it. Three fresh processes gave identical results for every cell, both with an ordinary receiver parameter named `input` and with the same parameter renamed to `Math` to shadow a registered namespace.

| Guest expression | Receiver | Main | Shared scope changes | Before review `8460c261b` | Reviewed `662c13b23` |
| --- | --- | ---: | ---: | ---: | ---: |
| `input.length` | Fixed | 3,473,408 | 3,309,568 | 3,309,568 | 3,342,336 |
| `input.length` | Fresh | 3,473,408 | 3,309,568 | 3,309,568 | 3,342,336 |
| `input.indexOf("gamma", 2)` | Fixed | 3,473,408 | 3,309,568 | 3,309,568 | 3,342,336 |
| `input.indexOf("gamma", 2)` | Fresh | 4,325,480 | 4,161,640 | 3,309,568 | 3,342,336 |

The shared scope changes saved 40 bytes per guest function call in all four controls. The string dispatch change removed a further 208.03 bytes per fresh receiver. On an unmodified named method, the synchronous evaluator captures the realm's intrinsic before evaluating arguments and invokes it with the primitive receiver. Calls with zero, one or two positional arguments also avoid renting an argument array.

The reviewed build keeps resource ownership on the lexical environment. Three fresh launches for each parameter name measured exactly 816 bytes per call in all four controls, up from 808 before review. The extra 32,768 bytes per 4,096 calls applied equally to fresh and fixed receivers. All search and length checksums passed.

Named property reads and calls now check whether the receiver identifier names a registered namespace before querying the realm and lexical scope. Registered names still use the existing binding checks. The `input` and `Math` controls both returned 22 for length and 11 for search. They had identical allocation totals, so this comparison gives no separate elapsed-time estimate for the registry lookup.

## Behavior

The new `PrimitiveStringLiveMethodTests` case re-enters `indexOf` on another receiver, deletes the method in the first argument, observes the deletion in the second argument, and installs a replacement. The original call returned 1 and the following call returned 42. Node v22.23.2, main and the combined candidate all printed `1 42 nested:2,undefined`. The same three engines agreed on direct calls with zero through three arguments, spread, a throwing first argument, an optional null receiver, shadowed namespace names and an own override on a boxed string. [Regression tests](../../tests/SharpTS.Tests/SharedTests/PrimitiveStringLiveMethodTests.cs)

```powershell
dotnet test tests/SharpTS.Tests/SharpTS.Tests.csproj -c Release --filter FullyQualifiedName~PrimitiveStringLiveMethodTests
```

A separate pair of Release builds brackets the [October change to live static lookup](https://github.com/nickna/SharpTS/commit/5fd843359). Across three fresh processes, the allocation counts of all 20 previously documented string controls were identical at `462b14295` and `5fd843359`. These included the exact callbacks, fixed positions, bookkeeping without search, lookup without invocation, and direct intrinsic calls. For example, the `includes` callback allocated 12,042,272 bytes on both builds. This comparison rules out an allocation increase at that boundary for these controls. The earlier [string allocation study](interpreter-string-intrinsics-3998.md) measured a different increase of 400 bytes per iteration when primitive methods began resolving through the live prototype.

## Reproduction

Use Windows x64, .NET SDK 10.0.404 and runtime 10.0.15. Build each version in Release. Main `bad1c2a91` has the same production sources as `b5bac4f50`. The shared control applies the changes to `Interpreter.Statements.cs`, `Interpreter.UsingAsync.cs`, `AST.cs` and `RuntimeEnvironment.cs` to main. The pre-review array join build reproduced every allocation count from the first integrated build and the preceding CLI at `17cb39ace`. Both pre-review and reviewed columns use three fresh launches per parameter name. The dispatch source Git blobs are `6e15030fb35bd06b0c5778c2bf55355f0e87d42d` for `Interpreter.Calls.cs`, `a42ff3ec80519e64511304cce99d8e09d80e9492` for `Interpreter.Properties.cs` and `daa521b0ff02bcec82afcc517277a53a8b240310` for `BuiltInMethod.cs`.

| Measured Release CLI | SharpTS.dll SHA-256 |
| --- | --- |
| Main | `af20fd0c1246788c2a3a5460b431b3b11f785db56a6b2df009119d739a760b15` |
| Shared scope changes | `ee2dd135e543cca67d4f530d27b179c01a8f6b4e20a49fe73270bbdead2ca9f6` |
| First integrated build | `567063366dca1e03d22c197dd6e7e98b200d9cccfd4caa809d79f6a4487fb26b` |
| Before the array join changes | `d2aceb5a2e6853ae9baeb35842878f6f0792044b82e80275358fbdeb78d7527d` |
| Before review `8460c261b` | `66932c40800ef23dee4532301c8ef21032a9781b36426faf21cda26447935360` |
| Reviewed build `662c13b23` | `cfba24f72e1fcdd19a3a58dcf7b8557f4809ac080e87a8478ce351174954437d` |

Create a net10.0 console project named `DispatchProbe` with implicit usings enabled. Use the source below as `Program.cs` and add this DLL reference to the project. Set the `EngineDir` environment variable to the absolute directory containing a freshly built Release `SharpTS.dll` and its dependencies. Build into a fresh output directory for each engine.

```xml
<ItemGroup>
  <Reference Include="SharpTS" HintPath="$(EngineDir)/SharpTS.dll" />
</ItemGroup>
```

```powershell
dotnet build DispatchProbe.csproj -c Release -o out
$env:DOTNET_TieredCompilation = '0'
1..3 | ForEach-Object { dotnet out/DispatchProbe.dll }
1..3 | ForEach-Object { dotnet out/DispatchProbe.dll --registered }
```

<details>
<summary>Allocation probe source</summary>

```csharp
using System.Reflection;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;

const string source = """
    function search(input: string): number { return input.indexOf("gamma", 2); }
    function control(input: string): number { return input.length; }
    """;
// A parameter named Math shadows the registered namespace. Both programs
// intentionally have the same method, receiver, arguments and loop.
string input = args.Contains("--registered") ? source.Replace("input", "Math") : source;
var ast = new Parser(new Lexer(input).ScanTokens()).ParseOrThrow();
using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
interpreter.Interpret(ast, new TypeChecker().Check(ast));
var env = (RuntimeEnvironment)typeof(Interpreter).GetProperty("Environment",
    BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(interpreter)!;

const string text = "alpha-beta-gamma-delta";
const int n = 4096;
foreach (string name in new[] { "control", "search" })
{
    if (!env.TryGet(name, out var handle)) throw new Exception(name);
    var fn = (ISharpTSCallable)handle.ToObject()!;
    foreach (bool fresh in new[] { false, true })
    {
        // Materialize both sets of CLR strings outside the sample. Retain the warm-up
        // and measured sets across the call so all receiver identities remain live.
        string[] receivers = Enumerable.Range(0, n * 2)
            .Select(_ => fresh ? new string(text.AsSpan()) : text).ToArray();
        RuntimeValue[] arguments = new RuntimeValue[1];
        void Run(int start)
        {
            int expected = name == "control" ? text.Length : 11;
            for (int i = start; i < start + n; i++)
            {
                arguments[0] = RuntimeValue.FromString(receivers[i]);
                if (fn.CallV2(interpreter, arguments).AsNumber() != expected)
                    throw new Exception($"Wrong result in {name} at {i}");
            }
        }
        Run(0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Run(n);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"{name},{(fresh ? "fresh" : "fixed")},{bytes},{(double)bytes / n:F2}");
        GC.KeepAlive(receivers);
    }
}
```

</details>
