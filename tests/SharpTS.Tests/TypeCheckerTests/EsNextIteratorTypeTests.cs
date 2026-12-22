using SharpTS.Modules;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

// Inferred results and diagnostic codes compared with tsc 7.1.2 --strict --lib esnext.
public sealed class EsNextIteratorTypeTests
{
    [Fact]
    public void ZipInfersWritableTuplePositionsThroughAliasesAndReadonlyInputs()
    {
        const string source = """
            const I = Iterator;
            const zip = I["zip"];
            const values = zip([[1], ["x"]]).toArray();
            const both: [number, string][] = values;
            const literal = I.zip([[1], ["x"]] as const, { mode: "strict" }).toArray();
            const exact: [1, "x"][] = literal;
            const empty: never[] = I.zip([]).toArray();
            const input: readonly [readonly number[], readonly string[]] = [[1], ["a"]];
            const writable = Iterator.zip(input).toArray()[0];
            writable[0] = 2;
            const mixed: [number, string][] = I.zip([new Set<number>(), I.from(["a"])]).toArray();
            const structural: [number][] = I.zip([{next() { return {value: 1}; }}]).toArray();
            """;
        Assert.Empty(Check(source));
        const string invalid = """

            const wrongA: string = values[0][0];
            const wrongB: number = values[0][1];
            const wrongC: 1 = values[0][0];
            const wrongD: 2 = literal[0][0];
            const wrongE: string = writable[0];
            """;
        Assert.Equal(["TS2322", "TS2322", "TS2322", "TS2322", "TS2322"], Check(source + invalid));
    }

    [Fact]
    public void LongestCombinesPaddingByPositionAndKeepsUndefinedForMissingEntries()
    {
        const string source = """
            const partial = Iterator.zip([[1], ["x"]], { mode: "longest", padding: [false] }).toArray();
            const padded: [number | boolean, string | undefined][] = partial;
            const custom = Iterator.zip([[1], ["x"]], { mode: "longest", padding: ["?", 0] as const }).toArray();
            const complete: [number | "?", string | 0][] = custom;
            const missing: [number | undefined, string | undefined][] = Iterator.zip([[1], ["x"]], { mode: "longest" }).toArray();
            const set: number[][] = Iterator.zip(new Set<number[]>([[1], [2]])).toArray();
            const open: (number | string | boolean | undefined)[][] = Iterator.zip([[1], ["x"]], { mode: "longest", padding: new Set<boolean>([true]) }).toArray();
            """;
        Assert.Empty(Check(source));
        const string invalid = """

            const wrongA: number = partial[0][0];
            const wrongB: string = partial[0][1];
            const wrongC: "?" = custom[0][0];
            const wrongD: number | boolean = custom[0][0];
            const wrongE: string = Iterator.zip(new Set<number[]>()).toArray()[0][0];
            """;
        Assert.Equal(["TS2322", "TS2322", "TS2322", "TS2322", "TS2322"], Check(source + invalid));
    }

    [Fact]
    public void ExplicitPaddingTypesControlResultEvenWhenOmittedOrNarrowerAtTheCallSite()
    {
        const string source = """
            const pair = Iterator.zip<[number[]], [string]>([[1]], { mode: "longest" }).toArray()[0];
            const optional: number | string | undefined = pair[0];
            const keyed = Iterator.zipKeyed<{ x: number[] }, { x: string | boolean }>(
                { x: [1] }, { mode: "longest", padding: { x: false } }).toArray()[0];
            const required: number | string | boolean = keyed.x;
            const missing = Iterator.zipKeyed<{ x: number[] }, { x: string }>({ x: [1] }).toArray()[0];
            const absent: number | string | undefined = missing.x;
            const iterable = Iterator.zip<number[], string>(new Set<number[]>(), { mode: "longest" }).toArray()[0];
            const element: number | string | undefined = iterable[0];
            """;
        Assert.Empty(Check(source));
        const string invalid = """

            const wrongA: number | undefined = pair[0];
            const wrongB: number | boolean = keyed.x;
            const wrongC: number | undefined = missing.x;
            const wrongD: number | undefined = iterable[0];
            """;
        Assert.Equal(["TS2322", "TS2322", "TS2322", "TS2322"], Check(source + invalid));
    }

    [Fact]
    public void EmptyColumnsInferOnlyTheirPaddingAndExplicitUndefinedKeepsUnknown()
    {
        const string source = """
            const key = Symbol();
            const row = Iterator.zipKeyed({ x: [], [key]: [], b: [2] },
                { mode: "longest", padding: { x: false, [key]: "na" } }).toArray()[0];
            const x: boolean = row.x;
            const s: string = row[key];
            const pair = Iterator.zip([[], [1]], { mode: "longest", padding: [false] }).toArray()[0];
            const first: boolean = pair[0];
            const unknownPad = Iterator.zip([[1], ["a"]], { mode: "longest", padding: undefined }).toArray();
            """;
        Assert.Empty(Check(source));
        const string invalid = """

            const wrongX: number = row.x;
            const wrongS: boolean = row[key];
            const wrongFirst: number = pair[0];
            const wrongPad: number | undefined = unknownPad[0][0];
            """;
        Assert.Equal(["TS2322", "TS2322", "TS2322", "TS2322"], Check(source + invalid));
    }

    [Fact]
    public void ZipKeyedTracksOptionalSkippedAndSymbolFieldsWithPerKeyPadding()
    {
        const string source = """
            const key = Symbol();
            const zip = Iterator.zipKeyed;
            const values = zip({ a: [1], b: ["x"], skip: undefined, [key]: [true] }).toArray()[0];
            const n: number = values.a;
            const s: string = values.b;
            const flag: boolean = values[key];
            values.a = 5;
            const padded = zip({ a: [1], b: ["x"] }, { mode: "longest", padding: { a: false } }).toArray()[0];
            const a: number | boolean = padded.a;
            const b: string | undefined = padded.b;
            const exact = zip({ x: [1], y: ["y"] } as const, { mode: "longest", padding: { x: "?" } as const }).toArray()[0];
            const narrow: 1 | "?" = exact.x;
            const omit: never[] = zip({ x: undefined }).toArray();
            function maybe(inputs: {a?: number[], b: string[]}) {
                const row = zip(inputs).toArray()[0];
                const first: number | undefined = row.a;
                const second: string = row.b;
            }
            """;
        Assert.Empty(Check(source));
        const string invalid = """

            const wrongA: string = values.a;
            const wrongB: number = values.b;
            const wrongC: string = values[key];
            const wrongD: number = padded.a;
            const wrongE: string = padded.b;
            const wrongF: 1 = exact.x;
            const wrongG = values.skip;
            """;
        Assert.Equal(["TS2322", "TS2322", "TS2322", "TS2322", "TS2322", "TS2322", "TS2339"], Check(source + invalid));
    }

    [Fact]
    public void InstanceHelpersPreserveElementAndReturnTypesOnGeneratorsAndIterators()
    {
        const string source = """
            const values = Iterator.from([1, 2, 3]);
            const chunks = values["chunks"];
            const groups: number[][] = chunks(2).take(1).toArray();
            const joined: string = Iterator.concat([1], ["x"]).chunks(2).join(":");
            const has: boolean = Iterator.concat([1], ["x"]).includes("x", 1);
            const i: IteratorObject<number[]> = values.chunks(2);
            const s: string = i.join(undefined);
            function* generate(): Generator<number> { yield 1; }
            const fromGenerator: number[][] = generate().chunks(1).toArray();
            const literal = Iterator.from([1] as const).chunks(1).toArray();
            const exact: 1[][] = literal;
            const matches: boolean = generate().includes(1, undefined);
            """;
        Assert.Empty(Check(source));
        const string invalid = """

            const wrongA: string[][] = chunks(2).toArray();
            const wrongB: number = values.join();
            const wrongC: number = values.includes(1);
            const wrongD: string[][] = generate().chunks(1).toArray();
            const wrongE: 2[][] = literal;
            """;
        Assert.Equal(["TS2322", "TS2322", "TS2322", "TS2322", "TS2322"], Check(source + invalid));
    }

    [Fact]
    public void PrototypeHelpersAreTypedThroughConstructorAliases()
    {
        const string source = """
            const I = Iterator;
            const join = I.prototype.join;
            const chunks = I["prototype"]["chunks"];
            const includes = Iterator.prototype.includes;
            const text: string = join();
            const groups: any[][] = chunks(2).toArray();
            const present: boolean = includes("x", 1);
            """;
        Assert.Empty(Check(source));
        Assert.Equal(["TS2345", "TS2345", "TS2345"], Check(source + "\njoin(2); chunks(false); includes(1, '2');"));
    }

    [Theory]
    [InlineData("Iterator.zip()", "TS2554")]
    [InlineData("Iterator.zip<[], [], []>([])", "TS2558")]
    [InlineData("Iterator.zip<string>([[1]])", "TS2344")]
    [InlineData("Iterator.zipKeyed<{ x: number[] }>({ x: ['a'] })", "TS2769")]
    [InlineData("Iterator.zip<[number[]], [string]>([[1]], { mode: 'longest', padding: [false] })", "TS2769")]
    [InlineData("Iterator.zipKeyed<{ x: number[] }, { x: string }>({ x: [1] }, { mode: 'longest', padding: { x: false } })", "TS2769")]
    [InlineData("Iterator.zip([[1]], {}, {})", "TS2554")]
    [InlineData("Iterator.zip([[1], 'text'])", "TS2769")]
    [InlineData("Iterator.zip({ a: [1] })", "TS2769")]
    [InlineData("Iterator.zip([{ next() { return 1; } }])", "TS2769")]
    [InlineData("Iterator.zip([[1]], { mode: 'invalid' })", "TS2769")]
    [InlineData("Iterator.zip([[1]], { padding: [0] })", "TS2769")]
    [InlineData("Iterator.zip([[1]], { mode: 'longest', padding: {} })", "TS2769")]
    [InlineData("Iterator.zipKeyed(null)", "TS2769")]
    [InlineData("Iterator.zipKeyed('text')", "TS2769")]
    [InlineData("Iterator.zipKeyed({ x: [1] }, { mode: 'strict', padding: { x: 0 } })", "TS2769")]
    [InlineData("Iterator.zipKeyed({ x: [1] }, { mode: 'longest', padding: true })", "TS2769")]
    [InlineData("Iterator.from([1]).chunks()", "TS2554")]
    [InlineData("Iterator.from([1]).chunks('2')", "TS2345")]
    [InlineData("Iterator.from([1]).join(2)", "TS2345")]
    [InlineData("Iterator.from([1]).includes()", "TS2554")]
    [InlineData("Iterator.from([1]).includes('1')", "TS2345")]
    [InlineData("Iterator.concat([1]).includes(1, true)", "TS2345")]
    [InlineData("Iterator.zip([[1]]).chunks(2).includes(1)", "TS2345")]
    [InlineData("Iterator.zip([[1]]).map(row => row[0]).includes('1')", "TS2345")]
    [InlineData("Iterator.zipKeyed({x:[1]}).map(row => row.x).includes('1')", "TS2345")]
    public void RejectsInvalidArguments(string expression, string expected)
    {
        Assert.Equal(expected, Assert.Single(Check(expression + ";")));
    }

    [Theory]
    [InlineData("Iterator.zip([[1]])")]
    [InlineData("Iterator.zipKeyed({a: [1]})")]
    [InlineData("Iterator.from([1]).chunks(1)")]
    [InlineData("Iterator.from([1]).join()")]
    [InlineData("Iterator.from([1]).includes(1)")]
    [InlineData("Iterator.prototype.join")]
    [InlineData("Iterator.concat([1])['chunks'](2)")]
    public void StableLibraryDoesNotExposeNewProposals(string expression)
    {
        Assert.Empty(Check(expression + ";"));
        Assert.Single(Check(expression + ";", "es2026"));
    }

    [Fact]
    public void FixedTupleArgumentsAreExpandedBeforeCheckingZipCalls()
    {
        const string source = """
            declare const args: [number[][], { mode: "strict" }];
            const values: number[][] = Iterator.zip(...args).toArray();
            declare const keyed: readonly [{ x: number[] }, { mode: "longest"; padding: { x: string } }];
            const row = Iterator.zipKeyed(...keyed).toArray()[0];
            const value: number | string = row.x;
            declare const options: [{ mode: "strict" }];
            const pair: [number, string][] = Iterator.zip([[1], ["a"]], ...options).toArray();
            """;
        Assert.Empty(Check(source));
        Assert.Equal(["TS2322"], Check(source + "\nconst bad: number = row.x;"));
        Assert.Equal(["TS2554"], Check("declare const args: [number[][], {}, {}]; Iterator.zip(...args);"));
        Assert.Equal(["TS2554"], Check("declare const args: []; Iterator.zipKeyed(...args);"));
    }

    [Fact]
    public void LongestOptionsRetainPaddingAcrossAlternatives()
    {
        const string source = """
            declare const options: { mode: "shortest" } | { mode: "longest"; padding: [string] };
            const rows = Iterator.zip([[1], [2, 3]], options).toArray();
            const padded: number | string | undefined = rows[1][0];
            const second: number | undefined = rows[1][1];
            declare const keyed: { mode: "strict" } | { mode: "longest"; padding: { x: string } };
            const row = Iterator.zipKeyed({ x: [1], y: [2, 3] }, keyed).toArray()[0];
            const x: number | string | undefined = row.x;
            const y: number | undefined = row.y;
            """;
        Assert.Empty(Check(source));
        Assert.Equal(["TS2322", "TS2322"], Check(source + """

            const bad: number | undefined = rows[1][0];
            const badKeyed: number | undefined = row.x;
            """));
    }

    [Fact]
    public void UndefinedPaddingAlternativesPreserveBothMissingAndSuppliedValues()
    {
        const string source = """
            declare const options: { mode: "longest"; padding: [string] | undefined };
            const first = Iterator.zip([[1]], options).toArray()[0][0];
            const left: number | string | undefined = first;
            declare const keyed: { mode: "longest"; padding: { x: boolean } | undefined };
            const second = Iterator.zipKeyed({ x: [1] }, keyed).toArray()[0].x;
            const right: number | boolean | undefined = second;
            """;
        Assert.Empty(Check(source));
        Assert.Equal(["TS2322", "TS2322", "TS2322", "TS2322"], Check(source + """

            const bad1: number | undefined = first;
            const bad2: number | string = first;
            const bad3: number | undefined = second;
            const bad4: number | boolean = second;
            """));
    }

    [Fact]
    public void IteratorObjectRequiresMoreThanTheNextProtocol()
    {
        const string source = """
            function consume(it: IteratorObject<number>) { it.chunks(1); }
            function protocol(it: Iterator<number>) { it.next(); }
            const bare = { next() { return { value: 1, done: false }; } };
            protocol(bare);
            consume(Iterator.from([1]));
            function* values(): Generator<number> { yield 1; }
            consume(values());
            """;
        Assert.Empty(Check(source));
        Assert.Equal(["TS2345", "TS2345"], Check(source + """

            consume(bare);
            declare const iter: Iterator<number>;
            consume(iter);
            """));
    }

    [Fact]
    public void IteratorHelperKeysRespectLibraryAndReceiver()
    {
        const string source = """
            const chunks: keyof IteratorObject<number> = "chunks";
            const join: keyof Generator<string> = "join";
            const includes: keyof Generator<boolean> = "includes";
            """;
        Assert.Empty(Check(source));
        Assert.Equal(["TS2322"], Check("const missing: keyof Iterator<number> = 'chunks';"));
        Assert.Equal(["TS2322"], Check("const missing: keyof Generator<number> = 'join';", "es2026"));
    }

    [Fact]
    public void UnionOrderDoesNotExposeIteratorObjectMembersOnTheProtocol()
    {
        Assert.Equal(["TS2339", "TS2339"], Check("""
            function left(it: IteratorObject<number> | Iterator<number>) { it.chunks(1); }
            function right(it: Iterator<number> | IteratorObject<number>) { it.chunks(1); }
            """));
    }

    [Fact]
    public void ProtocolOnlyIteratorsDoNotInheritIteratorObjectHelpers()
    {
        const string source = """
            declare const iter: Iterator<number>;
            declare const iterable: IterableIterator<number>;
            iter.chunks(2);
            iterable.includes(1);
            """;
        Assert.Equal(["TS2339", "TS2339"], Check(source));
    }

    [Fact]
    public void KeyedFallbackReturnsUnknownAndLocalMethodsStillUseTheirOwnSignatures()
    {
        const string source = """
            const unknownRecord = Iterator.zipKeyed({ x: 1 }).toArray()[0];
            const value: unknown = unknownRecord.x;
            function local(Iterator: { zip(input: number): boolean; zipKeyed(input: boolean): number }) {
                const zip = Iterator.zip;
                const b: boolean = zip(1);
                const n: number = Iterator.zipKeyed(false);
            }
            """;
        Assert.Empty(Check(source));
        Assert.Equal("TS2322", Assert.Single(Check(source + "\nconst n: number = unknownRecord.x;")));
    }

    private static string[] Check(string source, string library = "esnext")
    {
        string path = Path.GetFullPath(Path.Combine("esnext-iterator", "main.ts"));
        var resolver = new ModuleResolver(path, new Dictionary<string, string> { [path] = source },
            TypeScriptProgramOptions.Default with { Lib = [library] });
        var checker = new TypeChecker(TypeCheckerOptions.Strict with { RespectLoadedLibraries = true });
        checker.CheckModules(resolver.GetModulesInOrder(resolver.LoadProgram(path)), resolver);
        return checker.GetDiagnostics().Select(d => d.TsCode ?? d.ToString()).ToArray();
    }
}
