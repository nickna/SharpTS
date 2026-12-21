using System.Collections.Frozen;
using SharpTS.Parsing;
using SharpTS.Runtime.BuiltIns;
using SharpTS.TypeSystem.Exceptions;

namespace SharpTS.TypeSystem;

/// <summary>
/// Class declaration type checking - handles class statements including methods, fields, accessors, and generics.
/// </summary>
public partial class TypeChecker
{
    private Func<IndexedAccessTypeNode, TypeInfo, TypeInfo, TypeInfo?>? _classFieldIndexedAccessResolver;

    private static bool IsClassFieldEntityName(Expr expression) => expression switch
    {
        Expr.Variable => true,
        Expr.Get get => IsClassFieldEntityName(get.Object),
        _ => false
    };

    private void ValidateClassFieldSyntax(Stmt.Field field)
    {
        if (field.IsStatic && field.HasDefiniteAssignmentAssertion)
            RecordTypeError(new TypeCheckException(
                "A definite assignment assertion '!' is not permitted in this context.",
                field.Name.Line, tsCode: "TS1255"));

        // TS1166 permits entity-name keys independently of their symbol type.
        // Other dynamic symbol expressions, such as `[Symbol()]`, remain invalid.
        if (field.ComputedKey != null && CheckExpr(field.ComputedKey) is TypeInfo.Symbol &&
            !IsClassFieldEntityName(field.ComputedKey))
        {
            RecordTypeError(new TypeCheckException(
                "A computed property name in a class property declaration must have a simple literal type or a 'unique symbol' type.",
                line: TryGetExprLine(field.ComputedKey) ?? field.Name.Line, tsCode: "TS1166"));
        }
    }

    /// <summary>
    /// Maps a class computed method/accessor key expression to the canonical well-known-symbol member
    /// name the type system uses (<c>Symbol.iterator</c> → <c>@@iterator</c>,
    /// <c>Symbol.asyncIterator</c> → <c>@@asyncIterator</c>, …) — matching the <c>@@</c> convention the
    /// parser already applies to symbol-keyed members in type/interface positions
    /// (see <c>Parser.Types.cs</c>). Returns null for keys that aren't a static <c>Symbol.&lt;name&gt;</c>
    /// access (an arbitrary computed key, e.g. <c>[myVar]()</c>, isn't modeled as a named member —
    /// it parses and runs but carries no static member type, mirroring computed accessors).
    /// </summary>
    private string? TryGetWellKnownSymbolMemberName(Expr? key) => key switch
    {
        Expr.Get { Object: Expr.Variable { Name.Lexeme: "Symbol" }, Name.Lexeme: var n } => "@@" + n,
        Expr.Variable variable when _environment.Get(variable.Name.Lexeme) is TypeInfo.UniqueSymbol unique
            && unique.DeclarationId.StartsWith("Symbol.", StringComparison.Ordinal) =>
                "@@" + unique.DeclarationId["Symbol.".Length..],
        _ => null
    };

    /// <summary>
    /// The member-dictionary key for a class field: a well-known-symbol computed key
    /// (<c>[Symbol.iterator]</c>) canonicalizes to its <c>@@name</c> so it matches the same member on
    /// an interface/base class in structural comparison; everything else keeps its lexeme. Without this
    /// a symbol-keyed field is stored under the synthetic <c>&lt;computed&gt;</c> lexeme and never lines
    /// up with the interface's <c>@@iterator</c>, producing spurious missing-property errors.
    /// </summary>
    private string? TryGetComputedClassMemberName(Expr? key) => key switch
    {
        Expr.Literal { Value: string name } => name,
        Expr.Literal { Value: double number } => Compilation.RuntimeTypes.FormatNumber(number),
        Expr.Grouping grouping => TryGetComputedClassMemberName(grouping.Expression),
        _ => TryGetWellKnownSymbolMemberName(key)
    };

    private string GetFieldMemberName(Stmt.Field field) =>
        field.ComputedKey != null
            ? (TryGetComputedClassMemberName(field.ComputedKey) ?? field.Name.Lexeme)
            : field.Name.Lexeme;

    private static bool IsLiteralComputedClassMemberKey(Expr? key) => key switch
    {
        Expr.Literal { Value: string or double } => true,
        Expr.Grouping grouping => IsLiteralComputedClassMemberKey(grouping.Expression),
        _ => false
    };

    /// <summary>
    /// CheckModules recovers between root declarations without setting the standalone checker's
    /// recovery flag. A class body needs statement-level recovery too so an error in one method
    /// does not hide later accessor and initialization diagnostics from the same declaration.
    /// Keep this scoped to class bodies: control-flow helpers intentionally catch selected branch
    /// diagnostics themselves and rely on ordinary nested blocks propagating to those catches.
    /// </summary>
    private void CheckClassBodyStatements(List<Stmt> statements, bool recoverComputedSymbolDiagnostics)
    {
        bool enableModuleRecovery = recoverComputedSymbolDiagnostics && !_recoveryMode && _currentModule != null;
        if (enableModuleRecovery)
            _recoveryMode = true;
        try
        {
            HoistClassDeclarations(statements);
            CheckStmtList(statements);
        }
        finally
        {
            if (enableModuleRecovery)
                _recoveryMode = false;
        }
    }

    private TypeInfo BuildDeclaredClassMethodType(Stmt.Function method) => BuildClassMethodSignature(method, validateDefaults: false);

    // Signature collection runs in the caller-owned class type environment and populates
    // the supplied class metadata. Diagnostic recovery and scope restoration remain
    // owned by CheckClassDeclaration, including when collection throws.
    private void CollectComputedClassMethodSignatures(IEnumerable<Stmt.Function> methods, TypeInfo.MutableClass mutableClass)
    {
        // Computed symbol-keyed methods (`[Symbol.iterator]() {...}`) are modeled under their canonical
        // well-known-symbol member name (@@iterator, @@asyncIterator, …) so structural iterability and
        // member lookup see them (#592/#485). They carry the synthetic `<computed>` name, so they are
        // pulled out of the name-keyed overload grouping below and grouped here by canonical name
        // and the applicable static facet — running the SAME overload/duplicate-implementation/static-consistency
        // validation string-named methods get, rather than silently "last one wins" registration.
        // Arbitrary computed keys (e.g. `[v]()`) aren't statically named members and are skipped
        // (still parsed/checked, just untyped — like computed accessors).
        var computedMethods = methods
            .Where(m => m.ComputedKey != null)
            .Select(m => (Method: m, Name: TryGetComputedClassMemberName(m.ComputedKey),
                IsLiteral: IsLiteralComputedClassMemberKey(m.ComputedKey)))
            .Where(x => x.Name != null)
            .ToList();
        var independentlyImplementedSymbols = computedMethods.GroupBy(x => x.Name)
            .Where(group => group.Any(x => x.Method.IsStatic && x.Method.Body != null) &&
                group.Any(x => !x.Method.IsStatic && x.Method.Body != null))
            .Select(group => group.Key!)
            .ToHashSet(StringComparer.Ordinal);
        var computedMethodGroups = computedMethods
            // Ordinary property names have independent static and instance overload groups.
            // A symbol with implementations on both objects does too. A declaration-only
            // opposite facet still belongs to the malformed overload group (TS2387/TS2388).
            .GroupBy(x => (Name: x.Name!, IsStatic: x.IsLiteral || independentlyImplementedSymbols.Contains(x.Name!)
                ? x.Method.IsStatic : (bool?)null))
            .ToList();

        foreach (var group in computedMethodGroups)
        {
            string memberName = group.Key.Name;
            var members = group.Select(x => x.Method).ToList();

            // TS2387/TS2388: tsc requires every declaration in an overload group to agree on
            // static-ness. It compares consecutive pairs in source order and reports the mismatch
            // at the LATER member, choosing the message from the EARLIER member's own static-ness
            // ("must be static" when the earlier one was static, "must not be static" otherwise) —
            // verified against symbolProperty42's exact (line, code) pairs.
            for (int i = 1; i < members.Count; i++)
            {
                if (members[i - 1].IsStatic != members[i].IsStatic)
                {
                    var (msg, code) = members[i - 1].IsStatic
                        ? (" Function overload must be static.", "TS2387")
                        : (" Function overload must not be static.", "TS2388");
                    RecordTypeError(new TypeCheckException(msg, line: members[i].Name.Line, tsCode: code));
                }
            }

            var signatures = members.Where(m => m.Body == null && !m.IsAbstract).ToList();
            var implementations = members.Where(m => m.Body != null).ToList();

            if (implementations.Count > 1)
            {
                // tsc flags EVERY declaration in the group once a second implementation appears —
                // signatures included, not just the implementations.
                foreach (var m in members)
                    RecordTypeError(new TypeCheckException(" Duplicate function implementation.", line: m.Name.Line, tsCode: "TS2393"));
            }
            else if (implementations.Count == 0 && signatures.Count > 0)
            {
                RecordTypeError(new TypeCheckException(
                    " Function implementation is missing or not immediately following the declaration.",
                    line: members[^1].Name.Line, tsCode: "TS2391"));
            }

            // Register the group's type from the single implementation when there is exactly one
            // (the common, error-free case), else the last declaration as a best-effort fallback so
            // an error'd group still gets SOME type. Build the factory signature WITHOUT the
            // generator-return wrapping BuildDeclaredClassMethodType applies: a [Symbol.iterator]()/
            // [Symbol.asyncIterator]() factory must return the iterator type itself (e.g.
            // `Iterator<number>` — what for...of consumes and reads its element from), not
            // Generator<Iterator<number>>. An un-annotated generator factory stays <inferred> here
            // and is filled in by the inferred-return post-pass below as Generator<yieldType>.
            var representative = implementations.Count == 1 ? implementations[0] : members[^1];
            var funcType = BuildClassMethodSignature(representative, wrapGeneratorReturn: false, validateDefaults: false);
            if (implementations.Count == 1 && signatures.Count > 0)
            {
                var publicSignatures = signatures.Select(signature => BuildClassMethodSignature(
                    signature, wrapGeneratorReturn: false, validateDefaults: false)).ToList();
                foreach (var signature in publicSignatures)
                    if (ClassMethodImplementation(funcType).MinArity > ClassMethodImplementation(signature).MinArity)
                        throw new TypeCheckException(
                            $"Implementation of '{memberName}' requires more arguments than an overload signature.",
                            representative.Name.Line, tsCode: "TS2394");
                funcType = BuildClassMethodOverload(publicSignatures, funcType);
            }
            PublishComputedClassMethod(mutableClass, representative, memberName, funcType);
        }
    }

    private void CollectNamedClassMethodSignatures(Stmt.Class classStmt, TypeInfo.MutableClass mutableClass)
    {
        // First pass: collect signatures, grouping overloads
        // Group methods by name to detect overloads (computed-key methods handled above)
        var methodGroups = classStmt.Methods.Where(m => m.ComputedKey == null).GroupBy(m => (m.IsStatic, Name: m.Name.Lexeme)).ToList();

        foreach (var group in methodGroups)
        {
            string methodName = group.Key.Name;
            var methods = group.ToList();

            // Separate overload signatures (null body) from implementations
            var signatures = methods.Where(m => m.Body == null && !m.IsAbstract).ToList();
            var implementations = methods.Where(m => m.Body != null).ToList();
            var abstractDecls = methods.Where(m => m.IsAbstract).ToList();

            // Handle abstract methods (no body, but marked abstract)
            if (abstractDecls.Count > 0)
            {
                if (abstractDecls.Count > 1)
                {
                    throw new TypeCheckException($" Cannot have multiple abstract declarations for method '{methodName}'.", tsCode: "TS2516");
                }
                var abstractMethod = abstractDecls[0];
                var funcType = BuildDeclaredClassMethodType(abstractMethod);

                if (abstractMethod.IsStatic)
                    mutableClass.StaticMethods[methodName] = funcType;
                else
                    mutableClass.Methods[methodName] = funcType;

                (abstractMethod.IsStatic ? mutableClass.StaticMethodAccess : mutableClass.MethodAccess)[methodName] = abstractMethod.Access;
                mutableClass.AbstractMethods.Add(methodName);
                continue;
            }

            // Handle overloaded methods
            if (signatures.Count > 0)
            {
                if (implementations.Count == 0)
                {
                    throw new TypeCheckException($" Overloaded method '{methodName}' has no implementation.", tsCode: "TS2391");
                }
                if (implementations.Count > 1)
                {
                    throw new TypeCheckException($" Overloaded method '{methodName}' has multiple implementations.", tsCode: "TS2393");
                }

                var implementation = implementations[0];
                var signatureTypes = signatures.Select(BuildDeclaredClassMethodType).ToList();
                var implType = BuildDeclaredClassMethodType(implementation);

                // Validate implementation is compatible with all signatures
                foreach (var sig in signatureTypes)
                {
                    if (ClassMethodImplementation(implType).MinArity > ClassMethodImplementation(sig).MinArity)
                    {
                        throw new TypeCheckException($" Implementation of '{methodName}' requires {ClassMethodImplementation(implType).MinArity} arguments but overload signature requires only {ClassMethodImplementation(sig).MinArity}.", tsCode: "TS2394");
                    }
                }

                var overloadedFunc = BuildClassMethodOverload(signatureTypes, implType);
                RegisterEditorPublicSignatures(overloadedFunc, signatureTypes);

                if (implementation.IsStatic)
                    mutableClass.StaticMethods[methodName] = overloadedFunc;
                else
                    mutableClass.Methods[methodName] = overloadedFunc;

                (implementation.IsStatic ? mutableClass.StaticMethodAccess : mutableClass.MethodAccess)[methodName] = implementation.Access;
            }
            else if (implementations.Count == 1)
            {
                // Single non-overloaded method
                var method = implementations[0];
                var funcType = BuildDeclaredClassMethodType(method);

                // Handle ES2022 private methods (#method)
                if (method.IsPrivate)
                {
                    if (method.IsStatic)
                        mutableClass.StaticPrivateMethods[methodName] = funcType;
                    else
                        mutableClass.PrivateMethods[methodName] = funcType;
                }
                else
                {
                    if (method.IsStatic)
                        mutableClass.StaticMethods[methodName] = funcType;
                    else
                        mutableClass.Methods[methodName] = funcType;

                    (method.IsStatic ? mutableClass.StaticMethodAccess : mutableClass.MethodAccess)[methodName] = method.Access;
                }
            }
            else if (implementations.Count > 1)
            {
                throw new TypeCheckException($" Multiple implementations of method '{methodName}' without overload signatures.", tsCode: "TS2393");
            }
        }
    }

    // Runs in the class type-parameter environment and populates the caller-owned mutable signature model.
    private void CollectClassFieldTypes(
        Stmt.Class classStmt, TypeInfo.MutableClass mutableClass, List<TypeInfo.TypeParameter>? classTypeParams)
    {
        // C["field"] names an instance member, even within a static field's
        // annotation. Keep declarations distinct when their spellings coincide.
        Dictionary<string, Stmt.Field> instanceFields = new(StringComparer.Ordinal);
        foreach (var field in classStmt.Fields)
            if (!field.IsStatic && !field.IsPrivate)
                instanceFields.TryAdd(GetFieldMemberName(field), field);

        // Resolve explicit sibling annotations directly from their declarations. Looking
        // through a frozen view of this class here would publish an incomplete signature,
        // and looking through the mutable model would lose forward siblings as `any`.
        Dictionary<Stmt.Field, TypeInfo> resolvedFields = new(ReferenceEqualityComparer.Instance);
        HashSet<Stmt.Field> resolvingFields = new(ReferenceEqualityComparer.Instance);
        HashSet<IndexedAccessTypeNode> annotationAccesses = new(ReferenceEqualityComparer.Instance);
        TypeEnvironment fieldEnvironment = _environment;
        foreach (var field in classStmt.Fields)
            if (field.TypeAnnotationNode is { } annotation)
                CollectAnnotationAccesses(annotation);

        void CollectAnnotationAccesses(TypeNode node)
        {
            if (node is IndexedAccessTypeNode indexed)
                annotationAccesses.Add(indexed);
            foreach (var child in TypeNodeChildren(node))
                CollectAnnotationAccesses(child);
        }

        TypeInfo ResolveFieldType(Stmt.Field field)
        {
            if (resolvedFields.TryGetValue(field, out var resolved))
                return resolved;

            var previousResolver = _classFieldIndexedAccessResolver;
            resolvingFields.Add(field);
            _classFieldIndexedAccessResolver = ResolveSiblingAccess;
            try
            {
                // A dependency belongs to the class scope, even when its reference
                // occurs inside another annotation's generic function signature.
                using var _ = new EnvironmentScope(this, fieldEnvironment);
                resolved = ResolveAnnotation(field.TypeAnnotation, field.TypeAnnotationNode, field)
                    ?? TypeInfo.Any.Shared;
                resolvedFields[field] = resolved;
                return resolved;
            }
            finally
            {
                _classFieldIndexedAccessResolver = previousResolver;
                resolvingFields.Remove(field);
            }
        }

        TypeInfo? ResolveSiblingAccess(IndexedAccessTypeNode indexed, TypeInfo objectType, TypeInfo indexType)
        {
            if (!annotationAccesses.Contains(indexed)
                || indexed.ObjectType is not NamedTypeNode { Name: var objectName }
                || objectName != classStmt.Name.Lexeme
                || indexed.IndexType is not LiteralTypeNode
                || !IsCurrentClassInstance(objectType))
                return null;

            string? memberName = GetLiteralPropertyKey(indexType);
            if (memberName is null || !instanceFields.TryGetValue(memberName, out var dependency)
                || (dependency.TypeAnnotationNode is null && dependency.TypeAnnotation is null)
                || resolvingFields.Contains(dependency))
                return null;

            return WithOptionalPropertyUndefined(ResolveFieldType(dependency), dependency.IsOptional);
        }

        bool IsCurrentClassInstance(TypeInfo type)
        {
            if (type is not TypeInfo.Instance instance) return false;
            if (ReferenceEquals(instance.ClassType, mutableClass)) return true;

            // Explicit C<T> must select this declaration with its current parameters,
            // not another instantiation or a same-spelled parameter in a nested scope.
            if (classTypeParams is not { Count: > 0 }
                || instance.ClassType is not TypeInfo.InstantiatedGeneric
                    { GenericDefinition: TypeInfo.GenericClass generic } instantiated
                || generic.Core.DeclarationId != mutableClass.DeclarationId
                || instantiated.TypeArguments.Count != classTypeParams.Count)
                return false;

            for (int i = 0; i < classTypeParams.Count; i++)
                if (!ReferenceEquals(instantiated.TypeArguments[i], classTypeParams[i]))
                    return false;
            return true;
        }

        // Collect static property types, field access modifiers, and non-static field types
        foreach (var field in classStmt.Fields)
        {
            // Check field decorators
            DecoratorTarget fieldTarget = field.IsStatic ? DecoratorTarget.StaticField : DecoratorTarget.Field;
            CheckDecorators(field.Decorators, fieldTarget);

            string fieldName = GetFieldMemberName(field);
            if (field.TypeAnnotationNode is { } fieldNode &&
                ContainsClassFieldIndexedCycle(fieldNode, classStmt.Name.Lexeme, field, instanceFields))
            {
                RecordTypeError(new TypeCheckException(
                    $"'{fieldName}' is referenced directly or indirectly in its own type annotation.",
                    field.Name.Line,
                    tsCode: "TS2502"));
            }
            TypeInfo fieldType = ResolveFieldType(field);

            ValidateClassFieldSyntax(field);

            // Handle ES2022 private fields (#field)
            if (field.IsPrivate)
            {
                if (field.IsStatic)
                {
                    mutableClass.StaticPrivateFields[fieldName] = fieldType;
                }
                else
                {
                    mutableClass.PrivateFields[fieldName] = fieldType;
                }
            }
            else if (field.IsStatic)
            {
                mutableClass.StaticProperties[fieldName] = fieldType;
            }
            else
            {
                mutableClass.FieldTypes[fieldName] = fieldType;
            }
            if (!field.IsPrivate)
            {
                (field.IsStatic ? mutableClass.StaticFieldAccess : mutableClass.FieldAccess)[fieldName] = field.Access;
            }
            if (field.IsReadonly)
            {
                (field.IsStatic ? mutableClass.StaticReadonlyFields : mutableClass.ReadonlyFields).Add(fieldName);
            }
        }
    }

    private static bool ContainsClassFieldIndexedCycle(
        TypeNode annotation, string className, Stmt.Field field,
        IReadOnlyDictionary<string, Stmt.Field> instanceFields)
    {
        HashSet<Stmt.Field> visited = new(ReferenceEqualityComparer.Instance);
        return Visit(annotation);

        bool Visit(TypeNode node)
        {
            if (node is IndexedAccessTypeNode
                {
                    ObjectType: NamedTypeNode { Name: var objectName },
                    IndexType: LiteralTypeNode { Value: var key }
                } && objectName == className)
            {
                string? memberName = key switch
                {
                    string name => name,
                    double number => Compilation.RuntimeTypes.FormatNumber(number),
                    _ => null
                };
                if (memberName is not null && instanceFields.TryGetValue(memberName, out var dependency))
                {
                    if (ReferenceEquals(dependency, field)) return true;
                    if (visited.Add(dependency) && dependency.TypeAnnotationNode is { } sibling
                        && Visit(sibling))
                        return true;
                }
            }

            foreach (var child in TypeNodeChildren(node))
                if (Visit(child)) return true;
            return false;
        }
    }

    // Requires method signatures to be registered for duplicate detection; keeps pair validation in the same class environment.
    private void CheckDuplicateClassAccessorName(List<Stmt.Function> methods, Stmt.Accessor accessor, TypeInfo.MutableClass owner,
        Dictionary<(bool IsStatic, string Name), int> seenGetters,
        Dictionary<(bool IsStatic, string Name), int> seenSetters)
    {
        string? name = accessor.ComputedKey is null
            ? accessor.Name.Lexeme : TryGetComputedClassMemberName(accessor.ComputedKey);
        if (name is null) return;

        bool hasMethod = accessor.IsStatic ? owner.StaticMethods.ContainsKey(name)
            : name == "constructor" ? owner.ComputedConstructorMethodType is not null
            : owner.Methods.ContainsKey(name);
        var seen = accessor.Kind.Type == TokenType.GET ? seenGetters : seenSetters;
        int line = accessor.ComputedKey is null ? accessor.Name.Line
            : TryGetExprLine(accessor.ComputedKey) ?? accessor.Name.Line;
        if (!hasMethod && seen.TryAdd((accessor.IsStatic, name), line)) return;

        string display = accessor.ComputedKey is not null &&
            !IsLiteralComputedClassMemberKey(accessor.ComputedKey) &&
            name.StartsWith("@@", StringComparison.Ordinal)
                ? $"[Symbol.{name["@@".Length..]}]" : name;
        if (accessor.ComputedKey is not null && name.StartsWith("@@", StringComparison.Ordinal))
        {
            // For a well-known symbol, report the first declaration too.
            int? firstLine = hasMethod
                ? methods.FirstOrDefault(m => m.IsStatic == accessor.IsStatic &&
                    TryGetComputedClassMemberName(m.ComputedKey) == name)?.Name.Line
                : seen[(accessor.IsStatic, name)];
            if (firstLine is int previous)
                RecordTypeError(new TypeCheckException($"Duplicate identifier '{display}'.", previous, tsCode: "TS2300"));
        }
        RecordTypeError(new TypeCheckException(
            $" Duplicate identifier '{display}'.", line: line, tsCode: "TS2300"));
    }

    private void CollectClassAccessorTypes(Stmt.Class classStmt, TypeInfo.MutableClass mutableClass)
    {
        // Collect accessor types
        if (classStmt.Accessors != null)
        {
            // TS2300: two getters (or two setters) with the same name/static-ness are a duplicate
            // identifier — a class, unlike an object literal, can't have two same-kind accessors for
            // one member at all (a get+set PAIR is fine; that's tracked separately below). Covers both
            // plain and well-known-symbol computed names (`get [Symbol.hasInstance]()` declared twice),
            // neither of which had any duplicate-accessor detection before.
            var seenGetters = new Dictionary<(bool IsStatic, string Name), int>();
            var seenSetters = new Dictionary<(bool IsStatic, string Name), int>();
            foreach (var accessor in classStmt.Accessors)
            {
                // Check accessor decorators
                DecoratorTarget accessorTarget = accessor.Kind.Type == TokenType.GET
                    ? DecoratorTarget.Getter
                    : DecoratorTarget.Setter;
                CheckDecorators(accessor.Decorators, accessorTarget);

                CheckDuplicateClassAccessorName(classStmt.Methods, accessor, mutableClass, seenGetters, seenSetters);

                string? canonicalName = accessor.ComputedKey != null
                    ? TryGetWellKnownSymbolMemberName(accessor.ComputedKey)
                    : accessor.Name.Lexeme;

                // Arbitrary computed names have no stable member identity. Well-known and augmented
                // unique symbols do, and use the same @@ key as interfaces/object literals.
                if (canonicalName == null)
                {
                    continue;
                }

                string propName = canonicalName;
                PublishAccessorReadAccess(mutableClass, accessor, propName);

                if (accessor.Kind.Type == TokenType.GET)
                {
                    TypeInfo getterRetType = accessor.ReturnType != null
                        ? ResolveAnnotation(accessor.ReturnType, accessor.ReturnTypeNode, accessor, EditorAnnotationSlot.Return)!
                        : TypeInfo.Inferred.Shared;
                    (accessor.IsStatic ? mutableClass.StaticGetters : mutableClass.Getters)[propName] = getterRetType;

                    // Track abstract getters
                    if (accessor.IsAbstract && !accessor.IsStatic)
                    {
                        mutableClass.AbstractGetters.Add(propName);
                    }
                }
                else // SET
                {
                    TypeInfo paramType = accessor.SetterParam?.Type != null
                        ? ResolveAnnotation(accessor.SetterParam.Type, accessor.SetterParam.TypeAnnotationNode, accessor.SetterParam)!
                        : TypeInfo.Inferred.Shared;
                    (accessor.IsStatic ? mutableClass.StaticSetters : mutableClass.Setters)[propName] = paramType;

                    // Track abstract setters
                    if (accessor.IsAbstract && !accessor.IsStatic)
                    {
                        mutableClass.AbstractSetters.Add(propName);
                    }
                }
            }

            // Validate that getter/setter pairs have matching types
            foreach (var propName in mutableClass.Getters.Keys.Intersect(mutableClass.Setters.Keys))
            {
                // Accessors colliding with a method do not form a valid pair.
                if (mutableClass.Methods.ContainsKey(propName)) continue;
                TypeInfo getterType = mutableClass.Getters[propName];
                TypeInfo setterType = mutableClass.Setters[propName];
                if (getterType is TypeInfo.Inferred && setterType is not TypeInfo.Inferred)
                {
                    mutableClass.Getters[propName] = setterType;
                }
                else if (setterType is TypeInfo.Inferred && getterType is not TypeInfo.Inferred)
                {
                    mutableClass.Setters[propName] = getterType;
                }
            }
            ValidateStaticAccessorPairs(mutableClass);
            ValidateAccessorAccessibility(classStmt.Accessors);
        }
    }

    private void ValidateAccessorAccessibility(IReadOnlyList<Stmt.Accessor>? accessors)
    {
        if (accessors is null) return;
        foreach (var group in accessors.GroupBy(a => (a.IsStatic, Name: ClassAccessorName(a))))
        {
            if (group.Key.Name is null) continue;
            var getter = group.FirstOrDefault(a => a.Kind.Type == TokenType.GET);
            var setter = group.FirstOrDefault(a => a.Kind.Type == TokenType.SET);
            if (getter is null || setter is null) continue;
            static int Accessibility(AccessModifier access) => access switch
            {
                AccessModifier.Public => 2,
                AccessModifier.Protected => 1,
                _ => 0
            };
            if (Accessibility(getter.Access) >= Accessibility(setter.Access)) continue;
            foreach (var accessor in new[] { getter, setter })
                RecordTypeError(new TypeCheckException(
                    "A get accessor must be at least as accessible as the setter.",
                    accessor.Name.Line, tsCode: "TS2808"));
        }
    }

    private void PublishAccessorReadAccess(
        TypeInfo.MutableClass mutableClass, Stmt.Accessor accessor, string name)
    {
        var key = (accessor.IsStatic, name);
        if (accessor.Kind.Type == TokenType.SET)
            mutableClass.AccessorSetterAccess[key] = accessor.Access;
        else
            mutableClass.AccessorSetterAccess.TryAdd(key, null);

        var getters = accessor.IsStatic ? mutableClass.StaticGetters : mutableClass.Getters;
        if (accessor.Kind.Type == TokenType.GET || !getters.ContainsKey(name))
            // A paired setter's visibility does not restrict reads through a
            // public getter, regardless of the declarations' source order.
            (accessor.IsStatic ? mutableClass.StaticFieldAccess : mutableClass.FieldAccess)[name] = accessor.Access;
    }

    // Resolves auto-accessors in the active class environment, mutating signatures before the caller freezes them.
    private void CollectClassAutoAccessorTypes(Stmt.Class classStmt, TypeInfo.MutableClass mutableClass, TypeInfo? superclass)
    {
        // Collect auto-accessor types (TypeScript 4.9+)
        if (classStmt.AutoAccessors != null)
        {
            foreach (var autoAccessor in classStmt.AutoAccessors)
            {
                // Check auto-accessor decorators (Stage 3: kind = "accessor")
                DecoratorTarget accessorTarget = DecoratorTarget.Getter; // Use Getter target for auto-accessors
                CheckDecorators(autoAccessor.Decorators, accessorTarget);

                string propName = autoAccessor.Name.Lexeme;

                // Determine the type from annotation or initializer
                TypeInfo accessorType;
                if (autoAccessor.TypeAnnotation != null)
                {
                    accessorType = ResolveAnnotation(autoAccessor.TypeAnnotation, autoAccessor.TypeAnnotationNode, autoAccessor)!;
                }
                else
                {
                    accessorType = TypeInfo.Any.Shared;
                }

                // Register as getter (always available)
                (autoAccessor.IsStatic ? mutableClass.StaticGetters : mutableClass.Getters)[propName] = accessorType;
                (autoAccessor.IsStatic ? mutableClass.StaticFieldAccess : mutableClass.FieldAccess)[propName] = autoAccessor.Access;

                // Register as setter (unless readonly)
                if (!autoAccessor.IsReadonly)
                {
                    (autoAccessor.IsStatic ? mutableClass.StaticSetters : mutableClass.Setters)[propName] = accessorType;
                }

                // Track as auto-accessor for decorator context
                mutableClass.AutoAccessors.Add(propName);
                // Frozen static properties otherwise lose their accessor identity when
                // the getter map is projected into StaticProperties.
                mutableClass.AccessorSetterAccess[(autoAccessor.IsStatic, propName)] =
                    autoAccessor.IsReadonly ? null : autoAccessor.Access;

                // Validate override if specified
                if (autoAccessor.IsOverride)
                {
                    if (superclass == null)
                    {
                        throw new TypeCheckException($" Cannot use 'override' for auto-accessor '{propName}' in a class that does not extend another class.", tsCode: "TS4112");
                    }

                    // Static accessor reads are published on the constructor's
                    // property map; instance accessors keep their getter map.
                    bool parentHasGetter = false;
                    TypeInfo? currentSuperclass = superclass;
                    while (currentSuperclass != null)
                    {
                        bool hasMatchingGetter = autoAccessor.IsStatic
                            ? GetStaticProperties(currentSuperclass)?.ContainsKey(propName) == true
                            : GetGetters(currentSuperclass)?.ContainsKey(propName) == true;
                        if (hasMatchingGetter)
                        {
                            parentHasGetter = true;
                            break;
                        }
                        currentSuperclass = GetSuperclass(currentSuperclass);
                    }

                    if (!parentHasGetter)
                    {
                        throw new TypeCheckException($" Auto-accessor '{propName}' uses 'override' but parent class has no accessor with this name.", tsCode: "TS4113");
                    }
                }
            }
            PublishStaticAccessorTypes(mutableClass);
        }
    }

    // Owns the static-block environment and context flags; restores them even when body checking throws.
    private void CheckClassStaticBlocks(Stmt.Class classStmt, TypeInfo.Class classTypeForBody)
    {
        // Type-check static blocks
        if (classStmt.StaticInitializers != null)
        {
            foreach (var initializer in classStmt.StaticInitializers)
            {
                if (initializer is Stmt.StaticBlock block)
                {
                    // Each static block owns its lexical bindings; only the class context is shared.
                    var staticBlockEnv = new TypeEnvironment(_environment);
                    staticBlockEnv.Define("this", classTypeForBody);
                    RegisterEditorScope(block, staticBlockEnv);
                    using var _ = new EnvironmentScope(this, staticBlockEnv);
                    bool previousInStaticBlock = _inStaticBlock;
                    bool previousInStaticMethod = _inStaticMethod;
                    bool previousGlobalThis = _currentArrowCapturesScriptGlobalThis;
                    var previousClass = _currentClass;
                    var previousThisType = _currentFunctionThisType;
                    _inStaticBlock = true;
                    _inStaticMethod = true;
                    _currentArrowCapturesScriptGlobalThis = false;
                    _privateNameEnclosingClasses.Push(previousClass);
                    _currentClass = classTypeForBody;
                    _currentFunctionThisType = classTypeForBody;

                    try
                    {
                        HoistVarDeclarations(block.Body);
                        CheckBlock(block.Body, staticBlockEnv);
                    }
                    finally
                    {
                        _inStaticBlock = previousInStaticBlock;
                        _inStaticMethod = previousInStaticMethod;
                        _currentArrowCapturesScriptGlobalThis = previousGlobalThis;
                        _privateNameEnclosingClasses.Pop();
                        _currentClass = previousClass;
                        _currentFunctionThisType = previousThisType;
                    }
                }
            }
        }
    }

    private void CheckClassDeclaration(Stmt.Class classStmt)
    {
        bool previousRecoveryMode = _recoveryMode;
        ForwardClassDeclaration? checkingForward = null;
        bool wasCheckingDeclaration = false;
        // Match generic-function diagnostics in module mode: independent class fields and members
        // must still be checked after one generic relationship error.
        if (_currentModule != null && classStmt.TypeParams is { Count: > 0 })
            _recoveryMode = true;
        try
        {
            BindingSymbol classSymbol = RegisterValueDeclaration(classStmt.Name);
            if (_forwardClassDeclarations.TryGetValue(classSymbol, out var forwardDeclaration) &&
                ReferenceEquals(forwardDeclaration.Environment, _environment))
            {
                checkingForward = forwardDeclaration;
                wasCheckingDeclaration = checkingForward.IsCheckingDeclaration;
                checkingForward.IsCheckingDeclaration = true;
            }
            // The same AST declaration is checked in preparatory and authoritative module passes.
            // Derive its nominal class identity from the stable binding rather than allocating a new
            // identity per pass; otherwise `var s: S` looks like a conflicting TS2403 redeclaration
            // even though both displayed types are the very same source class.
            int declarationId = -classSymbol.Id;

            bool recoverComputedSymbolDiagnostics =
                classStmt.Fields.Any(field => TryGetWellKnownSymbolMemberName(field.ComputedKey) != null) ||
                classStmt.Methods.Any(method => TryGetComputedClassMemberName(method.ComputedKey) != null) ||
                (classStmt.Accessors?.Any(accessor => TryGetWellKnownSymbolMemberName(accessor.ComputedKey) != null) ?? false);

            // Check class decorators
            CheckDecorators(classStmt.Decorators, DecoratorTarget.Class);

            // For declare classes (ambient declarations), skip body checking
            // These are external type declarations (e.g., @DotNetType)
            if (classStmt.IsDeclare)
            {
                CheckDeclareClass(classStmt, declarationId);
                return;
            }

            var (classTypeEnv, classTypeParams, superclass) = CreateClassTypeEnvironment(classStmt);

            CheckClassSuperclassDeclarationOrder(classStmt);

            // Create mutable class early so self-references in method return types work.
            // This allows methods like "next(): Node" to correctly resolve the return type.
            // The mutable class is populated during signature collection and frozen at the end.
            var mutableClass = _environment.GetLocalTypeBinding(classStmt.Name.Lexeme) is
                TypeInfo.MutableClass preregisteredClass && preregisteredClass.DeclarationId == declarationId
                    ? preregisteredClass
                    : new TypeInfo.MutableClass(classStmt.Name.Lexeme, declarationId);
            mutableClass.Superclass = superclass;
            mutableClass.ResetFrozenCache();
            _newTargetSourceTypes[classStmt] = mutableClass;
            mutableClass.IsAbstract = classStmt.IsAbstract;
            RegisterSourceClassMembers(classStmt, mutableClass);
            MarkEditorBodyEntered(classStmt);
            classTypeEnv.Define(classStmt.Name.Lexeme, mutableClass);
            // A module's preparatory pass may have published an older type facet.
            // Keep nongeneric self annotations on this declaration's live signature;
            // explicit generic references still need their prepared GenericClass facet.
            if (classTypeParams is not { Count: > 0 })
                classTypeEnv.DefineType(classStmt.Name.Lexeme, mutableClass);
            BindEditorClassSelf(classStmt, classTypeEnv, mutableClass);
            // `this` in an instance method signature is the polymorphic instance type, not the
            // global object. Make it visible while collecting signatures so `K extends keyof this`
            // and `value: this[K]` retain their indexed-access relationship.
            classTypeEnv.Define("this", new TypeInfo.Instance(mutableClass));

            _forwardClassTypeShadows.TryGetValue(mutableClass, out var ownedForward);
            bool wasResolving = ownedForward?.IsResolving ?? false;
            if (ownedForward is not null)
            {
                ownedForward.TypeParameters = classTypeParams;
                ownedForward.IsResolving = true;
            }
            try
            {
                using (new EnvironmentScope(this, classTypeEnv))
                {
                    CollectClassIndexSignatures(classStmt, mutableClass);
                    CollectComputedClassMethodSignatures(classStmt.Methods, mutableClass);
                    CollectNamedClassMethodSignatures(classStmt, mutableClass);
                    CollectClassFieldTypes(classStmt, mutableClass, classTypeParams);
                    CollectClassAccessorTypes(classStmt, mutableClass);
                    CollectClassAutoAccessorTypes(classStmt, mutableClass, superclass);
                }
            }
            finally
            {
                if (ownedForward is not null)
                    ownedForward.IsResolving = wasResolving;
            }

            // Recursive annotations can request a frozen view mid-collection.
            // Publication must include every member added after that snapshot.
            mutableClass.ResetFrozenCache();
            TypeInfo.Class classTypeForBody = PublishInitialClassType(classStmt, mutableClass, classTypeParams);

            bool anyInferredFieldTypeResolved = CheckClassFieldInitializers(
                classStmt, classStmt.Fields, mutableClass, classTypeEnv, classTypeParams,
                out var fieldsWithUnresolvedGetters);
            using (new EnvironmentScope(this, classTypeEnv))
                anyInferredFieldTypeResolved |= CheckClassAutoAccessorInitializers(classStmt, mutableClass);
            if (anyInferredFieldTypeResolved)
            {
                classTypeForBody = PublishInitialClassType(classStmt, mutableClass, classTypeParams);
                _compatibilityCache = null;
                _identityCompatibilityCache = null;
            }

            if (CheckClassMethodParameterDefaults(classStmt.Methods, mutableClass, classTypeEnv))
            {
                RevalidateClassFieldInitializers(classStmt, classStmt.Fields, mutableClass, classTypeEnv, classTypeParams);
                classTypeForBody = PublishInitialClassType(classStmt, mutableClass, classTypeParams);
            }

            if (fieldsWithUnresolvedGetters is null)
                ValidateDeclaredClassInterfaces(classStmt, classTypeForBody, classTypeParams);

            ValidateDeclaredClassMembers(classStmt, classTypeForBody, classTypeParams, classTypeEnv);

            CheckClassStaticBlocks(classStmt, classTypeForBody);
            if (classStmt.StaticInitializers?.Any(initializer => initializer is Stmt.StaticBlock) == true)
                RevalidateClassFieldInitializers(classStmt, classStmt.Fields, mutableClass, classTypeEnv, classTypeParams);
            var staticBlockExit = classStmt.StaticInitializers?.Any(initializer => initializer is Stmt.StaticBlock) == true
                ? CaptureValueFlow() : null;

            TypeEnvironment classEnv = CreateClassBodyEnvironment(
                classStmt, classTypeForBody, classTypeParams, superclass);
            TypeEnvironment prevEnv = _environment;
            TypeInfo.Class? prevClass = _currentClass;

            _environment = classEnv;
            _privateNameEnclosingClasses.Push(prevClass);
            _currentClass = classTypeForBody;

            // Set when a method's inferred (un-annotated) return type is resolved during the body
            // pass below. The class was frozen with <inferred> placeholders before this pass, so
            // when this is true the frozen class is rebuilt and re-published afterwards (#658/#661).
            bool anyInferredMethodReturnResolved = false;

            var previousGetterScope = _fieldGetterScope;
            _fieldGetterScope = CreatePrivateGetterBodyScope(classStmt.Methods, mutableClass, classEnv);
            try
            {
                anyInferredMethodReturnResolved = CheckClassMethodBodies(
                    classStmt.Methods, classStmt.IsDeclare, classTypeForBody, mutableClass, prevEnv, recoverComputedSymbolDiagnostics);
                anyInferredMethodReturnResolved |= CheckClassAccessorBodies(
                    classStmt.Accessors, mutableClass, recoverComputedSymbolDiagnostics);
            }
            finally
            {
                _fieldGetterScope = previousGetterScope;
                _environment = prevEnv;
                _privateNameEnclosingClasses.Pop();
                _currentClass = prevClass;
                // Method/accessor bodies are deferred; their checked writes cannot change
                // the flow established by eagerly executed static blocks.
                if (staticBlockExit is not null) RestoreValueFlow(staticBlockExit);
            }

            if (anyInferredMethodReturnResolved && fieldsWithUnresolvedGetters is { Count: > 0 })
            {
                bool resolvedFields = RevalidateClassFieldInitializers(
                    classStmt, classStmt.Fields, mutableClass, classTypeEnv, classTypeParams, fieldsWithUnresolvedGetters);
                anyInferredFieldTypeResolved |= resolvedFields;
                if (resolvedFields)
                    RecheckInferredClassMethodReturns(classStmt.Methods, mutableClass, classEnv, classStmt.Name,
                        classTypeParams, recoverComputedSymbolDiagnostics);
            }

            CheckStrictPropertyInitialization(classStmt, mutableClass);

            RepublishInferredClassType(
                classStmt, mutableClass, classTypeParams, anyInferredMethodReturnResolved, anyInferredFieldTypeResolved);

            // Symbol-index conformance (TS2411) runs HERE — after method bodies — so an un-annotated
            // `[Symbol.x]()` method carries its inferred return type rather than the <inferred> placeholder
            // it held at the string-index check earlier (ValidateClassPropertiesAgainstIndex).
            mutableClass.ResetFrozenCache();
            var resolvedClass = mutableClass.Freeze();
            if (fieldsWithUnresolvedGetters is not null)
                ValidateDeclaredClassInterfaces(classStmt, resolvedClass, classTypeParams);
            ValidateClassMembersAgainstSymbolIndex(classStmt, resolvedClass);
            ValidateStaticOverrideCompatibility(classStmt, resolvedClass);
            PublishForwardClassConstructor(mutableClass,
                classTypeParams is { Count: > 0 } ? mutableClass.FreezeGeneric(classTypeParams) : resolvedClass,
                complete: true);
        }
        finally
        {
            if (checkingForward is not null) checkingForward.IsCheckingDeclaration = wasCheckingDeclaration;
            _recoveryMode = previousRecoveryMode;
        }
    }

    // Returns whether mutable metadata changed and the frozen class must be republished.
    private bool CheckClassMethodBodies(
        IReadOnlyList<Stmt.Function> methods,
        bool isAmbient,
        TypeInfo.Class classTypeForBody,
        TypeInfo.MutableClass mutableClass,
        TypeEnvironment outerEnvironment,
        bool recoverComputedSymbolDiagnostics,
        bool provisionalGetter = false,
        bool reinferReturn = false)
    {
        bool anyInferredMethodReturnResolved = false;
        // Only check methods that have bodies (skip overload signatures).
        var ordered = ClassMethodsInCheckOrder(methods);
        if (provisionalGetter || reinferReturn)
        {
            foreach (var method in ordered) CheckMethod(method);
        }
        else
        {
            CheckClassMethodsInDependencyOrder(ordered, mutableClass, CheckMethod);
        }
        return anyInferredMethodReturnResolved;

        void CheckMethod(Stmt.Function method)
        {
            ValidatePrivateSetterReturns(method);
            // Check method decorators
            DecoratorTarget methodTarget = method.IsStatic ? DecoratorTarget.StaticMethod : DecoratorTarget.Method;
            CheckDecorators(method.Decorators, methodTarget);

            // Check parameter decorators
            foreach (var param in method.Parameters)
            {
                CheckDecorators(param.Decorators, DecoratorTarget.Parameter);
            }

            // Methods and constructors both arrive here (the constructor is a Method named
            // "constructor"), and only implementations do — the Where(Body != null) filter
            // above already excluded overload signatures.
            TypeInfo? accessorParameter = InferPrivateAccessorSetterParameter(method, mutableClass);
            if (accessorParameter is null)
                ReportImplicitAnyParameters(method.Parameters, isAmbient: isAmbient || method.IsAbstract);

            // For static methods, use a different environment without this/super
            TypeEnvironment methodEnv;
            if (method.IsStatic)
            {
                methodEnv = new TypeEnvironment(outerEnvironment); // No this/super
            }
            else
            {
                methodEnv = new TypeEnvironment(_environment);
            }

            // Get the method type (could be Function or OverloadedFunction)
            RegisterEditorScope(method, methodEnv, EditorScopeKind.Function, EditorSyntaxRole.Whole);
            // For ES2022 private methods, look in PrivateMethodTypes/StaticPrivateMethodTypes
            TypeInfo declaredMethodType;
            if (method.ComputedKey != null)
            {
                // Computed symbol-keyed methods carry the `<computed>` name, so they aren't keyed
                // in the method dictionaries by a static name. Well-known ones are stored under their
                // @@name; reuse that type. An arbitrary computed key has no modeled member — build a
                // signature inline just to bind parameter types for the body check.
                string? memberName = TryGetComputedClassMemberName(method.ComputedKey);
                var computedDict = method.IsStatic ? classTypeForBody.StaticMethods : classTypeForBody.Methods;
                if (!method.IsStatic && memberName == "constructor" &&
                    classTypeForBody.Core.ComputedConstructorMethodType is { } constructorMethod)
                {
                    declaredMethodType = constructorMethod;
                }
                else if (memberName != null && computedDict.TryGetValue(memberName, out var computedType))
                {
                    declaredMethodType = computedType;
                }
                else
                {
                    declaredMethodType = _classMethodSignatures.TryGetValue(method, out var signature)
                        ? ClassMethodCallable(signature.Body, signature.Parameters)
                        : BuildClassMethodSignature(method, wrapGeneratorReturn: false);
                }
            }
            else if (method.IsPrivate)
            {
                declaredMethodType = method.IsStatic
                    ? classTypeForBody.StaticPrivateMethodTypes[method.Name.Lexeme]
                    : classTypeForBody.PrivateMethodTypes[method.Name.Lexeme];
            }
            else
            {
                declaredMethodType = method.IsStatic
                    ? classTypeForBody.StaticMethods[method.Name.Lexeme]
                    : classTypeForBody.Methods[method.Name.Lexeme];
            }

            TypeInfo.Function methodType = ClassMethodBodySignature(method, methodEnv);
            if (reinferReturn)
                methodType = methodType with { ReturnType = TypeInfo.Inferred.Shared };
            if (accessorParameter is not null)
                methodType = methodType with { ParamTypes = [accessorParameter] };

            if (methodType.ThisType is { } explicitMethodThis)
                methodEnv.Define("this", explicitMethodThis);

            // A script/namespace declaration can be checked once during module collection and
            // again authoritatively. Re-resolve an explicit return annotation in the current
            // pass so an earlier placeholder (notably a namespace-local interface) cannot leave
            // the body permissively typed as any.
            if (method.ReturnType != null)
            {
                TypeInfo currentReturn;
                using (new EnvironmentScope(this, methodEnv))
                    currentReturn = ResolveAnnotation(method.ReturnType, method.ReturnTypeNode, method, EditorAnnotationSlot.Return)!;
                methodType = methodType with { ReturnType = currentReturn };
            }

            // Body-scope binding widens a bare `?`-optional parameter with `| undefined` (the
            // caller may omit it) — the method's own callable signature (methodType) keeps the
            // declared type.
            var bodyParamTypes = WidenOptionalParamsForBody(methodType.ParamTypes, method.Parameters);
            for (int i = 0; i < method.Parameters.Count; i++)
            {
                DeclareParameterValue(
                    methodEnv,
                    method.Parameters[i],
                    bodyParamTypes[i]);
            }

            // Save and set context - method bodies are isolated from outer loop/switch/label context
            TypeEnvironment previousEnvFunc = _environment;
            TypeInfo? previousReturnFunc = _currentFunctionReturnType;
            TypeInfo? previousThisTypeFunc = _currentFunctionThisType;
            var previousInferredFunc = _inferredReturnTypes;
            var previousInferredYieldFunc = _inferredYieldTypes;
            bool previousInStatic = _inStaticMethod;
            bool previousInAsyncFunc = _inAsyncFunction;
            bool previousInGeneratorFunc = _inGeneratorFunction;
            int previousLoopDepthFunc = _loopDepth;
            int previousSwitchDepthFunc = _switchDepth;
            var previousActiveLabelsFunc = new Dictionary<string, ActiveLabel>(_activeLabels);

            bool inferringMethodReturn = methodType.ReturnType is TypeInfo.Inferred;
            _environment = methodEnv;
            MarkEditorBodyEntered(method);
            if (inferringMethodReturn)
            {
                _inferredReturnTypes = new List<TypeInfo>();
                _currentFunctionReturnType = TypeInfo.Inferred.Shared;
            }
            else
            {
                _currentFunctionReturnType = methodType.ReturnType;
            }
            // Collect yield operand types only while inferring a generator method's type (#548).
            _inferredYieldTypes = inferringMethodReturn && method.IsGenerator ? new List<TypeInfo>() : null;
            _currentFunctionThisType = methodType.ThisType;
            _inStaticMethod = method.IsStatic;
            _inAsyncFunction = method.IsAsync;
            _inGeneratorFunction = method.IsGenerator;
            _loopDepth = 0;
            _switchDepth = 0;
            _activeLabels.Clear();

            // Isolate the narrowing context for this method body so narrowings
            // from `if (x) return;` don't leak into sibling methods/accessors.
            PushEmptyNarrowingScope();
            PushDefiniteAssignmentScope();

            try
            {
                // Abstract methods have no body to check
                if (method.Body != null)
                {
                    // Method bodies have ordinary function-declaration and lexical hoisting
                    // semantics. GeneratorArrowLifter appends a synthesized __genArrow_N
                    // declaration after the earlier forwarding reference, so predeclare both
                    // declaration kinds before the source-order body pass.
                    HoistFunctionDeclarations(method.Body, hoistBodyVars: true);
                    HoistLexicalDeclarations(method.Body);
                    RecordStableCaptureParameters(method.Parameters, method.Body);
                    CheckClassBodyStatements(method.Body, recoverComputedSymbolDiagnostics);

                    // #367/#372: object-slot number/boolean-typed locals, parameters, and returns
                    // that an `any`/`undefined` value may have left holding the sentinel, so they
                    // are not coerced to NaN/false.
                    MarkUndefinedReachableNumericSlots(method.Body, method.Parameters);
                }

                // Resolve inferred method return type
                if (inferringMethodReturn && method.Body != null)
                {
                    var collected = _inferredReturnTypes!;
                    _inferredReturnTypes = null;

                    TypeInfo inferredReturn;
                    if (collected.Count == 0)
                    {
                        inferredReturn = TypeInfo.Void.Shared;
                    }
                    else
                    {
                        var distinct = collected.Distinct(TypeInfoEqualityComparer.Instance).ToList();
                        inferredReturn = CollapseOrCreateUnion(distinct);
                    }

                    if (!method.IsGenerator)
                        inferredReturn = WidenInferredClassMemberReturn(method.Body, inferredReturn);

                    // A generator method's type argument is its YIELD type (#548), not the
                    // `return`-derived inferredReturn; a non-generator async method wraps in Promise.
                    // The resolved type is re-published below (anyInferredMethodReturnResolved), so
                    // `new C().m()` reads the real Generator<…>/Promise<…> at the call site rather than
                    // the `<inferred>` placeholder (#658/#661; the generator-method face was #687).
                    if (method.IsGenerator)
                        inferredReturn = BuildInferredGeneratorType(_inferredYieldTypes!, method.IsAsync);
                    else if (method.IsAsync && inferredReturn is not TypeInfo.Void)
                        inferredReturn = new TypeInfo.Promise(inferredReturn);

                    // Update the method type in the class. Computed symbol-keyed methods are keyed
                    // by their @@name (e.g. @@iterator), not the synthetic `<computed>` lexeme; an
                    // arbitrary computed key (no well-known @@name) carries no static member to update.
                    var updatedMethodType = provisionalGetter
                        ? methodType with { ReturnType = inferredReturn }
                        : UpdateClassMethodReturn(method, declaredMethodType, methodType, inferredReturn);
                    string? mName = method.ComputedKey != null
                        ? TryGetComputedClassMemberName(method.ComputedKey)
                        : method.Name.Lexeme;
                    if (mName != null)
                    {
                        if (method.ComputedKey != null)
                        {
                            PublishComputedClassMethod(mutableClass, method, mName, updatedMethodType);
                        }
                        else if (method.IsPrivate)
                        {
                            if (method.IsStatic) mutableClass.StaticPrivateMethods[mName] = updatedMethodType;
                            else mutableClass.PrivateMethods[mName] = updatedMethodType;
                            if (method.PrivateAccessorName is not null)
                            {
                                mutableClass.ResetFrozenCache();
                                _currentClass = classTypeForBody = mutableClass.Freeze();
                            }
                        }
                        else
                        {
                            if (method.IsStatic) mutableClass.StaticMethods[mName] = updatedMethodType;
                            else mutableClass.Methods[mName] = updatedMethodType;
                        }
                        // The frozen class call sites read still holds the <inferred> placeholder for
                        // this method; flag a rebuild after the body pass (#658/#661).
                        anyInferredMethodReturnResolved = true;
                    }
                }

                if (_strictNullChecks && !inferringMethodReturn && method.Body is not null &&
                    methodType.ReturnType is not TypeInfo.Void &&
                    methodType.ReturnType is not TypeInfo.Generator &&
                    methodType.ReturnType is not TypeInfo.AsyncGenerator &&
                    methodType.ReturnType is not TypeInfo.TypePredicate { IsAssertion: true } &&
                    methodType.ReturnType is not TypeInfo.AssertsNonNull &&
                    !method.IsGenerator && !method.IsAsync &&
                    !DoesBlockDefinitelyReturn(method.Body))
                {
                    throw new TypeCheckException(
                        $"Function '{method.Name.Lexeme}' must return a value of type '{methodType.ReturnType}'.",
                        method.Name.Line,
                        tsCode: "TS2366");
                }
            }
            finally
            {
                PopDefiniteAssignmentScope();
                PopNarrowingScope();
                _environment = previousEnvFunc;
                _currentFunctionReturnType = previousReturnFunc;
                _currentFunctionThisType = previousThisTypeFunc;
                _inferredReturnTypes = previousInferredFunc;
                _inferredYieldTypes = previousInferredYieldFunc;
                _inStaticMethod = previousInStatic;
                _inAsyncFunction = previousInAsyncFunc;
                _inGeneratorFunction = previousInGeneratorFunc;
                _loopDepth = previousLoopDepthFunc;
                _switchDepth = previousSwitchDepthFunc;
                _activeLabels.Clear();
                foreach (var kvp in previousActiveLabelsFunc)
                    _activeLabels[kvp.Key] = kvp.Value;
            }
        }
    }

    private bool CheckClassAccessorBodies(
        List<Stmt.Accessor>? accessors,
        TypeInfo.MutableClass mutableClass,
        bool recoverComputedSymbolDiagnostics)
    {
        bool anyInferredMethodReturnResolved = false;
        // Check accessor bodies
        if (accessors != null)
        {
            foreach (var accessor in accessors)
            {
                TypeEnvironment accessorEnv = new TypeEnvironment(_environment);
                RegisterEditorScope(accessor, accessorEnv, EditorScopeKind.Function);
                string? accessorName = accessor.ComputedKey != null
                    ? TryGetWellKnownSymbolMemberName(accessor.ComputedKey)
                    : accessor.Name.Lexeme;

                var getters = accessor.IsStatic ? mutableClass.StaticGetters : mutableClass.Getters;
                var setters = accessor.IsStatic ? mutableClass.StaticSetters : mutableClass.Setters;
                TypeInfo accessorReturnType;
                if (accessor.Kind.Type == TokenType.GET)
                {
                    accessorReturnType = accessorName != null
                        ? getters[accessorName]
                        : (accessor.ReturnType != null ? ResolveAnnotation(accessor.ReturnType, accessor.ReturnTypeNode, accessor, EditorAnnotationSlot.Return)! : TypeInfo.Any.Shared);
                    if (_fieldStageInferredGetters.TryGetValue(mutableClass, out var earlyGetters) &&
                        earlyGetters.Remove(accessor))
                        accessorReturnType = TypeInfo.Inferred.Shared;
                }
                else
                {
                    // Setter has void return type
                    accessorReturnType = TypeInfo.Void.Shared;
                    // Add setter parameter to environment
                    if (accessor.SetterParam != null)
                    {
                        TypeInfo setterParamType = accessorName != null
                            ? setters[accessorName]
                            : (accessor.SetterParam.Type != null ? ResolveAnnotation(accessor.SetterParam.Type, accessor.SetterParam.TypeAnnotationNode, accessor.SetterParam)! : TypeInfo.Any.Shared);
                        DeclareParameterValue(
                            accessorEnv,
                            accessor.SetterParam,
                            setterParamType);
                    }
                }

                // Save and set context - accessor bodies are isolated from outer loop/switch/label context
                TypeEnvironment previousEnvAcc = _environment;
                TypeInfo? previousReturnAcc = _currentFunctionReturnType;
                TypeInfo? previousThisTypeAcc = _currentFunctionThisType;
                var previousInferredAcc = _inferredReturnTypes;
                int previousLoopDepthAcc = _loopDepth;
                int previousSwitchDepthAcc = _switchDepth;
                var previousActiveLabelsAcc = new Dictionary<string, ActiveLabel>(_activeLabels);
                bool previousInStaticAcc = _inStaticMethod;

                _environment = accessorEnv;
                MarkEditorBodyEntered(accessor);
                _currentFunctionReturnType = accessorReturnType;
                _currentFunctionThisType = null;
                bool inferringGetter = accessor.Kind.Type == TokenType.GET
                    && accessorReturnType is TypeInfo.Inferred;
                if (inferringGetter)
                    _inferredReturnTypes = new List<TypeInfo>();
                _loopDepth = 0;
                _switchDepth = 0;
                _activeLabels.Clear();
                // Per JS spec, `this` inside a static accessor is the class constructor,
                // enabling patterns like `static get ANY(): Range { return new this("any"); }`.
                _inStaticMethod = accessor.IsStatic;

                // Isolate narrowing context so that narrowings don't leak between
                // accessors or into sibling methods.
                PushEmptyNarrowingScope();
                PushDefiniteAssignmentScope();

                try
                {
                    HoistVarDeclarations(accessor.Body);
                    CheckClassBodyStatements(accessor.Body, recoverComputedSymbolDiagnostics);

                    if (inferringGetter && accessorName != null)
                    {
                        var distinct = _inferredReturnTypes!
                            .Distinct(TypeInfoEqualityComparer.Instance)
                            .ToList();
                        TypeInfo inferred = distinct.Count == 0
                            ? TypeInfo.Void.Shared
                            : CollapseOrCreateUnion(distinct);
                        inferred = WidenInferredClassMemberReturn(accessor.Body, inferred);
                        getters[accessorName] = inferred;

                        // An unannotated setter parameter is contextually typed from its getter.
                        var pairedSetter = accessors.FirstOrDefault(candidate =>
                            candidate.Kind.Type == TokenType.SET
                            && candidate.IsStatic == accessor.IsStatic
                            && (candidate.ComputedKey != null
                                ? TryGetWellKnownSymbolMemberName(candidate.ComputedKey)
                                : candidate.Name.Lexeme) == accessorName);
                        if (pairedSetter is not null && pairedSetter.SetterParam?.Type == null)
                            setters[accessorName] = inferred;
                        anyInferredMethodReturnResolved = true;
                    }

                    // #367/#372: object-slot number/boolean-typed locals and returns that may hold
                    // the undefined sentinel. The setter parameter always uses an object slot, so
                    // it never corrupts and is not passed.
                    MarkUndefinedReachableNumericSlots(accessor.Body);
                }
                finally
                {
                    PopDefiniteAssignmentScope();
                    PopNarrowingScope();
                    _environment = previousEnvAcc;
                    _currentFunctionReturnType = previousReturnAcc;
                    _currentFunctionThisType = previousThisTypeAcc;
                    _inferredReturnTypes = previousInferredAcc;
                    _loopDepth = previousLoopDepthAcc;
                    _switchDepth = previousSwitchDepthAcc;
                    _activeLabels.Clear();
                    foreach (var kvp in previousActiveLabelsAcc)
                        _activeLabels[kvp.Key] = kvp.Value;
                    _inStaticMethod = previousInStaticAcc;
                }
            }
        }
        ValidateStaticAccessorPairs(mutableClass);
        return anyInferredMethodReturnResolved;
    }

    /// <summary>
    /// Resolves a class declaration's <c>extends</c> clause to its superclass <see cref="TypeInfo"/>:
    /// generic instantiation (<c>extends Box&lt;number&gt;</c>), a plain class/instance base, or an
    /// Any-typed global base (e.g. <c>Error</c>) via a constructor placeholder. Returns <c>null</c>
    /// when there is no <c>extends</c> clause. Shared by <see cref="CheckClassDeclaration"/> and
    /// <see cref="CheckDeclareClass"/> so the two paths cannot drift and ambient
    /// (<c>declare class</c>/<c>@DotNetType</c>) declarations inherit superclass members too (#505).
    /// Resolved against the enclosing environment (the class's own type parameters are not in scope,
    /// matching the regular path).
    /// </summary>
    private TypeInfo? ResolveDeclaredSuperclass(Stmt.Class classStmt)
    {
        if (classStmt.SuperclassExpr == null) return null;

        if (classStmt.SuperclassExpr is Expr.Variable typeParameterBase &&
            classStmt.TypeParams?.Any(parameter =>
                parameter.Name.Lexeme == typeParameterBase.Name.Lexeme) == true)
        {
            throw new TypeCheckException(
                $"Cannot find name '{typeParameterBase.Name.Lexeme}'.",
                typeParameterBase.Name.Line,
                tsCode: "TS2304");
        }

        TypeInfo superType;
        Token? previousHeritageRead = _recoverableClassHeritageRead;
        _recoverableClassHeritageRead = GetClassHeritageReference(classStmt.SuperclassExpr);
        try { superType = CheckExpr(classStmt.SuperclassExpr); }
        finally { _recoverableClassHeritageRead = previousHeritageRead; }
        superType = ProjectDefaultLibraryErrorHeritage(classStmt.SuperclassExpr, superType);
        if (ProjectDefaultLibraryPromiseHeritage(classStmt.SuperclassExpr, superType,
                classStmt.SuperclassTypeArgs, classStmt.SuperclassTypeArgNodes) is { } promiseBase)
            return promiseBase;
        bool defaultLibraryArray = IsDefaultLibraryArrayHeritage(classStmt.SuperclassExpr, superType);
        if (defaultLibraryArray)
        {
            // The runtime's Array subclass bridge is also used by the single-file API.
            // Loaded libraries represent its value as ArrayConstructor, not a class.
            ValidateArrayHeritageTypeArgumentCount(classStmt.SuperclassTypeArgs);
            superType = TypeInfo.Any.Shared;
        }
        TypeInfo? superclass = null;
        List<TypeInfo>? unresolvedGenericSuperArguments = null;

        // Handle generic class with type arguments: extends Box<number>
        if (classStmt.SuperclassTypeArgs != null && classStmt.SuperclassTypeArgs.Count > 0)
        {
            if (superType is TypeInfo.GenericClass gc)
            {
                // Resolve type arguments (node-first with string fallback)
                var typeArgs = classStmt.SuperclassTypeArgs
                    .Select((_, i) => ResolveTypeArg(classStmt.SuperclassTypeArgs, classStmt.SuperclassTypeArgNodes, i)).ToList();
                // Instantiate the generic class with the type arguments. A type-argument constraint
                // violation here (TS2344) is recorded at the class name's line and instantiation
                // continues with the offending argument, so the rest of this class (its index-sig
                // TS2415 check) and the sibling declarations still get checked (#895).
                int? savedExtendsLine = _extendsClauseConstraintLine;
                _extendsClauseConstraintLine = classStmt.Name.Line;
                try { superclass = InstantiateGenericClass(gc, typeArgs); }
                finally { _extendsClauseConstraintLine = savedExtendsLine; }
            }
            else if (superType is TypeInfo.Any)
            {
                // Built-in generic globals (Promise<T>, Array<T>) resolve to
                // Any in value position; `extends Promise<T>` must not be
                // rejected as "non-generic" (#233). Validate the type args
                // resolve, then fall through to the Any placeholder below.
                unresolvedGenericSuperArguments = classStmt.SuperclassTypeArgs
                    .Select((_, i) => ResolveTypeArg(
                        classStmt.SuperclassTypeArgs, classStmt.SuperclassTypeArgNodes, i))
                    .ToList();
            }
            else
            {
                throw new TypeCheckException($"Cannot use type arguments with non-generic class '{Expr.GetSuperclassLeafName(classStmt.SuperclassExpr)}'", tsCode: "TS2315");
            }
        }
        if (superclass == null)
        {
            if (superType is TypeInfo.Instance si && si.ClassType is TypeInfo.Class sic)
                superclass = sic;
            else if (superType is TypeInfo.Class sc)
                superclass = sc;
            else if (superType is TypeInfo.GenericClass gc2)
            {
                var defaultArguments = ResolveTypeArgumentsWithDefaults(gc2.TypeParams, [], gc2.Name);
                superclass = InstantiateGenericClass(gc2, defaultArguments);
            }
            else if (superType is TypeInfo.Any)
            {
                // Allow extending Any-typed globals (e.g. Error, TypeError,
                // Promise<T>, Array). Create a placeholder class so super()
                // calls and constructor validation type-check correctly
                // (accept any number of args).
                // A dynamic heritage expression (for example an awaited promise)
                // has no lexical leaf name. Its permissive placeholder must not
                // masquerade as a named built-in or dereference a missing name.
                var leafName = Expr.GetSuperclassLeafName(classStmt.SuperclassExpr) ?? "<dynamic superclass>";
                var placeholder = new TypeInfo.MutableClass(leafName)
                {
                    IsDynamicSuperclass = true,
                    IsBuiltInArraySuperclass = defaultLibraryArray ||
                        (!_hasDefaultLibraries &&
                         classStmt.SuperclassExpr is Expr.Variable { Name.Lexeme: BuiltInNames.Array } &&
                         _environment.Get(BuiltInNames.Array) is null &&
                         _currentMergedNamespace?.Values.ContainsKey(BuiltInNames.Array) != true)
                };
                var permissiveConstructor = new TypeInfo.Function(
                    [TypeInfo.Any.Shared], TypeInfo.Void.Shared, RequiredParams: 0, HasRestParam: true);
                placeholder.Methods["constructor"] = permissiveConstructor;
                bool canRecoverQualifiedComponent = classStmt.SuperclassExpr is not Expr.Get
                    {
                        Object: Expr.Variable root
                    } ||
                    _environment.GetNamespace(root.Name.Lexeme) is not null ||
                    _environment.IsImportAlias(root.Name.Lexeme);
                if (canRecoverQualifiedComponent &&
                    leafName.EndsWith("Component", StringComparison.Ordinal) &&
                    unresolvedGenericSuperArguments is { Count: > 0 })
                {
                    TypeInfo props = unresolvedGenericSuperArguments[0];
                    placeholder.FieldTypes["props"] = props;
                    var propsOnly = new TypeInfo.Function([props], TypeInfo.Void.Shared, RequiredParams: 1);
                    var propsAndContext = new TypeInfo.Function(
                        [props, TypeInfo.Any.Shared], TypeInfo.Void.Shared, RequiredParams: 1);
                    placeholder.Methods["constructor"] = new TypeInfo.OverloadedFunction(
                        [propsOnly, propsAndContext], propsAndContext);
                }
                // When the base is a built-in iterable (`class C extends Array<number>`), record its
                // element type as an @@iterator member. The global resolves to Any in value position so
                // the type argument is otherwise dropped; recovering it lets an instance's for...of /
                // yield* / spread bind the real element type, and lets a genuinely non-iterable instance
                // be told apart from an iterable one (#593).
                if (TryGetBuiltInIterableElement(leafName, classStmt.SuperclassTypeArgs, classStmt.SuperclassTypeArgNodes, out var iterableElement))
                {
                    placeholder.Methods["@@iterator"] = new TypeInfo.Function(
                        [], new TypeInfo.Iterator(iterableElement), RequiredParams: 0, HasRestParam: false);
                }
                superclass = placeholder;
            }
            else
                throw new TypeCheckException("Superclass must be a class", tsCode: "TS2507");
        }
        return superclass;
    }

    private bool IsDefaultLibraryArrayHeritage(Expr expression, TypeInfo type) =>
        _hasDefaultLibraries && _defaultLibraryArrayBinding is not null &&
        expression is Expr.Variable { Name.Lexeme: "Array" } &&
        type is TypeInfo.Interface { IsConstructable: true } &&
        ReferenceEquals(_environment.GetValueBinding("Array"), _defaultLibraryArrayBinding);

    private static void ValidateArrayHeritageTypeArgumentCount(List<string>? arguments)
    {
        if (arguments is { Count: > 1 })
            throw new TypeCheckException(
                "No base constructor has the specified number of type arguments.", tsCode: "TS2508");
    }

    /// <summary>
    /// Element type of a built-in iterable used as a superclass (<c>class C extends Array&lt;number&gt;</c>),
    /// recovered from the <c>extends</c> type-argument names that <see cref="ResolveDeclaredSuperclass"/>
    /// otherwise drops (the global resolves to <c>Any</c> in value position). Array/Set/typed-array element
    /// is the sole argument; Map yields the <c>[K, V]</c> tuple; String yields <c>string</c>; the bigint
    /// typed arrays yield <c>bigint</c> and the rest <c>number</c>. Returns <c>false</c> for a non-iterable
    /// base (Error, Date, Promise, WeakMap, …), so such a subclass instance stays correctly non-iterable
    /// (#593). A missing/omitted type argument degrades to <c>any</c>, matching <c>class C extends Array</c>.
    /// </summary>
    private bool TryGetBuiltInIterableElement(string baseName, List<string>? typeArgs, List<TypeNode?>? typeArgNodes, out TypeInfo element)
    {
        TypeInfo Arg(int i) => typeArgs != null && i < typeArgs.Count ? ResolveTypeArg(typeArgs, typeArgNodes, i) : TypeInfo.Any.Shared;
        switch (baseName)
        {
            case "Array" or "ReadonlyArray" or "Set" or "ReadonlySet":
                element = Arg(0);
                return true;
            case "Map" or "ReadonlyMap":
                element = TypeInfo.Tuple.FromTypes([Arg(0), Arg(1)], 2);
                return true;
            case "String":
                element = TypeInfo.String.Shared;
                return true;
            case var n when BuiltInNames.IsTypedArrayName(n):
                element = n is BuiltInNames.BigInt64Array or BuiltInNames.BigUint64Array
                    ? TypeInfo.BigInt.Shared
                    : TypeInfo.Primitive.Number;
                return true;
            default:
                element = null!;
                return false;
        }
    }

    /// <summary>
    /// Type checks a declare class (ambient declaration).
    /// For declare classes, we only validate signatures without requiring implementations.
    /// Used for @DotNetType external type declarations.
    /// </summary>
    private void CheckDeclareClass(Stmt.Class classStmt, int declarationId)
    {
        // Save reference to current environment for later registration
        TypeEnvironment parentEnv = _environment;
        TypeInfo? mergedInterface = parentEnv.GetLocalTypeBinding(classStmt.Name.Lexeme);
        if (mergedInterface is not (TypeInfo.Interface or TypeInfo.GenericInterface))
            mergedInterface = null;

        // Handle generic type parameters
        TypeEnvironment classTypeEnv = new(_environment);
        MarkEditorBodyEntered(classStmt);
        RegisterEditorScope(classStmt, classTypeEnv, EditorScopeKind.Class, EditorSyntaxRole.Whole);
        List<TypeInfo.TypeParameter>? classTypeParams = null;
        if (classStmt.TypeParams != null && classStmt.TypeParams.Count > 0)
        {
            using (new EnvironmentScope(this, classTypeEnv))
                classTypeParams = BuildGenericTypeParameters(
                    classStmt.TypeParams,
                    classTypeEnv);
        }
        classTypeParams = ReconcileAmbientClassTypeParameters(classStmt.Name, classTypeParams ?? [], mergedInterface);
        for (int index = 0; index < classTypeParams.Count; index++)
        {
            if (classStmt.TypeParams is { } declarations && index < declarations.Count)
                DefineSourceTypeParameter(classTypeEnv, declarations[index], classTypeParams[index]);
            else
                classTypeEnv.DefineTypeParameter(classTypeParams[index].Name, classTypeParams[index]);
        }

        // Resolve the base with the ambient class's type parameters in scope. Consumers need the
        // open parameterization preserved just as they do for an implemented generic class.
        TypeInfo? superclass;
        using (new EnvironmentScope(this, classTypeEnv))
            superclass = ResolveDeclaredSuperclass(classStmt);

        // Create mutable class early so self-references in method return types work.
        // This allows methods like "fromSeconds(): TimeSpan" to correctly resolve the return type.
        // The mutable class is populated during signature collection and frozen at the end.
        var mutableClass = new TypeInfo.MutableClass(classStmt.Name.Lexeme, declarationId)
        {
            Superclass = superclass,
            IsAbstract = classStmt.IsAbstract
        };
        RegisterSourceClassMembers(classStmt, mutableClass);
        classTypeEnv.Define(classStmt.Name.Lexeme, mutableClass);
        BindEditorClassSelf(classStmt, classTypeEnv, mutableClass);
        classTypeEnv.Define("this", new TypeInfo.Instance(mutableClass));

        using (new EnvironmentScope(this, classTypeEnv))
        {

        bool TryResolveAmbientMember<T>(Func<T> resolve, out T value)
        {
            try
            {
                value = resolve();
                return true;
            }
            catch (TypeCheckException ex) when (_recoveryMode)
            {
                RecordTypeError(ex);
                value = default!;
                return false;
            }
        }

        // Index signatures: [key: string|number|symbol]: ValueType. Resolved inside the class
        // type-environment scope so value types can reference the class's own type parameters.
        if (classStmt.IndexSignatures != null)
        {
            foreach (var indexSig in classStmt.IndexSignatures)
            {
                if (!TryResolveAmbientMember(
                        () => ResolveAnnotation(indexSig.ValueType, indexSig.ValueTypeNode)!,
                        out TypeInfo valueType))
                    continue;
                if (indexSig.IsReadonly) mutableClass.ReadonlyIndexes.Add((indexSig.IsStatic, indexSig.KeyType));
                if (indexSig.IsStatic)
                {
                    switch (indexSig.KeyType)
                    {
                        case TokenType.TYPE_STRING: mutableClass.StaticStringIndexType = valueType; break;
                        case TokenType.TYPE_NUMBER: mutableClass.StaticNumberIndexType = valueType; break;
                        case TokenType.TYPE_SYMBOL: mutableClass.StaticSymbolIndexType = valueType; break;
                    }
                    continue;
                }
                switch (indexSig.KeyType)
                {
                    case TokenType.TYPE_STRING: mutableClass.StringIndexType = valueType; break;
                    case TokenType.TYPE_NUMBER: mutableClass.NumberIndexType = valueType; break;
                    case TokenType.TYPE_SYMBOL: mutableClass.SymbolIndexType = valueType; break;
                }
            }
        }

        TypeInfo BuildMethodFuncType(Stmt.Function method) => BuildClassMethodSignature(method);

        // Collect method signatures (all methods in declare class are treated as signatures)
        // Constructor is included as a method named "constructor"
        var methodGroups = classStmt.Methods.GroupBy(m => (m.IsStatic, Name: m.Name.Lexeme)).ToList();

        foreach (var group in methodGroups)
        {
            string methodName = group.Key.Name;
            var methods = group.ToList();

            if (methods.Count == 1)
            {
                // Single method declaration
                var method = methods[0];
                if (!TryResolveAmbientMember(() => BuildMethodFuncType(method), out TypeInfo funcType))
                    continue;

                if (method.IsPrivate)
                {
                    (method.IsStatic ? mutableClass.StaticPrivateMethods : mutableClass.PrivateMethods)[methodName] = funcType;
                    continue;
                }

                if (method.IsStatic)
                    mutableClass.StaticMethods[methodName] = funcType;
                else
                    mutableClass.Methods[methodName] = funcType;

                (method.IsStatic ? mutableClass.StaticMethodAccess : mutableClass.MethodAccess)[methodName] = method.Access;
            }
            else
            {
                // Multiple overloaded signatures - create OverloadedFunction
                var signatureTypes = new List<TypeInfo>();
                foreach (var method in methods)
                    if (TryResolveAmbientMember(() => BuildMethodFuncType(method), out TypeInfo signature))
                        signatureTypes.Add(signature);
                if (signatureTypes.Count == 0)
                    continue;
                var overloadedFunc = BuildClassMethodOverload(signatureTypes, signatureTypes[0]);

                if (methods[0].IsStatic)
                    mutableClass.StaticMethods[methodName] = overloadedFunc;
                else
                    mutableClass.Methods[methodName] = overloadedFunc;

                (methods[0].IsStatic ? mutableClass.StaticMethodAccess : mutableClass.MethodAccess)[methodName] = methods[0].Access;
            }
        }

        // Collect field types
        foreach (var field in classStmt.Fields)
        {
            string fieldName = GetFieldMemberName(field);
            if (!TryResolveAmbientMember(
                    () => ResolveAnnotation(field.TypeAnnotation, field.TypeAnnotationNode, field) ?? TypeInfo.Any.Shared,
                    out TypeInfo fieldType))
                continue;

            if (field.IsStatic)
            {
                mutableClass.StaticProperties[fieldName] = fieldType;
            }
            else
            {
                mutableClass.FieldTypes[fieldName] = fieldType;
            }

            (field.IsStatic ? mutableClass.StaticFieldAccess : mutableClass.FieldAccess)[fieldName] = field.Access;
            if (field.IsReadonly)
            {
                (field.IsStatic ? mutableClass.StaticReadonlyFields : mutableClass.ReadonlyFields).Add(fieldName);
            }
        }

        // Collect getter/setter types from accessors (if any)
        if (classStmt.Accessors != null)
        {
            foreach (var accessor in classStmt.Accessors)
            {
                // Computed accessor names have no static member name to register.
                if (accessor.ComputedKey != null)
                {
                    continue;
                }

                if (!TryResolveAmbientMember(
                        () => accessor.Kind.Type == TokenType.SET
                            ? ResolveAnnotation(accessor.SetterParam?.Type, accessor.SetterParam?.TypeAnnotationNode, accessor.SetterParam!) ?? TypeInfo.Any.Shared
                            : accessor.ReturnType != null
                                ? ResolveAnnotation(accessor.ReturnType, accessor.ReturnTypeNode, accessor, EditorAnnotationSlot.Return)!
                                : TypeInfo.Any.Shared,
                        out TypeInfo accessorType))
                    continue;

                if (accessor.Kind.Type == TokenType.GET)
                {
                    (accessor.IsStatic ? mutableClass.StaticGetters : mutableClass.Getters)[accessor.Name.Lexeme] = accessorType;
                }
                else
                {
                    (accessor.IsStatic ? mutableClass.StaticSetters : mutableClass.Setters)[accessor.Name.Lexeme] = accessorType;
                }
                PublishAccessorReadAccess(mutableClass, accessor, accessor.Name.Lexeme);
            }
            PublishStaticAccessorTypes(mutableClass);
        }

        var merge = new AmbientClassMergeState(parentEnv, classStmt, mutableClass,
            mutableClass.FreezeCore(), classTypeParams);
        ApplyAmbientClassInterface(merge, mergedInterface, classTypeParams);
        _ambientClassMerges[(parentEnv, classStmt.Name.Lexeme)] = merge;

        } // End EnvironmentScope
    }
}
