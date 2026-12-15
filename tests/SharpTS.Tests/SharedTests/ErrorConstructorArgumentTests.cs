using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class ErrorConstructorArgumentTests
{
    [Theory, ModeData]
    public void ErrorConstructorsReadInheritedCauseOnce(ExecutionMode mode)
    {
        const string source = """
            const options = Object.create({
                get cause() { console.log("cause"); return "inherited"; }
            });
            console.log(new Error("single", options).cause);
            console.log(AggregateError([], "many", options).cause);
            """;
        Assert.Equal("cause\ninherited\ncause\ninherited\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ErrorConstructorsExpandSpreadArgumentsForCallsAndNew(ExecutionMode mode)
    {
        const string source = """
            const args: any = [[1, 2], "two", { cause: "why" }];
            const a = new AggregateError(...args);
            const b = AggregateError(...args);
            console.log(a.message, a.errors[1], a.cause);
            console.log(b.message, b.errors[1], b.cause);
            const single: any = ["one", { cause: "first" }];
            console.log(Error(...single).message, new Error(...single).cause);
            """;
        Assert.Equal("two 2 why\ntwo 2 why\none first\n", TestHarness.Run(source, mode));
    }
}
