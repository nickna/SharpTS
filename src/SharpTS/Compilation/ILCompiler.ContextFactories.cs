using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

/// <summary>
/// Layered CompilationContext factories. Every production emission context is created here;
/// direct <c>new CompilationContext(...)</c> construction outside this file is prohibited
/// (enforced by CompilationContextFactoryTests). Call sites take a factory context and apply
/// short, visible overlays for their scope-specific values.
/// </summary>
/// <remarks>
/// Layering:
/// <list type="bullet">
/// <item><see cref="CreateBaseCompilationContext"/> — compilation-wide invariants only: values
/// assigned identically by every emission context (closure registries, enum tables, runtime,
/// type maps, emitter registries, class registry, ambient strict mode).</item>
/// <item><see cref="CreateModuleMemberContext"/> — base plus the current-module scope
/// (module maps, CurrentModulePath/CurrentNamespacePath) shared by every body emitted inside a
/// module: functions, methods, accessors, constructors, generators, async bodies, arrows.</item>
/// <item><see cref="CreateModuleTopLevelContext"/> — the module/CommonJS init context; the ONLY
/// factory besides <see cref="CreateEntryPointTopLevelContext"/> that sets
/// <c>IsModuleTopLevel = true</c> (#562). Module-top-level state must never leak into function
/// or state-machine contexts.</item>
/// <item><see cref="CreateEntryPointTopLevelContext"/> — the single-file entry-point context
/// (top-level statements; also <c>IsModuleTopLevel = true</c>).</item>
/// <item><c>Apply*</c> helpers — recurring overlay groups (captured top-level variable access,
/// CommonJS resolution, @lock decorator fields, inner-function metadata).</item>
/// </list>
/// </remarks>
public partial class ILCompiler
{
    private readonly Dictionary<List<string>, FieldBuilder> _templateObjectFields =
        new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Creates a CompilationContext carrying only compilation-wide invariants. Scope-sensitive
    /// values (current module/namespace/class, strict-mode overrides, captured-variable maps,
    /// state-machine wiring) are applied by the specialized factories and call-site overlays.
    /// </summary>
    private CompilationContext CreateBaseCompilationContext(ILGenerator il, MethodBase? method = null)
    {
        var ctx = new CompilationContext(il, _typeMapper, _functions.Builders, _classes.Builders,
            NamespaceFieldsForModule(_modules.CurrentPath), NamespaceVarsForModule(_modules.CurrentPath), _types)
        {
            // Closure analysis registries
            ClosureAnalyzer = _closures.Analyzer,
            DebugLexicalCellStorages = _debugLexicalCellStorages,
            ArrowMethods = _closures.ArrowMethods,
            GeneratorExpressions = _closures.GeneratorExpressions,
            ConstArrowBindings = _closures.ConstArrowBindings,
            ArrowBoxedAdapters = _closures.BoxedAdapters,
            DirectCallArrowBindings = _closures.DirectCallArrowBindings,
            StableNativeNumberGeneratorFunctions = _generators.StableNativeNumberFunctions,
            ObjectShapes = _closures.ObjectShapes,
            DisplayClasses = _closures.DisplayClasses,
            DisplayClassFields = _closures.DisplayClassFields,
            DisplayClassConstructors = _closures.DisplayClassConstructors,
            // Function metadata
            FunctionRestParams = _functions.RestParams,
            UnaryAsyncExports = _unaryAsyncExports,
            NumericRestCallMethods = _functions.NumericRestCallMethods,
            NumericRestOffsetMethods = _functions.NumericRestOffsetMethods,
            NumericRest4Companions = _functions.NumericRest4Companions,
            NumberThrowForwarders = _functions.NumberThrowForwarders,
            LiteralNumericRestMethods = _functions.LiteralNumericRestMethods,
            FunctionLengths = _functions.Lengths,
            FunctionNames = _functions.Names,
            FunctionsCapturingArguments = _functions.CapturingArguments,
            MethodsCapturingArguments = _functions.MethodsCapturingArguments,
            TypedPrimitiveInstanceMethodCores =
                _classes.TypedPrimitiveInstanceMethodCores.Count > 0
                    ? _classes.TypedPrimitiveInstanceMethodCores
                    : null,
            RawObservingPrimitiveMethodCores = _rawObservingPrimitiveMethodCores,
            FunctionGenericParameters = _functions.GenericParameters,
            StablePromiseIntrinsics = _async.StablePromiseIntrinsics,
            StableNumericAsyncIdentities = _async.StableNumericAsyncIdentities,
            SuspensionFreePrimitiveAsyncCores =
                _async.StableSuspensionFreePrimitiveCores.Count > 0
                    ? _async.StableSuspensionFreePrimitiveCores
                    : null,
            // Enum tables
            EnumMembers = _enums.Members,
            ConstEnumBindingNames = _enums.ConstBindingNames,
            EnumReverse = _enums.Reverse,
            EnumValueFields = _enums.ValueFields,
            StaticEnumDeclarations = _enums.StaticDeclarations,
            EnumKinds = _enums.Kinds,
            // Compilation-wide services
            Runtime = _runtime,
            TemplateObjectFields = _templateObjectFields,
            ProgramType = _programType,
            NativeClassInitialization = GetNativeClassInitialization(),
            NativeClrAdmission = _nativeClrAdmission,
            NativeSourceTypeNames = _nativeSourceTypeNames,
            NativeClosedFamilies = _nativeClosedFamilies,
            GetStaticReceiverCall = GetOrCreateStaticReceiverCall,
            RuntimeFeatures = _features,
            SingleSourceExecutionPolicy = _singleSourceExecutionPolicy,
            LexicalTdzNames = _lexicalBindingNames,
            StaticDirectEvalStatements = _staticDirectEvalStatements,
            StaticIndirectEvalCalls = _staticIndirectEvalCalls,
            TypeMap = _typeMap,
            CheckedClassNames = _classes.CheckedDeclarationNames,
            ScopedClassNames = _classes.ScopedNames,
            DeadCode = _deadCodeInfo,
            TypeEmitterRegistry = _typeEmitterRegistry,
            BuiltInModuleEmitterRegistry = _builtInModuleEmitterRegistry,
            BuiltInModuleNamespaces = _builtInModuleNamespaces,
            BuiltInModuleMethodBindings = GetCurrentBuiltInMethodBindings(),
            NativeModuleConstructorBindings = _nativeModuleConstructorBindings,
            NativeModuleNamespaceBindings = _nativeModuleNamespaceBindings,
            ImportedNames = _importedNames,
            TopLevelNumericConstantValues = _topLevelNumericConstantValues,
            PromiseArrayBindings = _promiseArrayBindings,
            PromiseObservers = _promiseObservers,
            PublishedPromiseArray = _publishedPromiseArray,
            ClassExprBuilders = _classExprs.Builders,
            ClassExprFactories = _classExprs.Factories,
            ClassExprDefinitionFields = _classExprs.DefinitionFields,
            LexicalSuperElementInitializers = _lexicalSuperElementInitializers,
            RuntimeClassDeclarations = _runtimeClassDeclarations,
            ClassExprStaticMethods = _classExprs.StaticMethods,
            ClassExprCaptureSlots = _classExprs.CaptureSlots,
            ClassExprEnclosingClasses = _classExprs.EnclosingClass,
            DeferredClassDefinitions = _classes.DeferredDefinitions,
            BlockScopedClassBuilders = _classes.BlockScopedBuilders,
            LexicalEnclosingClasses = _classes.LexicalEnclosingClasses,
            ClassRegistry = GetClassRegistry(),
            NewTargetConstructorBodies = _newTargetConstructors,
            DotNetNamespace = _modules.CurrentDotNetNamespace,
            ModuleNames = _modules.Names,
            // Ambient strict mode; bodies with their own "use strict" prologue override this.
            IsStrictMode = _isStrictMode,
            // Symbol emission: null unless this build asked for debug symbols, which is what keeps
            // ordinary builds from paying for any of it.
            CurrentMethod = method,
            DebugScope = CurrentDebugScope,
        };
        ApplyInnerFunctionSupport(ctx);
        if (CanUsePrivateAwait(ctx))
            ctx.ResolvePureAsyncLiteral = ResolvePureAsyncLiteral;
        return ctx;
    }

    /// <summary>
    /// Points the context's <see cref="LocalsManager"/> at the record collecting this method's
    /// named locals and scopes. A no-op unless the build is emitting symbols.
    /// </summary>
    private void AttachLocalSymbols(CompilationContext ctx)
    {
        if (ctx.DebugScope is null || ctx.CurrentMethod is null || ctx.IL is null) return;

        ctx.Locals.SymbolSink = _debugInfo.BeginMethodLocals(ctx.CurrentMethod, ctx.IL);
        MarkNonUserCodeIfLibrary(ctx);
    }

    /// <summary>
    /// Marks a body compiled from the bundled stdlib as non-user code, so Just My Code steps over
    /// it and lands on the next line the user actually wrote.
    /// </summary>
    /// <remarks>
    /// Emitted runtime helpers need no such marking: they carry no debug information at all, which
    /// already makes them non-user code. Stdlib modules are different — they are real TypeScript
    /// compiled alongside the program, so without this they would be as steppable as the user's own
    /// files. The line information is still emitted, so a stack trace through the stdlib remains
    /// readable and stepping in is still possible with Just My Code turned off.
    /// </remarks>
    private void MarkNonUserCodeIfLibrary(CompilationContext ctx)
    {
        if (ctx.DebugScope is not { IsLibrary: true }) return;
        if (!_nonUserCodeMethods.Add(ctx.CurrentMethod!)) return;

        var nonUserCodeCtor =
            typeof(System.Diagnostics.DebuggerNonUserCodeAttribute).GetConstructor(Type.EmptyTypes)!;

        switch (ctx.CurrentMethod)
        {
            case MethodBuilder method:
                method.SetCustomAttribute(nonUserCodeCtor, CustomAttributeEncoder.EmptyBlob);
                break;
            case ConstructorBuilder constructor:
                constructor.SetCustomAttribute(nonUserCodeCtor, CustomAttributeEncoder.EmptyBlob);
                break;
        }
    }

    /// <summary>
    /// Creates the context for a body emitted inside the current module (function, class member,
    /// generator, async body, arrow): base invariants plus module maps and the current
    /// module/namespace scope. Does NOT set IsModuleTopLevel — declarations in these bodies are
    /// locals, never module-level bindings.
    /// </summary>
    private CompilationContext CreateModuleMemberContext(ILGenerator il, MethodBase? method = null)
    {
        var ctx = CreateBaseCompilationContext(il, method);
        ApplyModuleMaps(ctx);
        ctx.CurrentModulePath = _modules.CurrentPath;
        ctx.CurrentNamespacePath = _currentNamespacePath;
        // Every member body, including guest method-value adapters, shares its
        // enclosing module's CommonJS bindings and require resolution.
        ApplyCommonJsModuleAccess(ctx);
        ctx.AsyncArrowBuilders = _async.ArrowBuilders.Count > 0 ? _async.ArrowBuilders : null;
        ctx.AsyncArrowOuterBuilders = _async.ArrowOuterBuilders;
        ctx.AsyncArrowParentBuilders = _async.ArrowParentBuilders;
        ApplyCapturedTopLevelVariableAccess(ctx, memberBodyExports: true);
        ctx.ArrowEntryPointDCFields = _closures.ArrowEntryPointDCFields.Count > 0 ? _closures.ArrowEntryPointDCFields : null;
        AttachLocalSymbols(ctx);
        return ctx;
    }

    private void ApplyClassDefinitionStateMachineContext(CompilationContext ctx, MethodBuilder method, bool isInstance)
    {
        ApplyPrivateMethodValueContext(ctx, method);
        ApplyDeclarationMethodValueContext(ctx, method);
        if (_classExprs.DefinitionMethods.TryGetValue(method, out var owner))
        {
            ctx.CurrentClassExpr = owner.Expression;
            ctx.CurrentClassBuilder = _classExprs.Builders[owner.Expression];
            ctx.ClassDefinitionOwnerField = owner.Definition;
            ctx.IsStaticSuperContext = owner.IsStatic;
            ctx.GuestThisVariableName = CompilationContext.ThisParameterName;
            foreach (var parameter in owner.Expression.TypeParams ?? [])
                ctx.GenericTypeParameters[parameter.Name.Lexeme] = _types.Object;
        }
        else
        {
            ctx.CurrentClassExpr = _classExprs.Builders.FirstOrDefault(entry => ReferenceEquals(entry.Value, method.DeclaringType)).Key;
        }
        if (ctx.CurrentClassExpr != null)
            ctx.ArrowFunctionDCFields = _closures.ArrowFunctionDCFields.Count > 0 ? _closures.ArrowFunctionDCFields : null;
        if (ctx.CurrentClassExpr != null && !isInstance)
            ctx.ClassDefinitionVariableName = "__classDefinition";
    }

    /// <summary>
    /// Creates the context that emits a module's (ESM or CommonJS) top-level statements.
    /// </summary>
    private CompilationContext CreateModuleTopLevelContext(ILGenerator il, MethodBase? method = null)
    {
        var ctx = CreateBaseCompilationContext(il, method);
        ApplyModuleMaps(ctx);
        ApplyCapturedTopLevelVariableAccess(ctx, memberBodyExports: false);
        ctx.LiftedBlockScopedTopLevelVars = BuildLiftedBlockScopedTopLevelVarsForModule(_modules.CurrentPath);
        ctx.ArrowEntryPointDCFields = _closures.ArrowEntryPointDCFields.Count > 0 ? _closures.ArrowEntryPointDCFields : null;
        ctx.AsyncArrowBuilders = _async.ArrowBuilders.Count > 0 ? _async.ArrowBuilders : null;
        ctx.AsyncArrowOuterBuilders = _async.ArrowOuterBuilders;
        ctx.AsyncArrowParentBuilders = _async.ArrowParentBuilders;
        ctx.ExportAssignmentClasses = _modules.ExportAssignmentClasses;
        ctx.ExportedClasses = _modules.ExportedClasses;
        ctx.DefaultExportClasses = _modules.DefaultExportClasses;
        // This context emits the module/script top-level statements, so var/let/const
        // declarations here are genuine module-level bindings (#562).
        ctx.IsModuleTopLevel = true;
        AttachLocalSymbols(ctx);
        return ctx;
    }

    /// <summary>
    /// Creates the context that emits the single-file entry point's top-level statements
    /// (and its CommonJS variant). Like <see cref="CreateModuleTopLevelContext"/> this sets
    /// IsModuleTopLevel (#562), but carries entry-point display-class construction state and
    /// class-expression lowering maps instead of per-module export tables.
    /// </summary>
    private CompilationContext CreateEntryPointTopLevelContext(ILGenerator il, MethodBase? method = null)
    {
        var ctx = CreateBaseCompilationContext(il, method);
        ApplyCapturedTopLevelVariableAccess(ctx, memberBodyExports: false);
        ctx.LiftedBlockScopedTopLevelVars = BuildLiftedBlockScopedTopLevelVarsForModule(_modules.CurrentPath);
        ctx.ArrowEntryPointDCFields = _closures.ArrowEntryPointDCFields.Count > 0 ? _closures.ArrowEntryPointDCFields : null;
        ctx.FunctionOverloads = _functions.Overloads;
        ctx.AsyncArrowBuilders = _async.ArrowBuilders.Count > 0 ? _async.ArrowBuilders : null;
        // Class expression support
        ctx.VarToClassExpr = _classExprs.VarToClassExpr;
        ctx.ClassExprStaticFields = _classExprs.StaticFields;
        ctx.ClassExprStaticMethods = _classExprs.StaticMethods;
        ctx.ClassExprConstructors = _classExprs.Constructors;
        ctx.ClassGenericParameters = _classes.GenericParameters;
        ctx.ClassExprSuperclass = _classExprs.Superclass;
        ctx.UnionGenerator = _unionGenerator;
        // Entry-point display class for captured top-level variables
        ctx.EntryPointDisplayClass = _closures.EntryPointDisplayClass;
        ctx.EntryPointDisplayClassCtor = _closures.EntryPointDisplayClassCtor;
        // Top-level statements run here: var/let/const are module-level bindings (#562).
        ctx.IsModuleTopLevel = true;
        // The single-file entry point has classic-script global semantics.
        ctx.IsScriptTopLevel = true;
        AttachLocalSymbols(ctx);
        return ctx;
    }

    /// <summary>
    /// Creates the context for a nested async arrow's MoveNext, inheriting scope from the parent
    /// state machine's context rather than from compiler state (the parent may itself be a
    /// state-machine context whose maps were already scoped).
    /// </summary>
    private CompilationContext CreateNestedAsyncArrowContext(ILGenerator il, CompilationContext parentCtx, MethodBase? method = null)
    {
        return new CompilationContext(il, parentCtx.TypeMapper, parentCtx.Functions, parentCtx.Classes, parentCtx.NamespaceFields, parentCtx.NamespaceVarFields, parentCtx.Types)
        {
            Runtime = parentCtx.Runtime,
            ProgramType = parentCtx.ProgramType,
            TemplateObjectFields = parentCtx.TemplateObjectFields,
            GetStaticReceiverCall = parentCtx.GetStaticReceiverCall,
            RuntimeFeatures = parentCtx.RuntimeFeatures,
            SingleSourceExecutionPolicy = parentCtx.SingleSourceExecutionPolicy,
            StaticDirectEvalStatements = parentCtx.StaticDirectEvalStatements,
            ClosureAnalyzer = parentCtx.ClosureAnalyzer,
            DebugLexicalCellStorages = parentCtx.DebugLexicalCellStorages,
            ArrowMethods = parentCtx.ArrowMethods,
            GeneratorExpressions = parentCtx.GeneratorExpressions,
            LexicalTdzNames = parentCtx.LexicalTdzNames,
            ConstArrowBindings = parentCtx.ConstArrowBindings,
            ArrowBoxedAdapters = parentCtx.ArrowBoxedAdapters,
            DirectCallArrowBindings = parentCtx.DirectCallArrowBindings,
            StableNativeNumberGeneratorFunctions = parentCtx.StableNativeNumberGeneratorFunctions,
            DisplayClasses = parentCtx.DisplayClasses,
            DisplayClassFields = parentCtx.DisplayClassFields,
            DisplayClassConstructors = parentCtx.DisplayClassConstructors,
            EnumMembers = parentCtx.EnumMembers,
            ConstEnumBindingNames = parentCtx.ConstEnumBindingNames,
            EnumReverse = parentCtx.EnumReverse,
            EnumValueFields = parentCtx.EnumValueFields,
            StaticEnumDeclarations = parentCtx.StaticEnumDeclarations,
            EnumKinds = parentCtx.EnumKinds,
            TopLevelStaticVars = parentCtx.TopLevelStaticVars,
            TopLevelNumericConstantValues = parentCtx.TopLevelNumericConstantValues,
            PromiseArrayBindings = parentCtx.PromiseArrayBindings,
            PromiseObservers = parentCtx.PromiseObservers,
            PublishedPromiseArray = parentCtx.PublishedPromiseArray,
            FunctionRestParams = parentCtx.FunctionRestParams,
            UnaryAsyncExports = parentCtx.UnaryAsyncExports,
            NumericRestCallMethods = parentCtx.NumericRestCallMethods,
            NumericRestOffsetMethods = parentCtx.NumericRestOffsetMethods,
            NumericRest4Companions = parentCtx.NumericRest4Companions,
            NumberThrowForwarders = parentCtx.NumberThrowForwarders,
            LiteralNumericRestMethods = parentCtx.LiteralNumericRestMethods,
            FunctionLengths = parentCtx.FunctionLengths,
            FunctionNames = parentCtx.FunctionNames,
            FunctionGenericParameters = parentCtx.FunctionGenericParameters,
            NativeClassInitialization = parentCtx.NativeClassInitialization,
            NativeClrAdmission = parentCtx.NativeClrAdmission,
            NativeSourceTypeNames = parentCtx.NativeSourceTypeNames,
            NativeClosedFamilies = parentCtx.NativeClosedFamilies,
            TypeMap = parentCtx.TypeMap,
            CheckedClassNames = parentCtx.CheckedClassNames,
            ScopedClassNames = parentCtx.ScopedClassNames,
            DeadCode = parentCtx.DeadCode,
            AsyncMethods = null,
            AsyncArrowBuilders = _async.ArrowBuilders,
            AsyncArrowOuterBuilders = _async.ArrowOuterBuilders,
            AsyncArrowParentBuilders = _async.ArrowParentBuilders,
            // Inherit module support from parent context
            CurrentModulePath = parentCtx.CurrentModulePath,
            CurrentNamespacePath = parentCtx.CurrentNamespacePath,
            ModuleNames = parentCtx.ModuleNames,
            ClassToModule = parentCtx.ClassToModule,
            FunctionToModule = parentCtx.FunctionToModule,
            EnumToModule = parentCtx.EnumToModule,
            TypeEmitterRegistry = parentCtx.TypeEmitterRegistry,
            ClassExprBuilders = parentCtx.ClassExprBuilders,
            ClassExprFactories = parentCtx.ClassExprFactories,
            ClassExprDefinitionFields = parentCtx.ClassExprDefinitionFields,
            LexicalSuperElementInitializers = parentCtx.LexicalSuperElementInitializers,
            RuntimeClassDeclarations = parentCtx.RuntimeClassDeclarations,
            ClassExprCaptureSlots = parentCtx.ClassExprCaptureSlots,
            ClassExprEnclosingClasses = parentCtx.ClassExprEnclosingClasses,
            BlockScopedClassBuilders = parentCtx.BlockScopedClassBuilders,
            DeferredClassDefinitions = parentCtx.DeferredClassDefinitions,
            IsStrictMode = parentCtx.IsStrictMode,
            // ES2022 Private Class Elements support - inherit from parent context
            LexicalEnclosingClasses = parentCtx.LexicalEnclosingClasses,
            CurrentClassName = parentCtx.CurrentClassName,
            IsStaticSuperContext = parentCtx.IsStaticSuperContext,
            CurrentClassExpr = parentCtx.CurrentClassExpr,
            EnclosingClassNames = parentCtx.EnclosingClassNames,
            CurrentClassBuilder = parentCtx.CurrentClassBuilder,
            HasGuestReceiver = parentCtx.HasGuestReceiver,
            // Registry services
            ClassRegistry = parentCtx.ClassRegistry,
            // Entry-point display class for captured top-level variables
            EntryPointDisplayClassFields = parentCtx.EntryPointDisplayClassFields,
            CapturedTopLevelVars = parentCtx.CapturedTopLevelVars,
            EntryPointDisplayClassStaticField = parentCtx.EntryPointDisplayClassStaticField,
            ArrowEntryPointDCFields = _closures.ArrowEntryPointDCFields.Count > 0 ? _closures.ArrowEntryPointDCFields : null,
            TopLevelLexicalInitFields = parentCtx.TopLevelLexicalInitFields,
            // Captured locals promoted into the enclosing function's display class (#625): the
            // arrow reads/writes them through `outer.functionDC.field` rather than mutating the
            // boxed value-type state machine in place (unverifiable). Only fields the function
            // actually placed in its DC are listed here, so a name present means "route via DC".
            FunctionDisplayClassFields = parentCtx.FunctionDisplayClassFields,
            OuterFunctionDCField = parentCtx.OuterFunctionDCField,
            // Follow-up to #838: lets this nested async arrow's MoveNext populate a nested sync arrow's
            // $functionDC from this arrow's OWN DC (EmitCapturingArrowInAsyncArrow).
            ArrowFunctionDCFields = _closures.ArrowFunctionDCFields.Count > 0 ? _closures.ArrowFunctionDCFields : null,
            CurrentMethod = method,
            DebugScope = parentCtx.DebugScope,
        };
    }

    /// <summary>
    /// Creates the context used to emit an overload's forwarding body. Default
    /// initializers execute in the function's surrounding lexical environment,
    /// so they need the same module/global/capture resolution as the full body.
    /// </summary>
    private CompilationContext CreateOverloadDefaultsContext(ILGenerator il, bool isStrict)
    {
        var ctx = CreateModuleMemberContext(il);
        ApplyCapturedTopLevelVariableAccess(ctx);
        ApplyCommonJsModuleAccess(ctx);
        ctx.FunctionOverloads = _functions.Overloads;
        ctx.AsyncArrowBuilders = _async.ArrowBuilders.Count > 0
            ? _async.ArrowBuilders
            : null;
        ctx.UnionGenerator = _unionGenerator;
        ctx.IsStrictMode = isStrict;
        return ctx;
    }

    /// <summary>
    /// Creates the shared definition-phase context (module name resolution). NOT an emission
    /// context: it has no ILGenerator, and ClassRegistry is intentionally not set — the
    /// definition phase uses the raw dictionaries.
    /// </summary>
    private CompilationContext CreateDefinitionPhaseContext()
    {
        return new CompilationContext(null!, _typeMapper, _functions.Builders, _classes.Builders, _namespaceFields, _namespaceVarFields, _types)
        {
            ClassToModule = _modules.ClassToModule,
            CheckedClassNames = _classes.CheckedDeclarationNames,
            ScopedClassNames = _classes.ScopedNames,
            FunctionToModule = _modules.FunctionToModule,
            EnumToModule = _modules.EnumToModule,
            SingleSourceExecutionPolicy = _singleSourceExecutionPolicy,
            IsStrictMode = _isStrictMode
        };
    }

    /// <summary>Applies the compilation's definition→module maps.</summary>
    private void ApplyModuleMaps(CompilationContext ctx)
    {
        ctx.ModuleNamespaceMethods = _moduleGetNamespaceMethods;
        ctx.ClassToModule = _modules.ClassToModule;
        ctx.FunctionToModule = _modules.FunctionToModule;
        ctx.EnumToModule = _modules.EnumToModule;
    }

    /// <summary>
    /// Applies module-level variable access: the current module's top-level static var map, the
    /// captured-top-level-var set, and the entry-point display-class field map/static field.
    /// <paramref name="memberBodyExports"/> selects the member-body variant of the static-var
    /// map, which augments it with this module's ESM export fields so bare identifiers inside
    /// functions, arrows, state machines, and class bodies resolve to live module exports.
    /// </summary>
    private void ApplyCapturedTopLevelVariableAccess(CompilationContext ctx, bool memberBodyExports = true)
    {
        ctx.TopLevelStaticVars = memberBodyExports
            ? BuildModuleMemberTopLevelStaticVarsForModule(_modules.CurrentPath)
            : BuildTopLevelStaticVarsForModule(_modules.CurrentPath);
        ctx.CapturedTopLevelVars = BuildCapturedTopLevelVarsForModule(_modules.CurrentPath);
        ctx.EntryPointDisplayClassFields = BuildEntryPointDisplayClassFieldsForModule(_modules.CurrentPath);
        ctx.TopLevelLexicalInitFields = BuildTopLevelLexicalInitFieldsForModule(_modules.CurrentPath);
        ctx.EntryPointDisplayClassStaticField = _closures.EntryPointDisplayClassStaticField;
    }

    /// <summary>
    /// Applies CJS/ESM resolution state so `exports`, `module.exports`, and `require(...)` work
    /// inside bodies nested in a CJS module.
    /// </summary>
    private void ApplyCommonJsModuleAccess(CompilationContext ctx)
    {
        ctx.ModuleResolver = _modules.Resolver;
        ctx.ModuleExportFields = _modules.ExportFields;
        ctx.ModuleNamespaceMethods = _moduleGetNamespaceMethods;
        ctx.ModuleInitMethods = _modules.InitMethods;
        ctx.ModuleImportFields = _modules.ImportFields;
        ctx.ModuleTypes = _modules.Types;
        ctx.CommonJsExportFields = _modules.CommonJsExportFields;
        ctx.CommonJsGetExportsMethods = _modules.CommonJsGetExportsMethods;
        ctx.CurrentCjsExportsField = _modules.CurrentPath != null
            && _modules.CommonJsExportFields.TryGetValue(_modules.CurrentPath, out var cjsExports)
            ? cjsExports
            : null;
    }

    /// <summary>Applies @lock decorator lock/reentrancy field maps.</summary>
    private void ApplyLockDecoratorFields(CompilationContext ctx)
    {
        ctx.SyncLockFields = _locks.SyncLockFields;
        ctx.AsyncLockFields = _locks.AsyncLockFields;
        ctx.LockReentrancyFields = _locks.ReentrancyFields;
        ctx.StaticSyncLockFields = _locks.StaticSyncLockFields;
        ctx.StaticAsyncLockFields = _locks.StaticAsyncLockFields;
        ctx.StaticLockReentrancyFields = _locks.StaticReentrancyFields;
    }

    /// <summary>
    /// Applies inner-function metadata — required for any `function X() {}` declared inside the
    /// body being emitted to be reachable from sibling statements.
    /// </summary>
    private void ApplyInnerFunctionSupport(CompilationContext ctx)
    {
        ctx.EmitBlockScopedInnerFunction ??= EmitBlockScopedInnerFunctionDeclaration;
        ctx.EmitLexicalFunctionHoisting ??= EmitInnerFunctionHoisting;
        ctx.PredeclareCapturedLexicalLocals ??= PredeclareCapturedLexicalLocals;
        ctx.InnerFunctionMethods = _innerFunctionMethods;
        ctx.InnerFunctionDisplayClasses = _innerFunctionDisplayClasses;
        ctx.InnerFunctionDCFields = _innerFunctionDCFields;
        ctx.InnerFunctionDCCtors = _innerFunctionDCCtors;
        ctx.InnerFunctionEntryPointDCFields = _innerFunctionEntryPointDCFields;
        ctx.InnerFunctionFunctionDCFields = _innerFunctionFunctionDCFields;
    }
}
