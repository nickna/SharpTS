using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

/// <summary>Observable parity coverage for the #1481 compiled backing-storage specialization.</summary>
public sealed class TypedArrayBackingHoistParityTests
{
    [Theory, ModeData]
    public void CounterAssignmentsPreserveSignedZeroBeforeElementConversion(ExecutionMode mode)
    {
        const string source = """
            function exercise() {
                const data = new Int32Array(2);
                for (let i = 0; i < 2; i++) {
                    const left = (data[i] = i * -1);
                    const right = (data[i] = -1 * i);
                    const nested = (data[i] = (i - 1) * i);
                    const positive = (data[i] = i * 3);
                    console.log(1 / left, 1 / right, 1 / nested, positive, data[i]);
                }
                for (let j = -2; j < 0; j++) {
                    const invalid = (data[j] = j % 2);
                    console.log(1 / invalid, data[0]);
                }
            }
            exercise();
            """;
        Assert.Equal("-Infinity -Infinity -Infinity 0 0\n-1 -1 Infinity 3 3\n-Infinity 0\n-1 0\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ExactNumericLoops_PreserveNarrowingAndAccumulation(ExecutionMode mode)
    {
        const string source = """
            function exercise(n: number): number {
                const ints = new Int32Array(n);
                const floats = new Float64Array(n);
                for (let i: number = 0; i < n; i++) {
                    ints[i] = i * 3.75;
                    floats[i] = i * 0.5;
                }
                for (let i: number = 0; i < n; i++) floats[i] += ints[i];
                let sum: number = 0;
                for (let i: number = 0; i < ints.length; i++) {
                    sum = sum + ints[i] + floats[i];
                }
                return sum;
            }
            console.log(exercise(6));
            """;

        Assert.Equal("115.5\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void AliasedView_RemainsObservableThroughFallback(ExecutionMode mode)
    {
        const string source = """
            const original = new Uint8Array(4);
            const alias = original.subarray(1, 3);
            for (let i: number = 0; i < original.length; i++) original[i] = i * 10 + 1;
            console.log(alias[0]);
            console.log(alias[1]);
            alias[0] = 99;
            console.log(original[1]);
            """;

        Assert.Equal("11\n21\n99\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ExactInt32Stencil_PreservesIntegralWriteAndReadSemantics(ExecutionMode mode)
    {
        const string source = """
            function stencil(n: number): number {
                const data = new Int32Array(n);
                for (let i: number = 0; i < n; i++) data[i] = i * 3 - (i % 7);
                let sum: number = 0;
                for (let i: number = 1; i < n - 1; i++) {
                    sum = sum + (data[i - 1] - 2 * data[i] + data[i + 1]);
                }
                return sum;
            }
            console.log(stencil(8));
            """;

        Assert.Equal("7\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ExactInt32Stencil_BoundsChecksMatchIndexedAccess(ExecutionMode mode)
    {
        const string source = """
            function faults(action: () => number): boolean {
                try {
                    action();
                    return false;
                } catch {
                    return true;
                }
            }

            function reduction(length: number, initial: number, bound: number): number {
                const data = new Int32Array(length);
                let sum: number = initial;
                for (let i: number = 1; i < bound - 1; i++) {
                    sum = sum + (data[i - 1] - 2 * data[i] + data[i + 1]);
                }
                return sum;
            }

            function leftEdge(): number {
                const data = new Int32Array(3);
                let sum: number = 0;
                for (let i: number = 0; i < 1; i++) {
                    sum = sum + (data[i - 1] - 2 * data[i] + data[i + 1]);
                }
                return sum;
            }

            function rightEdge(): number {
                const data = new Int32Array(3);
                let sum: number = 0;
                for (let i: number = 2; i < 3; i++) {
                    sum = sum + (data[i - 1] - 2 * data[i] + data[i + 1]);
                }
                return sum;
            }

            function valid(): number {
                const data = new Int32Array(3);
                data[0] = 1;
                data[1] = 4;
                data[2] = 9;
                let sum: number = 0;
                for (let i: number = 1; i < 2; i++) {
                    sum = sum + (data[i - 1] - 2 * data[i] + data[i + 1]);
                }
                return sum;
            }

            console.log(faults(() => reduction(0, 0, 3)));
            console.log(faults(() => reduction(1, 0, 3)));
            console.log(faults(() => reduction(2, 0, 3)));
            console.log(faults(() => reduction(0, 0.5, 3)));
            console.log(faults(() => reduction(1, 0.5, 3)));
            console.log(faults(() => reduction(2, 0.5, 3)));
            console.log(faults(leftEdge));
            console.log(faults(rightEdge));
            console.log(valid());
            """;

        Assert.Equal(
            "false\nfalse\nfalse\nfalse\nfalse\nfalse\nfalse\nfalse\n2\n",
            TestHarness.Run(source, mode));
    }
}
