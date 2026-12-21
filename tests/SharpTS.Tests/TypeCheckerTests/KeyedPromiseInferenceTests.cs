using SharpTS.Modules;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class KeyedPromiseInferenceTests
{
    [Fact]
    public void PreservesOptionalKeysAndAwaitsEachPropertyIndependently()
    {
        Assert.Empty(Check("""
            interface Input {
                readonly amount: PromiseLike<number>;
                readonly name?: Promise<string>;
                readonly ok: { then(resolve: (value: Promise<boolean>) => void): void };
            }
            async function read(input: Input) {
                const promise: Promise<{ amount: number, name?: string, ok: boolean }> = Promise.allKeyed(input);
                const values = await Promise.allKeyed(input);
                values.amount = 7;
                const name: string | undefined = values.name;
                const settled = await Promise.allSettledKeyed(input);
                const status: PromiseSettledResult<string | undefined> | undefined = settled.name;
                if (settled.amount.status === "fulfilled") {
                    const n: number = settled.amount.value;
                } else {
                    const reason = settled.amount.reason;
                }
                return promise;
            }
            """));
    }

    [Fact]
    public void RejectsInvalidPerKeyAssignmentsAndUnguardedAccess()
    {
        var lines = Check("""
            const id = Symbol("id");
            const input = { n: Promise.resolve(1), [id]: Promise.resolve(false),
                t: { then(resolve: (v: string) => void) { resolve("yes"); } } } as const;
            async function run() {
                const values = await Promise.allKeyed(input);
                const n: string = values.n;
                const b: number = values[id];
                const t: boolean = values.t;
                values.absent;
                const settled = await Promise.allSettledKeyed(input);
                settled.n.value;
                if (settled.n.status === 'fulfilled') {
                    const wrong: string = settled.n.value;
                    settled.t.value;
                } else {
                    settled.n.value;
                }
            }
            """);
        Assert.Equal([6, 7, 8, 9, 11, 13, 14, 16], lines);
    }

    [Fact]
    public void DistinctSymbolKeysKeepTheirOwnResolvedAndSettledTypes()
    {
        var lines = Check("""
            const first = Symbol("first");
            const second = Symbol("second");
            const input = { [first]: Promise.resolve(5), [second]: Promise.resolve(true) };
            interface Declared { readonly [first]: Promise<number> }
            async function run(jobs: Declared) {
                const out = await Promise.allKeyed(input);
                const n: number = out[first];
                const b: boolean = out[second];
                const wrong: number = out[second];
                out[first] = 6;
                out[first] = true;
                const settled = await Promise.allSettledKeyed(input);
                if (settled[second].status === 'fulfilled') {
                    const flag: boolean = settled[second].value;
                    const bad: number = settled[second].value;
                    settled[first].value;
                }
                const declared = await Promise.allKeyed(jobs);
                const mismatch: string = declared[first];
            }
            """);
        Assert.Equal([9, 11, 15, 16, 19], lines);
    }

    [Fact]
    public void RejectsMissingOptionalValuesAndIncompatiblePromiseShapes()
    {
        var lines = Check("""
            interface Input { readonly n?: Promise<number> }
            async function check(input: Input) {
                const values = await Promise.allKeyed(input);
                const n: number = values.n;
                const wrong: Promise<{ n: number }> = Promise.allKeyed(input);
                const settled = await Promise.allSettledKeyed(input);
                settled.n.status;
            }
            """);
        Assert.Equal([4, 5, 7], lines);
    }

    [Fact]
    public void RejectsPrimitiveInputsAndWrongArity()
    {
        Assert.Equal(Enumerable.Range(1, 8), Check("""
            Promise.allKeyed(1);
            Promise.allSettledKeyed("text");
            Promise.allKeyed(null);
            Promise.allSettledKeyed(undefined);
            Promise.allKeyed();
            Promise.allSettledKeyed({}, {});
            Promise.allKeyed<string>("text");
            Promise.allSettledKeyed<{ key: number }>({ key: "text" });
            """));
    }

    [Fact]
    public void OnlySelectedEsNextMethodsGetTheKeyedSignatures()
    {
        Assert.Equal([1, 2], Check("""
            Promise.allKeyed({});
            Promise.allSettledKeyed({});
            """, "es2026"));
        Assert.Empty(Check("""
            function userDefined(Promise: { allKeyed<T>(x: T): string, allSettledKeyed<T>(x: T): number }) {
                const a: string = Promise.allKeyed(1);
                const b: number = Promise.allSettledKeyed(2);
            }
            """));
    }

    private static int[] Check(string source, string library = "esnext")
    {
        var path = Path.GetFullPath("keyed-promises.ts");
        var resolver = new ModuleResolver(path, new Dictionary<string, string> { [path] = source },
            TypeScriptProgramOptions.Default with { Lib = [library] });
        var entry = resolver.LoadProgram(path);
        var checker = new TypeChecker(TypeCheckerOptions.Strict with { RespectLoadedLibraries = true, MaxErrors = 30 });
        checker.CheckModules(resolver.GetModulesInOrder(entry), resolver);
        return checker.GetDiagnostics().Select(d => d.Line).Distinct().ToArray();
    }
}
