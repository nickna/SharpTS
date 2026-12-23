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
        // Namespace objects share $Object and must still observe live binding
        // reads. Keep their full operation whenever this output can create one.
        var storage = _ctx.Runtime!.ObjectStorage;
        var tryObject = storage.ModuleNamespaces is null ? IL.DefineLabel() : fallback;
        var dictionary = _ctx.Types.DictionaryStringObject;
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.Object, "GetType"));
        IL.Emit(OpCodes.Ldtoken, dictionary);
        IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
        IL.Emit(OpCodes.Bne_Un, tryObject);
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Call, _ctx.Runtime.DescriptorStorage.HasPropertyDescriptors);
        IL.Emit(OpCodes.Brtrue, fallback);
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Castclass, dictionary);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(dictionary, "Count").GetMethod!);
        IL.Emit(OpCodes.Br, done);

        if (storage.ModuleNamespaces is null)
        {
            IL.MarkLabel(tryObject);
            EmitOrdinaryObjectKeyCount(target, storage, fallback);
            IL.Emit(OpCodes.Br, done);
        }

        IL.MarkLabel(fallback);
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Call, _ctx.Runtime.ObjectKeys.Keys);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(_ctx.Types.ListOfObject, "Count").GetMethod!);
        IL.MarkLabel(done);
        IL.Emit(OpCodes.Conv_R8);
        SetStackType(StackType.Double);
    }

    private void EmitOrdinaryObjectKeyCount(LocalBuilder target, EmittedObjectStorageRuntime storage, Label fallback)
    {
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.Object, "GetType"));
        IL.Emit(OpCodes.Ldtoken, storage.Type);
        IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
        IL.Emit(OpCodes.Bne_Un, fallback);

        // The descriptor scan covers ordinary literal accessors. Separate
        // legacy maps or hidden primitive fields need GetKeys' own filtering.
        var obj = IL.DeclareLocal(storage.Type);
        IL.Emit(OpCodes.Ldloc, target);
        IL.Emit(OpCodes.Castclass, storage.Type);
        IL.Emit(OpCodes.Stloc, obj);
        foreach (var getter in new[] { storage.GetGettersDictionary, storage.GetSettersDictionary })
        {
            IL.Emit(OpCodes.Ldloc, obj);
            IL.Emit(OpCodes.Callvirt, getter);
            IL.Emit(OpCodes.Brtrue, fallback);
        }

        var fields = IL.DeclareLocal(_ctx.Types.DictionaryStringObject);
        IL.Emit(OpCodes.Ldloc, obj);
        IL.Emit(OpCodes.Callvirt, storage.FieldsGetter);
        IL.Emit(OpCodes.Stloc, fields);
        IL.Emit(OpCodes.Ldloc, fields);
        IL.Emit(OpCodes.Brfalse, fallback);
        foreach (var marker in new[] { "__primitiveType", "__primitiveValue" })
        {
            IL.Emit(OpCodes.Ldloc, fields);
            IL.Emit(OpCodes.Ldstr, marker);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(_ctx.Types.DictionaryStringObject, "ContainsKey", _ctx.Types.String));
            IL.Emit(OpCodes.Brtrue, fallback);
        }
        IL.Emit(OpCodes.Ldloc, obj);
        IL.Emit(OpCodes.Ldloc, fields);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.DescriptorStorage.CountEnumerableKeys);
    }
}
