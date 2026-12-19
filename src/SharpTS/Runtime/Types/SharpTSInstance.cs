using SharpTS.Parsing;
using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.TypeSystem;

namespace SharpTS.Runtime.Types;

/// <summary>
/// Runtime representation of an instantiated class object.
/// </summary>
/// <remarks>
/// Created when a <see cref="SharpTSClass"/> is invoked (e.g., <c>new MyClass()</c>).
/// Stores the first own string property inline. Property access delegates to the
/// class for method lookups, getters, and setters. Uses <see cref="Token"/> for
/// property names to enable precise error reporting with source location.
/// </remarks>
/// <seealso cref="SharpTSClass"/>
/// <seealso cref="SharpTSObject"/>
public class SharpTSInstance(SharpTSClass klass) : ISharpTSPropertyAccessor, ITypeCategorized
{
    private readonly SharpTSClass _klass = klass;

    /// <summary>
    /// Gets the class that this instance was created from.
    /// Used for ES2022 private field brand checking.
    /// </summary>
    public SharpTSClass RuntimeClass => _klass;

    /// <inheritdoc />
    public TypeCategory RuntimeCategory => TypeCategory.Instance;

    // Data and accessor descriptors share a single creation order. The kind is
    // explicit because an accessor can have both halves undefined.
    private readonly record struct StringProperty(
        object? Value, PropertyDescriptorFlags Flags, bool IsAccessor = false,
        ISharpTSCallable? Getter = null, ISharpTSCallable? Setter = null);

    private string? _inlineName;
    private StringProperty _inlineProperty;
    private OrderedDictionary<string, StringProperty>? _properties;
    private SharpTSObject? _symbolProperties;
    private Interpreter? _interpreter;
    internal Interpreter? OwningInterpreter => _interpreter;

    // Dynamic prototype chains (including Error) don't use the nominal cache.
    private Dictionary<string, PropertyResolution>? _lookupCache;

    /// <summary>
    /// Whether this instance is frozen (no property additions, removals, or modifications).
    /// </summary>
    public bool IsFrozen { get; private set; }

    /// <summary>
    /// Whether this instance is sealed (no property additions or removals, but modifications allowed).
    /// </summary>
    public bool IsSealed { get; private set; }

    /// <summary>
    /// Whether this instance is extensible (can have new properties added).
    /// </summary>
    public bool IsExtensible { get; private set; } = true;

    /// <summary>
    /// The instance's effective prototype. Construction may select another
    /// constructor's prototype while retaining this instance's private brands.
    /// </summary>
    public object? Prototype => HasExplicitPrototype ? _explicitPrototype : _klass.Prototype;
    private object? _explicitPrototype;
    internal bool HasExplicitPrototype { get; private set; }
    internal bool UsesDynamicPrototypeChain
        => HasExplicitPrototype || _klass.HasModifiedInstancePrototypeChain
            // Native Error defaults are ordinary mutable prototype properties,
            // including when reached through several user-defined subclasses.
            || _klass is SharpTSErrorClass;

    internal void SetExplicitPrototype(object? prototype)
    {
        _explicitPrototype = prototype;
        HasExplicitPrototype = true;
    }

    /// <summary>
    /// Freezes this instance, preventing any property changes.
    /// </summary>
    public void Freeze()
    {
        SetOwnPropertyIntegrityLevel(frozen: true);
        _symbolProperties?.Freeze();
        IsFrozen = true;
        IsSealed = true; // Frozen implies sealed
        IsExtensible = false; // Frozen implies non-extensible
    }

    /// <summary>
    /// Seals this instance, preventing property additions/removals but allowing modifications.
    /// </summary>
    public void Seal()
    {
        SetOwnPropertyIntegrityLevel(frozen: false);
        _symbolProperties?.Seal();
        IsSealed = true;
        IsExtensible = false;
    }

    /// <summary>
    /// Applies SetIntegrityLevel's descriptor changes to every own instance
    /// field, preserving writability when sealing and clearing it when freezing.
    /// </summary>
    private void SetOwnPropertyIntegrityLevel(bool frozen)
    {
        static StringProperty Restrict(StringProperty property, bool frozen)
            => property with { Flags = PropertyDescriptorFlags.ForDefineProperty(
                writable: !frozen && property.Flags.Writable,
                enumerable: property.Flags.Enumerable, configurable: false) };

        if (_properties is null)
        {
            if (_inlineName is not null)
                _inlineProperty = Restrict(_inlineProperty, frozen);
            return;
        }
        for (int i = 0; i < _properties.Count; i++)
            _properties.SetAt(i, Restrict(_properties.GetAt(i).Value, frozen));
    }

    /// <summary>
    /// Prevents adding new properties to this instance.
    /// </summary>
    public void PreventExtensions()
    {
        IsExtensible = false;
        _symbolProperties?.PreventExtensions();
    }

    /// <summary>
    /// Gets all symbol-keyed property names.
    /// </summary>
    public IEnumerable<SharpTSSymbol> GetSymbolPropertyNames()
    {
        return _symbolProperties?.GetSymbolPropertyNames() ?? [];
    }

    private enum ResolutionType
    {
        Getter,      // Resolved to a getter (invoke on each access)
        Method,      // Resolved to the canonical prototype method
        AutoAccessor,// Resolved to an auto-accessor (TypeScript 4.9+)
        NotFound     // Property doesn't exist (cache negative lookups)
    }

    private sealed class PropertyResolution
    {
        public required ResolutionType Type { get; init; }
        public ISharpTSCallable? Function { get; init; }
    }

    public void SetInterpreter(Interpreter interpreter) => _interpreter = interpreter;

    private PropertyResolution ResolveProperty(string name)
    {
        // Check for an inherited auto-accessor (TypeScript 4.9+).
        if (_klass.HasInstanceAutoAccessor(name))
        {
            return new PropertyResolution { Type = ResolutionType.AutoAccessor };
        }

        // Check for getter
        SharpTSFunction? getter = _klass.FindGetter(name);
        if (getter != null)
        {
            return new PropertyResolution
            {
                Type = ResolutionType.Getter,
                Function = getter
            };
        }

        // Check for method
        ISharpTSCallable? method = _klass.FindMethod(name);
        if (method != null)
        {
            return new PropertyResolution
            {
                Type = ResolutionType.Method,
                Function = method
            };
        }

        // Cache negative result to avoid repeated failed lookups
        return new PropertyResolution { Type = ResolutionType.NotFound };
    }

    // Ordinary reads don't need a descriptor snapshot. Accessors take precedence
    // over raw storage and can be invoked through a different receiver.
    internal bool TryReadOwnProperty(Interpreter interpreter, string name, object? receiver, out object? value)
    {
        if (!TryGetOwnProperty(name, out var property))
        {
            value = null;
            return false;
        }
        value = !property.IsAccessor ? property.Value
            : property.Getter is null ? SharpTSUndefined.Instance
            : BuiltIns.FunctionBuiltIns.CallWithThis(interpreter, property.Getter, receiver, []);
        return true;
    }

    public object? Get(Token name)
    {
        string propName = name.Lexeme;
        if (_interpreter is not null)
        {
            if (TryReadOwnProperty(_interpreter, propName, this, out var own)) return own;
            return _interpreter.GetInstancePrototypeProperty(this, propName);
        }
        if (TryGetOwnProperty(propName, out var property))
            return property.IsAccessor ? InvokeOwnAccessor(property.Getter, []) : property.Value;
        if (propName == "constructor")
        {
            // Constructor is an ordinary live prototype property. Its default
            // back-reference must not hide own data/accessors or be cached over
            // a computed method, replacement, deletion, or changed prototype.
            // Native errors can expose their canonical constructor before an
            // interpreter is attached. Preserve that default without a null call.
            return Prototype is SharpTSClassPrototype prototype
                ? prototype.GetMember(propName) ?? SharpTSUndefined.Instance : SharpTSUndefined.Instance;
        }
        if (UsesDynamicPrototypeChain)
        {
            return TryGetUnattachedPrototypeProperty(propName, out var inherited)
                ? inherited : SharpTSUndefined.Instance;
        }
        if (_klass.HasInstanceAccessorDeclaration(propName))
        {
            var descriptor = _klass.FindInstanceAccessorDescriptor(propName);
            if (descriptor is { HasGet: true } or { HasSet: true })
                return descriptor.Get is { } getter
                    ? BuiltIns.FunctionBuiltIns.CallWithThis(_interpreter!, getter, this, [])
                    : SharpTSUndefined.Instance;
            return descriptor == null ? SharpTSUndefined.Instance : descriptor.Value;
        }

        // Check cache first
        _lookupCache ??= [];
        if (!_lookupCache.TryGetValue(propName, out PropertyResolution? resolution))
        {
            // Cache miss - perform full lookup and cache the resolution
            resolution = ResolveProperty(propName);
            _lookupCache[propName] = resolution;
        }

        // Use cached resolution
        return resolution.Type switch
        {
            ResolutionType.AutoAccessor => _klass.GetAutoAccessorValue(this, propName),
            ResolutionType.Getter => ((SharpTSFunction)resolution.Function!).Bind(this).Call(_interpreter!, []),
            ResolutionType.Method => resolution.Function,
            ResolutionType.NotFound => SharpTSUndefined.Instance, // JavaScript semantics: missing properties return undefined
            _ => throw new InvalidOperationException("Unknown resolution type")
        };
    }

    public RuntimeValue GetRV(Token name) => RuntimeValue.FromBoxed(Get(name));

    private object? InvokeOwnAccessor(ISharpTSCallable? callable, List<object?> args)
        => callable switch
        {
            null => SharpTSUndefined.Instance,
            SharpTSFunction function => function.Bind(this).Call(_interpreter!, args),
            SharpTSArrowFunction function => function.Bind(this).Call(_interpreter!, args),
            _ => callable.Call(_interpreter!, args),
        };

    public void Set(Token name, object? value) => SetStrict(name, value, strictMode: false);

    /// <summary>
    /// Sets a property with strict mode behavior.
    /// In strict mode, throws TypeError for modifications to frozen objects or new properties on sealed objects.
    /// </summary>
    public void SetStrict(Token name, object? value, bool strictMode)
    {
        string propName = name.Lexeme;
        if (UsesDynamicPrototypeChain && _interpreter is not null)
        {
            _interpreter.SetInstancePropertyWithExplicitPrototype(this, propName, value, strictMode);
            return;
        }
        // An own data property shadows even a declared setter. Check the live
        // descriptor before consulting the class's nominal setter cache.
        if (TryGetOwnProperty(propName, out var property))
        {
            if (!property.IsAccessor)
                UpdateDataField(propName, property, value, strictMode);
            else if (property.Setter is not null)
                InvokeOwnAccessor(property.Setter, [value]);
            else if (strictMode)
                throw StrictModeErrors.TypeError($"Cannot set property '{propName}' which has only a getter");
            return;
        }

        if (TrySetClassAccessor(propName, value, strictMode)) return;
        if (!IsExtensible)
        {
            if (strictMode)
                throw StrictModeErrors.TypeError($"Cannot add property '{propName}' to a non-extensible object");
            return;
        }

        // Check for auto-accessor first (TypeScript 4.9+)
        if (_klass.HasInstanceAutoAccessor(propName))
        {
            // Check if readonly - readonly auto-accessors have no setter
            var accessor = _klass.GetAutoAccessorDeclaration(propName);
            if (accessor != null && accessor.IsReadonly)
            {
                throw new Exception($"Cannot assign to '{propName}' because it is a readonly auto-accessor.");
            }
            _klass.SetAutoAccessorValue(this, propName, value);
            return;
        }

        // The class already caches declared setter lookups, including misses.
        if (_klass.FindSetter(propName) is { } setter && _interpreter != null)
        {
            setter.Bind(this).Call(_interpreter, [value]);
            return;
        }

        StoreProperty(propName, new(value, PropertyDescriptorFlags.Default));
    }

    private bool TrySetClassAccessor(string name, object? value, bool strictMode)
    {
        if (!_klass.HasInstanceAccessorDeclaration(name)) return false;
        var descriptor = _klass.FindInstanceAccessorDescriptor(name);
        if (descriptor is not ({ HasGet: true } or { HasSet: true }))
        {
            if (descriptor is { HasWritable: true, Writable: false })
            {
                if (strictMode) throw StrictModeErrors.TypeError($"Cannot assign to read only property '{name}'");
                return true;
            }
            SetRawFieldStrict(name, value, strictMode);
            return true;
        }
        if (descriptor.Set is { } setter)
            BuiltIns.FunctionBuiltIns.CallWithThis(_interpreter!, setter, this, [value]);
        else if (strictMode)
            throw StrictModeErrors.TypeError($"Cannot set property '{name}' which has only a getter");
        return true;
    }

    public bool HasProperty(string name)
    {
        if (TryGetOwnProperty(name, out _)) return true;
        if (_interpreter is not null) return _interpreter.HasProperty(Prototype, name);
        if (name == "constructor")
            return Prototype is SharpTSClassPrototype prototype && prototype.HasOwnProperty(name);
        if (UsesDynamicPrototypeChain)
            return TryGetUnattachedPrototypeProperty(name, out _);
        // Get resolves live inherited accessor descriptors before its nominal
        // cache. Presence must agree so callers retain that getter's result.
        if (_klass.HasInstanceAccessorDeclaration(name)) return true;
        _lookupCache ??= [];
        if (!_lookupCache.TryGetValue(name, out PropertyResolution? resolution))
        {
            resolution = ResolveProperty(name);
            _lookupCache[name] = resolution;
        }
        return resolution.Type != ResolutionType.NotFound;
    }

    private bool TryGetUnattachedPrototypeProperty(string name, out object? value)
    {
        // Hosts can allocate native Error instances before attaching their interpreter.
        // Their canonical class prototypes already expose the data and method defaults.
        object? current = Prototype;
        var visited = new HashSet<SharpTSClassPrototype>(ReferenceEqualityComparer.Instance);
        while (current is SharpTSClassPrototype prototype && visited.Add(prototype))
        {
            if (prototype.TryGetOwnMember(name, out value)) return true;
            current = prototype.HasExplicitPrototype
                ? prototype.ExplicitPrototype : prototype.Class.Superclass?.Prototype;
        }
        value = null;
        return false;
    }

    public SharpTSClass GetClass() => _klass;

    /// <summary>
    /// Check whether an own data field exists by name.
    /// </summary>
    public bool HasField(string name) => TryGetOwnProperty(name, out var property) && !property.IsAccessor;

    /// <summary>
    /// Gets own string keys with array indices first in ascending order.
    /// </summary>
    public IEnumerable<string> GetFieldNames()
    {
        if (_properties is null)
        {
            if (_inlineName is not null) yield return _inlineName;
            yield break;
        }
        foreach (var name in _properties.Keys.OrderBy(
                     static name => PropertySemantics.TryGetArrayIndex(name, out uint index) ? index : uint.MaxValue))
            yield return name;
    }

    /// <summary>
    /// Enumerates own string keys whose descriptors are enumerable.
    /// Built-in instances can carry non-enumerable internal fields alongside
    /// ordinary user-assigned properties, so spec algorithms must not treat
    /// every backing field as enumerable.
    /// </summary>
    internal IEnumerable<string> OwnEnumerableKeys()
    {
        foreach (var key in GetFieldNames())
            if (TryGetOwnProperty(key, out var property) && property.Flags.Enumerable)
                yield return key;
    }

    internal void MarkNonEnumerable(string name)
    {
        if (!TryGetOwnProperty(name, out var property) || property.IsAccessor) return;
        StoreProperty(name, property with { Flags = PropertyDescriptorFlags.ForDefineProperty(
            property.Flags.Writable, enumerable: false, property.Flags.Configurable) });
    }

    /// <inheritdoc />
    public IEnumerable<string> PropertyNames => GetFieldNames();

    /// <summary>
    /// Gets a field value directly without invoking getters or binding methods.
    /// Used for Object.keys(), JSON serialization, and object rest patterns.
    /// </summary>
    public object? GetRawField(string name) => TryGetOwnProperty(name, out var property) ? property.Value : null;

    /// <inheritdoc />
    public object? GetProperty(string name) => GetRawField(name);

    /// <summary>
    /// Sets a field value directly without invoking setters.
    /// Used for bracket notation assignment and constructor initialization.
    /// Respects frozen/extensible state and writable flags.
    /// </summary>
    public void SetRawField(string name, object? value) => SetRawFieldStrict(name, value, strictMode: false);

    public void SetRawFieldStrict(string name, object? value, bool strictMode)
    {
        if (TryGetOwnProperty(name, out var property))
        {
            UpdateDataField(name, property, value, strictMode);
            return;
        }
        if (!IsExtensible)
        {
            if (strictMode)
                throw StrictModeErrors.TypeError($"Cannot add property '{name}' to a non-extensible object");
            return;
        }
        StoreProperty(name, new(value, PropertyDescriptorFlags.Default));
    }

    private void UpdateDataField(string name, StringProperty property, object? value, bool strictMode)
    {
        if (!property.Flags.Writable)
        {
            if (strictMode)
                throw StrictModeErrors.TypeError($"Cannot assign to read only property '{name}' of object");
            return;
        }
        StoreProperty(name, property with { Value = value });
    }

    private bool TryGetOwnProperty(string name, out StringProperty property)
    {
        if (_properties is not null) return _properties.TryGetValue(name, out property);
        ArgumentNullException.ThrowIfNull(name);
        if (_inlineName == name)
        {
            property = _inlineProperty;
            return true;
        }
        property = default;
        return false;
    }

    private void StoreProperty(string name, StringProperty property)
    {
        if (_properties is not null)
        {
            _properties[name] = property;
        }
        else if (_inlineName is null || _inlineName == name)
        {
            _inlineName = name;
            _inlineProperty = property;
        }
        else
        {
            _properties = new() { [_inlineName] = _inlineProperty, [name] = property };
            _inlineName = null;
            _inlineProperty = default;
        }
        _lookupCache?.Remove(name);
    }

    /// <summary>
    /// Removes a field by name. Respects frozen/sealed state.
    /// </summary>
    public bool DeleteField(string name)
    {
        if (IsFrozen || IsSealed || !IsConfigurableField(name))
        {
            return false;
        }
        return RemoveField(name);
    }

    /// <summary>
    /// False when <paramref name="name"/> carries an explicit
    /// <c>configurable: false</c> descriptor from <c>Object.defineProperty</c>. ECMA-262
    /// §10.1.10 makes such a property undeletable; without this check
    /// <c>delete</c> removed it and the property silently reappeared as configurable to
    /// <c>propertyHelper.js</c>'s delete-based probe.
    /// </summary>
    private bool IsConfigurableField(string name)
        => !TryGetOwnProperty(name, out var property) || property.Flags.Configurable;

    private bool RemoveField(string name)
    {
        _lookupCache?.Remove(name);
        if (_properties is not null) return _properties.Remove(name);
        if (_inlineName != name) return false;
        _inlineName = null;
        _inlineProperty = default;
        return true;
    }

    /// <summary>
    /// Removes a field by name with strict mode behavior.
    /// In strict mode, throws TypeError when an existing own property cannot be deleted.
    /// </summary>
    public bool DeleteFieldStrict(string name, bool strictMode)
    {
        if (!TryGetOwnProperty(name, out var property))
        {
            return true;
        }
        if (IsFrozen || IsSealed)
        {
            if (strictMode)
            {
                throw new Exception($"TypeError: Cannot delete property '{name}' of a frozen or sealed object");
            }
            return false;
        }
        if (!property.Flags.Configurable)
        {
            if (strictMode)
            {
                throw new Exception($"TypeError: Cannot delete property '{name}'");
            }
            return false;
        }
        return RemoveField(name);
    }

    /// <inheritdoc />
    public void SetProperty(string name, object? value) => SetRawField(name, value);

    /// <summary>
    /// Gets a value by symbol key.
    /// </summary>
    public object? GetBySymbol(SharpTSSymbol symbol)
    {
        return _symbolProperties?.GetBySymbol(symbol);
    }

    private SharpTSObject SymbolProperties
    {
        get
        {
            if (_symbolProperties is not null) return _symbolProperties;
            var properties = _symbolProperties = new SharpTSObject([]);
            if (IsFrozen) properties.Freeze();
            else if (IsSealed) properties.Seal();
            else if (!IsExtensible) properties.PreventExtensions();
            return properties;
        }
    }

    internal bool DefineProperty(SharpTSSymbol symbol, SharpTSPropertyDescriptor descriptor)
        => SymbolProperties.DefineProperty(symbol, descriptor);

    internal SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(SharpTSSymbol symbol)
        => _symbolProperties?.GetOwnPropertyDescriptor(symbol);

    /// <summary>
    /// Sets a value by symbol key. Respects frozen/extensible state.
    /// </summary>
    public void SetBySymbol(SharpTSSymbol symbol, object? value)
        => SymbolProperties.SetBySymbol(symbol, value);

    internal bool DefineDataField(SharpTSSymbol symbol, object? value)
        => DefineProperty(symbol, new SharpTSPropertyDescriptor(value,
            writable: true, enumerable: true, configurable: true) { HasValue = true });

    /// <summary>
    /// Sets a value by symbol key with strict mode behavior.
    /// </summary>
    public void SetBySymbolStrict(SharpTSSymbol symbol, object? value, bool strictMode)
        => SymbolProperties.SetBySymbolStrict(symbol, value, strictMode);

    /// <summary>
    /// Removes a property by symbol key. Respects frozen/sealed state.
    /// </summary>
    public bool DeleteBySymbol(SharpTSSymbol symbol)
        => DeleteBySymbolStrict(symbol, strictMode: false);

    /// <summary>
    /// Removes a property by symbol key with strict mode behavior.
    /// </summary>
    public bool DeleteBySymbolStrict(SharpTSSymbol symbol, bool strictMode)
        => _symbolProperties?.DeleteBySymbolStrict(symbol, strictMode) ?? true;

    /// <summary>
    /// Checks if the instance has a property with the given symbol key.
    /// </summary>
    public bool HasSymbolProperty(SharpTSSymbol symbol)
    {
        return _symbolProperties?.HasSymbolProperty(symbol) == true;
    }

    /// <summary>
    /// Defines or modifies a property with the given descriptor.
    /// Returns true on success, false if the operation is not allowed.
    /// Note: For class instances, this only affects instance fields, not class methods/getters/setters.
    /// </summary>
    public bool DefineProperty(string name, SharpTSPropertyDescriptor descriptor)
    {
        bool hasExisting = TryGetOwnProperty(name, out var existing);
        bool existingIsAccessor = hasExisting && existing.IsAccessor;
        bool descriptorIsAccessor = descriptor.HasGet || descriptor.HasSet;
        bool descriptorIsData = descriptor.HasValue || descriptor.HasWritable;
        bool isAccessor = descriptorIsAccessor || (existingIsAccessor && !descriptorIsData);
        var existingFlags = existing.Flags;

        // Check if we can modify the property
        if (hasExisting && existingFlags.HasExplicitDescriptor && !existingFlags.Configurable)
        {
            if ((descriptor.HasConfigurable && descriptor.Configurable) ||
                (descriptor.HasEnumerable && descriptor.Enumerable != existingFlags.Enumerable))
            {
                return false;
            }
            if (existingIsAccessor)
            {
                if (descriptorIsData
                    || descriptor.HasGet && !PropertySemantics.SameValue(descriptor.Get, existing.Getter)
                    || descriptor.HasSet && !PropertySemantics.SameValue(descriptor.Set, existing.Setter))
                    return false;
            }
            else
            {
                if (descriptorIsAccessor) return false;
                if (!existingFlags.Writable
                    && (descriptor.HasWritable && descriptor.Writable
                        || descriptor.HasValue && !PropertySemantics.SameValue(descriptor.Value, existing.Value)))
                    return false;
            }
        }

        // Freezing restricts every own descriptor. A compatible redefinition
        // of an existing frozen property has already passed the checks above.
        if (!IsExtensible && !hasExisting)
        {
            return false;
        }

        var flags = PropertyDescriptorFlags.ForDefineProperty(
            !isAccessor && (descriptor.HasWritable ? descriptor.Writable
                : hasExisting && !existingIsAccessor && existingFlags.Writable),
            descriptor.HasEnumerable ? descriptor.Enumerable : hasExisting && existingFlags.Enumerable,
            descriptor.HasConfigurable ? descriptor.Configurable : hasExisting && existingFlags.Configurable
        );

        if (isAccessor)
        {
            StoreProperty(name, new(null, flags, IsAccessor: true,
                Getter: descriptor.HasGet ? descriptor.Get : existing.Getter,
                Setter: descriptor.HasSet ? descriptor.Set : existing.Setter));
        }
        else
        {
            var value = descriptor.HasValue ? descriptor.Value
                : hasExisting && !existingIsAccessor ? existing.Value : SharpTSUndefined.Instance;
            StoreProperty(name, new(value, flags));
        }
        return true;
    }

    /// <summary>
    /// Gets the property descriptor for the given property name.
    /// Returns null if the property doesn't exist as an own property.
    /// Note: Only returns descriptors for instance fields, not class methods/getters/setters.
    /// </summary>
    public SharpTSPropertyDescriptor? GetOwnPropertyDescriptor(string name)
    {
        if (!TryGetOwnProperty(name, out var property)) return null;
        var flags = property.Flags;
        if (property.IsAccessor)
        {
            return new SharpTSPropertyDescriptor
            {
                Get = property.Getter,
                Set = property.Setter,
                RawGet = property.Getter,
                RawSet = property.Setter,
                HasGet = true,
                HasSet = true,
                Enumerable = flags.Enumerable,
                HasEnumerable = true,
                Configurable = flags.Configurable,
                HasConfigurable = true,
            };
        }

        return new SharpTSPropertyDescriptor
        {
            Value = property.Value,
            HasValue = true,
            Writable = flags.Writable,
            HasWritable = true,
            Enumerable = flags.Enumerable,
            HasEnumerable = true,
            Configurable = flags.Configurable,
            HasConfigurable = true,
        };
    }

    /// <summary>
    /// Gets the descriptor flags for a property, or default flags if not explicitly set.
    /// </summary>
    public PropertyDescriptorFlags GetPropertyFlags(string name)
        => TryGetOwnProperty(name, out var property) ? property.Flags : PropertyDescriptorFlags.Default;

    public override string ToString() => _klass.Name + " instance";
}
