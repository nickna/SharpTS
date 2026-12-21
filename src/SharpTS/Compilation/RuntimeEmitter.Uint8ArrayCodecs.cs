using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private static readonly string[] Uint8ArrayInstanceCodecs =
        ["toHex", "toBase64", "setFromHex", "setFromBase64"];
    private static readonly string[] Uint8ArrayPrototypeMembers = ["constructor", .. Uint8ArrayInstanceCodecs];

    private void EmitUint8ArrayCodecs(TypeBuilder owner, EmittedRuntime runtime,
        FieldBuilder prototype, ILGenerator initializer)
    {
        var arrays = runtime.TypedArrays.RequireImplementation();
        var storage = runtime.DescriptorStorage;
        var descriptor = initializer.DeclareLocal(storage.DescriptorType);
        var setItem = _types.GetMethod(_types.DictionaryStringObject, "set_Item", _types.String, _types.Object);
        var hexDecoder = EmitUint8HexDecoder(owner);
        var base64Decoder = EmitUint8Base64Decoder(owner);

        foreach (string name in Uint8ArrayInstanceCodecs)
        {
            var helper = EmitMethod(name, instance: true);
            EmitWirePrototypeMethod(initializer, runtime, prototype, descriptor, setItem,
                name, helper, name.StartsWith("set", StringComparison.Ordinal) ? 1 : 0);
        }

        foreach (string name in new[] { "fromHex", "fromBase64" })
        {
            var helper = EmitMethod(name, instance: false);
            // Constructors are Type objects. Their static members are ordinary
            // non-enumerable own properties in descriptor storage.
            initializer.Emit(OpCodes.Ldtoken, arrays.Uint8ArrayType);
            initializer.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
            initializer.Emit(OpCodes.Ldstr, name);
            initializer.Emit(OpCodes.Newobj, storage.DescriptorConstructor);
            initializer.Emit(OpCodes.Dup);
            var producer = EmitReflectedMethodLiteralViaHandle(initializer, helper);
            initializer.Emit(OpCodes.Ldstr, name);
            initializer.Emit(OpCodes.Ldc_I4_1);
            EmitReflectedFunctionFactory(initializer, runtime.FunctionConstruction.GetOrCreate, producer);
            initializer.Emit(OpCodes.Callvirt, storage.DescriptorValue.SetMethod!);
            initializer.Emit(OpCodes.Dup);
            initializer.Emit(OpCodes.Ldc_I4_0);
            initializer.Emit(OpCodes.Callvirt, storage.DescriptorEnumerable.SetMethod!);
            initializer.Emit(OpCodes.Call, storage.DefineProperty);
            initializer.Emit(OpCodes.Pop);
        }
        initializer.Emit(OpCodes.Ret);

        MethodBuilder EmitMethod(string name, bool instance)
        {
            bool hex = name.EndsWith("Hex", StringComparison.Ordinal);
            bool encode = name.StartsWith("to", StringComparison.Ordinal);
            int count = (instance ? 1 : 0) + (encode ? 0 : 1) + (hex ? 0 : 1);
            var method = owner.DefineMethod("Uint8Array_" + name, MethodAttributes.Public | MethodAttributes.Static,
                _types.Object, Enumerable.Repeat(_types.Object, count).ToArray());
            method.SetCustomAttribute(runtime.FunctionAttributes.NonConstructibleCtor, CustomAttributeEncoder.EmptyBlob);
            method.SetCustomAttribute(runtime.FunctionAttributes.PadUndefinedCtor, CustomAttributeEncoder.EmptyBlob);
            var il = method.GetILGenerator();
            LocalBuilder? receiver = null;
            if (instance)
            {
                receiver = il.DeclareLocal(arrays.Uint8ArrayType);
                var valid = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, arrays.Uint8ArrayType);
                il.Emit(OpCodes.Stloc, receiver);
                il.Emit(OpCodes.Ldloc, receiver);
                il.Emit(OpCodes.Brtrue, valid);
                EmitThrowTypeError(il, runtime.Errors, $"Uint8Array.prototype.{name} called on incompatible receiver");
                il.MarkLabel(valid);
            }
            var input = il.DeclareLocal(_types.String);
            if (!encode)
            {
                var valid = il.DefineLabel();
                il.Emit(instance ? OpCodes.Ldarg_1 : OpCodes.Ldarg_0);
                il.Emit(OpCodes.Isinst, _types.String);
                il.Emit(OpCodes.Stloc, input);
                il.Emit(OpCodes.Ldloc, input);
                il.Emit(OpCodes.Brtrue, valid);
                EmitThrowTypeError(il, runtime.Errors, $"Uint8Array.{name} requires a string");
                il.MarkLabel(valid);
            }
            var url = il.DeclareLocal(_types.Boolean);
            var mode = il.DeclareLocal(encode ? _types.Boolean : _types.String);
            if (!hex) EmitUint8Options(il, runtime, count - 1, encode, url, mode);

            // Option getters can detach the view. GetBuffer validates attachment
            // after running them and before reading the live offset and length.
            var buffer = il.DeclareLocal(typeof(byte[]));
            var offset = il.DeclareLocal(_types.Int32);
            var length = il.DeclareLocal(_types.Int32);
            if (instance)
            {
                il.Emit(OpCodes.Ldloc, receiver!);
                il.Emit(OpCodes.Call, arrays.GetBuffer);
                il.Emit(OpCodes.Stloc, buffer);
                il.Emit(OpCodes.Ldloc, receiver!);
                il.Emit(OpCodes.Call, arrays.ByteOffsetGetter);
                il.Emit(OpCodes.Stloc, offset);
                il.Emit(OpCodes.Ldloc, receiver!);
                il.Emit(OpCodes.Call, arrays.LengthGetter);
                il.Emit(OpCodes.Stloc, length);
            }
            else
            {
                il.Emit(OpCodes.Ldloc, input);
                il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetMethod!);
                if (hex)
                {
                    il.Emit(OpCodes.Ldc_I4_1);
                    il.Emit(OpCodes.Shr);
                }
                il.Emit(OpCodes.Stloc, length);
                il.Emit(OpCodes.Ldloc, length);
                il.Emit(OpCodes.Newarr, typeof(byte));
                il.Emit(OpCodes.Stloc, buffer);
            }
            if (!encode) il.Emit(OpCodes.Ldloc, input);
            il.Emit(OpCodes.Ldloc, buffer);
            il.Emit(OpCodes.Ldloc, offset);
            il.Emit(OpCodes.Ldloc, length);
            if (encode)
            {
                il.Emit(OpCodes.Call, typeof(Convert).GetMethod(hex ? nameof(Convert.ToHexStringLower)
                    : nameof(Convert.ToBase64String), [typeof(byte[]), typeof(int), typeof(int)])!);
                if (!hex)
                {
                    var standard = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, url);
                    il.Emit(OpCodes.Brfalse, standard);
                    foreach (var (from, to) in new[] { ('+', '-'), ('/', '_') })
                    {
                        il.Emit(OpCodes.Ldc_I4, (int)from);
                        il.Emit(OpCodes.Ldc_I4, (int)to);
                        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "Replace", typeof(char), typeof(char)));
                    }
                    il.MarkLabel(standard);
                    var padded = il.DefineLabel();
                    il.Emit(OpCodes.Ldloc, mode);
                    il.Emit(OpCodes.Brfalse, padded);
                    il.Emit(OpCodes.Ldc_I4, (int)'=');
                    il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "TrimEnd", typeof(char)));
                    il.MarkLabel(padded);
                }
                il.Emit(OpCodes.Ret);
                return method;
            }

            var read = il.DeclareLocal(_types.Int32);
            var written = il.DeclareLocal(_types.Int32);
            if (!hex)
            {
                il.Emit(OpCodes.Ldloc, url);
                il.Emit(OpCodes.Ldloc, mode);
            }
            il.Emit(OpCodes.Ldloca, written);
            il.Emit(OpCodes.Call, hex ? hexDecoder : base64Decoder);
            il.Emit(OpCodes.Stloc, read);
            var success = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, read);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Bge, success);
            GuestErrorEmitter.ThrowError(il, runtime.Errors.CreateException, runtime.Errors.SyntaxErrorConstructor,
                hex ? "Invalid hexadecimal string" : "Invalid base64 string");
            il.MarkLabel(success);
            if (instance)
            {
                il.Emit(OpCodes.Newobj, _types.DictionaryStringObjectCtor);
                foreach (var (key, value) in new[] { ("read", read), ("written", written) })
                {
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Ldstr, key);
                    il.Emit(OpCodes.Ldloc, value);
                    il.Emit(OpCodes.Conv_R8);
                    il.Emit(OpCodes.Box, _types.Double);
                    il.Emit(OpCodes.Callvirt, setItem);
                }
            }
            else
            {
                var result = il.DeclareLocal(arrays.Uint8ArrayType);
                il.Emit(OpCodes.Ldloc, written);
                il.Emit(OpCodes.Newobj, arrays.Uint8ArrayLengthCtor);
                il.Emit(OpCodes.Stloc, result);
                il.Emit(OpCodes.Ldloc, buffer);
                il.Emit(OpCodes.Ldloc, result);
                il.Emit(OpCodes.Call, arrays.GetBuffer);
                il.Emit(OpCodes.Ldloc, written);
                il.Emit(OpCodes.Call, typeof(Array).GetMethod(nameof(Array.Copy), [typeof(Array), typeof(Array), typeof(int)])!);
                il.Emit(OpCodes.Ldloc, result);
            }
            il.Emit(OpCodes.Ret);
            return method;
        }
    }

    private void EmitUint8Options(ILGenerator il, EmittedRuntime runtime, int argIndex,
        bool encode, LocalBuilder url, LocalBuilder mode)
    {
        var done = il.DefineLabel();
        var valid = il.DefineLabel();
        var invalid = il.DefineLabel();
        var kind = il.DeclareLocal(_types.String);
        var equals = _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String);
        if (!encode)
        {
            il.Emit(OpCodes.Ldstr, "loose");
            il.Emit(OpCodes.Stloc, mode);
        }

        il.Emit(OpCodes.Ldarg, argIndex);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldarg, argIndex);
        il.Emit(OpCodes.Brfalse, invalid);
        il.Emit(OpCodes.Ldarg, argIndex);
        il.Emit(OpCodes.Call, runtime.Operators.TypeOf);
        il.Emit(OpCodes.Stloc, kind);
        foreach (string allowed in new[] { "object", "function" })
        {
            il.Emit(OpCodes.Ldloc, kind);
            il.Emit(OpCodes.Ldstr, allowed);
            il.Emit(OpCodes.Call, equals);
            il.Emit(OpCodes.Brtrue, valid);
        }
        il.MarkLabel(invalid);
        EmitThrowTypeError(il, runtime.Errors, "Expected an options object");
        il.MarkLabel(valid);

        var option = il.DeclareLocal(_types.Object);
        void Read(string key)
        {
            il.Emit(OpCodes.Ldarg, argIndex);
            il.Emit(OpCodes.Ldstr, key);
            il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
            il.Emit(OpCodes.Stloc, option);
        }
        void Validate(string key, string[] allowed)
        {
            var accepted = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, option);
            il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
            il.Emit(OpCodes.Brtrue, accepted);
            foreach (var value in allowed)
            {
                il.Emit(OpCodes.Ldloc, option);
                il.Emit(OpCodes.Isinst, _types.String);
                il.Emit(OpCodes.Ldstr, value);
                il.Emit(OpCodes.Call, equals);
                il.Emit(OpCodes.Brtrue, accepted);
            }
            EmitThrowTypeError(il, runtime.Errors, $"Invalid {key} option");
            il.MarkLabel(accepted);
        }
        Read("alphabet");
        Validate("alphabet", ["base64", "base64url"]);
        il.Emit(OpCodes.Ldloc, option);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Ldstr, "base64url");
        il.Emit(OpCodes.Call, equals);
        il.Emit(OpCodes.Stloc, url);
        if (encode)
        {
            Read("omitPadding");
            il.Emit(OpCodes.Ldloc, option);
            il.Emit(OpCodes.Call, runtime.Booleans.IsTruthy);
        }
        else
        {
            Read("lastChunkHandling");
            Validate("lastChunkHandling", ["loose", "strict", "stop-before-partial"]);
            il.Emit(OpCodes.Ldloc, option);
            il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
            il.Emit(OpCodes.Brtrue, done);
            il.Emit(OpCodes.Ldloc, option);
            il.Emit(OpCodes.Castclass, _types.String);
        }
        il.Emit(OpCodes.Stloc, mode);
        il.MarkLabel(done);
    }
}
