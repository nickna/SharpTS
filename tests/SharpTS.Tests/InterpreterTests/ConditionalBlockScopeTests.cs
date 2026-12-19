using SharpTS.DebugAdapter.Adapter;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Types;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.InterpreterTests;

public sealed class ConditionalBlockScopeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NestedDispatchAllocatesOnlyTheRequiredScope(bool hasBinding)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow($$"""
            function run(n: number) {
                let sum = 0;
                let i = 0;
                while (i < n) {
                    {{(hasBinding ? "const c = i;" : "")}}
                    if (i === 0) { sum = sum + 1; }
                    else if (i === 1) { sum = sum + 1; }
                    else if ({{(hasBinding ? "c" : "i")}} < n) {
                        if (i >= 2) sum = sum + 1;
                    }
                    i = i + 1;
                }
                return sum;
            }
            run;
            """);
        new VariableResolver(interpreter).Resolve(statements);
        var run = Assert.IsType<SharpTSFunction>(interpreter.InterpretRepl(statements));
        RuntimeValue[] arguments = [RuntimeValue.FromNumber(1_000)];
        long bytes = AllocationTestHelper.MeasureRunAllocations(
            () => run.CallV2(interpreter, arguments).AsNumber(), 1_000).Min();
        // The loop keeps a fresh environment for c, without a per-trip
        // dictionary. Without c even that environment is unnecessary.
        Assert.True(bytes < (hasBinding ? 420_000 : 10_000), $"Allocated {bytes} bytes in 1,000 iterations");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NestedBranchesPreserveShadowingTdzEvalAndPerIterationCaptures(bool resolve)
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var statements = TestHarness.ParseOrThrow("""
            function outcome(fn: any) {
                try { return fn(); } catch (e: any) { return e.name; }
            }
            function collect() {
                const reads: any[] = [];
                const local = 99;
                for (let i = 0; i < 4; i++) {
                    if (i === 0) { if (i === 0) reads.push(outcome(() => local)); }
                    let local = i;
                    if (i === 1) {
                        const local = 10;
                        if (local > 0) reads.push(() => local);
                    } else if (i === 2) {
                        eval("local += 20");
                        reads.push(() => local);
                    } else {
                        if (i !== 1) reads.push(() => local);
                    }
                }
                return [reads[0], reads[1](), reads[2](), reads[3](), reads[4](), local].join(",");
            }
            collect();
            """);
        if (resolve) new VariableResolver(interpreter).Resolve(statements);
        Assert.Equal("ReferenceError,0,10,22,3,99", interpreter.InterpretRepl(statements));
    }

    [Fact]
    public void DebuggerSeesTheLocalBeforeAndAfterInitialization()
    {
        using var interpreter = new Interpreter(TextWriter.Null, TextWriter.Null);
        var observations = new List<string>();
        interpreter.Environment.Define("inspect", BuiltInMethod.CreateV2("inspect", 0, (runtime, _, _) =>
        {
            var scope = new DebugScopeHandle(runtime.Environment);
            var item = Assert.Single(DebugValueInspector.EnumerateChildren(scope, 0, null));
            observations.Add($"{item.Name}={item.Value}");
            return RuntimeValue.Undefined;
        }));
        var statements = TestHarness.ParseOrThrow("""
            {
                if (true) { if (true) inspect(); }
                const local = 42;
                if (false) inspect(); else if (true) { inspect(); }
            }
            """);
        new VariableResolver(interpreter).Resolve(statements);
        interpreter.InterpretRepl(statements);
        Assert.Equal(["local=<uninitialized>", "local=42"], observations);
    }

    [Fact]
    public void AbruptBranchesUseTheGeneralPathAndRestoreTheOuterBinding()
    {
        var block = Assert.IsType<Stmt.Block>(Assert.Single(TestHarness.ParseOrThrow("""
            {
                const x = 1;
                if (false) x; else if (true) { if (x) throw x; }
            }
            """)));
        Assert.False(block.TryGetSimpleLexicalBinding(out _));
        Assert.Equal("1 9\n", TestHarness.RunInterpreted("""
            const x = 9;
            try {
                {
                    const x = 1;
                    if (false) x; else if (true) { if (x) throw x; }
                }
            } catch (e) { console.log(e, x); }
            """));
    }

    [Fact]
    public void ExcessiveConditionalNestingFallsBackWithoutRecursingThroughTheWholeTree()
    {
        var condition = new Expr.Literal(false);
        var body = new Stmt.Expression(condition);
        Stmt chain = body;
        for (int i = 0; i < 10_000; i++)
            chain = new Stmt.If(condition, body, chain);
        Assert.False(new Stmt.Block([chain]).TryGetSimpleLexicalBinding(out _));
    }
}
