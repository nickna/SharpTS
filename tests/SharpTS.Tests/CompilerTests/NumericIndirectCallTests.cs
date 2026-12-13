using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public class NumericIndirectCallTests
{
    private const string RawResultSource = """
        function add4(...v: number[]): number { return v[0] + v[1] + v[2] + v[3]; }
        function updated(...v: number[]): number {
            v[0] = v[0] + 1;
            return v[0] + v[1] + v[2] + v[3];
        }
        function collect(n: number, first: (...v: number[]) => number, second: (...v: number[]) => number): number {
            let sum: number = 0.5;
            for (let i: number = 0; i < n; i++) {
                const operation = i % 2 === 0 ? first : second;
                sum = sum + operation(i, 1, 2, 3);
            }
            return sum;
        }
        let trace: string = "";
        function raw(...v: number[]): number {
            trace += "c";
            const value: any = { valueOf() { trace += "p"; return "x"; } };
            return value;
        }
        const first: any = "s";
        console.log(add4(first, 1, 2, 3), add4(1, 2));
        console.log(collect(3, add4, add4), collect(3, add4, raw), trace);
        console.log(updated(first, 1, 2, 3), updated(1, 2), collect(3, updated, raw), trace);
        """;

    [Theory, ModeData]
    public void PublicRestAndIndirectAdditionPreserveRawJavaScriptValues(ExecutionMode mode)
    {
        Assert.Equal("s123 NaN\n21.5 6.5x8 cp\ns1123 NaN 7.5x9 cpcp\n", TestHarness.Run(RawResultSource, mode));
    }

    [Theory, ModeData]
    public void ReductionReadsBodyVarBindingsWhenParametersHaveDefaults(ExecutionMode mode)
    {
        const string source = """
            function add(...v: number[]): number { return v[0] + v[1] + v[2] + v[3]; }
            function extra(...v: number[]): number { return v[0] + v[1] + v[2] + v[3] + 100; }
            function bound(n: number, op: (...v: number[]) => number, unused = 0): any {
                var n: number = 1;
                let sum: any = 0;
                for (let i = 0; i < n; i++) sum = sum + op(i, 1, 2, 3);
                return sum;
            }
            function callback(n: number, op: (...v: number[]) => number, unused = 0): any {
                var op: (...v: number[]) => number = extra;
                let sum: any = 0;
                for (let i = 0; i < n; i++) sum = sum + op(i, 1, 2, 3);
                return sum;
            }
            function alternate(n: number, first: (...v: number[]) => number, second: (...v: number[]) => number, unused = 0): any {
                var second: (...v: number[]) => number = extra;
                let sum: any = 0;
                for (let i = 0; i < n; i++) {
                    const op = i % 2 === 0 ? first : second;
                    sum = sum + op(i, 1, 2, 3);
                }
                return sum;
            }
            console.log(bound(2, add, 0), callback(1, add, 0), alternate(2, add, add, 0));
            """;
        Assert.Equal("6 106 113\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void BoxedPublicRestResultExposesOnlyItsProvenFourNumberEntry()
    {
        Assert.Empty(TestHarness.CompileAndVerifyOnly(RawResultSource));
        var assembly = Compile(RawResultSource);
        var add4 = FindFunction(assembly, "add4");
        Assert.Equal(typeof(object), add4.ReturnType);
        Assert.Contains(add4.CustomAttributes, attribute => attribute.AttributeType.Name == "$NumericRest4");
        var updated = FindFunction(assembly, "updated");
        Assert.Equal(typeof(object), updated.ReturnType);
        Assert.Contains(updated.CustomAttributes, attribute => attribute.AttributeType.Name == "$NumericRest4");
        var companion = assembly.GetType("$Program")!.GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(m => m.Name.Contains("updated$rest$arity4", StringComparison.Ordinal));
        Assert.Equal(typeof(double), companion.ReturnType);
        Assert.Contains(ReadInstructions(companion), i => i.OpCode == OpCodes.Starg || i.OpCode == OpCodes.Starg_S);
        Assert.DoesNotContain(ReadInstructions(companion), i => i.OpCode == OpCodes.Box ||
            i.Operand is MethodBase { Name: "SetIndex" or "GetIndex" or "Add" });
        Assert.DoesNotContain(FindFunction(assembly, "raw").CustomAttributes,
            attribute => attribute.AttributeType.Name == "$NumericRest4");
        var consumer = ReadInstructions(FindFunction(assembly, "collect")).ToArray();
        Assert.Contains(consumer, i => i.Operand is MethodBase { Name: "Invoke" } method
            && method.DeclaringType == typeof(Func<double, double, double, double, double>));
        Assert.Contains(consumer, i => i.Operand is MethodBase { Name: "InvokeMethodValue" });
    }

    [Theory]
    [InlineData("add4", 0)]
    [InlineData("updated", 1)]
    public void BoxedReductionWithTwoCapableParametersAllocatesOnlyAtItsBoundary(string second, int extra)
    {
        var assembly = Compile(RawResultSource);
        var function = assembly.GetType("$TSFunction")!.GetMethod("GetOrCreate")!;
        object target = function.Invoke(null, [FindFunction(assembly, "add4"), "add4", 0])!;
        object other = function.Invoke(null, [FindFunction(assembly, second), second, 0])!;
        var run = FindFunction(assembly, "collect").CreateDelegate<Func<double, object, object, object>>();
        Assert.Equal(13.5 + extra, run(1.5, target, other));
        Assert.Equal(0.5, run(double.NaN, target, other));
        Assert.Equal(0.5, run(0, new object(), new object()));
        for (int i = 0; i < 3; i++)
        {
            run(100, target, other);
            run(10000, target, other);
        }
        long shortRun = long.MaxValue, longRun = long.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            shortRun = Math.Min(shortRun, Measure(100, 5550.5 + 50 * extra));
            longRun = Math.Min(longRun, Measure(10000, 50055000.5 + 5000 * extra));
        }
        // Allow fixed runtime bookkeeping. Even one boxed Number per iteration
        // would add 237,600 B between these two inputs on x64.
        Assert.InRange(longRun, 0L, shortRun + 512L);

        long Measure(int n, double expected)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            object actual = run(n, target, other);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(expected, actual);
            return allocated;
        }
    }

    [Fact]
    public void ObservedParameterDirectCallStillChecksTheActualTarget()
    {
        const string source = """
            function add(...v: number[]): number { return v[0] + v[1] + v[2] + v[3]; }
            function extra(...v: number[]): number { return v[0] + v[1] + v[2] + v[3] + 1; }
            function raw(...v: number[]): number { const value: any = "x"; return value; }
            function sum(n: number, op: (...v: number[]) => number): any {
                let total: any = 0.5;
                for (let i = 0; i < n; i++) total = total + op(i, 1, 2, 3);
                return total;
            }
            function call(n: number): any { return sum(n, add); }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var sum = FindFunction(assembly, "sum");
        var calls = ReadInstructions(sum).Select(i => i.Operand).OfType<MethodBase>().ToArray();
        Assert.Contains(calls, m => m.Name.Contains("add$rest$arity4", StringComparison.Ordinal));
        Assert.Contains(calls, m => m.DeclaringType == typeof(Func<double, double, double, double, double>));
        Assert.Contains(calls, m => m.Name == "InvokeMethodValue");
        var factory = assembly.GetType("$TSFunction")!.GetMethod("GetOrCreate")!;
        object Wrap(string name) => factory.Invoke(null, [FindFunction(assembly, name), name, 0])!;
        var run = sum.CreateDelegate<Func<double, object, object>>();
        object add = Wrap("add");
        Assert.Equal(21.5, run(3, add));
        Assert.Equal(24.5, run(3, Wrap("extra")));
        Assert.Equal("0.5xxx", run(3, Wrap("raw")));
        Assert.Equal(0.5, run(0, new object()));
        for (int i = 0; i < 10; i++) run(1000, add);
        long before = GC.GetAllocatedBytesForCurrentThread();
        object result = run(10000, add);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(50055000.5, result);
        Assert.InRange(allocated, 0L, 512L);
    }

    [Theory, ModeData]
    public void RestUpdatesPreserveSequentialReadsCalleeCaptureAndEscapingAliases(ExecutionMode mode)
    {
        const string source = """
            function update(...v: number[]): number {
                v[0] = v[0] + 1;
                v[2] = v[2] + v[0];
                return v[2] + v[3];
            }
            const saved: number[][] = [];
            function keepAlias(...v: number[]): number {
                v[0] = v[0] + 1;
                saved.push(v);
                return v[0];
            }
            function grow(...v: number[]): number { v[4] = v[0]; return v[4]; }
            function call(fn: (...v: number[]) => number, value: any): any { return fn(value, 2, 3, 4); }
            let fn: (...v: number[]) => number = update;
            let trace = "";
            function arg(n: number): number { trace += n; fn = keepAlias; return n; }
            function run(): number { return fn(arg(1), arg(2), arg(3), arg(4)); }
            console.log(run(), trace, call(update, "s"), call(grow, 5));
            console.log(run(), run(), saved.length, saved[0] === saved[1]);
            saved[0][0] = 10;
            console.log(saved[1][0], trace);
            """;
        Assert.Equal("9 1234 3s14 5\n2 2 2 false\n2 123412341234\n", TestHarness.Run(source, mode));
        if (mode == ExecutionMode.Compiled)
        {
            Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
            var assembly = Compile(source);
            Assert.Contains(FindFunction(assembly, "update").CustomAttributes, a => a.AttributeType.Name == "$NumericRest4");
            foreach (string name in new[] { "keepAlias", "grow" })
                Assert.DoesNotContain(FindFunction(assembly, name).CustomAttributes, a => a.AttributeType.Name == "$NumericRest4");
        }
    }

    private const string SelectedDeclarations = """
        function add(...v: number[]): number { return v[0] + v[1] + v[2] + v[3]; }
        function extra(...v: number[]): number { return v[0] + v[1] + v[2] + v[3] + 1; }
        function select(n: number, seed: any): any {
            let sum: any = seed;
            for (let i = 0; i < n; i++) {
                const fn = i % 2 === 0 ? add : extra;
                sum = sum + fn(i, 1, 2, 3);
            }
            return sum;
        }
        """;

    [Fact]
    public void SelectedStableDeclarationsUseBothCompanionsWithoutPerIterationAllocation()
    {
        Assert.Empty(TestHarness.CompileAndVerifyOnly(SelectedDeclarations));
        var method = FindFunction(Compile(SelectedDeclarations), "select");
        var calls = ReadInstructions(method).Select(i => i.Operand).OfType<MethodBase>().ToArray();
        Assert.Contains(calls, m => m.Name.Contains("add$rest$arity4", StringComparison.Ordinal));
        Assert.Contains(calls, m => m.Name.Contains("extra$rest$arity4", StringComparison.Ordinal));
        var run = method.CreateDelegate<Func<double, object, object>>();
        object seed = 0.5;
        Assert.Equal(22.5, run(3, seed));
        Assert.Equal("s688", run(3, "s"));
        for (int i = 0; i < 10; i++) run(1000, seed);
        long before = GC.GetAllocatedBytesForCurrentThread();
        object actual = run(10000, seed);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(50060000.5, actual);
        Assert.InRange(allocated, 0L, 512L);
    }

    [Theory, ModeData]
    public void SelectedDeclarationHonorsShadowingAndRawResults(ExecutionMode mode)
    {
        const string source = SelectedDeclarations + """

            function shadow(n: number, extra: (...v: number[]) => number): any {
                let sum: any = 0.5;
                for (let i = 0; i < n; i++) {
                    const fn = i % 2 === 0 ? add : extra;
                    sum = sum + fn(i, 1, 2, 3);
                }
                return sum;
            }
            function raw(...v: number[]): number { const value: any = "x"; return value; }
            function mixed(n: number): any {
                let sum: any = 0.5;
                for (let i = 0; i < n; i++) {
                    const fn = i % 2 === 0 ? add : raw;
                    sum = sum + fn(i, 1, 2, 3);
                }
                return sum;
            }
            console.log(select(3, 0.5), select(3, "s"), shadow(3, raw), mixed(3));
            """;
        Assert.Equal("22.5 s688 6.5x8 6.5x8\n", TestHarness.Run(source, mode));
    }

    private const string AlternatingSource = """
        function add(...v: number[]): number { return v[0] + v[1] + v[2] + v[3]; }
        function extra(...v: number[]): number { return v[0] + v[1] + v[2] + v[3] + 1; }
        function mutate(...v: number[]): number { v[0]++; return v[0] + v[1] + v[2] + v[3]; }
        function first(): (...v: number[]) => number { return add; }
        function second(): (...v: number[]) => number { return extra; }
        function third(): (...v: number[]) => number { return mutate; }
        function run(n: number, first: (...v: number[]) => number, second: (...v: number[]) => number): number {
            let sum: number = 0.5;
            for (let i: number = 0; i < n; i++) {
                const fn = i % 2 === 0 ? first : second;
                sum = sum + fn(i, 1, 2, 3);
            }
            return sum;
        }
        """;

    [Fact]
    public void IndirectOnlyTargets_AlternateWithoutPerCallAllocationAndKeepFallback()
    {
        Assert.Empty(TestHarness.CompileAndVerifyOnly(AlternatingSource));
        var assembly = Compile(AlternatingSource);
        var field = assembly.GetType("$TSFunction")!.GetField("_numericRest4", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object first = FindFunction(assembly, "first").Invoke(null, null)!;
        // Exercise the two-argument constructor as well as GetOrCreate's
        // constructor with cached name/length used for the first target.
        object second = Activator.CreateInstance(assembly.GetType("$TSFunction")!,
            [null, FindFunction(assembly, "extra")])!;
        object third = FindFunction(assembly, "third").Invoke(null, null)!;
        Assert.NotNull(field.GetValue(first));
        Assert.NotNull(field.GetValue(second));
        Assert.Null(field.GetValue(third));
        Assert.Same(first, ((Delegate)field.GetValue(first)!).Target);
        Assert.Same(second, ((Delegate)field.GetValue(second)!).Target);
        var method = FindFunction(assembly, "run");
        Assert.Contains(ReadInstructions(method), i => i.Operand is MethodBase { Name: "InvokeMethodValue" });
        Assert.Contains(ReadInstructions(method), i => i.Operand is MethodBase called
            && called.DeclaringType == typeof(Func<double, double, double, double, double>));
        var run = method.CreateDelegate<Func<double, object, object, double>>();
        for (int i = 0; i < 30; i++) run(1000, first, second);
        long before = GC.GetAllocatedBytesForCurrentThread();
        double actual = run(10000, first, second);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(50060000.5, actual);
        Assert.Equal(0, allocated);
        Assert.Equal(actual, run(10000, first, third));
    }

    [Theory, ModeData]
    public void CapturesCalleeBeforeArgumentsReplaceItsBinding(ExecutionMode mode)
    {
        const string source = """
            function first(...v: number[]): number { return v[0] + v[1] + v[2] + v[3]; }
            function second(...v: number[]): number { return v[0] + v[1] + v[2] + v[3] + 100; }
            let fn: (...v: number[]) => number = first;
            let trace = "";
            function argument(value: number): number { trace = trace + value; fn = second; return value; }
            function run(): number { return fn(argument(1), 2, 3, 4); }
            console.log(run(), fn(1, 2, 3, 4), trace);
            """;
        Assert.Equal("10 110 1\n", TestHarness.Run(source, mode));
        if (mode == ExecutionMode.Compiled)
        {
            Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
            Assert.Equal("10 110 1\n", TestHarness.RunCompiledStandalone(source));
        }
    }

    [Fact]
    public void FunctionValueCancellationOccursAfterArgumentEvaluationOnBothPaths()
    {
        const string source = """
            let trace: number = 0;
            function argument(n: number): number { trace = trace * 10 + n; return n; }
            function takeTrace(): number { const value = trace; trace = 0; return value; }
            function add(...v: number[]): number { return v[0] + v[1] + v[2] + v[3]; }
            function mutate(...v: number[]): number { v[0]++; return v[0]; }
            function run(fn: (...v: number[]) => number): any {
                return fn(argument(1), argument(2), argument(3), argument(4));
            }
            """;
        var assembly = Compile(source);
        assembly.GetType("$Program")!.GetMethod("Main")!.Invoke(null, null);
        var wrapper = assembly.GetType("$TSFunction")!;
        var factory = wrapper.GetMethod("GetOrCreate")!;
        var entry = wrapper.GetField("_numericRest4", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cancelled = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        var run = FindFunction(assembly, "run").CreateDelegate<Func<object, object>>();
        var takeTrace = FindFunction(assembly, "takeTrace");
        foreach (var (name, expected, hasEntry) in new[] { ("add", 10d, true), ("mutate", 2d, false) })
        {
            object target = factory.Invoke(null, [FindFunction(assembly, name), name, 0])!;
            Assert.Equal(hasEntry, entry.GetValue(target) is not null);
            Assert.Equal(expected, run(target));
            Assert.Equal(1234d, takeTrace.Invoke(null, null));
            cancelled.SetValue(null, true);
            try { Assert.Throws<OperationCanceledException>(() => run(target)); }
            finally { cancelled.SetValue(null, false); }
            Assert.Equal(1234d, takeTrace.Invoke(null, null));
        }
    }

    [Theory, ModeData]
    public void FallbackPreservesArgumentsBoundFunctionsCapturesAndRegularParameters(ExecutionMode mode)
    {
        const string source = """
            function add(...v: number[]): number { return v[0] + v[1] + v[2] + v[3]; }
            function observe(...v: number[]): number { return arguments.length + v.length; }
            function defaults(prefix: number = 2, ...v: number[]): number { return prefix + v.length; }
            function fixed(a: number, b: number, c: number, d: number): number { return a * b + c * d; }
            function choose(fn: (...v: number[]) => number): number { return fn(1, 2, 3, 4); }
            function capture(value: number): (...v: number[]) => number {
                return (...v: number[]): number => value + v[0];
            }
            const bound = add.bind(null, 10);
            console.log(choose(observe), choose(defaults), choose(fixed), choose(capture(5)), choose(bound));
            """;
        Assert.Equal("8 4 14 6 16\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void UnsupportedArgumentsAndAritiesRetainRawValuesAndRestLength(ExecutionMode mode)
    {
        const string source = """
            function raw(...v: number[]): number { return typeof v[0] === "string" ? 1 : 0; }
            function length(...v: number[]): number { return v.length; }
            function foreign(fn: (...v: number[]) => number, value: any): number { return fn(value, 1, 2, 3); }
            function lengths(fn: (...v: number[]) => number): void { console.log(fn(1, 2, 3), fn(1, 2, 3, 4, 5)); }
            console.log(foreign(raw, "x"));
            lengths(length);
            """;
        Assert.Equal("1\n3 5\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void IndirectCapabilities_RespectCompilationBudgetAndFallBackWhenExhausted()
    {
        string declarations = string.Join("\n", Enumerable.Range(0, 65)
            .Select(i => $"function target{i}(...v: number[]): number {{ return v[0]; }}"));
        var assembly = Compile(declarations + """

            function last(): (...v: number[]) => number { return target64; }
            function run(fn: (...v: number[]) => number): number { return fn(9, 1, 2, 3); }
            """);
        Assert.Equal(64, assembly.GetType("$Program")!.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Count(m => m.Name.Contains("$rest$arity")));
        Assert.Equal(64, assembly.GetType("$Program")!.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .Count(m => m.Name.EndsWith("$numericRest4<Entry>")));
        var target = FindFunction(assembly, "last").Invoke(null, null)!;
        var field = assembly.GetType("$TSFunction")!.GetField("_numericRest4", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Null(field.GetValue(target));
        Assert.Equal(9d, FindFunction(assembly, "run").CreateDelegate<Func<object, object>>()(target));
    }

    [Theory, ModeData]
    public void NativeArguments_PreserveSpecialNumbersAndAbruptEvaluation(ExecutionMode mode)
    {
        const string source = """
            function first(...v: number[]): number { return v[0]; }
            let later = 0;
            function fail(): number { throw new Error("stop"); }
            function mark(): number { later++; return 2; }
            function run(fn: (...v: number[]) => number): void {
                const zero: number = fn(-0, 0, 0, 0);
                const nan: number = fn(NaN, 1, 2, 3);
                const inf: number = fn(Infinity, 1, 2, 3);
                console.log(1 / zero, Number.isNaN(nan), inf);
                try { fn(fail(), mark(), 3, 4); } catch (e) { console.log(e.message, later); }
            }
            run(first);
            """;
        Assert.Equal("-Infinity true Infinity\nstop 0\n", TestHarness.Run(source, mode));
    }
}
