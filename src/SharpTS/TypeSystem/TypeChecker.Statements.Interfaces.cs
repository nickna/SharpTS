using System.Collections.Frozen;
using SharpTS.Parsing;
using SharpTS.Runtime.BuiltIns;
using SharpTS.TypeSystem.Exceptions;

namespace SharpTS.TypeSystem;

/// <summary>
/// Interface declaration type checking - handles interface statements including members and index signatures.
/// </summary>
public partial class TypeChecker
{
    // Interface declarations are resolved once during pre-registration and can then be visited
    // again by preparatory/module passes in the SAME environment. Track that provenance by
    // declaration identity so the declaration replaces its own forward-reference placeholder on
    // the first full visit and becomes idempotent on later visits. A different declaration with
    // the same name still flows through DefineOrMergeInterface, preserving declaration merging.
    private readonly Dictionary<TypeEnvironment, HashSet<Stmt.Interface>> _preRegisteredInterfaces =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeEnvironment, HashSet<Stmt.Interface>> _completedInterfaces =
        new(ReferenceEqualityComparer.Instance);
    // Pre-registered interfaces that were left unfinished because they name an unread module.
    private readonly Dictionary<(TypeEnvironment Environment, string Name), Stmt.Interface> _unfinishedInterfaces = [];
    // Their types so far. Whatever resolved to one has to follow it to the finished interface.
    private readonly HashSet<TypeInfo> _unfinishedInterfaceTypes = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<TypeInfo, TypeInfo> _completedInterfaceBindings =
        new(ReferenceEqualityComparer.Instance);
    private TypeInfo.GenericInterface? _defaultLibraryDataViewType;
    private sealed class AmbientClassMergeState(TypeEnvironment environment, Stmt.Class declaration,
        TypeInfo.MutableClass owner, ClassMetadataCore ownMembers, List<TypeInfo.TypeParameter> parameters)
    {
        internal TypeEnvironment Environment { get; } = environment;
        internal Stmt.Class Declaration { get; } = declaration;
        internal TypeInfo.MutableClass Owner { get; } = owner;
        internal ClassMetadataCore OwnMembers { get; } = ownMembers;
        internal List<TypeInfo.TypeParameter> Parameters { get; set; } = parameters;
        internal TypeInfo? Interface { get; set; }
    }
    private readonly Dictionary<(TypeEnvironment Environment, string Name), AmbientClassMergeState> _ambientClassMerges = [];

    private void ResetInterfaceDeclarationTracking()
    {
        _preRegisteredInterfaces.Clear();
        _completedInterfaces.Clear();
        _unfinishedInterfaces.Clear();
        _unfinishedInterfaceTypes.Clear();
        _importTypesAreReadAgain = false;
        _completedTypeDeclarationScopes.Clear();
        _resolvedAnnotationTypeNames.Clear();
        _completedInterfaceBindings.Clear();
        _defaultLibraryDataViewType = null;
        ResetTypedArrayDeclarations();
        _defaultLibraryTypedArrayBindings.Clear();
        _ambientClassMerges.Clear();
    }

    private TypeInfo RefreshCompletedInterfaceBinding(TypeInfo type)
    {
        while (_completedInterfaceBindings.TryGetValue(type, out var completed))
            type = completed;
        if (type is TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericInterface } instantiated)
        {
            var definition = RefreshCompletedInterfaceBinding(instantiated.GenericDefinition);
            if (!ReferenceEquals(definition, instantiated.GenericDefinition))
                return instantiated with { GenericDefinition = definition };
        }
        return type;
    }

    private void DefineInterfaceBinding(string name, TypeInfo type, bool replacesPreRegistration = false)
    {
        if (TryCompleteAmbientClassInterface(name, type, replacesPreRegistration))
            return;
        var previous = _environment.GetLocalTypeBinding(name);
        if (!ReferenceEquals(previous, type) && (previous, type) is
            (TypeInfo.Interface, TypeInfo.Interface) or (TypeInfo.GenericInterface, TypeInfo.GenericInterface))
            _completedInterfaceBindings[previous!] = type;
        _environment.DefineType(name, type);
        if (_currentModule?.IsDefaultLibrary == true &&
            ReferenceEquals(_environment, _globalDeclarationEnvironment) && name == "DataView" &&
            type is TypeInfo.GenericInterface dataView)
            _defaultLibraryDataViewType = dataView;
    }

    private static TypeInfo.Interface RecordAsInterfaceBase(string name, TypeInfo.Record record) =>
        new(name,
            record.Fields,
            record.OptionalFields ?? FrozenSet<string>.Empty,
            record.StringIndexType,
            record.NumberIndexType,
            record.SymbolIndexType,
            CallSignatures: record.CallSignatures,
            ConstructorSignatures: record.ConstructorSignatures,
            ReadonlyMembers: record.IsReadonly
                ? record.Fields.Keys.ToFrozenSet(StringComparer.Ordinal)
                : (record.ReadonlyFields ?? FrozenSet<string>.Empty)
                    .Concat(record.GetterOnlyFields ?? FrozenSet<string>.Empty)
                    .ToFrozenSet(StringComparer.Ordinal),
            MethodMembers: record.MethodMembers,
            ReadonlyNumberIndex: record.IsReadonly && record.NumberIndexType is not null)
        {
            ReadonlyStringIndex = record.IsReadonly && record.StringIndexType is not null,
            ReadonlySymbolIndex = record.IsReadonly && record.SymbolIndexType is not null
        };

    private static HashSet<Stmt.Interface> InterfaceDeclarationsFor(
        Dictionary<TypeEnvironment, HashSet<Stmt.Interface>> declarations,
        TypeEnvironment environment)
    {
        if (!declarations.TryGetValue(environment, out var result))
        {
            result = new HashSet<Stmt.Interface>(ReferenceEqualityComparer.Instance);
            declarations[environment] = result;
        }
        return result;
    }

    private void DefineCompletedInterface(Stmt.Interface declaration, TypeInfo type, bool hasPendingImportTypes)
    {
        var completed = InterfaceDeclarationsFor(_completedInterfaces, _environment);
        if (completed.Contains(declaration))
            return;

        var preRegistered = InterfaceDeclarationsFor(_preRegisteredInterfaces, _environment);
        bool replacesPreRegistration = preRegistered.Contains(declaration);
        var key = (_environment, declaration.Name.Lexeme);
        if (hasPendingImportTypes && _importTypesAreReadAgain)
        {
            if (replacesPreRegistration) _unfinishedInterfaces[key] = declaration;
            MarkUnfinished();
            return;
        }
        // Another declaration takes the place of an unfinished one, which merges into it later.
        bool mergesLater = _unfinishedInterfaces.Remove(key, out var unfinished) &&
            !ReferenceEquals(unfinished, declaration);
        if (mergesLater)
        {
            preRegistered.Remove(unfinished!);
            replacesPreRegistration = true;
        }
        if (replacesPreRegistration)
            DefineInterfaceBinding(declaration.Name.Lexeme, type, replacesPreRegistration: true);
        else
            DefineOrMergeInterface(declaration.Name.Lexeme, type);
        if (mergesLater) MarkUnfinished();
        completed.Add(declaration);

        void MarkUnfinished()
        {
            if (_environment.GetLocalTypeBinding(declaration.Name.Lexeme) is { } binding)
                _unfinishedInterfaceTypes.Add(binding);
        }
    }

    // A type that names an unfinished interface is no more final than that interface.
    private void NoteUnfinishedInterface(TypeInfo? type)
    {
        if (_unfinishedInterfaceTypes.Count != 0 && type is not null && _unfinishedInterfaceTypes.Contains(type))
            _pendingImportTypes++;
    }

    private List<TypeInfo.TypeParameter> ReconcileAmbientClassTypeParameters(Token name,
        List<TypeInfo.TypeParameter> parameters, TypeInfo? interfaceType)
    {
        var interfaceParameters = interfaceType is TypeInfo.GenericInterface generic ? generic.TypeParams : [];
        var substitutions = parameters.Concat(interfaceParameters).DistinctBy(parameter => parameter.Name)
            .ToDictionary(parameter => parameter.Name, parameter => (TypeInfo)new TypeInfo.TypeParameter(parameter.Name));
        bool Identical(TypeInfo left, TypeInfo right) => TypeInfoEqualityComparer.Instance.Equals(
            NormalizeVarDeclarationType(SubstitutePreservingSignatures(left, substitutions)),
            NormalizeVarDeclarationType(SubstitutePreservingSignatures(right, substitutions)));
        var merged = new List<TypeInfo.TypeParameter>();
        for (int index = 0; index < Math.Max(parameters.Count, interfaceParameters.Count); index++)
        {
            TypeInfo.TypeParameter? own = index < parameters.Count ? parameters[index] : null;
            TypeInfo.TypeParameter? incoming = index < interfaceParameters.Count ? interfaceParameters[index] : null;
            if ((own is null || incoming is null) && (own ?? incoming)!.Default is null && interfaceType is not null ||
                own is not null && incoming is not null && (own.Name != incoming.Name ||
                    own.Constraint is not null && incoming.Constraint is not null &&
                    !Identical(own.Constraint, incoming.Constraint) ||
                    own.Default is not null && incoming.Default is not null &&
                    !Identical(own.Default, incoming.Default)))
                throw new TypeCheckException($"All declarations of '{name.Lexeme}' must have identical type parameters.",
                    name.Line, tsCode: "TS2428");
            merged.Add(own is null ? incoming! : incoming is null ? own : own with
            {
                Constraint = own.Constraint ?? incoming.Constraint,
                Default = own.Default ?? incoming.Default,
            });
        }
        return merged;
    }

    private bool TryCompleteAmbientClassInterface(string name, TypeInfo type, bool replacesPreRegistration)
    {
        if (type is not (TypeInfo.Interface or TypeInfo.GenericInterface) ||
            !_ambientClassMerges.TryGetValue((_environment, name), out var merge))
            return false;
        int? currentOwner = _environment.GetLocalTypeBinding(name) switch
        {
            TypeInfo.Class cls => cls.Core.DeclarationId,
            TypeInfo.GenericClass cls => cls.Core.DeclarationId,
            _ => null,
        };
        if (currentOwner != merge.Owner.DeclarationId)
            return false;

        TypeInfo combined = replacesPreRegistration ? type : MergeAmbientInterfaceFacets(merge.Declaration.Name, merge.Interface, type);
        var parameters = ReconcileAmbientClassTypeParameters(merge.Declaration.Name, merge.Parameters, combined);
        ApplyAmbientClassInterface(merge, combined, parameters);
        return true;
    }

    private TypeInfo MergeAmbientInterfaceFacets(Token name, TypeInfo? prior, TypeInfo incoming)
    {
        if (prior is null) return incoming;
        if (prior is TypeInfo.Interface left && incoming is TypeInfo.Interface right)
            return MergeInterfaces(left, right);
        TypeInfo.GenericInterface GenericView(TypeInfo type) => type switch
        {
            TypeInfo.GenericInterface generic => generic,
            TypeInfo.Interface direct => new(direct.Name, [], direct.Members, direct.OptionalMembers,
                direct.StringIndexType, direct.NumberIndexType, direct.SymbolIndexType, direct.Extends,
                direct.CallSignatures, direct.ConstructorSignatures, direct.ReadonlyMembers, direct.MethodMembers,
                direct.ReadonlyNumberIndex)
                { ReadonlyStringIndex = direct.ReadonlyStringIndex, ReadonlySymbolIndex = direct.ReadonlySymbolIndex,
                    SymbolMemberNames = direct.SymbolMemberNames },
            _ => throw new InvalidOperationException("Only interface facets can augment an ambient class."),
        };
        var previous = GenericView(prior);
        var next = GenericView(incoming);
        var parameters = ReconcileAmbientClassTypeParameters(name, previous.TypeParams, next);
        return MergeGenericInterfaces(previous with { TypeParams = parameters }, next with { TypeParams = parameters });
    }

    // Validate the complete overlay before changing the declaration-owned mutable class. Keeping
    // its original surface separate prevents an earlier interface pass from becoming a class
    // declaration or accumulating duplicate method signatures on completion/retry.
    private void ApplyAmbientClassInterface(AmbientClassMergeState merge, TypeInfo? interfaceType,
        List<TypeInfo.TypeParameter> parameters)
    {
        TypeInfo.Interface? shape = interfaceType switch
        {
            TypeInfo.Interface direct => direct,
            TypeInfo.GenericInterface generic => FlattenInstantiatedInterface(new TypeInfo.InstantiatedGeneric(
                generic, parameters.Cast<TypeInfo>().ToList())),
            _ => null,
        };
        ClassMetadataCore own = merge.OwnMembers;
        var members = new Dictionary<string, TypeInfo>(StringComparer.Ordinal);
        foreach (var member in shape?.GetAllMembers() ?? [])
            members.TryAdd(member.Key, member.Value);
        var substitutions = interfaceType is TypeInfo.GenericInterface definition
            ? definition.TypeParams.Zip(parameters).ToDictionary(pair => pair.First.Name, pair => (TypeInfo)pair.Second)
            : new Dictionary<string, TypeInfo>();
        TypeInfo? ProjectIndex(Func<TypeInfo.Interface, TypeInfo?> select)
        {
            var visited = new HashSet<TypeInfo.Interface>(ReferenceEqualityComparer.Instance);
            TypeInfo? Visit(TypeInfo.Interface current)
            {
                if (!visited.Add(current)) return null;
                if (select(current) is { } index) return SubstitutePreservingSignatures(index, substitutions);
                foreach (var parent in current.Extends ?? [])
                    if (Visit(parent) is { } inherited) return inherited;
                return null;
            }
            return shape is null ? null : Visit(shape);
        }
        TypeInfo? stringIndex = ProjectIndex(candidate => candidate.StringIndexType);
        TypeInfo? numberIndex = ProjectIndex(candidate => candidate.NumberIndexType);
        TypeInfo? symbolIndex = ProjectIndex(candidate => candidate.SymbolIndexType);
        var parameterIdentities = parameters.ToDictionary(parameter => parameter.Name,
            parameter => (TypeInfo)new TypeInfo.TypeParameter(parameter.Name));
        bool Identical(TypeInfo left, TypeInfo right) => TypeInfoEqualityComparer.Instance.Equals(
            NormalizeVarDeclarationType(SubstitutePreservingSignatures(left, parameterIdentities)),
            NormalizeVarDeclarationType(SubstitutePreservingSignatures(right, parameterIdentities)));
        foreach (var (declared, inherited) in new[] { (own.StringIndexType, stringIndex),
                     (own.NumberIndexType, numberIndex), (own.SymbolIndexType, symbolIndex) })
            if (declared is not null && inherited is not null &&
                !Identical(declared, inherited))
                throw new TypeCheckException("Subsequent index signature declarations must have the same type.",
                    merge.Declaration.Name.Line, tsCode: "TS2717");
        foreach (var (name, member) in members)
        {
            TypeInfo? declared = own.FieldTypes.GetValueOrDefault(name) ?? own.Methods.GetValueOrDefault(name)
                ?? own.Getters.GetValueOrDefault(name);
            bool same = declared is null || (own.Methods.ContainsKey(name)
                ? IsCompatible(declared, member) && IsCompatible(member, declared)
                : Identical(declared, member));
            if (!same)
                throw new TypeCheckException($"Subsequent property declarations of '{name}' must have the same type.",
                    merge.Declaration.Name.Line, tsCode: "TS2717");
        }

        var owner = merge.Owner;
        owner.FieldTypes.Clear(); foreach (var member in own.FieldTypes) owner.FieldTypes.Add(member.Key, member.Value);
        owner.Methods.Clear(); foreach (var member in own.Methods) owner.Methods.Add(member.Key, member.Value);
        owner.FieldAccess.Clear(); foreach (var member in own.FieldAccess) owner.FieldAccess.Add(member.Key, member.Value);
        owner.MethodAccess.Clear(); foreach (var member in own.MethodAccess) owner.MethodAccess.Add(member.Key, member.Value);
        owner.ReadonlyFields.Clear(); owner.ReadonlyFields.UnionWith(own.ReadonlyFields);
        owner.OrdinaryOptionalMembers.Clear(); owner.OrdinaryOptionalMembers.UnionWith(own.OrdinaryOptionalMembers ?? []);
        owner.StringIndexType = own.StringIndexType;
        owner.NumberIndexType = own.NumberIndexType;
        owner.SymbolIndexType = own.SymbolIndexType;
        var optional = shape?.GetAllOptionalMembers().ToHashSet(StringComparer.Ordinal) ?? [];
        var readOnly = shape?.GetAllReadonlyMembers().ToHashSet(StringComparer.Ordinal) ?? [];
        foreach (var (name, member) in members)
        {
            if (own.FieldTypes.ContainsKey(name) || own.Methods.ContainsKey(name) || own.Getters.ContainsKey(name))
                continue;
            if (shape!.IsMethodMember(name))
            {
                owner.Methods[name] = member;
                owner.MethodAccess[name] = AccessModifier.Public;
            }
            else
            {
                owner.FieldTypes[name] = member;
                owner.FieldAccess[name] = AccessModifier.Public;
            }
            if (optional.Contains(name)) owner.OrdinaryOptionalMembers.Add((false, name));
            if (readOnly.Contains(name)) owner.ReadonlyFields.Add(name);
        }
        owner.StringIndexType ??= stringIndex;
        owner.NumberIndexType ??= numberIndex;
        owner.SymbolIndexType ??= symbolIndex;
        owner.ResetFrozenCache();
        TypeInfo.Class classType = owner.Freeze();
        TypeInfo published = parameters.Count > 0 ? owner.FreezeGeneric(parameters) : classType;
        merge.Environment.Define(merge.Declaration.Name.Lexeme, published);
        merge.Environment.DefineType(merge.Declaration.Name.Lexeme, published);
        _typeMap.SetClassType(merge.Declaration, classType);
        merge.Parameters = parameters;
        merge.Interface = interfaceType;
    }

    private static void AddCallableSignature(List<TypeInfo> signatures, TypeInfo candidate)
    {
        switch (candidate)
        {
            case TypeInfo.Function:
            case TypeInfo.GenericFunction:
                signatures.Add(candidate);
                break;
            case TypeInfo.OverloadedFunction overloaded:
                signatures.AddRange(overloaded.Signatures);
                break;
            case TypeInfo.OverloadSet mixed:
                signatures.AddRange(mixed.Signatures);
                break;
        }
    }

    private static TypeInfo CreateInterfaceOverload(List<TypeInfo> signatures)
    {
        var distinct = signatures
            .DistinctBy(signature => signature.ToString(), StringComparer.Ordinal)
            .ToList();
        if (distinct.Count == 1)
            return distinct[0];
        if (distinct.All(signature => signature is TypeInfo.Function))
        {
            var functions = distinct.Cast<TypeInfo.Function>().ToList();
            return new TypeInfo.OverloadedFunction(functions, functions[0]);
        }
        return new TypeInfo.OverloadSet(distinct);
    }

    private void DefineOrMergeInterface(string name, TypeInfo incoming)
    {
        TypeInfo? existing = _environment.GetLocalTypeBinding(name);
        DefineInterfaceBinding(name, (existing, incoming) switch
        {
            (TypeInfo.Interface left, TypeInfo.Interface right) => MergeInterfaces(left, right),
            (TypeInfo.GenericInterface left, TypeInfo.GenericInterface right)
                when left.TypeParams.Count == right.TypeParams.Count => MergeGenericInterfaces(left, right),
            _ => incoming,
        });
    }

    private static FrozenDictionary<string, TypeInfo> MergeInterfaceMembers(
        IReadOnlyDictionary<string, TypeInfo> left,
        IReadOnlyDictionary<string, TypeInfo> right)
    {
        var merged = new Dictionary<string, TypeInfo>(left);
        foreach (var (name, type) in right)
        {
            if (!merged.TryGetValue(name, out TypeInfo? prior))
            {
                merged[name] = type;
                continue;
            }

            List<TypeInfo> callables = [];
            AddCallableSignature(callables, prior);
            AddCallableSignature(callables, type);
            merged[name] = callables.Count > 0 ? CreateInterfaceOverload(callables) : type;
        }
        return merged.ToFrozenDictionary();
    }

    private static FrozenSet<string>? MergeSet(FrozenSet<string>? left, FrozenSet<string>? right)
    {
        if (left is null) return right;
        if (right is null) return left;
        return left.Concat(right).ToFrozenSet(StringComparer.Ordinal);
    }

    private static List<T>? MergeSignatures<T>(List<T>? left, List<T>? right)
    {
        if (left is null) return right;
        if (right is null) return left;
        return left.Concat(right).Distinct().ToList();
    }

    private static FrozenSet<TypeInfo.Interface>? MergeExtends(
        FrozenSet<TypeInfo.Interface>? left,
        FrozenSet<TypeInfo.Interface>? right)
    {
        if (left is null) return right;
        if (right is null) return left;
        return left.Concat(right)
            .GroupBy(type => type.Name, StringComparer.Ordinal)
            .Select(group => group.Last())
            .ToFrozenSet();
    }

    private static TypeInfo.Interface MergeInterfaces(TypeInfo.Interface left, TypeInfo.Interface right) =>
        right with
        {
            Members = MergeInterfaceMembers(left.Members, right.Members),
            OptionalMembers = left.OptionalMembers.Concat(right.OptionalMembers)
                .ToFrozenSet(StringComparer.Ordinal),
            StringIndexType = right.StringIndexType ?? left.StringIndexType,
            NumberIndexType = right.NumberIndexType ?? left.NumberIndexType,
            SymbolIndexType = right.SymbolIndexType ?? left.SymbolIndexType,
            Extends = MergeExtends(left.Extends, right.Extends),
            CallSignatures = MergeSignatures(left.CallSignatures, right.CallSignatures),
            ConstructorSignatures = MergeSignatures(left.ConstructorSignatures, right.ConstructorSignatures),
            ReadonlyMembers = MergeSet(left.ReadonlyMembers, right.ReadonlyMembers),
            MethodMembers = MergeSet(left.MethodMembers, right.MethodMembers),
            MemberBrands = left.MemberBrands ?? right.MemberBrands,
            ReadonlyNumberIndex = left.ReadonlyNumberIndex || right.ReadonlyNumberIndex,
            ReadonlyStringIndex = left.ReadonlyStringIndex || right.ReadonlyStringIndex,
            ReadonlySymbolIndex = left.ReadonlySymbolIndex || right.ReadonlySymbolIndex,
            SymbolMemberNames = MergeInterfaceSymbolMembers(left.SymbolMemberNames, right.SymbolMemberNames),
            ClassOrigin = right.ClassOrigin ?? left.ClassOrigin,
        };

    private static TypeInfo.GenericInterface MergeGenericInterfaces(
        TypeInfo.GenericInterface left,
        TypeInfo.GenericInterface right) =>
        right with
        {
            Members = MergeInterfaceMembers(left.Members, right.Members),
            OptionalMembers = left.OptionalMembers.Concat(right.OptionalMembers)
                .ToFrozenSet(StringComparer.Ordinal),
            StringIndexType = right.StringIndexType ?? left.StringIndexType,
            NumberIndexType = right.NumberIndexType ?? left.NumberIndexType,
            SymbolIndexType = right.SymbolIndexType ?? left.SymbolIndexType,
            Extends = MergeExtends(left.Extends, right.Extends),
            CallSignatures = MergeSignatures(left.CallSignatures, right.CallSignatures),
            ConstructorSignatures = MergeSignatures(left.ConstructorSignatures, right.ConstructorSignatures),
            ReadonlyMembers = MergeSet(left.ReadonlyMembers, right.ReadonlyMembers),
            MethodMembers = MergeSet(left.MethodMembers, right.MethodMembers),
            ReadonlyNumberIndex = left.ReadonlyNumberIndex || right.ReadonlyNumberIndex,
            ReadonlyStringIndex = left.ReadonlyStringIndex || right.ReadonlyStringIndex,
            ReadonlySymbolIndex = left.ReadonlySymbolIndex || right.ReadonlySymbolIndex,
            SymbolMemberNames = MergeInterfaceSymbolMembers(left.SymbolMemberNames, right.SymbolMemberNames),
        };

    private static FrozenDictionary<BindingSymbol, string>? MergeInterfaceSymbolMembers(
        FrozenDictionary<BindingSymbol, string>? left, FrozenDictionary<BindingSymbol, string>? right)
    {
        if (left is null) return right;
        if (right is null) return left;
        Dictionary<BindingSymbol, string> merged = new(left, ReferenceEqualityComparer.Instance);
        foreach (var (symbol, name) in right) merged[symbol] = name;
        return merged.ToFrozenDictionary(ReferenceEqualityComparer.Instance);
    }

    private static Dictionary<BindingSymbol, string> InterfaceSymbolMembers(TypeInfo.Interface iface)
    {
        Dictionary<BindingSymbol, string> members = new(ReferenceEqualityComparer.Instance);
        HashSet<TypeInfo.Interface> visited = new(ReferenceEqualityComparer.Instance);
        Visit(iface);
        return members;

        void Visit(TypeInfo.Interface current)
        {
            if (!visited.Add(current)) return;
            if (current.SymbolMemberNames is { } own)
                foreach (var (symbol, name) in own) members.TryAdd(symbol, name);
            foreach (var parent in current.Extends ?? []) Visit(parent);
        }
    }

    /// <summary>
    /// Pre-registers an interface declaration before function hoisting.
    /// This creates a basic interface type without full validation so that
    /// function signatures can reference the interface name.
    /// Full validation happens later in CheckInterfaceDeclaration.
    /// </summary>
    private void PreRegisterInterface(Stmt.Interface interfaceStmt)
    {
        // Skip if already registered
        if (_environment.IsTypeDefinedLocally(interfaceStmt.Name.Lexeme))
            return;

        // Bind a non-generic interface's own name before resolving its members. Without this
        // placeholder, `interface Element { children: Element[] }` declared in a nested JSX
        // namespace can capture an enclosing global DOM `Element` during the preparatory pass.
        // Use `any`, rather than an empty interface, because this pass is speculative: an empty
        // structural edge would make a recursive declaration such as `interface S { foo: S }`
        // spuriously incompatible before the completed preregistration replaces it below.
        if (interfaceStmt.TypeParams is null or { Count: 0 })
            _environment.DefineType(interfaceStmt.Name.Lexeme, TypeInfo.Any.Shared);

        // Handle generic type parameters with two-pass approach to support recursive constraints
        List<TypeInfo.TypeParameter>? interfaceTypeParams = null;
        TypeEnvironment interfaceTypeEnv = new(_environment);
        RegisterEditorScope(interfaceStmt, interfaceTypeEnv, EditorScopeKind.Class, EditorSyntaxRole.Whole);
        if (interfaceStmt.TypeParams != null && interfaceStmt.TypeParams.Count > 0)
        {
            interfaceTypeParams = [];

            // First pass: define all type parameters without constraints
            foreach (var tp in interfaceStmt.TypeParams)
            {
                var typeParam = new TypeInfo.TypeParameter(tp.Name.Lexeme, null, null, tp.IsConst, tp.Variance);
                DefineSourceTypeParameter(interfaceTypeEnv, tp, typeParam);
            }

            // Second pass: parse constraints (which may reference other type parameters)
            using (new EnvironmentScope(this, interfaceTypeEnv))
            {
                foreach (var tp in interfaceStmt.TypeParams)
                {
                    // During pre-registration, we use a simple constraint parsing
                    // that may fail on forward references - that's OK, we catch the error
                    TypeInfo? constraint = null;
                    TypeInfo? defaultType = null;
                    try
                    {
                        constraint = ResolveAnnotation(tp.Constraint, tp.ConstraintNode, tp, EditorAnnotationSlot.Constraint);
                        defaultType = ResolveAnnotation(tp.Default, tp.DefaultNode, tp, EditorAnnotationSlot.Default);
                    }
                    catch
                    {
                        // Ignore constraint/default parsing errors during pre-registration
                    }
                    var typeParam = new TypeInfo.TypeParameter(tp.Name.Lexeme, constraint, defaultType, tp.IsConst, tp.Variance);
                    interfaceTypeParams.Add(typeParam);
                    // Redefine with the actual constraint
                    DefineSourceTypeParameter(interfaceTypeEnv, tp, typeParam);
                }
            }
        }

        // Parse member types (may have forward references that resolve to Any, which is OK)
        Dictionary<string, TypeInfo> members = [];
        Dictionary<string, List<TypeInfo>> pendingOverloads = [];
        HashSet<string> optionalMembers = [];
        HashSet<string> readonlyMembers = [];
        HashSet<string> methodMembers = [];

        using (new EnvironmentScope(this, interfaceTypeEnv))
        {
            foreach (var member in interfaceStmt.Members)
            {
                try
                {
                    var memberType = ResolveAnnotation(member.Type, member.TypeAnnotationNode, member)!;

                    // Check if this is a duplicate member name (overload)
                    if (members.TryGetValue(member.Name.Lexeme, out var existingType))
                    {
                        // This is an overloaded method - collect signatures
                        if (!pendingOverloads.TryGetValue(member.Name.Lexeme, out var overloadList))
                        {
                            overloadList = [];
                            pendingOverloads[member.Name.Lexeme] = overloadList;
                            AddCallableSignature(overloadList, existingType);
                        }
                        AddCallableSignature(overloadList, memberType);
                    }
                    else
                    {
                        members[member.Name.Lexeme] = memberType;
                    }
                }
                catch
                {
                    // If type parsing fails, use Any as placeholder
                    members[member.Name.Lexeme] = TypeInfo.Any.Shared;
                }
                if (member.IsOptional)
                {
                    optionalMembers.Add(member.Name.Lexeme);
                }
                if (member.IsReadonly)
                {
                    readonlyMembers.Add(member.Name.Lexeme);
                }
                if (member.IsMethod)
                {
                    methodMembers.Add(member.Name.Lexeme);
                }
            }

            // Convert collected overloads to OverloadedFunction types
            foreach (var (name, signatures) in pendingOverloads)
            {
                // Duplicate non-callable properties are validated during the full
                // interface pass.  They do not form an overload set, so keep the
                // first preregistered property type instead of indexing an empty
                // signature list (common in declaration libraries).
                if (signatures.Count > 0)
                    members[name] = CreateInterfaceOverload(signatures);
            }
        }

        // Resolve extended interfaces
        FrozenSet<TypeInfo.Interface>? extends = null;
        if (interfaceStmt.Extends != null && interfaceStmt.Extends.Count > 0)
        {
            var extendsList = new HashSet<TypeInfo.Interface>();
            for (int i = 0; i < interfaceStmt.Extends.Count; i++)
            {
                try
                {
                    var extendType = ResolveAnnotation(
                        interfaceStmt.Extends[i],
                        interfaceStmt.ExtendsNodes != null && i < interfaceStmt.ExtendsNodes.Count ? interfaceStmt.ExtendsNodes[i] : null)!;
                    if (extendType is TypeInfo.Interface extendInterface)
                    {
                        extendsList.Add(extendInterface);
                    }
                    else if (extendType is TypeInfo.Instance { ClassType: TypeInfo.MutableClass origin })
                    {
                        // Retain the exact preregistered class shell. Its field/accessor surface
                        // is populated before deferred method bodies are checked; freezing an
                        // empty member dictionary here would lose that source-owned publication.
                        extendsList.Add(new TypeInfo.Interface(origin.Name, FrozenDictionary<string, TypeInfo>.Empty,
                            FrozenSet<string>.Empty) { ClassOrigin = origin });
                    }
                    else if ((extendType is TypeInfo.Instance instance ? instance.ResolvedClassType : extendType) is TypeInfo.Class originClass)
                        extendsList.Add(ClassAsInterfaceBase(originClass));
                }
                catch
                {
                    // Ignore resolution errors during pre-registration
                }
            }
            if (extendsList.Count > 0)
            {
                extends = extendsList.ToFrozenSet();
            }
        }

        // Parse call signatures (skip during pre-registration - just add empty lists for now)
        List<TypeInfo.CallSignature>? callSignatures = null;
        List<TypeInfo.ConstructorSignature>? constructorSignatures = null;

        // Register the interface (skip index signatures during pre-registration - they'll be added during full check)
        if (interfaceTypeParams != null && interfaceTypeParams.Count > 0)
        {
            var genericItfType = new TypeInfo.GenericInterface(
                interfaceStmt.Name.Lexeme,
                interfaceTypeParams,
                members.ToFrozenDictionary(),
                optionalMembers.ToFrozenSet(),
                CallSignatures: callSignatures,
                ConstructorSignatures: constructorSignatures,
                ReadonlyMembers: readonlyMembers.Count > 0 ? readonlyMembers.ToFrozenSet() : null,
                MethodMembers: methodMembers.Count > 0 ? methodMembers.ToFrozenSet() : null
            );
            _environment.DefineType(interfaceStmt.Name.Lexeme, genericItfType);
        }
        else
        {
            TypeInfo.Interface itfType = new(
                interfaceStmt.Name.Lexeme,
                members.ToFrozenDictionary(),
                optionalMembers.ToFrozenSet(),
                Extends: extends,
                CallSignatures: callSignatures,
                ConstructorSignatures: constructorSignatures,
                ReadonlyMembers: readonlyMembers.Count > 0 ? readonlyMembers.ToFrozenSet() : null,
                MethodMembers: methodMembers.Count > 0 ? methodMembers.ToFrozenSet() : null
            );
            _environment.DefineType(interfaceStmt.Name.Lexeme, itfType);
        }

        InterfaceDeclarationsFor(_preRegisteredInterfaces, _environment).Add(interfaceStmt);
    }

    private void RefreshPreRegisteredClassInterfaceHeritage()
    {
        // Plain-script type preregistration precedes class hoisting. Revisit only the
        // declaration-owned pending interfaces once those exact class shells are bound,
        // before deferred method signatures can collapse an empty interface intersection.
        if (!_preRegisteredInterfaces.TryGetValue(_environment, out var declarations)) return;
        foreach (var declaration in declarations)
        {
            if (declaration.TypeParams is { Count: > 0 } || declaration.Extends is not { Count: > 0 } ||
                _completedInterfaces.GetValueOrDefault(_environment)?.Contains(declaration) == true ||
                _environment.GetLocalTypeBinding(declaration.Name.Lexeme) is not TypeInfo.Interface current) continue;
            HashSet<TypeInfo.Interface> parents = current.Extends?.ToHashSet() ?? [];
            bool changed = false;
            for (int i = 0; i < declaration.Extends.Count; i++)
            {
                // Read the declaration's actual binding, without resolving class signatures
                // early (which would inspect method annotations before this link is installed).
                string? declaredName = declaration.ExtendsNodes is { } nodes && i < nodes.Count
                    ? (nodes[i] is NamedTypeNode { TypeArguments: null } named ? named.Name : null)
                    : declaration.Extends[i];
                if (declaredName is null || declaredName.Contains('.') || declaredName.Contains('<')) continue;
                TypeInfo? origin = _environment.GetTypeBinding(declaredName);
                if (origin is not (TypeInfo.MutableClass or TypeInfo.Class) ||
                    parents.Any(parent => ReferenceEquals(parent.ClassOrigin, origin))) continue;
                parents.Add(origin is TypeInfo.Class cls ? ClassAsInterfaceBase(cls) :
                    new TypeInfo.Interface(GetClassName(origin) ?? "", FrozenDictionary<string, TypeInfo>.Empty,
                        FrozenSet<string>.Empty) { ClassOrigin = origin });
                changed = true;
            }
            if (changed) DefineInterfaceBinding(declaration.Name.Lexeme, current with { Extends = parents.ToFrozenSet() });
        }
    }

    private void CheckInterfaceDeclaration(Stmt.Interface interfaceStmt)
    {
        long pendingImportTypes = _pendingImportTypes;

        // An interface may not be named after a primitive type keyword (TS2427). `symbol` is a
        // contextual keyword the parser accepts as an identifier, so it reaches here.
        if (interfaceStmt.Name.Lexeme == "symbol")
        {
            throw new TypeCheckException("Interface name cannot be 'symbol'.", line: interfaceStmt.Name.Line, tsCode: "TS2427");
        }

        if (interfaceStmt.Name.Lexeme == "ElementAttributesProperty" &&
            interfaceStmt.Members.Count(member => !member.IsMethod) > 1 &&
            _environment.IsTypeDefined("IntrinsicElements"))
        {
            RecordTypeError(new TypeCheckException(
                "The global type 'JSX.ElementAttributesProperty' may not have more than one property.",
                interfaceStmt.Name.Line,
                tsCode: "TS2608"));
        }

        // Handle generic type parameters with two-pass approach to support recursive constraints (e.g., T extends TreeNode<T>)
        List<TypeInfo.TypeParameter>? interfaceTypeParams = null;
        TypeEnvironment interfaceTypeEnv = new(_environment);
        RegisterEditorScope(interfaceStmt, interfaceTypeEnv, EditorScopeKind.Class, EditorSyntaxRole.Whole);
        if (interfaceStmt.TypeParams != null && interfaceStmt.TypeParams.Count > 0)
        {
            using (new EnvironmentScope(this, interfaceTypeEnv))
                interfaceTypeParams = BuildGenericTypeParameters(
                    interfaceStmt.TypeParams,
                    interfaceTypeEnv);
        }

        // Use interfaceTypeEnv for member type resolution so T resolves correctly
        Dictionary<string, TypeInfo> members = [];
        // Source line of each member's declaration, so index-signature conformance
        // diagnostics (TS2411) can be reported at the offending property rather than
        // aggregated onto the interface declaration line (matches tsc).
        Dictionary<string, int> memberLines = [];
        HashSet<string>? reportedSymbolDuplicates = null;
        Dictionary<string, List<TypeInfo>> pendingOverloads = []; // Track overloaded methods
        HashSet<string> optionalMembers = [];
        HashSet<string> readonlyMembers = [];
        HashSet<string> methodMembers = [];
        TypeInfo? stringIndexType = null;
        TypeInfo? numberIndexType = null;
        TypeInfo? symbolIndexType = null;
        bool readonlyNumberIndex = false;
        bool readonlyStringIndex = false;
        bool readonlySymbolIndex = false;
        Dictionary<BindingSymbol, string> symbolMemberNames = new(ReferenceEqualityComparer.Instance);

        using (new EnvironmentScope(this, interfaceTypeEnv))
        {
        foreach (var member in interfaceStmt.Members)
        {
            if (member.ComputedSymbolReference is { } reference &&
                _environment.Get(reference.Lexeme) is { } symbolType &&
                GetSymbolKeyBinding(reference, symbolType) is { } symbol)
                symbolMemberNames[symbol] = member.Name.Lexeme;
            if (member.TypeAnnotationNode is { } memberNode &&
                ContainsSelfIndexedAccess(memberNode, interfaceStmt.Name.Lexeme, requireLiteralIndex: true))
            {
                RecordTypeError(new TypeCheckException(
                    $"'{member.Name.Lexeme}' is referenced directly or indirectly in its own type annotation.",
                    member.Name.Line,
                    tsCode: "TS2502"));
            }
            if (_noImplicitAny && !member.IsMethod && !member.HasExplicitType)
            {
                RecordTypeError(new TypeCheckException(
                    $"Member '{member.Name.Lexeme}' implicitly has an 'any' type.",
                    line: member.Name.Line,
                    tsCode: "TS7008"));
            }

            var memberType = ResolveAnnotation(member.Type, member.TypeAnnotationNode, member)!;

            if (member.Name.Lexeme == "@@keyFor")
            {
                RecordTypeError(new TypeCheckException(
                    "A computed property name must be of type 'string', 'number', 'symbol', or 'any'.",
                    line: member.Name.Line, tsCode: "TS2464"));
            }

            // Readonly symbol-valued members of the global SymbolConstructor are unique symbol
            // declarations (`typeof Symbol.custom`), including declaration-merging augmentations.
            if (interfaceStmt.Name.Lexeme == "SymbolConstructor"
                && member.IsReadonly && memberType is TypeInfo.Symbol)
            {
                memberType = new TypeInfo.UniqueSymbol(
                    "Symbol." + member.Name.Lexeme,
                    $"typeof Symbol.{member.Name.Lexeme}");
            }

            // Check if this is a duplicate member name (overload)
            if (members.TryGetValue(member.Name.Lexeme, out var existingType))
            {
                // A repeated symbol property is a duplicate declaration. Symbol
                // methods may still overload one another.
                if ((!member.IsMethod || !methodMembers.Contains(member.Name.Lexeme)) &&
                    member.Name.Lexeme.StartsWith("@@", StringComparison.Ordinal))
                {
                    string symbolName = member.ComputedSymbolReference?.Lexeme ?? $"Symbol.{member.Name.Lexeme[2..]}";
                    string message = $"Duplicate identifier '[{symbolName}]'.";
                    if ((reportedSymbolDuplicates ??= []).Add(member.Name.Lexeme))
                        RecordTypeError(new TypeCheckException(message, memberLines[member.Name.Lexeme], tsCode: "TS2300"));
                    RecordTypeError(new TypeCheckException(message, member.Name.Line, tsCode: "TS2300"));
                    continue;
                }
                // This is an overloaded method - collect signatures
                if (!pendingOverloads.TryGetValue(member.Name.Lexeme, out var overloadList))
                {
                    overloadList = [];
                    pendingOverloads[member.Name.Lexeme] = overloadList;

                    // Add the first signature to the overload list
                    AddCallableSignature(overloadList, existingType);
                }

                // Add the new signature
                AddCallableSignature(overloadList, memberType);
            }
            else
            {
                members[member.Name.Lexeme] = memberType;
            }

            // Remember the first declaration line for each member name (used by the
            // string-index conformance check below to locate TS2411 diagnostics).
            if (!memberLines.ContainsKey(member.Name.Lexeme))
                memberLines[member.Name.Lexeme] = member.Name.Line;

            if (member.IsOptional)
            {
                optionalMembers.Add(member.Name.Lexeme);
            }

            if (member.IsReadonly)
            {
                readonlyMembers.Add(member.Name.Lexeme);
            }
            if (member.IsMethod)
            {
                methodMembers.Add(member.Name.Lexeme);
            }
        }

        // Convert collected overloads to OverloadedFunction types
        foreach (var (name, signatures) in pendingOverloads)
        {
            // Use the first signature as the "implementation" for the overloaded function
            // In interfaces, there's no true implementation, so we just need the signatures
            if (signatures.Count > 0)
                members[name] = CreateInterfaceOverload(signatures);
        }

        // Process index signatures
        if (interfaceStmt.IndexSignatures != null)
        {
            foreach (var indexSig in interfaceStmt.IndexSignatures)
            {
                TypeInfo valueType = ResolveAnnotation(indexSig.ValueType, indexSig.ValueTypeNode)!;
                switch (indexSig.KeyType)
                {
                    case TokenType.TYPE_STRING:
                        if (stringIndexType != null)
                            throw new TypeCheckException($" Duplicate string index signature in interface '{interfaceStmt.Name.Lexeme}'.", tsCode: "TS2374");
                        stringIndexType = valueType;
                        readonlyStringIndex = indexSig.IsReadonly;
                        break;
                    case TokenType.TYPE_NUMBER:
                        if (numberIndexType != null)
                            throw new TypeCheckException($" Duplicate number index signature in interface '{interfaceStmt.Name.Lexeme}'.", tsCode: "TS2374");
                        numberIndexType = valueType;
                        readonlyNumberIndex = indexSig.IsReadonly;
                        break;
                    case TokenType.TYPE_SYMBOL:
                        if (symbolIndexType != null)
                            throw new TypeCheckException($" Duplicate symbol index signature in interface '{interfaceStmt.Name.Lexeme}'.", tsCode: "TS2374");
                        symbolIndexType = valueType;
                        readonlySymbolIndex = indexSig.IsReadonly;
                        break;
                }
            }

            // TypeScript rule: number index type must be assignable to string index type
            if (stringIndexType != null && numberIndexType != null)
            {
                if (!IsCompatible(stringIndexType, numberIndexType))
                {
                    throw new TypeCheckException($" Number index type '{numberIndexType}' is not assignable to string index type '{stringIndexType}' in interface '{interfaceStmt.Name.Lexeme}'.", tsCode: "TS2413");
                }
            }

            // Validate explicit properties are compatible with the string index signature.
            // tsc reports one TS2411 per offending property, located at that property's
            // own declaration line (not aggregated onto the interface). Record (don't
            // throw) so every offending property is reported, not just the first.
            if (stringIndexType != null)
            {
                foreach (var (name, type) in members)
                {
                    // Computed well-known-symbol members (canonical "@@name") are exempt — a symbol
                    // key can never collide with a string index signature at runtime.
                    if (name.StartsWith("@@", StringComparison.Ordinal)) continue;
                    if (!IsCompatible(stringIndexType, type))
                    {
                        memberLines.TryGetValue(name, out var line);
                        RecordTypeError(new TypeCheckException(
                            $" Property '{name}' of type '{type}' is not assignable to 'string' index type '{stringIndexType}'.",
                            line: line == 0 ? interfaceStmt.Name.Line : line,
                            tsCode: "TS2411"));
                    }
                }
            }

            // Mirror image of the string-index check above: a symbol index signature only
            // constrains computed well-known-symbol members (canonical "@@name"), never
            // plain string/number-keyed ones.
            if (symbolIndexType != null)
            {
                foreach (var (name, type) in members)
                {
                    if (!name.StartsWith("@@", StringComparison.Ordinal)) continue;
                    if (!IsCompatible(symbolIndexType, type))
                    {
                        memberLines.TryGetValue(name, out var line);
                        string displayName = $"[Symbol.{name["@@".Length..]}]";
                        RecordTypeError(new TypeCheckException(
                            $" Property '{displayName}' of type '{type}' is not assignable to 'symbol' index type '{symbolIndexType}'.",
                            line: line == 0 ? interfaceStmt.Name.Line : line,
                            tsCode: "TS2411"));
                    }
                }
            }
        }
        }

        // Resolve extended interfaces. The interface's own type parameters must be in scope here:
        // a base reference like `extends ReadonlyArray<DeepReadonly<T>>` mentions T, and resolving
        // it outside the scope collapses T to `any`, so the inherited numeric index element type
        // is lost (it becomes `any` instead of the substitutable `DeepReadonly<T>`) (#365).
        FrozenSet<TypeInfo.Interface>? extends = null;
        if (interfaceStmt.Extends != null && interfaceStmt.Extends.Count > 0)
        using (new EnvironmentScope(this, interfaceTypeEnv))
        {
            var extendsList = new HashSet<TypeInfo.Interface>();
            void AddBase(TypeInfo.Interface baseInterface)
            {
                extendsList.Add(baseInterface);
                // Index mutability travels with the selected value type. An own index
                // declaration, including a mutable override, wins over inherited indices.
                if (numberIndexType is null && baseInterface.NumberIndexType is { } inheritedIndex)
                {
                    numberIndexType = inheritedIndex;
                    readonlyNumberIndex = baseInterface.ReadonlyNumberIndex;
                }
                if (stringIndexType is null && baseInterface.StringIndexType is { } inheritedStringIndex)
                {
                    stringIndexType = inheritedStringIndex;
                    readonlyStringIndex = baseInterface.ReadonlyStringIndex;
                }
                if (symbolIndexType is null && baseInterface.SymbolIndexType is { } inheritedSymbolIndex)
                {
                    symbolIndexType = inheritedSymbolIndex;
                    readonlySymbolIndex = baseInterface.ReadonlySymbolIndex;
                }
            }
            // Resolving `extends A<Base>` instantiates the generic base; a type-argument constraint
            // violation (TS2344) is recorded at the interface name's line and resolution continues
            // with the offending argument, so sibling declarations in the enclosing module/block and
            // this interface's own index-signature TS2430 check still run (#895).
            int? savedExtendsLine = _extendsClauseConstraintLine;
            _extendsClauseConstraintLine = interfaceStmt.Name.Line;
            try
            {
            for (int i = 0; i < interfaceStmt.Extends.Count; i++)
            {
                var extendTypeName = interfaceStmt.Extends[i];
                var extendType = ResolveAnnotation(
                    extendTypeName,
                    interfaceStmt.ExtendsNodes != null && i < interfaceStmt.ExtendsNodes.Count ? interfaceStmt.ExtendsNodes[i] : null)!;
                if (extendType is TypeInfo.Interface extendInterface)
                {
                    AddBase(extendInterface);
                }
                else if (extendType is TypeInfo.FunctionSupertype functionBase)
                {
                    var functionMembers = new[] { "apply", "call", "bind", "prototype", "length", "name", "arguments", "caller" }
                        .ToFrozenDictionary(name => name, name => BuiltInTypes.GetFunctionMemberType(name, functionBase)!, StringComparer.Ordinal);
                    AddBase(new TypeInfo.Interface("Function", functionMembers, FrozenSet<string>.Empty,
                        ReadonlyMembers: new[] { "length", "name" }.ToFrozenSet(StringComparer.Ordinal),
                        MethodMembers: new[] { "apply", "call", "bind" }.ToFrozenSet(StringComparer.Ordinal))
                    { HasFunctionTypeofFacet = true });
                }
                else if (extendType is TypeInfo.InstantiatedGeneric extendIG &&
                         FlattenInstantiatedInterface(extendIG) is { } flattened)
                {
                    // `extends A<Base>` — substitute the type arguments into the generic
                    // interface's members so the base behaves like a concrete interface.
                    AddBase(flattened);
                }
                else if ((extendType is TypeInfo.Instance inst ? inst.ResolvedClassType : extendType)
                         is TypeInfo.Class extendClass)
                {
                    // TypeScript allows an interface to extend a CLASS: it inherits the class's
                    // member types as if they were interface members. (A class name in type
                    // position resolves to its Instance type, so unwrap that first.)
                    AddBase(ClassAsInterfaceBase(extendClass));
                }
                else if (extendType is TypeInfo.InstantiatedGeneric
                         { GenericDefinition: TypeInfo.GenericClass genericClass } instantiatedClass)
                {
                    var inheritedMembers = CollectGenericClassMembers(
                        genericClass, instantiatedClass.TypeArguments);
                    AddBase(new TypeInfo.Interface(
                        genericClass.Name,
                        inheritedMembers.ToFrozenDictionary(StringComparer.Ordinal),
                        FrozenSet<string>.Empty));
                }
                else if (extendType is TypeInfo.GenericClass genericClassWithDefaults)
                {
                    var defaultArguments = ResolveTypeArgumentsWithDefaults(
                        genericClassWithDefaults.TypeParams, [], genericClassWithDefaults.Name);
                    var inheritedMembers = CollectGenericClassMembers(
                        genericClassWithDefaults, defaultArguments);
                    AddBase(new TypeInfo.Interface(
                        genericClassWithDefaults.Name,
                        inheritedMembers.ToFrozenDictionary(StringComparer.Ordinal),
                        FrozenSet<string>.Empty));
                }
                else if (extendType is TypeInfo.Array extendArray)
                {
                    // `interface I<T> extends ReadonlyArray<E>` (or Array<E>): model the array base
                    // as a numeric index signature of its element type, read-only for ReadonlyArray.
                    // This is what lets DeepReadonlyArray index-access resolve and reject writes
                    // (#337 item 2). The element type carries the interface's own type parameters
                    // and is substituted at instantiation by FlattenInstantiatedInterface.
                    if (numberIndexType is null)
                    {
                        numberIndexType = extendArray.ElementType;
                        readonlyNumberIndex = extendArray.IsReadonly;
                    }
                }
                else if (extendType is TypeInfo.Record extendRecord)
                {
                    // An object-literal type alias has statically known members and is a legal
                    // interface base. Adapt the internal Record shape to the inheritance pipeline.
                    AddBase(RecordAsInterfaceBase(extendTypeName, extendRecord));
                }
                else
                {
                    throw new TypeCheckException($" Interface '{interfaceStmt.Name.Lexeme}' can only extend other interfaces, but '{extendTypeName}' is not an interface.", tsCode: "TS2312");
                }
            }
            }
            finally { _extendsClauseConstraintLine = savedExtendsLine; }
            extends = extendsList.ToFrozenSet();

            // TS2320: an interface may not simultaneously extend two bases that declare the same
            // member with non-identical types. Two types are treated as "not identical" when they
            // aren't mutually assignable — conservative, so a genuinely-shared (diamond) member,
            // being mutually assignable, never trips it.
            var seenBaseMembers = new Dictionary<string, (string BaseName, TypeInfo Type)>();
            bool reportedExtendConflict = false;
            foreach (var baseItf in extendsList)
            {
                if (reportedExtendConflict) break;
                foreach (var (mName, mType) in baseItf.GetAllMembers())
                {
                    if (seenBaseMembers.TryGetValue(mName, out var prev)
                        && prev.BaseName != baseItf.Name
                        && !(IsCompatible(prev.Type, mType) && IsCompatible(mType, prev.Type)))
                    {
                        string display = mName.StartsWith("@@") ? $"[Symbol.{mName[2..]}]" : mName;
                        RecordTypeError(new TypeCheckException(
                            $" Interface '{interfaceStmt.Name.Lexeme}' cannot simultaneously extend types '{prev.BaseName}' and '{baseItf.Name}'. Named property '{display}' of types '{prev.BaseName}' and '{baseItf.Name}' are not identical.",
                            line: interfaceStmt.Name.Line, tsCode: "TS2320"));
                        reportedExtendConflict = true;
                        break;
                    }
                    seenBaseMembers.TryAdd(mName, (baseItf.Name, mType));
                }
            }
        }

        // Process call signatures
        List<TypeInfo.CallSignature>? callSignatures = null;
        if (interfaceStmt.CallSignatures != null && interfaceStmt.CallSignatures.Count > 0)
        {
            callSignatures = [];
            foreach (var sig in interfaceStmt.CallSignatures)
            {
                long signatureVersion = _editorUnprovenTypeVersion;
                // The signature's own type parameters must be in scope while its parameter and
                // return types resolve — otherwise `<T>(x: T): T[]` silently collapses T to any
                // and the signature relates vacuously.
                var sigEnv = ScopedSignatureTypeParamEnv(interfaceTypeEnv, sig.TypeParams, out var sigTypeParams);
                using (new EnvironmentScope(this, sigEnv))
                {
                    var paramTypes = sig.Parameters.Select(p => ResolveAnnotation(p.Type, p.TypeAnnotationNode) ?? TypeInfo.Any.Shared).ToList();
                    var returnType = ResolveAnnotation(sig.ReturnType, sig.ReturnTypeNode)!;
                    int requiredParams = sig.Parameters.TakeWhile(p => !p.IsOptional && !p.IsRest && p.DefaultValue == null).Count();
                    bool hasRestParam = sig.Parameters.Any(p => p.IsRest);
                    var paramNames = sig.Parameters.Select(p => p.Name.Lexeme).ToList();
                    var signature = new TypeInfo.CallSignature(sigTypeParams, paramTypes, returnType, requiredParams, hasRestParam, paramNames);
                    RegisterSpecializedOverload(signature, sig.Parameters.Select(parameter => parameter.TypeAnnotationNode));
                    RecordEditorResolvedSignature(signature, signatureVersion);
                    callSignatures.Add(signature);
                }
            }
        }

        // Process constructor signatures
        List<TypeInfo.ConstructorSignature>? constructorSignatures = null;
        if (interfaceStmt.ConstructorSignatures != null && interfaceStmt.ConstructorSignatures.Count > 0)
        {
            constructorSignatures = [];
            foreach (var sig in interfaceStmt.ConstructorSignatures)
            {
                long signatureVersion = _editorUnprovenTypeVersion;
                // Same scoping rule as call signatures above.
                var sigEnv = ScopedSignatureTypeParamEnv(interfaceTypeEnv, sig.TypeParams, out var sigTypeParams);
                using (new EnvironmentScope(this, sigEnv))
                {
                    var paramTypes = sig.Parameters.Select(p => ResolveAnnotation(p.Type, p.TypeAnnotationNode) ?? TypeInfo.Any.Shared).ToList();
                    var returnType = ResolveAnnotation(sig.ReturnType, sig.ReturnTypeNode)!;
                    int requiredParams = sig.Parameters.TakeWhile(p => !p.IsOptional && p.DefaultValue == null).Count();
                    bool hasRestParam = sig.Parameters.Any(p => p.IsRest);
                    var paramNames = sig.Parameters.Select(p => p.Name.Lexeme).ToList();
                    var signature = new TypeInfo.ConstructorSignature(sigTypeParams, paramTypes, returnType, requiredParams, hasRestParam, paramNames);
                    RecordEditorResolvedSignature(signature, signatureVersion);
                    constructorSignatures.Add(signature);
                }
            }
        }

        // Create GenericInterface or regular Interface
        if (interfaceTypeParams != null && interfaceTypeParams.Count > 0)
        {
            var genericItfType = new TypeInfo.GenericInterface(
                interfaceStmt.Name.Lexeme,
                interfaceTypeParams,
                members.ToFrozenDictionary(),
                optionalMembers.ToFrozenSet(),
                stringIndexType,
                numberIndexType,
                symbolIndexType,
                extends,
                callSignatures,
                constructorSignatures,
                readonlyMembers.Count > 0 ? readonlyMembers.ToFrozenSet() : null,
                methodMembers.Count > 0 ? methodMembers.ToFrozenSet() : null,
                readonlyNumberIndex
            ) { ReadonlyStringIndex = readonlyStringIndex, ReadonlySymbolIndex = readonlySymbolIndex,
                SymbolMemberNames = symbolMemberNames.ToFrozenDictionary(ReferenceEqualityComparer.Instance) };
            DefineCompletedInterface(interfaceStmt, genericItfType, pendingImportTypes != _pendingImportTypes);
        }
        else
        {
            TypeInfo.Interface itfType = new(
                interfaceStmt.Name.Lexeme,
                members.ToFrozenDictionary(),
                optionalMembers.ToFrozenSet(),
                stringIndexType,
                numberIndexType,
                symbolIndexType,
                extends,
                callSignatures,
                constructorSignatures,
                readonlyMembers.Count > 0 ? readonlyMembers.ToFrozenSet() : null,
                methodMembers.Count > 0 ? methodMembers.ToFrozenSet() : null,
                ReadonlyNumberIndex: readonlyNumberIndex
            ) { ReadonlyStringIndex = readonlyStringIndex, ReadonlySymbolIndex = readonlySymbolIndex,
                SymbolMemberNames = symbolMemberNames.ToFrozenDictionary(ReferenceEqualityComparer.Instance) };
            DefineCompletedInterface(interfaceStmt, itfType, pendingImportTypes != _pendingImportTypes);
        }

        ValidateInterfaceExtends(interfaceStmt, members, optionalMembers, extends);
        ValidateInterfaceIndexSignatureExtends(interfaceStmt, stringIndexType, numberIndexType, extends);
    }

    /// <summary>
    /// TS2430: every member this interface redeclares must be assignable to the corresponding
    /// member of each extended interface. Runs AFTER the interface is defined in the environment,
    /// so an incorrect extension still leaves the type resolvable (no cascading unknown-type
    /// errors); the thrown error carries the interface name's line, and in recovery mode the
    /// enclosing statement/namespace loop records it and keeps checking sibling declarations.
    /// </summary>
    private void ValidateInterfaceExtends(
        Stmt.Interface interfaceStmt,
        Dictionary<string, TypeInfo> members,
        HashSet<string> optionalMembers,
        FrozenSet<TypeInfo.Interface>? extends)
    {
        if (extends is null) return;
        foreach (var baseItf in extends)
        {
            var baseOptional = baseItf.GetAllOptionalMembers().ToHashSet();
            foreach (var (memberName, baseMemberType) in baseItf.GetAllMembers())
            {
                if (!members.TryGetValue(memberName, out var derivedMemberType)) continue;

                // Optionality: a derived interface may not make a base-required member optional
                // (tsc: "Property 'X' is optional in type 'S' but required in type 'T'").
                if (optionalMembers.Contains(memberName) && !baseOptional.Contains(memberName))
                {
                    var optError = new TypeCheckException(
                        $" Interface '{interfaceStmt.Name.Lexeme}' incorrectly extends interface '{baseItf.Name}'. Property '{memberName}' is optional in type '{interfaceStmt.Name.Lexeme}' but required in type '{baseItf.Name}'.",
                        line: interfaceStmt.Name.Line,
                        tsCode: "TS2430");
                    if (_recoveryMode) { RecordTypeError(optError); break; }
                    throw optError;
                }

                if (!IsCompatible(baseMemberType, derivedMemberType))
                {
                    var error = new TypeCheckException(
                        $" Interface '{interfaceStmt.Name.Lexeme}' incorrectly extends interface '{baseItf.Name}'. Property '{memberName}' of type '{derivedMemberType}' is not assignable to '{baseMemberType}'.",
                        line: interfaceStmt.Name.Line,
                        tsCode: "TS2430");
                    // Interfaces inside a namespace are checked in its (non-recovering) collection
                    // pass — throwing there would abort the namespace's remaining declarations. In
                    // recovery mode record the diagnostic directly and keep going; one error per
                    // offending base matches tsc.
                    if (_recoveryMode) { RecordTypeError(error); break; }
                    throw error;
                }
            }
        }
    }

    /// <summary>
    /// TS2430 index-signature variant: a derived interface's own index signature must be assignable to
    /// the corresponding index signature it inherits from each extended interface. Mirrors
    /// <see cref="ValidateClassIndexSignatureExtends"/> (classes/TS2415) for interfaces, including the
    /// generic case: <c>interface B3&lt;T extends Base&gt; extends A&lt;T&gt; { [x: number]: Derived }</c>
    /// is an error because the inherited index resolves to the open <c>T</c> (the base interface is
    /// flattened with its type arguments substituted in <see cref="FlattenInstantiatedInterface"/>),
    /// which a concrete <c>Derived</c> cannot satisfy. Like <see cref="ValidateInterfaceExtends"/> it
    /// records-and-continues in recovery mode so sibling declarations in the same module/block keep
    /// being checked (#895).
    /// </summary>
    private void ValidateInterfaceIndexSignatureExtends(
        Stmt.Interface interfaceStmt,
        TypeInfo? stringIndexType,
        TypeInfo? numberIndexType,
        FrozenSet<TypeInfo.Interface>? extends)
    {
        if (extends is null) return;
        foreach (var baseItf in extends)
        {
            // tsc reports a single TS2430 per offending base even when both index kinds mismatch.
            foreach (var (derived, baseSub, kind) in new[]
            {
                (stringIndexType, baseItf.StringIndexType, "string"),
                (numberIndexType, baseItf.NumberIndexType, "number"),
            })
            {
                // Only an *overriding* index signature is checked — if the base has none, or the
                // derived doesn't redeclare one, there's nothing to relate.
                if (derived is null || baseSub is null) continue;
                if (!IsCompatible(baseSub, derived))
                {
                    var error = new TypeCheckException(
                        $" Interface '{interfaceStmt.Name.Lexeme}' incorrectly extends interface '{baseItf.Name}'. The '{kind}' index signatures are incompatible.",
                        line: interfaceStmt.Name.Line,
                        tsCode: "TS2430");
                    if (_recoveryMode) { RecordTypeError(error); break; }
                    throw error;
                }
            }
        }
    }

    /// <summary>
    /// Views a class's instance shape (fields, methods, getters — own and inherited) as an
    /// interface, for `interface I extends SomeClass`.
    /// </summary>
    private TypeInfo.Interface ClassAsInterfaceBase(TypeInfo.Class cls)
    {
        Dictionary<string, TypeInfo> members = [];
        HashSet<string> readonlyMembers = [];
        // Non-public members (TypeScript `private`/`protected`) keep their nominal origin so the
        // resulting interface relates them like the class did — a private member is only assignable
        // to/from the identical declaration. The declaring class id matches the source class.
        Dictionary<string, MemberAccessBrand> brands = [];
        TypeInfo? current = cls;
        while (current is TypeInfo.Class c)
        {
            var core = c.Core;
            foreach (var (n, t) in c.FieldTypes)
            {
                if (!members.TryAdd(n, t)) continue;
                RecordMemberBrand(brands, n, core.FieldAccess, core.DeclarationId);
                if (c.ReadonlyFields.Contains(n)) readonlyMembers.Add(n);
            }
            foreach (var (n, t) in c.Methods)
                if (n != "constructor" && members.TryAdd(n, t)) RecordMemberBrand(brands, n, core.MethodAccess, core.DeclarationId);
            foreach (var (n, t) in c.Getters) members.TryAdd(n, t);
            current = GetSuperclass(current);
        }
        return new TypeInfo.Interface(
            cls.Name,
            members.ToFrozenDictionary(),
            FrozenSet<string>.Empty,
            cls.StringIndexType,
            cls.NumberIndexType,
            ReadonlyMembers: readonlyMembers.Count == 0 ? null : readonlyMembers.ToFrozenSet(StringComparer.Ordinal),
            MemberBrands: brands.Count == 0 ? null : brands.ToFrozenDictionary()) { ClassOrigin = cls };
    }

    /// <summary>Records a member's brand when it is non-public (private/protected). Public members
    /// carry no brand — their absence from the map means "public, no nominal origin".</summary>
    private static void RecordMemberBrand(
        Dictionary<string, MemberAccessBrand> brands,
        string name,
        FrozenDictionary<string, AccessModifier> access,
        int declaringClassId)
    {
        if (access.TryGetValue(name, out var mod) && mod != AccessModifier.Public)
            brands[name] = new MemberAccessBrand(mod, declaringClassId);
    }

    /// <summary>
    /// Converts an instantiation of a generic interface (e.g. <c>A&lt;Base&gt;</c>) into a concrete
    /// <see cref="TypeInfo.Interface"/> by substituting the type arguments into its members and
    /// index signatures — the shape `extends A&lt;Base&gt;` needs as a base. Returns null when the
    /// instantiated definition isn't a generic interface.
    /// </summary>
    private TypeInfo.Interface? FlattenInstantiatedInterface(TypeInfo.InstantiatedGeneric ig)
    {
        if (RefreshCompletedInterfaceBinding(ig.GenericDefinition) is not TypeInfo.GenericInterface gi) return null;
        Dictionary<string, TypeInfo> subs = [];
        for (int i = 0; i < gi.TypeParams.Count && i < ig.TypeArguments.Count; i++)
            subs[gi.TypeParams[i].Name] = ig.TypeArguments[i];
        // SubstitutePreservingSignatures (not plain Substitute) so a member or index value that is a
        // construct/call signature — `a: new () => T` resolves to a Record carrying a
        // ConstructorSignature — keeps it through substitution. Plain Substitute rebuilds Records
        // fields-only, collapsing such a member to `{}`, which any derived member then vacuously
        // satisfies, so the interface-extends check (TS2430) never fires under generics (#896). For a
        // non-Record value the helper is identical to Substitute.
        var members = gi.Members.ToDictionary(kv => kv.Key, kv => SubstitutePreservingSignatures(kv.Value, subs));
        var methodMembers = gi.MethodMembers?.ToHashSet(StringComparer.Ordinal) ?? [];
        var optionalMembers = gi.OptionalMembers.ToHashSet(StringComparer.Ordinal);
        var readonlyMembers = gi.ReadonlyMembers?.ToHashSet(StringComparer.Ordinal) ?? [];
        Dictionary<BindingSymbol, string> symbolMembers = gi.SymbolMemberNames is { } declaredSymbols
            ? new(declaredSymbols, ReferenceEqualityComparer.Instance) : new(ReferenceEqualityComparer.Instance);
        foreach (TypeInfo.Interface baseInterface in gi.Extends ?? [])
        {
            foreach (var (symbol, name) in InterfaceSymbolMembers(baseInterface)) symbolMembers.TryAdd(symbol, name);
            var inheritedReadonly = baseInterface.GetAllReadonlyMembers().ToHashSet(StringComparer.Ordinal);
            foreach ((string name, TypeInfo member) in baseInterface.GetAllMembers())
            {
                // Flattened members become own members, so their winning owner's readonly
                // facet must move with them; inherited lookup will no longer supply it.
                if (members.TryAdd(name, SubstitutePreservingSignatures(member, subs)) && inheritedReadonly.Contains(name))
                    readonlyMembers.Add(name);
            }
            foreach (string name in baseInterface.GetAllOptionalMembers())
                optionalMembers.Add(name);
        }
        AddRuntimeDataViewMembers(gi, members, methodMembers);
        AddRuntimeUint8ArrayMembers(gi, members, methodMembers);
        List<TypeInfo.CallSignature>? callSignatures = gi.CallSignatures?.Select(signature =>
        {
            Dictionary<string, TypeInfo> signatureSubs = signature.TypeParams is null
                ? subs
                : subs.Where(pair => signature.TypeParams.All(parameter => parameter.Name != pair.Key))
                    .ToDictionary(StringComparer.Ordinal);
            return CopyEditorSignatureMetadata(signature, signature with
            {
                TypeParams = signature.TypeParams?.Select(parameter => parameter with
                {
                    Constraint = parameter.Constraint is null ? null : SubstitutePreservingSignatures(parameter.Constraint, signatureSubs),
                    Default = parameter.Default is null ? null : SubstitutePreservingSignatures(parameter.Default, signatureSubs)
                }).ToList(),
                ParamTypes = signature.ParamTypes
                    .Select(type => SubstitutePreservingSignatures(type, signatureSubs)).ToList(),
                ReturnType = SubstitutePreservingSignatures(signature.ReturnType, signatureSubs),
            });
        }).ToList();
        List<TypeInfo.ConstructorSignature>? constructorSignatures = gi.ConstructorSignatures?.Select(signature =>
        {
            Dictionary<string, TypeInfo> signatureSubs = signature.TypeParams is null
                ? subs
                : subs.Where(pair => signature.TypeParams.All(parameter => parameter.Name != pair.Key))
                    .ToDictionary(StringComparer.Ordinal);
            return CopyEditorSignatureMetadata(signature, signature with
            {
                ParamTypes = signature.ParamTypes
                    .Select(type => SubstitutePreservingSignatures(type, signatureSubs)).ToList(),
                ReturnType = SubstitutePreservingSignatures(signature.ReturnType, signatureSubs),
            });
        }).ToList();
        return new TypeInfo.Interface(
            $"{gi.Name}<{string.Join(", ", ig.TypeArguments)}>",
            members.ToFrozenDictionary(),
            optionalMembers.ToFrozenSet(StringComparer.Ordinal),
            gi.StringIndexType is null ? null : SubstitutePreservingSignatures(gi.StringIndexType, subs),
            gi.NumberIndexType is null ? null : SubstitutePreservingSignatures(gi.NumberIndexType, subs),
            gi.SymbolIndexType is null ? null : SubstitutePreservingSignatures(gi.SymbolIndexType, subs),
            gi.Extends,
            callSignatures,
            constructorSignatures,
            readonlyMembers.Count > 0 ? readonlyMembers.ToFrozenSet(StringComparer.Ordinal) : null,
            methodMembers.Count > 0 ? methodMembers.ToFrozenSet(StringComparer.Ordinal) : null,
            ReadonlyNumberIndex: gi.ReadonlyNumberIndex)
            { ReadonlyStringIndex = gi.ReadonlyStringIndex, ReadonlySymbolIndex = gi.ReadonlySymbolIndex,
                SymbolMemberNames = symbolMembers.ToFrozenDictionary(ReferenceEqualityComparer.Instance) };
    }

    private void AddRuntimeDataViewMembers(TypeInfo.GenericInterface definition,
        Dictionary<string, TypeInfo> members, HashSet<string> methodMembers)
    {
        // Execution callers retain runtime compatibility with an ES5-rooted library.
        // Only the actual supplied library definition receives these native members;
        // a local interface with the same spelling keeps its own declaration surface.
        if (Options.RespectLoadedLibraries || _defaultLibraryDataViewType is null ||
            !ReferenceEquals(definition, RefreshCompletedInterfaceBinding(_defaultLibraryDataViewType)))
            return;
        foreach (string name in new[] { "getBigInt64", "getBigUint64", "setBigInt64", "setBigUint64" })
        {
            bool getter = name is "getBigInt64" or "getBigUint64";
            var parameters = getter
                ? new List<TypeInfo> { TypeInfo.Primitive.Number, TypeInfo.Primitive.Boolean }
                : new List<TypeInfo> { TypeInfo.Primitive.Number, TypeInfo.BigInt.Shared, TypeInfo.Primitive.Boolean };
            if (members.TryAdd(name, new TypeInfo.Function(parameters,
                getter ? TypeInfo.BigInt.Shared : TypeInfo.Void.Shared, RequiredParams: getter ? 1 : 2)))
                methodMembers.Add(name);
        }
    }

    /// <summary>
    /// Builds a child type environment with a signature's own type parameters defined in it, so
    /// the signature's parameter/return types resolve them as <see cref="TypeInfo.TypeParameter"/>
    /// instead of collapsing to <c>any</c>. Two passes: names are defined unconstrained first so a
    /// constraint can reference a sibling parameter, then redefined with constraints resolved.
    /// </summary>
    private TypeEnvironment ScopedSignatureTypeParamEnv(
        TypeEnvironment parent, List<TypeParam>? typeParams, out List<TypeInfo.TypeParameter>? sigTypeParams)
    {
        var env = new TypeEnvironment(parent);
        if (typeParams is { Count: > 0 })
        {
            using (new EnvironmentScope(this, env))
                sigTypeParams = BuildGenericTypeParameters(typeParams, env);
        }
        else
        {
            sigTypeParams = null;
        }
        return env;
    }
}
