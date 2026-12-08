using System.Reflection;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;

// Run from the repository root. Keep the guest benchmark function bodies identical.
string driver = File.ReadAllText("benchmarks/cross-runtime/scripts/object-keys.ts");
int start = driver.IndexOf("function exactRecordKeys", StringComparison.Ordinal);
int end = driver.IndexOf("const sizes:", start, StringComparison.Ordinal);
string source = driver[start..end] + """
    function retainedLength(n: number): number {
        const array = ["x", "y"];
        let count = 0;
        for (let i = 0; i < n; i++) { const keys = array; count = count + keys.length; }
        return count;
    }
    function reflectKeys(n: number): number {
        const record = { x: 1, y: 2 };
        let count = 0;
        for (let i = 0; i < n; i++) { const keys = Reflect.ownKeys(record); count = count + keys.length; }
        return count;
    }
    function makeProxy() {
        return new Proxy({x: 1, y: 2}, {ownKeys(target) { return Reflect.ownKeys(target); }});
    }
    """;

var declarations = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
interpreter.Interpret(declarations, new TypeChecker().Check(declarations));
var environment = (RuntimeEnvironment)typeof(Interpreter)
    .GetProperty("Environment", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(interpreter)!;

const int iterations = 10_000;
var iterationArgument = new[] { RuntimeValue.FromNumber(iterations) };
Console.WriteLine("workload,bytesPerInvocation,checksum");
foreach (var (name, factor) in new[] {
    ("exactRecordKeys", 4), ("numericRecordKeys", 1), ("mutatedRecordKeys", 3),
    ("accessorRecordKeys", 2), ("proxyRecordKeys", 3), ("retainedLength", 2), ("reflectKeys", 2)
})
{
    var function = GuestFunction(name);
    Measure(name, 3, () => function.CallV2(interpreter, iterationArgument).AsNumber(), iterations * factor);
}

var record = new SharpTSObject(new() { ["x"] = 1, ["y"] = 2 });
var proxy = GuestFunction("makeProxy").CallV2(interpreter, []);
var keys = (ISharpTSCallable)ObjectBuiltIns.GetStaticMethod("keys")!;
var ownKeys = ReflectBuiltIns.GetStaticMethod("ownKeys")!;
MeasureDirect("direct-keys-record", keys, RuntimeValue.FromObject(record));
MeasureDirect("direct-reflect-record", ownKeys, RuntimeValue.FromObject(record));
MeasureDirect("direct-keys-proxy", keys, proxy);
Measure("fresh-array", 500, () =>
{
    var array = new SharpTSArray();
    array.Add("x");
    array.Add("y");
    return array.Length;
}, 2);

ISharpTSCallable GuestFunction(string name)
{
    environment.TryGet(name, out var value);
    return (ISharpTSCallable)value.ToObject()!;
}

void MeasureDirect(string name, ISharpTSCallable method, RuntimeValue target)
{
    var argument = new[] { target };
    Measure(name, 500, () => method.CallV2(interpreter, argument).AsObject<SharpTSArray>().Length, 2);
}

static void Measure(string name, int samples, Func<double> invoke, int checksum)
{
    void Sample()
    {
        if (invoke() != checksum) throw new InvalidOperationException($"Unexpected checksum in {name}.");
    }
    for (int i = 0; i < samples; i++) Sample();
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < samples; i++) Sample();
    long bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / samples;
    Console.WriteLine($"{name},{bytes},{checksum}");
}
