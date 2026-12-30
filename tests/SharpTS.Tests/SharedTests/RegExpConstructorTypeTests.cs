using SharpTS.Modules;
using SharpTS.Parsing;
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
    [InlineData("namespace Local { export interface RegExp { value: number } } function f(pattern: Local.RegExp) { new RegExp(pattern); }")]
    public void RejectsOtherArguments(string source)
    {
        var result = new TypeChecker(TypeCheckerOptions.Strict)
            .CheckWithRecovery(TestHarness.ParseOrThrow(source));
        Assert.Equal("TS2345", Assert.Single(result.Diagnostics).TsCode);
    }

    [Theory]
    [InlineData("function f(pattern: string | RegExp) { new RegExp(pattern); }", true)]
    [InlineData("declare const holder: Holder; new RegExp(holder.pattern);", true)]
    [InlineData("namespace Local { export interface RegExp { value: number } } function f(pattern: Local.RegExp) { new RegExp(pattern); }", false)]
    public void TakesTheRegExpOfALoadedLibraryAlone(string source, bool accepted)
    {
        // The library declares RegExp in two files, and Holder names it between them.
        List<ParsedModule> modules =
        [
            Library("lib.first.d.ts", "interface RegExp { source: string } interface Holder { pattern: RegExp }"),
            Library("lib.second.d.ts", "interface RegExp { flags: string }"),
            new("main.ts", TestHarness.ParseOrThrow(source))
        ];
        var checker = new TypeChecker(TypeCheckerOptions.Strict);
        checker.CheckModules(modules, new ModuleResolver(Path.GetTempPath()));
        Assert.Equal(accepted ? "" : "TS2345", string.Join(",", checker.GetDiagnostics().Select(diagnostic => diagnostic.TsCode)));

        static ParsedModule Library(string path, string text) =>
            new(path, TestHarness.ParseOrThrow(text)) { IsDefaultLibrary = true, IsDeclarationFile = true };
    }
}
