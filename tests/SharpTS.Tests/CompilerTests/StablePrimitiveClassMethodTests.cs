using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class StablePrimitiveClassMethodTests
{
    [Fact]
    public void ExactLoopReceiver_UsesLocalFieldsWhilePublicMethodKeepsObjectAbi()
    {
        Assembly assembly = Compile("""
            class Counter {
                value: number;
                constructor(value: number) { this.value = value; }
                step(): number {
                    this.value = this.value + 1;
                    return this.value;
                }
            }
            function exact(n: number): number {
                const counter = new Counter(0);
                let sum: number = 0;
                for (let i: number = 0; i < n; i++) sum = sum + counter.step();
                return sum;
            }
            function uncertain(counter: Counter): number {
                return counter.step();
            }
            """);

        Type counterType = assembly.GetType("Counter")!;
        MethodInfo core = Assert.Single(counterType.GetMethods(
            BindingFlags.Instance | BindingFlags.NonPublic),
            method => method.Name.StartsWith("$typed$step$", StringComparison.Ordinal));
        MethodInfo wrapper = counterType.GetMethod("step")!;
        Assert.Equal(typeof(double), core.ReturnType);
        Assert.Equal(typeof(object), wrapper.ReturnType);

        var exact = ReadInstructions(FindFunction(assembly, "exact")).ToArray();
        Assert.DoesNotContain(exact, instruction =>
            instruction.Operand is MethodBase method && (method.Name == core.Name || method.Name == wrapper.Name));
        Assert.Contains(exact, instruction => instruction.Operand is MethodInfo { Name: "get_Value" });
        Assert.Equal(55d, FindFunction(assembly, "exact").Invoke(null, [10d]));
        int construction = Array.FindIndex(exact, instruction =>
            instruction.OpCode == OpCodes.Newobj
            && instruction.Operand is ConstructorInfo constructor
            && constructor.DeclaringType == counterType);
        Assert.True(construction >= 0);
        // Constructor parameters use object slots to retain null. The typed
        // method loop must still avoid boxing its numeric results.
        Assert.DoesNotContain(exact.Skip(construction + 1), instruction =>
            instruction.OpCode == OpCodes.Box && instruction.Operand == typeof(double));

        var uncertain = ReadInstructions(FindFunction(assembly, "uncertain")).ToArray();
        Assert.Contains(uncertain, instruction =>
            instruction.Operand is MethodInfo { Name: "step" } method
            && method.ReturnType == typeof(object));

        var wrapperIl = ReadInstructions(wrapper).ToArray();
        Assert.Contains(wrapperIl, instruction =>
            instruction.Operand is MethodBase method && method.Name == core.Name);
        Assert.Contains(wrapperIl, instruction =>
            instruction.OpCode == OpCodes.Box && instruction.Operand == typeof(double));
    }

    [Fact]
    public void ImmediateNewAndBooleanResult_UseTypedCores()
    {
        Assembly assembly = Compile("""
            class Probe {
                positive(value: number): boolean { return value > 0; }
                value(): number { return 7; }
            }
            function numberResult(): number { return new Probe().value(); }
            function booleanResult(): boolean {
                const probe = new Probe();
                return probe.positive(1);
            }
            """);

        Assert.Contains(ReadInstructions(FindFunction(assembly, "numberResult")), instruction =>
            instruction.Operand is MethodInfo method
            && method.Name.StartsWith("$typed$value$", StringComparison.Ordinal)
            && method.ReturnType == typeof(double));
        Assert.Contains(ReadInstructions(FindFunction(assembly, "booleanResult")), instruction =>
            instruction.Operand is MethodInfo method
            && method.Name.StartsWith("$typed$positive$", StringComparison.Ordinal)
            && method.ReturnType == typeof(bool));
    }

    [Fact]
    public void InheritedAndSuperPrimitiveCalls_UseDeclaringClassTypedCore()
    {
        const string source = """
            class Base {
                step(): number { return 1; }
            }
            class Middle extends Base { }
            class Leaf extends Middle { }
            class Override extends Middle {
                step(): number { return 2; }
            }
            class SuperCall extends Base {
                step(): number { return super.step() + 1; }
            }
            function inherited(): number {
                const value = new Leaf();
                return value.step();
            }
            function overridden(): number {
                const value = new Override();
                return value.step();
            }
            function viaSuper(): number {
                const value = new SuperCall();
                return value.step();
            }
            console.log(inherited(), overridden(), viaSuper());
            """;

        Assembly assembly = Compile(source);
        MethodInfo baseCore = FindTypedCore(assembly.GetType("Base")!, "step");
        MethodInfo overrideCore = FindTypedCore(assembly.GetType("Override")!, "step");
        MethodInfo superCallCore = FindTypedCore(assembly.GetType("SuperCall")!, "step");

        AssertTypedCoreCallWithoutObjectAbi(
            ReadInstructions(FindFunction(assembly, "inherited")), baseCore);
        AssertTypedCoreCallWithoutObjectAbi(
            ReadInstructions(FindFunction(assembly, "overridden")), overrideCore);
        Assert.DoesNotContain(ReadInstructions(FindFunction(assembly, "overridden")), instruction =>
            instruction.Operand is MethodBase method && method.Name == baseCore.Name);
        AssertTypedCoreCallWithoutObjectAbi(
            ReadInstructions(superCallCore), baseCore);

        Assert.Equal("1 2 2\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void PrivateNumericLifetime_UsesGuardedStoresThroughInheritance()
    {
        const string source = """
            class Base {
                value: number;
                constructor(n: number) { this.value = n; }
                step(): number { this.value = this.value + 1; return this.value; }
            }
            class Leaf extends Base {}
            class Override extends Leaf {
                step(): number { this.value = this.value + 2; return this.value; }
            }
            class Forward extends Override {
                step(): number { return super.step(); }
            }
            function inherited(): number { const c = new Leaf(1); return c.step() + c.step(); }
            function overridden(): number { const c = new Override(1); return c.step() + c.step(); }
            function forwarded(): number { const c = new Forward(1); return c.step() + c.step(); }
            console.log(inherited(), overridden(), forwarded());
            """;
        var assembly = Compile(source);
        foreach (var (name, owner) in new[] { ("inherited", "Base"), ("overridden", "Override"), ("forwarded", "Override") })
        {
            var core = FindTypedCore(assembly.GetType(owner)!, "step");
            var caller = FindFunction(assembly, name);
            Assert.Equal(typeof(double), caller.ReturnType);
            Assert.Equal(2, ReadInstructions(caller).Count(i => i.OpCode == OpCodes.Call && core.Equals(i.Operand)));
            var body = ReadInstructions(core).ToArray();
            Assert.DoesNotContain(body, i => i.Operand?.Name == "set_Value");
            if (owner == "Base")
                Assert.Contains(body, i => i.OpCode == OpCodes.Stfld);
            else
                Assert.Contains(body, i => i.OpCode == OpCodes.Call && i.Operand?.Name == "<store>value");
        }
        Assert.Equal("5 8 8\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Theory, ModeData]
    public void ShadowedLoopReceiver_DoesNotInheritOuterFieldProof(ExecutionMode mode)
    {
        const string source = """
            class Base {
                value: number = 1;
                step(): number { this.value = this.value + 1; return this.value; }
            }
            class Leaf extends Base {}
            function run() {
                const x = new Leaf();
                const escaped = new Leaf();
                const alias: any = escaped;
                alias.value = "raw";
                for (const x of [escaped]) console.log(x.step());
                console.log(x.step());
            }
            run();
            """;
        Assert.Equal("raw1\n2\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void InheritedFieldMutation_PreservesRawValuesAndRecreationOrder(ExecutionMode mode)
    {
        const string source = """
            class Base {
                value: number = 1;
                step(): number { this.value = this.value + 1; return this.value; }
            }
            class Leaf extends Base { step(): number { return super.step(); } }
            const c = new Leaf();
            const alias: any = c;
            alias.value = "raw";
            console.log(c.step());
            alias.extra = 2;
            delete alias.value;
            console.log(c.step(), Object.keys(c).join(","));
            """;
        Assert.Equal("raw1\nNaN extra,value\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DerivedConstructorEscape_KeepsInheritedCallsOnPublicPath(ExecutionMode mode)
    {
        const string source = """
            let leaked: any;
            class Base {
                value: number = 0;
                step(): number { this.value = this.value + 1; return this.value; }
            }
            class Leak extends Base { constructor() { super(); leaked = this; } }
            function run(): void {
                const c = new Leak();
                leaked.value = "changed";
                console.log(c.step());
            }
            run();
            """;
        Assert.Equal("changed1\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReplacedInheritedMethod_UsesLivePrototype(ExecutionMode mode)
    {
        const string source = """
            class Base { value: number = 1; step(): number { return this.value; } }
            class Leaf extends Base {}
            const c = new Leaf();
            console.log(c.step());
            Base.prototype.step = function(): number { return 42; };
            console.log(c.step());
            """;
        Assert.Equal("1\n42\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void MutableAndArgumentsSensitiveMethods_RetainPublicWrapperPath()
    {
        Assembly assembly = Compile("""
            class Counter {
                step(): number { return 1; }
                withDefault(value: number = 1): number { return value; }
                countArgs(): number { return arguments.length; }
            }
            function mutable(): number {
                let counter = new Counter();
                return counter.step();
            }
            """);

        Type counterType = assembly.GetType("Counter")!;
        Assert.DoesNotContain(counterType.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic),
            method => method.Name.Contains("withDefault", StringComparison.Ordinal)
                || method.Name.Contains("countArgs", StringComparison.Ordinal));
        Assert.Contains(ReadInstructions(FindFunction(assembly, "mutable")), instruction =>
            instruction.Operand is MethodInfo { Name: "step" } method
            && method.ReturnType == typeof(object));
    }

    [Fact]
    public void CatchShadowAndSyntheticNameCollision_StayConservative()
    {
        Assembly assembly = Compile("""
            class Counter {
                step(): number { return 1; }
                $typed$step$0(): number { return 99; }
            }
            function shadowed(): number {
                const counter = new Counter();
                try { throw counter; }
                catch (counter: unknown) { }
                return counter.step();
            }
            function exact(): number {
                const counter = new Counter();
                return counter.step();
            }
            """);

        Type counterType = assembly.GetType("Counter")!;
        MethodInfo core = Assert.Single(counterType.GetMethods(
            BindingFlags.Instance | BindingFlags.NonPublic),
            method => method.Name.StartsWith("$typed$step$", StringComparison.Ordinal));
        Assert.NotEqual("$typed$step$0", core.Name);

        Assert.Contains(ReadInstructions(FindFunction(assembly, "shadowed")), instruction =>
            instruction.Operand is MethodInfo { Name: "step", ReturnType: not null } method
            && method.ReturnType == typeof(object));
        Assert.Contains(ReadInstructions(FindFunction(assembly, "exact")), instruction =>
            instruction.Operand is MethodBase method && method.Name == core.Name);
    }

    [Fact]
    public void EscapedCapturedAndPrototypeObservableReceivers_RetainWrapperPath()
    {
        Assembly escapedAssembly = Compile("""
            class Base { step(): number { return 1; } }
            class Counter extends Base { }
            function escape(value: Counter): void { }
            function escaped(): number {
                const counter = new Counter();
                escape(counter);
                return counter.step();
            }
            function captured(): number {
                const counter = new Counter();
                const read = (): number => counter.step();
                return counter.step();
            }
            """);

        Assert.Contains(ReadInstructions(FindFunction(escapedAssembly, "escaped")), instruction =>
            instruction.Operand is MethodInfo { Name: "step" } method
            && method.ReturnType == typeof(object));
        Assert.Contains(ReadInstructions(FindFunction(escapedAssembly, "captured")), instruction =>
            instruction.Operand is MethodInfo { Name: "step" } method
            && method.ReturnType == typeof(object));

        Assembly prototypeAssembly = Compile("""
            class Base { step(): number { return 1; } }
            class Counter extends Base { }
            const observed = Counter.prototype;
            function exact(): number {
                const counter = new Counter();
                return counter.step();
            }
            """);
        var prototypeCalls = ReadInstructions(FindFunction(prototypeAssembly, "exact")).ToArray();
        Assert.Contains(prototypeCalls, instruction =>
            instruction.Operand is MethodInfo { Name: "InvokeMethodValue" } method
            && method.ReturnType == typeof(object));
        Assert.DoesNotContain(prototypeCalls, instruction =>
            instruction.Operand is MethodInfo method
            && method.Name.StartsWith("$typed$step$", StringComparison.Ordinal));
        Assert.Equal(typeof(object), prototypeAssembly.GetType("Base")!.GetMethod("step")!.ReturnType);
    }

    [Fact]
    public void GenericBaseAndNonPrimitiveReturns_RetainObjectAbi()
    {
        const string source = """
            class Box<T> {
                value: T;
                constructor(value: T) { this.value = value; }
                read(): T { return this.value; }
            }
            class NumberBox extends Box<number> {
                doubled(): number { return super.read() * 2; }
            }
            class Results {
                objectValue(): object { return { value: 3 }; }
                unionValue(flag: boolean): number | string { return flag ? 4 : "four"; }
            }
            function inheritedGeneric(): number {
                const box = new NumberBox(3);
                return box.read();
            }
            function nonPrimitive(flag: boolean): number | string {
                const results = new Results();
                results.objectValue();
                return results.unionValue(flag);
            }
            console.log(inheritedGeneric(), new NumberBox(3).doubled(), nonPrimitive(false));
            """;

        Assembly assembly = Compile(source);
        Assert.DoesNotContain(
            assembly.GetType("Box")!.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic),
            method => method.Name.StartsWith("$typed$read$", StringComparison.Ordinal));
        Assert.DoesNotContain(
            assembly.GetType("Results")!.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic),
            method => method.Name.StartsWith("$typed$", StringComparison.Ordinal));
        Assert.Contains(ReadInstructions(FindFunction(assembly, "inheritedGeneric")), instruction =>
            instruction.Operand is MethodInfo { Name: "read" } method
            && method.ReturnType == typeof(object));

        Assert.Equal("3 6 four\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void DeclaredPrimitiveField_PreservesAbsentValueThroughObjectWrapper()
    {
        const string source = """
            class Model {
                declare private value: number;
                getValue(): number { return this.value; }
            }
            const model = new Model();
            console.log(model.getValue());
            """;

        Assert.Equal("undefined\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));

        Assembly assembly = Compile(source);
        Type modelType = assembly.GetType("Model")!;
        Assert.DoesNotContain(modelType.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic),
            method => method.Name.StartsWith("$typed$getValue$", StringComparison.Ordinal));
        Assert.Equal(typeof(object), modelType.GetMethod("getValue")!.ReturnType);
    }

    [Fact]
    public void VirtualOverridesAndExtractedMethods_PreserveBehavior()
    {
        const string source = """
            class Base {
                step(): number { return 1; }
            }
            class Derived extends Base {
                step(): number { return 2; }
            }
            function invoke(value: Base): number { return value.step(); }
            const derived = new Derived();
            const extracted = derived.step.bind(derived);
            console.log(invoke(derived), derived.step(), extracted());
            """;

        Assert.Equal("2 2 2\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void NumberAndBooleanTypedCompanions_PassIlVerification()
    {
        const string source = """
            class Values {
                next(value: number): number { return value + 1; }
                ready(value: number): boolean { return value > 0; }
            }
            function run(): number {
                const values = new Values();
                return values.ready(1) ? values.next(2) : 0;
            }
            console.log(run());
            """;

        Assert.Equal("3\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    private static Assembly Compile(string source)
    {
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var typeMap = new TypeChecker().Check(statements);
        var deadCodeInfo = new DeadCodeAnalyzer(typeMap).Analyze(statements);
        var compiler = new ILCompiler($"issue_1485_{Guid.NewGuid():N}");
        compiler.Compile(statements, typeMap, deadCodeInfo);
        return Assembly.Load(compiler.SaveToBytes());
    }

    private static MethodInfo FindTypedCore(Type type, string methodName) =>
        Assert.Single(type.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic),
            method => method.DeclaringType == type
                && method.Name.StartsWith(
                $"$typed${methodName}$", StringComparison.Ordinal));

    private static void AssertTypedCoreCallWithoutObjectAbi(
        IEnumerable<(OpCode OpCode, MemberInfo? Operand)> instructions,
        MethodInfo core)
    {
        var il = instructions.ToArray();
        Assert.Contains(il, instruction =>
            instruction.OpCode == OpCodes.Call
            && instruction.Operand is MethodBase method
            && method.Name == core.Name);
        Assert.DoesNotContain(il, instruction =>
            instruction.OpCode == OpCodes.Callvirt
            && instruction.Operand is MethodInfo { ReturnType: not null } method
            && method.ReturnType == typeof(object));
        Assert.DoesNotContain(il, instruction =>
            instruction.OpCode is var opCode
            && (opCode == OpCodes.Box || opCode == OpCodes.Unbox_Any)
            && instruction.Operand == typeof(double));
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
                    ? module.ResolveMethod(token)
                    : module.ResolveType(token);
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
