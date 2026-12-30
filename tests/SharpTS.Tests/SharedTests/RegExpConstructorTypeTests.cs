using SharpTS.Tests.Infrastructure;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class RegExpConstructorTypeTests
{
    [Theory, ModeData]
    public void AcceptsATypedRegExpAsPattern(ExecutionMode mode)
    {
        const string source = """
            const original = /b/g;
            const copy = new RegExp(original);
            console.log(copy.source, copy.flags, copy === original);
            console.log(new RegExp(original, "i").flags);

            function build(pattern: string | RegExp, flags?: string): RegExp {
                return new RegExp(pattern, flags);
            }
            class Factory {
                make(pattern: string | RegExp, flags?: string): RegExp { return new RegExp(pattern, flags); }
                wrap<T extends string | RegExp>(pattern: T): RegExp { return new RegExp(pattern); }
            }
            const factory = new Factory();
            for (const made of [
                build("a"), build("a", "g"), build(original), build(original, "i"),
                factory.make("a"), factory.make("a", "g"), factory.make(original), factory.make(original, "i"),
                factory.wrap("a"), factory.wrap(original)
            ]) console.log(made.source, "[" + made.flags + "]");
            """;
        const string made = "a []\na [g]\nb [g]\nb [i]\n";
        Assert.Equal($"b g false\ni\n{made}{made}a []\nb [g]\n", TestHarness.Run(source, mode));
    }

    [Theory]
    [InlineData("new RegExp(42);")]
    [InlineData("new RegExp('a', 1);")]
    [InlineData("new RegExp('a', /g/);")]
    [InlineData("function f(pattern: RegExp | number) { new RegExp(pattern); }")]
    [InlineData("function f(flags: string | number) { new RegExp('a', flags); }")]
    public void RejectsOtherArguments(string source)
    {
        var result = new TypeChecker(TypeCheckerOptions.Strict)
            .CheckWithRecovery(TestHarness.ParseOrThrow(source));
        Assert.Equal("TS2345", Assert.Single(result.Diagnostics).TsCode);
    }
}
