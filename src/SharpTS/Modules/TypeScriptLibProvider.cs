using System.Collections.Concurrent;
using System.Collections.Frozen;
using SharpTS.Parsing;

namespace SharpTS.Modules;

/// <summary>
/// Reads the TypeScript 6.0.3 reference libraries and the TypeScript 7.1.2
/// program libraries. Each bundle owns its cache, including common filenames.
/// </summary>
internal sealed class TypeScriptLibProvider
{
    // Package typesVersions resolution is independent of the declaration bundle.
    internal static readonly Version CompilerVersion = new(6, 0, 3);
    internal const string VirtualPathPrefix = "typescript-lib:";
    internal static readonly TypeScriptLibProvider Pinned = new("SharpTS.TypeScriptLib.");
    internal static readonly TypeScriptLibProvider Current = new("SharpTS.TypeScriptLib71.");
    private readonly string _resourcePrefix;
    private readonly FrozenSet<string> _files;
    private readonly ConcurrentDictionary<string, Lazy<ParsedLibrary>> _parsedLibraries =
        new(StringComparer.OrdinalIgnoreCase);

    private TypeScriptLibProvider(string prefix)
    {
        _resourcePrefix = prefix;
        _files = typeof(TypeScriptLibProvider).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(prefix + "lib.", StringComparison.Ordinal)
                && n.EndsWith(".d.ts", StringComparison.Ordinal))
            .Select(n => n[prefix.Length..])
            .ToFrozenSet(StringComparer.Ordinal);
    }

    internal sealed record ParsedLibrary(
        List<Stmt> Statements,
        IReadOnlyList<TripleSlashDirective> Directives);

    public string NormalizeFileName(string name)
    {
        name = name.Trim();
        if (name.StartsWith(VirtualPathPrefix, StringComparison.Ordinal))
            name = name[VirtualPathPrefix.Length..];
        name = name.ToLowerInvariant();
        // The short edition names select core libraries. An explicit
        // lib.es6.d.ts still names the bundled file with host declarations.
        if (this == Current && name is "es6" or "es7")
            return name == "es6" ? "lib.es2015.d.ts" : "lib.es2016.d.ts";
        if (!name.StartsWith("lib.", StringComparison.Ordinal))
            name = "lib." + name;
        if (!name.EndsWith(".d.ts", StringComparison.Ordinal))
            name += ".d.ts";
        if (this == Pinned)
            return name;

        // 7.1.2 tsc/internal/tsoptions/declarations_generated.go. Canonicalize
        // aliases before caching, including triple-slash references.
        return name switch
        {
            "lib.esnext.asynciterable.d.ts" => "lib.es2018.asynciterable.d.ts",
            "lib.esnext.symbol.d.ts" => "lib.es2019.symbol.d.ts",
            "lib.esnext.bigint.d.ts" => "lib.es2020.bigint.d.ts",
            "lib.esnext.weakref.d.ts" => "lib.es2021.weakref.d.ts",
            "lib.esnext.object.d.ts" => "lib.es2024.object.d.ts",
            "lib.esnext.regexp.d.ts" => "lib.es2024.regexp.d.ts",
            "lib.esnext.string.d.ts" => "lib.es2024.string.d.ts",
            "lib.esnext.float16.d.ts" => "lib.es2025.float16.d.ts",
            "lib.esnext.array.d.ts" => "lib.es2026.array.d.ts",
            "lib.esnext.collection.d.ts" => "lib.es2026.collection.d.ts",
            "lib.esnext.error.d.ts" => "lib.es2026.error.d.ts",
            "lib.esnext.typedarrays.d.ts" => "lib.es2026.typedarrays.d.ts",
            _ => name
        };
    }

    public string GetVirtualPath(string name) =>
        VirtualPathPrefix + NormalizeFileName(name);

    public string GetDisplayName(string fileName)
    {
        fileName = NormalizeFileName(fileName);
        const string prefix = "lib.";
        const string suffix = ".d.ts";
        return fileName.Length > prefix.Length + suffix.Length
            ? fileName[prefix.Length..^suffix.Length]
            : "default";
    }

    public bool Contains(string name) => _files.Contains(NormalizeFileName(name));

    public bool TryRead(string name, out string source)
    {
        string fileName = NormalizeFileName(name);
        using Stream? stream = typeof(TypeScriptLibProvider).Assembly
            .GetManifestResourceStream(_resourcePrefix + fileName);
        if (stream is null)
        {
            source = "";
            return false;
        }

        using var reader = new StreamReader(stream);
        source = reader.ReadToEnd();
        return true;
    }

    /// <summary>
    /// Parses each immutable compiler library once per process. Program and
    /// conformance resolvers create fresh module graphs, but the embedded ASTs
    /// are read-only checker inputs and can safely be shared.
    /// </summary>
    public bool TryGetParsed(string name, out ParsedLibrary? library)
    {
        string fileName = NormalizeFileName(name);
        if (!_files.Contains(fileName))
        {
            library = null;
            return false;
        }

        library = _parsedLibraries.GetOrAdd(
            fileName,
            static (key, provider) => new Lazy<ParsedLibrary>(
                () => provider.ParseLibrary(key),
                LazyThreadSafetyMode.ExecutionAndPublication), this).Value;
        return true;
    }

    private ParsedLibrary ParseLibrary(string fileName)
    {
        if (!TryRead(fileName, out string source))
            throw new InvalidOperationException($"Embedded TypeScript library '{fileName}' disappeared.");

        var lexer = new Lexer(source);
        string virtualPath = GetVirtualPath(fileName);
        var parser = new Parser(lexer.ScanTokens())
            .AsDeclarationFile()
            .WithFilePath(virtualPath);
        var parsed = parser.Parse();
        if (!parsed.IsSuccess)
            throw new Exception(parsed.Diagnostics.First().ToString());

        return new ParsedLibrary(
            parsed.Statements,
            lexer.TripleSlashDirectives.ToArray());
    }

    public IReadOnlyList<string> AvailableLibraries => _files.Order(StringComparer.Ordinal).ToArray();
}
