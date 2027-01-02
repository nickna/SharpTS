using System.Collections.Frozen;
using System.Text;
using SharpTS.Parsing;

namespace SharpTS.TypeSystem;

/// <summary>
/// Categorizes enum types by their member value types.
/// </summary>
public enum EnumKind { Numeric, String, Heterogeneous }

internal enum EnumFacet { Declaration, Object, Scalar }

/// <summary>
/// Accessibility origin of a member that an interface inherited from a class (via
/// <c>interface I extends SomeClass</c>). TypeScript relates such members nominally: a
/// private member is only compatible with the identical declaration (matched by
/// <see cref="DeclaringClassId"/>); a protected member additionally with declarations in
/// derived classes. Ordinary interface members are public and carry no brand.
/// </summary>
public readonly record struct MemberAccessBrand(AccessModifier Access, int DeclaringClassId);

/// <summary>
/// The target of a decorator application.
/// </summary>
public enum DecoratorTarget
{
    Class,
    Method,
    StaticMethod,
    Getter,
    Setter,
    Field,
    StaticField,
    Parameter
}

/// <summary>
/// Modifiers for mapped type properties (+/-readonly, +/-optional).
/// </summary>
[Flags]
public enum MappedTypeModifiers
{
    None = 0,
    AddReadonly = 1,       // +readonly
    RemoveReadonly = 2,    // -readonly
    AddOptional = 4,       // +? or just ?
    RemoveOptional = 8     // -?
}

/// <summary>
/// String manipulation operations for intrinsic string types.
/// </summary>
public enum StringManipulation { Uppercase, Lowercase, Capitalize, Uncapitalize }

/// <summary>
/// Kind of element in a variadic tuple.
/// </summary>
public enum TupleElementKind
{
    Required,   // Regular required element
    Optional,   // Optional element (?)
    Spread      // Spread element (...T)
}

/// <summary>
/// Variance annotation for generic type parameters.
/// </summary>
public enum TypeParameterVariance
{
    /// <summary>No annotation - invariant by default.</summary>
    Invariant,

    /// <summary>'out T' - covariant, T only appears in output positions.</summary>
    Out,

    /// <summary>'in T' - contravariant, T only appears in input positions.</summary>
    In,

    /// <summary>'in out T' - explicitly bivariant, T can appear anywhere.</summary>
    InOut
}

/// <summary>
/// Base record for compile-time type representations.
/// </summary>
/// <remarks>
/// Used by <see cref="TypeChecker"/> during static analysis to represent and compare types.
/// Nested records define specific type kinds: Primitive (string, number, boolean), Function,
/// Class, Interface, Enum, Instance (class instance), Array, Tuple, Record (object literal),
/// Void, Any, Union, Literal (string/number/boolean literals), Unknown, and Never.
/// Completely separate from runtime values—these are compile-time-only constructs.
/// </remarks>
/// <seealso cref="TypeChecker"/>
/// <seealso cref="TypeEnvironment"/>
public abstract record TypeInfo
{
    /// <summary>
    /// The identity string used by <see cref="TypeInfoEqualityComparer"/> (compatibility-cache
    /// keys). Defaults to <see cref="object.ToString"/>; NAMED types whose ToString is name-only
    /// (e.g. <see cref="Interface"/>) override this with a structural fingerprint so same-named
    /// declarations in different scopes don't collide in the cache.
    /// </summary>
    internal virtual string CacheKey() => ToString()!;

    /// <summary>
    /// Represents a spread of a tuple/array type within a tuple: [...T]
    /// The inner type must be constrained to extend unknown[] or be a concrete tuple/array.
    /// </summary>
    public record SpreadType(TypeInfo Inner) : TypeInfo
    {
        public override string ToString() => $"...{Inner}";
    }

    /// <summary>
    /// Represents a single element in a tuple type.
    /// </summary>
    public record TupleElement(
        TypeInfo Type,
        TupleElementKind Kind,
        string? Name = null
    )
    {
        public bool IsOptional => Kind == TupleElementKind.Optional;
        public bool IsSpread => Kind == TupleElementKind.Spread;
        public bool IsRequired => Kind == TupleElementKind.Required;

        public override string ToString()
        {
            string typeStr = IsSpread ? $"...{Type}" : Type.ToString()!;
            string namePrefix = Name != null ? $"{Name}: " : "";
            string optSuffix = IsOptional ? "?" : "";
            return $"{namePrefix}{typeStr}{optSuffix}";
        }
    }

    public record Primitive : TypeInfo
    {
        /// <summary>Shared instances for the two hot primitive kinds — immutable
        /// (init-guarded) records, so interning is safe and keeps the identity-based
        /// compatibility fast path hitting.</summary>
        public static readonly Primitive Number = new(TokenType.TYPE_NUMBER);
        public static readonly Primitive Boolean = new(TokenType.TYPE_BOOLEAN);

        private readonly TokenType _type;

        public Primitive(TokenType type) => Type = type; // routes through the validating init accessor

        /// <summary>
        /// The primitive token. <c>string</c> is intentionally NOT representable here — it has a
        /// dedicated <see cref="TypeInfo.String"/>. A <c>Primitive(TYPE_STRING)</c> value is matched by
        /// neither the <c>is TypeInfo.String or StringLiteral</c> type-guards (so <c>typeof x === "string"</c>
        /// narrowing silently fails) nor several compiled-path string switches, so the vestigial
        /// representation is forbidden at construction (#1108).
        /// </summary>
        public TokenType Type
        {
            get => _type;
            init => _type = value != TokenType.TYPE_STRING
                ? value
                : throw new ArgumentException(
                    "Use TypeInfo.String for the 'string' type; Primitive(TYPE_STRING) is forbidden — " +
                    "it is not matched by typeof type-guards (#1108).",
                    nameof(value));
        }

        public void Deconstruct(out TokenType Type) => Type = _type;

        public override string ToString() => Type.ToString().Replace("TYPE_", "").ToLower();
    }
    
    /// <summary>
    /// Function type with optional explicit this type annotation.
    /// ThisType specifies the expected type of 'this' within the function body.
    /// ParamNames stores parameter names for type predicate resolution.
    /// </summary>
    public record Function(List<TypeInfo> ParamTypes, TypeInfo ReturnType, int RequiredParams = -1, bool HasRestParam = false, TypeInfo? ThisType = null, List<string>? ParamNames = null, FrozenSet<int>? InstantiatedTypeParamPositions = null) : TypeInfo
    {
        // A pure object call signature shares the function representation, but its written
        // protocol retains strict call arity even when every parameter is any.
        public CallSignature? WrittenCallSignature { get; init; }
        // Builtin method metadata declares an arity even without a source AST signature.
        internal bool HasExplicitArity { get; init; }
        // RequiredParams defaults to -1 meaning all params are required (for backwards compat)
        public int MinArity => RequiredParams < 0 ? ParamTypes.Count : RequiredParams;
        public override string ToString() =>
            ThisType != null
                ? $"(this: {ThisType}, {RenderParams(ParamTypes, MinArity, HasRestParam)}) => {ReturnType}"
                : $"({RenderParams(ParamTypes, MinArity, HasRestParam)}) => {ReturnType}";

        /// <summary>
        /// True when the parameter position's DECLARED type, before type-parameter substitution,
        /// was a naked type parameter (tsc's <c>isInstantiatedGenericParameter</c>): the callback
        /// comparison rule does not apply there — `set(value: T)` instantiated with a function
        /// type stays bivariant (TypeScript #51620).
        /// </summary>
        public bool IsInstantiatedTypeParamPosition(int position)
        {
            if (InstantiatedTypeParamPositions is null) return false;
            if (HasRestParam && position >= ParamTypes.Count) position = ParamTypes.Count - 1;
            return InstantiatedTypeParamPositions.Contains(position);
        }

        // Substitution origin changes assignability (it gates the callback rule), so marked and
        // unmarked renderings must not share compatibility-cache entries.
        internal override string CacheKey() =>
            $"fn({string.Join(",", ParamTypes.Select(parameter => parameter.CacheKey()))})" +
            $"=>{ReturnType.CacheKey()}@arity{MinArity}@rest{HasRestParam}@this{ThisType?.CacheKey()}" +
            (InstantiatedTypeParamPositions is { Count: > 0 } marks
                ? $"@itp{string.Join(",", marks.Order())}" : "");
    }

    /// <summary>
    /// TypeScript's broad Function object type includes constructor values.
    /// Keep it distinct from a declared variadic call signature in relations
    /// and compatibility caches, while retaining its permissive call surface.
    /// </summary>
    public sealed record FunctionSupertype() : Function(
        [new Array(Any.Shared)], Any.Shared, RequiredParams: 0, HasRestParam: true)
    {
        public override string ToString() => "Function";
        internal override string CacheKey() => "Function";
    }

    /// <summary>
    /// Renders a parameter list with optionality (<c>?</c>) and rest (<c>...</c>) markers. The
    /// markers must appear in ToString output: signatures differing only in optionality or restness
    /// differ in assignability, and <see cref="TypeInfoEqualityComparer"/> (the compatibility-cache
    /// key) compares types by their rendering — omitting them collides distinct signatures into one
    /// cache entry.
    /// </summary>
    private protected static string RenderParams(List<TypeInfo> paramTypes, int minArity, bool hasRestParam)
    {
        var parts = new List<string>(paramTypes.Count);
        for (int i = 0; i < paramTypes.Count; i++)
        {
            bool isRest = hasRestParam && i == paramTypes.Count - 1;
            bool isOptional = !isRest && i >= minArity;
            parts.Add(isRest ? $"...{paramTypes[i]}" : isOptional ? $"{paramTypes[i]}?" : paramTypes[i].ToString());
        }
        return string.Join(", ", parts);
    }

    /// <summary>
    /// Represents a type predicate return type: "x is T" or "asserts x is T"
    /// Type predicates enable user-defined type guards and assertion functions.
    /// </summary>
    /// <param name="ParameterName">The function parameter being narrowed (e.g., "x" in "x is string")</param>
    /// <param name="PredicateType">The type that the parameter is narrowed to (e.g., "string")</param>
    /// <param name="IsAssertion">True for "asserts x is T" (throws on false), false for "x is T" (returns boolean)</param>
    public record TypePredicate(
        string ParameterName,
        TypeInfo PredicateType,
        bool IsAssertion = false
    ) : TypeInfo
    {
        public override string ToString() => IsAssertion
            ? $"asserts {ParameterName} is {PredicateType}"
            : $"{ParameterName} is {PredicateType}";
    }

    /// <summary>
    /// Represents "asserts x" return type where x is narrowed to non-null/truthy.
    /// Used for assertion functions that validate a value exists.
    /// </summary>
    /// <param name="ParameterName">The function parameter being asserted (e.g., "x" in "asserts x")</param>
    public record AssertsNonNull(string ParameterName) : TypeInfo
    {
        public override string ToString() => $"asserts {ParameterName}";
    }

    /// <summary>
    /// Represents an overloaded function with multiple callable signatures and a single implementation.
    /// TypeScript-style overloading: multiple signatures (compile-time) with one implementation (runtime).
    /// </summary>
    public record OverloadedFunction(
        List<TypeInfo.Function> Signatures,   // Callable overload signatures for type checking
        TypeInfo.Function Implementation      // The actual implementation's signature
    ) : TypeInfo
    {
        public override string ToString() =>
            $"overloaded ({Signatures.Count} signatures) => {Implementation.ReturnType}";
    }

    /// <summary>
    /// Represents a generic overloaded function with type parameters shared across all signatures.
    /// TypeScript-style: all overload signatures share the same type parameter names.
    /// </summary>
    public record GenericOverloadedFunction(
        List<TypeParameter> TypeParams,       // Shared type parameters across all overloads
        List<TypeInfo.Function> Signatures,   // Callable overload signatures (with TypeParameter placeholders)
        TypeInfo.Function Implementation      // The actual implementation's signature
    ) : TypeInfo
    {
        public override string ToString() =>
            $"<{string.Join(", ", TypeParams.Select(tp => tp.Name))}> overloaded ({Signatures.Count} signatures) => {Implementation.ReturnType}";
    }

    /// <summary>
    /// An overload group whose signatures may each declare different type
    /// parameters. Declaration-file interface methods commonly use this shape,
    /// which cannot be represented by <see cref="GenericOverloadedFunction"/>
    /// (that record has one shared type-parameter list).
    /// </summary>
    public record OverloadSet(List<TypeInfo> Signatures) : TypeInfo
    {
        public override string ToString() => $"overloaded ({Signatures.Count} mixed signatures)";
    }

    public record Class(ClassMetadataCore Core) : TypeInfo
    {
        // Delegating properties for backward compatibility
        public string Name => Core.Name;
        public TypeInfo? Superclass => Core.Superclass;
        public FrozenDictionary<string, TypeInfo> Methods => Core.Methods;
        public FrozenDictionary<string, TypeInfo> StaticMethods => Core.StaticMethods;
        public FrozenDictionary<string, TypeInfo> StaticProperties => Core.StaticProperties;
        public FrozenDictionary<string, AccessModifier> MethodAccess => Core.MethodAccess;
        public FrozenDictionary<string, AccessModifier> StaticMethodAccess => Core.StaticMethodAccessMap;
        public FrozenDictionary<string, AccessModifier> FieldAccess => Core.FieldAccess;
        public FrozenDictionary<string, AccessModifier> StaticFieldAccess => Core.StaticFieldAccessMap;
        public FrozenSet<string> ReadonlyFields => Core.ReadonlyFields;
        public FrozenDictionary<string, TypeInfo> Getters => Core.Getters;
        public FrozenDictionary<string, TypeInfo> Setters => Core.Setters;
        public FrozenDictionary<string, TypeInfo> FieldTypes => Core.FieldTypes;
        public bool IsAbstract => Core.IsAbstract;
        public FrozenSet<string>? AbstractMethods => Core.AbstractMethods;
        public FrozenSet<string>? AbstractGetters => Core.AbstractGetters;
        public FrozenSet<string>? AbstractSetters => Core.AbstractSetters;
        public FrozenDictionary<string, TypeInfo>? PrivateFields => Core.PrivateFields;
        public FrozenDictionary<string, TypeInfo>? PrivateMethods => Core.PrivateMethods;
        public FrozenDictionary<string, TypeInfo>? StaticPrivateFields => Core.StaticPrivateFields;
        public FrozenDictionary<string, TypeInfo>? StaticPrivateMethods => Core.StaticPrivateMethods;
        public TypeInfo? StringIndexType => Core.StringIndexType;
        public TypeInfo? NumberIndexType => Core.NumberIndexType;
        public TypeInfo? SymbolIndexType => Core.SymbolIndexType;
        public bool HasIndexSignature => Core.HasIndexSignature;

        // Computed properties delegate to Core
        public FrozenSet<string> AbstractMethodSet => Core.AbstractMethodSet;
        public FrozenSet<string> AbstractGetterSet => Core.AbstractGetterSet;
        public FrozenSet<string> AbstractSetterSet => Core.AbstractSetterSet;
        public FrozenDictionary<string, TypeInfo> PrivateFieldTypes => Core.PrivateFieldTypes;
        public FrozenDictionary<string, TypeInfo> PrivateMethodTypes => Core.PrivateMethodTypes;
        public FrozenDictionary<string, TypeInfo> StaticPrivateFieldTypes => Core.StaticPrivateFieldTypes;
        public FrozenDictionary<string, TypeInfo> StaticPrivateMethodTypes => Core.StaticPrivateMethodTypes;

        public override string ToString() => IsAbstract ? $"abstract class {Name}" : $"class {Name}";

        // Two same-name, same-shape classes declared in different scopes are distinct types to
        // tsc — without the declaration id, the rendered key would let one declaration's cached
        // compat verdicts answer for the other (assignmentCompatWithObjectMembers4).
        internal override string CacheKey() =>
            Core.DeclarationId != 0 ? $"{ToString()}#{Core.DeclarationId}" : base.CacheKey();
    }

    /// <summary>
    /// Mutable class type used during class declaration checking.
    /// Supports incremental building of methods/fields, then freezing to immutable Class.
    /// This replaces the placeholder class pattern by providing a single object identity
    /// that is registered early and populated during signature collection.
    /// </summary>
    /// <remarks>
    /// Using a record with mutable properties (non-positional) to allow inheritance from TypeInfo.
    /// The collections are mutable during construction and frozen when Freeze() is called.
    /// </remarks>
    public sealed record MutableClass(string Name) : TypeInfo
    {
        private static int _nextDeclarationId;

        public MutableClass(string name, int stableDeclarationId) : this(name)
        {
            DeclarationId = stableDeclarationId;
        }

        /// <summary>Unique per class declaration (one MutableClass is created per declaration);
        /// carried onto the frozen <see cref="ClassMetadataCore"/> so cache keys can tell
        /// same-name declarations apart.</summary>
        public int DeclarationId { get; } =
            System.Threading.Interlocked.Increment(ref _nextDeclarationId);

        public TypeInfo? Superclass { get; set; }  // Can be Class or InstantiatedGeneric
        // Heritage from an any-valued constructor retains an unknown static
        // surface. Source class shells must not acquire this permission.
        internal bool IsDynamicSuperclass { get; init; }
        // An unrelated dynamic base can have the same leaf name as Array.
        internal bool IsBuiltInArraySuperclass { get; init; }
        internal bool IsDotNetMapped { get; set; }
        internal TypeInfo? ComputedConstructorMethodType { get; set; }
        internal AccessModifier ComputedConstructorMethodAccess { get; set; }
        public Dictionary<string, TypeInfo> Methods { get; } = [];
        public Dictionary<string, TypeInfo> StaticMethods { get; } = [];
        public Dictionary<string, TypeInfo> StaticProperties { get; } = [];
        public Dictionary<string, AccessModifier> MethodAccess { get; } = [];
        public Dictionary<string, AccessModifier> StaticMethodAccess { get; } = [];
        public Dictionary<string, AccessModifier> FieldAccess { get; } = [];
        public Dictionary<string, AccessModifier> StaticFieldAccess { get; } = [];
        public HashSet<string> ReadonlyFields { get; } = [];
        public HashSet<string> StaticReadonlyFields { get; } = [];
        public Dictionary<string, TypeInfo> Getters { get; } = [];
        public Dictionary<string, TypeInfo> Setters { get; } = [];
        public Dictionary<string, TypeInfo> StaticGetters { get; } = [];
        public Dictionary<string, TypeInfo> StaticSetters { get; } = [];
        // Accessor write visibility belongs to its checked owner, independently
        // of the getter-selected read map. Null marks a getter-only accessor.
        internal Dictionary<(bool IsStatic, string Name), AccessModifier?> AccessorSetterAccess { get; } = [];
        internal HashSet<(bool IsStatic, string Name)> OrdinaryOptionalMembers { get; } = [];
        public Dictionary<string, TypeInfo> FieldTypes { get; } = [];
        public bool IsAbstract { get; set; }
        public HashSet<string> AbstractMethods { get; } = [];
        public HashSet<string> AbstractGetters { get; } = [];
        public HashSet<string> AbstractSetters { get; } = [];
        // Auto-accessor tracking (TypeScript 4.9+)
        public HashSet<string> AutoAccessors { get; } = [];
        // ES2022 private class elements
        public Dictionary<string, TypeInfo> PrivateFields { get; } = [];
        public Dictionary<string, TypeInfo> PrivateMethods { get; } = [];
        public Dictionary<string, TypeInfo> StaticPrivateFields { get; } = [];
        public Dictionary<string, TypeInfo> StaticPrivateMethods { get; } = [];
        // Index signatures: [key: string|number|symbol]: ValueType
        public TypeInfo? StringIndexType { get; set; }
        public TypeInfo? NumberIndexType { get; set; }
        public TypeInfo? SymbolIndexType { get; set; }
        public TypeInfo? StaticStringIndexType { get; set; }
        public TypeInfo? StaticNumberIndexType { get; set; }
        public TypeInfo? StaticSymbolIndexType { get; set; }
        public HashSet<(bool IsStatic, TokenType KeyType)> ReadonlyIndexes { get; } = [];

        private ClassMetadataCore? _frozenCore;
        private TypeInfo.Class? _frozen;

        /// <summary>
        /// Creates the shared core metadata. Idempotent.
        /// </summary>
        public ClassMetadataCore FreezeCore()
        {
            if (_frozenCore != null) return _frozenCore;
            _frozenCore = new ClassMetadataCore(
                Name, Superclass,
                Methods.ToFrozenDictionary(),
                StaticMethods.ToFrozenDictionary(),
                StaticProperties.ToFrozenDictionary(),
                MethodAccess.ToFrozenDictionary(),
                FieldAccess.ToFrozenDictionary(),
                ReadonlyFields.ToFrozenSet(),
                Getters.ToFrozenDictionary(),
                Setters.ToFrozenDictionary(),
                FieldTypes.ToFrozenDictionary(),
                IsAbstract,
                AbstractMethods.Count > 0 ? AbstractMethods.ToFrozenSet() : null,
                AbstractGetters.Count > 0 ? AbstractGetters.ToFrozenSet() : null,
                AbstractSetters.Count > 0 ? AbstractSetters.ToFrozenSet() : null,
                PrivateFields.Count > 0 ? PrivateFields.ToFrozenDictionary() : null,
                PrivateMethods.Count > 0 ? PrivateMethods.ToFrozenDictionary() : null,
                StaticPrivateFields.Count > 0 ? StaticPrivateFields.ToFrozenDictionary() : null,
                StaticPrivateMethods.Count > 0 ? StaticPrivateMethods.ToFrozenDictionary() : null,
                StringIndexType,
                NumberIndexType,
                SymbolIndexType,
                DeclarationId,
                StaticMethodAccess.Count > 0 ? StaticMethodAccess.ToFrozenDictionary() : null,
                StaticFieldAccess.Count > 0 ? StaticFieldAccess.ToFrozenDictionary() : null,
                StaticReadonlyFields.ToFrozenSet(),
                StaticSetters.Count > 0 ? StaticSetters.ToFrozenDictionary() : null)
            {
                AccessorSetterAccess = AccessorSetterAccess.Count > 0 ? AccessorSetterAccess.ToFrozenDictionary() : null,
                OrdinaryOptionalMembers = OrdinaryOptionalMembers.Count > 0 ? OrdinaryOptionalMembers.ToFrozenSet() : null,
                StaticStringIndexType = StaticStringIndexType,
                StaticNumberIndexType = StaticNumberIndexType,
                StaticSymbolIndexType = StaticSymbolIndexType,
                ReadonlyIndexes = ReadonlyIndexes.Count > 0 ? ReadonlyIndexes.ToFrozenSet() : null,
                IsDotNetMapped = IsDotNetMapped,
                ComputedConstructorMethodType = ComputedConstructorMethodType,
                ComputedConstructorMethodAccess = ComputedConstructorMethodAccess
            };
            return _frozenCore;
        }

        /// <summary>
        /// Freezes the mutable class into an immutable Class.
        /// Idempotent - returns the same frozen instance on subsequent calls.
        /// </summary>
        public TypeInfo.Class Freeze()
        {
            if (_frozen != null) return _frozen;
            _frozen = new TypeInfo.Class(FreezeCore());
            return _frozen;
        }

        /// <summary>
        /// Creates a GenericClass from this mutable class with the given type parameters.
        /// </summary>
        public TypeInfo.GenericClass FreezeGeneric(List<TypeParameter> typeParams)
            => new(FreezeCore(), typeParams);

        /// <summary>Gets the frozen class if available, otherwise null.</summary>
        public TypeInfo.Class? Frozen => _frozen;

        /// <summary>
        /// Drops the cached frozen core/class so the next <see cref="Freeze"/> /
        /// <see cref="FreezeGeneric"/> rebuilds from the current mutable state.
        /// Used after a class body is type-checked to publish method return types that
        /// were inferred during the body pass — the early freeze captured the
        /// <c>&lt;inferred&gt;</c> placeholders (#658/#661). The <see cref="DeclarationId"/>
        /// is preserved, so frozen-class identity-by-declaration (cache keys) is stable.
        /// </summary>
        public void ResetFrozenCache()
        {
            _frozenCore = null;
            _frozen = null;
        }

        public override string ToString() => IsAbstract ? $"abstract class {Name}" : $"class {Name}";
    }

    /// <summary>
    /// Represents a call signature in an interface: (params): ReturnType or &lt;T&gt;(params): ReturnType
    /// Indicates the interface represents a callable type (function-like).
    /// </summary>
    public record CallSignature(
        List<TypeParameter>? TypeParams,
        List<TypeInfo> ParamTypes,
        TypeInfo ReturnType,
        int RequiredParams = -1,
        bool HasRestParam = false,
        List<string>? ParamNames = null
    ) : TypeInfo
    {
        public int MinArity => RequiredParams < 0 ? ParamTypes.Count : RequiredParams;
        public bool IsGeneric => TypeParams is { Count: > 0 };
        public override string ToString()
        {
            var genericPart = IsGeneric ? $"<{string.Join(", ", TypeParams!)}>" : "";
            return $"{genericPart}({RenderParams(ParamTypes, MinArity, HasRestParam)}): {ReturnType}";
        }
    }

    /// <summary>
    /// Represents a constructor signature in an interface: new (params): ReturnType or new &lt;T&gt;(params): ReturnType
    /// Indicates the interface represents a constructable type (class-like).
    /// </summary>
    public record ConstructorSignature(
        List<TypeParameter>? TypeParams,
        List<TypeInfo> ParamTypes,
        TypeInfo ReturnType,
        int RequiredParams = -1,
        bool HasRestParam = false,
        List<string>? ParamNames = null
    ) : TypeInfo
    {
        public int MinArity => RequiredParams < 0 ? ParamTypes.Count : RequiredParams;
        public bool IsGeneric => TypeParams is { Count: > 0 };
        public override string ToString()
        {
            var genericPart = IsGeneric ? $"<{string.Join(", ", TypeParams!)}>" : "";
            return $"new {genericPart}({RenderParams(ParamTypes, MinArity, HasRestParam)}): {ReturnType}";
        }
    }

    public record Interface(
        string Name,
        FrozenDictionary<string, TypeInfo> Members,
        FrozenSet<string> OptionalMembers,
        TypeInfo? StringIndexType = null,
        TypeInfo? NumberIndexType = null,
        TypeInfo? SymbolIndexType = null,
        FrozenSet<TypeInfo.Interface>? Extends = null,
        List<CallSignature>? CallSignatures = null,
        List<ConstructorSignature>? ConstructorSignatures = null,
        FrozenSet<string>? ReadonlyMembers = null,
        FrozenSet<string>? MethodMembers = null,
        FrozenDictionary<string, MemberAccessBrand>? MemberBrands = null,
        bool ReadonlyNumberIndex = false
    ) : TypeInfo
    {
        // Class-derived interface bases retain the exact source class for write access and
        // protected receiver checks. Public mapped projections deliberately omit this origin.
        internal TypeInfo? ClassOrigin { get; init; }
        internal bool HasFunctionTypeofFacet { get; init; }
        internal bool IsGlobalThisObject { get; init; }
        public bool ReadonlyStringIndex { get; init; }
        public bool ReadonlySymbolIndex { get; init; }
        internal FrozenDictionary<BindingSymbol, string>? SymbolMemberNames { get; init; }

        /// <summary>True when the member (own or inherited) was declared with method syntax —
        /// method members keep bivariant parameter relating under strictFunctionTypes.</summary>
        public bool IsMethodMember(string name)
        {
            if (MethodMembers?.Contains(name) == true) return true;
            if (Extends != null)
                foreach (var baseItf in Extends)
                    if (baseItf.IsMethodMember(name)) return true;
            return false;
        }

        public bool HasIndexSignature => StringIndexType != null || NumberIndexType != null || SymbolIndexType != null;
        public bool HasCallSignature => CallSignatures is { Count: > 0 };
        public bool HasConstructorSignature => ConstructorSignatures is { Count: > 0 };
        public bool IsCallable => HasCallSignature;
        public bool IsConstructable => HasConstructorSignature;

        /// <summary>
        /// Checks if a member is readonly.
        /// </summary>
        public bool IsMemberReadonly(string memberName)
        {
            if (Members.ContainsKey(memberName))
                return ReadonlyMembers?.Contains(memberName) == true;
            if (ReadonlyMembers?.Contains(memberName) == true) return true;
            if (Extends is null) return false;

            HashSet<Interface> visited = new(ReferenceEqualityComparer.Instance) { this };
            return Extends.Any(Visit);

            bool Visit(Interface current)
            {
                if (!visited.Add(current)) return false;
                if (current.Members.ContainsKey(memberName))
                    return current.ReadonlyMembers?.Contains(memberName) == true;
                return current.ReadonlyMembers?.Contains(memberName) == true ||
                    current.Extends?.Any(Visit) == true;
            }
        }

        /// <summary>
        /// Gets all members including inherited members from extended interfaces.
        /// </summary>
        public IEnumerable<KeyValuePair<string, TypeInfo>> GetAllMembers()
        {
            // Return own members first
            foreach (var member in Members)
            {
                yield return IsGlobalThisObject && member.Key == "globalThis"
                    ? new KeyValuePair<string, TypeInfo>(member.Key, this)
                    : member;
            }

            // Multiple bases can expose the same member, including a shared
            // ancestor reached both directly and through another base.
            if (Extends != null)
            {
                HashSet<string>? inherited = Extends.Count > 1 ? new(StringComparer.Ordinal) : null;
                foreach (var baseInterface in Extends)
                {
                    foreach (var member in baseInterface.GetAllMembers())
                    {
                        if (!Members.ContainsKey(member.Key) && (inherited is null || inherited.Add(member.Key)))
                        {
                            yield return member;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Gets all optional member names including inherited optional members.
        /// </summary>
        public IEnumerable<string> GetAllOptionalMembers()
        {
            foreach (var name in OptionalMembers)
            {
                yield return name;
            }

            if (Extends != null)
            {
                foreach (var baseInterface in Extends)
                {
                    foreach (var name in baseInterface.GetAllOptionalMembers())
                    {
                        if (!Members.ContainsKey(name))
                        {
                            yield return name;
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Gets all readonly member names including inherited readonly members.
        /// </summary>
        public IEnumerable<string> GetAllReadonlyMembers()
        {
            if (ReadonlyMembers != null)
            {
                foreach (var name in ReadonlyMembers)
                {
                    yield return name;
                }
            }

            if (Extends != null)
            {
                foreach (var baseInterface in Extends)
                {
                    foreach (var name in baseInterface.GetAllReadonlyMembers())
                    {
                        if (!Members.ContainsKey(name))
                        {
                            yield return name;
                        }
                    }
                }
            }
        }

        public override string ToString() => $"interface {Name}";

        [ThreadStatic] private static int _cacheKeyDepth;

        /// <summary>
        /// Structural fingerprint: two distinct same-named interfaces (e.g. module-scoped
        /// redeclarations) must not share a compatibility-cache entry. Nested interface
        /// references render name-only past depth 1 so recursive types terminate.
        /// </summary>
        internal override string CacheKey()
        {
            if (_cacheKeyDepth > 1) return $"interface {Name}";
            _cacheKeyDepth++;
            try
            {
                var parts = Members
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => $"{kv.Key}{(OptionalMembers.Contains(kv.Key) ? "?" : "")}:{kv.Value.CacheKey()}");
                var ext = Extends is null or { Count: 0 }
                    ? ""
                    : "+" + string.Join(",", Extends.Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal));
                var idx = $"{(StringIndexType is null ? "" : $"[s]:{StringIndexType.CacheKey()};")}{(NumberIndexType is null ? "" : $"[n]:{NumberIndexType.CacheKey()};")}";
                var sigs = $"{(CallSignatures is { Count: > 0 } cs ? "call:" + cs.Count : "")}{(ConstructorSignatures is { Count: > 0 } xs ? "ctor:" + xs.Count : "")}";
                return $"interface {Name}{{{string.Join(";", parts)}}}{idx}{sigs}{ext}";
            }
            finally { _cacheKeyDepth--; }
        }
    }

    public record Enum(string Name, FrozenDictionary<string, object> Members, EnumKind Kind, bool IsConst = false) : TypeInfo
    {
        // Different declarations and pre-registration snapshots can have the same display name.
        private static long _nextCacheId;
        private readonly long _cacheId = Interlocked.Increment(ref _nextCacheId);
        private readonly (FrozenDictionary<string, object> Source, string[] Names) _memberOrder;

        internal BindingSymbol? DeclarationBinding { get; init; }
        internal EnumFacet Facet { get; init; }
        internal string? MemberName { get; init; }
        internal bool IsScalar => Facet == EnumFacet.Scalar;
        internal bool HasSameDeclaration(Enum other) => _cacheId == other._cacheId ||
            DeclarationBinding is not null && ReferenceEquals(DeclarationBinding, other.DeclarationBinding);

        internal Enum(string name, Dictionary<string, object> members, EnumKind kind, bool isConst)
            : this(name, members.ToFrozenDictionary(), kind, isConst)
        {
            _memberOrder = (Members, members.Keys.ToArray());
        }

        public Dictionary<double, string> ReverseMembers
        {
            get
            {
                var reverse = new Dictionary<double, string>();
                // A caller-supplied FrozenDictionary has no declaration-order contract.
                IEnumerable<string> names = ReferenceEquals(_memberOrder.Source, Members)
                    ? _memberOrder.Names : Members.Keys;
                foreach (string name in names)
                {
                    if (Members[name] is double value)
                        reverse[value] = name;
                }
                return reverse;
            }
        }
        public override string ToString() => IsConst ? $"const enum {Name}" : $"enum {Name}";
        internal override string CacheKey() => MemberName is not null
            ? $"enum#{_cacheId}#member:{MemberName.Length}:{MemberName}"
            : IsScalar ? $"enum#{_cacheId}#value" : $"enum#{_cacheId}";
    }

    /// <summary>
    /// Represents a TypeScript namespace type.
    /// Contains types (classes, interfaces, enums, type aliases, nested namespaces)
    /// and values (functions, variables) declared within the namespace.
    /// </summary>
    public record Namespace(
        string Name,
        FrozenDictionary<string, TypeInfo> Types,   // Classes, interfaces, enums, nested namespaces
        FrozenDictionary<string, TypeInfo> Values,  // Functions, variables
        FrozenDictionary<string, BindingSymbol>? TypeBindings = null,
        FrozenDictionary<string, BindingSymbol>? ValueBindings = null
    ) : TypeInfo
    {
        // A type-only export has no runtime property. Its source may still have a
        // static value type for a query such as `typeof H.y` (null for a pure type).
        internal FrozenDictionary<string, TypeInfo?>? TypeOnlyExports { get; init; }

        internal bool IsTypeOnlyExport(string name) =>
            TypeOnlyExports?.ContainsKey(name) == true && !Values.ContainsKey(name);

        internal TypeInfo? GetTypeOfMember(string name)
        {
            if (Values.TryGetValue(name, out var value)) return value;
            if (TypeOnlyExports?.TryGetValue(name, out var queryType) == true) return queryType;
            return Types.GetValueOrDefault(name);
        }

        /// <summary>
        /// Gets a member by name, checking both types and values.
        /// </summary>
        public TypeInfo? GetMember(string name)
        {
            if (Types.TryGetValue(name, out var type)) return type;
            if (Values.TryGetValue(name, out var value)) return value;
            return null;
        }

        public BindingSymbol? GetTypeBinding(string name) =>
            TypeBindings?.GetValueOrDefault(name);

        public BindingSymbol? GetValueBinding(string name) =>
            ValueBindings?.GetValueOrDefault(name);

        public override string ToString() => $"namespace {Name}";
    }

    /// <summary>
    /// Represents an external .NET type mapped via @DotNetType decorator.
    /// Used for interop where TypeScript code declares shapes that map to existing .NET types.
    /// </summary>
    public record ExternalDotNetType(
        string TypeScriptName,    // The TypeScript class name
        string ClrTypeName,       // The full CLR type name (e.g., "System.Console")
        Type? ResolvedType,       // The actual .NET Type if resolved
        FrozenDictionary<string, TypeInfo> Methods,
        FrozenDictionary<string, TypeInfo> StaticMethods,
        FrozenDictionary<string, TypeInfo> Properties
    ) : TypeInfo
    {
        public override string ToString() => $"external {TypeScriptName} -> {ClrTypeName}";
    }

    /// <summary>
    /// Represents an instance of a class. ClassType can be either a regular Class,
    /// a MutableClass (during signature collection), or an InstantiatedGeneric (for generic class instances).
    /// </summary>
    public record Instance(TypeInfo ClassType) : TypeInfo
    {
        /// <summary>
        /// Gets the resolved class type, handling MutableClass resolution.
        /// If ClassType is a MutableClass, returns its frozen form if available, otherwise the MutableClass itself.
        /// </summary>
        public TypeInfo ResolvedClassType => ClassType switch
        {
            MutableClass mc => (TypeInfo?)mc.Frozen ?? mc,
            _ => ClassType
        };

        public override string ToString() => ClassType switch
        {
            Class c => c.Name,
            MutableClass mc => mc.Name,
            InstantiatedGeneric ig => ig.ToString(),
            _ => "instance"
        };

        // Instances of same-name classes from different declarations must not share cache
        // entries (see Class.CacheKey). MutableClass and its frozen form share one id, so a
        // mid-declaration instance keys identically to the final one.
        internal override string CacheKey() => ResolvedClassType switch
        {
            Class { Core.DeclarationId: not 0 and var id } => $"{ToString()}#{id}",
            MutableClass mc => $"{ToString()}#{mc.DeclarationId}",
            InstantiatedGeneric instantiated => instantiated.CacheKey(),
            _ => base.CacheKey(),
        };
    }

    /// <summary>
    /// Array type. IsReadonly indicates a readonly array (from const type parameters or readonly modifier).
    /// </summary>
    public record Array(TypeInfo ElementType, bool IsReadonly = false) : TypeInfo
    {
        public override string ToString()
        {
            var prefix = IsReadonly ? "readonly " : "";
            return ElementType is Union
                ? $"{prefix}({ElementType})[]"
                : $"{prefix}{ElementType}[]";
        }

        // Named interfaces render as name-only in ToString. Arrays of two same-named JSX.Element
        // interfaces from different factory namespaces must not share a compatibility-cache key.
        internal override string CacheKey() =>
            $"{(IsReadonly ? "readonly " : "")}{ElementType.CacheKey()}[]";

    }

    /// <summary>
    /// Represents the Map&lt;K, V&gt; built-in type for key-value collections.
    /// </summary>
    public record Map(TypeInfo KeyType, TypeInfo ValueType) : TypeInfo
    {
        public override string ToString() => $"Map<{KeyType}, {ValueType}>";
    }

    /// <summary>
    /// Represents the Set&lt;T&gt; built-in type for unique value collections.
    /// </summary>
    public record Set(TypeInfo ElementType) : TypeInfo
    {
        public override string ToString() => $"Set<{ElementType}>";
    }

    /// <summary>
    /// Represents an iterator type returned by keys(), values(), entries() methods.
    /// </summary>
    public record Iterator(TypeInfo ElementType) : TypeInfo
    {
        // A plain Iterator<T> or IterableIterator<T> describes a protocol,
        // not necessarily an instance of the built-in IteratorObject.
        internal bool IsProtocolOnly { get; init; }
        public override string ToString() => $"IterableIterator<{ElementType}>";
        internal override string CacheKey() => $"{(IsProtocolOnly ? "Iterator" : "IteratorObject")}<{ElementType.CacheKey()}>";
    }

    /// <summary>
    /// Represents the WeakMap&lt;K, V&gt; built-in type for weak key-value collections.
    /// Keys must be objects (not primitives). No size property, no iteration.
    /// </summary>
    public record WeakMap(TypeInfo KeyType, TypeInfo ValueType) : TypeInfo
    {
        public override string ToString() => $"WeakMap<{KeyType}, {ValueType}>";
    }

    /// <summary>
    /// Represents the WeakSet&lt;T&gt; built-in type for weak value collections.
    /// Values must be objects (not primitives). No size property, no iteration.
    /// </summary>
    public record WeakSet(TypeInfo ElementType) : TypeInfo
    {
        public override string ToString() => $"WeakSet<{ElementType}>";
    }

    /// <summary>
    /// Represents the WeakRef&lt;T&gt; built-in type for weak references.
    /// Target must be an object (not a primitive). Only method is deref().
    /// </summary>
    public record WeakRef(TypeInfo TargetType) : TypeInfo
    {
        public override string ToString() => $"WeakRef<{TargetType}>";
    }

    /// <summary>
    /// Represents the FinalizationRegistry built-in type.
    /// </summary>
    public record FinalizationRegistry(TypeInfo TargetType) : TypeInfo
    {
        public override string ToString() => $"FinalizationRegistry<{TargetType}>";
    }

    /// <summary>
    /// Tuple type. IsReadonly indicates a readonly tuple (from const type parameters or readonly modifier).
    /// </summary>
    public record Tuple(
        List<TupleElement> Elements,
        int RequiredCount,
        TypeInfo? RestElementType = null,  // Keep for trailing ...T[] syntax
        bool IsReadonly = false
    ) : TypeInfo
    {
        public int MinLength => RequiredCount;
        public int? MaxLength => HasSpread || RestElementType != null ? null : Elements.Count;
        public bool HasRest => RestElementType != null;
        public bool HasSpread => Elements.Any(e => e.Kind == TupleElementKind.Spread);
        public bool HasNames => Elements.Any(e => e.Name != null);

        // Helper to get concrete element types (excludes spreads)
        public IEnumerable<TypeInfo> ConcreteElementTypes =>
            Elements.Where(e => !e.IsSpread).Select(e => e.Type);

        // Legacy accessor for backwards compatibility during migration
        public List<TypeInfo> ElementTypes =>
            Elements.Select(e => e.Type).ToList();

        // Legacy accessor for names
        public List<string?> ElementNames =>
            Elements.Select(e => e.Name).ToList();

        public override string ToString()
        {
            var parts = Elements.Select(e => e.ToString()).ToList();
            if (RestElementType != null)
                parts.Add($"...{RestElementType}[]");
            var prefix = IsReadonly ? "readonly " : "";
            return $"{prefix}[{string.Join(", ", parts)}]";
        }

        /// <summary>
        /// Creates a tuple from a list of element types (all required, no names).
        /// Used for backwards compatibility during migration.
        /// </summary>
        public static Tuple FromTypes(List<TypeInfo> types, int requiredCount, TypeInfo? restType = null, List<string?>? names = null, bool isReadonly = false)
        {
            var elements = types.Select((t, i) => new TupleElement(
                t,
                i < requiredCount ? TupleElementKind.Required : TupleElementKind.Optional,
                names != null && i < names.Count ? names[i] : null
            )).ToList();
            return new Tuple(elements, requiredCount, restType, isReadonly);
        }
    }

    /// <summary>
    /// Record/object type. IsReadonly indicates a readonly record (from const type parameters or Readonly utility type).
    /// </summary>
    public record Record(
        FrozenDictionary<string, TypeInfo> Fields,
        TypeInfo? StringIndexType = null,
        TypeInfo? NumberIndexType = null,
        TypeInfo? SymbolIndexType = null,
        FrozenSet<string>? OptionalFields = null,
        bool IsReadonly = false,
        FrozenSet<string>? GetterOnlyFields = null,
        List<CallSignature>? CallSignatures = null,
        List<ConstructorSignature>? ConstructorSignatures = null,
        FrozenSet<string>? MethodMembers = null,
        FrozenSet<string>? ReadonlyFields = null
    ) : TypeInfo
    {
        // A symbol index gives the aggregate value type. A known symbol can
        // select a more precise value, keyed by declaration even if shadowed.
        internal FrozenDictionary<BindingSymbol, TypeInfo>? SymbolFields { get; init; }

        /// <summary>True when the field was declared with method syntax (`m(x): T`), which keeps
        /// bivariant parameter relating under strictFunctionTypes (tsc's method exemption).</summary>
        public bool IsMethodMember(string name) => MethodMembers?.Contains(name) ?? false;
        public bool HasIndexSignature => StringIndexType != null || NumberIndexType != null || SymbolIndexType != null;

        /// <summary>True when this object type has at least one call signature (`{ (x): T }`).</summary>
        public bool HasCallSignature => CallSignatures is { Count: > 0 };

        /// <summary>True when this object type has at least one construct signature (`{ new (x): T }`).</summary>
        public bool HasConstructorSignature => ConstructorSignatures is { Count: > 0 };

        /// <summary>An object type with a call signature is callable, like a callable interface.</summary>
        public bool IsCallable => HasCallSignature;

        /// <summary>An object type with a construct signature is constructable.</summary>
        public bool IsConstructable => HasConstructorSignature;

        /// <summary>
        /// Checks if a field is optional.
        /// </summary>
        public bool IsFieldOptional(string name) => OptionalFields?.Contains(name) ?? false;

        public bool IsFieldReadonly(string name) => IsReadonly || (ReadonlyFields?.Contains(name) ?? false);

        /// <summary>
        /// Checks if a field is defined by a getter with no corresponding setter.
        /// </summary>
        public bool IsGetterOnly(string name) => GetterOnlyFields?.Contains(name) ?? false;

        public override string ToString() => Render(static type => type.ToString());

        internal override string CacheKey()
        {
            if (!Fields.Values.Any(static type => type is Interface))
                return Render(static type => type.CacheKey());

            // Write each distinct interface fingerprint once. Layout references are
            // structural so equivalent interface snapshots also produce the same key.
            Dictionary<Interface, string> references = new(ReferenceEqualityComparer.Instance);
            Dictionary<string, string> labels = new(StringComparer.Ordinal);
            List<string> fingerprints = [];
            string RenderField(TypeInfo type)
            {
                if (type is not Interface iface) return type.CacheKey();
                if (references.TryGetValue(iface, out string? label)) return label;

                string fingerprint = iface.CacheKey();
                if (!labels.TryGetValue(fingerprint, out label))
                {
                    label = $"interface#{fingerprints.Count}";
                    labels.Add(fingerprint, label);
                    fingerprints.Add(fingerprint);
                }
                references.Add(iface, label);
                return label;
            }

            var key = new StringBuilder(Render(RenderField));
            foreach (string fingerprint in fingerprints)
                key.Append('#').Append(fingerprint.Length).Append(':').Append(fingerprint);
            return key.ToString();
        }

        private string Render(Func<TypeInfo, string> renderType)
        {
            var prefix = IsReadonly ? "readonly " : "";
            // Method-ness must be rendered: under strictFunctionTypes a method member and a
            // property member of the same function type differ in assignability.
            var parts = Fields.Select(f =>
                $"{(ReadonlyFields?.Contains(f.Key) == true ? "readonly " : "")}{f.Key}{(IsMethodMember(f.Key) ? "#m" : "")}{(IsFieldOptional(f.Key) ? "?" : "")}: {renderType(f.Value)}").ToList();
            if (CallSignatures != null) parts.InsertRange(0, CallSignatures.Select(renderType));
            if (ConstructorSignatures != null) parts.InsertRange(0, ConstructorSignatures.Select(renderType));
            if (StringIndexType != null) parts.Add($"[x: string]: {renderType(StringIndexType)}");
            if (NumberIndexType != null) parts.Add($"[x: number]: {renderType(NumberIndexType)}");
            if (SymbolIndexType != null) parts.Add($"[x: symbol]: {renderType(SymbolIndexType)}");
            return $"{prefix}{{ {string.Join(", ", parts)} }}";
        }

    }
    
    public record Void() : TypeInfo
    {
        public static readonly Void Shared = new();

        public override string ToString() => "void";
    }

    public record Any() : TypeInfo
    {
        public static readonly Any Shared = new();

        public override string ToString() => "any";
    }

    /// <summary>
    /// Sentinel type used during return type inference. Never stored permanently.
    /// </summary>
    public record Inferred() : TypeInfo
    {
        public static readonly Inferred Shared = new();

        public override string ToString() => "<inferred>";
    }

    public record Null() : TypeInfo
    {
        public static readonly Null Shared = new();

        public override string ToString() => "null";
    }

    public record Undefined() : TypeInfo
    {
        public static readonly Undefined Shared = new();

        public override string ToString() => "undefined";
    }

    public record Unknown() : TypeInfo
    {
        public static readonly Unknown Shared = new();

        public override string ToString() => "unknown";
    }

    public record Never() : TypeInfo
    {
        public static readonly Never Shared = new();

        public override string ToString() => "never";
    }

    public record Symbol() : TypeInfo
    {
        public static readonly Symbol Shared = new();

        public override string ToString() => "symbol";
    }

    /// <summary>
    /// Represents a unique symbol type tied to a specific const declaration.
    /// Each declaration creates a nominally distinct type.
    /// </summary>
    /// <param name="DeclarationId">Unique identifier (variable name or "Symbol.iterator" etc.)</param>
    /// <param name="DisplayName">For error messages (e.g., "typeof KEY")</param>
    public record UniqueSymbol(string DeclarationId, string? DisplayName = null) : TypeInfo
    {
        internal BindingSymbol? DeclarationBinding { get; init; }
        public override string ToString() => DisplayName ?? "unique symbol";
    }

    public record BigInt() : TypeInfo
    {
        public static readonly BigInt Shared = new();

        public override string ToString() => "bigint";
    }

    /// <summary>
    /// The TypeScript 'object' type - any non-primitive value.
    /// Excludes: string, number, boolean, bigint, symbol, null, undefined.
    /// Includes: arrays, functions, class instances, records, Map/Set, etc.
    /// </summary>
    public record Object() : TypeInfo
    {
        public static readonly Object Shared = new();

        public override string ToString() => "object";
    }

    /// <summary>String type - represents the TypeScript string primitive.</summary>
    public record String() : TypeInfo
    {
        public static readonly String Shared = new();

        public override string ToString() => "string";
    }

    public record Date() : TypeInfo
    {
        public static readonly Date Shared = new();

        public override string ToString() => "Date";
    }

    public record RegExp() : TypeInfo
    {
        public static readonly RegExp Shared = new();

        public override string ToString() => "RegExp";
    }

    /// <summary>
    /// Represents an Error type (Error, TypeError, RangeError, etc.).
    /// All error types share the same structure: name, message, stack properties.
    /// </summary>
    /// <param name="Name">The specific error type name (e.g., "Error", "TypeError")</param>
    public record Error(string Name = "Error") : TypeInfo
    {
        public override string ToString() => Name;
    }

    /// <summary>
    /// Represents a Promise type (Promise&lt;T&gt;).
    /// Promise types automatically flatten - Promise&lt;Promise&lt;T&gt;&gt; becomes Promise&lt;T&gt;.
    /// </summary>
    public record Promise(TypeInfo ValueType) : TypeInfo
    {
        public override string ToString() => $"Promise<{ValueType}>";
    }

    /// <summary>
    /// Represents a Timeout handle returned by setTimeout().
    /// Used for clearTimeout() cancellation and ref()/unref() chaining.
    /// </summary>
    public record Timeout() : TypeInfo
    {
        public static readonly Timeout Shared = new();

        public override string ToString() => "Timeout";
    }

    /// <summary>
    /// Represents a Buffer type for binary data handling.
    /// Node.js-compatible Buffer class for working with binary data.
    /// </summary>
    public record Buffer() : TypeInfo
    {
        public static readonly Buffer Shared = new();

        public override string ToString() => "Buffer";
    }

    /// <summary>
    /// Represents a Node.js-compatible EventEmitter type.
    /// EventEmitter is the foundation for event-driven programming in Node.js.
    /// </summary>
    public record EventEmitter() : TypeInfo
    {
        public static readonly EventEmitter Shared = new();

        public override string ToString() => "EventEmitter";
    }

    /// <summary>
    /// Represents the AbortController type.
    /// </summary>
    public record AbortController() : TypeInfo
    {
        public static readonly AbortController Shared = new();

        public override string ToString() => "AbortController";
    }

    /// <summary>
    /// Represents the AbortSignal type.
    /// </summary>
    public record AbortSignal() : TypeInfo
    {
        public static readonly AbortSignal Shared = new();

        public override string ToString() => "AbortSignal";
    }

    /// <summary>
    /// Represents a Worker type from the worker_threads module.
    /// Workers execute TypeScript code in separate threads with message passing.
    /// </summary>
    public record Worker() : TypeInfo
    {
        public static readonly Worker Shared = new();

        public override string ToString() => "Worker";
    }

    /// <summary>
    /// Represents a MessagePort type for bidirectional communication.
    /// </summary>
    public record MessagePort() : TypeInfo
    {
        public static readonly MessagePort Shared = new();

        public override string ToString() => "MessagePort";
    }

    /// <summary>
    /// Represents a MessageChannel type containing two connected ports.
    /// </summary>
    public record MessageChannel() : TypeInfo
    {
        public static readonly MessageChannel Shared = new();

        public override string ToString() => "MessageChannel";
    }

    /// <summary>
    /// Represents a SharedArrayBuffer type for shared memory across threads.
    /// Unlike ArrayBuffer, SharedArrayBuffer is shared by reference across threads.
    /// </summary>
    /// <param name="ByteLength">Optional fixed byte length if known at compile time.</param>
    public record SharedArrayBuffer(int? ByteLength = null) : TypeInfo
    {
        public override string ToString() => ByteLength.HasValue
            ? $"SharedArrayBuffer({ByteLength})"
            : "SharedArrayBuffer";
    }

    /// <summary>
    /// Represents an ArrayBuffer type for binary data storage.
    /// ArrayBuffer provides fixed-length raw binary data buffer for single-threaded use.
    /// </summary>
    /// <param name="ByteLength">Optional fixed byte length if known at compile time.</param>
    public record ArrayBuffer(int? ByteLength = null) : TypeInfo
    {
        public override string ToString() => ByteLength.HasValue
            ? $"ArrayBuffer({ByteLength})"
            : "ArrayBuffer";
    }

    /// <summary>
    /// Represents a DataView type for reading/writing binary data with explicit endianness control.
    /// </summary>
    /// <param name="ByteLength">Optional fixed byte length if known at compile time.</param>
    /// <param name="ByteOffset">Optional byte offset if known at compile time.</param>
    public record DataView(int? ByteLength = null, int? ByteOffset = null) : TypeInfo
    {
        public override string ToString() => "DataView";
    }

    /// <summary>
    /// Represents the Atomics global object for atomic operations.
    /// </summary>
    public record AtomicsNamespace() : TypeInfo
    {
        public static readonly AtomicsNamespace Shared = new();

        public override string ToString() => "typeof Atomics";
    }

    /// <summary>
    /// Represents a TypedArray type with specific element type.
    /// </summary>
    /// <param name="ElementType">The element type name (e.g., "Int32", "Float64").</param>
    /// <param name="IsShared">Whether the view is backed by a SharedArrayBuffer.</param>
    public record TypedArray(string ElementType, bool IsShared = false) : TypeInfo
    {
        // Only the captured library constructor attaches these semantic facets.
        // They do not turn declared interface receivers into packed CLR carriers.
        internal TypeInfo? DeclaredDefinition { get; init; }
        internal TypeInfo? BufferType { get; init; }
        public override string ToString() => $"{ElementType}Array";
        internal override string CacheKey() => BufferType is null ? ToString()
            : $"{ElementType}Array<{BufferType.CacheKey()}>";
    }

    /// <summary>
    /// Represents a module namespace type returned by dynamic import.
    /// Contains the exported members and optional default export.
    /// Used for typeof import('./path') type inference.
    /// </summary>
    /// <param name="ModulePath">The resolved absolute path of the module</param>
    /// <param name="Exports">Named exports from the module</param>
    /// <param name="DefaultExport">Default export type, if present</param>
    public record Module(
        string ModulePath,
        FrozenDictionary<string, TypeInfo> Exports,
        TypeInfo? DefaultExport = null
    ) : TypeInfo
    {
        public override string ToString() => $"typeof import('{System.IO.Path.GetFileName(ModulePath)}')";
    }

    /// <summary>
    /// Represents a Generator type (Generator&lt;T&gt;).
    /// Generator functions return Generator objects that yield values of type T.
    /// </summary>
    public record Generator(TypeInfo YieldType) : TypeInfo
    {
        public TypeInfo ReturnType { get; init; } = Any.Shared;
        public TypeInfo NextType { get; init; } = Unknown.Shared;
        public override string ToString() => ReturnType is Any
            ? $"Generator<{YieldType}>" : $"Generator<{YieldType}, {ReturnType}>";
    }

    /// <summary>
    /// Represents an AsyncGenerator type (AsyncGenerator&lt;T&gt;).
    /// Async generator functions return AsyncGenerator objects that yield values of type T asynchronously.
    /// </summary>
    public record AsyncGenerator(TypeInfo YieldType) : TypeInfo
    {
        public TypeInfo ReturnType { get; init; } = Any.Shared;
        public TypeInfo NextType { get; init; } = Unknown.Shared;
        public override string ToString() => ReturnType is Any
            ? $"AsyncGenerator<{YieldType}>" : $"AsyncGenerator<{YieldType}, {ReturnType}>";
    }

    /// <summary>
    /// Represents an AsyncIterable type (AsyncIterable&lt;T&gt;).
    /// Used for objects that implement the async iterable protocol via Symbol.asyncIterator,
    /// such as the result of timers/promises setInterval(). Consumed by `for await...of`.
    /// </summary>
    public record AsyncIterable(TypeInfo ElementType) : TypeInfo
    {
        public override string ToString() => $"AsyncIterable<{ElementType}>";
    }

    /// <summary>
    /// Represents the async iterator-protocol type — an object exposing <c>next(): Promise&lt;IteratorResult&lt;T&gt;&gt;</c>.
    /// <c>AsyncIterator&lt;T&gt;</c> and <c>AsyncIterableIterator&lt;T&gt;</c> both collapse onto this record,
    /// exactly as the sync <see cref="Iterator"/> record carries both <c>Iterator&lt;T&gt;</c> and
    /// <c>IterableIterator&lt;T&gt;</c>. Kept distinct from <see cref="AsyncIterable"/> (which only exposes
    /// <c>[Symbol.asyncIterator]</c>) so the two annotations are not interchangeable (#483).
    /// </summary>
    public record AsyncIterator(TypeInfo ElementType) : TypeInfo
    {
        public override string ToString() => $"AsyncIterableIterator<{ElementType}>";
    }

    /// <summary>
    /// Represents the sync Iterable&lt;T&gt; type — an object exposing <c>[Symbol.iterator](): Iterator&lt;T&gt;</c>.
    /// This is the supertype of arrays, sets, maps, strings, generators and the dedicated iterator record;
    /// it is what <c>for...of</c>, spread and <c>yield*</c> consume. Modeled nominally (parallel to
    /// <see cref="AsyncIterable"/>) so an <c>Iterable&lt;T&gt;</c> annotation/parameter is element-typed
    /// rather than degrading to <c>any</c>, and so structural object types can be related to it (#485).
    /// </summary>
    public record Iterable(TypeInfo ElementType) : TypeInfo
    {
        public override string ToString() => $"Iterable<{ElementType}>";
    }

    public record StringLiteral(string Value) : TypeInfo
    {
        public override string ToString() => $"\"{Value}\"";
    }

    public record NumberLiteral(double Value) : TypeInfo
    {
        public override string ToString() => Value.ToString();
    }

    public record BooleanLiteral(bool Value) : TypeInfo
    {
        public override string ToString() => Value ? "true" : "false";
    }

    /// <summary>
    /// A bigint literal type (<c>1n</c>). Distinct literal values are distinct types
    /// (<c>1n</c> vs <c>2n</c>); widens to <see cref="BigInt"/>.
    /// </summary>
    public record BigIntLiteral(System.Numerics.BigInteger Value) : TypeInfo
    {
        public override string ToString() => $"{Value}n";
    }

    /// <summary>
    /// Represents a template literal type pattern: `prefix${Type}suffix`
    /// </summary>
    /// <param name="Strings">Static string parts (n+1 elements for n interpolations)</param>
    /// <param name="InterpolatedTypes">Type slots between static parts (n elements)</param>
    public record TemplateLiteralType(List<string> Strings, List<TypeInfo> InterpolatedTypes) : TypeInfo
    {
        public override string ToString()
        {
            var sb = new StringBuilder("`");
            for (int i = 0; i < InterpolatedTypes.Count; i++)
            {
                sb.Append(Strings[i]);
                sb.Append("${");
                sb.Append(InterpolatedTypes[i]);
                sb.Append('}');
            }
            sb.Append(Strings[^1]);
            sb.Append('`');
            return sb.ToString();
        }
    }

    /// <summary>
    /// Represents an unevaluated intrinsic string type (e.g., Uppercase&lt;T&gt; where T is unresolved)
    /// </summary>
    public record IntrinsicStringType(StringManipulation Operation, TypeInfo Inner) : TypeInfo
    {
        public override string ToString() => $"{Operation}<{Inner}>";
    }

    public record Union(List<TypeInfo> Types) : TypeInfo
    {
        // Cached flattened types to avoid repeated computation
        private List<TypeInfo>? _flattenedTypes;

        public List<TypeInfo> FlattenedTypes => _flattenedTypes ??= Types
            .SelectMany(t => t is Union u ? u.FlattenedTypes : [t])
            .Distinct(TypeInfoEqualityComparer.Instance)
            .ToList();

        // Cache these boolean properties since they depend on FlattenedTypes
        private bool? _containsNull;
        private bool? _containsUndefined;

        public bool ContainsNull => _containsNull ??= FlattenedTypes.Any(t => t is Null);

        public bool ContainsUndefined => _containsUndefined ??= FlattenedTypes.Any(t => t is Undefined);

        public override string ToString() => string.Join(" | ", FlattenedTypes);

        internal override string CacheKey() =>
            string.Join(" | ", FlattenedTypes.Select(type => type.CacheKey()));

    }

    /// <summary>
    /// Represents an intersection type (A &amp; B). A value of this type must satisfy ALL constituent types.
    /// </summary>
    /// <remarks>
    /// Intersection types combine multiple types into one:
    /// - For objects: merges all properties from all types
    /// - For primitives: conflicting primitives produce 'never' (e.g., string &amp; number = never)
    /// - never &amp; T = never, any &amp; T = any, unknown &amp; T = T
    /// </remarks>
    public record Intersection(List<TypeInfo> Types) : TypeInfo
    {
        // Cached flattened types to avoid repeated computation
        private List<TypeInfo>? _flattenedTypes;

        /// <summary>
        /// Returns a flattened list of all intersected types, collapsing nested intersections.
        /// Applies simplification: never absorbs all, any absorbs all, unknown is removed (identity).
        /// </summary>
        public List<TypeInfo> FlattenedTypes
        {
            get
            {
                if (_flattenedTypes != null) return _flattenedTypes;

                var flattened = Types
                    .SelectMany(t => t is Intersection i ? i.FlattenedTypes : [t])
                    .Distinct(TypeInfoEqualityComparer.Instance)
                    .ToList();

                // never absorbs everything in intersection
                if (flattened.Any(t => t is Never))
                    return _flattenedTypes = [Never.Shared];

                // any absorbs in intersection
                if (flattened.Any(t => t is Any))
                    return _flattenedTypes = [Any.Shared];

                // unknown is identity element - remove it
                flattened = flattened.Where(t => t is not Unknown).ToList();
                if (flattened.Count == 0)
                    return _flattenedTypes = [Unknown.Shared];

                return _flattenedTypes = flattened;
            }
        }

        public override string ToString() => string.Join(" & ", FlattenedTypes);

    }

    // Type parameter placeholder (T in <T>)
    /// <summary>
    /// Represents a type parameter in a generic declaration.
    /// </summary>
    /// <param name="Name">The name of the type parameter (e.g., "T").</param>
    /// <param name="Constraint">Optional constraint type (from extends clause).</param>
    /// <param name="Default">Optional default type (from = clause).</param>
    /// <param name="IsConst">Whether this is a const type parameter (TypeScript 5.0+ feature).</param>
    /// <param name="Variance">Variance annotation (in, out, in out) for TypeScript 4.7+ variance modifiers.</param>
    /// <summary>
    /// Type parameter in generic declarations. IsConst indicates a const type parameter
    /// (TypeScript 5.0+ feature) that preserves literal types during inference.
    /// Variance indicates explicit variance annotation (TypeScript 4.7+ feature).
    /// </summary>
    public record TypeParameter(
        string Name,
        TypeInfo? Constraint = null,
        TypeInfo? Default = null,
        bool IsConst = false,
        TypeParameterVariance Variance = TypeParameterVariance.Invariant
    ) : TypeInfo
    {
        public override string ToString()
        {
            var variance = Variance switch
            {
                TypeParameterVariance.Out => "out ",
                TypeParameterVariance.In => "in ",
                TypeParameterVariance.InOut => "in out ",
                _ => ""
            };
            var constMod = IsConst ? "const " : "";
            var result = $"{variance}{constMod}{Name}";
            if (Constraint != null) result += $" extends {Constraint}";
            if (Default != null) result += $" = {Default}";
            return result;
        }
    }

    /// <summary>
    /// Generic function type with optional explicit this type annotation.
    /// ParamNames stores parameter names for type predicate resolution.
    /// </summary>
    public record GenericFunction(
        List<TypeParameter> TypeParams,
        List<TypeInfo> ParamTypes,
        TypeInfo ReturnType,
        int RequiredParams = -1,
        bool HasRestParam = false,
        TypeInfo? ThisType = null,
        List<string>? ParamNames = null
    ) : TypeInfo
    {
        public CallSignature? WrittenCallSignature { get; init; }
        public int MinArity => RequiredParams < 0 ? ParamTypes.Count : RequiredParams;
        public override string ToString() =>
            ThisType != null
                ? $"<{string.Join(", ", TypeParams)}>(this: {ThisType}, {RenderParams(ParamTypes, MinArity, HasRestParam)}) => {ReturnType}"
                : $"<{string.Join(", ", TypeParams)}>({RenderParams(ParamTypes, MinArity, HasRestParam)}) => {ReturnType}";
    }

    // Generic class (not yet instantiated)
    public record GenericClass(ClassMetadataCore Core, List<TypeParameter> TypeParams) : TypeInfo
    {
        // Delegating properties for backward compatibility
        public string Name => Core.Name;
        public TypeInfo? Superclass => Core.Superclass;
        public FrozenDictionary<string, TypeInfo> Methods => Core.Methods;
        public FrozenDictionary<string, TypeInfo> StaticMethods => Core.StaticMethods;
        public FrozenDictionary<string, TypeInfo> StaticProperties => Core.StaticProperties;
        public FrozenDictionary<string, AccessModifier> MethodAccess => Core.MethodAccess;
        public FrozenDictionary<string, AccessModifier> StaticMethodAccess => Core.StaticMethodAccessMap;
        public FrozenDictionary<string, AccessModifier> FieldAccess => Core.FieldAccess;
        public FrozenDictionary<string, AccessModifier> StaticFieldAccess => Core.StaticFieldAccessMap;
        public FrozenSet<string> ReadonlyFields => Core.ReadonlyFields;
        public FrozenDictionary<string, TypeInfo> Getters => Core.Getters;
        public FrozenDictionary<string, TypeInfo> Setters => Core.Setters;
        public FrozenDictionary<string, TypeInfo> FieldTypes => Core.FieldTypes;
        public bool IsAbstract => Core.IsAbstract;
        public FrozenSet<string>? AbstractMethods => Core.AbstractMethods;
        public FrozenSet<string>? AbstractGetters => Core.AbstractGetters;
        public FrozenSet<string>? AbstractSetters => Core.AbstractSetters;
        public FrozenDictionary<string, TypeInfo>? PrivateFields => Core.PrivateFields;
        public FrozenDictionary<string, TypeInfo>? PrivateMethods => Core.PrivateMethods;
        public FrozenDictionary<string, TypeInfo>? StaticPrivateFields => Core.StaticPrivateFields;
        public FrozenDictionary<string, TypeInfo>? StaticPrivateMethods => Core.StaticPrivateMethods;
        public TypeInfo? StringIndexType => Core.StringIndexType;
        public TypeInfo? NumberIndexType => Core.NumberIndexType;
        public TypeInfo? SymbolIndexType => Core.SymbolIndexType;
        public bool HasIndexSignature => Core.HasIndexSignature;

        // Computed properties delegate to Core
        public FrozenSet<string> AbstractMethodSet => Core.AbstractMethodSet;
        public FrozenSet<string> AbstractGetterSet => Core.AbstractGetterSet;
        public FrozenSet<string> AbstractSetterSet => Core.AbstractSetterSet;
        public FrozenDictionary<string, TypeInfo> PrivateFieldTypes => Core.PrivateFieldTypes;
        public FrozenDictionary<string, TypeInfo> PrivateMethodTypes => Core.PrivateMethodTypes;
        public FrozenDictionary<string, TypeInfo> StaticPrivateFieldTypes => Core.StaticPrivateFieldTypes;
        public FrozenDictionary<string, TypeInfo> StaticPrivateMethodTypes => Core.StaticPrivateMethodTypes;

        public override string ToString() => IsAbstract
            ? $"abstract class {Name}<{string.Join(", ", TypeParams)}>"
            : $"class {Name}<{string.Join(", ", TypeParams)}>";

        internal override string CacheKey() =>
            Core.DeclarationId != 0 ? $"{ToString()}#{Core.DeclarationId}" : base.CacheKey();
    }

    // Generic interface (not yet instantiated)
    public record GenericInterface(
        string Name,
        List<TypeParameter> TypeParams,
        FrozenDictionary<string, TypeInfo> Members,
        FrozenSet<string> OptionalMembers,
        TypeInfo? StringIndexType = null,
        TypeInfo? NumberIndexType = null,
        TypeInfo? SymbolIndexType = null,
        FrozenSet<TypeInfo.Interface>? Extends = null,
        List<CallSignature>? CallSignatures = null,
        List<ConstructorSignature>? ConstructorSignatures = null,
        FrozenSet<string>? ReadonlyMembers = null,
        FrozenSet<string>? MethodMembers = null,
        bool ReadonlyNumberIndex = false
    ) : TypeInfo
    {
        public bool ReadonlyStringIndex { get; init; }
        public bool ReadonlySymbolIndex { get; init; }
        internal FrozenDictionary<BindingSymbol, string>? SymbolMemberNames { get; init; }

        public bool HasIndexSignature => StringIndexType != null || NumberIndexType != null || SymbolIndexType != null;
        public bool HasCallSignature => CallSignatures is { Count: > 0 };
        public bool HasConstructorSignature => ConstructorSignatures is { Count: > 0 };
        public bool IsCallable => HasCallSignature;
        public bool IsConstructable => HasConstructorSignature;

        /// <summary>
        /// Checks if a member is readonly.
        /// </summary>
        public bool IsMemberReadonly(string memberName) => ReadonlyMembers?.Contains(memberName) ?? false;

        public override string ToString() => $"interface {Name}<{string.Join(", ", TypeParams)}>";
    }

    // Instantiated generic type (e.g., Box<number>)
    public record InstantiatedGeneric(
        TypeInfo GenericDefinition,
        List<TypeInfo> TypeArguments
    ) : TypeInfo
    {
        public override string ToString()
        {
            var baseName = GenericDefinition switch
            {
                GenericClass gc => gc.Name,
                GenericInterface gi => gi.Name,
                GenericFunction => "Function",
                _ => "Generic"
            };
            return $"{baseName}<{string.Join(", ", TypeArguments)}>";
        }

        internal override string CacheKey() =>
            $"{GenericDefinition.CacheKey()}<{string.Join(", ", TypeArguments.Select(argument => argument.CacheKey()))}>";
    }

    /// <summary>
    /// Represents the keyof T type operator, which extracts property keys as a union of string literals.
    /// For example: keyof { name: string; age: number } = "name" | "age"
    /// </summary>
    public record KeyOf(TypeInfo SourceType) : TypeInfo
    {
        public override string ToString() => $"keyof {SourceType}";
    }

    /// <summary>
    /// Represents typeof in type position: typeof someVariable
    /// Extracts the static type of a value/variable at compile time.
    /// Path can include property access (obj.prop) and index access (arr[0], obj["key"]).
    /// </summary>
    public record TypeOf(string Path) : TypeInfo
    {
        public override string ToString() => $"typeof {Path}";
    }

    /// <summary>
    /// Represents a mapped type: { [K in Constraint]: ValueType } with optional modifiers and key remapping.
    /// Lazy evaluation: this type is not expanded until needed for compatibility checks or property access.
    /// </summary>
    /// <param name="ParameterName">The iteration variable name (e.g., K in [K in keyof T])</param>
    /// <param name="Constraint">The type to iterate over (e.g., keyof T or a union of string literals)</param>
    /// <param name="ValueType">The value type for each property (can reference K via indexed access)</param>
    /// <param name="Modifiers">+/- readonly and +/- optional modifiers</param>
    /// <param name="AsClause">Optional key remapping clause (e.g., K as Uppercase&lt;K&gt;)</param>
    public record MappedType(
        string ParameterName,
        TypeInfo Constraint,
        TypeInfo ValueType,
        MappedTypeModifiers Modifiers = MappedTypeModifiers.None,
        TypeInfo? AsClause = null
    ) : TypeInfo
    {
        public override string ToString()
        {
            var readonlyMod = Modifiers.HasFlag(MappedTypeModifiers.AddReadonly) ? "+readonly "
                            : Modifiers.HasFlag(MappedTypeModifiers.RemoveReadonly) ? "-readonly "
                            : "";
            var optionalMod = Modifiers.HasFlag(MappedTypeModifiers.AddOptional) ? "+?"
                            : Modifiers.HasFlag(MappedTypeModifiers.RemoveOptional) ? "-?"
                            : "";
            var asStr = AsClause != null ? $" as {AsClause}" : "";
            return $"{{ {readonlyMod}[{ParameterName} in {Constraint}{asStr}]{optionalMod}: {ValueType} }}";
        }
    }

    /// <summary>
    /// Represents an indexed access type: T[K] where T is an object type and K is a key type.
    /// For example: Person["name"] = string (if Person has name: string)
    /// </summary>
    public record IndexedAccess(TypeInfo ObjectType, TypeInfo IndexType) : TypeInfo
    {
        public override string ToString() => $"{ObjectType}[{IndexType}]";
    }

    /// <summary>
    /// Represents a conditional type: T extends U ? X : Y
    /// Conditional types are evaluated lazily, distributing over union types.
    /// </summary>
    /// <param name="CheckType">The type being checked (T in T extends U ? X : Y)</param>
    /// <param name="ExtendsType">The constraint type (U)</param>
    /// <param name="TrueType">The type if T extends U (X)</param>
    /// <param name="FalseType">The type if T does not extend U (Y)</param>
    public record ConditionalType(
        TypeInfo CheckType,
        TypeInfo ExtendsType,
        TypeInfo TrueType,
        TypeInfo FalseType
    ) : TypeInfo
    {
        /// <summary>
        /// Whether the conditional distributes over unions. Fixed at the DECLARATION (true iff the
        /// declared check type is a naked type parameter) and preserved across substitution:
        /// <c>Foo&lt;T &amp; U&gt;</c> where <c>type Foo&lt;X&gt; = X extends string ? ... </c> stays
        /// distributive even though the instantiated check type is an intersection, while a
        /// textually identical inline <c>T &amp; U extends string ? ...</c> is not. tsc treats the
        /// two as DIFFERENT types (conditionalTypes1 f32), so the flag participates in CacheKey.
        /// </summary>
        public bool IsDistributive { get; init; } = CheckType is TypeParameter;

        public override string ToString() =>
            $"{CheckType} extends {ExtendsType} ? {TrueType} : {FalseType}";

        // Only mark the key when the flag diverges from what the rendering implies, so
        // pre-existing cache keys stay stable for the common case.
        internal override string CacheKey() =>
            IsDistributive == (CheckType is TypeParameter) ? ToString() : $"{ToString()}@nondist";
    }

    /// <summary>
    /// Represents an inferred type parameter in a conditional type's extends clause.
    /// Used for pattern matching: T extends Array&lt;infer U&gt; ? U : T
    /// </summary>
    /// <param name="Name">The name of the inferred type parameter (e.g., "U")</param>
    /// <param name="Constraint">Optional constraint (<c>infer U extends C</c>): after a structural
    /// match, the inferred type must satisfy it or the conditional takes its false branch.</param>
    public record InferredTypeParameter(string Name, TypeInfo? Constraint = null) : TypeInfo
    {
        internal string? IntrinsicDisplayName { get; init; }
        internal string DisplayName => IntrinsicDisplayName ?? Name;
        // Constraint must participate in ToString: CacheKey/TypeInfoEqualityComparer compare via
        // ToString, and `infer U extends string` vs `infer U extends number` must not collide.
        public override string ToString() =>
            Constraint is null ? $"infer {DisplayName}" : $"infer {DisplayName} extends {Constraint}";
    }

    /// <summary>
    /// Represents a deferred reference to a recursive type alias.
    /// Expansion is deferred to avoid infinite recursion during parsing.
    /// </summary>
    /// <param name="AliasName">The name of the type alias being referenced.</param>
    /// <param name="TypeArguments">Optional type arguments for generic recursive aliases.</param>
    public record RecursiveTypeAlias(
        string AliasName,
        List<TypeInfo>? TypeArguments = null
    ) : TypeInfo
    {
        public override string ToString() => TypeArguments is { Count: > 0 }
            ? $"{AliasName}<{string.Join(", ", TypeArguments)}>"
            : AliasName;
    }
}

public class TypeInfoEqualityComparer : IEqualityComparer<TypeInfo>
{
    public static readonly TypeInfoEqualityComparer Instance = new();
    public bool Equals(TypeInfo? x, TypeInfo? y) => x?.CacheKey() == y?.CacheKey();
    public int GetHashCode(TypeInfo obj) => obj.CacheKey().GetHashCode();
}
