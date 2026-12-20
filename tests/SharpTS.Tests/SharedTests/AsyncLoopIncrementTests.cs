using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class AsyncLoopIncrementTests
{
    [Theory, ModeData]
    public void Continue_UsesCapturedCounterAfterPendingAwait(ExecutionMode mode)
    {
        const string source = """
            async function run(): Promise<void> {
                let i = 0;
                let release: (value: number) => void = () => {};
                const pending = new Promise<number>(resolve => { release = resolve; });
                Promise.resolve(0).then(() => {
                    i = 3;
                    release(0);
                    console.log("released");
                });
                for (; i < 5; i++) {
                    console.log(i);
                    if (i === 0) {
                        await pending;
                        continue;
                    }
                    break;
                }
            }
            run();
            """;
        Assert.Equal("0\nreleased\n4\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Updates_KeepOriginalAndUpdatedNumberResults(ExecutionMode mode)
    {
        const string source = """
            async function run(): Promise<void> {
                let i: number = -0;
                await Promise.resolve(0);
                console.log(Object.is(i++, -0), ++i, i--, --i, i);
                i = 9007199254740992;
                console.log(i++, i);
            }
            run();
            """;
        Assert.Equal("true 2 2 0 0\n9007199254740992 9007199254740992\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ReassignedCounter_ConvertsOnceAndKeepsBigIntAndSymbolSemantics(ExecutionMode mode)
    {
        const string source = """
            async function run(): Promise<void> {
                let i: any = 0;
                for (; i < 3; i++) {
                    await Promise.resolve(0);
                    console.log(i);
                    if (i === 1) i = { valueOf() { console.log("convert"); return 1; } };
                }
                i = 4n;
                console.log(i++ === 4n, i === 5n);
                i = Symbol("counter");
                i++;
            }
            run().catch((e: any) => console.log(e.name));
            """;
        Assert.Equal("0\n1\nconvert\n2\ntrue true\nTypeError\n", TestHarness.Run(source, mode));
    }
}
