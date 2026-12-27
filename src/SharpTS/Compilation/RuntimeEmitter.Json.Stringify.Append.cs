using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private readonly record struct AppendJsonNumberHelperInputs(EmittedNumberRuntime Numbers);

    private readonly record struct AppendJsonValueHelperInputs(
        EmittedArrayStorageRuntime ArrayStorage,
        TypeBuilder BoundTSFunctionType,
        MethodBuilder CreateException,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        MethodBuilder GetKeys,
        MethodBuilder GetProperty,
        Type IHasFieldsInterface,
        MethodBuilder InvokeMethodUnwrapped,
        MethodBuilder InvokeMethodValue,
        EmittedNumberRuntime Numbers,
        EmittedNumericCoercionRuntime NumericCoercion,
        EmittedObjectStorageRuntime ObjectStorage,
        EmittedStringCoercionRuntime StringCoercion,
        TypeBuilder TSFunctionType,
        MethodBuilder TSObjectMergeEnumerable,
        EmittedPromiseRuntime? Promise,
        Type? TSRegExpType,
        TypeBuilder TSSymbolType,
        ConstructorBuilder TSTypeErrorCtor,
        MethodBuilder TypeOf,
        Type UndefinedType,
        MethodInfo? NativeProxyRejection
    );

    private readonly record struct AppendJsonArrayInputs(EmittedArrayStorageRuntime ArrayStorage);

    private readonly record struct AppendJsonObjectInputs(
        EmittedDescriptorStorageRuntime DescriptorStorage,
        MethodBuilder GetKeys,
        MethodBuilder GetProperty
    );


    /// <summary>
    /// Emits integer-valued finite doubles directly into a StringBuilder-owned
    /// span. Other numbers retain the shared ECMAScript formatter.
    /// </summary>
    private MethodBuilder EmitAppendJsonNumberHelper(
        TypeBuilder typeBuilder,
        EmittedJsonImplementation json, AppendJsonNumberHelperInputs inputs)
    {
        if (json.IsAppendNumberDeclared)
            return json.AppendNumber;

        var method = typeBuilder.DefineMethod(
            "AppendJsonNumber",
            MethodAttributes.Private | MethodAttributes.Static,
            _types.Void,
            [_types.StringBuilder, _types.Double]);
        method.SetImplementationFlags(MethodImplAttributes.AggressiveInlining);
        json.AppendNumber = method;

        var numberBufferField = typeBuilder.DefineField(
            "_jsonNumberBuffer",
            typeof(char[]),
            FieldAttributes.Private | FieldAttributes.Static);
        numberBufferField.SetCustomAttribute(
            typeof(ThreadStaticAttribute).GetConstructor(Type.EmptyTypes)!,
            CustomAttributeEncoder.EmptyBlob);

        var il = method.GetILGenerator();
        var spanLocal = il.DeclareLocal(typeof(Span<char>));
        var bufferLocal = il.DeclareLocal(typeof(char[]));
        var formatLocal = il.DeclareLocal(typeof(ReadOnlySpan<char>));
        var charsWrittenLocal = il.DeclareLocal(_types.Int32);
        var integerLocal = il.DeclareLocal(typeof(long));
        var appendNull = il.DefineLabel();
        var fallback = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsNaN", [_types.Double]));
        il.Emit(OpCodes.Brtrue, appendNull);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsInfinity", [_types.Double]));
        il.Emit(OpCodes.Brtrue, appendNull);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, typeof(Math).GetMethod("Truncate", [typeof(double)])!);
        il.Emit(OpCodes.Bne_Un, fallback);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, typeof(Math).GetMethod("Abs", [typeof(double)])!);
        il.Emit(OpCodes.Ldc_R8, 9_007_199_254_740_992.0);
        il.Emit(OpCodes.Bge_Un, fallback);

        // Reuse a bounded per-thread maximum-width buffer. Formatting and
        // StringBuilder.Append(char[], start, count) create no child string.
        var bufferReady = il.DefineLabel();
        il.Emit(OpCodes.Ldsfld, numberBufferField);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brtrue, bufferReady);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldc_I4, 20);
        il.Emit(OpCodes.Newarr, _types.Char);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stsfld, numberBufferField);
        il.MarkLabel(bufferReady);
        il.Emit(OpCodes.Stloc, bufferLocal);
        il.Emit(OpCodes.Ldloc, bufferLocal);
        il.Emit(OpCodes.Call, typeof(Span<char>).GetMethod(
            "op_Implicit",
            [typeof(char[])])!);
        il.Emit(OpCodes.Stloc, spanLocal);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Conv_I8);
        il.Emit(OpCodes.Stloc, integerLocal);
        il.Emit(OpCodes.Ldloca, formatLocal);
        il.Emit(OpCodes.Initobj, typeof(ReadOnlySpan<char>));
        il.Emit(OpCodes.Ldloca, integerLocal);
        il.Emit(OpCodes.Ldloc, spanLocal);
        il.Emit(OpCodes.Ldloca, charsWrittenLocal);
        il.Emit(OpCodes.Ldloc, formatLocal);
        il.Emit(OpCodes.Call, typeof(CultureInfo).GetProperty("InvariantCulture")!.GetGetMethod()!);
        il.Emit(OpCodes.Call, typeof(long).GetMethod(
            "TryFormat",
            [
                typeof(Span<char>),
                typeof(int).MakeByRefType(),
                typeof(ReadOnlySpan<char>),
                typeof(IFormatProvider)
            ])!);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, bufferLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, charsWrittenLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder,
            "Append",
            [typeof(char[]), _types.Int32, _types.Int32])!);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(appendNull);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "null");
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder, "Append", [_types.String]));
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(fallback);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.Numbers.Format);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder, "Append", [_types.String]));
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
        return method;
    }

    /// <summary>
    /// Emits the no-replacer/no-space single-destination serializer. One root
    /// builder owns the complete result; recursive calls append into it and
    /// return false only for JSON-undefined values.
    /// </summary>
    private MethodBuilder EmitAppendJsonValueHelper(
        TypeBuilder typeBuilder,
        EmittedJsonImplementation json, AppendJsonValueHelperInputs inputs)
    {
        if (json.IsAppendValueDeclared)
            return json.AppendValue;

        var appendNumber = EmitAppendJsonNumberHelper(typeBuilder, json, new AppendJsonNumberHelperInputs(inputs.Numbers));
        var method = typeBuilder.DefineMethod(
            "AppendJsonValue",
            MethodAttributes.Private | MethodAttributes.Static,
            _types.Boolean,
            [
                _types.StringBuilder, // destination
                _types.Object,        // value
                _types.Int32,         // depth
                _types.String,        // string/root key (null for array indices)
                _types.Int32,         // array index
                _types.Boolean,       // key is array index
                _types.Boolean,       // emit object-property prefix
                _types.Boolean,       // prefix needs comma
                JsonPathType.MakeByRefType()
            ]);
        json.AppendValue = method;

        var il = method.GetILGenerator();
        var valueLocal = il.DeclareLocal(_types.Object);
        var allowPooledKeysLocal = il.DeclareLocal(_types.Boolean);
        var rawJsonLabel = il.DefineLabel();
        var nullLabel = il.DefineLabel();
        var boolLabel = il.DefineLabel();
        var numberLabel = il.DefineLabel();
        var stringLabel = il.DefineLabel();
        var arrayLabel = il.DefineLabel();
        var objectLabel = il.DefineLabel();
        var classLabel = il.DefineLabel();
        var emptyObjectLabel = il.DefineLabel();
        var falseLabel = il.DefineLabel();
        var dispatchLabel = il.DefineLabel();

        var depthOk = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4, 512);
        il.Emit(OpCodes.Blt, depthOk);
        GuestErrorEmitter.ThrowError(il, inputs.CreateException, inputs.TSTypeErrorCtor, "Converting circular structure to JSON");
        il.MarkLabel(depthOk);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stloc, valueLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, allowPooledKeysLocal);

        // Undefined is the only ordinary false result: roots map it to the
        // singleton, arrays substitute null, and objects omit the property.
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, falseLabel);

        EmitToJsonCheck(
            il,
            valueLocal,
            json,
            new ToJsonCheckInputs(
                inputs.GetProperty,
                inputs.InvokeMethodValue,
                inputs.TSSymbolType,
                inputs.TypeOf,
                inputs.UndefinedType
            ),
            keyArgIndex: 3,
            keyIndexArgIndex: 4,
            keyIsIndexArgIndex: 5,
            append: (dispatchLabel, inputs.Promise, emptyObjectLabel)
        );

        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, falseLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Brfalse, dispatchLabel);

        // Callable and symbol values serialize as undefined.
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, inputs.TSSymbolType);
        il.Emit(OpCodes.Brtrue, falseLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Call, inputs.TypeOf);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, falseLabel);

        EmitBoxedPrimitiveJsonCoerce(
            il,
            valueLocal,
            new BoxedPrimitiveJsonCoerceInputs(
                inputs.GetProperty,
                inputs.NumericCoercion,
                inputs.ObjectStorage,
                inputs.StringCoercion
            )
        );
        // Check the value returned by toJSON before enumerating any keys or
        // materializing a proxy into a fresh dictionary.
        il.Emit(OpCodes.Ldarg, 8);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, json.EnterValue);

        // Ordinary containers cannot be BigInts or proxies. After unboxing,
        // avoid reflecting on their runtime type names at every nesting level.
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, dispatchLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brtrue, dispatchLabel);
        EmitBigIntCheck(il, valueLocal, new BigIntCheckInputs(inputs.CreateException, inputs.TSTypeErrorCtor));

        var notProxy = il.DefineLabel();
        EmitProxyMaterializeForJson(
            il,
            valueLocal,
            notProxy,
            new ProxyMaterializeForJsonInputs(inputs.InvokeMethodUnwrapped, NativeProxyRejection: inputs.NativeProxyRejection)
        );
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, allowPooledKeysLocal);
        il.Emit(OpCodes.Br, dispatchLabel);
        il.MarkLabel(notProxy);

        // Nothing below can produce JSON-undefined, so the object-property
        // prefix is safe to append exactly once now.
        il.MarkLabel(dispatchLabel);
        EmitAppendJsonPropertyPrefix(il, json);

        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Brfalse, nullLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, json.RawJsonType);
        il.Emit(OpCodes.Brtrue, rawJsonLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brtrue, boolLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brtrue, numberLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brtrue, stringLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, _types.ListOfObject);
        il.Emit(OpCodes.Brtrue, arrayLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Brtrue, objectLabel);
        if (inputs.TSRegExpType is not null)
        {
            il.Emit(OpCodes.Ldloc, valueLocal);
            il.Emit(OpCodes.Isinst, inputs.TSRegExpType);
            il.Emit(OpCodes.Brtrue, emptyObjectLabel);
        }
        EmitJsonObjectCheck(il, valueLocal, classLabel, inputs.IHasFieldsInterface, inputs.Promise,
            (inputs.DescriptorStorage.HasPropertyDescriptors, emptyObjectLabel));
        il.Emit(OpCodes.Br, nullLabel);

        il.MarkLabel(rawJsonLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Castclass, json.RawJsonType);
        il.Emit(OpCodes.Callvirt, json.RawJsonTextGetter);
        EmitStringBuilderAppendString(il);
        EmitTrueReturn(il);

        il.MarkLabel(nullLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "null");
        EmitStringBuilderAppendString(il);
        EmitTrueReturn(il);

        il.MarkLabel(boolLabel);
        var appendFalse = il.DefineLabel();
        var boolDone = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Brfalse, appendFalse);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "true");
        EmitStringBuilderAppendString(il);
        il.Emit(OpCodes.Br, boolDone);
        il.MarkLabel(appendFalse);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "false");
        EmitStringBuilderAppendString(il);
        il.MarkLabel(boolDone);
        EmitTrueReturn(il);

        il.MarkLabel(numberLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Call, appendNumber);
        EmitTrueReturn(il);

        il.MarkLabel(stringLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Call, json.AppendEscapedString!);
        EmitTrueReturn(il);

        il.MarkLabel(arrayLabel);
        EmitAppendJsonArray(il, method, valueLocal, new AppendJsonArrayInputs(inputs.ArrayStorage));

        il.MarkLabel(objectLabel);
        EmitAppendJsonObject(
            il,
            method,
            valueLocal,
            allowPooledKeysLocal,
            json,
            new AppendJsonObjectInputs(inputs.DescriptorStorage, inputs.GetKeys, inputs.GetProperty)
        );

        il.MarkLabel(classLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, allowPooledKeysLocal);
        il.Emit(OpCodes.Br, objectLabel);

        il.MarkLabel(emptyObjectLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "{}");
        EmitStringBuilderAppendString(il);
        EmitTrueReturn(il);

        il.MarkLabel(falseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private void EmitAppendJsonPropertyPrefix(ILGenerator il, EmittedJsonImplementation json)
    {
        var noPrefix = il.DefineLabel();
        var noComma = il.DefineLabel();
        il.Emit(OpCodes.Ldarg, 6);
        il.Emit(OpCodes.Brfalse, noPrefix);
        il.Emit(OpCodes.Ldarg, 7);
        il.Emit(OpCodes.Brfalse, noComma);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, (int)',');
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder, "Append", [_types.Char]));
        il.Emit(OpCodes.Pop);
        il.MarkLabel(noComma);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Call, json.AppendEscapedString!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, (int)':');
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder, "Append", [_types.Char]));
        il.Emit(OpCodes.Pop);
        il.MarkLabel(noPrefix);
    }

    private void EmitAppendJsonArray(
        ILGenerator il,
        MethodBuilder appendValue,
        LocalBuilder valueLocal,
        AppendJsonArrayInputs inputs)
    {
        var arrayLocal = il.DeclareLocal(_types.ListOfObject);
        var indexLocal = il.DeclareLocal(_types.Int32);
        var loop = il.DefineLabel();
        var end = il.DefineLabel();
        var noComma = il.DefineLabel();
        var notHole = il.DefineLabel();
        var appended = il.DefineLabel();

        EmitDeoptIfNumericArrayStorage(il, inputs.ArrayStorage, () => il.Emit(OpCodes.Ldloc, valueLocal));
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);
        il.Emit(OpCodes.Stloc, arrayLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, (int)'[');
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder, "Append", [_types.Char]));
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, indexLocal);

        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, arrayLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Bge, end);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Brfalse, noComma);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, (int)',');
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder, "Append", [_types.Char]));
        il.Emit(OpCodes.Pop);
        il.MarkLabel(noComma);

        il.Emit(OpCodes.Ldloc, arrayLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.ListOfObject, "get_Item", [_types.Int32]));
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.HoleType);
        il.Emit(OpCodes.Brfalse, notHole);
        EmitAppendNullLiteral(il);
        il.Emit(OpCodes.Br, appended);

        il.MarkLabel(notHole);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, arrayLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.ListOfObject, "get_Item", [_types.Int32]));
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg, 8);
        il.Emit(OpCodes.Call, appendValue);
        il.Emit(OpCodes.Brtrue, appended);
        EmitAppendNullLiteral(il);

        il.MarkLabel(appended);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, loop);

        il.MarkLabel(end);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, (int)']');
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder, "Append", [_types.Char]));
        il.Emit(OpCodes.Pop);
        EmitTrueReturn(il);
    }

    private void EmitAppendJsonObject(
        ILGenerator il,
        MethodBuilder appendValue,
        LocalBuilder valueLocal,
        LocalBuilder allowPooledKeysLocal,
        EmittedJsonImplementation json, AppendJsonObjectInputs inputs)
    {
        var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        var keysLocal = il.DeclareLocal(_types.ListOfObject);
        var keyLocal = il.DeclareLocal(_types.String);
        var dictValueLocal = il.DeclareLocal(_types.Object);
        var indexLocal = il.DeclareLocal(_types.Int32);
        var firstLocal = il.DeclareLocal(_types.Boolean);
        var rentedLocal = il.DeclareLocal(_types.Boolean);
        var fallbackSnapshot = il.DefineLabel();
        var snapshotReady = il.DefineLabel();

        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, _types.DictionaryStringObject);
        il.Emit(OpCodes.Stloc, dictLocal);
        il.Emit(OpCodes.Ldloc, allowPooledKeysLocal);
        il.Emit(OpCodes.Brfalse, fallbackSnapshot);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPropertyDescriptors);
        il.Emit(OpCodes.Brtrue, fallbackSnapshot);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Call, json.TryRentDictionaryKeys!);
        il.Emit(OpCodes.Stloc, keysLocal);
        il.Emit(OpCodes.Ldloc, keysLocal);
        il.Emit(OpCodes.Brfalse, fallbackSnapshot);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, rentedLocal);
        il.Emit(OpCodes.Br, snapshotReady);

        il.MarkLabel(fallbackSnapshot);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Call, inputs.GetKeys);
        il.Emit(OpCodes.Stloc, keysLocal);
        il.MarkLabel(snapshotReady);

        var cleanupDone = il.DefineLabel();
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, (int)'{');
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder, "Append", [_types.Char]));
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, firstLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, indexLocal);

        var loop = il.DefineLabel();
        var end = il.DefineLabel();
        var generalRead = il.DefineLabel();
        var valueReady = il.DefineLabel();
        var omitted = il.DefineLabel();
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, keysLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Bge, end);
        il.Emit(OpCodes.Ldloc, keysLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.ListOfObject, "get_Item", [_types.Int32]));
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Stloc, keyLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);

        il.Emit(OpCodes.Ldloc, rentedLocal);
        il.Emit(OpCodes.Brfalse, generalRead);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, dictValueLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.DictionaryStringObject,
            "TryGetValue",
            [_types.String, _types.Object.MakeByRefType()])!);
        il.Emit(OpCodes.Brtrue, valueReady);
        il.MarkLabel(generalRead);
        EmitJsonObjectPropertyRead(il, dictLocal, valueLocal, keyLocal, json, inputs.GetProperty);
        il.Emit(OpCodes.Stloc, dictValueLocal);
        il.MarkLabel(valueReady);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, dictValueLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldloc, firstLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Ldarg, 8);
        il.Emit(OpCodes.Call, appendValue);
        il.Emit(OpCodes.Brfalse, omitted);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, firstLocal);
        il.MarkLabel(omitted);
        il.Emit(OpCodes.Br, loop);

        il.MarkLabel(end);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, (int)'}');
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder, "Append", [_types.Char]));
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Leave, cleanupDone);

        il.BeginFinallyBlock();
        var notRented = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, rentedLocal);
        il.Emit(OpCodes.Brfalse, notRented);
        il.Emit(OpCodes.Ldloc, keysLocal);
        il.Emit(OpCodes.Call, json.ReturnDictionaryKeys!);
        il.MarkLabel(notRented);
        il.EndExceptionBlock();

        il.MarkLabel(cleanupDone);
        EmitTrueReturn(il);
    }

    private void EmitAppendNullLiteral(ILGenerator il)
    {
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "null");
        EmitStringBuilderAppendString(il);
    }

    private void EmitStringBuilderAppendString(ILGenerator il)
    {
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder, "Append", [_types.String]));
        il.Emit(OpCodes.Pop);
    }

    private static void EmitTrueReturn(ILGenerator il)
    {
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
    }
}
