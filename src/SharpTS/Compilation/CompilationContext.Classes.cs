using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class CompilationContext
{
    // ============================================
    // Class Compilation State
    // ============================================

    /// <summary>
    /// Gets the class builders dictionary.
    /// </summary>
    /// <remarks>
    /// Consider using <see cref="ClassRegistry"/> methods like TryGetClass() for lookups.
    /// </remarks>
    public Dictionary<string, TypeBuilder> Classes { get; }

    /// <summary>Uniquely named emitted Types for class declarations whose value binding lives in a block local.</summary>
    public IReadOnlyDictionary<Parsing.Stmt.Class, TypeBuilder>? BlockScopedClassBuilders { get; set; }

    // For instance methods
    public FieldInfo? FieldsField { get; set; }
    public bool IsInstanceMethod { get; set; }

    /// <summary>The lexical super home is the class constructor rather than its prototype.</summary>
    public bool IsStaticSuperContext { get; set; }

    /// <summary>
    /// Primitive-returning non-virtual method companions keyed by qualified class
    /// and JavaScript method name. Only analyzer-marked exact receiver calls may
    /// bypass the public virtual object-returning method.
    /// </summary>
    public Dictionary<string, Dictionary<string, MethodBuilder>>?
        TypedPrimitiveInstanceMethodCores { get; set; }

    internal IReadOnlySet<MethodBuilder>? RawObservingPrimitiveMethodCores { get; set; }
    internal IReadOnlySet<string>? GuardedNumericFields { get; set; }

    /// <summary>
    /// True when the current method body is an inner <c>function</c> declaration
    /// emitted onto a display class. In that case <see cref="IsInstanceMethod"/> is
    /// also true (arg0 is the display-class self — needed for capture access), but
    /// <c>this</c> in the body is NOT arg0 — it's the dynamic receiver from the
    /// call site (or null for a bare call). <see cref="LocalVariableResolver.LoadThis"/>
    /// consults this flag to pick the thread-local <c>_currentFunctionThis</c>
    /// over the class-instance path.
    /// </summary>
    public bool IsInnerFunctionOnDisplayClass { get; set; }

    // For static members: current class being compiled
    public TypeBuilder? CurrentClassBuilder { get; set; }

    /// <summary>
    /// The TypeBuilder whose method body the context's <see cref="CompilationContext.IL"/>
    /// is generating, set ONLY when emitting directly into a class's own methods
    /// (instance/static methods, constructors, accessors). Null for top-level code,
    /// arrow display classes, and async/generator state machines — those bodies live on
    /// other types even though <see cref="CurrentClassBuilder"/> still points at the class.
    /// Used to decide whether the instantiated self-form of a generic class
    /// (e.g. <c>Stack&lt;!T&gt;</c>) is expressible for direct member dispatch (#178).
    /// </summary>
    public TypeBuilder? EmittingTypeBuilder { get; set; }

    // For inheritance: current class's superclass name (if any)
    public string? CurrentSuperclassName { get; set; }
    public bool CurrentSuperclassIsAnonymousEmptyClass { get; set; }

    // Current class name being compiled (needed for private member access)
    private string? _currentClassName;
    private string? _currentClassShortName;

    public string? CurrentClassName
    {
        get => _currentClassName;
        set
        {
            _currentClassName = value;
            _currentClassShortName = value?.Split('.').Last().Split('_').Last();
            if (LexicalEnclosingClasses != null)
            {
                List<string> enclosing = [];
                var seen = new HashSet<string>(StringComparer.Ordinal);
                while (value != null && LexicalEnclosingClasses.TryGetValue(value, out var owner) && seen.Add(owner))
                {
                    enclosing.Add(owner);
                    value = owner;
                }
                EnclosingClassNames = enclosing;
            }
        }
    }

    /// <summary>
    /// The last segment of CurrentClassName after splitting on '.' and '_'.
    /// Cached to avoid repeated string allocations in private member access checks.
    /// </summary>
    public string? CurrentClassShortName => _currentClassShortName;

    /// <summary>Lexically enclosing classes whose private names remain visible.</summary>
    public IReadOnlyList<string>? EnclosingClassNames { get; set; }

    /// <summary>Immediate lexical owners keyed by the emitted identities of declarations and expressions.</summary>
    public IReadOnlyDictionary<string, string>? LexicalEnclosingClasses { get; set; }

    public string ResolvePrivateFieldOwner(string fallbackClassName, string fieldName)
        => ResolvePrivateNameOwner(fallbackClassName, fieldName);

    public string ResolvePrivateMethodOwner(string fallbackClassName, string methodName)
        => ResolvePrivateNameOwner(fallbackClassName, methodName);

    // Private identifiers share one lexical namespace across fields, methods,
    // and both class facets. Resolve the name before selecting its member kind.
    private string ResolvePrivateNameOwner(string fallbackClassName, string name)
    {
        if (DeclaresPrivateName(fallbackClassName, name))
        {
            return fallbackClassName;
        }

        if (EnclosingClassNames != null)
        {
            foreach (var className in EnclosingClassNames)
            {
                if (DeclaresPrivateName(className, name))
                {
                    return className;
                }
            }
        }
        return fallbackClassName;
    }

    private bool DeclaresPrivateName(string owner, string name)
        => ClassRegistry?.GetPrivateElements(owner) is { } elements
            && (elements.FieldNames.Contains(name) || elements.StaticFields.ContainsKey(name)
                || elements.Methods.ContainsKey(name) || elements.StaticMethods.ContainsKey(name)
                || PrivateAccessorNames.Contains(elements.Methods, name) || PrivateAccessorNames.Contains(elements.StaticMethods, name));

    // ============================================
    // @lock Decorator Support: Thread-safe Method Execution
    // ============================================

    // Instance sync lock fields (class name -> FieldBuilder for _syncLock)
    public Dictionary<string, FieldBuilder>? SyncLockFields { get; set; }

    // Instance async lock fields (class name -> FieldBuilder for _asyncLock)
    public Dictionary<string, FieldBuilder>? AsyncLockFields { get; set; }

    // Instance reentrancy tracking fields (class name -> FieldBuilder for _lockReentrancy)
    public Dictionary<string, FieldBuilder>? LockReentrancyFields { get; set; }

    // Static sync lock fields (class name -> FieldBuilder for _staticSyncLock)
    public Dictionary<string, FieldBuilder>? StaticSyncLockFields { get; set; }

    // Static async lock fields (class name -> FieldBuilder for _staticAsyncLock)
    public Dictionary<string, FieldBuilder>? StaticAsyncLockFields { get; set; }

    // Static reentrancy tracking fields (class name -> FieldBuilder for _staticLockReentrancy)
    public Dictionary<string, FieldBuilder>? StaticLockReentrancyFields { get; set; }

    /// <summary>
    /// Resolves a simple class name to its qualified name for lookup in the Classes dictionary.
    /// In multi-module compilation, class names are qualified with their module to avoid collisions.
    /// Also applies .NET namespace prefix if set via @Namespace directive.
    /// </summary>
    /// <remarks>
    /// This method delegates to <see cref="ClassRegistry"/>.ResolveClassName() when available.
    /// </remarks>
    public string ResolveClassName(string simpleClassName)
    {
        var namespacePath = CurrentNamespacePath;
        var declarationModule = IsScriptTopLevel ? null : CurrentModulePath;
        while (namespacePath is not null)
        {
            if (ScopedClassNames.TryGetValue((declarationModule, namespacePath, simpleClassName), out var scoped)) return scoped;
            int dot = namespacePath.LastIndexOf('.');
            namespacePath = dot < 0 ? null : namespacePath[..dot];
        }
        if (ScopedClassNames.TryGetValue((declarationModule, null, simpleClassName), out var local)) return local;
        // A local declaration wins over the shared import/name index, which can
        // also contain a same-named class from another module.
        if (CurrentModulePath is not null)
        {
            var localName = GetQualifiedClassName(simpleClassName);
            if (Classes.ContainsKey(localName))
                return localName;
        }
        // Delegate to ClassRegistry if available
        if (ClassRegistry != null)
        {
            return ClassRegistry.ResolveClassName(simpleClassName);
        }

        string baseName;

        // If we have a module mapping, use it to create the qualified name
        if (ClassToModule != null && ClassToModule.TryGetValue(simpleClassName, out var modulePath))
        {
            string sanitizedModule = GetSanitizedModuleName(modulePath);
            baseName = $"$M_{sanitizedModule}_{simpleClassName}";
        }
        else
        {
            baseName = simpleClassName;
        }

        // Apply .NET namespace if set, then resolve only registered source classes.
        string qualified = DotNetNamespace != null ? $"{DotNetNamespace}.{baseName}" : baseName;
        return NativeSourceTypeNames?.ResolveClassCandidate(qualified) ?? qualified;
    }

    internal IReadOnlyDictionary<int, string> CheckedClassNames { get; set; } = new Dictionary<int, string>();
    internal IReadOnlyDictionary<(string? Module, string? Namespace, string Name), string> ScopedClassNames { get; set; }
        = new Dictionary<(string?, string?, string), string>();

    internal string ResolveClassName(SharpTS.TypeSystem.TypeInfo? type, string fallback)
    {
        int? declaration = type switch
        {
            SharpTS.TypeSystem.TypeInfo.Class c => c.Core.DeclarationId,
            SharpTS.TypeSystem.TypeInfo.GenericClass c => c.Core.DeclarationId,
            SharpTS.TypeSystem.TypeInfo.MutableClass c => c.DeclarationId,
            SharpTS.TypeSystem.TypeInfo.Instance i => GetCheckedClassDeclaration(i.ClassType),
            SharpTS.TypeSystem.TypeInfo.InstantiatedGeneric i => GetCheckedClassDeclaration(i.GenericDefinition),
            _ => null
        };
        return declaration is { } id && CheckedClassNames.TryGetValue(id, out var name) ? name : ResolveClassName(fallback);
    }

    private static int? GetCheckedClassDeclaration(SharpTS.TypeSystem.TypeInfo type) => type switch
    {
        SharpTS.TypeSystem.TypeInfo.Class c => c.Core.DeclarationId,
        SharpTS.TypeSystem.TypeInfo.GenericClass c => c.Core.DeclarationId,
        SharpTS.TypeSystem.TypeInfo.MutableClass c => c.DeclarationId,
        SharpTS.TypeSystem.TypeInfo.InstantiatedGeneric i => GetCheckedClassDeclaration(i.GenericDefinition),
        _ => null
    };

    /// <summary>
    /// Gets the qualified class name for the current module context.
    /// Also applies .NET namespace if set via @Namespace directive.
    /// </summary>
    /// <remarks>
    /// NOTE: This method does NOT delegate to ClassRegistry because it depends on
    /// context-specific state (CurrentModulePath) that varies per CompilationContext instance.
    /// The ClassRegistry's closure reads from _modules.CurrentPath which may not be in sync.
    /// </remarks>
    internal NativeSourceTypeNames? NativeSourceTypeNames { get; set; }

    public string GetQualifiedClassName(string simpleClassName)
    {
        string logicalName = GetRawQualifiedName(simpleClassName);
        return NativeSourceTypeNames?.ResolveClassCandidate(logicalName) ?? logicalName;
    }

    internal string GetRawQualifiedName(string simpleClassName)
    {
        // Do NOT delegate to ClassRegistry - this method depends on context-specific CurrentModulePath
        // which varies per CompilationContext instance. ClassRegistry's closure reads from
        // _modules.CurrentPath which is not always in sync with ctx.CurrentModulePath.

        string baseName;
        // Script initializers retain a path for diagnostics, but declarations
        // use the same unqualified names as the shared script scope.
        if (CurrentModulePath == null || IsScriptTopLevel)
        {
            baseName = simpleClassName;
        }
        else
        {
            string sanitizedModule = GetSanitizedModuleName(CurrentModulePath);
            baseName = $"$M_{sanitizedModule}_{simpleClassName}";
        }

        // Apply .NET namespace if set
        if (DotNetNamespace != null)
        {
            return $"{DotNetNamespace}.{baseName}";
        }

        return baseName;
    }

    /// <summary>
    /// Resolve an instance method by walking up the inheritance chain.
    /// </summary>
    public MethodBuilder? ResolveInstanceMethod(string className, string methodName)
    {
        return ClassRegistry?.ResolveInstanceMethod(className, methodName);
    }

    /// <summary>
    /// Resolves an instance method and the emitted class that declares it by walking
    /// up the inheritance chain.
    /// </summary>
    public bool TryResolveInstanceMethod(
        string className,
        string methodName,
        out string declaringClassName,
        out MethodBuilder method)
    {
        if (ClassRegistry is not null)
            return ClassRegistry.TryResolveInstanceMethod(
                className, methodName, out declaringClassName, out method);

        declaringClassName = null!;
        method = null!;
        return false;
    }

    /// <summary>
    /// Resolve an instance getter by walking up the inheritance chain.
    /// </summary>
    public MethodBuilder? ResolveInstanceGetter(string className, string propertyName)
    {
        return ClassRegistry?.ResolveInstanceGetter(className, propertyName);
    }

    /// <summary>
    /// Resolve an instance setter by walking up the inheritance chain.
    /// </summary>
    public MethodBuilder? ResolveInstanceSetter(string className, string propertyName)
    {
        return ClassRegistry?.ResolveInstanceSetter(className, propertyName);
    }
}
