using SharpTS.Modules;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class IteratorConcatTypeTests
{
    [Theory]
    [InlineData("es2026")]
    [InlineData("esnext")]
    [InlineData(null)]
    public void MixedElementsArePreservedThroughAliasesAndHelpers(string? library)
    {
        const string declarations = """
            const I = Iterator;
            const concat = I.concat;
            const values = concat([1], ["a"]).take(2).toArray();
            const both: (number | string)[] = values;
            const empty: never[] = Iterator.concat().toArray();
            const more: (number | string)[] = I.concat(I.from([1]), new Set<string>()).toArray();
            const spread: (number | string)[] = concat(...([[1], ["x"]] as const)).toArray();
            """;
        Assert.Empty(Check(declarations, library));
        Assert.Single(Check(declarations + "\nconst numbers: number[] = values;", library));
        Assert.Single(Check(declarations + "\nconst strings: string[] = values;", library));
        Assert.Single(Check("const invalid: boolean[] = Iterator.concat([1], ['a']).toArray();", library));
        Assert.Single(Check("const invalid: string[] = Iterator.concat([], [1]).toArray();", library));
    }

    [Theory]
    [InlineData("42")]
    [InlineData("'text'")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("true")]
    public void RequiresAnIterableObject(string argument)
    {
        Assert.Equal("TS2345", Assert.Single(Check($"Iterator.concat([1], {argument});", "es2026")));
    }

    [Fact]
    public void LocalBindingsKeepTheirOwnCallSignatures()
    {
        const string source = """
            function local(Iterator: { concat(n: number): string; from(n: number): boolean }) {
                const text: string = Iterator.concat(1);
                const flag: boolean = Iterator.from(2);
                return text;
            }
            """;
        Assert.Empty(Check(source, "es2026"));
        Assert.Single(Check(source.Replace("text: string", "text: number"), "es2026"));
    }

    [Theory]
    [InlineData("zip")]
    [InlineData("zipKeyed")]
    public void OnlyEsNextAugmentsTheConstructorWithZip(string method)
    {
        string source = $"const zip = Iterator.{method};";
        Assert.Empty(Check(source, "esnext"));
        Assert.Single(Check(source, "es2026"));
    }

    [Fact]
    public void EarlierIteratorLibraryProvidesFromOnly()
    {
        Assert.Empty(Check("Iterator.from([1]).toArray();", "es2025"));
        Assert.Single(Check("Iterator.concat([1]);", "es2025"));
    }

    private static string[] Check(string source, string? library)
    {
        string path = Path.GetFullPath(Path.Combine("iterator-concat", "main.ts"));
        var resolver = new ModuleResolver(path, new Dictionary<string, string> { [path] = source },
            TypeScriptProgramOptions.Default with { NoLib = library is null, Lib = library is null ? [] : [library] });
        var checker = new TypeChecker(TypeCheckerOptions.Strict with { RespectLoadedLibraries = true });
        checker.CheckModules(resolver.GetModulesInOrder(resolver.LoadProgram(path)), resolver);
        return checker.GetDiagnostics().Select(d => d.TsCode ?? d.ToString()).ToArray();
    }
}
