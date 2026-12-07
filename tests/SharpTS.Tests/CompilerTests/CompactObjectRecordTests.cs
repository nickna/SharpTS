using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

/// <summary>
/// Regression coverage for #1412/#1419: exact small record shapes use slot-backed
/// CLR reference types and stable recursive signatures preserve that type, while
/// dynamic observation and mutation retain ordinary JS object behavior.
/// </summary>
public sealed class CompactObjectRecordTests
{
    [Fact]
    public void InterfaceRead_UsesGuardedSlotsInNumericConsumer()
    {
        const string source = """
            interface Item { index: number; next: number; label: string; values: number[]; }
            function read(item: Item): number { return item.index * 2 + item.next; }
            function run(): number {
                const items: Item[] = [];
                items.push({ index: 2, next: 3, label: "x", values: [2, 3] });
                return read(items[0]);
            }
            console.log(run());
            """;
        var parsed = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var typeMap = new TypeChecker().Check(parsed);
        var read = parsed.OfType<Stmt.Function>().Single(f => f.Name.Lexeme == "read");
        var expression = (Expr.Binary)((Stmt.Return)read.Body![0]).Value!;
        var receiver = ((Expr.Get)expression.Right).Object;
        var features = new RuntimeFeatureDetector().Detect(parsed, typeMap);
        Assert.True(typeMap.Get(receiver) is SharpTS.TypeSystem.TypeInfo.Interface it &&
            JsonSerializationShapeAnalyzer.TryMatchCompactInterface(it, features.CompactObjectRecordShapes.Values, out _),
            $"Receiver: {typeMap.Get(receiver)}; carriers: {string.Join(",", features.CompactObjectRecordShapes.Keys)}");
        var members = ReadMembers(FindFunction(Compile(source), "read")).ToArray();
        Assert.Contains(members, x => x.OpCode == OpCodes.Ldfld && x.Member is FieldInfo { FieldType: var t } && t == typeof(double));
        Assert.Contains(members, x => x.OpCode == OpCodes.Isinst);
        Assert.Contains(members, x => x.Member?.Name == "GetProperty");
        Assert.Equal("7\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Theory, ModeData]
    public void RecordRead_ThrowsOnNullishArrayElements(ExecutionMode mode)
    {
        const string source = """
            type Point = { x: number; y: number; name: string };
            function direct(points: Point[], n: number): number {
                let checksum = 0;
                for (let i = 0; i < n; i++) {
                    const point = points[i % 2];
                    checksum = checksum + point.x + point.y;
                }
                return checksum;
            }
            function nameOf(point: Point): string { return point.name; }
            const points: Point[] = [{ x: 1, y: 2, name: "first" }];
            console.log(direct(points, 1), nameOf(points[0]));
            function check() {
                try { console.log(direct(points, 2)); } catch (e) { console.log(e instanceof TypeError); }
                try { console.log(nameOf(points[1])); } catch (e) { console.log(e instanceof TypeError); }
            }
            check();
            points.push(null as any);
            check();
            """;
        Assert.Equal("3 first\ntrue\ntrue\ntrue\ntrue\n", TestHarness.Run(source, mode));
        if (mode == ExecutionMode.Compiled) Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Theory, ModeData]
    public void InterfaceRead_NullishFallbackRetainsTypeError(ExecutionMode mode)
    {
        const string source = """
            interface Item { value: number; label: string; }
            function raw(item: Item): any { return item.value; }
            function numeric(item: Item): number { return item.value * 2; }
            const items: Item[] = [];
            items.push({ value: 3, label: "x" });
            console.log(raw(items[0]), numeric(items[0]));
            const missing: any[] = [null, undefined];
            for (const value of missing) {
                try { raw(value); } catch (e: any) { console.log(e instanceof TypeError); }
                try { numeric(value); } catch (e: any) { console.log(e instanceof TypeError); }
            }
            """;
        Assert.Equal("3 6\ntrue\ntrue\ntrue\ntrue\n", TestHarness.Run(source, mode));
        if (mode == ExecutionMode.Compiled) Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Theory, ModeData]
    public void InterfaceRead_PreservesDynamicValuesAndDescriptors(ExecutionMode mode)
    {
        const string source = """
            interface Base { value: number; }
            interface Item extends Base { label: string; }
            function numeric(item: Item): number { return item.value * 2; }
            function raw(item: Item): any { return item.value; }
            const items: Item[] = [];
            items.push({ value: 3, label: "x" });
            console.log(numeric(items[0]), raw(items[0]));
            const dynamic: any = items[0];
            dynamic.value = "7";
            console.log(numeric(items[0]), typeof raw(items[0]));
            Object.defineProperty(dynamic, "value", { get: () => 9, configurable: true });
            console.log(numeric(items[0]), raw(items[0]));
            const extra = { label: "y", extra: true, value: 4 };
            console.log(numeric(extra));
            class Other { value: number = 5; label: string = "z"; }
            console.log(numeric(new Other()));
            """;
        Assert.Equal("6 3\n14 string\n18 9\n8\n10\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void GenericInterfaceRead_EvaluatesReceiverOnceAndRetainsMissingValues(ExecutionMode mode)
    {
        const string source = """
            interface Box<T> { value: T; }
            let calls: number = 0;
            const boxes: Box<number>[] = [];
            boxes.push({ value: 6 });
            function get(): Box<number> { calls++; return boxes[0]; }
            console.log(get().value * 2, calls);
            const dynamic: any = boxes[0];
            delete dynamic.value;
            console.log(get().value, calls);
            """;
        Assert.Equal("12 1\nundefined 2\n", TestHarness.Run(source, mode));
    }

    [Fact]
    public void InterfaceStoredRecord_UsesGuardedNativeNumberRead()
    {
        const string source = """
            interface Base { index: number; }
            interface Item extends Base { label: string; next: number; values: number[]; }
            function read(item: Item): number { return item.index + item.next; }
            function exercise(): number {
                const items: Item[] = [];
                items.push({ index: 2, next: 3, label: "item", values: [2, 3] });
                return read(items[0]);
            }
            console.log(exercise());
            """;
        var assembly = Compile(source);
        Assert.Contains(ReadMembers(FindFunction(assembly, "read")), member =>
            member.OpCode == OpCodes.Ldfld && member.Member is FieldInfo { FieldType: var t } &&
            t == typeof(double));
        Assert.Equal("5\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void InterfaceReads_PreserveAliasesDescriptorsAndDifferentRuntimeShapes()
    {
        const string source = """
            interface Item { value: number; label: string; }
            interface Optional { value?: number; }
            function read(item: Item): number { return item.value; }
            function exercise(): void {
                const items: Item[] = [];
                items.push({ value: 1, label: "a" });
                const item: Item = items[0];
                const alias: any = item;
                console.log(read(item));
                item.value = 7;
                console.log(read(item));
                Object.defineProperty(alias, "value", { get: () => 9, configurable: true });
                console.log(read(item));
                console.log(read({ label: "b", value: 3 }));
                const optional: Optional = {};
                console.log(optional.value);
            }
            class Other implements Item {
                label: string = "class";
                get value(): number { return 11; }
            }
            exercise();
            console.log(read(new Other()));
            """;
        Assert.Equal("1\n7\n9\n3\nundefined\n11\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    private const string TreeSource = """
        type TreeNode = { left: TreeNode | null; right: TreeNode | null };

        function buildTree(depth: number): TreeNode {
            if (depth <= 0) return { left: null, right: null };
            return { left: buildTree(depth - 1), right: buildTree(depth - 1) };
        }

        function itemCheck(node: TreeNode | null): number {
            if (node === null) return 1;
            return 1 + itemCheck(node.left) + itemCheck(node.right);
        }

        function binaryTrees(depth: number): number {
            return itemCheck(buildTree(depth));
        }
        """;

    [Fact]
    public void UnrelatedDynamicValue_PreservesBothRecursiveLiteralSites()
    {
        const string source = TreeSource + """

            console.log(binaryTrees(8));
            const unrelated: any = 1;
            const annotated: number = unrelated;
            """;
        var assembly = Compile(source);
        var build = FindFunction(assembly, "buildTree");
        var check = FindFunction(assembly, "itemCheck");
        Assert.StartsWith("$CompactObjectRecord", build.ReturnType.Name, StringComparison.Ordinal);
        Assert.Equal(2, ReadMembers(build).Count(i =>
            i.OpCode == OpCodes.Newobj && i.Member?.DeclaringType == build.ReturnType));
        Assert.Equal(typeof(double), check.ReturnType);
        Assert.Equal(2, ReadMembers(check).Count(i =>
            i.OpCode == OpCodes.Ldfld && i.Member?.DeclaringType == build.ReturnType));
        Assert.DoesNotContain(ReadMembers(check), i => i.Member?.Name is "GetProperty" or "Add");
        Assert.Equal("1023\n", TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void TypedRecursiveRecord_ReadsAndAllocationsUseExactSlotCarrier()
    {
        Assembly assembly = Compile(TreeSource);
        MethodInfo buildTree = FindFunction(assembly, "buildTree");
        MethodInfo itemCheck = FindFunction(assembly, "itemCheck");

        Type carrier = buildTree.ReturnType;
        Assert.StartsWith("$CompactObjectRecord", carrier.Name, StringComparison.Ordinal);
        Assert.Equal(carrier, Assert.Single(itemCheck.GetParameters()).ParameterType);
        Assert.All(
            carrier.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .Where(field => field.Name.StartsWith("_v", StringComparison.Ordinal)),
            field => Assert.Equal(carrier, field.FieldType));
        Assert.All(
            Assert.Single(carrier.GetConstructors()).GetParameters(),
            parameter => Assert.Equal(carrier, parameter.ParameterType));

        Assert.Contains(ReadMembers(buildTree), member =>
            member.OpCode == OpCodes.Newobj &&
            member.Member?.DeclaringType?.Name.StartsWith(
                "$CompactObjectRecord", StringComparison.Ordinal) == true);
        Assert.Contains(ReadMembers(itemCheck), member =>
            member.OpCode == OpCodes.Ldfld &&
            member.Member?.DeclaringType?.Name.StartsWith(
                "$CompactObjectRecord", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(ReadMembers(itemCheck), member =>
            member.Member?.DeclaringType?.IsGenericType == true &&
            member.Member.DeclaringType.GetGenericTypeDefinition() == typeof(Dictionary<,>));
        Assert.DoesNotContain(ReadMembers(itemCheck), member => member.OpCode == OpCodes.Isinst);
        Assert.DoesNotContain(ReadMembers(itemCheck), member =>
            member.Member?.Name == "GetProperty");

        var binaryTrees = FindFunction(assembly, "binaryTrees")
            .CreateDelegate<Func<double, double>>();
        Assert.Equal(16383, binaryTrees(12));
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(16383, binaryTrees(12));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.InRange(allocated, 250_000, 300_000);
        Assert.Empty(TestHarness.CompileAndVerifyOnly(TreeSource));
    }

    [Fact]
    public void DynamicMutationDeletionAndDescriptorsRetainGeneralObjectPath()
    {
        const string source = """
            type Node = { left: Node | null; right: Node | null };
            const node: Node = { left: null, right: null };
            console.log(node.left, node.right, Object.keys(node).join(","));
            node.left = { left: null, right: null };
            console.log(node.left === null, node.left!.right);
            console.log(delete node.right, node.right);
            Object.defineProperty(node, "left", {
                get: () => "getter",
                configurable: true
            });
            console.log(node.left, Object.keys(node).join(","));
            """;

        Assembly assembly = Compile(source);
        Assert.DoesNotContain(
            assembly.GetType("$Program")!
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .SelectMany(ReadMembers),
            member => member.OpCode == OpCodes.Newobj &&
                member.Member?.DeclaringType?.Name.StartsWith(
                    "$CompactObjectRecord", StringComparison.Ordinal) == true);

        Assert.Equal(
            "null null left,right\nfalse null\ntrue undefined\ngetter left\n",
            TestHarness.RunCompiled(source));
    }

    [Fact]
    public void StableArrayStoredScalarRecord_BoxesOnlyAtGenericMaterializationBoundary()
    {
        const string source = """
            type Item = { count: number; enabled: boolean; label: string };

            function exercise(): string {
                const items: Item[] = [];
                items.push({ count: 1, enabled: true, label: "before" });
                const value: any = items[0];
                const before = value.count + ":" + value.enabled + ":" + value.label;
                value.count = 7;
                value.enabled = false;
                value.label = "after";
                return before + "|" + value.count + ":" + value.enabled + ":" + value.label;
            }

            console.log(exercise());
            """;

        Assembly assembly = Compile(source);
        Type carrier = assembly.GetTypes().Single(type =>
            type.Name.StartsWith("$CompactObjectRecord", StringComparison.Ordinal));
        Assert.Equal(
            [typeof(double), typeof(bool), typeof(string)],
            carrier.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .Where(field => field.Name.StartsWith("_v", StringComparison.Ordinal))
                .Select(field => field.FieldType)
                .ToArray());
        Assert.Equal(
            "1:true:before|7:false:after\n",
            TestHarness.RunCompiled(source));
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
    }

    [Fact]
    public void SameArityDifferentShapesRemainDistinct()
    {
        const string source = """
            const first: { x: number; y: number } = { x: 1, y: 2 };
            const second: { left: string; right: string } = { left: "a", right: "b" };
            console.log(first.x, first.y, second.left, second.right);
            """;

        Assert.Equal("1 2 a b\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void ExportedOrValueUsedFunctionRetainsObjectSignature()
    {
        const string source = """
            type Node = { left: Node | null; right: Node | null };

            export function exportedRead(node: Node | null): number {
                if (node === null) return 1;
                return exportedRead(node.left);
            }

            function aliasedRead(node: Node | null): number {
                if (node === null) return 1;
                return aliasedRead(node.left);
            }
            const alias = aliasedRead;
            console.log(alias({ left: null, right: null }));
            """;

        Assembly assembly = Compile(source);
        Assert.Equal(typeof(object),
            Assert.Single(FindFunction(assembly, "exportedRead").GetParameters()).ParameterType);
        Assert.Equal(typeof(object),
            Assert.Single(FindFunction(assembly, "aliasedRead").GetParameters()).ParameterType);
        Assert.Equal("1\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void InternalWalkerCalledFromObjectBoundaryRetainsObjectSignature()
    {
        const string source = """
            type Node = { left: Node | null; right: Node | null };

            function walk(node: Node | null): number {
                if (node === null) return 1;
                return walk(node.left);
            }

            export function entry(node: Node | null): number {
                return walk(node);
            }
            """;

        Assembly assembly = Compile(source);
        Assert.Equal(typeof(object),
            Assert.Single(FindFunction(assembly, "walk").GetParameters()).ParameterType);
        Assert.Equal(typeof(object),
            Assert.Single(FindFunction(assembly, "entry").GetParameters()).ParameterType);
    }

    [Fact]
    public void MutatedRecursiveRecordRetainsObjectSignatures()
    {
        const string source = """
            type Node = { left: Node | null; right: Node | null };

            function build(): Node {
                return { left: null, right: null };
            }
            function walk(node: Node | null): number {
                if (node === null) return 1;
                return walk(node.left);
            }

            const node = build();
            node.left = build();
            console.log(walk(node));
            """;

        Assembly assembly = Compile(source);
        Assert.Equal(typeof(object), FindFunction(assembly, "build").ReturnType);
        Assert.Equal(typeof(object),
            Assert.Single(FindFunction(assembly, "walk").GetParameters()).ParameterType);
        Assert.Equal("1\n", TestHarness.RunCompiled(source));
    }

    private static Assembly Compile(string source)
    {
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var typeMap = new TypeChecker().Check(statements);
        var deadCodeInfo = new DeadCodeAnalyzer(typeMap).Analyze(statements);
        var compiler = new ILCompiler($"issue_1412_{Guid.NewGuid():N}");
        compiler.Compile(statements, typeMap, deadCodeInfo);
        return Assembly.Load(compiler.SaveToBytes());
    }

    private static MethodInfo FindFunction(Assembly assembly, string name) =>
        assembly.GetType("$Program")!
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(method => method.Name.EndsWith(name, StringComparison.Ordinal));

    private static IEnumerable<(OpCode OpCode, MemberInfo? Member)> ReadMembers(MethodInfo method)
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
            MemberInfo? member = null;
            if (opCode.OperandType is OperandType.InlineMethod or OperandType.InlineField or
                OperandType.InlineType)
            {
                int token = BitConverter.ToInt32(il, offset);
                member = opCode.OperandType switch
                {
                    OperandType.InlineMethod => module.ResolveMethod(token),
                    OperandType.InlineField => module.ResolveField(token),
                    _ => module.ResolveType(token)
                };
            }

            int operandSize = opCode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or
                    OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI or OperandType.InlineBrTarget or OperandType.InlineField or
                    OperandType.InlineMethod or OperandType.InlineSig or OperandType.InlineString or
                    OperandType.InlineTok or OperandType.InlineType or OperandType.ShortInlineR => 4,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, offset),
                _ => throw new InvalidOperationException(
                    $"Unsupported IL operand type {opCode.OperandType}.")
            };
            offset += operandSize;
            yield return (opCode, member);
        }
    }

    private static readonly IReadOnlyDictionary<short, OpCode> OpCodeByValue =
        typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.FieldType == typeof(OpCode))
            .Select(field => (OpCode)field.GetValue(null)!)
            .ToDictionary(opCode => opCode.Value);
}
