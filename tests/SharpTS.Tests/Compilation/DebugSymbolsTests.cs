using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using PEPacker;
using SharpTS.Compilation;
using SharpTS.Compilation.Symbols;
using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.Tests.CompilerTests;
using SharpTS.TypeSystem;
using Xunit;

namespace SharpTS.Tests.Compilation;

/// <summary>
/// Covers the compile-time symbol pipeline: a portable PDB whose documents, sequence points and
/// CodeView identity still describe the <i>final</i> assembly after
/// <c>PEPacker.AssemblyReferenceRewriter</c> has rebuilt it.
/// </summary>
/// <remarks>
/// The rewriter drops the debug directory and exposes no hook to preserve it, so SharpTS re-attaches
/// symbols to the finished bytes. These tests pin the two properties that makes safe: the rewriter
/// preserves <c>MethodDef</c> row identity, and the injected directory leaves a loadable image.
/// </remarks>
public partial class DebugSymbolsTests
{
    private const string SourceText = """
        function add(a: number, b: number): number {
          const sum = a + b;
          return sum;
        }
        console.log(add(40, 2));
        """;

    [Fact]
    public void RemainderReductionDoesNotBypassLoopBodySequencePoints()
    {
        const string source = """
            function run(seed: number): number {
              let x: number = seed;
              let sum: number = 0;
              for (let i = 0; i < 10; i++) {
                x += 3;
                sum += x % 7;
              }
              return sum;
            }
            """;
        var artifacts = CompileTypeScript(source, emitDebugSymbols: true);
        var lines = AllSequencePointLines(artifacts);
        Assert.Contains(5, lines);
        Assert.Contains(6, lines);
        var method = StableNumericHotPathTests.FindFunction(Assembly.Load(artifacts.Assembly), "run");
        Assert.DoesNotContain(StableNumericHotPathTests.ReadInstructions(method), i => i.OpCode == OpCodes.Rem_Un);
    }

    [Fact]
    public void ModularSumKeepsTheAccumulatorLiveAtTheLoopBodyBreakpoint()
    {
        const string source = """
            function run(n: number): number {
              let sum = 0;
              for (let i = 0; i < n; i++) {
                sum = (sum + i) % 97;
              }
              return sum;
            }
            """;
        var artifacts = CompileTypeScript(source, emitDebugSymbols: true);
        Assert.Contains(4, AllSequencePointLines(artifacts));
        var method = StableNumericHotPathTests.FindFunction(Assembly.Load(artifacts.Assembly), "run");
        Assert.DoesNotContain(StableNumericHotPathTests.ReadInstructions(method), i => i.OpCode == OpCodes.Rem_Un);
    }

    // ---------------------------------------------------------------- pipeline through the rewriter

    /// <summary>
    /// The gate for the whole debugger effort: symbols must survive the real reference rewriter.
    /// </summary>
    [Fact]
    public void SymbolsSurviveTheRealAssemblyReferenceRewriter()
    {
        var fixture = EmitFixtureAssembly();

        // The rewriter is what erases the debug directory; run the genuine one, not a stand-in.
        byte[] rewritten = RewriteReferences(fixture.Image);
        Assert.Empty(ReadDebugDirectory(rewritten));

        PdbEmitter.VerifyMethodMappingPreserved(fixture.Image, rewritten);

        var pdbMetadata = fixture.DebugInfo.BuildPdbMetadata(
            fixture.MethodDefRowCount, PdbEmitter.ReadLocalSignatureRids(rewritten));
        var pdb = PdbEmitter.Serialize(
            pdbMetadata, PdbEmitter.ReadTypeSystemRowCounts(rewritten), default);

        byte[] final = DebugDirectoryInjector.Inject(
            rewritten, pdb.ContentId, pdb.FormatVersion, "Fixture.pdb", pdb.Checksum);

        AssertCodeViewMatchesPdb(final, pdb.Bytes, "Fixture.pdb");
        AssertLoadable(final);

        var reader = ReadPdb(pdb.Bytes);

        // Documents carry the source path and a SHA-256 hash of exactly what was compiled.
        var document = Assert.Single(reader.Documents.Select(reader.GetDocument));
        Assert.Equal(fixture.DocumentPath, reader.GetString(document.Name));
        Assert.Equal(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(SourceText)), reader.GetBlobBytes(document.Hash));
        Assert.Equal(
            new Guid("3f5162f8-07c6-11d3-9053-00c04fa302a1"),
            reader.GetGuid(document.Language));

        // MethodDebugInformation is parallel to MethodDef: row N describes method N.
        Assert.Equal(fixture.MethodDefRowCount, reader.MethodDebugInformation.Count);

        // ...which means line information must land on the methods it was recorded against, even
        // though the fixture deliberately interleaves body-less interface methods.
        Assert.Equal([10, 11], SequencePointLines(reader, fixture.WithPointsRid));
        Assert.Equal([30], SequencePointLines(reader, fixture.AlsoWithPointsRid));
        Assert.Empty(SequencePointLines(reader, fixture.NoPointsRid));
        Assert.Empty(SequencePointLines(reader, fixture.AbstractRid));
    }

    /// <summary>
    /// A hidden point marks compiler-generated IL so a debugger steps over it rather than blaming
    /// the previous statement.
    /// </summary>
    [Fact]
    public void HiddenSequencePointsAreEncodedAsHidden()
    {
        var fixture = EmitFixtureAssembly(withHiddenPoint: true);
        var pdbMetadata = fixture.DebugInfo.BuildPdbMetadata(
            fixture.MethodDefRowCount, PdbEmitter.ReadLocalSignatureRids(fixture.Image));
        var pdb = PdbEmitter.Serialize(
            pdbMetadata, PdbEmitter.ReadTypeSystemRowCounts(fixture.Image), default);

        var reader = ReadPdb(pdb.Bytes);
        var points = SequencePoints(reader, fixture.AlsoWithPointsRid);

        Assert.Collection(points,
            p => Assert.True(p.IsHidden),
            p => Assert.Equal(30, p.StartLine));
    }

    /// <summary>
    /// Injection appends to a section rather than moving anything, so the metadata a loader reads
    /// must be untouched.
    /// </summary>
    [Fact]
    public void InjectionPreservesAssemblyMetadata()
    {
        var fixture = EmitFixtureAssembly();
        var pdb = PdbEmitter.Serialize(
            fixture.DebugInfo.BuildPdbMetadata(fixture.MethodDefRowCount, _ => 0),
            PdbEmitter.ReadTypeSystemRowCounts(fixture.Image),
            default);

        byte[] injected = DebugDirectoryInjector.Inject(
            fixture.Image, pdb.ContentId, pdb.FormatVersion, "Fixture.pdb", pdb.Checksum);

        Assert.Equal(DescribeMethods(fixture.Image), DescribeMethods(injected));
        AssertLoadable(injected);
    }

    // ---------------------------------------------------------------- end-to-end through ILCompiler

    [Fact]
    public void CompilingWithDebugSymbolsProducesAMatchingPdb()
    {
        var artifacts = CompileTypeScript(SourceText, emitDebugSymbols: true);

        Assert.NotNull(artifacts.Pdb);
        Assert.Equal("output.pdb", artifacts.PdbFileName);
        AssertCodeViewMatchesPdb(artifacts.Assembly, artifacts.Pdb!, "output.pdb");
        AssertLoadable(artifacts.Assembly);

        // Even with nothing recorded yet, the parallel-table invariant has to hold or every future
        // sequence point would be attributed to the wrong method.
        using var peReader = new PEReader(new MemoryStream(artifacts.Assembly, writable: false));
        Assert.Equal(
            peReader.GetMetadataReader().MethodDefinitions.Count,
            ReadPdb(artifacts.Pdb!).MethodDebugInformation.Count);
    }

    // ---------------------------------------------------------------- captured source checksums

    [Theory]
    [InlineData("utf8-bom")]
    [InlineData("utf16-le")]
    [InlineData("utf16-be")]
    public void DebugDocumentsMatchOriginalEncodedSourceBytes(string encodingName)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"sharpts_encoding_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            Encoding encoding = encodingName switch
            {
                "utf8-bom" => new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
                "utf16-le" => new UnicodeEncoding(bigEndian: false, byteOrderMark: true),
                "utf16-be" => new UnicodeEncoding(bigEndian: true, byteOrderMark: true),
                _ => throw new ArgumentOutOfRangeException(nameof(encodingName)),
            };
            string helperPath = Path.Combine(directory, "helper.ts");
            string entryPath = Path.Combine(directory, "main.ts");
            File.WriteAllText(helperPath, """
                export function twice(n: number): number {
                  const doubled = n * 2;
                  return doubled;
                }
                """, encoding);
            File.WriteAllText(entryPath, """
                import { twice } from "./helper";
                const label = "café 🐈";
                console.log(label, twice(21));
                """, encoding);

            var artifacts = CompileModules(entryPath, "encoded");
            var pdb = ReadPdb(artifacts.Pdb!);
            var documents = pdb.Documents.Select(pdb.GetDocument)
                .ToDictionary(document => pdb.GetString(document.Name), document => pdb.GetBlobBytes(document.Hash));

            AssertCodeViewMatchesPdb(artifacts.Assembly, artifacts.Pdb!, "encoded.pdb");
            AssertLoadable(artifacts.Assembly);
            Assert.Equal(SHA256.HashData(File.ReadAllBytes(entryPath)), documents[entryPath]);
            Assert.Equal(SHA256.HashData(File.ReadAllBytes(helperPath)), documents[helperPath]);
            Assert.Contains(SequencePointsByMethod(artifacts), method =>
                method.Key.Contains("twice", StringComparison.Ordinal) && method.Value.Document == "helper.ts");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void DebugChecksumDescribesLoadedBytesWhenFileChangesBeforeEmission()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"sharpts_snapshot_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string entryPath = Path.Combine(directory, "main.ts");
            File.WriteAllText(entryPath, SourceText, new UnicodeEncoding(bigEndian: false, byteOrderMark: true));
            byte[] capturedBytes = File.ReadAllBytes(entryPath);
            SourceDocument? loadedDocument = null;

            var artifacts = CompileModules(entryPath, "snapshot", modules =>
            {
                loadedDocument = Assert.Single(modules).Document;
                File.WriteAllText(entryPath, "console.log(0);", new UTF8Encoding(false));
            });
            var pdb = ReadPdb(artifacts.Pdb!);
            var document = pdb.GetDocument(Assert.Single(pdb.Documents));

            Assert.NotNull(loadedDocument);
            Assert.Equal(SourceText, loadedDocument.Text);
            Assert.Equal(SHA256.HashData(capturedBytes), loadedDocument.Checksum);
            Assert.Equal(SHA256.HashData(capturedBytes), pdb.GetBlobBytes(document.Hash));
            Assert.NotEqual(SHA256.HashData(File.ReadAllBytes(entryPath)), pdb.GetBlobBytes(document.Hash));
            AssertCodeViewMatchesPdb(artifacts.Assembly, artifacts.Pdb!, "snapshot.pdb");
            Assert.Equal([2, 3, 5], AllSequencePointLines(artifacts));
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void VirtualDebugDocumentChecksumMatchesItsEmbeddedSource()
    {
        var document = new SourceDocument("virtual.ts", "const label = \"café\";", isVirtual: true);
        var statements = new Parser(new Lexer(document.Text).ScanTokens())
            .WithSourceDocument(document).ParseOrThrow();
        var typeMap = new TypeChecker().Check(statements);
        var compiler = new ILCompiler(
            "virtual", preserveConstEnums: false, useReferenceAssemblies: true,
            sdkPath: SdkResolver.FindReferenceAssembliesPath())
        {
            EmitDebugSymbols = true,
        };
        compiler.SetSourceDocument(document);
        compiler.Compile(statements, typeMap, new DeadCodeAnalyzer(typeMap).Analyze(statements));
        var artifacts = compiler.SaveArtifacts("virtual.pdb");
        var pdb = ReadPdb(artifacts.Pdb!);
        var pdbDocument = pdb.GetDocument(Assert.Single(pdb.Documents));
        var embeddedSourceKind = new Guid("0e8a571b-6926-466e-b4ad-8ab04611f5fe");
        var embedded = Assert.Single(pdb.GetCustomDebugInformation(Assert.Single(pdb.Documents))
            .Select(pdb.GetCustomDebugInformation), info => pdb.GetGuid(info.Kind) == embeddedSourceKind);
        byte[] sourceBlob = pdb.GetBlobBytes(embedded.Value);

        Assert.Equal(0, BitConverter.ToInt32(sourceBlob));
        Assert.Equal(Encoding.UTF8.GetBytes(document.Text), sourceBlob[4..]);
        Assert.Equal(SHA256.HashData(sourceBlob[4..]), pdb.GetBlobBytes(pdbDocument.Hash));
        AssertCodeViewMatchesPdb(artifacts.Assembly, artifacts.Pdb!, "virtual.pdb");
    }

    // ---------------------------------------------------------------- statement sequence points

    /// <summary>
    /// Every executable statement gets a point on its own line, which is what makes a breakpoint
    /// bind to TypeScript rather than to emitted IL.
    /// </summary>
    [Fact]
    public void EachExecutableStatementGetsAPointOnItsOwnLine()
    {
        var artifacts = CompileTypeScript(SourceText, emitDebugSymbols: true);
        var lines = AllSequencePointLines(artifacts);

        // add()'s two body statements, then the two top-level statements.
        Assert.Equal([2, 3, 5], lines);
    }

    [Fact]
    public void HashbangKeepsFollowingSequencePointOnSecondLine()
    {
        const string source = "#!/usr/bin/env sharpts\nconsole.log(42);";

        var lines = AllSequencePointLines(CompileTypeScript(source, emitDebugSymbols: true));

        Assert.Equal([2], lines);
    }

    /// <summary>
    /// A block or a <c>try</c> emits no instructions of its own, so the statement inside it must
    /// own the offset they would otherwise share — otherwise stepping lands on a brace.
    /// </summary>
    [Fact]
    public void ContainersDoNotClaimTheirContentsPoint()
    {
        const string source = """
            let n = 0;
            if (n === 0) {
              n = 1;
            }
            try {
              n = 2;
            } catch (e) {
              n = 3;
            }
            """;

        var artifacts = CompileTypeScript(source, emitDebugSymbols: true);
        var lines = AllSequencePointLines(artifacts);

        // Line 1 the declaration, 2 the `if` test, 3 its body; `try` (5) yields to its body (6),
        // and the catch body is 8. No point sits on a line that is only a brace.
        Assert.Equal([1, 2, 3, 6, 8], lines);
        SequencePoint[] headers = AllSequencePoints(artifacts).Where(point => !point.IsHidden && point.StartLine == 2).ToArray();
        Assert.NotEmpty(headers);
        Assert.All(headers, header => Assert.Equal(2, header.EndLine));
    }

    /// <summary>
    /// Loops and their bodies stay distinguishable, including the desugared update expression.
    /// </summary>
    [Fact]
    public void LoopHeadersAndBodiesGetSeparatePoints()
    {
        const string source = """
            let total = 0;
            for (let i = 0; i < 3; i++) {
              total = total + i;
            }
            """;

        var artifacts = CompileTypeScript(source, emitDebugSymbols: true);
        var lines = AllSequencePointLines(artifacts);

        Assert.Equal([1, 2, 3], lines);
        SequencePoint[] headers = AllSequencePoints(artifacts).Where(point => !point.IsHidden && point.StartLine == 2).ToArray();
        Assert.NotEmpty(headers);
        Assert.All(headers, header => Assert.Equal(2, header.EndLine));
    }

    [Theory]
    [InlineData("if (total === 0)")]
    [InlineData("while (total < 1)")]
    [InlineData("for (let i = 0; i < 1; i++)")]
    public void UnbracedControlFlowHeadersDoNotCoverBodyStatements(string header)
    {
        string source = "let total = 0;\n" + header + "\n  total += 1;\nconsole.log(total);";
        CompilationArtifacts artifacts = CompileTypeScript(source, emitDebugSymbols: true);
        SequencePoint[] conditions = AllSequencePoints(artifacts).Where(point => !point.IsHidden && point.StartLine == 2).ToArray();
        SequencePoint body = Assert.Single(AllSequencePoints(artifacts), point => !point.IsHidden && point.StartLine == 3);
        Assert.NotEmpty(conditions);
        Assert.All(conditions, condition => Assert.True(condition.EndLine < body.StartLine,
            "A body breakpoint must bind after its lexical scope is entered."));
    }

    /// <summary>
    /// Hoisting moves a <c>var</c>'s binding to the top of the body. The synthesized declaration is
    /// marked hidden so stepping passes over it instead of jumping back to the original line.
    /// </summary>
    [Fact]
    public void HoistedVarDeclarationsBecomeHiddenPoints()
    {
        const string source = """
            function f(): number {
              if (true) { var x = 1; }
              return x;
            }
            f();
            """;

        var artifacts = CompileTypeScript(source, emitDebugSymbols: true);
        var points = AllSequencePoints(artifacts);

        Assert.Contains(points, p => p.IsHidden);
        // The user's own statements still resolve to the lines they were written on.
        Assert.Contains(points, p => !p.IsHidden && p.StartLine == 2);
        Assert.Contains(points, p => !p.IsHidden && p.StartLine == 3);
    }

    // ---------------------------------------------------------------- named locals and scopes

    [Fact]
    public void SourceParameterNamesSurviveTheFinalAssemblyReferenceRewrite()
    {
        const string source = """
            function first(limit: number): number { return limit + 1; }
            function second(seed: number): number { return seed + 2; }
            class Probe {
              constructor(initial: number) {}
              calculate(amount: number): number { return amount + 3; }
              static createValue(factor: number): number { return factor + 4; }
              set value(next: number) {}
            }
            console.log(first(1), second(2), new Probe(0).calculate(3), Probe.createValue(4));
            """;
        var artifacts = CompileTypeScript(source, emitDebugSymbols: true);
        using var pe = new PEReader(new MemoryStream(artifacts.Assembly, writable: false));
        var metadata = pe.GetMetadataReader();
        var methods = metadata.MethodDefinitions.Select(metadata.GetMethodDefinition).ToArray();

        AssertParameters("$Program", "first", "limit");
        AssertParameters("$Program", "second", "seed");
        AssertParameters("Probe", ".ctor", "initial");
        AssertParameters("Probe", "calculate", "amount");
        AssertParameters("Probe", "createValue", "factor");
        AssertParameters("Probe", "set_Value", "next");
        AssertCodeViewMatchesPdb(artifacts.Assembly, artifacts.Pdb!, "output.pdb");

        void AssertParameters(string typeName, string methodName, params string[] names)
        {
            // User constructors are public. The compiler also emits a FamORAssem constructor
            // taking its prototype marker; that infrastructure overload has no source bindings.
            var method = Assert.Single(methods, method =>
                metadata.GetString(method.Name) == methodName &&
                (method.Attributes & MethodAttributes.MemberAccessMask) == MethodAttributes.Public &&
                metadata.GetString(metadata.GetTypeDefinition(method.GetDeclaringType()).Name) == typeName);
            var parameters = method.GetParameters().Select(metadata.GetParameter).ToArray();
            Assert.Equal(names, parameters.Select(parameter => metadata.GetString(parameter.Name)));
            Assert.Equal(Enumerable.Range(1, names.Length), parameters.Select(parameter => parameter.SequenceNumber));
        }
    }

    [Fact]
    public void LocalsCarryTheirTypeScriptNames()
    {
        const string source = """
            function compute(n: number): number {
              const doubled = n * 2;
              const shifted = doubled + 1;
              return shifted;
            }
            compute(1);
            """;

        var locals = AllLocals(CompileTypeScript(source, emitDebugSymbols: true));

        Assert.Contains(locals, local => local.Name == "doubled" && !local.Hidden);
        Assert.Contains(locals, local => local.Name == "shifted" && !local.Hidden);
    }

    /// <summary>
    /// A binding introduced by a loop is live only for that loop, so a debugger stopped outside it
    /// does not offer a variable that is not in scope there.
    /// </summary>
    [Fact]
    public void LoopVariablesAreScopedToTheirLoop()
    {
        const string source = """
            function run(): number {
              let total = 0;
              for (let i = 0; i < 3; i++) {
                total = total + i;
              }
              return total;
            }
            run();
            """;

        var locals = AllLocals(CompileTypeScript(source, emitDebugSymbols: true));

        var counter = Assert.Single(locals, local => local.Name == "i");
        var total = Assert.Single(locals, local => local.Name == "total");

        Assert.True(counter.ScopeLength < total.ScopeLength,
            $"the loop binding's scope ({counter.ScopeLength} bytes) should be narrower than the " +
            $"function body's ({total.ScopeLength} bytes)");
        Assert.True(counter.ScopeStart > total.ScopeStart);
    }

    /// <summary>
    /// Temporaries a lowering introduces are marked hidden so a locals window shows only variables
    /// that appear in the source.
    /// </summary>
    [Fact]
    public void LoweringTemporariesAreHiddenFromTheDebugger()
    {
        const string source = """
            function unpack(pair: number[]): number {
              const _dest0 = pair.length;
              const [first, second] = pair;
              return _dest0 + first + second;
            }
            unpack([1, 2]);
            """;

        var locals = AllLocals(CompileTypeScript(source, emitDebugSymbols: true));

        Assert.Contains(locals, local => local.Name == "_dest0" && !local.Hidden);
        Assert.Contains(locals, local => local.Name == "first" && !local.Hidden);
        Assert.Contains(locals, local => local.Name == "second" && !local.Hidden);
        var temporary = Assert.Single(locals, local => local.Name.StartsWith(Token.DestructuringTemporaryPrefix, StringComparison.Ordinal));
        Assert.True(temporary.Hidden);
    }

    /// <summary>
    /// Scopes must be ordered as the format requires — by method, then start ascending, then length
    /// descending — or a debugger resolves names against the wrong enclosing scope.
    /// </summary>
    [Fact]
    public void LocalScopesAreOrderedForTheReader()
    {
        const string source = """
            function nest(): number {
              let outer = 1;
              for (let i = 0; i < 2; i++) {
                let inner = i;
                outer = outer + inner;
              }
              return outer;
            }
            nest();
            """;

        var pdb = ReadPdb(CompileTypeScript(source, emitDebugSymbols: true).Pdb!);

        var scopes = pdb.LocalScopes
            .Select(pdb.GetLocalScope)
            .Select(scope => (Method: MetadataTokens.GetRowNumber(scope.Method), scope.StartOffset, scope.Length))
            .ToList();

        var expected = scopes
            .OrderBy(scope => scope.Method)
            .ThenBy(scope => scope.StartOffset)
            .ThenByDescending(scope => scope.Length)
            .ToList();

        Assert.Equal(expected, scopes);
    }

    // ---------------------------------------------------------------- epic acceptance

    /// <summary>
    /// The epic's acceptance criterion, asserted together on one program rather than spread across
    /// tests: two TypeScript documents with matching checksums, sequence points attributed to the
    /// file each method was written in, named locals, lexical scopes, and a CodeView identity that
    /// still matches after the reference rewriter has rebuilt the assembly.
    /// </summary>
    [Fact]
    public void AMultiModuleDebugBuildCarriesCompleteSymbols()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"sharpts_multi_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string helperSource = """
                export function twice(n: number): number {
                  const doubled = n * 2;
                  return doubled;
                }
                """;
            string entrySource = """
                import { twice } from "./helper";
                function total(limit: number): number {
                  let sum = 0;
                  for (let i = 0; i < limit; i++) {
                    sum = sum + twice(i);
                  }
                  return sum;
                }
                console.log(total(3));
                """;

            string helperPath = Path.Combine(directory, "helper.ts");
            string entryPath = Path.Combine(directory, "main.ts");
            File.WriteAllText(helperPath, helperSource);
            File.WriteAllText(entryPath, entrySource);

            var artifacts = CompileModules(entryPath, "main");
            var pdb = ReadPdb(artifacts.Pdb!);

            // ---- matching CodeView identity, after the real rewriter
            AssertCodeViewMatchesPdb(artifacts.Assembly, artifacts.Pdb!, "main.pdb");
            AssertLoadable(artifacts.Assembly);

            // ---- two documents, each checksummed against what was actually compiled
            var documents = pdb.Documents
                .Select(pdb.GetDocument)
                .ToDictionary(d => Path.GetFileName(pdb.GetString(d.Name)), d => pdb.GetBlobBytes(d.Hash));

            Assert.Contains("helper.ts", documents.Keys);
            Assert.Contains("main.ts", documents.Keys);
            Assert.Equal(SHA256.HashData(File.ReadAllBytes(helperPath)), documents["helper.ts"]);
            Assert.Equal(SHA256.HashData(File.ReadAllBytes(entryPath)), documents["main.ts"]);

            // ---- sequence points, attributed to the file each method came from
            var byMethod = SequencePointsByMethod(artifacts);

            var helperMethod = Assert.Single(byMethod, m => m.Key.Contains("twice", StringComparison.Ordinal));
            Assert.Equal("helper.ts", helperMethod.Value.Document);
            Assert.Equal([2, 3], helperMethod.Value.Lines);

            var entryMethod = Assert.Single(byMethod, m => m.Key.Contains("total", StringComparison.Ordinal));
            Assert.Equal("main.ts", entryMethod.Value.Document);
            Assert.Equal([3, 4, 5, 7], entryMethod.Value.Lines);

            // ---- named locals, and lexical scopes that actually nest
            var locals = AllLocals(artifacts);
            var sum = Assert.Single(locals, local => local.Name == "sum");
            var counter = Assert.Single(locals, local => local.Name == "i");
            Assert.Contains(locals, local => local.Name == "doubled");

            Assert.True(counter.ScopeStart > sum.ScopeStart && counter.ScopeLength < sum.ScopeLength,
                "the loop binding should live in a scope nested inside the function body's");
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void AsyncAndGeneratorBodiesCarryStateMachineDebugMetadata()
    {
        const string source = """
            async function asyncWork(input: number): Promise<number> {
              const before = input + 1;
              const awaited = await new Promise<number>((resolve): void => resolve(before));
              return awaited + 1;
            }
            function* numbers(limit: number): Generator<number> {
              let current = 0;
              while (current < limit) {
                yield current;
                current++;
              }
            }
            async function* stream(): AsyncGenerator<number> {
              const value = await Promise.resolve(1);
              yield value;
            }
            asyncWork(1);
            numbers(2);
            stream();
            """;

        CompilationArtifacts artifacts = CompileTypeScript(
            source,
            emitDebugSymbols: true);
        Dictionary<string, (string Document, int[] Lines)> byMethod =
            SequencePointsByMethod(artifacts);

        var asyncMoveNext = Assert.Single(
            byMethod,
            pair => pair.Key.Contains("<asyncWork>d__", StringComparison.Ordinal) &&
                pair.Key.EndsWith("::MoveNext", StringComparison.Ordinal));
        Assert.Equal([2, 3, 4], asyncMoveNext.Value.Lines);

        var generatorMoveNext = Assert.Single(
            byMethod,
            pair => pair.Key.Contains("<numbers>d__", StringComparison.Ordinal) &&
                pair.Key.EndsWith("::MoveNext", StringComparison.Ordinal));
        Assert.Contains(8, generatorMoveNext.Value.Lines);
        Assert.Contains(10, generatorMoveNext.Value.Lines);

        var asyncGeneratorMoveNext = Assert.Single(
            byMethod,
            pair => pair.Key.Contains("<stream>d__", StringComparison.Ordinal) &&
                pair.Key.EndsWith("::MoveNextAsync", StringComparison.Ordinal));
        Assert.Equal([14, 15], asyncGeneratorMoveNext.Value.Lines);

        MetadataReader pdb = ReadPdb(artifacts.Pdb!);
        Assert.Equal(3, pdb.GetTableRowCount(TableIndex.StateMachineMethod));
        Assert.Equal(
            ["asyncWork", "numbers", "stream"],
            StateMachineKickoffNames(artifacts));
        Assert.True(
            HasCustomDebugInformation(
                pdb,
                new Guid("54fd2ac5-e925-401a-9c2a-f94f171072f8")),
            "async MoveNext methods should carry suspension/resume stepping information");
        AssertAsyncStepRecordsAreValid(pdb);
    }

    [Fact]
    public void StateMachineAndDisplayClassPresentationIsStable()
    {
        const string source = """
            async function work(seed: number): Promise<number> {
              let carried = seed;
              const increment = () => ++carried;
              await new Promise<number>((resolve): void => resolve(0));
              return increment();
            }
            function* sequence(limit: number): Generator<number> {
              let current = 0;
              while (current < limit) {
                yield current++;
              }
            }
            work(1);
            sequence(2);
            """;

        CompilationArtifacts first = CompileTypeScript(source, emitDebugSymbols: true);
        CompilationArtifacts second = CompileTypeScript(source, emitDebugSymbols: true);
        Assert.Equal(
            GeneratedTypeNames(first.Assembly),
            GeneratedTypeNames(second.Assembly));

        using var reader = new PEReader(
            new MemoryStream(first.Assembly, writable: false));
        MetadataReader metadata = reader.GetMetadataReader();
        TypeDefinitionHandle[] generatedTypes = metadata.TypeDefinitions
            .Where(handle =>
            {
                string name = metadata.GetString(
                    metadata.GetTypeDefinition(handle).Name);
                return name.Contains("d__", StringComparison.Ordinal) ||
                    name.Contains("DisplayClass", StringComparison.Ordinal);
            })
            .ToArray();
        Assert.NotEmpty(generatedTypes);
        Assert.All(generatedTypes, handle =>
            Assert.True(HasAttribute(
                metadata,
                metadata.GetTypeDefinition(handle).GetCustomAttributes(),
                "CompilerGeneratedAttribute")));

        TypeDefinition asyncType = metadata.GetTypeDefinition(
            Assert.Single(generatedTypes, handle =>
                metadata.GetString(metadata.GetTypeDefinition(handle).Name)
                    .Contains("<work>d__", StringComparison.Ordinal)));
        string[] asyncFields = asyncType.GetFields()
            .Select(handle => metadata.GetString(
                metadata.GetFieldDefinition(handle).Name))
            .ToArray();
        Assert.Contains(asyncFields, field => field.StartsWith("<seed>5__", StringComparison.Ordinal));
        Assert.Contains(asyncFields, field => field.StartsWith("<increment>5__", StringComparison.Ordinal));
        Assert.Contains(generatedTypes, handle =>
        {
            TypeDefinition type = metadata.GetTypeDefinition(handle);
            return metadata.GetString(type.Name)
                    .Contains("FuncDisplayClass", StringComparison.Ordinal) &&
                type.GetFields().Any(field =>
                    metadata.GetString(metadata.GetFieldDefinition(field).Name)
                        .StartsWith("<carried>5__", StringComparison.Ordinal));
        });

        MethodDefinitionHandle[] kickoffMethods = metadata.MethodDefinitions
            .Where(handle =>
            {
                MethodDefinition method = metadata.GetMethodDefinition(handle);
                return HasAttribute(
                    metadata,
                    method.GetCustomAttributes(),
                    "AsyncStateMachineAttribute") ||
                    HasAttribute(
                        metadata,
                        method.GetCustomAttributes(),
                        "IteratorStateMachineAttribute");
            })
            .ToArray();
        MethodDefinitionHandle[] userKickoffs = kickoffMethods
            .Where(handle => metadata.GetString(metadata.GetTypeDefinition(
                metadata.GetMethodDefinition(handle).GetDeclaringType()).Name) == "$Program")
            .ToArray();
        Assert.Equal(
            ["sequence", "work"],
            userKickoffs.Select(handle => metadata.GetString(
                metadata.GetMethodDefinition(handle).Name)).Order(StringComparer.Ordinal).ToArray());

        MetadataReader pdb = ReadPdb(first.Pdb!);
        Assert.Equal(2, pdb.GetTableRowCount(TableIndex.StateMachineMethod));
        Assert.Equal(["sequence", "work"], StateMachineKickoffNames(first));
        foreach (MethodDefinitionHandle kickoff in userKickoffs)
        {
            MethodDefinition method = metadata.GetMethodDefinition(kickoff);
            string name = metadata.GetString(method.Name);
            Assert.True(HasAttribute(metadata, method.GetCustomAttributes(),
                name == "work" ? "AsyncStateMachineAttribute" : "IteratorStateMachineAttribute"));
            MethodDefinitionHandle moveNext = Assert.Single(metadata.MethodDefinitions, handle =>
            {
                MethodDefinition candidate = metadata.GetMethodDefinition(handle);
                return metadata.GetString(candidate.Name) == "MoveNext" &&
                    metadata.GetString(metadata.GetTypeDefinition(candidate.GetDeclaringType()).Name)
                        .Contains($"<{name}>d__", StringComparison.Ordinal);
            });
            int moveNextRid = MetadataTokens.GetRowNumber(moveNext);
            Assert.Equal(kickoff, pdb.GetMethodDebugInformation(
                MetadataTokens.MethodDebugInformationHandle(moveNextRid)).GetStateMachineKickoffMethod());
            int[] expectedLines = name == "work" ? [2, 3, 4, 5] : [8, 9, 10];
            Assert.Equal(expectedLines, SequencePointLines(pdb, moveNextRid));
        }

        // #2139 also emits the empty intrinsic generator's iterator metadata.
        // It has no user source or PDB kickoff mapping, unlike work and sequence.
        MethodDefinition intrinsicKickoff = metadata.GetMethodDefinition(
            Assert.Single(kickoffMethods.Except(userKickoffs)));
        Assert.Equal("GeneratorEmptyFunction", metadata.GetString(intrinsicKickoff.Name));
        Assert.Equal("$GeneratorPrototypes", metadata.GetString(metadata.GetTypeDefinition(
            intrinsicKickoff.GetDeclaringType()).Name));
        CustomAttribute intrinsicAttribute = metadata.GetCustomAttribute(Assert.Single(
            intrinsicKickoff.GetCustomAttributes(), handle => AttributeTypeName(
                metadata, metadata.GetCustomAttribute(handle)) == "IteratorStateMachineAttribute"));
        BlobReader intrinsicAttributeBlob = metadata.GetBlobReader(intrinsicAttribute.Value);
        Assert.Equal(1, intrinsicAttributeBlob.ReadUInt16());
        Assert.Equal("$GeneratorPrototypes+EmptyGenerator", intrinsicAttributeBlob.ReadSerializedString());
        Assert.Equal(0, intrinsicAttributeBlob.ReadUInt16());
        Assert.Equal(0, intrinsicAttributeBlob.RemainingBytes);

        TypeDefinition emptyIterator = metadata.GetTypeDefinition(Assert.Single(
            metadata.TypeDefinitions, handle =>
            {
                TypeDefinition candidate = metadata.GetTypeDefinition(handle);
                return metadata.GetString(candidate.Name) == "EmptyGenerator" &&
                    candidate.GetDeclaringType() == intrinsicKickoff.GetDeclaringType();
            }));
        MethodDefinitionHandle intrinsicMoveNext = Assert.Single(emptyIterator.GetMethods(), handle =>
            metadata.GetString(metadata.GetMethodDefinition(handle).Name) == "MoveNext");
        int intrinsicMoveNextRid = MetadataTokens.GetRowNumber(intrinsicMoveNext);
        Assert.True(pdb.GetMethodDebugInformation(MetadataTokens.MethodDebugInformationHandle(
            intrinsicMoveNextRid)).GetStateMachineKickoffMethod().IsNil);
        Assert.Empty(SequencePointLines(pdb, intrinsicMoveNextRid));

        Assert.Contains(
            metadata.MethodDefinitions.Select(metadata.GetMethodDefinition),
            method =>
                metadata.GetString(method.Name) == "SetStateMachine" &&
                HasAttribute(
                    metadata,
                    method.GetCustomAttributes(),
                    "DebuggerNonUserCodeAttribute"));
    }

    // ---------------------------------------------------------------- just my code

    /// <summary>
    /// The bundled stdlib is real TypeScript compiled alongside the program, so without marking it
    /// would be as steppable as the user's own files. Its line information is still emitted — a
    /// stack trace through it should stay readable — but Just My Code steps over it.
    /// </summary>
    [Fact]
    public void StdlibMethodsAreNonUserCodeAndUserMethodsAreNot()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"sharpts_jmc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string entry = Path.Combine(directory, "app.ts");
            File.WriteAllText(entry, """
                import * as path from "path";
                const joined = path.join("a", "b");
                console.log(joined);
                """);

            var nonUserCode = NonUserCodeMethods(CompileModules(entry, "app").Assembly);

            // The stdlib module SharpTS compiled in is skipped...
            Assert.Contains(nonUserCode, entry => entry.Method.Contains("path", StringComparison.Ordinal) && entry.IsNonUserCode);
            // ...while nothing from the user's own file is.
            Assert.DoesNotContain(nonUserCode, entry => entry.Method.Contains("app", StringComparison.Ordinal) && entry.IsNonUserCode);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void DebugBuildsAreMarkedDebuggableAndOthersAreNot()
    {
        Assert.True(HasDebuggableAttribute(CompileTypeScript(SourceText, emitDebugSymbols: true).Assembly));
        Assert.False(HasDebuggableAttribute(CompileTypeScript(SourceText, emitDebugSymbols: false).Assembly));
    }

    [Fact]
    public void CompilingWithoutDebugSymbolsEmitsNoDebugDirectory()
    {
        var artifacts = CompileTypeScript(SourceText, emitDebugSymbols: false);

        Assert.Null(artifacts.Pdb);
        Assert.Null(artifacts.PdbFileName);
        Assert.Empty(ReadDebugDirectory(artifacts.Assembly));
    }

    [Fact]
    public void SaveWritesThePdbBesideTheAssembly()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"sharpts_pdb_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string dllPath = Path.Combine(directory, "program.dll");
            CompileTypeScript(SourceText, emitDebugSymbols: true, saveTo: dllPath);

            string pdbPath = Path.Combine(directory, "program.pdb");
            Assert.True(File.Exists(pdbPath), "Save(path) should write symbols beside the assembly.");
            AssertCodeViewMatchesPdb(File.ReadAllBytes(dllPath), File.ReadAllBytes(pdbPath), "program.pdb");
            using var reader = new PEReader(File.OpenRead(dllPath));
            DebugDirectoryEntry codeView = Assert.Single(
                reader.ReadDebugDirectory(),
                entry => entry.Type == DebugDirectoryEntryType.CodeView);
            Assert.Equal("program.pdb", reader.ReadCodeViewDebugDirectoryData(codeView).Path);
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch { /* best effort */ }
        }
    }

    // ---------------------------------------------------------------- helpers

    private static CompilationArtifacts CompileTypeScript(string source, bool emitDebugSymbols, string? saveTo = null)
    {
        var document = new SourceDocument(Path.Combine(Path.GetTempPath(), "program.ts"), source);
        var statements = new Parser(new Lexer(source).ScanTokens())
            .WithSourceDocument(document)
            .ParseOrThrow();
        var typeMap = new TypeChecker().Check(statements);
        var deadCode = new DeadCodeAnalyzer(typeMap).Analyze(statements);

        // useReferenceAssemblies forces the post-processing rewriter, which is the path symbols
        // have to survive.
        var compiler = new ILCompiler(
            saveTo is null ? "output" : Path.GetFileNameWithoutExtension(saveTo),
            preserveConstEnums: false,
            useReferenceAssemblies: true,
            sdkPath: SdkResolver.FindReferenceAssembliesPath())
        {
            EmitDebugSymbols = emitDebugSymbols,
        };
        compiler.SetSourceDocument(document);
        compiler.Compile(statements, typeMap, deadCode);

        if (saveTo is null)
            return compiler.SaveArtifacts(emitDebugSymbols ? "output.pdb" : null);

        compiler.Save(saveTo);
        return new CompilationArtifacts(File.ReadAllBytes(saveTo), null, null);
    }

    /// <summary>
    /// An assembly shaped to catch the misalignment trap: two body-less interface methods come
    /// before the methods that carry line information, so any off-by-N in the
    /// <c>MethodDebugInformation</c> table shows up as points on the wrong method.
    /// </summary>
    private static Fixture EmitFixtureAssembly(bool withHiddenPoint = false)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName("Fixture"), typeof(object).Assembly);
        var module = builder.DefineDynamicModule("Fixture");

        var iface = module.DefineType("IShape",
            TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
        var abstractMethod = iface.DefineMethod("Area",
            MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual, typeof(double), Type.EmptyTypes);
        iface.DefineMethod("Perimeter",
            MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual, typeof(double), Type.EmptyTypes);
        iface.CreateType();

        var type = module.DefineType("Program", TypeAttributes.Public);
        var withPoints = DefineReturningMethod(type, "WithPoints", out var withPointsIl);
        var noPoints = DefineReturningMethod(type, "NoPoints", out _);
        var alsoWithPoints = DefineReturningMethod(type, "AlsoWithPoints", out var alsoIl);
        type.CreateType();

        var debugInfo = new DebugInfoCollector();
        string documentPath = Path.Combine(Path.GetTempPath(), "fixture.ts");
        var document = debugInfo.AddDocument(documentPath, SourceText);
        debugInfo.RecordSequencePoint(withPoints, document, 0, 10, 1, 10, 20);
        debugInfo.RecordSequencePoint(withPoints, document, 1, 11, 1, 11, 20);
        if (withHiddenPoint) debugInfo.RecordHiddenSequencePoint(alsoWithPoints, 0);
        debugInfo.RecordSequencePoint(alsoWithPoints, document, withHiddenPoint ? 1 : 0, 30, 3, 30, 25);

        var metadata = builder.GenerateMetadata(out var ilStream, out var fieldData);
        var pe = new ManagedPEBuilder(
            header: PEHeaderBuilder.CreateLibraryHeader(),
            metadataRootBuilder: new MetadataRootBuilder(metadata),
            ilStream: ilStream,
            mappedFieldData: fieldData);

        var blob = new BlobBuilder();
        pe.Serialize(blob);

        return new Fixture(
            blob.ToArray(),
            debugInfo,
            documentPath,
            metadata.GetRowCounts()[(int)TableIndex.MethodDef],
            RowOf(withPoints), RowOf(noPoints), RowOf(alsoWithPoints), RowOf(abstractMethod));

        static MethodBuilder DefineReturningMethod(TypeBuilder type, string name, out ILGenerator il)
        {
            var method = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
            il = method.GetILGenerator();
            il.Emit(OpCodes.Nop);
            il.Emit(OpCodes.Ret);
            return method;
        }

        static int RowOf(MethodInfo method) =>
            MetadataTokens.GetRowNumber(MetadataTokens.MethodDefinitionHandle(method.MetadataToken));
    }

    private sealed record Fixture(
        byte[] Image,
        DebugInfoCollector DebugInfo,
        string DocumentPath,
        int MethodDefRowCount,
        int WithPointsRid,
        int NoPointsRid,
        int AlsoWithPointsRid,
        int AbstractRid);

    private static byte[] RewriteReferences(byte[] image)
    {
        string referenceAssemblies = SdkResolver.FindReferenceAssembliesPath()
            ?? throw new InvalidOperationException("SDK reference assemblies are required for this test.");

        using var source = new MemoryStream(image, writable: false);
        using var rewriter = new AssemblyReferenceRewriter(source, referenceAssemblies);
        rewriter.Rewrite();

        using var output = new MemoryStream();
        rewriter.Save(output);
        return output.ToArray();
    }

    private static ImmutableArray<DebugDirectoryEntry> ReadDebugDirectory(byte[] image)
    {
        using var reader = new PEReader(new MemoryStream(image, writable: false));
        return reader.ReadDebugDirectory();
    }

    private static MetadataReader ReadPdb(byte[] pdb) =>
        MetadataReaderProvider.FromPortablePdbStream(new MemoryStream(pdb, writable: false)).GetMetadataReader();

    private static void AssertCodeViewMatchesPdb(byte[] image, byte[] pdb, string expectedPdbName)
    {
        using var reader = new PEReader(new MemoryStream(image, writable: false));
        var entries = reader.ReadDebugDirectory();

        var codeView = Assert.Single(entries, e => e.Type == DebugDirectoryEntryType.CodeView);
        var data = reader.ReadCodeViewDebugDirectoryData(codeView);
        Assert.Equal(expectedPdbName, Path.GetFileName(data.Path));
        Assert.Equal(1, data.Age);

        var header = ReadPdb(pdb).DebugMetadataHeader!;
        Assert.Equal(data.Guid, new Guid(header.Id.Take(16).ToArray()));

        var checksum = Assert.Single(entries, e => e.Type == DebugDirectoryEntryType.PdbChecksum);
        var checksumData = reader.ReadPdbChecksumDebugDirectoryData(checksum);
        Assert.Equal("SHA256", checksumData.AlgorithmName);
        Assert.Equal(SHA256.HashData(pdb), checksumData.Checksum);
    }

    private static void AssertLoadable(byte[] image)
    {
        using var reader = new PEReader(new MemoryStream(image, writable: false));
        Assert.True(reader.HasMetadata, "Injected image lost its CLI metadata.");
        Assert.NotEmpty(reader.GetMetadataReader().MethodDefinitions);
    }

    private static string[] DescribeMethods(byte[] image)
    {
        using var reader = new PEReader(new MemoryStream(image, writable: false));
        var metadata = reader.GetMetadataReader();
        return metadata.MethodDefinitions
            .Select(handle =>
            {
                var method = metadata.GetMethodDefinition(handle);
                var declaringType = metadata.GetTypeDefinition(method.GetDeclaringType());
                return $"{metadata.GetString(declaringType.Name)}::{metadata.GetString(method.Name)}";
            })
            .ToArray();
    }

    /// <summary>Every sequence point in the artifacts' PDB, in method then offset order.</summary>
    private static List<SequencePoint> AllSequencePoints(CompilationArtifacts artifacts)
    {
        var pdb = ReadPdb(artifacts.Pdb!);
        var points = new List<SequencePoint>();

        foreach (var handle in pdb.MethodDebugInformation)
        {
            var info = pdb.GetMethodDebugInformation(handle);
            if (info.SequencePointsBlob.IsNil) continue;
            points.AddRange(info.GetSequencePoints());
        }
        return points;
    }

    /// <summary>The distinct source lines a debugger could stop on, ascending.</summary>
    private static int[] AllSequencePointLines(CompilationArtifacts artifacts) =>
        AllSequencePoints(artifacts)
            .Where(p => !p.IsHidden)
            .Select(p => p.StartLine)
            .Distinct()
            .Order()
            .ToArray();

    /// <summary>
    /// Compiles a whole module graph the way the CLI does, with symbols, and returns the artifacts.
    /// </summary>
    private static CompilationArtifacts CompileModules(
        string entryPath, string assemblyName, Action<List<ParsedModule>>? afterLoad = null)
    {
        var resolver = new ModuleResolver(entryPath);
        var modules = resolver.GetRuntimeModulesInOrder(resolver.LoadProgram(entryPath));
        afterLoad?.Invoke(modules);
        var typeMap = new TypeChecker().CheckModules(resolver.GetModulesInOrder(modules), resolver);
        var deadCode = new DeadCodeAnalyzer(typeMap).Analyze(modules.SelectMany(m => m.Statements).ToList());

        // useReferenceAssemblies forces the post-processing rewriter, which is the path symbols
        // have to survive.
        var compiler = new ILCompiler(
            assemblyName, preserveConstEnums: false, useReferenceAssemblies: true,
            sdkPath: SdkResolver.FindReferenceAssembliesPath())
        {
            EmitDebugSymbols = true,
        };
        compiler.CompileModules(modules, resolver, typeMap, deadCode);

        return compiler.SaveArtifacts($"{assemblyName}.pdb");
    }

    /// <summary>
    /// Maps each method that carries line information to the document it belongs to and the source
    /// lines it can stop on.
    /// </summary>
    private static Dictionary<string, (string Document, int[] Lines)> SequencePointsByMethod(
        CompilationArtifacts artifacts)
    {
        using var peReader = new PEReader(new MemoryStream(artifacts.Assembly, writable: false));
        var metadata = peReader.GetMetadataReader();
        var pdb = ReadPdb(artifacts.Pdb!);

        var byMethod = new Dictionary<string, (string, int[])>();

        foreach (var handle in pdb.MethodDebugInformation)
        {
            var info = pdb.GetMethodDebugInformation(handle);
            if (info.SequencePointsBlob.IsNil) continue;

            var points = info.GetSequencePoints().Where(p => !p.IsHidden).ToList();
            if (points.Count == 0) continue;

            var method = metadata.GetMethodDefinition(
                MetadataTokens.MethodDefinitionHandle(MetadataTokens.GetRowNumber(handle)));
            var declaringType = metadata.GetTypeDefinition(method.GetDeclaringType());
            string name = $"{metadata.GetString(declaringType.Name)}::{metadata.GetString(method.Name)}";

            // A method's points share one document unless it spans several, in which case each
            // point names its own.
            var documentHandle = info.Document.IsNil ? points[0].Document : info.Document;
            string document = Path.GetFileName(pdb.GetString(pdb.GetDocument(documentHandle).Name));

            byMethod[name] = (document, points.Select(p => p.StartLine).Distinct().Order().ToArray());
        }

        return byMethod;
    }

    /// <summary>Every named local in the PDB, with the scope it is live over.</summary>
    private static List<(string Name, bool Hidden, int ScopeStart, int ScopeLength)> AllLocals(
        CompilationArtifacts artifacts)
    {
        var pdb = ReadPdb(artifacts.Pdb!);
        var locals = new List<(string, bool, int, int)>();

        foreach (var scopeHandle in pdb.LocalScopes)
        {
            var scope = pdb.GetLocalScope(scopeHandle);
            foreach (var variableHandle in scope.GetLocalVariables())
            {
                var variable = pdb.GetLocalVariable(variableHandle);
                locals.Add((
                    pdb.GetString(variable.Name),
                    variable.Attributes.HasFlag(LocalVariableAttributes.DebuggerHidden),
                    scope.StartOffset,
                    scope.Length));
            }
        }
        return locals;
    }

    /// <summary>Every method that declares a body, with whether it is marked non-user code.</summary>
    private static List<(string Method, bool IsNonUserCode)> NonUserCodeMethods(byte[] image)
    {
        using var reader = new PEReader(new MemoryStream(image, writable: false));
        var metadata = reader.GetMetadataReader();

        return metadata.MethodDefinitions
            .Select(metadata.GetMethodDefinition)
            .Select(method =>
            {
                var declaringType = metadata.GetTypeDefinition(method.GetDeclaringType());
                string name = $"{metadata.GetString(declaringType.Name)}::{metadata.GetString(method.Name)}";
                bool marked = method.GetCustomAttributes()
                    .Select(metadata.GetCustomAttribute)
                    .Any(attribute => AttributeTypeName(metadata, attribute) == "DebuggerNonUserCodeAttribute");
                return (name, marked);
            })
            .ToList();
    }

    private static string? AttributeTypeName(MetadataReader metadata, CustomAttribute attribute)
    {
        if (attribute.Constructor.Kind != HandleKind.MemberReference) return null;

        var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
        if (constructor.Parent.Kind != HandleKind.TypeReference) return null;

        return metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent).Name);
    }

    private static bool HasDebuggableAttribute(byte[] image)
    {
        using var reader = new PEReader(new MemoryStream(image, writable: false));
        var metadata = reader.GetMetadataReader();

        foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;

            var constructor = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference) continue;

            var type = metadata.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            if (metadata.GetString(type.Name) == "DebuggableAttribute") return true;
        }
        return false;
    }

    private static string[] GeneratedTypeNames(byte[] image)
    {
        using var reader = new PEReader(
            new MemoryStream(image, writable: false));
        MetadataReader metadata = reader.GetMetadataReader();
        return metadata.TypeDefinitions
            .Select(metadata.GetTypeDefinition)
            .Select(type => metadata.GetString(type.Name))
            .Where(name =>
                name.StartsWith("<>", StringComparison.Ordinal) ||
                name.Contains("d__", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool HasAttribute(
        MetadataReader metadata,
        CustomAttributeHandleCollection attributes,
        string name) =>
        attributes
            .Select(metadata.GetCustomAttribute)
            .Any(attribute => AttributeTypeName(metadata, attribute) == name);

    private static bool HasCustomDebugInformation(
        MetadataReader metadata,
        Guid kind)
    {
        foreach (CustomDebugInformationHandle handle in
                 metadata.CustomDebugInformation)
        {
            CustomDebugInformation information =
                metadata.GetCustomDebugInformation(handle);
            if (metadata.GetGuid(information.Kind) == kind)
                return true;
        }
        return false;
    }

    private static string[] StateMachineKickoffNames(
        CompilationArtifacts artifacts)
    {
        using var reader = new PEReader(
            new MemoryStream(artifacts.Assembly, writable: false));
        MetadataReader metadata = reader.GetMetadataReader();
        MetadataReader pdb = ReadPdb(artifacts.Pdb!);
        var names = new List<string>();

        for (int rid = 1; rid <= metadata.MethodDefinitions.Count; rid++)
        {
            MethodDebugInformation debugInformation =
                pdb.GetMethodDebugInformation(
                    MetadataTokens.MethodDebugInformationHandle(rid));
            MethodDefinitionHandle kickoff =
                debugInformation.GetStateMachineKickoffMethod();
            if (!kickoff.IsNil)
            {
                names.Add(metadata.GetString(
                    metadata.GetMethodDefinition(kickoff).Name));
            }
        }

        return names.Order(StringComparer.Ordinal).ToArray();
    }

    private static void AssertAsyncStepRecordsAreValid(
        MetadataReader metadata)
    {
        Guid asyncKind =
            new("54fd2ac5-e925-401a-9c2a-f94f171072f8");
        int records = 0;
        foreach (CustomDebugInformationHandle handle in
                 metadata.CustomDebugInformation)
        {
            CustomDebugInformation information =
                metadata.GetCustomDebugInformation(handle);
            if (metadata.GetGuid(information.Kind) != asyncKind)
                continue;

            Assert.Equal(HandleKind.MethodDefinition, information.Parent.Kind);
            int moveNextRid = MetadataTokens.GetRowNumber(
                (MethodDefinitionHandle)information.Parent);
            BlobReader blob = metadata.GetBlobReader(information.Value);
            Assert.Equal(-1, blob.ReadInt32());
            while (blob.RemainingBytes > 0)
            {
                int yieldOffset = blob.ReadInt32();
                int resumeOffset = blob.ReadInt32();
                int resumeMethodRid = blob.ReadCompressedInteger();
                Assert.True(yieldOffset < resumeOffset);
                Assert.Equal(moveNextRid, resumeMethodRid);
                records++;
            }
        }

        Assert.True(records >= 2, "the async function and async generator should both record awaits");
    }

    private static List<SequencePoint> SequencePoints(MetadataReader pdb, int methodRid)
    {
        var handle = MetadataTokens.MethodDebugInformationHandle(methodRid);
        var info = pdb.GetMethodDebugInformation(handle);
        return info.SequencePointsBlob.IsNil ? [] : info.GetSequencePoints().ToList();
    }

    private static int[] SequencePointLines(MetadataReader pdb, int methodRid) =>
        SequencePoints(pdb, methodRid).Select(p => p.StartLine).ToArray();
}
