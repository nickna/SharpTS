using SharpTS.Compilation;
using SharpTS.Execution;
using SharpTS.Runtime;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Runtime.BuiltIns;

public static partial class ObjectBuiltIns
{
    private static readonly BuiltInStaticMemberLookup _staticLookup =
        BuiltInStaticBuilder.Create()
            .MethodV2("keys", 0, int.MaxValue, specLength: 1, KeysV2)
            .MethodV2("values", 0, int.MaxValue, specLength: 1, ValuesV2)
            .MethodV2("entries", 0, int.MaxValue, specLength: 1, EntriesV2)
            .MethodV2("fromEntries", 0, 1, 1, FromEntriesV2)
            .MethodV2("hasOwn", 2, HasOwnV2)
            .MethodV2("is", 0, 2, 2, IsV2)
            .MethodV2("assign", 1, int.MaxValue, 2, AssignV2)
            .MethodV2("freeze", 1, FreezeV2)
            .MethodV2("seal", 1, SealV2)
            .MethodV2("isFrozen", 1, IsFrozenV2)
            .MethodV2("isSealed", 1, IsSealedV2)
            .MethodV2("defineProperty", 0, int.MaxValue, specLength: 3, DefinePropertyV2)
            .MethodV2("getOwnPropertyDescriptor", 0, 2, specLength: 2, GetOwnPropertyDescriptorV2)
            .MethodV2("getOwnPropertyNames", 1, GetOwnPropertyNamesV2)
            .MethodV2("create", 1, 2, 2, CreateV2)
            .MethodV2("preventExtensions", 1, PreventExtensionsV2)
            .MethodV2("isExtensible", 1, IsExtensibleMethodV2)
            .MethodV2("getOwnPropertySymbols", 1, GetOwnPropertySymbolsV2)
            .MethodV2("getPrototypeOf", 0, 1, 1, GetPrototypeOfV2)
            .MethodV2("setPrototypeOf", 0, 2, 2, SetPrototypeOfV2)
            .MethodV2("groupBy", 2, GroupByV2)
            .MethodV2("defineProperties", 2, DefinePropertiesV2)
            .MethodV2("getOwnPropertyDescriptors", 1, GetOwnPropertyDescriptorsV2)
            .Build();

    /// <summary>
    /// Get static methods on the Object namespace (e.g., Object.keys())
    /// </summary>
    public static object? GetStaticMethod(string name)
        => _staticLookup.GetMember(name);

    /// <summary>Static member names for REPL autocomplete.</summary>
    public static IEnumerable<string> StaticMemberNames => _staticLookup.MemberNames;

    /// <summary>
    /// Enumerates the own enumerable (key, value) pairs of a receiver, encoding the
    /// Object.keys/values/entries receiver-type ladder once. Branch order and per-branch
    /// semantics are load-bearing:
    /// - SharpTSObject: own enumerable fields.
    /// - SharpTSArray: ECMA-262 — only present (non-hole) indices are own enumerable
    ///   properties, so holes are skipped; keys are the stringified indices.
    /// - SharpTSInstance: declared fields.
    /// - IDictionary&lt;string, object?&gt;: runtime helpers (e.g. Web Streams iterator results)
    ///   produce JS-object-shaped data without going through SharpTSObject; compiled mode has
    ///   the matching dict branch in $Runtime.GetKeys, this keeps the interpreter at parity.
    /// - SharpTSMath: built-in members are non-enumerable, so the own enumerable keys are
    ///   exactly the user-assigned extras. Matches compiled mode (#288).
    /// - Function/arrow function: functions are objects (ToObject is the identity), and their
    ///   own enumerable keys are the user-assigned expando properties — lodash mixes its
    ///   utility map onto the `lodash` function and enumerates it via keys() (#314); other
    ///   callables have none.
    /// Throws for non-object receivers; <paramref name="apiName"/> qualifies the message.
    /// </summary>
    private static IEnumerable<KeyValuePair<string, object?>> EnumerateOwnEnumerable(
        Interpreter interpreter, object? arg, string apiName, bool includeValues = true)
    {
        switch (arg)
        {
            case null:
            case SharpTSUndefined:
                throw new ThrowException(new SharpTSTypeError(
                    $"{apiName} called on null or undefined"));
            case string text:
                for (int i = 0; i < text.Length; i++)
                    yield return new(i.ToString(), text[i].ToString());
                yield break;
            case bool:
            case double:
            case int:
            case long:
            case System.Numerics.BigInteger:
            case SharpTSBigInt:
            case SharpTSSymbol:
                yield break;
            case SharpTSProxy proxy:
                foreach (var key in proxy.TrapOwnEnumerableKeys(interpreter))
                {
                    yield return new(key,
                        includeValues ? proxy.TrapGet(key, interpreter) : null);
                }
                yield break;
            case ISharpTSOwnPropertyObject carrier:
                foreach (var key in carrier.OwnProperties.OwnVisibleStringKeys().ToList())
                {
                    if (carrier.OwnProperties.GetOwnPropertyDescriptor(key)?.Enumerable != true) continue;
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(carrier, key) : null);
                }
                yield break;
            case SharpTSObjectNamespace objectNamespace:
                foreach (var key in objectNamespace.OwnStringKeys().ToList())
                {
                    if (OwnPropertyDescriptorOf(interpreter, objectNamespace, key)?.Enumerable != true) continue;
                    yield return new(key, includeValues ? interpreter.GetPropertyValue(objectNamespace, key) : null);
                }
                yield break;
            case SharpTSClassPrototype prototype:
                foreach (var key in prototype.OwnStringKeys().ToList())
                {
                    if (GetClassPrototypeOwnPropertyDescriptor(prototype, key)?.Enumerable != true) continue;
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(prototype, key) : null);
                }
                yield break;
            case SharpTSGlobalThis globalObject:
                foreach (var key in globalObject.OwnStringKeys().ToList())
                {
                    if (globalObject.GetOwnPropertyDescriptor(key)?.Enumerable != true) continue;
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(globalObject, key) : null);
                }
                yield break;
            case SharpTSObject obj:
                // EnumerableOwnProperties snapshots [[OwnPropertyKeys]] before
                // reading values. A getter may add or delete siblings without
                // changing the key list being traversed by entries()/values().
                foreach (var k in obj.OwnVisibleStringKeys().ToList())
                {
                    if (obj.GetOwnPropertyDescriptor(k)?.Enumerable != true) continue;
                    yield return new(k,
                        includeValues ? interpreter.GetProperty(obj, k) : null);
                }
                yield break;
            case SharpTSArray arr:
                foreach (var key in arr.OwnEnumerableKeys())
                    yield return new(key,
                        includeValues ? interpreter.GetProperty(arr, key) : null);
                yield break;
            case SharpTSInstance inst:
                foreach (var n in inst.OwnEnumerableKeys())
                    yield return new(n, includeValues ? interpreter.GetPropertyValue(inst, n) : null);
                yield break;
            case IDictionary<string, object?> dict:
                foreach (var kv in dict)
                    yield return includeValues ? kv : new(kv.Key, null);
                yield break;
            case SharpTSMath math:
                foreach (var kv in math.OwnEnumerableProperties)
                    yield return new(kv.Key, includeValues ? kv.Value : null);
                yield break;
            case SharpTSJSON json:
                foreach (var key in json.OwnEnumerableKeys())
                    yield return new(key, includeValues ? json.TryGetExtra(key) : null);
                yield break;
            case SharpTSDate date:
                foreach (var key in date.OwnEnumerableKeys())
                    yield return new(key, includeValues ? date.TryGetExtra(key) : null);
                yield break;
            case SharpTSTypedArray typedArray:
                foreach (var key in typedArray.OwnEnumerableKeys().ToList())
                {
                    if (PropertySemantics.TryGetArrayIndex(key, out uint index) && index < typedArray.Length)
                        yield return new(key, includeValues ? typedArray[(int)index] : null);
                    else if (typedArray.GetNamedOwnPropertyDescriptor(key)?.Enumerable == true)
                        yield return new(key, includeValues ? interpreter.GetPropertyValue(typedArray, key) : null);
                }
                yield break;
            case SharpTSRegExp regex:
                foreach (var key in regex.OwnEnumerableKeys())
                    yield return new(key,
                        includeValues && regex.TryGetProperty(key, out var value) ? value : null);
                yield break;
            case SharpTSError error:
                foreach (var key in error.OwnEnumerableKeys())
                    yield return new(key,
                        includeValues ? interpreter.GetProperty(error, key) : null);
                yield break;
            case SharpTSFunction fn:
                foreach (var k in fn.PropertyKeys.ToList())
                {
                    if (fn.GetOwnPropertyDescriptor(k)?.Enumerable != true) continue;
                    yield return new(k, includeValues ? interpreter.GetPropertyValue(fn, k) : null);
                }
                yield break;
            case SharpTSArrowFunction arrowFn:
                foreach (var k in arrowFn.PropertyKeys.ToList())
                {
                    if (arrowFn.GetOwnPropertyDescriptor(k)?.Enumerable != true) continue;
                    yield return new(k, includeValues ? interpreter.GetPropertyValue(arrowFn, k) : null);
                }
                yield break;
            case ISharpTSPrimitiveConstructor primitiveConstructor:
                foreach (var key in primitiveConstructor.OwnEnumerableKeys().ToList())
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(primitiveConstructor, key) : null);
                yield break;
            case SharpTSStringPrototype stringPrototype:
                foreach (var key in stringPrototype.OwnEnumerableKeys().ToList())
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(stringPrototype, key) : null);
                yield break;
            case SharpTSNumberPrototype numberPrototype:
                foreach (var key in numberPrototype.OwnEnumerableKeys().ToList())
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(numberPrototype, key) : null);
                yield break;
            case SharpTSBooleanPrototype booleanPrototype:
                foreach (var key in booleanPrototype.OwnEnumerableKeys().ToList())
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(booleanPrototype, key) : null);
                yield break;
            case SharpTSArrayPrototype arrayPrototype:
                foreach (var key in arrayPrototype.OwnEnumerableKeys().ToList())
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(arrayPrototype, key) : null);
                yield break;
            case SharpTSObjectPrototype objectPrototype:
                foreach (var key in objectPrototype.OwnEnumerableKeys().ToList())
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(objectPrototype, key) : null);
                yield break;
            case SharpTSPromisePrototype promisePrototype:
                foreach (var key in promisePrototype.OwnEnumerableKeys().ToList())
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(promisePrototype, key) : null);
                yield break;
            case SharpTSBigIntPrototype bigIntPrototype:
                foreach (var key in bigIntPrototype.OwnEnumerableKeys().ToList())
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(bigIntPrototype, key) : null);
                yield break;
            case SharpTSSymbolPrototype symbolPrototype:
                foreach (var key in symbolPrototype.OwnEnumerableKeys().ToList())
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(symbolPrototype, key) : null);
                yield break;
            case SharpTSFunctionPrototype functionPrototype:
                foreach (var key in functionPrototype.OwnEnumerableKeys().ToList())
                    yield return new(key,
                        includeValues ? interpreter.GetPropertyValue(functionPrototype, key) : null);
                yield break;
            case ISharpTSFunctionObject function:
                foreach (var key in FunctionObjectProperties.GetProperties(function, interpreter).OwnEnumerableKeys().ToList())
                    yield return new(key, includeValues ? interpreter.GetPropertyValue(function, key) : null);
                yield break;
            case SharpTSClass klass:
                foreach (var key in klass.OwnStaticStringKeys())
                {
                    if (OwnPropertyDescriptorOf(interpreter, klass, key)?.Enumerable != true) continue;
                    yield return new(key, includeValues ? interpreter.GetPropertyValue(klass, key) : null);
                }
                yield break;
            case SharpTSBuiltInConstructor constructor:
                foreach (var key in interpreter.GetBuiltInConstructorEnumerableKeys(constructor))
                    yield return new(key, includeValues ? interpreter.GetPropertyValue(constructor, key) : null);
                yield break;
            case ISharpTSCallable:
                yield break;
            default:
                throw new Exception($"{apiName} requires an object argument");
        }
    }

    private static RuntimeValue KeysV2(Interpreter interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        // Object.keys performs key/descriptor discovery only; unlike values/entries, it must never
        // perform [[Get]] or invoke accessors/proxy get traps.
        var target = args.IsEmpty ? SharpTSUndefined.Instance : args[0].ToObject();
        if (target is SharpTSObject { NamespaceDataReader: null } record
            && record.GetType() == typeof(SharpTSObject))
        {
            // An ordinary object's own-key order and enumerability are available
            // without constructing a descriptor. Namespace descriptors can read
            // a live binding (and throw in its TDZ), so they take the path below.
            return RuntimeValue.FromObject(record.CreateEnumerableKeyArray());
        }
        var result = new SharpTSArray();
        foreach (var pair in EnumerateOwnEnumerable(interpreter, target, "Object.keys()", includeValues: false))
            result.Add(pair.Key);
        return RuntimeValue.FromObject(result);
    }

    private static RuntimeValue ValuesV2(Interpreter interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        var target = args.IsEmpty ? SharpTSUndefined.Instance : args[0].ToObject();
        var values = EnumerateOwnEnumerable(interpreter, target, "Object.values()")
            .Select(kv => kv.Value).ToList();
        return RuntimeValue.FromObject(new SharpTSArray(values));
    }

    private static RuntimeValue EntriesV2(Interpreter interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        var target = args.IsEmpty ? SharpTSUndefined.Instance : args[0].ToObject();
        var entries = EnumerateOwnEnumerable(interpreter, target, "Object.entries()")
            .Select(kv => (object?)new SharpTSArray([(object?)kv.Key, kv.Value])).ToList();
        return RuntimeValue.FromObject(new SharpTSArray(entries));
    }

    private static object? FromEntries(Interpreter interpreter, List<object?> args)
    {
        if (args.Count == 0 || args[0] is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                "Object.fromEntries requires an iterable argument"));

        var result = new SharpTSObject([]);
        ForEachEntry(interpreter, args[0]!, "Object.fromEntries()", (key, value) =>
        {
            var propertyKey = interpreter.ToPropertyKey(key);
            if (propertyKey is SharpTSSymbol symbol) result.SetBySymbol(symbol, value);
            else result.SetProperty((string)propertyKey, value);
        });
        return result;
    }

    internal static void ForEachEntry(Interpreter interpreter, object entries, string operation,
        Action<object?, object?> consume)
    {
        var iterator = interpreter.GetIterableElements(entries).GetEnumerator();
        bool preserveThrow = false;
        try
        {
            while (iterator.MoveNext())
            {
                var element = iterator.Current;
                if (!RuntimeValue.FromBoxed(element).IsObject)
                    throw new ThrowException(new SharpTSTypeError(
                        $"{operation} requires entry objects"));

                object? key;
                object? value;
                if (element is List<object?> listPair)
                {
                    key = listPair.Count > 0 ? listPair[0] : SharpTSUndefined.Instance;
                    value = listPair.Count > 1 ? listPair[1] : SharpTSUndefined.Instance;
                }
                else
                {
                    // Entry slots are ordinary properties, independent of array length.
                    // Both Gets precede key coercion, and getters retain their receiver.
                    key = interpreter.GetPropertyValue(element, "0");
                    value = interpreter.GetPropertyValue(element, "1");
                }
                consume(key, value);
            }
        }
        catch
        {
            preserveThrow = true;
            throw;
        }
        finally
        {
            try { iterator.Dispose(); }
            catch when (preserveThrow)
            {
                // IteratorClose cannot replace the entry-processing throw.
            }
        }
    }

    private static RuntimeValue HasOwnV2(
        Interpreter interp, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        var obj = args[0].ToObject();
        // Object.hasOwn performs ToObject before ToPropertyKey. In particular,
        // nullish targets throw without observing a coercible property key.
        if (obj is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                "Object.hasOwn called on null or undefined"));
        // A Symbol key stays a Symbol (ToPropertyKey); anything else stringifies.
        var key = args[1].ToObject() is SharpTSSymbol sym
            ? (object)sym
            : interp.ToPropertyKeyString(args[1].ToObject());
        return RuntimeValue.FromBoolean(SharpTSObjectUnboundMethod.HasOwn(interp, obj, key));
    }

    private static RuntimeValue IsV2(Interpreter _, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        var value1 = args.Length > 0 ? args[0] : RuntimeValue.Undefined;
        var value2 = args.Length > 1 ? args[1] : RuntimeValue.Undefined;

        // Handle null/undefined cases
        if (value1.Kind is ValueKind.Null or ValueKind.Undefined
            && value2.Kind is ValueKind.Null or ValueKind.Undefined)
        {
            return RuntimeValue.FromBoolean(value1.Kind == value2.Kind);
        }
        if (value1.Kind is ValueKind.Null or ValueKind.Undefined
            || value2.Kind is ValueKind.Null or ValueKind.Undefined)
        {
            return RuntimeValue.False;
        }

        // Handle number cases (NaN and -0/+0)
        if (value1.Kind == ValueKind.Number && value2.Kind == ValueKind.Number)
        {
            var d1 = Interpreter.ToNumber(value1);
            var d2 = Interpreter.ToNumber(value2);
            if (double.IsNaN(d1) && double.IsNaN(d2))
                return RuntimeValue.True;
            if (d1 == 0.0 && d2 == 0.0)
                return RuntimeValue.FromBoolean(1.0 / d1 == 1.0 / d2);
            return RuntimeValue.FromBoolean(d1 == d2);
        }

        // Handle boolean cases
        if (value1.Kind == ValueKind.Boolean && value2.Kind == ValueKind.Boolean)
            return RuntimeValue.FromBoolean(value1.AsBoolean() == value2.AsBoolean());

        // Handle string cases
        if (value1.Kind == ValueKind.String && value2.Kind == ValueKind.String)
            return RuntimeValue.FromBoolean(value1.AsString() == value2.AsString());

        if (value1.Kind == ValueKind.BigInt && value2.Kind == ValueKind.BigInt)
            return RuntimeValue.FromBoolean(value1.AsBigInt().Value == value2.AsBigInt().Value);

        // Fall back to boxed comparison for objects and symbols.
        var obj1 = value1.ToObject();
        var obj2 = value2.ToObject();

        if (obj1 is System.Numerics.BigInteger bi1 && obj2 is System.Numerics.BigInteger bi2)
            return RuntimeValue.FromBoolean(bi1 == bi2);

        return RuntimeValue.FromBoolean(ReferenceEquals(obj1, obj2));
    }

    private static object? Assign(Interpreter interpreter, List<object?> args)
    {
        // Object.assign(target, ...sources)
        if (args.Count == 0 || args[0] is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                "Object.assign called on null or undefined"));

        args[0] = interpreter.GetObjectNamespace().Call(interpreter, [args[0]]);
        var target = args[0]!;
        for (int i = 1; i < args.Count; i++)
        {
            if (args[i] is null or SharpTSUndefined) continue;

            if (args[i] is SharpTSProxy proxySource)
            {
                foreach (object? key in proxySource.TrapOwnPropertyKeys(interpreter))
                {
                    if (key is null) continue;
                    object? descriptor = key is SharpTSSymbol symbolKey
                        ? proxySource.TrapGetOwnPropertyDescriptor(symbolKey, interpreter)
                        : proxySource.TrapGetOwnPropertyDescriptor(key.ToString()!, interpreter);
                    if (descriptor is null or SharpTSUndefined) continue;
                    if (!Compilation.RuntimeTypes.IsTruthy(
                            interpreter.GetProperty(descriptor, "enumerable")))
                    {
                        continue;
                    }

                    if (key is SharpTSSymbol symbol)
                    {
                        SetAssignedSymbol(
                            interpreter, target, symbol,
                            interpreter.GetSymbolPropertyValue(proxySource, symbol));
                    }
                    else
                    {
                        string name = key.ToString()!;
                        SetAssignedProperty(
                            interpreter, target, name,
                            proxySource.TrapGet(name, interpreter));
                    }
                }
                continue;
            }

            if (args[i] is SharpTSObjectNamespace namespaceSource)
            {
                foreach (var entry in EnumerateObjectNamespaceOwnEnumerable(interpreter, namespaceSource))
                    if (entry.Key is SharpTSSymbol symbol)
                        SetAssignedSymbol(interpreter, target, symbol, entry.Value);
                    else
                        SetAssignedProperty(interpreter, target, (string)entry.Key, entry.Value);
                continue;
            }

            if (args[i] is ISharpTSOwnPropertyObject ownSource)
            {
                var keys = ownSource.OwnProperties.OwnVisibleStringKeys().Cast<object>()
                    .Concat(ownSource.OwnProperties.GetSymbolPropertyNames()).ToList();
                foreach (var key in keys)
                {
                    var descriptor = key is SharpTSSymbol symbol
                        ? ownSource.OwnProperties.GetOwnPropertyDescriptor(symbol)
                        : ownSource.OwnProperties.GetOwnPropertyDescriptor((string)key);
                    if (descriptor?.Enumerable != true) continue;
                    if (key is SharpTSSymbol symbolKey)
                        SetAssignedSymbol(interpreter, target, symbolKey,
                            interpreter.GetSymbolPropertyValue(ownSource, symbolKey));
                    else
                        SetAssignedProperty(interpreter, target, (string)key,
                            interpreter.GetPropertyValue(ownSource, (string)key));
                }
                continue;
            }

            if (args[i] is SharpTSClass classSource)
            {
                // Snapshot both categories before any getter can add Symbols.
                var keys = classSource.OwnStaticStringKeys().Cast<object>()
                    .Concat(classSource.OwnStaticSymbolKeys()).ToList();
                foreach (var key in keys)
                {
                    if (key is SharpTSSymbol symbol)
                    {
                        if (classSource.GetOwnStaticSymbolPropertyDescriptor(symbol)?.Enumerable != true) continue;
                        SetAssignedSymbol(interpreter, target, symbol,
                            interpreter.GetSymbolPropertyValue(classSource, symbol));
                    }
                    else
                    {
                        string name = (string)key;
                        if (OwnPropertyDescriptorOf(interpreter, classSource, name)?.Enumerable != true) continue;
                        SetAssignedProperty(interpreter, target, name,
                            interpreter.GetPropertyValue(classSource, name));
                    }
                }
                continue;
            }

            if (args[i] is SharpTSClassPrototype prototypeSource)
            {
                foreach (var key in GetClassPrototypeOwnKeys(prototypeSource))
                {
                    if (GetClassPrototypeOwnDescriptor(prototypeSource, key)?.Enumerable != true) continue;
                    if (key is SharpTSSymbol symbol)
                        SetAssignedSymbol(interpreter, target, symbol,
                            interpreter.GetSymbolPropertyValue(prototypeSource, symbol));
                    else
                        SetAssignedProperty(interpreter, target, (string)key,
                            interpreter.GetPropertyValue(prototypeSource, (string)key));
                }
                continue;
            }

            if (args[i] is SharpTSArrayPrototype arrayPrototype)
            {
                // Snapshot all keys before any getter runs. Earlier reads can
                // still remove a later property or change its enumerability.
                foreach (var key in GetArrayPrototypeOwnKeys(arrayPrototype))
                {
                    if (key is SharpTSSymbol symbol)
                    {
                        if (arrayPrototype.GetOwnPropertyDescriptor(symbol)?.Enumerable == true)
                            SetAssignedSymbol(interpreter, target, symbol,
                                interpreter.GetSymbolPropertyValue(arrayPrototype, symbol));
                    }
                    else if (key is string name && arrayPrototype.GetOwnPropertyDescriptor(name)?.Enumerable == true)
                        SetAssignedProperty(interpreter, target, name, interpreter.GetPropertyValue(arrayPrototype, name));
                }
                continue;
            }

            if (args[i] is SharpTSTypedArray typedArraySource)
            {
                var keys = typedArraySource.OwnStringKeys().Cast<object>()
                    .Concat(typedArraySource.GetSymbolPropertyNames()).ToList();
                foreach (var key in keys)
                {
                    var descriptor = key is SharpTSSymbol symbol
                        ? typedArraySource.GetOwnPropertyDescriptor(symbol)
                        : typedArraySource.GetOwnPropertyDescriptor((string)key);
                    if (descriptor?.Enumerable != true) continue;
                    if (key is SharpTSSymbol symbolKey)
                        SetAssignedSymbol(interpreter, target, symbolKey,
                            interpreter.GetSymbolPropertyValue(typedArraySource, symbolKey));
                    else
                        SetAssignedProperty(interpreter, target, (string)key,
                            interpreter.GetPropertyValue(typedArraySource, (string)key));
                }
                continue;
            }

            if (args[i] is SharpTSInstance instance)
            {
                foreach (var entry in EnumerateInstanceOwnEnumerable(interpreter, instance))
                    if (entry.Key is SharpTSSymbol symbol)
                        SetAssignedSymbol(interpreter, target, symbol, entry.Value);
                    else
                        SetAssignedProperty(interpreter, target, (string)entry.Key, entry.Value);
                continue;
            }

            foreach (var entry in EnumerateOwnEnumerable(interpreter, args[i], "Object.assign"))
                SetAssignedProperty(interpreter, target, entry.Key, entry.Value);
            switch (args[i])
            {
                case var source when FunctionObjectProperties.TryGetStorage(source, interpreter, out var sourceProperties):
                    foreach (var symbol in sourceProperties.GetSymbolPropertyNames().ToList())
                    {
                        if (sourceProperties.GetOwnPropertyDescriptor(symbol)?.Enumerable != true) continue;
                        SetAssignedSymbol(interpreter, target, symbol,
                            interpreter.GetSymbolPropertyValue(source, symbol));
                    }
                    break;
                case SharpTSObject source:
                    foreach (var symbol in source.GetSymbolPropertyNames())
                    {
                        var descriptor = source.GetOwnPropertyDescriptor(symbol);
                        if (descriptor?.Enumerable != true) continue;
                        SetAssignedSymbol(
                            interpreter, target, symbol,
                            interpreter.GetSymbolPropertyValue(source, symbol));
                    }
                    break;
            }
        }
        return target;
    }

    private static void SetAssignedProperty(
        Interpreter interpreter, object target, string name, object? value)
    {
        if (target is ISharpTSOwnPropertyObject)
        {
            if (!SharpTSProxy.OrdinarySet(interpreter, target, name, value, target))
                throw new ThrowException(new SharpTSTypeError($"Cannot assign to property '{name}'"));
            return;
        }
        interpreter.SetProperty(target, name, value);
    }

    private static void SetAssignedSymbol(
        Interpreter interpreter, object target, SharpTSSymbol symbol, object? value)
    {
        switch (target)
        {
            case SharpTSObjectNamespace:
            case ISharpTSOwnPropertyObject:
            case SharpTSTypedArray:
                if (!SharpTSProxy.OrdinarySet(interpreter, target, symbol, value, target))
                    throw new ThrowException(new SharpTSTypeError($"Cannot assign to symbol property '{symbol}'"));
                break;
            case var function when FunctionObjectProperties.TryGetStorage(function, interpreter, out var properties):
                var descriptor = properties.GetOwnPropertyDescriptor(symbol)
                    ?? interpreter.FindInheritedSymbolDescriptor(function, symbol);
                if (descriptor is { HasGet: true } or { HasSet: true })
                {
                    if (descriptor.Set is null)
                        throw new ThrowException(new SharpTSTypeError(
                            $"Cannot set symbol property '{symbol}' which has only a getter"));
                    FunctionBuiltIns.CallWithThis(interpreter, descriptor.Set, function, [value]);
                }
                else if (descriptor is { Writable: false })
                    throw new ThrowException(new SharpTSTypeError(
                        $"Cannot assign to read only symbol property '{symbol}'"));
                else properties.SetBySymbolStrict(symbol, value, strictMode: true);
                break;
            case SharpTSObject obj when obj.TryGetSymbolAccessor(symbol, out _, out var setter):
                if (setter is null)
                    throw new ThrowException(new SharpTSTypeError(
                        $"Cannot set symbol property '{symbol}' which has only a getter"));
                FunctionBuiltIns.CallWithThis(interpreter, setter, obj, [value]);
                break;
            case SharpTSObject obj: obj.SetBySymbolStrict(symbol, value, strictMode: true); break;
            case SharpTSInstance instance: instance.SetBySymbolStrict(symbol, value, strictMode: true); break;
            default: throw new ThrowException(new SharpTSTypeError(
                $"Object.assign target does not support symbol properties ({target.GetType().Name})"));
        }
    }

    private static RuntimeValue FreezeV2(Interpreter interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        var arg = args[0].ToObject();
        if (interpreter.TryGetPromiseConstructorSymbolProperties(arg, out var intrinsicProperties))
        {
            interpreter.SetPromiseConstructorStringIntegrity(arg, freeze: true);
            intrinsicProperties.Freeze();
        }
        switch (arg)
        {
            case ISharpTSOwnPropertyObject carrier:
                carrier.OwnProperties.Freeze();
                return RuntimeValue.FromObject(carrier);
            case SharpTSObjectNamespace objectNamespace:
                objectNamespace.FreezeOwnProperties(interpreter);
                PropertyDescriptorStore.Freeze(objectNamespace);
                return RuntimeValue.FromObject(objectNamespace);
            case ISharpTSFunctionObject function:
                FunctionObjectProperties.GetProperties(function, interpreter).Freeze();
                return RuntimeValue.FromObject(function);
            case BoundFunction bound:
                bound.FreezeOwnProperties();
                return RuntimeValue.FromObject(bound);
            case SharpTSClass klass:
                klass.FreezeOwnStaticProperties();
                PropertyDescriptorStore.Freeze(klass);
                return RuntimeValue.FromObject(klass);
            case SharpTSClassPrototype prototype:
                prototype.FreezeOwnProperties();
                PropertyDescriptorStore.Freeze(prototype);
                return RuntimeValue.FromObject(prototype);
            case SharpTSFunctionPrototype functionPrototype:
                functionPrototype.FreezeOwnProperties();
                PropertyDescriptorStore.Freeze(functionPrototype);
                return RuntimeValue.FromObject(functionPrototype);
            case SharpTSObjectPrototype objectPrototype:
                objectPrototype.FreezeOwnProperties();
                PropertyDescriptorStore.Freeze(objectPrototype);
                return RuntimeValue.FromObject(objectPrototype);
            case SharpTSStringPrototype stringPrototype:
                stringPrototype.FreezeOwnProperties();
                PropertyDescriptorStore.Freeze(stringPrototype);
                return RuntimeValue.FromObject(stringPrototype);
            case SharpTSNumberPrototype numberPrototype:
                numberPrototype.FreezeOwnProperties();
                PropertyDescriptorStore.Freeze(numberPrototype);
                return RuntimeValue.FromObject(numberPrototype);
            case SharpTSBooleanPrototype booleanPrototype:
                booleanPrototype.FreezeOwnProperties();
                PropertyDescriptorStore.Freeze(booleanPrototype);
                return RuntimeValue.FromObject(booleanPrototype);
            case SharpTSArrayPrototype arrayPrototype:
                arrayPrototype.FreezeOwnProperties();
                PropertyDescriptorStore.Freeze(arrayPrototype);
                return RuntimeValue.FromObject(arrayPrototype);
            case SharpTSObject obj:
                obj.Freeze();
                return RuntimeValue.FromObject(obj);
            case SharpTSInstance inst:
                inst.Freeze();
                return RuntimeValue.FromObject(inst);
            case SharpTSArray arr:
                arr.Freeze();
                return RuntimeValue.FromObject(arr);
            case SharpTSFunction fn:
                fn.FreezeOwnProperties();
                PropertyDescriptorStore.Freeze(fn);
                return RuntimeValue.FromObject(fn);
            case SharpTSArrowFunction arrow:
                arrow.FreezeOwnProperties();
                PropertyDescriptorStore.Freeze(arrow);
                return RuntimeValue.FromObject(arrow);
            case SharpTSDate date:
                date.FreezeOwnProperties();
                PropertyDescriptorStore.Freeze(date);
                return RuntimeValue.FromObject(date);
            case SharpTSRegExp regex:
                regex.FreezeOwnProperties();
                PropertyDescriptorStore.Freeze(regex);
                return RuntimeValue.FromObject(regex);
            case Dictionary<string, object?> dict:
                PropertyDescriptorStore.Freeze(dict);
                return RuntimeValue.FromObject(dict);
            case System.Collections.IDictionary idict:
                PropertyDescriptorStore.Freeze(idict);
                return RuntimeValue.FromObject(idict);
            default:
                if (args[0].Kind == ValueKind.Object && arg is not null)
                    PropertyDescriptorStore.Freeze(arg);
                return args[0];
        }
    }

    private static RuntimeValue SealV2(Interpreter interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        var arg = args[0].ToObject();
        if (interpreter.TryGetPromiseConstructorSymbolProperties(arg, out var intrinsicProperties))
        {
            interpreter.SetPromiseConstructorStringIntegrity(arg, freeze: false);
            intrinsicProperties.Seal();
        }
        switch (arg)
        {
            case ISharpTSOwnPropertyObject carrier:
                carrier.OwnProperties.Seal();
                return RuntimeValue.FromObject(carrier);
            case SharpTSObjectNamespace objectNamespace:
                objectNamespace.SealOwnProperties(interpreter);
                PropertyDescriptorStore.Seal(objectNamespace);
                return RuntimeValue.FromObject(objectNamespace);
            case ISharpTSFunctionObject function:
                FunctionObjectProperties.GetProperties(function, interpreter).Seal();
                return RuntimeValue.FromObject(function);
            case BoundFunction bound:
                bound.SealOwnProperties();
                return RuntimeValue.FromObject(bound);
            case SharpTSClass klass:
                klass.SealOwnStaticProperties();
                PropertyDescriptorStore.Seal(klass);
                return RuntimeValue.FromObject(klass);
            case SharpTSClassPrototype prototype:
                prototype.SealOwnProperties();
                PropertyDescriptorStore.Seal(prototype);
                return RuntimeValue.FromObject(prototype);
            case SharpTSFunctionPrototype functionPrototype:
                functionPrototype.SealOwnProperties();
                PropertyDescriptorStore.Seal(functionPrototype);
                return RuntimeValue.FromObject(functionPrototype);
            case SharpTSObjectPrototype objectPrototype:
                objectPrototype.SealOwnProperties();
                PropertyDescriptorStore.Seal(objectPrototype);
                return RuntimeValue.FromObject(objectPrototype);
            case SharpTSStringPrototype stringPrototype:
                stringPrototype.SealOwnProperties();
                PropertyDescriptorStore.Seal(stringPrototype);
                return RuntimeValue.FromObject(stringPrototype);
            case SharpTSNumberPrototype numberPrototype:
                numberPrototype.SealOwnProperties();
                PropertyDescriptorStore.Seal(numberPrototype);
                return RuntimeValue.FromObject(numberPrototype);
            case SharpTSBooleanPrototype booleanPrototype:
                booleanPrototype.SealOwnProperties();
                PropertyDescriptorStore.Seal(booleanPrototype);
                return RuntimeValue.FromObject(booleanPrototype);
            case SharpTSArrayPrototype arrayPrototype:
                arrayPrototype.SealOwnProperties();
                PropertyDescriptorStore.Seal(arrayPrototype);
                return RuntimeValue.FromObject(arrayPrototype);
            case SharpTSObject obj:
                obj.Seal();
                return RuntimeValue.FromObject(obj);
            case SharpTSInstance inst:
                inst.Seal();
                return RuntimeValue.FromObject(inst);
            case SharpTSArray arr:
                arr.Seal();
                return RuntimeValue.FromObject(arr);
            case SharpTSFunction fn:
                fn.SealOwnProperties();
                PropertyDescriptorStore.Seal(fn);
                return RuntimeValue.FromObject(fn);
            case SharpTSArrowFunction arrow:
                arrow.SealOwnProperties();
                PropertyDescriptorStore.Seal(arrow);
                return RuntimeValue.FromObject(arrow);
            case SharpTSDate date:
                date.SealOwnProperties();
                PropertyDescriptorStore.Seal(date);
                return RuntimeValue.FromObject(date);
            case SharpTSRegExp regex:
                regex.SealOwnProperties();
                PropertyDescriptorStore.Seal(regex);
                return RuntimeValue.FromObject(regex);
            case Dictionary<string, object?> dict:
                PropertyDescriptorStore.Seal(dict);
                return RuntimeValue.FromObject(dict);
            case System.Collections.IDictionary idict:
                PropertyDescriptorStore.Seal(idict);
                return RuntimeValue.FromObject(idict);
            default:
                if (args[0].Kind == ValueKind.Object && arg is not null)
                    PropertyDescriptorStore.Seal(arg);
                return args[0];
        }
    }

    private static RuntimeValue IsFrozenV2(Interpreter interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        var arg = args[0].ToObject();
        if (interpreter.TryGetPromiseConstructorSymbolProperties(arg, out var intrinsicProperties))
            return RuntimeValue.FromBoolean(intrinsicProperties.IsFrozen);
        return RuntimeValue.FromBoolean(arg switch
        {
            ISharpTSOwnPropertyObject carrier => carrier.OwnProperties.IsFrozen,
            SharpTSObject obj => obj.IsFrozen,
            ISharpTSFunctionObject function => FunctionObjectProperties.GetProperties(function, interpreter).IsFrozen,
            BoundFunction bound => bound.OwnPropertyStorage.IsFrozen,
            SharpTSInstance inst => inst.IsFrozen,
            SharpTSArray arr => arr.IsFrozen,
            Dictionary<string, object?> dict => PropertyDescriptorStore.IsFrozen(dict),
            System.Collections.IDictionary idict => PropertyDescriptorStore.IsFrozen(idict),
            _ when args[0].Kind == ValueKind.Object && arg is not null
                => PropertyDescriptorStore.IsFrozen(arg),
            _ => true
        });
    }

    private static RuntimeValue IsSealedV2(Interpreter interpreter, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        var arg = args[0].ToObject();
        if (interpreter.TryGetPromiseConstructorSymbolProperties(arg, out var intrinsicProperties))
            return RuntimeValue.FromBoolean(intrinsicProperties.IsSealed);
        return RuntimeValue.FromBoolean(arg switch
        {
            ISharpTSOwnPropertyObject carrier => carrier.OwnProperties.IsSealed,
            SharpTSObject obj => obj.IsSealed,
            ISharpTSFunctionObject function => FunctionObjectProperties.GetProperties(function, interpreter).IsSealed,
            BoundFunction bound => bound.OwnPropertyStorage.IsSealed,
            SharpTSInstance inst => inst.IsSealed,
            SharpTSArray arr => arr.IsSealed,
            Dictionary<string, object?> dict => PropertyDescriptorStore.IsSealed(dict),
            System.Collections.IDictionary idict => PropertyDescriptorStore.IsSealed(idict),
            _ when args[0].Kind == ValueKind.Object && arg is not null
                => PropertyDescriptorStore.IsSealed(arg),
            _ => true
        });
    }

    /// <summary>
    /// Object.defineProperty(obj, prop, descriptor) - defines a new property or modifies an existing one.
    /// </summary>
    private static object? DefineProperty(Interpreter interpreter, List<object?> args)
    {
        var target = args.Count > 0
            ? args[0]
            : SharpTSUndefined.Instance;
        var descriptorArg = args[2];

        if (target == null)
        {
            throw new Exception("TypeError: Object.defineProperty called on null or undefined");
        }

        if (descriptorArg is null or SharpTSUndefined or string or bool
            or byte or sbyte or short or ushort or int or uint or long or ulong
            or float or double or decimal or SharpTSBigInt or SharpTSSymbol)
        {
            throw new ThrowException(
                new SharpTSTypeError(
                    $"Property description must be an object (got {descriptorArg?.GetType().Name ?? "null"})"));
        }

        if (target is ISharpTSOwnPropertyObject carrier)
        {
            var key = interpreter.ToPropertyKey(args[1]);
            var ownDescriptor = ToPropertyDescriptor(interpreter, descriptorArg);
            bool defined = key is SharpTSSymbol symbol
                ? carrier.OwnProperties.DefineProperty(symbol, ownDescriptor)
                : carrier.OwnProperties.DefineProperty((string)key, ownDescriptor);
            if (!defined)
                throw new ThrowException(new SharpTSTypeError($"Cannot redefine property '{key}'"));
            return target;
        }

        // Parse through ordinary property access so inherited fields and accessor
        // side effects participate in ToPropertyDescriptor.
        SharpTSPropertyDescriptor descriptor = ToPropertyDescriptor(interpreter, descriptorArg);

        // Handle Symbol-keyed property definition — route through Symbol storage.
        // Per ECMA-262 §10.1.6 / §6.2.5.6, a descriptor that omits `value` (only
        // sets writable/enumerable/configurable) preserves the existing value.
        // SharpTSPropertyDescriptor flattens "omitted" and "value: null/undefined"
        // into the same Value=null state, so we recognise an attribute-only
        // descriptor by absence of `value` AND `get`/`set` keys on the source
        // descriptor object — propertyHelper.js's verifyProperty hits exactly
        // this path against RegExp.prototype[Symbol.split].
        if (args[1] is SharpTSSymbol symKey)
        {
            if (interpreter.TryGetPromiseConstructorSymbolProperties(target, out var intrinsicProperties))
            {
                if (!intrinsicProperties.DefineProperty(symKey, descriptor))
                    throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                return target;
            }
            bool descriptorHasValue = descriptor.HasValue;
            bool isAccessor = descriptor.Get != null || descriptor.Set != null;
            switch (target)
            {
                case SharpTSProxy symbolProxy:
                    if (!symbolProxy.TrapDefineConvertedProperty(symKey, descriptor, interpreter))
                        throw new ThrowException(new SharpTSTypeError("Proxy defineProperty trap returned false"));
                    return target;
                case SharpTSObject symObj:
                    if (!symObj.DefineProperty(symKey, descriptor))
                    {
                        throw new ThrowException(new SharpTSTypeError(
                            "Cannot redefine symbol property"));
                    }
                    return target;
                case SharpTSObjectNamespace objectNamespace:
                    if (!objectNamespace.DefineProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case SharpTSArray symArray:
                    if (!symArray.DefineProperty(symKey, descriptor))
                    {
                        throw new ThrowException(new SharpTSTypeError(
                            "Cannot redefine symbol property"));
                    }
                    return target;
                case SharpTSTypedArray typedArray:
                    if (!typedArray.DefineProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case SharpTSDate symDate:
                    if (!symDate.DefineProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case SharpTSMath symMath:
                    if (!symMath.DefineProperty(symKey, descriptor))
                    {
                        throw new ThrowException(new SharpTSTypeError(
                            "Cannot redefine symbol property"));
                    }
                    return target;
                case ISharpTSPrimitiveConstructor primitiveConstructor:
                    if (!primitiveConstructor.DefineProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case SharpTSStringPrototype stringPrototype:
                    if (!stringPrototype.DefineProperty(symKey, descriptor))
                    {
                        throw new ThrowException(new SharpTSTypeError(
                            "Cannot redefine symbol property"));
                    }
                    return target;
                case SharpTSArrayPrototype arrayPrototype:
                    if (!arrayPrototype.DefineProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case SharpTSNumberPrototype numberPrototype:
                    if (!numberPrototype.DefineOwnSymbolProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case SharpTSBooleanPrototype booleanPrototype:
                    if (!booleanPrototype.DefineOwnSymbolProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case SharpTSObjectPrototype objectPrototype:
                    if (!objectPrototype.DefineOwnSymbolProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case SharpTSFunctionPrototype functionPrototype:
                    if (!functionPrototype.DefineProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case SharpTSJSON json:
                    if (!json.DefineProperty(symKey, descriptor))
                    {
                        throw new ThrowException(new SharpTSTypeError(
                            "Cannot redefine symbol property"));
                    }
                    return target;
                case SharpTSBigIntPrototype bigIntPrototype:
                    if (!bigIntPrototype.DefineProperty(symKey, descriptor))
                    {
                        throw new ThrowException(new SharpTSTypeError(
                            "Cannot redefine symbol property"));
                    }
                    return target;
                case SharpTSInstance symInst:
                    if (!symInst.DefineProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case var function when FunctionObjectProperties.TryGetStorage(function, interpreter, out var properties):
                    if (!properties.DefineProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case SharpTSRegExp symRegex:
                    if (isAccessor)
                        symRegex.DefineSymbolAccessor(symKey, descriptor.Get, descriptor.Set);
                    else if (descriptorHasValue)
                        symRegex.SetBySymbol(symKey, descriptor.Value);
                    return target;
                // `Object.defineProperty(Error.prototype, Symbol.toStringTag, …)` and friends.
                case SharpTSClassPrototype symClassProto:
                    if (!symClassProto.DefineSymbolProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                case SharpTSClass symClass:
                    if (!symClass.DefineStaticSymbolProperty(symKey, descriptor))
                        throw new ThrowException(new SharpTSTypeError("Cannot redefine symbol property"));
                    return target;
                default:
                    break;
            }
        }

        // ECMA-262 §7.1.19: coerce non-Symbol property keys via ToPropertyKey
        // (undefined → "undefined", null → "null", -0 → "0", booleans lowercase).
        var propertyKey = interpreter.ToPropertyKeyString(args[1]);

        PreserveOmittedAttributes(target, propertyKey, descriptor, descriptorArg, interpreter);

        bool success;
        switch (target)
        {
            case ISharpTSFunctionObject function:
                success = FunctionObjectProperties.GetProperties(function, interpreter).DefineProperty(propertyKey, descriptor);
                break;
            case SharpTSObject obj:
                success = obj.DefineProperty(propertyKey, descriptor);
                break;
            case SharpTSObjectNamespace objectNamespace:
                success = objectNamespace.DefineProperty(propertyKey, descriptor);
                if (!success)
                    throw new ThrowException(new SharpTSTypeError($"Cannot redefine property '{propertyKey}'"));
                break;
            case ISharpTSPrimitiveConstructor primitiveConstructor:
                success = primitiveConstructor.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSInstance inst:
                success = inst.DefineProperty(propertyKey, descriptor);
                break;
            case SharpTSArray arr:
                // Arrays can have properties defined on them
                if (propertyKey == "length" && descriptor.HasValue)
                    descriptor.Value = ArrayBuiltIns.CoerceArrayLength(
                        interpreter, descriptor.Value);
                success = arr.DefineProperty(propertyKey, descriptor);
                break;
            case SharpTSTypedArray typedArray:
                success = DefineTypedArrayProperty(interpreter, typedArray, propertyKey, descriptor);
                break;
            case SharpTSArrayGlobal arrayGlobal:
                success = arrayGlobal.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSArrayPrototype arrayPrototype:
                if (propertyKey == "length" && descriptor.HasValue)
                    descriptor.Value = ArrayBuiltIns.CoerceArrayLength(
                        interpreter, descriptor.Value);
                success = arrayPrototype.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSMath math:
                success = math.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSJSON json:
                success = json.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSDate date:
                success = date.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSStringPrototype stringPrototype:
                success = stringPrototype.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSNumberPrototype numberPrototype:
                success = numberPrototype.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSBooleanPrototype booleanPrototype:
                success = booleanPrototype.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSBigIntPrototype bigIntPrototype:
                success = bigIntPrototype.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSSymbolPrototype symbolPrototype:
                success = symbolPrototype.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSFunctionPrototype functionPrototype:
                success = functionPrototype.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSObjectPrototype objectPrototype:
                success = DefineObjectPrototypeProperty(interpreter, objectPrototype, propertyKey, descriptor);
                break;
            case SharpTSClassPrototype classPrototype:
                success = classPrototype.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSPromisePrototype promisePrototype:
                success = promisePrototype.DefineExtraProperty(propertyKey, descriptor);
                break;
            case SharpTSGlobalThis globalThis:
                success = globalThis.DefineProperty(propertyKey, descriptor);
                break;
            case SharpTSClass klass:
                success = klass.DefineStaticProperty(propertyKey, descriptor);
                break;
            case SharpTSBuiltInConstructor constructor when Interpreter.GetPromiseConstructorState(constructor) is not null:
                if (!interpreter.DefineBuiltInConstructorProperty(constructor, propertyKey, descriptor))
                    throw new ThrowException(new SharpTSTypeError($"Cannot redefine property '{propertyKey}'"));
                return target;
            case SharpTSBuiltInConstructor constructor:
                success = interpreter.DefineBuiltInConstructorProperty(
                    constructor, propertyKey, descriptor);
                break;
            case Dictionary<string, object?> dict:
                // Compiled mode: Dictionary<string, object?> for any-typed object literals
                var compiledDesc = CompiledPropertyDescriptor.FromAny(descriptorArg);
                success = PropertyDescriptorStore.DefineProperty(dict, propertyKey, compiledDesc);
                break;
            case SharpTSFunction fn:
                success = fn.DefineProperty(propertyKey, descriptor);
                break;
            case SharpTSArrowFunction arrow:
                success = arrow.DefineProperty(propertyKey, descriptor);
                break;
            case BoundFunction bound:
                success = bound.DefineProperty(propertyKey, descriptor);
                break;
            case SharpTSRegExp rx:
                // RegExp expandos are ordinary descriptor-bearing properties.
                // Reuse SharpTSObject validation so non-configurable properties
                // reject illegal redefinitions and omitted fields are retained.
                success = rx.DefineProperty(propertyKey, descriptor);
                break;
            case SharpTSError error:
                success = error.DefineProperty(propertyKey, descriptor);
                break;
            case SharpTSPromise promise:
                success = promise.DefineProperty(propertyKey, descriptor);
                if (!success)
                    throw new ThrowException(new SharpTSTypeError($"Cannot redefine property '{propertyKey}'"));
                break;
            case SharpTSProxy proxy:
                success = proxy.TrapDefineConvertedProperty(propertyKey, descriptor, interpreter);
                break;
            default:
                throw new Exception("TypeError: Object.defineProperty called on non-object");
        }

        if (!success)
        {
            throw new Exception($"TypeError: Cannot define property '{propertyKey}': object is not extensible or property is not configurable");
        }

        // A callable installed as a data-property value retains its identity on
        // ordinary reads (`obj.prop === value`). Invocation still acquires the
        // receiver at the call site; see EvaluateCallCore.
        if (target is SharpTSObject identityObject
            && descriptor.HasValue
            && descriptor.Value is ISharpTSCallable)
        {
            identityObject.PreserveCallableValueIdentityFor(propertyKey);
        }

        return target;
    }

    /// <summary>
    /// Converts a guest object to a property descriptor using ordinary [[HasProperty]]
    /// and [[Get]] semantics, including inherited fields and accessor side effects.
    /// </summary>
    internal static SharpTSPropertyDescriptor ToPropertyDescriptor(
        Interpreter interpreter, object descriptorObject)
    {
        var descriptor = new SharpTSPropertyDescriptor();
        ApplyEnumerableAndConfigurable(descriptor, descriptorObject, interpreter);
        ApplyDataAndAccessorFields(descriptor, descriptorObject, interpreter);
        ValidatePropertyDescriptor(descriptor);
        return descriptor;
    }

    private static bool DefineObjectPrototypeProperty(
        Interpreter interpreter, SharpTSObjectPrototype target, string name,
        SharpTSPropertyDescriptor change)
    {
        var current = OwnPropertyDescriptorOf(interpreter, target, name);
        if (current is null && !PropertyDescriptorStore.IsExtensible(target))
            return false;
        return target.GetOwnPropertyDescriptor(name) is null && current is { HasValue: true }
            ? target.DefineExistingDataProperty(name, current, change)
            : target.DefineExtraProperty(name, change);
    }

    internal static bool DefineTypedArrayProperty(
        Interpreter interpreter, SharpTSTypedArray target, string name, SharpTSPropertyDescriptor descriptor)
    {
        if (SharpTSTypedArray.IsOrdinaryNamedPropertyKey(name))
            return target.DefineNamedProperty(name, descriptor);

        // IntegerIndexed [[DefineOwnProperty]] validates the existing element
        // and descriptor before an optional value conversion. Unlike [[Set]],
        // an invalid numeric index refuses the definition without conversion.
        if (!PropertySemantics.TryGetArrayIndex(name, out uint index) || index >= target.Length
            || descriptor.HasGet || descriptor.HasSet
            || descriptor.HasWritable && !descriptor.Writable
            || descriptor.HasEnumerable && !descriptor.Enumerable
            || descriptor.HasConfigurable && !descriptor.Configurable)
            return false;

        if (descriptor.HasValue)
            interpreter.WriteTypedArrayReferenceValue(target, name, descriptor.Value, strictMode: false);
        return true;
    }

    internal static bool DefinePropertyOnProxyTarget(
        Interpreter interpreter, object target, object propertyKey, object descriptor)
    {
        // OrdinarySet consumes a boolean refusal. The public Object entry point
        // below translates the same refusal into TypeError for its own callers.
        if (target is SharpTSTypedArray typedArray && propertyKey is string typedName
            && !SharpTSTypedArray.IsOrdinaryNamedPropertyKey(typedName))
            return DefineTypedArrayProperty(
                interpreter, typedArray, typedName, ToPropertyDescriptor(interpreter, descriptor));
        if (target is SharpTSObjectPrototype objectPrototype && propertyKey is string prototypeName)
            return DefineObjectPrototypeProperty(
                interpreter, objectPrototype, prototypeName, ToPropertyDescriptor(interpreter, descriptor));
        if (target is SharpTSObjectPrototype symbolPrototype && propertyKey is SharpTSSymbol prototypeSymbol)
            return symbolPrototype.DefineOwnSymbolProperty(
                prototypeSymbol, ToPropertyDescriptor(interpreter, descriptor));
        if (target is SharpTSArrayPrototype arrayPrototype && propertyKey is SharpTSSymbol arraySymbol)
            return arrayPrototype.DefineProperty(arraySymbol, ToPropertyDescriptor(interpreter, descriptor));
        if (target is SharpTSNumberPrototype numberPrototype
            && propertyKey is SharpTSSymbol numberSymbol)
            return numberPrototype.DefineOwnSymbolProperty(
                numberSymbol, ToPropertyDescriptor(interpreter, descriptor));
        if (target is SharpTSBooleanPrototype booleanPrototype
            && propertyKey is SharpTSSymbol booleanSymbol)
            return booleanPrototype.DefineOwnSymbolProperty(
                booleanSymbol, ToPropertyDescriptor(interpreter, descriptor));
        if (target is SharpTSObjectNamespace objectNamespace)
        {
            if (propertyKey is string name)
                return objectNamespace.DefineProperty(name, ToPropertyDescriptor(interpreter, descriptor));
            if (propertyKey is SharpTSSymbol namespaceSymbol)
                return objectNamespace.DefineProperty(namespaceSymbol, ToPropertyDescriptor(interpreter, descriptor));
        }
        if (target is SharpTSBuiltInConstructor constructor && propertyKey is string promiseName
            && Interpreter.GetPromiseConstructorState(constructor) is not null)
            return interpreter.DefineBuiltInConstructorProperty(constructor, promiseName, ToPropertyDescriptor(interpreter, descriptor));
        if (target is ISharpTSOwnPropertyObject carrier)
        {
            var key = interpreter.ToPropertyKey(propertyKey);
            var ownDescriptor = ToPropertyDescriptor(interpreter, descriptor);
            return key is SharpTSSymbol symbol
                ? carrier.OwnProperties.DefineProperty(symbol, ownDescriptor)
                : carrier.OwnProperties.DefineProperty((string)key, ownDescriptor);
        }
        DefineProperty(interpreter, [target, propertyKey, descriptor]);
        return true;
    }

    /// <summary>
    /// Object.getOwnPropertyDescriptor(obj, prop) - returns the property descriptor for an own property.
    /// </summary>
    private static object? GetOwnPropertyDescriptor(Interpreter interpreter, List<object?> args)
    {
        var target = args.Count > 0 ? args[0] : SharpTSUndefined.Instance;

        if (target is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                "Object.getOwnPropertyDescriptor called on null or undefined"));

        var keyArg = interpreter.ToPropertyKey(args.Count > 1 ? args[1] : SharpTSUndefined.Instance);
        if (target is ISharpTSOwnPropertyObject carrier)
        {
            var ownDescriptor = keyArg is SharpTSSymbol symbol
                ? carrier.OwnProperties.GetOwnPropertyDescriptor(symbol)
                : carrier.OwnProperties.GetOwnPropertyDescriptor((string)keyArg);
            return ownDescriptor?.ToObject() ?? (object)SharpTSUndefined.Instance;
        }

        // Symbol-keyed lookup goes through the symbol-dict path; the spec keeps
        // symbols distinct from string keys, and SharpTSObject/Instance store
        // them in a separate map.
        if (keyArg is SharpTSSymbol symKey)
        {
            if (target is SharpTSProxy symbolProxy)
                return symbolProxy.TrapGetOwnPropertyDescriptor(symKey, interpreter);
            return GetOwnPropertyDescriptorBySymbol(target, symKey, interpreter);
        }

        var propertyKey = (string)keyArg;

        if (target is SharpTSProxy proxy)
        {
            var proxyDescriptor = proxy.TrapGetOwnPropertyDescriptor(propertyKey, interpreter);
            return proxyDescriptor is null or SharpTSUndefined
                ? SharpTSUndefined.Instance
                : proxyDescriptor;
        }

        var descriptor = OwnPropertyDescriptorOf(interpreter, target, propertyKey);

        if (descriptor == null)
        {
            return SharpTSUndefined.Instance;
        }

        // Return as an object
        return descriptor.ToObject();
    }

    /// <summary>
    /// <c>target.[[GetOwnPropertyDescriptor]](propertyKey)</c> for a string key, as a
    /// descriptor record rather than the guest-visible object. Split out of
    /// <c>Object.getOwnPropertyDescriptor</c> so the Annex B accessor lookups
    /// (<c>__lookupGetter__</c> / <c>__lookupSetter__</c>) can walk a prototype chain
    /// without round-tripping each level through a guest object.
    /// </summary>
    internal static SharpTSPropertyDescriptor? OwnPropertyDescriptorOf(
        Interpreter interpreter, object target, string propertyKey)
    {
        return target switch
        {
            string text when propertyKey == "length" =>
                DataDescriptor((double)text.Length, writable: false, enumerable: false, configurable: false),
            string text when PropertySemantics.TryGetArrayIndex(propertyKey, out var stringIndex)
                && stringIndex < text.Length =>
                DataDescriptor(text[(int)stringIndex].ToString(), writable: false, enumerable: true, configurable: false),
            string => null,
            ISharpTSOwnPropertyObject carrier => carrier.OwnProperties.GetOwnPropertyDescriptor(propertyKey),
            ISharpTSFunctionObject function => FunctionObjectProperties.GetProperties(function, interpreter).GetOwnPropertyDescriptor(propertyKey),
            SharpTSObject obj => obj.GetOwnPropertyDescriptor(propertyKey),
            ISharpTSPrimitiveConstructor primitiveConstructor => primitiveConstructor.GetOwnPropertyDescriptor(propertyKey),
            SharpTSObjectNamespace objectNamespace
                => objectNamespace.GetOwnPropertyDescriptor(propertyKey)
                    ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSArrayGlobal arrayGlobal
                => arrayGlobal.GetOwnPropertyDescriptor(propertyKey)
                    ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSInstance inst => inst.GetOwnPropertyDescriptor(propertyKey),
            SharpTSArray arr => arr.GetOwnPropertyDescriptor(propertyKey),
            SharpTSTypedArray typedArray => typedArray.GetOwnPropertyDescriptor(propertyKey),
            SharpTSArrayPrototype arrayPrototype when !arrayPrototype.HasOwnProperty(propertyKey) => null,
            SharpTSArrayPrototype arrayPrototype => arrayPrototype.GetOwnPropertyDescriptor(propertyKey)
                ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSMath math => math.GetOwnPropertyDescriptor(propertyKey)
                ?? (math.IsBuiltInDeleted(propertyKey)
                    ? null
                    : GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey)),
            SharpTSJSON json when json.IsBuiltInDeleted(propertyKey) => null,
            SharpTSJSON json => json.GetOwnPropertyDescriptor(propertyKey)
                ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSDate date => date.GetOwnPropertyDescriptor(propertyKey)
                ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSStringPrototype stringPrototype when !stringPrototype.HasOwnProperty(propertyKey) => null,
            SharpTSStringPrototype stringPrototype => stringPrototype.GetOwnPropertyDescriptor(propertyKey)
                ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSNumberPrototype numberPrototype when !numberPrototype.HasOwnProperty(propertyKey) => null,
            SharpTSNumberPrototype numberPrototype => numberPrototype.GetOwnPropertyDescriptor(propertyKey)
                ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSBooleanPrototype booleanPrototype when !booleanPrototype.HasOwnProperty(propertyKey) => null,
            SharpTSBooleanPrototype booleanPrototype => booleanPrototype.GetOwnPropertyDescriptor(propertyKey)
                ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSBigIntPrototype bigIntPrototype => bigIntPrototype.GetOwnPropertyDescriptor(propertyKey)
                ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSSymbolPrototype symbolPrototype => symbolPrototype.GetOwnPropertyDescriptor(propertyKey)
                ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSFunctionPrototype functionPrototype when !functionPrototype.HasOwnProperty(propertyKey) => null,
            SharpTSFunctionPrototype functionPrototype => functionPrototype.GetOwnPropertyDescriptor(propertyKey)
                ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSObjectPrototype objectPrototype when !objectPrototype.HasOwnProperty(propertyKey) => null,
            SharpTSObjectPrototype objectPrototype => objectPrototype.GetOwnPropertyDescriptor(propertyKey)
                ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSClassPrototype classPrototype => GetClassPrototypeOwnPropertyDescriptor(classPrototype, propertyKey),
            SharpTSPromisePrototype promisePrototype when !promisePrototype.HasOwnProperty(propertyKey)
                => null,
            SharpTSPromisePrototype promisePrototype
                => promisePrototype.GetOwnPropertyDescriptor(propertyKey)
                    ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            // Method and flag lookups belong to the live prototype chain. An
            // own-descriptor query must never invoke an inherited getter.
            SharpTSRegExp regex => regex.GetOwnPropertyDescriptor(propertyKey),
            SharpTSError error => error.GetOwnPropertyDescriptor(propertyKey)
                ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSGlobalThis globalThis => globalThis.IsDeletedProperty(propertyKey) ? null
                : globalThis.GetOwnPropertyDescriptor(propertyKey)
                    ?? GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey),
            SharpTSClass klass => klass.GetOwnStaticPropertyDescriptor(propertyKey),
            SharpTSFunctionGlobal when propertyKey == "prototype" => DataDescriptor(
                interpreter.GetFunctionPrototype(),
                writable: false,
                enumerable: false,
                configurable: false),
            SharpTSBuiltInConstructor { Name: BuiltInNames.RegExp }
                when propertyKey == "prototype" => DataDescriptor(
                    interpreter.GetRegExpPrototype(),
                    writable: false,
                    enumerable: false,
                    configurable: false),
            SharpTSBuiltInConstructor constructor when propertyKey == "name"
                || propertyKey == "length"
                    && (interpreter.HasBuiltInConstructorInitialInventory(constructor)
                        || interpreter.GetBuiltInConstructorOverlayDescriptor(constructor, propertyKey) is not null)
                => interpreter.GetBuiltInConstructorOverlayDescriptor(constructor, propertyKey),
            SharpTSSymbol => null,
            Dictionary<string, object?> dict => GetDictionaryPropertyDescriptor(dict, propertyKey),
            BoundFunction bound => bound.GetOwnPropertyDescriptor(propertyKey),
            // Function metadata: ECMA-262 §17 — built-in functions expose `name`
            // and `length` as { writable: false, enumerable: false, configurable: true }
            // data properties. test262's verifyProperty() checks introspect these
            // via getOwnPropertyDescriptor; without this branch the descriptor
            // lookup returns null and the assertion fails.
            IBuiltInFunctionMetadata meta when propertyKey is "name" or "length"
                => meta.HasMetadataProperty(propertyKey)
                    ? GetCallableMetaDescriptor((ISharpTSCallable)meta, propertyKey)
                    : null,
            SharpTSFunction fn => GetFunctionOwnPropertyDescriptor(fn, propertyKey),
            SharpTSArrowFunction arrow => GetFunctionOwnPropertyDescriptor(arrow, propertyKey),
            ISharpTSCallable callable when propertyKey is "name" or "length"
                => GetCallableMetaDescriptor(callable, propertyKey),
            _ => GetBuiltInOwnPropertyDescriptor(interpreter, target, propertyKey)
        };
    }

    /// <summary>
    /// Annex B §B.2.2.2 / §B.2.2.3 — <c>Object.prototype.__defineGetter__</c> and
    /// <c>__defineSetter__</c>. Installs an enumerable, configurable accessor whose
    /// [[Get]]/[[Set]] is <paramref name="fn"/>, which must be callable.
    /// </summary>
    internal static object? DefineAccessorProperty(
        Interpreter interpreter, object? target, object? key, object? fn, bool isGetter)
    {
        string label = isGetter ? "__defineGetter__" : "__defineSetter__";
        if (target is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                $"Object.prototype.{label} called on null or undefined"));
        if (fn is not ISharpTSCallable)
            throw new ThrowException(new SharpTSTypeError(
                $"Object.prototype.{label}: callback must be callable"));

        // Step 4 runs ToPropertyKey AFTER the IsCallable check, so a throwing
        // toString on the key is only observable once the callback is valid.
        var descriptor = new SharpTSObject([]);
        descriptor.SetProperty(isGetter ? "get" : "set", fn);
        descriptor.SetProperty("enumerable", true);
        descriptor.SetProperty("configurable", true);
        DefineProperty(interpreter, [target, key, descriptor]);
        return SharpTSUndefined.Instance;
    }

    /// <summary>
    /// Annex B §B.2.2.4 / §B.2.2.5 — <c>Object.prototype.__lookupGetter__</c> and
    /// <c>__lookupSetter__</c>. Walks the prototype chain and returns the first own
    /// descriptor found: its [[Get]]/[[Set]] slot when it is an accessor, otherwise
    /// undefined (a shadowing data property hides an inherited accessor).
    /// </summary>
    internal static object? LookupAccessorProperty(
        Interpreter interpreter, object? target, object? key, bool isGetter)
    {
        string label = isGetter ? "__lookupGetter__" : "__lookupSetter__";
        if (target is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                $"Object.prototype.{label} called on null or undefined"));

        var propertyKey = interpreter.ToPropertyKeyString(key);
        object? current = target;
        // Bounded like the interpreter's other prototype walks, so a cyclic
        // __proto__ can't spin here.
        for (int i = 0; i < 64 && current is not null and not SharpTSUndefined; i++)
        {
            SharpTSPropertyDescriptor? descriptor;
            if (current is SharpTSProxy proxy)
            {
                var result = proxy.TrapGetOwnPropertyDescriptor(propertyKey, interpreter);
                descriptor = result is null or SharpTSUndefined
                    ? null
                    : SharpTSPropertyDescriptor.FromAnyObject(result);
            }
            else
            {
                descriptor = OwnPropertyDescriptorOf(interpreter, current, propertyKey);
            }
            if (descriptor != null)
            {
                var accessor = isGetter ? descriptor.Get : descriptor.Set;
                return accessor ?? (object)SharpTSUndefined.Instance;
            }
            current = PrototypeOf(interpreter, current);
        }
        return SharpTSUndefined.Instance;
    }

    private static SharpTSPropertyDescriptor? GetFunctionOwnPropertyDescriptor(
        SharpTSFunction function,
        string propertyKey)
        => function.GetOwnPropertyDescriptor(propertyKey);

    private static SharpTSPropertyDescriptor? GetClassPrototypeOwnPropertyDescriptor(
        SharpTSClassPrototype prototype, string propertyKey)
    {
        if (prototype.GetOwnPropertyDescriptor(propertyKey) is { } descriptor)
            return descriptor;
        return prototype.TryGetOwnMember(propertyKey, out var member)
            ? DataDescriptor(member, writable: true, enumerable: false, configurable: true)
            : null;
    }

    internal static List<object> GetClassPrototypeOwnKeys(SharpTSClassPrototype prototype)
        => prototype.OwnStringKeys().Cast<object>().Concat(prototype.GetSymbolPropertyNames()).ToList();

    internal static IEnumerable<KeyValuePair<object, object?>> EnumerateObjectNamespaceOwnEnumerable(
        Interpreter interpreter, SharpTSObjectNamespace source, IReadOnlySet<object>? excluded = null)
    {
        // One complete key snapshot precedes getter calls. Native string members
        // retain their virtual descriptors; only Symbols use the namespace bag.
        foreach (var key in source.OwnPropertyKeys().ToList())
        {
            if (excluded?.Contains(key) == true) continue;
            var descriptor = key is SharpTSSymbol symbolKey
                ? source.GetOwnPropertyDescriptor(symbolKey)
                : OwnPropertyDescriptorOf(interpreter, source, (string)key);
            if (descriptor?.Enumerable != true) continue;
            yield return new(key, key is SharpTSSymbol symbol
                ? interpreter.GetSymbolPropertyValue(source, symbol)
                : interpreter.GetPropertyValue(source, (string)key));
        }
    }

    internal static List<object> GetClassConstructorOwnKeys(SharpTSClass klass)
        => klass.OwnStaticStringKeys().Cast<object>().Concat(klass.OwnStaticSymbolKeys()).ToList();

    internal static SharpTSPropertyDescriptor? GetClassPrototypeOwnDescriptor(
        SharpTSClassPrototype prototype, object key)
        => key is SharpTSSymbol symbol ? prototype.GetOwnPropertyDescriptor(symbol)
            : GetClassPrototypeOwnPropertyDescriptor(prototype, (string)key);

    private static SharpTSPropertyDescriptor? GetFunctionOwnPropertyDescriptor(
        SharpTSArrowFunction function,
        string propertyKey)
        => function.GetOwnPropertyDescriptor(propertyKey);

    /// <summary>
    /// Synthesizes the standard descriptor shape for members exposed by the
    /// interpreter's built-in registry. Methods are writable/configurable and
    /// non-enumerable; constructor prototype properties and numeric constants
    /// are read-only, non-enumerable, and non-configurable.
    /// </summary>
    private static SharpTSPropertyDescriptor? GetBuiltInOwnPropertyDescriptor(
        Interpreter interpreter,
        object target,
        string propertyKey)
    {
        if (target is SharpTSBuiltInConstructor constructor)
        {
            var overlay = interpreter.GetBuiltInConstructorOverlayDescriptor(
                constructor, propertyKey);
            if (overlay is not null)
                return overlay;
            if (!interpreter.HasBuiltInConstructorOwnProperty(constructor, propertyKey))
                return null;
        }

        // Date instances inherit registry-backed methods from Date.prototype;
        // only the intrinsic prototype owns them. Date.prototype uses the same
        // SharpTSDate representation so the marker is required to distinguish
        // the two object roles for own-property introspection.
        if (target is SharpTSDate date)
        {
            if (!date.IsPrototype || date.IsBuiltInDeleted(propertyKey))
                return null;
            var dateMember = DateBuiltIns.GetNumericMethod(propertyKey) ?? DateBuiltIns.GetMember(date, propertyKey);

            return dateMember is null
                ? null
                : DataDescriptor(
                    interpreter.LocalizeBuiltInValue(dateMember),
                    writable: true,
                    enumerable: false,
                    configurable: true);
        }

        bool isKnownBuiltIn = target is ISharpTSCallable
            || target is SharpTSArrayPrototype or SharpTSFunctionPrototype or SharpTSMath
            || BuiltInRegistry.Instance.HasInstanceMembers(target);
        if (!isKnownBuiltIn)
            return null;

        var value = target switch
        {
            SharpTSObjectNamespace objectNamespace => propertyKey == "prototype"
                ? interpreter.GetObjectPrototype()
                : objectNamespace.GetMember(propertyKey),
            SharpTSJSON json => json.GetMember(propertyKey) switch
            {
                BuiltInMethod method => method.Bind(json),
                var member => member,
            },
            SharpTSStringNamespace str => propertyKey == "prototype"
                ? interpreter.GetStringPrototype()
                : str.GetMember(propertyKey),
            SharpTSNumberNamespace num => propertyKey == "prototype"
                ? interpreter.GetNumberPrototype()
                : num.GetMember(propertyKey),
            SharpTSBooleanNamespace boolean => propertyKey == "prototype"
                ? interpreter.GetBooleanPrototype()
                : boolean.GetMember(propertyKey),
            SharpTSArrayGlobal array => propertyKey == "prototype"
                ? interpreter.GetArrayPrototype()
                : array.GetMember(propertyKey),
            _ => interpreter.GetProperty(target, propertyKey),
        };
        if (value is BuiltInMethod { IsConstant: true } constant)
            value = constant.CallBoxed(interpreter, []);
        else
            value = interpreter.LocalizeBuiltInValue(value);
        if (value is null or SharpTSUndefined)
            return null;

        bool isMethod = value is ISharpTSCallable;
        return DataDescriptor(
            value,
            writable: isMethod,
            enumerable: false,
            configurable: isMethod);
    }

    private static SharpTSPropertyDescriptor DataDescriptor(
        object? value,
        bool writable,
        bool enumerable,
        bool configurable) => new()
    {
        Value = value,
        HasValue = true,
        Writable = writable,
        HasWritable = true,
        Enumerable = enumerable,
        HasEnumerable = true,
        Configurable = configurable,
        HasConfigurable = true,
    };

    /// <summary>
    /// Returns ECMA-262 §17 spec descriptor for a callable's `name` or
    /// `length` introspection. Both are { writable: false, enumerable: false,
    /// configurable: true } data properties on built-in functions.
    /// </summary>
    private static SharpTSPropertyDescriptor GetCallableMetaDescriptor(ISharpTSCallable callable, string propertyKey)
    {
        var value = FunctionBuiltIns.GetMember(callable, propertyKey);
        return DataDescriptor(value, writable: false, enumerable: false, configurable: true);
    }

    /// <summary>
    /// Returns the complete descriptor for a Symbol-keyed property when the
    /// target tracks one. Plain objects preserve symbol descriptor attributes;
    /// legacy specialized runtime types retain their existing default shape.
    /// </summary>
    private static object? GetOwnPropertyDescriptorBySymbol(object target, SharpTSSymbol key, Interpreter? interpreter = null)
    {
        if (interpreter != null
            && interpreter.TryGetPromiseConstructorSymbolProperties(target, out var intrinsicProperties))
            return (object?)intrinsicProperties.GetOwnPropertyDescriptor(key)?.ToObject()
                ?? SharpTSUndefined.Instance;
        if (FunctionObjectProperties.TryGetStorage(target, interpreter, out var properties))
            return properties.GetOwnPropertyDescriptor(key) is { } ownDescriptor
                ? ownDescriptor.ToObject() : SharpTSUndefined.Instance;
        switch (target)
        {
            case SharpTSObjectNamespace objectNamespace when objectNamespace.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case ISharpTSOwnPropertyObject carrier when carrier.OwnProperties.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSClass klass when klass.GetOwnStaticSymbolPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSClassPrototype prototype when prototype.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSObject obj when obj.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case ISharpTSPrimitiveConstructor primitiveConstructor when primitiveConstructor.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSInstance inst when inst.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSArray array when array.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSArrayPrototype arrayPrototype when arrayPrototype.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSTypedArray typedArray when typedArray.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSDate date when date.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSMath math when math.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSStringPrototype stringPrototype
                when stringPrototype.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSNumberPrototype numberPrototype
                when numberPrototype.GetOwnSymbolPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSBooleanPrototype booleanPrototype
                when booleanPrototype.GetOwnSymbolPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSObjectPrototype objectPrototype
                when objectPrototype.GetOwnSymbolPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSJSON json when json.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSBigIntPrototype bigIntPrototype
                when bigIntPrototype.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            case SharpTSFunctionPrototype functionPrototype
                when functionPrototype.GetOwnPropertyDescriptor(key) is { } descriptor:
                return descriptor.ToObject();
            default:
                return SharpTSUndefined.Instance;
        }

    }

    /// <summary>
    /// Gets property descriptor for a compiled Dictionary<string, object?>.
    /// </summary>
    private static SharpTSPropertyDescriptor? GetDictionaryPropertyDescriptor(Dictionary<string, object?> dict, string propertyKey)
    {
        // First check PropertyDescriptorStore for explicitly defined descriptors
        var compiledDesc = PropertyDescriptorStore.GetPropertyDescriptor(dict, propertyKey);
        if (compiledDesc != null)
        {
            return new SharpTSPropertyDescriptor
            {
                Value = compiledDesc.Value,
                Get = compiledDesc.Getter as ISharpTSCallable,
                RawGet = compiledDesc.Getter,
                Set = compiledDesc.Setter as ISharpTSCallable,
                RawSet = compiledDesc.Setter,
                Writable = compiledDesc.Writable,
                Enumerable = compiledDesc.Enumerable,
                Configurable = compiledDesc.Configurable
            };
        }

        // Fall back to checking if property exists in dictionary (default data descriptor)
        if (dict.TryGetValue(propertyKey, out var value))
        {
            return new SharpTSPropertyDescriptor
            {
                Value = value,
                Writable = true,
                Enumerable = true,
                Configurable = true
            };
        }

        return null;
    }

    /// <summary>
    /// Object.defineProperties(obj, props) - defines new or modifies existing properties on an object.
    /// Iterates over all own enumerable properties of props and calls defineProperty for each.
    /// </summary>
    private static object? DefineProperties(Interpreter interpreter, List<object?> args)
    {
        var target = args[0];
        var props = args[1];

        if (target is null or SharpTSUndefined or string or bool
            or double or int or long or System.Numerics.BigInteger
            or SharpTSBigInt or SharpTSSymbol)
        {
            throw new ThrowException(new SharpTSTypeError(
                "Object.defineProperties called on non-object"));
        }

        if (props is null or SharpTSUndefined)
        {
            throw new Exception("TypeError: Cannot convert undefined or null to object");
        }

        // ToObject on non-null primitives. Boolean/number/bigint/symbol wrappers
        // have no enumerable own properties; the empty string used by the ES5
        // boundary cases likewise contributes no descriptors.
        if (props is bool or double or int or long or System.Numerics.BigInteger
            or SharpTSBigInt or SharpTSSymbol
            || props is string { Length: 0 })
        {
            return target;
        }

        if (props is SharpTSProxy proxySource)
        {
            var keys = proxySource.TrapOwnPropertyKeys(interpreter).ToList();
            List<KeyValuePair<object, object?>> proxyEntries = [];
            foreach (var key in keys)
            {
                if (key is null) continue;
                var descriptor = key is SharpTSSymbol symbol
                    ? proxySource.TrapGetOwnPropertyDescriptor(symbol, interpreter)
                    : proxySource.TrapGetOwnPropertyDescriptor((string)key, interpreter);
                if (descriptor is null or SharpTSUndefined
                    || !SharpTSPropertyDescriptor.FromAnyObject(descriptor).Enumerable)
                    continue;
                var value = key is SharpTSSymbol symbolKey
                    ? interpreter.GetSymbolPropertyValue(proxySource, symbolKey)
                    : proxySource.TrapGet((string)key, interpreter);
                proxyEntries.Add(new(key, ConvertDefinePropertiesDescriptor(interpreter, value)));
            }
            foreach (var entry in proxyEntries)
                DefineProperty(interpreter, [target, entry.Key, entry.Value]);
            return target;
        }

        if (props is SharpTSObjectNamespace namespaceSource)
        {
            var namespaceEntries = EnumerateObjectNamespaceOwnEnumerable(interpreter, namespaceSource)
                .Select(entry => new KeyValuePair<object, object?>(entry.Key,
                    ConvertDefinePropertiesDescriptor(interpreter, entry.Value))).ToList();
            foreach (var entry in namespaceEntries)
                DefineProperty(interpreter, [target, entry.Key, entry.Value]);
            return target;
        }

        var ownProperties = props switch
        {
            ISharpTSOwnPropertyObject ownSource => ownSource.OwnProperties,
            SharpTSObject ordinarySource => ordinarySource,
            _ => null
        };
        if (ownProperties != null)
        {
            var keys = ownProperties.OwnVisibleStringKeys().Cast<object>()
                .Concat(ownProperties.GetSymbolPropertyNames()).ToList();
            List<KeyValuePair<object, object?>> ownEntries = [];
            foreach (var key in keys)
            {
                var descriptor = key is SharpTSSymbol symbol
                    ? ownProperties.GetOwnPropertyDescriptor(symbol)
                    : ownProperties.GetOwnPropertyDescriptor((string)key);
                if (descriptor?.Enumerable != true) continue;
                var value = key is SharpTSSymbol symbolKey
                    ? interpreter.GetSymbolPropertyValue(props, symbolKey)
                    : interpreter.GetPropertyValue(props, (string)key);
                ownEntries.Add(new(key, ConvertDefinePropertiesDescriptor(interpreter, value)));
            }
            foreach (var entry in ownEntries)
                DefineProperty(interpreter, [target, entry.Key, entry.Value]);
            return target;
        }

        if (props is SharpTSClassPrototype prototypeSource)
        {
            List<KeyValuePair<object, object?>> prototypeEntries = [];
            foreach (var key in GetClassPrototypeOwnKeys(prototypeSource))
            {
                if (GetClassPrototypeOwnDescriptor(prototypeSource, key)?.Enumerable != true) continue;
                var value = key is SharpTSSymbol symbol
                    ? interpreter.GetSymbolPropertyValue(prototypeSource, symbol)
                    : interpreter.GetPropertyValue(prototypeSource, (string)key);
                prototypeEntries.Add(new(key, ConvertDefinePropertiesDescriptor(interpreter, value)));
            }
            foreach (var entry in prototypeEntries)
                DefineProperty(interpreter, [target, entry.Key, entry.Value]);
            return target;
        }

        // ECMA-262 §19.1.2.3 ObjectDefineProperties: snapshot own keys, then
        // check each live descriptor before reading and converting its value. The
        // carrier may be any object kind (function, array/arguments, Math,
        // Date, RegExp, JSON, …), and accessor reads bind `this` to that carrier.
        var sourceKeys = OwnStringKeysForDefineProperties(interpreter, props).ToList();
        List<KeyValuePair<string, object?>> entries = [];
        foreach (string key in sourceKeys)
        {
            // Interface-backed dictionaries expose ordinary enumerable data
            // entries; concrete Dictionary also has canonical PDS attributes.
            bool enumerable = props is IDictionary<string, object?> dictionary
                && props is not Dictionary<string, object?>
                ? dictionary.ContainsKey(key)
                : OwnPropertyDescriptorOf(interpreter, props, key)?.Enumerable == true;
            if (!enumerable) continue;
            entries.Add(new(key, ConvertDefinePropertiesDescriptor(interpreter,
                ReadDefinePropertiesValue(interpreter, props, key))));
        }

        foreach (var entry in entries)
        {
            DefineProperty(interpreter, [target, entry.Key, entry.Value]);
        }

        return target;
    }

    private static SharpTSObject ConvertDefinePropertiesDescriptor(Interpreter interpreter, object? value)
    {
        if (!RuntimeValue.FromBoxed(value).IsObject)
            throw new ThrowException(new SharpTSTypeError("Property description must be an object"));
        return ToPartialDescriptorObject(ToPropertyDescriptor(interpreter, value!));
    }

    // DefineProperties converts each descriptor before reading the next key,
    // but applies none until conversion succeeds for the entire key snapshot.
    // Retain omitted fields when handing the converted record to DefineProperty.
    internal static SharpTSObject ToPartialDescriptorObject(
        SharpTSPropertyDescriptor descriptor, bool nullPrototype = true)
    {
        var result = new SharpTSObject([])
        {
            PreserveCallableValueIdentity = true,
            IsNullPrototype = nullPrototype,
        };
        if (descriptor.HasValue) result.SetProperty("value", descriptor.Value);
        if (descriptor.HasWritable) result.SetProperty("writable", descriptor.Writable);
        if (descriptor.HasGet) result.SetProperty("get", descriptor.RawGet ?? SharpTSUndefined.Instance);
        if (descriptor.HasSet) result.SetProperty("set", descriptor.RawSet ?? SharpTSUndefined.Instance);
        if (descriptor.HasEnumerable) result.SetProperty("enumerable", descriptor.Enumerable);
        if (descriptor.HasConfigurable) result.SetProperty("configurable", descriptor.Configurable);
        return result;
    }

    private static IEnumerable<string> OwnStringKeysForDefineProperties(Interpreter interpreter, object props)
        => props switch
        {
            ISharpTSOwnPropertyObject carrier => carrier.OwnProperties.OwnVisibleStringKeys(),
            SharpTSObject obj => obj.OwnVisibleStringKeys(),
            SharpTSArray array => array.OwnStringKeys(),
            SharpTSInstance instance => instance.GetFieldNames(),
            IDictionary<string, object?> dict => dict.Keys,
            SharpTSMath math => math.OwnStringKeys(),
            SharpTSJSON json => json.OwnStringKeys(),
            SharpTSDate date => date.OwnStringKeys(),
            SharpTSRegExp regex => regex.OwnStringKeys(),
            SharpTSError error => error.OwnStringKeys(),
            SharpTSFunction function => function.OwnPropertyStorage.OwnVisibleStringKeys(),
            ISharpTSFunctionObject function => FunctionObjectProperties.GetProperties(function, interpreter).OwnVisibleStringKeys(),
            SharpTSArrowFunction arrow => arrow.OwnPropertyStorage.OwnVisibleStringKeys(),
            ISharpTSCallable => [],
            _ => throw new ThrowException(new SharpTSTypeError(
                "Property descriptions must be an object")),
        };

    private static object? ReadDefinePropertiesValue(
        Interpreter interpreter,
        object carrier,
        string key)
    {
        SharpTSPropertyDescriptor? descriptor = carrier switch
        {
            ISharpTSOwnPropertyObject ownCarrier => ownCarrier.OwnProperties.GetOwnPropertyDescriptor(key),
            SharpTSObject obj => obj.GetOwnPropertyDescriptor(key),
            SharpTSArray array => array.GetOwnPropertyDescriptor(key),
            SharpTSInstance instance => instance.GetOwnPropertyDescriptor(key),
            SharpTSMath math => math.GetOwnPropertyDescriptor(key),
            SharpTSJSON json => json.GetOwnPropertyDescriptor(key),
            SharpTSDate date => date.GetOwnPropertyDescriptor(key),
            SharpTSRegExp regex => regex.GetOwnPropertyDescriptor(key),
            SharpTSError error => error.GetOwnPropertyDescriptor(key),
            SharpTSFunction function => function.GetOwnPropertyDescriptor(key),
            ISharpTSFunctionObject function => FunctionObjectProperties.GetProperties(function, interpreter).GetOwnPropertyDescriptor(key),
            SharpTSArrowFunction arrow => arrow.GetOwnPropertyDescriptor(key),
            _ => null,
        };

        if (descriptor is { HasGet: true })
        {
            return descriptor.Get is { } getter
                ? FunctionBuiltIns.CallWithThis(interpreter, getter, carrier, [])
                : SharpTSUndefined.Instance;
        }

        return interpreter.GetProperty(carrier, key);
    }

    /// <summary>
    /// Object.getOwnPropertyDescriptors(obj) - returns all own property descriptors.
    /// Returns an object whose keys are the property names and values are the corresponding descriptors.
    /// </summary>
    private static object? GetOwnPropertyDescriptors(Interpreter interpreter, List<object?> args)
    {
        var target = args[0];

        if (target is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                "Object.getOwnPropertyDescriptors called on null or undefined"));

        var result = new SharpTSObject([]);
        foreach (var key in SnapshotOwnKeys(interpreter, target))
        {
            var descriptor = GetOwnPropertyDescriptor(interpreter, [target, key]);
            if (descriptor is not (null or SharpTSUndefined))
            {
                if (key is SharpTSSymbol symbol)
                    result.SetBySymbol(symbol, descriptor);
                else
                    result.SetProperty((string)key!, descriptor);
            }
        }
        return result;
    }

    // Snapshot keys once, but check each descriptor only as its turn arrives.
    // A preceding getter or iterator factory can delete or hide a later key.
    internal static IEnumerable<object> EnumerableOwnKeysIncludingSymbols(Interpreter interpreter, object target)
    {
        foreach (var key in SnapshotOwnKeys(interpreter, target))
        {
            bool enumerable = target is SharpTSObject obj
                ? key is SharpTSSymbol symbol
                    ? obj.IsOwnEnumerableProperty(symbol)
                    : obj.IsOwnEnumerableProperty((string)key!)
                : GetOwnPropertyDescriptor(interpreter, [target, key]) is { } descriptor
                    && descriptor is not SharpTSUndefined
                    && RuntimeTypes.IsTruthy(interpreter.GetPropertyValue(descriptor, "enumerable"));
            if (enumerable) yield return key!;
        }
    }

    private static List<object?> SnapshotOwnKeys(Interpreter interpreter, object target)
    {
        // [[OwnPropertyKeys]] order: strings (including non-enumerable ones)
        // followed by symbols, each in the order supplied by the target.
        List<object?> keys = FunctionObjectProperties.TryGetStorage(target, interpreter, out var properties)
            ? properties.OwnVisibleStringKeys().Cast<object?>()
                .Concat(properties.GetSymbolPropertyNames().Cast<object?>()).ToList()
            : target switch
        {
            ISharpTSOwnPropertyObject carrier => carrier.OwnProperties.OwnVisibleStringKeys().Cast<object?>()
                .Concat(carrier.OwnProperties.GetSymbolPropertyNames().Cast<object?>()).ToList(),
            SharpTSObjectNamespace objectNamespace => objectNamespace.OwnPropertyKeys().Cast<object?>().ToList(),
            SharpTSObjectPrototype objectPrototype => objectPrototype.OwnStringKeys().Cast<object?>()
                .Concat(objectPrototype.GetSymbolPropertyNames()).ToList(),
            SharpTSArrayPrototype arrayPrototype => GetArrayPrototypeOwnKeys(arrayPrototype),
            SharpTSObject obj => GetAllOwnPropertyNames(obj).Cast<object?>()
                .Concat(obj.GetSymbolPropertyNames().Cast<object?>()).ToList(),
            SharpTSArrayGlobal arrayGlobal => arrayGlobal.OwnStringKeys().Cast<object?>().ToList(),
            ISharpTSPrimitiveConstructor primitiveConstructor => primitiveConstructor.OwnStringKeys().Cast<object?>()
                .Concat(primitiveConstructor.GetSymbolPropertyNames().Cast<object?>()).ToList(),
            SharpTSFunctionPrototype functionPrototype => ((SharpTSArray)GetOwnPropertyNames(interpreter, [target])!)
                .Concat(functionPrototype.GetSymbolPropertyNames().Cast<object?>()).ToList(),
            SharpTSClassPrototype prototype => prototype.OwnStringKeys().Cast<object?>()
                .Concat(prototype.GetSymbolPropertyNames()).ToList(),
            SharpTSClass klass => klass.OwnStaticStringKeys().Cast<object?>()
                .Concat(klass.OwnStaticSymbolKeys()).ToList(),
            SharpTSInstance inst => inst.GetFieldNames().Cast<object?>()
                .Concat(inst.GetSymbolPropertyNames()).ToList(),
            SharpTSTypedArray typedArray => typedArray.OwnStringKeys().Cast<object?>()
                .Concat(typedArray.GetSymbolPropertyNames()).ToList(),
            SharpTSArray arr => arr.OwnStringKeys().Cast<object?>()
                .Concat(arr.GetSymbolPropertyNames()).ToList(),
            SharpTSMath math => math.OwnStringKeys().Cast<object?>()
                .Concat(math.GetSymbolPropertyNames().Cast<object?>()).ToList(),
            SharpTSDate date => date.OwnStringKeys().Cast<object?>()
                .Concat(date.GetSymbolPropertyNames().Cast<object?>()).ToList(),
            SharpTSJSON json => json.OwnStringKeys().Cast<object?>()
                .Concat(json.GetSymbolPropertyNames().Cast<object?>()).ToList(),
            SharpTSRegExp regex => regex.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSProxy proxy => proxy.TrapOwnPropertyKeys(interpreter),
            SharpTSStringPrototype stringPrototype => stringPrototype.OwnStringKeys().Cast<object?>()
                .Concat(stringPrototype.GetSymbolPropertyNames()).ToList(),
            SharpTSNumberPrototype numberPrototype => numberPrototype.OwnStringKeys().Cast<object?>()
                .Concat(numberPrototype.GetSymbolPropertyNames().Cast<object?>()).ToList(),
            SharpTSBooleanPrototype booleanPrototype => booleanPrototype.OwnStringKeys().Cast<object?>()
                .Concat(booleanPrototype.GetSymbolPropertyNames().Cast<object?>()).ToList(),
            Dictionary<string, object?> dict => dict.Keys.Cast<object?>().ToList(),
            _ => []
        };

        if (interpreter.TryGetPromiseConstructorSymbolProperties(target, out var intrinsicProperties))
            keys.AddRange(intrinsicProperties.GetSymbolPropertyNames());
        return keys;
    }

    private static List<object?> GetArrayPrototypeOwnKeys(SharpTSArrayPrototype prototype)
        => prototype.OwnStringKeys().Cast<object?>().Concat(prototype.GetSymbolPropertyNames()).ToList();

    /// <summary>
    /// Gets all own property names from a SharpTSObject, including accessor-only properties.
    /// </summary>
    private static List<string> GetAllOwnPropertyNames(SharpTSObject obj)
        => obj.OwnVisibleStringKeys().ToList();

    /// <summary>
    /// Object.getOwnPropertyNames(obj) - returns an array of all own property names (including non-enumerable).
    /// </summary>
    internal static object? GetOwnPropertyNames(Interpreter interpreter, List<object?> args)
    {
        var target = args[0];

        if (target is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                "Object.getOwnPropertyNames called on null or undefined"));

        if (target is SharpTSBuiltInConstructor constructor
            && interpreter.TryGetBuiltInConstructorOwnStringKeys(constructor, out var constructorNames))
            return new SharpTSArray(constructorNames.Cast<object?>().ToList());

        List<object?> names = FunctionObjectProperties.TryGetStorage(target, interpreter, out var properties)
            ? properties.OwnVisibleStringKeys().Cast<object?>().ToList()
            : target switch
        {
            ISharpTSOwnPropertyObject carrier => carrier.OwnProperties.OwnVisibleStringKeys().Cast<object?>().ToList(),
            SharpTSObjectNamespace objectNamespace => objectNamespace.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSObjectPrototype objectPrototype => objectPrototype.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSArrayPrototype arrayPrototype => arrayPrototype.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSArrayGlobal arrayGlobal => arrayGlobal.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSObject obj => GetOwnPropertyNamesFromObject(obj),
            SharpTSGlobalThis globalObject => globalObject.OwnStringKeys().Cast<object?>().ToList(),
            ISharpTSPrimitiveConstructor primitiveConstructor => primitiveConstructor.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSFunctionPrototype functionPrototype => functionPrototype.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSStringPrototype stringPrototype => stringPrototype.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSNumberPrototype numberPrototype => numberPrototype.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSBooleanPrototype booleanPrototype => booleanPrototype.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSClassPrototype prototype => prototype.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSClass klass => klass.OwnStaticStringKeys().Cast<object?>().ToList(),
            SharpTSProxy proxy => proxy.TrapOwnPropertyKeys(interpreter)
                .OfType<string>().Cast<object?>().ToList(),
            SharpTSInstance inst => inst.GetFieldNames().Select(k => (object?)k).ToList(),
            SharpTSTypedArray typedArray => typedArray.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSArray arr => arr.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSMath math => math.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSJSON json => json.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSDate date => date.OwnStringKeys().Cast<object?>().ToList(),
            SharpTSError error => error.OwnPropertyNames.Select(k => (object?)k).ToList(),
            IBuiltInFunctionMetadata metadata => new[] { "length", "name" }
                .Where(metadata.HasMetadataProperty)
                .Select(k => (object?)k)
                .ToList(),
            Dictionary<string, object?> dict => dict.Keys.Select(k => (object?)k).ToList(),
            _ => []
        };

        return new SharpTSArray(names);
    }

    /// <summary>
    /// Gets all own property names from a SharpTSObject (including accessor properties).
    /// </summary>
    private static List<object?> GetOwnPropertyNamesFromObject(SharpTSObject obj)
        => obj.OwnVisibleStringKeys()
            .Select(k => (object?)k)
            .ToList();

    /// <summary>
    /// Creates a new object with all properties from source except those in excludeKeys.
    /// Used for object rest patterns: const { x, ...rest } = obj;
    /// </summary>
    internal static SharpTSObject ObjectRest(
        Interpreter interpreter, object? source, IEnumerable<object?> excludeKeys)
    {
        if (source is SharpTSProxy proxy)
        {
            var excludedProxyKeys = excludeKeys.Select(interpreter.ToPropertyKey).ToHashSet();
            var proxyRest = new SharpTSObject([]);
            foreach (var key in proxy.TrapOwnPropertyKeys(interpreter))
            {
                if (key is null || excludedProxyKeys.Contains(key)) continue;
                var descriptor = key is SharpTSSymbol symbolKey
                    ? proxy.TrapGetOwnPropertyDescriptor(symbolKey, interpreter)
                    : proxy.TrapGetOwnPropertyDescriptor((string)key, interpreter);
                if (descriptor is null or SharpTSUndefined || !Compilation.RuntimeTypes.IsTruthy(
                        interpreter.GetProperty(descriptor, "enumerable"))) continue;
                if (key is SharpTSSymbol symbol)
                    proxyRest.SetBySymbol(symbol, interpreter.GetSymbolPropertyValue(proxy, symbol));
                else
                    proxyRest.SetProperty((string)key, proxy.TrapGet((string)key, interpreter));
            }
            return proxyRest;
        }
        if (source is SharpTSObjectNamespace objectNamespace)
        {
            var excludedNamespaceKeys = excludeKeys.Select(interpreter.ToPropertyKey).ToHashSet();
            var namespaceRest = new SharpTSObject([]);
            foreach (var entry in EnumerateObjectNamespaceOwnEnumerable(interpreter, objectNamespace, excludedNamespaceKeys))
                if (entry.Key is SharpTSSymbol symbol)
                    namespaceRest.SetBySymbol(symbol, entry.Value);
                else
                    namespaceRest.SetProperty((string)entry.Key, entry.Value);
            return namespaceRest;
        }
        if (source is SharpTSClass klass)
        {
            var excludedClassKeys = excludeKeys.Select(interpreter.ToPropertyKey).ToHashSet();
            var classRest = new SharpTSObject([]);
            foreach (var key in GetClassConstructorOwnKeys(klass))
            {
                if (excludedClassKeys.Contains(key)) continue;
                var descriptor = key is SharpTSSymbol symbolKey
                    ? klass.GetOwnStaticSymbolPropertyDescriptor(symbolKey)
                    : klass.GetOwnStaticPropertyDescriptor((string)key);
                if (descriptor?.Enumerable != true) continue;
                if (key is SharpTSSymbol symbol)
                    classRest.SetBySymbol(symbol, interpreter.GetSymbolPropertyValue(klass, symbol));
                else
                    classRest.SetProperty((string)key, interpreter.GetPropertyValue(klass, (string)key));
            }
            return classRest;
        }
        if (source is SharpTSClassPrototype prototype)
        {
            var excludedPrototypeKeys = excludeKeys.Select(interpreter.ToPropertyKey).ToHashSet();
            var prototypeRest = new SharpTSObject([]);
            foreach (var key in GetClassPrototypeOwnKeys(prototype))
            {
                if (excludedPrototypeKeys.Contains(key)) continue;
                if (GetClassPrototypeOwnDescriptor(prototype, key)?.Enumerable != true) continue;
                if (key is SharpTSSymbol symbol)
                    prototypeRest.SetBySymbol(symbol, interpreter.GetSymbolPropertyValue(prototype, symbol));
                else
                    prototypeRest.SetProperty((string)key, interpreter.GetPropertyValue(prototype, (string)key));
            }
            return prototypeRest;
        }

        if (source is SharpTSInstance instance)
        {
            var excludedInstanceKeys = excludeKeys.Select(interpreter.ToPropertyKey).ToHashSet();
            var instanceRest = new SharpTSObject([]);
            foreach (var entry in EnumerateInstanceOwnEnumerable(interpreter, instance, excludedInstanceKeys))
                if (entry.Key is SharpTSSymbol symbol)
                    instanceRest.SetBySymbol(symbol, entry.Value);
                else
                    instanceRest.SetProperty((string)entry.Key, entry.Value);
            return instanceRest;
        }

        var properties = source switch
        {
            ISharpTSOwnPropertyObject carrier => carrier.OwnProperties,
            SharpTSObject ordinary => ordinary,
            _ => null
        };
        if (properties is null)
            return ObjectRest(source, excludeKeys);

        var excluded = excludeKeys.Select(interpreter.ToPropertyKey).ToHashSet();
        var result = new SharpTSObject([]);
        var keys = properties.OwnVisibleStringKeys().Cast<object>()
            .Concat(properties.GetSymbolPropertyNames()).ToList();
        foreach (var key in keys)
        {
            if (excluded.Contains(key)) continue;
            if (key is SharpTSSymbol symbol)
            {
                if (properties.GetOwnPropertyDescriptor(symbol) is { Enumerable: true })
                    result.SetBySymbol(symbol, interpreter.GetSymbolPropertyValue(source!, symbol));
            }
            else if (properties.GetOwnPropertyDescriptor((string)key) is { Enumerable: true })
                result.SetProperty((string)key, interpreter.GetPropertyValue(source, (string)key));
        }
        return result;
    }

    internal static IEnumerable<KeyValuePair<object, object?>> EnumerateInstanceOwnEnumerable(
        Interpreter interpreter, SharpTSInstance instance, HashSet<object>? excluded = null)
    {
        // Snapshot both key categories before any getter runs. Recheck each
        // descriptor in case an earlier read changed or removed the property.
        var keys = instance.GetFieldNames().Cast<object>().Concat(instance.GetSymbolPropertyNames()).ToList();
        foreach (var key in keys)
        {
            if (excluded?.Contains(key) == true) continue;
            if (key is SharpTSSymbol symbol)
            {
                if (instance.GetOwnPropertyDescriptor(symbol)?.Enumerable == true)
                    yield return new(key, interpreter.GetSymbolPropertyValue(instance, symbol));
            }
            else if (instance.GetOwnPropertyDescriptor((string)key)?.Enumerable == true)
                yield return new(key, interpreter.GetPropertyValue(instance, (string)key));
        }
    }

    /// <summary>Copies data fields for callers without an interpreter context.</summary>
    public static SharpTSObject ObjectRest(object? source, IEnumerable<object?> excludeKeys)
    {
        HashSet<string> excludeSet = new(excludeKeys.Where(k => k != null).Select(k => k!.ToString()!));
        Dictionary<string, object?> result = [];

        if (source is SharpTSObject obj)
        {
            foreach (var key in obj.Fields.Keys)
            {
                if (!excludeSet.Contains(key))
                    result[key] = obj.Fields[key];
            }
        }
        else if (source is SharpTSInstance inst)
        {
            foreach (var key in inst.GetFieldNames())
            {
                if (!excludeSet.Contains(key))
                    result[key] = inst.GetRawField(key);
            }
        }

        return new SharpTSObject(result);
    }

    /// <summary>
    /// Object.create(proto, propertiesObject?) - creates a new object with the specified prototype.
    /// Since SharpTS doesn't have a true prototype chain, this copies properties from proto
    /// to simulate inheritance.
    /// </summary>
    private static object? Create(Interpreter interpreter, List<object?> args)
    {
        var proto = args[0];
        var propertiesObject = args.Count > 1 ? args[1] : null;

        // ECMA-262 §20.1.2.2 step 1: if Type(O) is neither Object nor Null,
        // throw TypeError. Object.create(undefined/number/string/bool/symbol/…)
        // throws; only a real object or null is a valid prototype. (Mirrors the
        // compiled-mode $Runtime.ObjectCreate guard.) Thrown as a real
        // SharpTSTypeError so guest `assert.throws(TypeError, …)` / `instanceof`
        // see a TypeError instance, not a bare string.
        if (proto is SharpTSUndefined or double or int or long or bool or string
            or System.Numerics.BigInteger or SharpTSSymbol)
            throw new Runtime.Exceptions.ThrowException(
                new SharpTSTypeError("Object prototype may only be an Object or null"));

        // ECMA-262 §20.1.2.2 step 2: Let obj be OrdinaryObjectCreate(O).
        // OrdinaryObjectCreate creates a FRESH object whose [[Prototype]] is
        // O — it does NOT copy O's own properties. Inherited properties are
        // reached via prototype-chain walk at property-access time.
        // The internal Prototype slot is independent of any own __proto__
        // data property; the inherited accessor reads that slot.
        var result = new SharpTSObject([]);
        result.Prototype = proto;
        // Object.create(null) → a null-prototype object that inherits nothing
        // (not even Object.prototype's methods). Distinguishes it from an
        // ordinary object, whose Prototype is also null by default. (undefined
        // is rejected by the Object-or-Null guard above, so only null reaches here.)
        if (proto is null)
            result.IsNullPrototype = true;

        // Object.create's second argument uses the same
        // ObjectDefineProperties algorithm as Object.defineProperties. Reusing
        // it preserves abrupt completion for invalid descriptor values such as
        // an explicit undefined instead of silently treating them as empty
        // descriptors.
        if (args.Count > 1 && propertiesObject is not SharpTSUndefined)
        {
            DefineProperties(interpreter, [result, propertiesObject]);
        }

        return result;
    }

    /// <summary>
    /// Reads enumerable/configurable first, using HasProperty/Get and ToBoolean
    /// for each present field. Presence is recorded independently of its value.
    /// </summary>
    private static void ApplyEnumerableAndConfigurable(SharpTSPropertyDescriptor descriptor, object? descObj, Interpreter interpreter)
    {
        if (descObj is null) return;
        if (interpreter.TryGetDescriptorField(descObj, "enumerable", out var e))
        {
            descriptor.HasEnumerable = true;
            descriptor.Enumerable = Compilation.RuntimeTypes.IsTruthy(e);
        }
        if (interpreter.TryGetDescriptorField(descObj, "configurable", out var c))
        {
            descriptor.HasConfigurable = true;
            descriptor.Configurable = Compilation.RuntimeTypes.IsTruthy(c);
        }
    }

    /// <summary>
    /// Reads value/writable/get/set next, in that order, using HasProperty/Get
    /// and immediate accessor-callability validation. An inherited setter-only
    /// <c>value</c> counts as a data descriptor whose value reads <c>undefined</c>,
    /// which <see cref="Interpreter.HasProperty"/> detects even though Get yields
    /// undefined for it.
    /// </summary>
    private static void ApplyDataAndAccessorFields(SharpTSPropertyDescriptor descriptor, object? descObj, Interpreter interpreter)
    {
        if (descObj is null) return;
        // TryGetDescriptorField applies Get semantics with correct presence AND
        // own-accessor shadowing (an own setter-only `value` shadows an inherited
        // getter, yielding undefined) — plain Get would walk past it (#801).
        if (interpreter.TryGetDescriptorField(descObj, "value", out var v))
        {
            descriptor.Value = v;
            descriptor.HasValue = true;
        }
        if (interpreter.TryGetDescriptorField(descObj, "writable", out var w))
        {
            descriptor.HasWritable = true;
            descriptor.Writable = Compilation.RuntimeTypes.IsTruthy(w);
        }
        if (interpreter.TryGetDescriptorField(descObj, "get", out var g))
        {
            descriptor.HasGet = true;
            descriptor.RawGet = g;
            descriptor.Get = g switch
            {
                SharpTSUndefined => null,
                ISharpTSCallable callable => callable,
                _ => throw new ThrowException(
                    new SharpTSTypeError("Getter must be a function or undefined")),
            };
        }
        if (interpreter.TryGetDescriptorField(descObj, "set", out var s))
        {
            descriptor.HasSet = true;
            descriptor.RawSet = s;
            descriptor.Set = s switch
            {
                SharpTSUndefined => null,
                ISharpTSCallable callable => callable,
                _ => throw new ThrowException(
                    new SharpTSTypeError("Setter must be a function or undefined")),
            };
        }

        // Descriptor fields are ordinary data properties. Reading a callable
        // from `desc.value` / `desc.get` / `desc.set` must return that exact
        // function object; receiver binding belongs to a subsequent call, not
        // the property read. Remember this on interpreter record objects after
        // extraction so identity checks remain stable.
        if (descObj is SharpTSObject identityObject)
        {
            if (descriptor.HasValue && descriptor.Value is ISharpTSCallable)
                identityObject.PreserveCallableValueIdentityFor("value");
            if (descriptor.HasGet && descriptor.Get is not null)
                identityObject.PreserveCallableValueIdentityFor("get");
            if (descriptor.HasSet && descriptor.Set is not null)
                identityObject.PreserveCallableValueIdentityFor("set");
        }
    }

    /// <summary>
    /// ECMA-262 §6.2.5.5 ToPropertyDescriptor rejects descriptors that combine
    /// accessor fields with data-property fields.
    /// </summary>
    private static void ValidatePropertyDescriptor(SharpTSPropertyDescriptor descriptor)
    {
        if ((descriptor.HasGet || descriptor.HasSet) &&
            (descriptor.HasValue || descriptor.HasWritable))
        {
            throw new ThrowException(
                new SharpTSTypeError("Invalid property descriptor: cannot specify accessors and a value or writable attribute"));
        }
    }

    /// <summary>
    /// ECMA-262 §10.1.6.3 ValidateAndApplyPropertyDescriptor: when redefining an
    /// EXISTING own property, attributes the descriptor omits are preserved from
    /// the current property rather than reset to false (<see cref="SharpTSPropertyDescriptor"/>
    /// defaults absent booleans to false, and <see cref="ApplyEnumerableAndConfigurable"/> and <see cref="ApplyDataAndAccessorFields"/> only
    /// sets the ones actually present). Without this,
    /// <c>Object.defineProperty(o, "a", { writable:false })</c> on an enumerable data
    /// property <c>a</c> wrongly clears its enumerable flag, dropping it from
    /// Object.keys/values/entries/for-in (#475). Scoped to plain objects
    /// (<see cref="SharpTSObject"/>) — the surface affected by #475's enumerability
    /// changes; instances/arrays/dicts keep their existing behavior.
    /// </summary>
    internal static void PreserveOmittedAttributes(
        object? target, string propertyKey, SharpTSPropertyDescriptor descriptor, object? descObj, Interpreter interpreter)
    {
        if (target is not SharpTSObject obj || descObj is null) return;
        // Only a plain object/dictionary descriptor; exotic descriptors keep prior behavior.
        if (descObj is not (SharpTSObject or Dictionary<string, object?>)) return;
        bool exists = obj.Fields.ContainsKey(propertyKey) || obj.AccessorPropertyNames.Contains(propertyKey);
        if (!exists) return; // a brand-new property defaults omitted attributes to false (spec)
        var existing = obj.GetPropertyFlags(propertyKey);
        // Attribute presence is read via interpreter.GetProperty, which walks the
        // prototype chain (matching ECMA-262 ToPropertyDescriptor), so an inherited
        // attribute is correctly treated as specified rather than preserved.
        if (!DescriptorSpecifies(descObj, "writable", interpreter)) descriptor.Writable = existing.Writable;
        if (!DescriptorSpecifies(descObj, "enumerable", interpreter)) descriptor.Enumerable = existing.Enumerable;
        if (!DescriptorSpecifies(descObj, "configurable", interpreter)) descriptor.Configurable = existing.Configurable;
    }

    /// <summary>
    /// True when the source descriptor object provides <paramref name="attr"/> —
    /// own or inherited, including setter-only accessors (ECMA-262 §7.3.11
    /// HasProperty semantics), so an inherited attribute is treated as specified
    /// rather than preserved (#801).
    /// </summary>
    private static bool DescriptorSpecifies(object? descObj, string attr, Interpreter interpreter)
        => interpreter.HasProperty(descObj, attr);

    /// <summary>
    /// Object.preventExtensions(obj) - prevents new properties from being added to an object.
    /// Unlike freeze/seal, existing properties can still be modified and deleted.
    /// </summary>
    private static object? PreventExtensions(Interpreter interpreter, List<object?> args)
    {
        if (TryPreventExtensionsOwnedPrototype(args[0])) return args[0];
        if (interpreter.TryGetPromiseConstructorSymbolProperties(args[0], out var intrinsicProperties))
            intrinsicProperties.PreventExtensions();
        if (args[0] is SharpTSProxy proxy)
        {
            if (!proxy.TrapPreventExtensions(interpreter))
                throw new ThrowException(new SharpTSTypeError(
                    "Proxy preventExtensions trap returned false"));
            return proxy;
        }
        switch (args[0])
        {
            case ISharpTSOwnPropertyObject carrier:
                carrier.OwnProperties.PreventExtensions();
                return carrier;
            case SharpTSObjectNamespace objectNamespace:
                objectNamespace.PreventExtensions(interpreter);
                PropertyDescriptorStore.PreventExtensions(objectNamespace);
                return objectNamespace;
            case SharpTSObject obj:
                obj.PreventExtensions();
                return obj;
            case SharpTSInstance inst:
                inst.PreventExtensions();
                return inst;
            case SharpTSArray arr:
                arr.PreventExtensions();
                return arr;
            case SharpTSFunction function:
                function.PreventExtensions();
                return function;
            case ISharpTSFunctionObject function:
                FunctionObjectProperties.GetProperties(function, interpreter).PreventExtensions();
                return function;
            case BoundFunction bound:
                bound.PreventExtensions();
                return bound;
            case SharpTSArrowFunction arrow:
                arrow.PreventExtensions();
                return arrow;
            case SharpTSRegExp regex:
                regex.PreventExtensions();
                return regex;
            case SharpTSDate date:
                date.PreventExtensions();
                return date;
            case SharpTSFunctionPrototype functionPrototype:
                functionPrototype.PreventExtensionsOwnProperties();
                return functionPrototype;
            case SharpTSObjectPrototype objectPrototype:
                objectPrototype.PreventExtensionsOwnProperties();
                return objectPrototype;
            case ISharpTSCallable callable:
                PropertyDescriptorStore.PreventExtensions(callable);
                return callable;
            case Dictionary<string, object?> dict:
                PropertyDescriptorStore.PreventExtensions(dict);
                return dict;
            case System.Collections.IDictionary idict:
                PropertyDescriptorStore.PreventExtensions(idict);
                return idict;
            default:
                // Non-objects are returned unchanged (JavaScript behavior)
                return args[0];
        }
    }

    internal static bool TryPreventExtensionsOwnedPrototype(object? target)
    {
        switch (target)
        {
            case SharpTSStringPrototype prototype:
                prototype.PreventExtensionsOwnProperties();
                break;
            case SharpTSNumberPrototype prototype:
                prototype.PreventExtensionsOwnProperties();
                break;
            case SharpTSBooleanPrototype prototype:
                prototype.PreventExtensionsOwnProperties();
                break;
            case SharpTSArrayPrototype prototype:
                prototype.PreventExtensionsOwnProperties();
                break;
            default:
                return false;
        }
        PropertyDescriptorStore.PreventExtensions(target);
        return true;
    }

    internal static bool PreventExtensionsTarget(Interpreter interpreter, object target)
    {
        if (TryPreventExtensionsOwnedPrototype(target)) return true;
        if (interpreter.TryGetPromiseConstructorSymbolProperties(target, out var intrinsicProperties))
            intrinsicProperties.PreventExtensions();
        switch (target)
        {
            case ISharpTSOwnPropertyObject carrier:
                carrier.OwnProperties.PreventExtensions();
                return true;
            case SharpTSObjectNamespace objectNamespace:
                objectNamespace.PreventExtensions(interpreter);
                PropertyDescriptorStore.PreventExtensions(objectNamespace);
                return true;
            case SharpTSProxy proxy:
                return proxy.TrapPreventExtensions(interpreter);
            case SharpTSObject obj:
                obj.PreventExtensions();
                return true;
            case SharpTSInstance instance:
                instance.PreventExtensions();
                return true;
            case SharpTSArray array:
                array.PreventExtensions();
                return true;
            case SharpTSRegExp regex:
                regex.PreventExtensions();
                return true;
            case SharpTSFunction function:
                function.PreventExtensions();
                return true;
            case ISharpTSFunctionObject function:
                FunctionObjectProperties.GetProperties(function, interpreter).PreventExtensions();
                return true;
            case BoundFunction bound:
                bound.PreventExtensions();
                return true;
            case SharpTSArrowFunction arrow:
                arrow.PreventExtensions();
                return true;
            case SharpTSFunctionPrototype functionPrototype:
                functionPrototype.PreventExtensionsOwnProperties();
                PropertyDescriptorStore.PreventExtensions(functionPrototype);
                return true;
            case SharpTSObjectPrototype objectPrototype:
                objectPrototype.PreventExtensionsOwnProperties();
                PropertyDescriptorStore.PreventExtensions(objectPrototype);
                return true;
            case ISharpTSCallable callable:
                PropertyDescriptorStore.PreventExtensions(callable);
                return true;
            case Dictionary<string, object?> dictionary:
                PropertyDescriptorStore.PreventExtensions(dictionary);
                return true;
            case System.Collections.IDictionary dictionary:
                PropertyDescriptorStore.PreventExtensions(dictionary);
                return true;
            default:
                PropertyDescriptorStore.PreventExtensions(target);
                return true;
        }
    }

    /// <summary>
    /// Object.isExtensible(obj) - returns whether new properties can be added to an object.
    /// </summary>
    private static object? IsExtensibleMethod(Interpreter interpreter, List<object?> args)
    {
        if (interpreter.TryGetPromiseConstructorSymbolProperties(args[0], out var intrinsicProperties))
            return intrinsicProperties.IsExtensible;
        return args[0] switch
        {
            ISharpTSOwnPropertyObject carrier => carrier.OwnProperties.IsExtensible,
            SharpTSProxy proxy => proxy.TrapIsExtensible(interpreter),
            SharpTSObject obj => obj.IsExtensible,
            SharpTSInstance inst => inst.IsExtensible,
            SharpTSArray arr => arr.IsExtensible,
            SharpTSFunction function => function.IsExtensible,
            ISharpTSFunctionObject function => FunctionObjectProperties.GetProperties(function, interpreter).IsExtensible,
            BoundFunction bound => bound.OwnPropertyStorage.IsExtensible,
            SharpTSArrowFunction arrow => arrow.IsExtensible,
            SharpTSRegExp regex => regex.IsExtensible,
            SharpTSDate date => date.IsExtensible,
            ISharpTSCallable callable => PropertyDescriptorStore.IsExtensible(callable),
            Dictionary<string, object?> dict => PropertyDescriptorStore.IsExtensible(dict),
            System.Collections.IDictionary idict => PropertyDescriptorStore.IsExtensible(idict),
            // Primitives are not extensible
            _ => false
        };
    }

    /// <summary>
    /// Object.getOwnPropertySymbols(obj) - returns an array of symbol-keyed properties.
    /// </summary>
    private static object? GetOwnPropertySymbols(Interpreter interpreter, List<object?> args)
    {
        if (args[0] is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                "Object.getOwnPropertySymbols called on null or undefined"));

        if (interpreter.TryGetPromiseConstructorSymbolProperties(args[0], out var intrinsicProperties))
            return new SharpTSArray(intrinsicProperties.GetSymbolPropertyNames().Cast<object?>().ToList());

        List<object?> symbols = FunctionObjectProperties.TryGetStorage(args[0], interpreter, out var properties)
            ? properties.GetSymbolPropertyNames().Cast<object?>().ToList()
            : args[0] switch
        {
            ISharpTSOwnPropertyObject carrier => carrier.OwnProperties.GetSymbolPropertyNames().Cast<object?>().ToList(),
            SharpTSObjectNamespace objectNamespace => objectNamespace.GetSymbolPropertyNames().Cast<object?>().ToList(),
            SharpTSObject obj => obj.GetSymbolPropertyNames().Select(s => (object?)s).ToList(),
            ISharpTSPrimitiveConstructor primitiveConstructor => primitiveConstructor.GetSymbolPropertyNames().Cast<object?>().ToList(),
            SharpTSProxy proxy => proxy.TrapOwnPropertyKeys(interpreter)
                .OfType<SharpTSSymbol>().Cast<object?>().ToList(),
            SharpTSInstance inst => inst.GetSymbolPropertyNames().Select(s => (object?)s).ToList(),
            SharpTSArray array => array.GetSymbolPropertyNames().Select(s => (object?)s).ToList(),
            SharpTSArrayPrototype prototype => prototype.GetSymbolPropertyNames().Cast<object?>().ToList(),
            SharpTSTypedArray typedArray => typedArray.GetSymbolPropertyNames().Cast<object?>().ToList(),
            SharpTSDate date => date.GetSymbolPropertyNames().Cast<object?>().ToList(),
            SharpTSMath math => math.GetSymbolPropertyNames().Select(s => (object?)s).ToList(),
            SharpTSStringPrototype stringPrototype
                => stringPrototype.GetSymbolPropertyNames().Select(s => (object?)s).ToList(),
            SharpTSNumberPrototype numberPrototype => numberPrototype.GetSymbolPropertyNames().Cast<object?>().ToList(),
            SharpTSBooleanPrototype booleanPrototype => booleanPrototype.GetSymbolPropertyNames().Cast<object?>().ToList(),
            SharpTSObjectPrototype objectPrototype => objectPrototype.GetSymbolPropertyNames().Cast<object?>().ToList(),
            SharpTSFunctionPrototype functionPrototype
                => functionPrototype.GetSymbolPropertyNames().Cast<object?>().ToList(),
            SharpTSClassPrototype prototype => prototype.GetSymbolPropertyNames().Cast<object?>().ToList(),
            SharpTSClass klass => klass.OwnStaticSymbolKeys().Cast<object?>().ToList(),
            Dictionary<string, object?> dict => PropertyDescriptorStore.GetSymbolKeys(dict)
                                                  .Select(s => (object?)s).ToList(),
            _ => []
        };
        return new SharpTSArray(symbols);
    }

    private static RuntimeValue GetPrototypeOfV2(Interpreter interp, RuntimeValue receiver, ReadOnlySpan<RuntimeValue> args)
    {
        var target = args.Length > 0 ? args[0].ToObject() : SharpTSUndefined.Instance;
        if (target is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                "Object.getPrototypeOf called on null or undefined"));

        var proto = PrototypeOf(interp, target);
        return proto != null ? RuntimeValue.FromObject(proto) : RuntimeValue.Null;
    }

    /// <summary>
    /// The [[Prototype]] of <paramref name="target"/>, resolved against
    /// <paramref name="interp"/>'s realm. Shared by <c>Object.getPrototypeOf</c> and
    /// <c>Object.prototype.isPrototypeOf</c> so the two agree — they used to disagree for
    /// arrays, which reported a null prototype and made
    /// <c>Array.prototype.isPrototypeOf([])</c> false.
    /// </summary>
    public static object? PrototypeOf(Interpreter? interp, object? target) => target switch
    {
        SharpTSProxy proxy => proxy.TrapGetPrototypeOf(interp),
        // A plain object literal has no explicit [[Prototype]] link but still inherits
        // Object.prototype; only Object.create(null) genuinely has none.
        SharpTSObject { Prototype: null, IsNullPrototype: false } => interp?.GetObjectPrototype(),
        SharpTSObject obj => obj.Prototype,
        // A class instance's [[Prototype]] is its constructor's `prototype` object, so
        // `Object.getPrototypeOf(new C()) === C.prototype`.
        SharpTSInstance inst => inst.Prototype,
        SharpTSIteratorObject iterator => iterator.Prototype,
        SharpTSGenerator generator => generator.HasExplicitPrototype
            ? generator.Prototype : interp?.GetGeneratorIntrinsics(false).GeneratorPrototype,
        SharpTSAsyncGenerator generator => generator.HasExplicitPrototype
            ? generator.Prototype : interp?.GetGeneratorIntrinsics(true).GeneratorPrototype,
        // Native errors raised from C# carry only their type name; resolve it back to the
        // same constructor the global `TypeError` identifier yields so the prototypes match.
        SharpTSError err => interp?.GetErrorClass(err.ErrorTypeName).Prototype,
        // ECMA-262 §23.1.3: ordinary Array exotic objects have Array.prototype as their
        // [[Prototype]]. Subclass instances keep their class chain instead.
        SharpTSArray { HasExplicitPrototype: true } array => array.ExplicitPrototype,
        SharpTSArraySubclassInstance sub => sub.Klass.Prototype,
        SharpTSArguments => interp?.GetObjectPrototype(),
        SharpTSArray array => array.IntrinsicPrototype ?? interp?.GetArrayPrototype(),
        SharpTSPromise { HasExplicitPrototype: true } promise => promise.ExplicitPrototype,
        SharpTSPromiseSubclassInstance promiseSub => promiseSub.Klass.Prototype,
        SharpTSPromise promise => promise.IntrinsicConstructor?.PromiseRealm?.Prototype
            ?? interp?.GetPromisePrototype(),
        SharpTSRegExp { HasExplicitPrototype: true } regex => regex.ExplicitPrototype,
        SharpTSRegExp => interp?.GetRegExpPrototype(),
        SharpTSDate { IsPrototype: true } => interp?.GetObjectPrototype(),
        SharpTSDate => interp?.GetDatePrototype(),
        SharpTSMath => interp?.GetObjectPrototype(),
        SharpTSJSON => interp?.GetObjectPrototype(),
        string => interp?.GetStringPrototype(),
        bool => interp?.GetBooleanPrototype(),
        double or int or long => interp?.GetNumberPrototype(),
        System.Numerics.BigInteger or SharpTSBigInt => interp?.GetBigIntPrototype(),
        Dictionary<string, object?> dict => PropertyDescriptorStore.GetPrototype(dict),
        // ECMA-262 §20.2.3: every function object — built-in constructors included —
        // has Function.prototype as its [[Prototype]], so
        // `Function.prototype.isPrototypeOf(Array)` holds. Function.prototype itself
        // initially inherits Object.prototype, but has an ordinary mutable link.
        SharpTSFunctionPrototype { HasExplicitPrototype: true } functionPrototype
            => functionPrototype.ExplicitPrototype,
        SharpTSFunctionPrototype functionPrototype => functionPrototype.RealmObjectPrototype ?? interp?.GetObjectPrototype(),
        SharpTSArrayPrototype => interp?.GetObjectPrototype(),
        SharpTSPromisePrototype { HasExplicitPrototype: true } promisePrototype
            => promisePrototype.ExplicitPrototype,
        SharpTSPromisePrototype promisePrototype
            => (promisePrototype.RealmConstructor as SharpTSBuiltInConstructor)?.PromiseRealm?.ObjectPrototype
                ?? interp?.GetObjectPrototype(),
        SharpTSStringPrototype => interp?.GetObjectPrototype(),
        SharpTSClassPrototype { HasExplicitPrototype: true } classPrototype
            => classPrototype.ExplicitPrototype,
        SharpTSClassPrototype classPrototype when ReferenceEquals(classPrototype.Class.Superclass, SharpTSArrayClass.ArrayBase)
            => interp?.GetArrayPrototype(),
        SharpTSClassPrototype classPrototype when ReferenceEquals(classPrototype.Class.Superclass, SharpTSPromiseClass.PromiseBase)
            => (classPrototype.Class as SharpTSPromiseClass)?.IntrinsicParentConstructor?.PromiseRealm?.Prototype
                ?? interp?.GetPromisePrototype(),
        SharpTSClassPrototype classPrototype
            => (object?)classPrototype.Class.Superclass?.Prototype ?? interp?.GetObjectPrototype(),
        // The Number prototype object is ordinary and inherits from this realm's
        // Object.prototype.
        SharpTSNumberPrototype { HasExplicitPrototype: true } numberPrototype => numberPrototype.ExplicitPrototype,
        SharpTSBooleanPrototype { HasExplicitPrototype: true } booleanPrototype => booleanPrototype.ExplicitPrototype,
        SharpTSNumberPrototype => interp?.GetObjectPrototype(),
        SharpTSBooleanPrototype => interp?.GetObjectPrototype(),
        SharpTSBigIntPrototype => interp?.GetObjectPrototype(),
        SharpTSSymbolPrototype => interp?.GetObjectPrototype(),
        SharpTSTypedArray { HasExplicitPrototype: true } typedArray => typedArray.ExplicitPrototype,
        SharpTSTypedArray typedArray => interp?.GetTypedArrayPrototype(typedArray.TypeName),
        SharpTSArrayBuffer { HasExplicitPrototype: true } arrayBuffer => arrayBuffer.ExplicitPrototype,
        SharpTSArrayBuffer => interp?.GetArrayBufferPrototype(),
        SharpTSSharedArrayBuffer => interp?.GetSharedArrayBufferPrototype(),
        SharpTSMap => interp?.GetMapPrototype(weak: false),
        SharpTSWeakMap => interp?.GetMapPrototype(weak: true),
        // These native carriers do not yet materialize their individual
        // prototype objects. Their conceptual chains still reach Object.prototype.
        // Keep this fallback limited to native types without an explicit prototype
        // carrier: ordinary null roots and Proxy trap results remain authoritative.
        SharpTSSet or SharpTSWeakSet
            or SharpTSWeakRef or SharpTSFinalizationRegistry
            or SharpTSDataView
            or SharpTSBuffer
            or SharpTSAbortController or SharpTSAbortSignal
            or SharpTSIterator or SharpTSTextEncoder or SharpTSTextDecoder
            or SharpTSEventEmitter or SharpTSTimeout
            or SharpTSIntlFormatterBase or SharpTSIntlSegments
            or SharpTSReadableStream or SharpTSWritableStream or SharpTSTransformStream
            or SharpTSReadableStreamDefaultController or SharpTSReadableStreamDefaultReader
            or SharpTSWritableStreamDefaultController or SharpTSWritableStreamDefaultWriter
            or SharpTSTransformStreamDefaultController or SharpTSQueuingStrategy
            or SharpTSHeaders or SharpTSRequest or SharpTSResponse or SharpTSFetchResponse
            or SharpTSBlob or SharpTSAsyncLocalStorage or SharpTSBlockList or SharpTSMessageChannel
            or SharpTSHash or SharpTSHmac or SharpTSAesBase or SharpTSDiffieHellman
            or SharpTSECDH or SharpTSSign or SharpTSVerify or SharpTSKeyObject
            or SharpTSCryptoKey or SharpTSX509Certificate or SharpTSWebCrypto or SharpTSSubtleCrypto
            or SharpTSDir or SharpTSCookieJar
            or SharpTSNamespace or SharpTSEnum or ConstEnumValues or SharpTSGlobalThis
            => interp?.GetObjectPrototype(),
        // §10.2.5: a derived constructor's [[Prototype]] is its base constructor, so
        // `Object.getPrototypeOf(RangeError) === Error`. A base class falls back to
        // Function.prototype like any other function object.
        SharpTSClass { HasExplicitPrototype: true } klass => klass.ExplicitPrototype,
        SharpTSClass klass when ReferenceEquals(klass.Superclass, SharpTSArrayClass.ArrayBase)
            => interp?.GetArrayGlobal(),
        SharpTSClass klass when ReferenceEquals(klass.Superclass, SharpTSPromiseClass.PromiseBase)
            => (klass as SharpTSPromiseClass)?.IntrinsicParentConstructor ?? interp?.PromiseGlobalValue,
        SharpTSClass klass => (object?)klass.Superclass ?? interp?.GetFunctionPrototype(),
        SharpTSArrayGlobal { HasExplicitPrototype: true } arrayGlobal => arrayGlobal.ExplicitPrototype,
        SharpTSBuiltInConstructor constructor when Interpreter.GetPromiseConstructorState(constructor) is { } promiseRealm
            => promiseRealm.FunctionPrototype,
        ISharpTSCallable function when FunctionObjectProperties.TryGetExplicitPrototype(function, interp, out var prototype)
            => prototype,
        ISharpTSGeneratorFunctionValue generator when interp is not null
            => generator.FunctionProperties.GetFunctionPrototype(interp),
        BuiltInAsyncMethod { DefaultPromiseConstructor.PromiseRealm: { } promiseRealm }
            => promiseRealm.FunctionPrototype,
        ISharpTSCallable => interp?.GetFunctionPrototype(),
        _ => null
    };

    /// <summary>
    /// Object.setPrototypeOf(obj, proto) - sets the prototype of an object.
    /// </summary>
    private static object? SetPrototypeOf(Interpreter interpreter, List<object?> args)
    {
        var target = args.Count > 0 ? args[0] : SharpTSUndefined.Instance;
        var proto = args.Count > 1 ? args[1] : SharpTSUndefined.Instance;

        if (target is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                "Object.setPrototypeOf called on null or undefined"));

        if (!IsPrototypeValue(proto))
            throw new ThrowException(new SharpTSTypeError(
                "Object prototype may only be an object or null"));

        if (target is string or bool or double or int or long or float or decimal
            or SharpTSSymbol or SharpTSBigInt or System.Numerics.BigInteger)
            return target;

        if (!SetPrototypeOfTarget(interpreter, target, proto))
            throw new ThrowException(new SharpTSTypeError(
                "Cannot set prototype of a non-extensible object"));
        return target;
    }

    internal static object? SetLegacyPrototype(Interpreter interpreter, object? target, List<object?> args)
    {
        if (target is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError("Cannot set prototype of null or undefined"));
        var prototype = args.Count > 0 ? args[0] : SharpTSUndefined.Instance;
        if (!IsPrototypeValue(prototype) || !IsPrototypeValue(target))
            return SharpTSUndefined.Instance;
        if (!SetPrototypeOfTarget(interpreter, target, prototype))
            throw new ThrowException(new SharpTSTypeError("Cannot set object prototype"));
        return SharpTSUndefined.Instance;
    }

    internal static bool SetPrototypeOfTarget(
        Interpreter interpreter,
        object target,
        object? proto)
    {
        if (target is SharpTSProxy proxy)
            return proxy.TrapSetPrototypeOf(interpreter, proto);

        switch (target)
        {
            case SharpTSObjectPrototype:
                return proto is null;

            case SharpTSIteratorObject or SharpTSGenerator or SharpTSAsyncGenerator:
                if (ReferenceEquals(PrototypeOf(interpreter, target), proto)) return true;
                if (!((ISharpTSOwnPropertyObject)target).OwnProperties.IsExtensible) return false;
                if (WouldCreatePrototypeCycle(interpreter, target, proto)) return false;
                if (target is SharpTSIteratorObject iterator)
                    iterator.Prototype = proto;
                else if (target is SharpTSGenerator generator)
                    generator.Prototype = proto;
                else
                    ((SharpTSAsyncGenerator)target).Prototype = proto;
                return true;

            case SharpTSNumberPrototype or SharpTSBooleanPrototype:
                if (ReferenceEquals(PrototypeOf(interpreter, target), proto)) return true;
                if (!PropertyDescriptorStore.IsExtensible(target)) return false;
                if (WouldCreatePrototypeCycle(interpreter, target, proto)) return false;
                if (target is SharpTSNumberPrototype numberPrototype)
                    numberPrototype.SetExplicitPrototype(proto);
                else
                    ((SharpTSBooleanPrototype)target).SetExplicitPrototype(proto);
                return true;

            case SharpTSArray array:
                if (ReferenceEquals(PrototypeOf(interpreter, array), proto)) return true;
                if (!array.IsExtensible) return false;
                if (WouldCreatePrototypeCycle(interpreter, array, proto)) return false;
                array.SetExplicitPrototype(proto);
                return true;

            case SharpTSRegExp regex:
                if (ReferenceEquals(PrototypeOf(interpreter, regex), proto)) return true;
                if (!regex.IsExtensible || WouldCreatePrototypeCycle(interpreter, regex, proto)) return false;
                regex.SetExplicitPrototype(proto);
                return true;

            case SharpTSTypedArray typedArray:
                if (ReferenceEquals(PrototypeOf(interpreter, typedArray), proto)) return true;
                if (!PropertyDescriptorStore.IsExtensible(typedArray)) return false;
                if (WouldCreatePrototypeCycle(interpreter, typedArray, proto)) return false;
                typedArray.SetExplicitPrototype(proto);
                return true;

            case SharpTSArrayBuffer arrayBuffer:
                if (ReferenceEquals(PrototypeOf(interpreter, arrayBuffer), proto)) return true;
                if (!arrayBuffer.OwnProperties.IsExtensible || WouldCreatePrototypeCycle(interpreter, arrayBuffer, proto))
                    return false;
                arrayBuffer.SetExplicitPrototype(proto);
                return true;

            case SharpTSObject obj:
                if (ReferenceEquals(PrototypeOf(interpreter, obj), proto)) return true;
                if (!obj.IsExtensible) return false;
                if (WouldCreatePrototypeCycle(interpreter, obj, proto)) return false;
                obj.Prototype = proto;
                // An explicit null prototype is distinct from "never linked": the latter
                // still inherits Object.prototype. Record which one this is so
                // Object.getPrototypeOf can tell them apart.
                obj.IsNullPrototype = proto is null;
                return true;

            case SharpTSPromisePrototype promisePrototype:
                if (ReferenceEquals(PrototypeOf(interpreter, promisePrototype), proto)) return true;
                if (!promisePrototype.SymbolProperties.IsExtensible || WouldCreatePrototypeCycle(interpreter, promisePrototype, proto))
                    return false;
                promisePrototype.SetExplicitPrototype(proto);
                return true;

            case SharpTSPromise promise:
                if (ReferenceEquals(PrototypeOf(interpreter, promise), proto)) return true;
                if (!promise.IsExtensible) return false;
                if (WouldCreatePrototypeCycle(interpreter, promise, proto)) return false;
                promise.SetExplicitPrototype(proto);
                return true;

            case SharpTSInstance instance:
                if (ReferenceEquals(PrototypeOf(interpreter, instance), proto)) return true;
                if (!instance.IsExtensible || WouldCreatePrototypeCycle(interpreter, instance, proto)) return false;
                instance.SetExplicitPrototype(proto);
                return true;

            case SharpTSClassPrototype classPrototype:
                if (ReferenceEquals(PrototypeOf(interpreter, classPrototype), proto)) return true;
                if (!PropertyDescriptorStore.IsExtensible(classPrototype)) return false;
                if (WouldCreatePrototypeCycle(interpreter, classPrototype, proto)) return false;
                classPrototype.SetExplicitPrototype(proto);
                return true;

            case SharpTSFunctionPrototype functionPrototype:
                if (ReferenceEquals(PrototypeOf(interpreter, functionPrototype), proto)) return true;
                if (!PropertyDescriptorStore.IsExtensible(functionPrototype)) return false;
                if (WouldCreatePrototypeCycle(interpreter, functionPrototype, proto)) return false;
                functionPrototype.SetExplicitPrototype(proto);
                return true;

            case SharpTSArrayGlobal arrayGlobal:
                if (ReferenceEquals(PrototypeOf(interpreter, arrayGlobal), proto)) return true;
                if (!PropertyDescriptorStore.IsExtensible(arrayGlobal)) return false;
                if (WouldCreatePrototypeCycle(interpreter, arrayGlobal, proto)) return false;
                arrayGlobal.SetExplicitPrototype(proto);
                return true;

            case SharpTSClass klass:
                if (ReferenceEquals(PrototypeOf(interpreter, klass), proto)) return true;
                if (!PropertyDescriptorStore.IsExtensible(klass)) return false;
                if (WouldCreatePrototypeCycle(interpreter, klass, proto)) return false;
                klass.SetExplicitPrototype(proto);
                return true;

            case ISharpTSCallable function when FunctionObjectProperties.TryGetStorage(function, interpreter, out var storage):
                if (ReferenceEquals(PrototypeOf(interpreter, function), proto)) return true;
                if (!storage.IsExtensible || !PropertyDescriptorStore.IsExtensible(function)) return false;
                if (WouldCreatePrototypeCycle(interpreter, function, proto)) return false;
                FunctionObjectProperties.SetExplicitPrototype(storage, proto);
                return true;

            case Dictionary<string, object?> dict:
                if (ReferenceEquals(PropertyDescriptorStore.GetPrototype(dict), proto)) return true;
                if (!PropertyDescriptorStore.IsExtensible(dict)) return false;
                if (WouldCreatePrototypeCycle(interpreter, dict, proto)) return false;
                PropertyDescriptorStore.SetPrototype(dict, proto);
                return true;

            default:
                return false;
        }
    }

    private static bool WouldCreatePrototypeCycle(
        Interpreter interpreter,
        object target,
        object? prototype)
    {
        var visited = new HashSet<object>(
            System.Collections.Generic.ReferenceEqualityComparer.Instance);
        object? candidate = prototype;
        while (candidate != null)
        {
            if (ReferenceEquals(candidate, target)) return true;
            if (!visited.Add(candidate)) return true;

            // OrdinarySetPrototypeOf only continues through ordinary
            // [[GetPrototypeOf]] methods. Proxies and other exotic objects stop
            // this preflight rather than having their traps invoked here.
            candidate = candidate switch
            {
                SharpTSObject or SharpTSArray or SharpTSTypedArray or SharpTSClassPrototype or SharpTSInstance or SharpTSArrayGlobal or SharpTSClass or SharpTSPromise
                    or SharpTSFunctionPrototype or SharpTSNumberPrototype or SharpTSBooleanPrototype or SharpTSRegExp
                    or SharpTSPromisePrototype
                    or SharpTSIteratorObject or SharpTSGenerator or SharpTSAsyncGenerator
                    or Dictionary<string, object?>
                    => PrototypeOf(interpreter, candidate),
                ISharpTSCallable function when function is not SharpTSProxy
                    => PrototypeOf(interpreter, function),
                _ => null
            };
        }
        return false;
    }

    private static bool IsPrototypeValue(object? value)
        => value is null || value is not (SharpTSUndefined or string or bool
            or double or int or long or float or decimal or SharpTSSymbol
            or SharpTSBigInt or System.Numerics.BigInteger);

    private static object? GroupBy(Interpreter interp, List<object?> args)
    {
        if (args.Count == 0 || args[0] is null or SharpTSUndefined)
            throw new ThrowException(new SharpTSTypeError(
                "Object.groupBy requires an iterable as first argument"));
        var callback = args[1] as ISharpTSCallable
            ?? throw new ThrowException(new SharpTSTypeError(
                "Object.groupBy requires a function as second argument"));

        var groups = new Dictionary<string, object?>();
        var callbackArgs = new List<object?> { null, null };

        long i = 0;
        var iterator = interp.GetIterableElements(args[0]).GetEnumerator();
        bool preserveThrow = false;
        try
        {
            while (iterator.MoveNext())
            {
                var element = iterator.Current;
                callbackArgs[0] = element;
                callbackArgs[1] = (double)i;
                var key = FunctionBuiltIns.CallWithThis(
                    interp, callback, SharpTSUndefined.Instance, callbackArgs);
                var keyStr = key?.ToString() ?? "undefined";

                if (!groups.TryGetValue(keyStr, out var existing))
                {
                    existing = new SharpTSArray([]);
                    groups[keyStr] = existing;
                }
                ((SharpTSArray)existing!).Add(element);
                i++;
            }
        }
        catch
        {
            preserveThrow = true;
            throw;
        }
        finally
        {
            try { iterator.Dispose(); }
            catch when (preserveThrow)
            {
                // Preserve a grouping callback's abrupt completion.
            }
        }

        // ECMA-262 §20.1.2.13: the result is OrdinaryObjectCreate(null) — a
        // null-prototype object, so it does not inherit Object.prototype.
        return new SharpTSObject(groups) { IsNullPrototype = true };
    }

    // ===================== V2 Wrappers (RuntimeValue boundary — delegates to internal logic) =====================

    private static RuntimeValue FromEntriesV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(FromEntries(interp, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue AssignV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(Assign(interp, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue DefinePropertyV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
    {
        var target = args.Length > 0 ? args[0] : RuntimeValue.Undefined;
        if (!target.IsObject)
            throw new ThrowException(new SharpTSTypeError(
                "Object.defineProperty called on non-object"));

        var key = interp.ToPropertyKey(args.Length > 1
            ? args[1].ToObject() : SharpTSUndefined.Instance);
        var descriptor = args.Length > 2 ? args[2].ToObject() : SharpTSUndefined.Instance;
        return RuntimeValue.FromBoxed(DefineProperty(interp, [target.ToObject(), key, descriptor]));
    }

    private static RuntimeValue GetOwnPropertyDescriptorV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(GetOwnPropertyDescriptor(interp, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue GetOwnPropertyNamesV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(GetOwnPropertyNames(interp, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue CreateV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(Create(interp, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue PreventExtensionsV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
    {
        var arg = args[0].ToObject();
        var result = PreventExtensions(interp, CallableInterop.ToBoxedList(args));
        if (args[0].Kind == ValueKind.Object
            && arg is not null
            && arg is not SharpTSProxy
            && arg is not (ISharpTSOwnPropertyObject or SharpTSObject or SharpTSInstance or SharpTSArray or SharpTSRegExp
                or Dictionary<string, object?> or System.Collections.IDictionary))
        {
            PropertyDescriptorStore.PreventExtensions(arg);
        }
        return RuntimeValue.FromBoxed(result);
    }

    private static RuntimeValue IsExtensibleMethodV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
    {
        var arg = args[0].ToObject();
        if (interp.TryGetPromiseConstructorSymbolProperties(arg, out var intrinsicProperties))
            return RuntimeValue.FromBoolean(intrinsicProperties.IsExtensible);
        if (arg is ISharpTSOwnPropertyObject carrier)
            return RuntimeValue.FromBoolean(carrier.OwnProperties.IsExtensible);
        if (FunctionObjectProperties.TryGetStorage(arg, interp, out var properties))
            return RuntimeValue.FromBoolean(properties.IsExtensible);
        if (arg is SharpTSProxy proxy)
            return RuntimeValue.FromBoolean(proxy.TrapIsExtensible(interp));
        if (args[0].Kind == ValueKind.Object
            && arg is not null
            && arg is not (SharpTSObject or SharpTSInstance or SharpTSArray or SharpTSRegExp
                or Dictionary<string, object?> or System.Collections.IDictionary))
        {
            return RuntimeValue.FromBoolean(PropertyDescriptorStore.IsExtensible(arg));
        }
        return RuntimeValue.FromBoxed(IsExtensibleMethod(interp, CallableInterop.ToBoxedList(args)));
    }

    private static RuntimeValue GetOwnPropertySymbolsV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(GetOwnPropertySymbols(interp, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue SetPrototypeOfV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(SetPrototypeOf(interp, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue GroupByV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(GroupBy(interp, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue DefinePropertiesV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(DefineProperties(interp, CallableInterop.ToBoxedList(args)));

    private static RuntimeValue GetOwnPropertyDescriptorsV2(Interpreter interp, RuntimeValue recv, ReadOnlySpan<RuntimeValue> args)
        => RuntimeValue.FromBoxed(GetOwnPropertyDescriptors(interp, CallableInterop.ToBoxedList(args)));
}
