using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private bool TryEmitNumericTypedArrayWrite(Expr.SetIndex write)
    {
        if (write.Object is not Expr.Variable variable
            || _ctx.TypeMap?.Get(variable) is not TypeInfo.TypedArray array
            || _ctx.Runtime?.TypedArrays.Implementation is not { } arrays
            || arrays.GetNumericType(array.ElementType) is not { } concrete
            || !arrays.SetUnboxedByElement.TryGetValue(array.ElementType, out var setter)
            || !IsNumericTypedArrayWriteValue(write.Value))
            return false;

        // Other keys and values can invoke guest code, detach a buffer, or have
        // an assignment result different from their numeric conversion.
        bool numericKey = IsPrimitiveNumericCompoundIndex(write.Index) && !HasRawNumericValue(write.Index);
        bool hasBacking = TryGetDirectTypedArrayBacking(variable, array.ElementType, out var backing);
        HoistedTypedArrayBacking? direct = numericKey && hasBacking
            ? backing : null;
        if (direct is { Layout.BytesPerElement: 1 } bytes && TryEmitMaskedByteUpdate(write, variable, bytes))
            return true;

        LocalBuilder? original = null;
        LocalBuilder? receiver = null;
        if (direct is null)
        {
            if (numericKey && _ctx.TypeMap.IsStableTypedArrayBackingReceiver(variable))
                EmitTypedArrayReceiver(variable, concrete);
            else
            {
                original = SpillBoxed(variable);
                IL.Emit(OpCodes.Ldloc, original);
                IL.Emit(OpCodes.Isinst, concrete);
            }
            receiver = IL.DeclareLocal(concrete);
            IL.Emit(OpCodes.Stloc, receiver);
        }

        var physical = IL.DeclareLocal(_ctx.Types.Int32);
        bool nativeCounter = direct.HasValue && IsTypedArrayCounterIndex(write.Index);
        if (nativeCounter && backing.Layout is { BytesPerElement: 4, Signed: true, IsFloat: false }
            && write.Index is Expr.Variable counter && TryAnalyzeInt32CounterExpression(write.Value, counter.Name.Lexeme, out _))
        {
            EmitIndexAsInt32(write.Index);
            IL.Emit(OpCodes.Stloc, physical);
            EmitDirectInt32CounterWrite(counter.Name.Lexeme, write.Value, backing, physical);
            return true;
        }

        LocalBuilder? numericIndex = null;
        LocalBuilder? rawKey = null;
        if (!nativeCounter)
        {
            numericIndex = IL.DeclareLocal(_ctx.Types.Double);
            if (!numericKey) rawKey = SpillBoxed(write.Index);
            else
            {
                EmitExpressionAsDouble(write.Index);
                IL.Emit(OpCodes.Stloc, numericIndex);
            }
        }
        EmitArrayAssignmentNumber(write.Value);
        var value = IL.DeclareLocal(_ctx.Types.Double);
        IL.Emit(OpCodes.Stloc, value);
        var ordinary = IL.DefineLabel();
        var done = IL.DefineLabel();
        if (original is not null)
        {
            IL.Emit(OpCodes.Ldloc, receiver!);
            IL.Emit(OpCodes.Brfalse, ordinary);
        }
        if (rawKey is not null)
        {
            IL.Emit(OpCodes.Ldloc, rawKey);
            IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
            IL.Emit(OpCodes.Brfalse, ordinary);
            IL.Emit(OpCodes.Ldloc, rawKey);
            IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
            IL.Emit(OpCodes.Stloc, numericIndex!);
        }
        // A native counter and this primitive RHS are side-effect free. Other
        // numeric indexes were captured before evaluating the RHS.
        if (nativeCounter) TryEmitTypedArrayCounterIndex(write.Index, backing, physical, done);
        else EmitTypedArrayNumericIndexGuard(numericIndex!, physical, done, () =>
        {
            if (direct.HasValue) IL.Emit(OpCodes.Ldloc, backing.LengthLocal);
            else
            {
                IL.Emit(OpCodes.Ldloc, receiver!);
                IL.Emit(OpCodes.Callvirt, arrays.LengthGetter);
            }
        });
        if (direct.HasValue) EmitDirectTypedArrayWrite(backing, physical, value);
        else
        {
            IL.Emit(OpCodes.Ldloc, receiver!);
            IL.Emit(OpCodes.Ldloc, physical);
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Call, setter);
        }
        if (original is not null)
        {
            IL.Emit(OpCodes.Br, done);
            IL.MarkLabel(ordinary);
            var key = rawKey ?? IL.DeclareLocal(_ctx.Types.Object);
            if (rawKey is null)
            {
                IL.Emit(OpCodes.Ldloc, numericIndex!);
                IL.Emit(OpCodes.Box, _ctx.Types.Double);
                IL.Emit(OpCodes.Stloc, key);
            }
            EmitThrowIfUndefinedIndexReceiver(original, key, isWrite: true);
            IL.Emit(OpCodes.Ldloc, original);
            IL.Emit(OpCodes.Ldloc, key);
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Box, _ctx.Types.Double);
            if (_ctx.IsStrictMode)
            {
                IL.Emit(OpCodes.Ldc_I4_1);
                IL.Emit(OpCodes.Call, _ctx.Runtime.ObjectWrite.IndexStrict);
            }
            else IL.Emit(OpCodes.Call, _ctx.Runtime.ObjectWrite.Index);
        }
        IL.MarkLabel(done);
        IL.Emit(OpCodes.Ldloc, value);
        SetStackType(StackType.Double);
        return true;
    }

    // a[i] = (a[i] +/- k) & mask on a private byte array. The byte and the
    // Int32 literal add exactly as Numbers. Wrapping native arithmetic gives
    // the same low 32 bits, and the two pure accesses share one index check.
    private bool TryEmitMaskedByteUpdate(Expr.SetIndex write, Expr.Variable receiver,
        HoistedTypedArrayBacking backing)
    {
        if (write.Index is not Expr.Variable index
            || write.Value is not Expr.Binary { Operator.Type: TokenType.AMPERSAND } masked
            || !TryGetIntLiteralValue(masked.Right, out var mask) || mask is < int.MinValue or > int.MaxValue)
            return false;

        Expr operand = masked.Left;
        while (operand is Expr.Grouping group) operand = group.Expression;
        if (operand is not Expr.Binary
            {
                Operator.Type: TokenType.PLUS or TokenType.MINUS,
                Left: Expr.GetIndex { Optional: false, Object: Expr.Variable source, Index: Expr.Variable key }
            } arithmetic
            || source.Name.Lexeme != receiver.Name.Lexeme || key.Name.Lexeme != index.Name.Lexeme
            || !TryGetIntLiteralValue(arithmetic.Right, out var delta) || delta is < int.MinValue or > int.MaxValue)
            return false;

        var physical = IL.DeclareLocal(_ctx.Types.Int32);
        var invalid = IL.DefineLabel();
        var done = IL.DefineLabel();
        if (!TryEmitTypedArrayCounterIndex(index, backing, physical, invalid))
        {
            var number = IL.DeclareLocal(_ctx.Types.Double);
            EmitExpressionAsDouble(index);
            IL.Emit(OpCodes.Stloc, number);
            EmitTypedArrayNumericIndexGuard(number, physical, invalid, () => IL.Emit(OpCodes.Ldloc, backing.LengthLocal));
        }

        EmitDirectTypedArrayArrayAndIndex(backing, physical);
        IL.Emit(backing.Layout.Signed ? OpCodes.Ldelem_I1 : OpCodes.Ldelem_U1);
        IL.Emit(OpCodes.Ldc_I4, (int)delta);
        IL.Emit(arithmetic.Operator.Type == TokenType.PLUS ? OpCodes.Add : OpCodes.Sub);
        IL.Emit(OpCodes.Ldc_I4, (int)mask);
        IL.Emit(OpCodes.And);
        var result = IL.DeclareLocal(_ctx.Types.Int32);
        IL.Emit(OpCodes.Stloc, result);
        EmitDirectTypedArrayArrayAndIndex(backing, physical);
        IL.Emit(OpCodes.Ldloc, result);
        IL.Emit(OpCodes.Stelem_I1);
        IL.Emit(OpCodes.Ldloc, result); // Assignment returns the full masked value before narrowing.
        IL.Emit(OpCodes.Conv_R8);
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(invalid);
        // A missing read gives undefined, arithmetic gives NaN and ToInt32(NaN) is zero.
        IL.Emit(OpCodes.Ldc_R8, 0d);
        IL.MarkLabel(done);
        SetStackType(StackType.Double);
        return true;
    }

    private bool _preserveCounterNumberSign;

    private void EmitArrayAssignmentNumber(Expr value)
    {
        // Evaluate the RHS as a Number before element conversion. Native Int64
        // multiplication and remainder cannot represent its observable -0.
        bool previous = _preserveCounterNumberSign;
        _preserveCounterNumberSign = true;
        try { EmitExpressionAsDouble(value); }
        finally { _preserveCounterNumberSign = previous; }
    }

    private bool IsNumericTypedArrayWriteValue(Expr value, bool allowMissing = false)
    {
        // A missing element of an exact numeric typed array is undefined.
        // Arithmetic and bitwise operators convert it to Number, but a bare
        // assignment must still return the original undefined value.
        return value switch
        {
            Expr.Grouping group => IsNumericTypedArrayWriteValue(group.Expression, allowMissing),
            Expr.Binary binary when binary.Operator.Type is TokenType.PLUS or TokenType.MINUS
                    or TokenType.STAR or TokenType.SLASH or TokenType.PERCENT
                    || BigIntOperatorHelper.IsBitwiseOperator(binary.Operator.Type)
                => IsNumericTypedArrayWriteValue(binary.Left, allowMissing: true)
                    && IsNumericTypedArrayWriteValue(binary.Right, allowMissing: true),
            Expr.GetIndex { Optional: false, Object: Expr.Variable source } read
                => allowMissing && _ctx.TypeMap?.IsStableTypedArrayBackingReceiver(source) == true
                && _ctx.TypeMap.Get(source) is TypeInfo.TypedArray { ElementType: var element }
                && TypedArrayElementLayout.TryGet(element, out _)
                && IsPrimitiveNumericCompoundIndex(read.Index) && !HasRawNumericValue(read.Index),
            _ => IsPrimitiveNumericCompoundIndex(value) && !HasRawNumericValue(value)
        };
    }
}
