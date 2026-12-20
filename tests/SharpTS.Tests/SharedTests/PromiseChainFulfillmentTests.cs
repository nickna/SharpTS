using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class PromiseChainFulfillmentTests
{
    internal const string DynamicSeed = """
        async function add(seed: any): Promise<number> {
            let chain: Promise<number> = Promise.resolve(seed);
            for (let i: number = 0; i < 3; i++) {
                chain = chain.then((sum: number): number => sum + i);
            }
            return await chain;
        }
        async function main(): Promise<void> {
            console.log(await add("s"));
            console.log(await add(4));
            console.log(await add({ then: (resolve: any) => resolve("x") }));
        }
        main();
        """;

    [Theory, ModeData]
    public void UnprovenSeed_PreservesRawValuesAcrossNumericLoopCaptures(ExecutionMode mode)
    {
        Assert.Equal("s012\n7\nx012\n", TestHarness.Run(DynamicSeed, mode));
    }

    internal const string ReplacedBinding = """
        async function shadow(chain: Promise<number>): Promise<number> {
            { let chain: Promise<number> = Promise.resolve(0); }
            chain = chain.then((v: number): number => v + 1);
            return await chain;
        }
        async function replace(raw: Promise<number>): Promise<number> {
            let chain: Promise<number> = Promise.resolve(0);
            for (chain of [raw]) {}
            chain = chain.then((v: number): number => v + 1);
            return await chain;
        }
        async function parameter(chain: Promise<number>): Promise<number> {
            chain = chain.then((v: number): number => v + 1, (_: any): number => 42);
            return await chain;
        }
        async function main(): Promise<void> {
            const s: any = "s";
            console.log(await shadow(Promise.resolve(s)));
            console.log(await replace(Promise.resolve(s)));
            console.log(await parameter(Promise.resolve(s)));
            console.log(await parameter(Promise.reject("failure")));
        }
        main();
        """;

    [Theory, ModeData]
    public void ReplacedAndShadowedPromiseSeeds_KeepRawFulfillments(ExecutionMode mode)
    {
        Assert.Equal("s1\ns1\ns1\n42\n", TestHarness.Run(ReplacedBinding, mode));
    }

    internal const string ShadowedPromise = """
        async function shadow(Promise: any): Promise<number> {
            let chain: Promise<number> = Promise.resolve(0);
            for (let i: number = 0; i < 3; i++) {
                chain = chain.then((sum: number): number => sum + i);
            }
            return await chain;
        }
        shadow({ resolve: (_: number) => Promise.resolve("s") })
            .then((value: any) => console.log(value));
        """;

    [Theory, ModeData]
    public void ShadowedResolve_LiteralArgumentDoesNotProveNumericFulfillment(ExecutionMode mode)
    {
        Assert.Equal("s012\n", TestHarness.Run(ShadowedPromise, mode));
    }

    internal const string LaterThenable = """
        const raw: any = 42;
        console.log(-raw);
        async function mixed(emit: any): Promise<number> {
            let chain: Promise<number> = Promise.resolve(0);
            for (let i: number = 0; i < 3; i++) {
                chain = chain.then((sum: number): number => sum + i);
                chain = chain.then((sum: number): number => emit(sum));
            }
            return await chain;
        }
        const wrap = (n: any): any => ({ then: (yes: any) => yes(n + "!") });
        mixed(wrap).then((value: any) => console.log(value));
        """;

    [Theory, ModeData]
    public void LaterThenableResult_PreventsNarrowingOnLoopBackEdge(ExecutionMode mode)
    {
        Assert.Equal("-42\n0!1!2!\n", TestHarness.Run(LaterThenable, mode));
    }

    internal const string ConstructorCallee = """
        const raw: any = 42;
        console.log(-raw);
        class C {}
        async function f() {
            let chain: Promise<number> = Promise.resolve(0);
            new ((chain = Promise.resolve("s" as any)), C)();
            for (let i: number = 0; i < 2; i++) {
                chain = chain.then((v: number): number => v + i);
            }
            console.log(await chain);
        }
        f();
        """;

    [Theory, ModeData]
    public void AssignmentInConstructorCallee_ReplacesNumericSeedBeforeLoop(ExecutionMode mode)
    {
        Assert.Equal("-42\ns01\n", TestHarness.Run(ConstructorCallee, mode));
    }

    [Theory]
    [InlineData("i = i + 1")]
    [InlineData("++i")]
    public void ConstructorCalleeUpdatesTheLiveIterationBinding(string update)
    {
        string source = $$"""
            class C {}
            async function run(): Promise<void> {
                let chain: Promise<number> = Promise.resolve(1);
                for (let i: number = 0; i < 4; i++) {
                    chain = chain.then((value: number): number => value + i);
                    new (({{update}}), C)();
                }
                console.log(await chain);
            }
            run();
            """;
        var (errors, output) = TestHarness.CompileVerifyAndRun(source);
        Assert.Empty(errors);
        // The two handlers observe 1 and 3 after the writes in their iterations.
        Assert.Equal("5\n", output);
        Assert.Equal(output, TestHarness.Run(source, ExecutionMode.Interpreted));
    }
}
