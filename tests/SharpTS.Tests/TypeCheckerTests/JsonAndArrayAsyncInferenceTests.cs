using SharpTS.Modules;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class JsonAndArrayAsyncInferenceTests
{
    [Fact]
    public void ReviverContextHasAnOptionalStringSource()
    {
        Assert.Empty(Check("""
            JSON.parse("1", (key, value, context) => {
                const name: string = key;
                const text: string | undefined = context.source;
                return text === undefined ? value : text;
            });
            JSON.parse("1", (key, value) => value);
            """));
    }

    [Theory]
    [InlineData("const text: string = context.source;")]
    [InlineData("const n: number | undefined = context.source;")]
    [InlineData("context.source = 42;")]
    [InlineData("context.missing;")]
    public void ReviverSourceIsNeitherRequiredNorAny(string invalid)
    {
        Assert.NotEmpty(Check($"JSON.parse('1', (key, value, context) => {{ {invalid} return value; }});"));
    }

    [Fact]
    public void FromAsyncInfersPromiseAndElementTypesForEachInputProtocol()
    {
        Assert.Empty(Check("""
            function collect(sync: Iterable<Promise<string>>, asyncItems: AsyncIterable<Promise<string>>,
                             indexed: ArrayLike<Promise<number>>) {
                const a: Promise<string[]> = Array.fromAsync(sync);
                const b: Promise<Promise<string>[]> = Array.fromAsync(asyncItems);
                const c: Promise<number[]> = Array.fromAsync(indexed);
                const d: Promise<string[]> = Array.fromAsync([Promise.resolve(1)], async (value, index) =>
                    (value + index).toString());
                const e: Promise<number[]> = Array.fromAsync([1, 2], (value, index) => Promise.resolve(value + index));
                return e;
            }
            function thenables<T extends Iterable<PromiseLike<number>>>(
                items: T, indexed: ArrayLike<PromiseLike<string>>, mapper: (n: number) => PromiseLike<string>) {
                const a: Promise<number[]> = Array.fromAsync(items);
                const b: Promise<string[]> = Array.fromAsync(indexed);
                const c: Promise<string[]> = Array.fromAsync([1], mapper);
            }
            """));
    }

    [Theory]
    [InlineData("const bad: number[] = Array.fromAsync([1]);")]
    [InlineData("const bad: Promise<string[]> = Array.fromAsync([Promise.resolve(1)]);")]
    [InlineData("function f(x: Iterable<PromiseLike<string>>) { const bad: Promise<number[]> = Array.fromAsync(x); }")]
    [InlineData("const bad: Promise<number[]> = Array.fromAsync([1], async value => value.toString());")]
    [InlineData("const bad: Promise<string[]> = Array.fromAsync({ 0: 1, length: 1 });")]
    [InlineData("function f(x: AsyncIterable<Promise<string>>) { const bad: Promise<string[]> = Array.fromAsync(x); }")]
    [InlineData("Array.fromAsync([1], (value, index) => { const bad: string = index; return value; });")]
    [InlineData("Array.fromAsync([Promise.resolve(1)], value => { const bad: string = value; return value; });")]
    [InlineData("Array.fromAsync([1], (value: string) => value);")]
    public void FromAsyncRejectsIncompatibleElementAndMapperTypes(string source)
        => Assert.NotEmpty(Check(source));

    [Fact]
    public void FromAsyncHonorsLibrarySelectionAndLocalBindings()
    {
        Assert.NotEmpty(Check("Array.fromAsync([1]);", "es2025"));
        Assert.Empty(Check("""
            function local(Array: { fromAsync(x: number): string }, JSON: { parse(x: number): string }) {
                const a: string = Array.fromAsync(1);
                const b: string = JSON.parse(1);
            }
            """));
    }

    private static string[] Check(string source, string lib = "esnext")
    {
        var path = Path.GetFullPath(Path.Combine("json-array-inference", "main.ts"));
        var resolver = new ModuleResolver(path, new Dictionary<string, string> { [path] = source },
            TypeScriptProgramOptions.Default with { Lib = [lib] });
        var entry = resolver.LoadProgram(path);
        var checker = new TypeChecker(TypeCheckerOptions.Strict with { RespectLoadedLibraries = true });
        checker.CheckModules(resolver.GetModulesInOrder(entry), resolver);
        return checker.GetDiagnostics().Select(d => d.ToString()).ToArray();
    }
}
