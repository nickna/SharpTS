using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

/// <summary>Regression coverage for the allocation-free #1414 push slice.</summary>
public sealed class StableDiscardedArrayPushTests
{
    [Fact]
    public void DiscardedStablePush_UsesVoidGuardedHelperWithoutArgumentArrayOrBox()
    {
        Assembly assembly = Compile("""
            type Item = { value: number };
            function append(items: Item[], item: Item): void {
                items.push(item);
            }
            """);

        MethodInfo append = FindFunction(assembly, "append");
        var instructions = ReadInstructions(append).ToArray();

        Assert.Contains(instructions, instruction =>
            instruction.OpCode == OpCodes.Call &&
            instruction.Operand is MethodBase { Name: "ArrayPushOneDiscarded" });
        Assert.DoesNotContain(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "ArrayPushProto" });
        Assert.DoesNotContain(instructions, instruction =>
            instruction.OpCode == OpCodes.Newarr &&
            instruction.Operand is Type type && type == typeof(object));
        Assert.DoesNotContain(instructions, instruction =>
            instruction.OpCode == OpCodes.Box);
    }

    [Fact]
    public void ObservedPushResult_RetainsGeneralResultProducingPath()
    {
        Assembly assembly = Compile("""
            type Item = { value: number };
            function append(items: Item[], item: Item): number {
                return items.push(item);
            }
            """);

        var instructions = ReadInstructions(FindFunction(assembly, "append")).ToArray();
        Assert.Contains(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "ArrayPushProto" });
        Assert.DoesNotContain(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "ArrayPushOneDiscarded" });
    }

    [Fact]
    public void NumericPush_RetainsUnboxedArrayPath()
    {
        Assembly assembly = Compile("""
            function append(items: number[], value: number): void {
                items.push(value);
            }
            """);

        var instructions = ReadInstructions(FindFunction(assembly, "append")).ToArray();
        Assert.Contains(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "PushDouble" });
        Assert.DoesNotContain(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "ArrayPushOneDiscarded" });
    }

    [Fact]
    public void AsyncDiscardedStablePush_UsesVoidGuardedHelperWithoutArgumentArray()
    {
        Assembly assembly = Compile("""
            async function append(items: Promise<number>[]): Promise<void> {
                items.push(Promise.resolve(1));
            }
            """);

        MethodInfo moveNext = Assert.Single(FindCallers(
            assembly, "ArrayPushOneDiscarded"));
        var instructions = ReadInstructions(moveNext).ToArray();

        Assert.Equal("MoveNext", moveNext.Name);
        Assert.DoesNotContain(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "ArrayPushProto" });
        Assert.DoesNotContain(instructions, instruction =>
            instruction.OpCode == OpCodes.Newarr
            && instruction.Operand is Type type && type == typeof(object));
    }

    [Fact]
    public void AsyncAwaitedPushArgument_RetainsSpillSafeGeneralPath()
    {
        Assembly assembly = Compile("""
            async function value(): Promise<string> { return "ok"; }
            async function append(items: string[]): Promise<void> {
                items.push(await value());
            }
            """);

        Assert.Empty(FindCallers(assembly, "ArrayPushOneDiscarded"));
        Assert.NotEmpty(FindCallers(assembly, "ArrayPushProto"));
    }

    [Theory]
    [InlineData("Object.defineProperty([], '0', { value: 1 });")]
    [InlineData("const p = Array.prototype;")]
    [InlineData("Object.setPrototypeOf({}, null);")]
    [InlineData("const altered: Item[] = []; (altered as any).push = () => 0;")]
    [InlineData("Reflect.set([], 'push', () => 0);")]
    [InlineData("Object.assign([], { push: () => 0 });")]
    public void ObservableDescriptorOrPrototypeCode_DisablesDirectCall(string prelude)
    {
        Assembly assembly = Compile($$"""
            type Item = { value: number };
            {{prelude}}
            function append(items: Item[], item: Item): void {
                items.push(item);
            }
            """);

        var instructions = ReadInstructions(FindFunction(assembly, "append")).ToArray();
        Assert.Contains(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "GetProperty" });
        Assert.Contains(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "InvokeMethodValue" });
        Assert.DoesNotContain(instructions, instruction =>
            instruction.Operand is MethodBase { Name: "ArrayPushOneDiscarded" or "ArrayPushProto" });
    }

    [Fact]
    public void NumericIndicesAndUnrelatedKeysKeepDirectPush()
    {
        Assembly assembly = Compile("""
            type Item = { value: number };
            function store(items: Item[], index: number, item: Item): void {
                items[index] = item;
                items[items.length] = item;
                const key = "other";
                (items as any)[key] = item;
            }
            function append(items: Item[], item: Item): void {
                items.push(item);
            }
            """);

        Assert.Contains(ReadInstructions(FindFunction(assembly, "append")), instruction =>
            instruction.Operand is MethodBase { Name: "ArrayPushOneDiscarded" });
    }

    [Theory]
    [InlineData("key")]
    [InlineData("'push'")]
    [InlineData("'pu' + 'sh'")]
    public void ComputedPushOverrideReceivesEveryPromiseInOrder(string property)
    {
        string source = $$"""
            const first = Promise.resolve(1);
            const second = Promise.resolve(1);
            class Holder { p: Promise<number> = first; }
            const h = new Holder();
            const log: Promise<number>[] = [];
            const append = (p: Promise<number>) => { log.push(p); };
            function replace(cb: (p: Promise<number>) => void, n: number) {
                for (let i = 0; i < n; i++) {
                    h.p = (i & 1) === 0 ? second : first;
                    cb(h.p);
                }
            }
            function install(alias: any, key: string) {
                const field = {{property}};
                alias[field] = function(p: Promise<number>) {
                    console.log(this === log, p === h.p, p === second);
                    return 0;
                };
            }
            replace(append, 2);
            install(log, "push");
            replace(append, 3);
            console.log(log.length, log[0] === second, log[1] === first);
            """;

        Assert.Equal("true true true\ntrue true false\ntrue true true\n2 true true\n",
            TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void NumericArrayResolvesPushBeforeEvaluatingTheArgument()
    {
        const string source = """
            function put(log: number[], make: () => number) { return log.push(make()); }
            const log: number[] = [1, 2, 3];
            const alias: any = log;
            alias.push = function(x: number) { console.log("called", this === log, x); return 12; };
            function arg() {
                alias.push = function(x: number) { console.log("changed", this === log, x); return 34; };
                return 7;
            }
            console.log(put(log, arg), log.length);
            console.log(put(log, arg), log.length);
            """;

        Assert.Equal("called true 7\n12 3\nchanged true 7\n34 3\n", TestHarness.RunCompiledStandalone(source));
    }

    [Fact]
    public void RuntimeGuard_PreservesGenericArrayLikeReceiverSemantics()
    {
        const string source = """
            type Item = { value: number };
            function append(items: Item[]): void {
                items.push({ value: 7 });
            }
            const receiver: any = { length: 0 };
            append(receiver as Item[]);
            console.log(receiver.length, receiver[0].value);
            """;

        Assert.Equal("1 7\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void StableDiscardedPush_PassesIlVerification()
    {
        const string source = """
            type Item = { value: number };
            function append(items: Item[], item: Item): void {
                items.push(item);
            }
            const items: Item[] = [];
            append(items, { value: 7 });
            console.log(items[0].value);
            """;

        var errors = TestHarness.CompileAndVerifyOnly(source);
        Assert.Empty(errors);
    }

    private static Assembly Compile(string source)
    {
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var typeMap = new TypeChecker().Check(statements);
        var deadCodeInfo = new DeadCodeAnalyzer(typeMap).Analyze(statements);
        var compiler = new ILCompiler($"issue_1414_push_{Guid.NewGuid():N}");
        compiler.Compile(statements, typeMap, deadCodeInfo);
        return Assembly.Load(compiler.SaveToBytes());
    }

    private static MethodInfo FindFunction(Assembly assembly, string name) =>
        assembly.GetType("$Program")!
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name.EndsWith(name, StringComparison.Ordinal));

    private static List<MethodInfo> FindCallers(Assembly assembly, string methodName) =>
        assembly.GetTypes()
            .Where(type => type.Name != "$Runtime")
            .SelectMany(type => type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Static | BindingFlags.Instance))
            .Where(method => method.GetMethodBody() != null)
            .Where(method => ReadInstructions(method).Any(instruction =>
                instruction.Operand is MethodBase called
                && called.Name == methodName))
            .ToList();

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
