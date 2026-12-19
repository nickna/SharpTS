using SharpTS.DebugAdapter.Adapter;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class SmallLexicalScopeTests
{
    [Theory]
    [InlineData("const [left, right] = pair; sum = sum + left + right;")]
    [InlineData("const left = pair[0]; const right = pair[1]; sum = sum + left + right;")]
    [InlineData("const p = pair; const left = p[0]; const right = p[1]; sum = sum + left + right;")]
    [InlineData("const p = pair; sum = sum + p[0] + p[1];")]
    public void FreshSlotsAvoidPerIterationDictionaries(string body)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow($$"""
            function run(n: number) {
                const pair = [1, 2];
                let sum = 0;
                for (let i = 0; i < n; i++) {
                    {{body}}
                }
                return sum;
            }
            run;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var run = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] arguments = [RuntimeValue.FromNumber(1_000)];
        long bytes = AllocationTestHelper.MeasureRunAllocations(
            () => run.CallV2(interpreter, arguments).AsNumber(), 3_000).Min();
        // The original dictionary-backed scope allocated 632 bytes per trip.
        Assert.True(bytes < 420_000, $"Allocated {bytes} bytes in 1,000 iterations");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DestructuredLocalsShadowFromEntryAndRemainDistinctAfterCapture(bool resolve)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function outcome(fn: any) {
                try { return fn(); } catch (e: any) { return e.name; }
            }
            function run() {
                const left = 99;
                const right = 98;
                const results: any[] = [];
                for (let i = 0; i < 2; i++) {
                    results.push(outcome(() => right));
                    let [left, right] = [i, i + 10];
                    results.push(() => left + right);
                    left += 3;
                    eval("right += 4");
                }
                return [results[0], results[1](), results[2], results[3](), left, right].join(",");
            }
            run();
            """);
        if (resolve) new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal("ReferenceError,17,ReferenceError,19,99,98", interpreter.InterpretRepl(statements));
    }

    [Fact]
    public void InitializersPreserveHolesDefaultsIteratorsAndAbruptGetters()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            const log: any[] = [];
            const left = 99;
            const sparse = [, 5];
            { const [value = 3] = sparse; log.push(value); }
            try { { const [left = left] = sparse; } } catch (e) { log.push(e.name); }
            const pair: any = [1, 2];
            pair[Symbol.iterator] = function*() { yield 6; yield 7; };
            { const [left, right] = pair; log.push(left, right); }
            const source = {
                get left() { log.push("first"); return 1; },
                get right() { throw "stop"; }
            };
            try { { const {left, right} = source; log.push("unreachable"); } }
            catch (e) { log.push(e, left); }
            log.join(",");
            """);
        new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal("3,ReferenceError,6,7,first,stop,99", interpreter.InterpretRepl(statements));
    }

    [Fact]
    public void DebuggerSeesBothSlotsBeforeAndAfterInitialization()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var observations = new List<string>();
        interpreter.Environment.Define("inspect", BuiltInMethod.CreateV2("inspect", 0, (runtime, _, _) =>
        {
            var scope = new DebugScopeHandle(runtime.Environment);
            foreach (var item in DebugValueInspector.EnumerateChildren(scope, 0, null))
                if (item.Name is "left" or "right") observations.Add($"{item.Name}={item.Value}");
            return RuntimeValue.Undefined;
        }));
        var statements = TestHarness.ParseOrThrow("{ inspect(); const [left, right] = [1, 2]; inspect(); }");
        new VariableResolver(interpreter).Resolve(statements);
        interpreter.InterpretRepl(statements);
        Assert.Equal(["left=<uninitialized>", "right=<uninitialized>", "left=1", "right=2"], observations);
    }

    [Theory]
    [InlineData("const [a, b, c] = values;")]
    [InlineData("const [a, [b]] = values;")]
    [InlineData("var [a, b] = values;")]
    [InlineData("const [a, b] = values; function read() { return a; }")]
    public void UnsupportedBlocksKeepFullDeclarationPreparation(string body)
    {
        // The parser can hoist var declarations ahead of the block.
        var block = Assert.Single(TestHarness.ParseOrThrow($"{{ {body} }}").OfType<Stmt.Block>());
        Assert.Null(LexicalDeclarationBindings.GetSmallLayout(block));
    }
}
