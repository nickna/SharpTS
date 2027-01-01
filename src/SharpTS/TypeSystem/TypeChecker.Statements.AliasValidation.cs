using SharpTS.Parsing;
using SharpTS.TypeSystem.Exceptions;

namespace SharpTS.TypeSystem;

/// <summary>
/// Declaration-time validation of type-alias bodies: infer placement (TS1338), out-of-scope
/// infer references (TS2304), generic-reference type-argument constraints (TS2344), and
/// mapped-type key constraints (TS2322). tsc reports these when it CHECKS the alias
/// declaration; lazy expansion alone never surfaces them.
/// </summary>
public partial class TypeChecker
{
    private readonly HashSet<string> _recursiveGenericIndexedAliases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _excessivelyRecursiveVariables = new(StringComparer.Ordinal);

    // Validation needs to distinguish shadowed declarations as well as the
    // original and distributed forms of a single declaration. Keep that identity
    // local to alias checking, including when a true-branch narrowing copies it.
    private sealed record AliasParameter(Token Declaration) : TypeInfo.TypeParameter(Declaration.Lexeme)
    {
        public bool IsDistributed { get; init; }
        public override string ToString() => base.ToString();
    }

    /// <summary>
    /// Validates an alias body's type-node tree. Runs after the alias is defined so the alias
    /// stays usable when its body is malformed. Recovery can report independent argument
    /// violations within a single alias, including those in opposite branches.
    /// </summary>
    private void ValidateAliasBody(Stmt.TypeAlias stmt)
    {
        if (stmt.TypeDefinitionNode is not { } body) return;

        if (ContainsSelfIndexedAccess(body, stmt.Name.Lexeme, requireLiteralIndex: true))
        {
            RecordTypeError(new TypeCheckException(
                $"'{stmt.Name.Lexeme}' is referenced directly or indirectly in its own type annotation.",
                FindSelfIndexedAccessLine(body, stmt.Name.Lexeme) ?? stmt.Name.Line,
                tsCode: "TS2502"));
        }
        if (stmt.TypeParameters is { Count: > 0 } &&
            ContainsSelfIndexedAccess(body, stmt.Name.Lexeme, requireLiteralIndex: false) &&
            !ContainsSelfIndexedAccess(body, stmt.Name.Lexeme, requireLiteralIndex: true))
        {
            _recursiveGenericIndexedAliases.Add(stmt.Name.Lexeme);
        }

        // Bind the alias's own type parameters (with constraints) so references inside the
        // body resolve to TypeParameter — constraint checks then go through apparent types.
        var aliasEnv = new TypeEnvironment(_environment);
        RegisterEditorScope(stmt, aliasEnv, EditorScopeKind.Class, EditorSyntaxRole.Whole);
        if (stmt.TypeParameters is { Count: > 0 } tps)
        {
            var previous = _environment;
            _environment = aliasEnv;
            try { BuildGenericTypeParameters(tps, aliasEnv, validatingAlias: true); }
            catch (TypeCheckException) { /* malformed constraint — reported elsewhere */ }
            finally { _environment = previous; }
        }

        var previousEnv = _environment;
        _environment = aliasEnv;
        try
        {
            ValidateAliasBodyNode(body, inferLegal: false, infersOutOfScope: null);
            if (ShouldCaptureEditorFacts)
            {
                // A lazy alias is not an evaluated declaration body. The source-query
                // index substitutes an expansion only if checking naturally requests it.
                EditorFacts.RecordDeclaration(CurrentSourceDocument, stmt, stmt.Name,
                    _environment.GetTypeSymbol(stmt.Name.Lexeme), BindingNamespace.Type, null);
            }
        }
        finally
        {
            _environment = previousEnv;
        }
    }

    private void ValidateAliasBodyNode(TypeNode node, bool inferLegal, HashSet<string>? infersOutOfScope)
    {
        switch (node)
        {
            case InferTypeNode infer when !inferLegal:
                throw new TypeCheckException(
                    " 'infer' declarations are only permitted in the 'extends' clause of a conditional type.",
                    infer.Line, tsCode: "TS1338");

            case NamedTypeNode { TypeArguments: null } bare:
                BindTypeUse(bare);
                // An unused alias still has to distinguish a source import
                // from a type parameter or declaration with the same name.
                if (IsSourceImportBinding(bare.Name))
                    _ = ResolveTypeName(bare.Name);
                // A name that is only bound as an infer of an enclosing conditional, referenced
                // from a position where infers are not in scope (check type, false branch).
                // Restricted to KNOWN infer names — general unknown-name TS2304 is parked (the
                // any-fallback is load-bearing in deferred-resolution contexts).
                if (infersOutOfScope is not null && infersOutOfScope.Contains(bare.Name) &&
                    _environment.GetTypeParameter(bare.Name) is null &&
                    _environment.GetTypeAlias(bare.Name) is null &&
                    _environment.GetGenericTypeAlias(bare.Name) is null)
                {
                    throw new TypeCheckException(
                        $" Cannot find name '{bare.Name}'.", bare.Line, tsCode: "TS2304");
                }
                return;

            case NamedTypeNode { TypeArguments: { } argNodes } genericRef:
                BindTypeUse(genericRef);
                ValidateGenericReferenceArguments(genericRef, argNodes);
                foreach (var arg in argNodes)
                    ValidateAliasBodyNode(arg, inferLegal, infersOutOfScope);
                return;

            case ImportTypeNode import:
                // The expansion can be cached from a pass that reports nothing.
                _ = ResolveImportType(import);
                foreach (var arg in import.TypeArguments ?? [])
                    ValidateAliasBodyNode(arg, inferLegal, infersOutOfScope);
                return;

            case MappedTypeNode mapped:
            {
                // The `in` clause's keys must be key-like (tsc TS2322: "Type 'T' is not
                // assignable to type 'string | number | symbol'"). Conditional-type narrowing
                // of the key source is handled by the conditional case re-binding parameters.
                // A type-parameter key is judged by its apparent type: unconstrained = error
                // (inferTypes1 `string extends T ? { [P in T]: void } : T`), undecidable
                // constraint (keyof any) = skip.
                var keyConstraint = TryToTypeInfo(mapped.Constraint);
                var keys = keyConstraint;
                if (keys is TypeInfo.TypeParameter keyParam)
                    keys = ApparentTypeOf(keyParam) ?? TypeInfo.Unknown.Shared;
                if (keys is not null && !IsGenericKeySourceUndecidable(keys) &&
                    !IsCompatible(KeyLikeUnion, keys))
                {
                    throw new TypeCheckException(
                        $" Type '{TryToTypeInfo(mapped.Constraint)}' is not assignable to type 'string | number | symbol'.",
                        mapped.Line, tsCode: "TS2322");
                }
                _ = TryResolveMappedType(mapped);
                ValidateAliasBodyNode(mapped.Constraint, inferLegal, infersOutOfScope);
                var mappedEnv = new TypeEnvironment(_environment);
                mappedEnv.DefineTypeParameter(mapped.ParamName, mapped.ParamToken is { } token
                    ? new AliasParameter(token) { Constraint = keyConstraint }
                    : new TypeInfo.TypeParameter(mapped.ParamName, keyConstraint));
                using var mappedScope = new EnvironmentScope(this, mappedEnv);
                ValidateAliasBodyNode(mapped.ValueType, inferLegal, infersOutOfScope);
                if (mapped.AsClause is { } asClause)
                    ValidateAliasBodyNode(asClause, inferLegal, infersOutOfScope);
                return;
            }

            case KeyofTypeNode keyofNode:
            {
                if (FindUnknownTypeReference(keyofNode.Operand, []) is { } unknown)
                {
                    RecordTypeError(new TypeCheckException(
                        $" Cannot find name '{unknown.Name}'.",
                        unknown.Line,
                        tsCode: "TS2304"));
                    return;
                }
                ValidateAliasBodyNode(keyofNode.Operand, inferLegal, infersOutOfScope);
                return;
            }

            case IndexedAccessTypeNode indexed:
            {
                ValidateIndexedAccessAliasNode(indexed);
                foreach (var child in TypeNodeChildren(node))
                    ValidateAliasBodyNode(child, inferLegal, infersOutOfScope);
                return;
            }

            case GenericFunctionTypeNode or GenericConstructorTypeNode:
            {
                // A signature can shadow a distributed parameter with a fresh declaration.
                var parameters = node is GenericFunctionTypeNode fn
                    ? fn.TypeParameters : ((GenericConstructorTypeNode)node).TypeParameters;
                var signatureEnv = new TypeEnvironment(_environment);
                using var signatureScope = new EnvironmentScope(this, signatureEnv);
                BuildGenericTypeParameters(parameters, signatureEnv, validatingAlias: true);
                foreach (var parameter in parameters)
                {
                    if (parameter.ConstraintNode is { } constraint)
                        ValidateAliasBodyNode(constraint, inferLegal, infersOutOfScope);
                    if (parameter.DefaultNode is { } defaultType)
                        ValidateAliasBodyNode(defaultType, inferLegal, infersOutOfScope);
                }
                foreach (var child in TypeNodeChildren(node))
                    ValidateAliasBodyNode(child, inferLegal, infersOutOfScope);
                return;
            }

            case ConditionalTypeNode conditional:
            {
                List<InferTypeNode>? clauseInfers = null;
                CollectClauseInfers(conditional.ExtendsType, ref clauseInfers);
                var inferNames = clauseInfers?.Select(i => i.Name).ToHashSet(StringComparer.Ordinal);

                HashSet<string>? outOfScope = infersOutOfScope;
                if (inferNames is not null)
                {
                    outOfScope = infersOutOfScope is null ? inferNames : [.. infersOutOfScope, .. inferNames];
                }

                // Check type and false branch: infers of THIS clause are not in scope. Legality
                // of `infer` PLACEMENT is inherited, not reset — once inside some enclosing
                // extends clause, a nested conditional's check position may declare infers
                // (inferTypesWithExtends1 X10/X11/X15/X17).
                ValidateAliasBodyNode(conditional.CheckType, inferLegal, outOfScope);

                // Only the check itself sees the original parameter. Each branch and
                // the extends operand see one constituent. Other parameters' declared
                // constraints continue to refer to the original, possibly wider type.
                var branchEnv = _environment;
                if (!conditional.ParenthesizedCheck &&
                    conditional.CheckType is NamedTypeNode { TypeArguments: null } naked &&
                    _environment.GetTypeParameter(naked.Name) is AliasParameter { IsDistributed: false } outer)
                {
                    branchEnv = new TypeEnvironment(_environment);
                    branchEnv.DefineTypeParameter(naked.Name, outer with { IsDistributed = true });
                }
                using var branchScope = new EnvironmentScope(this, branchEnv);

                // Extends clause: infer declarations are legal here.
                ValidateAliasBodyNode(conditional.ExtendsType, inferLegal: true, infersOutOfScope);

                // True branch: this clause's infers are in scope, bound with their positional
                // constraint (the constraint of the parameter slot the infer occupies — tsc
                // checks `T70<U>` against U's inferred constraint, inferTypes1 T73). A naked
                // type-parameter check is narrowed by the extends type (substitution-type
                // semantics), so `T extends string ? { [P in T]: void } : T` passes the
                // mapped-key rule while the un-narrowed form fails it.
                var trueEnv = new TypeEnvironment(_environment);
                if (clauseInfers is not null)
                {
                    // Repeated 'infer X' occurrences in one clause declare one parameter.
                    var declarations = new Dictionary<string, Token>(StringComparer.Ordinal);
                    foreach (var infer in clauseInfers)
                        if (infer.NameToken is { } token)
                            declarations.TryAdd(infer.Name, token);
                    var positional = CollectPositionalInferConstraints(conditional.ExtendsType, declarations);
                    foreach (var infer in clauseInfers)
                    {
                        TypeInfo? constraint = infer.Constraint is { } cNode ? TryToTypeInfo(cNode) : null;
                        if (constraint is null && positional is not null)
                            positional.TryGetValue(infer.Name, out constraint);
                        if (infer.NameToken is { } nameToken)
                            DefineSourceTypeParameter(
                                trueEnv,
                                nameToken,
                                new AliasParameter(declarations[infer.Name]) { Constraint = constraint });
                        else
                            trueEnv.DefineTypeParameter(
                                infer.Name,
                                new TypeInfo.TypeParameter(infer.Name, constraint));
                    }
                }
                // A single-element tuple guard also narrows its element in the
                // true branch, but doesn't distribute the check parameter.
                var check = conditional.CheckType;
                var bound = conditional.ExtendsType;
                if (check is TupleTypeNode { Elements: [{ IsRest: false, IsOptional: false } left] } &&
                    bound is TupleTypeNode { Elements: [{ IsRest: false, IsOptional: false } right] })
                {
                    check = left.Type;
                    bound = right.Type;
                }
                if (check is NamedTypeNode { TypeArguments: null } checkRef &&
                    inferNames?.Contains(checkRef.Name) != true &&
                    _environment.GetTypeParameter(checkRef.Name) is TypeInfo.TypeParameter checkParam)
                {
                    // An infer introduces a specific parameter, not a wildcard.
                    // An 'any' guard adds no information about the checked type.
                    var extendsResolved = bound is InferTypeNode inferred
                        ? trueEnv.GetTypeParameter(inferred.Name) : TryToTypeInfo(bound);
                    if (extendsResolved is not (null or TypeInfo.Any) && !ContainsConditionalType(extendsResolved))
                    {
                        var narrowed = checkParam.Constraint is { } existing
                            ? SimplifyIntersection([existing, extendsResolved])
                            : extendsResolved;
                        trueEnv.DefineTypeParameter(checkRef.Name, checkParam with { Constraint = narrowed });
                    }
                }
                using (new EnvironmentScope(this, trueEnv))
                    ValidateAliasBodyNode(conditional.TrueType, inferLegal, infersOutOfScope);
                ValidateAliasBodyNode(conditional.FalseType, inferLegal, outOfScope);
                return;
            }

            default:
                foreach (var child in TypeNodeChildren(node))
                    ValidateAliasBodyNode(child, inferLegal, infersOutOfScope);
                return;
        }
    }

    private static bool ContainsSelfIndexedAccess(
        TypeNode node, string typeName, bool requireLiteralIndex)
    {
        if (node is IndexedAccessTypeNode indexed &&
            indexed.ObjectType is NamedTypeNode { Name: var objectName } &&
            objectName == typeName &&
            (!requireLiteralIndex || indexed.IndexType is LiteralTypeNode))
            return true;
        foreach (TypeNode child in TypeNodeChildren(node))
            if (ContainsSelfIndexedAccess(child, typeName, requireLiteralIndex))
                return true;
        return false;
    }

    private static int? FindSelfIndexedAccessLine(TypeNode node, string typeName)
    {
        if (node is IndexedAccessTypeNode indexed &&
            indexed.ObjectType is NamedTypeNode { Name: var objectName } &&
            objectName == typeName && indexed.IndexType is LiteralTypeNode)
            return indexed.Line;
        foreach (TypeNode child in TypeNodeChildren(node))
            if (FindSelfIndexedAccessLine(child, typeName) is { } line)
                return line;
        return null;
    }

    private void ValidateCircularTypeParameterConstraints(List<TypeParam>? typeParameters)
    {
        if (typeParameters is null) return;
        foreach (TypeParam parameter in typeParameters)
        {
            if (parameter.ConstraintNode is not { } constraint ||
                !ContainsIndexedTypeParameterReference(constraint, parameter.Name.Lexeme))
                continue;
            RecordTypeError(new TypeCheckException(
                $"Type parameter '{parameter.Name.Lexeme}' has a circular constraint.",
                parameter.Name.Line,
                tsCode: "TS2313"));
            RecordTypeError(new TypeCheckException(
                $"Type '{parameter.Name.Lexeme}' cannot be used to index itself in its constraint.",
                parameter.Name.Line,
                tsCode: "TS2536"));
        }
    }

    private static bool ContainsIndexedTypeParameterReference(TypeNode node, string parameterName)
    {
        if (node is IndexedAccessTypeNode {
                ObjectType: NamedTypeNode { Name: var objectName } } &&
            objectName == parameterName)
            return true;
        foreach (TypeNode child in TypeNodeChildren(node))
            if (ContainsIndexedTypeParameterReference(child, parameterName))
                return true;
        return false;
    }

    private void ValidateIndexedAccessAliasNode(IndexedAccessTypeNode indexed)
    {
        if (ContainsBoundTypeParameter(indexed.ObjectType) ||
            ContainsBoundTypeParameter(indexed.IndexType) ||
            !IsDirectIndexValidationSyntax(indexed.IndexType))
            return;

        TypeInfo? objectType = TryToTypeInfo(indexed.ObjectType);
        TypeInfo? indexType = TryToTypeInfo(indexed.IndexType);
        if (objectType is null || indexType is null || objectType is TypeInfo.Never || indexType is TypeInfo.Never)
            return;
        if (ContainsOpenTypeVariable(objectType) || ContainsOpenTypeVariable(indexType) ||
            objectType is TypeInfo.ConditionalType or TypeInfo.MappedType or TypeInfo.IndexedAccess ||
            indexType is TypeInfo.KeyOf or TypeInfo.ConditionalType or TypeInfo.MappedType or TypeInfo.IndexedAccess)
            return;

        IEnumerable<TypeInfo> keys = indexType is TypeInfo.Union union
            ? union.FlattenedTypes
            : [indexType];
        foreach (TypeInfo key in keys)
        {
            string? code = null;
            switch (key)
            {
                case TypeInfo.Any:
                    if (objectType is not TypeInfo.Any && !HasAnyIndexSignature(objectType))
                        code = "TS2538";
                    break;

                case TypeInfo.StringLiteral literal:
                    if (objectType is not TypeInfo.Any &&
                        !HasNamedIndexedProperty(objectType, literal.Value) &&
                        ResolveObjectPrototypeMember(literal.Value) is null &&
                        StringIndexOf(objectType) is null)
                        code = "TS2339";
                    break;

                case TypeInfo.String:
                    if (objectType is not TypeInfo.Any && StringIndexOf(objectType) is null)
                        code = "TS2537";
                    break;

                case TypeInfo.NumberLiteral:
                case TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER }:
                    if (objectType is not TypeInfo.Any && !HasNumberIndexSignature(objectType))
                        code = "TS2537";
                    break;

                case TypeInfo.Symbol:
                case TypeInfo.UniqueSymbol:
                    if (objectType is not TypeInfo.Any && !HasSymbolIndexSignature(objectType))
                        code = "TS2537";
                    break;

                default:
                    code = "TS2538";
                    break;
            }

            if (code is null) continue;
            string message = code switch
            {
                "TS2339" => $" Property '{key}' does not exist on type '{objectType}'.",
                "TS2537" => $" Type '{objectType}' has no matching index signature for type '{key}'.",
                _ => $" Type '{key}' cannot be used as an index type.",
            };
            RecordTypeError(new TypeCheckException(message, indexed.Line, tsCode: code));
        }
    }

    private bool ContainsBoundTypeParameter(TypeNode node)
    {
        if (node is NamedTypeNode named && _environment.GetTypeParameter(named.Name) is not null)
            return true;
        foreach (TypeNode child in TypeNodeChildren(node))
            if (ContainsBoundTypeParameter(child))
                return true;
        return false;
    }

    private static bool IsDirectIndexValidationSyntax(TypeNode node) => node switch
    {
        LiteralTypeNode => true,
        ObjectTypeNode => true,
        NamedTypeNode { TypeArguments: null, Name: "any" or "string" or "number" or
            "boolean" or "void" or "undefined" or "symbol" } => true,
        UnionTypeNode union => union.Members.All(IsDirectIndexValidationSyntax),
        IntersectionTypeNode intersection => intersection.Members.All(IsDirectIndexValidationSyntax),
        _ => false,
    };

    private bool HasNamedIndexedProperty(TypeInfo objectType, string name) => objectType switch
    {
        TypeInfo.Tuple tuple when int.TryParse(name, out int index) =>
            index >= 0 && (index < tuple.ElementTypes.Count || tuple.RestElementType is not null),
        TypeInfo.Union union => union.FlattenedTypes.All(member => HasNamedIndexedProperty(member, name)),
        TypeInfo.Intersection intersection => intersection.FlattenedTypes.Any(member => HasNamedIndexedProperty(member, name)),
        _ => GetMemberType(objectType, name) is not null,
    };

    private static bool HasAnyIndexSignature(TypeInfo type) => type switch
    {
        TypeInfo.Record r => r.StringIndexType is not null || r.NumberIndexType is not null || r.SymbolIndexType is not null,
        TypeInfo.Interface i => i.StringIndexType is not null || i.NumberIndexType is not null || i.SymbolIndexType is not null,
        TypeInfo.Class c => c.StringIndexType is not null || c.NumberIndexType is not null || c.SymbolIndexType is not null,
        _ => false,
    };

    private bool HasNumberIndexSignature(TypeInfo type) => type switch
    {
        TypeInfo.Array or TypeInfo.Tuple or TypeInfo.String or TypeInfo.StringLiteral => true,
        TypeInfo.Record r => r.NumberIndexType is not null || r.StringIndexType is not null,
        TypeInfo.Interface i => i.NumberIndexType is not null || i.StringIndexType is not null,
        TypeInfo.Class c => c.NumberIndexType is not null || c.StringIndexType is not null,
        _ => false,
    };

    private static bool HasSymbolIndexSignature(TypeInfo type) => type switch
    {
        TypeInfo.Record r => r.SymbolIndexType is not null,
        TypeInfo.Interface i => i.SymbolIndexType is not null,
        TypeInfo.Class c => c.SymbolIndexType is not null,
        _ => false,
    };

    private static readonly TypeInfo KeyLikeUnion = new TypeInfo.Union(
        [TypeInfo.String.Shared, TypeInfo.Primitive.Number, TypeInfo.Symbol.Shared]);

    /// <summary>
    /// Key sources whose membership can't be decided at declaration time (deferred conditionals,
    /// indexed accesses, keyof over generics) are skipped rather than guessed.
    /// </summary>
    private static bool IsGenericKeySourceUndecidable(TypeInfo keys) => keys switch
    {
        TypeInfo.KeyOf or TypeInfo.IndexedAccess or TypeInfo.ConditionalType
            or TypeInfo.InferredTypeParameter or TypeInfo.MappedType or TypeInfo.RecursiveTypeAlias => true,
        TypeInfo.Union u => u.Types.Any(IsGenericKeySourceUndecidable),
        TypeInfo.Intersection i => i.Types.Any(IsGenericKeySourceUndecidable),
        _ => false
    };

    /// <summary>
    /// Derives the constraint each unconstrained <c>infer</c> inherits from the parameter slot
    /// it occupies in the extends clause: in <c>T extends T72&lt;infer U&gt;</c> where
    /// <c>T72&lt;T extends number&gt;</c>, U's constraint is <c>number</c>. Only generic-reference
    /// argument slots are mined — other positions contribute nothing.
    /// </summary>
    private Dictionary<string, TypeInfo>? CollectPositionalInferConstraints(
        TypeNode extendsNode, Dictionary<string, Token> declarations)
    {
        Dictionary<string, TypeInfo>? result = null;
        Walk(extendsNode);
        return result;

        void Walk(TypeNode node)
        {
            if (node is NamedTypeNode { TypeArguments: { } args } reference)
            {
                var constraints = GetReferenceParamConstraints(reference.Name, args, declarations);
                for (int i = 0; i < args.Count; i++)
                {
                    if (args[i] is InferTypeNode { Constraint: null } infer &&
                        constraints is not null && i < constraints.Count &&
                        constraints[i] is { } constraint)
                    {
                        if (constraint is TypeInfo.TypeParameter || !IsGenericTypeShape(constraint))
                        {
                            result ??= new(StringComparer.Ordinal);
                            // An infer occupying multiple slots must satisfy ALL of them — the
                            // effective constraint is the intersection (T74<infer U, infer U>
                            // with slots number/string ⇒ never, which satisfies everything;
                            // tsc reports no error there).
                            result[infer.Name] = result.TryGetValue(infer.Name, out var existing)
                                ? SimplifyIntersection([existing, constraint])
                                : constraint;
                        }
                    }
                }
            }
            if (node is ConditionalTypeNode) return; // nested clause = its own scope
            foreach (var child in TypeNodeChildren(node))
                Walk(child);
        }
    }

    /// <summary>
    /// Resolve arguments in the caller and constraints in the declaration. In Pair&lt;A, B&gt;
    /// for Pair&lt;T, U extends T&gt;, the second constraint is the caller's A, even if
    /// the caller also has an unrelated parameter named T.
    /// </summary>
    private List<TypeInfo?>? GetReferenceParamConstraints(string name, List<TypeNode> arguments,
        Dictionary<string, Token>? inferDeclarations = null)
    {
        if (_environment.FindGenericTypeAlias(name) is { Parameters: { } parameters } alias)
        {
            int last = parameters.FindLastIndex(p => p.ConstraintNode != null || p.Constraint != null);
            if (last < 0) return null;
            var scope = new TypeEnvironment(alias.Scope);
            // A self-reference or forward reference is still open. Never pick up a
            // parameter of the same name from the surrounding scope.
            foreach (var parameter in parameters)
                scope.DefineTypeParameter(parameter.Name.Lexeme, new TypeInfo.InferredTypeParameter(parameter.Name.Lexeme));

            var constraints = new List<TypeInfo?>(last + 1);
            for (int i = 0; i <= last && i < arguments.Count; i++)
            {
                var parameter = parameters[i];
                using (new EnvironmentScope(this, scope))
                {
                    try { constraints.Add(ResolveAnnotation(parameter.Constraint, parameter.ConstraintNode)); }
                    catch (TypeCheckException) { constraints.Add(null); }
                }
                if (i < last && ResolveArgument(arguments[i]) is { } argument)
                    scope.DefineTypeParameter(parameter.Name.Lexeme, argument);
            }
            return constraints;
        }

        var typeParams = _environment.GetTypeBinding(name) switch
        {
            TypeInfo.GenericClass gc => gc.TypeParams,
            TypeInfo.GenericInterface gi => gi.TypeParams,
            _ => null
        };
        if (typeParams == null) return null;
        var result = typeParams.Select(tp => tp.Constraint).ToList();
        Dictionary<string, TypeInfo>? substitutions = null;
        int resolved = 0;
        for (int i = 1; i < result.Count && i < arguments.Count; i++)
        {
            if (result[i] is not { } constraint || !IsGenericTypeShape(constraint)) continue;
            substitutions ??= new(StringComparer.Ordinal);
            for (; resolved < i; resolved++)
                if (ResolveArgument(arguments[resolved]) is { } argument)
                    substitutions[typeParams[resolved].Name] = argument;
            result[i] = Substitute(constraint, substitutions);
        }
        return result;

        // An infer in an earlier slot names the parameter a later infer depends on.
        TypeInfo? ResolveArgument(TypeNode argument) => argument is InferTypeNode infer &&
            inferDeclarations?.TryGetValue(infer.Name, out var token) == true
                ? new AliasParameter(token) : TryToTypeInfo(argument);
    }

    /// <summary>
    /// TS2344: every type argument of a generic reference must satisfy the referenced
    /// parameter's declared constraint. Parameter dependencies can be checked immediately.
    /// More complex open shapes are deferred until instantiation.
    /// </summary>
    private void ValidateGenericReferenceArguments(NamedTypeNode reference, List<TypeNode> argNodes)
    {
        // Built-in function-shaped utility types: tsc's lib declares
        // `ReturnType<T extends (...args: any) => any>` and the abstract-constructor pair.
        if (reference.Name is "ReturnType" or "Parameters")
        {
            ValidateUtilityArg(reference, argNodes, RequireCallable);
            return;
        }
        if (reference.Name is "InstanceType" or "ConstructorParameters")
        {
            ValidateUtilityArg(reference, argNodes, RequireConstructable);
            return;
        }

        var constraints = GetReferenceParamConstraints(reference.Name, argNodes);
        if (constraints is null) return;
        for (int i = 0; i < argNodes.Count && i < constraints.Count; i++)
        {
            if (constraints[i] is not { } constraint) continue;
            if (constraint is TypeInfo.TypeParameter target)
            {
                if (TryToTypeInfo(argNodes[i]) is { } source && !SatisfiesParameterConstraint(target, source))
                    ReportConstraintError(argNodes[i], source, target);
                continue;
            }
            if (IsGenericTypeShape(constraint)) continue;

            // Same `Function`-global discrimination as the built-in utilities: it satisfies no
            // concrete call signature, but resolves to a shape that would.
            if (constraint is TypeInfo.Function &&
                argNodes[i] is NamedTypeNode { Name: "Function", TypeArguments: null })
            {
                throw new TypeCheckException(
                    $" Type 'Function' does not satisfy the constraint '{constraint}'.",
                    reference.Line, tsCode: "TS2344");
            }

            if (TryToTypeInfo(argNodes[i]) is not { } arg) continue;
            // Generic arguments are judged by their own constraint when they have one.
            if (arg is TypeInfo.TypeParameter argParam)
            {
                var argConstraint = argParam.Constraint ?? TypeInfo.Unknown.Shared;
                if (!IsGenericTypeShape(argConstraint) && !IsCompatible(constraint, argConstraint))
                {
                    ReportConstraintError(argNodes[i], argParam, constraint);
                }
                continue;
            }
            if (arg is TypeInfo.InferredTypeParameter || IsGenericTypeShape(arg)) continue;
            if (!IsCompatible(constraint, arg))
            {
                ReportConstraintError(argNodes[i], arg, constraint);
            }
        }
    }

    // The ordinary compatibility relation compares type parameters by name. In a
    // distributed scope, B's original constraint A only proves B extends the whole
    // union. A subsequent guard may supply the narrower A as an intersection member.
    private static bool SatisfiesParameterConstraint(TypeInfo.TypeParameter target, TypeInfo source)
    {
        Dictionary<TypeInfo, bool>? seen = null;
        return Visit(source, 0);

        bool Visit(TypeInfo current, int depth)
        {
            if (ReferenceEquals(current, target)) return true;
            // A constraint can share whole subgraphs (B extends A & A, C extends B & B).
            // Defer recursive and unresolved forms to instantiation.
            if (depth >= 64) return true;
            seen ??= new(ReferenceEqualityComparer.Instance);
            if (!seen.TryAdd(current, true)) return seen[current];
            return seen[current] = current switch
            {
                TypeInfo.Any or TypeInfo.Never or TypeInfo.InferredTypeParameter => true,
                TypeInfo.TypeParameter p =>
                    (p is AliasParameter a && target is AliasParameter b
                        ? a.Declaration == b.Declaration && (!b.IsDistributed || a.IsDistributed)
                        : p.Name == target.Name) ||
                    (p.Constraint is { } bound && Visit(bound, depth + 1)),
                TypeInfo.Intersection i => i.Types.Any(t => Visit(t, depth + 1)),
                TypeInfo.Union u => u.Types.All(t => Visit(t, depth + 1)),
                // A deferred computation can still produce the target. A container
                // such as B[] has a known outer shape even when B is still open.
                TypeInfo.ConditionalType or TypeInfo.IndexedAccess or TypeInfo.KeyOf
                    or TypeInfo.MappedType or TypeInfo.RecursiveTypeAlias => true,
                _ => false
            };
        }
    }

    private void ReportConstraintError(TypeNode node, TypeInfo argument, TypeInfo constraint)
    {
        string arg = argument is TypeInfo.TypeParameter source ? source.Name : argument.ToString()!;
        string bound = constraint is TypeInfo.TypeParameter target ? target.Name : constraint.ToString()!;
        string message = $"Type '{arg}' does not satisfy the constraint '{bound}'.";
        if (constraint is AliasParameter { IsDistributed: true } &&
            argument is TypeInfo.TypeParameter parameter && TypeParameterConstrainedTo(parameter, bound))
            message += $" '{arg}' is only assignable to the non-distributed '{bound}', but '{bound}' has been distributed here.";
        var position = CurrentSourceDocument?.PositionOf(node);
        var error = new TypeCheckException(message, position?.StartLine ?? node.Line, position?.StartColumn, tsCode: "TS2344");
        // Module checking catches errors per statement, even when _recoveryMode
        // is false. Keep checking sibling arguments there as in CheckWithRecovery.
        if (!_recoveryMode && _currentModule is null) throw error;
        RecordTypeError(error);
    }

    private void ValidateUtilityArg(NamedTypeNode reference, List<TypeNode> argNodes, Func<TypeInfo, bool> satisfies)
    {
        if (argNodes.Count != 1) return;
        // The global `Function` interface has no concrete call/construct signature — tsc
        // rejects it against both shapes ("Type 'Function' provides no match for the
        // signature"). Our resolution collapses it to a catch-all function type, so the
        // discrimination has to happen on the reference node.
        if (argNodes[0] is NamedTypeNode { Name: "Function", TypeArguments: null })
            ThrowUtilityConstraintError(reference, new TypeInfo.Interface("Function",
                System.Collections.Frozen.FrozenDictionary<string, TypeInfo>.Empty,
                System.Collections.Frozen.FrozenSet<string>.Empty));
        if (TryToTypeInfo(argNodes[0]) is not { } arg) return;
        if (arg is TypeInfo.TypeParameter { Constraint: { } tpConstraint })
        {
            if (!IsGenericTypeShape(tpConstraint) && !satisfies(tpConstraint))
                ThrowUtilityConstraintError(reference, arg);
            return;
        }
        if (arg is TypeInfo.Any or TypeInfo.Never or TypeInfo.InferredTypeParameter) return;
        if (IsGenericTypeShape(arg)) return;
        if (!satisfies(arg)) ThrowUtilityConstraintError(reference, arg);
    }

    private static void ThrowUtilityConstraintError(NamedTypeNode reference, TypeInfo arg) =>
        throw new TypeCheckException(
            $" Type '{arg}' does not satisfy the constraint of '{reference.Name}'.",
            reference.Line, tsCode: "TS2344");

    /// <summary>Shapes acceptable to `T extends (...args: any) => any`.</summary>
    private bool RequireCallable(TypeInfo arg) => arg switch
    {
        TypeInfo.Function or TypeInfo.GenericFunction or TypeInfo.OverloadedFunction => true,
        TypeInfo.Union u => u.FlattenedTypes.All(RequireCallable),
        TypeInfo.Intersection i => i.FlattenedTypes.Any(RequireCallable),
        TypeInfo.Record r => r.IsCallable,
        TypeInfo.Interface itf => itf.CallSignatures is { Count: > 0 },
        _ => false
    };

    /// <summary>Shapes acceptable to `T extends abstract new (...args: any) => any`.</summary>
    private bool RequireConstructable(TypeInfo arg) => arg switch
    {
        TypeInfo.Class or TypeInfo.MutableClass or TypeInfo.GenericClass => true,
        TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass } => true,
        TypeInfo.Union u => u.FlattenedTypes.All(RequireConstructable),
        TypeInfo.Intersection i => i.FlattenedTypes.Any(RequireConstructable),
        TypeInfo.Record r => r.IsConstructable,
        TypeInfo.Interface itf => itf.ConstructorSignatures is { Count: > 0 },
        _ => false
    };
}
