using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class ErrorConstructorSpreadTests
{
    [Theory]
    [InlineData("")]
    [InlineData("new ")]
    public void AcceptsExpandedArgumentsAndUnspreadIterableTuples(string prefix)
    {
        string source = $$"""
            const pair: [number, string] = [42, "msg"];
            const first: [number[]] = [[1, 2]];
            const tail: [string, {cause: number}] = ["msg", {cause: 4}];
            const empty: [] = [];
            const dynamicArgs: any = [[1], "message"];
            {{prefix}}AggregateError(pair);
            {{prefix}}AggregateError(...first, ...tail);
            {{prefix}}AggregateError(...empty, [1], ...tail);
            {{prefix}}AggregateError(...first, "msg", {cause: 3});
            {{prefix}}AggregateError(...dynamicArgs);
            {{prefix}}Error(...tail);
            {{prefix}}TypeError(...empty, "msg", {cause: 2});
            {{prefix}}Error(...dynamicArgs);
            """;
        var result = new TypeChecker(TypeCheckerOptions.Strict).CheckWithRecovery(TestHarness.ParseOrThrow(source));
        Assert.Empty(result.Diagnostics);
    }

    [Theory]
    [InlineData("const args: [number, string] = [42, 'msg'];", "AggregateError(...args)", "TS2345")]
    [InlineData("const args: [number[], number] = [[1], 42];", "AggregateError(...args)", "TS2345")]
    [InlineData("const args: [number] = [42];", "AggregateError([], ...args)", "TS2345")]
    [InlineData("const args: [] = [];", "AggregateError(...args)", "TS2554")]
    [InlineData("const args: [string, string] = ['x', 'y'];", "AggregateError([], ...args, {})", "TS2554")]
    [InlineData("const args: [string, string] = ['x', 'y'];", "Error(...args, {})", "TS2554")]
    [InlineData("const args: number[] = [1, 2];", "AggregateError(...args)", "TS2556")]
    [InlineData("const args: [number[]?] = [];", "AggregateError(...args)", "TS2345")]
    [InlineData("", "AggregateError(...[42, 'msg'])", "TS2345")]
    [InlineData("", "Error(...[42])", "TS2345")]
    [InlineData("", "AggregateError(...42)", "TS2488")]
    public void RejectsInvalidExpandedArgumentsForCallsAndNew(string declaration, string call, string expected)
    {
        foreach (string prefix in new[] { "", "new " })
        {
            var source = $"{declaration} {prefix}{call};";
            var result = new TypeChecker(TypeCheckerOptions.Strict).CheckWithRecovery(TestHarness.ParseOrThrow(source));
            Assert.Equal(expected, Assert.Single(result.Diagnostics).TsCode);
        }
    }
}
