using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Execution;
using SharpTS.TypeSystem;

namespace SharpTS.Runtime.Types;

/// <summary>
/// Interface for all callable objects in the SharpTS runtime.
/// </summary>
/// <remarks>
/// Implemented by <see cref="SharpTSFunction"/>, <see cref="SharpTSArrowFunction"/>,
/// and <see cref="SharpTSClass"/>. Enables uniform function invocation regardless
/// of whether the callee is a named function, arrow function, or class constructor.
/// </remarks>
public interface ISharpTSCallable
{
    int Arity();
    object? Call(Interpreter interpreter, List<object?> arguments);

    /// <summary>
    /// Invokes the callable with RuntimeValue arguments, avoiding boxing for
    /// implementations that override it. The default bridges to the boxed
    /// <see cref="Call"/> so unmigrated implementors work unchanged.
    /// </summary>
    RuntimeValue CallV2(Interpreter interpreter, ReadOnlySpan<RuntimeValue> arguments)
    {
        var boxed = new List<object?>(arguments.Length);
        foreach (var arg in arguments)
            boxed.Add(arg.ToObject());
        return RuntimeValue.FromBoxed(Call(interpreter, boxed));
    }
}

/// <summary>
/// Marks an internal callable that deliberately has no [[Construct]] slot.
/// </summary>
public interface ISharpTSNonConstructorCallable : ISharpTSCallable
{
}

/// <summary>
/// Runtime wrapper for named function declarations.
/// </summary>
/// <remarks>
/// Wraps a <see cref="Stmt.Function"/> AST node along with its closure environment.
/// Handles parameter binding (including default values and rest parameters),
/// executes the function body, and propagates return values via <see cref="ExecutionResult"/>.
/// The <see cref="Bind"/> method creates a new function with <c>this</c> bound for method calls.
/// </remarks>
/// <seealso cref="SharpTSArrowFunction"/>
/// <seealso cref="RuntimeEnvironment"/>
public class SharpTSFunction : ISharpTSCallable, ITypeCategorized
{
    /// <inheritdoc />
    public TypeCategory RuntimeCategory => TypeCategory.Function;

    private readonly Stmt.Function _declaration;
    private readonly RuntimeEnvironment _closure;
    private readonly int _arity;
    private readonly SharpTSFunction? _selfReference;
    internal bool IsConstructible { get; }
    internal bool IsStaticMethod => _declaration.IsStatic;
    internal IReadOnlyList<Stmt.Parameter> Parameters => _declaration.Parameters;
    internal SharpTSClass? PrivateOwner { get; set; }
    // `this` value stored on the function itself (from BindThis) rather than in an
    // extra closure scope — otherwise the resolver's scope-distance count wouldn't
    // match the runtime chain and outer-variable captures would be off-by-one.
    private readonly object? _boundThis;
    private readonly bool _hasBoundThis;
    private readonly bool _hasReceiverScope;
    // Functions are ordinary objects for their user-defined string properties.
    // Reuse the descriptor-aware object store for assignment, accessors, and
    // Object.defineProperty invariants.
    private readonly SharpTSObject _properties;
    internal SharpTSObject OwnPropertyStorage => _properties;

    public SharpTSFunction(Stmt.Function declaration, RuntimeEnvironment closure)
        : this(declaration, closure, isConstructible: true)
    {
    }

    internal SharpTSFunction(Stmt.Function declaration, RuntimeEnvironment closure, bool isConstructible)
    {
        _declaration = declaration;
        _closure = closure;
        IsConstructible = isConstructible;
        _properties = new([]);
        _arity = declaration.IsPrivate
            ? declaration.Parameters.TakeWhile(p => p.DefaultValue == null && !p.IsRest).Count()
            : declaration.Parameters.Count(p => p.DefaultValue == null && !p.IsRest && !p.IsOptional);
        InitializeIntrinsicProperties(declaration.Name.Lexeme);
    }

    // A receiver view shares the original function object and its intrinsic
    // descriptors. Only class binding supplies a replacement lexical scope.
    private SharpTSFunction(SharpTSFunction source, RuntimeEnvironment? receiverScope, object? boundThis)
    {
        _selfReference = source._selfReference ?? source;
        _declaration = source._declaration;
        _closure = receiverScope ?? source._closure;
        _arity = source._arity;
        IsConstructible = source.IsConstructible;
        PrivateOwner = source.PrivateOwner;
        _properties = source._properties;
        _hasReceiverScope = receiverScope is not null || source._hasReceiverScope;
        _hasBoundThis = receiverScope is null;
        _boundThis = boundThis;
    }

    private void InitializeIntrinsicProperties(string name)
    {
        _properties.DefineProperty("length", new SharpTSPropertyDescriptor(
            value: (double)_arity, configurable: true));
        _properties.DefineProperty("name", new SharpTSPropertyDescriptor(
            value: name, configurable: true));
        if (IsConstructible)
            _properties.DefineProperty("prototype", new SharpTSPropertyDescriptor(
                value: Interpreter.CreateFunctionPrototype(this),
                writable: true,
                enumerable: false,
                configurable: false));
    }

    /// <summary>JS function-as-object property access.</summary>
    public bool TryGetProperty(string name, out object? value)
    {
        if (_properties.Fields.TryGetValue(name, out value))
            return true;
        value = null;
        return false;
    }

    /// <summary>Returns the names of JS user-assigned properties on this function
    /// (not built-in members like name/length/bind). Used by for...in and Object.keys —
    /// lodash enumerates its own utility map by iterating `for (var key in lodash)`.</summary>
    public IEnumerable<string> PropertyKeys => _properties.OwnEnumerableKeys();

    /// <summary>Sets a JS-object property on this function.</summary>
    public void SetProperty(string name, object? value) => _properties.SetProperty(name, value);
    public bool HasProperty(string name)
        => _properties.HasProperty(name) || _properties.HasSetter(name);
    public bool DefineProperty(string name, SharpTSPropertyDescriptor descriptor)
        => _properties.DefineProperty(name, descriptor);
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
        => _properties.GetOwnPropertyDescriptor(name);
    public bool IsPropertyEnumerable(string name)
        => _properties.GetOwnPropertyDescriptor(name) is { Enumerable: true };
    internal void FreezeOwnProperties() => _properties.Freeze();
    internal void SealOwnProperties() => _properties.Seal();
    internal void PreventExtensions() => _properties.PreventExtensions();
    internal bool IsExtensible => _properties.IsExtensible;

    /// <summary>Sets a symbol-keyed property on this function.</summary>
    public void SetBySymbol(SharpTSSymbol key, object? value)
        => _properties.SetBySymbol(key, value);

    /// <summary>Applies an explicit Symbol definition without invoking assignment setters.</summary>
    internal bool DefineSymbolProperty(SharpTSSymbol key, SharpTSPropertyDescriptor descriptor)
        => _properties.DefineProperty(key, descriptor);

    /// <summary>Reads a symbol-keyed property; returns true and the value
    /// when one is registered. Used by SpeciesConstructor lookup, etc.</summary>
    public bool TryGetSymbolProperty(SharpTSSymbol key, out object? value)
        => _properties.TryGetSymbolDataProperty(key, out value);

    /// <summary>Installs a symbol-keyed accessor pair from defineProperty.</summary>
    public void DefineSymbolAccessor(SharpTSSymbol key, ISharpTSCallable? getter, ISharpTSCallable? setter)
        => _properties.DefineSymbolAccessor(key, getter, setter);

    /// <summary>Returns the accessor pair for the symbol if defined.</summary>
    public bool TryGetSymbolAccessor(SharpTSSymbol key, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
        => _properties.TryGetSymbolAccessor(key, out getter, out setter);

    /// <summary>Removes a JS-object property from this function.</summary>
    public bool DeleteProperty(string name)
        => _properties.DeleteProperty(name);

    /// <summary>
    /// Defines a property with a getter and/or setter on this function.
    /// Supports <c>Object.defineProperty(fn, 'name', { get, set })</c>.
    /// </summary>
    public void DefineAccessor(string name, ISharpTSCallable? getter, ISharpTSCallable? setter)
    {
        _properties.DefineProperty(name, new SharpTSPropertyDescriptor
        {
            Get = getter,
            Set = setter,
            RawGet = getter,
            RawSet = setter,
            HasGet = true,
            HasSet = true,
            Configurable = true,
        });
    }

    /// <summary>Returns the accessor pair for <paramref name="name"/> if defined.</summary>
    public bool TryGetAccessor(string name, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
    {
        if (_properties.HasGetter(name) || _properties.HasSetter(name))
        {
            getter = _properties.GetGetter(name);
            setter = _properties.GetSetter(name);
            return true;
        }
        getter = null;
        setter = null;
        return false;
    }

    public int Arity() => _arity;

    internal bool IsStrict
        => PrivateOwner is not null || _declaration.IsPrivate || _declaration.IsStatic || _closure.IsStrictMode
            || (_declaration.Body is not null
                && Parsing.DirectivePrologue.HasUseStrict(_declaration.Body));

    public object? Call(Interpreter interpreter, List<object?> arguments)
        => CallCore(interpreter, arguments, RuntimeValue.Undefined);

    internal object? CallConstructed(Interpreter interpreter, List<object?> arguments, object? newTarget,
        ClassConstructionFrame? constructionFrame = null)
        => CallCore(interpreter, arguments, RuntimeValue.FromBoxed(newTarget), constructionFrame);

    private RuntimeEnvironment CreateCallEnvironment(Interpreter interpreter, bool usesArguments,
        RuntimeValue newTarget, ClassConstructionFrame? constructionFrame)
    {
        bool functionStrict = IsStrict;
        // The resolver includes a class `this` scope between a static method's
        // body and its lexical closure. Preserve it for both member and bare calls.
        RuntimeEnvironment closure = _declaration.IsStatic
            ? new RuntimeEnvironment(_closure, strictMode: true) : _closure;
        RuntimeEnvironment environment = _declaration.Parameters switch
        {
            [] when !_hasReceiverScope && !usesArguments =>
                new RuntimeEnvironment(closure, "this", RuntimeValue.Undefined, isCatchParameter: false,
                    strictMode: functionStrict),
            // Instance methods already own "this" in the enclosing scope. Keep
            // the parameter in its own activation at the resolver's usual depth.
            [var parameter] when _hasReceiverScope && !_hasBoundThis && !usesArguments && IsPlainParameter(parameter) =>
                new RuntimeEnvironment(closure, parameter.Name.Lexeme, RuntimeValue.Undefined,
                    isCatchParameter: false, strictMode: functionStrict),
            [{ IsRest: false, DefaultValue: null, HasBindingExpressions: false,
                DestructuredProperties: null } parameter]
                when !_hasReceiverScope && !usesArguments && parameter.Name.Lexeme != "this" =>
                new RuntimeEnvironment.ParameterCall(closure, functionStrict, parameter.Name.Lexeme),
            [var first, var second] when !_hasReceiverScope && !usesArguments
                && IsPlainParameter(first) && IsPlainParameter(second) && first.Name.Lexeme != second.Name.Lexeme =>
                new RuntimeEnvironment.TwoParameterCall(closure, functionStrict, first.Name.Lexeme, second.Name.Lexeme),
            _ => new RuntimeEnvironment(closure, functionStrict)
        };
        environment.PrivateClass = PrivateOwner;
        environment.StaticSuper = _declaration.IsStatic;
        environment.NewTarget = newTarget;
        environment.ConstructionFrame = constructionFrame;

        // JS calling convention: if `this` isn't bound by a receiver
        // (bare call `foo()`), it defaults to the global object in
        // sloppy mode and to `undefined` in strict mode. A receiver set
        // via BindThis is stored on the function itself (not an extra
        // closure scope) so scope distances stay aligned with the resolver.
        if (_hasBoundThis)
        {
            environment.Define("this", _boundThis);
        }
        else if (!_hasReceiverScope)
        {
            environment.Define("this",
                functionStrict ? SharpTSUndefined.Instance : (object?)interpreter.GlobalThis);
        }
        // Bind(instance) owns the existing receiver closure; BindThis owns the
        // activation slot. Keep those resolver scope distances unchanged.
        constructionFrame?.AttachThisBinding(_hasBoundThis ? environment : _closure);
        return environment;
    }

    private object? CallCore(Interpreter interpreter, List<object?> arguments, RuntimeValue newTarget,
        ClassConstructionFrame? constructionFrame = null)
    {
        if (PrivateOwner is not null && !_declaration.IsStatic && !_hasReceiverScope)
            return BindInstanceReceiver(_hasBoundThis ? _boundThis : SharpTSUndefined.Instance)
                .CallCore(interpreter, arguments, newTarget, constructionFrame);
        if (_declaration.Body == null)
            throw new Exception($"Cannot invoke abstract method '{_declaration.Name.Lexeme}'.");

        bool usesArguments = ArgumentsUsage.UsesArguments(_declaration);
        var environment = CreateCallEnvironment(interpreter, usesArguments, newTarget, constructionFrame);

        // Bind the JS-spec `arguments` array-like to the current call's args.
        // Arrow functions do NOT bind `arguments` — they inherit from the
        // enclosing non-arrow function (handled by SharpTSArrowFunction).
        // Materialized only when the body can observe it (ArgumentsUsage scan).
        if (usesArguments)
        {
            environment.Define("arguments", SharpTSArguments.Create(arguments, interpreter, _selfReference ?? this,
                environment, _declaration.Parameters, _declaration.Body));
        }
        ParameterBinder.Bind(_declaration.Parameters, arguments, environment, interpreter, _declaration.Body);
        var prepared = ParameterBinder.PrepareBody(_declaration.Parameters, _declaration.Body, environment, interpreter);

        List<Stmt> body = prepared.Statements;
        if (constructionFrame?.Owner.Superclass is not null)
        {
            // The parser prepends these assignments before the source body.
            // Derived parameter properties become observable only after super
            // binds this and installs the owner's instance elements.
            var parameterProperties = body.Where(IsSyntheticParameterProperty).ToList();
            if (parameterProperties.Count != 0)
            {
                body = body.Where(statement => !IsSyntheticParameterProperty(statement)).ToList();
                constructionFrame.SetParameterPropertyInitializer(() =>
                {
                    var initialization = interpreter.ExecuteBlock(parameterProperties, prepared.Environment);
                    if (initialization.Type == ExecutionResult.ResultType.Throw)
                        throw ThrowException.FromResult(initialization.Value.ToObject(), initialization.FromGuestThrow);
                });
            }
        }

        using var debugFrame = interpreter.EnterDebugFrame(
            _declaration.Name.Lexeme, prepared.Environment, _declaration);
        var result = interpreter.ExecuteBlock(body, prepared.Environment);
        if (result.Type == ExecutionResult.ResultType.Return)
        {
            return result.Value.ToObject();
        }
        if (result.Type == ExecutionResult.ResultType.Throw)
        {
            // Preserve the original thrown value so the outer catch receives the actual
            // Error/object. Wrapping in `new Exception(Stringify(...))` flattens it to a
            // string, which breaks `e.message`/`e.name` at any .NET-interop boundary
            // (delegate callbacks, reflected calls) where the error can't round-trip
            // through ExecutionResult.
            throw ThrowException.FromResult(result.Value.ToObject(), result.FromGuestThrow);
        }

        // A function that completes without an explicit `return <expr>` evaluates
        // to JS `undefined`, not `null`. Return the sentinel (matching CallV2's
        // RuntimeValue.Undefined) so getters/private methods invoked via this
        // boxed path observe `undefined` for off-the-end completion (#603).
        return SharpTSUndefined.Instance;
    }

    private bool IsSyntheticParameterProperty(Stmt statement)
        => statement is Stmt.Expression
        {
            Expr: Expr.Set { Object: Expr.This, Value: Expr.Variable value } set
        } && _declaration.Parameters.Any(parameter => parameter.IsParameterProperty
            && ReferenceEquals(set.Name, parameter.Name)
            && ReferenceEquals(value.Name, parameter.Name));

    public SharpTSFunction Bind(SharpTSInstance instance)
        => BindInstanceReceiver(instance);

    /// <summary>Preserves the class receiver scope for an arbitrary guest object.</summary>
    internal SharpTSFunction BindInstanceReceiver(object? instance)
    {
        if (_declaration.IsStatic) return BindThis(instance);
        RuntimeEnvironment closure = _hasReceiverScope ? _closure.Enclosing! : _closure;
        RuntimeEnvironment environment = new(closure, "this", RuntimeValue.FromBoxed(instance), isCatchParameter: false);

        // Propagate 'super' from closure if present (needed for methods in derived classes)
        // Use TryGet to avoid exceptions - 'super' may not be in scope for non-derived classes
        if (closure.TryGet("super", out var superclass) && superclass != null)
        {
            environment.Define("super", superclass);
        }

        return new SharpTSFunction(this, environment, boundThis: null);
    }

    /// <summary>
    /// Binds this function to a class receiver (for static methods and static
    /// accessors, where `this` should refer to the class itself).
    /// </summary>
    public SharpTSFunction BindStatic(SharpTSClass klass)
    {
        if (_declaration.IsStatic) return BindThis(klass);
        RuntimeEnvironment environment = new(_closure, "this", RuntimeValue.FromObject(klass), isCatchParameter: false);
        if (klass.Superclass != null)
        {
            environment.Define("super", klass.Superclass);
        }
        return new SharpTSFunction(this, environment, boundThis: null);
    }

    /// <summary>
    /// Binds this function to an arbitrary `this` value. Used by `new Func()`
    /// to bind the fresh instance, and by `Function.prototype.call/apply`.
    /// </summary>
    public SharpTSFunction BindThis(object? thisValue)
        => new(this, receiverScope: null, boundThis: thisValue);

    internal static bool IsPlainParameter(Stmt.Parameter parameter)
        => parameter is { IsRest: false, DefaultValue: null, HasBindingExpressions: false,
            DestructuredProperties: null, Name.IsGeneratedTemporary: false }
            && parameter.Name.Lexeme is not ("this" or "arguments");

    internal bool IsSelfBinding(string name)
        => _closure.TryReadPlainLocal(name, out var binding) && binding.IsObject
            && ReferenceEquals(binding.AsObjectUnsafe<object>(), this);

    internal bool CanForwardNumber => GetType() == typeof(SharpTSFunction) && PrivateOwner is null
        && _declaration.Body is not null && !ArgumentsUsage.UsesArguments(_declaration);

    internal bool TryReturnForwardedNumber(Interpreter interpreter, RuntimeValue input, out RuntimeValue value)
    {
        value = default;
        return CanForwardNumber && TryReturnWithoutActivation(interpreter, [input], out value);
    }

    // A direct parameter return cannot expose its activation. A numeric guard
    // can also finish the call here, provided no declaration can shadow the
    // parameter. On a miss the ordinary body still runs from its first statement.
    private bool TryReturnWithoutActivation(Interpreter interpreter, ReadOnlySpan<RuntimeValue> arguments,
        out RuntimeValue value)
    {
        value = default;
        if (_declaration.Parameters is [var firstParameter, var secondParameter])
        {
            // Only direct arithmetic on two actual numbers. Defaults, aliasing
            // and any expression with guest effects require ordinary binding.
            return arguments.Length >= 2 && arguments[0].IsNumber && arguments[1].IsNumber
                && _declaration.Body is [Stmt.Return { Value: { } body }]
                && IsPlainParameter(firstParameter) && IsPlainParameter(secondParameter)
                && firstParameter.Name.Lexeme != secondParameter.Name.Lexeme
                && !_declaration.IsStatic && !_hasReceiverScope && interpreter.CanOmitSynchronousScope
                && interpreter.TryEvaluateNumericReturn(body, firstParameter.Name.Lexeme, arguments[0].AsNumber(),
                    null, this, out value, secondParameter.Name.Lexeme, arguments[1].AsNumber());
        }
        if (_declaration.Parameters is not [var parameter] || !IsPlainParameter(parameter)
            || !interpreter.CanOmitSynchronousScope)
            return false;

        var argument = arguments.IsEmpty ? RuntimeValue.Undefined : arguments[0];
        if (argument.IsNumber && interpreter.TryReuseNumericReturn(this, argument.AsNumber(), out value))
            return true;
        Expr? expression;
        Interpreter.NumericReturnGuard? guard = null;
        if (_declaration.Body is [Stmt.Return direct])
            expression = direct.Value;
        else if (_declaration.Body is [Stmt.If
            {
                Condition: Expr.Binary
                {
                    Left: Expr.Variable variable, Right: Expr.Literal { Value: double bound },
                    Operator.Type: TokenType.LESS or TokenType.LESS_EQUAL or TokenType.GREATER or TokenType.GREATER_EQUAL
                } comparison,
                ThenBranch: Stmt.Return early, ElseBranch: null
            }, Stmt.Return fallback]
            && argument.IsNumber && !variable.Name.IsGeneratedTemporary && variable.Name.Lexeme == parameter.Name.Lexeme)
        {
            bool taken = Interpreter.EvaluateComparison(comparison.Operator.Type, argument.AsNumber(), bound);
            expression = taken ? early.Value : fallback.Value;
            if (!taken)
            {
                if (early.Value is Expr.Variable first && !first.Name.IsGeneratedTemporary
                    && first.Name.Lexeme == parameter.Name.Lexeme)
                    guard = new(comparison.Operator.Type, bound, null);
                else if (early.Value is Expr.Literal { Value: double constant })
                    guard = new(comparison.Operator.Type, bound, constant);
            }
        }
        else
            return false;

        // Object-tagged host values still need VisitReturn's normalization.
        if (expression is Expr.Variable result && !result.Name.IsGeneratedTemporary
            && result.Name.Lexeme == parameter.Name.Lexeme && !argument.IsObject)
            value = argument;
        else if (expression is Expr.Literal { Value: double number })
            value = RuntimeValue.FromNumber(number);
        else if (argument.IsNumber && expression is not null && !_declaration.IsStatic && !_hasReceiverScope)
            return interpreter.TryEvaluateNumericReturn(expression, parameter.Name.Lexeme,
                argument.AsNumber(), guard, this, out value);
        else
            return false;
        return true;
    }

    /// <summary>
    /// V2 call path — avoids boxing at parameter and return boundaries.
    /// </summary>
    public RuntimeValue CallV2(Interpreter interpreter, ReadOnlySpan<RuntimeValue> arguments)
    {
        if (PrivateOwner is not null && !_declaration.IsStatic && !_hasReceiverScope)
            return BindInstanceReceiver(_hasBoundThis ? _boundThis : SharpTSUndefined.Instance)
                .CallV2(interpreter, arguments);
        if (_declaration.Body == null)
        {
            throw new Exception($"Cannot invoke abstract method '{_declaration.Name.Lexeme}'.");
        }

        bool usesArguments = ArgumentsUsage.UsesArguments(_declaration);
        if (!usesArguments && TryReturnWithoutActivation(interpreter, arguments, out var direct))
            return direct;
        var environment = CreateCallEnvironment(interpreter, usesArguments, RuntimeValue.Undefined, null);

        // See Call for the JS-spec rationale; materialize the args span into a
        // SharpTSArray so `arguments[i]` and `arguments.length` work — but only
        // when the body can observe it (ArgumentsUsage scan).
        if (usesArguments)
        {
            var argsList = new List<object?>(arguments.Length);
            for (int i = 0; i < arguments.Length; i++) argsList.Add(arguments[i].ToObject());
            environment.Define("arguments", SharpTSArguments.Create(argsList, interpreter, _selfReference ?? this,
                environment, _declaration.Parameters, _declaration.Body));
        }
        var prepared = ParameterBinder.BindAndPrepareBodyRV(
            _declaration.Parameters, arguments, environment, interpreter, _declaration.Body);

        using var debugFrame = interpreter.EnterDebugFrame(
            _declaration.Name.Lexeme, prepared.Environment, _declaration);
        var result = interpreter.ExecuteBlock(prepared.Statements, prepared.Environment);
        if (result.Type == ExecutionResult.ResultType.Return)
        {
            return result.Value;
        }
        if (result.Type == ExecutionResult.ResultType.Throw)
        {
            // Propagate the original throw value (SharpTSError, SharpTSInstance,
            // string, etc.) through ThrowException so try/catch blocks up the
            // stack see the actual thrown object rather than a stringified
            // message. Without this, `catch (e) { e.constructor === TypeError }`
            // breaks for any throw that crosses a function-call boundary.
            throw ThrowException.FromResult(result.Value.ToObject(), result.FromGuestThrow);
        }

        return RuntimeValue.Undefined;
    }

    public override string ToString() => $"<fn {_declaration.Name.Lexeme}>";
}

/// <summary>
/// Runtime wrapper for arrow function expressions.
/// </summary>
/// <remarks>
/// Wraps an <see cref="Expr.ArrowFunction"/> AST node along with its closure environment.
/// Supports both expression bodies (<c>x =&gt; x + 1</c>) and block bodies (<c>x =&gt; { return x + 1; }</c>).
/// For arrow functions (<c>HasOwnThis=false</c>), <c>this</c> is captured from the enclosing scope via the closure.
/// For function expressions and object method shorthand (<c>HasOwnThis=true</c>), <c>this</c> is bound at call time.
/// </remarks>
/// <seealso cref="SharpTSFunction"/>
public class SharpTSArrowFunction : ISharpTSCallable, ITypeCategorized
{
    /// <inheritdoc />
    public TypeCategory RuntimeCategory => TypeCategory.Function;

    private readonly Expr.ArrowFunction _declaration;
    private readonly RuntimeEnvironment _closure;
    private readonly int _arity;
    // null = no specialization; empty = `a - b`; otherwise `a.<property> - b.<property>`.
    // One reference keeps the footprint of every other arrow function small.
    private readonly string? _simpleSortProperty;
    private readonly SharpTSArrowFunction? _selfReference;
    // Receiver bound via Bind(). Stored on the function itself rather than
    // wrapping _closure with an extra scope — otherwise runtime scope depth
    // wouldn't match the resolver's static distances and outer captures break.
    private readonly object? _boundThis;
    private readonly bool _hasBoundThis;
    // Arrow/function expressions are ordinary objects for user-defined string
    // properties, including descriptor attributes and accessors.
    private SharpTSObject _properties;
    internal SharpTSObject OwnPropertyStorage => _properties;

    /// <summary>
    /// Indicates whether this function has its own 'this' binding (function expressions)
    /// versus capturing 'this' from enclosing scope (arrow functions).
    /// </summary>
    public bool HasOwnThis { get; }

    /// <summary>Ordinary function expressions support construction; methods and arrows do not.</summary>
    public bool IsConstructible => HasOwnThis && !_declaration.IsMethod;

    public SharpTSArrowFunction(Expr.ArrowFunction declaration, RuntimeEnvironment closure, bool hasOwnThis = false)
        : this(declaration, closure, hasOwnThis, boundThis: null, hasBoundThis: false)
    {
    }

    private SharpTSArrowFunction(Expr.ArrowFunction declaration, RuntimeEnvironment closure, bool hasOwnThis, object? boundThis, bool hasBoundThis)
    {
        _properties = new([]);
        _declaration = declaration;
        _closure = closure;
        HasOwnThis = hasOwnThis;
        _boundThis = boundThis;
        _hasBoundThis = hasBoundThis;
        _arity = declaration.Parameters.Count(p => p.DefaultValue == null && !p.IsRest && !p.IsOptional);
        _simpleSortProperty = DescribeSimpleSortComparator(declaration);
        InitializeIntrinsicProperties(declaration.Name?.Lexeme ?? "");
    }

    // A receiver-bound view shares the original function's metadata. Building
    // fresh intrinsic descriptors/prototype only to discard them is unnecessary.
    private SharpTSArrowFunction(SharpTSArrowFunction source, object receiver)
    {
        _selfReference = source._selfReference ?? source;
        _declaration = source._declaration;
        _closure = source._closure;
        _arity = source._arity;
        _simpleSortProperty = source._simpleSortProperty;
        HasOwnThis = true;
        _boundThis = receiver;
        _hasBoundThis = true;
        _properties = source._properties;
    }

    private void InitializeIntrinsicProperties(string name)
    {
        _properties.DefineProperty("length", new SharpTSPropertyDescriptor(
            value: (double)_arity, configurable: true));
        _properties.DefineProperty("name", new SharpTSPropertyDescriptor(
            value: name, configurable: true));
        if (IsConstructible)
        {
            _properties.DefineProperty("prototype", new SharpTSPropertyDescriptor(
                value: Interpreter.CreateFunctionPrototype(this),
                writable: true,
                enumerable: false,
                configurable: false));
        }
    }

    /// <summary>JS function-as-object property access.</summary>
    public bool TryGetProperty(string name, out object? value)
    {
        if (_properties.Fields.TryGetValue(name, out value))
            return true;
        value = null;
        return false;
    }

    /// <summary>User-assigned property names on this arrow/function-expression.</summary>
    public IEnumerable<string> PropertyKeys => _properties.OwnEnumerableKeys();

    /// <summary>Sets a JS-object property on this arrow function.</summary>
    public void SetProperty(string name, object? value) => _properties.SetProperty(name, value);
    public bool HasProperty(string name)
        => _properties.HasProperty(name) || _properties.HasSetter(name);
    public bool DefineProperty(string name, SharpTSPropertyDescriptor descriptor)
        => _properties.DefineProperty(name, descriptor);
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
        => _properties.GetOwnPropertyDescriptor(name);
    public bool IsPropertyEnumerable(string name)
        => _properties.GetOwnPropertyDescriptor(name) is { Enumerable: true };
    internal void FreezeOwnProperties() => _properties.Freeze();
    internal void SealOwnProperties() => _properties.Seal();
    internal void PreventExtensions() => _properties.PreventExtensions();
    internal bool IsExtensible => _properties.IsExtensible;

    /// <summary>Sets a symbol-keyed property on this arrow function.</summary>
    public void SetBySymbol(SharpTSSymbol key, object? value)
        => _properties.SetBySymbol(key, value);

    /// <summary>Applies an explicit Symbol definition without invoking assignment setters.</summary>
    internal bool DefineSymbolProperty(SharpTSSymbol key, SharpTSPropertyDescriptor descriptor)
        => _properties.DefineProperty(key, descriptor);

    /// <summary>Reads a symbol-keyed property; returns true and the value
    /// when one is registered.</summary>
    public bool TryGetSymbolProperty(SharpTSSymbol key, out object? value)
        => _properties.TryGetSymbolDataProperty(key, out value);

    /// <summary>Installs a symbol-keyed accessor pair from defineProperty.</summary>
    public void DefineSymbolAccessor(SharpTSSymbol key, ISharpTSCallable? getter, ISharpTSCallable? setter)
        => _properties.DefineSymbolAccessor(key, getter, setter);

    /// <summary>Returns the accessor pair for the symbol if defined.</summary>
    public bool TryGetSymbolAccessor(SharpTSSymbol key, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
        => _properties.TryGetSymbolAccessor(key, out getter, out setter);

    /// <summary>Removes a JS-object property from this arrow function.</summary>
    public bool DeleteProperty(string name)
        => _properties.DeleteProperty(name);

    /// <summary>Defines a getter/setter pair via Object.defineProperty.</summary>
    public void DefineAccessor(string name, ISharpTSCallable? getter, ISharpTSCallable? setter)
    {
        _properties.DefineProperty(name, new SharpTSPropertyDescriptor
        {
            Get = getter,
            Set = setter,
            RawGet = getter,
            RawSet = setter,
            HasGet = true,
            HasSet = true,
            Configurable = true,
        });
    }

    /// <summary>Returns the accessor pair for <paramref name="name"/> if defined.</summary>
    public bool TryGetAccessor(string name, out ISharpTSCallable? getter, out ISharpTSCallable? setter)
    {
        if (_properties.HasGetter(name) || _properties.HasSetter(name))
        {
            getter = _properties.GetGetter(name);
            setter = _properties.GetSetter(name);
            return true;
        }
        getter = null;
        setter = null;
        return false;
    }

    public int Arity() => _arity;

    internal string? SimpleSortProperty => _simpleSortProperty;

    /// <summary>
    /// Evaluates the common pure sort-comparator forms <c>a - b</c> and
    /// <c>a.key - b.key</c> without allocating a call environment. Property
    /// reads still use the interpreter's ordinary observable Get operation.
    /// </summary>
    internal bool TryEvaluateSimpleSortComparator(
        Interpreter interpreter,
        object? first,
        object? second,
        out double result)
    {
        if (_simpleSortProperty is null || (_simpleSortProperty.Length != 0
            && (first is null or SharpTSUndefined || second is null or SharpTSUndefined)))
        {
            // Let the member expressions perform RequireObjectCoercible in
            // evaluation order, including any getter before the nullish base.
            result = 0;
            return false;
        }

        object? left = first;
        object? right = second;
        if (_simpleSortProperty.Length != 0)
        {
            left = interpreter.GetPropertyValue(left, _simpleSortProperty);
            right = interpreter.GetPropertyValue(right, _simpleSortProperty);
        }

        if (left is double leftNumber && right is double rightNumber)
        {
            result = leftNumber - rightNumber;
        }
        else
        {
            // Subtraction converts both operands with ToNumeric. Sort applies
            // ToNumber only to the returned difference, which may be a BigInt.
            var subtraction = (Expr.Binary)_declaration.ExpressionBody!;
            var difference = interpreter.EvaluateBinaryOperationRV(
                subtraction.Operator, RuntimeValue.FromBoxed(left), RuntimeValue.FromBoxed(right));
            result = interpreter.ToNumberWithPrimitive(difference.ToObject());
        }
        return true;
    }

    private static string? DescribeSimpleSortComparator(
        Expr.ArrowFunction declaration)
    {
        if (declaration.Parameters.Count != 2
            || declaration.ExpressionBody is not Expr.Binary
            {
                Operator.Type: TokenType.MINUS
            } binary)
        {
            return null;
        }

        foreach (Stmt.Parameter parameter in declaration.Parameters)
        {
            if (parameter.DefaultValue is not null
                || parameter.IsRest
                || parameter.IsOptional)
            {
                return null;
            }
        }

        string firstName = declaration.Parameters[0].Name.Lexeme;
        string secondName = declaration.Parameters[1].Name.Lexeme;
        if (binary.Left is Expr.Variable left
            && left.Name.Lexeme == firstName
            && binary.Right is Expr.Variable right
            && right.Name.Lexeme == secondName)
        {
            return string.Empty;
        }

        if (binary.Left is Expr.Get
            {
                Object: Expr.Variable leftReceiver,
                Optional: false,
                Defaulted: false
            } leftGet
            && leftReceiver.Name.Lexeme == firstName
            && binary.Right is Expr.Get
            {
                Object: Expr.Variable rightReceiver,
                Optional: false,
                Defaulted: false
            } rightGet
            && rightReceiver.Name.Lexeme == secondName
            && leftGet.Name.Lexeme == rightGet.Name.Lexeme)
        {
            return leftGet.Name.Lexeme;
        }

        return null;
    }

    internal bool IsStrict
        => _closure.IsStrictMode
            || (_declaration.BlockBody is not null
                && Parsing.DirectivePrologue.HasUseStrict(_declaration.BlockBody));

    public object? Call(Interpreter interpreter, List<object?> arguments)
        => CallCore(interpreter, arguments, RuntimeValue.Undefined);

    internal object? CallConstructed(Interpreter interpreter, List<object?> arguments, object? newTarget)
        => CallCore(interpreter, arguments, RuntimeValue.FromBoxed(newTarget));

    private object? CallCore(Interpreter interpreter, List<object?> arguments, RuntimeValue newTarget)
    {
        // Check for function-level "use strict" directive in block body
        bool functionStrict = IsStrict;
        RuntimeEnvironment closure = _closure;
        if (_declaration.Name != null)
        {
            closure = new RuntimeEnvironment(_closure);
            closure.Define(_declaration.Name.Lexeme, _selfReference ?? this);
        }
        RuntimeEnvironment environment = functionStrict
            ? new RuntimeEnvironment(closure, strictMode: true)
            : new RuntimeEnvironment(closure);
        if (HasOwnThis)
        {
            environment.NewTarget = newTarget;
            environment.ConstructionFrame = null;
        }

        // Defaults can observe their own arguments binding before the body runs.
        if (HasOwnThis && ArgumentsUsage.UsesArguments(_declaration))
            environment.Define("arguments", SharpTSArguments.Create(arguments, interpreter, _selfReference ?? this,
                environment, _declaration.Parameters, _declaration.BlockBody));

        // Receiver bound via Bind() is stored on the function itself, not in an
        // extra closure scope — see field comment on _boundThis.
        if (_hasBoundThis)
        {
            environment.Define("this", _boundThis);
        }
        else if (HasOwnThis)
        {
            // ECMA-262: a function expression invoked as `fn()` (bare call) has
            // its own `this` — globalThis in sloppy mode, undefined in strict
            // mode. Without this binding, the harness-loading IIFE
            // `(function(){...})()` (which writes to `this.name = ...`) throws
            // "Undefined variable 'this'" at the resolver level, taking out
            // the entire test262 harness and cascading to ~830 tests showing
            // as RuntimeError rather than their real outcome.
            //
            // True arrow functions (HasOwnThis=false) inherit `this` from the
            // enclosing closure per spec, so this branch only fires for
            // function expressions.
            environment.Define("this",
                functionStrict ? SharpTSUndefined.Instance : (object?)interpreter.GlobalThis);
        }
        ParameterBinder.Bind(_declaration.Parameters, arguments, environment, interpreter, _declaration.BlockBody);
        var prepared = ParameterBinder.PrepareBody(_declaration.Parameters, _declaration.BlockBody, environment, interpreter);

        using var debugFrame = interpreter.EnterDebugFrame(
            _declaration.Name?.Lexeme ?? "<arrow>", prepared.Environment, _declaration);
        if (_declaration.ExpressionBody != null)
        {
            // Expression body - evaluate and return directly
            RuntimeEnvironment previous = interpreter.Environment;
            try
            {
                interpreter.SetEnvironment(prepared.Environment);
                return interpreter.Evaluate(_declaration.ExpressionBody);
            }
            finally
            {
                interpreter.SetEnvironment(previous);
            }
        }
        else if (_declaration.BlockBody != null)
        {
            // Block body - execute statements, catch return
            var result = interpreter.ExecuteBlock(prepared.Statements, prepared.Environment);
            if (result.Type == ExecutionResult.ResultType.Return)
            {
                return result.Value.ToObject();
            }
            if (result.Type == ExecutionResult.ResultType.Throw)
            {
                // See SharpTSFunction.Call — preserve original thrown value.
                throw ThrowException.FromResult(result.Value.ToObject(), result.FromGuestThrow);
            }
        }

        return SharpTSUndefined.Instance;
    }

    // For () => f(x), both captures must be plain slots. Callers must still
    // establish that f can return without running arbitrary guest code.
    internal SharpTSFunction? GetNumericForwarder(Interpreter interpreter, out RuntimeValue argument,
        out string? inputName)
    {
        argument = default;
        inputName = null;
        if (!HasOwnThis && !_hasBoundThis && _declaration is { Name: null, Parameters.Count: 0,
                ExpressionBody: Expr.Call { Callee: Expr.Variable target, Arguments: [Expr.Variable input],
                    Optional: false, EvalObjectEnvironments: null, IsCapturedIntrinsicEval: false } }
            && interpreter.CanOmitSynchronousScope
            && interpreter.TryReadNumericBinding(_closure, target, 1, out var callee)
            && callee.TryAsObject<SharpTSFunction>(out var function)
            && interpreter.TryReadNumericBinding(_closure, input, 1, out argument) && argument.IsNumber)
        {
            inputName = input.Name.Lexeme;
            return function;
        }
        return null;
    }

    /// <summary>
    /// V2 call path — avoids boxing at parameter and return boundaries.
    /// </summary>
    public RuntimeValue CallV2(Interpreter interpreter, ReadOnlySpan<RuntimeValue> arguments)
    {
        if (_declaration.ExpressionBody is Expr.Call
            && GetNumericForwarder(interpreter, out var argument, out _) is { } function
            && function.TryReturnForwardedNumber(interpreter, argument, out var forwarded))
            return forwarded;

        bool functionStrict = IsStrict;
        RuntimeEnvironment closure = _closure;
        if (_declaration.Name != null)
        {
            closure = new RuntimeEnvironment(_closure);
            closure.Define(_declaration.Name.Lexeme, _selfReference ?? this);
        }
        RuntimeEnvironment environment = functionStrict
            ? new RuntimeEnvironment(closure, strictMode: true)
            : new RuntimeEnvironment(closure);
        if (HasOwnThis)
        {
            environment.NewTarget = RuntimeValue.Undefined;
            environment.ConstructionFrame = null;
        }

        // True arrows inherit arguments; own-this expressions snapshot before defaults.
        if (HasOwnThis && ArgumentsUsage.UsesArguments(_declaration))
        {
            var argsList = new List<object?>(arguments.Length);
            for (int i = 0; i < arguments.Length; i++) argsList.Add(arguments[i].ToObject());
            environment.Define("arguments", SharpTSArguments.Create(argsList, interpreter, _selfReference ?? this,
                environment, _declaration.Parameters, _declaration.BlockBody));
        }
        if (_hasBoundThis)
        {
            environment.Define("this", _boundThis);
        }
        else if (HasOwnThis)
        {
            // ECMA-262: function-expression's own `this` is globalThis (sloppy)
            // or undefined (strict). Mirrors the legacy Call path above.
            environment.Define("this",
                functionStrict ? SharpTSUndefined.Instance : (object?)interpreter.GlobalThis);
        }
        var prepared = ParameterBinder.BindAndPrepareBodyRV(
            _declaration.Parameters, arguments, environment, interpreter, _declaration.BlockBody);

        using var debugFrame = interpreter.EnterDebugFrame(
            _declaration.Name?.Lexeme ?? "<arrow>", prepared.Environment, _declaration);
        if (_declaration.ExpressionBody != null)
        {
            RuntimeEnvironment previous = interpreter.Environment;
            try
            {
                interpreter.SetEnvironment(prepared.Environment);
                return interpreter.EvaluateRV(_declaration.ExpressionBody);
            }
            finally
            {
                interpreter.SetEnvironment(previous);
            }
        }
        else if (_declaration.BlockBody != null)
        {
            var result = interpreter.ExecuteBlock(prepared.Statements, prepared.Environment);
            if (result.Type == ExecutionResult.ResultType.Return)
            {
                return result.Value;
            }
            if (result.Type == ExecutionResult.ResultType.Throw)
            {
                // Propagate the original throw value (SharpTSError, SharpTSInstance,
            // string, etc.) through ThrowException so try/catch blocks up the
            // stack see the actual thrown object rather than a stringified
            // message. Without this, `catch (e) { e.constructor === TypeError }`
            // breaks for any throw that crosses a function-call boundary.
            throw ThrowException.FromResult(result.Value.ToObject(), result.FromGuestThrow);
            }
        }

        return RuntimeValue.Undefined;
    }

    /// <summary>
    /// Binds 'this' to the given object. Only applicable for function expressions with HasOwnThis=true.
    /// </summary>
    /// <param name="thisObject">The object to bind as 'this'.</param>
    /// <returns>A new SharpTSArrowFunction with 'this' bound.</returns>
    public SharpTSArrowFunction Bind(object thisObject)
    {
        // Receiver views share metadata and user-property storage with the
        // canonical function returned by property reads.
        return new SharpTSArrowFunction(this, thisObject);
    }

    public override string ToString()
    {
        if (_declaration.Name != null)
            return $"<fn {_declaration.Name.Lexeme}>";
        return "<arrow fn>";
    }
}
