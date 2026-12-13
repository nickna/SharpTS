using System.Collections.Frozen;
using System.Collections.Immutable;

namespace SharpTS.Compilation.Emitters.Modules;

internal enum ModuleExportKind { Function, Property, LiveProperty }

/// <summary>
/// A bare name denotes a known function. Properties need a runtime typeof check,
/// even when their value can be callable. Live properties also need a fresh read.
/// </summary>
internal readonly record struct ModuleExport(string Name, ModuleExportKind Kind)
{
    public static implicit operator ModuleExport(string name) => new(name, ModuleExportKind.Function);
    public static ModuleExport Property(string name) => new(name, ModuleExportKind.Property);
    public static ModuleExport LiveProperty(string name) => new(name, ModuleExportKind.LiveProperty);
}

/// <summary>
/// Keeps namespace enumeration and direct member access in sync for modules
/// that export both functions and properties. Shared across compilations.
/// </summary>
internal sealed class ModuleExportCatalog
{
    private readonly FrozenDictionary<string, ModuleExportKind> _kinds;
    public IReadOnlyList<string> Names { get; }

    public ModuleExportCatalog(params ReadOnlySpan<ModuleExport> exports)
    {
        var names = ImmutableArray.CreateBuilder<string>(exports.Length);
        var kinds = new Dictionary<string, ModuleExportKind>(exports.Length, StringComparer.Ordinal);
        foreach (var export in exports)
        {
            kinds.Add(export.Name, export.Kind);
            names.Add(export.Name);
        }

        Names = names.MoveToImmutable();
        _kinds = kinds.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public bool IsFunction(string name) =>
        _kinds.TryGetValue(name, out var kind) && kind == ModuleExportKind.Function;

    public bool IsProperty(string name) =>
        _kinds.GetValueOrDefault(name) is ModuleExportKind.Property or ModuleExportKind.LiveProperty;

    public bool IsLiveProperty(string name) =>
        _kinds.GetValueOrDefault(name) == ModuleExportKind.LiveProperty;
}
