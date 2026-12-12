using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class SingleParameterActivationTests
{
    [Theory, ModeData]
    public void ZeroArgumentCallsRetainTheirOwnReceiverAfterReturning(ExecutionMode mode)
    {
        const string source = """
            function capture(this: any): any {
                return () => this.tag;
            }
            const first = capture.call({ tag: "a" });
            const second = capture.call({ tag: "b" });
            console.log(first(), second(), first());
            """;
        Assert.Equal("a b a\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void VarRedeclarationSharesTheParameterOnlyWithinItsOwnCall(ExecutionMode mode)
    {
        const string source = """
            function capture(value: any): any {
                var value;
                var initial = value;
                return () => initial + ":" + (++value);
            }
            const first = capture(2);
            const second = capture(7);
            console.log(first(), second(), first());
            """;
        Assert.Equal("2:3 7:8 2:4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void EscapingCallsKeepIndependentParameterAndReceiverBindings(ExecutionMode mode)
    {
        const string source = """
            function make(this: any, value: number): any {
                let step: number = 1;
                return () => {
                    value = value + step;
                    return this.name + value;
                };
            }
            const a = make.call({ name: "a" }, 3);
            const b = make.call({ name: "b" }, 10);
            console.log(a(), b(), a());
            """;
        Assert.Equal("a4 b11 a5\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MissingArgumentsAndRecursiveWritesStayLocal(ExecutionMode mode)
    {
        const string source = """
            function collect(n?: number): string {
                if (n === undefined) return "end";
                if (n === 0) return collect();
                const inner = collect(n - 1);
                n++;
                return inner + "/" + n;
            }
            console.log(collect(3));
            """;
        Assert.Equal("end/2/3/4\n", TestHarness.Run(source, mode));
    }
}
