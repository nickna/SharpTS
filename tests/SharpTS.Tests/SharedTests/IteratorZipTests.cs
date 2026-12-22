using SharpTS.Modules;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public sealed class IteratorZipTests
{
    [Theory, ModeData]
    public void ZipKeyedSnapshotsStringPrototypeKeysAndChecksEnumerabilityLazily(ExecutionMode mode)
    {
        const string source = """
            const proto: any = String.prototype;
            const key = Symbol("column");
            Object.defineProperty(proto, "first", {
                enumerable: true,
                get() {
                    delete proto.removed;
                    proto.later = [4];
                    return [1];
                }
            });
            proto.removed = [2];
            proto[key] = [3];
            const row = Iterator.zipKeyed(proto).next().value;
            console.log(row.first, row[key], "removed" in row, "later" in row);
            """;
        Assert.Equal("1 3 false false\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void EsNextDeclarationsComposeWithBothKindsOfRows(ExecutionMode mode)
    {
        const string source = """
            const zip = Iterator.zip;
            const pairs = zip([[1, 2], ["red", "blue"]] as const);
            const labels: string = pairs.map(row => row[0] + "=" + row[1]).join(", ");
            const rows = Iterator.zipKeyed(
                { label: ["a", "b"], count: [3] },
                { mode: "longest", padding: { count: 0 } }
            );
            const padded: boolean = rows.map(row => row.count).includes(0, 1);
            const groups: string = Iterator.concat([1, 2], [3]).chunks(2).join(" / ");
            console.log(labels, padded, groups);
            """;
        Assert.Equal("1=red, 2=blue true 1,2 / 3\n", TestHarness.RunWithLibraries(source, mode,
            TypeScriptProgramOptions.Default with { Lib = ["es2026", "esnext.iterator", "dom"] }));
    }

    [Theory, ModeData]
    public void StaticCallsAndAliasesComposeWithIteratorHelpers(ExecutionMode mode)
    {
        const string source = """
            console.log(Iterator.zip([]).next().done, Iterator.zipKeyed({}).next().done);
            const pairs = Iterator.zip([[1, 2, 3], [4, 5]]);
            console.log(pairs.map(row => row[0] + row[1]).toArray().join(","));
            const keyed = Iterator.zipKeyed({ n: [1, 2], s: ["a", "b"] });
            console.log(keyed.map(row => row.s + row.n).toArray().join(","));
            const I: any = Iterator;
            const name: string = "zip";
            const zip = I[name], zipKeyed = I[name + "Keyed"];
            console.log(zip.length, zipKeyed.length, zip === I.zip, I === (globalThis as any).Iterator);
            const rows = zip([Iterator.concat([1], [2]), new Set([3, 4])]);
            console.log(rows.next().value.join(","), rows.take(1).toArray()[0].join(","));
            console.log(zipKeyed({ a: [9] }).next().value.a);
            """;
        Assert.Equal("true true\n5,7\na1,b2\n1 1 true true\n1,3 2,4\n9\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LengthModesAndCustomPadding(ExecutionMode mode)
    {
        const string source = """
            const pairs = [[1], [10, 20, 30], []];
            console.log(Iterator.zip(pairs, {mode: "shortest"}).toArray().length);
            const rows = Iterator.zip(pairs, {mode: "longest", padding: [0]});
            for (const row of rows) console.log(row.length, row[0], row[1], row[2]);
            const equal = Iterator.zip([[1], [2]], {mode: "strict"});
            console.log(equal.next().value.join(":"), equal.next().done);
            const keyed = Iterator.zipKeyed({ a: [], b: [true, false], missing: undefined },
                {mode: "longest", padding: {a: null}});
            for (const row of keyed) console.log(row.a, row.b, "missing" in row);
            console.log(Iterator.zip([[], []], {mode: "longest"}).next().done);
            console.log(Iterator.zipKeyed({ a: undefined }).next().done);
            """;
        Assert.Equal("0\n3 1 10 undefined\n3 0 20 undefined\n3 0 30 undefined\n1:2 true\n" +
            "null true false\nnull false false\ntrue\ntrue\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void CapturesNextAndReadsBoundedPaddingBeforeFirstPull(ExecutionMode mode)
    {
        const string source = """
            function input(label) {
                return {
                    label,
                    [Symbol.iterator]() {
                        console.log("open", this.label);
                        return this;
                    },
                    get next() {
                        console.log("next", this.label);
                        return function() {
                            console.log("pull", this.label);
                            return { value: this.label };
                        };
                    },
                    return() { console.log("close", this.label); return {}; }
                };
            }
            function* outer() { yield input("a"); yield input("b"); console.log("end"); }
            function* padding() {
                try { console.log("pad"); yield 1; yield 2; console.log("too far"); }
                finally { console.log("pad closed"); }
            }
            const z = Iterator.zip(outer(), {
                get mode() { console.log("mode"); return "longest"; },
                get padding() { console.log("padding"); return padding(); }
            });
            console.log("ready");
            console.log(z.next().value.join(","));
            console.log(z.return().done, z.next().done);
            """;
        Assert.Equal("mode\npadding\nopen a\nnext a\nopen b\nnext b\nend\npad\npad closed\nready\n" +
            "pull a\npull b\na,b\nclose b\nclose a\ntrue true\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void KeyedSnapshotsKeysButReadsLiveDescriptorsAndProducesNullPrototypeRows(ExecutionMode mode)
    {
        const string source = """
            const s = Symbol("s");
            const inputs = {
                get x() { console.log("x"); delete this.later; this.extra = [55]; return [1]; },
                later: [99],
                get [s]() { console.log("symbol"); return [2, 3]; },
                get 2() { console.log("index"); return [4]; }
            };
            Object.defineProperty(inputs, "hidden", { get() { throw "hidden"; } });
            Object.setPrototypeOf(inputs, { inherited: [6] });
            const z = Iterator.zipKeyed(inputs, { mode: "longest", padding: {
                get x() { console.log("pad x"); return "px"; },
                get [s]() { console.log("pad s"); return "ps"; }
            } });
            const a = z.next().value;
            const b = z.next().value;
            console.log(Object.keys(a).join(","), Object.getOwnPropertySymbols(a)[0] === s);
            console.log(Object.getPrototypeOf(a) === null, a[2], a.x, a[s]);
            console.log(a !== b, b[2], b.x, b[s], z.next().done);
            """;
        Assert.Equal("index\nx\nsymbol\npad x\npad s\n2,x true\ntrue 4 1 2\ntrue undefined px 3 true\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void ProxyKeysAreAcquiredInTrapOrderWithOneDescriptorReadPerKey(ExecutionMode mode)
    {
        const string source = """
            const s = Symbol("s");
            const inputs = new Proxy({ x: [1], [s]: [3] }, {
                ownKeys() { console.log("keys"); return [s, "x"]; },
                getOwnPropertyDescriptor(target, k) {
                    console.log("descriptor", k === s);
                    return Object.getOwnPropertyDescriptor(target, k);
                },
                get(target, k) { console.log("get", k === s); return target[k]; }
            });
            const row = Iterator.zipKeyed(inputs).next().value;
            console.log(row.x, row[s]);
            """;
        Assert.Equal("keys\ndescriptor true\nget true\ndescriptor false\nget false\n1 3\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void ShortestAndEarlyReturnCloseOnlyOpenColumnsInReverseOrder(ExecutionMode mode)
    {
        const string source = """
            function input(label, done) {
                return {
                    next() { console.log("pull", label); return {done, value: label}; },
                    return() { console.log("close", label); return {}; }
                };
            }
            const z = Iterator.zip([input("a"), input("b", true), input("c")]);
            console.log(z.next().done, z.next().done);
            const early = Iterator.zipKeyed({a: input("x"), b: input("y")});
            console.log(early.return(9).value, early.return().done, early.next().done);
            for (const row of Iterator.zip([input("p"), input("q")])) {
                console.log(row.join(""));
                break;
            }
            """;
        Assert.Equal("pull a\npull b\nclose c\nclose a\ntrue true\nclose y\nclose x\nundefined true true\n" +
            "pull p\npull q\npq\nclose q\nclose p\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void StrictProbesDoneWithoutReadingExtraValueAndClosesOnEitherMismatch(ExecutionMode mode)
    {
        const string source = """
            const extra = {
                next() { return { get value() { throw "read too far"; } }; },
                return() { console.log("close extra"); return {}; }
            };
            const first = Iterator.zip([[], extra], {mode: "strict"});
            try { first.next(); } catch (e) { console.log(e instanceof TypeError); }
            console.log(first.next().done);
            function* more() { try { yield 1; yield 2; } finally { console.log("close more"); } }
            const second = Iterator.zipKeyed({a: more(), b: [3]}, {mode: "strict"});
            console.log(second.next().value.b);
            try { second.next(); } catch (e) { console.log(e instanceof TypeError); }
            console.log(second.next().done);
            """;
        Assert.Equal("close extra\ntrue\ntrue\n3\nclose more\ntrue\ntrue\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void ValidatesOptionsBeforeAcquisitionAndRejectsPrimitiveColumns(ExecutionMode mode)
    {
        const string source = """
            const inputs = { get [Symbol.iterator]() { throw "too early"; } };
            for (const options of [null, 2, { mode: "other" }, { mode: null },
                { mode: "longest", padding: null }, { mode: "longest", padding: "bad" }]) {
                try { Iterator.zip(inputs, options); }
                catch (e) { console.log(e instanceof TypeError); }
            }
            const options = { get padding() { throw "not longest"; } };
            console.log(Iterator.zip([[1]], options).next().value[0]);
            for (const item of [null, undefined, 1, true, "ab", Symbol(), 1n]) {
                try { Iterator.zip([item]); } catch (e) { console.log(e instanceof TypeError); }
            }
            try { Iterator.zip("ab"); } catch (e) { console.log(e instanceof TypeError); }
            try { Iterator.zipKeyed(null); } catch (e) { console.log(e instanceof TypeError); }
            const invalid = Iterator.zip([{}]);
            console.log("acquired");
            try { invalid.next(); } catch (e) { console.log(e instanceof TypeError); }
            const bare = { [Symbol.iterator]: null, next() { return { value: "bare" }; } };
            console.log(Iterator.zip([bare]).next().value[0]);
            try { Iterator.zip([{ [Symbol.iterator]: 0, next() { return {}; } }]); }
            catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal(string.Concat(Enumerable.Repeat("true\n", 6)) + "1\n" +
            string.Concat(Enumerable.Repeat("true\n", 9)) + "acquired\ntrue\nbare\ntrue\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void FailuresDuringAcquisitionOrPaddingCloseEarlierInputs(ExecutionMode mode)
    {
        const string source = """
            const marker = {};
            function input(label) {
                return {
                    next() { throw "unexpected pull"; },
                    return() { console.log("close", label); throw "ignored"; }
                };
            }
            function* sources() {
                try {
                    yield input("first");
                    yield input("second");
                    yield { get next() { throw marker; } };
                } finally { console.log("outer"); }
            }
            try { Iterator.zip(sources()); } catch (e) { console.log(e === marker); }
            try { Iterator.zipKeyed({ x: input("x"), get y() { throw marker; } }); }
            catch (e) { console.log(e === marker); }
            const pad = { [Symbol.iterator]() { return { next() { throw marker; } }; } };
            try { Iterator.zip([input("pad")], { mode: "longest", padding: pad }); }
            catch (e) { console.log(e === marker); }
            try { Iterator.zipKeyed({ a: input("key") }, { mode: "longest",
                padding: { get a() { throw marker; } } }); }
            catch (e) { console.log(e === marker); }
            """;
        Assert.Equal("close second\nclose first\nouter\ntrue\nclose x\ntrue\nclose pad\ntrue\nclose key\ntrue\n",
            TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void StepFailureExcludesFailingIteratorAndPreservesOriginalError(ExecutionMode mode)
    {
        const string source = """
            const marker = {};
            function live(label) {
                return {
                    next() { return { value: 1 }; },
                    return() { console.log(label); throw label; }
                };
            }
            const bad = {
                next() { return { get value() { throw marker; } }; },
                return() { console.log("unexpected"); return {}; }
            };
            const z = Iterator.zip([live("a"), bad, live("b")]);
            try { z.next(); } catch (e) { console.log(e === marker); }
            console.log(z.next().done, z.return().done);
            const early = Iterator.zip([live("x"), live("y")]);
            early.next();
            try { early.return(); } catch (e) { console.log("caught", e); }
            console.log(early.next().done);
            """;
        Assert.Equal("b\na\ntrue\ntrue true\ny\nx\ncaught y\ntrue\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void NestedHelpersCannotReenterTheZipAndDoNotRepeatCompletedInputs(ExecutionMode mode)
    {
        const string source = """
            let z;
            const first = {
                next() {
                    console.log("first");
                    try { z.next(); } catch (e) { console.log(e instanceof TypeError); }
                    try { z.return(); } catch (e) { console.log(e instanceof TypeError); }
                    return { done: true };
                }
            };
            z = Iterator.zip([first, [1, 2, 3]], {mode: "longest", padding: [0]});
            console.log(z.map(row => row.join(":")).toArray().join(","));
            """;
        Assert.Equal("first\ntrue\ntrue\n0:1,0:2,0:3\n", TestHarness.RunUnchecked(source, mode));
    }

    [Theory, ModeData]
    public void PaddingUsesOnlyActiveKeysAndKeepsSymbolAndPrototypeNames(ExecutionMode mode)
    {
        const string source = """
            const s = Symbol("column");
            const inputs = { [s]: [], a: new Uint8Array([8]), unused: undefined };
            Object.defineProperty(inputs, "__proto__", { value: [7], enumerable: true });
            const row = Iterator.zipKeyed(inputs, {
                mode: "longest",
                padding: { [s]: 42, get unused() { throw "missing key"; } }
            }).next().value;
            console.log(row[s], row.a, row.__proto__, Object.getPrototypeOf(row) === null);
            const empty = Iterator.zip([], { mode: "longest", padding: {
                [Symbol.iterator]() {
                    return {
                        next() { throw "too far"; },
                        return() { console.log("closed"); return {}; }
                    };
                }
            } });
            console.log(empty.next().done);
            """;
        Assert.Equal("42 8 7 true\nclosed\ntrue\n", TestHarness.RunUnchecked(source, mode));
    }
}
