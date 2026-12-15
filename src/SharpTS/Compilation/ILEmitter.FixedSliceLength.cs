using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // The intrinsic has already evaluated receiver, start and end in order,
    // including the TDZ checks on captured constants. A fixed in-bounds end
    // leaves only the live start to normalize on each visit.
    internal bool TryEmitFixedSliceLength(Expr receiver, Expr start, Expr end)
    {
        if (_ctx.CurrentLoop == null || _ctx.RuntimeFeatures?.UsesWithEnvironment != false ||
            _ctx.TypeMap is not { } types || start is not Expr.Variable variable ||
            !IsPrimitiveNumericStorage(variable.Name.Lexeme) || HasRawNumericValue(start) ||
            Initializer(receiver) is not Expr.Literal { Value: string text } ||
            Initializer(end) is not Expr.Literal { Value: double bound } ||
            !double.IsInteger(bound) || double.IsNegative(bound) || bound > text.Length)
            return false;

        var to = IL.DeclareLocal(_ctx.Types.Double);
        var from = IL.DeclareLocal(_ctx.Types.Double);
        var input = IL.DeclareLocal(_ctx.Types.String);
        var slow = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Stloc, to);
        IL.Emit(OpCodes.Stloc, from);
        IL.Emit(OpCodes.Stloc, input);

        // Keep the hot path in double precision. The unordered comparison
        // sends NaN to normal JS normalization along with negative indices.
        IL.Emit(OpCodes.Ldloc, from);
        IL.Emit(OpCodes.Ldc_R8, 0d);
        IL.Emit(OpCodes.Blt_Un, slow);
        IL.Emit(OpCodes.Ldloc, from);
        IL.Emit(OpCodes.Ldloc, to);
        IL.Emit(OpCodes.Bgt, slow);
        IL.Emit(OpCodes.Ldloc, from);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Math, "Truncate", _ctx.Types.Double));
        IL.Emit(OpCodes.Ldloc, from);
        IL.Emit(OpCodes.Bne_Un, slow);
        IL.Emit(OpCodes.Ldloc, to);
        IL.Emit(OpCodes.Ldloc, from);
        IL.Emit(OpCodes.Sub);
        IL.Emit(OpCodes.Br, done);

        IL.MarkLabel(slow);
        IL.Emit(OpCodes.Ldloc, input);
        IL.Emit(OpCodes.Ldloc, from);
        IL.Emit(OpCodes.Ldloc, to);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.Strings.SliceLengthPrimitive);
        IL.MarkLabel(done);
        return true;

        Expr? Initializer(Expr value) => value is Expr.Variable name
            ? types.GetConstInitializer(name.Name) : value;
    }
}
