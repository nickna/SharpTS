using System.Reflection;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class PackedNumericOverwriteTests
{
    private const string Fill = """
        "use strict";
        function fill(a: number[], n: number): void {
            for (let i = 0; i < n; i++) a[i] = i * 3;
        }

        """;

    [Fact]
    public void ReusesTheDensePrefixAboveTheReservationCap()
    {
        const string source = Fill + """
            function input(): number[] {
                const values: number[] = [];
                values.push(-1);
                return values;
            }
            """;
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var assembly = Compile(source);
        var method = FindFunction(assembly, "fill");
        var code = ReadInstructions(method).ToArray();
        int guard = Array.FindIndex(code, i => i.Operand?.Name == "get_NumericCount");
        int reserve = Array.FindIndex(code, i => i.Operand?.Name == "EnsureDoubleCapacity");
        int kernel = Array.FindIndex(code, i => i.Operand?.Name == "FillScaledIndices");
        Assert.True(guard >= 0 && reserve > guard && kernel > reserve);

        var fill = method.CreateDelegate<Action<object, double>>();
        var values = FindFunction(assembly, "input").Invoke(null, null)!;
        var store = values.GetType().GetField("_numStore", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var initial = Assert.IsType<double[]>(store.GetValue(values));
        var cancelled = assembly.GetType("$Runtime")!.GetField("_cancelRequested")!;
        cancelled.SetValue(null, true);
        try
        {
            // Growth above the cap must reach the first poll without reserving.
            Assert.Throws<OperationCanceledException>(() => fill(values, 1_000_001));
            Assert.Throws<OperationCanceledException>(() => fill(values, double.PositiveInfinity));
            Assert.Same(initial, store.GetValue(values));
            Assert.Equal(-1d, initial[0]);
        }
        finally { cancelled.SetValue(null, false); }

        fill(values, 1_000_002);
        var dense = Assert.IsType<double[]>(store.GetValue(values));
        dense[999_999] = dense[1_000_000] = dense[1_000_001] = -1d;
        fill(values, 1_000_000);
        Assert.Equal(2_999_997d, dense[999_999]);
        Assert.Equal(-1d, dense[1_000_000]);
        fill(values, Math.BitIncrement(1_000_000d));
        Assert.Same(dense, store.GetValue(values));
        Assert.Equal(3_000_000d, dense[1_000_000]);
        Assert.Equal(-1d, dense[1_000_001]);
    }

    [Fact]
    public void PackedKernelsUseTheActualParameterBindingWhenAnotherFunctionCapturesItsNamesake()
    {
        const string source = Fill + """
            function unrelated(a: number[]) { return () => a[0]; }
            function sumPrefix(a: number[], n: number): number {
                let sum = 0;
                for (let i = 0; i < n; i++) sum = sum + a[i];
                return sum;
            }
            function captured(a: number[], n: number): number {
                const read = () => a[1];
                for (let i = 0; i < n; i++) a[i] = i * 3;
                return read();
            }
            const data: number[] = [];
            fill(data, 3);
            console.log(sumPrefix(data, 3), unrelated([7])(), captured([], 2));
            """;
        var assembly = Compile(source);
        Assert.Contains(ReadInstructions(FindFunction(assembly, "fill")),
            i => i.Operand?.Name == "FillScaledIndices");
        Assert.Contains(ReadInstructions(FindFunction(assembly, "sumPrefix")),
            i => i.Operand?.Name == "TrySumDoublePrefix");
        Assert.DoesNotContain(ReadInstructions(FindFunction(assembly, "captured")),
            i => i.Operand?.Name == "FillScaledIndices");
        var (errors, output) = TestHarness.CompileVerifyAndRun(source);
        Assert.Empty(errors);
        Assert.Equal("9 7 3\n", output);
    }

    [Fact]
    public void StrictWritesToFrozenHolesAndReadOnlyElementsStillThrow()
    {
        const string source = Fill + """
            const hole: number[] = [];
            hole[1] = 7;
            Object.freeze(hole);
            const locked: number[] = [8];
            Object.defineProperty(locked, "0", { writable: false });
            try { fill(hole, 1000001); } catch (e) { console.log(e instanceof TypeError); }
            try { fill(locked, 1000001); } catch (e) { console.log(e instanceof TypeError); }
            console.log(0 in hole, hole[1], locked[0]);
            """;
        Assert.Equal("true\ntrue\nfalse 7 8\n", TestHarness.RunCompiled(source));
    }
}
