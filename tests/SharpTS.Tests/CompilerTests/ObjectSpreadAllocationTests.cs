using System.Reflection;
using System.Runtime.CompilerServices;
using SharpTS.Compilation;
using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public class ObjectSpreadAllocationTests
{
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
