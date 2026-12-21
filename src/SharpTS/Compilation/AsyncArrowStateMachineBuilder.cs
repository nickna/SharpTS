using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

/// <summary>
/// Builds a state machine struct for an async arrow function.
/// Similar to AsyncStateMachineBuilder but includes a reference to the outer
/// state machine for by-reference capture semantics.
/// </summary>
public class AsyncArrowStateMachineBuilder : AsyncBuilderBase
{
    private readonly ModuleBuilder _moduleBuilder;
    private readonly TypeProvider _types;
    private TypeBuilder _stateMachineType = null!;
    private int _counter;

    // The async arrow this builder is for
    public Expr.ArrowFunction Arrow { get; }

    // The type being built
    public override TypeBuilder StateMachineType => _stateMachineType;

    internal string StubMethodName => $"<>AsyncArrow_{_counter}_Stub";
    protected override TypeProvider Types => _types;

    // Whether this is a standalone (top-level) async arrow without an outer async function
    public bool IsStandalone { get; private set; }

    // Reference to outer state machine (for by-reference capture) - null for standalone arrows
    public FieldBuilder? OuterStateMachineField { get; private set; }
    public Type? OuterStateMachineType { get; private set; }

    // For nested arrows: the parent arrow's outer state machine info (for transitive captures)
    public FieldBuilder? ParentOuterStateMachineField { get; set; }
    public Type? GrandparentStateMachineType { get; set; }

    // Self-boxed field for sharing this state machine with nested async arrows
    public FieldBuilder? SelfBoxedField { get; private set; }

    // Dynamic `this` field for an async function expression or lowered declaration (HasOwnThis).
    // Unlike a true arrow (lexical this), its `this` is bound at call time via
    // fn.call/apply/bind, so it lives in its own field populated by the stub from
    // the thread-local — not in a lexical capture field. Null for true arrows.
    public FieldBuilder? OwnThisField { get; private set; }
    internal string? PrivateSelfName => Arrow.Name?.Lexeme;
    internal FieldBuilder? PrivateSelfField { get; private set; }
    internal bool PrivateSelfHasOwnShadow { get; }

    internal AsyncArrowStorageAccess? LexicalThisStorage { get; set; }

    // Core state machine fields
    public FieldBuilder StateField { get; private set; } = null!;
    public FieldBuilder BuilderField { get; private set; } = null!;

    // Awaiter fields (one per await point in the arrow)
    public Dictionary<int, FieldBuilder> AwaiterFields { get; } = [];

    // Parameter fields (arrow parameters need to be hoisted to the state machine)
    public Dictionary<string, FieldBuilder> ParameterFields { get; } = [];

    // Parameter names in order (for stub method parameter mapping)
    public List<string> ParameterOrder { get; } = [];

    // Local variable fields hoisted for this arrow's own awaits
    public Dictionary<string, FieldBuilder> LocalFields { get; } = [];

    // Maps captured var names to their fields in the outer state machine
    public Dictionary<string, FieldBuilder> CapturedFieldMap { get; } = [];

    // For standalone arrows: fields in this state machine for captured variables
    // (similar to display class fields for non-async closures)
    public Dictionary<string, FieldBuilder> StandaloneCaptureFields { get; } = [];

    // Captures whose slot holds the enclosing display-class reference rather
    // than a value snapshot. The mapped field is the actual binding's storage.
    public Dictionary<string, FieldBuilder> StandaloneLiveCaptureFields { get; } = [];

    // Selected lexical captures hold the original shared box, not a snapshot
    // or a function display-class carrier. Keep exact declaration identity.
    internal Dictionary<string, Token> StandaloneCellCaptureDeclarations { get; } = [];

    // For nested arrows: captures that require accessing through outer's outer reference
    // These are variables from a grandparent that the parent arrow also captured
    public HashSet<string> TransitiveCaptures { get; } = [];

    // The captures this arrow needs from outer scope
    public HashSet<string> Captures { get; }

    // Follow-up to #838: the <>__functionDC field holding this async arrow's own reference-type function
    // display class, shared with a nested SYNC arrow that writes one of the arrow's captured locals. Null
    // unless RegisterAsyncArrowFunctionDisplayClasses registered a DC for this arrow. The ctor is stored so
    // the stub can instantiate it once on entry.
    public FieldBuilder? FunctionDCField { get; private set; }
    public ConstructorBuilder? FunctionDCCtor { get; private set; }
    // The DC's (storage name → field) map, so this arrow's own MoveNext routes a DC-resident local's
    // read/write through `this.<>__functionDC.field`. Kept on the builder rather than the context so it
    // never collides with the OuterFunctionDCField relay's use of ctx.FunctionDisplayClassFields.
    public Dictionary<string, FieldBuilder> FunctionDCFieldMap { get; } = [];

    // Lowered declarations can capture a lexical binding before its initializer.
    // These compiler-only paths retain its exact owner's authoritative DC field.
    internal Dictionary<string, AsyncArrowStorageAccess> CapturedLiveStorage { get; } = [];

    // These are references to existing authoritative display classes, rather than value copies.
    internal Dictionary<string, (FieldBuilder Holder, FieldBuilder Field)> DebugCapturedBindings { get; } = [];
    private readonly List<(FieldBuilder Source, FieldBuilder Target)> _debugCaptureLinks = [];
    private readonly HashSet<string> _debugCapturedValues = [];

    internal void DefineDebugCapturedValue(string sourceName, FieldBuilder sourceField)
    {
        if (DebugSymbols is null || IsStandalone || DebugCapturedBindings.ContainsKey(sourceName)
            || !_debugCapturedValues.Add(sourceName)) return;
        FieldBuilder target = _stateMachineType.DefineField(
            DebugSymbols.AddCapturedValueField(sourceName), sourceField.FieldType, FieldAttributes.Public);
        _debugCaptureLinks.Add((sourceField, target));
    }

    internal void DefineDebugCaptureReference(FieldBuilder sourceHolder,
        IReadOnlyDictionary<string, FieldBuilder> sourceFields,
        IReadOnlyDictionary<string, string>? captureRenames = null)
    {
        if (DebugSymbols is null || IsStandalone) return;
        var captures = Captures.Where(name => !DebugCapturedBindings.ContainsKey(name))
            .Select(name => (Name: name, Storage: captureRenames?.GetValueOrDefault(name) ?? name))
            .Where(capture => sourceFields.ContainsKey(capture.Storage)).ToArray();
        if (captures.Length == 0) return;
        FieldBuilder holder = _stateMachineType.DefineField(DebugDisplayClassName(), sourceHolder.FieldType, FieldAttributes.Public);
        _debugCaptureLinks.Add((sourceHolder, holder));
        foreach (var capture in captures)
        {
            FieldBuilder field = sourceFields[capture.Storage];
            DebugSymbols.ImportCapturedField(field);
            DebugCapturedBindings[capture.Name] = (holder, field);
        }
    }

    internal void EmitDebugCaptureReferences(ILGenerator il)
    {
        foreach (var (source, target) in _debugCaptureLinks)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, OuterStateMachineField!);
            il.Emit(OpCodes.Unbox, OuterStateMachineType!);
            il.Emit(OpCodes.Ldfld, source);
            il.Emit(OpCodes.Stfld, target);
        }
    }

    // Methods
    public MethodBuilder MoveNextMethod { get; private set; } = null!;
    public MethodBuilder SetStateMachineMethod { get; private set; } = null!;

    // The stub method that returns Task<object>
    public MethodBuilder StubMethod { get; private set; } = null!;

    // BuilderType and AwaiterType live in AsyncBuilderBase (#1125).

    public AsyncArrowStateMachineBuilder(
        ModuleBuilder moduleBuilder,
        TypeProvider types,
        Expr.ArrowFunction arrow,
        HashSet<string> captures,
        int counter = 0)
    {
        _moduleBuilder = moduleBuilder;
        _types = types;
        Arrow = arrow;
        PrivateSelfHasOwnShadow = PrivateSelfName is { } privateName
            && LocalBindingCollector.Collect(arrow.Parameters, arrow.BlockBody ?? [], selfName: null)
                .Contains(privateName);
        Captures = new HashSet<string>(captures);
        if (PrivateSelfName is { } selfName)
            Captures.Remove(selfName);
        _counter = counter;
        BuilderType = _types.AsyncTaskMethodBuilderOfObject;
        AwaiterType = _types.TaskAwaiterOfObject;
    }

    /// <summary>
    /// Defines the complete state machine struct type with all fields and method stubs.
    /// </summary>
    /// <param name="outerStateMachineType">The outer async function's state machine type</param>
    /// <param name="outerHoistedFields">Fields in the outer state machine that we can capture from</param>
    /// <param name="awaitCount">Number of await points in this arrow</param>
    /// <param name="arrowParameters">Parameters of this arrow function</param>
    /// <param name="hoistedLocals">Local variables that need hoisting for this arrow's awaits</param>
    /// <param name="transitiveCaptures">Names of variables that parent arrow captured from its outer (need extra indirection)</param>
    /// <param name="parentOuterField">Parent arrow's outer reference field (for transitive captures)</param>
    /// <param name="grandparentType">Type of grandparent state machine (for transitive captures)</param>
    /// <param name="hasNestedAsyncArrows">True if this arrow contains nested async arrows</param>
    public void DefineStateMachine(
        Type outerStateMachineType,
        Dictionary<string, FieldBuilder> outerHoistedFields,
        int awaitCount,
        List<Stmt.Parameter> arrowParameters,
        HashSet<string> hoistedLocals,
        HashSet<string>? transitiveCaptures = null,
        FieldBuilder? parentOuterField = null,
        Type? grandparentType = null,
        bool hasNestedAsyncArrows = false)
    {
        OuterStateMachineType = outerStateMachineType;
        ParentOuterStateMachineField = parentOuterField;
        GrandparentStateMachineType = grandparentType;

        // Define the state machine struct
        _stateMachineType = DefineStateMachineType(_moduleBuilder,
            $"<>c__AsyncArrow_{_counter}",
            _counter,
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.ValueType,
            [_types.IAsyncStateMachine]
        );

        // Add outer reference field (stores reference to outer state machine)
        // We use object type and cast as needed, since the outer type might not be created yet
        OuterStateMachineField = _stateMachineType.DefineField(
            DebugScaffoldingName("<>__outer"),
            _types.Object,
            FieldAttributes.Public
        );

        // Add self-boxed field if this arrow has nested async arrows
        if (hasNestedAsyncArrows)
        {
            SelfBoxedField = _stateMachineType.DefineField(
                DebugScaffoldingName("<>__selfBoxed"),
                _types.Object,
                FieldAttributes.Public
            );
        }

        // Map captures to outer fields and track transitive captures
        foreach (var capture in Captures)
        {
            if (capture != "this" && outerHoistedFields.TryGetValue(capture, out var field))
            {
                CapturedFieldMap[capture] = field;
                // Mark as transitive if it's in the parent's captured fields (not its own locals/params)
                if (transitiveCaptures?.Contains(capture) == true)
                {
                    TransitiveCaptures.Add(capture);
                }
            }
        }

        // Define core fields
        StateField = _stateMachineType.DefineField(
            "<>1__state",
            _types.Int32,
            FieldAttributes.Public
        );

        BuilderField = _stateMachineType.DefineField(
            "<>t__builder",
            BuilderType,
            FieldAttributes.Public
        );

        DefineOwnVariableFields(arrowParameters, hoistedLocals);

        // Define awaiter fields
        for (int i = 0; i < awaitCount; i++)
        {
            var field = _stateMachineType.DefineField(
                $"<>u__{i + 1}",
                AwaiterType,
                FieldAttributes.Private
            );
            AwaiterFields[i] = field;
        }

        // Define the IAsyncStateMachine methods
        DefineMoveNextMethod();
        DefineSetStateMachineMethod();
    }

    /// <summary>
    /// Defines a standalone state machine for top-level async arrows (not inside async functions).
    /// These don't have an outer state machine reference.
    /// </summary>
    /// <param name="awaitCount">Number of await points in this arrow</param>
    /// <param name="arrowParameters">Parameters of this arrow function</param>
    /// <param name="hoistedLocals">Local variables that need hoisting for this arrow's awaits</param>
    public void DefineStateMachineStandalone(
        int awaitCount,
        List<Stmt.Parameter> arrowParameters,
        HashSet<string> hoistedLocals,
        IReadOnlyDictionary<string, FieldBuilder>? liveCaptures = null,
        IReadOnlySet<string>? staticCaptures = null,
        IReadOnlyDictionary<string, Token>? cellCaptures = null)
    {
        IsStandalone = true;
        OuterStateMachineType = null;
        OuterStateMachineField = null;

        // Define the state machine struct
        _stateMachineType = DefineStateMachineType(_moduleBuilder,
            $"<>c__AsyncArrow_{_counter}",
            _counter,
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.ValueType,
            [_types.IAsyncStateMachine]
        );

        // No outer reference field for standalone arrows. A nested async-arrow expression inside a
        // standalone arrow is emitted as an independent TSFunction over its own stub (see
        // EmitNestedAsyncArrow), so no self-boxed field is needed here. (#615)

        // Define core fields
        StateField = _stateMachineType.DefineField(
            "<>1__state",
            _types.Int32,
            FieldAttributes.Public
        );

        BuilderField = _stateMachineType.DefineField(
            "<>t__builder",
            BuilderType,
            FieldAttributes.Public
        );

        DefineOwnVariableFields(arrowParameters, hoistedLocals);

        // Capture slots carry a live display-class reference where one exists;
        // remaining values keep the existing snapshot path.
        foreach (var captureName in Captures)
        {
            // Skip parameters and hoisted locals (already have fields)
            if (ParameterFields.ContainsKey(captureName) || LocalFields.ContainsKey(captureName))
                continue;

            // MoveNext resolves module bindings through their shared static storage.
            // Capturing the environment must not read a lexical binding before its initializer.
            if (staticCaptures?.Contains(captureName) == true
                && cellCaptures?.ContainsKey(captureName) != true
                && liveCaptures?.ContainsKey(captureName) != true)
            {
                // Preserve hidden debug scaffolding without reading the module binding
                // or adding it to the function's creation-time capture payload.
                if (DebugSymbols is not null)
                    _stateMachineType.DefineField(DebugScaffoldingName($"<>captured_{captureName}"),
                        _types.Object, FieldAttributes.Public);
                continue;
            }

            Type captureType = _types.Object;
            if (cellCaptures?.TryGetValue(captureName, out var declaration) == true)
            {
                // Record only fields actually created after own parameters and
                // locals were excluded; their same-spelled bindings stay own.
                StandaloneCellCaptureDeclarations[captureName] = declaration;
                captureType = DebugLexicalCellStorages?.GetValueOrDefault(declaration)?.ReferenceType
                    ?? _types.StrongBoxOfObject;
            }
            else if (liveCaptures?.TryGetValue(captureName, out var liveField) == true)
            {
                StandaloneLiveCaptureFields[captureName] = liveField;
                captureType = liveField.DeclaringType!;
            }
            string fieldName = $"<>captured_{captureName}";
            if (DebugSymbols is not null)
            {
                if (StandaloneCellCaptureDeclarations.TryGetValue(captureName, out var sourceDeclaration)
                    && DebugLexicalCellStorages?.GetValueOrDefault(sourceDeclaration) is { DebugOwner: not null } cellStorage)
                {
                    fieldName = DebugDisplayClassName();
                    DebugSymbols.ImportCapturedField((FieldBuilder)cellStorage.ValueField);
                }
                else if (StandaloneLiveCaptureFields.TryGetValue(captureName, out var sourceField))
                {
                    fieldName = DebugDisplayClassName();
                    DebugSymbols.ImportCapturedField(sourceField);
                }
                else
                    fieldName = captureName == "this" ? "<>4__this" : DebugSymbols.AddCapturedValueField(captureName);
            }
            var field = _stateMachineType.DefineField(
                fieldName,
                captureType,
                FieldAttributes.Public
            );
            StandaloneCaptureFields[captureName] = field;
        }

        // Define awaiter fields
        for (int i = 0; i < awaitCount; i++)
        {
            var field = _stateMachineType.DefineField(
                $"<>u__{i + 1}",
                AwaiterType,
                FieldAttributes.Private
            );
            AwaiterFields[i] = field;
        }

        // Define the IAsyncStateMachine methods
        DefineMoveNextMethod();
        DefineSetStateMachineMethod();
    }

    /// <summary>
    /// Follow-up to #838: adds the <c>&lt;&gt;__functionDC</c> field that holds this async arrow's own
    /// reference-type function display class (shared with a nested sync arrow that writes one of the
    /// arrow's captured locals). Must be called after <see cref="DefineStateMachine"/> /
    /// <see cref="DefineStateMachineStandalone"/> (the state-machine type must exist) and before
    /// <c>CreateType</c>. The stub instantiates it once on entry; the ctor is stored here for that.
    /// </summary>
    public void DefineFunctionDisplayClassField(Type dcType, ConstructorBuilder dcCtor,
        IReadOnlyDictionary<string, FieldBuilder> dcFields)
    {
        FunctionDCField = _stateMachineType.DefineField(DebugDisplayClassName(), dcType, FieldAttributes.Public);
        FunctionDCCtor = dcCtor;
        foreach (var (name, field) in dcFields)
            FunctionDCFieldMap[name] = field;
    }

    /// <summary>
    /// Defines and emits the stub method that creates the state machine when the arrow is invoked.
    /// The stub takes (outer state machine boxed, params...) and returns Task&lt;object&gt;.
    /// For standalone arrows, there's no outer SM parameter but captures are passed.
    /// </summary>
    private void DefineOwnVariableFields(List<Stmt.Parameter> parameters, HashSet<string> locals)
    {
        if (PrivateSelfName != null)
            PrivateSelfField = _stateMachineType.DefineField(
                DebugScaffoldingName("<>__functionSelf"), _types.Object, FieldAttributes.Public);
        // Function expressions and lowered declarations bind `this` at call time,
        // including when an enclosing async state machine owns their captures.
        if (Arrow.HasOwnThis)
        {
            OwnThisField = _stateMachineType.DefineField(
                "<>4__this",
                _types.Object,
                FieldAttributes.Public
            );
        }
        if (Arrow.HasOwnThis && SharpTS.Parsing.Visitors.ArgumentsRefScanner.Contains(
                Arrow.Parameters, Arrow.BlockBody, Arrow.ExpressionBody, treatEvalReferenceAsUse: true))
            locals = [.. locals, "arguments"];
        var hoisting = new HoistingManager(_stateMachineType, _types.Object);
        hoisting.DefineHoistedVariables(parameters.Select(parameter => parameter.Name.Lexeme), locals, DebugSymbols);
        foreach (var (name, field) in hoisting.HoistedParameters) ParameterFields[name] = field;
        foreach (var (name, field) in hoisting.HoistedLocals) LocalFields[name] = field;
        foreach (Stmt.Parameter parameter in parameters) ParameterOrder.Add(parameter.Name.Lexeme);
    }

    public void DefineStubMethod(TypeBuilder programType, EmittedRuntime? runtime = null,
        Action<ILGenerator, LocalBuilder, int>? initializeArguments = null, bool strict = false)
    {
        // Build parameter types list
        var paramTypes = new List<Type>();

        // For non-standalone arrows, first parameter is the outer state machine (boxed)
        if (!IsStandalone)
        {
            paramTypes.Add(_types.Object); // Outer SM
        }

        // For standalone arrows with captures, a SINGLE leading object arg carries ALL captured
        // values packed into an object[] (passed by the call site as the $TSFunction "target").
        // $TSFunction prepends its target as one leading argument, so one slot must hold every
        // capture regardless of count — the stub unpacks the array into its fields below. Using
        // one slot for any capture count is what makes multi-capture work (#684); a per-capture
        // arg only ever lined up when there was exactly one (#641).
        // Ordinal ordering must match the call sites (ILEmitter / AsyncArrowMoveNextEmitter) and
        // the unpack loop below.
        var captureOrder = StandaloneCaptureFields.Keys.OrderBy(k => k, System.StringComparer.Ordinal).ToList();
        bool hasStandaloneCaptures = IsStandalone && captureOrder.Count > 0;
        if (hasStandaloneCaptures || (IsStandalone && PrivateSelfField != null))
        {
            paramTypes.Add(_types.Object); // Capture array or named-self envelope: one target slot.
        }

        // Indirect invocation recognizes a trailing List<object> slot as rest
        // and packs the caller's remaining arguments before entering the stub.
        foreach (var parameter in Arrow.Parameters)
        {
            paramTypes.Add(parameter.IsRest ? _types.ListOfObject : _types.Object);
        }

        StubMethod = programType.DefineMethod(
            StubMethodName,
            MethodAttributes.Private | MethodAttributes.Static,
            _types.TaskOfObject,
            [.. paramTypes]
        );

        var il = StubMethod.GetILGenerator();
        var smLocal = il.DeclareLocal(_stateMachineType);

        // var sm = default(StateMachine);
        il.Emit(OpCodes.Ldloca, smLocal);
        il.Emit(OpCodes.Initobj, _stateMachineType);

        // Named expressions carry [original target, wrapping function]. The self
        // binding exists before defaults and never resolves in the creating scope.
        LocalBuilder? originalTarget = null;
        if (PrivateSelfField != null)
        {
            originalTarget = il.DeclareLocal(_types.Object);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, _types.ObjectArray);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Stloc, originalTarget);
            il.Emit(OpCodes.Ldloca, smLocal);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, _types.ObjectArray);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Stfld, PrivateSelfField);
        }

        void LoadOriginalTarget()
        {
            if (originalTarget != null) il.Emit(OpCodes.Ldloc, originalTarget);
            else il.Emit(OpCodes.Ldarg_0);
        }

        // For non-standalone: sm.<>__outer = arg0 (outer state machine boxed)
        int paramOffset = 0;
        if (!IsStandalone && OuterStateMachineField != null)
        {
            il.Emit(OpCodes.Ldloca, smLocal);
            LoadOriginalTarget();
            il.Emit(OpCodes.Stfld, OuterStateMachineField);
            paramOffset = 1; // Skip outer SM arg when copying params
        }

        // For standalone arrows with captures, unpack the leading object[] (arg0) into the
        // state-machine capture fields: sm.<>captured_x = ((object[])arg0)[i]. The ordinal
        // capture order matches DefineStateMachineStandalone and the call sites.
        if (hasStandaloneCaptures)
        {
            for (int i = 0; i < captureOrder.Count; i++)
            {
                var captureField = StandaloneCaptureFields[captureOrder[i]];
                il.Emit(OpCodes.Ldloca, smLocal);
                LoadOriginalTarget();
                il.Emit(OpCodes.Castclass, _types.ObjectArray);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldelem_Ref);
                if (captureField.FieldType != _types.Object)
                    il.Emit(OpCodes.Castclass, captureField.FieldType);
                il.Emit(OpCodes.Stfld, captureField);
            }
            paramOffset = 1; // Skip the single capture-array arg when copying params
        }
        else if (IsStandalone && PrivateSelfField != null)
            paramOffset = 1; // The self envelope is the sole transport argument.

        // Async function expressions (HasOwnThis) have a DYNAMIC `this` bound at
        // call time — `fn.call(receiver)`, `fn.apply(...)`, `fn.bind(...)` — not a
        // lexically-captured one. $TSFunction.InvokeWithThis stashes that receiver
        // in the thread-local `_currentFunctionThis` before dispatching here, so
        // snapshot it into the dedicated OwnThisField. Snapshotting at stub entry
        // (synchronously, before any await) is what makes it survive state-machine
        // suspension/resume on another thread. OrdinaryCallBindThis preserves
        // even null in strict mode and boxes sloppy primitives exactly once.
        if (Arrow.HasOwnThis && runtime != null && OwnThisField != null)
        {
            il.Emit(OpCodes.Ldloca, smLocal);
            il.Emit(OpCodes.Ldsfld, runtime.FunctionValues.CurrentThisField);
            if (!strict)
            {
                var useGlobal = il.DefineLabel();
                var ready = il.DefineLabel();
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Brfalse, useGlobal);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
                il.Emit(OpCodes.Brtrue, useGlobal);
                il.Emit(OpCodes.Call, runtime.BoxedPrimitives.ToObject);
                il.Emit(OpCodes.Br, ready);
                il.MarkLabel(useGlobal);
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ldsfld, runtime.GlobalObject.SingletonField);
                il.MarkLabel(ready);
            }
            il.Emit(OpCodes.Stfld, OwnThisField);
        }

        // Own function expressions snapshot raw arguments before Start/defaults;
        // true arrows retain their enclosing callable's binding.
        initializeArguments?.Invoke(il, smLocal, paramOffset);

        // Copy parameters to state machine fields (in order!)
        for (int i = 0; i < ParameterOrder.Count; i++)
        {
            var paramName = ParameterOrder[i];
            var paramField = ParameterFields[paramName];
            il.Emit(OpCodes.Ldloca, smLocal);
            il.Emit(OpCodes.Ldarg, i + paramOffset);
            il.Emit(OpCodes.Stfld, paramField);
        }

        // (Follow-up to #838: this arrow's own function DC is instantiated in the MoveNext prologue, not
        // here — the DC field is attached only in Phase 5/6, after this stub is defined in Phase 4 for a
        // nested arrow. The prologue null-guards so it runs exactly once on initial entry.)

        // sm.<>t__builder = AsyncTaskMethodBuilder<object>.Create();
        il.Emit(OpCodes.Ldloca, smLocal);
        il.Emit(OpCodes.Call, GetBuilderCreateMethod());
        il.Emit(OpCodes.Stfld, BuilderField);

        // sm.<>1__state = -1;
        il.Emit(OpCodes.Ldloca, smLocal);
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Stfld, StateField);

        // If this arrow has nested async arrows, box and store self reference before Start
        // so the nested arrows capture the one shared instance. Box once and run the box via
        // a verifiable ref (see helper for the #414 fix).
        if (SelfBoxedField != null)
        {
            StateMachineEmitHelpers.EmitSelfBoxedStartAndReturnTask(
                il,
                smLocal,
                _stateMachineType,
                SelfBoxedField,
                BuilderField,
                GetBuilderStartMethod(),
                GetBuilderTaskGetter(),
                _types);
        }
        else
        {
            // sm.<>t__builder.Start(ref sm);
            il.Emit(OpCodes.Ldloca, smLocal);
            il.Emit(OpCodes.Ldflda, BuilderField);
            il.Emit(OpCodes.Ldloca, smLocal);
            il.Emit(OpCodes.Call, GetBuilderStartMethod());

            // return sm.<>t__builder.Task;
            il.Emit(OpCodes.Ldloca, smLocal);
            il.Emit(OpCodes.Ldflda, BuilderField);
            il.Emit(OpCodes.Call, GetBuilderTaskGetter());
            il.Emit(OpCodes.Ret);
        }
    }

    private void DefineMoveNextMethod()
    {
        MoveNextMethod = _stateMachineType.DefineMethod(
            "MoveNext",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            _types.Void,
            Type.EmptyTypes
        );

        var interfaceMethod = _types.GetMethodNoParams(_types.IAsyncStateMachine, "MoveNext");
        _stateMachineType.DefineMethodOverride(MoveNextMethod, interfaceMethod);
    }

    private void DefineSetStateMachineMethod()
    {
        SetStateMachineMethod = _stateMachineType.DefineMethod(
            "SetStateMachine",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
            _types.Void,
            [_types.IAsyncStateMachine]
        );

        // Emit empty body
        var il = SetStateMachineMethod.GetILGenerator();
        il.Emit(OpCodes.Ret);

        var interfaceMethod = _types.GetMethod(_types.IAsyncStateMachine, "SetStateMachine", [_types.IAsyncStateMachine]);
        _stateMachineType.DefineMethodOverride(SetStateMachineMethod, interfaceMethod);
    }

    /// <summary>
    /// Gets a field for a variable by name, checking parameters, locals, and captures.
    /// </summary>
    public override FieldBuilder? GetVariableField(string name)
    {
        if (ParameterFields.TryGetValue(name, out var paramField))
            return paramField;
        if (LocalFields.TryGetValue(name, out var localField))
            return localField;
        if (name == PrivateSelfName)
            return PrivateSelfField;
        if (StandaloneCaptureFields.TryGetValue(name, out var captureField))
            return captureField;
        return null;
    }

    /// <summary>
    /// Checks if a variable is from the outer state machine (captured).
    /// For standalone arrows, this returns false as captures are stored locally.
    /// </summary>
    public bool IsCaptured(string name)
    {
        return CapturedFieldMap.ContainsKey(name) || (name == "this" && Captures.Contains("this"));
    }

    // CreateType and the common builder accessors (Create/Task/Start/SetException/
    // AwaitUnsafeOnCompleted) live in AsyncBuilderBase; only SetResult differs per builder.

    #region Helper Methods for IL Emission

    /// <summary>
    /// Gets the SetResult method for the specific builder type. Specialized here (not in
    /// AsyncBuilderBase): the arrow builder is always the generic AsyncTaskMethodBuilder&lt;object&gt;,
    /// whose SetResult takes the result value.
    /// </summary>
    public MethodInfo GetBuilderSetResultMethod()
    {
        var innerType = BuilderType.GetGenericArguments()[0];
        return _types.GetMethod(BuilderType, "SetResult", BindingFlags.Public | BindingFlags.Instance, innerType);
    }

    // GetAwaiterIsCompletedGetter / GetAwaiterGetResultMethod / GetTaskGetAwaiterMethod moved to the
    // shared AsyncBuilderBase (#1125): byte-identical with AsyncStateMachineBuilder.

    #endregion
}
