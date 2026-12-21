using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private readonly record struct TSRawJsonClassInputs(
        EmittedDescriptorStorageRuntime DescriptorStorage,
        EmittedObjectStorageRuntime ObjectStorage
    );

    private readonly record struct JsonRawJsonMethodsInputs(
        MethodBuilder CreateException,
        MethodBuilder Freeze,
        EmittedStringCoercionRuntime StringCoercion,
        ConstructorBuilder TSSyntaxErrorCtor
    );

    private void EmitTSRawJsonClass(ModuleBuilder moduleBuilder, EmittedJsonImplementation json, TSRawJsonClassInputs inputs)
    {
        var type = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$RawJSON",
            TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed,
            inputs.ObjectStorage.Type);
        json.RawJsonType = type;

        var textField = type.DefineField("_rawText", _types.String,
            FieldAttributes.Private | FieldAttributes.InitOnly);
        var ctor = type.DefineConstructor(MethodAttributes.Public,
            CallingConventions.Standard, [_types.String]);
        json.RawJsonConstructor = ctor;
        var il = ctor.GetILGenerator();

        // base(new Dictionary { ["rawJSON"] = text })
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Newobj, _types.DictionaryStringObjectCtor);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldstr, "rawJSON");
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.DictionaryStringObject,
            "set_Item", _types.String, _types.Object));
        il.Emit(OpCodes.Call, inputs.ObjectStorage.Constructor);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, textField);

        // Install the null prototype before the factory freezes this object.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.SetPrototype);
        il.Emit(OpCodes.Ret);

        var getter = type.DefineMethod("get_RawText",
            MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
            _types.String, Type.EmptyTypes);
        json.RawJsonTextGetter = getter;
        var getterIl = getter.GetILGenerator();
        getterIl.Emit(OpCodes.Ldarg_0);
        getterIl.Emit(OpCodes.Ldfld, textField);
        getterIl.Emit(OpCodes.Ret);
        type.CreateType();
    }

    private void EmitJsonRawJsonMethods(TypeBuilder typeBuilder, EmittedJsonImplementation json, JsonRawJsonMethodsInputs inputs)
    {
        var raw = typeBuilder.DefineMethod("JsonRawJSON",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object]);
        json.RawJson = raw;
        var il = raw.GetILGenerator();
        var text = il.DeclareLocal(_types.String);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Stloc, text);

        var invalidBoundary = il.DefineLabel();
        var boundaryOk = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetGetMethod()!);
        il.Emit(OpCodes.Brfalse, invalidBoundary);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.String, "Trim"));
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brtrue, boundaryOk);
        il.MarkLabel(invalidBoundary);
        GuestErrorEmitter.ThrowError(il, inputs.CreateException, inputs.TSSyntaxErrorCtor, "Invalid raw JSON text");
        il.MarkLabel(boundaryOk);

        // Reject containers by syntax. Parsed objects may be dictionaries,
        // compact records or ordinary objects depending on the input's origin.
        var first = il.DeclareLocal(_types.Char);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "get_Chars", _types.Int32));
        il.Emit(OpCodes.Stloc, first);
        foreach (var opener in new[] { '{', '[' })
        {
            il.Emit(OpCodes.Ldloc, first);
            il.Emit(OpCodes.Ldc_I4, (int)opener);
            il.Emit(OpCodes.Beq, invalidBoundary);
        }

        // Validate the entire token but retain the original spelling.
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Call, json.Parse);
        il.Emit(OpCodes.Pop);

        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Newobj, json.RawJsonConstructor);
        // Update the ordinary object integrity tables as well as the storage
        // flags so descriptors, mutation checks and Object.isFrozen agree.
        il.Emit(OpCodes.Call, inputs.Freeze);
        il.Emit(OpCodes.Ret);

        var isRaw = typeBuilder.DefineMethod("JsonIsRawJSON",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object]);
        json.IsRawJson = isRaw;
        il = isRaw.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, json.RawJsonType);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Cgt_Un);
        il.Emit(OpCodes.Box, _types.Boolean);
        il.Emit(OpCodes.Ret);
    }
}
