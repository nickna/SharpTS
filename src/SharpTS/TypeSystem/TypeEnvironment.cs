using System.Collections.Frozen;
using SharpTS.Parsing;
using SharpTS.Runtime;

namespace SharpTS.TypeSystem;

/// <summary>
/// Manages type scopes during static type checking (compile-time).
/// </summary>
/// <remarks>
/// The compile-time counterpart to <see cref="RuntimeEnvironment"/>. Implements a linked
/// list of scopes for type bindings. Used by <see cref="TypeChecker"/> to track variable
/// types, class/interface definitions, and type aliases during static analysis. Type lookup
/// walks up the scope chain via the enclosing reference. This environment is completely
/// separate from runtime—types are checked before execution begins.
/// </remarks>
/// <seealso cref="RuntimeEnvironment"/>
/// <seealso cref="TypeInfo"/>
public class TypeEnvironment : ScopeChain<TypeInfo, TypeEnvironment>
{
    private readonly Dictionary<string, BindingSymbol> _valueBindings =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, BindingSymbol> _typeBindings =
        new(StringComparer.Ordinal);

    // TypeScript symbols have independent type and value facets.  Keeping these
    // bindings separate is essential for declarations such as
    // `interface Error { ... }` + `declare var Error: ErrorConstructor`.
    private readonly Dictionary<string, TypeInfo> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Definition, TypeNode? DefinitionNode)> _typeAliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GenericAlias> _genericTypeAliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeInfo> _typeParameters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeInfo.Namespace> _namespaces = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (TypeInfo Type, bool IsValue)> _importAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _typeOnlyImports = new(StringComparer.Ordinal);

    public TypeEnvironment(TypeEnvironment? enclosing = null, bool? strictMode = null)
        : base(enclosing, strictMode)
    {
    }

    internal Dictionary<string, TypeInfo>? SnapshotLocalValueTypes() =>
        _values is null ? null : new(_values, StringComparer.Ordinal);

    internal void RestoreLocalValueTypes(Dictionary<string, TypeInfo>? snapshot) => _values = snapshot;

    /// <summary>
    /// Defines a value while preserving the semantic identity of an enclosing binding when this is
    /// a checker-created narrowing scope. Source declarations replace that inherited identity via
    /// <see cref="DefineValueBinding"/>.
    /// </summary>
    public new void Define(string name, TypeInfo value)
    {
        base.Define(name, value);
        if (!_valueBindings.ContainsKey(name) &&
            Enclosing?.GetValueBinding(name) is { } enclosingBinding)
        {
            _valueBindings[name] = enclosingBinding;
        }
    }

    internal void DefineValueBinding(string name, BindingSymbol symbol) =>
        _valueBindings[name] = symbol;

    internal BindingSymbol? GetLocalValueBinding(string name) =>
        _valueBindings.GetValueOrDefault(name);

    internal BindingSymbol? GetValueBinding(string name)
    {
        if (_valueBindings.TryGetValue(name, out var symbol))
            return symbol;
        return Enclosing?.GetValueBinding(name);
    }

    internal void DefineTypeBinding(string name, BindingSymbol symbol) =>
        _typeBindings[name] = symbol;

    internal BindingSymbol? GetLocalTypeSymbol(string name) =>
        _typeBindings.GetValueOrDefault(name);

    internal BindingSymbol? GetTypeSymbol(string name)
    {
        if (_typeBindings.TryGetValue(name, out var symbol))
            return symbol;
        return Enclosing?.GetTypeSymbol(name);
    }

    /// <summary>
    /// Defines a type parameter in the current scope (e.g., T in &lt;T&gt;).
    /// </summary>
    public void DefineTypeParameter(string name, TypeInfo typeParam)
    {
        _typeParameters[name] = typeParam;
    }

    /// <summary>
    /// Looks up a type parameter by name, searching up the scope chain.
    /// </summary>
    public TypeInfo? GetTypeParameter(string name)
    {
        if (_typeParameters.TryGetValue(name, out var typeParam))
            return typeParam;
        return Enclosing?.GetTypeParameter(name);
    }

    public override TypeInfo? Get(string name)
    {
        // Check type parameters first (for generic body checking)
        if (_typeParameters.TryGetValue(name, out var typeParam))
            return typeParam;

        return base.Get(name);
    }

    /// <summary>Defines the type facet of a symbol in the current scope.</summary>
    public void DefineType(string name, TypeInfo type) => _types[name] = type;

    /// <summary>Gets a type facet, searching outward through enclosing scopes.</summary>
    public TypeInfo? GetTypeBinding(string name)
    {
        if (_typeParameters.TryGetValue(name, out var typeParam))
            return typeParam;
        if (_types.TryGetValue(name, out var type))
            return type;
        return Enclosing?.GetTypeBinding(name);
    }

    public TypeInfo? GetLocalTypeBinding(string name) =>
        _types.GetValueOrDefault(name) ?? _typeParameters.GetValueOrDefault(name);

    public bool IsTypeDefined(string name) =>
        _types.ContainsKey(name) || _typeParameters.ContainsKey(name)
        || (Enclosing?.IsTypeDefined(name) ?? false);

    public bool IsTypeDefinedLocally(string name) =>
        _types.ContainsKey(name) || _typeParameters.ContainsKey(name);

    /// <summary>The type-facet names defined directly in this scope.</summary>
    public IEnumerable<string> TypeNames => _types.Keys;

    /// <summary>Local source type-facet spellings, including lazily resolved aliases.</summary>
    internal IEnumerable<string> TypeBindingNames => _typeBindings.Keys;

    /// <summary>
    /// Marks a variable as const (read-only). Used for named function expressions
    /// where the function name cannot be reassigned inside the function body.
    /// </summary>
    public void MarkAsConst(string name) => MarkAsReadOnly(name);

    /// <summary>
    /// Checks if a variable is marked as const in the current or enclosing scopes.
    /// </summary>
    public bool IsConst(string name) => IsReadOnly(name);

    public void Assign(Token name, TypeInfo type)
    {
        if (_values?.ContainsKey(name.Lexeme) == true)
        {
            // In a stricter system, we might check if the re-assignment type matches the declared type here
            // But usually we just want to look up the existing declared type.
            return;
        }

        if (Enclosing != null)
        {
            Enclosing.Assign(name, type);
            return;
        }

        // Variable not defined, will be caught by Get() usually
    }

    // Type alias support. <paramref name="definitionNode"/> is the structured form of the
    // definition when the parser produced one (type-AST migration); the string stays stored —
    // it keys the checker's expansion cache and discriminates same-named aliases across scopes.
    public void DefineTypeAlias(string name, string definition, TypeNode? definitionNode = null)
    {
        _typeAliases[name] = (definition, definitionNode);
    }

    internal bool HasLocalTypeAlias(string name) => _typeAliases.ContainsKey(name);

    public (string Definition, TypeNode? DefinitionNode)? GetTypeAlias(string name)
    {
        if (_typeAliases.TryGetValue(name, out var alias))
            return alias;
        return Enclosing?.GetTypeAlias(name);
    }

    /// <summary>
    /// Defines a generic type alias with type parameters. <paramref name="definitionNode"/> is
    /// the structured form of the definition when the parser produced one (type-AST migration);
    /// the string stays authoritative.
    /// </summary>
    public void DefineGenericTypeAlias(string name, string definition, List<string> typeParams, TypeNode? definitionNode = null)
    {
        _genericTypeAliases[name] = new(definition, typeParams, definitionNode, this, null);
    }

    // Constraints are resolved in the declaration's scope. Keeping them on the scoped
    // alias also prevents unrelated declarations with the same name sharing constraints.
    internal sealed record GenericAlias(string Definition, List<string> TypeParams,
        TypeNode? DefinitionNode, TypeEnvironment Scope, List<TypeParam>? Parameters);

    internal void DefineGenericTypeAlias(Stmt.TypeAlias alias)
    {
        _genericTypeAliases[alias.Name.Lexeme] = new(alias.TypeDefinition,
            alias.TypeParameters!.Select(tp => tp.Name.Lexeme).ToList(), alias.TypeDefinitionNode,
            this, alias.TypeParameters);
    }

    /// <summary>
    /// Gets a generic type alias definition by name.
    /// </summary>
    public (string Definition, List<string> TypeParams, TypeNode? DefinitionNode)? GetGenericTypeAlias(string name)
        => FindGenericTypeAlias(name) is { } alias
            ? (alias.Definition, alias.TypeParams, alias.DefinitionNode) : null;

    internal GenericAlias? FindGenericTypeAlias(string name)
    {
        // Generic alias expansion can create a deep chain of short-lived type
        // parameter scopes. Walk iteratively so a valid recursive declaration
        // cannot overflow the CLR stack during an outward lookup.
        var visited = new HashSet<TypeEnvironment>(ReferenceEqualityComparer.Instance);
        for (TypeEnvironment? environment = this;
             environment != null && visited.Add(environment);
             environment = environment.Enclosing)
        {
            if (environment._genericTypeAliases.TryGetValue(name, out var alias))
                return alias;
        }
        return null;
    }

    /// <summary>
    /// Defines or merges a namespace in the current scope.
    /// If a namespace with the same name already exists, merges the members.
    /// </summary>
    public void DefineNamespace(string name, TypeInfo.Namespace ns)
    {
        if (_namespaces.TryGetValue(name, out var existing))
        {
            // Merge: combine types and values from both namespace declarations
            // Create new merged dictionaries since FrozenDictionary is immutable
            var mergedTypes = new Dictionary<string, TypeInfo>(existing.Types);
            foreach (var (k, v) in ns.Types)
                mergedTypes[k] = v;

            var mergedValues = new Dictionary<string, TypeInfo>(existing.Values);
            foreach (var (k, v) in ns.Values)
                mergedValues[k] = v;

            var mergedTypeBindings = existing.TypeBindings is null
                ? new Dictionary<string, BindingSymbol>()
                : new Dictionary<string, BindingSymbol>(existing.TypeBindings);
            if (ns.TypeBindings is not null)
                foreach (var (k, v) in ns.TypeBindings)
                    mergedTypeBindings[k] = v;

            var mergedValueBindings = existing.ValueBindings is null
                ? new Dictionary<string, BindingSymbol>()
                : new Dictionary<string, BindingSymbol>(existing.ValueBindings);
            if (ns.ValueBindings is not null)
                foreach (var (k, v) in ns.ValueBindings)
                    mergedValueBindings[k] = v;

            var typeOnlyExports = existing.TypeOnlyExports ?? ns.TypeOnlyExports;
            if (existing.TypeOnlyExports is not null && ns.TypeOnlyExports is not null)
            {
                var merged = new Dictionary<string, TypeInfo?>(existing.TypeOnlyExports);
                foreach (var (key, type) in ns.TypeOnlyExports)
                    merged[key] = type;
                typeOnlyExports = merged.ToFrozenDictionary();
            }

            // Create new namespace with merged collections
            var mergedNs = new TypeInfo.Namespace(
                name,
                mergedTypes.ToFrozenDictionary(),
                mergedValues.ToFrozenDictionary(),
                mergedTypeBindings.Count == 0 ? null : mergedTypeBindings.ToFrozenDictionary(),
                mergedValueBindings.Count == 0 ? null : mergedValueBindings.ToFrozenDictionary())
            {
                TypeOnlyExports = typeOnlyExports
            };
            _namespaces[name] = mergedNs;
            Values[name] = mergedNs;
            _types[name] = mergedNs;
        }
        else
        {
            _namespaces[name] = ns;
            // Also define in values so it can be looked up via Get()
            Values[name] = ns;
            _types[name] = ns;
        }
    }

    /// <summary>
    /// Gets a namespace by name, searching up the scope chain.
    /// </summary>
    public TypeInfo.Namespace? GetNamespace(string name)
    {
        if (_namespaces.TryGetValue(name, out var ns))
            return ns;
        return Enclosing?.GetNamespace(name);
    }

    /// <summary>
    /// Defines an import alias in the current scope.
    /// Import aliases create local names for namespace members (import X = Namespace.Member).
    /// </summary>
    /// <param name="name">The alias name</param>
    /// <param name="type">The resolved type of the aliased member</param>
    /// <param name="isValue">True if this is a value alias (function, class, variable, enum)</param>
    /// <param name="typeFacet">What the name means as a type, if that isn't the type of its value</param>
    public void DefineImportAlias(string name, TypeInfo type, bool isValue, TypeInfo? typeFacet = null)
    {
        _importAliases[name] = (type, isValue);
        _types[name] = typeFacet ?? type;
        if (isValue)
            Values[name] = type;
    }

    /// <summary>
    /// Gets an import alias by name, searching up the scope chain.
    /// Returns the resolved type and whether it's a value alias.
    /// </summary>
    public (TypeInfo Type, bool IsValue)? GetImportAlias(string name)
    {
        if (_importAliases.TryGetValue(name, out var alias))
            return alias;
        return Enclosing?.GetImportAlias(name);
    }

    /// <summary>
    /// Checks if a name is an import alias in the current or enclosing scopes.
    /// </summary>
    public bool IsImportAlias(string name)
    {
        if (_importAliases.ContainsKey(name)) return true;
        return Enclosing?.IsImportAlias(name) ?? false;
    }

    internal void MarkTypeOnlyImport(string name) => _typeOnlyImports.Add(name);

    internal bool IsLocalTypeOnlyImport(string name) => _typeOnlyImports.Contains(name);

    internal bool IsTypeOnlyImport(string name)
    {
        if (IsLocalTypeOnlyImport(name)) return true;
        if (IsDefinedLocally(name)) return false;
        return Enclosing?.IsTypeOnlyImport(name) ?? false;
    }
}
