using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;
using static SharpTS.Tests.SharedTests.ObjectSpreadCopyTests;

namespace SharpTS.Tests.CompilerTests;

public class ObjectSpreadAllocationTests
{
    [Fact]
    public void PrivateListStoresIndependentRowsAndCommitsConsumerWrites()
    {
        var collect = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(RetainedRows), "collect");
        Assert.Contains(collect.GetMethodBody()!.LocalVariables, local =>
            local.LocalType.IsGenericType && local.LocalType.GetGenericTypeDefinition() == typeof(List<>) &&
            local.LocalType.GetGenericArguments()[0].IsValueType);
        Assert.Empty(TestHarness.CompileAndVerifyOnly(RetainedRows));
        Assert.Equal(51d, collect.Invoke(null, [2.5d]));
        Assert.Equal(0d, collect.Invoke(null, [double.NaN]));
        Assert.Equal(0d, collect.Invoke(null, [-1d]));
        long before = GC.GetAllocatedBytesForCurrentThread();
        object? result = collect.Invoke(null, [10_000d]);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(350_065_000d, result);
        Assert.True(allocated < 200_000, $"Allocated {allocated} bytes for 10,000 two-number rows.");
    }

    [Fact]
    public void ComputedPrototypeReadDisablesPrivateRowStorage()
    {
        const string source = RetainedRows + "\nconst proto: any = Array['prototype'];";
        var collect = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(source), "collect");
        Assert.DoesNotContain(collect.GetMethodBody()!.LocalVariables, local =>
            local.LocalType.IsGenericType && local.LocalType.GetGenericTypeDefinition() == typeof(List<>) &&
            local.LocalType.GetGenericArguments()[0].IsValueType);
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal(27d, collect.Invoke(null, [2d]));
    }

    [Fact]
    public void DynamicBoundsAndObservedRowsEmitValidFallbacks()
    {
        Assert.Empty(TestHarness.CompileAndVerifyOnly(DynamicBoundSource));
        foreach (var (observation, _) in ObservedRows())
        {
            var source = WithObservation(observation);
            var collect = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(source), "collect");
            Assert.DoesNotContain(collect.GetMethodBody()!.LocalVariables, local =>
                local.LocalType.IsGenericType && local.LocalType.GetGenericTypeDefinition() == typeof(List<>) &&
                local.LocalType.GetGenericArguments()[0].IsValueType);
            Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        }
    }

    [Fact]
    public void LastPushMaterializesIndependentRowsAfterTheirLocalUpdates()
    {
        const string source = """
            function collect(n: number): any[] {
                const rows: any[] = [];
                for (let i = 0; i < n; i++) {
                    const source = { a: i, b: i + 1, c: i + 2 };
                    const row = { ...source, b: i + 3, d: i + 4 };
                    row.b = row.b + 1;
                    row.d = row.b + row.d;
                    rows.push(row);
                }
                return rows;
            }
            const list = collect(2);
            console.log(Object.keys(list[0]).join(","), list[0].b, list[0].d);
            list[0].b = "changed";
            console.log(list[0].b, list[1].b, list[1].d, list[0] === list[1]);
            """;
        var method = StableNumericHotPathTests.FindFunction(StableNumericHotPathTests.Compile(source), "collect");
        var instructions = StableNumericHotPathTests.ReadInstructions(method).ToArray();
        Assert.Contains(instructions, i => i.OpCode == OpCodes.Newobj &&
            i.Operand?.DeclaringType == typeof(Dictionary<string, object>));
        Assert.DoesNotContain(instructions, i =>
            i.Operand is MethodBase { Name: "SetPropertyStrict" or "SetProperty" or "GetProperty" });
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("a,b,c,d 4 8\nchanged 5 10 false\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void MaterializedRowsRetainTheirOwnDescriptorsInVmContexts()
    {
        const string source = """
            import * as vm from "node:vm";
            function collect(n: number): any[] {
                const rows: any[] = [];
                for (let i = 0; i < n; i++) {
                    const source = { a: i, b: i + 1 };
                    const row = { ...source, d: i + 2 };
                    row.b = row.b + 1;
                    rows.push(row);
                }
                return rows;
            }
            const ctx = collect(1)[0];
            Object.defineProperty(ctx, "b", { value: 7, writable: false });
            console.log(vm.runInNewContext("b=9; b", ctx), ctx.b);
            """;
        Assert.Equal("7 7\n", TestHarness.RunModules(
            new Dictionary<string, string> { ["main.ts"] = source }, "main.ts", ExecutionMode.Compiled));
    }

    [Fact]
    public void RetainedRowsPreserveAliasesAndUnprovenFieldValues()
    {
        const string source = """
            function collect(n: number, input: any): any[] {
                const rows: any[] = [];
                for (let i = 0; i < n; i++) {
                    const first = { a: i, b: i + 1 };
                    const shared = { ...first, c: i + 2 };
                    shared.b = shared.b + 1;
                    rows.push(shared);
                    shared.b = shared.b + 1;
                    rows.push(shared);
                }
                for (let i = 0; i < n; i++) {
                    const second = { a: i, b: i + 1 };
                    const opaque = { ...second, c: input.value as number };
                    opaque.b = opaque.b + 1;
                    rows.push(opaque);
                }
                return rows;
            }
            const rows = collect(1, { value: "raw" });
            console.log(rows[0] === rows[1], rows[0].b, rows[2].c, typeof rows[2].c);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("true 3 raw string\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void TypeAssertionsOnTheSourceDoNotCoerceSpreadFields()
    {
        const string source = """
            function collect(n: number, input: any): any[] {
                const rows: any[] = [];
                for (let i = 0; i < n; i++) {
                    const source = { a: (input.value as number), b: i + 1 };
                    const row = { ...source, d: i + 2 };
                    row.b = row.b + 1;
                    rows.push(row);
                }
                return rows;
            }
            const value = collect(1, {value: "raw"})[0];
            console.log(value.a, typeof value.a);
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("raw string\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void PrototypeSetterIsNotAnEnumerableFieldOfAPromotedSpreadSource()
    {
        const string source = """
            function collect(n: number): any[] {
                const rows: any[] = [];
                for (let i = 0; i < n; i++) {
                    const input = { __proto__: i, value: i };
                    const copy = { ...input, extra: i + 1 };
                    copy.value = copy.value + 1;
                    rows.push(copy);
                }
                return rows;
            }
            console.log(Object.keys(collect(2)[0]).join(","));
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("value,extra\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void WritesToRetainedSpreadResultsHonorLaterDescriptorsAndIntegrityChanges()
    {
        const string source = """
            function write(target: any, value: number): void {
                "use strict";
                target.x = value;
            }
            function make(value: number): any {
                const input = {x: value, y: value + 1};
                return {...input, z: 3};
            }
            const a = make(1), b = make(2);
            const retained = [a, b];
            write(a, 4);
            Object.preventExtensions(b);
            write(b, 5);
            console.log(retained[0].x, retained[1].x, Object.keys(a).join(","));
            Object.defineProperty(a, "x", {get() { return this.y; }, set(n) { this.y = n; }});
            write(a, 6);
            console.log(a.x, a.y);
            Object.defineProperty(b, "x", {value: 7, writable: false});
            try { write(b, 8); } catch (e) { console.log("read only", b.x); }
            const frozen = Object.freeze(make(9));
            try { write(frozen, 10); } catch (e) { console.log("frozen", frozen.x); }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        Assert.Equal("4 5 x,y,z\n6 6\nread only 7\nfrozen 9\n", TestHarness.RunCompiled(source));
    }

    [Fact]
    public void PlainSpreadAndSymbolReads_DoNotAttachStorageOrAllocateCopyTemporaries()
    {
        const string source = """
            function copy(value: any): any { return { ...value, d: 4 }; }
            function symbols(value: any): any { return Object.getOwnPropertySymbols(value); }
            """;
        var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
        var typeMap = new TypeChecker().Check(statements);
        var compiler = new ILCompiler($"spread_allocation_{Guid.NewGuid():N}");
        compiler.Compile(statements, typeMap, new DeadCodeAnalyzer(typeMap).Analyze(statements));
        var assembly = Assembly.Load(compiler.SaveToBytes());
        var runtime = assembly.GetType("$Runtime")!;
        var merge = runtime.GetMethod("MergeIntoObject")!
            .CreateDelegate<Action<Dictionary<string, object?>, object?>>();
        var getSymbols = runtime.GetMethod("GetOwnPropertySymbols")!
            .CreateDelegate<Func<object, object>>();
        var storage = (ConditionalWeakTable<object, Dictionary<object, object?>>)runtime
            .GetField("_symbolStorage", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var input = new Dictionary<string, object?> { ["a"] = 1d, ["b"] = 2d, ["c"] = 3d };
        var target = new Dictionary<string, object?>(4);

        Assert.NotSame(getSymbols(input), getSymbols(input));
        Assert.False(storage.TryGetValue(input, out _));
        // Reuse pre-sized storage to isolate copy overhead from the required result allocation.
        for (int i = 0; i < 100; i++) merge(target, input);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) merge(target, input);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
        Assert.Equal(3d, target["c"]);
        Assert.False(storage.TryGetValue(input, out _));
    }
}
