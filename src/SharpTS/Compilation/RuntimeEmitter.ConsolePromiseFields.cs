using System.Reflection;
using System.Reflection.Emit;
using System.Text.RegularExpressions;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    // Extend the immutable "Promise { ... }" status before its closing brace.
    // Read stored descriptors directly. Accessors and .then must never run.
    private MethodBuilder EmitAppendPromiseFields(TypeBuilder type, EmittedRuntime runtime, MethodBuilder inspect)
    {
        var method = type.DefineMethod("AppendPromiseFields", MethodAttributes.Private | MethodAttributes.Static,
            _types.String, [_types.String, _types.Object, _types.Int32, InspectionPathType.MakeByRefType()]);
        var il = method.GetILGenerator();
        var storage = runtime.DescriptorStorage;
        var symbols = il.DeclareLocal(_types.DictionaryObjectObject);
        var keys = il.DeclareLocal(_types.ListOfObject);
        var index = il.DeclareLocal(_types.Int32);
        var key = il.DeclareLocal(_types.Object);
        var descriptor = il.DeclareLocal(storage.DescriptorType);
        var output = il.DeclareLocal(_types.StringBuilder);
        var enumerate = il.DefineLabel();
        var next = il.DefineLabel();
        var symbol = il.DefineLabel();
        var check = il.DefineLabel();
        var append = il.DefineLabel();
        var end = il.DefineLabel();
        var unchanged = il.DefineLabel();

        // Most Promises have no fields even after one has been decorated.
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.Symbols.TryGetStorage);
        il.Emit(OpCodes.Stloc, symbols);
        il.Emit(OpCodes.Ldloc, symbols);
        il.Emit(OpCodes.Brtrue, enumerate);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, storage.HasPropertyDescriptors);
        il.Emit(OpCodes.Brfalse, unchanged);

        il.MarkLabel(enumerate);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.ObjectKeys.Keys);
        il.Emit(OpCodes.Stloc, keys);
        il.Emit(OpCodes.Ldloc, symbols);
        il.Emit(OpCodes.Brfalse, next);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Ldloc, symbols);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.DictionaryObjectObject, "Keys"));
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "AddRange", _types.IEnumerableOfObject));

        il.MarkLabel(next);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
        il.Emit(OpCodes.Bge, end);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Item"));
        il.Emit(OpCodes.Stloc, key);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);

        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, symbol);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Call, storage.GetPropertyDescriptor);
        il.Emit(OpCodes.Br, check);
        il.MarkLabel(symbol);
        il.Emit(OpCodes.Ldloc, symbols);
        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.DictionaryObjectObject, "Item"));
        // Built-in symbol slots without a descriptor are non-enumerable.
        il.Emit(OpCodes.Isinst, storage.DescriptorType);
        il.MarkLabel(check);
        il.Emit(OpCodes.Stloc, descriptor);
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Brfalse, next);
        Load(storage.DescriptorEnumerable);
        il.Emit(OpCodes.Brfalse, next);

        il.Emit(OpCodes.Ldloc, output);
        il.Emit(OpCodes.Brtrue, append);
        il.Emit(OpCodes.Newobj, _types.StringBuilderDefaultCtor);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.String, "Length"));
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String, _types.Int32, _types.Int32));
        il.Emit(OpCodes.Stloc, output);

        il.MarkLabel(append);
        il.Emit(OpCodes.Ldloc, output);
        il.Emit(OpCodes.Ldstr, ", ");
        Append();
        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Call, EmitInspectionFieldKey(type, runtime.Symbols));
        Append();
        il.Emit(OpCodes.Ldstr, ": ");
        Append();

        var value = il.DefineLabel();
        var noGetter = il.DefineLabel();
        var data = il.DefineLabel();
        var getter = il.DefineLabel();
        BranchIfMissing(storage.DescriptorGetter, noGetter);
        BranchIfMissing(storage.DescriptorSetter, getter);
        il.Emit(OpCodes.Ldstr, "[Getter/Setter]");
        il.Emit(OpCodes.Br, value);
        il.MarkLabel(getter);
        il.Emit(OpCodes.Ldstr, "[Getter]");
        il.Emit(OpCodes.Br, value);
        il.MarkLabel(noGetter);
        BranchIfMissing(storage.DescriptorSetter, data);
        il.Emit(OpCodes.Ldstr, "[Setter]");
        il.Emit(OpCodes.Br, value);

        il.MarkLabel(data);
        // An explicitly undefined accessor occupies a descriptor slot but
        // has neither a callable getter nor a callable setter.
        var ordinary = il.DefineLabel();
        var emptyAccessor = il.DefineLabel();
        Load(storage.DescriptorGetter);
        il.Emit(OpCodes.Brtrue, emptyAccessor);
        Load(storage.DescriptorSetter);
        il.Emit(OpCodes.Brfalse, ordinary);
        il.MarkLabel(emptyAccessor);
        il.Emit(OpCodes.Ldstr, "undefined");
        il.Emit(OpCodes.Br, value);
        il.MarkLabel(ordinary);
        Load(storage.DescriptorValue);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Call, inspect);
        il.MarkLabel(value);
        Append();
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Br, next);

        il.MarkLabel(end);
        il.Emit(OpCodes.Ldloc, output);
        il.Emit(OpCodes.Brfalse, unchanged);
        il.Emit(OpCodes.Ldloc, output);
        il.Emit(OpCodes.Ldstr, " }");
        Append();
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.StringBuilder, "ToString"));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(unchanged);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ret);
        return method;

        void Load(PropertyInfo property)
        {
            il.Emit(OpCodes.Ldloc, descriptor);
            il.Emit(OpCodes.Callvirt, property.GetGetMethod()!);
        }

        void BranchIfMissing(PropertyInfo property, Label target)
        {
            Load(property);
            il.Emit(OpCodes.Brfalse, target);
            Load(property);
            il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
            il.Emit(OpCodes.Brtrue, target);
        }

        void Append() => il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.StringBuilder, "Append", _types.String));
    }

    private MethodBuilder EmitInspectionFieldKey(TypeBuilder type, EmittedSymbolRuntime symbols)
    {
        var method = type.DefineMethod("InspectionFieldKey", MethodAttributes.Private | MethodAttributes.Static,
            _types.String, [_types.Object]);
        var il = method.GetILGenerator();
        var name = il.DeclareLocal(_types.String);
        var normal = il.DefineLabel();
        var test = il.DefineLabel();
        var quote = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Stloc, name);
        il.Emit(OpCodes.Ldloc, name);
        il.Emit(OpCodes.Brtrue, normal);
        il.Emit(OpCodes.Ldstr, "[");
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, symbols.Type);
        il.Emit(OpCodes.Callvirt, symbols.ToStringMethod);
        il.Emit(OpCodes.Ldstr, "]");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String, _types.String));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(normal);
        il.Emit(OpCodes.Ldloc, name);
        il.Emit(OpCodes.Ldstr, "__proto__");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brfalse, test);
        il.Emit(OpCodes.Ldstr, "['__proto__']");
        il.Emit(OpCodes.Ret);
        il.MarkLabel(test);
        il.Emit(OpCodes.Ldloc, name);
        il.Emit(OpCodes.Ldstr, @"\A[A-Za-z_][A-Za-z_0-9]*\z");
        il.Emit(OpCodes.Call, _types.GetMethod(typeof(Regex), "IsMatch", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, quote);
        il.Emit(OpCodes.Ldloc, name);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(quote);
        EmitQuotedInspectionString(il);
        return method;
    }
}
