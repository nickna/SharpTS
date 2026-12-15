using System.Reflection;
using System.Text.RegularExpressions;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class GlobalMatchCountTests
{
    private const string Pattern = @"/\w+@\w+\.\w+/g";
    private const string Source = """
        function countMatches(input: string): number {
            const matches = input.match(/\w+@\w+\.\w+/g);
            const count: number = matches === null ? 0 : matches.length;
            return count;
        }

        """;

    private static bool UsesCount(MethodInfo method) =>
        ReadInstructions(method).Any(i => i.Operand is MethodBase { Name: "Count" } m &&
            m.DeclaringType == typeof(Regex));

    [Fact]
    public void CountOnly_UsesNativeMatcherWithoutPerMatchAllocations()
    {
        Assert.Empty(TestHarness.CompileAndVerifyOnly(Source));
        var method = FindFunction(Compile(Source), "countMatches");
        Assert.True(UsesCount(method));
        long Measure(int size)
        {
            object[] input = [string.Concat(Enumerable.Repeat("user@host.com ", size))];
            for (int i = 0; i < 5; i++)
                Assert.Equal((double)size, method.Invoke(null, input));
            long before = GC.GetAllocatedBytesForCurrentThread();
            object? result = method.Invoke(null, input);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal((double)size, result);
            return bytes;
        }
        long small = Measure(1_000);
        long large = Measure(10_000);
        Assert.True(large < 4096 && large <= small + 1024, $"Allocated {small} and {large} bytes.");
    }

    [Theory, ModeData]
    public void DifferentInputs_KeepNullAndCaptureSemantics(ExecutionMode mode)
    {
        const string calls = """
            console.log(countMatches("none"), countMatches("a@b.c"));
            console.log(countMatches("a@b.c d@e.f"), countMatches(""));
            """;
        Assert.Equal("0 1\n2 0\n", TestHarness.Run(Source + calls, mode));
        Assert.Equal("0 1\n2 0\n", TestHarness.Run(Source.Replace(Pattern, @"/\w+@(\w+)/g") + calls, mode));
    }

    [Theory, ModeData]
    public void ObservableMatchesAndMatcherStateStayLive(ExecutionMode mode)
    {
        string escaped = Source.Replace("return count;", """
            const first = () => matches === null ? "-" : matches[0];
            console.log(first());
            return count;
            """) + "console.log(countMatches('a@b.c d@e.f'));";
        Assert.Equal("a@b.c\n2\n", TestHarness.Run(escaped, mode));
        string alias = "const re = /a/g; re.lastIndex = 2;\n" +
            Source.Replace(Pattern, "re") + "console.log(countMatches('aaa'), re.lastIndex);";
        Assert.Equal("3 0\n", TestHarness.Run(alias, mode));
        string unicode = Source.Replace(Pattern, "/(?:)/gu") + "console.log(countMatches('😀'));";
        Assert.Equal("2\n", TestHarness.Run(unicode, mode));
    }

    [Theory, ModeData]
    public void ReplacedMatchAndExecRunAtTheOriginalCall(ExecutionMode mode)
    {
        const string overridden = Source + """
            const proto: any = RegExp.prototype;
            proto.exec = function(s: string) { console.log("exec"); return null; };
            console.log(countMatches("u@h.com"));
            proto[Symbol.match] = function(s: string) { console.log(s); return ["x", "y"]; };
            console.log(countMatches("none"));
            """;
        Assert.Equal("exec\n0\nnone\n2\n", TestHarness.Run(overridden, mode));
        const string replaced = Source + """
            (String.prototype as any).match = function(re: any) { return ["a", "b"]; };
            console.log(countMatches("none"));
            """;
        Assert.Equal("2\n", TestHarness.Run(replaced, mode));
    }

    [Theory, ModeData]
    public void DynamicReceiverAndDirectEvalKeepTheirOriginalBindings(ExecutionMode mode)
    {
        const string guest = Source + """
            const guest: any = { match(re: any) { console.log("called"); return ["one"]; } };
            console.log(countMatches(guest));
            """;
        Assert.Equal("called\n1\n", TestHarness.Run(guest, mode));
        string evaluated = Source.Replace("return count;", "console.log(eval('matches[0]')); return count;")
            + "console.log(countMatches('user@host.com'));";
        Assert.Equal("user@host.com\n1\n", TestHarness.Run(evaluated, mode));
    }

    [Theory]
    [InlineData("/a*/g")]
    [InlineData("/a|/g")]
    [InlineData("/a/gy")]
    [InlineData("/a/gu")]
    [InlineData("/a/")]
    public void UnsupportedAdvancementOrFlags_UseProtocol(string pattern)
    {
        Assert.False(UsesCount(FindFunction(Compile(Source.Replace(Pattern, pattern)), "countMatches")));
    }
}
