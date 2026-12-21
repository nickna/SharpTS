using SharpTS.TypeSystem.Exceptions;
using SharpTS.Parsing;

namespace SharpTS.TypeSystem;

/// <summary>
/// Function declaration type checking - handles function statements including overloads and generics.
/// </summary>
public partial class TypeChecker
{
    // Script/module collection can visit the same body-less declaration again in the authoritative
    // pass. Key by both environment and declaration identity so one declaration contributes one
    // overload signature, while a distinct declaration with the same name still forms a real
    // overload set.
    private readonly Dictionary<TypeEnvironment, HashSet<Stmt.Function>> _completedBodylessFunctions =
        new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(TypeEnvironment Environment, string Name), List<(Stmt.Function Declaration, TypeInfo Signature)>>
        _pendingOverloadCallables = [];

    private static bool SameOverloadTypeParameters(Stmt.Function first, Stmt.Function second)
    {
        if (first.TypeParams is not { } left || second.TypeParams is not { } right) return first.TypeParams == second.TypeParams;
        return left.Count == right.Count && left.Zip(right).All(pair =>
            pair.First.Name.Lexeme == pair.Second.Name.Lexeme && pair.First.Constraint == pair.Second.Constraint &&
            pair.First.Default == pair.Second.Default && pair.First.IsConst == pair.Second.IsConst &&
            pair.First.Variance == pair.Second.Variance);
    }

    // Loop-head vars belong to the module/function being hoisted, even through ordinary blocks.
    private readonly Dictionary<Token, TypeEnvironment> _loopHeadVarOwners =
        new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<(TypeEnvironment Environment, BindingSymbol Symbol)> _hoistedVarPlaceholders = [];

    private void ResetFunctionDeclarationTracking()
    {
        _completedBodylessFunctions.Clear();
        // Pending signatures belong to the source entry that supplied their declarations.
        // Keep already-published value bindings across REPL checks, but do not retain unfinished
        // declaration groups (and their AST owners) when a new entry begins.
        foreach (var key in _pendingOverloadCallables.Keys)
        {
            _pendingOverloadSignatures.Remove(key);
            _pendingOverloadTypeParams.Remove(key);
        }
        _pendingOverloadCallables.Clear();
        _annotatedParameterBindings.Clear();
        _loopHeadVarOwners.Clear();
        _hoistedVarPlaceholders.Clear();
        _forwardClassDeclarations.Clear();
        _forwardClassTypeShadows.Clear();
        _deferredClassDefaultFlows.Clear();
        _immediateClassCallables.Clear();
        _immediateClassFlows.Clear();
        _forwardClassSignatureDepth = 0;
        _recoverableClassHeritageRead = null;
        _classDeclarationLines.Clear();
        _classMethodSignatures.Clear();
        _classMethodImplementationParameters.Clear();
    }

    private bool MarkBodylessFunctionCompleted(Stmt.Function declaration)
    {
        if (!_completedBodylessFunctions.TryGetValue(_environment, out var declarations))
        {
            declarations = new HashSet<Stmt.Function>(ReferenceEqualityComparer.Instance);
            _completedBodylessFunctions[_environment] = declarations;
        }
        return declarations.Add(declaration);
    }

    /// <summary>
    /// Builds generic type parameters into <paramref name="env"/>, resolving constraints that may
    /// reference other parameters. Parameters are first defined without constraints so they can
    /// reference one another; the constraint-resolution pass then runs repeatedly so multi-level
    /// chains (<c>T extends U extends V</c>) link fully — each pass deepens the captured chain by one
    /// level, so <c>decls.Count</c> passes suffice for any depth.
    /// </summary>
    private List<TypeInfo.TypeParameter> BuildGenericTypeParameters(
        List<TypeParam> decls, TypeEnvironment env, bool validatingAlias = false)
    {
        TypeInfo.TypeParameter Parameter(TypeParam tp, TypeInfo? constraint = null, TypeInfo? defaultType = null) =>
            validatingAlias
                ? new AliasParameter(tp.Name) { Constraint = constraint, Default = defaultType,
                    IsConst = tp.IsConst, Variance = tp.Variance }
                : new TypeInfo.TypeParameter(tp.Name.Lexeme, constraint, defaultType, tp.IsConst, tp.Variance);

        foreach (var tp in decls)
            DefineSourceTypeParameter(env, tp, Parameter(tp));

        List<TypeInfo.TypeParameter> result = [];
        for (int pass = 0; pass < decls.Count; pass++)
        {
            result = [];
            foreach (var tp in decls)
            {
                TypeInfo? constraint = ResolveAnnotation(tp.Constraint, tp.ConstraintNode, tp, EditorAnnotationSlot.Constraint);
                TypeInfo? defaultType = ResolveAnnotation(tp.Default, tp.DefaultNode, tp, EditorAnnotationSlot.Default);
                var typeParam = Parameter(tp, constraint, defaultType);
                result.Add(typeParam);
                DefineSourceTypeParameter(env, tp, typeParam);
            }
        }
        return result;
    }

    /// <summary>
    /// Hoists function declarations by registering their types before checking bodies.
    /// This enables functions to reference each other regardless of declaration order.
    /// </summary>
    private void HoistFunctionDeclarations(IEnumerable<Stmt> statements, bool hoistBodyVars = false)
    {
        // Materialized once: the two passes below each iterate the statements.
        var stmtList = statements as IReadOnlyList<Stmt> ?? statements.ToList();
        List<Stmt.Function> functions = [];
        Dictionary<string, TypeInfo> newlyHoisted = new(StringComparer.Ordinal);

        // Pass 1: register each declaration's signature (un-annotated return types as `any`).
        foreach (var stmt in stmtList)
        {
            // Handle top-level functions. Body-less declarations (ambient `declare function`,
            // overload signatures) hoist too — tsc resolves calls that precede the declaration.
            // Seed sibling names first; their types may appear in another group's annotations.
            if (stmt is Stmt.Function funcStmt)
            {
                functions.Add(funcStmt);
                if (HoistSingleFunction(funcStmt) is { } signature)
                    newlyHoisted[funcStmt.Name.Lexeme] = signature;
            }
            // Handle exported functions
            else if (stmt is Stmt.Export export && export.Declaration is Stmt.Function exportedFunc)
            {
                functions.Add(exportedFunc);
                if (HoistSingleFunction(exportedFunc) is { } signature)
                    newlyHoisted[exportedFunc.Name.Lexeme] = signature;
            }
        }

        // Calls before an overload group see its declaration-owned public signatures,
        // never the implementation. Preserve independently scoped generic declarations.
        foreach (var group in functions.GroupBy(function => function.Name.Lexeme, StringComparer.Ordinal))
        {
            if (!newlyHoisted.TryGetValue(group.Key, out var seed) ||
                !ReferenceEquals(_environment.Get(group.Key), seed) || group.Count() < 2)
                continue;
            var declarations = group.Where(function => function.Body is null).ToList();
            if (declarations.Count == 0) continue;
            List<TypeInfo> signatures = [];
            foreach (var declaration in declarations)
            {
                if (HoistSingleFunction(declaration, signatureOnly: true) is not { } signature) break;
                signatures.Add(signature);
            }
            if (signatures.Count != declarations.Count) continue;
            var overload = new TypeInfo.OverloadSet(signatures);
            _environment.Define(group.Key, overload);
            RegisterEditorPublicSignatures(overload, signatures);
        }

        // Hoist const/let/var declarations with function expressions
        // This enables mutual recursion like: const isEven = function(n) { return isOdd(n-1); };
        HoistConstFunctionExpressions(stmtList);

        // Body vars must be available during nested return inference, while preserving the
        // existing signature order (including `typeof` references to sibling functions).
        if (hoistBodyVars)
            HoistVarDeclarations(stmtList);

        // Pass 2: now that every sibling signature is registered, speculatively infer the return
        // type of un-annotated functions so calls appearing earlier in the same scope type
        // precisely instead of as `any` (#383). Done as a separate pass so sibling references
        // resolve regardless of declaration order.
        foreach (var stmt in stmtList)
        {
            if (stmt is Stmt.Function f2)
                RefineHoistedFunctionReturnType(f2);
            else if (stmt is Stmt.Export { Declaration: Stmt.Function ef2 })
                RefineHoistedFunctionReturnType(ef2);
        }
    }

    /// <summary>
    /// Second hoisting pass for a single un-annotated <c>function</c> declaration: speculatively
    /// infers its return type and registers the refined signature, so a call that textually
    /// precedes the declaration in the same scope sees a concrete return type rather than
    /// <c>any</c> (issue #383). The inferred type is memoized in <see cref="_hoistInferredReturnTypes"/>
    /// and re-registered into each fresh scope on later passes without re-checking the body.
    /// </summary>
    private void RefineHoistedFunctionReturnType(Stmt.Function funcStmt)
    {
        // Only plain, implemented, non-overloaded functions without a return annotation are
        // eligible. Overload groups drive call sites from their explicit signatures, not the
        // implementation's inferred return. Generic functions ARE handled here (#388): their
        // inferred return is expressed in terms of the type parameters and re-instantiated at
        // each call site, so a call preceding the declaration types precisely instead of `any`.
        if (funcStmt.ReturnType != null || funcStmt.Body == null) return;
        string funcName = funcStmt.Name.Lexeme;
        var overloadKey = (_environment, funcName);
        if (_pendingOverloadSignatures.ContainsKey(overloadKey)) return;
        if (!_environment.IsDefinedLocally(funcName)) return;

        // Recognize our hoisted `any`-return placeholder: a non-generic function hoists as a plain
        // Function, a generic one as a GenericFunction (carrying its type parameters). Anything else
        // (annotated, redefined, or already refined) is left untouched.
        List<TypeInfo> paramTypes;
        int requiredParams;
        bool hasRest;
        List<string>? paramNames;
        TypeInfo? thisType;
        List<TypeInfo.TypeParameter>? typeParams;
        switch (_environment.Get(funcName))
        {
            case TypeInfo.GenericFunction { ReturnType: TypeInfo.Any } gh:
                paramTypes = gh.ParamTypes; requiredParams = gh.RequiredParams; hasRest = gh.HasRestParam;
                paramNames = gh.ParamNames; thisType = gh.ThisType; typeParams = gh.TypeParams;
                break;
            case TypeInfo.Function { ReturnType: TypeInfo.Any } fh:
                paramTypes = fh.ParamTypes; requiredParams = fh.RequiredParams; hasRest = fh.HasRestParam;
                paramNames = fh.ParamNames; thisType = fh.ThisType; typeParams = null;
                break;
            default:
                return;
        }

        if (_hoistInferredReturnTypes.TryGetValue(funcStmt, out var cached))
        {
            // Re-register a previously inferred type into this (fresh) scope. A null value marks an
            // in-progress (mutual recursion) or failed inference — leave the placeholder in place.
            if (cached != null)
            {
                _environment.Define(funcName, typeParams is { Count: > 0 }
                    ? new TypeInfo.GenericFunction(typeParams, paramTypes, cached, requiredParams, hasRest, thisType, paramNames)
                    : new TypeInfo.Function(paramTypes, cached, requiredParams, hasRest, thisType, paramNames));
            }
            return;
        }

        // Mark in-progress before inferring so mutual recursion terminates against the placeholder.
        _hoistInferredReturnTypes[funcStmt] = null;
        var funcEnv = new TypeEnvironment(_environment);
        // A generic function's parameter and return types reference its type parameters. Define them
        // in the body environment (the same TypeParameter instances the hoisted signature carries) so
        // references inside the body resolve and the inferred return is expressed in those terms.
        if (typeParams is { Count: > 0 })
        {
            for (int i = 0; i < typeParams.Count; i++)
            {
                if (funcStmt.TypeParams is { } declarations &&
                    i < declarations.Count)
                {
                    DefineSourceTypeParameter(
                        funcEnv,
                        declarations[i],
                        typeParams[i]);
                }
                else
                {
                    funcEnv.DefineTypeParameter(
                        typeParams[i].Name,
                        typeParams[i]);
                }
            }
        }
        CheckFunctionBodyAndInferReturn(
            funcStmt, funcEnv, paramTypes, requiredParams, hasRest,
            paramNames ?? new List<string>(), thisType, typeParams,
            returnType: TypeInfo.Inferred.Shared, inferringReturnType: true, funcName, suppress: true);
    }

    /// <summary>
    /// Pre-registers a scope's var declarations by defining them as 'any' in the type environment.
    /// This enables forward references to var-declared variables from within function bodies,
    /// matching JavaScript's var hoisting semantics. <c>let</c>/<c>const</c> are handled by the
    /// sibling <see cref="HoistLexicalDeclarations"/>. Register function-expression signatures
    /// first so their precise callable types are preserved instead of replaced by placeholders.
    /// </summary>
    private void HoistVarDeclarations(IEnumerable<Stmt> statements)
    {
        var stmtList = statements as IReadOnlyList<Stmt> ?? statements.ToList();
        foreach (var stmt in stmtList)
        {
            switch (stmt)
            {
                case Stmt.Sequence sequence:
                    // Comma declarations and destructuring lower to a sequence in the same scope.
                    HoistVarDeclarations(sequence.Statements);
                    break;
                case Stmt.Var v when v.IsVar:
                    HoistVarBinding(v.Name);
                    break;
                case Stmt.Export { Declaration: Stmt.Var v } when v.IsVar:
                    HoistVarBinding(v.Name);
                    break;
            }
        }
        foreach (var stmt in stmtList)
            HoistLoopHeadVars(stmt);
    }

    private void HoistVarBinding(Token name)
    {
        BindingSymbol symbol = RegisterValueDeclaration(name, mergeWithLocal: true);
        if (!_environment.IsDefinedLocally(name.Lexeme))
        {
            _environment.Define(name.Lexeme, TypeInfo.Any.Shared);
            _hoistedVarPlaceholders.Add((_environment, symbol));
        }
    }

    private void HoistLoopHeadVars(Stmt statement)
    {
        switch (statement)
        {
            case Stmt.ForOf loop:
                if (loop.IsDeclaration && loop.IsVar)
                    HoistLoopHeadVar(loop.Variable);
                HoistLoopHeadVars(loop.Body);
                break;
            case Stmt.ForIn loop:
                if (loop.IsDeclaration && loop.IsVar)
                    HoistLoopHeadVar(loop.Variable);
                HoistLoopHeadVars(loop.Body);
                break;
            case Stmt.Block block:
                foreach (var child in block.Statements) HoistLoopHeadVars(child);
                break;
            case Stmt.Sequence sequence:
                foreach (var child in sequence.Statements) HoistLoopHeadVars(child);
                break;
            case Stmt.If conditional:
                HoistLoopHeadVars(conditional.ThenBranch);
                if (conditional.ElseBranch is { } alternative) HoistLoopHeadVars(alternative);
                break;
            case Stmt.While loop:
                HoistLoopHeadVars(loop.Body);
                break;
            case Stmt.DoWhile loop:
                HoistLoopHeadVars(loop.Body);
                break;
            case Stmt.For loop:
                if (loop.Initializer is { } initializer) HoistLoopHeadVars(initializer);
                HoistLoopHeadVars(loop.Body);
                break;
            case Stmt.LabeledStatement labeled:
                HoistLoopHeadVars(labeled.Statement);
                break;
            case Stmt.Switch selection:
                foreach (var arm in selection.Clauses)
                    foreach (var child in arm.Body) HoistLoopHeadVars(child);
                break;
            case Stmt.TryCatch guarded:
                foreach (var child in guarded.TryBlock) HoistLoopHeadVars(child);
                if (guarded.CatchBlock is { } catchBody)
                    foreach (var child in catchBody) HoistLoopHeadVars(child);
                if (guarded.FinallyBlock is { } finallyBody)
                    foreach (var child in finallyBody) HoistLoopHeadVars(child);
                break;
            case Stmt.Export { Declaration: { } declaration }:
                HoistLoopHeadVars(declaration);
                break;
            // Expressions, callables, classes and namespaces own separate bodies.
        }
    }

    private void HoistLoopHeadVar(Token name)
    {
        HoistVarBinding(name);
        _loopHeadVarOwners[name] = _environment;
    }

    /// <summary>
    /// Pre-registers current-list <c>let</c>/<c>const</c>/<c>using</c> declarations by defining their names as
    /// <c>any</c> in the type environment, so a function/closure body that textually PRECEDES the
    /// declaration can still forward-reference it (#533). TypeScript collects every lexical binding
    /// in a scope before checking any function body, so such forward references are legal there; the
    /// body only executes once the binding is initialized. The real type is installed when
    /// VisitVar/VisitConst/CheckUsingDeclaration runs during the sequential pass, overwriting the <c>any</c> placeholder,
    /// so a reference appearing AFTER the declaration keeps its precise type.
    ///
    /// Mirrors <see cref="HoistVarDeclarations"/> (var) and <see cref="HoistClassDeclarations"/>
    /// (class — also block-scoped/TDZ). Like those, this trades precise TDZ diagnostics for
    /// forward-reference support: a *direct* use-before-declaration (e.g. <c>console.log(x); let x = 1;</c>)
    /// no longer reports a static error, but still fails at runtime because the interpreter/compiler
    /// only bind the name when the declaration statement runs. The <c>IsDefinedLocally</c> guard
    /// preserves the precise function type that <c>HoistConstFunctionExpressions</c> may already have
    /// registered for a <c>const f = () =&gt; …</c> arrow.
    /// </summary>
    private void HoistLexicalDeclarations(IEnumerable<Stmt> statements)
    {
        foreach (var stmt in statements)
        {
            switch (stmt)
            {
                case Stmt.Sequence sequence:
                    HoistLexicalDeclarations(sequence.Statements);
                    break;
                case Stmt.Export { Declaration: Stmt.Sequence sequence }:
                    HoistLexicalDeclarations(sequence.Statements);
                    break;
                // `let` is Stmt.Var with IsVar == false; `var` is handled by HoistVarDeclarations.
                case Stmt.Var v when !v.IsVar:
                    BindingSymbol lexicalSymbol = RegisterValueDeclaration(v.Name);
                    if (!_environment.IsDefinedLocally(v.Name.Lexeme))
                    {
                        _environment.Define(v.Name.Lexeme, TypeInfo.Any.Shared);
                        MarkPendingLexicalValueFlow(lexicalSymbol);
                    }
                    break;
                case Stmt.Const c:
                    BindingSymbol constSymbol = RegisterValueDeclaration(c.Name);
                    if (!_environment.IsDefinedLocally(c.Name.Lexeme))
                    {
                        _environment.Define(c.Name.Lexeme, TypeInfo.Any.Shared);
                        MarkPendingLexicalValueFlow(constSymbol);
                    }
                    break;
                case Stmt.Using resource:
                    foreach (var binding in resource.Bindings)
                    {
                        if (binding.Name is not { } name) continue;
                        BindingSymbol resourceSymbol = RegisterValueDeclaration(name);
                        if (!_environment.IsDefinedLocally(name.Lexeme))
                        {
                            _environment.Define(name.Lexeme, TypeInfo.Any.Shared);
                            MarkPendingLexicalValueFlow(resourceSymbol);
                        }
                        // Module preparation may have reserved the name in a
                        // different flow frame before this authoritative pass.
                        if (_definiteAssignmentStack.TryPeek(out var resourceAssignments))
                            resourceAssignments.TryAdd(resourceSymbol, false);
                    }
                    break;
                case Stmt.Export { Declaration: Stmt.Var v } when !v.IsVar:
                    BindingSymbol exportedLexicalSymbol = RegisterValueDeclaration(v.Name);
                    if (!_environment.IsDefinedLocally(v.Name.Lexeme))
                    {
                        _environment.Define(v.Name.Lexeme, TypeInfo.Any.Shared);
                        MarkPendingLexicalValueFlow(exportedLexicalSymbol);
                    }
                    break;
                case Stmt.Export { Declaration: Stmt.Const c }:
                    BindingSymbol exportedConstSymbol = RegisterValueDeclaration(c.Name);
                    if (!_environment.IsDefinedLocally(c.Name.Lexeme))
                    {
                        _environment.Define(c.Name.Lexeme, TypeInfo.Any.Shared);
                        MarkPendingLexicalValueFlow(exportedConstSymbol);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Source line of each class's textual declaration, keyed by binding. Populated during hoisting so
    /// a later <c>extends</c> clause can detect a forward reference (TS2449 — using a class before
    /// its declaration; class values, unlike types, are not hoisted for that position).
    /// </summary>
    private readonly Dictionary<BindingSymbol, int> _classDeclarationLines = new(ReferenceEqualityComparer.Instance);

    private void HoistClassDeclarations(IEnumerable<Stmt> statements)
    {
        foreach (var stmt in statements)
        {
            switch (stmt)
            {
                case Stmt.Class cls:
                    BindingSymbol symbol = RegisterForwardClassDeclaration(cls);
                    _classDeclarationLines[symbol] = cls.Name.Line;
                    if (!_environment.IsDefinedLocally(cls.Name.Lexeme))
                        _environment.Define(cls.Name.Lexeme, TypeInfo.Any.Shared);
                    break;
                case Stmt.Export { Declaration: Stmt.Class exportCls }:
                    BindingSymbol exportSymbol = RegisterForwardClassDeclaration(exportCls);
                    _classDeclarationLines[exportSymbol] = exportCls.Name.Line;
                    if (!_environment.IsDefinedLocally(exportCls.Name.Lexeme))
                        _environment.Define(exportCls.Name.Lexeme, TypeInfo.Any.Shared);
                    break;
            }
        }
        RefreshPreRegisteredClassInterfaceHeritage();
    }

    /// <summary>
    /// Hoists const/var declarations with function expression initializers.
    /// This enables mutual recursion between function expressions declared with const/var.
    /// Only registers the function type, does not check the function body.
    /// </summary>
    private void HoistConstFunctionExpressions(IEnumerable<Stmt> statements)
    {
        foreach (var stmt in statements)
        {
            switch (stmt)
            {
                case Stmt.Const constStmt when constStmt.Initializer is Expr.ArrowFunction arrow:
                    HoistConstFunctionExpression(constStmt.Name, constStmt.TypeAnnotation, arrow, constStmt.TypeAnnotationNode);
                    break;

                case Stmt.Var varStmt when varStmt.Initializer is Expr.ArrowFunction arrow:
                    HoistConstFunctionExpression(varStmt.Name, varStmt.TypeAnnotation, arrow, varStmt.TypeAnnotationNode);
                    break;

                case Stmt.Export export when export.Declaration is Stmt.Const exportedConst
                    && exportedConst.Initializer is Expr.ArrowFunction arrow:
                    HoistConstFunctionExpression(exportedConst.Name, exportedConst.TypeAnnotation, arrow, exportedConst.TypeAnnotationNode);
                    break;
            }
        }
    }

    /// <summary>
    /// Hoists a single const function expression by registering its type without checking the body.
    /// </summary>
    private void HoistConstFunctionExpression(Token name, string? typeAnnotation, Expr.ArrowFunction arrow, TypeNode? typeAnnotationNode = null)
    {
        RegisterValueDeclaration(name);

        // Skip if already defined
        if (_environment.IsDefinedLocally(name.Lexeme)) return;

        // An explicit annotation is authoritative — hoist with IT, not with the arrow's
        // inferred shape (which collapses unannotated params to any and then trips the TS2403
        // redeclaration check when the real declaration is visited). Resolve node-first so the
        // hoisted type matches VisitVar's resolution exactly (substitution-origin marks and all);
        // a string/node split here re-trips TS2403 on identical renderings.
        if (typeAnnotation is not null)
        {
            try { _environment.Define(name.Lexeme, ResolveAnnotation(typeAnnotation, typeAnnotationNode)!); }
            catch (TypeCheckException) { _environment.Define(name.Lexeme, TypeInfo.Any.Shared); }
            return;
        }

        try
        {
            // Build parameter types from the arrow function's parameter declarations
            var paramTypes = new List<TypeInfo>();
            int requiredParams = 0;
            bool hasRest = false;

            foreach (var param in arrow.Parameters)
            {
                TypeInfo paramType = ResolveAnnotation(param.Type, param.TypeAnnotationNode, param)
                    ?? (param.DefaultValue is Expr.Literal literal
                        ? WidenLiteralType(GetLiteralType(literal.Value)) : TypeInfo.Any.Shared);

                if (param.IsRest)
                {
                    hasRest = true;
                    paramTypes.Add(new TypeInfo.Array(paramType));
                }
                else
                {
                    paramTypes.Add(paramType);
                    if (param.DefaultValue == null && !param.IsOptional)
                        requiredParams++;
                }
            }

            // Determine return type from declaration or annotation
            TypeInfo returnType;
            if (typeAnnotation != null)
            {
                // Use the declared type annotation on the const
                var declaredType = ResolveAnnotation(typeAnnotation, typeAnnotationNode);
                if (declaredType is TypeInfo.Function funcType)
                {
                    returnType = funcType.ReturnType;
                }
                else
                {
                    returnType = TypeInfo.Any.Shared;
                }
            }
            else if (arrow.ReturnType != null)
            {
                // Use the return type from the arrow function
                returnType = ResolveAnnotation(arrow.ReturnType, arrow.ReturnTypeNode, arrow, EditorAnnotationSlot.Return)!;
            }
            else
            {
                // Neither the binding nor the arrow annotates a return type. A precise
                // `(params) => any` placeholder here looks like a REAL prior declaration to
                // VisitVar's TS2403 redeclaration check once the real (usually non-`any`)
                // inferred return type is established for this var's OWN first-and-only
                // declaration — falsely tripping "subsequent variable declarations must have
                // the same type". Register a bare `any` instead, matching how
                // HoistVarDeclarations/HoistClassDeclarations placeholder forward references —
                // `any` is already exempt from that check.
                _environment.Define(name.Lexeme, TypeInfo.Any.Shared);
                return;
            }

            // Handle 'this' type
            TypeInfo? thisType = ResolveAnnotation(arrow.ThisType, arrow.ThisTypeNode, arrow, EditorAnnotationSlot.This);
            if (arrow.HasOwnThis && thisType == null)
            {
                thisType = TypeInfo.Any.Shared;
            }

            // Build and register the function type
            var funcType2 = new TypeInfo.Function(paramTypes, returnType, requiredParams, hasRest, thisType);
            _environment.Define(name.Lexeme, funcType2);
        }
        catch
        {
            // If type resolution fails, skip hoisting - will be defined during normal processing
        }
    }

    /// <summary>
    /// Hoists a single function declaration by registering its type without checking the body.
    /// If type resolution fails (e.g., references undefined types), the function will be
    /// defined later during normal statement processing.
    /// </summary>
    private TypeInfo? HoistSingleFunction(Stmt.Function funcStmt, bool signatureOnly = false)
    {
        string funcName = funcStmt.Name.Lexeme;
        RegisterValueDeclaration(funcStmt.Name, mergeWithLocal: true);

        // Skip if already defined (e.g., from overload processing)
        // But allow overwriting built-in Any types (like process, console) with user definitions
        if (!signatureOnly && _environment.IsDefinedLocally(funcName))
        {
            var existingType = _environment.Get(funcName);
            if (existingType is not TypeInfo.Any)
                return null;
        }

        try
        {
            // Build the function type
            TypeEnvironment funcEnv = new(_environment);
            RegisterEditorScope(funcStmt, funcEnv, EditorScopeKind.Function, EditorSyntaxRole.Whole);

            // Set up environment for parsing type parameters and constraints
            TypeEnvironment previousEnvForParsing = _environment;
            _environment = funcEnv;

            // Handle generic type parameters (constraints may reference other parameters, incl.
            // multi-level chains like `T extends U extends V`).
            List<TypeInfo.TypeParameter>? typeParams =
                funcStmt.TypeParams is { Count: > 0 } tps ? BuildGenericTypeParameters(tps, funcEnv) : null;

            // Parse parameter types and return type (environment already set above)

            try
            {
                var (paramTypes, requiredParams, hasRest, paramNames) = BuildFunctionSignature(
                    funcStmt.Parameters,
                    validateDefaults: false, // Don't validate defaults during hoisting
                    contextName: $"function '{funcStmt.Name.Lexeme}'",
                    editorOwner: funcStmt
                );

                TypeInfo returnType = ResolveAnnotation(funcStmt.ReturnType, funcStmt.ReturnTypeNode, funcStmt, EditorAnnotationSlot.Return)
                    ?? TypeInfo.Any.Shared; // Any during hoisting — real type inferred when body is checked

                TypeInfo? thisType = ResolveAnnotation(funcStmt.ThisType, funcStmt.ThisTypeNode, funcStmt, EditorAnnotationSlot.This);

                // Restore environment before defining function type
                _environment = previousEnvForParsing;

                // Handle generator return types
                TypeInfo funcReturnType = returnType;
                if (funcStmt.IsGenerator)
                {
                    if (funcStmt.IsAsync && returnType is not TypeInfo.AsyncGenerator)
                    {
                        funcReturnType = new TypeInfo.AsyncGenerator(returnType);
                    }
                    else if (!funcStmt.IsAsync && returnType is not TypeInfo.Generator)
                    {
                        funcReturnType = new TypeInfo.Generator(returnType);
                    }
                }

                // Build the appropriate function type
                TypeInfo funcType;
                if (typeParams != null && typeParams.Count > 0)
                {
                    funcType = new TypeInfo.GenericFunction(typeParams, paramTypes, returnType, requiredParams, hasRest, thisType, paramNames);
                }
                else
                {
                    funcType = new TypeInfo.Function(paramTypes, funcReturnType, requiredParams, hasRest, thisType, paramNames);
                }

                // Register the function type (hoisting)
                RegisterEditorSignature(funcType, funcStmt, funcStmt.Name);
                if (!signatureOnly) _environment.Define(funcName, funcType);
                return funcType;
            }
            catch
            {
                // Restore environment on failure
                _environment = previousEnvForParsing;
                throw;
            }
        }
        catch
        {
            // If type resolution fails during hoisting (e.g., references undefined interface),
            // skip hoisting - the function will be defined normally during statement processing
        }
        return null;
    }

    /// <summary>
    /// Handle function declarations including overloaded functions.
    /// </summary>
    private void CheckFunctionDeclaration(Stmt.Function funcStmt)
    {
        RegisterValueDeclaration(funcStmt.Name, mergeWithLocal: true);
        ValidateCircularTypeParameterConstraints(funcStmt.TypeParams);

        string funcName = funcStmt.Name.Lexeme;

        // Build the function type for this declaration
        TypeEnvironment funcEnv = new(_environment);
        RegisterEditorScope(funcStmt, funcEnv, EditorScopeKind.Function, EditorSyntaxRole.Whole);

        // Set up environment for parsing type parameters and constraints
        TypeEnvironment previousEnvForParsing = _environment;
        _environment = funcEnv;

        // Handle generic type parameters (constraints may reference other parameters, incl.
        // multi-level chains like `T extends U extends V`).
        List<TypeInfo.TypeParameter>? typeParams =
            funcStmt.TypeParams is { Count: > 0 } tps2 ? BuildGenericTypeParameters(tps2, funcEnv) : null;

        // Parse parameter types and return type (environment already set above)

        var (paramTypes, requiredParams, hasRest, paramNames) = BuildFunctionSignature(
            funcStmt.Parameters,
            validateDefaults: true,
            contextName: $"function '{funcStmt.Name.Lexeme}'",
            editorOwner: funcStmt
        );

        // A return/this type may reference a parameter via `typeof param`
        // (e.g. `declare function f(cb: T): typeof cb`). Make the parameters visible in the
        // signature-parsing scope so the query resolves. funcEnv is discarded after the signature
        // is built (restored below), so these bindings don't leak into the body or outer scope.
        for (int i = 0; i < paramNames.Count; i++)
            funcEnv.Define(paramNames[i], paramTypes[i]);

        bool inferringReturnType = funcStmt.ReturnType == null;
        TypeInfo returnType = ResolveAnnotation(funcStmt.ReturnType, funcStmt.ReturnTypeNode, funcStmt, EditorAnnotationSlot.Return)
            ?? TypeInfo.Inferred.Shared;

        // Validate type predicate return types
        if (!inferringReturnType)
            ValidateTypePredicateReturnType(returnType, funcStmt.Parameters, funcStmt.Name.Lexeme);

        // Parse explicit 'this' type if present
        TypeInfo? thisType = ResolveAnnotation(funcStmt.ThisType, funcStmt.ThisTypeNode, funcStmt, EditorAnnotationSlot.This);

        _environment = previousEnvForParsing;

        // For generator functions, wrap the return type in Generator<> or AsyncGenerator<> if not already
        // Skip wrapping when inferring — wrapping is done after inference resolves
        TypeInfo funcReturnType = returnType;
        if (!inferringReturnType && funcStmt.IsGenerator)
        {
            if (funcStmt.IsAsync && returnType is not TypeInfo.AsyncGenerator)
            {
                funcReturnType = new TypeInfo.AsyncGenerator(returnType);
            }
            else if (!funcStmt.IsAsync && returnType is not TypeInfo.Generator)
            {
                funcReturnType = new TypeInfo.Generator(returnType);
            }
        }

        var thisFuncType = new TypeInfo.Function(paramTypes, funcReturnType, requiredParams, hasRest, thisType, paramNames);
        _newTargetSourceTypes[funcStmt] = thisFuncType;
        RegisterEditorSignature(thisFuncType, funcStmt, funcStmt.Name);
        var overloadKey = (_environment, funcName);

        // Check if this is an overload signature (no body)
        if (funcStmt.Body == null)
        {
            // A preparatory pass may already have installed this exact declaration's signature in
            // this environment. Do not turn a single ambient function into a two-entry overload
            // merely because the authoritative pass visits it again.
            if (!MarkBodylessFunctionCompleted(funcStmt))
                return;

            // This is an overload signature - save for later
            if (!_pendingOverloadSignatures.TryGetValue(overloadKey, out var signatures))
            {
                signatures = [];
                _pendingOverloadSignatures[overloadKey] = signatures;
            }
            signatures.Add(thisFuncType);
            TypeInfo declaredSignature = typeParams is { Count: > 0 }
                ? CopyEditorSignatureMetadata(thisFuncType, new TypeInfo.GenericFunction(typeParams, paramTypes, returnType,
                    requiredParams, hasRest, thisType, paramNames)) : thisFuncType;
            RegisterEditorSignature(declaredSignature, funcStmt, funcStmt.Name);
            if (!_pendingOverloadCallables.TryGetValue(overloadKey, out var callables))
                _pendingOverloadCallables[overloadKey] = callables = [];
            callables.Add((funcStmt, declaredSignature));

            // Also save type parameters if this is a generic overload
            if (typeParams != null && typeParams.Count > 0)
            {
                _pendingOverloadTypeParams[overloadKey] = typeParams;
            }

            // Ambient (`declare function`): there is no implementation to come — the declaration
            // itself defines the function. Define with the signatures accumulated so far; a
            // following ambient overload of the same name re-defines with the grown set.
            if (funcStmt.IsDeclare)
            {
                if (!_ambientOverloadSignatures.TryGetValue(overloadKey, out var ambientSignatures))
                {
                    ambientSignatures = [];
                    _ambientOverloadSignatures[overloadKey] = ambientSignatures;
                }
                TypeInfo ambientSignature = declaredSignature;
                ambientSignatures.Add(ambientSignature);
                RegisterEditorSignature(ambientSignature, funcStmt, funcStmt.Name);
                TypeInfo ambientType = ambientSignatures.Count == 1
                    ? ambientSignatures[0]
                    : new TypeInfo.OverloadSet(new List<TypeInfo>(ambientSignatures));
                _environment.Define(funcName, ambientType);
            }
            return;
        }

        // This is an implementation (has a body)
        ReportImplicitAnyParameters(funcStmt.Parameters, isAmbient: funcStmt.IsDeclare);

        TypeInfo funcType;

        // Check if there are pending overload signatures for this function
        if (_pendingOverloadSignatures.TryGetValue(overloadKey, out var pendingSignatures))
        {
            // Validate implementation is compatible with all signatures
            foreach (var sig in pendingSignatures)
            {
                if (thisFuncType.MinArity > sig.MinArity)
                {
                    throw new TypeCheckException($" Implementation of '{funcName}' requires {thisFuncType.MinArity} arguments but overload signature requires only {sig.MinArity}.", tsCode: "TS2394");
                }
            }

            // Check if we have type parameters (generic overloaded function)
            if (_pendingOverloadTypeParams.TryGetValue(overloadKey, out var overloadTypeParams))
            {
                // A common parameter list represents only homogeneous declarations. Mixed
                // groups retain each declaration's own generic scope, including nongeneric
                // fallbacks that must not acquire another overload's dependent parameters.
                var declarations = _pendingOverloadCallables[overloadKey];
                funcType = declarations.All(candidate => SameOverloadTypeParameters(declarations[0].Declaration, candidate.Declaration))
                    ? new TypeInfo.GenericOverloadedFunction(overloadTypeParams, pendingSignatures, thisFuncType)
                    : new TypeInfo.OverloadSet(declarations.Select(candidate => candidate.Signature).ToList());
                _pendingOverloadTypeParams.Remove(overloadKey);
            }
            else
            {
                // Create non-generic overloaded function type
                funcType = new TypeInfo.OverloadedFunction(pendingSignatures, thisFuncType);
            }

            // Clear pending signatures
            _pendingOverloadSignatures.Remove(overloadKey);
            _pendingOverloadCallables.Remove(overloadKey);
        }
        else if (typeParams != null && typeParams.Count > 0)
        {
            // Generic function (no overloads)
            funcType = new TypeInfo.GenericFunction(typeParams, paramTypes, returnType, requiredParams, hasRest, thisType, paramNames);
        }
        else
        {
            // Regular function (no overloads)
            funcType = thisFuncType;
        }

        // Define or update the function type (may have been hoisted earlier)
        RegisterEditorSignature(funcType, funcStmt, funcStmt.Name);
        if (funcType is TypeInfo.OverloadedFunction publicOverload)
            RegisterEditorPublicSignatures(funcType, publicOverload.Signatures);
        else if (funcType is TypeInfo.GenericOverloadedFunction publicGenericOverload)
            RegisterEditorPublicSignatures(funcType, publicGenericOverload.Signatures);
        else if (funcType is TypeInfo.OverloadSet publicMixedOverload)
            RegisterEditorPublicSignatures(funcType, publicMixedOverload.Signatures);
        // For overloaded functions, we need to update with the complete type
        if (!_environment.IsDefinedLocally(funcName) || funcType is TypeInfo.OverloadedFunction or TypeInfo.GenericOverloadedFunction or TypeInfo.OverloadSet)
        {
            _environment.Define(funcName, funcType);
        }

        // Register function type for typed compilation
        // For overloaded functions, use the implementation type
        if (funcType is TypeInfo.Function ft)
        {
            _typeMap.SetFunctionType(funcName, ft);
        }
        else if (funcType is TypeInfo.OverloadedFunction of)
        {
            _typeMap.SetFunctionType(funcName, of.Implementation);
        }
        else if (funcType is TypeInfo.GenericOverloadedFunction gof)
        {
            // For generic overloaded functions, use the implementation type
            _typeMap.SetFunctionType(funcName, gof.Implementation);
        }
        else if (funcType is TypeInfo.OverloadSet)
            _typeMap.SetFunctionType(funcName, thisFuncType);
        else if (funcType is TypeInfo.GenericFunction gf)
        {
            // For generic functions, store a function type with the unsubstituted types
            _typeMap.SetFunctionType(funcName, new TypeInfo.Function(gf.ParamTypes, gf.ReturnType, gf.RequiredParams, gf.HasRestParam, gf.ThisType));
        }

        // Check the body and (when un-annotated) resolve & register the inferred return type.
        CheckFunctionBodyAndInferReturn(
            funcStmt, funcEnv, paramTypes, requiredParams, hasRest, paramNames,
            thisType, typeParams, returnType, inferringReturnType, funcName, suppress: false);
    }

    /// <summary>
    /// Binds parameters and checks a function body, resolving and registering the inferred return
    /// type when the declaration carries no explicit return annotation. Shared by the normal
    /// declaration pass (<paramref name="suppress"/> = false) and by hoisting's speculative
    /// pre-resolution (<paramref name="suppress"/> = true, issue #383).
    ///
    /// In suppressed mode diagnostics are swallowed and the body is checked in recovery mode so
    /// every <c>return</c> is seen; any failure degrades to leaving the hoisted <c>any</c>
    /// placeholder. The real declaration pass re-checks the same body and reports diagnostics at
    /// their proper locations, so suppressed checking never produces a duplicate or final error.
    /// </summary>
    private void CheckFunctionBodyAndInferReturn(
        Stmt.Function funcStmt, TypeEnvironment funcEnv,
        List<TypeInfo> paramTypes, int requiredParams, bool hasRest, List<string> paramNames,
        TypeInfo? thisType, List<TypeInfo.TypeParameter>? typeParams,
        TypeInfo returnType, bool inferringReturnType, string funcName, bool suppress)
    {
        // Both callers guarantee a body: CheckFunctionDeclaration returns early for body-less
        // overload/ambient signatures, and RefineHoistedFunctionReturnType filters them out.
        List<Stmt> body = funcStmt.Body!;
        _newTargetSourceTypes[funcStmt] = new TypeInfo.Function(paramTypes, returnType, requiredParams, hasRest, thisType, paramNames);

        // The enclosing environment, where the (possibly refined) function type is registered.
        TypeEnvironment previousEnv = _environment;

        RegisterEditorScope(funcStmt, funcEnv, EditorScopeKind.Function, EditorSyntaxRole.Whole);

        // Add parameters to function environment and check body. Body-scope binding widens a bare
        // `?`-optional parameter with `| undefined` (the caller may omit it) — the function's own
        // callable signature (paramTypes, used for thisFuncType et al.) keeps the declared type.
        var bodyParamTypes = WidenOptionalParamsForBody(paramTypes, funcStmt.Parameters);
        for (int i = 0; i < funcStmt.Parameters.Count; i++)
        {
            DeclareValue(
                funcEnv,
                funcStmt.Parameters[i].Name,
                bodyParamTypes[i]);
        }

        // Save and set context - function bodies are isolated from outer loop/switch/label context
        TypeInfo? previousReturn = _currentFunctionReturnType;
        TypeInfo? previousThisType = _currentFunctionThisType;
        bool previousInAsync = _inAsyncFunction;
        bool previousInGenerator = _inGeneratorFunction;
        int previousLoopDepth = _loopDepth;
        int previousSwitchDepth = _switchDepth;
        var previousActiveLabels = new Dictionary<string, ActiveLabel>(_activeLabels);
        bool previousRecoveryMode = _recoveryMode;

        var previousInferredReturnTypes = _inferredReturnTypes;
        var previousInferredYieldTypes = _inferredYieldTypes;

        _environment = funcEnv;
        if (!suppress) MarkEditorBodyEntered(funcStmt);
        if (inferringReturnType)
        {
            _inferredReturnTypes = new List<TypeInfo>();
            _currentFunctionReturnType = TypeInfo.Inferred.Shared;
        }
        else
        {
            _currentFunctionReturnType = returnType;
        }
        // Collect yield operand types only while inferring a generator's type (#548). Set to null otherwise
        // so a nested explicitly-typed generator's yields cannot leak into an enclosing inferred one.
        _inferredYieldTypes = inferringReturnType && funcStmt.IsGenerator ? new List<TypeInfo>() : null;
        _currentFunctionThisType = thisType;
        _inAsyncFunction = funcStmt.IsAsync;
        _inGeneratorFunction = funcStmt.IsGenerator;
        _loopDepth = 0;
        _switchDepth = 0;
        _activeLabels.Clear();
        // Conformance/program checking collects diagnostics with recovery. Continue across
        // independent statements in every function body so one property or assignment error does
        // not hide later diagnostics in that body; standalone fail-fast checks retain their
        // statement-atomic behavior.
        if (suppress || _currentModule != null)
            _recoveryMode = true;
        if (suppress)
        {
            // Collect-and-discard: continue past errors to observe every `return`, record nothing.
            _suppressDiagnostics++;
        }

        // Push a new scope for declared variable types and record parameter types (widened, matching
        // the environment binding above — so a later reassignment narrows/widens against the TRUE
        // declared type, which for a bare-optional parameter includes undefined).
        PushDeclaredVariableScope();
        for (int i = 0; i < funcStmt.Parameters.Count; i++)
        {
            RecordDeclaredType(funcStmt.Parameters[i].Name.Lexeme, bodyParamTypes[i]);
        }

        // Enter escape analysis scope and register parameters as local variables
        _escapeAnalyzer.EnterScope();
        for (int i = 0; i < funcStmt.Parameters.Count; i++)
        {
            _escapeAnalyzer.DefineVariable(funcStmt.Parameters[i].Name.Lexeme);
        }

        // Isolate the narrowing context stack for this function body. Without this,
        // narrowings added by `if (x) return;` via AddNarrowing persist on the stack
        // and leak into sibling functions with parameters of the same name.
        PushEmptyNarrowingScope();

        try
        {
            bool bodyFailed = false;
            try
            {
                // Hoist inner function declarations so forward references resolve.
                // JS spec hoists all `function` decls to the top of the containing
                // scope before any statement executes; the TypeChecker needs to
                // mirror that to accept well-formed mutually-recursive inner fns.
                HoistClassDeclarations(body);
                HoistFunctionDeclarations(body, hoistBodyVars: true);

                // Hoist the body's own let/const (as `any`) so an inner function declared before a
                // later block-scoped binding in the SAME body can forward-reference it (#533).
                HoistLexicalDeclarations(body);

                RecordStableCaptureParameters(funcStmt.Parameters, body);

                CheckStmtList(body);

                // #367/#372: object-slot any number/boolean-typed local, parameter, or return that an
                // `any`/`undefined` assignment may have left holding the undefined sentinel. Runs after
                // the body so every sub-expression type is known. Skipped while speculating — it only
                // matters for the emitted output of the real pass.
                if (!suppress)
                    MarkUndefinedReachableNumericSlots(body, funcStmt.Parameters);
            }
            catch (TypeCheckException) when (suppress)
            {
                // An expected source error leaves the speculative `any` placeholder in place.
                bodyFailed = true;
            }

            // Resolve inferred return type from collected return expressions
            if (inferringReturnType && !bodyFailed)
            {
                var collected = _inferredReturnTypes!;

                TypeInfo inferredReturn;
                if (collected.Count == 0)
                {
                    inferredReturn = TypeInfo.Void.Shared;
                }
                else
                {
                    var distinct = collected.Distinct(TypeInfoEqualityComparer.Instance).ToList();
                    inferredReturn = CollapseOrCreateUnion(distinct);
                    if (!funcStmt.IsGenerator)
                        inferredReturn = WidenInferredClassMemberReturn(body, inferredReturn);
                }

                // Apply async/generator wrapping. A generator's type argument is its YIELD type (collected
                // above), not the `return`-derived inferredReturn (#548); a non-generator async function
                // wraps its return type in a Promise.
                if (funcStmt.IsGenerator)
                    inferredReturn = BuildInferredGeneratorType(_inferredYieldTypes!, funcStmt.IsAsync);
                else if (funcStmt.IsAsync && inferredReturn is not TypeInfo.Void)
                    inferredReturn = new TypeInfo.Promise(inferredReturn);

                returnType = inferredReturn;

                // Update the function type in the enclosing environment
                var updatedFuncType = typeParams != null && typeParams.Count > 0
                    ? (TypeInfo)new TypeInfo.GenericFunction(typeParams, paramTypes, inferredReturn, requiredParams, hasRest, thisType, paramNames)
                    : new TypeInfo.Function(paramTypes, inferredReturn, requiredParams, hasRest, thisType, paramNames);
                if (EditorFacts.IsEnabled && previousEnv.Get(funcName) is { } oldFunction)
                    CopyEditorPublicSignatures(oldFunction, updatedFuncType);
                if (previousEnv.Get(funcName) is not TypeInfo.OverloadSet)
                    previousEnv.Define(funcName, updatedFuncType);
                RegisterEditorSignature(updatedFuncType, funcStmt, funcStmt.Name);
                if (suppress)
                {
                    // Memoize so later passes re-register without re-checking the body.
                    _hoistInferredReturnTypes[funcStmt] = inferredReturn;
                }
                else
                {
                    if (updatedFuncType is TypeInfo.Function uf)
                        _typeMap.SetFunctionType(funcName, uf);
                    else if (updatedFuncType is TypeInfo.GenericFunction gf2)
                        _typeMap.SetFunctionType(funcName, new TypeInfo.Function(gf2.ParamTypes, gf2.ReturnType, gf2.RequiredParams, gf2.HasRestParam, gf2.ThisType));
                }
            }

            // Validate that non-void functions return a value on all code paths
            // Skip for void, generators (which use yield), async functions (which return Promise),
            // assertion predicates, and inferred return types (which may legitimately be void)
            if (_strictNullChecks && !inferringReturnType &&
                returnType is not TypeInfo.Void &&
                returnType is not TypeInfo.Generator &&
                returnType is not TypeInfo.AsyncGenerator &&
                returnType is not TypeInfo.TypePredicate { IsAssertion: true } &&
                returnType is not TypeInfo.AssertsNonNull &&
                !funcStmt.IsGenerator &&
                !funcStmt.IsAsync)
            {
                if (!DoesBlockDefinitelyReturn(body))
                {
                    throw new TypeCheckException($" Function '{funcStmt.Name.Lexeme}' must return a value of type '{returnType}'.", tsCode: "TS2366");
                }
            }
        }
        finally
        {
            PopNarrowingScope();

            // Pop the declared variable types scope
            PopDeclaredVariableScope();

            // Exit escape analysis scope
            _escapeAnalyzer.ExitScope();

            _environment = previousEnv;
            _currentFunctionReturnType = previousReturn;
            _inferredReturnTypes = previousInferredReturnTypes;
            _inferredYieldTypes = previousInferredYieldTypes;
            _currentFunctionThisType = previousThisType;
            _inAsyncFunction = previousInAsync;
            _inGeneratorFunction = previousInGenerator;
            _loopDepth = previousLoopDepth;
            _switchDepth = previousSwitchDepth;
            _activeLabels.Clear();
            foreach (var kvp in previousActiveLabels)
                _activeLabels[kvp.Key] = kvp.Value;
            _recoveryMode = previousRecoveryMode;
            if (suppress)
            {
                _suppressDiagnostics--;
            }
        }
    }

    /// <summary>
    /// Builds the inferred type of a generator function from the operand types of its <c>yield</c> /
    /// <c>yield*</c> expressions (collected in <see cref="_inferredYieldTypes"/> during body checking),
    /// wrapped in <see cref="TypeInfo.Generator"/> or <see cref="TypeInfo.AsyncGenerator"/>. The type
    /// argument is the YIELD type, not the function's <c>return</c> value (#548 — previously the inferred
    /// return type was reused, so a generator with no <c>return</c> always inferred <c>void</c>). A
    /// generator that yields nothing infers <c>never</c>, matching tsc's <c>Generator&lt;never, …&gt;</c>.
    /// </summary>
    private TypeInfo BuildInferredGeneratorType(IReadOnlyList<TypeInfo> collectedYields, bool isAsync)
    {
        TypeInfo yieldType;
        if (collectedYields.Count == 0)
        {
            yieldType = TypeInfo.Never.Shared;
        }
        else
        {
            var distinct = collectedYields.Distinct(TypeInfoEqualityComparer.Instance).ToList();
            yieldType = CollapseOrCreateUnion(distinct);
        }

        return isAsync ? new TypeInfo.AsyncGenerator(yieldType) : new TypeInfo.Generator(yieldType);
    }

    /// <summary>
    /// Validates that type predicate return types reference valid parameter names.
    /// </summary>
    private void ValidateTypePredicateReturnType(TypeInfo returnType, List<Stmt.Parameter> parameters, string funcName)
    {
        string? paramToCheck = null;

        if (returnType is TypeInfo.TypePredicate pred)
        {
            paramToCheck = pred.ParameterName;
        }
        else if (returnType is TypeInfo.AssertsNonNull assertsNonNull)
        {
            paramToCheck = assertsNonNull.ParameterName;
        }

        if (paramToCheck != null)
        {
            // Check if the parameter exists in the function signature
            bool paramExists = parameters.Any(p => p.Name.Lexeme == paramToCheck);

            // Also allow 'this' as a valid target for type predicates
            if (!paramExists && paramToCheck != "this")
            {
                throw new TypeCheckException(
                    $" Type predicate in function '{funcName}' references parameter '{paramToCheck}' which is not in the function signature.", tsCode: "TS2304");
            }
        }
    }
}
