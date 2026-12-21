namespace SharpTS.TypeScriptConformance;

/// <summary>
/// Locates the microsoft/TypeScript submodule checkout. The checkout lives at
/// <c>external/typescript/</c> relative to the repo root, which is a few levels
/// above the test assembly's bin directory.
/// </summary>
public static class TypeScriptConformancePaths
{
    public const string Revision = "715a8bf8d11b6ffac48be74167ea8caefa09e7a7";

    public static string GetCorpusRevision(string root)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("git", "rev-parse HEAD")
        {
            WorkingDirectory = root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start git to resolve the TypeScript corpus revision.");
        var revision = process.StandardOutput.ReadToEnd().Trim();
        var error = process.StandardError.ReadToEnd().Trim();
        process.WaitForExit();
        if (process.ExitCode != 0 || revision.Length != 40 || revision.Any(c => !char.IsAsciiHexDigit(c)))
            throw new InvalidOperationException($"Could not resolve the TypeScript corpus revision: {error}");
        return revision.ToLowerInvariant();
    }

    /// <summary>
    /// Walks up from <see cref="AppContext.BaseDirectory"/> looking for
    /// <c>external/typescript/tsc/internal/core/version.go</c>.
    /// The gate and type pilot require an initialized submodule.
    /// </summary>
    public static string? TryFindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "external", "typescript");
            if (File.Exists(Path.Combine(candidate, "tsc", "internal", "core", "version.go")))
                return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    // Keep identifiers relative to testdata so configs, skips and reports retain tests/cases/...
    public static string DataRoot(string root) => Path.Combine(root, "tsc", "testdata");
    public static string ConformanceDir(string root) => Path.Combine(DataRoot(root), "tests", "cases", "conformance");
    public static string BaselinesDir(string root) => Path.Combine(DataRoot(root), "baselines", "reference", "conformance");
    public static string LibDir(string root) => Path.Combine(DataRoot(root), "tests", "lib");

    /// <summary>
    /// Locates the <c>tests/conformance/SharpTS.TypeScriptConformance/</c> project source
    /// directory — the place where <c>config/</c> and <c>baselines/</c> will
    /// live. Required so tests read the live files (and can rewrite baselines
    /// with <c>SHARPTS_TSCONFORMANCE_UPDATE_BASELINE=1</c>) instead of stale
    /// copies in <c>bin/</c>.
    /// </summary>
    public static string? TryFindProjectDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "SharpTS.TypeScriptConformance");
            if (File.Exists(Path.Combine(candidate, "SharpTS.TypeScriptConformance.csproj")))
                return candidate;
            if (File.Exists(Path.Combine(dir.FullName, "SharpTS.sln")))
            {
                candidate = Path.Combine(dir.FullName, "tests", "conformance", "SharpTS.TypeScriptConformance");
                if (File.Exists(Path.Combine(candidate, "SharpTS.TypeScriptConformance.csproj")))
                    return candidate;
            }
            dir = dir.Parent;
        }
        return null;
    }
}
