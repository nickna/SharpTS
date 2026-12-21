using SharpTS.Modules;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class MapInsertionTypeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InsertionPreservesKeyAndValueTypes(bool loadLibraries)
    {
        const string source = """
            const map = new Map<string, number>();
            const weak = new WeakMap<{ id: number }, string>();
            const key = { id: 1 };
            const n: number = map.getOrInsert("a", 1);
            const s: string = weak.getOrInsert(key, "one");
            const symbols = new WeakMap<symbol, number>();
            const id: number = symbols.getOrInsert(Symbol("key"), 4);
            const keyLength: number = map.getOrInsertComputed("a", k => k.length);
            const text: string = weak.getOrInsertComputed(key, k => k.id.toString());
            const insert: (k: string, v: number) => number = map["getOrInsert"];
            const compute: (k: { id: number }, f: (k: { id: number }) => string) => string = weak["getOrInsertComputed"];
            function insertValue<K, V>(m: Map<K, V>, k: K, v: V): V {
                return m.getOrInsertComputed(k, () => v);
            }
            const maybe = new Map<string, number | undefined>();
            const value: number | undefined = maybe.getOrInsert("missing", undefined);
            """;
        Assert.Empty(Check(source, loadLibraries));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WeakMapAcceptsOneOptionalIterableOfPairs(bool loadLibraries)
    {
        const string source = """
            const key = { id: 1 };
            const weak = new WeakMap<object, number>([[key, 1]]);
            const value: number = weak.getOrInsert(key, 2);
            const byMap = new WeakMap<object, number>(new Map<object, number>());
            const prefilled = new WeakMap([[key, undefined]]);
            new WeakMap(null);
            new WeakMap(undefined);
            new WeakMap<object, number>([[key, "bad"]]);
            new WeakMap(123);
            new WeakMap([], []);
            """;
        Assert.Equal([8, 9, 10], Check(source, loadLibraries));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WrongKeysValuesCallbacksAndResultsAreRejected(bool loadLibraries)
    {
        const string source = """
            const map = new Map<string, number>();
            const weak = new WeakMap<{ id: number }, string>();
            const key = { id: 1 };
            map.getOrInsert(123, 1);
            map.getOrInsert("a", "wrong");
            map.getOrInsertComputed("a", k => k);
            map.getOrInsertComputed("a", (k: number) => k);
            const text: string = map.getOrInsert("a", 1);
            weak.getOrInsert("a", "wrong");
            weak.getOrInsert(key, 1);
            weak.getOrInsertComputed(key, k => k.id);
            weak.getOrInsertComputed(key, 42);
            const n: number = weak["getOrInsertComputed"](key, () => "one");
            const maybe: number = new Map<string, number | undefined>().getOrInsert("a", 1);
            """;
        Assert.Equal(Enumerable.Range(4, 11), Check(source, loadLibraries));
    }

    private static int[] Check(string source, bool loadLibraries)
    {
        string path = Path.GetFullPath("map-insertion.ts");
        var resolver = new ModuleResolver(path, new Dictionary<string, string> { [path] = source },
            TypeScriptProgramOptions.Default with { NoLib = !loadLibraries, Lib = ["lib.esnext.d.ts", "lib.dom.d.ts"] });
        var checker = new TypeChecker(TypeCheckerOptions.Strict with
        {
            RespectLoadedLibraries = loadLibraries, MaxErrors = 30
        });
        checker.CheckModules(resolver.GetModulesInOrder(resolver.LoadProgram(path)), resolver);
        return checker.GetDiagnostics().Select(d => d.Line).Distinct().ToArray();
    }
}
