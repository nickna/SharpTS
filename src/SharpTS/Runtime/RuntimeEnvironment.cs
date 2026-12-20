using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SharpTS.Execution;
using SharpTS.Parsing;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Runtime;

/// <summary>
/// Manages variable scopes during runtime interpretation.
/// </summary>
/// <remarks>
/// Implements a linked list of scopes via the <see cref="ScopeChain{TValue,TSelf}.Enclosing"/> property.
/// Each scope holds variable bindings in a dictionary. Variable lookup (Get) and
/// assignment (Assign) walk up the scope chain until found. Used by <see cref="Interpreter"/>
/// for lexical scoping and by <see cref="SharpTSFunction"/> for closures.
/// </remarks>
/// <seealso cref="TypeEnvironment"/>
public class RuntimeEnvironment : ScopeChain<RuntimeValue, RuntimeEnvironment>
{
    // Keep disposal ownership with the block's lexical environment while a
    // generator worker is parked or an async handler awaits its continuation.
    internal bool OwnsUsingScope { get; set; }
    internal Interpreter.UsingTracker? UsingTracker { get; set; }

    private bool? _requiresUnmappedArguments;

    // Follow the function's closure, including after an await or a call
    // from another module, instead of the currently executing module body.
    internal string? ModulePath
    {
        get => _globals?.ModulePath ?? Enclosing?.ModulePath;
        set => Globals.ModulePath = value;
    }

    // Module-owned functions inherit this even when invoked from another
    // source file or after the module's execution context has been restored.
    internal bool RequiresUnmappedArguments
    {
        get => _requiresUnmappedArguments ?? Enclosing?.RequiresUnmappedArguments ?? false;
        init => _requiresUnmappedArguments = value;
    }

    internal void RequireUnmappedArguments() => _requiresUnmappedArguments = true;

    private Dictionary<string, SharpTSNamespace>? _namespaces;
    // A reserved binding occupies its eventual value slot. The marker stays
    // private to the environment and can never be supplied by guest code.
    private static readonly object UninitializedLexical = new();
    private static readonly RuntimeValue ReservedLexical = RuntimeValue.FromObject(UninitializedLexical);
    private string? _directBindingName;
    private RuntimeValue _directBindingValue;
    private bool _hasDirectBinding;
    private readonly bool _directBindingIsCatchParameter;

    private readonly record struct ObjectBinding(Func<RuntimeValue> Read, Action<RuntimeValue, bool> Write,
        ModuleInstance? Source = null, string? ExportName = null);

    // Ordinary calls and blocks never install module or global state. Only
    // their owning scope needs storage, even when a closure retains the chain.
    private sealed class GlobalBindings
    {
        internal string? ModulePath;
        internal Dictionary<string, ObjectBinding>? ObjectBindings;
        internal VmGlobalLexicalState? Lexicals;
        internal Dictionary<Token, RuntimeValue>? GeneratedBindings;
        internal PromiseIntrinsicState? PromiseRealm;
        internal SharpTSGlobalThis? GlobalObject;
    }

    private GlobalBindings? _globals;
    private GlobalBindings Globals => _globals ??= new();
    internal VmGlobalLexicalState? VmLexicalBindings
    {
        get => _globals?.Lexicals;
        set => Globals.Lexicals = value;
    }

    internal bool TryDefineVmTemporary(Token name, RuntimeValue value)
    {
        if (!name.IsGeneratedTemporary || VmLexicalBindings is null) return false;
        (Globals.GeneratedBindings ??= new(System.Collections.Generic.ReferenceEqualityComparer.Instance))[name] = value;
        return true;
    }

    internal bool TryReadVmTemporary(Token name, out RuntimeValue value)
    {
        if (_globals?.GeneratedBindings?.TryGetValue(name, out value) == true) return true;
        if (Enclosing is not null) return Enclosing.TryReadVmTemporary(name, out value);
        value = default;
        return false;
    }

    internal bool TryAssignVmTemporary(Token name, RuntimeValue value)
    {
        if (_globals?.GeneratedBindings is { } bindings && bindings.ContainsKey(name))
        {
            bindings[name] = value;
            return true;
        }
        return Enclosing?.TryAssignVmTemporary(name, value) == true;
    }
    private SharpTSClass? _privateClass;
    private bool? _staticSuper;
    private bool _ownsNewTarget;
    private RuntimeValue _newTarget;
    private bool _ownsConstructionFrame;
    private ClassConstructionFrame? _constructionFrame;

    // Try/finally and switch lexical scopes redirect var declarations to their previous home.
    // Invocation and ordinary block environments start unmarked.
    internal RuntimeEnvironment? VarDeclarationTarget { get; set; }

    private RuntimeEnvironment? _evalVariableEnvironment;
    internal bool IsEvalScope { get; init; }
    internal bool IsGlobalVariableEnvironment { get; init; }
    internal RuntimeEnvironment EvalVariableEnvironment
    {
        get => _evalVariableEnvironment ?? (IsGlobalVariableEnvironment ? this : Enclosing?.EvalVariableEnvironment ?? this);
        set => _evalVariableEnvironment = value;
    }

    private HashSet<string>? _evalVarNames;
    private HashSet<string>? _variableScopeLexicals;

    internal void RecordVariableScopeLexical(string name) =>
        (_variableScopeLexicals ??= new(StringComparer.Ordinal)).Add(name);

    internal bool HasVariableScopeLexical(string name) =>
        _variableScopeLexicals?.Contains(name) == true || VmLexicalBindings?.Contains(name) == true;

    internal bool ConflictsWithEvalVar(string name, RuntimeEnvironment variableEnvironment)
    {
        // The function body (or classic script) stores its lexical and var
        // bindings in one environment. Parameters and existing vars can be redeclared.
        for (var scope = this; scope != variableEnvironment; scope = scope.Enclosing!)
        {
            // Annex B.3.4 permits var redeclaration of a simple catch parameter.
            if (scope.IsDefinedLocally(name) && !(scope._directBindingIsCatchParameter && scope._directBindingName == name))
                return true;
        }
        return variableEnvironment.HasVariableScopeLexical(name);
    }

    internal void InstantiateEvalVar(string name)
    {
        if (IsDefinedLocally(name)) return;
        Define(name, RuntimeValue.Undefined);
        (_evalVarNames ??= new(StringComparer.Ordinal)).Add(name);
    }

    internal RuntimeEnvironment ResolveEvalBinding(string name, int resolvedDistance)
    {
        RuntimeEnvironment environment = this;
        for (int distance = 0; distance < resolvedDistance; distance++)
        {
            if (environment._evalVarNames?.Contains(name) == true) break;
            environment = environment.Enclosing!;
        }
        return environment;
    }

    internal RuntimeEnvironment? FindBinding(string name)
    {
        for (RuntimeEnvironment? environment = this; environment is not null; environment = environment.Enclosing)
            if (environment.IsDefinedLocally(name)) return environment;
        return null;
    }

    // VM closures retain realm-owned intrinsic data, never their evaluating host.
    internal Execution.PromiseIntrinsicState? VmPromiseRealm
    {
        get => _globals?.PromiseRealm ?? Enclosing?.VmPromiseRealm;
        set => Globals.PromiseRealm = value;
    }

    internal SharpTSGlobalThis? VmGlobalObject
    {
        get => _globals?.GlobalObject ?? Enclosing?.VmGlobalObject;
        set => Globals.GlobalObject = value;
    }

    // Ordinary invocations and class initializers explicitly own a null slot;
    // true arrows and blocks inherit their lexical constructor invocation.
    internal ClassConstructionFrame? ConstructionFrame
    {
        get => _ownsConstructionFrame ? _constructionFrame : Enclosing?.ConstructionFrame;
        set { _ownsConstructionFrame = true; _constructionFrame = value; }
    }

    internal bool TryGetThis(out RuntimeValue value)
    {
        ConstructionFrame?.EnsureThisBound();
        return TryGet("this", out value);
    }

    // Ordinary invocations own a slot, including undefined. True arrows and
    // ordinary block scopes inherit the nearest invocation's lexical slot.
    internal RuntimeValue NewTarget
    {
        get => _ownsNewTarget ? _newTarget : Enclosing?.NewTarget ?? RuntimeValue.Undefined;
        set { _ownsNewTarget = true; _newTarget = value; }
    }

    // The super facet follows the lexical method, including through arrows;
    // rebinding this must not change which parent member is selected.
    internal bool StaticSuper
    {
        get => _staticSuper ?? Enclosing?.StaticSuper ?? false;
        set => _staticSuper = value;
    }

    // Private names follow the method's lexical declaration across receiver
    // rebinding, closures and suspension. This does not add a variable scope.
    internal SharpTSClass? PrivateClass
    {
        get => _privateClass ?? Enclosing?.PrivateClass;
        set => _privateClass = value;
    }

    internal SharpTSClass? FindPrivateClass(string name)
    {
        for (RuntimeEnvironment? scope = this; scope is not null; scope = scope.Enclosing)
            if (scope._privateClass is { } owner && owner.DeclaresPrivateName(name))
                return owner;
        return null;
    }

    public RuntimeEnvironment(RuntimeEnvironment? enclosing = null, bool? strictMode = null)
        : base(enclosing, strictMode)
    {
        IsGlobalVariableEnvironment = enclosing is null;
    }

    /// <summary>
    /// Creates a scope with one binding stored inline for a simple catch
    /// parameter or a block with one lexical declaration.
    /// The environment remains a distinct object, preserving closure identity.
    /// </summary>
    internal RuntimeEnvironment(
        RuntimeEnvironment enclosing,
        string directBindingName,
        RuntimeValue directBindingValue,
        bool isCatchParameter = true,
        bool? strictMode = null)
        : base(enclosing, strictMode)
    {
        _directBindingName = directBindingName;
        _directBindingValue = directBindingValue;
        _hasDirectBinding = true;
        _directBindingIsCatchParameter = isCatchParameter;
    }

    internal static RuntimeEnvironment CreateSingleLexicalScope(RuntimeEnvironment enclosing, string name)
        => new(enclosing, name, ReservedLexical, isCatchParameter: false);

    // Each entry owns fresh slots, even when an earlier entry escaped through a closure.
    // Keep the additional storage off ordinary calls and single-binding environments.
    internal sealed class SmallLexicalScope(RuntimeEnvironment enclosing, LexicalDeclarationBindings.SmallLayout layout)
        : RuntimeEnvironment(enclosing, layout.First, ReservedLexical, isCatchParameter: false)
    {
        internal readonly LexicalDeclarationBindings.SmallLayout Layout = layout;
        internal RuntimeValue SecondValue = ReservedLexical;
        internal RuntimeValue ThirdValue = ReservedLexical;
    }

    // A separate activation still owns each call's bindings, including when a closure keeps
    // them alive. Only two-parameter calls pay for a second inline slot.
    internal class ParameterCall(RuntimeEnvironment enclosing, bool strictMode, string parameter)
        : RuntimeEnvironment(enclosing, parameter, RuntimeValue.Undefined, isCatchParameter: false, strictMode: strictMode)
    {
        internal RuntimeValue Receiver;
    }

    internal sealed class TwoParameterCall(RuntimeEnvironment enclosing, bool strictMode, string first, string second)
        : ParameterCall(enclosing, strictMode, first)
    {
        internal readonly string SecondName = second;
        internal RuntimeValue SecondValue = RuntimeValue.Undefined;
    }

    private ref RuntimeValue InlineBinding(string name)
    {
        if (!_hasDirectBinding) return ref Unsafe.NullRef<RuntimeValue>();
        if (name == _directBindingName) return ref _directBindingValue;
        if (name == "this" && this is ParameterCall call) return ref call.Receiver;
        if (this is TwoParameterCall pair && name == pair.SecondName) return ref pair.SecondValue;
        if (this is SmallLexicalScope scope)
        {
            if (name == scope.Layout.Second) return ref scope.SecondValue;
            if (name == scope.Layout.Third) return ref scope.ThirdValue;
        }
        return ref Unsafe.NullRef<RuntimeValue>();
    }

    public override IEnumerable<string> Names
    {
        get
        {
            if (VmLexicalBindings is { } lexicals)
                foreach (string name in lexicals.Names) yield return name;
            if (this is ParameterCall)
                yield return "this";
            if (_hasDirectBinding)
                yield return _directBindingName!;
            if (this is TwoParameterCall pair)
                yield return pair.SecondName;
            if (this is SmallLexicalScope scope)
            {
                yield return scope.Layout.Second;
                if (scope.Layout.Third is { } third) yield return third;
            }
            if (_values != null)
            {
                foreach (string name in _values.Keys)
                    if (VmLexicalBindings?.Contains(name) != true) yield return name;
            }
        }
    }

    public override void Define(string name, RuntimeValue value)
        => DefineValue(name, value);

    /// <summary>Reserves a missing local lexical binding until its declaration executes.</summary>
    internal void ReserveLexical(string name, bool replaceExisting = false)
    {
        if (VmLexicalBindings?.Contains(name) == true) return;
        if (!replaceExisting && HasLocalBinding(name)) return;
        if (!replaceExisting && (IsGlobalVariableEnvironment || _evalVariableEnvironment == this))
            RecordVariableScopeLexical(name);
        ref var inline = ref InlineBinding(name);
        if (!Unsafe.IsNullRef(ref inline) && !HasObjectBinding(name))
            inline = ReservedLexical;
        else
            Values[name] = ReservedLexical;
    }

    private void DefineValue(string name, RuntimeValue value)
    {
        if (VmLexicalBindings?.TryInitialize(name, value) == true) return;
        if (_globals?.ObjectBindings?.TryGetValue(name, out var binding) == true)
        {
            binding.Write(value, IsStrictMode);
            // A setter can reenter guest code and delete or redefine this binding.
            if (_values?.TryGetValue(name, out var slot) == true && IsReserved(slot))
                _values[name] = RuntimeValue.Undefined;
        }
        else
        {
            ref var inline = ref InlineBinding(name);
            if (!Unsafe.IsNullRef(ref inline)) inline = value;
            else Values[name] = value;
        }
    }

    // The dictionary slot records ownership. Reads still go to the live
    // global object or module, including when an export is reassigned.
    internal void DefineObjectBinding(
        string name, Func<RuntimeValue> read, Action<RuntimeValue, bool> write)
        => DefineObjectBinding(name, new ObjectBinding(read, write));

    internal void DefineImport(string name, ModuleInstance source, string? importedName = null)
        => DefineObjectBinding(name, new ObjectBinding(
            () => RuntimeValue.FromBoxed(importedName is null ? source.DefaultExport : source.GetExport(importedName)),
            (_, _) => throw StrictModeErrors.TypeError($"Cannot assign to import '{name}'"),
            source, importedName ?? "default"));

    private void DefineObjectBinding(string name, ObjectBinding binding)
    {
        if (HasObjectBinding(name)) return;
        Values[name] = IsUninitializedLocally(name) ? ReservedLexical : RuntimeValue.Undefined;
        (Globals.ObjectBindings ??= new(StringComparer.Ordinal))[name] = binding;
    }

    internal bool TryReadImportedFunction(string name, out RuntimeValue value)
    {
        value = default;
        return VmLexicalBindings is null && _globals?.ObjectBindings?.TryGetValue(name, out var binding) == true
            && binding.Source is { } source && !IsUninitializedLocally(name)
            && source.TryReadLocalExport(binding.ExportName!, out value)
            && value.TryAsObject<SharpTSFunction>(out _);
    }

    internal bool HasObjectBinding(string name) => _globals?.ObjectBindings?.ContainsKey(name) == true;

    internal bool DeleteLocalBinding(string name, SharpTSGlobalThis global)
    {
        if (HasObjectBinding(name))
        {
            if (!global.DeleteProperty(name)) return false;
            _globals!.ObjectBindings!.Remove(name);
        }
        else if (_evalVarNames?.Remove(name) != true)
            return false;

        _values!.Remove(name);
        return true;
    }

    public override RuntimeValue Get(string name)
    {
        if (TryGetLocal(name, out RuntimeValue value))
            return value;
        return Enclosing != null ? Enclosing.Get(name) : default;
    }

    public override bool IsDefined(string name) =>
        HasLocalBinding(name) || (Enclosing?.IsDefined(name) ?? false);

    public override bool IsDefinedLocally(string name) =>
        HasLocalBinding(name);

    /// <summary>Reports a reserved local binding without reading or initializing its value.</summary>
    internal bool IsUninitializedLocally(string name)
    {
        if (VmLexicalBindings?.IsUninitialized(name) == true) return true;
        ref var inline = ref InlineBinding(name);
        return !Unsafe.IsNullRef(ref inline) && !HasObjectBinding(name)
            ? IsReserved(inline)
            : _values?.TryGetValue(name, out var value) == true && IsReserved(value);
    }

    public RuntimeValue Get(Token name)
    {
        if (TryGetLocal(name.Lexeme, out RuntimeValue value))
        {
            return value;
        }

        if (Enclosing != null) return Enclosing.Get(name);

        // ECMA-262 §9.4.2: resolving an unbound name is a ReferenceError. The name prefix
        // is what routes this to a guest ReferenceError at the catch binding.
        throw new Exception($"Runtime Error: ReferenceError: Undefined variable '{name.Lexeme}'.");
    }

    /// <summary>
    /// Attempts to get a variable value in a single scope chain traversal.
    /// </summary>
    public bool TryGet(string name, out RuntimeValue value)
    {
        if (TryGetLocal(name, out value))
        {
            return true;
        }

        if (Enclosing != null)
        {
            return Enclosing.TryGet(name, out value);
        }

        value = RuntimeValue.Undefined;
        return false;
    }

    public void Assign(Token name, RuntimeValue value)
        => AssignCore(name, value, IsStrictMode);

    private void AssignCore(Token name, RuntimeValue value, bool strictMode)
    {
        if (TryAssignLocal(name.Lexeme, value, strictMode)) return;

        if (Enclosing != null)
        {
            Enclosing.AssignCore(name, value, strictMode);
            return;
        }

        // ECMA-262 §9.4.2: resolving an unbound name is a ReferenceError. The name prefix
        // is what routes this to a guest ReferenceError at the catch binding.
        throw new Exception($"Runtime Error: ReferenceError: Undefined variable '{name.Lexeme}'.");
    }

    /// <summary>
    /// Assigns a variable with a boxed value (legacy compatibility).
    /// </summary>
    public void Assign(Token name, object? value) => Assign(name, RuntimeValue.FromBoxed(value));

    /// <summary>
    /// Gets a variable value at a specific scope distance.
    /// </summary>
    public RuntimeValue GetAt(int distance, string name)
    {
        RuntimeEnvironment environment = Ancestor(distance);
        return environment.TryGetLocal(name, out RuntimeValue value) ? value : default;
    }

    /// <summary>
    /// Assigns a variable at a specific scope distance.
    /// </summary>
    public void AssignAt(int distance, Token name, RuntimeValue value)
        => Ancestor(distance).AssignLocal(name, value, IsStrictMode);

    internal void AssignLocal(Token name, RuntimeValue value, bool strictMode)
    {
        if (!TryAssignLocal(name.Lexeme, value, strictMode))
            Values[name.Lexeme] = value;
    }

    /// <summary>
    /// Assigns a variable at a specific scope distance (legacy compatibility).
    /// </summary>
    public void AssignAt(int distance, Token name, object? value)
    {
        AssignAt(distance, name, RuntimeValue.FromBoxed(value));
    }

    /// <summary>
    /// Traverses up the scope chain a specific number of steps.
    /// </summary>
    private RuntimeEnvironment Ancestor(int distance)
    {
        RuntimeEnvironment environment = this;
        for (int i = 0; i < distance; i++)
        {
            environment = environment.Enclosing!;
        }
        return environment;
    }

    /// <summary>
    /// Defines or merges a namespace in the current scope.
    /// If a namespace with the same name already exists, merges the members.
    /// </summary>
    public void DefineNamespace(string name, SharpTSNamespace ns)
    {
        if (_namespaces?.TryGetValue(name, out var existing) == true)
        {
            // Merge: combine members from both namespace declarations
            existing.Merge(ns);
        }
        else
        {
            (_namespaces ??= [])[name] = ns;
            // Also define in values so it can be looked up as a variable
            DefineRV(name, RuntimeValue.FromObject(ns));
        }
    }

    /// <summary>
    /// Gets a namespace by name, searching up the scope chain.
    /// </summary>
    public SharpTSNamespace? GetNamespace(string name)
    {
        if (_namespaces?.TryGetValue(name, out var ns) == true)
            return ns;
        return Enclosing?.GetNamespace(name);
    }

    /// <summary>
    /// Gets a namespace by name from THIS scope only (no chain traversal).
    /// Use when deciding whether to merge vs. create a new namespace declaration —
    /// avoids treating a same-named namespace in an enclosing scope as a merge target (#746).
    /// </summary>
    public SharpTSNamespace? GetLocalNamespace(string name)
    {
        return _namespaces != null && _namespaces.TryGetValue(name, out var ns)
            ? ns
            : null;
    }

    /// <summary>
    /// Defines a variable with an unboxed <see cref="RuntimeValue"/> — the fast path used by
    /// V2 parameter binding. Stores the value directly via the base scope chain, avoiding the
    /// box-then-unbox round-trip through <see cref="RuntimeValue.FromBoxed"/> that the
    /// <see cref="object"/>-typed <see cref="Define(string, object?)"/> incurs.
    /// (Named <c>DefineRV</c> rather than overloading <c>Define</c> because that boxing overload,
    /// declared here, would otherwise shadow the base <c>Define(string, RuntimeValue)</c> by name.)
    /// </summary>
    public void DefineRV(string name, RuntimeValue value) => DefineValue(name, value);

    /// <summary>
    /// Defines a variable with a boxed value (legacy compatibility).
    /// Wraps the value in RuntimeValue.FromBoxed automatically.
    /// </summary>
    public void Define(string name, object? value) =>
        DefineValue(name, RuntimeValue.FromBoxed(value));

    private bool HasLocalBinding(string name) =>
        VmLexicalBindings?.Contains(name) == true
        || !Unsafe.IsNullRef(ref InlineBinding(name))
        || _values?.ContainsKey(name) == true;

    private static bool IsReserved(RuntimeValue value) =>
        value.IsObject && ReferenceEquals(value.AsObjectUnsafe<object>(), UninitializedLexical);

    private static void CheckInitialized(RuntimeValue value, string name)
    {
        if (IsReserved(value))
            throw new ThrowException(new SharpTSReferenceError(
                $"Cannot access '{name}' before initialization"));
    }

    private bool TryAssignLocal(string name, RuntimeValue value, bool strictMode)
    {
        if (VmLexicalBindings?.TryAssign(name, value) == true) return true;
        if (_globals?.ObjectBindings?.TryGetValue(name, out var binding) == true)
        {
            CheckInitialized(Values[name], name);
            binding.Write(value, strictMode);
            return true;
        }
        ref var inline = ref InlineBinding(name);
        if (!Unsafe.IsNullRef(ref inline))
        {
            CheckInitialized(inline, name);
            inline = value;
            return true;
        }
        if (_values is not null)
        {
            ref var slot = ref CollectionsMarshal.GetValueRefOrNullRef(_values, name);
            if (!Unsafe.IsNullRef(ref slot))
            {
                CheckInitialized(slot, name);
                slot = value;
                return true;
            }
        }
        return false;
    }

    private bool TryGetLocal(string name, out RuntimeValue value)
    {
        if (VmLexicalBindings?.TryRead(name, out value) == true) return true;
        if (_globals?.ObjectBindings?.TryGetValue(name, out var binding) == true)
        {
            CheckInitialized(Values[name], name);
            value = binding.Read();
            return true;
        }
        if (!TryReadSlot(name, out value)) return false;
        CheckInitialized(value, name);
        return true;
    }

    // A speculative read must never invoke a getter or throw before falling
    // back to ordinary evaluation (which reports the original source location).
    internal bool TryReadPlainLocal(string name, out RuntimeValue value)
    {
        value = default;
        return VmLexicalBindings is null && !HasObjectBinding(name)
            && TryReadSlot(name, out value) && !IsReserved(value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryReadSlot(string name, out RuntimeValue value)
    {
        ref var inline = ref InlineBinding(name);
        if (!Unsafe.IsNullRef(ref inline))
            value = inline;
        else if (_values?.TryGetValue(name, out value) != true)
        {
            value = default;
            return false;
        }
        return true;
    }

}
