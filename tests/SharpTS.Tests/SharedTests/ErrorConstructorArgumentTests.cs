using SharpTS.Parsing;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class ErrorConstructorArgumentTests
{
    [Theory, ModeData]
    public void LexicalErrorBindingsShadowIntrinsicConstructors(ExecutionMode mode)
    {
        const string source = """
            function invoke(Error: (n: number) => any, AggregateError: any) {
                console.log(Error(42), AggregateError(9));
            }
            invoke((n: number) => "local" + n, (n: number) => "aggregate" + n);
            class Local {
                tag: number;
                constructor(n: number) { this.tag = n; }
            }
            function construct(TypeError: any) { console.log(new TypeError(17).tag); }
            construct(Local);
            console.log(Error("native").message);
            """;
        Assert.Equal("local42 aggregate9\n17\nnative\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void FailedSuperDoesNotPublishPropertiesOnRetry(ExecutionMode mode)
    {
        const string source = """
            class Retry extends AggregateError {
                constructor() {
                    try {
                        super(1 as any, "first", { get cause() { console.log("cause"); return "stale"; } });
                    } catch (e) {
                        super([]);
                    }
                }
            }
            const e: any = new Retry();
            console.log(e.cause, e.message === "", e.errors.length);
            console.log(Object.hasOwn(e, "cause"), Object.hasOwn(e, "message"));
            """;
        Assert.Equal("cause\nundefined true 0\nfalse false\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ImplicitConstructorForwardsClassExpressionParentArguments(ExecutionMode mode)
    {
        const string source = """
            function keep(value: any, context: any) { return value; }
            const Base = class extends AggregateError {};
            @keep
            class Derived extends Base {}
            const e: any = new Derived([1], "message", { cause: "why" });
            console.log(e.message, e.errors[0], e.cause);
            """;
        Assert.Equal("message 1 why\n", TestHarness.Run(source, mode, DecoratorMode.Stage3));
    }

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
