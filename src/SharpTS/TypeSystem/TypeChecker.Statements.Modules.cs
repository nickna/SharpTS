using System.Collections.Frozen;
using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.Runtime.BuiltIns.Modules;
using SharpTS.TypeSystem.Exceptions;

namespace SharpTS.TypeSystem;

/// <summary>
/// Module statement type checking - handles export statements and module-related checking.
/// </summary>
public partial class TypeChecker
{
    /// <summary>
    /// Type-checks an export statement and registers exports in the current module.
    /// </summary>
    private void CheckExportStatement(Stmt.Export exportStmt)
    {
        // `export as namespace Foo` is a declaration-only UMD directive. Its
        // binding is installed after the module's export surface is collected.
        if (exportStmt.GlobalNamespaceName != null)
            return;

        // Handle export assignment: export = expr
        if (exportStmt.ExportAssignment != null)
        {
            if (_currentModule != null)
            {
                // Already handled in CollectModuleExports - skip if type is already set
                if (_currentModule.ExportAssignmentType != null)
                {
                    return;
                }

                // Validate mutual exclusion: cannot use export = with other exports
                if (_currentModule.ExportedTypes.Count > 0 || _currentModule.DefaultExportType != null)
                {
                    throw new TypeCheckException(
                        "An export assignment cannot be used in a module with other exported elements.",
                        exportStmt.Keyword.Line, tsCode: "TS2309");
                }
                if (_currentModule.HasExportAssignment)
                {
                    // SharpTS-only: no canonical TS code for "multiple export = declarations"
                    throw new TypeCheckException(
                        "A module cannot have multiple 'export =' declarations.",
                        exportStmt.Keyword.Line);
                }

                _currentModule.HasExportAssignment = true;
                _currentModule.ExportAssignmentType = CheckExpr(exportStmt.ExportAssignment);
            }
            else
            {
                // Not in module context - still type-check the expression
                CheckExpr(exportStmt.ExportAssignment);
            }
            return;
        }

        // Block other exports if export = was used
        if (_currentModule?.HasExportAssignment == true)
        {
            throw new TypeCheckException(
                "An export assignment cannot be used in a module with other exported elements.",
                exportStmt.Keyword.Line, tsCode: "TS2309");
        }

        if (exportStmt.IsDefaultExport)
        {
            // export default expression or export default class/function
            if (exportStmt.Declaration != null)
            {
                CheckStmt(exportStmt.Declaration);
                if (_currentModule != null)
                {
                    _currentModule.DefaultExportType = GetDeclaredType(exportStmt.Declaration);
                }
            }
            else if (exportStmt.DefaultExpr != null)
            {
                var type = CheckExpr(exportStmt.DefaultExpr);
                if (_currentModule != null)
                {
                    _currentModule.DefaultExportType = type;
                }
            }
        }
        else if (exportStmt.Declaration != null)
        {
            // export class/function/const/let
            CheckStmt(exportStmt.Declaration);
            if (_currentModule != null)
            {
                foreach (var declaration in ExportDeclarationSequence.Declarations(exportStmt.Declaration))
                {
                    string name = GetDeclarationName(declaration);
                    _currentModule.ExportedTypes[name] = GetDeclaredType(declaration);
                }
            }
        }
        else if (exportStmt.NamedExports != null && exportStmt.FromModulePath == null)
        {
            // export { x, y } - verify each exported name exists
            foreach (var spec in exportStmt.NamedExports)
            {
                bool typeOnly = exportStmt.IsTypeOnly || spec.IsTypeOnly;
                var type = spec.LocalName.Type == TokenType.STRING
                    ? TypeInfo.Any.Shared
                    : typeOnly
                    ? ResolveAnnotation(spec.LocalName.Lexeme, null) ?? TypeInfo.Any.Shared
                    : LookupVariable(spec.LocalName);
                if (_currentModule != null)
                {
                    string exportedName = spec.ExportedName?.Lexeme ?? spec.LocalName.Lexeme;
                    _currentModule.ExportedTypes[exportedName] = type;
                }
            }
        }
        else if (exportStmt.FromModulePath != null)
        {
            // Re-export: export { x } from './module' or export * from './module'
            // The actual binding happens during module resolution. Resolve once
            // here as well so a missing target is a recoverable TS2307 instead
            // of aborting program graph construction.
            if (_currentModule != null && _moduleResolver != null)
            {
                try
                {
                    string resolvedPath = _moduleResolver.ResolveModulePath(
                        exportStmt.FromModulePath, _currentModule.Path, importAttributes: exportStmt.ImportAttributes);
                    ParsedModule? sourceModule = _moduleResolver.GetCachedModule(resolvedPath);
                    if (exportStmt.NamespaceExportName is not null &&
                        sourceModule?.HasExportAssignment == true)
                    {
                        throw new TypeCheckException(
                            $"Module '{exportStmt.FromModulePath}' uses 'export =' and cannot be used with 'export *'.",
                            exportStmt.NamespaceExportName.Line,
                            tsCode: "TS2498");
                    }
                    if (exportStmt.NamespaceExportName is not null && Options.ImportHelpers)
                    {
                        throw new TypeCheckException(
                            "This syntax requires an imported helper but module 'tslib' cannot be found.",
                            exportStmt.Keyword.Line,
                            tsCode: "TS2354");
                    }
                }
                catch (TypeCheckException) { throw; }
                catch
                {
                    throw new TypeCheckException(
                        $"Cannot find module '{exportStmt.FromModulePath}'",
                        exportStmt.Keyword.Line, tsCode: "TS2307");
                }
            }
        }
    }

    private void CheckAmbientModuleName(Stmt.DeclareModule declaration)
    {
        int star = declaration.ModulePath.IndexOf('*');
        if (star != declaration.ModulePath.LastIndexOf('*'))
            RecordTypeError(new TypeCheckException(
                $"Pattern '{declaration.ModulePath}' can have at most one '*' character.",
                declaration.Keyword.Line, tsCode: "TS5061"));
        else if (star < 0 && declaration.ImportAttributes is not null)
            RecordTypeError(new TypeCheckException(
                "An ambient module declaration with import attributes must use a pattern name with an '*' character.",
                declaration.Keyword.Line, tsCode: "TS1550"));
    }

    /// <summary>
    /// Type-checks a declare module statement (module augmentation or ambient declaration).
    /// The actual merging logic is applied during CheckModules phase.
    /// </summary>
    private void CheckDeclareModuleStatement(Stmt.DeclareModule declareModule)
    {
        CheckAmbientModuleName(declareModule);
        // Store in the current module for processing during module type checking
        if (_currentModule != null)
        {
            // Check if this is augmenting an existing module or declaring an ambient module
            bool isAugmentation = false;

            // Try to resolve the module path to determine if it's augmentation vs ambient
            if (_moduleResolver != null)
            {
                try
                {
                    string resolvedPath = _moduleResolver.ResolveModulePath(declareModule.ModulePath,
                        _currentModule.Path, importAttributes: declareModule.ImportAttributes);
                    var targetModule = _moduleResolver.GetCachedModule(resolvedPath);
                    isAugmentation = targetModule is { IsAmbientModule: false };
                }
                catch
                {
                    // Path couldn't be resolved - treat as ambient declaration
                    isAugmentation = false;
                }
            }

            var declarations = isAugmentation ? _currentModule.ModuleAugmentations : _currentModule.AmbientModules;
            string key = ModuleResolver.AmbientModuleKey(declareModule);
            if (!declarations.TryGetValue(key, out var members))
                declarations[key] = members = [];
            members.AddRange(declareModule.Members);
        }

        // Ambient members can refer to each other without replacing bindings in
        // the surrounding script. Module checking publishes the export surface.
        using var scope = new EnvironmentScope(this, new TypeEnvironment(_environment));
        PreRegisterTypeDeclarations(declareModule.Members);
        foreach (var member in declareModule.Members)
        {
            CheckDeclareBlockMember(member);
        }
    }

    /// <summary>
    /// Type-checks a declare global statement (global augmentation).
    /// Merges declarations into the global scope.
    /// </summary>
    private void CheckDeclareGlobalStatement(Stmt.DeclareGlobal declareGlobal)
    {
        if (_currentModule?.IsScript == true)
        {
            RecordTypeError(new TypeCheckException(
                "Augmentations for the global scope can only be directly nested in external modules or ambient module declarations.",
                declareGlobal.Keyword.Line,
                tsCode: "TS2669"));
        }

        foreach (Stmt.Export export in declareGlobal.Members.OfType<Stmt.Export>())
        {
            foreach (Stmt.ExportSpecifier spec in export.NamedExports ?? [])
            {
                if (spec.LocalName.Lexeme == "globalThis")
                {
                    RecordTypeError(new TypeCheckException(
                        "Cannot export 'globalThis'. Only local declarations can be exported from a module.",
                        spec.LocalName.Line,
                        tsCode: "TS2661"));
                }
            }
        }

        // Store in the current module for processing during module type checking
        if (_currentModule != null)
        {
            foreach (Stmt member in declareGlobal.Members)
                if (!_currentModule.GlobalAugmentations.Contains(member))
                    _currentModule.GlobalAugmentations.Add(member);
        }

        // Type-check and merge each declaration into the actual global environment. This visitor
        // can run while nested inside an exported UMD namespace (`namespace React { global {
        // namespace JSX { ... } } }`); using the current environment there incorrectly publishes
        // JSX as React.JSX-local state and a late preparatory pass can miss the deferred merge.
        TypeEnvironment globalEnvironment = _environment;
        if (_currentModule is not null)
            _globalAugmentationScopes.AddOrUpdate(_currentModule, _environment);
        // CheckModules keeps compiler built-ins in the root environment and creates one
        // shared child for script/global declarations. Publish into that shared child, not
        // the root: user modules are enclosed by the script scope and therefore see it.
        // Standalone checking has no extra root child, so it naturally stays where it is.
        while (globalEnvironment.Enclosing?.Enclosing is not null)
            globalEnvironment = globalEnvironment.Enclosing;
        // A contextual augmentation nested in `namespace React` may refer back to that namespace
        // (`interface Element extends React.ReactElement<...>`). Seed the shared global scope with
        // the partial namespace while its body is being built so those qualified bases resolve.
        if (_environment.GetNamespace("React") is { } contextualReact &&
            globalEnvironment.GetNamespace("React") is null)
        {
            globalEnvironment.DefineNamespace("React", contextualReact);
        }

        bool previousRecovery = _recoveryMode;
        if (_currentModule is { IsDeclarationFile: true } ||
            _currentModule?.Path.StartsWith("ambient:", StringComparison.Ordinal) == true)
        {
            _recoveryMode = true;
        }
        try
        {
            using (new EnvironmentScope(this, globalEnvironment))
            {
                PreRegisterAmbientInitializerRoots(declareGlobal.Members);
                foreach (var member in declareGlobal.Members)
                {
                    ThrowIfCancellationRequested();
                    if (_recoveryMode)
                    {
                        if (_diagnostics.HitErrorLimit) break;
                        int? savedLine = _currentStatementLine;
                        _currentStatementLine = TryGetStmtLine(member) ?? savedLine;
                        try { CheckAndMergeGlobalMember(member); }
                        catch (TypeMismatchException ex) { RecordTypeError(ex); }
                        catch (TypeCheckException ex) { RecordTypeError(ex); }
                        finally { _currentStatementLine = savedLine; }
                    }
                    else
                    {
                        CheckAndMergeGlobalMember(member);
                    }
                }
            }
        }
        finally
        {
            _recoveryMode = previousRecovery;
        }
    }

    /// <summary>
    /// Type-checks a member inside a declare module or declare global block.
    /// These are type-only declarations.
    /// </summary>
    private void CheckDeclareBlockMember(Stmt member)
    {
        switch (member)
        {
            case Stmt.Export export when export.Declaration != null:
                CheckDeclareBlockMember(export.Declaration);
                break;

            case Stmt.Interface interfaceStmt:
                CheckInterfaceDeclaration(interfaceStmt);
                break;

            case Stmt.Function funcStmt:
                // Ambient functions have no body - just register the signature
                CheckFunctionDeclaration(funcStmt);
                break;

            case Stmt.Var varStmt:
                DefineAmbientVariable(varStmt);
                break;

            case Stmt.Sequence sequence:
                foreach (Stmt declaration in sequence.Statements)
                    CheckDeclareBlockMember(declaration);
                break;

            case Stmt.Class classStmt:
                CheckClassDeclaration(classStmt);
                break;

            case Stmt.Enum enumStmt:
                CheckEnumDeclaration(enumStmt);
                break;

            case Stmt.TypeAlias typeAlias:
                if (typeAlias.TypeParameters != null && typeAlias.TypeParameters.Count > 0)
                {
                    _environment.DefineGenericTypeAlias(typeAlias);
                }
                else
                {
                    _environment.DefineTypeAlias(typeAlias.Name.Lexeme, typeAlias.TypeDefinition, typeAlias.TypeDefinitionNode);
                }
                break;

            case Stmt.Namespace ns:
                CheckNamespace(ns);
                break;

            default:
                // Other statements are not valid in declare blocks
                break;
        }
    }

    /// <summary>
    /// Type-checks and merges a member from declare global into the global environment.
    /// Supports interface merging for built-in types like Array, String, etc.
    /// </summary>
    private void CheckAndMergeGlobalMember(Stmt member)
    {
        switch (member)
        {
            case Stmt.Export export when export.Declaration != null:
                CheckAndMergeGlobalMember(export.Declaration);
                break;

            case Stmt.Interface interfaceStmt:
                // Check if this interface merges with an existing global type
                MergeGlobalInterface(interfaceStmt);
                break;

            case Stmt.Function funcStmt:
                CheckFunctionDeclaration(funcStmt);
                break;

            case Stmt.Var varStmt:
                DefineAmbientVariable(varStmt);
                break;

            default:
                CheckDeclareBlockMember(member);
                break;
        }
    }

    /// <summary>
    /// Merges an interface declaration from declare global into the global scope.
    /// If the interface already exists (e.g., Array, String), merges the members.
    /// </summary>
    private void MergeGlobalInterface(Stmt.Interface interfaceStmt)
    {
        string name = interfaceStmt.Name.Lexeme;

        // Check if there's an existing type with this name
        TypeInfo? existingType = _environment.GetTypeBinding(name);
        if (existingType != null)
        {
            if (existingType is TypeInfo.Interface existingInterface)
            {
                // Merge the new members into the existing interface
                var mergedMembers = new Dictionary<string, TypeInfo>(existingInterface.Members);
                var mergedOptional = new HashSet<string>(existingInterface.OptionalMembers);
                var mergedReadonly = existingInterface.ReadonlyMembers?.ToHashSet(StringComparer.Ordinal)
                    ?? new HashSet<string>(StringComparer.Ordinal);

                foreach (var member in interfaceStmt.Members)
                {
                    TypeInfo memberType;
                    try { memberType = ResolveAnnotation(member.Type, member.TypeAnnotationNode, member)!; }
                    catch (TypeCheckException) when (_currentModule?.IsDefaultLibrary == true)
                    {
                        // Recover per member, as for top-level library declarations.
                        // One unsupported overload must not discard the entire
                        // augmentation (including earlier and later signatures).
                        continue;
                    }
                    if (name == "SymbolConstructor" && member.IsReadonly && memberType is TypeInfo.Symbol)
                    {
                        memberType = new TypeInfo.UniqueSymbol(
                            "Symbol." + member.Name.Lexeme,
                            $"typeof Symbol.{member.Name.Lexeme}");
                    }
                    mergedMembers[member.Name.Lexeme] = memberType;
                    if (member.IsOptional)
                    {
                        mergedOptional.Add(member.Name.Lexeme);
                    }
                    if (member.IsReadonly)
                        mergedReadonly.Add(member.Name.Lexeme);
                }

                // Create the merged interface
                var mergedInterface = existingInterface with
                {
                    Members = mergedMembers.ToFrozenDictionary(),
                    OptionalMembers = mergedOptional.ToFrozenSet(),
                    ReadonlyMembers = mergedReadonly.ToFrozenSet()
                };

                // Values typed before the augmentation (for example Iterator
                // before esnext.iterator) must follow the completed interface.
                DefineInterfaceBinding(name, mergedInterface);
            }
            else
            {
                // Can't merge interface with non-interface type
                throw new TypeCheckException(
                    $"Cannot augment '{name}': existing type is not an interface",
                    interfaceStmt.Name.Line, tsCode: "TS2434");
            }
        }
        else
        {
            // No existing type - just define the new interface
            CheckInterfaceDeclaration(interfaceStmt);
        }
    }

    /// <summary>
    /// Type-checks a CommonJS-style require import: import x = require('path')
    /// </summary>
    private void CheckImportRequire(Stmt.ImportRequire importReq)
    {
        // Check if it's a built-in module (fs, path, os, etc.)
        string? builtInModuleName = BuiltInModuleRegistry.GetModuleName(importReq.ModulePath);
        if (builtInModuleName != null)
        {
            // Built-in module - define as any type (or we could define specific types)
            _environment.Define(importReq.AliasName.Lexeme, TypeInfo.Any.Shared);
            return;
        }

        // Not in module context - allow but define as any
        if (_currentModule == null || _moduleResolver == null)
        {
            _environment.Define(importReq.AliasName.Lexeme, TypeInfo.Any.Shared);
            return;
        }

        // Resolve the module path
        string resolvedPath = _moduleResolver.ResolveModulePath(importReq.ModulePath, _currentModule.Path);

        // Try to find the imported module via the resolver cache
        var importedModule = _moduleResolver.GetCachedModule(resolvedPath);
        if (importedModule == null)
        {
            // Module not found - allow but define as any (might be external)
            _environment.Define(importReq.AliasName.Lexeme, TypeInfo.Any.Shared);
            return;
        }

        TypeInfo importedType;
        TypeInfo? exportAssignment = ResolveDeferredModuleExportAssignment(importedModule, _environment);
        if (exportAssignment != null)
        {
            // Module uses export = value - import the assignment value directly
            importedType = exportAssignment;
        }
        else if (importedModule.IsCommonJs)
        {
            // Runtime module.exports can replace the entire CJS value. Match
            // the dynamic default/named CJS import profile, keeping typed
            // export= assignments in the precise branch above.
            importedType = TypeInfo.Any.Shared;
        }
        else
        {
            // ES6-style module - create a namespace type with all exports
            var exports = importedModule.ExportedTypes.ToFrozenDictionary();
            importedType = new TypeInfo.Record(exports);
        }

        if (importedType is TypeInfo.Namespace importedNamespace)
        {
            _environment.DefineNamespace(
                importReq.AliasName.Lexeme,
                importedNamespace with { Name = importReq.AliasName.Lexeme });
        }
        else
            _environment.Define(importReq.AliasName.Lexeme, importedType);

        // If this is a re-export (export import x = require('...')), register the export
        if (importReq.IsExported && _currentModule != null)
        {
            _currentModule.ExportedTypes[importReq.AliasName.Lexeme] = importedType;
        }
    }
}
