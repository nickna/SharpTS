using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private void EmitMapPrototypePopulate(TypeBuilder owner, MethodBuilder initializer, EmittedRuntime runtime)
    {
        var il = initializer.GetILGenerator();
        var descriptor = il.DeclareLocal(runtime.DescriptorStorage.DescriptorType);
        var setItem = _types.GetMethod(_types.DictionaryStringObject, "set_Item", _types.String, _types.Object);
        if (runtime.Map is { } map)
            Populate(map.Prototype, _types.DictionaryObjectObject, weak: false);
        if (runtime.WeakMap is { } weakMap)
            Populate(weakMap.Prototype, _types.ConditionalWeakTableObjectObject, weak: true);
        il.Emit(OpCodes.Ret);

        void Populate(FieldBuilder prototype, Type carrier, bool weak)
        {
            il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.DictionaryStringObject));
            il.Emit(OpCodes.Stsfld, prototype);
            il.Emit(OpCodes.Ldsfld, prototype);
            il.Emit(OpCodes.Ldsfld, runtime.ObjectPrototypes.Prototype);
            il.Emit(OpCodes.Call, runtime.DescriptorStorage.SetPrototype);
            EmitInstallConstructor(il, runtime, prototype, descriptor, setItem,
                () => EmitRuntimeConstructorValue(il, carrier));

            foreach (bool computed in new[] { false, true })
            {
                var name = computed ? "getOrInsertComputed" : "getOrInsert";
                var helper = EmitMapInsertionMethod(owner, runtime, weak, computed);
                EmitWirePrototypeMethod(il, runtime, prototype, descriptor, setItem, name, helper, 2);
            }
        }
    }

    private MethodBuilder EmitMapInsertionMethod(TypeBuilder owner, EmittedRuntime runtime, bool weak, bool computed)
    {
        string collection = weak ? "WeakMap" : "Map";
        string name = computed ? "GetOrInsertComputed" : "GetOrInsert";
        var method = owner.DefineMethod(collection + name, MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object, _types.Object]);
        method.SetCustomAttribute(runtime.FunctionAttributes.NonConstructibleCtor, CustomAttributeEncoder.EmptyBlob);
        method.SetCustomAttribute(runtime.FunctionAttributes.PadUndefinedCtor, CustomAttributeEncoder.EmptyBlob);
        method.DefineParameter(2, ParameterAttributes.None, "key");
        method.DefineParameter(3, ParameterAttributes.None, computed ? "callback" : "defaultValue");
        var il = method.GetILGenerator();
        Type carrier = weak ? _types.ConditionalWeakTableObjectObject : _types.DictionaryObjectObject;
        var key = il.DeclareLocal(_types.Object);
        var value = il.DeclareLocal(_types.Object);

        var receiverOk = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, carrier);
        il.Emit(OpCodes.Brtrue, receiverOk);
        GuestErrorEmitter.ThrowTypeError(il, runtime, $"{collection} method called on incompatible receiver");
        il.MarkLabel(receiverOk);

        // WeakMap checks CanBeHeldWeakly first. Both collections check
        // callability before testing presence, including on a hit.
        if (weak)
            EmitCheckWeakInsertionKey(il, runtime.Errors, runtime.Symbols, runtime.Sentinels.UndefinedType,
                () => il.Emit(OpCodes.Ldarg_1));
        if (computed)
        {
            var callable = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, runtime.Operators.TypeOf);
            il.Emit(OpCodes.Ldstr, "function");
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brtrue, callable);
            GuestErrorEmitter.ThrowTypeError(il, runtime, $"{collection}.prototype.getOrInsertComputed callback is not callable");
            il.MarkLabel(callable);
        }
        il.Emit(OpCodes.Ldarg_1);
        if (!weak)
            il.Emit(OpCodes.Call, runtime.RequireMap().NormalizeKey);
        il.Emit(OpCodes.Stloc, key);

        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, carrier);
        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Ldloca, value);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(carrier, "TryGetValue"));
        il.Emit(OpCodes.Brtrue, done);

        if (computed)
        {
            il.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Newarr, _types.Object);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ldloc, key);
            if (!weak)
                il.Emit(OpCodes.Call, runtime.RequireMap().DenormalizeKey);
            il.Emit(OpCodes.Stelem_Ref);
            il.Emit(OpCodes.Call, runtime.Invocation.Method);
        }
        else
        {
            il.Emit(OpCodes.Ldarg_2);
        }
        il.Emit(OpCodes.Stloc, value);

        // Insert only after a successful call. A reentrant insertion must be
        // overwritten in place, retaining its position in the Map's order.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, carrier);
        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Callvirt, weak
            ? _types.GetMethod(carrier, "AddOrUpdate")
            : _types.GetProperty(carrier, "Item").GetSetMethod()!);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private void EmitCheckWeakInsertionKey(ILGenerator il, EmittedErrorRuntime errors, EmittedSymbolRuntime symbols,
        Type undefinedType, Action loadKey)
    {
        var invalid = il.DefineLabel();
        var valid = il.DefineLabel();
        loadKey();
        il.Emit(OpCodes.Brfalse, invalid);
        foreach (Type primitive in new[] { undefinedType, _types.String, _types.Boolean,
                     _types.Double, _types.Int32, _types.Int64, _types.Single, _types.Decimal, _types.BigInteger })
        {
            loadKey();
            il.Emit(OpCodes.Isinst, primitive);
            il.Emit(OpCodes.Brtrue, invalid);
        }
        // CanBeHeldWeakly admits unregistered symbols, including well-known ones.
        loadKey();
        il.Emit(OpCodes.Isinst, symbols.Type);
        il.Emit(OpCodes.Brfalse, valid);
        loadKey();
        il.Emit(OpCodes.Castclass, symbols.Type);
        il.Emit(OpCodes.Call, symbols.KeyFor);
        il.Emit(OpCodes.Brfalse, valid);
        il.MarkLabel(invalid);
        GuestErrorEmitter.ThrowError(il, errors.CreateException, errors.TypeErrorConstructor, "Invalid value used as weak map key");
        il.MarkLabel(valid);
    }
}
