using System.Collections.Frozen;
using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.TypeSystem.Exceptions;

namespace SharpTS.TypeSystem;

/// <summary>Resolution of <c>import("./types").Options</c> in a type.</summary>
public partial class TypeChecker
{
    // Keywords, so no declaration of a program can have these names.
    private const string ImportTypeNamespace = "import";
    private const string ExportAssignmentMember = "export";

    // Counts the import types that were read before their module was, and so are `any` for now.
    private long _pendingImportTypes;

    // Set while global scripts are collected before the modules: each of them is read again.
    private bool _importTypesAreReadAgain;

    private TypeInfo? ResolveImportType(ImportTypeNode node)
    {
        List<TypeInfo>? arguments = null;
        foreach (var argumentNode in node.TypeArguments ?? [])
        {
            if (TryToTypeInfo(argumentNode) is not { } argument) return null;
            (arguments ??= []).Add(argument);
        }
        if (_moduleResolver is null || _currentModule is null) return UnprovenEditorTypeFallback();

        ParsedModule? target;
        try
        {
            string path = _moduleResolver.ResolveModulePath(
                node.Specifier, node.ContainingPath ?? _currentModule.Path, importAttributes: node.ImportAttributes);
            target = _moduleResolver.GetCachedModule(path);
        }
        catch (ModuleResolutionException)
        {
            return ReportImportType(node, $"Cannot find module '{node.Specifier}'.", "TS2307");
        }
        // JavaScript gives no types.
        if (target is null || target.IsCommonJs) return UnprovenEditorTypeFallback();

        TypeInfo? assigned = target.HasExportAssignment
            ? ResolveDeferredModuleExportAssignment(target, _environment)
            : null;
        TypeInfo.Namespace exports = assigned as TypeInfo.Namespace
            ?? CreateModuleNamespaceType(ImportTypeNamespace, target);
        var types = new Dictionary<string, TypeInfo>(exports.Types, StringComparer.Ordinal);
        if (target.DefaultExportType is { } defaultType) types["default"] = defaultType;
        if (node.Qualifier is null && assigned is not null and not TypeInfo.Namespace)
            types[ExportAssignmentMember] = assigned;
        exports = exports with { Name = ImportTypeNamespace, Types = types.ToFrozenDictionary() };

        // A module in a cycle can still be unchecked, and its exports incomplete.
        bool complete = target.IsTypeChecked && !ReferenceEquals(target, _currentModule) &&
            (!target.HasExportAssignment || assigned is TypeInfo.Namespace || node.Qualifier is null);
        string member = node.Qualifier ?? ExportAssignmentMember;
        TypeInfo? found = exports;
        foreach (string name in member.Split('.'))
        {
            found = (found as TypeInfo.Namespace)?.Types.GetValueOrDefault(name);
            if (found is not null) continue;
            if (!complete)
            {
                _pendingImportTypes++;
                return UnprovenEditorTypeFallback();
            }
            return node.Qualifier is null
                ? ReportImportType(node, $"Module '{node.Specifier}' does not refer to a type, but is used as a type here. " +
                    $"Did you mean 'typeof import('{node.Specifier}')'?", "TS1340")
                : ReportImportType(node, $"Namespace '{node.Specifier}' has no exported member '{name}'.", "TS2694");
        }

        // From here it is a qualified name like any other.
        var scope = new TypeEnvironment(_environment);
        scope.DefineNamespace(ImportTypeNamespace, exports);
        using (new EnvironmentScope(this, scope))
        {
            string qualifiedName = $"{ImportTypeNamespace}.{member}";
            return arguments is null
                ? ResolveBareTypeAnnotation(qualifiedName)
                : ResolveGenericType(qualifiedName, arguments);
        }
    }

    // A declaration file is a trusted input, and a preparatory pass reports nothing.
    private TypeInfo ReportImportType(ImportTypeNode node, string message, string code)
    {
        if (_suppressDiagnostics == 0 && _currentModule is { IsDeclarationFile: false } &&
            !(node.ContainingPath is { } path && ModuleResolver.IsDeclarationFilePath(path)))
            throw new TypeCheckException(message, node.Line, tsCode: code);
        return UnprovenEditorTypeFallback();
    }

    /// <summary>
    /// The name and definition of an alias. Two files can write the same import type for
    /// different modules, so the file belongs to the key of a definition that has one.
    /// </summary>
    private static string TypeAliasCacheKey(string name, (string Definition, TypeNode? DefinitionNode) alias)
    {
        string key = $"{name}={alias.Definition}";
        return alias.DefinitionNode is { } node && alias.Definition.Contains("import(", StringComparison.Ordinal) &&
            FindImportType(node) is { ContainingPath: { } path }
            ? $"{key}@{path}"
            : key;
    }

    private static ImportTypeNode? FindImportType(TypeNode node)
    {
        if (node is ImportTypeNode import) return import;
        foreach (var child in TypeNodeChildren(node))
            if (FindImportType(child) is { } found)
                return found;
        return null;
    }
}
