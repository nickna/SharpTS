using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private readonly record struct StringSymbolDispatchInputs(
        Type SymbolType, Type UndefinedType, MethodInfo TypeOf, MethodInfo GetIndex, MethodInfo InvokeMethod);

    /// <summary>
    /// Implements the shared GetMethod(object, wellKnownSymbol) portion of the
    /// String match/search/replace/split protocols. Only Object candidates
    /// consult their symbol properties; primitive candidates use the built-in
    /// fallback without accessing their wrapper prototypes.
    /// </summary>
    private void EmitStringTryInvokeSymbolMethod(
        TypeBuilder typeBuilder, EmittedStringRuntime strings, StringSymbolDispatchInputs inputs)
    {
        var method = typeBuilder.DefineMethod(
            "StringTryInvokeSymbolMethod",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object, inputs.SymbolType, _types.ObjectArray, _types.Boolean.MakeByRefType()]);
        strings.TryInvokeSymbolMethod = method;

        var il = method.GetILGenerator();
        var noMethodLabel = il.DefineLabel();
        var callableLabel = il.DefineLabel();
        var methodLocal = il.DeclareLocal(_types.Object);
        var candidateTypeLocal = il.DeclareLocal(_types.String);

        // invoked = false
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stind_I1);

        // String protocols only perform GetMethod when the candidate is an
        // Object. Functions and boxed primitives qualify; primitive values do
        // not, even when their wrapper prototype supplies a protocol getter.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, noMethodLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, noMethodLabel);
        var objectCandidateLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.TypeOf);
        il.Emit(OpCodes.Stloc, candidateTypeLocal);
        il.Emit(OpCodes.Ldloc, candidateTypeLocal);
        il.Emit(OpCodes.Ldstr, "object");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brtrue, objectCandidateLabel);
        il.Emit(OpCodes.Ldloc, candidateTypeLocal);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Brfalse, noMethodLabel);
        il.MarkLabel(objectCandidateLabel);
        // Ordinary GetIndex resolves the current RegExp.prototype descriptor
        // before falling back to the intrinsic. This makes prototype replacements
        // observable to String.prototype.match/search/replace/split as required
        // by GetMethod.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.GetIndex);
        il.Emit(OpCodes.Stloc, methodLocal);

        // undefined and null both mean that the built-in fallback continues.
        il.Emit(OpCodes.Ldloc, methodLocal);
        il.Emit(OpCodes.Brfalse, noMethodLabel);
        il.Emit(OpCodes.Ldloc, methodLocal);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brfalse, callableLabel);

        il.MarkLabel(noMethodLabel);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(callableLabel);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stind_I1);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, methodLocal);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, inputs.InvokeMethod);
        il.Emit(OpCodes.Ret);
    }
}
