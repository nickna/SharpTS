using System.Reflection;
using System.Text.RegularExpressions;
using SharpTS.Tests.Infrastructure;
using Xunit;
using static SharpTS.Tests.CompilerTests.StableNumericHotPathTests;

namespace SharpTS.Tests.CompilerTests;

public sealed class RegExpReplaceLengthTests
{
    private const string Source = """
        function maskedSize(input: string): number {
            const masked: string = input.replace(/\d+/g, "#");
            return masked.length;
        }

        """;

    private static bool UsesLengthScan(MethodInfo method) =>
        ReadInstructions(method).Any(i => i.Operand is MethodBase m &&
            (m.Name == "EnumerateMatches" && m.DeclaringType == typeof(Regex) ||
             m.Name is "IsAsciiDigit" or "IsAsciiLetterOrDigit" && m.DeclaringType == typeof(char)));

    [Theory]
    [InlineData(@"\d+")]
    [InlineData(@"\d\d*")]
    public void SingleLengthObservation_AllocationsStayFlatAcrossInputSizes(string pattern)
    {
        string source = Source.Replace(@"\d+", pattern).Replace("return masked.length;", """
            const adjustment: number = 1;
            return adjustment + masked.length;
            """);
        Assert.Empty(TestHarness.CompileAndVerifyOnly(source));
        var method = FindFunction(Compile(source), "maskedSize");
        Assert.True(UsesLengthScan(method));
        // Keep reflection setup and return-value boxing outside the allocation
        // window. Measure steady-state calls to the emitted scan itself.
        var maskedSize = method.CreateDelegate<Func<string, double>>();
        long Measure(int size)
        {
            string input = string.Concat(Enumerable.Repeat("a12345b6", size));
            double expected = size * 4 + 1;
            for (int i = 0; i < 5; i++)
                Assert.Equal(expected, maskedSize(input));
            Span<long> samples = stackalloc long[5];
            for (int i = 0; i < samples.Length; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                double result = maskedSize(input);
                samples[i] = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(expected, result);
            }
            samples.Sort();
            return samples[samples.Length / 2];
        }
        long small = Measure(1_000);
        long large = Measure(10_000);
        Assert.True(large < 4096 && large <= small + 1024, $"Allocated {small} and {large} bytes.");
    }

    [Fact]
    public void SingleLiteralCharacterNeedsNoMatchScan()
    {
        var method = FindFunction(Compile(Source.Replace(@"\d+", "a")), "maskedSize");
        Assert.False(UsesLengthScan(method));
        Assert.Equal(5d, method.Invoke(null, ["a😀aa"]));
        Assert.Equal(3d, method.Invoke(null, ["xyz"]));
    }

    [Theory, ModeData]
    public void ShorthandRunsUseAsciiClassesAndUtf16CodeUnits(ExecutionMode mode)
    {
        const string calls = "console.log(maskedSize('a_1😀B12é٣'), maskedSize('😀'), maskedSize('12a3'));";
        int index = 0;
        var program = new System.Text.StringBuilder();
        foreach (string pattern in new[] { @"\d+", @"\D+", @"\w+", @"\W+" })
        foreach (string replacement in new[] { "", "#" })
        {
            string source = Source.Replace(@"\d+", pattern).Replace("#", replacement);
            program.AppendLine((source + calls).Replace("maskedSize", $"maskedSize{index++}"));
        }
        Assert.Equal("7 2 1\n9 2 3\n3 0 3\n6 1 4\n4 2 0\n6 2 1\n6 0 4\n8 1 4\n",
            TestHarness.Run(program.ToString(), mode));
    }

    [Theory, ModeData]
    public void VariableWidthsAndEmptyReplacementsCountUtf16Units(ExecutionMode mode)
    {
        const string calls = """
            console.log(maskedSize(""), maskedSize("none"), maskedSize("1234"), maskedSize("😀1a2345"));
            """;
        Assert.Equal("0 4 1 5\n", TestHarness.Run(Source + calls, mode));
        Assert.Equal("0 4 0 3\n", TestHarness.Run(Source.Replace("\"#\"", "\"\"") + calls, mode));
        Assert.Equal("0 4 4 8\n", TestHarness.Run(Source.Replace(@"\d+", @"\d") + calls, mode));
        string reassigned = Source.Replace("return masked", "input = 'different'; return masked");
        Assert.Equal("0 4 1 5\n", TestHarness.Run(reassigned + calls, mode));
    }

    [Theory, ModeData]
    public void EscapesAndEvalKeepTheReplacementString(ExecutionMode mode)
    {
        const string call = "console.log(maskedSize('a123b4'));";
        string alias = Source.Replace("return masked", "const other = masked; console.log(other); return masked");
        Assert.False(UsesLengthScan(FindFunction(Compile(alias), "maskedSize")));
        Assert.Equal("a#b#\n4\n", TestHarness.Run(alias + call, mode));
        string evaluated = Source.Replace("return masked", "console.log(eval('masked')); return masked");
        Assert.Equal("a#b#\n4\n", TestHarness.Run(evaluated + call, mode));
    }

    [Theory, ModeData]
    public void CustomDispatchAndCallbacksRunBeforeLaterStatements(ExecutionMode mode)
    {
        string before = Source.Replace("return masked", "console.log('later'); return masked");
        string symbol = before + """
            (RegExp.prototype as any)[Symbol.replace] = function(s: string) { console.log(s); return "ok"; };
            console.log(maskedSize("hello"));
            """;
        Assert.Equal("hello\nlater\n2\n", TestHarness.Run(symbol, mode));
        string guest = before + """
            const other: any = { replace() { console.log("custom"); return "abc"; } };
            console.log(maskedSize(other));
            """;
        Assert.Equal("custom\nlater\n3\n", TestHarness.Run(guest, mode));
        string callback = before.Replace("\"#\"", """
            (s: string) => { console.log(s); if (s === "34") throw "stop"; return "#"; }
            """) + """
            try { maskedSize("12a34"); } catch(e) { console.log(e); }
            """;
        Assert.Equal("12\n34\nstop\n", TestHarness.Run(callback, mode));
    }

    [Theory, ModeData]
    public void StatefulRegexAndSubstitutionTokensRetainOrdinaryReplacement(ExecutionMode mode)
    {
        string alias = "const re = /a/g; re.lastIndex = 2;\n" +
            Source.Replace(@"/\d+/g", "re") + "console.log(maskedSize('aaa'), re.lastIndex);";
        Assert.Equal("3 0\n", TestHarness.Run(alias, mode));
        string tokens = Source.Replace("\"#\"", "\"$&$&\"") + "console.log(maskedSize('a1234'));";
        Assert.Equal("9\n", TestHarness.Run(tokens, mode));
    }

    [Theory]
    [InlineData("/a*/g", "#")]
    [InlineData("/a/gy", "#")]
    [InlineData("/a/gu", "#")]
    [InlineData("/a/", "#")]
    [InlineData("/a/g", "$")]
    [InlineData("/a/g", "ab")]
    public void UnsupportedAdvancementAndReplacementsUseOrdinaryPath(string pattern, string replacement)
    {
        string source = Source.Replace(@"/\d+/g", pattern).Replace("#", replacement);
        Assert.False(UsesLengthScan(FindFunction(Compile(source), "maskedSize")));
    }
}
