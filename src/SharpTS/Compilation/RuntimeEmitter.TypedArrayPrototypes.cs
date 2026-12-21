using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    // A constructor passed as a value still needs the JS overloads. CLR
    // reflection cannot pass a boxed JS number to the emitted int constructor.
    private void EmitDynamicTypedArrayConstructors(ILGenerator il, EmittedTypedArrayImplementation arrays,
        EmittedNumericCoercionRuntime numbers, Label applyNewTarget)
    {
        var nextFamily = il.DefineLabel();
        var constructed = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Brfalse, nextFamily);
        foreach (var (name, fromObject) in arrays.FromObjectHelpers)
        {
            var type = GetEmittedTypedArrayCtors(arrays, name).lengthCtor.DeclaringType!;
            var next = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, type);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Bne_Un, next);
            var singleArgument = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ble, singleArgument);
            LoadArgument(0);
            LoadArgument(1);
            il.Emit(OpCodes.Call, numbers.ToNumber);
            LoadOptionalArgument(2);
            il.Emit(OpCodes.Call, arrays.FromBufferHelpers[name]);
            il.Emit(OpCodes.Br, constructed);
            il.MarkLabel(singleArgument);
            LoadOptionalArgument(0);
            il.Emit(OpCodes.Call, fromObject);
            il.Emit(OpCodes.Br, constructed);
            il.MarkLabel(next);
            _nativeConstructorActivation?.RecordIntrinsicReturn(type, il);
        }
        il.Emit(OpCodes.Br, nextFamily);
        il.MarkLabel(constructed);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Bne_Un, applyNewTarget);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(nextFamily);

        void LoadArgument(int index)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldelem_Ref);
        }

        void LoadOptionalArgument(int index)
        {
            var absent = il.DefineLabel();
            var loaded = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ble, absent);
            LoadArgument(index);
            il.Emit(OpCodes.Br, loaded);
            il.MarkLabel(absent);
            il.Emit(OpCodes.Ldnull);
            il.MarkLabel(loaded);
        }
    }

    private readonly record struct TypedArrayPrototypesInputs(
        EmittedTypedArrayRuntime TypedArrays, EmittedObjectPrototypeRuntime ObjectPrototypes,
        EmittedDescriptorStorageRuntime DescriptorStorage);

    private FieldBuilder? EmitTypedArrayPrototypes(TypeBuilder owner, TypedArrayPrototypesInputs inputs, ILGenerator initializer)
    {
        if (inputs.TypedArrays.Implementation is not { } arrays) return null;
        FieldBuilder? uint8Prototype = null;
        var shared = owner.DefineField("_typedArrayPrototype", _types.DictionaryStringObject,
            FieldAttributes.Private | FieldAttributes.Static);
        initializer.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.DictionaryStringObject));
        initializer.Emit(OpCodes.Stsfld, shared);
        initializer.Emit(OpCodes.Ldsfld, shared);
        initializer.Emit(OpCodes.Ldsfld, inputs.ObjectPrototypes.Prototype);
        initializer.Emit(OpCodes.Call, inputs.DescriptorStorage.SetPrototype);

        var getter = owner.DefineMethod("TypedArrayIntrinsicPrototype", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object]);
        arrays.IntrinsicPrototype = getter;
        var il = getter.GetILGenerator();
        var descriptor = initializer.DeclareLocal(inputs.DescriptorStorage.DescriptorType);
        foreach (var kind in new TypeBuilder[]
        {
            arrays.Int8ArrayType, arrays.Uint8ArrayType, arrays.Uint8ClampedArrayType,
            arrays.Int16ArrayType, arrays.Uint16ArrayType, arrays.Int32ArrayType, arrays.Uint32ArrayType,
            arrays.Float32ArrayType, arrays.Float64ArrayType, arrays.BigInt64ArrayType, arrays.BigUint64ArrayType
        })
        {
            var prototype = owner.DefineField("_prototype" + kind.Name, _types.DictionaryStringObject,
                FieldAttributes.Private | FieldAttributes.Static);
            if (kind == arrays.Uint8ArrayType) uint8Prototype = prototype;
            initializer.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.DictionaryStringObject));
            initializer.Emit(OpCodes.Stsfld, prototype);
            initializer.Emit(OpCodes.Ldsfld, prototype);
            initializer.Emit(OpCodes.Ldsfld, shared);
            initializer.Emit(OpCodes.Call, inputs.DescriptorStorage.SetPrototype);
            initializer.Emit(OpCodes.Ldsfld, prototype);
            initializer.Emit(OpCodes.Ldstr, "constructor");
            initializer.Emit(OpCodes.Ldtoken, kind);
            initializer.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            initializer.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject, "set_Item", _types.String, _types.Object));
            initializer.Emit(OpCodes.Newobj, inputs.DescriptorStorage.DescriptorConstructor);
            initializer.Emit(OpCodes.Stloc, descriptor);
            initializer.Emit(OpCodes.Ldloc, descriptor);
            initializer.Emit(OpCodes.Ldtoken, kind);
            initializer.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            initializer.Emit(OpCodes.Callvirt, inputs.DescriptorStorage.DescriptorValue.SetMethod!);
            foreach (var (property, value) in new[]
            {
                (inputs.DescriptorStorage.DescriptorWritable, true),
                (inputs.DescriptorStorage.DescriptorEnumerable, false),
                (inputs.DescriptorStorage.DescriptorConfigurable, true)
            })
            {
                initializer.Emit(OpCodes.Ldloc, descriptor);
                initializer.Emit(value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                initializer.Emit(OpCodes.Callvirt, property.SetMethod!);
            }
            initializer.Emit(OpCodes.Ldsfld, prototype);
            initializer.Emit(OpCodes.Ldstr, "constructor");
            initializer.Emit(OpCodes.Ldloc, descriptor);
            initializer.Emit(OpCodes.Call, inputs.DescriptorStorage.DefineProperty);
            initializer.Emit(OpCodes.Pop);

            var match = il.DefineLabel();
            var next = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldtoken, kind);
            il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            il.Emit(OpCodes.Beq, match);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, kind);
            il.Emit(OpCodes.Brfalse, next);
            il.MarkLabel(match);
            il.Emit(OpCodes.Ldsfld, prototype);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(next);
        }
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        return uint8Prototype;
    }
}
