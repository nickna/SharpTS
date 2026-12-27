using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    // Raw List receivers (including the snapshots used by borrowed methods)
    // retain Count. A real $Array can extend all the way to 2^32 - 1.
    private void EmitArrayMethodLength(ILGenerator il, EmittedRuntime runtime, LocalBuilder? receiver = null)
    {
        var useCount = il.DefineLabel();
        var done = il.DefineLabel();
        if (receiver == null) il.Emit(OpCodes.Ldarg_0);
        else il.Emit(OpCodes.Ldloc, receiver);
        il.Emit(OpCodes.Isinst, runtime.ArrayStorage.Type);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, useCount);
        il.Emit(OpCodes.Callvirt, runtime.ArrayStorage.LongLengthGetter);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(useCount);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
        il.Emit(OpCodes.Conv_I8);
        il.MarkLabel(done);
    }

    // Enumerate storage only. Both callers append descriptor keys separately,
    // including accessors, so this must not read a guest property.
    private void EmitAppendSparseArrayKeys(ILGenerator il, EmittedArrayStorageRuntime storage,
        EmittedDescriptorStorageRuntime descriptors, LocalBuilder result)
    {
        var array = il.DeclareLocal(storage.Type);
        var index = il.DeclareLocal(_types.Int64);
        var key = il.DeclareLocal(_types.String);
        var next = il.DefineLabel();
        var skip = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, storage.Type);
        il.Emit(OpCodes.Stloc, array);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stloc, index);
        il.MarkLabel(next);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Callvirt, storage.NextPresentIndex);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I8, long.MaxValue);
        il.Emit(OpCodes.Beq, done);
        il.Emit(OpCodes.Ldloca, index);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int64, "ToString"));
        il.Emit(OpCodes.Stloc, key);
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Call, descriptors.GetPropertyDescriptor);
        il.Emit(OpCodes.Brtrue, skip);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.MarkLabel(skip);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I8, 1L);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Br, next);
        il.MarkLabel(done);
    }

    private static void EmitInvalidateSparseIndices(ILGenerator il, ArrayConstruction storage)
    {
        // Additions change Count. A removal followed by an insertion can
        // leave Count unchanged, so drop the cached index on every removal.
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, storage.SparseIndices);
    }

    // A dense list already supplies the iteration bound via Count. Avoid
    // synchronizing _length just to compare it to the same Count again.
    private void EmitNonListLength(ArrayConstruction storage, TypeBuilder type, EmittedArrayStorageRuntime arrays)
    {
        var method = type.DefineMethod("NonListLength", MethodAttributes.Assembly,
            _types.Int64, Type.EmptyTypes);
        arrays.NonListLength = method;
        var il = method.GetILGenerator();
        var useLength = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, storage.Sparse);
        il.Emit(OpCodes.Brtrue_S, useLength);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, storage.IsNumeric);
        il.Emit(OpCodes.Brtrue_S, useLength);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(useLength);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, storage.Length);
        il.Emit(OpCodes.Ret);
    }

    // Return the next candidate at or beyond start, or Int64.MaxValue at
    // end. The dense prefix still needs a hole check. A sparse scan visits
    // actual keys in numeric order without allocating or walking the gaps.
    private void EmitNextPresentIndex(ArrayConstruction storage, TypeBuilder type, EmittedArrayStorageRuntime arrays)
    {
        var method = type.DefineMethod("NextPresentIndex", MethodAttributes.Assembly,
            _types.Int64, [_types.Int64]);
        arrays.NextPresentIndex = method;
        var il = method.GetILGenerator();
        var list = storage.SparseIndices.FieldType;
        var keys = il.DeclareLocal(list);
        var tail = il.DeclareLocal(storage.Sparse.FieldType);
        var pos = il.DeclareLocal(_types.Int32);
        var sparse = il.DefineLabel();
        var rebuild = il.DefineLabel();
        var search = il.DefineLabel();
        var found = il.DefineLabel();
        var end = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, storage.Methods.ListCountGetter);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Bge, sparse);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(sparse);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, storage.Sparse);
        il.Emit(OpCodes.Stloc, tail);
        il.Emit(OpCodes.Ldloc, tail);
        il.Emit(OpCodes.Brfalse, end);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, storage.Length);
        il.Emit(OpCodes.Bge, end);

        il.Emit(OpCodes.Ldloc, tail);
        il.Emit(OpCodes.Ldfld, storage.SparseIndices);
        il.Emit(OpCodes.Stloc, keys);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Brfalse, rebuild);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(list, "Count"));
        il.Emit(OpCodes.Ldloc, tail);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(storage.SparseType, "Count"));
        il.Emit(OpCodes.Beq, search);

        il.MarkLabel(rebuild);
        il.Emit(OpCodes.Ldloc, tail);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(storage.SparseType, "Keys"));
        il.Emit(OpCodes.Newobj, _types.GetConstructor(list, _types.MakeGenericType(_types.IEnumerableOpen, _types.UInt32)));
        il.Emit(OpCodes.Stloc, keys);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(list, "Sort"));
        il.Emit(OpCodes.Ldloc, tail);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Stfld, storage.SparseIndices);

        il.MarkLabel(search);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_U4);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(list, "BinarySearch", _types.UInt32));
        il.Emit(OpCodes.Stloc, pos);
        il.Emit(OpCodes.Ldloc, pos);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Bge, found);
        il.Emit(OpCodes.Ldloc, pos);
        il.Emit(OpCodes.Not);
        il.Emit(OpCodes.Stloc, pos);
        il.Emit(OpCodes.Ldloc, pos);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(list, "Count"));
        il.Emit(OpCodes.Bge, end);
        il.MarkLabel(found);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Ldloc, pos);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(list, "Item"));
        il.Emit(OpCodes.Conv_U8);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(end);
        il.Emit(OpCodes.Ldc_I8, long.MaxValue);
        il.Emit(OpCodes.Ret);
    }

    private static void EmitAdvanceSparseIndex(ILGenerator il, EmittedRuntime runtime,
        LocalBuilder array, LocalBuilder index)
    {
        il.Emit(OpCodes.Ldloc, array);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Call, runtime.ArrayOperations.NextArrayCandidate);
        il.Emit(OpCodes.Stloc, index);
    }

    // Recheck after each guest call. Storage, own descriptors and inherited
    // keys can all change without altering the logical length of the array.
    private void EmitNextArrayCandidate(TypeBuilder type, EmittedRuntime runtime)
    {
        var method = type.DefineMethod("NextArrayCandidate",
            MethodAttributes.Private | MethodAttributes.Static, _types.Int64,
            [runtime.ArrayStorage.Type, _types.Int64]);
        runtime.ArrayOperations.NextArrayCandidate = method;
        var il = method.GetILGenerator();
        var candidate = il.DeclareLocal(_types.Int64);
        var regular = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, runtime.ArrayStorage.NextPresentIndex);
        il.Emit(OpCodes.Stloc, candidate);
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Beq, regular);

        // Numeric arrays and custom prototype chains need ordinary reads.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, runtime.ArrayStorage.IsNumericGetter);
        il.Emit(OpCodes.Brtrue, regular);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.HasPrototypeEntry);
        il.Emit(OpCodes.Brtrue, regular);
        il.Emit(OpCodes.Ldsfld, runtime.ArrayOperations.PrototypeField);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPrototype);
        il.Emit(OpCodes.Ldsfld, runtime.ObjectPrototypes.Prototype);
        il.Emit(OpCodes.Bne_Un, regular);
        il.Emit(OpCodes.Ldsfld, runtime.ObjectPrototypes.Prototype);
        il.Emit(OpCodes.Call, runtime.DescriptorStorage.HasPrototypeEntry);
        il.Emit(OpCodes.Brtrue, regular);

        il.Emit(OpCodes.Ldarg_0);
        CheckKeys();
        il.Emit(OpCodes.Ldsfld, runtime.ArrayOperations.PrototypeField);
        CheckKeys();
        il.Emit(OpCodes.Ldsfld, runtime.ObjectPrototypes.Prototype);
        CheckKeys();
        il.Emit(OpCodes.Ldloc, candidate);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(regular);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ret);

        void CheckKeys()
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, candidate);
            il.Emit(OpCodes.Call, runtime.DescriptorStorage.NextIndexedOwnProperty);
            il.Emit(OpCodes.Stloc, candidate);
        }
    }
}
