using SharpTS.Modules;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.TypeCheckerTests;

public sealed class Uint8ArrayConversionTypeTests
{
    [Fact]
    public void ConstructedViewsKeepConversionsFromTheSelectedLibrary()
    {
        const string source = """
            const bytes = new Uint8Array([1, 2]);
            const text: string = bytes.slice().toHex();
            const base64: string = bytes.subarray(1).toBase64();
            const badHex: number = bytes.slice().toHex();
            const badBase64: number = bytes.subarray(1).toBase64();
            """;
        Assert.Equal([4, 5], Check(source, "es2026"));
        Assert.Equal([2, 3, 4, 5], Check(source, "es2025"));
    }

    [Fact]
    public void SliceCopiesToAnArrayBufferWhileSubarraySharesTheOriginalBuffer()
    {
        const string source = """
            const bytes = new Uint8Array(new SharedArrayBuffer(8));
            const copy: Uint8Array<ArrayBuffer> = bytes.slice();
            const view: Uint8Array<SharedArrayBuffer> = bytes.subarray(1);
            const badCopy: Uint8Array<SharedArrayBuffer> = bytes.slice();
            const badView: Uint8Array<ArrayBuffer> = bytes.subarray(1);
            """;
        Assert.Equal([4, 5], Check(source, "es2026"));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("default")]
    [InlineData("esnext")]
    public void ConversionsKeepTheirElementStringAndCountTypes(string profile)
    {
        const string source = """
            const hex: Uint8Array = Uint8Array.fromHex("00ff");
            const base: Uint8Array = Uint8Array.fromBase64("_w", { alphabet: "base64url", lastChunkHandling: "loose" });
            const view = new Uint8Array(4);
            const upper: string = view.toHex().toUpperCase();
            const encoded: string = view.toBase64({ alphabet: "base64", omitPadding: true });
            const count: { read: number, written: number } = view.setFromHex("ab");
            const read: number = view.setFromBase64("AA==", { lastChunkHandling: "strict" }).read;
            const written: number = view.setFromBase64("YQ", { lastChunkHandling: "stop-before-partial" }).written;
            const byte: number = Uint8Array["fromHex"]("00")[0];
            const chained: string = Uint8Array.fromBase64("YQ==")["toHex"]();
            function encode(bytes: Uint8Array): string { return bytes.toBase64(undefined); }
            function local(Uint8Array: { fromHex(n: number): number }): number { return Uint8Array.fromHex(1); }
            """;
        Assert.Empty(Check(source, profile));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("default")]
    [InlineData("esnext")]
    public void InvalidOptionsAndReturnTypesAreRejected(string profile)
    {
        const string source = """
            const bytes = new Uint8Array(3);
            Uint8Array.fromHex(42);
            Uint8Array.fromBase64("AA", { alphabet: "hex" });
            bytes.setFromBase64("AA", { lastChunkHandling: "partial" });
            bytes.toBase64({ omitPadding: "no" });
            bytes.setFromHex(42);
            const badHex: number = Uint8Array.fromHex("aa");
            const badBase: string = Uint8Array.fromBase64("AA==");
            const badText: number = bytes.toHex();
            const badEncoded: number = bytes["toBase64"]();
            const badRead: string = bytes.setFromHex("aa").read;
            const badWritten: string = bytes.setFromBase64("AA==").written;
            new Uint8ClampedArray(2).toHex();
            Int8Array.fromBase64("AA==");
            """;
        Assert.Equal(Enumerable.Range(2, 13), Check(source, profile));
    }

    private static int[] Check(string source, string profile)
    {
        string path = Path.GetFullPath("uint8-conversions.ts");
        var options = profile switch
        {
            "none" => TypeScriptProgramOptions.Default with { NoLib = true },
            "esnext" or "es2026" or "es2025" => TypeScriptProgramOptions.Default with { Lib = [$"lib.{profile}.d.ts", "lib.dom.d.ts"] },
            _ => TypeScriptProgramOptions.Default,
        };
        var resolver = new ModuleResolver(path, new Dictionary<string, string> { [path] = source }, options);
        var checker = new TypeChecker(TypeCheckerOptions.Strict with
        {
            RespectLoadedLibraries = profile is "esnext" or "es2026" or "es2025", MaxErrors = 30
        });
        checker.CheckModules(resolver.GetModulesInOrder(resolver.LoadProgram(path)), resolver);
        return checker.GetDiagnostics().Select(d => d.Line).Distinct().ToArray();
    }
}
