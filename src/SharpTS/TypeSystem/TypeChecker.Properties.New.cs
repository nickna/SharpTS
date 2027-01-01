using SharpTS.TypeSystem.Exceptions;
using SharpTS.Parsing;
using SharpTS.Runtime.BuiltIns;

namespace SharpTS.TypeSystem;

/// <summary>
/// Constructor and instantiation type checking.
/// </summary>
/// <remarks>
/// Contains handler for new expressions:
/// CheckNew - handles built-in types (Date, RegExp, Map, Set, WeakMap, WeakSet) and user-defined classes,
/// as well as interfaces with constructor signatures.
/// </remarks>
public partial class TypeChecker
{
    private readonly Dictionary<string, BindingSymbol> _defaultLibraryTypedArrayBindings = new(StringComparer.Ordinal);

    // An ordinary array literal combines the types of both entry positions.
    // Keep the key and value candidates separate for Map and WeakMap inference.
    private (TypeInfo Key, TypeInfo Value)? InferMapEntryTypes(Expr entries, TypeInfo input)
    {
        if (UnwrapTransparentForWidening(entries) is Expr.ArrayLiteral { Elements.Count: > 0 } pairs)
        {
            TypeInfo keys = TypeInfo.Never.Shared, values = TypeInfo.Never.Shared;
            foreach (var pair in pairs.Elements)
            {
                if (pair is not Expr.ArrayLiteral { Elements: [var key, var value] } ||
                    key is Expr.Spread || value is Expr.Spread ||
                    _typeMap.Get(key) is not { } keyType || _typeMap.Get(value) is not { } valueType)
                    return null;
                keys = CreateUnion(keys, WidenLiteralType(keyType));
                values = CreateUnion(values, WidenLiteralType(valueType));
            }
            return (keys, values);
        }
        if (TryGetIterableElementType(input, out var element) &&
            element is TypeInfo.Tuple { ElementTypes: [var k, var v] })
            return (k, v);
        return null;
    }

    private bool IsIntrinsicErrorConstructor(string name) =>
        BuiltInNames.IsErrorTypeName(name) &&
        (_environment.GetValueBinding(name) is not { } binding ||
            _defaultLibraryErrorBindings.TryGetValue(name, out var intrinsic) && ReferenceEquals(binding, intrinsic));

    // Error constructors have identical call and construct signatures.
    private TypeInfo CheckErrorArguments(string name, IReadOnlyList<Expr> arguments, bool construct)
    {
        bool aggregate = name == BuiltInNames.AggregateError;
        string displayName = construct ? name + " constructor" : name + "()";
        int maxArgs = aggregate ? 3 : 2;
        // CheckSpread returns the container type. Expand only spread positions, so a
        // tuple passed directly is still a single iterable and arguments are checked once.
        var expanded = arguments.Any(argument => argument is Expr.Spread)
            ? GenericTupleArguments(arguments, arguments.Select(CheckExpr).ToList(), line: null)
            : null;
        int count = expanded?.Count ?? arguments.Count;
        if (count > maxArgs)
            throw new TypeCheckException($"{displayName} accepts at most {maxArgs} argument(s).", tsCode: "TS2554");

        if (aggregate)
        {
            if (count == 0)
                throw new TypeCheckException($"{displayName} requires an iterable argument.", tsCode: "TS2554");

            // An open spread cannot guarantee the required first argument. Preserve
            // the existing dynamic invocation path when the spread has type any.
            if (expanded?[0] is { Spread: true, Type: not TypeInfo.Any })
                throw new TypeCheckException("A spread argument must either have a tuple type or be passed to a rest parameter.", tsCode: "TS2556");

            if (expanded?[0].Optional == true)
                throw new TypeCheckException($"{displayName} requires an iterable argument, but the first tuple element is optional.", tsCode: "TS2345");

            var errors = expanded?[0].Type ?? CheckExpr(arguments[0]);
            if (!IsTypeOfKind(errors, t => t is TypeInfo.Tuple or TypeInfo.Never || TryGetIterableElementType(t, out _)))
                throw new TypeCheckException($"AggregateError first argument must be iterable, got '{errors}'.", tsCode: "TS2345");
        }

        int messageIndex = aggregate ? 1 : 0;
        if (count > messageIndex)
        {
            var message = expanded?[messageIndex].Type ?? CheckExpr(arguments[messageIndex]);
            if (!IsTypeOfKind(message, t => t is TypeInfo.String or TypeInfo.StringLiteral or TypeInfo.Undefined))
                throw new TypeCheckException($"{name} message must be a string, got '{message}'.", tsCode: "TS2345");
        }
        if (expanded is null && count == maxArgs)
            CheckExpr(arguments[^1]); // options

        return new TypeInfo.Error(name);
    }

    private bool IsIntrinsicTypedArrayConstructorBinding(string name) =>
        _environment.GetValueBinding(name) is not { } binding
        || _defaultLibraryTypedArrayBindings.TryGetValue(name, out var intrinsic)
            && ReferenceEquals(binding, intrinsic);

    /// <summary>
    /// Finds the nearest constructor while composing every instantiated ancestor.
    /// Keeps the original signature identity for editor candidate selection.
    /// </summary>
    private (TypeInfo? Constructor, Dictionary<string, TypeInfo> Substitutions) FindInheritedConstructor(
        TypeInfo classType, Dictionary<string, TypeInfo> substitutions)
    {
        TypeInfo? current = classType;
        HashSet<TypeInfo> visited = new(ReferenceEqualityComparer.Instance);
        for (int depth = 0; current != null && depth < 256; depth++)
        {
            ThrowIfCancellationRequested();
            if (!visited.Add(current)) break;

            if (current is TypeInfo.InstantiatedGeneric
                { GenericDefinition: TypeInfo.GenericClass generic } instantiated)
            {
                // Evaluate all arguments in the incoming scope before replacing
                // it with this owner's parameters, including repeated names.
                var arguments = instantiated.TypeArguments
                    .Select(argument => SubstituteConstructorMember(argument, substitutions)).ToList();
                substitutions = GenericClassSubs(generic, arguments);
            }

            // Handle MutableClass placeholders (e.g. Any-typed superclasses like Error)
            if (current is TypeInfo.MutableClass mc && mc.Methods.TryGetValue("constructor", out var mcCtor))
                return (mcCtor, substitutions);

            var methods = GetMethods(current);
            if (methods?.TryGetValue("constructor", out var ctor) == true)
                return (ctor, substitutions);
            current = GetSuperclass(current);
        }
        return (null, substitutions);
    }

    /// <summary>
    /// Computes the substitution map for inherited member types. When the member
    /// is declared on a generic-class instantiation in the inheritance chain (e.g. <c>Mixed&lt;X&gt; extends
    /// Triple&lt;string, X, number&gt;</c>), maps that class's parameters to its type arguments and resolves
    /// those through <paramref name="currentSubs"/> (the subclass's own bindings), composing the two
    /// (so <c>B := X</c> then <c>X := boolean</c> ⇒ <c>B := boolean</c>). When the member is the class's
    /// own (owner is not an instantiation), returns <paramref name="currentSubs"/> unchanged.
    /// </summary>
    private Dictionary<string, TypeInfo> ComposeInheritedClassSubs(TypeInfo? owningClass, Dictionary<string, TypeInfo> currentSubs)
    {
        if (owningClass is TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass gc } ig)
        {
            Dictionary<string, TypeInfo> composed = [];
            for (int i = 0; i < gc.TypeParams.Count && i < ig.TypeArguments.Count; i++)
                composed[gc.TypeParams[i].Name] = Substitute(ig.TypeArguments[i], currentSubs);
            return composed;
        }
        return currentSubs;
    }

    /// <summary>
    /// Extracts the simple class name from a new expression callee for error messages.
    /// </summary>
    private static string GetCalleeClassName(Expr callee)
    {
        return callee switch
        {
            Expr.Variable v => v.Name.Lexeme,
            Expr.Get g => GetCalleeClassName(g.Object) + "." + g.Name.Lexeme,
            Expr.Grouping gr => GetCalleeClassName(gr.Expression),
            _ => "<expression>"
        };
    }

    /// <summary>
    /// Checks if the callee is a simple identifier (not a member access or complex expression).
    /// </summary>
    private static bool IsSimpleIdentifier(Expr callee) => callee is Expr.Variable;

    /// <summary>
    /// Gets the simple class name from a Variable callee, or null if not a simple identifier.
    /// </summary>
    private static string? GetSimpleClassName(Expr callee)
    {
        return callee is Expr.Variable v ? v.Name.Lexeme : null;
    }

    private TypeInfo CheckNew(Expr.New newExpr)
    {
        using var invocationAttempt = BeginEditorInvocation(newExpr, EditorInvocationKind.New, newExpr.Arguments);
        TypeInfo result = CheckNewCore(newExpr);
        invocationAttempt?.Succeed(result);
        return result;
    }

    private TypeInfo CheckNewCore(Expr.New newExpr)
    {
        // Compatibility constructor fast paths may not call CheckExpr on a
        // bare callee. Still retain its existing lexical identity so imported
        // native constructors remain distinct from same-named local values.
        Expr callee = UnwrapTransparentForWidening(newExpr.Callee);
        while (callee is Expr.NonNullAssertion assertion)
            callee = UnwrapTransparentForWidening(assertion.Expression);
        if (callee is Expr.Variable variable)
        {
            BindValueUse(variable.Name);
            if (IsSourceImportBinding(variable.Name.Lexeme) &&
                _environment.Get(variable.Name.Lexeme) is TypeInfo.Interface { IsConstructable: false })
                throw new TypeCheckException("This expression is not constructable.",
                    variable.Name.Line, tsCode: "TS2351");
        }
        // Built-in types only apply when callee is a simple identifier
        bool isSimpleName = IsSimpleIdentifier(newExpr.Callee);
        string? simpleClassName = GetSimpleClassName(newExpr.Callee);

        // `new Symbol()` — the Symbol function's call signature returns a (non-void) symbol and it
        // has no construct signature, so calling it with `new` is TS2350.
        if (isSimpleName && simpleClassName == "Symbol")
        {
            throw new TypeCheckException("Only a void function can be called with the 'new' keyword.", tsCode: "TS2350");
        }

        // Handle new Date() constructor
        if (isSimpleName && simpleClassName == "Date")
        {
            // Date() accepts 0-7 arguments
            if (newExpr.Arguments.Count > 7)
            {
                throw new TypeCheckException("Date constructor accepts at most 7 arguments.", tsCode: "TS2554");
            }

            // Validate argument types
            foreach (var arg in newExpr.Arguments)
            {
                var argType = CheckExpr(arg);
                // First argument can be number (milliseconds) or string (ISO string)
                // Remaining arguments must be numbers (year, month, day, hours, minutes, seconds, ms)
                if (newExpr.Arguments.Count == 1)
                {
                    if (!IsNumber(argType) && !IsString(argType) && argType is not TypeInfo.Any)
                    {
                        throw new TypeCheckException($" Date constructor single argument must be a number or string, got '{argType}'.", tsCode: "TS2345");
                    }
                }
                else if (!IsNumber(argType) && argType is not TypeInfo.Any)
                {
                    throw new TypeCheckException($" Date constructor arguments must be numbers, got '{argType}'.", tsCode: "TS2345");
                }
            }

            return TypeInfo.Date.Shared;
        }

        // Handle new RegExp() constructor
        if (isSimpleName && simpleClassName == "RegExp")
        {
            // RegExp() accepts 0-2 arguments (pattern, flags)
            if (newExpr.Arguments.Count > 2)
            {
                throw new TypeCheckException("RegExp constructor accepts at most 2 arguments.", tsCode: "TS2554");
            }

            // Validate argument types. ECMA-262 21.2.3.1: undefined pattern/flags
            // is treated as the empty string (`new RegExp(undefined) === /(?:)/`).
            if (newExpr.Arguments.Count >= 1)
            {
                var patternType = CheckExpr(newExpr.Arguments[0]);
                // With a loaded library, RegExp is its global interface, not one of the same name in a namespace.
                var declaredRegExp = _globalDeclarationEnvironment?.GetTypeBinding("RegExp");
                if (!IsTypeOfKind(patternType, t => t is TypeInfo.String or TypeInfo.StringLiteral
                    or TypeInfo.RegExp or TypeInfo.Undefined or TypeInfo.Null
                    || ReferenceEquals(RefreshCompletedInterfaceBinding(t), declaredRegExp)))
                {
                    throw new TypeCheckException($" RegExp pattern must be a string or a RegExp, got '{patternType}'.", tsCode: "TS2345");
                }
            }

            if (newExpr.Arguments.Count == 2)
            {
                var flagsType = CheckExpr(newExpr.Arguments[1]);
                if (!IsTypeOfKind(flagsType, t => t is TypeInfo.String or TypeInfo.StringLiteral
                    or TypeInfo.Undefined or TypeInfo.Null))
                {
                    throw new TypeCheckException($" RegExp flags must be a string, got '{flagsType}'.", tsCode: "TS2345");
                }
            }

            return TypeInfo.RegExp.Shared;
        }

        // Handle new Map() and new Map<K, V>() constructor
        if (isSimpleName && simpleClassName == "Map")
        {
            // Map() accepts 0-1 arguments (optional iterable of entries)
            if (newExpr.Arguments.Count > 1)
            {
                throw new TypeCheckException("Map constructor accepts at most 1 argument.", tsCode: "TS2554");
            }

            var input = newExpr.Arguments is [var entries] ? CheckExpr(entries) : null;

            // Determine key and value types from type arguments or default to any
            TypeInfo keyType = TypeInfo.Any.Shared;
            TypeInfo valueType = TypeInfo.Any.Shared;

            if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count == 2)
            {
                keyType = ResolveTypeArg(newExpr.TypeArgs, newExpr.TypeArgNodes, 0);
                valueType = ResolveTypeArg(newExpr.TypeArgs, newExpr.TypeArgNodes, 1);
            }
            else if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count != 0)
            {
                throw new TypeCheckException("Map requires exactly 2 type arguments: Map<K, V>", tsCode: "TS2314");
            }
            else if (input is not null && InferMapEntryTypes(newExpr.Arguments[0], input) is { } inferred)
            {
                (keyType, valueType) = inferred;
            }

            return new TypeInfo.Map(keyType, valueType);
        }

        // Handle new Set() and new Set<T>() constructor
        if (isSimpleName && simpleClassName == "Set")
        {
            // Set() accepts 0-1 arguments (optional iterable of values)
            if (newExpr.Arguments.Count > 1)
            {
                throw new TypeCheckException("Set constructor accepts at most 1 argument.", tsCode: "TS2554");
            }

            // Validate argument if provided
            foreach (var arg in newExpr.Arguments)
            {
                CheckExpr(arg);
            }

            // Determine element type from type argument or default to any
            TypeInfo elementType = TypeInfo.Any.Shared;

            if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count == 1)
            {
                elementType = ResolveTypeArg(newExpr.TypeArgs, newExpr.TypeArgNodes, 0);
            }
            else if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count != 0)
            {
                throw new TypeCheckException("Set requires exactly 1 type argument: Set<T>", tsCode: "TS2314");
            }

            return new TypeInfo.Set(elementType);
        }

        // Handle new WeakMap() and new WeakMap<K, V>() constructor
        if (isSimpleName && simpleClassName == "WeakMap")
        {
            if (newExpr.Arguments.Count > 1)
            {
                throw new TypeCheckException("WeakMap constructor accepts at most 1 argument.", tsCode: "TS2554");
            }

            // Determine key and value types from type arguments or default to any
            TypeInfo keyType = TypeInfo.Any.Shared;
            TypeInfo valueType = TypeInfo.Any.Shared;

            if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count == 2)
            {
                keyType = ResolveTypeArg(newExpr.TypeArgs, newExpr.TypeArgNodes, 0);
                valueType = ResolveTypeArg(newExpr.TypeArgs, newExpr.TypeArgNodes, 1);

                // ES2023 adds symbols to WeakKeyTypes. Registration is a runtime
                // property of the symbol, so only the type is checked here.
                bool symbolKey = keyType is TypeInfo.Symbol or TypeInfo.UniqueSymbol &&
                    (!Options.RespectLoadedLibraries ||
                        _globalDeclarationEnvironment?.GetTypeBinding("WeakKeyTypes") is TypeInfo.Interface weakKeys &&
                        weakKeys.Members.ContainsKey("symbol"));
                if (IsPrimitiveType(keyType) && !symbolKey)
                {
                    throw new TypeCheckException($" WeakMap keys must be objects, not '{keyType}'.", tsCode: "TS2345");
                }
            }
            else if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count != 0)
            {
                throw new TypeCheckException("WeakMap requires exactly 2 type arguments: WeakMap<K, V>", tsCode: "TS2314");
            }

            if (newExpr.Arguments is [var entries])
            {
                // Contextualize fresh entry literals as pairs, so K and V are
                // checked independently even when their types differ.
                var pair = TypeInfo.Tuple.FromTypes([keyType, valueType], 2, isReadonly: true);
                var input = CheckExprWithContext(entries, new TypeInfo.Array(pair));
                if (newExpr.TypeArgs is not { Count: > 0 } && InferMapEntryTypes(entries, input) is { } inferred)
                    (keyType, valueType) = inferred;
                if (!IsTypeOfKind(input, t => t is TypeInfo.Null or TypeInfo.Undefined or TypeInfo.Never ||
                    t is TypeInfo.Tuple tuple && tuple.ElementTypes.All(item => IsCompatible(pair, item)) ||
                    TryGetIterableElementType(t, out var element) && IsCompatible(pair, element)))
                    throw new TypeCheckException($"WeakMap expects an iterable of '{pair}' entries, got '{input}'.",
                        TryGetExprLine(entries), tsCode: "TS2345");
            }
            return new TypeInfo.WeakMap(keyType, valueType);
        }

        // Handle new WeakSet() and new WeakSet<T>() constructor
        if (isSimpleName && simpleClassName == "WeakSet")
        {
            // WeakSet() accepts 0 arguments only (no iterable initialization)
            if (newExpr.Arguments.Count > 0)
            {
                throw new TypeCheckException("WeakSet constructor does not accept arguments.", tsCode: "TS2554");
            }

            // Determine element type from type argument or default to any
            TypeInfo elementType = TypeInfo.Any.Shared;

            if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count == 1)
            {
                elementType = ResolveTypeArg(newExpr.TypeArgs, newExpr.TypeArgNodes, 0);

                // Validate that element type is not a primitive
                if (IsPrimitiveType(elementType))
                {
                    throw new TypeCheckException($" WeakSet values must be objects, not '{elementType}'.", tsCode: "TS2345");
                }
            }
            else if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count != 0)
            {
                throw new TypeCheckException("WeakSet requires exactly 1 type argument: WeakSet<T>", tsCode: "TS2314");
            }

            return new TypeInfo.WeakSet(elementType);
        }

        // Handle new WeakRef() and new WeakRef<T>() constructor
        if (isSimpleName && simpleClassName == "WeakRef")
        {
            // WeakRef() accepts exactly 1 argument (the target)
            if (newExpr.Arguments.Count != 1)
            {
                throw new TypeCheckException("WeakRef constructor requires exactly 1 argument.", tsCode: "TS2554");
            }

            // Determine target type from type argument or infer from argument
            TypeInfo targetType;

            if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count == 1)
            {
                targetType = ResolveTypeArg(newExpr.TypeArgs, newExpr.TypeArgNodes, 0);

                // Validate that target type is not a primitive
                if (IsPrimitiveType(targetType))
                {
                    throw new TypeCheckException($" WeakRef target must be an object, not '{targetType}'.", tsCode: "TS2345");
                }
            }
            else if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count != 0)
            {
                throw new TypeCheckException("WeakRef requires exactly 1 type argument: WeakRef<T>", tsCode: "TS2314");
            }
            else
            {
                // Infer from argument type
                targetType = CheckExpr(newExpr.Arguments[0]);
            }

            return new TypeInfo.WeakRef(targetType);
        }

        // Handle new FinalizationRegistry(callback) constructor
        if (isSimpleName && simpleClassName == "FinalizationRegistry")
        {
            if (newExpr.Arguments.Count != 1)
            {
                throw new TypeCheckException("FinalizationRegistry constructor requires exactly 1 argument (cleanup callback).", tsCode: "TS2554");
            }

            CheckExpr(newExpr.Arguments[0]);
            var targetType = TypeInfo.Any.Shared;
            return new TypeInfo.FinalizationRegistry(targetType);
        }

        // Handle new Proxy(target, handler) constructor
        if (isSimpleName && simpleClassName == "Proxy")
        {
            // Proxy() requires exactly 2 arguments (target, handler)
            if (newExpr.Arguments.Count != 2)
            {
                throw new TypeCheckException("Proxy constructor requires exactly 2 arguments (target, handler).", tsCode: "TS2554");
            }

            // Check argument types - both must be checked
            TypeInfo targetType = CheckExpr(newExpr.Arguments[0]);
            CheckExpr(newExpr.Arguments[1]);

            // Return any type since proxy is transparent to the type system
            return TypeInfo.Any.Shared;
        }

        // Handle new EventEmitter() constructor
        if (isSimpleName && simpleClassName == "EventEmitter" &&
            (_environment.Get(simpleClassName) is null ||
             _environment.GetValueBinding(simpleClassName)?.Declarations.Any(declaration =>
                 declaration.Name.Lexeme == "EventEmitter" &&
                 Modules.Stdlib.Providers.EmbeddedStdlibProvider.TryExtractSpecifier(declaration.Document.Path) == "events") == true))
        {
            // Node's EventEmitter accepts an optional options object
            // ({ captureRejections?: boolean }). Reject anything beyond that.
            if (newExpr.Arguments.Count > 1)
            {
                throw new TypeCheckException("EventEmitter constructor accepts at most one (options) argument.", tsCode: "TS2554");
            }

            // Type-check the options argument when present (shape is permissive).
            if (newExpr.Arguments.Count == 1)
            {
                CheckExpr(newExpr.Arguments[0]);
            }

            return TypeInfo.EventEmitter.Shared;
        }

        // Handle new AbortController() constructor
        if (isSimpleName && simpleClassName == "AbortController")
        {
            if (newExpr.Arguments.Count > 0)
            {
                throw new TypeCheckException("AbortController constructor does not accept arguments.", tsCode: "TS2554");
            }

            return TypeInfo.AbortController.Shared;
        }

        // Handle constructors that accept any arguments and return Any.
        // URL / URLSearchParams are not here — migrated to stdlib/node/url.ts,
        // so they're resolved through normal import lookup, not special-cased.
        if (isSimpleName && simpleClassName is "Headers" or "Request" or "Response"
            or "ReadableStream" or "WritableStream" or "TransformStream"
            or "ByteLengthQueuingStrategy" or "CountQueuingStrategy"
            or "Blob" or "File")
        {
            foreach (var arg in newExpr.Arguments)
                CheckExpr(arg);
            return TypeInfo.Any.Shared;
        }

        // Handle new BroadcastChannel(name) constructor
        if (isSimpleName && simpleClassName == "BroadcastChannel")
        {
            if (newExpr.Arguments.Count != 1)
                throw new TypeCheckException("BroadcastChannel constructor requires exactly 1 argument (name).", tsCode: "TS2554");
            var nameType = CheckExpr(newExpr.Arguments[0]);
            if (!IsString(nameType) && nameType is not TypeInfo.Any)
                throw new TypeCheckException($"BroadcastChannel name must be a string, got '{nameType}'.", tsCode: "TS2345");
            return TypeInfo.Any.Shared;
        }

        // Handle new SharedArrayBuffer(byteLength) / new ArrayBuffer(byteLength)
        if (isSimpleName && simpleClassName is "SharedArrayBuffer" or "ArrayBuffer")
        {
            if (simpleClassName == "SharedArrayBuffer" &&
                _hasDefaultLibraries && Options.RespectLoadedLibraries &&
                _environment.Get(simpleClassName) is null)
            {
                var name = (newExpr.Callee as Expr.Variable)!.Name;
                throw new TypeCheckException(
                    "Cannot find name 'SharedArrayBuffer'. Do you need to change your target library?",
                    name.Line,
                    tsCode: "TS2583");
            }

            // A selected value binding can be a local class, parameter or import
            // even in compatibility mode. Its own construct signature also keeps
            // loaded library members exact when this is the global constructor.
            if (_environment.GetValueBinding(simpleClassName!) is not null ||
                (_hasDefaultLibraries && _environment.Get(simpleClassName!) is not null))
                goto CheckDeclaredConstructor;

            if (newExpr.Arguments.Count != 1)
            {
                throw new TypeCheckException($"{simpleClassName} constructor requires exactly 1 argument (byteLength).", tsCode: "TS2554");
            }

            var byteLengthType = CheckExpr(newExpr.Arguments[0]);
            if (!IsNumber(byteLengthType) && byteLengthType is not TypeInfo.Any)
            {
                throw new TypeCheckException($"{simpleClassName} byteLength must be a number, got '{byteLengthType}'.", tsCode: "TS2345");
            }

            return simpleClassName == "SharedArrayBuffer"
                ? new TypeInfo.SharedArrayBuffer()
                : new TypeInfo.ArrayBuffer();
        }

        // Handle new DataView(buffer, byteOffset?, byteLength?) constructor
        if (isSimpleName && simpleClassName == "DataView")
        {
            // Selected library and local constructors own their parameter and
            // result types, just like ArrayBuffer above.
            if (_environment.GetValueBinding(simpleClassName) is not null ||
                (_hasDefaultLibraries && _environment.Get(simpleClassName) is not null))
                goto CheckDeclaredConstructor;

            // DataView requires at least 1 argument (buffer) and up to 3
            if (newExpr.Arguments.Count < 1 || newExpr.Arguments.Count > 3)
            {
                throw new TypeCheckException("DataView constructor requires 1-3 arguments (buffer, byteOffset?, byteLength?).", tsCode: "TS2554");
            }

            // First argument must be ArrayBuffer or SharedArrayBuffer
            var bufferType = CheckExpr(newExpr.Arguments[0]);
            bool MatchesGlobalBuffer(string name)
            {
                // Namespace and local interfaces can reuse the intrinsic name;
                // only the program's global declaration surface is relevant.
                var declaredBuffer = _globalDeclarationEnvironment?.GetTypeBinding(name);
                return declaredBuffer is TypeInfo.Interface && IsCompatible(declaredBuffer, bufferType);
            }
            if (bufferType is not TypeInfo.ArrayBuffer
                && bufferType is not TypeInfo.SharedArrayBuffer
                && !(bufferType is TypeInfo.Interface
                    && (MatchesGlobalBuffer("ArrayBuffer") || MatchesGlobalBuffer("SharedArrayBuffer")))
                && bufferType is not TypeInfo.Any)
            {
                throw new TypeCheckException($"DataView buffer must be an ArrayBuffer or SharedArrayBuffer, got '{bufferType}'.", tsCode: "TS2345");
            }

            // Optional byteOffset and byteLength arguments must be numbers
            for (int i = 1; i < newExpr.Arguments.Count; i++)
            {
                var argType = CheckExpr(newExpr.Arguments[i]);
                if (!IsNumber(argType) && argType is not TypeInfo.Any)
                {
                    throw new TypeCheckException($"DataView constructor argument {i + 1} must be a number, got '{argType}'.", tsCode: "TS2345");
                }
            }

            return new TypeInfo.DataView();
        }

        // Handle TypedArray constructors (Int8Array, Uint8Array, etc.)
        if (isSimpleName && simpleClassName != null && IsTypedArrayName(simpleClassName)
            && !IsShadowedDeclaredTypedArrayConstructor(simpleClassName)
            && IsIntrinsicTypedArrayConstructorBinding(simpleClassName))
        {
            // TypedArray constructors accept:
            // - new TypedArray(length)
            // - new TypedArray(typedArray)
            // - new TypedArray(buffer, byteOffset?, length?)
            // - new TypedArray(iterable)
            if (newExpr.Arguments.Count > 3)
            {
                throw new TypeCheckException($" {simpleClassName} constructor accepts at most 3 arguments.", tsCode: "TS2554");
            }

            // Retain the actual buffer argument for the captured declaration's facet.
            TypeInfo? input = newExpr.Arguments.Count == 0 ? null : CheckExpr(newExpr.Arguments[0]);

            // Validate optional byteOffset and length
            for (int i = 1; i < newExpr.Arguments.Count; i++)
            {
                var argType = CheckExpr(newExpr.Arguments[i]);
                if (!IsNumber(argType) && argType is not TypeInfo.Any)
                {
                    throw new TypeCheckException($" {simpleClassName} constructor argument {i + 1} must be a number, got '{argType}'.", tsCode: "TS2345");
                }
            }

            return TypedArrayConstructorType(simpleClassName, input);
        }

        // Handle new Worker(filename, options?) constructor
        if (isSimpleName && simpleClassName == "Worker")
        {
            // Worker accepts 1-2 arguments (filename, options?)
            if (newExpr.Arguments.Count < 1)
            {
                throw new TypeCheckException("Worker constructor requires at least 1 argument (filename).", tsCode: "TS2554");
            }
            if (newExpr.Arguments.Count > 2)
            {
                throw new TypeCheckException("Worker constructor accepts at most 2 arguments.", tsCode: "TS2554");
            }

            var filenameType = CheckExpr(newExpr.Arguments[0]);
            if (!IsString(filenameType) && filenameType is not TypeInfo.Any)
            {
                throw new TypeCheckException($" Worker filename must be a string, got '{filenameType}'.", tsCode: "TS2345");
            }

            // Validate options if provided
            if (newExpr.Arguments.Count == 2)
            {
                CheckExpr(newExpr.Arguments[1]);
            }

            return TypeInfo.Worker.Shared;
        }

        // Handle new vm.Script(code, options?) constructor
        if (isSimpleName && simpleClassName == "Script")
        {
            if (newExpr.Arguments.Count < 1)
            {
                throw new TypeCheckException("Script constructor requires at least 1 argument (code).", tsCode: "TS2554");
            }
            foreach (var arg in newExpr.Arguments)
                CheckExpr(arg);
            return TypeInfo.Any.Shared;
        }

        // Handle new MessageChannel() constructor
        if (isSimpleName && simpleClassName == "MessageChannel")
        {
            // MessageChannel accepts 0 arguments
            if (newExpr.Arguments.Count > 0)
            {
                throw new TypeCheckException("MessageChannel constructor does not accept arguments.", tsCode: "TS2554");
            }

            return TypeInfo.MessageChannel.Shared;
        }

        // Handle new Promise<T>((resolve, reject) => { ... }) constructor
        if (isSimpleName && simpleClassName == "Promise")
        {
            // Promise constructor requires exactly 1 argument (the executor function)
            if (newExpr.Arguments.Count != 1)
            {
                throw new TypeCheckException($" Promise constructor requires exactly 1 argument (executor function), got {newExpr.Arguments.Count}.", tsCode: "TS2554");
            }

            // Determine the Promise value type from type arguments or default to any
            TypeInfo valueType = TypeInfo.Any.Shared;
            if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count == 1)
            {
                valueType = ResolveTypeArg(newExpr.TypeArgs, newExpr.TypeArgNodes, 0);
            }
            else if (newExpr.TypeArgs != null && newExpr.TypeArgs.Count > 1)
            {
                throw new TypeCheckException("Promise requires exactly 1 type argument: Promise<T>", tsCode: "TS2314");
            }

            // Check the executor argument type
            var executorType = CheckExpr(newExpr.Arguments[0]);

            // The executor should be a function: (resolve: (value?: T) => void, reject: (reason?: any) => void) => void
            // We're lenient here - just check it's callable (function type)
            if (executorType is not TypeInfo.Function && executorType is not TypeInfo.Any)
            {
                throw new TypeCheckException($" Promise executor must be a function, got '{executorType}'.", tsCode: "TS2345");
            }

            return new TypeInfo.Promise(valueType);
        }

        if (isSimpleName && simpleClassName != null && IsIntrinsicErrorConstructor(simpleClassName))
            return CheckErrorArguments(simpleClassName, newExpr.Arguments, construct: true);

        // Handle new http.Agent() / new https.Agent() constructor (namespace-qualified)
        if (newExpr.Callee is Expr.Get { Name.Lexeme: "Agent" } agentGet &&
            agentGet.Object is Expr.Variable { Name.Lexeme: "http" or "https" })
        {
            foreach (var arg in newExpr.Arguments)
                CheckExpr(arg);
            return TypeInfo.Any.Shared;
        }

        // Intl constructors are modeled explicitly while lib declaration overloads
        // are still parsed best-effort. This keeps valid locale forms permissive and
        // preserves the required ES2020/ES2023 diagnostics.
        if (newExpr.Callee is Expr.Get
            {
                Object: Expr.Variable { Name.Lexeme: "Intl" },
                Name.Lexeme: var intlName
            })
        {
            foreach (Expr argument in newExpr.Arguments)
                CheckExpr(argument);

            if (intlName == "Locale" && newExpr.Arguments.Count is < 1 or > 2)
                throw new TypeCheckException("Expected 1-2 arguments.", tsCode: "TS2554");

            if (intlName == "DisplayNames")
            {
                if (newExpr.Arguments.Count != 2)
                    throw new TypeCheckException("Expected 2 arguments.", tsCode: "TS2554");
                if (newExpr.Arguments[1] is Expr.ObjectLiteral options &&
                    !options.Properties.Any(property => property.Key is not null &&
                        GetPropertyKeyNameForTypeCheck(property.Key) == "type"))
                    throw new TypeCheckException(
                        "Property 'type' is missing in type '{}' but required in type 'DisplayNamesOptions'.",
                        tsCode: "TS2741");
            }

            if (intlName == "NumberFormat" && newExpr.Arguments.Count >= 2 &&
                newExpr.Arguments[1] is Expr.ObjectLiteral numberOptions)
            {
                foreach (Expr.Property property in numberOptions.Properties)
                {
                    if (property.Key is null ||
                        GetPropertyKeyNameForTypeCheck(property.Key) != "useGrouping") continue;
                    if (!_hasEs2023IntlLibrary &&
                        property.Value is Expr.Literal { Value: string })
                        throw new TypeCheckException(
                            "Type 'string' is not assignable to type 'boolean | undefined'.",
                            tsCode: "TS2322");
                }
            }

            return TypeInfo.Any.Shared;
        }

        // Evaluate the callee expression type
        CheckDeclaredConstructor:
        string qualifiedName = GetCalleeClassName(newExpr.Callee);
        TypeInfo calleeType = CheckExpr(newExpr.Callee);
        RecordEditorConstructorCandidates(calleeType);

        // Handle interfaces with constructor signatures
        if (calleeType is TypeInfo.Interface itf && itf.IsConstructable)
        {
            return CheckInterfaceConstructorCall(itf, newExpr.TypeArgs, newExpr.Arguments, qualifiedName, newExpr.TypeArgNodes);
        }
        if (calleeType is TypeInfo.Record record && record.IsConstructable)
        {
            return CheckInterfaceConstructorCall(record, newExpr.TypeArgs, newExpr.Arguments, qualifiedName, newExpr.TypeArgNodes);
        }
        if (calleeType is TypeInfo.GenericInterface gi && gi.IsConstructable)
        {
            return CheckGenericInterfaceConstructorCall(gi, newExpr.TypeArgs, newExpr.Arguments, qualifiedName, newExpr.TypeArgNodes);
        }

        // For class types, continue with existing logic
        TypeInfo type = calleeType;

        // Check for abstract class instantiation
        if (type is TypeInfo.GenericClass gc && gc.IsAbstract)
        {
            throw new TypeCheckException($" Cannot create an instance of abstract class '{qualifiedName}'.", tsCode: "TS2511");
        }
        if (type is TypeInfo.Class c && c.IsAbstract)
        {
            throw new TypeCheckException($" Cannot create an instance of abstract class '{qualifiedName}'.", tsCode: "TS2511");
        }

        // Handle generic class instantiation
        if (type is TypeInfo.GenericClass genericClass)
        {
            List<TypeInfo> typeArgs;

            if (newExpr.TypeArgs == null || newExpr.TypeArgs.Count == 0)
            {
                // Try to infer type arguments from constructor parameters
                List<TypeInfo> argTypes = CheckConstructorInferenceArguments(newExpr.Arguments);
                var inferredArgs = InferConstructorTypeArguments(genericClass, argTypes);

                if (inferredArgs == null)
                {
                    throw new TypeCheckException($" Generic class '{qualifiedName}' requires type arguments and they could not be inferred.", tsCode: "TS2314");
                }

                typeArgs = inferredArgs;
            }
            else
            {
                typeArgs = newExpr.TypeArgs.Select((_, i) => ResolveTypeArg(newExpr.TypeArgs, newExpr.TypeArgNodes, i)).ToList();
            }
            return CheckInstantiatedClassConstruction(
                (TypeInfo.InstantiatedGeneric)InstantiateGenericClass(genericClass, typeArgs), newExpr, qualifiedName);
        }

        if (type is TypeInfo.InstantiatedGeneric { GenericDefinition: TypeInfo.GenericClass } specializedClass)
        {
            if (newExpr.TypeArgs is { Count: > 0 })
                throw new TypeCheckException($"Expected 0 type arguments, but got {newExpr.TypeArgs.Count}.", tsCode: "TS2558");
            return CheckInstantiatedClassConstruction(specializedClass, newExpr, qualifiedName);
        }

        if (type is TypeInfo.Class classType)
        {
            // Walk inheritance chain to find constructor. When it's inherited from a generic-class
            // instantiation (e.g. `class StringBox extends Box<string>`), substitute that parent's
            // type arguments so the inherited constructor's parameters resolve (T → string).
            if (TryGetDefaultLibraryPromiseConstructor(classType, [], out var promiseConstructor))
            {
                ValidateConstructorCall(promiseConstructor, newExpr, qualifiedName, contextualArguments: true);
            }
            else
            {
                var (ctorTypeInfo, constructorSubs) = FindInheritedConstructor(classType, []);
                ValidateConstructorCall(ctorTypeInfo, newExpr, qualifiedName, constructorSubs);
            }

            return new TypeInfo.Instance(classType);
        }
        // Handle function-typed constructors and any other non-class callee.
        // Per ECMA-262 §13.3, `new MemberExpression` is syntactically valid for any
        // expression — if the value isn't a constructor, runtime throws TypeError.
        // Don't block at the type-check phase; let runtime decide. This covers literal
        // callees (`new true`, `new 1`), function expressions (`new function() {}(...)`),
        // and any value whose static type isn't a known class.
        foreach (var arg in newExpr.Arguments)
            CheckExpr(arg);
        return TypeInfo.Any.Shared;
    }

    private TypeInfo CheckInstantiatedClassConstruction(TypeInfo.InstantiatedGeneric instantiated,
        Expr.New newExpr, string qualifiedName)
    {
        var genericClass = (TypeInfo.GenericClass)instantiated.GenericDefinition;
        if (genericClass.IsAbstract)
            throw new TypeCheckException($"Cannot create an instance of abstract class '{qualifiedName}'.", tsCode: "TS2511");
        RecordEditorConstructedType(instantiated);
        var substitutions = GenericClassSubs(genericClass, instantiated.TypeArguments);
        if (TryGetDefaultLibraryPromiseConstructor(genericClass, substitutions, out var promiseConstructor))
            ValidateConstructorCall(promiseConstructor, newExpr, qualifiedName, contextualArguments: true);
        else
        {
            var (constructor, constructorSubstitutions) = FindInheritedConstructor(genericClass, substitutions);
            ValidateConstructorCall(constructor, newExpr, qualifiedName, constructorSubstitutions);
        }
        return new TypeInfo.Instance(instantiated);
    }

    /// <summary>
    /// Validates a constructor call (overloaded or simple) against the provided arguments.
    /// Applies optional generic substitutions to parameter types when provided.
    /// </summary>
    private void ValidateConstructorCall(
        TypeInfo? ctorTypeInfo,
        Expr.New newExpr,
        string qualifiedName,
        Dictionary<string, TypeInfo>? subs = null,
        bool contextualArguments = false)
    {
        if (newExpr.Arguments.Any(argument => argument is Expr.Spread) &&
            ctorTypeInfo is null or TypeInfo.Function or TypeInfo.OverloadedFunction)
        {
            ValidateSpreadConstructorCall(ctorTypeInfo, newExpr, qualifiedName, subs);
            return;
        }
        if (ctorTypeInfo == null)
        {
            if (newExpr.Arguments.Count > 0)
                throw new TypeCheckException($" Constructor for '{qualifiedName}' expected 0 arguments but got {newExpr.Arguments.Count}.", tsCode: "TS2554");
            _editorInvocationAttempt?.SelectImplicitConstructor();
            return;
        }

        if (ctorTypeInfo is TypeInfo.OverloadedFunction overloadedCtor)
        {
            // A projected native Promise constructor supplies the executor's callback
            // types. Select its overload using the other arguments before checking
            // that callback, so its parameters are never first checked as implicit any.
            List<TypeInfo> argTypes = newExpr.Arguments.Select(argument =>
                contextualArguments && IsContextualConstructorArrow(argument)
                    ? TypeInfo.Any.Shared
                    : CheckExpr(argument)).ToList();
            bool matched = false;
            foreach (var sig in overloadedCtor.Signatures)
            {
                var paramTypes = subs != null
                    ? sig.ParamTypes.Select(p => ResolveConstructorParameter(SubstituteConstructorMember(p, subs))).ToList()
                    : sig.ParamTypes.Select(ResolveConstructorParameter).ToList();
                RecordEditorConstructorInstantiation(sig, paramTypes, sig.MinArity, sig.HasRestParam,
                    sig.ThisType, sig.ParamNames);
                if (contextualArguments && newExpr.Arguments.Where((argument, index) =>
                        index < paramTypes.Count &&
                        !ContextualConstructorArrowMatches(argument, paramTypes[index])).Any())
                    continue;
                if (TryMatchConstructorArgs(argTypes, paramTypes, sig.MinArity, sig.HasRestParam))
                {
                    if (contextualArguments)
                    {
                        ValidateConstructorCall(sig, newExpr, qualifiedName, subs, contextualArguments: true);
                    }
                    RecordEditorInvocationSelection(sig);
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                if (contextualArguments)
                {
                    var arityMatches = overloadedCtor.Signatures.Where(signature =>
                        newExpr.Arguments.Count >= signature.MinArity &&
                        (signature.HasRestParam || newExpr.Arguments.Count <= signature.ParamTypes.Count)).ToList();
                    if (arityMatches.Count == 1)
                    {
                        ValidateConstructorCall(arityMatches[0], newExpr, qualifiedName, subs, contextualArguments: true);
                        return;
                    }
                    else if (arityMatches.Count == 0)
                        throw new TypeCheckException(
                            $"No constructor overload for '{qualifiedName}' accepts {newExpr.Arguments.Count} arguments.", tsCode: "TS2554");
                }
                throw new TypeCheckException($" No constructor overload matches the call for '{qualifiedName}'.", tsCode: "TS2769");
            }
        }
        else if (ctorTypeInfo is TypeInfo.Function ctorType)
        {
            var paramTypes = subs != null
                ? ctorType.ParamTypes.Select(p => ResolveConstructorParameter(SubstituteConstructorMember(p, subs))).ToList()
                : ctorType.ParamTypes.Select(ResolveConstructorParameter).ToList();
            RecordEditorConstructorInstantiation(ctorType, paramTypes, ctorType.MinArity, ctorType.HasRestParam,
                ctorType.ThisType, ctorType.ParamNames);

            if (newExpr.Arguments.Count < ctorType.MinArity)
                throw new TypeCheckException($" Constructor for '{qualifiedName}' expected at least {ctorType.MinArity} arguments but got {newExpr.Arguments.Count}.", tsCode: "TS2554");
            if (!ctorType.HasRestParam && newExpr.Arguments.Count > ctorType.ParamTypes.Count)
                throw new TypeCheckException($" Constructor for '{qualifiedName}' expected at most {ctorType.ParamTypes.Count} arguments but got {newExpr.Arguments.Count}.", tsCode: "TS2554");

            for (int i = 0; i < newExpr.Arguments.Count; i++)
            {
                TypeInfo argType = contextualArguments && i < paramTypes.Count
                    ? CheckExprWithContext(newExpr.Arguments[i], paramTypes[i])
                    : CheckExpr(newExpr.Arguments[i]);
                // Rest arguments are validated by their enclosing call shape; the
                // stored final parameter is the rest-array type, not an element slot.
                if (ctorType.HasRestParam && i >= paramTypes.Count - 1)
                    continue;
                // Optional/default constructor params accept an explicit `undefined` (#668);
                // a rest parameter's elements are not optional in that sense.
                bool optional = i >= ctorType.MinArity &&
                                 !(ctorType.HasRestParam && i >= paramTypes.Count - 1);
                if (!IsArgumentCompatible(paramTypes[i], argType, optional))
                    throw new TypeCheckException($" Constructor argument {i + 1} expected type '{paramTypes[i]}' but got '{argType}'.", tsCode: "TS2345");
            }
            RecordEditorInvocationSelection(ctorType);
        }
    }

    private static bool IsContextualConstructorArrow(Expr expression) => expression switch
    {
        Expr.ArrowFunction => true,
        Expr.Grouping grouping => IsContextualConstructorArrow(grouping.Expression),
        _ => false
    };

    private bool ContextualConstructorArrowMatches(Expr expression, TypeInfo contextualType)
    {
        if (expression is Expr.Grouping grouping)
            return ContextualConstructorArrowMatches(grouping.Expression, contextualType);
        if (expression is not Expr.ArrowFunction { TypeParams: null or { Count: 0 } } arrow ||
            GetContextualFunctionType(contextualType) is not { } function)
            return true;

        // Explicit executor parameter annotations can select a later overload.
        // Leave unannotated parameters for the selected signature's contextual
        // check, without checking the callback body against an earlier candidate.
        for (int index = 0; index < arrow.Parameters.Count && index < function.ParamTypes.Count; index++)
        {
            var parameter = arrow.Parameters[index];
            if (parameter.Type is not null &&
                !IsCompatible(ResolveAnnotation(parameter.Type, parameter.TypeAnnotationNode, parameter)!,
                    function.ParamTypes[index]))
                return false;
        }
        return true;
    }

    private TypeInfo ResolveConstructorParameter(TypeInfo type) =>
        type is TypeInfo.MappedType mapped && !ContainsOpenTypeVariable(mapped)
            ? ExpandMappedType(mapped)
            : type;

    /// <summary>
    /// Infers type arguments for a generic class constructor from the provided argument types.
    /// Returns null if inference fails (no constructor or unable to infer all type parameters).
    /// </summary>
    private List<TypeInfo>? InferConstructorTypeArguments(TypeInfo.GenericClass genericClass, List<TypeInfo> argTypes)
    {
        // Constructor inference follows inherited constructors too. Generic subclasses commonly
        // expose their type parameter only through an instantiated base constructor.
        var (ctorTypeInfo, inheritedSubs) = FindInheritedConstructor(genericClass, []);
        if (ctorTypeInfo is null)
        {
            // No constructor - can't infer type arguments without parameters
            // If the class has zero type parameters that need inference from constructor, this could succeed,
            // but that's an edge case. For safety, return null.
            return null;
        }

        // Get the constructor parameter types (may be overloaded)
        List<TypeInfo> constructorParamTypes;
        if (ctorTypeInfo is TypeInfo.OverloadedFunction overloadedCtor)
        {
            // Try each overload to find one that matches
            foreach (var sig in overloadedCtor.Signatures)
            {
                var parameterTypes = sig.ParamTypes.Select(type => SubstituteConstructorMember(type, inheritedSubs)).ToList();
                var result = TryInferFromConstructorSignature(genericClass, parameterTypes, argTypes);
                if (result != null)
                    return result;
            }
            return null;
        }
        else if (ctorTypeInfo is TypeInfo.Function ctorFunc)
        {
            constructorParamTypes = ctorFunc.ParamTypes.Select(type => SubstituteConstructorMember(type, inheritedSubs)).ToList();
        }
        else
        {
            return null;
        }

        return TryInferFromConstructorSignature(genericClass, constructorParamTypes, argTypes);
    }

    /// <summary>
    /// Tries to infer type arguments from a specific constructor signature.
    /// </summary>
    private List<TypeInfo>? TryInferFromConstructorSignature(
        TypeInfo.GenericClass genericClass,
        List<TypeInfo> constructorParamTypes,
        List<TypeInfo> argTypes)
    {
        Dictionary<string, TypeInfo> inferred = [];

        // Try to infer each type parameter from the corresponding argument
        for (int i = 0; i < constructorParamTypes.Count && i < argTypes.Count; i++)
        {
            InferFromTypeForConstructor(constructorParamTypes[i], argTypes[i], inferred);
        }

        // Build result list in order of type parameters
        List<TypeInfo> result = [];
        foreach (var tp in genericClass.TypeParams)
        {
            if (inferred.TryGetValue(tp.Name, out var inferredType))
            {
                // Validate constraint if present
                if (tp.Constraint != null && tp.Constraint is not TypeInfo.Any)
                {
                    // For Record constraints, check that actual type has all required fields
                    if (tp.Constraint is TypeInfo.Record constraintRecord && inferredType is TypeInfo.Record actualRecord)
                    {
                        foreach (var (fieldName, _) in constraintRecord.Fields)
                        {
                            if (!actualRecord.Fields.ContainsKey(fieldName))
                            {
                                // Constraint violation - inference failed
                                return null;
                            }
                        }
                    }
                    else if (!IsCompatible(tp.Constraint, inferredType))
                    {
                        // Constraint violation - inference failed
                        return null;
                    }
                }
                result.Add(inferredType);
            }
            else
            {
                // An omitted inference site does not make a generic constructor invocation
                // invalid. TypeScript fills an uninferred parameter from its default, then its
                // constraint, and finally the implicit unknown top type. This is especially
                // common for optional constructor properties such as Options<Data, Computed>
                // when only `data` is supplied.
                result.Add(tp.Default ?? tp.Constraint ?? TypeInfo.Unknown.Shared);
            }
        }

        return result;
    }

    /// <summary>
    /// Recursively infers type parameter bindings from a parameter type and an argument type.
    /// Similar to InferFromType in TypeChecker.Generics.cs but for constructor inference.
    /// </summary>
    private void InferFromTypeForConstructor(TypeInfo paramType, TypeInfo argType, Dictionary<string, TypeInfo> inferred)
    {
        if (paramType is TypeInfo.TypeParameter tp)
        {
            // Direct type parameter - infer from argument
            if (!inferred.ContainsKey(tp.Name))
            {
                inferred[tp.Name] = argType;
            }
            else
            {
                // Already inferred - check if we should unify (use wider type)
                var existing = inferred[tp.Name];
                if (!TypeInfoEquals(existing, argType))
                {
                    // If both are compatible with a common supertype, use union
                    // For simplicity, keep the existing inference
                    // More sophisticated inference could find a common supertype
                }
            }
        }
        else if (paramType is TypeInfo.MappedType
                 { Constraint: TypeInfo.KeyOf keyOf, AsClause: null })
        {
            // Homomorphic utility types such as Readonly<T> preserve T's property shape and are
            // inference sites for constructor arguments.
            InferFromTypeForConstructor(keyOf.SourceType, argType, inferred);
        }
        else if (paramType is TypeInfo.Intersection intersection)
        {
            foreach (TypeInfo member in intersection.FlattenedTypes)
                InferFromTypeForConstructor(member, argType, inferred);
        }
        else if (paramType is TypeInfo.Array paramArr && argType is TypeInfo.Array argArr)
        {
            // Recurse into array element types
            InferFromTypeForConstructor(paramArr.ElementType, argArr.ElementType, inferred);
        }
        else if (paramType is TypeInfo.Function paramFunc && argType is TypeInfo.Function argFunc)
        {
            // Recurse into function types
            for (int i = 0; i < paramFunc.ParamTypes.Count && i < argFunc.ParamTypes.Count; i++)
            {
                InferFromTypeForConstructor(paramFunc.ParamTypes[i], argFunc.ParamTypes[i], inferred);
            }
            InferFromTypeForConstructor(paramFunc.ReturnType, argFunc.ReturnType, inferred);
        }
        else if (paramType is TypeInfo.InstantiatedGeneric
                 { GenericDefinition: TypeInfo.GenericInterface } instantiatedInterface
                 && argType is TypeInfo.Record
                 && FlattenInstantiatedInterface(instantiatedInterface) is { } interfaceShape)
        {
            // Constructor options preserve inference sites through named generic
            // interfaces, including members inherited from instantiated interfaces.
            InferFromTypeForConstructor(interfaceShape, argType, inferred);
        }
        else if (paramType is TypeInfo.Interface paramInterface && argType is TypeInfo.Record interfaceArgument)
        {
            foreach (var (name, memberType) in paramInterface.GetAllMembers())
                if (interfaceArgument.Fields.TryGetValue(name, out var argumentMember))
                    InferFromTypeForConstructor(memberType, argumentMember, inferred);
        }
        else if (paramType is TypeInfo.InstantiatedGeneric paramGen && argType is TypeInfo.InstantiatedGeneric argGen)
        {
            // Same generic base - infer from type arguments
            for (int i = 0; i < paramGen.TypeArguments.Count && i < argGen.TypeArguments.Count; i++)
            {
                InferFromTypeForConstructor(paramGen.TypeArguments[i], argGen.TypeArguments[i], inferred);
            }
        }
        else if (paramType is TypeInfo.Union paramUnion)
        {
            // For union parameter types, try to find a matching branch
            foreach (var unionMember in paramUnion.FlattenedTypes)
            {
                if (IsCompatible(unionMember, argType))
                {
                    InferFromTypeForConstructor(unionMember, argType, inferred);
                    break;
                }
            }
        }
        else if (paramType is TypeInfo.Tuple paramTuple && argType is TypeInfo.Tuple argTuple)
        {
            // Recurse into tuple element types
            for (int i = 0; i < paramTuple.ElementTypes.Count && i < argTuple.ElementTypes.Count; i++)
            {
                InferFromTypeForConstructor(paramTuple.ElementTypes[i], argTuple.ElementTypes[i], inferred);
            }
        }
        else if (paramType is TypeInfo.Promise paramPromise && argType is TypeInfo.Promise argPromise)
        {
            // Recurse into Promise value types
            InferFromTypeForConstructor(paramPromise.ValueType, argPromise.ValueType, inferred);
        }
        else if (paramType is TypeInfo.Record paramRec && argType is TypeInfo.Record argRec)
        {
            // Recurse into Record field types
            foreach (var (fieldName, fieldType) in paramRec.Fields)
            {
                if (argRec.Fields.TryGetValue(fieldName, out var argFieldType))
                {
                    InferFromTypeForConstructor(fieldType, argFieldType, inferred);
                }
            }
        }
    }

    /// <summary>
    /// Helper to check if two TypeInfo instances are structurally equal.
    /// </summary>
    private static bool TypeInfoEquals(TypeInfo a, TypeInfo b)
    {
        return a.ToString() == b.ToString();
    }

    /// <summary>
    /// Checks a constructor call on an interface with constructor signatures.
    /// Returns the type produced by calling the constructor.
    /// </summary>
    private TypeInfo CheckInterfaceConstructorCall(
        TypeInfo type,
        List<string>? typeArgs,
        List<Expr> arguments,
        string qualifiedName,
        List<TypeNode?>? typeArgNodes = null)
    {
        var signatures = GetConstructorSignatures(type);
        if (signatures == null || signatures.Count == 0)
        {
            throw new TypeCheckException($" Interface '{qualifiedName}' is not constructable.", tsCode: "TS2351");
        }

        List<TypeInfo> argTypes = CheckConstructorInferenceArguments(arguments);

        // Try each constructor signature
        foreach (var ctorSig in signatures)
        {
            if (ctorSig.IsGeneric)
            {
                // Generic constructor signature - try to instantiate
                var result = TryMatchGenericConstructorSignature(ctorSig, typeArgs, argTypes, qualifiedName, typeArgNodes);
                if (result != null)
                    return RefreshCompletedInterfaceBinding(result);
            }
            else
            {
                // Non-generic - direct matching
                if (TryMatchConstructorArgs(argTypes, ctorSig.ParamTypes, ctorSig.MinArity, ctorSig.HasRestParam))
                {
                    // Validate each argument
                    for (int i = 0; i < argTypes.Count && i < ctorSig.ParamTypes.Count; i++)
                    {
                        if (!IsCompatible(ctorSig.ParamTypes[i], argTypes[i]))
                        {
                            // Continue to next signature
                            goto NextSignature;
                        }
                    }
                    RecordEditorInvocationSelection(ctorSig);
                    // A library constructor signature can refer to an earlier
                    // shape of an interface that was merged later in the program.
                    return RefreshCompletedInterfaceBinding(ctorSig.ReturnType);
                }
            }
            NextSignature:;
        }

        throw new TypeCheckException($" No constructor signature matches the call for interface '{qualifiedName}'.", tsCode: "TS2769");
    }

    /// <summary>
    /// Checks a constructor call on a generic interface with constructor signatures.
    /// </summary>
    private TypeInfo CheckGenericInterfaceConstructorCall(
        TypeInfo.GenericInterface gi,
        List<string>? typeArgs,
        List<Expr> arguments,
        string qualifiedName,
        List<TypeNode?>? typeArgNodes = null)
    {
        if (gi.ConstructorSignatures == null || gi.ConstructorSignatures.Count == 0)
        {
            throw new TypeCheckException($" Generic interface '{qualifiedName}' is not constructable.", tsCode: "TS2351");
        }

        // If type args provided, instantiate the interface first
        if (typeArgs != null && typeArgs.Count > 0)
        {
            var instantiatedTypeArgs = typeArgs.Select((_, i) => ResolveTypeArg(typeArgs, typeArgNodes, i)).ToList();
            // Build substitution map
            Dictionary<string, TypeInfo> subs = [];
            for (int i = 0; i < gi.TypeParams.Count && i < instantiatedTypeArgs.Count; i++)
            {
                subs[gi.TypeParams[i].Name] = instantiatedTypeArgs[i];
            }

            // Substitute in constructor signatures and check
            List<TypeInfo> argTypes = CheckConstructorInferenceArguments(arguments);
            foreach (var ctorSig in gi.ConstructorSignatures)
            {
                var substitutedParamTypes = ctorSig.ParamTypes.Select(p => Substitute(p, subs)).ToList();
                if (TryMatchConstructorArgs(argTypes, substitutedParamTypes, ctorSig.MinArity, ctorSig.HasRestParam))
                {
                    for (int i = 0; i < argTypes.Count && i < substitutedParamTypes.Count; i++)
                    {
                        if (!IsCompatible(substitutedParamTypes[i], argTypes[i]))
                            goto NextSignature;
                    }
                    TypeInfo result = Substitute(ctorSig.ReturnType, subs);
                    if (_editorInvocationAttempt is { CanPublish: true })
                    {
                        var editorSignature = new TypeInfo.Function(substitutedParamTypes, result,
                            ctorSig.MinArity, ctorSig.HasRestParam, ParamNames: ctorSig.ParamNames);
                        RecordEditorInvocationInstantiation(ctorSig, editorSignature);
                        RecordEditorInvocationSelection(ctorSig, editorSignature);
                    }
                    return result;
                }
                NextSignature:;
            }
        }

        throw new TypeCheckException($" No constructor signature matches the call for generic interface '{qualifiedName}'.", tsCode: "TS2769");
    }

    /// <summary>
    /// Tries to match a generic constructor signature by inferring type arguments.
    /// </summary>
    private TypeInfo? TryMatchGenericConstructorSignature(
        TypeInfo.ConstructorSignature ctorSig,
        List<string>? explicitTypeArgs,
        List<TypeInfo> argTypes,
        string qualifiedName,
        List<TypeNode?>? explicitTypeArgNodes = null)
    {
        if (ctorSig.TypeParams == null || ctorSig.TypeParams.Count == 0)
            return null;

        Dictionary<string, TypeInfo> inferred = [];

        if (explicitTypeArgs != null && explicitTypeArgs.Count > 0)
        {
            // Use explicit type arguments
            for (int i = 0; i < ctorSig.TypeParams.Count && i < explicitTypeArgs.Count; i++)
            {
                inferred[ctorSig.TypeParams[i].Name] = ResolveTypeArg(explicitTypeArgs, explicitTypeArgNodes, i);
            }
        }
        else
        {
            // Try to infer from argument types
            for (int i = 0; i < ctorSig.ParamTypes.Count && i < argTypes.Count; i++)
            {
                InferFromTypeForConstructor(ctorSig.ParamTypes[i], argTypes[i], inferred);
            }
            foreach (var parameter in ctorSig.TypeParams)
                if (!parameter.IsConst && parameter.Constraint is null or TypeInfo.Any or TypeInfo.Unknown &&
                    inferred.TryGetValue(parameter.Name, out var inferredType))
                    inferred[parameter.Name] = WidenLiteralType(inferredType);
        }

        // Check if all type parameters were inferred
        foreach (var tp in ctorSig.TypeParams)
        {
            if (!inferred.ContainsKey(tp.Name))
            {
                if (tp.Default != null)
                    inferred[tp.Name] = Substitute(tp.Default, inferred);
                else
                    return null; // Cannot infer
            }
        }

        foreach (var parameter in ctorSig.TypeParams)
        {
            if (parameter.Constraint is { } constraint &&
                !IsCompatible(Substitute(constraint, inferred), inferred[parameter.Name]))
                return null;
        }

        // Substitute and check argument compatibility
        var substitutedParamTypes = ctorSig.ParamTypes.Select(p => Substitute(p, inferred)).ToList();
        if (!TryMatchConstructorArgs(argTypes, substitutedParamTypes, ctorSig.MinArity, ctorSig.HasRestParam))
            return null;

        for (int i = 0; i < argTypes.Count && i < substitutedParamTypes.Count; i++)
        {
            if (!IsCompatible(substitutedParamTypes[i], argTypes[i]))
                return null;
        }

        TypeInfo result = Substitute(ctorSig.ReturnType, inferred);
        if (_editorInvocationAttempt is { CanPublish: true })
        {
            var editorSignature = new TypeInfo.Function(substitutedParamTypes, result,
                ctorSig.MinArity, ctorSig.HasRestParam, ParamNames: ctorSig.ParamNames);
            RecordEditorInvocationInstantiation(ctorSig, editorSignature);
            RecordEditorInvocationSelection(ctorSig, editorSignature);
        }
        return result;
    }

    /// <summary>
    /// Checks if a name is a TypedArray constructor name.
    /// </summary>
    private static bool IsTypedArrayName(string name) => Runtime.BuiltIns.BuiltInNames.IsTypedArrayName(name);
}
