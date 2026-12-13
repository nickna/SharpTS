using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class NumericIterationBehaviorTests
{
    [Theory, ModeData]
    public void GeneratorCanChangeBothOperandsBetweenYields(ExecutionMode mode)
    {
        const string source = """
            function consume(): any {
                let total: any = 1;
                function* values(): Generator<any> {
                    yield 2;
                    console.log(total);
                    total = 10;
                    yield 3;
                    yield "x";
                    yield 4;
                }
                for (const item of values()) total = total + item;
                return total;
            }
            console.log(consume());
            """;
        Assert.Equal("3\n13x4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void AssertedConstantUpdateStillThrowsAndClosesTheGenerator(ExecutionMode mode)
    {
        const string source = """
            function* values() {
                try { yield 1; yield 2; }
                finally { console.log("closed"); }
            }
            function consume() {
                const total: number = 0;
                for (const item of values()) (total as number) = total + item;
            }
            try { consume(); } catch (error) { console.log(error instanceof TypeError); }
            """;
        Assert.Equal("closed\ntrue\n", TestHarness.Run(source, mode));
    }
}
