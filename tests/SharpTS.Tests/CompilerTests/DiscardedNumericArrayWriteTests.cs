using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class DiscardedNumericArrayWriteTests
{
    [Fact]
    public void StableLoopWrite_DoesNotMaterializeDiscardedAssignmentResult()
    {
        Assembly assembly = Compile("""
            function fill(values: number[], n: number): void {
                for (let i: number = 0; i < n; i++) {
                    values[i] = i * 3;
                }
            }
            """);

        var instructions = ReadInstructions(FindFunction(assembly, "fill")).ToArray();
        Assert.Contains(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "EnsureDoubleCapacity" });
        var fill = Assert.Single(instructions, instruction =>
            instruction.Operand is MethodInfo { Name: "FillScaledIndices" });
        Assert.Contains(ReadInstructions((MethodInfo)fill.Operand!), instruction =>
            instruction.Operand is MethodBase { Name: "SetReservedDouble" });
        int setDouble = Array.FindIndex(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "SetDouble" });

        Assert.True(setDouble >= 0, "Expected the numeric $Array SetDouble fast path.");
        string following = string.Join(", ", instructions
            .Skip(setDouble + 1)
            .Take(5)
            .Select(instruction => instruction.OpCode.Name));
        Assert.True(
            instructions[setDouble + 1].OpCode.FlowControl == FlowControl.Branch,
            "The discarded assignment must branch directly after SetDouble instead of reloading and boxing its value. " +
            $"Following IL: {following}");
    }

    [Fact]
    public void ScaledIndexFill_PreservesSignedZeroAndExistingTail()
    {
        const string source = """
            function fill(values: number[], n: number): void {
                for (let i = 0; i < n; i++) values[i] = -0.5 * i;
            }
            const values: number[] = [];
            fill(values, 3.5);
            fill(values, 1);
            fill(values, NaN);
            console.log(1 / values[0], values[1], values[3], values.length);
            """;
        Assert.Contains(ReadInstructions(FindFunction(Compile(source), "fill")), instruction =>
            instruction.Operand is MethodBase { Name: "FillScaledIndices" });
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("-Infinity -0.5 -1.5 4\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void CountedWrite_PreservesSignedZeroAndLengthAcrossGrowAndOverwrite()
    {
        const string source = """
            function fill(values: number[], n: number): void {
                for (let i = 0; i < n; i++) values[i] = i * (0 - 1);
            }
            const values: number[] = [];
            fill(values, 2.5);
            fill(values, 1);
            fill(values, NaN);
            console.log(values.length, 1 / values[0], values[1], values[2]);
            """;
        Assert.Equal("3 -Infinity -1 -2\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void CapturedEmptyNumericArray_RetainsPackedStorageAcrossFills()
    {
        const string source = """
            function fill(a: number[], n: number) {
                for (let i = 0; i < n; i++) a[i] = i + 1;
            }
            function make() {
                for (let round = 0; round < 1; round++) {
                    const a: number[] = [];
                    const captured = () => a;
                    fill(a, 4);
                    fill(a, 3);
                    return captured();
                }
                return [];
            }
            """;
        var assembly = Compile(source);
        var array = FindFunction(assembly, "make").Invoke(null, null)!;
        Assert.Equal("$Array", array.GetType().Name);
        var isNumeric = array.GetType().GetMethod("get_IsNumeric", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.True((bool)isNumeric.Invoke(array, null)!);
        Assert.Equal(4L, array.GetType().GetProperty("LongLength")!.GetValue(array));
    }

    [Theory]
    [InlineData("\"use strict\";", "true\ntrue\n1\n")]
    [InlineData("", "wrote\n3\n1\n")]
    public void FrozenCapturedArray_ObservesWriteModeAndAssignmentResult(string directive, string expected)
    {
        string source = directive + """
            function discard(a: number[], n: number) { a[0] = n; }
            function observed(a: number[], n: number) { return a[0] = n; }
            for (let i = 0; i < 1; i++) {
                const a: number[] = [];
                const captured = () => a;
                discard(a, 1);
                Object.freeze(a);
                try { discard(captured(), 2); console.log("wrote"); }
                catch (e) { console.log(e instanceof TypeError); }
                try { console.log(observed(captured(), 3)); }
                catch (e) { console.log(e instanceof TypeError); }
                console.log(a[0]);
            }
            """;
        Assert.Equal(expected, TestHarness.RunCompiled(source));
    }

    [Fact]
    public void ObservedAssignment_RetainsResultProducingPath()
    {
        const string source = """
            function set(values: number[], index: number, value: number): number {
                return values[index] = value;
            }
            const values: number[] = [1, 2];
            console.log(set(values, 1, 7), values[1]);
            console.log(set(values, -1, 9), values.length);
            """;
        Assembly assembly = Compile(source);

        var instructions = ReadInstructions(FindFunction(assembly, "set")).ToArray();
        int setDouble = Array.FindIndex(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "SetDouble" });
        Assert.True(setDouble >= 0, "Expected the numeric $Array SetDouble fast path.");
        Assert.Equal("7 7\n9 2\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void DiscardedWrite_PreservesIndexBeforeValueEvaluation()
    {
        const string source = """
            let trace: string = "";
            function index(): number { trace = trace + "i"; return 0; }
            function value(): number { trace = trace + "v"; return 7; }
            function set(values: number[]): void {
                values[index()] = value();
            }
            const values: number[] = [];
            set(values);
            console.log(trace, values[0]);
            """;

        Assert.Equal("iv 7\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void GenericFallback_PreservesFractionalPropertyKey()
    {
        const string source = """
            function set(values: number[]): void {
                values[3.5] = 7;
            }
            const receiver: any = {};
            set(receiver as number[]);
            console.log(receiver[3.5], receiver[3]);
            """;

        Assert.Equal("7 undefined\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void ObservableDescriptors_DisableDiscardedWriteIntrinsic()
    {
        Assembly assembly = Compile("""
            Object.defineProperty([], '0', { value: 1 });
            function fill(values: number[], n: number): void {
                for (let i: number = 0; i < n; i++) {
                    values[i] = i * 3;
                }
            }
            """);

        var instructions = ReadInstructions(FindFunction(assembly, "fill")).ToArray();
        Assert.DoesNotContain(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "SetDouble" });
        Assert.Contains(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "SetIndex" });
    }

    [Fact]
    public void GuardFallback_PreservesArrayLikeReceiverWrites()
    {
        const string source = """
            function fill(values: number[], n: number): void {
                for (let i: number = 0; i < n; i++) {
                    values[i] = i * 3;
                }
            }
            const receiver: any = {};
            fill(receiver as number[], 3);
            console.log(receiver[0], receiver[1], receiver[2]);
            """;

        Assert.Equal("0 3 6\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void StableLoopWrite_PassesIlVerification()
    {
        const string source = """
            function fill(values: number[], n: number): void {
                for (let i: number = 0; i < n; i++) {
                    values[i] = i * 3;
                }
            }
            const values: number[] = [];
            fill(values, 3);
            console.log(values.join(','));
            """;

        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void ObjectBackedCapturedBound_DoesNotEmitCountedReservation()
    {
        Assembly assembly = Compile("""
            function makeFill(n: number): any {
                function fill(values: number[]): void {
                    for (let i: number = 0; i < n; i++) {
                        values[i] = i;
                    }
                }
                return fill;
            }
            """);

        var reservationCallers = assembly.GetTypes()
            .Where(type => type.Name != "$Runtime")
            .SelectMany(type => type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Static | BindingFlags.Instance))
            .Where(method => method.GetMethodBody() != null)
            .Where(method => ReadInstructions(method).Any(instruction =>
                instruction.Operand is MethodBase { Name: "EnsureDoubleCapacity" }))
            .ToArray();

        Assert.Empty(reservationCallers);
    }

    private static Assembly Compile(string source)
    {
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var typeMap = new TypeChecker().Check(statements);
        var deadCodeInfo = new DeadCodeAnalyzer(typeMap).Analyze(statements);
        var compiler = new ILCompiler($"issue_1427_{Guid.NewGuid():N}");
        compiler.Compile(statements, typeMap, deadCodeInfo);
        return Assembly.Load(compiler.SaveToBytes());
    }

    private static MethodInfo FindFunction(Assembly assembly, string name) =>
        assembly.GetType("$Program")!
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name.EndsWith(name, StringComparison.Ordinal));

    private static IEnumerable<(OpCode OpCode, MemberInfo? Operand)> ReadInstructions(
        MethodInfo method)
    {
        byte[] il = method.GetMethodBody()?.GetILAsByteArray()
            ?? throw new InvalidOperationException($"Method '{method.Name}' has no IL body.");
        Module module = method.Module;
        Type[]? typeArguments = method.DeclaringType?.IsGenericType == true
            ? method.DeclaringType.GetGenericArguments()
            : null;
        Type[]? methodArguments = method.IsGenericMethod
            ? method.GetGenericArguments()
            : null;

        for (int offset = 0; offset < il.Length;)
        {
            byte first = il[offset++];
            short value = first == 0xfe
                ? unchecked((short)(0xfe00 | il[offset++]))
                : first;
            OpCode opCode = OpCodeByValue[value];
            MemberInfo? operand = null;
            if (opCode.OperandType is OperandType.InlineMethod or OperandType.InlineType)
            {
                int token = BitConverter.ToInt32(il, offset);
                operand = opCode.OperandType == OperandType.InlineMethod
                    ? module.ResolveMethod(token, typeArguments, methodArguments)
                    : module.ResolveType(token, typeArguments, methodArguments);
            }

            int operandSize = opCode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or
                    OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI or OperandType.InlineBrTarget or
                    OperandType.InlineField or OperandType.InlineMethod or
                    OperandType.InlineSig or OperandType.InlineString or
                    OperandType.InlineTok or OperandType.InlineType or
                    OperandType.ShortInlineR => 4,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch =>
                    4 + 4 * BitConverter.ToInt32(il, offset),
                _ => throw new InvalidOperationException(
                    $"Unsupported IL operand type {opCode.OperandType}.")
            };
            offset += operandSize;
            yield return (opCode, operand);
        }
    }

    private static readonly IReadOnlyDictionary<short, OpCode> OpCodeByValue =
        typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.FieldType == typeof(OpCode))
            .Select(field => (OpCode)field.GetValue(null)!)
            .ToDictionary(opCode => opCode.Value);
}
