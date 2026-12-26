using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Diagnostics.Exceptions;
using SharpTS.Parsing;
using TypeSystem = SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Async/await state machine compilation methods for the IL compiler.
/// </summary>
public partial class ILCompiler
{
    private static AsyncStateAnalyzer.AsyncFunctionAnalysis AddAsyncReturnCompletionState(
        AsyncStateAnalyzer.AsyncFunctionAnalysis analysis) => analysis with
        {
            AwaitPointCount = analysis.AwaitPointCount + 1,
            AwaitPoints = [.. analysis.AwaitPoints, new(analysis.AwaitPointCount, null, [])]
        };

    private void DefineAsyncFunction(Stmt.Function funcStmt)
    {
        // Analyze the async function for await points and hoisted variables
        var analysis = _async.Analyzer.Analyze(funcStmt, preserveDebugBindings: EmitDebugSymbols,
            closureAnalyzer: _closures.Analyzer, staticEnums: _enums.StaticDeclarations);

        // Module-qualify the stub/registry keys (#418) so two modules that each declare a
        // same-named async function don't clobber each other. Single-file compilation returns
        // the simple name unchanged. The readable state-machine type name stays the simple name
        // (the builder's counter already disambiguates `<name>d__N`).
        var ctx = GetDefinitionContext();
        string qualifiedFunctionName = ctx.GetQualifiedFunctionName(funcStmt.Name.Lexeme);

        // A fulfilled Promise still suspends an explicit await into a job.
        // A literal null return needs no state machine, even for an escaping
        // result. The public stub still allocates a fresh completed task.
        if (!EmitDebugSymbols && !_hosted && !_nativeAotProjectOutput &&
            PureAsyncLiteral(funcStmt) is { Value: null })
        {
            var stub = DefinePrimitiveAsyncStub(funcStmt, qualifiedFunctionName);
            _async.Functions[qualifiedFunctionName] = funcStmt;
            _async.Analyses[qualifiedFunctionName] = analysis;
            var il = stub.GetILGenerator();
            EmitFreshNullTask(il);
            il.Emit(OpCodes.Ret);
            return;
        }

        if (CanEmitSuspensionFreePrimitiveAsyncFunction(
                funcStmt, qualifiedFunctionName, analysis))
        {
            DefineSuspensionFreePrimitiveAsyncFunction(
                funcStmt, qualifiedFunctionName);
            return;
        }

        var bodyAnalysis = analysis;
        analysis = AddAsyncReturnCompletionState(analysis);

        // A native counter establishes a single explicit await, with no debug
        // bindings, parameter initializers or async arrows needing the local
        // before MoveNext. Defer its source field until the full module and
        // closure context can prove the initializer unobservable.
        var nativeLocals = GetAsyncCounterFieldTypes(funcStmt, bodyAnalysis);
        string? deferredSource = nativeLocals != null && _async.StablePromiseIntrinsics &&
            bodyAnalysis.AwaitPoints[0].AwaitExpr?.Expression is Expr.Variable read &&
            read.Name.Lexeme is not ("Promise" or "arguments") &&
            analysis.HoistedLocals.Contains(read.Name.Lexeme) &&
            _typeMap?.GetConstInitializer(read.Name) is Expr.Call { Arguments: [Expr.Literal { Value: double }] }
            ? read.Name.Lexeme : null;

        var smBuilder = new AsyncStateMachineBuilder(_moduleBuilder, _types, _async.StateMachineCounter++)
        {
            NativeLocalTypes = nativeLocals,
            DeferredAwaitSource = deferredSource
        };
        ConfigureDebugStateMachineOwner(smBuilder, _programType, qualifiedFunctionName);
        ConfigureDebugHoistedBindings(smBuilder, funcStmt.Parameters, funcStmt.Body, analysis.BlockScopeRenames);
        var hasAsyncArrows = analysis.AsyncArrows.Count > 0;
        smBuilder.DefineStateMachine(
            funcStmt.Name.Lexeme,
            analysis,
            _types.Object,
            isInstanceMethod: false,
            hasDynamicThis: analysis.UsesThis,
            hasAsyncArrows: hasAsyncArrows);
        DefineAsyncMappedParameterFields(smBuilder, funcStmt.Parameters, funcStmt.Body);

        // Define stub method (returns Task<object>).
        // A trailing rest parameter is typed List<object> so the indirect
        // ($TSFunction.Invoke) call path packs trailing args into it (#426).
        var paramTypes = BuildStateMachineStubParamTypes(funcStmt);
        var stubMethod = _programType.DefineMethod(
            qualifiedFunctionName,
            MethodAttributes.Public | MethodAttributes.Static,
            _types.TaskOfObject,
            paramTypes
        );
        RegisterStateMachine(
            stubMethod,
            smBuilder.StateMachineType,
            smBuilder.MoveNextMethod,
            EmittedStateMachineKind.Async,
            smBuilder.SetStateMachineMethod);

        // Store for later body emission
        _functions.Builders[qualifiedFunctionName] = stubMethod;
        RegisterArgumentsCapturingFunction(stubMethod, qualifiedFunctionName, funcStmt);
        _async.StateMachines[qualifiedFunctionName] = smBuilder;
        _async.Functions[qualifiedFunctionName] = funcStmt;
        _async.Analyses[qualifiedFunctionName] = analysis;

        // #925: an async function used as a value (imported cross-module, stored, passed as a
        // callback → $TSFunction.Invoke) must pad omitted trailing optional args with the `undefined`
        // sentinel, not CLR null — matching plain functions, arrows, async arrows, and class methods.
        MarkPadsUndefined(stubMethod);
        MarkFunctionLength(stubMethod, funcStmt.Parameters);
        MarkFunctionName(stubMethod, funcStmt.RuntimeName ?? funcStmt.Name.Lexeme);
        MarkNonConstructible(stubMethod);

        // Direct async calls need the same rest-slot metadata as iterator stubs
        // when deriving CLR slots from the raw arguments object.
        var restParameter = funcStmt.Parameters.FirstOrDefault(parameter => parameter.IsRest);
        if (restParameter != null)
            _functions.RestParams[qualifiedFunctionName] = (funcStmt.Parameters.IndexOf(restParameter),
                funcStmt.Parameters.Count(parameter => !parameter.IsRest));

        // Create function-level display class for captured locals (same as sync functions).
        // This enables closure mutation sharing between the async state machine and sync inner arrows.
        RegisterAsyncFunctionDisplayClass(funcStmt, qualifiedFunctionName, bodyAnalysis);

        // If a function DC was created, add a field on the state machine to hold it
        if (_closures.FunctionDisplayClasses.TryGetValue(qualifiedFunctionName, out var funcDC))
        {
            smBuilder.DefineFunctionDisplayClassField(funcDC);
        }

        // Build state machines for any async arrows found in this function
        DefineAsyncArrowStateMachines(analysis.AsyncArrows, smBuilder);
    }

    /// <summary>
    /// A primitive async function with no suspension points does not need an
    /// <see cref="System.Runtime.CompilerServices.AsyncTaskMethodBuilder{TResult}"/> state
    /// machine. Keep the proof deliberately narrow: a free function with a final primitive
    /// return, simple required parameters, no closure/dynamic-receiver machinery, and no awaits. Its public
    /// Task&lt;object?&gt; ABI remains identical to the ordinary async stub.
    /// </summary>
    private bool CanEmitSuspensionFreePrimitiveAsyncFunction(
        Stmt.Function function,
        string qualifiedFunctionName,
        AsyncStateAnalyzer.AsyncFunctionAnalysis analysis)
    {
        if (analysis.AwaitPointCount != 0
            || ReturnSlotAnalysis.BlockReturnsMayBeUndefined(function.Body, _typeMap)
            || analysis.AsyncArrows.Count != 0
            || analysis.HasTryCatch
            || analysis.UsesThis
            || function.TypeParams is { Count: > 0 }
            || function.Decorators is { Count: > 0 }
            || function.Parameters.Any(parameter =>
                parameter.DefaultValue != null
                || parameter.IsRest
                || parameter.IsOptional
                || parameter.Decorators is { Count: > 0 })
            || function.Body is not { Count: > 0 }
            || function.Body[^1] is not Stmt.Return { Value: not null } statement
            || ReferencesArgumentsIdentifier(function.Body)
            || _closures.Analyzer.GetCapturedLocals(function).Count != 0)
        {
            return false;
        }

        var functionType = _typeMap?.GetFunctionType(qualifiedFunctionName)
            ?? _typeMap?.GetFunctionType(function.Name.Lexeme);
        if (functionType?.ReturnType is not TypeSystem.TypeInfo.Promise promised
            || !IsStableNonThenablePrimitive(promised.ValueType)
            // String slots deliberately use the object ABI (#318). Their annotation cannot
            // prove primitive completion; a forwarded value may still be a thenable.
            || ParameterTypeResolver.ResolveReturnType(promised.ValueType, isAsync: false, _typeMapper) == _types.Object)
        {
            return false;
        }

        return IsStableNonThenablePrimitive(_typeMap?.Get(statement.Value));
    }

    private static bool IsStableNonThenablePrimitive(TypeSystem.TypeInfo? type) => type is
        TypeSystem.TypeInfo.Primitive
        {
            Type: TokenType.TYPE_NUMBER or TokenType.TYPE_BOOLEAN
        }
        or TypeSystem.TypeInfo.NumberLiteral
        or TypeSystem.TypeInfo.BooleanLiteral
        or TypeSystem.TypeInfo.String
        or TypeSystem.TypeInfo.StringLiteral;

    private void EmitFreshNullTask(ILGenerator il)
    {
        // Materialize the task *before* SetResult. Otherwise .NET can return
        // the same cached null task for unrelated invocations (#4294).
        var type = _types.AsyncTaskMethodBuilderOfObject;
        var builder = il.DeclareLocal(type);
        il.Emit(OpCodes.Call, _types.GetMethod(type, "Create", BindingFlags.Public | BindingFlags.Static));
        il.Emit(OpCodes.Stloc, builder);
        il.Emit(OpCodes.Ldloca, builder);
        il.Emit(OpCodes.Call, _types.GetProperty(type, "Task").GetGetMethod()!);
        il.Emit(OpCodes.Ldloca, builder);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, _types.GetMethod(type, "SetResult", _types.Object));
    }

    private MethodBuilder DefinePrimitiveAsyncStub(
        Stmt.Function function,
        string qualifiedFunctionName)
    {
        var stubMethod = _programType.DefineMethod(
            qualifiedFunctionName,
            MethodAttributes.Public | MethodAttributes.Static,
            _types.TaskOfObject,
            BuildStateMachineStubParamTypes(function));

        _functions.Builders[qualifiedFunctionName] = stubMethod;
        _closures.FunctionAstNodes[qualifiedFunctionName] = function;

        MarkPadsUndefined(stubMethod);
        MarkFunctionLength(stubMethod, function.Parameters);
        MarkFunctionName(stubMethod, function.RuntimeName ?? function.Name.Lexeme);
        MarkNonConstructible(stubMethod);
        return stubMethod;
    }

    private void DefineSuspensionFreePrimitiveAsyncFunction(
        Stmt.Function function,
        string qualifiedFunctionName)
    {
        var functionType = _typeMap?.GetFunctionType(qualifiedFunctionName)
            ?? _typeMap?.GetFunctionType(function.Name.Lexeme)
            ?? throw new CompileException(
                $"Missing type information for async function '{function.Name.Lexeme}'.");
        var promisedType = ((TypeSystem.TypeInfo.Promise)functionType.ReturnType).ValueType;
        Type coreReturnType = ParameterTypeResolver.ResolveReturnType(
            promisedType, isAsync: false, _typeMapper);
        var stubMethod = DefinePrimitiveAsyncStub(function, qualifiedFunctionName);

        // A bare parameter return can reuse the incoming box. A type assertion
        // may still supply an object, so retain normal thenable resolution.
        if (function.Parameters is [{ DestructuredProperties: null, HasBindingExpressions: false } parameter]
            && function.Body is [Stmt.Return { Value: Expr.Variable value }]
            && _typeMap?.GetValueBinding(parameter.Name) is { } binding
            && _typeMap.GetValueBinding(value.Name) == binding)
        {
            // Only this exact stub forwards a double unchanged without running any guest code.
            if (coreReturnType == _types.Double && _stableSelfCallFunctions.Contains(function)
                && _typeMap.GetValueBinding(function.Name) is { } identity)
                _async.StableNumericAsyncIdentities[identity] = stubMethod;

            var il = stubMethod.GetILGenerator();
            var resolve = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, coreReturnType);
            il.Emit(OpCodes.Brfalse, resolve);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, EmitGenerics.MakeGenericMethod(
                typeof(Task).GetMethod(nameof(Task.FromResult))!, _types.Object));
            il.Emit(OpCodes.Ret);
            il.MarkLabel(resolve);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, _runtime.RequirePromise().ResolveValueMethod);
            il.Emit(OpCodes.Ret);
            return;
        }

        Type[] coreParameterTypes = ParameterTypeResolver.ResolveParameters(
            function.Parameters, _typeMapper, functionType, _typeMap);
        var coreMethod = _programType.DefineMethod(
            $"$asyncCore${qualifiedFunctionName}",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
            coreReturnType,
            coreParameterTypes);
        MarkCompilerGenerated(coreMethod);

        _async.SuspensionFreePrimitiveFunctions[qualifiedFunctionName] = function;
        _async.SuspensionFreePrimitiveCores[qualifiedFunctionName] = coreMethod;
        if (_stableSelfCallFunctions.Contains(function))
            _async.StableSuspensionFreePrimitiveCores[qualifiedFunctionName] = coreMethod;
    }

    /// <summary>
    /// Registers the function-level display class ($functionDC) for an async free function OR async
    /// method, keyed by <paramref name="key"/>. Lifts captured locals shared with nested sync arrows
    /// and async-arrow writes. Suspending owners also lift async-arrow reads so builder copies share
    /// authoritative reference storage instead of reading a stale boxed state machine. Makes the DC
    /// rename-aware for captured shadows via <c>DefineFunctionDisplayClass</c>, preserving shared
    /// storage when the enclosing body mutates a binding read by a closure. Records the
    /// AST node so the arrow-collection (<see cref="PropagateFunctionDCRequirements"/>) can resolve a
    /// nested sync arrow's enclosing scope back to this DC. Does NOT attach the state-machine field — the
    /// caller does that once its <c>smBuilder</c> exists (free functions inline; methods in phase 7).
    /// </summary>
    private void RegisterAsyncFunctionDisplayClass(
        Stmt.Function funcStmt, string key, AsyncStateAnalyzer.AsyncFunctionAnalysis analysis)
    {
        _closures.FunctionAstNodes[key] = funcStmt;

        // Collect variables captured by async arrows. A suspending owner must share reference
        // storage with them because the async builder can resume a copy of its boxed state machine.
        var asyncCapturedVars = new HashSet<string>();
        foreach (var arrowInfo in analysis.AsyncArrows)
        {
            foreach (var capture in arrowInfo.Captures)
                asyncCapturedVars.Add(capture);
        }

        // EXCEPTION: a captured variable that an async arrow WRITES is promoted into the
        // function display class (a reference type) instead of staying on the boxed value-type state
        // machine. A boxed struct cannot be mutated in place by verifiable IL — `unbox` yields a
        // readonly managed pointer, so `stfld` through it fails verification and can drop the write in
        // complex state machines (#625). Routing the write through `outer.functionDC.field` (a class
        // reference) is verifiable. Owners without suspension can retain read-only SM captures.
        var promotedToFunctionDC = ComputeArrowWrittenCapturesToPromote(analysis.AsyncArrows);
        // Lowered declarations are instantiated before the body's lexical initializers.
        // Their read captures therefore need the owner's live environment even when the
        // point-in-time async capture visitor has not seen the declaration yet.
        promotedToFunctionDC.UnionWith(GetAsyncDeclarationLiveLocals(
            funcStmt, analysis.AsyncArrows.Select(info => info.Arrow)));
        // A retained generator expression also needs a reference to live storage,
        // including when an intermediate async arrow only reads this binding.
        // Its iterator can then share the existing function DC instead of a
        // snapshot or a copy of the outer value-type state machine.
        promotedToFunctionDC.UnionWith(GetGeneratorExpressionAncestorCaptures(funcStmt));
        if (EmitDebugSymbols || analysis.AwaitPointCount > 0)
        {
            // Read captures need authoritative reference storage across suspension, just as debug
            // evaluators do. Reuse the existing rename-aware display-class lowering.
            promotedToFunctionDC.UnionWith(asyncCapturedVars);
            asyncCapturedVars.Clear();
        }
        else
            asyncCapturedVars.ExceptWith(promotedToFunctionDC);

        // Filter out (still-)async-captured vars before creating the DC
        if (asyncCapturedVars.Count > 0)
            _closures.AsyncCapturedVarsExclusion[key] = asyncCapturedVars;

        // #838: an async body is retokenized by the block-scope renamer, so make its function DC
        // rename-aware — a write-captured nested-block shadow gets its own renamed field instead of
        // colliding with the outer same-named binding on a single name-keyed cell (matching the existing
        // generator path). Recomputed here (deterministic, same flag the AsyncStateAnalyzer used).
        var blockScopeRenames = GeneratorBlockScopeRenamer.Compute(funcStmt, arrowReadCapturesShareStorage: false, preserveDebugBindings: EmitDebugSymbols);
        DefineFunctionDisplayClass(funcStmt, key, blockScopeRenames);
    }

    // Maps an async METHOD's AST node to the function-display-class key registered for it in Phase 4
    // (RegisterAsyncMethodFunctionDisplayClasses). The phase-7 emit (SetupAsyncMethodFunctionDC) reads
    // this to attach/wire the state machine's function DC without reconstructing a key string. Keyed by
    // AST identity so phase-4 registration and phase-7 emission agree. Mirrors the generator-method map.
    private readonly Dictionary<Stmt.Function, string> _asyncMethodFunctionDCKeys =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Phase-4 registration (called from <see cref="DefineClass"/> / the class-expression analog) of the
    /// function display class for each async (non-generator) method whose nested SYNC arrow shares a
    /// captured method local — the async-method analogue of
    /// <c>RegisterGeneratorMethodFunctionDisplayClasses</c>. Must run before phase-5
    /// <see cref="PropagateFunctionDCRequirements"/> so a nested sync arrow can resolve its enclosing
    /// method back to this DC (via <c>FunctionAstNodes</c>) and route its write through <c>$functionDC</c>
    /// instead of a by-value snapshot. <see cref="SetupAsyncMethodFunctionDC"/> later reads the recorded
    /// key to attach/wire the state machine's DC. No-op for methods with no such capture.
    /// </summary>
    private void RegisterAsyncMethodFunctionDisplayClasses(IReadOnlyList<Stmt.Function> methods, string qualifiedClassName)
    {
        foreach (var method in methods)
        {
            if (method.Body == null || method.IsGenerator || !method.IsAsync)
                continue;

            // Match the key shape SetupAsyncMethodFunctionDC used (instance "::", static "::static::"),
            // qualified by class name so modules/overloads don't collide. The key is stored and later
            // retrieved by AST identity, so it is never reconstructed from the emitted type name.
            string infix = method.IsStatic ? "::static::" : "::";
            string key = $"{qualifiedClassName}{infix}{method.Name.Lexeme}";

            var analysis = _async.Analyzer.Analyze(method, preserveDebugBindings: EmitDebugSymbols);
            RegisterAsyncFunctionDisplayClass(method, key, analysis);

            // Only track the key when a DC was actually created (captured locals to share); otherwise the
            // method stays fully standalone and phase-7 leaves it alone (methodDCKey null).
            if (_closures.FunctionDisplayClasses.ContainsKey(key))
                _asyncMethodFunctionDCKeys[method] = key;
        }
    }

    /// <summary>
    /// Returns the captured variables that an async arrow WRITES: these must be
    /// promoted into the enclosing scope's reference-type function display class so the arrow can
    /// mutate them verifiably through <c>outer.functionDC.field</c> rather than <c>unbox</c>+<c>stfld</c>
    /// on the boxed value-type state machine (the latter is unverifiable and can drop the write).
    /// Nested writes qualify only when each intervening arrow captures the binding too. A parent
    /// local/parameter with the same name belongs to that arrow instead of this function's DC.
    /// Shared by free async functions and async methods, each of which supplies its own analysis.
    /// </summary>
    private static HashSet<string> ComputeArrowWrittenCapturesToPromote(
        List<AsyncStateAnalyzer.AsyncArrowInfo> asyncArrows)
    {
        var byArrow = new Dictionary<Expr.ArrowFunction, AsyncStateAnalyzer.AsyncArrowInfo>(
            ReferenceEqualityComparer.Instance);
        foreach (var info in asyncArrows)
            byArrow.Add(info.Arrow, info);
        // Receiver metadata currently represents two outer hops. Keep deeper
        // captures on their previous path rather than treating an unsupported
        // relay as a reference to this function's display class.
        var deeperCaptures = new HashSet<string>();
        foreach (var info in asyncArrows)
            if (info.ParentArrow != null && byArrow[info.ParentArrow].ParentArrow != null)
                deeperCaptures.UnionWith(info.Captures);
        var promoted = new HashSet<string>();
        foreach (var arrowInfo in asyncArrows)
        {
            var written = CapturedWriteAnalysis.CollectImmediateWrites(arrowInfo.Arrow);
            written.IntersectWith(arrowInfo.Captures);
            for (var parent = arrowInfo.ParentArrow; parent != null && written.Count > 0;)
            {
                if (!byArrow.TryGetValue(parent, out var parentInfo))
                {
                    written.Clear();
                    break;
                }
                written.IntersectWith(parentInfo.Captures);
                parent = parentInfo.ParentArrow;
            }
            written.ExceptWith(deeperCaptures);
            promoted.UnionWith(written);
        }
        return promoted;
    }

    /// <summary>
    /// #682: builds the method-scoped function display class holding the captures that an
    /// async arrow writes (<see cref="ComputeArrowWrittenCapturesToPromote"/>) and adds the DC field to
    /// the method's state machine. Async methods (instance and static) otherwise have no function-DC
    /// infrastructure, so a captured write would emit the unverifiable <c>unbox</c>+<c>stfld</c> on the
    /// boxed value-type state machine. <paramref name="dcKey"/> must be unique per method and disjoint
    /// from free-function registry keys (which never contain "::"). Returns <paramref name="dcKey"/> so
    /// the caller can thread it to <see cref="EmitAsyncStubMethod"/> and <see cref="WireAsyncMethodFunctionDC"/>.
    /// </summary>
    private string? SetupAsyncMethodFunctionDC(AsyncStateMachineBuilder smBuilder, Stmt.Function method)
    {
        // The method's whole function DC (sync-arrow shares + #625 promoted async-arrow writes + #838
        // renamed shadows) is built in Phase 4 (RegisterAsyncMethodFunctionDisplayClasses); here we only
        // ATTACH the already-registered DC's field to the state machine. Null when the method shares no
        // captured local (fully standalone), leaving its state machine unchanged.
        if (!_asyncMethodFunctionDCKeys.TryGetValue(method, out var dcKey))
            return null;
        if (_closures.FunctionDisplayClasses.TryGetValue(dcKey, out var dc))
            smBuilder.DefineFunctionDisplayClassField(dc);
        return dcKey;
    }

    /// <summary>
    /// #682: wires <paramref name="ctx"/> so the async method body (AsyncMoveNextEmitter) reads/writes
    /// the DC captures via <c>this.functionDC.field</c> and a nested async arrow
    /// (AsyncArrowMoveNextEmitter, sharing this ctx) reaches them via <c>outer.functionDC.field</c>.
    /// No-op when the method has no function DC (null key / no DC field on the state machine).
    /// </summary>
    private void WireAsyncMethodFunctionDC(CompilationContext ctx, AsyncStateMachineBuilder smBuilder, string? dcKey)
    {
        if (dcKey != null && smBuilder.FunctionDCField != null &&
            _closures.FunctionDisplayClassFields.TryGetValue(dcKey, out var dcFields))
        {
            ctx.FunctionDisplayClassFields = dcFields;
            ctx.CapturedFunctionLocals = new HashSet<string>(dcFields.Keys);
            ctx.OuterFunctionDCField = smBuilder.FunctionDCField;
            // Let the MoveNext populate a nested sync arrow's $functionDC from this method's DC
            // (AsyncMoveNextEmitter.EmitArrowFunction), so the sync arrow shares the DC reference.
            ctx.ArrowFunctionDCFields = _closures.ArrowFunctionDCFields.Count > 0 ? _closures.ArrowFunctionDCFields : null;
        }
    }

    /// <summary>
    /// Follow-up to #838: attaches the function display class registered for <paramref name="arrow"/> (an
    /// async arrow with a nested sync-arrow write-capture) to its state-machine builder, so a nested sync
    /// arrow shares the reference (the MoveNext prologue instantiates it). No-op when no DC was registered.
    /// Called in Phase 6 (before EmitAsyncArrowMoveNext) — not Phase 4 — because the async-arrow DC is
    /// registered in Phase 5 (RegisterAsyncArrowFunctionDisplayClasses), after the arrow's stub is built.
    /// </summary>
    private void AttachAsyncArrowFunctionDC(AsyncArrowStateMachineBuilder builder, Expr.ArrowFunction arrow)
    {
        if (builder.FunctionDCField != null) return;
        if (_closures.AsyncArrowDCKeys.TryGetValue(arrow, out var key) &&
            _closures.FunctionDisplayClasses.TryGetValue(key, out var dc) &&
            _closures.FunctionDisplayClassCtors.TryGetValue(key, out var ctor) &&
            _closures.FunctionDisplayClassFields.TryGetValue(key, out var dcFields))
        {
            builder.DefineFunctionDisplayClassField(dc, ctor, dcFields);
        }
    }

    private static bool IsLoweredAsyncDeclaration(Expr.ArrowFunction arrow) =>
        arrow.IsAsync && !arrow.IsGenerator && arrow.HasOwnThis
        && arrow.Name == null && arrow.RuntimeName != null;

    private HashSet<string> GetAsyncDeclarationLiveLocals(
        object owner, IEnumerable<Expr.ArrowFunction> descendants)
    {
        var locals = _closures.Analyzer.GetCapturedLocals(owner);
        HashSet<string> result = [];
        foreach (var declaration in descendants)
        {
            if (!IsLoweredAsyncDeclaration(declaration)) continue;
            foreach (var name in _closures.Analyzer.GetCaptures(declaration))
                if (locals.Contains(name)
                    && ReferenceEquals(_closures.Analyzer.GetCaptureSource(declaration, name), owner)
                    && !_closures.Analyzer.TryGetLoopBodyCellCapture(declaration, name, out _))
                    result.Add(name);
        }
        IEnumerable<Stmt.Parameter> parameters = owner switch
        {
            Stmt.Function function => function.Parameters,
            Expr.ArrowFunction arrow => arrow.Parameters,
            _ => []
        };
        result.ExceptWith(parameters.Select(parameter => parameter.Name.Lexeme));
        result.ExceptWith(_closures.Analyzer.GetPerIterationLoopBindings(owner));
        result.ExceptWith(_closures.Analyzer.GetCellOnlyCapturedLocalNames(owner));
        return result;
    }

    private void BindAsyncDeclarationLiveCaptures(AsyncArrowStateMachineBuilder builder)
    {
        if (builder.IsStandalone) return;
        bool loweredDeclaration = IsLoweredAsyncDeclaration(builder.Arrow);
        foreach (var name in builder.Captures)
        {
            if (builder.ParameterFields.ContainsKey(name) || builder.LocalFields.ContainsKey(name))
                continue;
            if (_closures.Analyzer.TryGetLoopBodyCellCapture(builder.Arrow, name, out var declaration))
            {
                if (_closures.Analyzer.IsMappedArgumentParameter(declaration)
                    && ResolveMappedParameterStorage(builder, declaration) is { } mapped)
                    builder.CapturedLiveStorage[name] = mapped;
                continue;
            }
            var source = _closures.Analyzer.GetCaptureSource(builder.Arrow, name);
            // An async-arrow owner stores a newly promoted local only in its DC.
            // Sibling async expressions reading that same binding must follow it
            // rather than the owner's now-stale hoisted-field copy.
            if (!loweredDeclaration
                && (source is not Expr.ArrowFunction { IsAsync: true, IsGenerator: false } asyncOwner
                    || !_closures.AsyncArrowDCKeys.TryGetValue(asyncOwner, out var ownerKey)
                    || !_closures.FunctionDisplayClassFields[ownerKey].ContainsKey(name)))
                continue;
            if (source != null && ResolveLiveStorage(builder, source, name) is { } storage)
                builder.CapturedLiveStorage[name] = storage;
        }

        AsyncArrowStorageAccess? ResolveLiveStorage(
            AsyncArrowStateMachineBuilder child, object source, string name)
        {
            string storageName = name;
            if (_closures.ArrowFunctionDCFieldRenames.TryGetValue(builder.Arrow, out var renames)
                && renames.TryGetValue(name, out var renamed))
                storageName = renamed;

            if (_async.ArrowParentBuilders.TryGetValue(child.Arrow, out var parent))
            {
                AttachAsyncArrowFunctionDC(parent, parent.Arrow);
                AsyncArrowStorageAccess? parentStorage;
                if (ReferenceEquals(parent.Arrow, source))
                {
                    parentStorage = parent.FunctionDCField is { } holder
                        && parent.FunctionDCFieldMap.TryGetValue(storageName, out var field)
                            ? AsyncArrowStorageAccess.OwnDisplayClassField(holder, field) : null;
                }
                else
                    parentStorage = ResolveLiveStorage(parent, source, name);
                return parentStorage?.ThroughOuterStateMachine(child);
            }
            if (_async.ArrowOuterBuilders.TryGetValue(child.Arrow, out var outer)
                && outer.FunctionDCField is { } outerHolder)
            {
                foreach (var (key, function) in _closures.FunctionAstNodes)
                    if (ReferenceEquals(function, source)
                        && _closures.FunctionDisplayClassFields.TryGetValue(key, out var fields)
                        && fields.TryGetValue(storageName, out var field)
                        && field.DeclaringType == outerHolder.FieldType)
                        return AsyncArrowStorageAccess.OuterDisplayClassField(child, outerHolder, field);
            }
            return null;
        }
    }

    private AsyncArrowStorageAccess? ResolveMappedParameterStorage(AsyncArrowStateMachineBuilder child, Token declaration)
    {
        var valueField = _debugLexicalCellStorages.GetValueOrDefault(declaration)?.ValueField
            ?? _types.StrongBoxOfObjectValueField;
        if (_async.ArrowParentBuilders.TryGetValue(child.Arrow, out var parent))
        {
            AsyncArrowStorageAccess? ownerStorage = null;
            if (parent.MappedArgumentFields.TryGetValue(declaration, out var owned))
                ownerStorage = AsyncArrowStorageAccess.OwnDisplayClassField(owned.Field, valueField);
            else if (parent.StandaloneCellCaptureDeclarations.TryGetValue(declaration.Lexeme, out var captured)
                && ReferenceEquals(captured, declaration))
                ownerStorage = AsyncArrowStorageAccess.OwnDisplayClassField(
                    parent.StandaloneCaptureFields[declaration.Lexeme], valueField);
            else
                ownerStorage = ResolveMappedParameterStorage(parent, declaration);
            return ownerStorage?.ThroughOuterStateMachine(child);
        }
        if (_async.ArrowOuterBuilders.TryGetValue(child.Arrow, out var outer)
            && outer.MappedArgumentFields.TryGetValue(declaration, out var field))
            return AsyncArrowStorageAccess.OwnDisplayClassField(field.Field, valueField)
                .ThroughOuterStateMachine(child);
        return null;
    }

    private void DefineAsyncArrowStateMachines(
        List<AsyncStateAnalyzer.AsyncArrowInfo> asyncArrows,
        AsyncStateMachineBuilder outerBuilder,
        FieldBuilder? lexicalThisField = null)
    {
        lexicalThisField ??= outerBuilder.ThisField;
        // Get all hoisted fields from the function's state machine
        Dictionary<string, FieldBuilder> functionHoistedFields = [];
        foreach (var (name, field) in outerBuilder.HoistedParameters)
            functionHoistedFields[name] = field;
        foreach (var (name, field) in outerBuilder.HoistedLocals)
            functionHoistedFields[name] = field;
        if (functionHoistedFields.TryGetValue("__classDefinition", out var definitionParameter))
            functionHoistedFields[CompilationContext.SuperOwnerCaptureName] = definitionParameter;

        // Sort arrows by nesting level to ensure parents are defined before children
        var sortedArrows = asyncArrows.OrderBy(a => a.NestingLevel).ToList();

        // Build a set of arrows that have nested async children
        var arrowsWithNestedChildren = new HashSet<Expr.ArrowFunction>(ReferenceEqualityComparer.Instance);
        foreach (var arrowInfo in sortedArrows)
        {
            if (arrowInfo.ParentArrow != null)
            {
                arrowsWithNestedChildren.Add(arrowInfo.ParentArrow);
            }
        }

        foreach (var arrowInfo in sortedArrows)
        {
            // Create a dedicated analyzer for this arrow's await points
            var arrowAnalysis = AnalyzeAsyncArrow(arrowInfo.Arrow);
            var captures = new HashSet<string>(arrowInfo.Captures);
            // Closure analysis includes intermediate lexical bindings and the
            // evaluated class definition required by static super closures.
            captures.UnionWith(_closures.Analyzer.GetCaptures(arrowInfo.Arrow));

            // Create state machine builder for the async arrow
            var arrowBuilder = new AsyncArrowStateMachineBuilder(
                _moduleBuilder,
                _types,
                arrowInfo.Arrow,
                captures,
                _async.ArrowCounter++);
            ConfigureDebugStateMachineOwner(arrowBuilder, _programType, arrowBuilder.StubMethodName);
            ConfigureDebugHoistedBindings(arrowBuilder, arrowInfo.Arrow.Parameters, arrowInfo.Arrow.BlockBody, arrowAnalysis.Renames,
                arrowInfo.ParentArrow is not null && _async.ArrowBuilders.TryGetValue(arrowInfo.ParentArrow, out var lexicalParent)
                    ? lexicalParent.DebugSymbols : outerBuilder.DebugSymbols);

            // Determine the outer state machine type and hoisted fields
            Type outerStateMachineType;
            Dictionary<string, FieldBuilder> outerHoistedFields;

            // Check if this arrow has nested async children
            bool hasNestedChildren = arrowsWithNestedChildren.Contains(arrowInfo.Arrow);

            if (arrowInfo.ParentArrow == null)
            {
                // Direct child of the function - use function's state machine
                outerStateMachineType = outerBuilder.StateMachineType;
                outerHoistedFields = functionHoistedFields;
                _async.ArrowOuterBuilders[arrowInfo.Arrow] = outerBuilder;
            }
            else
            {
                // Nested arrow - use parent arrow's state machine
                if (!_async.ArrowBuilders.TryGetValue(arrowInfo.ParentArrow, out var parentBuilder))
                {
                    throw new CompileException(
                        $"Parent async arrow not found. Nesting level: {arrowInfo.NestingLevel}");
                }

                outerStateMachineType = parentBuilder.StateMachineType;

                // Get hoisted fields from parent arrow - includes its parameters, locals, and captured fields
                outerHoistedFields = [];
                foreach (var (name, field) in parentBuilder.ParameterFields)
                    outerHoistedFields[name] = field;
                foreach (var (name, field) in parentBuilder.LocalFields)
                    outerHoistedFields[name] = field;
                // Read-only descendants retain the named expression's own
                // binding even when no mutable display class was needed.
                if (parentBuilder.PrivateSelfName is { } selfName
                    && parentBuilder.PrivateSelfField is { } selfField)
                {
                    if (_closures.Analyzer.TryGetPrivateSelfCapture(arrowInfo.Arrow, selfName, out var declaration)
                        && ReferenceEquals(declaration, parentBuilder.Arrow.Name))
                        outerHoistedFields[selfName] = selfField;
                    else
                        outerHoistedFields.TryAdd(selfName, selfField);
                }
                // Also include captured fields - they're accessible through parent's outer reference
                // These are "transitive" captures - we need to go through parent's <>__outer to access them
                HashSet<string> transitiveCaptures = [];
                foreach (var (name, field) in parentBuilder.CapturedFieldMap)
                {
                    if (outerHoistedFields.TryAdd(name, field))
                        transitiveCaptures.Add(name);
                }
                // Also include parent's transitive captures (for deeper nesting)
                foreach (var name in parentBuilder.TransitiveCaptures)
                {
                    if (!parentBuilder.ParameterFields.ContainsKey(name) && !parentBuilder.LocalFields.ContainsKey(name))
                        transitiveCaptures.Add(name);
                }

                var parentAnalysis = AnalyzeAsyncArrow(parentBuilder.Arrow);
                if (parentAnalysis.CaptureRenames.TryGetValue(arrowInfo.Arrow, out var captureRenames))
                    foreach (var (name, storage) in captureRenames)
                        if (parentBuilder.LocalFields.TryGetValue(storage, out var field))
                        {
                            outerHoistedFields[name] = field;
                            transitiveCaptures.Remove(name);
                        }

                _async.ArrowParentBuilders[arrowInfo.Arrow] = parentBuilder;

                // Pass transitive info for nested arrows
                arrowBuilder.DefineStateMachine(
                    outerStateMachineType,
                    outerHoistedFields,
                    arrowAnalysis.AwaitCount,
                    arrowInfo.Arrow.Parameters,
                    arrowAnalysis.HoistedLocals,
                    transitiveCaptures,
                    parentBuilder.OuterStateMachineField,
                    parentBuilder.OuterStateMachineType,
                    hasNestedChildren);

                if (!arrowInfo.Arrow.HasOwnThis)
                    arrowBuilder.LexicalThisStorage = parentBuilder.LexicalThisStorage?.ThroughOuterStateMachine(arrowBuilder);

                // Define the stub method that will be called to invoke the async arrow
                DefineAsyncArrowStub(arrowBuilder);
                MarkPadsUndefined(arrowBuilder.StubMethod); // #640
                MarkFunctionLength(arrowBuilder.StubMethod, arrowInfo.Arrow.Parameters);
                MarkFunctionName(arrowBuilder.StubMethod, arrowInfo.Arrow.RuntimeName ?? arrowInfo.Arrow.Name?.Lexeme ?? "");
                RegisterStateMachine(
                    arrowBuilder.StubMethod,
                    arrowBuilder.StateMachineType,
                    arrowBuilder.MoveNextMethod,
                    EmittedStateMachineKind.Async,
                    arrowBuilder.SetStateMachineMethod);

                _async.ArrowBuilders[arrowInfo.Arrow] = arrowBuilder;
                continue; // Already handled the full setup
            }

            arrowBuilder.DefineStateMachine(
                outerStateMachineType,
                outerHoistedFields,
                arrowAnalysis.AwaitCount,
                arrowInfo.Arrow.Parameters,
                arrowAnalysis.HoistedLocals,
                hasNestedAsyncArrows: hasNestedChildren);

            if (!arrowInfo.Arrow.HasOwnThis && lexicalThisField != null)
                arrowBuilder.LexicalThisStorage = AsyncArrowStorageAccess.OuterThis(arrowBuilder, lexicalThisField);

            // Define the stub method that will be called to invoke the async arrow
            DefineAsyncArrowStub(arrowBuilder);
            MarkPadsUndefined(arrowBuilder.StubMethod); // #640
            MarkFunctionLength(arrowBuilder.StubMethod, arrowInfo.Arrow.Parameters);
            MarkFunctionName(arrowBuilder.StubMethod, arrowInfo.Arrow.RuntimeName ?? arrowInfo.Arrow.Name?.Lexeme ?? "");
            RegisterStateMachine(
                arrowBuilder.StubMethod,
                arrowBuilder.StateMachineType,
                arrowBuilder.MoveNextMethod,
                EmittedStateMachineKind.Async,
                arrowBuilder.SetStateMachineMethod);

            _async.ArrowBuilders[arrowInfo.Arrow] = arrowBuilder;
        }
    }

    /// <summary>
    /// Analyzes an async arrow function to determine its await points and hoisted variables.
    /// Uses pooled HashSets for intermediate analysis to reduce allocations.
    /// </summary>
    // Block-scope shadow renames for the async arrow currently being analyzed (#766). Set at the top of
    // AnalyzeAsyncArrow and consulted by the AnalyzeArrow*ForAwaits walkers, which are non-reentrant (a
    // nested arrow is a separate AnalyzeAsyncArrow pass — the Expr.ArrowFunction walker case is a no-op,
    // so this field is never clobbered mid-walk). Mirrors the renamer wiring in the visitor analyzers.
    private IReadOnlyDictionary<object, string> _arrowBlockScopeRenames = new Dictionary<object, string>();
    private IReadOnlyDictionary<object, IReadOnlyDictionary<string, string>> _arrowBlockScopeCaptureRenames =
        new Dictionary<object, IReadOnlyDictionary<string, string>>();

    /// <summary>Storage name for an async-arrow declaration/reference node (#766), or the lexeme unchanged.</summary>
    private string ArrowStorageName(object node, string lexeme) =>
        _arrowBlockScopeRenames.TryGetValue(node, out var renamed) ? renamed : lexeme;

    private (int AwaitCount, HashSet<string> HoistedLocals, IReadOnlyDictionary<object, string> Renames,
        IReadOnlyDictionary<object, IReadOnlyDictionary<string, string>> CaptureRenames) AnalyzeAsyncArrow(Expr.ArrowFunction arrow)
    {
        var awaitCount = 0;
        var seenAwait = false;

        // Disambiguate nested-block let/const shadows so the hoisting decision below is per-binding
        // rather than per-name (#766, async analog of #711).
        // A shadow merely READ by a nested arrow is renamed and a capture-source pivot recorded (#767):
        // an async arrow does not lift read-only captures into a name-keyed function display class (only
        // promoted WRITTEN captures, #682/#625), so the inner arrow's read flows through the per-arrow
        // snapshot path the pivot redirects — no DC exclusion is needed here, unlike async functions (#837).
        var renameResult = GeneratorBlockScopeRenamer.Compute(arrow, arrowReadCapturesShareStorage: false,
            preserveDebugBindings: EmitDebugSymbols,
            outerCaptureNames: _closures.Analyzer.GetCaptures(arrow));
        _arrowBlockScopeRenames = renameResult.Renames;
        _arrowBlockScopeCaptureRenames = renameResult.CaptureRenames;

        // Clear and reuse pooled HashSets
        _async.DeclaredVars.Clear();
        _async.UsedAfterAwait.Clear();
        _async.DeclaredBeforeAwait.Clear();

        // Add parameters as declared variables
        foreach (var param in arrow.Parameters)
        {
            _async.DeclaredVars.Add(param.Name.Lexeme);
            _async.DeclaredBeforeAwait.Add(param.Name.Lexeme);
        }

        // Analyze expression body or block body
        if (arrow.ExpressionBody != null)
        {
            AnalyzeArrowExprForAwaits(arrow.ExpressionBody, ref awaitCount, ref seenAwait,
                _async.DeclaredVars, _async.UsedAfterAwait, _async.DeclaredBeforeAwait);
        }
        else if (arrow.BlockBody != null)
        {
            foreach (var stmt in arrow.BlockBody)
            {
                AnalyzeArrowStmtForAwaits(stmt, ref awaitCount, ref seenAwait,
                    _async.DeclaredVars, _async.UsedAfterAwait, _async.DeclaredBeforeAwait);
            }
        }

        // A declaration after the first await can cross a later await, and a loop
        // backedge can revisit reads preceding its suspension. Preserve all local
        // bindings in a suspending arrow until this walker has CFG-based liveness.
        var hoistedLocals = awaitCount == 0 ? new HashSet<string>() : new HashSet<string>(_async.DeclaredVars);

        // Remove parameters from hoisted locals (they're stored separately). Parameters are never
        // renamed, so removing by source lexeme is correct.
        foreach (var param in arrow.Parameters)
            hoistedLocals.Remove(param.Name.Lexeme);

        // The completion state is outside the body and must not affect local liveness.
        return (awaitCount + 1, hoistedLocals, _arrowBlockScopeRenames, _arrowBlockScopeCaptureRenames);
    }

    private void AnalyzeArrowStmtForAwaits(Stmt stmt, ref int awaitCount, ref bool seenAwait,
        HashSet<string> declaredVariables, HashSet<string> usedAfterAwait, HashSet<string> declaredBeforeAwait)
    {
        switch (stmt)
        {
            case Stmt.Class classStmt:
            {
                var name = ArrowStorageName(classStmt, classStmt.Name.Lexeme);
                declaredVariables.Add(name);
                if (!seenAwait)
                    declaredBeforeAwait.Add(name);
                foreach (var expression in ClassDefinitionExpressions.Enumerate(classStmt))
                    AnalyzeArrowExprForAwaits(expression, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            }
            case Stmt.Var v:
            {
                var name = ArrowStorageName(v, v.Name.Lexeme);   // #766: per-binding storage name
                declaredVariables.Add(name);
                if (!seenAwait)
                    declaredBeforeAwait.Add(name);
                if (v.Initializer != null)
                    AnalyzeArrowExprForAwaits(v.Initializer, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            }
            case Stmt.Const c:
            {
                var name = ArrowStorageName(c, c.Name.Lexeme);   // #766: per-binding storage name
                declaredVariables.Add(name);
                if (!seenAwait)
                    declaredBeforeAwait.Add(name);
                AnalyzeArrowExprForAwaits(c.Initializer, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            }
            case Stmt.Using resource:
                foreach (var binding in resource.Bindings)
                {
                    if (binding.Name is { } token)
                    {
                        var name = ArrowStorageName(binding, token.Lexeme);
                        declaredVariables.Add(name);
                        if (!seenAwait) declaredBeforeAwait.Add(name);
                    }
                    AnalyzeArrowExprForAwaits(binding.Initializer, ref awaitCount, ref seenAwait,
                        declaredVariables, usedAfterAwait, declaredBeforeAwait);
                }
                // This walker reserves a count, not numbered source await points.
                // Each async resource adds one cleanup await after its scope body.
                if (resource.IsAsync)
                {
                    awaitCount += resource.Bindings.Count;
                    seenAwait = true;
                }
                break;
            case Stmt.Expression e:
                AnalyzeArrowExprForAwaits(e.Expr, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Stmt.Return r:
                if (r.Value != null)
                    AnalyzeArrowExprForAwaits(r.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Stmt.If i:
                AnalyzeArrowExprForAwaits(i.Condition, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowStmtForAwaits(i.ThenBranch, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                if (i.ElseBranch != null)
                    AnalyzeArrowStmtForAwaits(i.ElseBranch, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Stmt.While w:
                AnalyzeArrowExprForAwaits(w.Condition, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowStmtForAwaits(w.Body, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Stmt.ForOf f:
                declaredVariables.Add(ArrowStorageName(f, f.Variable.Lexeme));
                if (!seenAwait)
                    declaredBeforeAwait.Add(ArrowStorageName(f, f.Variable.Lexeme));
                AnalyzeArrowExprForAwaits(f.Iterable, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                if (f.IsAsync)
                {
                    // Match shared for-await emission: iterable, next(), body, return().
                    awaitCount++;
                    seenAwait = true;
                }
                AnalyzeArrowStmtForAwaits(f.Body, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                if (f.IsAsync)
                    awaitCount++;
                break;
            case Stmt.For forStmt:
                if (forStmt.Initializer != null)
                    AnalyzeArrowStmtForAwaits(forStmt.Initializer, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                if (forStmt.Condition != null)
                    AnalyzeArrowExprForAwaits(forStmt.Condition, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                if (forStmt.Increment != null)
                    AnalyzeArrowExprForAwaits(forStmt.Increment, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowStmtForAwaits(forStmt.Body, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Stmt.LabeledStatement labeled:
                AnalyzeArrowStmtForAwaits(labeled.Statement, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Stmt.Block b:
                foreach (var s in b.Statements)
                    AnalyzeArrowStmtForAwaits(s, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Stmt.Sequence seq:
                foreach (var s in seq.Statements)
                    AnalyzeArrowStmtForAwaits(s, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Stmt.TryCatch t:
                foreach (var ts in t.TryBlock)
                    AnalyzeArrowStmtForAwaits(ts, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                if (t.CatchBlock != null)
                {
                    if (t.CatchParam != null)
                    {
                        declaredVariables.Add(ArrowStorageName(t, t.CatchParam.Lexeme));
                        if (!seenAwait)
                            declaredBeforeAwait.Add(ArrowStorageName(t, t.CatchParam.Lexeme));
                    }
                    foreach (var cs in t.CatchBlock)
                        AnalyzeArrowStmtForAwaits(cs, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                }
                if (t.FinallyBlock != null)
                    foreach (var fs in t.FinallyBlock)
                        AnalyzeArrowStmtForAwaits(fs, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Stmt.Switch s:
                AnalyzeArrowExprForAwaits(s.Subject, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                foreach (var c in s.Clauses)
                {
                    if (c.Value is { } value)
                        AnalyzeArrowExprForAwaits(value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                    foreach (var cs in c.Body)
                        AnalyzeArrowStmtForAwaits(cs, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                }
                break;
            case Stmt.Throw th:
                AnalyzeArrowExprForAwaits(th.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
        }
    }

    private void AnalyzeArrowExprForAwaits(Expr expr, ref int awaitCount, ref bool seenAwait,
        HashSet<string> declaredVariables, HashSet<string> usedAfterAwait, HashSet<string> declaredBeforeAwait)
    {
        switch (expr)
        {
            case Expr.DestructuringAssign assignment:
                foreach (var statement in assignment.Assignments)
                    AnalyzeArrowStmtForAwaits(statement, ref awaitCount, ref seenAwait,
                        declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(assignment.ResultValue, ref awaitCount, ref seenAwait,
                    declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.ClassExpr classExpr:
                foreach (var expression in ClassDefinitionExpressions.Enumerate(classExpr))
                    AnalyzeArrowExprForAwaits(expression, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Await a:
                awaitCount++;
                seenAwait = true;
                AnalyzeArrowExprForAwaits(a.Expression, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Variable v:
            {
                var name = ArrowStorageName(v, v.Name.Lexeme);   // #766
                if (seenAwait && declaredVariables.Contains(name))
                    usedAfterAwait.Add(name);
                break;
            }
            case Expr.Assign a:
            {
                var name = ArrowStorageName(a, a.Name.Lexeme);   // #766
                if (seenAwait && declaredVariables.Contains(name))
                    usedAfterAwait.Add(name);
                AnalyzeArrowExprForAwaits(a.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            }
            case Expr.Binary b:
                AnalyzeArrowExprForAwaits(b.Left, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(b.Right, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Logical l:
                AnalyzeArrowExprForAwaits(l.Left, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(l.Right, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Unary u:
                AnalyzeArrowExprForAwaits(u.Right, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Delete d:
                AnalyzeArrowExprForAwaits(d.Operand, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Grouping g:
                AnalyzeArrowExprForAwaits(g.Expression, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Comma comma:
                AnalyzeArrowExprForAwaits(comma.Left, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(comma.Right, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Call c:
                AnalyzeArrowExprForAwaits(c.Callee, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                foreach (var arg in c.Arguments)
                    AnalyzeArrowExprForAwaits(arg, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Get g:
                AnalyzeArrowExprForAwaits(g.Object, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.PrivateIn presence:
                AnalyzeArrowExprForAwaits(presence.Object, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Set s:
                AnalyzeArrowExprForAwaits(s.Object, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(s.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.SetSuper s:
                AnalyzeArrowExprForAwaits(s.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.AssertedAssignment assignment:
                AnalyzeArrowExprForAwaits(assignment.LoweredAssignment, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.GetIndex gi:
                AnalyzeArrowExprForAwaits(gi.Object, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(gi.Index, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.SetIndex si:
                AnalyzeArrowExprForAwaits(si.Object, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(si.Index, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(si.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.New n:
                foreach (var arg in n.Arguments)
                    AnalyzeArrowExprForAwaits(arg, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.ArrayLiteral a:
                foreach (var elem in a.Elements)
                    AnalyzeArrowExprForAwaits(elem, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.ObjectLiteral o:
                foreach (var prop in o.Properties)
                {
                    if (prop.Key is Expr.ComputedKey computed)
                        AnalyzeArrowExprForAwaits(computed.Expression, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                    AnalyzeArrowExprForAwaits(prop.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                }
                break;
            case Expr.Ternary t:
                AnalyzeArrowExprForAwaits(t.Condition, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(t.ThenBranch, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(t.ElseBranch, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.NullishCoalescing nc:
                AnalyzeArrowExprForAwaits(nc.Left, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(nc.Right, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.TemplateLiteral tl:
                foreach (var e in tl.Expressions)
                    AnalyzeArrowExprForAwaits(e, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.TaggedTemplateLiteral ttl:
                AnalyzeArrowExprForAwaits(ttl.Tag, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                foreach (var e in ttl.Expressions)
                    AnalyzeArrowExprForAwaits(e, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.CompoundAssign ca:
            {
                var name = ArrowStorageName(ca, ca.Name.Lexeme);   // #766
                if (seenAwait && declaredVariables.Contains(name))
                    usedAfterAwait.Add(name);
                AnalyzeArrowExprForAwaits(ca.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            }
            case Expr.CompoundSet cs:
                AnalyzeArrowExprForAwaits(cs.Object, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(cs.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.CompoundSetPrivate privateCompound:
                AnalyzeArrowExprForAwaits(privateCompound.Object, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(privateCompound.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.LogicalSetPrivate privateLogical:
                AnalyzeArrowExprForAwaits(privateLogical.Object, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(privateLogical.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.CompoundSetIndex csi:
                AnalyzeArrowExprForAwaits(csi.Object, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(csi.Index, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                AnalyzeArrowExprForAwaits(csi.Value, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.PrefixIncrement pi:
                AnalyzeArrowExprForAwaits(pi.Operand, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.PostfixIncrement poi:
                AnalyzeArrowExprForAwaits(poi.Operand, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.ArrowFunction:
                // Nested arrows don't contribute to this arrow's await analysis
                break;
            case Expr.Instantiation instantiation:
                AnalyzeArrowExprForAwaits(instantiation.Expression, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.TypeAssertion ta:
                AnalyzeArrowExprForAwaits(ta.Expression, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Satisfies sat:
                AnalyzeArrowExprForAwaits(sat.Expression, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.NonNullAssertion nna:
                AnalyzeArrowExprForAwaits(nna.Expression, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
            case Expr.Spread sp:
                AnalyzeArrowExprForAwaits(sp.Expression, ref awaitCount, ref seenAwait, declaredVariables, usedAfterAwait, declaredBeforeAwait);
                break;
        }
    }

    private void EmitAsyncStateMachineBodies()
    {
        EmitSuspensionFreePrimitiveAsyncFunctionBodies();

        var savedPath = _modules.CurrentPath;
        var savedNamespacePath = _currentNamespacePath;
        foreach (var (funcName, smBuilder) in _async.StateMachines)
        {
            if (_functionDefinitionModule.TryGetValue(funcName, out var fnModule))
            {
                _modules.CurrentPath = NormalizeToEmissionPath(fnModule);
            }
            // Restore the enclosing namespace (null for non-namespace functions) so the
            // MoveNext body resolves namespace-level var/let/const by bare name (#567).
            _currentNamespacePath = _functionDefinitionNamespace.GetValueOrDefault(funcName);
            var func = _async.Functions[funcName];
            var stubMethod = _functions.Builders[funcName];
            var analysis = _async.Analyses[funcName];
            bool isHostedModuleRunner = _hostedModuleRunnerKeys.Values.Contains(funcName);
            bool hasModuleReceiver = isHostedModuleRunner && fnModule != null &&
                _modules.Resolver?.GetCachedModule(fnModule) is { IsScript: false, IsCommonJs: false };

            // Create context for MoveNext emission
            var il = smBuilder.MoveNextMethod.GetILGenerator();
            var ctx = CreateModuleMemberContext(il, smBuilder.MoveNextMethod);
            if (isHostedModuleRunner)
                ctx.ModuleExportFields = _modules.ExportFields;
            ctx.AsyncArrowBuilders = _async.ArrowBuilders;
            ctx.AsyncArrowOuterBuilders = _async.ArrowOuterBuilders;
            ctx.AsyncArrowParentBuilders = _async.ArrowParentBuilders;
            // CJS resolution (partial — this state-machine body only needs require()/exports reads)
            ctx.ModuleResolver = _modules.Resolver;
            ctx.CommonJsExportFields = _modules.CommonJsExportFields;
            ctx.CommonJsGetExportsMethods = _modules.CommonJsGetExportsMethods;
            // Check for function-level "use strict" directive
            ctx.IsStrictMode = IsStrictFunction(func);
            // Entry-point display class for captured top-level variables
            ApplyCapturedTopLevelVariableAccess(ctx);
            ctx.ArrowEntryPointDCFields = _closures.ArrowEntryPointDCFields.Count > 0 ? _closures.ArrowEntryPointDCFields : null;
            // Function display class for captured locals (closure mutation sharing with arrows)
            ctx.ArrowFunctionDCFields = _closures.ArrowFunctionDCFields.Count > 0 ? _closures.ArrowFunctionDCFields : null;

            // Set function DC info if this async function has captured locals.
            // funcName is already the module-qualified registry key (#418) — and the
            // closure registries are keyed by that same qualified name — so use it
            // directly rather than re-qualifying (which would double-prefix).
            var qualifiedName = funcName;
            if (_closures.FunctionDisplayClassFields.TryGetValue(qualifiedName, out var funcDCFields))
            {
                ctx.FunctionDisplayClassFields = funcDCFields;
                ctx.CapturedFunctionLocals = new HashSet<string>(funcDCFields.Keys);
            }
            // Carry the function's own DC field so async arrows nested in this function can reach
            // promoted captures through `outer.functionDC.field` (#625). Propagated to the arrow
            // MoveNext context in EmitAsyncArrowMoveNext.
            ctx.OuterFunctionDCField = smBuilder.FunctionDCField;

            // Use the same module and binding context for both entry paths.
            ctx.PrivateNumericAwait = _privateNumericAwait;
            if (!isHostedModuleRunner)
            {
                EmitNumericPromiseLoopEntry(stubMethod, func, ctx);
                if (_numericForwarders.TryGetValue(stubMethod, out var callbacks) &&
                    GetStraightAwaitMethod(stubMethod, func, ctx) is { } straight)
                    foreach (var callback in callbacks)
                        EmitNumericForwarder(callback, straight: straight);
                if (CanUsePrivateAwait(ctx))
                    ctx.ResolveDirectAwait = callee => ResolveDirectAwait(ctx, callee);
            }
            EmitAsyncStubMethod(
                stubMethod,
                smBuilder,
                func,
                coerceSloppyDynamicThis: !IsStrictFunction(func),
                hasModuleReceiver: hasModuleReceiver);

            // Emit MoveNext body
            var moveNextEmitter = new AsyncMoveNextEmitter(smBuilder, analysis, _types);
            moveNextEmitter.EmitMoveNext(func.Body, ctx, _types.Object, func.Parameters);
            if (!isHostedModuleRunner && moveNextEmitter.PrivateAwaitSum is { } sum &&
                _numericForwarders.TryGetValue(stubMethod, out var forwarders))
            {
                foreach (var forwarder in forwarders)
                    EmitNumericForwarder(forwarder, sum.Seed,
                        sum.Addend is Expr.Literal { Value: double value } ? value : 0,
                        sum.Addend is Expr.Variable, NumericForwarderKind.AwaitSum);
            }

            // Emit async arrow MoveNext bodies
            foreach (var arrowInfo in analysis.AsyncArrows)
            {
                if (_async.ArrowBuilders.TryGetValue(arrowInfo.Arrow, out var arrowBuilder))
                {
                    // Follow-up to #838: attach this nested arrow's function DC (registered in Phase 5)
                    // before its MoveNext is emitted (the prologue instantiates it) and before CreateType.
                    AttachAsyncArrowFunctionDC(arrowBuilder, arrowInfo.Arrow);
                    EmitAsyncArrowMoveNext(arrowBuilder, arrowInfo.Arrow, ctx);
                }
            }

            // Finalize state machine type
            smBuilder.CreateType();
        }
        _modules.CurrentPath = savedPath;
        _currentNamespacePath = savedNamespacePath;

        // Finalize nested async arrow state machine types. Standalone (top-level) arrows are
        // finalized in EmitTopLevelAsyncArrowBodies AFTER their MoveNext is emitted — creating
        // them here would freeze the type before that pass can define spill fields (#400/#414).
        foreach (var (_, arrowBuilder) in _async.ArrowBuilders)
        {
            if (arrowBuilder.IsStandalone) continue;
            arrowBuilder.CreateType();
        }
    }

    /// <summary>
    /// Emits the typed core and public Task&lt;object?&gt; wrapper for the narrow no-suspension
    /// primitive shape. The body runs synchronously, as an async function body does before its first
    /// await. A successful value becomes a fresh completed task; a synchronous exception becomes
    /// a fresh faulted task instead of escaping from the call.
    /// </summary>
    private void EmitSuspensionFreePrimitiveAsyncFunctionBodies()
    {
        if (_async.SuspensionFreePrimitiveFunctions.Count == 0)
            return;

        var savedPath = _modules.CurrentPath;
        var savedNamespacePath = _currentNamespacePath;
        MethodInfo fromResult = EmitGenerics.MakeGenericMethod(
            typeof(Task).GetMethod(nameof(Task.FromResult))!, _types.Object);
        MethodInfo fromException = EmitGenerics.MakeGenericMethod(
            _types.GetMethods(typeof(Task), BindingFlags.Public | BindingFlags.Static)
                .Single(method => method.Name == nameof(Task.FromException)
                    && method.IsGenericMethodDefinition
                    && method.GetParameters() is [{ ParameterType: var parameterType }]
                    && parameterType == typeof(Exception)),
            _types.Object);

        foreach (var (functionName, function) in
                 _async.SuspensionFreePrimitiveFunctions)
        {
            if (_functionDefinitionModule.TryGetValue(functionName, out var functionModule))
                _modules.CurrentPath = NormalizeToEmissionPath(functionModule);
            _currentNamespacePath =
                _functionDefinitionNamespace.GetValueOrDefault(functionName);

            MethodBuilder coreMethod =
                _async.SuspensionFreePrimitiveCores[functionName];
            ILGenerator coreIl = coreMethod.GetILGenerator();
            var coreContext = CreateSuspensionFreePrimitiveFunctionContext(
                coreIl, coreMethod, function);
            coreContext.CurrentMethodReturnType = coreMethod.ReturnType;
            ParameterInfo[] coreParameters = coreMethod.GetParameters();
            for (int index = 0; index < function.Parameters.Count; index++)
            {
                coreContext.DefineParameter(
                    function.Parameters[index].Name.Lexeme,
                    index,
                    coreParameters[index].ParameterType);
            }
            var coreEmitter = new ILEmitter(coreContext);
            coreEmitter.EmitStatements(function.Body!);

            MethodBuilder stubMethod = _functions.Builders[functionName];
            ILGenerator il = stubMethod.GetILGenerator();
            var ctx = CreateSuspensionFreePrimitiveFunctionContext(
                il, stubMethod, function);

            ParameterInfo[] emittedParameters = stubMethod.GetParameters();
            for (int index = 0; index < function.Parameters.Count; index++)
            {
                Type parameterType = index < emittedParameters.Length
                    ? emittedParameters[index].ParameterType
                    : _types.Object;
                ctx.DefineParameter(
                    function.Parameters[index].Name.Lexeme,
                    index,
                    parameterType);
            }

            var emitter = new ILEmitter(ctx);
            var resultTask = il.DeclareLocal(_types.TaskOfObject);
            Label completed = il.BeginExceptionBlock();

            for (int index = 0; index < function.Parameters.Count; index++)
            {
                var parameterExpression = new Expr.Variable(
                    function.Parameters[index].Name);
                emitter.EmitExpression(parameterExpression);
                emitter.EmitConversionForParameter(
                    parameterExpression,
                    coreParameters[index].ParameterType);
            }
            il.Emit(OpCodes.Call, coreMethod);
            if (coreMethod.ReturnType.IsValueType)
                il.Emit(OpCodes.Box, coreMethod.ReturnType);
            il.Emit(OpCodes.Call, fromResult);
            il.Emit(OpCodes.Stloc, resultTask);
            il.Emit(OpCodes.Leave, completed);

            il.BeginCatchBlock(typeof(Exception));
            il.Emit(OpCodes.Call, fromException);
            il.Emit(OpCodes.Stloc, resultTask);
            il.Emit(OpCodes.Leave, completed);
            il.EndExceptionBlock();

            il.Emit(OpCodes.Ldloc, resultTask);
            il.Emit(OpCodes.Ret);
        }

        _modules.CurrentPath = savedPath;
        _currentNamespacePath = savedNamespacePath;
    }

    private CompilationContext CreateSuspensionFreePrimitiveFunctionContext(
        ILGenerator il,
        MethodBuilder method,
        Stmt.Function function)
    {
        var ctx = CreateModuleMemberContext(il, method);
        ctx.FunctionOverloads = _functions.Overloads;
        ctx.AsyncArrowBuilders = _async.ArrowBuilders.Count > 0
            ? _async.ArrowBuilders : null;
        ctx.UnionGenerator = _unionGenerator;
        ctx.IsStrictMode = IsStrictFunction(function);
        ApplyCommonJsModuleAccess(ctx);
        ApplyCapturedTopLevelVariableAccess(ctx);
        ctx.TopLevelStaticVars =
            BuildModuleMemberTopLevelStaticVarsForModule(_modules.CurrentPath);
        ctx.ArrowEntryPointDCFields = _closures.ArrowEntryPointDCFields.Count > 0
            ? _closures.ArrowEntryPointDCFields : null;
        ctx.ArrowFunctionDCFields = _closures.ArrowFunctionDCFields.Count > 0
            ? _closures.ArrowFunctionDCFields : null;
        ApplyInnerFunctionSupport(ctx);
        return ctx;
    }

    private void EmitAsyncArrowMoveNext(AsyncArrowStateMachineBuilder arrowBuilder, Expr.ArrowFunction arrow, CompilationContext parentCtx)
    {
        // All declaration/reference display classes are known now, including an
        // async-arrow owner's DC registered after the nested builders were defined.
        BindAsyncDeclarationLiveCaptures(arrowBuilder);
        // Create IL generator for the arrow's MoveNext
        var il = arrowBuilder.MoveNextMethod.GetILGenerator();

        // Create analysis for this arrow
        var arrowAnalysis = AnalyzeAsyncArrow(arrow);
        var analysis = new AsyncStateAnalyzer.AsyncFunctionAnalysis(
            arrowAnalysis.AwaitCount,
            [], // We'll regenerate await points during emission
            arrowAnalysis.HoistedLocals,
            new HashSet<string>(arrow.Parameters.Select(p => p.Name.Lexeme)),
            false, // HasTryCatch - will be detected during emission
            arrowBuilder.Captures.Contains("this"),
            [], // No nested async arrows handled yet
            // #766: carry the block-scope shadow renames so the arrow emitter routes a shadowing
            // nested-block let/const to its own storage instead of the outer binding's hoisted field.
            BlockScopeRenames: arrowAnalysis.Renames,
            // #767: carry the capture-source pivot so a renamed shadow captured by a nested arrow is
            // sourced from its own storage.
            BlockScopeCaptureRenames: arrowAnalysis.CaptureRenames
        );

        // Create a new context for arrow MoveNext emission
        var ctx = CreateNestedAsyncArrowContext(il, parentCtx, arrowBuilder.MoveNextMethod);
        ctx.IsStrictMode |= _strictArrows.Contains(arrow) || BodyDeclaresUseStrict(arrow.BlockBody);
        foreach (var (name, access) in arrowBuilder.CapturedLiveStorage)
            if (_closures.Analyzer.TryGetLoopBodyCellCapture(arrow, name, out var declaration)
                && _closures.Analyzer.IsMappedArgumentParameter(declaration))
                (ctx.AsyncMappedParameterCaptures ??= new(ReferenceEqualityComparer.Instance))[declaration] = access;
        if (_arrowToNamespace.TryGetValue(arrow, out var arrowNamespace))
            ctx.CurrentNamespacePath = arrowNamespace;
        ctx.CapturesConstructorThisCell = _constructorReceiverArrows.Contains(arrow);
        if (arrowBuilder.CapturedFieldMap.ContainsKey(CompilationContext.SuperOwnerCaptureName))
            ctx.ClassDefinitionVariableName = CompilationContext.SuperOwnerCaptureName;

        if (EmitDebugSymbols)
        {
            if (_async.ArrowParentBuilders.TryGetValue(arrow, out var lexicalParent))
            {
                if (lexicalParent.FunctionDCField is { } ownHolder)
                    arrowBuilder.DefineDebugCaptureReference(ownHolder, lexicalParent.FunctionDCFieldMap);
                foreach (var group in lexicalParent.DebugCapturedBindings.GroupBy(binding => binding.Value.Holder))
                    arrowBuilder.DefineDebugCaptureReference(group.Key,
                        group.ToDictionary(binding => binding.Key, binding => binding.Value.Field));
                // Immutable parent bindings can retain their existing field storage. Expose
                // that stable value under its source name without allocating a display class.
                foreach (var (name, field) in arrowBuilder.CapturedFieldMap)
                {
                    if (!arrowBuilder.TransitiveCaptures.Contains(name)
                        && lexicalParent.DebugSymbols?.GetBinding(
                            lexicalParent.LocalFields.FirstOrDefault(binding => binding.Value == field).Key ?? name)
                            ?.Declaration is Stmt.Const)
                        arrowBuilder.DefineDebugCapturedValue(name, field);
                }
            }
            else if (parentCtx.OuterFunctionDCField is { } outerHolder && parentCtx.FunctionDisplayClassFields is { } outerFields)
            {
                IReadOnlyDictionary<string, string>? captureRenames = null;
                if (_closures.ArrowFunctionDCFieldRenames.TryGetValue(arrow, out var renamedFields)) captureRenames = renamedFields;
                arrowBuilder.DefineDebugCaptureReference(outerHolder, outerFields, captureRenames);
            }
        }

        // Create arrow-specific emitter
        var arrowEmitter = new AsyncArrowMoveNextEmitter(arrowBuilder, analysis, _types);

        // Get the body statements
        List<Stmt> bodyStatements;
        if (arrow.BlockBody != null)
        {
            bodyStatements = arrow.BlockBody;
        }
        else if (arrow.ExpressionBody != null)
        {
            // Create a synthetic return statement for expression body arrows
            var returnToken = new Token(TokenType.RETURN, "return", null, 0);
            bodyStatements = [new Stmt.Return(returnToken, arrow.ExpressionBody)];
        }
        else
        {
            bodyStatements = [];
        }

        arrowEmitter.EmitMoveNext(bodyStatements, ctx, _types.Object, arrow.Parameters);
    }

    private FieldBuilder? GetAsyncClassDefinitionOwnerField(MethodBuilder method, bool isInstanceMethod)
    {
        if (_classExprs.DefinitionMethods.TryGetValue(method, out var carrier))
            return carrier.Definition;
        if (!isInstanceMethod) return null;
        var expression = _classExprs.Builders.FirstOrDefault(entry => ReferenceEquals(entry.Value, method.DeclaringType)).Key;
        return expression == null ? null : _classExprs.DefinitionFields[expression];
    }

    private readonly Dictionary<FieldBuilder, (Type Receiver, MethodInfo Target)> _asyncLockFieldReaders = new(ReferenceEqualityComparer.Instance);

    private (Type Receiver, MethodInfo Target) GetAsyncLockFieldReader(FieldBuilder field)
    {
        if (_asyncLockFieldReaders.TryGetValue(field, out var cached)) return cached;
        var owner = (TypeBuilder)field.DeclaringType!;
        Type receiver = owner;
        MethodBuilder? contractMethod = null;
        var attributes = MethodAttributes.Assembly | MethodAttributes.HideBySig
            | (field.IsStatic ? MethodAttributes.Static : 0);
        if (!field.IsStatic && owner.IsGenericTypeDefinition)
        {
            // As with generic super-call bridges, a nongeneric contract retains
            // the receiver's actual closed owner instead of casting C<T> to C<object>.
            var contract = EmitTypeDefinitions.DefineType(_moduleBuilder,
                "<>AsyncLockReader$" + _asyncLockFieldReaders.Count,
                TypeAttributes.NotPublic | TypeAttributes.Interface | TypeAttributes.Abstract, null);
            contractMethod = contract.DefineMethod("Read",
                MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual,
                field.FieldType, Type.EmptyTypes);
            contract.CreateType();
            EmitTypeDefinitions.AddInterfaceImplementation(owner, contract);
            receiver = contract;
            attributes = (attributes & ~MethodAttributes.MemberAccessMask) | MethodAttributes.Private
                | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.NewSlot;
        }
        var reader = owner.DefineMethod("<>__ReadAsyncLock_" + field.Name,
            attributes, field.FieldType, Type.EmptyTypes);
        if (contractMethod != null) owner.DefineMethodOverride(reader, contractMethod);
        var il = reader.GetILGenerator();
        if (!field.IsStatic) il.Emit(OpCodes.Ldarg_0);
        il.Emit(field.IsStatic ? OpCodes.Ldsfld : OpCodes.Ldfld, field);
        il.Emit(OpCodes.Ret);
        MethodInfo target = (MethodInfo?)contractMethod ?? (owner.IsGenericTypeDefinition
            ? EmitterTypeHelpers.ResolveMethod(CanonicalGenericClassOwner(owner), reader) : reader);
        var result = (receiver, target);
        _asyncLockFieldReaders.Add(field, result);
        return result;
    }

    private void EmitAsyncStubMethod(
        MethodBuilder stubMethod,
        AsyncStateMachineBuilder smBuilder,
        Stmt.Function function,
        bool isInstanceMethod = false,
        FieldBuilder? asyncLockField = null,
        FieldBuilder? lockReentrancyField = null,
        string? functionDCKey = null,
        bool coerceSloppyDynamicThis = false,
        int? lockReceiverParameterIndex = null,
        bool hasModuleReceiver = false)
    {
        var parameters = function.Parameters;
        var il = stubMethod.GetILGenerator();
        var smLocal = il.DeclareLocal(smBuilder.StateMachineType);

        // var sm = default(<StateMachine>);
        il.Emit(OpCodes.Ldloca, smLocal);
        il.Emit(OpCodes.Initobj, smBuilder.StateMachineType);

        var arguments = EmitSuspendedArgumentsPrologue(stubMethod, function, isInstanceMethod);
        if (arguments != null)
        {
            il.Emit(OpCodes.Ldloca, smLocal);
            il.Emit(OpCodes.Ldloc, arguments);
            il.Emit(OpCodes.Stfld, smBuilder.GetVariableField("arguments")
                ?? throw new InvalidOperationException("Async arguments storage has not been declared."));
        }

        // Copy `this` to the state machine. Instance methods read arg0; free
        // async functions snapshot the call-time receiver staged by
        // $TSFunction.InvokeWithThis in the runtime thread-local.
        if (smBuilder.ThisField != null)
        {
            il.Emit(OpCodes.Ldloca, smLocal);
            if (isInstanceMethod)
                il.Emit(OpCodes.Ldarg_0);
            else if (hasModuleReceiver)
                il.Emit(OpCodes.Ldsfld, _runtime!.Sentinels.UndefinedInstance);
            else
            {
                il.Emit(OpCodes.Ldsfld, _runtime!.FunctionValues.CurrentThisField);
                if (coerceSloppyDynamicThis)
                {
                    // Async free functions snapshot their receiver before MoveNext runs.
                    // Apply OrdinaryCallBindThis here so a plain sloppy-mode call keeps
                    // globalThis across suspension instead of hoisting the undefined sentinel.
                    var keepThis = il.DefineLabel();
                    var useGlobalThis = il.DefineLabel();
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse, useGlobalThis);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Isinst, _runtime.Sentinels.UndefinedType);
                    il.Emit(OpCodes.Brfalse, keepThis);
                    il.MarkLabel(useGlobalThis);
                    il.Emit(OpCodes.Pop);
                    il.Emit(OpCodes.Ldsfld, _runtime.GlobalObject.SingletonField);
                    il.MarkLabel(keepThis);
                }
            }
            il.Emit(OpCodes.Stfld, smBuilder.ThisField);
        }

        if (smBuilder.HoistedLocals.TryGetValue(CompilationContext.SuperOwnerCaptureName, out var superOwner)
            && GetAsyncClassDefinitionOwnerField(stubMethod, isInstanceMethod) is { } definitionOwner)
        {
            il.Emit(OpCodes.Ldloca, smLocal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, EmitterTypeHelpers.SelfFieldReference(definitionOwner));
            il.Emit(OpCodes.Castclass, _runtime.ClassDefinitions.Type);
            il.Emit(OpCodes.Stfld, superOwner);
        }

        // Copy @lock field references to state machine if this method has @lock decorator
        // We copy these directly here so MoveNext doesn't need to cast ThisField
        if (smBuilder.HasLockDecorator && asyncLockField != null && lockReentrancyField != null)
        {
            void LoadLockReference(FieldBuilder field)
            {
                if (ReferenceEquals(stubMethod.DeclaringType, field.DeclaringType))
                {
                    if (!field.IsStatic) il.Emit(OpCodes.Ldarg_0);
                    il.Emit(field.IsStatic ? OpCodes.Ldsfld : OpCodes.Ldfld, field);
                    return;
                }
                // Canonical method values have a separate CLR holder. Read the
                // existing private gate through its declaring class, using the
                // explicit guest receiver for instance methods.
                var reader = GetAsyncLockFieldReader(field);
                if (!field.IsStatic)
                {
                    il.Emit(OpCodes.Ldarg, (short)(lockReceiverParameterIndex ?? 0));
                    il.Emit(OpCodes.Castclass, reader.Receiver);
                }
                il.Emit(reader.Target.DeclaringType!.IsInterface ? OpCodes.Callvirt : OpCodes.Call, reader.Target);
            }
            il.Emit(OpCodes.Ldloca, smLocal);
            LoadLockReference(asyncLockField);
            il.Emit(OpCodes.Stfld, smBuilder.AsyncLockRefField!);
            il.Emit(OpCodes.Ldloca, smLocal);
            LoadLockReference(lockReentrancyField);
            il.Emit(OpCodes.Stfld, smBuilder.LockReentrancyRefField!);
        }

        // Preserve the raw argument. A loop bound can require observable
        // coercion on each comparison, including the one that exits the loop.
        // For instance methods, parameters start at arg 1 (arg 0 is 'this').
        int paramOffset = isInstanceMethod ? 1 : 0;
        var stubParams = stubMethod.GetParameters();
        for (int i = 0; i < parameters.Count; i++)
        {
            string paramName = parameters[i].Name.Lexeme;
            if (smBuilder.HoistedParameters.TryGetValue(paramName, out var field))
            {
                il.Emit(OpCodes.Ldloca, smLocal);
                il.Emit(OpCodes.Ldarg, i + paramOffset);
                Type sourceType = i < stubParams.Length
                    ? stubParams[i].ParameterType
                    : _types.Object;
                if (field.FieldType == _types.Object && sourceType.IsValueType)
                {
                    il.Emit(OpCodes.Box, sourceType);
                }
                il.Emit(OpCodes.Stfld, field);
            }
        }

        // Initialize function display class for closure mutation sharing.
        // For top-level async functions the stub method name is already the module-qualified
        // registry/closure key (#418), so it's used directly. Async methods (#682) supply an
        // explicit key (their stub name is just the bare method name, which isn't a registry key).
        if (smBuilder.FunctionDCField != null)
        {
            var qualifiedName = functionDCKey ?? stubMethod.Name;
            if (_closures.FunctionDisplayClassCtors.TryGetValue(qualifiedName, out var dcCtor))
            {
                il.Emit(OpCodes.Ldloca, smLocal);
                il.Emit(OpCodes.Newobj, dcCtor);
                il.Emit(OpCodes.Stfld, smBuilder.FunctionDCField);

                // Copy captured parameters into the function DC
                if (_closures.FunctionDisplayClassFields.TryGetValue(qualifiedName, out var dcFields))
                {
                    if (arguments != null && dcFields.TryGetValue("arguments", out var argumentsField))
                    {
                        il.Emit(OpCodes.Ldloca, smLocal);
                        il.Emit(OpCodes.Ldfld, smBuilder.FunctionDCField);
                        il.Emit(OpCodes.Ldloc, arguments);
                        il.Emit(OpCodes.Stfld, argumentsField);
                    }
                    for (int j = 0; j < parameters.Count; j++)
                    {
                        string pName = parameters[j].Name.Lexeme;
                        if (dcFields.TryGetValue(pName, out var dcField))
                        {
                            il.Emit(OpCodes.Ldloca, smLocal);
                            il.Emit(OpCodes.Ldfld, smBuilder.FunctionDCField);
                            il.Emit(OpCodes.Ldarg, j + paramOffset);
                            if (j < stubParams.Length && stubParams[j].ParameterType.IsValueType)
                                il.Emit(OpCodes.Box, stubParams[j].ParameterType);
                            il.Emit(OpCodes.Stfld, dcField);
                        }
                    }
                }
            }
        }

        // sm.<>t__builder = AsyncTaskMethodBuilder<T>.Create();
        il.Emit(OpCodes.Ldloca, smLocal);
        il.Emit(OpCodes.Call, smBuilder.GetBuilderCreateMethod());
        il.Emit(OpCodes.Stfld, smBuilder.BuilderField);

        // sm.<>1__state = -1;
        il.Emit(OpCodes.Ldloca, smLocal);
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Stfld, smBuilder.StateField);

        // If this function has async arrows, we need to box the state machine first
        // and store the boxed reference so async arrows can share the same instance
        if (smBuilder.SelfBoxedField != null)
        {
            // This function defines async arrows that must share its boxed state machine.
            // Box once and run the box via a verifiable ref (see helper for the #414 fix).
            StateMachineEmitHelpers.EmitSelfBoxedStartAndReturnTask(
                il,
                smLocal,
                smBuilder.StateMachineType,
                smBuilder.SelfBoxedField,
                smBuilder.BuilderField,
                smBuilder.GetBuilderStartMethod(),
                smBuilder.GetBuilderTaskGetter(),
                _types);
        }
        else
        {
            // Standard path: use stack-based state machine (runtime boxes internally)
            // sm.<>t__builder.Start(ref sm);
            il.Emit(OpCodes.Ldloca, smLocal);
            il.Emit(OpCodes.Ldflda, smBuilder.BuilderField);
            il.Emit(OpCodes.Ldloca, smLocal);
            il.Emit(OpCodes.Call, smBuilder.GetBuilderStartMethod());

            // return sm.<>t__builder.Task;
            il.Emit(OpCodes.Ldloca, smLocal);
            il.Emit(OpCodes.Ldflda, smBuilder.BuilderField);
            il.Emit(OpCodes.Call, smBuilder.GetBuilderTaskGetter());
            il.Emit(OpCodes.Ret);
        }
    }

    private void EmitAsyncMethodBody(MethodBuilder methodBuilder, Stmt.Function method, FieldInfo? fieldsField,
        bool isInstanceMethod = true, string? currentClassName = null, string? lexicalThisParameterName = null)
    {
        // Analyze async function to determine await points and hoisted variables
        var bodyAnalysis = _async.Analyzer.Analyze(method, preserveDebugBindings: EmitDebugSymbols);
        var analysis = AddAsyncReturnCompletionState(bodyAnalysis);
        if (isInstanceMethod && (_classExprs.DefinitionMethods.ContainsKey(methodBuilder) || _classExprs.Builders.Values.Any(builder => ReferenceEquals(builder, methodBuilder.DeclaringType))))
            analysis = analysis with { UsesThis = true };

        // Check if method has @lock decorator
        bool hasLock = HasLockDecorator(method);

        // Build state machine type. Use the MethodBuilder's (mangled) name, not method.Name.Lexeme: a
        // private method's lexeme is `#p`, whose `#` would land in the generated state-machine type name.
        var smBuilder = new AsyncStateMachineBuilder(_moduleBuilder, _types, _async.StateMachineCounter++)
        {
            // Count explicit suspension points before the synthetic return.
            NativeLocalTypes = bodyAnalysis.AwaitPoints is [{ AwaitExpr.Expression: Expr.Get }]
                ? GetAsyncCounterFieldTypes(method, bodyAnalysis) : null
        };
        ConfigureDebugStateMachineOwner(smBuilder, (TypeBuilder)methodBuilder.DeclaringType!, methodBuilder.Name);
        ConfigureDebugHoistedBindings(smBuilder, method.Parameters, method.Body, analysis.BlockScopeRenames);
        var hasAsyncArrows = analysis.AsyncArrows.Count > 0;
        smBuilder.DefineStateMachine(
            $"{methodBuilder.DeclaringType!.Name}_{methodBuilder.Name}",
            analysis,
            _types.Object,
            isInstanceMethod: isInstanceMethod,
            hasAsyncArrows: hasAsyncArrows,
            hasLock: hasLock,
            hasDynamicThis: !isInstanceMethod
        );
        if (GetAsyncClassDefinitionOwnerField(methodBuilder, isInstanceMethod) != null)
            smBuilder.HoistedLocals[CompilationContext.SuperOwnerCaptureName] = smBuilder.StateMachineType.DefineField(
                "<>__superOwner", _runtime.ClassDefinitions.Type, FieldAttributes.Public);
        RegisterStateMachine(
            methodBuilder,
            smBuilder.StateMachineType,
            smBuilder.MoveNextMethod,
            EmittedStateMachineKind.Async,
            smBuilder.SetStateMachineMethod);

        // #682/#follow-up: attach the method's function display class (registered in Phase 4) to the
        // state machine so a direct-child async arrow's write AND a nested sync arrow's write/read share
        // verifiable reference storage instead of the boxed value-type state machine. Null when nothing
        // is shared.
        string? methodDCKey = SetupAsyncMethodFunctionDC(smBuilder, method);

        // Build state machines for any async arrows found in this method
        // Guest method adapters carry the actual receiver in an explicit parameter;
        // their CLR instance is only the callable's implementation holder.
        var lexicalThisField = lexicalThisParameterName == null ? smBuilder.ThisField
            : smBuilder.HoistedParameters[lexicalThisParameterName];
        DefineAsyncArrowStateMachines(analysis.AsyncArrows, smBuilder, lexicalThisField);

        // Get lock fields if @lock decorator is present (instance vs static field sets)
        FieldBuilder? asyncLockField = null;
        FieldBuilder? lockReentrancyField = null;
        if (hasLock)
        {
            var className = currentClassName ?? methodBuilder.DeclaringType!.FullName!;
            if (!method.IsStatic)
            {
                _locks.AsyncLockFields.TryGetValue(className, out asyncLockField);
                _locks.ReentrancyFields.TryGetValue(className, out lockReentrancyField);
            }
            else
            {
                _locks.StaticAsyncLockFields.TryGetValue(className, out asyncLockField);
                _locks.StaticReentrancyFields.TryGetValue(className, out lockReentrancyField);
            }
        }

        int? lockReceiverParameterIndex = null;
        if (hasLock && lexicalThisParameterName != null)
        {
            int guestParameter = method.Parameters.FindIndex(parameter => parameter.Name.Lexeme == lexicalThisParameterName);
            if (guestParameter < 0)
                throw new InvalidOperationException("The async guest receiver parameter has not been declared.");
            lockReceiverParameterIndex = guestParameter + (isInstanceMethod ? 1 : 0);
        }

        // Emit stub method body (creates state machine and starts it)
        EmitAsyncStubMethod(
            methodBuilder,
            smBuilder,
            method,
            isInstanceMethod: isInstanceMethod,
            asyncLockField,
            lockReentrancyField,
            functionDCKey: methodDCKey,
            lockReceiverParameterIndex: lockReceiverParameterIndex);

        // Create context for MoveNext emission
        var il = smBuilder.MoveNextMethod.GetILGenerator();
        var ctx = CreateModuleMemberContext(il, smBuilder.MoveNextMethod);
        ctx.IsStrictMode = currentClassName != null
            || _isStrictMode
            || BodyDeclaresUseStrict(method.Body);
        ctx.FieldsField = fieldsField;
        ctx.IsInstanceMethod = isInstanceMethod;
        ctx.IsStaticSuperContext = !isInstanceMethod;
        ctx.AsyncArrowBuilders = _async.ArrowBuilders;
        ctx.AsyncArrowOuterBuilders = _async.ArrowOuterBuilders;
        ctx.AsyncArrowParentBuilders = _async.ArrowParentBuilders;
        ApplyLockDecoratorFields(ctx);
        // ES2022 Private Class Elements support for async methods. currentClassName lets a private
        // method pass its QUALIFIED class name (the ClassRegistry keys private members by it), so
        // nested private member access inside the async body resolves under module compilation.
        ctx.CurrentClassName = currentClassName ?? methodBuilder.DeclaringType?.FullName;
        ctx.CurrentClassBuilder = methodBuilder.DeclaringType as TypeBuilder;
        ApplyClassDefinitionStateMachineContext(ctx, methodBuilder, isInstanceMethod);
        // Entry-point display class for captured top-level variables
        ApplyCapturedTopLevelVariableAccess(ctx);
        ctx.ArrowEntryPointDCFields = _closures.ArrowEntryPointDCFields.Count > 0 ? _closures.ArrowEntryPointDCFields : null;

        // #682: route promoted captures through the method's function display class (shared by the
        // method body and its nested async arrows via this ctx).
        WireAsyncMethodFunctionDC(ctx, smBuilder, methodDCKey);

        // Emit MoveNext body
        // Note: @lock fields are stored directly in the state machine (AsyncLockRefField, LockReentrancyRefField)
        // so the emitter doesn't need external references to the class's lock fields
        var moveNextEmitter = new AsyncMoveNextEmitter(smBuilder, analysis, _types);
        moveNextEmitter.EmitMoveNext(method.Body, ctx, _types.Object, method.Parameters);

        // Emit MoveNext bodies for async arrows. Delegate to the shared EmitAsyncArrowMoveNext (the
        // same path free async functions use) rather than emitting inline. The inline path reused this
        // METHOD's ctx — whose `IL` points at the method's MoveNext, not the arrow's — so any emitter
        // strategy that emits via `ctx.IL` (e.g. Promise.resolve) wrote into the method's IL stream
        // after its `ret`, producing invalid IL (InvalidProgramException for any suspending arrow in an
        // async method). EmitAsyncArrowMoveNext builds a fresh per-arrow ctx whose `IL` is the arrow's,
        // restoring the `ctx.IL == emitter.IL` invariant the strategies rely on, and it propagates the
        // #682 function-DC fields we set on `ctx` above.
        foreach (var arrowInfo in analysis.AsyncArrows)
        {
            if (_async.ArrowBuilders.TryGetValue(arrowInfo.Arrow, out var arrowBuilder))
            {
                // Follow-up to #838: attach this nested arrow's function DC before MoveNext + CreateType.
                AttachAsyncArrowFunctionDC(arrowBuilder, arrowInfo.Arrow);
                EmitAsyncArrowMoveNext(arrowBuilder, arrowInfo.Arrow, ctx);
            }
        }

        // Finalize async arrow state machine types
        foreach (var arrowInfo in analysis.AsyncArrows)
        {
            if (_async.ArrowBuilders.TryGetValue(arrowInfo.Arrow, out var arrowBuilder))
            {
                arrowBuilder.CreateType();
            }
        }

        // Finalize state machine type
        smBuilder.CreateType();
    }

    /// <summary>
    /// Defines state machines for top-level async arrow functions (not inside any async function).
    /// These are standalone async arrows that don't have an outer state machine context.
    /// </summary>
    private void DefineTopLevelAsyncArrows()
    {
        // Find all async arrows that were collected but not processed by DefineAsyncArrowStateMachines
        foreach (var (arrow, captures) in _collectedArrows)
        {
            // Only process async arrows that aren't already handled
            if (!arrow.IsAsync || arrow.IsGenerator || _async.ArrowBuilders.ContainsKey(arrow))
            {
                continue;
            }

            // #721: an async arrow whose enclosing async function/method builds an async state machine
            // is given its real (nested) builder by that machine's phase-6 emission — but only AFTER
            // this earlier pass runs. Free async functions register their arrows before this pass (the
            // ContainsKey check above already skips those); class async methods do not, so a standalone
            // builder defined here would be a dead, never-invoked duplicate of the nested one. Skip an
            // arrow that an enclosing async state machine will claim; an arrow behind a sync arrow/method,
            // or a genuinely top-level one, is not claimed and still needs the standalone builder.
            if (IsClaimedByEnclosingAsyncStateMachine(arrow))
            {
                continue;
            }

            // Analyze this arrow for await points and hoisted locals
            var arrowAnalysis = AnalyzeAsyncArrow(arrow);

            // Create a standalone async arrow builder
            var arrowBuilder = new AsyncArrowStateMachineBuilder(
                _moduleBuilder,
                _types,
                arrow,
                captures,
                _async.ArrowCounter++);
            ConfigureDebugStateMachineOwner(arrowBuilder, _programType, arrowBuilder.StubMethodName);
            ConfigureDebugHoistedBindings(arrowBuilder, arrow.Parameters, arrow.BlockBody, arrowAnalysis.Renames);

            // Define standalone state machine (no outer reference)
            arrowBuilder.DefineStateMachineStandalone(
                arrowAnalysis.AwaitCount,
                arrow.Parameters,
                arrowAnalysis.HoistedLocals,
                GetStandaloneLiveCaptureFields(arrow, captures),
                GetStandaloneStaticCaptureNames(arrow, captures),
                _closures.Analyzer.GetLoopBodyCellCaptures(arrow));

            // Define the stub method
            DefineAsyncArrowStub(arrowBuilder);
            MarkPadsUndefined(arrowBuilder.StubMethod); // #640
            MarkFunctionLength(arrowBuilder.StubMethod, arrow.Parameters);
            MarkFunctionName(arrowBuilder.StubMethod, arrow.RuntimeName ?? arrow.Name?.Lexeme ?? "");
            RegisterStateMachine(
                arrowBuilder.StubMethod,
                arrowBuilder.StateMachineType,
                arrowBuilder.MoveNextMethod,
                EmittedStateMachineKind.Async,
                arrowBuilder.SetStateMachineMethod);

            // Store the builder
            _async.ArrowBuilders[arrow] = arrowBuilder;
        }
    }

    /// <summary>
    /// True when <paramref name="arrow"/> will be given a nested async state machine by an enclosing
    /// async function/method's phase-6 emission (<see cref="DefineAsyncArrowStateMachines"/>), so this
    /// pass must not also create a standalone (dead-duplicate) builder for it (#721). An async function's
    /// state machine claims its async arrow descendants reachable through a chain of <em>async</em>
    /// arrows; a sync arrow (or sync function) on the way up breaks that chain — arrows behind one get
    /// their own standalone builder instead. Walks the enclosing-callable chain to decide.
    /// </summary>
    private bool IsClaimedByEnclosingAsyncStateMachine(Expr.ArrowFunction arrow)
    {
        object? enclosing = _arrowEnclosingCallable.GetValueOrDefault(arrow);
        while (enclosing is Expr.ArrowFunction parentArrow)
        {
            if (!parentArrow.IsAsync || parentArrow.IsGenerator)
                return false; // a sync arrow does not build a state machine to claim descendants
            enclosing = _arrowEnclosingCallable.GetValueOrDefault(parentArrow);
        }
        return enclosing is Stmt.Function { IsAsync: true, IsGenerator: false };
    }

    /// <summary>
    /// Emits MoveNext bodies for top-level async arrows.
    /// </summary>
    private void EmitTopLevelAsyncArrowBodies()
    {
        var savedPath = _modules.CurrentPath;
        foreach (var (arrow, arrowBuilder) in _async.ArrowBuilders)
        {
            // Only process standalone arrows (not nested in async functions)
            if (!arrowBuilder.IsStandalone)
            {
                continue;
            }

            // Follow-up to #838: attach this standalone arrow's function DC (registered in Phase 5)
            // before its MoveNext is emitted (the prologue instantiates it) and before CreateType.
            AttachAsyncArrowFunctionDC(arrowBuilder, arrow);

            if (_arrowToModule.TryGetValue(arrow, out var arrowModule))
            {
                _modules.CurrentPath = NormalizeToEmissionPath(arrowModule);
            }

            // Create IL generator for the arrow's MoveNext
            var il = arrowBuilder.MoveNextMethod.GetILGenerator();

            // Create analysis for this arrow
            var arrowAnalysis = AnalyzeAsyncArrow(arrow);
            var analysis = new AsyncStateAnalyzer.AsyncFunctionAnalysis(
                arrowAnalysis.AwaitCount,
                [], // Await points are regenerated during emission
                arrowAnalysis.HoistedLocals,
                new HashSet<string>(arrow.Parameters.Select(p => p.Name.Lexeme)),
                false, // HasTryCatch - detected during emission
                false, // UsesThis - standalone arrows don't have 'this' binding by default
                [],    // No nested async arrows handled in this pass
                // #766: carry the block-scope shadow renames into the standalone arrow emitter too.
                BlockScopeRenames: arrowAnalysis.Renames,
                // #767: carry the capture-source pivot into the standalone arrow emitter too.
                BlockScopeCaptureRenames: arrowAnalysis.CaptureRenames
            );

            // Determine if this arrow is inside a class (for private field access)
            string? enclosingClassName = null;
            TypeBuilder? enclosingClassBuilder = null;
            if (_async.ArrowEnclosingClassNames.TryGetValue(arrow, out var className))
            {
                // Collection already records the qualified lexical owner.
                enclosingClassName = className;
                _classes.Builders.TryGetValue(enclosingClassName, out enclosingClassBuilder);
            }

            // Create context for MoveNext emission
            var ctx = CreateModuleMemberContext(il, arrowBuilder.MoveNextMethod);
            ctx.IsStrictMode |= _strictArrows.Contains(arrow) || BodyDeclaresUseStrict(arrow.BlockBody);
            if (_arrowToNamespace.TryGetValue(arrow, out var arrowNamespace))
                ctx.CurrentNamespacePath = arrowNamespace;
            ctx.AsyncArrowBuilders = _async.ArrowBuilders;
            ctx.AsyncArrowOuterBuilders = _async.ArrowOuterBuilders;
            ctx.AsyncArrowParentBuilders = _async.ArrowParentBuilders;
            // ES2022 Private Class Elements support
            ctx.CurrentClassName = enclosingClassName;
            ctx.IsStaticSuperContext = _arrowsInStaticClassContext.Contains(arrow);
            ctx.CurrentClassBuilder = enclosingClassBuilder;
            if (ctx.CurrentClassBuilder == null && enclosingClassName != null)
            {
                ctx.CurrentClassExpr = _classExprs.Names.FirstOrDefault(entry => entry.Value == enclosingClassName).Key;
                if (ctx.CurrentClassExpr != null)
                    ctx.CurrentClassBuilder = _classExprs.Builders.GetValueOrDefault(ctx.CurrentClassExpr);
            }
            if (arrowBuilder.StandaloneCaptureFields.ContainsKey(CompilationContext.SuperOwnerCaptureName))
                ctx.ClassDefinitionVariableName = CompilationContext.SuperOwnerCaptureName;
            ctx.HasGuestReceiver = _guestReceiverArrows.Contains(arrow);
            ctx.CapturesConstructorThisCell = _constructorReceiverArrows.Contains(arrow);
            ApplyCapturedTopLevelVariableAccess(ctx);
            // #1222: lets the shadow-capture check distinguish a #1201-lifted binding
            // (home = entry-DC field, must stay live) from a block-scoped shadow
            // (by-value standalone capture) — see TryGetShadowedTopLevelCaptureField.
            ctx.LiftedBlockScopedTopLevelVars = BuildLiftedBlockScopedTopLevelVarsForModule(_modules.CurrentPath);
            ctx.ArrowEntryPointDCFields = _closures.ArrowEntryPointDCFields.Count > 0 ? _closures.ArrowEntryPointDCFields : null;
            // Follow-up to #838: lets this standalone async arrow's MoveNext populate a nested sync
            // arrow's $functionDC from this arrow's OWN DC (EmitCapturingArrowInAsyncArrow).
            ctx.ArrowFunctionDCFields = _closures.ArrowFunctionDCFields.Count > 0 ? _closures.ArrowFunctionDCFields : null;

            // Create arrow-specific emitter
            var arrowEmitter = new AsyncArrowMoveNextEmitter(arrowBuilder, analysis, _types);

            // Get the body statements
            List<Stmt> bodyStatements;
            if (arrow.BlockBody != null)
            {
                bodyStatements = arrow.BlockBody;
            }
            else if (arrow.ExpressionBody != null)
            {
                // Create a synthetic return statement for expression body arrows
                var returnToken = new Token(TokenType.RETURN, "return", null, 0);
                bodyStatements = [new Stmt.Return(returnToken, arrow.ExpressionBody)];
            }
            else
            {
                bodyStatements = [];
            }

            arrowEmitter.EmitMoveNext(bodyStatements, ctx, _types.Object, arrow.Parameters);

            // Finalize the type
            arrowBuilder.CreateType();
        }
        _modules.CurrentPath = savedPath;
    }
}
