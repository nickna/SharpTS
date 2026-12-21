using System.Reflection;
using System.Reflection.Emit;
using SharpTS.Runtime;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    // Standalone programs cannot call Uint8ArrayCodec in SharpTS.dll. Use the same
    // alphabets and chunk boundaries, writing only complete chunks into the view.
    private MethodBuilder EmitUint8HexDecoder(TypeBuilder owner)
    {
        var method = owner.DefineMethod("DecodeHex", MethodAttributes.Private | MethodAttributes.Static,
            _types.Int32, [_types.String, typeof(byte[]), _types.Int32, _types.Int32, _types.Int32.MakeByRefType()]);
        var il = method.GetILGenerator();
        var length = il.DeclareLocal(_types.Int32);
        var read = il.DeclareLocal(_types.Int32);
        var written = il.DeclareLocal(_types.Int32);
        var high = il.DeclareLocal(_types.Int32);
        var low = il.DeclareLocal(_types.Int32);
        var loop = il.DefineLabel();
        var done = il.DefineLabel();
        var error = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetMethod!);
        il.Emit(OpCodes.Stloc, length);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Brtrue, error);
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, read);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Bge, done);
        il.Emit(OpCodes.Ldloc, written);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Bge, done);
        foreach (var digit in new[] { high, low })
        {
            var normalized = il.DefineLabel();
            il.Emit(OpCodes.Ldstr, Uint8ArrayCodec.Hex);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, read);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "get_Chars", _types.Int32));
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "IndexOf", typeof(char)));
            il.Emit(OpCodes.Stloc, digit);
            il.Emit(OpCodes.Ldloc, digit);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Blt, error);
            il.Emit(OpCodes.Ldloc, digit);
            il.Emit(OpCodes.Ldc_I4, 16);
            il.Emit(OpCodes.Blt, normalized);
            il.Emit(OpCodes.Ldloc, digit);
            il.Emit(OpCodes.Ldc_I4_6);
            il.Emit(OpCodes.Sub);
            il.Emit(OpCodes.Stloc, digit);
            il.MarkLabel(normalized);
            IncrementCodecLocal(il, read);
        }
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc, written);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, high);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Shl);
        il.Emit(OpCodes.Ldloc, low);
        il.Emit(OpCodes.Or);
        il.Emit(OpCodes.Stelem_I1);
        IncrementCodecLocal(il, written);
        il.Emit(OpCodes.Br, loop);
        il.MarkLabel(error);
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Stloc, read);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ldarg, 4);
        il.Emit(OpCodes.Ldloc, written);
        il.Emit(OpCodes.Stind_I4);
        il.Emit(OpCodes.Ldloc, read);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private static void IncrementCodecLocal(ILGenerator il, LocalBuilder local)
    {
        il.Emit(OpCodes.Ldloc, local);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, local);
    }

    private MethodBuilder EmitUint8Base64Decoder(TypeBuilder owner)
    {
        // (string input, byte[] destination, int offset, int capacity,
        //  bool url, string lastChunkHandling, out int written) -> read or -1
        var method = owner.DefineMethod("DecodeBase64", MethodAttributes.Private | MethodAttributes.Static,
            _types.Int32, [_types.String, typeof(byte[]), _types.Int32, _types.Int32,
                _types.Boolean, _types.String, _types.Int32.MakeByRefType()]);
        var il = method.GetILGenerator();
        var alphabet = il.DeclareLocal(_types.String);
        var length = il.DeclareLocal(_types.Int32);
        var index = il.DeclareLocal(_types.Int32);
        var read = il.DeclareLocal(_types.Int32);
        var written = il.DeclareLocal(_types.Int32);
        var bits = il.DeclareLocal(_types.Int32);
        var digits = il.DeclareLocal(_types.Int32);
        var ch = il.DeclareLocal(_types.Int32);
        var digit = il.DeclareLocal(_types.Int32);
        var strict = il.DeclareLocal(_types.Boolean);
        var stop = il.DeclareLocal(_types.Boolean);
        var loop = il.DefineLabel();
        var padding = il.DefineLabel();
        var endOfInput = il.DefineLabel();
        var finalChunk = il.DefineLabel();
        var consumed = il.DefineLabel();
        var error = il.DefineLabel();
        var done = il.DefineLabel();

        var getChar = _types.GetMethod(_types.String, "get_Chars", _types.Int32);
        void SkipWhitespace()
        {
            var next = il.DefineLabel();
            var end = il.DefineLabel();
            il.MarkLabel(next);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Ldloc, length);
            il.Emit(OpCodes.Bge, end);
            il.Emit(OpCodes.Ldstr, Uint8ArrayCodec.Whitespace);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, index);
            il.Emit(OpCodes.Callvirt, getChar);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "Contains", typeof(char)));
            il.Emit(OpCodes.Brfalse, end);
            IncrementCodecLocal(il, index);
            il.Emit(OpCodes.Br, next);
            il.MarkLabel(end);
        }

        void WriteByte(int shift)
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldloc, written);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Ldloc, bits);
            if (shift != 0)
            {
                il.Emit(OpCodes.Ldc_I4, shift);
                il.Emit(OpCodes.Shr);
            }
            il.Emit(OpCodes.Stelem_I1);
            IncrementCodecLocal(il, written);
        }

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetMethod!);
        il.Emit(OpCodes.Stloc, length);
        il.Emit(OpCodes.Ldstr, Uint8ArrayCodec.Base64);
        il.Emit(OpCodes.Stloc, alphabet);
        var standard = il.DefineLabel();
        il.Emit(OpCodes.Ldarg, 4);
        il.Emit(OpCodes.Brfalse, standard);
        il.Emit(OpCodes.Ldstr, Uint8ArrayCodec.Base64Url);
        il.Emit(OpCodes.Stloc, alphabet);
        il.MarkLabel(standard);
        foreach (var (mode, flag) in new[] { ("strict", strict), ("stop-before-partial", stop) })
        {
            il.Emit(OpCodes.Ldarg, 5);
            il.Emit(OpCodes.Ldstr, mode);
            il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
            il.Emit(OpCodes.Stloc, flag);
        }

        // Only advance read when all bytes in a chunk have been committed.
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, written);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Bge, done);
        SkipWhitespace();
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Bge, endOfInput);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Callvirt, getChar);
        il.Emit(OpCodes.Stloc, ch);
        IncrementCodecLocal(il, index);
        il.Emit(OpCodes.Ldloc, ch);
        il.Emit(OpCodes.Ldc_I4, (int)'=');
        il.Emit(OpCodes.Beq, padding);

        il.Emit(OpCodes.Ldloc, alphabet);
        il.Emit(OpCodes.Ldloc, ch);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.String, "IndexOf", typeof(char)));
        il.Emit(OpCodes.Stloc, digit);
        il.Emit(OpCodes.Ldloc, digit);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Blt, error);
        // A third or fourth valid digit may require more space than remains.
        il.Emit(OpCodes.Ldloc, digits);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Ldloc, written);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Bgt, done);
        il.Emit(OpCodes.Ldloc, bits);
        il.Emit(OpCodes.Ldc_I4_6);
        il.Emit(OpCodes.Shl);
        il.Emit(OpCodes.Ldloc, digit);
        il.Emit(OpCodes.Or);
        il.Emit(OpCodes.Stloc, bits);
        IncrementCodecLocal(il, digits);
        il.Emit(OpCodes.Ldloc, digits);
        il.Emit(OpCodes.Ldc_I4_4);
        il.Emit(OpCodes.Blt, loop);
        WriteByte(16);
        WriteByte(8);
        WriteByte(0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, digits);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, bits);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Stloc, read);
        il.Emit(OpCodes.Br, loop);

        // Unpadded tail.
        il.MarkLabel(endOfInput);
        il.Emit(OpCodes.Ldloc, digits);
        il.Emit(OpCodes.Brfalse, consumed);
        il.Emit(OpCodes.Ldloc, stop);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldloc, strict);
        il.Emit(OpCodes.Brtrue, error);
        il.Emit(OpCodes.Ldloc, digits);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Beq, error);
        il.Emit(OpCodes.Br, finalChunk);

        // A two-digit tail needs two '=' signs. A single trailing '=' in
        // stop-before-partial mode leaves the entire unfinished chunk unread.
        il.MarkLabel(padding);
        il.Emit(OpCodes.Ldloc, digits);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Blt, error);
        SkipWhitespace();
        var paddingEnd = il.DefineLabel();
        var secondPad = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, digits);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Bne_Un, paddingEnd);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Blt, secondPad);
        il.Emit(OpCodes.Ldloc, stop);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Br, error);
        il.MarkLabel(secondPad);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Callvirt, getChar);
        il.Emit(OpCodes.Ldc_I4, (int)'=');
        il.Emit(OpCodes.Bne_Un, error);
        IncrementCodecLocal(il, index);
        SkipWhitespace();
        il.MarkLabel(paddingEnd);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Bne_Un, error);

        // Strict mode rejects nonzero unused bits before the last write.
        il.Emit(OpCodes.Ldloc, strict);
        il.Emit(OpCodes.Brfalse, finalChunk);
        var threeDigits = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, digits);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Bne_Un, threeDigits);
        il.Emit(OpCodes.Ldloc, bits);
        il.Emit(OpCodes.Ldc_I4, 15);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Brtrue, error);
        il.Emit(OpCodes.Br, finalChunk);
        il.MarkLabel(threeDigits);
        il.Emit(OpCodes.Ldloc, bits);
        il.Emit(OpCodes.Ldc_I4_3);
        il.Emit(OpCodes.And);
        il.Emit(OpCodes.Brtrue, error);

        il.MarkLabel(finalChunk);
        var twoBytes = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, digits);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Bne_Un, twoBytes);
        WriteByte(4);
        il.Emit(OpCodes.Br, consumed);
        il.MarkLabel(twoBytes);
        WriteByte(10);
        WriteByte(2);
        il.MarkLabel(consumed);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Stloc, read);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(error);
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Stloc, read);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ldarg, 6);
        il.Emit(OpCodes.Ldloc, written);
        il.Emit(OpCodes.Stind_I4);
        il.Emit(OpCodes.Ldloc, read);
        il.Emit(OpCodes.Ret);
        return method;
    }
}
