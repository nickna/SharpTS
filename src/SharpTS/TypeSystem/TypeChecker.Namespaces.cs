using System.Collections.Frozen;
using SharpTS.Parsing;
using SharpTS.TypeSystem.Exceptions;

namespace SharpTS.TypeSystem;

/// <summary>
/// Namespace type checking - CheckNamespace and related handlers.
/// </summary>
public partial class TypeChecker
{
    private TypeInfo.Namespace? _currentMergedNamespace;
    private string? _namespaceDiagnosticPath;

    /// <summary>
    /// Type-checks a namespace declaration, handling declaration merging.
    /// Uses two-pass checking: first collect types, then full check for values.
    /// </summary>
    private void CheckNamespace(Stmt.Namespace ns)
    {
        string name = ns.Name.Lexeme;
        // UMD declaration namespaces use `global { ... }` (without `declare`) to publish
        // global augmentations from inside the exported namespace. Treat that contextual
        // container as an augmentation block, not as a nested namespace named `global`.
        // React 16 declares the global JSX namespace this way.
        if (name == "global" && _namespaceDepth > 0 && _currentModule is not null)
        {
            CheckDeclareGlobalStatement(new Stmt.DeclareGlobal(ns.Name, ns.Members));
            return;
        }
        RegisterValueDeclaration(ns.Name, mergeWithLocal: true);

        // Get or create namespace - use mutable dictionaries for construction
        TypeInfo.Namespace? existingNs = _environment.GetNamespace(name);
        Dictionary<string, TypeInfo?>? typeOnlyExports = existingNs?.TypeOnlyExports is { } previousExports
            ? new(previousExports) : null;
        Dictionary<string, string>? typeOnlyLocals = null;
        Dictionary<string, TypeInfo> types;
        Dictionary<string, TypeInfo> values;
        Dictionary<string, BindingSymbol> typeBindings;
        Dictionary<string, BindingSymbol> valueBindings;

        if (existingNs != null)
        {
            // Declaration merging - start with existing members
            types = new Dictionary<string, TypeInfo>(existingNs.Types);
            values = new Dictionary<string, TypeInfo>(existingNs.Values);
            typeBindings = existingNs.TypeBindings is null
                ? []
                : new Dictionary<string, BindingSymbol>(
                    existingNs.TypeBindings);
            valueBindings = existingNs.ValueBindings is null
                ? []
                : new Dictionary<string, BindingSymbol>(
                    existingNs.ValueBindings);
        }
        else
        {
            // New namespace
            types = new Dictionary<string, TypeInfo>();
            values = new Dictionary<string, TypeInfo>();
            typeBindings = [];
            valueBindings = [];
        }

        // Create new scope for namespace body
        var namespaceEnv = new TypeEnvironment(_environment);
        RegisterEditorScope(ns, namespaceEnv, EditorScopeKind.Block, EditorSyntaxRole.Whole);
        foreach (var (memberName, binding) in typeBindings)
            namespaceEnv.DefineTypeBinding(memberName, binding);
        foreach (var (memberName, binding) in valueBindings)
            namespaceEnv.DefineValueBinding(memberName, binding);

        var exportLists = ns.Members.OfType<Stmt.Export>()
            .Where(e => e is { NamedExports: not null, FromModulePath: null }).ToArray();

        // For merged namespaces, propagate existing nested namespaces into the new scope
        // This allows GetNamespace() to find previously-defined nested namespaces
        if (existingNs != null)
        {
            // A preliminary module pass may already have combined this block's
            // private type with an earlier block's value. Keep them separate here.
            var privateTypes = exportLists.Length == 0 ? null : ns.Members
                .Where(m => m is Stmt.Interface or Stmt.TypeAlias)
                .Select(DeclaredTypeName).ToHashSet();
            foreach (var (memberName, memberType) in existingNs.Values)
            {
                if (existingNs.Types.ContainsKey(memberName) && privateTypes?.Contains(memberName) != true)
                    namespaceEnv.Define(memberName, memberType);
            }
            foreach (var (nestedName, nestedType) in existingNs.Types)
            {
                // Seed every existing type, not only nested namespaces. Interface
                // declaration merging inside a reopened namespace (notably global
                // JSX.IntrinsicElements from React plus a user augmentation) needs the
                // prior interface in the local environment so DefineOrMergeInterface can
                // combine its members instead of replacing it.
                namespaceEnv.DefineType(nestedName, nestedType);
                if (nestedType is TypeInfo.Namespace nestedNs && !existingNs.IsTypeOnlyExport(nestedName))
                {
                    namespaceEnv.DefineNamespace(nestedName, nestedNs);
                }
            }
        }

        TypeInfo.Namespace? previousMergedNamespace = _currentMergedNamespace;
        string? previousDiagnosticPath = _namespaceDiagnosticPath;
        _currentMergedNamespace = existingNs;
        _namespaceDiagnosticPath = previousDiagnosticPath is null ? name : $"{previousDiagnosticPath}.{name}";
        _namespaceDepth++;
        try
        {
            using var namespaceScope = new EnvironmentScope(this, namespaceEnv);
            // Pre-register type declarations in the NAMESPACE scope (mirrors the top-level
            // pass): forward and self references (`interface S2 { foo: S2 }`) need the name
            // bound before members resolve, and it must bind to THIS namespace's declaration,
            // not a same-named one from an enclosing or earlier sibling scope.
            PreRegisterTypeDeclarations(ns.Members);

            // Earlier member bodies may name later namespace-local class constructors.
            // Keep their type shells and value-order checks in this declaration's scope.
            HoistClassDeclarations(ns.Members);

            // Hoist function declarations into the namespace scope before the first pass, mirroring
            // the top-level pass. The first pass fully checks any NESTED namespace (its bodies
            // resolve here), so a nested member's bare reference to an enclosing-namespace function
            // (`outerHelp()` from `O.I.f`) must already be bound — and functions are otherwise only
            // registered in the second pass, after nested namespaces are checked (#665).
            HoistFunctionDeclarations(ns.Members);

            // Hoist var declarations (as `any`) before anything resolves, mirroring the top-level
            // pass: a member's own annotation/initializer may reference itself or a later var
            // (`var a: { foo: typeof a }`, `var a2 = { foo: a2 }`).
            HoistVarDeclarations(ns.Members);

            // Likewise pre-register let/const members as `any` so a member function declared before a
            // later block-scoped binding can forward-reference it (#533).
            HoistLexicalDeclarations(ns.Members);

            // An export list can rename a type of this namespace or of a scope around it. The new name
            // is a member as soon as its type is known, so later members can use it.
            foreach (var export in exportLists)
            foreach (var specifier in export.NamedExports!)
            {
                if (!ExportsOnlyType(namespaceEnv, export, specifier)) continue;
                string local = specifier.LocalName.Lexeme;
                (typeOnlyLocals ??= [])[specifier.ExportedName?.Lexeme ?? local] = local;
            }
            if (typeOnlyLocals is not null)
                foreach (var member in ns.Members)
                    HoistExportedAmbientConstant(member);

            var exportedNames = exportLists.SelectMany(e => e.NamedExports!).ToLookup(s => s.LocalName.Lexeme);
            void ExportTypes(string local)
            {
                foreach (var specifier in exportedNames[local])
                    ExportNamespaceType(namespaceEnv, local, specifier.ExportedName?.Lexeme ?? local, types, typeBindings);
            }
            // An import alias of this namespace has no type symbol before it is checked.
            var importAliases = ns.Members.OfType<Stmt.ImportAlias>().Select(alias => alias.AliasName.Lexeme).ToHashSet();
            foreach (var specifiers in exportedNames)
                if (types.ContainsKey(specifiers.Key) ||
                    namespaceEnv.GetLocalTypeSymbol(specifiers.Key) is null && !importAliases.Contains(specifiers.Key))
                    ExportTypes(specifiers.Key);
            if (exportedNames.Count > 0)
                _environment.DefineNamespace(name, Snapshot());

            // First pass: collect all type declarations (classes, interfaces, enums, nested namespaces)
            foreach (var member in ns.Members)
            {
                if (_recoveryMode)
                {
                    try { CollectNamespaceMemberType(member, types, values); }
                    catch (TypeMismatchException ex) { RecordTypeError(ex); }
                    catch (TypeCheckException ex) { RecordTypeError(ex); }
                }
                else
                {
                    CollectNamespaceMemberType(member, types, values);
                }
                if (DeclaredTypeName(member) is { } declaredType)
                    ExportTypes(declaredType);
                CaptureNamespaceBindings(
                    namespaceEnv,
                    types,
                    values,
                    typeBindings,
                    valueBindings);
                // Self-bind THIS namespace's own name into its own body scope from the members
                // collected so far, so a later nested-namespace member body checked in this same
                // pass can reference the enclosing namespace by its own dotted name (`O.A.g()`
                // from inside O.B.f). Source order: `A` precedes `B` in the repro, so `A` is
                // already in `types` when B's body is checked. DefineNamespace merges on repeat,
                // so re-calling each iteration is safe. This binding lives only inside the
                // namespace scope and is discarded at scope exit; the outer binding still happens
                // after the body (below). Only first-pass `types` members (nested namespaces,
                // classes, interfaces, enums, type aliases) resolve via the own dotted name —
                // functions/vars enter `values` only in the second pass, so `O.outerFunc()` by the
                // enclosing namespace's own name is not covered (the bare form works via #665). (#745)
                _environment.DefineNamespace(name, Snapshot());
            }

            // Second pass: fully type-check all members. In recovery mode, check each member
            // independently so one type error doesn't abort the rest of the namespace.
            foreach (var member in typeOnlyLocals is null ? ns.Members : MembersInQueryOrder())
            {
                if (_recoveryMode)
                {
                    if (_diagnostics.HitErrorLimit) break;
                    int? saved = _currentStatementLine;
                    _currentStatementLine = TryGetStmtLine(member) ?? saved;
                    try { CheckNamespaceMember(member, values, exportLists.Length > 0); }
                    catch (TypeMismatchException ex) { RecordTypeError(ex); }
                    catch (TypeCheckException ex) { RecordTypeError(ex); }
                    finally { _currentStatementLine = saved; }
                }
                else
                {
                    CheckNamespaceMember(member, values, exportLists.Length > 0);
                }
                // A later member can query an earlier constant through its exported name.
                if (typeOnlyLocals is not null && SuppliesTypeOnlyExport(member))
                    _environment.DefineNamespace(name, Snapshot());
                CaptureNamespaceBindings(
                    namespaceEnv,
                    types,
                    values,
                    typeBindings,
                    valueBindings);
            }

            // A namespace export list can rename a local and precede its declaration.
            foreach (var export in exportLists)
            foreach (var specifier in export.NamedExports!)
            {
                string local = specifier.LocalName.Lexeme;
                string exported = specifier.ExportedName?.Lexeme ?? local;
                ExportNamespaceType(namespaceEnv, local, exported, types, typeBindings);
                if (ExportsOnlyType(namespaceEnv, export, specifier) || namespaceEnv.Get(local) is not { } value)
                    continue;
                values[exported] = value;
                if (namespaceEnv.GetLocalValueBinding(local) is { } binding)
                    valueBindings[exported] = binding;
            }
        }
        finally
        {
            _namespaceDepth--;
            _currentMergedNamespace = previousMergedNamespace;
            _namespaceDiagnosticPath = previousDiagnosticPath;
        }

        _environment.DefineNamespace(name, Snapshot());

        // An annotation can depend on a source whose type needs the normal value pass.
        // Postpone only ambient queries that would otherwise capture a placeholder.
        IEnumerable<Stmt> MembersInQueryOrder()
        {
            List<Stmt>? deferred = null;
            foreach (var member in ns.Members)
            {
                var declaration = member is Stmt.Export { Declaration: { } inner } ? inner : member;
                if (declaration is Stmt.Var { IsDeclare: true, TypeAnnotationNode: TypeQueryNode query } &&
                    ParseTypeOfPath(query.EntityPath) is [var root, var alias, ..] && root.Name == name &&
                    typeOnlyLocals!.TryGetValue(alias.Name, out var local) &&
                    namespaceEnv.Get(local) is TypeInfo.Any)
                    (deferred ??= []).Add(member);
                else
                    yield return member;
            }
            if (deferred is not null)
                foreach (var member in deferred) yield return member;
        }

        // A member can query an alias before its source is checked. Replace the hoisted
        // any for constant types already known from the declaration, without evaluating
        // an initializer or changing the order in which members are checked.
        void HoistExportedAmbientConstant(Stmt member)
        {
            if (member is Stmt.Export { Declaration: { } declaration }) member = declaration;
            if (member is Stmt.Sequence sequence)
            {
                foreach (var part in sequence.Statements) HoistExportedAmbientConstant(part);
                return;
            }
            if (member is not Stmt.Var { IsAmbientConst: true } variable ||
                !typeOnlyLocals!.ContainsValue(variable.Name.Lexeme)) return;

            // Use the normal annotation resolver for queries nested in an interface
            // or object type, which cannot wait for the second value pass.
            if (variable.TypeAnnotation is not null)
            {
                _suppressDiagnostics++;
                try
                {
                    if (ResolveAnnotation(variable.TypeAnnotation, variable.TypeAnnotationNode) is { } annotated)
                        namespaceEnv.Define(variable.Name.Lexeme, annotated);
                }
                catch (TypeCheckException) { /* The declaration pass reports unresolved annotations. */ }
                finally { _suppressDiagnostics--; }
                return;
            }
            TypeInfo? known = variable switch
            {
                { AmbientInitializer: Expr.Literal { Value: not null } literal } when InfersAmbientConstant(variable)
                    => GetLiteralType(literal.Value),
                { AmbientInitializer: { } reference } when InfersAmbientConstant(variable) &&
                    EntityName(reference) is [var owner, var key] &&
                    namespaceEnv.Get(owner.Lexeme) is TypeInfo.Enum @enum => GetEnumMemberType(@enum, key.Lexeme),
                _ => null
            };
            if (known is not null) namespaceEnv.Define(variable.Name.Lexeme, known);
        }

        bool SuppliesTypeOnlyExport(Stmt member) => member switch
        {
            Stmt.Export { Declaration: { } declaration } => SuppliesTypeOnlyExport(declaration),
            Stmt.Sequence sequence => sequence.Statements.Any(SuppliesTypeOnlyExport),
            Stmt.Var or Stmt.Const or Stmt.Function => typeOnlyLocals!.ContainsValue(GetDeclarationName(member)),
            _ => false
        };

        TypeInfo.Namespace Snapshot()
        {
            // Hoisted values can start as any. Read their checked types when publishing
            // the namespace, without adding the erased names to its runtime values.
            if (typeOnlyLocals is not null)
                foreach (var (exported, local) in typeOnlyLocals)
                    (typeOnlyExports ??= [])[exported] = TypeOnlyExportValue(namespaceEnv, local, existingNs);

            return new TypeInfo.Namespace(
                name,
                types.ToFrozenDictionary(),
                values.ToFrozenDictionary(),
                typeBindings.Count == 0 ? null : typeBindings.ToFrozenDictionary(),
                valueBindings.Count == 0 ? null : valueBindings.ToFrozenDictionary())
            {
                TypeOnlyExports = typeOnlyExports?.ToFrozenDictionary()
            };
        }
    }

    private static string? DeclaredTypeName(Stmt member) => member switch
    {
        Stmt.Export { Declaration: { } declaration } => DeclaredTypeName(declaration),
        Stmt.Namespace nested => nested.Name.Lexeme,
        Stmt.Class @class => @class.Name.Lexeme,
        Stmt.Interface @interface => @interface.Name.Lexeme,
        Stmt.Enum @enum => @enum.Name.Lexeme,
        Stmt.TypeAlias alias => alias.Name.Lexeme,
        Stmt.ImportAlias alias => alias.AliasName.Lexeme,
        _ => null
    };

    /// <summary>A name that was imported with `import type` is exported as a type, also by a plain list.</summary>
    private static bool ExportsOnlyType(TypeEnvironment scope, Stmt.Export export, Stmt.ExportSpecifier specifier) =>
        export.IsTypeOnly || specifier.IsTypeOnly || scope.IsTypeOnlyImport(specifier.LocalName.Lexeme);

    // Resolve both facets in the first scope that declares the name. A pure type
    // there must not acquire a value from an unrelated enclosing declaration.
    private TypeInfo? TypeOnlyExportValue(TypeEnvironment namespaceEnv, string local, TypeInfo.Namespace? previous)
    {
        bool checkedModule = false;
        for (TypeEnvironment? scope = namespaceEnv; scope is not null; scope = scope.Enclosing)
        {
            // A declare global block can name declarations in its original module.
            if (!checkedModule && ReferenceEquals(scope, _globalDeclarationEnvironment) &&
                _currentModule is not null && _globalAugmentationScopes.TryGetValue(_currentModule, out var module))
            {
                checkedModule = true;
                scope = module;
            }
            if (scope.IsLocalTypeOnlyImport(local)) return scope.GetLocalTypeBinding(local);
            if (scope.IsDefinedLocally(local)) return scope.Get(local);
            if (scope.GetLocalTypeSymbol(local) is not null || scope.IsTypeDefinedLocally(local))
                return null;
            // Earlier blocks can export a value without declaring a same-named type.
            // Such values are not seeded in the body scope but precede enclosing names.
            if (ReferenceEquals(scope, namespaceEnv) && previous?.Values.TryGetValue(local, out var prior) == true)
                return prior;
        }
        return null;
    }

    /// <summary>Adds the type facet, if any, that a namespace's export list gives to a name.</summary>
    private void ExportNamespaceType(
        TypeEnvironment namespaceEnv,
        string local,
        string exported,
        Dictionary<string, TypeInfo> types,
        Dictionary<string, BindingSymbol> typeBindings)
    {
        TypeEnvironment scope = ExportedTypeScope(namespaceEnv, local);
        // A type declared in this namespace is already a member under its own name.
        if (ReferenceEquals(scope, namespaceEnv) && exported == local || scope.GetTypeSymbol(local) is not { } symbol)
            return;

        using var exportScope = new EnvironmentScope(this, scope);
        // A local type alias can share its name with a namespace. Let ResolveTypeName
        // expand that alias, but keep an enclosing alias from hiding a local declaration.
        if (scope.GetLocalTypeBinding(local) is { } declared && !scope.HasLocalTypeAlias(local))
            types[exported] = ResolveDeclaredType(declared);
        else if (scope.GetTypeBinding(local) is null && scope.GetNamespace(local) is { } nested)
            types[exported] = nested;
        else
            types[exported] = ResolveTypeName(local);
        typeBindings[exported] = symbol;
    }

    /// <summary>The scope in which a namespace's export list looks up the type of a name.</summary>
    private TypeEnvironment ExportedTypeScope(TypeEnvironment namespaceEnv, string local)
    {
        TypeEnvironment? scope = namespaceEnv;
        while (scope is not null && !ReferenceEquals(scope, _globalDeclarationEnvironment) &&
               scope.GetLocalTypeSymbol(local) is null)
            scope = scope.Enclosing;
        // A `declare global` body is checked in the global scope, yet its export lists can name
        // the types of the module around it.
        if ((scope is null || ReferenceEquals(scope, _globalDeclarationEnvironment)) &&
            _currentModule is not null && _globalAugmentationScopes.TryGetValue(_currentModule, out var moduleScope))
            return moduleScope;
        return scope ?? namespaceEnv;
    }

    private static void CaptureNamespaceBindings(
        TypeEnvironment environment,
        IReadOnlyDictionary<string, TypeInfo> types,
        IReadOnlyDictionary<string, TypeInfo> values,
        Dictionary<string, BindingSymbol> typeBindings,
        Dictionary<string, BindingSymbol> valueBindings)
    {
        foreach (string memberName in types.Keys)
        {
            if (environment.GetLocalTypeSymbol(memberName) is { } typeBinding)
                typeBindings[memberName] = typeBinding;
            if (environment.GetLocalValueBinding(memberName) is { } valueBinding)
                valueBindings[memberName] = valueBinding;
        }

        foreach (string memberName in values.Keys)
        {
            if (environment.GetLocalValueBinding(memberName) is { } valueBinding)
                valueBindings[memberName] = valueBinding;
            if (environment.GetLocalTypeSymbol(memberName) is { } typeBinding)
                typeBindings[memberName] = typeBinding;
        }
    }

    /// <summary>
    /// Collects type information from a namespace member (first pass).
    /// Registers classes, interfaces, enums, and nested namespaces.
    /// </summary>
    private void CollectNamespaceMemberType(
        Stmt member,
        Dictionary<string, TypeInfo> types,
        Dictionary<string, TypeInfo> values)
    {
        // Unwrap export statements
        bool isExported = false;
        if (member is Stmt.Export export && export.Declaration != null)
        {
            isExported = true;
            member = export.Declaration;
        }

        switch (member)
        {
            case Stmt.Namespace nested:
                // Recursively handle nested namespace
                CheckNamespace(nested);
                var nestedNsType = _environment.GetNamespace(nested.Name.Lexeme);
                if (nestedNsType != null)
                {
                    types[nested.Name.Lexeme] = nestedNsType;
                    if (isExported)
                        values[nested.Name.Lexeme] = nestedNsType;
                }
                break;

            case Stmt.Class classStmt:
                // Register class type (full check in second pass)
                CheckClassSignature(classStmt, types);
                if (isExported && _environment.Get(classStmt.Name.Lexeme) is { } classValue)
                    values[classStmt.Name.Lexeme] = classValue;
                break;

            case Stmt.Interface interfaceStmt:
                CheckStmt(interfaceStmt);
                var ifaceType = _environment.GetTypeBinding(interfaceStmt.Name.Lexeme);
                if (ifaceType != null)
                {
                    types[interfaceStmt.Name.Lexeme] = ifaceType;
                    if (ifaceType is TypeInfo.Interface or TypeInfo.GenericInterface)
                        QualifiedInterfaceNames.Retain(ifaceType, $"{_namespaceDiagnosticPath}.{interfaceStmt.Name.Lexeme}");
                }
                break;

            case Stmt.Enum enumStmt:
                CheckStmt(enumStmt);
                var enumType = _environment.GetTypeBinding(enumStmt.Name.Lexeme);
                if (enumType != null)
                {
                    types[enumStmt.Name.Lexeme] = enumType;
                    if (isExported)
                        values[enumStmt.Name.Lexeme] = enumType;
                }
                break;

            case Stmt.TypeAlias typeAlias:
                CheckStmt(typeAlias);
                // Resolve through the shared name resolver: node-first alias expansion with the
                // standard cache/recursion guards, instead of re-parsing the definition string.
                var aliasType = ResolveTypeName(typeAlias.Name.Lexeme);
                types[typeAlias.Name.Lexeme] = aliasType;
                break;

            case Stmt.ImportAlias importAlias:
                // Check the import alias in first pass
                CheckImportAlias(importAlias);
                // Add to types if it resolves to a type (class, interface, etc.)
                var importAliasInfo = _environment.GetImportAlias(importAlias.AliasName.Lexeme);
                if (importAliasInfo != null)
                {
                    types[importAlias.AliasName.Lexeme] =
                        _environment.GetTypeBinding(importAlias.AliasName.Lexeme) ?? importAliasInfo.Value.Type;
                    if (importAlias.IsExported && importAliasInfo.Value.IsValue)
                        values[importAlias.AliasName.Lexeme] = importAliasInfo.Value.Type;
                }
                break;
        }
    }

    /// <summary>
    /// Helper to check class signature and register in namespace without full body check.
    /// </summary>
    private void CheckClassSignature(Stmt.Class classStmt, Dictionary<string, TypeInfo> types)
    {
        // Full class check (will define the class type)
        CheckStmt(classStmt);
        var classType = _environment.GetTypeBinding(classStmt.Name.Lexeme);
        if (classType != null)
        {
            types[classStmt.Name.Lexeme] = classType;
        }
    }

    /// <summary>
    /// Type-checks a namespace member (second pass).
    /// Handles functions and variables that may reference types from first pass.
    /// </summary>
    private void CheckNamespaceMember(Stmt member, Dictionary<string, TypeInfo> values, bool hasExportList)
    {
        // Unwrap export statements
        bool isExported = false;
        if (member is Stmt.Export export && export.Declaration != null)
        {
            isExported = true;
            member = export.Declaration;
        }

        // Track the member's line so diagnostics raised while checking it (which often don't carry
        // their own line) are reported against the member, not the enclosing namespace.
        _currentStatementLine = TryGetStmtLine(member);

        switch (member)
        {
            case Stmt.Function funcStmt:
                CheckStmt(funcStmt);
                var funcType = _environment.Get(funcStmt.Name.Lexeme);
                if (funcType != null && (isExported || !hasExportList))
                    values[funcStmt.Name.Lexeme] = funcType;
                break;

            // `const first = 1, second = 2;` in an ambient namespace.
            case Stmt.Sequence sequence when IsAmbientVariableList(sequence):
                foreach (var part in sequence.Statements)
                    CheckNamespaceMember(part, values, hasExportList && !isExported);
                break;

            case Stmt.Var varStmt:
                CheckStmt(varStmt);
                var varType = _environment.Get(varStmt.Name.Lexeme);
                // In an ambient namespace an export list, even `export {}`,
                // disables implicit exports. Keep private locals in scope.
                if (varType != null && (isExported || !hasExportList))
                {
                    values[varStmt.Name.Lexeme] = varType;
                }
                break;

            // A namespace-scoped `const` (since #467) registers its binding in the namespace's
            // values exactly like `Stmt.Var`, but carries the narrowed literal type from const
            // checking (e.g. `export const x = 5` ⇒ `N.x` has type `5`, matching tsc). Without
            // this arm the const fell to `default` and was type-checked but never registered,
            // so `N.x` was not a visible member.
            case Stmt.Const constStmt:
                CheckStmt(constStmt);
                var constType = _environment.Get(constStmt.Name.Lexeme);
                if (constType != null && (isExported || !hasExportList))
                {
                    values[constStmt.Name.Lexeme] = constType;
                }
                break;

            case Stmt.Export { NamedExports: { } specifiers, FromModulePath: null } exportList:
                // CheckNamespace adds the exported names; here only an unknown one is an error.
                foreach (var specifier in specifiers)
                {
                    string local = specifier.LocalName.Lexeme;
                    if (ExportsOnlyType(_environment, exportList, specifier))
                    {
                        if (TypeOnlyExportValue(_environment, local, _currentMergedNamespace) is not null ||
                            ExportedTypeScope(_environment, local).GetTypeSymbol(local) is not null)
                            continue;
                    }
                    else if (_environment.Get(local) is null &&
                             ExportedTypeScope(_environment, local).GetTypeSymbol(local) is not null)
                        continue;
                    LookupVariable(specifier.LocalName);
                }
                break;

            case Stmt.Class:
            case Stmt.Namespace:
            case Stmt.Interface:
            case Stmt.Enum:
            case Stmt.TypeAlias:
            case Stmt.ImportAlias:
                // Already handled in first pass
                break;

            default:
                // Any other statement — `const`, expression statements (e.g. `s = t;`),
                // control flow — is type-checked normally so errors inside a namespace body
                // are reported just like at the top level.
                CheckStmt(member);
                break;
        }
    }

    /// <summary>
    /// Type-checks an import alias declaration: import X = A.B.C.member
    /// Resolves the namespace path and registers the alias.
    /// </summary>
    private void CheckImportAlias(Stmt.ImportAlias importAlias)
    {
        var path = importAlias.QualifiedPath;
        string aliasName = importAlias.AliasName.Lexeme;

        // Resolve the namespace path
        // First token should be a namespace
        TypeInfo.Namespace? currentNs = _environment.GetNamespace(path[0].Lexeme)
            ?? _environment.GetImportAlias(path[0].Lexeme)?.Type as TypeInfo.Namespace;
        if (currentNs == null)
        {
            throw new TypeCheckException(
                $"Type Error at line {path[0].Line}: Namespace '{path[0].Lexeme}' is not defined.", tsCode: "TS2503");
        }
        if (_environment.GetValueBinding(path[0].Lexeme) is { } rootValue)
            Bindings.Bind(path[0], CurrentSourceDocument, rootValue);
        if (_environment.GetTypeSymbol(path[0].Lexeme) is { } rootType)
            Bindings.Bind(path[0], CurrentSourceDocument, rootType);

        // Walk the path until the last element
        for (int i = 1; i < path.Count - 1; i++)
        {
            BindImportAliasMember(currentNs, path[i]);
            var memberType = currentNs.GetMember(path[i].Lexeme);
            if (memberType is TypeInfo.Namespace nestedNs)
            {
                currentNs = nestedNs;
            }
            else if (memberType == null)
            {
                throw new TypeCheckException(
                    $"Type Error at line {path[i].Line}: '{path[i].Lexeme}' does not exist in namespace '{currentNs.Name}'.", tsCode: "TS2694");
            }
            else
            {
                throw new TypeCheckException(
                    $"Type Error at line {path[i].Line}: '{path[i].Lexeme}' is not a namespace.", tsCode: "TS2503");
            }
        }

        // A one-segment import aliases the namespace itself (`import React = __React`).
        // Longer paths alias the final member inside the walked namespace.
        Token finalMember = path[^1];
        TypeInfo? resolvedType;
        if (path.Count == 1)
        {
            resolvedType = currentNs;
        }
        else
        {
            BindImportAliasMember(currentNs, finalMember);
            resolvedType = currentNs.Values.GetValueOrDefault(finalMember.Lexeme)
                ?? currentNs.Types.GetValueOrDefault(finalMember.Lexeme);
        }

        if (resolvedType == null)
        {
            throw new TypeCheckException(
                $"Type Error at line {finalMember.Line}: Member '{finalMember.Lexeme}' does not exist in namespace '{currentNs.Name}'.", tsCode: "TS2694");
        }

        // Determine if this is a value alias (has runtime representation)
        bool isValue = resolvedType switch
        {
            TypeInfo.Function => true,
            TypeInfo.Class => true,
            TypeInfo.GenericClass => true,
            TypeInfo.Enum => true,
            TypeInfo.Namespace => true,  // Nested namespace is a value
            // An exported variable can itself have an interface type, even when a
            // different interface shares its name. Only the value table distinguishes them.
            _ => currentNs.Values.ContainsKey(finalMember.Lexeme)
        };

        // Register the alias
        if (isValue)
            RegisterValueDeclaration(importAlias.AliasName);
        if (path.Count == 1 || currentNs.Types.ContainsKey(finalMember.Lexeme))
            RegisterTypeDeclaration(importAlias.AliasName);
        if (resolvedType is TypeInfo.Namespace importedNamespace)
        {
            _environment.DefineNamespace(
                aliasName,
                importedNamespace with { Name = aliasName });
            if (isValue)
                _environment.DefineImportAlias(aliasName, importedNamespace, isValue: true);
        }
        else
        {
            // An interface or type alias can share its name with a variable or function.
            TypeInfo? type = resolvedType is TypeInfo.Class or TypeInfo.GenericClass or TypeInfo.Enum
                ? null : currentNs.Types.GetValueOrDefault(finalMember.Lexeme);
            _environment.DefineImportAlias(aliasName, resolvedType, isValue, type);
        }

        if (importAlias.IsExported && _currentModule is not null)
        {
            _currentModule.ExportedTypes[aliasName] = resolvedType;
            if (isValue && _environment.GetValueBinding(aliasName) is { } valueBinding)
                _currentModule.ExportedValueBindings[aliasName] = valueBinding;
            if (_environment.GetTypeSymbol(aliasName) is { } typeBinding)
                _currentModule.ExportedTypeBindings[aliasName] = typeBinding;
        }
    }

    private void BindImportAliasMember(
        TypeInfo.Namespace namespaceType,
        Token member)
    {
        if (namespaceType.IsTypeOnlyExport(member.Lexeme))
            throw new TypeCheckException(
                "An import alias cannot reference a declaration that was exported using 'export type'.",
                member.Line, tsCode: "TS1379");
        if (namespaceType.GetValueBinding(member.Lexeme) is { } valueBinding)
            Bindings.Bind(member, CurrentSourceDocument, valueBinding);
        if (namespaceType.GetTypeBinding(member.Lexeme) is { } typeBinding)
            Bindings.Bind(member, CurrentSourceDocument, typeBinding);
    }
}
