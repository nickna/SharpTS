using SharpTS.Modules;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;
using System.Collections.Frozen;

namespace SharpTS.Execution;

/// <summary>
/// Realm / global-state partial of <see cref="Interpreter"/>: the process-wide
/// globals table (<c>CreateGlobalsLookup</c>) and the per-realm mutable
/// intrinsics that must not leak across realms or race across worker threads —
/// the <c>Symbol.for</c> registry, <c>Math</c>, the primitive prototypes,
/// <c>RegExp.prototype</c>, and <c>globalThis</c> routing. Extracted verbatim
/// from Interpreter.cs (#1142); no behaviour change.
/// </summary>
/// <remarks>
/// The three ordering-sensitive static fields
/// (<see cref="Interpreter.PromiseConstructorSentinel"/>,
/// <c>_globalConstants</c>, <see cref="Interpreter.RegExpConstructorObject"/>)
/// stay together and in textual order here: static field initializers run in
/// textual order within a single file, and <c>CreateGlobalsLookup</c> reads
/// the sentinel while <c>RegExpConstructorObject</c> reads the globals table.
/// </remarks>
public partial class Interpreter
{
    /// <summary>
    /// The %Promise% constructor sentinel registered when no Promise singleton
    /// claimed the global first. MUST be declared before
    /// <see cref="_globalConstants"/> — static initializers run in textual
    /// order and CreateGlobalsLookup reads this field.
    /// </summary>
    internal static readonly SharpTSBuiltInConstructor PromiseConstructorSentinel = new(
        BuiltInNames.Promise,
        _ => throw new Exception("Runtime Error: Use 'new Promise(executor)' syntax."));

    /// <summary>
    /// Frozen dictionary of global constants and built-in singletons for fast lookup.
    /// Combines global constants (NaN, Infinity, undefined) with built-in namespaces
    /// (Math, JSON, Object, etc.) into a single lookup to minimize dictionary operations.
    /// </summary>
    private static readonly FrozenDictionary<string, object> _globalConstants = CreateGlobalsLookup();

    internal static SharpTSGlobalFunction GetIntrinsicGlobalFunction(string name)
        => (SharpTSGlobalFunction)_globalConstants[name];

    /// <summary>
    /// The names of every global constant and built-in singleton, for REPL autocomplete.
    /// </summary>
    internal static IEnumerable<string> GlobalNames
        => _globalConstants.Keys.Concat([BuiltInNames.Console, BuiltInNames.Intl, SharpTSDomException.TypeName])
            .Concat(BuiltInNames.ErrorTypeNames);

    // The process-wide RegExp constructor singleton (a SharpTSBuiltInConstructor),
    // resolved once from the static globals table. ECMA-262 §22.2.6.1 requires
    // `RegExp.prototype.constructor === RegExp` and, by inheritance,
    // `(/x/).constructor === RegExp` — both must reference this exact instance
    // for strict-equality identity to hold. Cached so the regex property hot
    // path returns it without a dictionary probe. Mirrors the compiled side,
    // where the `$RegExp` Type token plays the same role.
    internal static readonly object? RegExpConstructorObject =
        _globalConstants.TryGetValue(BuiltInNames.RegExp, out var rxCtor) ? rxCtor : null;

    private static FrozenDictionary<string, object> CreateGlobalsLookup()
    {
        var globals = new Dictionary<string, object>
        {
            [BuiltInNames.NaN] = double.NaN,
            [BuiltInNames.Infinity] = double.PositiveInfinity,
            [BuiltInNames.Undefined] = Runtime.Types.SharpTSUndefined.Instance,
            [BuiltInNames.Fetch] = Runtime.Types.SharpTSFetchGlobal.Instance,

            // SharedArrayBuffer constructor
            [BuiltInNames.SharedArrayBuffer] = WorkerBuiltIns.SharedArrayBufferConstructor,

            // ArrayBuffer constructor
            [BuiltInNames.ArrayBuffer] = WorkerBuiltIns.ArrayBufferConstructor,

            // DataView constructor
            [BuiltInNames.DataView] = WorkerBuiltIns.DataViewConstructor,
        };

        // Add TypedArray constructors using centralized names
        foreach (var typedArrayName in BuiltInNames.TypedArrayNames)
        {
            globals[typedArrayName] = WorkerBuiltIns.GetTypedArrayConstructor(typedArrayName);
        }

        // Bare `Array` reference — needed for Array.prototype.X.apply() patterns
        // that real-world CJS packages (yaml, lodash internals) rely on.
        globals[BuiltInNames.Array] = Runtime.Types.SharpTSArrayGlobal.Instance;

        // Bare `Function` reference — required for `Function.prototype.call.bind(...)`
        // patterns used by test262 propertyHelper.js (and many libraries' native-
        // detection paths). Without this, the harness fails at load before any
        // test body runs.
        globals[BuiltInNames.Function] = Runtime.Types.SharpTSFunctionGlobal.Instance;

        // Node-style `global` alias for globalThis. CJS packages (lodash)
        // detect the global object via `typeof global == 'object'` and alias
        // its Array/Object/Date/etc. into a local scope.
        var gtSingleton = BuiltInRegistry.Instance.GetSingleton(BuiltInNames.GlobalThis);
        if (gtSingleton != null)
        {
            globals["global"] = gtSingleton;
        }

        // Add built-in singletons (Math, JSON, Object, etc.)
        // These are namespaces that resolve to singleton instances when accessed as variables
        string[] singletonNames =
        [
            BuiltInNames.Math, BuiltInNames.JSON, BuiltInNames.Object,
            BuiltInNames.Number, BuiltInNames.String, BuiltInNames.Boolean, BuiltInNames.Symbol,
            BuiltInNames.Console, BuiltInNames.Process, BuiltInNames.GlobalThis,
            BuiltInNames.Reflect, BuiltInNames.Promise, BuiltInNames.Atomics,
            "Buffer",
            // WebCrypto global (#1063): bare `crypto` — an import binding shadows it.
            "crypto",
        ];
        foreach (var name in singletonNames)
        {
            var singleton = BuiltInRegistry.Instance.GetSingleton(name);
            if (singleton != null)
            {
                globals[name] = singleton;
            }
        }

        // Add built-in constructors as global variables (Map, Set, Date, RegExp, etc.)
        // Enables typeof Map, val instanceof Map, passing Map as value, Map.groupBy(), etc.
        foreach (var (name, factory) in BuiltInConstructorFactory.GetConstructors())
        {
            if (!globals.ContainsKey(name))
                globals[name] = new SharpTSBuiltInConstructor(name, factory);
        }

        // Expose global functions (parseFloat, parseInt, isNaN, isFinite,
        // structuredClone, setTimeout/clearTimeout, etc.) as first-class
        // callable values so they can be referenced by name — not just
        // invoked directly. CommonJS packages (lodash) alias `var
        // freeParseFloat = parseFloat`, and user code may do
        // `typeof parseFloat === 'function'`.
        string[] globalFunctionNames =
        [
            BuiltInNames.BigInt,
            BuiltInNames.Eval,
            BuiltInNames.ParseInt, BuiltInNames.ParseFloat,
            BuiltInNames.IsNaN, BuiltInNames.IsFinite,
            BuiltInNames.StructuredClone,
            BuiltInNames.EncodeURIComponent, BuiltInNames.DecodeURIComponent,
            BuiltInNames.Atob, BuiltInNames.Btoa,
            BuiltInNames.SetTimeout, BuiltInNames.ClearTimeout,
            BuiltInNames.SetInterval, BuiltInNames.ClearInterval,
            BuiltInNames.SetImmediate, BuiltInNames.ClearImmediate,
            BuiltInNames.QueueMicrotask,
        ];
        foreach (var name in globalFunctionNames)
        {
            if (!globals.ContainsKey(name))
                globals[name] = new SharpTSGlobalFunction(
                    name, name switch
                    {
                        BuiltInNames.ParseInt or BuiltInNames.StructuredClone => 2,
                        BuiltInNames.ParseFloat or BuiltInNames.BigInt or BuiltInNames.Eval
                            or BuiltInNames.EncodeURIComponent or BuiltInNames.DecodeURIComponent or BuiltInNames.QueueMicrotask
                            or BuiltInNames.Atob or BuiltInNames.Btoa => 1,
                        _ => 0
                    });
        }

        // Bind value-position globals for built-ins that were previously only
        // reachable through special-cased `new` expressions or member access
        // (#208): bare `AbortSignal`/`Intl`/`ReadableStream`/... otherwise
        // throw "Undefined variable".
        //
        // AbortSignal's static members route through the namespace registry.
        globals["AbortSignal"] = new SharpTSBuiltInConstructor("AbortSignal",
            _ => throw new Exception("Runtime Error: TypeError: AbortSignal cannot be constructed directly. Use AbortSignal.abort(), AbortSignal.timeout(), or AbortController."));

        // Web-streams constructors: the same singletons stream/web exports,
        // so `new ReadableStream(...)`, `ReadableStream.from(...)`, and
        // value-position references all share one identity.
        globals[BuiltInNames.ReadableStream] = Runtime.Types.SharpTSReadableStreamConstructor.Instance;
        globals[BuiltInNames.WritableStream] = Runtime.Types.SharpTSWritableStreamConstructor.Instance;
        globals[BuiltInNames.TransformStream] = Runtime.Types.SharpTSTransformStreamConstructor.Instance;

        // MessageChannel as a value (construction already worked by name).
        globals[BuiltInNames.MessageChannel] = WorkerBuiltIns.MessageChannelConstructor;

        // Symbol as a value-position global (#234): `typeof Symbol`,
        // `const f = Symbol`, and `(Symbol as any).species` need a real
        // binding. Its namespace is registered as non-singleton (member
        // access routes through SymbolBuiltIns via GetMember), so the
        // singleton loop above didn't bind it. The factory implements the
        // call form Symbol(description); JS has no `new Symbol()`.
        globals[BuiltInNames.Symbol] = new SharpTSBuiltInConstructor(
            BuiltInNames.Symbol,
            args => new SharpTSSymbol(args.Count > 0 && args[0] is not SharpTSUndefined
                ? args[0]?.ToString()
                : null));

        // Promise needs a bare-reference global so `x instanceof Promise`,
        // `typeof Promise === 'function'`, and stdlib modules that carry
        // Promise as a value can type-check/run. Its namespace is registered
        // as non-singleton (to preserve special `new Promise(executor)`
        // handling), so it wasn't picked up by the loops above. Register a
        // minimal constructor sentinel — `new Promise(executor)` has its
        // own dedicated path and does not route through this factory.
        if (!globals.ContainsKey(BuiltInNames.Promise))
        {
            globals[BuiltInNames.Promise] = PromiseConstructorSentinel;
        }

        return globals.ToFrozenDictionary();
    }

    /// <summary>
    /// Realm-owned Promise intrinsic data, retained across fresh evaluators of
    /// the same VM context without retaining evaluator or scheduler lifetime.
    /// </summary>
    private PromiseIntrinsicState? _promiseIntrinsicState;

    internal PromiseIntrinsicState PromiseRealmState
        => _promiseIntrinsicState ??= new(GetFunctionPrototype(), GetObjectPrototype(), GetObjectNamespace());

    internal SharpTSBuiltInConstructor PromiseGlobalValue =>
        (_environment.VmPromiseRealm ?? PromiseRealmState).Constructor;

    internal void UsePromiseIntrinsicState(PromiseIntrinsicState state)
    {
        _promiseIntrinsicState = state;
        if (_vmOwnedEvaluation) _environment.VmPromiseRealm = state;
        _functionPrototype = state.FunctionPrototype;
        _objectPrototype = state.ObjectPrototype;
        _objectNamespace = state.ObjectConstructor;
    }

    internal static PromiseIntrinsicState? GetPromiseConstructorState(object? constructor)
        => constructor is SharpTSBuiltInConstructor { PromiseRealm: { } realm }
            && ReferenceEquals(constructor, realm.Constructor) ? realm : null;

    // Other built-in constructor templates are process-wide singletons; their
    // own properties remain evaluator-local. Promise selects its retained realm
    // tables instead. Keep expandos here so assignments
    // such as `Promise.resolve = replacement` are observable without leaking to
    // another interpreter running in the same process.
    private Dictionary<SharpTSBuiltInConstructor, Dictionary<string, SharpTSPropertyDescriptor>>?
        _builtInConstructorProperties;
    private Dictionary<SharpTSBuiltInConstructor, HashSet<string>>?
        _deletedBuiltInConstructorProperties;

    private Dictionary<SharpTSBuiltInConstructor, Dictionary<string, SharpTSPropertyDescriptor>>?
        GetConstructorPropertyTable(SharpTSBuiltInConstructor constructor, bool create = false)
        => GetPromiseConstructorState(constructor) is { } realm
            ? realm.StringProperties : create ? (_builtInConstructorProperties ??= []) : _builtInConstructorProperties;

    private Dictionary<SharpTSBuiltInConstructor, HashSet<string>>?
        GetConstructorDeletedTable(SharpTSBuiltInConstructor constructor, bool create = false)
        => GetPromiseConstructorState(constructor) is { } realm
            ? realm.DeletedStringProperties : create ? (_deletedBuiltInConstructorProperties ??= []) : _deletedBuiltInConstructorProperties;

    private void SetBuiltInConstructorProperty(
        SharpTSBuiltInConstructor constructor,
        string name,
        object? value,
        bool strictMode = false)
    {
        if (GetPromiseConstructorState(constructor) is not null)
        {
            if (!SharpTSProxy.OrdinarySet(this, constructor, name, value, constructor) && strictMode)
                throw new Runtime.Exceptions.ThrowException(new SharpTSTypeError(
                    $"Cannot assign to property '{name}' of Promise"));
            return;
        }
        var propertiesByConstructor = GetConstructorPropertyTable(constructor);
        var deletedByConstructor = GetConstructorDeletedTable(constructor);
        bool hadOwnProperty = HasBuiltInConstructorOwnProperty(constructor, name);
        bool metadataName = name == "name"
            || name == "length" && HasBuiltInConstructorInitialInventory(constructor);
        if (metadataName
            && GetBuiltInConstructorOverlayDescriptor(constructor, name) is { Writable: false, HasGet: false, HasSet: false })
        {
            if (strictMode)
                throw new Runtime.Exceptions.ThrowException(new SharpTSTypeError(
                    $"Cannot assign to read only property '{name}' of function"));
            return;
        }
        if (metadataName && !hadOwnProperty)
        {
            object? prototype = GetPromiseConstructorState(constructor)?.FunctionPrototype ?? GetFunctionPrototype();
            for (int depth = 0; depth < 64 && prototype is not (null or SharpTSUndefined); depth++)
            {
                if (ObjectBuiltIns.OwnPropertyDescriptorOf(this, prototype, name) is { } inherited)
                {
                    if (TryAssignThroughDescriptor(inherited, constructor, name, value, strictMode)) return;
                    // A nearer writable data property permits an own shadow even when
                    // a farther prototype carries a readonly property or accessor.
                    break;
                }
                prototype = ObjectBuiltIns.PrototypeOf(this, prototype);
            }
        }
        if (propertiesByConstructor != null
            && propertiesByConstructor.TryGetValue(constructor, out var existingProperties)
            && existingProperties.TryGetValue(name, out var existing))
        {
            if (TryAssignThroughDescriptor(existing, constructor, name, value, strictMode))
                return;
            existing.Value = value;
            existing.HasValue = true;
            return;
        }

        if (!HasBuiltInConstructorInitialInventory(constructor)
            && deletedByConstructor != null
            && deletedByConstructor.TryGetValue(constructor, out var deleted))
        {
            deleted.Remove(name);
        }
        propertiesByConstructor ??= GetConstructorPropertyTable(constructor, create: true)!;
        if (!propertiesByConstructor.TryGetValue(constructor, out var properties))
        {
            properties = [];
            propertiesByConstructor[constructor] = properties;
        }
        properties[name] = new SharpTSPropertyDescriptor
        {
            Value = value,
            HasValue = true,
            Writable = true,
            HasWritable = true,
            Enumerable = !hadOwnProperty,
            HasEnumerable = true,
            Configurable = true,
            HasConfigurable = true,
        };
    }

    internal bool DefineBuiltInConstructorProperty(
        SharpTSBuiltInConstructor constructor,
        string name,
        SharpTSPropertyDescriptor descriptor)
    {
        var propertiesByConstructor = GetConstructorPropertyTable(constructor);
        var deletedByConstructor = GetConstructorDeletedTable(constructor);
        if (GetPromiseConstructorState(constructor) is { } realm)
        {
            var storage = new SharpTSObject([]);
            if (ObjectBuiltIns.OwnPropertyDescriptorOf(this, constructor, name) is { } current)
                storage.DefineProperty(name, current);
            if (!realm.SymbolProperties.IsExtensible) storage.PreventExtensions();
            if (!storage.DefineProperty(name, descriptor)) return false;
            descriptor = storage.GetOwnPropertyDescriptor(name)!;
        }
        else
        {
            var storage = new SharpTSObject([]);
            if (ObjectBuiltIns.OwnPropertyDescriptorOf(this, constructor, name) is { } current)
                storage.DefineProperty(name, current);
            if (!storage.DefineProperty(name, descriptor)) return false;
            descriptor = storage.GetOwnPropertyDescriptor(name)!;
        }
        if (!HasBuiltInConstructorInitialInventory(constructor)
            && deletedByConstructor != null
            && deletedByConstructor.TryGetValue(constructor, out var deleted))
        {
            deleted.Remove(name);
        }
        propertiesByConstructor ??= GetConstructorPropertyTable(constructor, create: true)!;
        if (!propertiesByConstructor.TryGetValue(constructor, out var properties))
        {
            properties = [];
            propertiesByConstructor[constructor] = properties;
        }
        properties[name] = descriptor;
        return true;
    }

    internal bool HasBuiltInConstructorOwnProperty(
        SharpTSBuiltInConstructor constructor, string name)
    {
        if (name == "prototype"
            && constructor.Name is BuiltInNames.Promise or BuiltInNames.RegExp)
        {
            return true;
        }
        if (GetBuiltInConstructorOverlayDescriptor(constructor, name) is not null)
            return true;
        return !IsBuiltInConstructorPropertyDeleted(constructor, name)
            && constructor.GetMember(name) is not null;
    }

    internal SharpTSPropertyDescriptor? GetBuiltInConstructorOverlayDescriptor(
        SharpTSBuiltInConstructor constructor, string name)
    {
        var propertiesByConstructor = GetConstructorPropertyTable(constructor);
        if (propertiesByConstructor == null
            || !propertiesByConstructor.TryGetValue(constructor, out var properties)
            || !properties.TryGetValue(name, out var descriptor))
        {
            if (IsBuiltInConstructorPropertyDeleted(constructor, name)) return null;
            if (name == "name")
                return new SharpTSPropertyDescriptor(constructor.Name,
                    writable: false, enumerable: false, configurable: true);
            if (name == "length" && GetBuiltInConstructorInitialLength(constructor) is { } length)
                return new SharpTSPropertyDescriptor(length,
                    writable: false, enumerable: false, configurable: true);
            return null;
        }
        return descriptor;
    }

    internal IEnumerable<string> GetBuiltInConstructorEnumerableKeys(SharpTSBuiltInConstructor constructor)
    {
        var propertiesByConstructor = GetConstructorPropertyTable(constructor);
        if (propertiesByConstructor is null
            || !propertiesByConstructor.TryGetValue(constructor, out var properties))
            yield break;

        foreach (var name in properties.Keys.ToList())
            if (properties.TryGetValue(name, out var descriptor) && descriptor.Enumerable)
                yield return name;
    }

    internal bool DeleteBuiltInConstructorProperty(
        SharpTSBuiltInConstructor constructor, string name)
    {
        if (ObjectBuiltIns.OwnPropertyDescriptorOf(this, constructor, name) is { Configurable: false })
            return false;
        var propertiesByConstructor = GetConstructorPropertyTable(constructor);
        var deletedByConstructor = GetConstructorDeletedTable(constructor);
        if (propertiesByConstructor != null
            && propertiesByConstructor.TryGetValue(constructor, out var properties))
        {
            if (properties.TryGetValue(name, out var descriptor)
                && !descriptor.Configurable)
                return false;
            properties.Remove(name);
        }
        if (constructor.GetMember(name) is null && !IsBuiltInConstructorInitialProperty(constructor, name))
            return true;
        deletedByConstructor ??= GetConstructorDeletedTable(constructor, create: true)!;
        if (!deletedByConstructor.TryGetValue(constructor, out var deleted))
        {
            deleted = [];
            deletedByConstructor[constructor] = deleted;
        }
        deleted.Add(name);
        return true;
    }

    private bool IsBuiltInConstructorPropertyDeleted(
        SharpTSBuiltInConstructor constructor, string name)
        => GetConstructorDeletedTable(constructor)?.TryGetValue(constructor, out var deleted) == true
            && deleted.Contains(name);

    // Per-realm RegExp.prototype. Held on the Interpreter (not on the
    // process-wide SharpTSBuiltInConstructor singleton) so user mutations
    // — `delete RegExp.prototype[Symbol.split]`, `Object.defineProperty`,
    // etc. — stay scoped to this realm. Lazily populated on first read of
    // `RegExp.prototype`.
    private Runtime.Types.SharpTSObject? _regExpPrototype;
    internal Runtime.Types.SharpTSObject GetRegExpPrototype()
        => _regExpPrototype ??= Runtime.BuiltIns.RegExpBuiltIns.BuildPrototype();

    // Per-realm Symbol.for registry. Held on the Interpreter (not as a
    // process-wide static on SharpTSSymbol) so `Symbol.for(k)` returns a
    // symbol unique to this realm and `Symbol.keyFor` cannot leak
    // registrations across Interpreter instances. Each realm is its own agent
    // per ECMA-262, so a separate registry is the correct semantics — and it
    // removes a cross-thread data race: the old static was a plain Dictionary
    // mutated by every realm in the process, including concurrent worker
    // threads. Mirrors the per-realm RegExp.prototype (#101). Well-known
    // symbols (Symbol.iterator, …) are NOT in this registry; they remain
    // process-wide singletons. Lazily allocated; thread-confined to this
    // realm's execution thread, so no lock is needed.
    private Dictionary<string, Runtime.Types.SharpTSSymbol>? _symbolRegistry;
    private Dictionary<Runtime.Types.SharpTSSymbol, string>? _symbolReverseRegistry;

    /// <summary>
    /// Returns this realm's registered symbol for <paramref name="key"/>,
    /// creating and registering one on first use (ECMA-262 <c>Symbol.for</c>).
    /// </summary>
    internal Runtime.Types.SharpTSSymbol SymbolFor(string key)
    {
        _symbolRegistry ??= [];
        if (_symbolRegistry.TryGetValue(key, out var existing))
            return existing;

        var symbol = new Runtime.Types.SharpTSSymbol(key);
        _symbolRegistry[key] = symbol;
        (_symbolReverseRegistry ??= [])[symbol] = key;
        return symbol;
    }

    /// <summary>
    /// Returns the registry key for <paramref name="symbol"/> in this realm, or
    /// <c>null</c> if it was not produced by this realm's <c>Symbol.for</c>
    /// (ECMA-262 <c>Symbol.keyFor</c>).
    /// </summary>
    internal string? SymbolKeyFor(Runtime.Types.SharpTSSymbol symbol)
        => _symbolReverseRegistry is not null
            && _symbolReverseRegistry.TryGetValue(symbol, out var key)
            ? key
            : null;

    // Per-realm Math. Math is an extensible ECMA-262 object: guest code may add
    // properties (`Math.x = 1`), which must not leak across realms or race
    // across worker threads. Held per-Interpreter, mirroring RegExp.prototype
    // (#101). The base members (PI, sqrt, …) are stateless and resolved the
    // same way for every instance; only the per-instance `_extras` overlay
    // differs. Within a realm both the bare `Math` global and `globalThis.Math`
    // resolve to this one instance, so `Math === globalThis.Math` holds.
    private Runtime.Types.SharpTSMath? _math;
    internal Runtime.Types.SharpTSMath GetMath() => _math ??= new Runtime.Types.SharpTSMath();
    private Runtime.Types.SharpTSJSON? _json;
    internal Runtime.Types.SharpTSJSON GetJSON() => _json ??= new Runtime.Types.SharpTSJSON();
    private SharpTSReflect? _reflect;

    /// <summary>
    /// Resolves a per-realm mutable built-in intrinsic by its global name
    /// (currently <c>Math</c>). These are the built-ins moved off process-global
    /// singletons so a realm's guest mutations stay realm-local. Returns
    /// <c>false</c> for every other name, leaving normal global resolution
    /// unchanged.
    /// </summary>
    internal bool TryGetRealmIntrinsic(string name, out object? value)
    {
        if (BuiltInNames.IsErrorTypeName(name) || name == SharpTSDomException.TypeName)
        {
            value = GetErrorClass(name);
            return true;
        }
        if (name == "Object")
        {
            value = GetObjectNamespace();
            return true;
        }
        if (name == "Math")
        {
            value = GetMath();
            return true;
        }
        if (name == "JSON")
        {
            value = GetJSON();
            return true;
        }
        if (name == BuiltInNames.Reflect)
        {
            value = _reflect ??= new SharpTSReflect();
            return true;
        }
        if (name == BuiltInNames.Intl)
        {
            value = GetIntlNamespace();
            return true;
        }
        if (name == BuiltInNames.Console)
        {
            value = GetConsoleNamespace();
            return true;
        }
        if (name == BuiltInNames.String)
        {
            value = GetStringNamespace();
            return true;
        }
        if (name == BuiltInNames.Number)
        {
            value = GetNumberNamespace();
            return true;
        }
        if (name == BuiltInNames.Boolean)
        {
            value = GetBooleanNamespace();
            return true;
        }
        if (name == BuiltInNames.Array)
        {
            value = GetArrayGlobal();
            return true;
        }
        if (name == BuiltInNames.Iterator)
        {
            value = _iteratorConstructor ??= IteratorStaticBuiltIns.CreateConstructor(GetIteratorPrototype());
            return true;
        }
        if (name == BuiltInNames.ArrayBuffer)
        {
            value = GetArrayBufferConstructor();
            return true;
        }
        if (name == BuiltInNames.Uint8Array)
        {
            value = GetUint8ArrayConstructor();
            return true;
        }
        if (name == BuiltInNames.SharedArrayBuffer)
        {
            value = GetSharedArrayBufferConstructor();
            return true;
        }
        if (name == BuiltInNames.RegExp)
        {
            value = RegExpConstructorObject;
            return true;
        }
        if (name == BuiltInNames.Promise)
        {
            value = PromiseGlobalValue;
            return true;
        }
        value = null;
        return false;
    }

    /// <summary>
    /// Names of the per-realm mutable built-ins resolved off the Interpreter
    /// rather than the shared global-constants table or the namespace
    /// fast-path. Used to keep all resolution routes (bare global, namespace
    /// member access, <c>globalThis</c>) pointing at the one realm instance so
    /// method identity holds (<c>Math.max === Math.max</c>).
    /// </summary>
    internal static bool IsRealmIntrinsicName(string name)
        => name is BuiltInNames.Console or BuiltInNames.Intl or BuiltInNames.Reflect or BuiltInNames.Uint8Array or "Object" or "Math" or "JSON" or "String" or "Number" or "Boolean" or "Array" or "ArrayBuffer" or "SharedArrayBuffer" or "RegExp" or "Promise"
            || name == BuiltInNames.Iterator || BuiltInNames.IsErrorTypeName(name);

    // Per-realm String/Number/Boolean.prototype. Each is an extensible ECMA-262
    // object carrying a guest-writable _extras bag, so — like Math and
    // RegExp.prototype (#101) — it is held per-Interpreter: guest writes
    // (`String.prototype.x = …`, indexed/`length` assignments Test262 makes
    // before calling Array.prototype.* on a primitive) stay realm-local and
    // don't race across worker threads. The namespace objects
    // (String/Number/Boolean themselves) are immutable and stay shared
    // singletons; only the mutable prototypes are per-realm.
    private Runtime.Types.SharpTSStringPrototype? _stringPrototype;
    private Runtime.Types.SharpTSNumberPrototype? _numberPrototype;
    private Runtime.Types.SharpTSBooleanPrototype? _booleanPrototype;
    private Runtime.Types.SharpTSBigIntPrototype? _bigIntPrototype;
    private Runtime.Types.SharpTSSymbolPrototype? _symbolPrototype;
    private Runtime.Types.SharpTSArrayPrototype? _arrayPrototype;
    private BuiltInMethod? _argumentsCalleeThrower;
    private Runtime.Types.SharpTSObject? _arrayBufferPrototype;
    private Runtime.Types.SharpTSFunctionPrototype? _functionPrototype;
    private Runtime.Types.SharpTSObjectPrototype? _objectPrototype;
    private Runtime.Types.SharpTSDate? _datePrototype;
    private Runtime.Types.SharpTSObjectNamespace? _objectNamespace;
    private Runtime.Types.SharpTSObject? _consoleNamespace;
    private SharpTSObject? _intlNamespace;

    // This actual console value contains only the existing static method objects.
    // Persistent VM realm data therefore keeps no evaluator or writer delegate.
    internal Runtime.Types.SharpTSObject GetConsoleNamespace() => _consoleNamespace ??= new(
        ConsoleBuiltIns.MemberNames.ToDictionary(static name => name,
            static name => ConsoleBuiltIns.GetMember(name), StringComparer.Ordinal));

    private SharpTSObject GetIntlNamespace()
    {
        if (_intlNamespace is not null) return _intlNamespace;
        var intl = new SharpTSObject([]);
        foreach (var name in BuiltInNames.IntlConstructorNames)
        {
            intl.DefineProperty(name, new SharpTSPropertyDescriptor
            {
                Value = BuiltInRegistry.Instance.GetStaticMethod(BuiltInNames.Intl, name), HasValue = true,
                Writable = true, HasWritable = true,
                HasEnumerable = true, Configurable = true, HasConfigurable = true,
            });
        }
        return _intlNamespace = intl;
    }
    // The String/Number/Boolean constructor objects. Ordinary and extensible per ECMA-262,
    // so they carry a guest-writable expando bag and — like Math/JSON/Object — are held
    // per-Interpreter: `Number.foo = 1` in one program must not be visible to the next one
    // sharing the process.
    private Runtime.Types.SharpTSStringNamespace? _stringNamespace;
    private Runtime.Types.SharpTSNumberNamespace? _numberNamespace;
    private Runtime.Types.SharpTSBooleanNamespace? _booleanNamespace;
    private Runtime.Types.SharpTSArrayGlobal? _arrayGlobal;
    private Dictionary<string, Runtime.Types.SharpTSErrorClass>? _errorClasses;
    // Each prototype is linked back to this realm's constructor object on creation, so
    // `String.prototype.constructor === String` holds — both sides resolve per-realm.
    internal Runtime.Types.SharpTSStringPrototype GetStringPrototype()
        => _stringPrototype ??= new() { RealmConstructor = GetStringNamespace() };
    internal Runtime.Types.SharpTSNumberPrototype GetNumberPrototype()
        => _numberPrototype ??= new() { RealmConstructor = GetNumberNamespace() };
    internal Runtime.Types.SharpTSBooleanPrototype GetBooleanPrototype()
        => _booleanPrototype ??= new() { RealmConstructor = GetBooleanNamespace() };
    internal Runtime.Types.SharpTSBigIntPrototype GetBigIntPrototype()
        => _bigIntPrototype ??= new()
        {
            RealmConstructor = _globalConstants[BuiltInNames.BigInt],
        };
    internal Runtime.Types.SharpTSSymbolPrototype GetSymbolPrototype()
        => _symbolPrototype ??= new()
        {
            RealmConstructor = _globalConstants[BuiltInNames.Symbol],
        };
    internal BuiltInMethod GetArgumentsCalleeThrower()
    {
        if (_argumentsCalleeThrower is { } existing) return existing;

        var thrower = new BuiltInMethod("", 0, int.MaxValue, static (_, _, _) =>
            throw new ThrowException(new SharpTSTypeError(
                "Cannot access 'callee' on an unmapped arguments object"))).AsNonConstructor().MarkRealmOwned();
        thrower.OwnPropertyStorage.Freeze();
        return _argumentsCalleeThrower = thrower;
    }

    internal Runtime.Types.SharpTSArrayPrototype GetArrayPrototype()
    {
        if (_arrayPrototype is null)
        {
            _arrayPrototype = new();
            _arrayPrototype.RealmConstructor = GetArrayGlobal();
            _arrayGlobal!.RealmPrototype = _arrayPrototype;
        }
        return _arrayPrototype;
    }
    private ArrayBufferConstructorImpl? _arrayBufferConstructor;
    internal ArrayBufferConstructorImpl GetArrayBufferConstructor()
    {
        if (_arrayBufferConstructor is null)
        {
            // Seed the constructor in native key order without recursively
            // constructing either side of its prototype backlink.
            _arrayBufferPrototype = new Runtime.Types.SharpTSObject([]);
            _arrayBufferConstructor = new ArrayBufferConstructorImpl(this, _arrayBufferPrototype);
            _arrayBufferPrototype.DefineProperty("constructor", new Runtime.Types.SharpTSPropertyDescriptor(
                _arrayBufferConstructor,
                writable: true, enumerable: false, configurable: true));
            var byteLength = BuiltInMethod.CreateV2("get byteLength", 0, static (_, receiver, _) =>
                receiver.ToObject() is SharpTSArrayBuffer buffer
                    ? RuntimeValue.FromNumber(buffer.ByteLength)
                    : throw new ThrowException(new SharpTSTypeError("ArrayBuffer byteLength called on incompatible receiver"))).AsNonConstructor();
            _arrayBufferPrototype.DefineProperty("byteLength", SharpTSPropertyDescriptor.ForGetter(byteLength));
            var slice = BuiltInMethod.CreateV2("slice", 0, int.MaxValue, static (interpreter, receiver, args) =>
            {
                if (receiver.ToObject() is not SharpTSArrayBuffer buffer)
                    throw new ThrowException(new SharpTSTypeError("ArrayBuffer.prototype.slice called on incompatible receiver"));
                if (buffer.IsDetached)
                    throw new ThrowException(new SharpTSTypeError("Cannot perform ArrayBuffer.prototype.slice on a detached ArrayBuffer"));
                int begin = args.IsEmpty ? 0 : ArrayBuiltIns.ToIntegerOrInfinityAsInt(interpreter, args[0].ToObject());
                int? end = args.Length < 2 || args[1].IsUndefined
                    ? null : ArrayBuiltIns.ToIntegerOrInfinityAsInt(interpreter, args[1].ToObject());
                if (buffer.IsDetached)
                    throw new ThrowException(new SharpTSTypeError("Cannot perform ArrayBuffer.prototype.slice on a detached ArrayBuffer"));
                return RuntimeValue.FromObject(buffer.Slice(begin, end));
            }).WithSpecLength(2).AsNonConstructor().MarkRealmOwned();
            _arrayBufferPrototype.DefineProperty("slice", new SharpTSPropertyDescriptor(
                slice, writable: true, enumerable: false, configurable: true));
            _arrayBufferPrototype.DefineProperty(SharpTSSymbol.ToStringTag,
                new SharpTSPropertyDescriptor(value: BuiltInNames.ArrayBuffer, configurable: true));
        }
        return _arrayBufferConstructor;
    }

    internal Runtime.Types.SharpTSObject GetArrayBufferPrototype()
    {
        GetArrayBufferConstructor();
        return _arrayBufferPrototype!;
    }

    private SharedArrayBufferConstructorImpl? _sharedArrayBufferConstructor;
    private SharpTSObject? _sharedArrayBufferPrototype;

    private SharedArrayBufferConstructorImpl GetSharedArrayBufferConstructor()
    {
        if (_sharedArrayBufferConstructor is null)
        {
            var prototype = _sharedArrayBufferPrototype = new SharpTSObject([]);
            _sharedArrayBufferConstructor = new SharedArrayBufferConstructorImpl(prototype);
            prototype.DefineProperty("constructor", new SharpTSPropertyDescriptor(
                _sharedArrayBufferConstructor, writable: true, enumerable: false, configurable: true));
            var length = BuiltInMethod.CreateV2("get byteLength", 0, static (_, receiver, _) =>
                receiver.ToObject() is SharpTSSharedArrayBuffer buffer
                    ? RuntimeValue.FromNumber(buffer.ByteLength)
                    : throw new ThrowException(new SharpTSTypeError("SharedArrayBuffer byteLength called on incompatible receiver"))).AsNonConstructor();
            prototype.DefineProperty("byteLength", SharpTSPropertyDescriptor.ForGetter(length));
            var slice = BuiltInMethod.CreateV2("slice", 0, int.MaxValue, static (interpreter, receiver, args) =>
            {
                if (receiver.ToObject() is not SharpTSSharedArrayBuffer buffer)
                    throw new ThrowException(new SharpTSTypeError("SharedArrayBuffer.prototype.slice called on incompatible receiver"));
                int begin = args.IsEmpty ? 0 : ArrayBuiltIns.ToIntegerOrInfinityAsInt(interpreter, args[0].ToObject());
                int? end = args.Length < 2 || args[1].IsUndefined
                    ? null : ArrayBuiltIns.ToIntegerOrInfinityAsInt(interpreter, args[1].ToObject());
                return RuntimeValue.FromObject(buffer.Slice(begin, end));
            }).WithSpecLength(2).AsNonConstructor().MarkRealmOwned();
            prototype.DefineProperty("slice", new SharpTSPropertyDescriptor(
                slice, writable: true, enumerable: false, configurable: true));
        }
        return _sharedArrayBufferConstructor;
    }

    internal SharpTSObject GetSharedArrayBufferPrototype()
    {
        GetSharedArrayBufferConstructor();
        return _sharedArrayBufferPrototype!;
    }
    internal Runtime.Types.SharpTSFunctionPrototype GetFunctionPrototype() => _functionPrototype ??= new();
    internal Runtime.Types.SharpTSObjectPrototype GetObjectPrototype()
        => _objectPrototype ??= new() { RealmConstructor = GetObjectNamespace() };
    internal Runtime.Types.SharpTSDate GetDatePrototype()
    {
        if (_datePrototype is null)
        {
            _datePrototype = new(double.NaN) { IsPrototype = true };
            _datePrototype.DefineExtraProperty("constructor", new Runtime.Types.SharpTSPropertyDescriptor(
                _globalConstants[BuiltInNames.Date],
                writable: true, enumerable: false, configurable: true));
        }
        return _datePrototype;
    }
    internal Runtime.Types.SharpTSObjectNamespace GetObjectNamespace() => _objectNamespace ??= new();
    internal Runtime.Types.SharpTSStringNamespace GetStringNamespace()
        => _stringNamespace ??= new() { RealmPrototypeFactory = GetStringPrototype };
    internal Runtime.Types.SharpTSNumberNamespace GetNumberNamespace()
    {
        if (_numberNamespace is null)
        {
            _numberNamespace = new() { RealmPrototypeFactory = GetNumberPrototype };
            // Number.parseInt / Number.parseFloat are aliases of the corresponding
            // global function objects, not merely equivalent implementations.
            _numberNamespace.SetRealmBuiltInAlias(
                BuiltInNames.ParseInt, _globalConstants[BuiltInNames.ParseInt]);
            _numberNamespace.SetRealmBuiltInAlias(
                BuiltInNames.ParseFloat, _globalConstants[BuiltInNames.ParseFloat]);
        }
        return _numberNamespace;
    }
    internal Runtime.Types.SharpTSBooleanNamespace GetBooleanNamespace()
        => _booleanNamespace ??= new() { RealmPrototypeFactory = GetBooleanPrototype };
    internal Runtime.Types.SharpTSArrayGlobal GetArrayGlobal()
    {
        if (_arrayGlobal is null)
        {
            _arrayGlobal = new();
            if (_arrayPrototype is null)
                _arrayPrototype = new() { RealmConstructor = _arrayGlobal };
            _arrayGlobal.RealmPrototype = _arrayPrototype;
        }
        return _arrayGlobal;
    }
    internal Runtime.Types.SharpTSPromisePrototype GetPromisePrototype() => PromiseRealmState.Prototype;

    /// <summary>
    /// Returns this realm's Error constructor. Error constructors and their prototype
    /// objects are ordinary mutable objects, so sharing them through the process-wide
    /// globals table lets one program's prototype writes leak into every later program
    /// hosted by the same Test262 worker.
    /// </summary>
    internal Runtime.Types.SharpTSErrorClass GetErrorClass(string errorTypeName)
    {
        if (_errorClasses is null)
        {
            var errorClass = new Runtime.Types.SharpTSErrorClass(BuiltInNames.Error, null);
            _errorClasses = new Dictionary<string, Runtime.Types.SharpTSErrorClass>(StringComparer.Ordinal)
            {
                [BuiltInNames.Error] = errorClass,
                [SharpTSDomException.TypeName] = new SharpTSDomExceptionClass(errorClass),
            };
            foreach (var name in BuiltInNames.ErrorTypeNames)
            {
                if (name != BuiltInNames.Error)
                    _errorClasses[name] = new Runtime.Types.SharpTSErrorClass(name, errorClass);
            }
        }

        return _errorClasses[errorTypeName];
    }

    // Per-realm globalThis. The global object holds guest-assigned properties
    // (`globalThis.x = …`), which must stay realm-local and not race across
    // worker threads, so each Interpreter owns its own — like RegExp.prototype
    // (#101), Math, and the primitive prototypes. Built-in namespaces (Math,
    // JSON, …) are still resolved live through the shared BuiltInRegistry, so
    // `globalThis.JSON === JSON` and `globalThis.Math === Math` still hold; only
    // the user-property bag is per-realm. Bare `globalThis` and the Node
    // `global` alias resolve here (see LookupVariableRV), and sloppy-mode `this`
    // binds to it.
    private Runtime.Types.SharpTSGlobalThis? _globalThis;
    internal Runtime.Types.SharpTSGlobalThis GlobalThis => _globalThis ??= CreateRealmGlobalThis();

    private object? ResolveGlobalObjectIntrinsic(string name) =>
        TryGetRealmIntrinsic(name, out var intrinsic) ? intrinsic
            : _globalConstants.TryGetValue(name, out var global)
                && (global is SharpTSBuiltInConstructor or IBuiltInTypeConstructor || name is
                    BuiltInNames.ParseInt or BuiltInNames.ParseFloat or BuiltInNames.Eval or BuiltInNames.IsNaN
                    or BuiltInNames.StructuredClone or BuiltInNames.EncodeURIComponent or BuiltInNames.DecodeURIComponent
                    or BuiltInNames.Undefined or BuiltInNames.NaN or BuiltInNames.Infinity) ? global : null;

    private SharpTSGlobalThis CreateRealmGlobalThis()
    {
        var globalThis = new SharpTSGlobalThis(ResolveGlobalObjectIntrinsic);
        globalThis.DefineProperty(SharpTSDomException.TypeName, new SharpTSPropertyDescriptor(
            value: GetErrorClass(SharpTSDomException.TypeName), writable: true, configurable: true));
        globalThis.DefineProperty(BuiltInNames.Intl, new SharpTSPropertyDescriptor
        {
            Value = GetIntlNamespace(), HasValue = true,
            Writable = true, HasWritable = true,
            HasEnumerable = true, Configurable = true, HasConfigurable = true,
        });
        var buffer = RuntimeValue.FromObject(SharpTSBufferConstructor.Instance);
        var getter = BuiltInMethod.CreateV2("get", 0, int.MaxValue, (_, _, _) => buffer);
        var setter = BuiltInMethod.CreateV2("set", 0, int.MaxValue, (_, _, args) =>
        {
            buffer = args.IsEmpty ? RuntimeValue.Undefined : args[0];
            return RuntimeValue.Undefined;
        }).WithSpecLength(1);
        globalThis.DefineProperty("Buffer", new SharpTSPropertyDescriptor
        {
            HasGet = true, Get = getter, RawGet = getter,
            HasSet = true, Set = setter, RawSet = setter,
            HasEnumerable = true, HasConfigurable = true, Configurable = true
        });
        // Node timer and Base64 globals are enumerable, mutable own data slots.
        // Use the same function values as bare-name lookup, so descriptors,
        // replacement and deletion share the global object's storage.
        foreach (string name in new[]
        {
            BuiltInNames.Atob, BuiltInNames.Btoa,
            BuiltInNames.SetTimeout, BuiltInNames.ClearTimeout,
            BuiltInNames.SetInterval, BuiltInNames.ClearInterval,
            BuiltInNames.SetImmediate, BuiltInNames.ClearImmediate,
            BuiltInNames.QueueMicrotask,
        })
        {
            globalThis.DefineProperty(name, new SharpTSPropertyDescriptor
            {
                Value = _globalConstants[name], HasValue = true,
                Writable = true, HasWritable = true,
                Enumerable = true, HasEnumerable = true,
                Configurable = true, HasConfigurable = true,
            });
        }
        return globalThis;
    }

    /// <summary>
    /// Resolves <c>String</c>/<c>Number</c>/<c>Boolean</c><c>.prototype</c> to
    /// this realm's prototype instance when <paramref name="obj"/> is the
    /// corresponding built-in namespace, so the read is realm-local rather than
    /// the shared singleton. Returns <c>false</c> for any other receiver,
    /// leaving normal member resolution unchanged.
    /// </summary>
    private bool TryGetRealmPrototypeForNamespace(object? obj, out object? prototype)
    {
        switch (obj)
        {
            case Runtime.Types.SharpTSStringNamespace:
                prototype = GetStringPrototype();
                return true;
            case Runtime.Types.SharpTSNumberNamespace:
                prototype = GetNumberPrototype();
                return true;
            case Runtime.Types.SharpTSBooleanNamespace:
                prototype = GetBooleanPrototype();
                return true;
            case Runtime.Types.SharpTSGlobalFunction { Name: BuiltInNames.BigInt }:
                prototype = GetBigIntPrototype();
                return true;
            case Runtime.Types.SharpTSArrayGlobal:
                prototype = GetArrayPrototype();
                return true;
            case Runtime.Types.SharpTSFunctionGlobal:
                prototype = GetFunctionPrototype();
                return true;
            case Runtime.Types.SharpTSObjectNamespace:
                prototype = GetObjectPrototype();
                return true;
            case Runtime.Types.SharpTSBuiltInConstructor { Name: BuiltInNames.Date }:
                prototype = GetDatePrototype();
                return true;
            default:
                prototype = null;
                return false;
        }
    }

}
