using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public class BoundedNumericRestTests
{
    [Theory, ModeData]
    public void OffsetSelection_EvaluatesEveryArgumentOnceInOrder(ExecutionMode mode)
    {
        const string source = """
            let trace = "";
            function mark(x: number): number { trace = trace + x; return x; }
            function add4(start: number, ...v: number[]): number {
                return v[start] + v[start + 1] + v[start + 2] + v[start + 3];
            }
            function run(): number {
                let sum = 0.5;
                for (let i = 0; i < 2; i++) {
                    const value = add4(i % 2, mark(1), mark(2), mark(3), mark(4), mark(5));
                    console.log(value);
                    sum += value;
                }
                return sum;
            }
            console.log(run(), trace);
            """;
        Assert.Equal("10\n14\n24.5 1234512345\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NegativeFractionalAndMissingIndices_KeepOrdinaryReads(ExecutionMode mode)
    {
        const string source = """
            function pair(k: number, ...v: number[]): number { return v[k] + v[k + 1]; }
            function run(): void {
                for (let a = -1; a < 1; a++) console.log(pair(a % 2, 1, 2, 3));
                for (let b = 0.5; b < 1; b++) console.log(pair(b % 2, 1, 2, 3));
                for (let i = 0; i < 2; i++) console.log(pair(i % 2, 1, 2));
            }
            run();
            """;
        Assert.Equal("NaN\n3\nNaN\n3\nNaN\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReassignedCounters_DoNotProveAnOffset(ExecutionMode mode)
    {
        const string source = """
            function pair(k: number, ...v: number[]): number { return v[k] + v[k + 1]; }
            function run(): void {
                for (let i = 0; i < 2; i++) {
                    i ||= -1;
                    console.log(i, pair(i % 2, 1, 2, 3));
                    break;
                }
                for (let j = 0; j < 2; j++) {
                    for (j of [0.5]) {}
                    console.log(j, pair(j % 2, 1, 2, 3));
                    break;
                }
                for (let key: any = 0; key < 2; key++) {
                    for (key in { "-1": true }) {}
                    console.log(typeof key, pair(key % 2, 1, 2, 3));
                    break;
                }
            }
            run();
            """;
        Assert.Equal("-1 NaN\n0.5 NaN\nstring NaN\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ForeignValuesMutationAndEscape_RetainArraySemantics(ExecutionMode mode)
    {
        const string source = """
            function pair(k: number, ...v: number[]): number { return v[k] + v[k + 1]; }
            function change(k: number, ...v: number[]): number { v[k] += 10; return v[k]; }
            function expose(k: number, ...v: number[]): number[] { return v; }
            function run(x: number): void {
                for (let i = 0; i < 2; i++) {
                    const a = expose(i % 2, 1, 2);
                    const b = expose(i % 2, 1, 2);
                    a[0] = 9;
                    console.log(pair(i % 2, x, 2, 3), change(i % 2, 1, 2), b[0], a === b);
                }
            }
            run("x" as any);
            """;
        Assert.Equal("x2 11 1 false\n5 12 1 false\n", TestHarness.Run(source, mode));
    }
}
