using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class StableCustomIteratorTests
{
    private const string StableSource = """
        function iterate(n: number): number {
            let current: number = 0;
            const iterable = {
                [Symbol.iterator]() { return this; },
                next() {
                    if (current < n) {
                        const value: number = current;
                        current = current + 1;
                        return { value, done: false };
                    }
                    return { value: 0, done: true };
                }
            };
            let total: number = 0;
            for (const value of iterable) total = total + value;
            return total;
        }
        """;

    [Theory, ModeData]
    public void StableCustomIterator_ReturnsExpectedValues(ExecutionMode mode)
    {
        Assert.Equal("499500\n", TestHarness.Run(
            StableSource + "\nconsole.log(iterate(1000));", mode));
    }

    [Fact]
    public void StableCustomIterator_UsesDirectNextAndCompactResultSlots()
    {
        // A general body still consumes the actual next result.
        string source = StableSource.Replace("total + value", "total + value * 2");
        Assembly assembly = Compile(source);
        MethodInfo iterate = FindFunction(assembly, "iterate");
        var instructions = ReadInstructions(iterate).ToArray();

        Assert.Contains(instructions, instruction =>
            instruction.OpCode is var op && (op == OpCodes.Call || op == OpCodes.Callvirt) &&
            instruction.Operand is MethodBase { Name: "Invoke" } method &&
            method.DeclaringType?.Name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal) == true);
        Assert.Contains(instructions, instruction => instruction.OpCode == OpCodes.Ldfld &&
            instruction.Operand?.DeclaringType?.Name.StartsWith(
                "$StableNumberIteratorResult", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(instructions, instruction =>
            instruction.Operand is MethodBase
            {
                Name: "ObjectDefineProperty" or "InvokeIteratorNext" or "InvokeCapturedIteratorNext" or
                    "GetIteratorNextMethod" or "GetIteratorDone" or "GetIteratorValue"
            });
        Assert.Contains(assembly.GetTypes().SelectMany(type => type.GetFields()), field =>
            field.Name == "current" && field.FieldType == typeof(double));
        MethodInfo next = assembly.GetTypes().SelectMany(type => type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                BindingFlags.Static))
            .Single(method => method.ReturnType.Name == "$StableNumberIteratorResult");
        Assert.DoesNotContain(ReadInstructions(next), instruction =>
            instruction.OpCode == OpCodes.Box);
        Assert.Equal(90d, iterate.Invoke(null, [10d]));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void ShadowedSymbol_DoesNotProveTheIteratorProtocol()
    {
        var assembly = Compile(StableSource.Replace("iterate(n: number)", "iterate(n: number, Symbol: any)"));
        Assert.Contains(ReadInstructions(FindFunction(assembly, "iterate")),
            i => i.Operand is MethodBase { Name: "InvokeCapturedIteratorNext" });
    }

    [Fact]
    public void NumericRangeSum_AcquiresTheIteratorAndKeepsTheCounterLocal()
    {
        var iterate = FindFunction(Compile(StableSource), "iterate");
        var instructions = ReadInstructions(iterate).ToArray();
        Assert.Contains(instructions, i => i.Operand is MethodBase { Name: "GetIteratorFunction" });
        Assert.Contains(instructions, i => i.OpCode == OpCodes.Volatile);
        int cancel = Array.FindIndex(instructions, i => i.Operand is MethodBase { Name: "BuildCancellationException" });
        Assert.True(cancel > 0);
        Assert.Equal(OpCodes.Stfld, instructions[cancel - 1].OpCode);
        Assert.Equal("current", instructions[cancel - 1].Operand?.Name);
        Assert.DoesNotContain(instructions, i =>
            i.Operand is MethodInfo { ReturnType.Name: "$StableNumberIteratorResult" });
        Assert.Equal(0d, iterate.Invoke(null, [double.NaN]));
        Assert.Equal(6d, iterate.Invoke(null, [3.5d]));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(StableSource));
    }

    [Theory, ModeData]
    public void NumericRangeSum_PublishesTheCounterAndReadsEachNewLimit(ExecutionMode mode)
    {
        const string source = """
            function run(limit: number) {
                let current: number = 3;
                const range = {
                    [Symbol.iterator]() { return this; },
                    next() {
                        if (current >= limit) {
                            const old = current;
                            current = current - 0.5;
                            return { value: old, done: false };
                        }
                        return { value: 0, done: true };
                    },
                    return() { console.log("closed"); return { value: 0, done: true }; }
                };
                let total: number = 1;
                for (const value of range) total = total + value;
                console.log(total, current);
                limit = 1;
                let second: number = 0;
                for (const value of range) second = second + value;
                console.log(second, current);
            }
            run(2);
            """;
        if (mode == ExecutionMode.Compiled)
        {
            Assert.DoesNotContain(ReadInstructions(FindFunction(Compile(source), "run")), i =>
                i.Operand is MethodInfo { ReturnType.Name: "$StableNumberIteratorResult" });
        }
        Assert.Equal("8.5 1.5\n2.5 0.5\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NumericRangeSum_DoesNotSkipEffectsAtExhaustion(ExecutionMode mode)
    {
        string source = StableSource.Replace("value: 0, done: true", "value: 0, done: (console.log(current), true)");
        Assert.Equal("4\n6\n", TestHarness.Run(source + "\nconsole.log(iterate(4));", mode));
    }

    [Fact]
    public void StableCustomIterator_DoesNotAllocatePerValue()
    {
        MethodInfo iterate = FindFunction(Compile(StableSource), "iterate");
        double Invoke(double n) => Convert.ToDouble(iterate.Invoke(null, [n]));
        Assert.Equal(4_999_950_000, Invoke(100_000));

        long before = GC.GetAllocatedBytesForCurrentThread();
        double smallResult = Invoke(1_000);
        long smallAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        double largeResult = Invoke(100_000);
        long largeAllocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(499_500, smallResult);
        Assert.Equal(4_999_950_000, largeResult);
        Assert.True(largeAllocated <= smallAllocated + 2_048,
            $"Stable iterator allocations scaled: {smallAllocated} vs {largeAllocated} bytes.");
    }

    [Theory, ModeData]
    public void ContinueInsideTryClosesOnlyOnAnEscapingCompletion(ExecutionMode mode)
    {
        const string source = """
            function iterate(fail: boolean) {
                let current: number = 0;
                const iterable = {
                    [Symbol.iterator]() { return this; },
                    next() {
                        current = current + 1;
                        return { value: current, done: current > 3 };
                    },
                    return() { console.log("closed"); return { value: 0, done: true }; }
                };
                for (const value of iterable) {
                    try { if (value === 2) continue; }
                    finally { if (fail && value === 2) throw "failed"; }
                    console.log(value);
                }
            }
            iterate(false);
            try { iterate(true); } catch (e) { console.log(e); }
            """;
        Assert.Equal("1\n3\n1\nclosed\nfailed\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void EscapedAndReassignedNext_RetainsGenericProtocol(ExecutionMode mode)
    {
        const string source = """
            let current: number = 0;
            const iterable: any = {
                [Symbol.iterator]() { return this; },
                next() { return { value: current++, done: current > 3 }; }
            };
            const alias: any = iterable;
            alias.next = () => ({ value: 9, done: true });
            let count: number = 0;
            for (const value of iterable) count = count + value;
            console.log(count);
            """;

        Assert.Equal("0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CapturedIteratorBinding_RetainsGenericProtocol(ExecutionMode mode)
    {
        const string source = """
            function run(): number {
                let current: number = 0;
                const iterable = {
                    [Symbol.iterator]() { return this; },
                    next() {
                        const value: number = current++;
                        return { value, done: current > 3 };
                    }
                };
                const retain = () => iterable;
                let total: number = 0;
                for (const value of iterable) total = total + value;
                if (retain() !== iterable) return -1;
                return total;
            }
            console.log(run());
            """;

        Assert.Equal("3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Break_ClosesStableIteratorExactlyOnce(ExecutionMode mode)
    {
        const string source = """
            let current: number = 0;
            let closes: number = 0;
            const iterable = {
                [Symbol.iterator]() { return this; },
                next() {
                    const value: number = current++;
                    return { value, done: false };
                },
                return() { closes = closes + 1; return { value: 0, done: true }; }
            };
            for (const value of iterable) { console.log(value); break; }
            console.log("closes=" + closes);
            """;

        Assert.Equal("0\ncloses=1\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void ThrowFromStableNext_DoesNotCallReturn()
    {
        const string source = """
            function run(): string {
                let current: number = 0;
                let closes: number = 0;
                const iterable = {
                    [Symbol.iterator]() { return this; },
                    next() {
                        current++;
                        if (current === 2) throw new Error("next failed");
                        return { value: current, done: false };
                    },
                    return() {
                        closes++;
                        return { value: 0, done: true };
                    }
                };
                let message: string = "none";
                try {
                    for (const value of iterable) { }
                } catch (error: any) {
                    message = error.message;
                }
                return message + ":" + closes;
            }
            console.log(run());
            """;

        Assert.Equal("next failed:0\n", TestHarness.Run(source, ExecutionMode.Compiled));
    }

    private static Assembly Compile(string source)
    {
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        TypeMap typeMap = new TypeChecker().Check(statements);
        var deadCodeInfo = new DeadCodeAnalyzer(typeMap).Analyze(statements);
        var compiler = new ILCompiler($"stable_custom_iterator_{Guid.NewGuid():N}");
        compiler.Compile(statements, typeMap, deadCodeInfo);
        return Assembly.Load(compiler.SaveToBytes());
    }

    [Theory]
    [InlineData("iterable")]
    [InlineData("iterable: any")]
    public void DynamicIterator_UsesCapturedProtocolAndTypedClosureFields(string declaration)
    {
        string source = StableSource.Replace("const iterable =", $"const {declaration} =")
            .Replace("let total: number = 0;", """
            const alias: any = iterable;
            alias.next = alias.next;
            let total: number = 0;
            """);
        Assembly assembly = Compile(source);
        MethodInfo iterate = FindFunction(assembly, "iterate");
        Assert.Contains(ReadInstructions(iterate), instruction =>
            instruction.Operand is MethodBase { Name: "GetMethodInfo" });
        Assert.Contains(ReadInstructions(iterate), instruction =>
            instruction.Operand is MethodBase { Name: "InvokeCapturedIteratorNext" });
        Assert.Contains(ReadInstructions(iterate), instruction =>
            instruction.Operand is MethodBase { Name: "GetIteratorDone" });
        Assert.Contains(ReadInstructions(iterate), instruction =>
            instruction.Operand is MethodBase { Name: "GetIteratorValue" });
        Assert.Contains(ReadInstructions(iterate), instruction => instruction.OpCode == OpCodes.Ldfld &&
            instruction.Operand is FieldInfo field && field.FieldType == typeof(double) &&
            field.DeclaringType?.Name.StartsWith("$CompactObjectRecord", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(assembly.GetTypes(), type => type.Name == "$StableNumberIteratorResult");
        Assert.Contains(assembly.GetTypes().SelectMany(type => type.GetFields()), field =>
            field.Name == "current" && field.FieldType == typeof(double));
        Assert.Contains(assembly.GetTypes().SelectMany(type => type.GetFields()), field =>
            field.Name == "n" && field.FieldType == typeof(double));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));

        var invoke = iterate.CreateDelegate<Func<double, object>>();
        Assert.Equal(4_999_950_000d, invoke(100_000));
        // Warm the generated call adapters before measuring managed allocation.
        for (int i = 0; i < 5; i++) invoke(10_000);
        long before = GC.GetAllocatedBytesForCurrentThread();
        object small = invoke(1_000);
        long smallBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        before = GC.GetAllocatedBytesForCurrentThread();
        object large = invoke(100_000);
        long largeBytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(499_500d, small);
        Assert.Equal(4_999_950_000d, large);
        Assert.True(largeBytes <= smallBytes + 2_048,
            $"Guarded iterator allocations scaled: {smallBytes} vs {largeBytes} bytes.");

        var cancelled = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        cancelled.SetValue(null, true);
        try { Assert.Throws<OperationCanceledException>(() => invoke(10)); }
        finally { cancelled.SetValue(null, false); }
    }

    [Theory, ModeData]
    public void GuardedRangeUsesTheCapturedClosureAndPublishesItsCounter(ExecutionMode mode)
    {
        string source = "let saved: any;\n" + StableSource.Replace("let total: number = 0;", """
            const alias: any = iterable;
            if (n === 4) {
                saved = alias.next;
                return -1;
            }
            if (n === 2) alias.next = saved;
            let total: number = 0;
            """).Replace("return total;", """
            console.log(current, alias.next().done);
            return total;
            """);
        source += "\niterate(4); console.log(iterate(2)); console.log(iterate(3));";
        Assert.Equal("0 true\n6\n3 true\n3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void GuardedRangeFallsBackBeforeFirstStepAndKeepsTheCapturedReplacement(ExecutionMode mode)
    {
        string source = StableSource.Replace("const iterable =", "const iterable: any =")
            .Replace("let total: number = 0;", """
            const alias: any = iterable;
            const original = alias.next;
            alias[Symbol.iterator] = function(this: any) {
                console.log("acquire");
                this.next = function(this: any) {
                    if (this !== alias) throw "receiver";
                    this.next = original;
                    const part = original.call(this);
                    console.log("step", part.value);
                    return part;
                };
                return this;
            };
            let total: number = 0;
            """);
        Assert.Equal("acquire\nstep 0\nstep 1\nstep 2\nstep 0\n3\n",
            TestHarness.Run(source + "\nconsole.log(iterate(3));", mode));
    }

    [Theory, ModeData]
    public void GuardedRangePreservesStringAdditionAndResultKeys(ExecutionMode mode)
    {
        string source = StableSource.Replace("const iterable =", "const iterable: any =")
            .Replace("let total: number = 0;", """
            const alias: any = iterable;
            alias.next = alias.next;
            let total: any = "seed";
            """).Replace("iterate(n: number): number", "iterate(n: number): any");
        Assert.Equal("seed012\n", TestHarness.Run(source + "\nconsole.log(iterate(3));", mode));
        source = source.Replace("let total: any = \"seed\";", "let total: any = 0;")
            .Replace("return { value, done: false };", "return { other: value, done: false };");
        Assert.Equal("NaN\n", TestHarness.Run(source + "\nconsole.log(iterate(3));", mode));
    }

    [Theory, ModeData]
    public void DynamicIterationExposesLastSumWhenSteppingThrows(ExecutionMode mode)
    {
        const string source = """
            function collect(failure: string) {
                let step: number = 0;
                const iterable: any = {
                    [Symbol.iterator]() { return this; },
                    next(): any {
                        step++;
                        if (step === 1) return { value: 3, done: false };
                        if (step === 2) return { get value() { return 5; }, done: false };
                        if (step === 3) return { value: 7, done: false };
                        if (failure === "next") throw "next";
                        if (failure === "value") return { done: false, get value() { throw "value"; } };
                        return { get done() { throw "done"; }, value: 11 };
                    },
                    return() { console.log("close"); return { value: 0, done: true }; }
                };
                const alias: any = iterable;
                alias.next = alias.next;
                let total: any = 2;
                try {
                    for (const value of iterable) total = total + value;
                } catch (e) { console.log(e, total); }
                finally { console.log(total); }
            }
            collect("next");
            collect("done");
            collect("value");
            """;
        if (mode == ExecutionMode.Compiled)
            Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("next 17\n17\ndone 17\n17\nvalue 17\n17\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DynamicIterationRestartsWithTheCurrentSeedEvenWhenEmpty(ExecutionMode mode)
    {
        const string source = """
            function run() {
                let remaining: number = 0;
                const iterable: any = {
                    [Symbol.iterator]() { return this; },
                    next() {
                        if (remaining === 0) return { value: 0, done: true };
                        remaining--;
                        return { value: 1, done: false };
                    }
                };
                let total: any = 0;
                for (let pass = 0; pass < 3; pass++) {
                    remaining = pass === 1 ? 0 : 2;
                    total = pass === 2 ? "s" : 4;
                    for (const value of iterable) total = total + value;
                    console.log(total);
                }
            }
            run();
            """;
        Assert.Equal("6\n4\ns11\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void DynamicIterationChecksTheCurrentResultAndSumWithoutReacquiringNext()
    {
        const string source = """
            function collect(): any {
                let step: number = 0;
                const iterable: any = {
                    [Symbol.iterator]() { return this; },
                    next() { return { value: 9, done: true }; }
                };
                const alias: any = iterable;
                alias.next = function(this: any): any {
                    if (this !== iterable) throw "wrong receiver";
                    step = step + 1;
                    if (step === 1) {
                        alias.next = () => ({ value: 9, done: true });
                        return { value: 2, done: false };
                    }
                    if (step === 2) {
                        const result: any = { value: 3, done: false };
                        result.value = "x";
                        return result;
                    }
                    if (step === 3) return { value: 4, done: false };
                    return { value: 0, done: true };
                };
                let total: any = 0;
                for (const value of iterable) total = total + value;
                return total;
            }
            console.log(collect());
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("2x4\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void DynamicIterationObservesGetterOrderAndClosesOnAbruptAddition()
    {
        const string source = """
            function collect(): any {
                let step: number = 0;
                const iterable: any = {
                    [Symbol.iterator]() { return this; },
                    next(): any {
                        step = step + 1;
                        if (step === 1) return { value: 1, done: false };
                        return {
                            get done() { console.log("done"); return false; },
                            get value() { console.log("value"); return { valueOf() { throw "failed"; } }; }
                        };
                    },
                    return() { console.log("close"); return { value: 0, done: true }; }
                };
                let total: any = 0;
                for (const value of iterable) total = total + value;
                return total;
            }
            try { collect(); } catch (e) { console.log(e); }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("done\nvalue\nclose\nfailed\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void DynamicIterationObservesCapturedAccumulatorUpdates()
    {
        const string source = """
            function collect(): any {
                let total: any = 1;
                let step: number = 0;
                const iterable: any = {
                    [Symbol.iterator]() { return this; },
                    next() {
                        step = step + 1;
                        if (step === 2) total = "x";
                        return { value: step, done: step > 2 };
                    }
                };
                const alias = iterable;
                alias.next = alias.next;
                for (const value of iterable) total = total + value;
                return total;
            }
            console.log(collect());
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("x2\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void CatchBindingCollision_DoesNotPromoteNumericCaptureStorage()
    {
        const string source = """
            function make(): any {
                let current: number = 1;
                const object: any = { read() { return current; } };
                try { throw "caught"; } catch (current) { }
                return object;
            }
            """;
        Assembly assembly = Compile(source);
        var fields = assembly.GetTypes().SelectMany(type => type.GetFields())
            .Where(field => field.Name == "current").ToArray();
        Assert.NotEmpty(fields);
        Assert.All(fields, field => Assert.Equal(typeof(object), field.FieldType));
    }

    private static MethodInfo FindFunction(Assembly assembly, string name) =>
        assembly.GetType("$Program")!
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name.EndsWith(name, StringComparison.Ordinal));

    private static IEnumerable<(OpCode OpCode, MemberInfo? Operand)> ReadInstructions(MethodInfo method)
    {
        byte[] il = method.GetMethodBody()?.GetILAsByteArray()
            ?? throw new InvalidOperationException($"Method '{method.Name}' has no IL body.");
        Module module = method.Module;
        for (int offset = 0; offset < il.Length;)
        {
            byte first = il[offset++];
            short value = first == 0xfe ? unchecked((short)(0xfe00 | il[offset++])) : first;
            OpCode opCode = OpCodeByValue[value];
            MemberInfo? operand = null;
            if (opCode.OperandType is OperandType.InlineMethod or OperandType.InlineType or OperandType.InlineField)
            {
                int token = BitConverter.ToInt32(il, offset);
                operand = opCode.OperandType switch
                {
                    OperandType.InlineMethod => module.ResolveMethod(token),
                    OperandType.InlineField => module.ResolveField(token),
                    _ => module.ResolveType(token)
                };
            }
            int operandSize = opCode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI or OperandType.InlineBrTarget or OperandType.InlineField or
                    OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineString or
                    OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, offset),
                _ => throw new InvalidOperationException($"Unsupported IL operand type {opCode.OperandType}.")
            };
            offset += operandSize;
            yield return (opCode, operand);
        }
    }

    private static readonly IReadOnlyDictionary<short, OpCode> OpCodeByValue =
        typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.FieldType == typeof(OpCode))
            .Select(field => (OpCode)field.GetValue(null)!)
            .ToDictionary(opCode => opCode.Value);
}
