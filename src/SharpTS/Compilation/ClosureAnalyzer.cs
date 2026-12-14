using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Analyzes the AST to determine which variables are captured by closures.
/// </summary>
/// <remarks>
/// Traverses the AST before IL emission to identify variables defined in outer scopes
/// that are referenced inside nested functions or arrow functions. These "captured"
/// variables require special handling via display classes during IL compilation.
/// Used by <see cref="ILCompiler"/> to decide whether arrow functions need closure
/// support or can be compiled as simple static methods.
/// </remarks>
/// <seealso cref="ILCompiler"/>
/// <seealso cref="CompilationContext"/>
public partial class ClosureAnalyzer : AstVisitorBase
{
    private readonly IReadOnlyDictionary<Stmt.Class, Expr.ClassExpr>? _runtimeClassDeclarations;
    private readonly Dictionary<Expr.Call, List<Stmt>>? _evalPrograms;
    private bool _visitingEvalProgram;
    private bool _strictContext;

    public ClosureAnalyzer(IReadOnlyDictionary<Stmt.Class, Expr.ClassExpr>? runtimeClassDeclarations = null,
        Dictionary<Expr.Call, List<Stmt>>? evalPrograms = null)
    {
        _runtimeClassDeclarations = runtimeClassDeclarations;
        _evalPrograms = evalPrograms;
    }

    protected override void VisitCall(Expr.Call expression)
    {
        base.VisitCall(expression);
        // With lowering prepares literal eval early so its closures capture
        // the same lexical object temporary as ordinary source closures.
        if (GetEvalProgram(expression) is { } statements)
        {
            bool previousStrict = _strictContext;
            bool previousEval = _visitingEvalProgram;
            _strictContext |= DirectivePrologue.HasUseStrict(statements);
            _visitingEvalProgram = true;
            try
            {
                if (_evalPrograms is not null && _strictContext)
                    _evalPrograms[expression] = statements = StaticEvalLowering.IsolateStrictDeclarations(statements, expression.Paren);
                if (!_strictContext && expression.Callee is Expr.Variable { Name.Lexeme: "eval" })
                    RecordEvalDeclarationConflict(expression, statements);
                PrepareEvalTemplateCache(statements);
                foreach (var statement in statements) Visit(statement);
            }
            finally
            {
                _visitingEvalProgram = previousEval;
                _strictContext = previousStrict;
            }
        }
    }

    // Maps each function AST node to the set of variable names it captures
    private readonly Dictionary<object, HashSet<string>> _captures = [];

    // Maps each function AST node to the set of variable names defined within it (including params)
    private readonly Dictionary<object, HashSet<string>> _localVars = [];

    // Stack of scopes - each scope tracks variables declared at that level
    private readonly Stack<HashSet<string>> _scopeStack = new();
    private readonly Dictionary<HashSet<string>, object?> _scopeOwners = [];
    private readonly HashSet<HashSet<string>> _namespaceScopes = [];

    // Current function being analyzed (for tracking captures)
    private object? _currentFunction;

    private TypeMap? _checkedTypes;
    private IReadOnlySet<string>? _moduleClrImports;

    // Current function's name (for self-reference detection in named function expressions)
    private string? _currentFunctionName;

    // Set of variables defined in outer scopes relative to current function
    private readonly HashSet<string> _outerVariables = [];

    // ============================================
    // New: Function-level capture tracking
    // ============================================

    // Stack of function scopes - tracks the function node at each nesting level
    private readonly Stack<object?> _functionStack = new();
    private readonly Stack<(Expr.ClassExpr Expression, HashSet<object?> EnclosingFunctions)> _classCaptureOwners = new();

    // Maps function node → set of its local variables that are captured by inner closures
    private readonly Dictionary<object, HashSet<string>> _functionCapturedLocals = [];

    // Maps capturing function node → (captured name → defining function node).
    // Records WHICH enclosing scope provides each captured variable, so the
    // compiler can route the access to the correct display class without
    // name-matching across unrelated scopes (which aliases shadowed names).
    private readonly Dictionary<object, Dictionary<string, object>> _captureSources = [];

    // Maps closure node → captured names whose binding is a top-level BLOCK-scoped
    // declaration (the nearest declaring scope outside every function is a nested
    // scope, not the module root), captured by a closure created DIRECTLY in
    // top-level code (function stack depth 1). Such a capture must snapshot the
    // block's local like any ordinary local capture: a same-named entry-point
    // display class field belongs to a DIFFERENT (module-level) binding that the
    // block one shadows (#1222). Recorded only at depth 1 because a nested
    // closure's creation site can't see the entry method's locals — those shapes
    // keep the historical $entryPointDC chain routing.
    private readonly Dictionary<object, HashSet<string>> _directTopLevelBlockCaptures = [];

    // Lexical provenance at every closure depth. Unlike the direct-capture map,
    // this does not imply that an entry-point local is visible at creation time.
    private readonly Dictionary<object, HashSet<string>> _topLevelBlockCaptures = [];

    // Maps function/arrow node → names it declares as `for (let/const …)` loop
    // bindings. Each iteration of such a loop gets its OWN binding (ECMA-262
    // 13.7.4 CreatePerIterationEnvironment), so a closure created in one iteration
    // must capture a value distinct from other iterations. The shared function
    // display class is a SINGLE instance per call, so routing a per-iteration loop
    // binding through it makes every closure read the loop's final value (#649).
    // Excluding these from the function DC keeps them as locals / state-machine
    // fields that closures snapshot per iteration — matching the top-level case,
    // which already stays correct for the same reason.
    private readonly Dictionary<object, HashSet<string>> _functionLoopBindings = [];

    // Names declared by a NON-loop binding in a function/arrow (params, plain
    // `let`/`const`/`var`). Used to keep the per-iteration exclusion shadow-safe:
    // a name that is also an ordinary captured-and-mutated local must keep its
    // shared function-DC slot, so it is excluded from the loop-binding set.
    private readonly Dictionary<object, HashSet<string>> _functionNonLoopDecls = [];

    // Names declared by a block-scoped `let`/`const` inside a LOOP BODY of a
    // function/arrow, plus `for-of`/`for-in` loop variables (#1223). Like the
    // for-initializer bindings above, each iteration creates a fresh binding
    // (ECMA-262 13.7.4 / 14.7.5.13), so a closure created in one iteration must
    // not share a function-DC slot with other iterations. Only names that are
    // never reassigned after initialization are excluded from the DC (see
    // GetPerIterationLoopBindings) — for those, the closure's creation-time
    // snapshot is indistinguishable from a live per-iteration binding.
    private readonly Dictionary<object, HashSet<string>> _functionLoopBodyDecls = [];

    // Names assigned (=, compound/logical assign, ++/--) anywhere in the program,
    // including inside nested closures. Program-global and name-keyed on purpose:
    // an assignment to `x` anywhere conservatively disqualifies every loop-body
    // declaration named `x` from the per-iteration exclusion, keeping today's
    // shared-DC mutation visibility for reassigned bindings.
    private readonly HashSet<string> _assignedNames = [];

    // Defining function → names captured INDIRECTLY from it through a chain that
    // sync-arrow value-forwarding CANNOT traverse (a nested function-expression or
    // async-arrow boundary sits between the capturing closure and the defining
    // scope). Sync-arrow capture sets stay innermost-only, so such captures can only
    // be relayed through a shared scope display class — a per-iteration name kept out
    // of the DC would populate as null at the inner closure's creation site. Loop-body
    // declarations captured this way therefore decline the per-iteration exclusion and
    // keep their DC slot (fused-iteration behavior). Chains made ENTIRELY of
    // intermediate sync arrows are handled instead by value-forwarding, so they are
    // NOT recorded here (see _pendingSyncChainForwards / #1231).
    private readonly Dictionary<object, HashSet<string>> _functionRelayCaptures = [];

    // Top-level (module-scope) names bound per loop iteration: loop-body let/const,
    // for-of/for-in loop variables, and for-initializer let/const declared outside any
    // function. #1201 never lifts loop declarations to the entry-point display class,
    // so these take the value-snapshot path. Used by the sync-arrow chain forwarding
    // post-pass to decide which top-level captures need value-forwarding (#1231).
    private readonly HashSet<string> _topLevelPerIterationBindings = [];

    // Candidate sync-arrow chain forwards recorded during traversal and resolved by
    // ApplySyncArrowChainForwarding after the walk completes (once per-iteration
    // classification is final). Each entry: an inner closure captures Name from
    // DefiningFunc (null = top level) through Intermediates — one or more enclosing
    // plain (non-async) arrows that do not themselves reference Name. When Name turns
    // out to be a per-iteration snapshot-path binding, it is unioned onto every
    // intermediate arrow's capture set so each snapshots/relays the per-iteration value
    // BY VALUE, rather than the inner closure reading null (#1231). Mirrors what
    // PropagateCaptureUpAsyncArrowChain does eagerly for async arrows (#716).
    private readonly List<(string Name, object? DefiningFunc, List<object> Intermediates)> _pendingSyncChainForwards = [];

    // Loop-BODY nesting depth within the CURRENT function/arrow. Zero outside
    // loop bodies; saved/reset/restored across nested function boundaries (a
    // nested callable's own declarations are not per-iteration relative to an
    // enclosing loop of its parent).
    private int _loopBodyDepth;

    // ============================================
    // Performance optimization: Inverse index
    // ============================================

    // O(1) lookup for whether any variable is captured (inverse of _captures)
    private readonly HashSet<string> _allCapturedVariables = [];

    // Per-iteration reference-cell analysis (#650), run alongside capture analysis
    // and reachable wherever this analyzer is threaded (via _ctx.ClosureAnalyzer).
    private readonly PerIterationCellAnalyzer _cells = new();
    private readonly LoopBodyCellAnalyzer _bodyCells = new();

    internal bool IsLoopBodyCellDeclaration(Token declaration) => _bodyCells.IsCellDeclaration(declaration);
    internal bool IsMappedArgumentParameter(Token declaration) => _bodyCells.IsMappedArgumentParameter(declaration);
    internal object? GetLoopBodyCellOwner(Token declaration) => _bodyCells.GetCellOwner(declaration);
    internal bool IsOrdinaryBlockShadowDeclaration(Token declaration) => _bodyCells.IsOrdinaryBlockShadowDeclaration(declaration);
    internal bool IsFunctionBodyVarDeclaration(Token declaration) => _bodyCells.IsFunctionBodyVarDeclaration(declaration);
    internal Token? GetFunctionBodyVarDeclaration(Token declaration) => _bodyCells.GetFunctionBodyVarDeclaration(declaration);
    internal IReadOnlyList<(Token Declaration, Token Parameter)> GetParameterBodyCopies(List<Stmt> body) =>
        _bodyCells.GetParameterBodyCopies(body);
    internal IReadOnlyList<Token> GetUndefinedBodyVars(List<Stmt> body) => _bodyCells.GetUndefinedBodyVars(body);
    internal IReadOnlyList<Token> GetClassStaticBlockVars(List<Stmt> body) => _bodyCells.GetClassStaticBlockVars(body);
    internal HashSet<string> GetCellOnlyCapturedLocalNames(object owner) => _bodyCells.GetCellOnlyCapturedNames(owner);
    internal bool TryGetLoopBodyCellCapture(object closure, string name, out Token declaration) =>
        _bodyCells.TryGetCaptureDeclaration(closure, name, out declaration);
    internal IReadOnlyDictionary<string, Token>? GetLoopBodyCellCaptures(object closure) =>
        _bodyCells.ClosureCaptures.GetValueOrDefault(closure);
    internal bool IsReferenceToDeclaration(Expr.Variable reference, Token declaration) =>
        _bodyCells.IsReferenceToDeclaration(reference, declaration);
    internal bool TryGetPrivateSelfCapture(object closure, string name, out Token declaration) =>
        _bodyCells.TryGetPrivateSelfCapture(closure, name, out declaration);
    internal bool TryGetClassSelfOwner(Expr.Variable reference, out Expr.ClassExpr owner)
    {
        if (_bodyCells.CanTransportClassSelf(reference))
            return _bodyCells.TryGetClassSelfOwner(reference, out owner);
        owner = null!;
        return false;
    }

    /// <summary>
    /// The <c>for (let/const …)</c> binding names in <paramref name="loop"/> that need
    /// a per-iteration reference cell (#650); empty when none do.
    /// </summary>
    public HashSet<string> GetForLoopCells(Stmt.For loop) => _cells.GetForLoopCells(loop);

    /// <summary>
    /// The captured names in <paramref name="closure"/> that hold a per-iteration cell
    /// (the closure body must dereference <c>StrongBox.Value</c>); empty when none do.
    /// </summary>
    public HashSet<string> GetClosureCellFields(object closure)
    {
        var cells = new HashSet<string>(_cells.GetClosureCellFields(closure));
        if (_bodyCells.ClosureCaptures.TryGetValue(closure, out var bodyCells))
            cells.UnionWith(bodyCells.Keys);
        return cells;
    }

    /// <summary>
    /// Gets the captured variables for a given function/arrow AST node.
    /// </summary>
    public HashSet<string> GetCaptures(object functionNode)
    {
        return _captures.TryGetValue(functionNode, out var captures)
            ? captures
            : [];
    }

    /// <summary>
    /// Checks if a variable is captured by any inner function in the current scope.
    /// O(1) lookup using inverse index.
    /// </summary>
    public bool IsVariableCaptured(string name)
    {
        return _allCapturedVariables.Contains(name);
    }

    internal bool IsUncapturedFunctionBinding(Expr.Variable reference, BindingSymbol symbol, TypeMap typeMap,
        bool requireParameter = false)
    {
        // The cell analysis resolves the source reference and the checker declaration independently.
        // Also respect captures in prepared eval programs, which the ordinary closure visitor visits.
        return _bodyCells.UncapturedFunctionBinding(reference, requireParameter) is { } binding
            && ReferenceEquals(typeMap.GetValueBinding(binding.Declaration), symbol)
            && (!_functionCapturedLocals.TryGetValue(binding.Owner, out var captured) || !captured.Contains(symbol.Name));
    }

    /// <summary>
    /// Gets the set of local variables for a function that are captured by inner closures.
    /// These variables need to be hoisted to a display class for proper mutation propagation.
    /// </summary>
    public HashSet<string> GetCapturedLocals(object functionNode)
    {
        return _functionCapturedLocals.TryGetValue(functionNode, out var locals)
            ? locals
            : [];
    }

    /// <summary>
    /// Returns the names that <paramref name="functionNode"/> declares EXCLUSIVELY as
    /// per-iteration loop bindings (never also as an ordinary local/param):
    /// <c>for (let/const …)</c> initializer bindings (#649), plus loop-BODY block-scoped
    /// <c>let</c>/<c>const</c> declarations and <c>for-of</c>/<c>for-in</c> loop variables
    /// that are never reassigned and never captured through an intermediate closure (#1223).
    /// These must be kept out of the shared function display class so closures created
    /// in different iterations capture distinct per-iteration values (ECMA-262 13.7.4).
    /// Callers intersect this with the captured-locals set.
    /// </summary>
    public HashSet<string> GetPerIterationLoopBindings(object functionNode)
    {
        var result = _functionLoopBindings.TryGetValue(functionNode, out var bindings)
            ? new HashSet<string>(bindings)
            : [];
        // Shadow-safety: a name that is ALSO an ordinary declaration in this function
        // keeps its shared slot (an ordinary captured-and-mutated local must stay in
        // the function DC). Only purely-loop bindings are eligible for exclusion.
        _functionNonLoopDecls.TryGetValue(functionNode, out var nonLoop);
        if (nonLoop != null)
            result.ExceptWith(nonLoop);

        // Loop-BODY block-scoped declarations (#1223): per-iteration bindings like the
        // for-initializer names above, but excluded only when never reassigned — a
        // reassigned binding keeps its shared DC slot so mutations made after a closure
        // captures it stay visible within the iteration (today's behavior). Never-
        // reassigned bindings have a constant value per iteration, so the closure's
        // creation-time snapshot is exactly the per-iteration binding. Names captured
        // through an intermediate closure also keep their DC slot — the snapshot
        // populate cannot reach the local from the intermediate body (see
        // _functionRelayCaptures).
        if (_functionLoopBodyDecls.TryGetValue(functionNode, out var bodyDecls))
        {
            _functionRelayCaptures.TryGetValue(functionNode, out var relayed);
            foreach (var name in bodyDecls)
            {
                if (nonLoop != null && nonLoop.Contains(name)) continue;
                if (_assignedNames.Contains(name)) continue;
                if (relayed != null && relayed.Contains(name)) continue;
                result.Add(name);
            }
        }
        return result;
    }

    /// <summary>
    /// Returns the function/arrow AST node whose scope defines the variable
    /// <paramref name="name"/> captured by <paramref name="functionNode"/>,
    /// or null when the variable is top-level (or not a recorded capture).
    /// </summary>
    public object? GetCaptureSource(object functionNode, string name)
    {
        return _captureSources.TryGetValue(functionNode, out var sources) &&
               sources.TryGetValue(name, out var src)
            ? src
            : null;
    }

    /// <summary>
    /// True when <paramref name="functionNode"/> — a closure created directly in
    /// top-level code — captures <paramref name="name"/> from a top-level BLOCK
    /// scope rather than the module root scope (#1222). The capture then denotes
    /// the block's binding, which may lexically shadow a same-named module-level
    /// binding; name-keyed routing to the entry-point display class would read
    /// the outer binding instead. Callers must still exclude #1201-lifted
    /// bindings (whose home IS the display-class field) before rerouting.
    /// </summary>
    public bool IsDirectTopLevelBlockScopedCapture(object functionNode, string name)
    {
        return _directTopLevelBlockCaptures.TryGetValue(functionNode, out var names) &&
               names.Contains(name);
    }

    public bool IsTopLevelBlockScopedCapture(object functionNode, string name) =>
        _topLevelBlockCaptures.TryGetValue(functionNode, out var names) && names.Contains(name);


    /// <summary>
    /// Analyze the entire program to detect captures.
    /// </summary>
    public void Analyze(List<Stmt> statements) => Analyze(statements, null, null);

    internal void Analyze(
        List<Stmt> statements,
        TypeMap? checkedTypes,
        IReadOnlyDictionary<Stmt, IReadOnlySet<string>>? moduleClrImports)
        => Analyze(statements, checkedTypes, moduleClrImports, null);

    internal void Analyze(
        List<Stmt> statements,
        TypeMap? checkedTypes,
        IReadOnlyDictionary<Stmt, IReadOnlySet<string>>? moduleClrImports,
        IReadOnlyDictionary<Stmt, object>? moduleOwners)
    {
        // Resolve lexical declaration identities before ordinary capture discovery.
        // A named class expression's immutable self is carried by its evaluated
        // definition, independently of any same-spelled outer variable storage.
        _bodyCells.Analyze(statements, moduleOwners, _runtimeClassDeclarations);
        if (checkedTypes != null) _bodyCells.MarkUndefinedBodyVarReferences(checkedTypes);
        _checkedTypes = checkedTypes;
        if (moduleOwners is null)
        {
            AnalyzeRoot(statements, moduleClrImports);
        }
        else
        {
            // External modules have distinct lexical roots. The compiler already
            // supplies the actual source owner for each statement; script files
            // deliberately share one owner and therefore one global root.
            object unowned = new();
            foreach (var root in statements.GroupBy(
                         statement => moduleOwners.GetValueOrDefault(statement) ?? unowned,
                         ReferenceEqualityComparer.Instance))
                AnalyzeRoot(root.ToList(), moduleClrImports, root.Key is Modules.ParsedModule);
        }
        _moduleClrImports = null;
        _checkedTypes = null;

        // Resolve sync-arrow chain forwards now that every capture and per-iteration
        // classification is final (#1231).
        ApplySyncArrowChainForwarding();

        // Per-iteration cell analysis (#650) is independent of capture-source state,
        // so run it as its own pass over the same statements.
        _cells.Analyze(statements);
        foreach (var (closure, captures) in _bodyCells.ClosureCaptures)
        {
            if (!_captures.TryGetValue(closure, out var names)) _captures[closure] = names = [];
            names.UnionWith(captures.Keys);
            _allCapturedVariables.UnionWith(captures.Keys);
        }
    }

    private void AnalyzeRoot(List<Stmt> statements,
        IReadOnlyDictionary<Stmt, IReadOnlySet<string>>? moduleClrImports, bool module = false)
    {
        _strictContext = module || DirectivePrologue.HasUseStrict(statements);
        EnterScope();
        HoistFunctionDeclarations(statements, hoistOwnedVars: true);
        foreach (var statement in statements)
        {
            _moduleClrImports = moduleClrImports?.GetValueOrDefault(statement);
            Visit(statement);
        }
        ExitScope();
    }
    /// <summary>
    /// Pre-declares function declaration names in the current scope so that forward
    /// references to sibling functions resolve as outer-scope references (and therefore
    /// as captures) when those siblings' bodies are analyzed before the declarations
    /// are reached in source order. Matches the interpreter's block-level hoisting
    /// (see <c>Interpreter.Statements.cs</c> and <c>Interpreter.HoistFunctionDeclarations</c>).
    /// </summary>
    private void HoistFunctionDeclarations(IEnumerable<Stmt> statements, bool hoistOwnedVars = false)
    {
        if (hoistOwnedVars)
        {
            // Raw accessor bodies have not passed through VarHoister. Handler
            // lexical scopes must not hide their function-owned var bindings.
            var variables = new OwnedVarCollector();
            foreach (var statement in statements) variables.Visit(statement);
            foreach (var name in variables.Names) DeclareVariable(name);
        }
        foreach (var stmt in statements)
        {
            // Comma-separated declarations are a scope-transparent Sequence.
            // Hoisted closures must see every binding before their bodies are
            // analyzed, just as they do for separate declaration statements.
            if (stmt is Stmt.Sequence sequence)
                HoistFunctionDeclarations(sequence.Statements);
            else if (stmt is Stmt.Function f && f.Body != null)
                DeclareVariable(f.Name.Lexeme);
            else if (stmt is Stmt.Export export && export.Declaration is Stmt.Function ef && ef.Body != null)
                DeclareVariable(ef.Name.Lexeme);
            // Also hoist `var X = ...` declarations so inner function declarations appearing
            // earlier in source order see them as captured outer variables. JS spec hoists
            // var declarations to the top of the enclosing function. Without this, lodash's
            // pattern `function baseRest() { ... setToString(...) ... } ... var setToString
            // = shortOut(baseSetToString);` makes baseRest treat setToString as undeclared,
            // and the compiled inner function body emits a runtime ReferenceError fallback.
            else if (stmt is Stmt.Var vr && vr.IsVar && !vr.IsDeclare)
                DeclareVariable(vr.Name.Lexeme);
            // Pre-declare block-scoped let/const for the same reason (#533): an inner function
            // declared BEFORE a let/const in this scope must still capture it, because the function
            // only runs after the binding is initialized. This method is called per-scope (module,
            // block, function body, arrow body), so each binding is declared in its own scope.
            // Unlike var, no source-order initialization is implied — capture analysis only needs to
            // know which scope OWNS the name so the inner function shares the binding's slot.
            else if (stmt is Stmt.Var lt && !lt.IsVar && !lt.IsDeclare)
                DeclareVariable(lt.Name.Lexeme, isPerIterationBinding: true);
            else if (stmt is Stmt.Const ct)
                DeclareVariable(ct.Name.Lexeme, isPerIterationBinding: true);
            else if (stmt is Stmt.Using resource)
            {
                foreach (var binding in resource.Bindings)
                    if (binding.Name is { } token)
                        DeclareVariable(token.Lexeme, isPerIterationBinding: true);
            }
            else if (stmt is Stmt.Class cl)
                DeclareVariable(cl.Name.Lexeme, isPerIterationBinding: true);
            else if (_currentFunction is not null && stmt is Stmt.Enum { IsAmbient: false, IsConst: false } e)
                DeclareVariable(e.Name.Lexeme, isPerIterationBinding: true);
        }
    }

    #region Scope management

    private void EnterScope()
    {
        HashSet<string> scope = [];
        _scopeStack.Push(scope);
        _scopeOwners.Add(scope, _currentFunction);
    }

    private void ExitScope()
    {
        var scope = _scopeStack.Pop();
        _scopeOwners.Remove(scope);
        _evalLexicalNames.Remove(scope);
    }

    /// <param name="name">The declared identifier.</param>
    /// <param name="isPerIterationBinding">True when the declaration creates a fresh
    /// binding per loop iteration: a block-scoped <c>let</c>/<c>const</c> (callers pass
    /// this from the statement kind; the loop-body check happens here via
    /// <see cref="_loopBodyDepth"/>) or a <c>for-of</c>/<c>for-in</c> loop variable.</param>
    private void DeclareVariable(string name, bool isPerIterationBinding = false)
    {
        if (_scopeStack.TryPeek(out var scope))
        {
            scope.Add(name);
            if (isPerIterationBinding && !_strictContext)
            {
                if (!_evalLexicalNames.TryGetValue(scope, out var names))
                    _evalLexicalNames[scope] = names = new(StringComparer.Ordinal);
                names.Add(name);
            }
        }

        // Track local variables for the current function
        if (_currentFunction != null && _localVars.TryGetValue(_currentFunction, out var locals))
            locals.Add(name);

        // Record every NON-loop declaration so the per-iteration exclusion stays
        // shadow-safe (see _functionNonLoopDecls). A for-let/const loop binding is
        // declared with its name parked in _pendingLoopBindings, so it is skipped
        // here and counts only as a loop binding. A block-scoped let/const inside a
        // loop body is likewise a per-iteration binding (#1223) and counts in
        // _functionLoopBodyDecls instead of the non-loop set.
        if (_currentFunction != null && !_pendingLoopBindings.Contains(name))
        {
            if (isPerIterationBinding && _loopBodyDepth > 0)
            {
                if (!_functionLoopBodyDecls.TryGetValue(_currentFunction, out var bodyDecls))
                    _functionLoopBodyDecls[_currentFunction] = bodyDecls = [];
                bodyDecls.Add(name);
            }
            else
            {
                if (!_functionNonLoopDecls.TryGetValue(_currentFunction, out var nonLoop))
                    _functionNonLoopDecls[_currentFunction] = nonLoop = [];
                nonLoop.Add(name);
            }
        }
        else if (_currentFunction == null && isPerIterationBinding && _loopBodyDepth > 0)
        {
            // Top-level loop-BODY block-scoped let/const, or a for-of/for-in loop
            // variable declared at module scope (#1231). For-INITIALIZER bindings at
            // module scope are recorded by VisitFor (they declare with _loopBodyDepth 0).
            _topLevelPerIterationBindings.Add(name);
        }
    }

    // Loop-binding names currently being declared by a for-initializer, so
    // DeclareVariable records them as loop bindings rather than ordinary locals.
    private readonly HashSet<string> _pendingLoopBindings = [];

    private void ReferenceVariable(string name, Expr.Variable? reference = null)
    {
        ReferenceEvalBindings(name, reference);
        if (_currentFunction == null) return;

        // Intrinsic values need no capture, but a lexical declaration with the same name
        // must reach the ordinary self/local/outer ownership checks below.
        if (name is "Math" or "console" or "undefined" && !_scopeStack.Any(scope => scope.Contains(name)))
            return;

        // Skip other built-ins.
        if (name is "console.log" or "NaN" or "Infinity" or "Symbol")
            return;

        // Namespace members have namespace-owned static storage. Treating them
        // as module captures can select an unrelated same-spelled module field.
        foreach (var scope in _scopeStack)
            if (scope.Contains(name))
            {
                if (_namespaceScopes.Contains(scope)) return;
                break;
            }

        // Check for self-reference in named function expressions
        // This needs to happen BEFORE the local variable check
        if (name == _currentFunctionName)
        {
            _captures[_currentFunction].Add(name);
            _allCapturedVariables.Add(name); // O(1) inverse index
            return;
        }

        // Check if this is a local variable in the current function
        if (FindDefiningFunction(name) == _currentFunction)
            return;

        // Check if it's an outer variable - this means it's captured
        if (_outerVariables.Contains(name))
        {
            _captures[_currentFunction].Add(name);
            _allCapturedVariables.Add(name); // O(1) inverse index

            // Track that this variable is captured from its defining function
            // This enables function-level display class creation
            // Walk up the function stack to find which function defines this variable
            var definingFunc = FindDefiningFunction(name);
            foreach (var (expression, enclosingFunctions) in _classCaptureOwners)
                if (definingFunc == null || enclosingFunctions.Contains(definingFunc))
                {
                    _captures[expression].Add(name);
                    // Class definitions retain the same live binding as their
                    // methods' closures, even when a method declares a shadow
                    // with the same spelling.
                    if (definingFunc != null)
                    {
                        if (!_captureSources.TryGetValue(expression, out var classSources))
                            _captureSources[expression] = classSources = [];
                        classSources[name] = definingFunc;
                    }
                    // Creating this evaluated class needs the same enclosing
                    // binding even when only one of its initializers reads it.
                    foreach (var frame in _functionStack)
                    {
                        if (ReferenceEquals(frame, definingFunc)) break;
                        if (frame == null || !enclosingFunctions.Contains(frame)) continue;
                        _captures[frame].Add(name);
                        if (definingFunc != null)
                        {
                            if (!_captureSources.TryGetValue(frame, out var relaySources))
                                _captureSources[frame] = relaySources = [];
                            relaySources[name] = definingFunc;
                        }
                    }
                }
            if (definingFunc != null)
            {
                // The variable is defined in some function, not at top level
                // Mark it as captured in the defining function
                if (!_functionCapturedLocals.TryGetValue(definingFunc, out var capturedLocals))
                {
                    capturedLocals = [];
                    _functionCapturedLocals[definingFunc] = capturedLocals;
                }
                capturedLocals.Add(name);

                // A named function expression's name is a binding in that
                // function's own environment. If an inner closure captures the
                // name, make the defining function expression capturing too so
                // its display class gets the self-reference field populated with
                // the wrapping $TSFunction (rather than resolving an outer
                // same-named binding).
                if (definingFunc is Expr.ArrowFunction { Name: { } functionName } definingArrow
                    && functionName.Lexeme == name)
                {
                    _captures[definingArrow].Add(name);
                    _allCapturedVariables.Add(name);
                }

                // Record the defining scope for this capture. Within a single
                // function's analysis the scope stack is fixed, so repeated
                // references resolve to the same defining function.
                if (!_captureSources.TryGetValue(_currentFunction, out var sources))
                {
                    sources = [];
                    _captureSources[_currentFunction] = sources;
                }
                sources[name] = definingFunc;

                // Indirect capture (an intermediate callable sits between this closure
                // and the defining scope). An all-sync-arrow chain is value-forwarded so
                // per-iteration bindings reach the inner closure by value (#1231); a chain
                // crossing a function/async-arrow boundary declines the per-iteration
                // exclusion and relays through the shared DC instead (#1223).
                RecordChainCapture(name, definingFunc);

                PropagateCaptureUpAsyncArrowChain(name, definingFunc);
            }
            else
            {
                // Top-level capture (no enclosing function defines the name).
                // A chained capture through intermediate sync arrows is value-forwarded
                // like the function-local case (#1231).
                RecordChainCapture(name, null);

                if (IsNearestDeclaringScopeNested(name))
                {
                    // Intermediate closures may relay this binding's lexical cell
                    // without reading it themselves. Preserve its provenance there
                    // too, so capture filtering cannot replace the relay with a
                    // same-named module function.
                    int depth = _functionStack.Count;
                    foreach (var frame in _functionStack)
                    {
                        if (frame is not null)
                        {
                            if (!_topLevelBlockCaptures.TryGetValue(frame, out var lexicalCaptures))
                                _topLevelBlockCaptures[frame] = lexicalCaptures = [];
                            lexicalCaptures.Add(name);
                            if (depth == 1)
                            {
                                if (!_directTopLevelBlockCaptures.TryGetValue(frame, out var directCaptures))
                                    _directTopLevelBlockCaptures[frame] = directCaptures = [];
                                directCaptures.Add(name);
                            }
                        }
                        depth--;
                    }
                }
            }
        }
    }

    /// <summary>
    /// True when the innermost scope on the stack declaring <paramref name="name"/>
    /// is NOT the root (module) scope. Only meaningful for names with no defining
    /// function (see <see cref="FindDefiningFunction"/>): for those, every scope
    /// declaring the name lies in the top-level region, so a non-root hit means a
    /// top-level block binding. <c>Stack&lt;T&gt;</c> enumerates LIFO, so the last
    /// scope enumerated is the root pushed by <see cref="Analyze"/>.
    /// </summary>
    private bool IsNearestDeclaringScopeNested(string name)
    {
        int index = 0;
        int count = _scopeStack.Count;
        foreach (var scope in _scopeStack)
        {
            index++;
            if (scope.Contains(name))
                return index < count;
        }
        return false;
    }

    /// <summary>
    /// A STANDALONE async arrow (one not nested in an async <em>function</em>) copies each captured
    /// variable BY VALUE into its own state machine — there is no shared display class to relay it,
    /// unlike sync arrows. So an INTERMEDIATE async arrow that does not itself reference
    /// <paramref name="name"/> must still capture-and-forward it for a deeper nested arrow that does,
    /// or the deeper arrow's capture array reads it as null (#716). This mirrors the up-the-chain
    /// propagation <see cref="VisitThis"/> already does for <c>this</c>, but unions
    /// <paramref name="name"/> onto enclosing ASYNC arrow frames only — sync arrows relay captures
    /// through shared scope display classes and rely on per-arrow capture sets staying innermost-only,
    /// so adding to them would perturb that machinery. Stops at the variable's defining scope (its
    /// owner, which already has it as a local) and at the first non-async-arrow boundary (a sync arrow
    /// or any function declaration), beyond which a different relay mechanism applies. Only invoked for
    /// function-local captures (<paramref name="definingFunc"/> non-null); top-level variables reach an
    /// arrow through the entry-point display class, not capture forwarding, so they are not propagated.
    /// </summary>
    private void PropagateCaptureUpAsyncArrowChain(string name, object definingFunc)
    {
        // _functionStack enumerates innermost-first; the top is _currentFunction (already recorded).
        bool passedCurrent = false;
        foreach (var frame in _functionStack)
        {
            if (!passedCurrent)
            {
                if (ReferenceEquals(frame, _currentFunction)) passedCurrent = true;
                continue;
            }
            if (ReferenceEquals(frame, definingFunc))
                break; // reached the owning scope — it holds `name` as a local
            if (frame is not Expr.ArrowFunction { IsAsync: true } intermediateArrow)
                break; // sync arrow / function boundary — different relay mechanism applies
            if (_captures.TryGetValue(intermediateArrow, out var caps) && caps.Add(name))
                _allCapturedVariables.Add(name);
            if (!_captureSources.TryGetValue(intermediateArrow, out var sources))
                _captureSources[intermediateArrow] = sources = [];
            sources[name] = definingFunc;
        }
    }

    /// <summary>
    /// Records the current closure's capture of <paramref name="name"/> from its owner
    /// (<paramref name="definingFunc"/>, null = top level) when the value must pass
    /// through one or more INTERMEDIATE enclosing closures. When every intermediate is a
    /// plain (non-async, non-generator) arrow that does not itself reference the name, the
    /// capture becomes a value-forwarding candidate (<see cref="_pendingSyncChainForwards"/>):
    /// a post-pass snapshots the name into each intermediate arrow's own display class so a
    /// per-iteration binding kept off every shared display class still reaches the innermost
    /// closure by value (#1231). Non-forwardable shapes (a nested function-expression or
    /// async-arrow boundary in the chain) fall back to the shared-DC relay — for a function
    /// owner the name is recorded in <see cref="_functionRelayCaptures"/> so
    /// <see cref="GetPerIterationLoopBindings"/> keeps it on the function display class.
    /// Direct (non-chained) captures record nothing here.
    /// </summary>
    private void RecordChainCapture(string name, object? definingFunc)
    {
        List<object>? intermediates = null;
        bool forwardable = true;
        bool passedCurrent = false;
        foreach (var frame in _functionStack)
        {
            if (!passedCurrent)
            {
                if (ReferenceEquals(frame, _currentFunction)) passedCurrent = true;
                continue;
            }
            if (definingFunc != null && ReferenceEquals(frame, definingFunc))
                break; // reached the owning scope
            // This frame sits between the capturing closure and the owner.
            if (frame is Expr.ArrowFunction { IsAsync: false, IsGenerator: false } syncArrow)
            {
                (intermediates ??= []).Add(syncArrow);
            }
            else
            {
                // A function-expression or async-arrow boundary: sync-chain value
                // forwarding cannot traverse it.
                forwardable = false;
                break;
            }
        }

        if (intermediates == null)
            return; // direct capture — no intermediate closure to forward through

        if (forwardable)
        {
            _pendingSyncChainForwards.Add((name, definingFunc, intermediates));
        }
        else if (definingFunc != null)
        {
            if (!_functionRelayCaptures.TryGetValue(definingFunc, out var relayed))
                _functionRelayCaptures[definingFunc] = relayed = [];
            relayed.Add(name);
        }
    }

    /// <summary>
    /// Post-pass over the recorded sync-arrow chain forward candidates
    /// (<see cref="_pendingSyncChainForwards"/>). A candidate is applied only when its
    /// name is a per-iteration snapshot-path binding — a for-initializer / loop-body
    /// <c>let</c>/<c>const</c> or <c>for-of</c>/<c>for-in</c> variable kept off every
    /// shared display class. For those, the name is value-forwarded onto each intermediate
    /// sync arrow's capture set so the per-iteration value reaches the innermost closure by
    /// value instead of populating null (#1231). Non-per-iteration captures are left
    /// untouched: they already relay correctly through the entry-point / function display
    /// class. Runs after the full traversal, when the per-iteration classification (which
    /// depends on program-wide reassignment and relay information) is final.
    /// </summary>
    private void ApplySyncArrowChainForwarding()
    {
        foreach (var (name, definingFunc, intermediates) in _pendingSyncChainForwards)
        {
            bool perIteration = definingFunc != null
                ? GetPerIterationLoopBindings(definingFunc).Contains(name)
                : _topLevelPerIterationBindings.Contains(name);
            if (!perIteration)
                continue;

            foreach (var arrow in intermediates)
            {
                if (_captures.TryGetValue(arrow, out var caps) && caps.Add(name))
                    _allCapturedVariables.Add(name);
            }
        }
        _pendingSyncChainForwards.Clear();
    }

    /// <summary>
    /// Finds the callable owning the nearest active lexical declaration.
    /// Returns null if the variable is top-level or undeclared.
    /// Note: O(depth) where depth is nesting level, typically small (5-10).
    /// </summary>
    private object? FindDefiningFunction(string name)
    {
        // Cumulative function locals also contain declarations from exited
        // blocks. Only an active lexical scope can own this reference.
        foreach (var scope in _scopeStack)
            if (scope.Contains(name))
                return _scopeOwners[scope];
        return null;
    }

    #endregion

    #region Statement visitors

    protected override void VisitNamespace(Stmt.Namespace stmt)
    {
        EnterScope();
        var namespaceScope = _scopeStack.Peek();
        _namespaceScopes.Add(namespaceScope);
        try
        {
            HoistFunctionDeclarations(stmt.Members, hoistOwnedVars: true);
            base.VisitNamespace(stmt);
        }
        finally
        {
            _namespaceScopes.Remove(namespaceScope);
            ExitScope();
        }
    }

    protected override void VisitVar(Stmt.Var stmt)
    {
        if (stmt.IsDeclare) return;
        if (!_visitingEvalProgram || !stmt.IsVar)
            DeclareVariable(stmt.Name.Lexeme, isPerIterationBinding: !stmt.IsVar);
        base.VisitVar(stmt);
    }

    protected override void VisitConst(Stmt.Const stmt)
    {
        DeclareVariable(stmt.Name.Lexeme, isPerIterationBinding: true);
        base.VisitConst(stmt);
    }

    protected override void VisitEnum(Stmt.Enum stmt)
    {
        if (_currentFunction is not null && !stmt.IsAmbient && !stmt.IsConst)
            DeclareVariable(stmt.Name.Lexeme, isPerIterationBinding: true);
        base.VisitEnum(stmt);
    }

    protected override void VisitUsing(Stmt.Using stmt)
    {
        foreach (var binding in stmt.Bindings)
            if (binding.Name is { } token)
                DeclareVariable(token.Lexeme, isPerIterationBinding: true);
        base.VisitUsing(stmt);
    }

    protected override void VisitFunction(Stmt.Function stmt)
    {
        DeclareVariable(stmt.Name.Lexeme);
        // Skip overload signatures (no body)
        if (stmt.Body != null)
            AnalyzeFunctionBody(stmt, stmt.Parameters, stmt.Body);
    }

    protected override void VisitClass(Stmt.Class stmt)
    {
        bool previous = _strictContext;
        _strictContext = true;
        try { AnalyzeClass(stmt); }
        finally { _strictContext = previous; }
    }

    private void AnalyzeClass(Stmt.Class stmt)
    {
        DeclareVariable(stmt.Name.Lexeme, isPerIterationBinding: true);
        if (_runtimeClassDeclarations?.TryGetValue(stmt, out var runtimeExpression) == true)
        {
            VisitClassExpr(runtimeExpression);
            return;
        }
        foreach (var expression in ClassDefinitionExpressions.Enumerate(stmt))
            Visit(expression);
        // Initializers are invocation scopes too. Their nested true arrows
        // must capture the class receiver rather than become static arrows.
        AnalyzeFunctionBody(stmt, [], stmt.Fields.Where(field => field.Initializer != null)
            .Select(field => (Stmt)new Stmt.Expression(field.Initializer!))
            .Concat((stmt.AutoAccessors ?? []).Where(accessor => accessor.Initializer != null)
                .Select(accessor => (Stmt)new Stmt.Expression(accessor.Initializer!)))
            .ToList());
        // Nominal static blocks are independent invocation scopes. Their arrows
        // need both local capture discovery and the lexical class receiver.
        foreach (var block in (stmt.StaticInitializers ?? []).OfType<Stmt.StaticBlock>())
            AnalyzeFunctionBody(block, [], block.Body);
        foreach (var method in stmt.Methods)
        {
            // Skip overload signatures (no body)
            if (method.Body != null)
                AnalyzeFunctionBody(method, method.Parameters, method.Body);
        }
        if (stmt.Accessors != null)
        {
            foreach (var accessor in stmt.Accessors)
            {
                var parameters = accessor.SetterParam != null
                    ? new List<Stmt.Parameter> { accessor.SetterParam }
                    : [];
                AnalyzeFunctionBody(accessor, parameters, accessor.Body);
            }
        }
    }

    protected override void VisitClassExpr(Expr.ClassExpr expr)
    {
        bool previous = _strictContext;
        _strictContext = true;
        try { AnalyzeClass(expr); }
        finally { _strictContext = previous; }
    }

    private void AnalyzeClass(Expr.ClassExpr expr)
    {
        foreach (var expression in ClassDefinitionExpressions.Enumerate(expr))
            Visit(expression);
        // Class expressions don't declare the class name in the outer scope
        // (unlike class declarations), but we still need to analyze all bodies

        _classCaptureOwners.Push((expr, _functionStack.ToHashSet()));
        // Analyze field initializers for captured variables
        AnalyzeFunctionBody(expr, [], expr.Fields.Where(field => field.Initializer != null)
            .Select(field => (Stmt)new Stmt.Expression(field.Initializer!))
            .ToList());
        foreach (var block in (expr.StaticInitializers ?? []).OfType<Stmt.StaticBlock>())
            AnalyzeFunctionBody(block, [], block.Body);

        // Analyze methods
        foreach (var method in expr.Methods)
        {
            // Skip overload signatures (no body)
            if (method.Body != null)
                AnalyzeFunctionBody(method, method.Parameters, method.Body);
        }

        // Analyze accessors
        if (expr.Accessors != null)
        {
            foreach (var accessor in expr.Accessors)
            {
                var parameters = accessor.SetterParam != null
                    ? [accessor.SetterParam]
                    : new List<Stmt.Parameter>();
                AnalyzeFunctionBody(accessor, parameters, accessor.Body);
            }
        }
        _classCaptureOwners.Pop();
    }

    protected override void VisitBlock(Stmt.Block stmt)
    {
        EnterScope();
        HoistFunctionDeclarations(stmt.Statements);
        base.VisitBlock(stmt);
        ExitScope();
    }

    protected override void VisitSwitch(Stmt.Switch stmt)
    {
        Visit(stmt.Subject);
        EnterScope();
        try
        {
            // Every clause shares one lexical scope, including case tests that
            // precede the declaration whose binding their closures capture.
            HoistFunctionDeclarations(stmt.Clauses.SelectMany(clause => clause.Body));
            foreach (var clause in stmt.Clauses)
            {
                if (clause.Value is { } test) Visit(test);
                foreach (var statement in clause.Body) Visit(statement);
            }
        }
        finally { ExitScope(); }
    }

    // Sequence intentionally uses base implementation (no new scope)

    protected override void VisitForOf(Stmt.ForOf stmt)
    {
        // Visit iterable BEFORE creating loop scope - matches interpreter/resolver behavior
        Visit(stmt.Iterable);
        EnterScope();
        // Only lexical heads create per-iteration bindings; var reuses its hoisted owner.
        // depth is bumped before the variable's declare so it lands in the loop-body set.
        _loopBodyDepth++;
        if (stmt.IsDeclaration && !stmt.IsVar)
            DeclareVariable(stmt.Variable.Lexeme, isPerIterationBinding: true);
        else
        {
            ReferenceVariable(stmt.Variable.Lexeme);
            _assignedNames.Add(stmt.Variable.Lexeme);
        }
        Visit(stmt.Body);
        _loopBodyDepth--;
        ExitScope();
    }

    protected override void VisitForIn(Stmt.ForIn stmt)
    {
        // Visit object BEFORE creating loop scope - matches interpreter/resolver behavior
        Visit(stmt.Object);
        EnterScope();
        _loopBodyDepth++;
        if (stmt.IsDeclaration && !stmt.IsVar)
            DeclareVariable(stmt.Variable.Lexeme, isPerIterationBinding: true);
        else
        {
            ReferenceVariable(stmt.Variable.Lexeme);
            _assignedNames.Add(stmt.Variable.Lexeme);
        }
        Visit(stmt.Body);
        _loopBodyDepth--;
        ExitScope();
    }

    protected override void VisitWhile(Stmt.While stmt)
    {
        Visit(stmt.Condition);
        _loopBodyDepth++;
        Visit(stmt.Body);
        _loopBodyDepth--;
    }

    protected override void VisitDoWhile(Stmt.DoWhile stmt)
    {
        _loopBodyDepth++;
        Visit(stmt.Body);
        _loopBodyDepth--;
        Visit(stmt.Condition);
    }

    protected override void VisitFor(Stmt.For stmt)
    {
        // For loops create a scope for the loop variable (e.g., let i in "for (let i = 0; ...)")
        EnterScope();
        if (stmt.Initializer != null)
        {
            // Record `for (let/const …)` loop bindings for the enclosing function so the
            // per-iteration exclusion can keep them out of the shared function display
            // class (#649). Parked in _pendingLoopBindings across the initializer visit
            // so DeclareVariable classifies them as loop bindings, not ordinary locals.
            var loopNames = CollectLoopBindingNames(stmt.Initializer);
            if (loopNames != null && _currentFunction != null)
            {
                if (!_functionLoopBindings.TryGetValue(_currentFunction, out var bindings))
                    _functionLoopBindings[_currentFunction] = bindings = [];
                foreach (var n in loopNames) { bindings.Add(n); _pendingLoopBindings.Add(n); }
                Visit(stmt.Initializer);
                foreach (var n in loopNames) _pendingLoopBindings.Remove(n);
            }
            else
            {
                if (loopNames != null && _currentFunction == null)
                {
                    // Module-scope `for (let/const …)` initializer bindings are per-iteration
                    // snapshot-path names (never lifted to the entry-point DC), so a chained
                    // capture must value-forward them (#1231 / #649 exclusion).
                    foreach (var n in loopNames) _topLevelPerIterationBindings.Add(n);
                }
                Visit(stmt.Initializer);
            }
        }
        if (stmt.Condition != null)
            Visit(stmt.Condition);
        if (stmt.Increment != null)
            Visit(stmt.Increment);
        _loopBodyDepth++;
        Visit(stmt.Body);
        _loopBodyDepth--;
        ExitScope();
    }

    /// <summary>
    /// Returns the names a for-initializer binds per iteration (ECMA-262 13.7.4):
    /// <c>let</c>/<c>const</c> declarations. Returns <c>null</c> for <c>var</c> or
    /// expression initializers, which share one binding across the whole loop.
    /// Mirrors <c>Interpreter.CollectPerIterationBindings</c>.
    /// </summary>
    private static List<string>? CollectLoopBindingNames(Stmt? initializer)
    {
        switch (initializer)
        {
            case Stmt.Var v when !v.IsVar:
                return [v.Name.Lexeme];
            case Stmt.Const c:
                return [c.Name.Lexeme];
            case Stmt.Sequence seq:
                List<string>? names = null;
                foreach (var s in seq.Statements)
                {
                    var sub = CollectLoopBindingNames(s);
                    if (sub != null) (names ??= []).AddRange(sub);
                }
                return names;
            default:
                return null;
        }
    }

    protected override void VisitTryCatch(Stmt.TryCatch stmt)
    {
        VisitHandlerScope(stmt.TryBlock);
        if (stmt.CatchBlock is { } catchBlock)
            VisitHandlerScope(catchBlock, stmt.CatchParam);
        if (stmt.FinallyBlock is { } finallyBlock)
            VisitHandlerScope(finallyBlock);
    }

    private void VisitHandlerScope(List<Stmt> statements, Token? parameter = null)
    {
        EnterScope();
        try
        {
            if (parameter is not null) DeclareVariable(parameter.Lexeme);
            HoistFunctionDeclarations(statements);
            foreach (var statement in statements) Visit(statement);
        }
        finally { ExitScope(); }
    }

    #endregion

    #region Expression visitors

    protected override void VisitVariable(Expr.Variable expr)
    {
        if (TryGetClassSelfOwner(expr, out _)) return;
        if (IsModuleClrImportReference(expr)) return;
        ReferenceVariable(expr.Name.Lexeme, expr);
    }

    private bool IsModuleClrImportReference(Expr.Variable expression)
    {
        string name = expression.Name.Lexeme;
        if (_moduleClrImports?.Contains(name) != true ||
            _checkedTypes?.Get(expression) is not TypeInfo.Class imported ||
            !DotNetTypeSynthesizer.TryGetClrClassType(imported, out _))
        {
            return false;
        }

        // Module ASTs share a program scope during this walk. A declaration from
        // another module must not turn a CLR import into a capture of that value.
        // Every real inner binding still shadows the import and needs its storage.
        int innerScopes = _scopeStack.Count - 1;
        foreach (var scope in _scopeStack)
        {
            if (innerScopes-- == 0) break;
            if (scope.Contains(name)) return false;
        }
        return true;
    }

    protected override void VisitAssign(Expr.Assign expr)
    {
        ReferenceVariable(expr.Name.Lexeme);
        _assignedNames.Add(expr.Name.Lexeme);
        base.VisitAssign(expr);
    }

    protected override void VisitCompoundAssign(Expr.CompoundAssign expr)
    {
        ReferenceVariable(expr.Name.Lexeme);
        _assignedNames.Add(expr.Name.Lexeme);
        base.VisitCompoundAssign(expr);
    }

    protected override void VisitLogicalAssign(Expr.LogicalAssign expr)
    {
        ReferenceVariable(expr.Name.Lexeme);
        _assignedNames.Add(expr.Name.Lexeme);
        base.VisitLogicalAssign(expr);
    }

    protected override void VisitPrefixIncrement(Expr.PrefixIncrement expr)
    {
        if (expr.Operand is Expr.Variable v)
            _assignedNames.Add(v.Name.Lexeme);
        base.VisitPrefixIncrement(expr);
    }

    protected override void VisitPostfixIncrement(Expr.PostfixIncrement expr)
    {
        if (expr.Operand is Expr.Variable v)
            _assignedNames.Add(v.Name.Lexeme);
        base.VisitPostfixIncrement(expr);
    }

    protected override void VisitArrowFunction(Expr.ArrowFunction expr)
    {
        AnalyzeArrowFunctionBody(expr);
    }

    protected override void VisitNew(Expr.New expr)
    {
        // Base AstVisitorBase.VisitNew visits only Arguments, not Callee —
        // asymmetric with VisitCall which visits both. That gap meant
        // `new X()` where X is an outer variable (e.g. a peer hoisted
        // function) never registered X as a reference, so the enclosing
        // function's display class didn't receive X as a captured field,
        // and the compiled body fell back to a runtime global-variable
        // lookup (which throws ReferenceError or silently returns null).
        // See issue #59.
        Visit(expr.Callee);
        foreach (var arg in expr.Arguments)
            Visit(arg);
    }

    protected override void VisitThis(Expr.This expr)
    {
        CaptureLexicalThis();
    }

    protected override void VisitNewTarget(Expr.NewTarget expr)
        => CaptureLexicalNewTarget();

    private void CaptureLexicalNewTarget()
    {
        foreach (var frame in _functionStack)
        {
            if (frame is not Expr.ArrowFunction { HasOwnThis: false } arrow) break;
            _captures[arrow].Add(CompilationContext.NewTargetCaptureName);
            _allCapturedVariables.Add(CompilationContext.NewTargetCaptureName);
        }
    }

    protected override void VisitSuper(Expr.Super expr)
    {
        CaptureLexicalThis();
        if (expr.Method is null || expr.Method.Lexeme == "constructor")
        {
            CaptureLexicalNewTarget();
            var arrows = _functionStack.TakeWhile(frame => frame is Expr.ArrowFunction { HasOwnThis: false }).ToList();
            if (arrows.Count != 0 && _functionStack.Skip(arrows.Count).FirstOrDefault() is Stmt.Function constructor
                && constructor.Name.Lexeme == "constructor")
                foreach (var parameter in constructor.Parameters.Where(parameter => parameter.IsParameterProperty))
                    foreach (var arrow in arrows)
                        _bodyCells.RequireParameterCapture(arrow!,
                            CompilationContext.ConstructorParameterCaptureName(parameter.Name.Lexeme), parameter.Name);
        }
    }

    private void CaptureLexicalThis()
    {
        // Arrow functions capture 'this' from their lexical scope. Also propagate the
        // capture up the arrow chain — every enclosing arrow (up to the first non-arrow
        // or `function(){}`-expression boundary) needs `this` in its display class so
        // the inner arrow can read it via the outer DC field during construction. Without
        // this, the arrow-construction emitter fell through to bare `Ldarg_0` in arrow-body
        // context (which is the outer DC, not the class's `this`), causing NREs or
        // InvalidCastExceptions when the captured `this` was then used.
        if (_currentFunction == null) return;

        foreach (var frame in _functionStack)
        {
            if (frame is not Expr.ArrowFunction arrow)
                break; // hit a non-arrow scope — `this` is bound there, stop propagating
            if (arrow.HasOwnThis)
                break; // function-expression arrow with explicit __this — stop propagating

            _captures[arrow].Add("this");
            _allCapturedVariables.Add("this"); // O(1) inverse index
        }
    }

    #endregion

    #region Function/Arrow body analysis

    private void AnalyzeFunctionBody(object funcNode, List<Stmt.Parameter> parameters, List<Stmt> body)
    {
        bool previousStrict = _strictContext;
        _strictContext |= DirectivePrologue.HasUseStrict(body);
        bool previousEvalProgram = _visitingEvalProgram;
        _visitingEvalProgram = false;
        // Save current context
        var previousFunction = _currentFunction;
        var previousOuter = new HashSet<string>(_outerVariables);
        // A nested callable's own declarations are not per-iteration relative to an
        // enclosing loop of its parent — reset the loop-body depth for its analysis.
        var previousLoopBodyDepth = _loopBodyDepth;
        _loopBodyDepth = 0;

        // Build set of outer variables for this function
        _outerVariables.Clear();
        foreach (var scope in _scopeStack)
            foreach (var name in scope)
                _outerVariables.Add(name);

        // Set up new function context
        _currentFunction = funcNode;
        _captures[funcNode] = [];
        _localVars[funcNode] = [];

        // Push this function onto the function stack for capture tracking
        _functionStack.Push(funcNode);

        // Enter function scope and declare parameters
        EnterScope();
        foreach (var evalVar in CollectDirectEvalVarDeclarations(parameters))
            DeclareVariable(evalVar);
        // Defaults may create arrows that capture this call's arguments object.
        if (ArgumentsRefScanner.Contains(parameters, body, treatEvalReferenceAsUse: true))
            DeclareVariable("arguments");
        var parameterInitializers = Runtime.ParameterBinder.ParameterInitializers(body);
        foreach (var initializer in parameterInitializers?.Values.AsEnumerable() ?? [])
            foreach (var name in LexicalDeclarationBindings.Collect(initializer.Statements))
                DeclareVariable(name.Lexeme);
        foreach (var param in parameters) DeclareVariable(param.Name.Lexeme);
        foreach (var param in parameters)
        {
            if (param.DefaultValue != null)
                Visit(param.DefaultValue);
            if (parameterInitializers?.TryGetValue(param.Name.Lexeme, out var initializer) == true)
                Visit(initializer);
        }

        // Hoist sibling function declarations so forward references in one sibling's
        // body resolve to another sibling declared later in source order.
        HoistFunctionDeclarations(body, hoistOwnedVars: true);
        DeclareEvalBindings(body);

        // Analyze body
        foreach (var stmt in Runtime.ParameterBinder.BodyStatements(body))
            Visit(stmt);

        ExitScope();

        // Pop from function stack
        _functionStack.Pop();

        // Restore context
        _currentFunction = previousFunction;
        _strictContext = previousStrict;
        _visitingEvalProgram = previousEvalProgram;
        _loopBodyDepth = previousLoopBodyDepth;
        _outerVariables.Clear();
        foreach (var name in previousOuter)
            _outerVariables.Add(name);
    }

    private void AnalyzeArrowFunctionBody(Expr.ArrowFunction af)
    {
        bool previousStrict = _strictContext;
        _strictContext |= DirectivePrologue.HasUseStrict(af.BlockBody);
        bool previousEvalProgram = _visitingEvalProgram;
        _visitingEvalProgram = false;
        // Save current context
        var previousFunction = _currentFunction;
        var previousOuter = new HashSet<string>(_outerVariables);
        var previousFunctionName = _currentFunctionName;
        // See AnalyzeFunctionBody: per-iteration classification is per-callable.
        var previousLoopBodyDepth = _loopBodyDepth;
        _loopBodyDepth = 0;

        // Build set of outer variables for this function
        _outerVariables.Clear();
        foreach (var scope in _scopeStack)
            foreach (var name in scope)
                _outerVariables.Add(name);

        // Set up new function context
        _currentFunction = af;
        _currentFunctionName = af.Name?.Lexeme;
        _captures[af] = [];
        _localVars[af] = [];

        // Push this arrow function onto the function stack for capture tracking
        _functionStack.Push(af);

        // Enter function scope
        EnterScope();

        // For named function expressions, declare the name as a local variable
        // so that it doesn't get captured from outer scopes.
        // Self-references will be detected by ReferenceVariable checking _currentFunctionName.
        if (af.Name != null)
        {
            DeclareVariable(af.Name.Lexeme);
        }


        // Sloppy direct eval in a parameter initializer introduces var
        // bindings in the callable's parameter environment. Predeclare every
        // statically-known literal eval var before visiting defaults so a
        // closure created by an earlier default resolves to the same live
        // binding initialized by a later eval call.
        foreach (var evalVar in CollectDirectEvalVarDeclarations(af.Parameters))
            DeclareVariable(evalVar);

        if (af.HasOwnThis && ArgumentsRefScanner.Contains(af.Parameters, af.BlockBody,
                af.ExpressionBody, treatEvalReferenceAsUse: true))
            DeclareVariable("arguments");

        var parameterInitializers = Runtime.ParameterBinder.ParameterInitializers(af.BlockBody);
        foreach (var initializer in parameterInitializers?.Values.AsEnumerable() ?? [])
            foreach (var name in LexicalDeclarationBindings.Collect(initializer.Statements))
                DeclareVariable(name.Lexeme);

        // Every parameter binding exists while defaults run, including in
        // deferred closures created before a later parameter initializes.
        foreach (var param in af.Parameters) DeclareVariable(param.Name.Lexeme);
        foreach (var param in af.Parameters)
        {
            if (param.DefaultValue != null)
                Visit(param.DefaultValue);
            if (parameterInitializers?.TryGetValue(param.Name.Lexeme, out var initializer) == true)
                Visit(initializer);
        }

        // Analyze body
        if (af.ExpressionBody != null)
            Visit(af.ExpressionBody);
        else if (af.BlockBody != null)
        {
            HoistFunctionDeclarations(af.BlockBody, hoistOwnedVars: true);
            DeclareEvalBindings(af.BlockBody);
            foreach (var stmt in Runtime.ParameterBinder.BodyStatements(af.BlockBody))
                Visit(stmt);
        }

        ExitScope();

        // Pop from function stack
        _functionStack.Pop();

        // Restore context
        _currentFunction = previousFunction;
        _strictContext = previousStrict;
        _visitingEvalProgram = previousEvalProgram;
        _currentFunctionName = previousFunctionName;
        _loopBodyDepth = previousLoopBodyDepth;
        _outerVariables.Clear();
        foreach (var name in previousOuter)
            _outerVariables.Add(name);
    }

    private sealed class OwnedVarCollector : AstVisitorBase
    {
        public HashSet<string> Names { get; } = [];
        protected override void VisitVar(Stmt.Var stmt) { if (stmt.IsVar && !stmt.IsDeclare) Names.Add(stmt.Name.Lexeme); }
        protected override void VisitForOf(Stmt.ForOf stmt) { if (stmt.IsDeclaration && stmt.IsVar) Names.Add(stmt.Variable.Lexeme); Visit(stmt.Body); }
        protected override void VisitForIn(Stmt.ForIn stmt) { if (stmt.IsDeclaration && stmt.IsVar) Names.Add(stmt.Variable.Lexeme); Visit(stmt.Body); }
        protected override void VisitArrowFunction(Expr.ArrowFunction expr) { }
        protected override void VisitFunction(Stmt.Function stmt) { }
        protected override void VisitClass(Stmt.Class stmt) { }
        protected override void VisitClassExpr(Expr.ClassExpr expr) { }
        protected override void VisitNamespace(Stmt.Namespace stmt) { }
        protected override void VisitDeclareModule(Stmt.DeclareModule stmt) { }
    }

    private static HashSet<string> CollectDirectEvalVarDeclarations(List<Stmt.Parameter> parameters)
    {
        var scanner = new DirectEvalVarScanner();
        foreach (var parameter in parameters)
            if (parameter.DefaultValue != null)
                scanner.Visit(parameter.DefaultValue);
        return scanner.Names;
    }

    /// <summary>
    /// Finds var declarations introduced by literal direct eval calls in the
    /// current parameter list. Nested callable bodies are separate execution
    /// contexts and are deliberately not traversed.
    /// </summary>
    private sealed class DirectEvalVarScanner : AstVisitorBase
    {
        public HashSet<string> Names { get; } = [];

        protected override void VisitArrowFunction(Expr.ArrowFunction expr)
        {
            // A function expression used as a default is not part of the
            // surrounding parameter initializer's direct-eval environment.
        }

        protected override void VisitCall(Expr.Call expr)
        {
            if (expr.Callee is Expr.Variable { Name.Lexeme: "eval" }
                && expr.Arguments.Count > 0
                && expr.Arguments[0] is Expr.Literal { Value: string source })
            {
                try
                {
                    var statements = new Parser(new Lexer(source).ScanTokens()).ParseOrThrow();
                    var declarations = new EvalVarDeclarationScanner(Names);
                    foreach (var statement in statements)
                        declarations.Visit(statement);
                }
                catch
                {
                    // Runtime eval remains responsible for malformed source.
                }
            }

            base.VisitCall(expr);
        }
    }

    private sealed class EvalVarDeclarationScanner(HashSet<string> names) : AstVisitorBase
    {
        protected override void VisitVar(Stmt.Var stmt)
        {
            if (stmt.IsVar)
                names.Add(stmt.Name.Lexeme);
            base.VisitVar(stmt);
        }

        protected override void VisitFunction(Stmt.Function stmt)
        {
            // A nested function's body is not executed by the surrounding eval.
        }

        protected override void VisitArrowFunction(Expr.ArrowFunction expr)
        {
            // Likewise, do not attribute declarations in nested expressions.
        }
    }

    #endregion

}
