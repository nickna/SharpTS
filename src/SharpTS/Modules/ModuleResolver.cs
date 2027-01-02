using SharpTS.IO;
using System.Collections.Frozen;
using System.Globalization;
using SharpTS.Configuration;
using SharpTS.Diagnostics;
using System.Text.Json;
using SharpTS.Modules.Stdlib;
using SharpTS.Modules.Stdlib.Providers;
using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.Runtime.BuiltIns.Modules;
using SharpTS.TypeSystem;

namespace SharpTS.Modules;

/// <summary>
/// Whether a resolution request originates from an ESM <c>import</c> or a CJS <c>require()</c>.
/// Determines which conditions are passed to <see cref="ExportsResolver"/>. See
/// <see cref="ExportsResolver.EsmConditions"/> and <see cref="ExportsResolver.CjsConditions"/>.
/// </summary>
public enum ResolutionKind
{
    /// <summary>ESM import — matches <c>"import"</c> condition, not <c>"require"</c>.</summary>
    Esm,
    /// <summary>CJS require — matches <c>"require"</c> condition, not <c>"import"</c>.</summary>
    Cjs,
}

/// <summary>
/// Resolves module paths and manages module loading with circular dependency detection.
/// </summary>
/// <remarks>
/// Handles relative paths (./foo, ../bar), bare specifiers (lodash), and .ts extension
/// inference. Detects circular dependencies during loading and provides modules in
/// dependency order for type checking and execution.
/// Also handles triple-slash path references for script files.
/// </remarks>
public class ModuleResolver
{
    private const string AmbientModulePrefix = "ambient:";
    private readonly string _basePath;
    private readonly ModuleResolutionOptions _resolutionOptions;
    private readonly Dictionary<string, ParsedModule> _moduleCache = [];
    private readonly HashSet<string> _loadingModules = [];  // For circular detection
    private readonly HashSet<string> _loadingScriptRefs = [];  // For circular script reference detection
    private readonly Dictionary<string, ModulePackageJson?> _packageJsonCache = [];
    private readonly Dictionary<string, string> _ambientModulePaths = new(StringComparer.Ordinal);
    private readonly List<AmbientPattern> _ambientPatterns = [];
    private readonly StdlibProviderChain _stdlibChain;
    private readonly TypeScriptProgramOptions _programOptions;
    internal bool HasExplicitLibrarySelection => _programOptions.Lib is not null;
    /// <summary>
    /// Optional in-memory virtual file system. When non-null, all file existence checks and
    /// reads consult this map instead of touching the disk. Tests use this to bypass the
    /// kernel-serialized Windows file system (Defender real-time scan in particular makes
    /// concurrent <c>File.WriteAllText</c>/<c>File.ReadAllText</c> calls largely sequential —
    /// measured 1.4× speedup at 12 threads vs ideal 12×). Keys are normalized via
    /// <see cref="NormalizePath"/> (full path + OS-appropriate casing).
    /// </summary>
    private readonly Dictionary<string, string>? _virtualFiles;
    private readonly bool _virtualFilesFallBackToDisk;
    private CancellationToken _cancellationToken;

    /// <summary>Observes editor cancellation during loading, parsing and graph traversal.</summary>
    public ModuleResolver WithCancellation(CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        return this;
    }

    private CancellationToken EffectiveCancellationToken => _cancellationToken.CanBeCanceled
        ? _cancellationToken : CompilerFileSystem.CancellationToken;

    private void ThrowIfCancellationRequested() => EffectiveCancellationToken.ThrowIfCancellationRequested();

    /// <summary>
    /// Creates a new module resolver rooted at the given path.
    /// </summary>
    /// <param name="basePath">Entry point file path or base directory</param>
    public ModuleResolver(string basePath)
        : this(basePath, ModuleResolutionOptions.Default, virtualFiles: null, TypeScriptProgramOptions.Disabled) { }

    public ModuleResolver(string basePath, TypeScriptProgramOptions programOptions)
        : this(basePath, ModuleResolutionOptions.Default, virtualFiles: null, programOptions) { }

    /// <summary>
    /// Creates a new module resolver with an optional in-memory virtual file system.
    /// When <paramref name="virtualFiles"/> is non-null, the resolver bypasses the disk
    /// entirely — all file existence checks and content reads consult the map. Tests use
    /// this to avoid the per-file Windows kernel/AV serialization that bottlenecks
    /// parallel test execution.
    /// </summary>
    /// <param name="basePath">Entry point file path or base directory</param>
    /// <param name="virtualFiles">If non-null, an in-memory file system. Keys must be
    /// absolute paths; normalization happens internally.</param>
    public ModuleResolver(string basePath, IReadOnlyDictionary<string, string>? virtualFiles)
        : this(basePath, ModuleResolutionOptions.Default, virtualFiles, TypeScriptProgramOptions.Disabled) { }

    /// <summary>
    /// Creates a resolver whose in-memory files overlay the real file system. Overlay content wins
    /// for open/dirty documents while unopened dependencies continue resolving from disk.
    /// </summary>
    public ModuleResolver(
        string basePath,
        IReadOnlyDictionary<string, string> overlayFiles,
        bool fallBackToFileSystem)
        : this(
            basePath,
            ModuleResolutionOptions.Default,
            overlayFiles,
            TypeScriptProgramOptions.Disabled,
            fallBackToFileSystem) { }

    public ModuleResolver(
        string basePath,
        IReadOnlyDictionary<string, string>? virtualFiles,
        TypeScriptProgramOptions programOptions)
        : this(basePath, ModuleResolutionOptions.Default, virtualFiles, programOptions) { }

    /// <summary>Creates a resolver using project-selected module resolution behavior.</summary>
    public ModuleResolver(
        string basePath,
        ModuleResolutionOptions resolutionOptions,
        IReadOnlyDictionary<string, string>? virtualFiles = null)
        : this(basePath, resolutionOptions, virtualFiles, TypeScriptProgramOptions.Disabled) { }

    /// <summary>
    /// Creates a resolver using project-selected module resolution and declaration-program behavior.
    /// </summary>
    public ModuleResolver(
        string basePath,
        ModuleResolutionOptions resolutionOptions,
        IReadOnlyDictionary<string, string>? virtualFiles,
        TypeScriptProgramOptions programOptions,
        bool virtualFilesFallBackToDisk = false)
    {
        _basePath = Path.GetDirectoryName(Path.GetFullPath(basePath)) ?? ".";
        _resolutionOptions = resolutionOptions;
        _programOptions = programOptions;
        _virtualFilesFallBackToDisk = virtualFilesFallBackToDisk;
        _stdlibChain = new StdlibProviderChain(
        [
            new PrimitiveProvider(),
            new EmbeddedStdlibProvider(),
            new BuiltInCSharpProvider(),
        ]);
        if (virtualFiles is not null)
        {
            _virtualFiles = new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in virtualFiles)
                _virtualFiles[NormalizePath(k)] = v;
        }
    }

    private static string NormalizePath(string path) => Path.GetFullPath(path);

    private bool ResolverFileExists(string path)
    {
        ThrowIfCancellationRequested();
        if (_virtualFiles is null) return CompilerFileSystem.FileExists(path);
        return _virtualFiles.ContainsKey(NormalizePath(path)) ||
               (_virtualFilesFallBackToDisk && CompilerFileSystem.FileExists(path));
    }

    private bool ResolverDirectoryExists(string path)
    {
        ThrowIfCancellationRequested();
        if (_virtualFiles is null) return CompilerFileSystem.DirectoryExists(path);
        var canonical = NormalizePath(path);
        var prefix = canonical + Path.DirectorySeparatorChar;
        foreach (var k in _virtualFiles.Keys)
        {
            ThrowIfCancellationRequested();
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return _virtualFilesFallBackToDisk && CompilerFileSystem.DirectoryExists(path);
    }

    private string ResolverReadAllText(string path)
    {
        ThrowIfCancellationRequested();
        if (_virtualFiles is not null && _virtualFiles.TryGetValue(NormalizePath(path), out var src))
            return src;
        return CompilerFileSystem.ReadAllText(path);
    }

    private SourceDocument ResolverReadSourceDocument(string path)
    {
        ThrowIfCancellationRequested();
        if (_virtualFiles is not null && _virtualFiles.TryGetValue(NormalizePath(path), out var source))
            return new SourceDocument(path, source);
        return CompilerFileSystem.ReadSourceDocument(path);
    }

    /// <summary>
    /// The stdlib provider chain. Exposed for diagnostics; not intended for mutation.
    /// </summary>
    internal StdlibProviderChain StdlibChain => _stdlibChain;

    // npm-fallback shims (react family). Deliberately NOT part of _stdlibChain: node
    // builtins are stdlib-first, but these answer only after node_modules resolution
    // misses, so a real installed package always beats the embedded shim.
    private readonly EmbeddedNpmFallbackProvider _npmFallback = new();

    /// <summary>
    /// Resolved JSX settings applied to every .tsx/.jsx source this resolver parses.
    /// Jsx config is per-project (unlike the historical per-call decorator mode), so it is a
    /// property rather than a LoadModule parameter. Null falls back to
    /// <see cref="JsxParseOptions.Default"/> — .tsx files always parse in the TSX dialect.
    /// </summary>
    public JsxParseOptions? JsxOptions { get; set; }

    /// <summary>
    /// Retains the parser's partial AST and syntax diagnostics instead of throwing on
    /// the first recovered parse error. Intended for diagnostic-oriented callers such
    /// as language conformance runners; execution and compilation remain fail-fast.
    /// </summary>
    public bool RecoverParseErrors { get; set; }

    /// <summary>
    /// Captures written expression/type ranges and editor contexts for source-backed modules.
    /// Ordinary compiler parses keep this optional bookkeeping disabled.
    /// </summary>
    public bool CaptureEditorSyntax { get; set; }

    /// <summary>
    /// Uses a fresh cursor-specific editor parse for this exact source-backed module. Set before
    /// loading the graph; all other module parsing and resolution retain their ordinary policy.
    /// RecoverParseErrors controls whether its retained repair diagnostics are accepted.
    /// </summary>
    public EditorParseTarget? EditorParseTarget { get; set; }

    private static bool IsJsxSourcePath(string path) =>
        path.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".jsx", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves a module specifier to an absolute file path.
    /// </summary>
    /// <param name="specifier">The import specifier (e.g., './foo', '../bar', 'lodash')</param>
    /// <param name="currentModulePath">The path of the module containing the import</param>
    /// <param name="kind">Whether this is an ESM import or a CJS require (controls exports
    /// conditions). Defaults to <see cref="ResolutionKind.Esm"/> — call sites that represent a
    /// <c>require()</c> or literal CJS specifier should pass <see cref="ResolutionKind.Cjs"/>
    /// so dual-export packages route to the correct entry.</param>
    /// <param name="importAttributes">The import or re-export's literal attribute values.</param>
    /// <returns>Absolute path to the resolved module</returns>
    /// <exception cref="Exception">If the module cannot be found</exception>
    public string ResolveModulePath(
        string specifier, string currentModulePath, ResolutionKind kind = ResolutionKind.Esm,
        IReadOnlyDictionary<string, string>? importAttributes = null)
    {
        ThrowIfCancellationRequested();
        // Only a type-only import can have this attribute. It selects a package's conditions.
        switch (importAttributes?.GetValueOrDefault("resolution-mode"))
        {
            case "require": kind = ResolutionKind.Cjs; break;
            case "import": kind = ResolutionKind.Esm; break;
        }
        bool preferDeclarations = _programOptions.PreferDeclarationFiles;
        bool usePatterns = preferDeclarations && _ambientPatterns.Count != 0
            && !currentModulePath.StartsWith(EmbeddedStdlibProvider.VirtualPathPrefix, StringComparison.Ordinal)
            && !DotNetImports.IsDotNetSpecifier(specifier) && !DotNetExtensionImports.IsSpecifier(specifier);
        // With attributes a matching pattern can override even an exact
        // module. Ordinary references prefer the exact or physical module.
        if (usePatterns && importAttributes is { Count: > 0 } &&
            MatchAmbientPattern(specifier, importAttributes) is { } attributed)
            return attributed;
        try
        {
            return ResolveModulePathCore(specifier, currentModulePath, kind, preferDeclarations);
        }
        catch (ModuleResolutionException ex) when (usePatterns && ex.Reason == ModuleResolutionFailure.NotFound
            && importAttributes is not { Count: > 0 })
        {
            if (MatchAmbientPattern(specifier, null) is { } fallback) return fallback;
            throw;
        }
    }

    /// <summary>
    /// Resolves the executable target for an import. Unlike <see cref="ResolveModulePath"/>,
    /// package <c>types</c>/<c>typings</c> entries and <c>types</c> export conditions are
    /// ignored.
    /// </summary>
    public string ResolveRuntimeModulePath(
        string specifier,
        string currentModulePath,
        ResolutionKind kind = ResolutionKind.Esm)
        => ResolveModulePathCore(specifier, currentModulePath, kind, preferDeclarations: false);

    private string ResolveModulePathCore(
        string specifier,
        string currentModulePath,
        ResolutionKind kind,
        bool preferDeclarations)
    {
        ThrowIfCancellationRequested();
        string currentDir = Path.GetDirectoryName(currentModulePath) ?? _basePath;

        // dotnet: scheme — .NET interop imports resolve via reflection, not the file system.
        // The specifier itself is the virtual module path (and cache key).
        if (DotNetImports.IsDotNetSpecifier(specifier) ||
            DotNetExtensionImports.IsSpecifier(specifier))
        {
            if (kind == ResolutionKind.Cjs)
            {
                throw new Exception(
                    $"Module Error: '{specifier}' is not available via require(). " +
                    "Use a named ESM import instead: import { TypeName } from \"" + specifier + "\".");
            }
            return specifier;
        }

        // Imports inside an embedded npm fallback are package-internal and must stay on
        // that fallback graph. A program-level ambient declaration may shadow the package
        // for user imports, but must not retarget the shim's own dependencies midway
        // through checking.
        if (currentModulePath.StartsWith(EmbeddedStdlibProvider.VirtualPathPrefix, StringComparison.Ordinal) &&
            _npmFallback.TryResolve(specifier, out var npmIntraShim) && npmIntraShim is not null)
        {
            return npmIntraShim.VirtualPath;
        }

        if (preferDeclarations &&
            _ambientModulePaths.TryGetValue(specifier, out string? ambientPath))
            return ambientPath;

        if (specifier.StartsWith("./") || specifier.StartsWith("../") ||
            specifier.StartsWith(".\\") || specifier.StartsWith("..\\"))
        {
            // Relative path
            string resolved = Path.GetFullPath(Path.Combine(currentDir, specifier));
            return AddExtensionIfNeeded(resolved);
        }
        else if (Path.IsPathRooted(specifier))
        {
            // Absolute path
            return AddExtensionIfNeeded(specifier);
        }
        else if (TryResolvePaths(specifier, out string? mapped))
        {
            return mapped!;
        }
        else if (specifier.StartsWith('#'))
        {
            if (!_resolutionOptions.UsesPackageMaps)
                throw new Exception(
                    $"Module Error: '{specifier}' requires node16, nodenext, or bundler module resolution.");
            // Subpath imports (#-prefixed) — resolve through nearest package.json "imports" field
            string? result = TryResolveSubpathImport(
                specifier, currentDir, kind, preferDeclarations);
            if (result != null)
                return result;
            throw new ModuleResolutionException(ModuleResolutionFailure.NotFound,
                $"Module Error: Cannot resolve subpath import '{specifier}'. " +
                "No matching entry found in the nearest package.json \"imports\" field.");
        }
        else
        {
            // Strip 'node:' prefix (e.g., 'node:fs' -> 'fs')
            var bareSpecifier = specifier.StartsWith("node:") ? specifier[5..] : specifier;

            // Origin-gate primitive:* specifiers. The narrow C# interop surface that
            // stdlib TS modules rely on is intentionally hidden from user code —
            // only modules already loaded from stdlib: virtual paths may reach it.
            // Leaking it would couple user programs to an unstable internal API.
            if (PrimitiveRegistry.IsPrimitive(bareSpecifier) &&
                !currentModulePath.StartsWith(EmbeddedStdlibProvider.VirtualPathPrefix, StringComparison.Ordinal))
            {
                throw new Exception(
                    $"Module Error: Cannot import '{specifier}'. The primitive: namespace " +
                    "is reserved for SharpTS stdlib modules and is not available to user code.");
            }

            // Consult the stdlib provider chain. In the current phase, only the
            // BuiltInCSharpProvider claims anything, so this is behaviorally identical
            // to the legacy IsBuiltIn check. Once TypeScript stdlib modules ship as
            // embedded resources, the EmbeddedStdlibProvider answers first and returns
            // a "stdlib:node/<name>.ts" virtual path, causing LoadModule to compile
            // the TS source in place of the C# built-in dispatch.
            if (_stdlibChain.TryResolve(bareSpecifier, out var stdlibModule) && stdlibModule is not null)
            {
                return stdlibModule.VirtualPath;
            }

            // Imports issued from inside stdlib virtual modules never have a real directory
            // to probe node_modules from, so the npm-fallback shim answers immediately
            // (e.g. the react shim's own `react/jsx-runtime` re-exports).
            if (currentModulePath.StartsWith(EmbeddedStdlibProvider.VirtualPathPrefix, StringComparison.Ordinal) &&
                _npmFallback.TryResolve(bareSpecifier, out var npmIntraPackage) && npmIntraPackage is not null)
            {
                return npmIntraPackage.VirtualPath;
            }

            if (_resolutionOptions.BaseUrl is not null)
            {
                string? baseUrlResult = TryAddExtension(
                    Path.GetFullPath(Path.Combine(_resolutionOptions.BaseUrl, specifier)));
                if (baseUrlResult is not null)
                    return baseUrlResult;
            }

            if (_resolutionOptions.Mode == ModuleResolutionMode.Classic)
            {
                throw new ModuleResolutionException(ModuleResolutionFailure.NotFound,
                    $"Module Error: Cannot resolve bare specifier '{specifier}' with classic module resolution.");
            }

            // Try self-referencing: if nearest package.json has "name" matching the specifier
            string? selfRef = _resolutionOptions.UsesPackageMaps
                ? TryResolveSelfReference(specifier, currentDir, kind, preferDeclarations)
                : null;
            if (selfRef != null)
                return selfRef;

            // Bare specifier (e.g., 'lodash')
            // Look in node_modules directories
            string? resolvedPath = TryResolveNodeModule(
                specifier, currentDir, kind, preferDeclarations);
            if (resolvedPath != null)
            {
                return resolvedPath;
            }

            // npm-fallback shims (react family): consulted strictly AFTER node_modules so a
            // real installed package always wins over the embedded shim.
            if (_npmFallback.TryResolve(bareSpecifier, out var npmFallbackModule) && npmFallbackModule is not null)
            {
                return npmFallbackModule.VirtualPath;
            }

            throw new ModuleResolutionException(ModuleResolutionFailure.NotFound,
                $"Module Error: Cannot resolve bare specifier '{specifier}'. " +
                "Bare imports require a node_modules directory with the package installed.");
        }
    }

    private bool TryResolvePaths(string specifier, out string? resolved)
    {
        resolved = null;
        if (_resolutionOptions.Paths.Count == 0)
            return false;

        var matches = new List<(int PrefixLength, string? Capture, IReadOnlyList<string> Targets)>();
        foreach (var (pattern, targets) in _resolutionOptions.Paths)
        {
            int star = pattern.IndexOf('*');
            if (star < 0)
            {
                if (string.Equals(pattern, specifier, StringComparison.Ordinal))
                    matches.Add((int.MaxValue, null, targets));
                continue;
            }

            string prefix = pattern[..star];
            string suffix = pattern[(star + 1)..];
            if (specifier.StartsWith(prefix, StringComparison.Ordinal) &&
                specifier.EndsWith(suffix, StringComparison.Ordinal) &&
                specifier.Length >= prefix.Length + suffix.Length)
            {
                string capture = specifier.Substring(
                    prefix.Length, specifier.Length - prefix.Length - suffix.Length);
                matches.Add((prefix.Length, capture, targets));
            }
        }

        foreach (var match in matches.OrderByDescending(m => m.PrefixLength))
        {
            foreach (string target in match.Targets)
            {
                string candidate = match.Capture is null
                    ? target
                    : target.Replace("*", match.Capture, StringComparison.Ordinal);
                resolved = TryAddExtension(candidate);
                if (resolved is not null)
                    return true;
            }
        }

        resolved = null;
        return false;
    }

    /// <summary>
    /// Tries to resolve a bare specifier by looking in node_modules directories.
    /// Supports package.json "exports" field, "main"/"types" fallback, and legacy index.ts.
    /// </summary>
    private string? TryResolveNodeModule(
        string specifier,
        string startDir,
        ResolutionKind kind,
        bool preferDeclarations)
    {
        var (packageName, subpath) = ParsePackageSpecifier(specifier);
        string? currentDir = startDir;

        while (currentDir != null)
        {
            ThrowIfCancellationRequested();
            string packageDir = Path.Combine(currentDir, "node_modules", packageName);

            if (ResolverDirectoryExists(packageDir))
            {
                var result = TryResolveInPackageDir(
                    packageDir, subpath, kind, preferDeclarations);
                if (result != null)
                    return result;
            }

            // Also try as a direct file (e.g., node_modules/foo.ts, node_modules/foo.js)
            if (subpath == ".")
            {
                foreach (var ext in SourceExtensions)
                {
                    string directPath = Path.Combine(currentDir, "node_modules", packageName + ext);
                    if (ResolverFileExists(directPath))
                        return directPath;
                }
            }

            // Move up one directory, stopping at ambient-walk ceilings (temp root, user profile)
            currentDir = FileDiscovery.AmbientParent(currentDir);
        }

        return null;
    }

    /// <summary>
    /// Attempts to resolve a subpath within a specific package directory.
    /// </summary>
    private string? TryResolveInPackageDir(
        string packageDir,
        string subpath,
        ResolutionKind kind,
        bool preferDeclarations)
    {
        string packageJsonPath = Path.Combine(packageDir, "package.json");
        var pkg = LoadPackageJson(packageJsonPath);

        if (_resolutionOptions.UsesPackageMaps && pkg?.Exports != null)
        {
            // Use exports field
            var resolved = ExportsResolver.ResolvePackageExports(
                pkg.Exports.Value, subpath, ConditionsFor(kind, preferDeclarations));
            if (resolved != null)
                return ResolveExportsPath(resolved, packageDir);
            // Exports field exists but no match — per spec, this blocks resolution
            return null;
        }

        if (pkg != null && subpath == ".")
        {
            // Type checking follows types/typings; execution follows the JavaScript entry.
            string? entryPath = preferDeclarations
                ? pkg.Types ?? pkg.Typings ?? pkg.Main ?? pkg.Module
                : pkg.Main ?? pkg.Module;
            if (entryPath != null)
            {
                var mapped = ResolveExportsPath(
                    entryPath.StartsWith("./") ? entryPath : "./" + entryPath, packageDir);
                if (mapped != null)
                    return mapped;
            }
        }

        if (subpath != ".")
        {
            // No exports — resolve subpath directly against package dir
            string subFile = Path.Combine(packageDir, subpath.TrimStart('.', '/'));
            return TryAddExtension(subFile);
        }

        // Legacy fallback: try index.* (any known source extension)
        foreach (var ext in SourceExtensions)
        {
            string indexPath = Path.Combine(packageDir, "index" + ext);
            if (ResolverFileExists(indexPath))
                return indexPath;
        }

        return null;
    }

    /// <summary>
    /// Resolves a path from the exports algorithm, applying extension mapping (.js → .ts, etc.).
    /// </summary>
    private string? ResolveExportsPath(string resolvedRelative, string packageDir)
    {
        // Strip leading "./" and combine with package dir
        string relPath = resolvedRelative.StartsWith("./") ? resolvedRelative[2..] : resolvedRelative;
        string fullPath = Path.GetFullPath(Path.Combine(packageDir, relPath));
        return TryAddExtension(fullPath);
    }

    /// <summary>
    /// Tries to add a file extension to a path, returning null if nothing resolves.
    /// </summary>
    private string? TryAddExtension(string path)
    {
        path = Path.GetFullPath(path);
        if (ResolverFileExists(path))
            return path;

        foreach (var ext in SourceExtensions)
        {
            string candidate = path + ext;
            if (ResolverFileExists(candidate)) return candidate;
        }

        // TypeScript source substitution for JavaScript-flavoured specifiers.
        string[] substitutions = path.ToLowerInvariant() switch
        {
            var value when value.EndsWith(".mjs") => [".mts", ".d.mts"],
            var value when value.EndsWith(".cjs") => [".cts", ".d.cts"],
            var value when value.EndsWith(".jsx") => [".tsx", ".ts", ".d.ts"],
            var value when value.EndsWith(".js") => [".ts", ".tsx", ".d.ts"],
            _ => [],
        };
        if (substitutions.Length > 0)
        {
            int extensionLength = Path.GetExtension(path).Length;
            string stem = path[..^extensionLength];
            foreach (string extension in substitutions)
            {
                string candidate = stem + extension;
                if (ResolverFileExists(candidate))
                    return candidate;
            }
        }

        if (ResolverDirectoryExists(path))
        {
            foreach (var ext in SourceExtensions)
            {
                string indexPath = Path.Combine(path, "index" + ext);
                if (ResolverFileExists(indexPath)) return indexPath;
            }
        }

        return null;
    }

    /// <summary>
    /// Parses a bare specifier into (packageName, subpath).
    /// </summary>
    public static (string packageName, string subpath) ParsePackageSpecifier(string specifier)
    {
        if (specifier.StartsWith('@'))
        {
            // Scoped package: @scope/pkg or @scope/pkg/utils
            int firstSlash = specifier.IndexOf('/');
            if (firstSlash < 0)
                return (specifier, ".");

            int secondSlash = specifier.IndexOf('/', firstSlash + 1);
            if (secondSlash < 0)
                return (specifier, ".");

            return (specifier[..secondSlash], "./" + specifier[(secondSlash + 1)..]);
        }
        else
        {
            // Unscoped package: lodash or lodash/fp
            int firstSlash = specifier.IndexOf('/');
            if (firstSlash < 0)
                return (specifier, ".");

            return (specifier[..firstSlash], "./" + specifier[(firstSlash + 1)..]);
        }
    }

    /// <summary>
    /// Resolves #-prefixed subpath imports through the nearest package.json "imports" field.
    /// </summary>
    private string? TryResolveSubpathImport(
        string specifier,
        string startDir,
        ResolutionKind kind,
        bool preferDeclarations)
    {
        string? dir = startDir;
        while (dir != null)
        {
            ThrowIfCancellationRequested();
            string pkgPath = Path.Combine(dir, "package.json");
            var pkg = LoadPackageJson(pkgPath);
            if (pkg != null)
            {
                if (pkg.Imports != null)
                {
                    var resolved = ExportsResolver.ResolvePackageImports(
                        pkg.Imports.Value, specifier, ConditionsFor(kind, preferDeclarations));
                    if (resolved != null)
                        return ResolveExportsPath(resolved, dir);
                }
                // Found a package.json but no matching import — stop walking
                return null;
            }
            dir = FileDiscovery.AmbientParent(dir);
        }
        return null;
    }

    /// <summary>
    /// Resolves self-referencing imports (when a package imports itself by name through its own exports).
    /// </summary>
    private string? TryResolveSelfReference(
        string specifier,
        string startDir,
        ResolutionKind kind,
        bool preferDeclarations)
    {
        var (packageName, subpath) = ParsePackageSpecifier(specifier);

        string? dir = startDir;
        while (dir != null)
        {
            ThrowIfCancellationRequested();
            string pkgPath = Path.Combine(dir, "package.json");
            var pkg = LoadPackageJson(pkgPath);
            if (pkg?.Name == packageName && pkg.Exports != null)
            {
                var resolved = ExportsResolver.ResolvePackageExports(
                    pkg.Exports.Value, subpath, ConditionsFor(kind, preferDeclarations));
                if (resolved != null)
                    return ResolveExportsPath(resolved, dir);
                return null;
            }
            dir = FileDiscovery.AmbientParent(dir);
        }
        return null;
    }

    private string[] ConditionsFor(ResolutionKind kind, bool preferDeclarations)
    {
        if (_resolutionOptions.Mode == ModuleResolutionMode.Bundler)
        {
            if (preferDeclarations)
                return kind == ResolutionKind.Cjs
                    ? ["types", "require", "default"]
                    : ["types", "import", "default"];
            return kind == ResolutionKind.Cjs ? ["require", "default"] : ["import", "default"];
        }

        return (kind, preferDeclarations) switch
        {
            (ResolutionKind.Cjs, true) => ExportsResolver.TypeCjsConditions,
            (_, true) => ExportsResolver.TypeEsmConditions,
            (ResolutionKind.Cjs, false) => ExportsResolver.CjsConditions,
            _ => ExportsResolver.EsmConditions,
        };
    }

    /// <summary>
    /// Loads a package.json with caching.
    /// </summary>
    private ModulePackageJson? LoadPackageJson(string path)
    {
        if (_packageJsonCache.TryGetValue(path, out var cached))
            return cached;

        // Route through ResolverFileExists/ResolverReadAllText so test mode (virtual FS)
        // can serve package.json from the in-memory map.
        ModulePackageJson? pkg = null;
        if (ResolverFileExists(path))
        {
            try { pkg = ModulePackageJson.TryLoadFromContent(ResolverReadAllText(path)); }
            catch (OperationCanceledException) { throw; }
            catch { pkg = null; }
        }
        _packageJsonCache[path] = pkg;
        return pkg;
    }

    private static readonly string[] SourceExtensions =
        [".ts", ".tsx", ".d.ts", ".cts", ".d.cts", ".mts", ".d.mts", ".js", ".jsx", ".cjs", ".mjs"];

    private string AddExtensionIfNeeded(string path)
    {
        return TryAddExtension(path)
            ?? throw new ModuleResolutionException(ModuleResolutionFailure.NotFound,
                $"Module Error: Cannot resolve module '{path}'. File not found.");
    }

    /// <summary>
    /// Resolves a triple-slash reference path to an absolute file path.
    /// </summary>
    /// <param name="refPath">The path specified in the reference directive.</param>
    /// <param name="containingFilePath">The absolute path of the file containing the directive.</param>
    /// <returns>Absolute path to the referenced file.</returns>
    private string ResolveReferencePath(string refPath, string containingFilePath)
    {
        string directory = Path.GetDirectoryName(containingFilePath)!;
        string resolved = Path.GetFullPath(Path.Combine(directory, refPath));

        // Add .ts extension if needed
        if (!ResolverFileExists(resolved) && !resolved.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
        {
            resolved += ".ts";
        }

        if (!ResolverFileExists(resolved))
        {
            throw new Exception($"Type Error: Referenced file not found: '{refPath}' (resolved to '{resolved}')");
        }

        return resolved;
    }

    /// <summary>
    /// Loads a script file referenced via triple-slash directive.
    /// Uses separate circular detection from module imports.
    /// </summary>
    /// <param name="absolutePath">Absolute path to the script file.</param>
    /// <param name="decoratorMode">Decorator mode for parsing.</param>
    /// <param name="referencingFile">The file that contains the reference (for error messages).</param>
    /// <returns>The parsed script module.</returns>
    private ParsedModule LoadScriptReference(string absolutePath, DecoratorMode decoratorMode, string referencingFile)
    {
        absolutePath = Path.GetFullPath(absolutePath);

        // Return cached module if already loaded
        if (_moduleCache.TryGetValue(absolutePath, out var cached))
        {
            return cached;
        }

        // Check for circular reference
        if (_loadingScriptRefs.Contains(absolutePath))
        {
            throw new Exception($"Type Error: Circular triple-slash reference detected: '{absolutePath}' is referenced while still being processed.");
        }

        _loadingScriptRefs.Add(absolutePath);

        try
        {
            // Load the script using the normal LoadModule path
            // This will also process any nested path references
            return LoadModule(absolutePath, decoratorMode);
        }
        finally
        {
            _loadingScriptRefs.Remove(absolutePath);
        }
    }

    /// <summary>
    /// Loads a module and all its dependencies, detecting circular dependencies.
    /// </summary>
    /// <param name="absolutePath">Absolute path to the module file</param>
    /// <param name="decoratorMode">Decorator mode to use for parsing</param>
    /// <returns>The parsed module with dependencies populated</returns>
    /// <exception cref="Exception">If a circular dependency is detected</exception>
    public ParsedModule LoadModule(string absolutePath, DecoratorMode decoratorMode = DecoratorMode.None)
    {
        ThrowIfCancellationRequested();
        if (absolutePath.StartsWith(AmbientModulePrefix, StringComparison.Ordinal))
        {
            return _moduleCache.TryGetValue(absolutePath, out var ambient)
                ? ambient
                : throw new Exception($"Module Error: Unknown ambient module '{absolutePath}'.");
        }

        if (absolutePath.StartsWith(TypeScriptLibProvider.VirtualPathPrefix, StringComparison.Ordinal))
            return LoadTypeScriptLibModule(absolutePath, decoratorMode);

        // Embedded stdlib TypeScript module — compile from resource instead of filesystem.
        if (absolutePath.StartsWith(EmbeddedStdlibProvider.VirtualPathPrefix, StringComparison.Ordinal))
        {
            return LoadStdlibModule(absolutePath, decoratorMode);
        }

        // dotnet: interop module — synthesized placeholder; exports are added per importing
        // statement by DotNetImports.EnsureImports (see the import loop below).
        if (DotNetImports.IsDotNetSpecifier(absolutePath))
        {
            if (!_moduleCache.TryGetValue(absolutePath, out var dotnetModule))
            {
                dotnetModule = DotNetImports.CreateModule(absolutePath);
                _moduleCache[absolutePath] = dotnetModule;
            }
            return dotnetModule;
        }

        if (DotNetExtensionImports.IsSpecifier(absolutePath))
        {
            if (!_moduleCache.TryGetValue(absolutePath, out var extensionModule))
            {
                extensionModule = DotNetExtensionImports.CreateModule(absolutePath);
                _moduleCache[absolutePath] = extensionModule;
            }
            return extensionModule;
        }

        // Primitive C# module — materialize a placeholder ParsedModule with types.
        // Origin-gating in ResolveModulePath has already ensured only stdlib-origin
        // modules resolve here, so no per-caller check is needed.
        if (absolutePath.StartsWith(PrimitiveRegistry.Prefix, StringComparison.Ordinal))
        {
            if (!_moduleCache.TryGetValue(absolutePath, out var primitiveModule))
            {
                var primitiveName = PrimitiveRegistry.GetPrimitiveName(absolutePath)!;
                primitiveModule = new ParsedModule(absolutePath, []) { IsBuiltIn = true, IsTypeChecked = true };
                var primitiveTypes = BuiltInModuleTypes.GetPrimitiveTypes(primitiveName);
                if (primitiveTypes != null)
                {
                    foreach (var (name, type) in primitiveTypes)
                    {
                        primitiveModule.ExportedTypes[name] = type;
                    }
                    primitiveModule.DefaultExportType = new TypeInfo.Record(
                        primitiveModule.ExportedTypes.ToFrozenDictionary());
                }
                _moduleCache[absolutePath] = primitiveModule;
            }
            return primitiveModule;
        }

        // Skip built-in modules - they don't need to be loaded from files
        if (absolutePath.StartsWith(BuiltInModuleRegistry.BuiltInPrefix))
        {
            // Return a placeholder module for built-in modules
            var moduleName = BuiltInModuleRegistry.GetModuleName(absolutePath) ?? "builtin";
            if (!_moduleCache.TryGetValue(absolutePath, out var builtinModule))
            {
                builtinModule = new ParsedModule(absolutePath, []) { IsBuiltIn = true, IsTypeChecked = true };
                // Populate the exported types from the built-in module type definitions
                var moduleTypes = BuiltInModuleTypes.GetModuleTypes(moduleName);
                if (moduleTypes != null)
                {
                    foreach (var (name, type) in moduleTypes)
                    {
                        builtinModule.ExportedTypes[name] = type;
                    }

                    // Set default export to a record of all exports, enabling: import fs from 'fs'
                    builtinModule.DefaultExportType = new TypeInfo.Record(
                        builtinModule.ExportedTypes.ToFrozenDictionary()
                    );
                }
                _moduleCache[absolutePath] = builtinModule;
            }
            return builtinModule;
        }

        absolutePath = Path.GetFullPath(absolutePath);

        // Return cached module if already loaded
        if (_moduleCache.TryGetValue(absolutePath, out var cached))
        {
            return cached;
        }

        // Check for circular dependency
        if (_loadingModules.Contains(absolutePath))
        {
            throw new Exception($"Module Error: Circular dependency detected involving '{absolutePath}'.");
        }

        _loadingModules.Add(absolutePath);

        try
        {
            // Capture text and its byte checksum together; symbol emission must describe this
            // snapshot even if the source changes on disk before the assembly is saved.
            var document = ResolverReadSourceDocument(absolutePath);
            string source = document.Text;

            bool isJsxSource = IsJsxSourcePath(absolutePath);
            var lexer = new Lexer(source) { JsxTolerant = isJsxSource }
                .WithCancellation(EffectiveCancellationToken);
            var tokens = lexer.ScanTokens();
            // Parse into a document so the module keeps its text, checksum and statement spans —
            // what debug symbols and editor navigation both resolve positions against.
            ParseDiagnosticResult parseResult;
            IReadOnlyList<Token> retainedTokens;
            if (EditorParseTarget is { } target && string.Equals(Path.GetFullPath(target.Path), absolutePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                // Keep the original lexer above: its reference directives and per-file pragmas
                // still drive the normal resolver/program pipeline below. The private editor
                // parse owns entirely new tokens, AST and source metadata.
                var artifact = Parser.ParseForEditor(document, target.CursorOffset, target.QueryKind, target.Policy,
                    decoratorMode, JsxOptions, EffectiveCancellationToken);
                document = artifact.Document;
                retainedTokens = artifact.Tokens;
                parseResult = artifact.ParseResult;
            }
            else
            {
                var parser = new Parser(tokens, decoratorMode)
                    .WithCancellation(EffectiveCancellationToken)
                    .WithSourceDocument(document)
                    .AsDeclarationFile(IsDeclarationFilePath(absolutePath))
                    .WithFilePath(absolutePath)
                    .WithMaxErrors(RecoverParseErrors ? 1000 : 10);
                if (CaptureEditorSyntax) parser.WithEditorSyntax();
                if (isJsxSource)
                    parser.WithJsx(source, (JsxOptions ?? JsxParseOptions.Default).ApplyPragmas(lexer.Pragmas));
                parseResult = parser.Parse();
                retainedTokens = tokens.ToArray();
            }

            // Product loading remains fail-fast. Diagnostic-oriented callers can keep
            // the recovered statement list and compare the parser diagnostics instead.
            if (!parseResult.IsSuccess && !RecoverParseErrors)
            {
                string? parentName = Path.GetFileName(Path.GetDirectoryName(absolutePath));
                string displayName = string.IsNullOrEmpty(parentName)
                    ? Path.GetFileName(absolutePath)
                    : $"{parentName}/{Path.GetFileName(absolutePath)}";
                throw new Exception(
                    $"{parseResult.Diagnostics.First()} in '{displayName}' ({absolutePath})");
            }

            var statements = parseResult.Statements;
            var module = new ParsedModule(absolutePath, statements, parseResult.FirstDynamicSourceImport)
            {
                Tokens = retainedTokens,
                Pragmas = lexer.Pragmas,
                HitParseErrorLimit = parseResult.HitErrorLimit,
                IsDeclarationFile = IsDeclarationFilePath(absolutePath),
                Document = document,
            };
            module.ParseDiagnostics.AddRange(parseResult.Diagnostics);

            // Explicit ES module source extensions do not need an import or export marker.
            module.IsScript = (module.IsDeclarationFile || !HasExplicitEsModuleExtension(absolutePath))
                && ScriptDetector.IsScriptFile(statements);

            // Determine if this is a CommonJS module. A .d.cts file declares its exports as any
            // declaration file does, and has no body to run.
            module.IsCommonJs = !module.IsDeclarationFile && CommonJsDetector.Detect(
                absolutePath, ResolverFileExists, ResolverReadAllText) == CommonJsDetector.ModuleKind.CommonJs;

            // CommonJS files are modules, not scripts — they have isolated scope and their own
            // synthetic require/module/exports bindings. Override the no-import/export heuristic.
            if (module.IsCommonJs)
            {
                module.IsScript = false;
            }

            // Declaration graphs are routinely cyclic (including @types/node).
            // Publish the parsed shell before following references/imports so a
            // back-edge can reuse it. Runtime modules retain the historical
            // circular-dependency diagnostic.
            if (module.IsDeclarationFile)
                _moduleCache[absolutePath] = module;

            // Referenced scripts contribute global declarations without changing the
            // referrer's scope. Modules identified by extension keep their own scope.
            // NOTE: Process BEFORE caching to properly detect circular references
            var directives = lexer.TripleSlashDirectives;
            var pathRefs = directives.Where(d => d.Type == TripleSlashReferenceType.Path).ToList();
            module.NoDefaultLib = directives.Any(d => d.Type == TripleSlashReferenceType.NoDefaultLib);

            if (pathRefs.Count > 0)
            {
                // Load referenced files.
                foreach (var pathRef in pathRefs)
                {
                    string refPath = ResolveReferencePath(pathRef.Value, absolutePath);
                    var refModule = LoadScriptReference(refPath, decoratorMode, absolutePath);

                    // A referenced declaration file can introduce ambient external modules
                    // consumed later in this file (the TypeScript JSX corpus commonly
                    // references react.d.ts and then imports `react`). Register those names
                    // before resolving this module's import statements so a real declaration
                    // wins over an executable fallback package.
                    if (refModule.IsDeclarationFile)
                        RegisterAmbientModuleDeclarations([refModule]);

                    // An earlier import can give a marker-free file module scope.
                    // Validate the reference against the source itself.
                    if (!refModule.IsDeclarationFile && (refModule.IsCommonJs ||
                        !ScriptDetector.IsScriptFile(refModule.Statements)))
                    {
                        throw new Exception($"Type Error: /// <reference path=\"{pathRef.Value}\"> cannot reference a module file. Referenced file '{refPath}' contains import/export statements.");
                    }

                    module.PathReferences.Add(pathRef);
                    AddTypeDependency(module, refModule, referenceOnly: !refModule.IsDeclarationFile);
                    if (!refModule.IsDeclarationFile)
                        module.PathReferencedScripts.Add(refModule);
                }
            }

            // Runtime scripts are cached only after path-reference processing so
            // their existing circular triple-slash diagnostic remains intact.
            if (!module.IsDeclarationFile)
                _moduleCache[absolutePath] = module;

            foreach (var libRef in directives.Where(d => d.Type == TripleSlashReferenceType.Lib))
            {
                var library = LoadTypeScriptLibModule(libRef.Value, decoratorMode);
                if (!module.ReferencedScripts.Contains(library))
                    module.ReferencedScripts.Add(library);
            }

            foreach (var typeRef in directives.Where(d => d.Type == TripleSlashReferenceType.Types))
            {
                string declarationPath = ResolveTypeReferenceDirective(typeRef.Value, absolutePath)
                    ?? throw new Exception(
                        $"Type Error: Cannot find type definition file for '{typeRef.Value}'.");
                var declarationModule = LoadModule(declarationPath, decoratorMode);
                RegisterAmbientModuleDeclarations([declarationModule]);
                AddTypeDependency(module, declarationModule);
            }

            // CommonJS modules use runtime require() instead of static imports. We still walk
            // their bodies for literal `require('./literal')` calls so the compiler can pre-load
            // the dependency graph (interpreter mode tolerates lazy discovery, but the AOT
            // compiler needs every CJS module to be present in the same assembly).
            if (module.IsCommonJs)
            {
                LoadTypeImports(module, parseResult.TypeImports, decoratorMode);
                CollectCjsRequireDependencies(module, statements, absolutePath, decoratorMode);
                return module;
            }

            // Recursively load imported modules
            foreach (var stmt in statements)
            {
                ThrowIfCancellationRequested();
                // Source-phase imports describe the uninstantiated module itself.
                // Their targets never enter the type or execution dependency graph.
                if (stmt is Stmt.Import { IsSourcePhase: false } import)
                {
                    if (module.IsDeclarationFile
                        && IsRuntimeFacadeSpecifier(import.ModulePath))
                    {
                        // A declaration package's `node:*` imports refer to its
                        // ambient module declarations, not SharpTS's executable
                        // stdlib facade with the same specifier.
                        continue;
                    }

                    ParsedModule importedModule;
                    try
                    {
                        string importedPath = ResolveModulePath(import.ModulePath, absolutePath,
                            importAttributes: import.ImportAttributes);
                        importedModule = LoadModule(importedPath, decoratorMode);
                    }
                    catch (ModuleResolutionException ex) when (CanRecoverResolutionFailure(ex))
                    {
                        // Program loading must keep the rest of the graph alive
                        // so the checker can report canonical TS2307 at the
                        // import site. Runtime-only resolution remains eager.
                        continue;
                    }
                    // dotnet: modules resolve their export surface from the importing
                    // statements — each named import is resolved (and validated) here.
                    if (importedModule.IsDotNetModule)
                    {
                        DotNetImports.EnsureImports(importedModule, import);
                    }
                    else if (importedModule.IsDotNetExtensionModule)
                    {
                        DotNetExtensionImports.EnsureSideEffectImport(
                            module, importedModule, import);
                    }
                    // Files loaded via import are always modules, even if they have no exports
                    // (e.g., side-effect imports like `import './polyfill'`)
                    importedModule.IsScript = false;
                    if (!module.Dependencies.Contains(importedModule))
                    {
                        module.Dependencies.Add(importedModule);
                    }
                    if (!module.IsDeclarationFile &&
                        import.HasRuntimeBinding &&
                        import.ImportAttributes is not { Count: > 0 } &&
                        importedModule.IsDeclarationFile)
                    {
                        TryAddRuntimeDependency(
                            module, import.ModulePath, absolutePath,
                            ResolutionKind.Esm, decoratorMode);
                    }
                }
                else if (stmt is Stmt.Export export && export.FromModulePath != null)
                {
                    if (module.IsDeclarationFile
                        && IsRuntimeFacadeSpecifier(export.FromModulePath))
                    {
                        continue;
                    }

                    // Re-export: export { x } from './foo' or export * from './foo'
                    string reexportPath;
                    try
                    {
                        reexportPath = ResolveModulePath(export.FromModulePath, absolutePath,
                            importAttributes: export.ImportAttributes);
                    }
                    catch (ModuleResolutionException ex) when (CanRecoverResolutionFailure(ex))
                    {
                        continue;
                    }
                    if (DotNetImports.IsDotNetSpecifier(reexportPath))
                    {
                        throw new Exception(
                            $"Module Error: re-exporting from '{export.FromModulePath}' is not supported. " +
                            "Import the type and re-export the local binding instead.");
                    }
                    var reexportedModule = LoadModule(reexportPath, decoratorMode);
                    // Re-exported files are always modules
                    reexportedModule.IsScript = false;
                    if (!module.Dependencies.Contains(reexportedModule))
                    {
                        module.Dependencies.Add(reexportedModule);
                    }
                    if (!module.IsDeclarationFile &&
                        export.HasRuntimeBinding &&
                        export.ImportAttributes is not { Count: > 0 } &&
                        reexportedModule.IsDeclarationFile)
                    {
                        TryAddRuntimeDependency(
                            module, export.FromModulePath, absolutePath,
                            ResolutionKind.Esm, decoratorMode);
                    }
                }
                else if (stmt is Stmt.ImportRequire importReq)
                {
                    if (module.IsDeclarationFile
                        && IsRuntimeFacadeSpecifier(importReq.ModulePath))
                    {
                        continue;
                    }

                    // CommonJS-style import: import x = require('./foo')
                    // Skip built-in modules (fs, path, etc.)
                    if (BuiltInModuleRegistry.GetModuleName(importReq.ModulePath) != null)
                    {
                        continue;
                    }

                    if (DotNetImports.IsDotNetSpecifier(importReq.ModulePath))
                    {
                        throw new Exception(
                            $"Module Error: '{importReq.ModulePath}' is not available via import-require. " +
                            "Use a named ESM import instead: import { TypeName } from \"" + importReq.ModulePath + "\".");
                    }

                    string importedPath = ResolveModulePath(importReq.ModulePath, absolutePath);
                    var importedModule = LoadModule(importedPath, decoratorMode);
                    // Files loaded via require are always modules
                    importedModule.IsScript = false;
                    if (!module.Dependencies.Contains(importedModule))
                    {
                        module.Dependencies.Add(importedModule);
                    }
                    if (!module.IsDeclarationFile && importedModule.IsDeclarationFile)
                    {
                        TryAddRuntimeDependency(
                            module, importReq.ModulePath, absolutePath,
                            ResolutionKind.Cjs, decoratorMode);
                    }
                }
            }

            LoadTypeImports(module, parseResult.TypeImports, decoratorMode);

            // ESM modules (and scripts) can also reach modules via bare require() — it's a
            // global in SharpTS, mirroring Node's createRequire interop. Walk the body for
            // literal require() specifiers so they get bundled into compiled output. This
            // covers both the global require interop (#1217) and the canonical
            // `const require = createRequire(import.meta.url)` pattern from node:module.
            // Compiled mode is strict-AOT, so every literal target must be present in the
            // static graph; the interpreter still resolves the same call lazily.
            CollectCjsRequireDependencies(module, statements, absolutePath, decoratorMode);

            return module;
        }
        finally
        {
            _loadingModules.Remove(absolutePath);
        }
    }

    /// <summary>
    /// Loads the modules that <c>import("./types").Options</c> types name. Only their types are
    /// wanted, so an executable one stays out of the graph that runs.
    /// </summary>
    private void LoadTypeImports(
        ParsedModule module, IReadOnlyList<ImportTypeNode> imports, DecoratorMode decoratorMode)
    {
        foreach (var import in imports)
        {
            ThrowIfCancellationRequested();
            if (module.IsDeclarationFile && IsRuntimeFacadeSpecifier(import.Specifier))
                continue;

            string path;
            try
            {
                path = ResolveModulePath(import.Specifier, module.Path, importAttributes: import.ImportAttributes);
            }
            catch (ModuleResolutionException ex) when (ex.Reason == ModuleResolutionFailure.NotFound)
            {
                continue; // the checker reports TS2307 where the type is used
            }

            // JavaScript has no types to give.
            if (Path.GetExtension(path).ToLowerInvariant() is ".js" or ".jsx" or ".cjs" or ".mjs")
                continue;
            var dependency = LoadModule(path, decoratorMode);
            if (!ReferenceEquals(dependency, module))
                AddTypeDependency(module, dependency, referenceOnly: !dependency.IsDeclarationFile);
        }
    }

    private bool IsRuntimeFacadeSpecifier(string specifier)
    {
        // A node:* specifier in a declaration file always refers to an ambient module
        // declaration or the stdlib facade — never to a loadable source file. @types/node
        // imports modules SharpTS's stdlib doesn't provide (e.g. node:console); those must
        // bind ambiently rather than fall through to bare-specifier file resolution.
        if (specifier.StartsWith("node:", StringComparison.Ordinal))
            return true;
        return _stdlibChain.TryResolve(specifier, out var resolved)
            && resolved is not null;
    }

    internal bool CanRecoverResolutionFailure(ModuleResolutionException exception) =>
        _programOptions.PreferDeclarationFiles && exception.Reason == ModuleResolutionFailure.NotFound;

    private void TryAddRuntimeDependency(
        ParsedModule owner,
        string specifier,
        string containingPath,
        ResolutionKind kind,
        DecoratorMode decoratorMode)
    {
        try
        {
            string runtimePath = ResolveRuntimeModulePath(specifier, containingPath, kind);
            var runtimeModule = LoadModule(runtimePath, decoratorMode);
            runtimeModule.IsScript = false;
            if (!owner.RuntimeDependencies.Contains(runtimeModule))
                owner.RuntimeDependencies.Add(runtimeModule);
        }
        catch (ModuleResolutionException ex) when (CanRecoverResolutionFailure(ex))
        {
            // A declaration-only package remains valid for type-only consumers. A value
            // consumer receives the normal runtime module-not-found diagnostic if executed.
        }
    }

    /// <summary>
    /// Loads a stdlib TypeScript module from its embedded resource. The virtual
    /// path (e.g. "stdlib:node/querystring.ts") is used as both the module ID
    /// and cache key — there is no real filesystem location.
    /// </summary>
    private ParsedModule LoadStdlibModule(string virtualPath, DecoratorMode decoratorMode)
    {
        if (_moduleCache.TryGetValue(virtualPath, out var cached))
            return cached;

        if (_loadingModules.Contains(virtualPath))
            throw new Exception($"Module Error: Circular dependency detected involving '{virtualPath}'.");

        StdlibModule? stdlibModule;
        var npmSpecifier = EmbeddedNpmFallbackProvider.TryExtractSpecifier(virtualPath);
        if (npmSpecifier is not null)
        {
            if (!_npmFallback.TryResolve(npmSpecifier, out stdlibModule) || stdlibModule is null)
                throw new Exception($"Module Error: No npm-fallback provider resolved '{npmSpecifier}'.");
        }
        else
        {
            var specifier = EmbeddedStdlibProvider.TryExtractSpecifier(virtualPath);
            if (specifier is null)
                throw new Exception($"Module Error: Malformed stdlib virtual path '{virtualPath}'.");

            if (!_stdlibChain.TryResolve(specifier, out stdlibModule) || stdlibModule is null)
                throw new Exception($"Module Error: No stdlib provider resolved '{specifier}'.");
        }

        if (stdlibModule.Source is not TypeScriptSource tsSource)
            throw new Exception($"Module Error: Stdlib module '{stdlibModule.Specifier}' is not TypeScript source.");

        _loadingModules.Add(virtualPath);
        try
        {
            var lexer = new Lexer(tsSource.Text).WithCancellation(EffectiveCancellationToken);
            var tokens = lexer.ScanTokens();
            // Marked virtual: the stdlib is embedded in the compiler, so there is no file on disk a
            // debugger could open — its text has to travel with the symbols instead.
            var document = new SourceDocument(virtualPath, tsSource.Text, isVirtual: true);
            var parser = new Parser(tokens, decoratorMode)
                .WithCancellation(EffectiveCancellationToken)
                .WithSourceDocument(document);
            if (CaptureEditorSyntax) parser.WithEditorSyntax();
            var parseResult = parser.Parse();
            if (!parseResult.IsSuccess)
                throw new Exception(parseResult.Diagnostics.First().ToString());

            var module = new ParsedModule(virtualPath, parseResult.Statements, parseResult.FirstDynamicSourceImport)
            {
                Tokens = tokens.ToArray(),
                IsScript = false,
                IsCommonJs = false,
                Document = document,
            };

            _moduleCache[virtualPath] = module;

            // Recursively resolve imports. Stdlib modules should only import from
            // other stdlib specifiers or C# built-ins; the resolver chain handles
            // both transparently.
            foreach (var stmt in parseResult.Statements)
            {
                ThrowIfCancellationRequested();
                if (stmt is Stmt.Import { IsSourcePhase: false } import)
                {
                    var importedPath = ResolveModulePath(import.ModulePath, virtualPath, importAttributes: import.ImportAttributes);
                    var importedModule = LoadModule(importedPath, decoratorMode);
                    importedModule.IsScript = false;
                    if (!module.Dependencies.Contains(importedModule))
                        module.Dependencies.Add(importedModule);
                }
                else if (stmt is Stmt.Export export && export.FromModulePath != null)
                {
                    var reexportPath = ResolveModulePath(export.FromModulePath, virtualPath, importAttributes: export.ImportAttributes);
                    var reexportedModule = LoadModule(reexportPath, decoratorMode);
                    reexportedModule.IsScript = false;
                    if (!module.Dependencies.Contains(reexportedModule))
                        module.Dependencies.Add(reexportedModule);
                }
            }

            return module;
        }
        finally
        {
            _loadingModules.Remove(virtualPath);
        }
    }

    /// <summary>
    /// Walks a module's body for literal `require('./literal')` calls and recursively
    /// loads each target. Adds resolved targets to <see cref="ParsedModule.Dependencies"/>.
    /// Non-literal specifiers are ignored here — the IL compiler will reject them later.
    /// Unresolvable specifiers are also ignored — they'll either resolve via the optional-dep
    /// runtime throw path or surface as a compile error from the IL emitter.
    /// </summary>
    /// <param name="stdlibOnly">When true, only specifiers that resolve to embedded stdlib
    /// modules are loaded. Current callers include all literal targets for strict AOT.</param>
    private void CollectCjsRequireDependencies(
        ParsedModule module,
        List<Stmt> statements,
        string absolutePath,
        DecoratorMode decoratorMode,
        bool stdlibOnly = false)
    {
        var walker = new CjsRequireWalker(EffectiveCancellationToken);
        foreach (var stmt in statements)
        {
            ThrowIfCancellationRequested();
            walker.Visit(stmt);
        }

        foreach (var specifier in walker.Specifiers)
        {
            ThrowIfCancellationRequested();
            // Built-in modules: skip — they're not loaded via the file system.
            if (BuiltInModuleRegistry.IsBuiltIn(specifier.StartsWith("node:") ? specifier[5..] : specifier))
                continue;

            string requiredPath;
            try
            {
                // Literal require() — pass Cjs so dual-export packages route to the
                // "require" entry, not "import" (matches Node semantics).
                requiredPath = ResolveRuntimeModulePath(
                    specifier, absolutePath, ResolutionKind.Cjs);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Optional dep / will be handled at runtime by the optional-dep throw path.
                continue;
            }

            if (stdlibOnly &&
                !requiredPath.StartsWith(EmbeddedStdlibProvider.VirtualPathPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            ParsedModule requiredModule;
            try
            {
                requiredModule = LoadModule(requiredPath, decoratorMode);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                continue;
            }

            if (!module.Dependencies.Contains(requiredModule))
            {
                module.Dependencies.Add(requiredModule);
            }
        }
    }

    /// <summary>
    /// AST walker that collects literal-specifier require() call arguments from a CJS body.
    /// </summary>
    private sealed class CjsRequireWalker(CancellationToken cancellationToken) : AstVisitorBase
    {
        public List<string> Specifiers { get; } = [];

        public override void Visit(Expr expression)
        {
            cancellationToken.ThrowIfCancellationRequested();
            base.Visit(expression);
        }

        public override void Visit(Stmt statement)
        {
            cancellationToken.ThrowIfCancellationRequested();
            base.Visit(statement);
        }

        protected override void VisitCall(Expr.Call expr)
        {
            if (expr.Callee is Expr.Variable v &&
                v.Name.Lexeme == "require" &&
                expr.Arguments.Count == 1 &&
                expr.Arguments[0] is Expr.Literal lit &&
                lit.Value is string specifier)
            {
                Specifiers.Add(specifier);
            }
            base.VisitCall(expr);
        }
    }

    /// <summary>
    /// Returns all loaded modules in dependency order (topological sort).
    /// Dependencies and script references come before the modules that depend on them.
    /// </summary>
    /// <param name="entryPoint">The entry point module</param>
    /// <returns>List of modules in dependency order</returns>
    public List<ParsedModule> GetModulesInOrder(ParsedModule entryPoint)
        => GetModulesInOrder([entryPoint]);

    /// <summary>
    /// Returns executable modules in dependency order, substituting package JavaScript
    /// entries for the declaration entries used by the type-check graph.
    /// </summary>
    public List<ParsedModule> GetRuntimeModulesInOrder(ParsedModule entryPoint)
        => GetRuntimeModulesInOrder([entryPoint]);

    /// <summary>
    /// Returns the modules that a worker runs: those of <see cref="GetRuntimeModulesInOrder(ParsedModule)"/>
    /// and the scripts that triple-slash path references name.
    /// </summary>
    public List<ParsedModule> GetWorkerModulesInOrder(ParsedModule entryPoint)
        => GetRuntimeModulesInOrder([entryPoint], includePathReferences: true);

    /// <summary>Returns the union of executable root graphs in dependency order.</summary>
    public List<ParsedModule> GetRuntimeModulesInOrder(
        IEnumerable<ParsedModule> entryPoints, bool includePathReferences = false)
    {
        ThrowIfCancellationRequested();
        List<ParsedModule> result = [];
        HashSet<string> visited = [];

        void Visit(ParsedModule module)
        {
            ThrowIfCancellationRequested();
            if (!visited.Add(module.Path))
                return;

            if (includePathReferences)
            {
                foreach (var script in module.PathReferencedScripts)
                    Visit(script);
            }
            foreach (var dependency in module.Dependencies.Where(
                         dependency => !dependency.IsDeclarationFile))
                Visit(dependency);
            foreach (var dependency in module.RuntimeDependencies)
                Visit(dependency);

            if (!module.IsDeclarationFile)
                result.Add(module);
        }

        foreach (ParsedModule entryPoint in entryPoints)
            Visit(entryPoint);
        return result;
    }

    private sealed record AmbientPattern(
        string Name, int Star, IReadOnlyDictionary<string, string> Requirements, string Path)
    {
        public int PrefixLength => Star < 0 ? Name.Length : Star;

        public bool Matches(string specifier) => Star < 0 ? specifier == Name
            : specifier.Length >= Name.Length - 1
                && specifier.AsSpan().StartsWith(Name.AsSpan(0, Star), StringComparison.Ordinal)
                && specifier.AsSpan().EndsWith(Name.AsSpan(Star + 1), StringComparison.Ordinal);

        public bool Accepts(IReadOnlyDictionary<string, string>? attributes)
            => Requirements.Count == 0 || attributes is not null && Requirements.All(
                pair => attributes.TryGetValue(pair.Key, out var value) && value == pair.Value);
    }

    private string? MatchAmbientPattern(string specifier, IReadOnlyDictionary<string, string>? attributes)
    {
        var candidates = _ambientPatterns.Where(pattern => pattern.Matches(specifier) &&
            pattern.Accepts(attributes)).ToArray();

        // TypeScript 7.1 eliminates strict supertypes first. A larger set of
        // unrelated keys does not outrank a smaller, incomparable requirement.
        // Remaining ties use longest prefix, then original declaration order.
        AmbientPattern? best = null;
        foreach (var candidate in candidates)
        {
            ThrowIfCancellationRequested();
            if (candidates.Any(other => other.Requirements.Count > candidate.Requirements.Count
                && candidate.Accepts(other.Requirements)))
                continue;
            if (best is null || candidate.PrefixLength > best.PrefixLength)
                best = candidate;
        }
        return best?.Path;
    }

    // Length prefixes keep literal separators in attribute names/values
    // unambiguous. Preserve ordinary exact module names in public lookups.
    internal static string AmbientModuleKey(Stmt.DeclareModule declaration)
    {
        string name = declaration.ModulePath;
        var attributes = declaration.ImportAttributes;
        if (!name.Contains('*') && attributes is not { Count: > 0 }) return name;

        var key = new System.Text.StringBuilder("*");
        key.Append(name.Length).Append(':').Append(name);
        if (attributes is not null)
        {
            foreach (var (keyName, value) in attributes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                key.Append(keyName.Length).Append(':').Append(keyName).Append(value.Length).Append(':').Append(value);
        }
        return key.ToString();
    }

    /// <summary>
    /// Registers <c>declare module "name"</c> blocks from declaration roots as synthetic
    /// type-only modules, allowing imports to resolve without a runtime package.
    /// </summary>
    public void RegisterAmbientModuleDeclarations(IEnumerable<ParsedModule> declarationModules)
    {
        ThrowIfCancellationRequested();
        foreach (var declarationFile in declarationModules)
        {
            ThrowIfCancellationRequested();
            foreach (var statement in declarationFile.Statements)
            {
                ThrowIfCancellationRequested();
                if (statement is not Stmt.DeclareModule declaration ||
                    declaration.ModulePath.StartsWith("./", StringComparison.Ordinal) ||
                    declaration.ModulePath.StartsWith("../", StringComparison.Ordinal))
                {
                    continue;
                }

                int star = declaration.ModulePath.IndexOf('*');
                if (star != declaration.ModulePath.LastIndexOf('*')) continue;
                string virtualPath = AmbientModulePrefix + AmbientModuleKey(declaration);
                if (!_moduleCache.TryGetValue(virtualPath, out var module))
                {
                    module = new ParsedModule(virtualPath, [])
                    {
                        IsScript = false,
                        IsAmbientModule = true,
                        // Synthetic ambient modules originate in declaration files and should
                        // receive the same trusted-input/skip-lib-check treatment as their owner.
                        IsDeclarationFile = true,
                        // A bodyless ambient module is TypeScript's wildcard declaration for an
                        // untyped package. CJS-style `any` imports model that contract exactly.
                        IsCommonJs = declaration.IsBodyless,
                    };
                    _moduleCache[virtualPath] = module;
                    if (star < 0 && declaration.ImportAttributes is not { Count: > 0 })
                        _ambientModulePaths[declaration.ModulePath] = virtualPath;
                    else
                        _ambientPatterns.Add(new(declaration.ModulePath, star,
                            declaration.ImportAttributes ?? FrozenDictionary<string, string>.Empty, virtualPath));
                }
                foreach (Stmt member in declaration.Members)
                {
                    ThrowIfCancellationRequested();
                    if (!module.Statements.Any(existing => ReferenceEquals(existing, member)))
                        module.Statements.Add(member);
                }
                if (!declarationFile.Dependencies.Contains(module))
                    declarationFile.Dependencies.Add(module);
            }
        }
    }

    /// <summary>Returns the union of several root graphs in dependency order.</summary>
    public List<ParsedModule> GetModulesInOrder(IEnumerable<ParsedModule> entryPoints)
    {
        ThrowIfCancellationRequested();
        List<ParsedModule> result = [];
        HashSet<string> visited = [];

        void Visit(ParsedModule module)
        {
            ThrowIfCancellationRequested();
            if (visited.Contains(module.Path))
            {
                return;
            }
            visited.Add(module.Path);

            // Visit type-only references first. Only scripts contribute global bindings.
            foreach (var refScript in module.ReferencedScripts)
            {
                Visit(refScript);
            }

            // Visit module dependencies
            foreach (var dep in module.Dependencies)
            {
                Visit(dep);
            }

            // Then add this module
            result.Add(module);
        }

        foreach (var entryPoint in entryPoints)
            Visit(entryPoint);
        return result;
    }

    /// <summary>Real source files currently present in the resolver cache.</summary>
    public IReadOnlyList<string> LoadedFilePaths =>
        _moduleCache.Keys
            .Where(Path.IsPathFullyQualified)
            .Where(CompilerFileSystem.FileExists)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// Gets a cached module by its absolute path.
    /// </summary>
    public ParsedModule? GetCachedModule(string absolutePath)
    {
        ThrowIfCancellationRequested();
        if (absolutePath.StartsWith(TypeScriptLibProvider.VirtualPathPrefix, StringComparison.Ordinal))
            return _moduleCache.GetValueOrDefault(_programOptions.Libraries.GetVirtualPath(absolutePath));
        // Don't normalize virtual paths (builtin: sentinels, stdlib: TS sources, dotnet:
        // interop modules, primitive: C# interop modules — none resolve to a real filesystem path).
        if (!absolutePath.StartsWith(BuiltInModuleRegistry.BuiltInPrefix)
            && !absolutePath.StartsWith(EmbeddedStdlibProvider.VirtualPathPrefix, StringComparison.Ordinal)
            && !absolutePath.StartsWith(AmbientModulePrefix, StringComparison.Ordinal)
            && !DotNetImports.IsDotNetSpecifier(absolutePath)
            && !DotNetExtensionImports.IsSpecifier(absolutePath)
            && !absolutePath.StartsWith(PrimitiveRegistry.Prefix, StringComparison.Ordinal))
        {
            absolutePath = Path.GetFullPath(absolutePath);
        }
        return _moduleCache.GetValueOrDefault(absolutePath);
    }

    /// <summary>
    /// Loads a complete TypeScript program: the entry graph plus standard declaration
    /// libraries selected by <see cref="TypeScriptProgramOptions"/>.
    /// </summary>
    public ParsedModule LoadProgram(string absolutePath, DecoratorMode decoratorMode = DecoratorMode.None)
    {
        ThrowIfCancellationRequested();
        var entry = LoadModule(absolutePath, decoratorMode);
        if (!_programOptions.NoLib && !entry.NoDefaultLib)
        {
            IReadOnlyList<string> requested = _programOptions.Lib is not null
                ? _programOptions.Lib
                : _programOptions.LoadDefaultLib ? ["lib.d.ts"] : [];

            foreach (string name in requested)
            {
                ThrowIfCancellationRequested();
                ParsedModule library;
                if (_programOptions.Libraries.Contains(name))
                {
                    library = LoadTypeScriptLibModule(name, decoratorMode);
                }
                else if (_virtualFiles is null || _virtualFilesFallBackToDisk)
                {
                    // Preserve support for project-local custom library files while
                    // using embedded declarations for the standard TypeScript set.
                    string physicalPath =
                        TsConfigDeclarationResolver.ResolveLibReference(absolutePath, name);
                    library = LoadModule(physicalPath, decoratorMode);
                }
                else
                {
                    // Produce the same actionable embedded-library diagnostic in VFS
                    // and conformance runs, where physical fallback is unavailable.
                    library = LoadTypeScriptLibModule(name, decoratorMode);
                }
                AddTypeDependency(entry, library);
            }
        }

        foreach (string typeName in GetAutomaticTypeDirectiveNames(absolutePath))
        {
            ThrowIfCancellationRequested();
            string? declarationPath = ResolveTypeReferenceDirective(typeName, absolutePath);
            if (declarationPath is null)
            {
                if (_programOptions.Types is not null)
                    throw new Exception(
                        $"Type Error: Cannot find type definition file for '{typeName}'.");
            }
            else
            {
                var declaration = LoadModule(declarationPath, decoratorMode);
                RegisterAmbientModuleDeclarations([declaration]);
                AddTypeDependency(entry, declaration);
            }
        }

        return entry;
    }

    private static void AddTypeDependency(ParsedModule owner, ParsedModule dependency, bool referenceOnly = false)
    {
        if (dependency.IsScript || referenceOnly)
        {
            if (!owner.ReferencedScripts.Contains(dependency))
                owner.ReferencedScripts.Add(dependency);
        }
        else if (!owner.Dependencies.Contains(dependency))
        {
            owner.Dependencies.Add(dependency);
        }
    }

    private IEnumerable<string> GetAutomaticTypeDirectiveNames(string containingFile)
    {
        if (_programOptions.Types is not null)
            return _programOptions.Types.Distinct(StringComparer.OrdinalIgnoreCase);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string root in GetEffectiveTypeRoots(containingFile))
        {
            ThrowIfCancellationRequested();
            if (_virtualFiles is not null)
            {
                string prefix = NormalizePath(root).TrimEnd(Path.DirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                foreach (string path in _virtualFiles.Keys)
                {
                    ThrowIfCancellationRequested();
                    if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string relative = path[prefix.Length..];
                    int separator = relative.IndexOf(Path.DirectorySeparatorChar);
                    if (separator > 0)
                    {
                        string package = relative[..separator];
                        names.Add(package.Contains("__", StringComparison.Ordinal)
                            ? "@" + package.Replace("__", "/", StringComparison.Ordinal)
                            : package);
                    }
                }
                if (!_virtualFilesFallBackToDisk)
                    continue;
            }

            if (!CompilerFileSystem.DirectoryExists(root))
                continue;
            try
            {
                foreach (string directory in CompilerFileSystem.EnumerateDirectories(root))
                {
                    string package = Path.GetFileName(directory);
                    names.Add(package.Contains("__", StringComparison.Ordinal)
                        ? "@" + package.Replace("__", "/", StringComparison.Ordinal)
                        : package);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return names;
    }

    private string? ResolveTypeReferenceDirective(string typeName, string containingFile) =>
        ResolveTypePackage(typeName, GetEffectiveTypeRoots(containingFile));

    internal string? ResolveTypePackage(string typeName, IEnumerable<string> roots)
    {
        string packageDirectoryName = typeName.StartsWith('@')
            ? typeName[1..].Replace("/", "__", StringComparison.Ordinal)
            : typeName;

        foreach (string root in roots)
        {
            ThrowIfCancellationRequested();
            string? entry = ResolveTypePackageEntry(Path.Combine(root, packageDirectoryName));
            if (entry is not null)
                return entry;
        }
        return null;
    }

    // Project preloading and type directives must select the same typesVersions entry.
    internal string? ResolveTypePackageEntry(string packageDir)
    {
        if (!ResolverDirectoryExists(packageDir))
            return null;

        var package = LoadPackageJson(Path.Combine(packageDir, "package.json"));
        string? entry = string.IsNullOrWhiteSpace(package?.Types) ? package?.Typings : package.Types;
        string defaultEntry = string.IsNullOrWhiteSpace(entry) ? "index.d.ts" : entry;
        string index = Path.Combine(packageDir, "index.d.ts");
        return TryResolveTypesVersionEntry(package, packageDir, defaultEntry)
            ?? TryResolveTypePackageTarget(packageDir, package?.Types)
            ?? TryResolveTypePackageTarget(packageDir, package?.Typings)
            ?? (ResolverFileExists(index) ? index : null);
    }

    private string? TryResolveTypePackageTarget(string packageDir, string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return null;

        try
        {
            return TryAddExtension(Path.Combine(packageDir, target.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // A malformed package path must not hide later targets or the default declaration.
            return null;
        }
    }

    private string? TryResolveTypesVersionEntry(
        ModulePackageJson? package,
        string packageDir,
        string requestedPath)
    {
        if (package?.TypesVersions is not { ValueKind: JsonValueKind.Object } versions)
            return null;

        foreach (var rangeProperty in versions.EnumerateObject())
        {
            if (!MatchesCompilerVersionRange(rangeProperty.Name)
                || rangeProperty.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string request = requestedPath
                .Replace('\\', '/')
                .TrimStart('.', '/');
            foreach (var mapping in rangeProperty.Value.EnumerateObject())
            {
                if (!TryMatchTypesVersionPattern(
                        mapping.Name, request, out string wildcard))
                {
                    continue;
                }

                if (mapping.Value.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var target in mapping.Value.EnumerateArray())
                {
                    if (target.ValueKind != JsonValueKind.String)
                        continue;
                    string mapped = target.GetString()!.Replace(
                        "*", wildcard, StringComparison.Ordinal);
                    string? resolved = TryResolveTypePackageTarget(packageDir, mapped);
                    if (resolved is not null)
                        return resolved;
                }
            }

            // TypeScript selects the first matching version range.
            return null;
        }

        return null;
    }

    private static bool TryMatchTypesVersionPattern(
        string pattern,
        string request,
        out string wildcard)
    {
        int star = pattern.IndexOf('*');
        if (star < 0)
        {
            wildcard = "";
            return string.Equals(pattern, request, StringComparison.Ordinal);
        }

        string prefix = pattern[..star];
        string suffix = pattern[(star + 1)..];
        if (!request.StartsWith(prefix, StringComparison.Ordinal)
            || !request.EndsWith(suffix, StringComparison.Ordinal)
            || request.Length < prefix.Length + suffix.Length)
        {
            wildcard = "";
            return false;
        }

        wildcard = request[prefix.Length..(request.Length - suffix.Length)];
        return true;
    }

    private bool MatchesCompilerVersionRange(string range)
    {
        foreach (string alternative in range.Split(
                     "||", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            bool matches = true;
            foreach (string clause in alternative.Split(
                         ' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                string op = clause.StartsWith("<=", StringComparison.Ordinal) ? "<="
                    : clause.StartsWith(">=", StringComparison.Ordinal) ? ">="
                    : clause.StartsWith('<') ? "<"
                    : clause.StartsWith('>') ? ">"
                    : clause.StartsWith('=') ? "="
                    : "";
                string versionText = clause[op.Length..];
                // A partial bound compares only the supplied components. For
                // example, 7.1.2 satisfies both "7.1" and "<=7.1", and fails ">7.1".
                var compiler = _programOptions.TypesVersionsCompilerVersion;
                int comparison;
                if (Version.TryParse(versionText, out Version? version))
                {
                    comparison = version.Build < 0
                        ? (compiler.Major, compiler.Minor).CompareTo((version.Major, version.Minor))
                        : compiler.CompareTo(version);
                }
                else if (int.TryParse(versionText, NumberStyles.None, CultureInfo.InvariantCulture, out int major))
                {
                    comparison = compiler.Major.CompareTo(major);
                }
                else
                {
                    matches = false;
                    break;
                }

                matches &= op switch
                {
                    "<=" => comparison <= 0,
                    ">=" => comparison >= 0,
                    "<" => comparison < 0,
                    ">" => comparison > 0,
                    _ => comparison == 0,
                };
                if (!matches)
                    break;
            }
            if (matches)
                return true;
        }
        return false;
    }

    private IEnumerable<string> GetEffectiveTypeRoots(string containingFile)
    {
        if (_programOptions.TypeRoots is not null)
            return _programOptions.TypeRoots.Select(Path.GetFullPath);
        if (_resolutionOptions.TypeRoots is { Count: > 0 })
            return _resolutionOptions.TypeRoots.Select(Path.GetFullPath);

        var roots = new List<string>();
        string? directory = Path.GetDirectoryName(Path.GetFullPath(containingFile));
        while (directory is not null)
        {
            ThrowIfCancellationRequested();
            roots.Add(Path.Combine(directory, "node_modules", "@types"));
            directory = FileDiscovery.AmbientParent(directory);
        }
        return roots;
    }

    private ParsedModule LoadTypeScriptLibModule(string virtualPath, DecoratorMode decoratorMode)
    {
        ThrowIfCancellationRequested();
        var libraries = _programOptions.Libraries;
        virtualPath = libraries.GetVirtualPath(virtualPath);
        if (_moduleCache.TryGetValue(virtualPath, out var cached))
            return cached;

        if (!libraries.TryGetParsed(virtualPath, out var parsedLibrary)
            || parsedLibrary is null)
        {
            string available = string.Join(", ", libraries.AvailableLibraries.Select(libraries.GetDisplayName));
            throw new Exception(
                $"Type Error: Cannot resolve library '{virtualPath[TypeScriptLibProvider.VirtualPathPrefix.Length..]}'. " +
                $"Available libraries: {available}");
        }

        var module = new ParsedModule(virtualPath, parsedLibrary.Statements, firstDynamicSourceImport: null)
        {
            IsScript = true,
            IsDeclarationFile = true,
            IsDefaultLibrary = true,
            NoDefaultLib = true,
        };
        _moduleCache[virtualPath] = module;

        foreach (var directive in parsedLibrary.Directives.Where(
                     d => d.Type == TripleSlashReferenceType.Lib))
        {
            var dependency = LoadTypeScriptLibModule(directive.Value, decoratorMode);
            if (!module.ReferencedScripts.Contains(dependency))
                module.ReferencedScripts.Add(dependency);
        }

        return module;
    }

    internal static bool IsDeclarationFilePath(string path) =>
        path.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".d.mts", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".d.cts", StringComparison.OrdinalIgnoreCase);

    private static bool HasExplicitEsModuleExtension(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mjs" or ".mts";

    /// <summary>
    /// Clears all cached modules.
    /// </summary>
    public void ClearCache()
    {
        _moduleCache.Clear();
        _ambientModulePaths.Clear();
        _ambientPatterns.Clear();
    }

    /// <summary>
    /// Loads modules discovered through dynamic import expressions.
    /// These modules may not be in the static dependency graph but should be
    /// compiled to support runtime dynamic imports.
    /// </summary>
    /// <param name="paths">Relative module paths from dynamic import string literals</param>
    /// <param name="basePath">Base path for resolving relative paths (typically entry module path)</param>
    /// <param name="decoratorMode">Decorator mode to use for parsing</param>
    /// <param name="runtimePaths">The modules that the program runs already. A module can also be
    /// loaded for its types alone, and a dynamic import still has to bring that one in.</param>
    /// <returns>List of modules that the program did not run yet</returns>
    public List<ParsedModule> LoadDynamicImportModules(
        IEnumerable<string> paths,
        string basePath,
        DecoratorMode decoratorMode,
        IReadOnlySet<string> runtimePaths)
    {
        List<ParsedModule> newModules = [];

        foreach (var path in paths)
        {
            ThrowIfCancellationRequested();
            try
            {
                string resolvedPath = ResolveRuntimeModulePath(path, basePath);

                if (runtimePaths.Contains(resolvedPath))
                    continue;

                // Load the module (this will also load its dependencies).
                var module = LoadModule(resolvedPath, decoratorMode);
                foreach (ParsedModule loaded in GetRuntimeModulesInOrder(module))
                {
                    if (runtimePaths.Contains(loaded.Path))
                        continue;
                    loaded.IsDynamicImportOnly = true;
                    newModules.Add(loaded);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Dynamic imports may reference modules that don't exist yet
                // or are optional - don't fail the compilation
                // The runtime will handle missing modules with rejected promises
            }
        }

        return newModules;
    }
}
