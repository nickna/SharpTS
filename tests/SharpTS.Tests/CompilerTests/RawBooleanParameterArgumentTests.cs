using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

[Collection("CompilationService")]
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

    [Fact]
    public void UnrelatedDynamicCallPreservesNativeBooleanSlots()
    {
        var assembly = StableNumericHotPathTests.Compile("""
            function regular(value: boolean): boolean { return value; }
            async function flip(value: boolean): Promise<boolean> { return !value; }
            function mixed(value: boolean): boolean { return value; }
            console.log(regular(true), mixed(false), mixed(("raw" as any) as boolean));
            flip(false).then((value: any) => console.log(value));
            """);
        var mixed = StableNumericHotPathTests.FindFunction(assembly, "mixed");
        Assert.Equal(typeof(object), mixed.GetParameters().Single().ParameterType);
        Assert.Equal(typeof(object), mixed.ReturnType);
        foreach (var (name, input) in new[] { ("regular", true), ("$asyncCore$flip", false) })
        {
            var method = StableNumericHotPathTests.FindFunction(assembly, name);
            Assert.Equal(typeof(bool), method.GetParameters().Single().ParameterType);
            Assert.Equal(typeof(bool), method.ReturnType);
            Assert.True(method.CreateDelegate<Func<bool, bool>>()(input));
        }
    }
}
