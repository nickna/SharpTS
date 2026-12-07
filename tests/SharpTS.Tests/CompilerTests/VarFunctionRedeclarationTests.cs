using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.CompilerTests;

public sealed class VarFunctionRedeclarationTests
{
    [Theory]
    [InlineData("var f = g;")]
    [InlineData("var f; var f = g;")]
    [InlineData("if (true) { var f = g; }")]
    public void ForwardedCallUsesTheInitializedScriptBinding(string initializer)
    {
        // The saved-program compiler chooses invoke's CLR return slot from its
        // call summary. That slot must carry the replacement function's string.
        var source = $$"""
            function f(x: number): number { return x + 1; }
            function g(x: number): number { return "sentinel" as any; }
            function invoke(): number { return f(1); }
            {{initializer}}
            const n: number = invoke();
            console.log(typeof n, n);
            """;
        Assert.Equal("string sentinel\n",
            TestHarness.RunModulesCompiled(new() { ["script.ts"] = source }, "script.ts"));
    }
}
