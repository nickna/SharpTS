using System.Text.RegularExpressions;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;
using SharpTS.TypeSystem;

// Use the stock declarations without the timing harness or module setup.
static string Declaration(string file, string name)
{
    string source = File.ReadAllText($"benchmarks/cross-runtime/scripts/{file}.ts");
    var match = Regex.Match(source, $@"(?:class|function) {name}\b.*?\n\}}", RegexOptions.Singleline);
    if (!match.Success) throw new InvalidOperationException($"Missing declaration {name} in {file}");
    return match.Value + "\n";
}

var guest = Declaration("lib/algorithms", "BenchmarkCounter")
    + Declaration("lib/algorithms", "classConstruction")
    + Declaration("lib/algorithms", "classFieldReuse")
    + Declaration("lib/algorithms", "classMethodReuse")
    + Declaration("array-destructure", "destructureArray")
    + Declaration("regex-validator", "regexValidatorLoop")
    + """
        function retained(n: number) {
            const saved: BenchmarkCounter[] = [];
            for (let i = 0; i < n; i++) saved.push(new BenchmarkCounter(i));
            let sum = 0;
            for (let i = 0; i < n; i++) sum += saved[i].value;
            return sum;
        }
        function direct(n: number) {
            const pair: number[] = [1, 2];
            let sum = 0;
            for (let i = 0; i < n; i++) { sum = sum + pair[0] + pair[1]; }
            return sum;
        }
        function single(n: number) {
            const pair: number[] = [1, 2];
            let sum = 0;
            for (let i = 0; i < n; i++) { const a = pair[0]; sum = sum + a + pair[1]; }
            return sum;
        }
        function cached(input: string, n: number) {
            const r = /^[a-z]+$/;
            let sum = 0;
            for (let i = 0; i < n; i++) if (r.test(input)) sum++;
            return sum;
        }
        function bump(n: number) { n = n + 1; return n; }
        function zero() { return 2; }
        """;
var statements = new Parser(new Lexer(guest).ScanTokens()).ParseOrThrow();
using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
var types = new TypeChecker().Check(statements);
new VariableResolver(interpreter).Resolve(statements);
interpreter.Interpret(statements, types);
if (interpreter.LastUncaughtError is { } error) throw error;

Console.WriteLine("case,iterations,checksum,medianBytes,minBytes,maxBytes");
static void Measure(string name, int n, double expected, Func<double> run)
{
    long[] bytes = new long[5];
    for (int i = -4; i < bytes.Length; i++)
    {
        long start = GC.GetAllocatedBytesForCurrentThread();
        double result = run();
        long delta = GC.GetAllocatedBytesForCurrentThread() - start;
        if (result != expected)
            throw new InvalidOperationException($"{name}({n}) expected {expected}, received {result}");
        if (i >= 0) bytes[i] = delta;
    }
    Array.Sort(bytes);
    Console.WriteLine(FormattableString.Invariant($"{name},{n},{expected},{bytes[2]},{bytes[0]},{bytes[4]}"));
}

// Isolate storage and binding from guest constructor dispatch. Keep the
// results alive and prepare the boxed value and arguments before sampling.
const int count = 10_000;
var klass = (SharpTSClass)interpreter.Eval("BenchmarkCounter")!;
var kept = new SharpTSInstance[count];
object one = 1d;
for (int fields = 0; fields <= 2; fields++)
{
    Measure($"fields-{fields}", count, count, () =>
    {
        for (int i = 0; i < count; i++)
        {
            var instance = kept[i] = new SharpTSInstance(klass);
            instance.SetInterpreter(interpreter);
            if (fields > 0) instance.SetRawField("a", one);
            if (fields > 1) instance.SetRawField("b", one);
        }
        return kept.Length;
    });
}

var receiver = kept[0];
var bump = (SharpTSFunction)interpreter.Eval("bump")!;
var views = new SharpTSFunction[count];
Measure("bind", count, count, () =>
{
    for (int i = 0; i < count; i++) views[i] = bump.Bind(receiver);
    return views.Length;
});
foreach (var name in new[] { "zero", "bump" })
{
    var function = (SharpTSFunction)interpreter.Eval(name)!;
    RuntimeValue[] arguments = name == "bump" ? [RuntimeValue.One] : [];
    var bound = function.Bind(receiver);
    foreach (var mode in new[] { "plain", "bound", "bind-call" })
    {
        var callable = mode == "bound" ? bound : function;
        bool bind = mode == "bind-call";
        Measure($"{name}-{mode}", count, 2 * count, () =>
        {
            double sum = 0;
            for (int i = 0; i < count; i++)
                sum += (bind ? function.Bind(receiver) : callable).CallV2(interpreter, arguments).AsNumber();
            return sum;
        });
    }
}

foreach (int n in new[] { 10_000, 100_000 })
{
    void Run(string name, double expected, string? input = null)
    {
        var callable = (ISharpTSCallable)interpreter.Eval(name)!;
        RuntimeValue[] arguments = input is null
            ? [RuntimeValue.FromNumber(n)]
            : [RuntimeValue.FromString(input), RuntimeValue.FromNumber(n)];
        string suffix = input is null ? "" : expected > 0 ? "-hit" : "-miss";
        Measure(name + suffix, n, expected, () => callable.CallV2(interpreter, arguments).AsNumber());
    }

    Run("classConstruction", n * (n - 1d) / 2);
    Run("retained", n * (n - 1d) / 2);
    Run("classFieldReuse", n * (n + 1d) / 2);
    Run("classMethodReuse", n * (n + 1d) / 2);
    Run("destructureArray", 3 * n);
    Run("direct", 3 * n);
    Run("single", 3 * n);
    foreach (var name in new[] { "regexValidatorLoop", "cached" })
    {
        Run(name, n, "abcdefghij");
        Run(name, 0, "abcdefghij!");
    }
}
