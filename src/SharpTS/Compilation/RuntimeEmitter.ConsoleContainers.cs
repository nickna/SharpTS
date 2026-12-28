using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    // Read the accessor metadata itself. Neither a Promise result nor a
    // rejection reason should execute guest getters while being logged.
    private MethodBuilder EmitInspectionAccessor(TypeBuilder type, EmittedRuntime runtime)
    {
        var method = type.DefineMethod("InspectionAccessor", MethodAttributes.Private | MethodAttributes.Static,
            _types.String, [_types.Object, _types.String]);
        var il = method.GetILGenerator();
        var obj = il.DeclareLocal(runtime.ObjectStorage.Type);
        var unused = il.DeclareLocal(_types.Object);
        var noGetter = il.DefineLabel();
        var onlyGetter = il.DefineLabel();
        var ordinary = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, runtime.ObjectStorage.Type);
        il.Emit(OpCodes.Stloc, obj);
        Has(runtime.ObjectStorage.HasGetter, runtime.DescriptorStorage.TryGetGetter);
        il.Emit(OpCodes.Brfalse, noGetter);
        Has(runtime.ObjectStorage.HasSetter, runtime.DescriptorStorage.TryGetSetter);
        il.Emit(OpCodes.Brfalse, onlyGetter);
        il.Emit(OpCodes.Ldstr, "[Getter/Setter]");
        il.Emit(OpCodes.Ret);
        il.MarkLabel(onlyGetter);
        il.Emit(OpCodes.Ldstr, "[Getter]");
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noGetter);
        Has(runtime.ObjectStorage.HasSetter, runtime.DescriptorStorage.TryGetSetter);
        il.Emit(OpCodes.Brfalse, ordinary);
        il.Emit(OpCodes.Ldstr, "[Setter]");
        il.Emit(OpCodes.Ret);
        il.MarkLabel(ordinary);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        return method;

        void Has(MethodInfo hasLocal, MethodInfo tryGetDescriptor)
        {
            var checkLocal = il.DefineLabel();
            var hasObject = il.DefineLabel();
            var done = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, unused);
            il.Emit(OpCodes.Call, tryGetDescriptor);
            il.Emit(OpCodes.Brfalse, checkLocal);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Br, done);
            il.MarkLabel(checkLocal);
            il.Emit(OpCodes.Ldloc, obj);
            il.Emit(OpCodes.Brtrue_S, hasObject);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Br, done);
            il.MarkLabel(hasObject);
            il.Emit(OpCodes.Ldloc, obj);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, hasLocal);
            il.MarkLabel(done);
        }
    }

    private MethodBuilder EmitInspectSettlementContainer(TypeBuilder type, EmittedRuntime runtime,
        MethodBuilder inspectValue, MethodBuilder accessor, MethodBuilder reference, bool isArray)
    {
        var method = type.DefineMethod(isArray ? "InspectSettlementArray" : "InspectSettlementObject",
            MethodAttributes.Private | MethodAttributes.Static, _types.String, [_types.Object, _types.Int32, InspectionPathType.MakeByRefType()]);
        var il = method.GetILGenerator();
        var entries = il.DeclareLocal(_types.ListOfString);
        var key = il.DeclareLocal(_types.String);
        var start = il.DefineLabel();
        var haveEntries = il.DefineLabel();
        var concat = _types.GetMethod(_types.String, "Concat", _types.String, _types.String, _types.String);
        EmitEnterInspection(il, reference);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Ble, start);
        il.Emit(OpCodes.Ldstr, isArray ? "[Array]" : "[Object]");
        il.Emit(OpCodes.Ret);
        il.MarkLabel(start);
        il.Emit(OpCodes.Newobj, _types.ListOfStringDefaultCtor);
        il.Emit(OpCodes.Stloc, entries);
        if (isArray)
            EmitArrayEntries();
        else
            EmitObjectEntries();

        il.Emit(OpCodes.Ldloc, entries);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfString, "Count"));
        il.Emit(OpCodes.Brtrue, haveEntries);
        il.Emit(OpCodes.Ldstr, isArray ? "[]" : "{}");
        il.Emit(OpCodes.Ret);
        il.MarkLabel(haveEntries);
        il.Emit(OpCodes.Ldstr, isArray ? "[ " : "{ ");
        il.Emit(OpCodes.Ldstr, ", ");
        il.Emit(OpCodes.Ldloc, entries);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Join", _types.String, _types.IEnumerableOfString));
        il.Emit(OpCodes.Ldstr, isArray ? " ]" : " }");
        il.Emit(OpCodes.Call, concat);
        EmitInspectionPrefix(il, reference);
        il.Emit(OpCodes.Ret);
        return method;

        void AddEntry(Action loadStoredValue)
        {
            var ready = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, entries);
            if (!isArray)
            {
                il.Emit(OpCodes.Ldloc, key);
                il.Emit(OpCodes.Ldstr, ": ");
            }
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, key);
            il.Emit(OpCodes.Call, accessor);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brtrue, ready);
            il.Emit(OpCodes.Pop);
            loadStoredValue();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, inspectValue);
            il.MarkLabel(ready);
            if (!isArray) il.Emit(OpCodes.Call, concat);
            il.Emit(OpCodes.Callvirt, _types.ListOfStringAdd);
        }

        void EmitObjectEntries()
        {
            var fields = il.DeclareLocal(_types.DictionaryStringObject);
            var keys = il.DeclareLocal(_types.ListOfObject);
            var index = il.DeclareLocal(_types.Int32);
            var value = il.DeclareLocal(_types.Object);
            var enumerate = il.DefineLabel();
            var next = il.DefineLabel();
            var done = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
            il.Emit(OpCodes.Stloc, fields);
            il.Emit(OpCodes.Ldloc, fields);
            il.Emit(OpCodes.Brtrue, enumerate);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, runtime.ObjectStorage.Type);
            il.Emit(OpCodes.Callvirt, runtime.ObjectStorage.FieldsGetter);
            il.Emit(OpCodes.Stloc, fields);
            il.MarkLabel(enumerate);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Call, runtime.ObjectKeys.Keys);
            il.Emit(OpCodes.Stloc, keys);
            il.MarkLabel(next);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldloc, keys);
            il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
            il.Emit(OpCodes.Bge, done);
            il.Emit(OpCodes.Ldloc, keys);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Item"));
            il.Emit(OpCodes.Castclass, _types.String);
            il.Emit(OpCodes.Stloc, key);
            AddEntry(() =>
            {
                il.Emit(OpCodes.Ldloc, fields);
                il.Emit(OpCodes.Ldloc, key);
                il.Emit(OpCodes.Ldloca, value);
                il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject,
                    "TryGetValue", _types.String, _types.Object.MakeByRefType()));
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ldloc, value);
            });
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, index);
            il.Emit(OpCodes.Br, next);
            il.MarkLabel(done);
        }

        void EmitArrayEntries()
        {
            var storage = runtime.ArrayStorage;
            var array = il.DeclareLocal(storage.Type);
            var length = il.DeclareLocal(_types.Int64);
            var index = il.DeclareLocal(_types.Int64);
            var previous = il.DeclareLocal(_types.Int64);
            var next = il.DefineLabel();
            var scan = il.DefineLabel();
            var found = il.DefineLabel();
            var read = il.DefineLabel();
            var done = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, storage.Type);
            il.Emit(OpCodes.Stloc, array);
            il.Emit(OpCodes.Ldloc, array);
            il.Emit(OpCodes.Callvirt, storage.LongLengthGetter);
            il.Emit(OpCodes.Stloc, length);
            il.MarkLabel(next);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldloc, length);
            il.Emit(OpCodes.Bge, done);
            il.Emit(OpCodes.Ldloc, entries);
            il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfString, "Count"));
            il.Emit(OpCodes.Ldc_I4, 100);
            il.Emit(OpCodes.Blt, scan);
            AppendCount(length, index, "... ", " more item", " more items");
            il.Emit(OpCodes.Br, done);

            // Packed doubles can be read in place. For a sparse tail,
            // combine stored indices and descriptors without walking holes.
            il.MarkLabel(scan);
            il.Emit(OpCodes.Ldloc, array);
            il.Emit(OpCodes.Callvirt, storage.IsNumericGetter);
            il.Emit(OpCodes.Brtrue, read);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Stloc, previous);
            var seek = il.DefineLabel();
            il.MarkLabel(seek);
            il.Emit(OpCodes.Ldloc, array);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldloc, array);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Callvirt, storage.NextPresentIndex);
            il.Emit(OpCodes.Ldloc, length);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.Math, "Min", _types.Int64, _types.Int64));
            il.Emit(OpCodes.Call, runtime.DescriptorStorage.NextIndexedOwnProperty);
            il.Emit(OpCodes.Stloc, index);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldloc, length);
            il.Emit(OpCodes.Bge, found);
            il.Emit(OpCodes.Ldloc, array);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Callvirt, storage.HasIndex);
            il.Emit(OpCodes.Brtrue, found);
            il.Emit(OpCodes.Ldloc, array);
            il.Emit(OpCodes.Ldloca, index);
            il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int64, "ToString"));
            il.Emit(OpCodes.Call, runtime.DescriptorStorage.GetPropertyDescriptor);
            il.Emit(OpCodes.Brtrue, found);
            Increment();
            il.Emit(OpCodes.Br, seek);

            il.MarkLabel(found);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldloc, previous);
            il.Emit(OpCodes.Beq, read);
            AppendCount(index, previous, "<", " empty item>", " empty items>");
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldloc, length);
            il.Emit(OpCodes.Bge, done);

            il.MarkLabel(read);
            il.Emit(OpCodes.Ldloca, index);
            il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int64, "ToString"));
            il.Emit(OpCodes.Stloc, key);
            AddEntry(() =>
            {
                il.Emit(OpCodes.Ldloc, array);
                il.Emit(OpCodes.Ldloc, index);
                il.Emit(OpCodes.Callvirt, storage.GetLong);
            });
            Increment();
            il.Emit(OpCodes.Br, next);
            il.MarkLabel(done);

            void Increment()
            {
                il.Emit(OpCodes.Ldloc, index);
                il.Emit(OpCodes.Ldc_I4_1);
                il.Emit(OpCodes.Conv_I8);
                il.Emit(OpCodes.Add);
                il.Emit(OpCodes.Stloc, index);
            }
        }

        void AppendCount(LocalBuilder end, LocalBuilder first, string prefix, string singular, string plural)
        {
            var count = il.DeclareLocal(_types.Int64);
            var many = il.DefineLabel();
            var append = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, end);
            il.Emit(OpCodes.Ldloc, first);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, count);
            il.Emit(OpCodes.Ldloc, entries);
            il.Emit(OpCodes.Ldstr, prefix);
            il.Emit(OpCodes.Ldloca, count);
            il.Emit(OpCodes.Call, _types.GetMethodNoParams(_types.Int64, "ToString"));
            il.Emit(OpCodes.Ldloc, count);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Bne_Un, many);
            il.Emit(OpCodes.Ldstr, singular);
            il.Emit(OpCodes.Br, append);
            il.MarkLabel(many);
            il.Emit(OpCodes.Ldstr, plural);
            il.MarkLabel(append);
            il.Emit(OpCodes.Call, concat);
            il.Emit(OpCodes.Callvirt, _types.ListOfStringAdd);
        }
    }
}
