using SharpTS.Modules;
using SharpTS.Tests.Infrastructure;
using Xunit;

namespace SharpTS.Tests.SharedTests;

public class Uint8ArrayCodecTests
{
    [Theory, ModeData]
    public void GlobalAndPrototypeLookupsSeeTheSameMethods(ExecutionMode mode)
    {
        const string source = """
            const U: any = (globalThis as any).Uint8Array;
            const bytes: any = U.fromHex("ff");
            console.log(U === Uint8Array, bytes.constructor === U, bytes.toHex === U.prototype.toHex);
            console.log("fromHex" in U, "toHex" in bytes, Object.hasOwn(bytes, "toHex"));
            delete U.prototype.toHex;
            console.log("toHex" in bytes, typeof bytes.toHex);
            """;
        Assert.Equal("true true true\ntrue true false\nfalse undefined\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DynamicallyConstructedViewsRetainTheirBrand(ExecutionMode mode)
    {
        const string source = """
            function exercise(U: any, Other: any) {
                const encode = U.prototype.toHex;
                const all = new U([1, 2, 3, 4]);
                console.log(encode.call(new U()), encode.call(new U(2)), encode.call(new U(all.buffer, 1, 2)));
                try { encode.call(new Other(2)); } catch (e) { console.log(e instanceof TypeError); }
            }
            exercise(Uint8Array, Float64Array);
            """;
        Assert.Equal(" 0000 0203\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void LibrarySignaturesAndRuntimeResultsAgree(ExecutionMode mode)
    {
        const string source = """
            console.log(Uint8Array.fromHex("00FF").toHex());
            const bytes: Uint8Array = Uint8Array.fromBase64("Zm8=");
            const encoded: string = bytes.toBase64();
            const hex: string = bytes.toHex();
            const first: { read: number; written: number } = bytes.setFromHex("ffff");
            const second: { read: number; written: number } = bytes.setFromBase64("Zg==");
            console.log(encoded, hex, first.read, first.written, second.read, second.written);
            """;
        Assert.Equal("00ff\nZm8= 666f 4 2 4 1\n", TestHarness.RunWithLibraries(
            source, mode, TypeScriptProgramOptions.Default with { Lib = ["esnext", "dom"] }));
    }

    [Theory, ModeData]
    public void EncodesBothAlphabetsAndDecodesAsciiWhitespace(ExecutionMode mode)
    {
        const string source = """
            const U: any = Uint8Array;
            const bytes: any = U.fromHex("FBff");
            console.log(bytes instanceof Uint8Array, bytes.length, bytes.toHex());
            console.log(bytes.toBase64(), bytes.toBase64({alphabet: "base64url", omitPadding: 1}));
            console.log(U.fromBase64("-_8", {alphabet: "base64url"}).toHex());
            console.log(U.fromBase64("\t+ /8=\r\n").toHex());
            console.log(U.fromHex("").length, U.fromBase64("").length, new Uint8Array(0).length);
            """;
        Assert.Equal("true 2 fbff\n+/8= -_8\nfbff\nfbff\n0 0 0\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void Base64LastChunkHandlingAndInvalidInput(ExecutionMode mode)
    {
        const string source = """
            const U: any = Uint8Array;
            console.log(U.fromBase64("Zg", {lastChunkHandling: "loose"}).toHex());
            console.log(U.fromBase64("Zg==", {lastChunkHandling: "strict"}).toHex());
            console.log(U.fromBase64("Zm9vYmE", {lastChunkHandling: "stop-before-partial"}).toHex());
            for (const input of ["Zg", "Zh==", "Zg===", "Zg==!", "-_8="]) {
                try { U.fromBase64(input, {lastChunkHandling: "strict"}); }
                catch (error) { console.log(error instanceof SyntaxError); }
            }
            for (const input of ["a", "GG", "00 f"]) {
                try { U.fromHex(input); } catch (error) { console.log(error instanceof SyntaxError); }
            }
            """;
        Assert.Equal("66\n66\n666f6f\n" + string.Concat(Enumerable.Repeat("true\n", 8)),
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void ViewsRespectBoundsAndOnlyConsumeCompleteChunks(ExecutionMode mode)
    {
        const string source = """
            const all: any = new Uint8Array([1, 2, 3, 4, 5, 6]);
            const view: any = new Uint8Array(all.buffer, 1, 4);
            console.log(view.toHex(), view.toBase64());
            const a = view.setFromHex("aabbccdd00");
            console.log(a.read, a.written, all.toHex());
            const b = view.setFromBase64("Zm9vYmFy");
            console.log(b.read, b.written, all.toHex());
            const c = view.setFromBase64("Z g==");
            console.log(c.read, c.written, all.toHex());
            const d = view.setFromBase64("Zm9vYQ", {lastChunkHandling: "stop-before-partial"});
            console.log(d.read, d.written, all.toHex());
            const empty: any = new Uint8Array(0);
            console.log(empty.setFromHex("ff").read, empty.setFromBase64("Zm9v").written);
            """;
        Assert.Equal("02030405 AgMEBQ==\n8 4 01aabbccdd06\n4 3 01666f6fdd06\n5 1 01666f6fdd06\n4 3 01666f6fdd06\n0 0\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void SyntaxErrorsRetainOnlyCompletedWrites(ExecutionMode mode)
    {
        const string source = """
            const all: any = new Uint8Array([1, 2, 3, 4, 5, 6, 7]);
            const view: any = new Uint8Array(all.buffer, 1, 5);
            try { view.setFromHex("aaa"); } catch (e) { console.log(e instanceof SyntaxError, all.toHex()); }
            try { view.setFromHex("aaag"); } catch (e) { console.log(e instanceof SyntaxError, all.toHex()); }
            try { view.setFromBase64("MjYyZm.9v"); } catch (e) { console.log(e instanceof SyntaxError, all.toHex()); }
            """;
        Assert.Equal("true 01020304050607\ntrue 01aa0304050607\ntrue 01323632050607\n",
            TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void OptionsAreReadOnceInOrderAndNeverStringified(ExecutionMode mode)
    {
        const string source = """
            const U: any = Uint8Array;
            const bytes: any = new Uint8Array([0]);
            let log = "";
            const options: any = {
                get alphabet() { log += "A"; bytes[0] = 255; return "base64url"; },
                get omitPadding() { log += "P"; return true; },
                get lastChunkHandling() { log += "C"; return "strict"; }
            };
            console.log(bytes.toBase64(options), log);
            console.log(U.fromBase64("_w==", options).toHex(), log);
            const fake: any = {toString() { log += "X"; return "base64"; }};
            for (const invalid of [null, 1, "base64", {alphabet: fake}, {lastChunkHandling: "other"}]) {
                try { U.fromBase64("Zg==", invalid); } catch (e) { console.log(e instanceof TypeError); }
            }
            try { bytes.setFromBase64(fake, options); } catch (e) { console.log(e instanceof TypeError, log); }
            try { U.fromHex(42); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("_w AP\nff APAC\ntrue\ntrue\ntrue\ntrue\ntrue\ntrue APAC\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void MethodsHaveOrdinaryDescriptorsAndRequireExactUint8Brand(ExecutionMode mode)
    {
        const string source = """
            const U: any = Uint8Array;
            const bytes: any = new Uint8Array([9]);
            for (const key of ["fromHex", "fromBase64", "toHex", "toBase64", "setFromHex", "setFromBase64"]) {
                const owner: any = key === "fromHex" || key === "fromBase64" ? U : U.prototype;
                const d: any = Object.getOwnPropertyDescriptor(owner, key);
                console.log(d.value === owner[key], d.value.name, d.value.length, d.writable, d.enumerable, d.configurable);
            }
            const encode: any = bytes.toHex;
            console.log(encode === U.prototype.toHex, encode.call(new Uint8Array([255])));
            for (const other of [null, {}, new Int8Array(1), new Uint8ClampedArray(1)]) {
                try { encode.call(other); } catch (e) { console.log(e instanceof TypeError); }
            }
            try { encode(); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("true fromHex 1 true false true\ntrue fromBase64 1 true false true\n" +
            "true toHex 0 true false true\ntrue toBase64 0 true false true\n" +
            "true setFromHex 1 true false true\ntrue setFromBase64 1 true false true\n" +
            "true ff\ntrue\ntrue\ntrue\ntrue\ntrue\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void StaticFactoriesIgnoreTheirReceiver(ExecutionMode mode)
    {
        const string source = """
            const U: any = Uint8Array;
            const hex: any = U.fromHex;
            const base64: any = U.fromBase64;
            function Foreign() { throw new Error("receiver was constructed"); }
            const first: any = hex.call(Foreign, "ff");
            const second: any = base64.call(Foreign, "Zg==");
            console.log(Object.getPrototypeOf(first) === U.prototype, first.toHex());
            console.log(Object.getPrototypeOf(second) === U.prototype, second.toHex());
            console.log(hex("AA").toHex(), base64("YQ==").toHex());
            """;
        Assert.Equal("true ff\ntrue 66\naa 61\n", TestHarness.Run(source, mode));
    }

    [Theory, ModeData]
    public void DetachmentDuringOptionLookupIsObserved(ExecutionMode mode)
    {
        const string source = """
            const bytes: any = new Uint8Array([1]);
            const options: any = { get alphabet() {
                structuredClone(bytes.buffer, {transfer: [bytes.buffer]});
                return "base64";
            }};
            try { bytes.toBase64(options); } catch (e) { console.log(e instanceof TypeError); }
            try { bytes.toHex(); } catch (e) { console.log(e instanceof TypeError); }
            try { bytes.setFromHex(""); } catch (e) { console.log(e instanceof TypeError); }
            try { bytes.setFromBase64(""); } catch (e) { console.log(e instanceof TypeError); }
            """;
        Assert.Equal("true\ntrue\ntrue\ntrue\n", TestHarness.Run(source, mode));
    }
}
