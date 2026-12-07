using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class ArrayIncludesObservableReadsTests
{
    [Theory]
    [InlineData(ExecutionMode.Interpreted)]
    [InlineData(ExecutionMode.Compiled)]
    public void IncludesReadsLivePropertiesUntilTheFirstMatch(ExecutionMode mode)
    {
        const string source = """
            const array: any = [0, 2];
            let trace = '';
            Object.defineProperty(array, '0', { get() { trace += 'a'; return 7; } });
            Object.defineProperty(array, '1', { get() { throw 'late'; } });
            console.log(array.includes(7), trace);
            const shrinking: any = [1, 2];
            const from = { valueOf() { shrinking.length = 0; return 0; } };
            console.log(shrinking.includes(undefined, from));
            const borrowed: any = { length: 2, 0: 7, get 1() { throw 'late'; } };
            console.log(Array.prototype.includes.call(borrowed, 7));
            const values: any = [1, NaN, -0];
            console.log(values.includes(NaN, 1, 'ignored'), trace, values.includes(0, -1));
            const empty: any = [];
            console.log(empty.includes(1, { valueOf() { throw 'empty'; } }));
            const packed: any = [1, 2, 3, 4];
            packed.shift(); packed.push(5);
            console.log(packed.includes(5, 1), packed.includes(2, 1), packed.includes(2));
            const hole: any = [, 2];
            const proto: any = Object.create(Array.prototype);
            Object.defineProperty(proto, '0', { get() { return this === hole ? 9 : 10; } });
            Object.setPrototypeOf(hole, proto);
            console.log(hole.includes(9), hole.includes(undefined));
            """;
        const string expected = "true a\ntrue\ntrue\ntrue a true\nfalse\ntrue false true\ntrue false\n";
        if (mode == ExecutionMode.Compiled)
        {
            var (errors, output) = TestHarness.CompileVerifyAndRun(source);
            Assert.Empty(errors);
            Assert.Equal(expected, output);
        }
        else
        {
            Assert.Equal(expected, TestHarness.Run(source, mode));
        }
    }

    [Fact]
    public void InterpreterEvaluatesSurplusArgumentsBeforeSearching()
    {
        const string source = """
            const values: any = [0];
            let calls = 0;
            function change() { calls++; values[0] = 7; return 0; }
            console.log(values.includes(7, 0, change()), calls, Array.prototype.includes.length);
            """;
        Assert.Equal("true 1 1\n", TestHarness.Run(source, ExecutionMode.Interpreted));
    }
}
