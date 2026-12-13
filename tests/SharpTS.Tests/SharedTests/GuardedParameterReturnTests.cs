using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class GuardedParameterReturnTests
{
    [Theory, ModeData]
    public void ParameterReturnsRespectArgumentsAndNestedFunctionBindings(ExecutionMode mode)
    {
        const string source = """
            function identity(arguments: any): any { return arguments; }
            function mask(value: any): any {
                if (value < 1) {
                    function value() { return "local"; }
                    return value;
                }
                return value;
            }
            function observed(value: any): any {
                if (value <= 1) return value;
                return arguments[0];
            }
            console.log(identity("parameter"), mask(0)(), mask(2), observed(5));
            """;
        Assert.Equal("parameter local 2 5\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void NumericGuardsRetainCoercionsClosuresAndParameterInitializers(ExecutionMode mode)
    {
        const string source = """
            let calls: number = 0;
            function select(n: any): any {
                if (n <= 1) return n;
                return () => ++n;
            }
            function defaults(n = ++calls): number { return n; }
            const obj: any = { valueOf() { calls++; return 1; } };
            console.log(select(obj) === obj, calls, defaults(), calls);
            const a = select(2);
            const b = select(4);
            console.log(a(), b(), a(), 1 / select(-0), select(NaN)());
            """;
        Assert.Equal("true 1 2 2\n3 5 4 -Infinity NaN\n", TestHarness.Run(source, mode));
    }
}
