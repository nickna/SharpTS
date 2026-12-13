using SharpTS.IO;
using SharpTS.Modules;

namespace SharpTS.Configuration;

/// <summary>Resolves visible <c>@types</c> packages and explicit library references.</summary>
internal static class TsConfigDeclarationResolver
{
    public static IReadOnlyList<string> Resolve(
        string configDirectory,
        IReadOnlyList<string>? types,
        IReadOnlyList<string>? typeRoots)
    {
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var result = new HashSet<string>(comparer);
        var resolver = new ModuleResolver(configDirectory);

        // lib.*.d.ts inputs are provided by ModuleResolver's pinned compiler
        // library graph. Keeping them out of this physical-file list means a
        // project does not need an npm-installed copy of TypeScript.

        var roots = typeRoots?.Select(Path.GetFullPath).ToArray() ?? FindVisibleTypeRoots(configDirectory).ToArray();
        if (types is not null)
        {
            foreach (string type in types)
            {
                // Configuration loading records the selection even when packages
                // are not installed yet. Program loading produces the diagnostic.
                try
                {
                    if (resolver.ResolveTypePackage(type, roots) is { } entry)
                        result.Add(entry);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { }
            }
        }
        else
        {
            // Match the module resolver's first successful lookup in type-root order.
            var resolvedPackages = new HashSet<string>(comparer);
            foreach (string root in roots)
            {
                if (!CompilerFileSystem.DirectoryExists(root))
                    continue;
                foreach (string directory in CompilerFileSystem.EnumerateDirectories(root))
                {
                    string name = Path.GetFileName(directory);
                    if (name.StartsWith('.') || resolvedPackages.Contains(name))
                        continue;
                    string? entry = resolver.ResolveTypePackageEntry(directory);
                    if (entry is not null)
                    {
                        resolvedPackages.Add(name);
                        result.Add(entry);
                    }
                }
            }
        }

        return result.OrderBy(p => p, comparer).ToArray();
    }

    public static string ResolveLibReference(string containingFile, string name) =>
        ResolveLib(Path.GetDirectoryName(Path.GetFullPath(containingFile))!, name);

    private static string ResolveLib(string configDirectory, string name)
    {
        string fileName = name.StartsWith("lib.", StringComparison.OrdinalIgnoreCase)
            ? name
            : $"lib.{name}";
        if (!fileName.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase))
            fileName += ".d.ts";

        foreach (string directory in Ancestors(configDirectory))
        {
            string candidate = Path.Combine(directory, "node_modules", "typescript", "lib", fileName);
            if (CompilerFileSystem.FileExists(candidate))
                return Path.GetFullPath(candidate);
        }

        throw new Exception(
            $"Error: tsconfig.json: cannot resolve lib '{name}'. Install the 'typescript' package " +
            $"so '{fileName}' is available under node_modules/typescript/lib.");
    }

    private static IEnumerable<string> FindVisibleTypeRoots(string startDirectory)
    {
        foreach (string directory in Ancestors(startDirectory))
        {
            string root = Path.Combine(directory, "node_modules", "@types");
            if (CompilerFileSystem.DirectoryExists(root))
                yield return Path.GetFullPath(root);
        }
    }

    private static IEnumerable<string> Ancestors(string startDirectory)
    {
        for (string? directory = Path.GetFullPath(startDirectory);
             directory is not null;
             directory = FileDiscovery.AmbientParent(directory))
        {
            yield return directory;
        }
    }
}
