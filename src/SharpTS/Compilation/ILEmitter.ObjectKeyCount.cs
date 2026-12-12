using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private static readonly object ObjectKeyCountTag = new();

    private void EmitObjectKeyCount(Expr.Variable receiver)
    {
        if (_ctx.TryGetPromotedObjectLocal(receiver.Name.Lexeme) is { } promoted)
        {
            EmitDoubleConstant(promoted.Shape.Fields.Count);
            return;
        }

        // Snapshot at the original enumeration site. Exact dictionaries without
        // descriptors enumerate every string key once. Subclasses may implement
        // the guest own-property protocol and must use the full operation.
        var target = SpillBoxed(receiver);
        var fallback = IL.DefineLabel();
        var done = IL.DefineLabel();
        var dictionary = _ctx.Types.DictionaryStringObject;
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.Object, "GetType"));
        IL.Emit(OpCodes.Ldtoken, dictionary);
        IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
        IL.Emit(OpCodes.Bne_Un, fallback);
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.DescriptorStorage.HasPropertyDescriptors);
        IL.Emit(OpCodes.Brtrue, fallback);
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Castclass, dictionary);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(dictionary, "Count").GetMethod!);
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(fallback);
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Call, _ctx.Runtime.ObjectKeys.Keys);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(_ctx.Types.ListOfObject, "Count").GetMethod!);
        IL.MarkLabel(done);
        IL.Emit(OpCodes.Conv_R8);
        SetStackType(StackType.Double);
    }
}
