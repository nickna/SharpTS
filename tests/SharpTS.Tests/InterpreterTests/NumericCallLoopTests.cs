using SharpTS.Execution;
using SharpTS.Modules;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class NumericCallLoopTests
{
    // A cancellable interpreter always uses ordinary dispatch. Exercise the
    // same resolved function on both paths without the shared harness timeout.
    private static object? Run(string body, bool ordinary)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        using var cancellation = new CancellationTokenSource();
        if (ordinary) interpreter.SetWorkerTerminationToken(cancellation.Token);
        var statements = TestHarness.ParseOrThrow($$"""
            function count(n: number): number {
                if (n <= 1) return n;
                return count(n - 1) + count(n - 2);
            }
            function run(limit: number) {
                count(4);
                {{body}}
            }
            run(4);
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal(!ordinary, interpreter.CanOmitSynchronousScope);
        return interpreter.InterpretRepl(statements);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectAndForwardedCallsKeepAdditionOrderAndCurrentInput(bool ordinary)
    {
        Assert.Equal("4,16,36,9007199254740992", Run("""
            const f = count;
            let x = 4;
            const read = () => f(x);
            let sum = 0;
            for (let i = 0; i < limit; i++) sum += f(i);
            const first = sum;
            for (let i = 0; i < limit; i++) { sum = sum + read(); }
            const second = sum;
            x = 5;
            for (let i = 0; i < 4; i++) sum += read();
            const third = sum;
            x = 1;
            sum = 9007199254740992;
            for (let i = 0; i < limit; i++) sum = sum + f(x);
            return [first, second, third, sum].join(",");
            """, ordinary));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AccumulatorAndLimitRemainLiveAcrossCalls(bool ordinary)
    {
        Assert.Equal("10,10,1", Run("""
            let sum = 2;
            const f = count;
            const read = () => f(sum);
            for (let i = 0; i < limit - 1; i++) sum = sum + read();
            const first = sum;
            sum = 2;
            for (let i = 0; i < 3; i++) sum += f(sum);
            const second = sum;
            let calls = 0;
            const change = () => { limit = 0; return ++calls; };
            for (let i = 0; i < limit; i++) sum = sum + change();
            return [first, second, calls].join(",");
            """, ordinary));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplacingARecursiveAliasInvalidatesTheLoopTarget(bool ordinary)
    {
        Assert.Equal("8,4", Run("""
            function product(n: number): number {
                if (n <= 1) return 1;
                return n * alias(n - 1);
            }
            let alias = product;
            let x = 2;
            const read = () => product(x);
            read();
            let calls = 0;
            alias = (n: number) => { ++calls; return 1; };
            let sum = 0;
            for (let i = 0; i < limit; i++) sum += read();
            return [sum, calls].join(",");
            """, ordinary));
    }

    [Fact]
    public void StackLimitPublishesOnlyCompletedIterations()
    {
        Assert.Equal(4d, Run("""
            function grow(n: number): number {
                if (n <= 1) return n;
                return n + grow(n + 1);
            }
            try { grow(2); } catch {}
            let sum = 3;
            try {
                for (let i = 0; i < limit; i++) sum += grow(i);
            } catch (error) { return sum; }
            return -1;
            """, false));
    }

    [Fact]
    public void ForwardingUsesTheCurrentExportAcrossLoops()
    {
        var producer = Path.GetFullPath("producer.ts");
        var entry = Path.GetFullPath("main.ts");
        var resolver = new ModuleResolver(entry, new Dictionary<string, string>
        {
            [producer] = """
                export function product(n: number): number {
                    if (n <= 1) return 1;
                    return n * product(n - 1);
                }
                export function replace() { product = (n: number) => n + 1; }
                """,
            [entry] = """
                import { product as f, replace } from "./producer";
                function run(fn: () => number, n: number) {
                    let sum = 0;
                    for (let i = 0; i < n; i++) sum = sum + fn();
                    return sum;
                }
                const x = 4;
                const read = () => f(x);
                read();
                console.log(run(read, 3));
                replace();
                console.log(run(read, 3));
                """
        });
        var modules = resolver.GetModulesInOrder(resolver.LoadModule(entry));
        using var output = new StringWriter();
        using var interpreter = new Interpreter(output, TextWriter.Null);
        var variables = new VariableResolver(interpreter);
        foreach (var module in modules) variables.Resolve(module.Statements);
        interpreter.InterpretModules(modules, resolver);
        Assert.Equal("72\n15\n", output.ToString().ReplaceLineEndings("\n"));
    }
}
