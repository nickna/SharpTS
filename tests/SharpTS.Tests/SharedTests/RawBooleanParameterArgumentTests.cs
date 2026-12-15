using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class RawBooleanParameterArgumentTests
{
    [Theory, ModeData]
    public void AssertedStringReachesOrdinaryAndAsyncBodiesUnchanged(ExecutionMode mode)
    {
        const string source = """
            function regular(value: boolean): boolean { return value; }
            async function side(value: boolean): Promise<boolean> {
                console.log("enter");
                return value;
            }
            console.log(regular(("abc" as any) as boolean));
            side(("abc" as any) as boolean).then((value: any) => console.log(value));
            console.log("after");
            """;
        Assert.Equal("abc\nenter\nafter\nabc\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void RawArgumentsFlowThroughAliasesLocalsAndReturns(ExecutionMode mode)
    {
        const string source = """
            function identity(value: boolean): boolean { return value; }
            function relay(input: boolean): boolean {
                const local = input;
                return identity(local);
            }
            const alias = relay;
            const holder = { call: identity };
            const raw: any = "text";
            const value: boolean = raw;
            console.log(identity(false), alias(value), holder.call((0 as any) as boolean));
            """;
        Assert.Equal("false text 0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void AsyncBodyRunsBeforeResolvingAnAssertedThenable(ExecutionMode mode)
    {
        const string source = """
            async function side(value: boolean): Promise<boolean> {
                console.log("enter");
                return value;
            }
            const thenable: any = {
                get then() {
                    console.log("get");
                    return function (resolve: any) { console.log("then"); resolve("done"); };
                }
            };
            side(thenable as boolean).then((value: any) => console.log(value));
            console.log("after");
            """;
        Assert.Equal("enter\nget\nafter\nthen\ndone\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ConditionalAliasCanReachAnIndirectTarget(ExecutionMode mode)
    {
        const string source = """
            function first(value: boolean): boolean { return value; }
            function second(value: boolean): boolean { return value; }
            const holder = { call: second };
            const alias = false ? first : holder.call;
            console.log(alias(("text" as any) as boolean));
            """;
        Assert.Equal("text\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void BroadCallbackSignatureCanHoldABooleanDeclaration(ExecutionMode mode)
    {
        const string source = """
            function identity(value: boolean): boolean { return value; }
            const holder: { call: (x: any) => any } = { call: identity };
            console.log(holder.call(("text" as any) as boolean));
            """;
        Assert.Equal("text\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReturnAssertionsPreserveActualValues(ExecutionMode mode)
    {
        const string source = """
            function produce(): boolean { return ("abc" as any) as boolean; }
            function identity(value: boolean): boolean { return value; }
            async function choose(flag: boolean): Promise<boolean> {
                return flag ? ("text" as any) as boolean : false;
            }
            console.log(identity(produce()));
            choose(true).then((value: any) => console.log(value));
            """;
        Assert.Equal("abc\ntext\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ConditionalArgumentsPreserveTheSelectedPropertyValue(ExecutionMode mode)
    {
        const string source = """
            function identity(value: boolean): boolean { return value; }
            function nested(value: boolean): boolean { return value; }
            const obj: { flag: boolean } = { flag: "text" as any };
            console.log(identity(true ? obj.flag : false));
            console.log(nested(false ? true : (true ? obj.flag : false)));
            """;
        Assert.Equal("text\ntext\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ShortCircuitAndCommaArgumentsPreservePropertyValues(ExecutionMode mode)
    {
        const string source = """
            function and(value: boolean): boolean { return value; }
            function or(value: boolean): boolean { return value; }
            function last(value: boolean): boolean { return value; }
            const obj: { flag: boolean } = { flag: "text" as any };
            console.log(and(true && obj.flag), or(false || obj.flag), last((false, obj.flag)));
            """;
        Assert.Equal("text text text\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void CoalescingAndAssignmentArgumentsPreservePropertyValues(ExecutionMode mode)
    {
        const string source = """
            function coalesce(value: boolean): boolean { return value; }
            function assign(value: boolean): boolean { return value; }
            function write(value: boolean): boolean { return value; }
            const obj: { flag: boolean } = { flag: "text" as any };
            const target = { flag: true };
            let local = false;
            console.log(coalesce(obj.flag ?? false), assign(local = obj.flag), write(target.flag = obj.flag));
            """;
        Assert.Equal("text text text\n", TestHarness.Run(source, mode));
    }
}
