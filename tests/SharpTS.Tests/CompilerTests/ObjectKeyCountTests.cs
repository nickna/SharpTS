using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class ObjectKeyCountTests
{
    [Fact]
    public void AddedPropertyKeepsNativeCountAndConstantLoopAllocation()
    {
        var method = FindFunction(Compile("""
            function countAdded(n: number): number {
                const record: any = { first: 1, second: 2 };
                record.third = 3;
                let total: number = 0;
                for (let i = 0; i < n; i++) {
                    const keys: string[] = Object.keys(record);
                    total = total + keys.length;
                }
                return total;
            }
            """), "countAdded");
        var instructions = ReadInstructions(method).ToArray();
        Assert.Contains(instructions, i => i.Operand is MethodBase { Name: "HasPropertyDescriptors" });
        Assert.Contains(instructions, i => i.Operand is MethodBase { Name: "GetKeys" });
        Assert.DoesNotContain(instructions, i => i.Operand is MethodBase { Name: "GetLength" or "Add" });
        Assert.Contains(instructions, i => i.OpCode == OpCodes.Add);
        var count = method.CreateDelegate<Func<double, double>>();
        Assert.Equal(30_000, count(10_000));
        long start = GC.GetAllocatedBytesForCurrentThread();
        double result = count(100_000);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(300_000, result);
        Assert.True(bytes < 4096, $"Allocated {bytes} bytes for 100,000 key counts.");
    }

    [Theory, ModeData]
    public void CountSnapshotsBeforeChangesAndRechecksEnumerableDescriptors(ExecutionMode mode)
    {
        const string source = """
            function read(record: any): number {
                const before = Object.keys(record);
                record.third = 3;
                const after = Object.keys(record);
                return before.length * 10 + after.length;
            }
            const target: any = { first: 1, second: 2 };
            console.log(read(target));
            Reflect.defineProperty(target, "second", { enumerable: false });
            console.log(read(target));
            delete target.first;
            console.log(read(target));
            try { read(null); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("23\n22\n11\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void AccessorsAndProxyTrapsKeepEnumerationEffects(ExecutionMode mode)
    {
        const string source = """
            function count(target: any): number {
                let total: number = 0;
                for (let i = 0; i < 3; i++) {
                    const keys = Object.keys(target);
                    total = total + keys.length;
                }
                return total;
            }
            let reads = 0;
            const data: any = { x: 1, get y() { reads++; return 2; } };
            console.log(count(data), reads);
            let traps = 0;
            const proxy: any = new Proxy({ x: 1, y: 2 }, {
                ownKeys(t: any): string[] { traps++; return traps === 2 ? ["x"] : ["y", "x"]; }
            });
            console.log(count(proxy), traps);
            """;
        Assert.Equal("6 0\n5 3\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void EscapesRetainFreshOrderedMutableArraysAndShadowedLocals(ExecutionMode mode)
    {
        const string source = """
            function run(target: any) {
                const keys = Object.keys(target);
                const other = Object.keys(target);
                const alias = keys;
                alias.push("late");
                { const keys = Object.keys(target); console.log(keys.length + 2); }
                console.log(keys === other, keys.length + other.length, other.join(","));
            }
            run({ b: 0, 9: 1, a: 2, 1: 3 });
            """;
        Assert.Equal("6\nfalse 9 1,9,b,a\n", TestHarness.Run(source, mode));
    }

    [Theory]
    [InlineData("", "const owner: any = Object; owner.keys = () => [\"changed\"];")]
    [InlineData("", "const Object: any = { keys() { return [\"custom\"]; } };")]
    [InlineData(", Object: any", "")]
    public void EscapedOrShadowedBuiltinDoesNotUseKeyCount(string parameters, string setup)
    {
        var method = FindFunction(Compile($$"""
            function count(target: any{{parameters}}): number {
                {{setup}}
                const keys: string[] = Object.keys(target);
                return keys.length;
            }
            """), "count");
        Assert.DoesNotContain(ReadInstructions(method), i => i.Operand is MethodBase { Name: "HasPropertyDescriptors" });
    }

    [Theory, ModeData]
    public void NestedReadersAndAssertedWritesRetainCapturedArray(ExecutionMode mode)
    {
        const string source = """
            function nested(target: any): number {
                const keys = Object.keys(target);
                function read(): number { return keys.length; }
                return read() + keys.length;
            }
            function attemptedWrite(target: any): number {
                const keys = Object.keys(target);
                const replace = () => { (keys as any) = []; };
                try { replace(); } catch (e) { console.log(e instanceof TypeError); }
                return keys.length;
            }
            console.log(nested({ a: 1, b: 2 }));
            console.log(attemptedWrite({ a: 1, b: 2 }));
            """;
        Assert.Equal("4\ntrue\n2\n", TestHarness.Run(source, mode));
    }
}
