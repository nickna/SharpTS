using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private readonly record struct RegExpSymbolMatchAllProtocolInputs(
        MethodBuilder ConstructDynamicValue,
        MethodBuilder CreateException,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        MethodBuilder GetIndex,
        MethodBuilder GetProperty,
        MethodBuilder NormalizeToEnumerator,
        EmittedNumericCoercionRuntime NumericCoercion,
        EmittedObjectStorageRuntime ObjectStorage,
        MethodBuilder SetProperty,
        MethodBuilder SetPropertyStrict,
        EmittedStringCoercionRuntime StringCoercion,
        EmittedSymbolRuntime Symbols,
        MethodBuilder TSFunctionGetMethodInfo,
        TypeBuilder TSFunctionType,
        ConstructorBuilder TSTypeErrorCtor,
        Type UndefinedType
    );

    /// <summary>
    /// Fills the phase-1 declaration of RegExp.prototype[@@matchAll]. Emitting
    /// this body late makes dynamic SpeciesConstructor and ordinary property
    /// operations available to the public $RegExp wrapper.
    /// </summary>
    private void EmitRegExpSymbolMatchAllProtocol(EmittedRegExpRuntime regExps, RegExpSymbolMatchAllProtocolInputs inputs)
    {
        var regExp = regExps.RequireImplementation();
        var il = regExp.SymbolMatchAllProtocol.GetILGenerator();
        var s = il.DeclareLocal(_types.String);
        var constructor = il.DeclareLocal(_types.Object);
        var species = il.DeclareLocal(_types.Object);
        var flags = il.DeclareLocal(_types.String);
        var matcher = il.DeclareLocal(_types.Object);
        var nativeMatcher = il.DeclareLocal(regExp.Type);
        var args = il.DeclareLocal(_types.ObjectArray);
        var lastIndexNumber = il.DeclareLocal(_types.Double);
        var lastIndex = il.DeclareLocal(_types.Int32);
        var global = il.DeclareLocal(_types.Boolean);
        var match = il.DeclareLocal(_types.Object);
        var results = il.DeclareLocal(_types.ListOfObject);
        var contains = _types.GetMethod(_types.String, "Contains", _types.String);
        var isNaN = _types.GetMethod(_types.Double, "IsNaN", _types.Double);
        var floor = _types.GetMethod(typeof(Math), "Floor", _types.Double);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Stloc, s);

        // C = SpeciesConstructor(rx, %RegExp%).
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "constructor");
        il.Emit(OpCodes.Call, inputs.GetProperty);
        il.Emit(OpCodes.Stloc, constructor);
        var defaultSpecies = il.DefineLabel();
        var haveConstructor = il.DefineLabel();
        var haveSpecies = il.DefineLabel();
        var speciesReady = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, constructor);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brfalse, haveConstructor);
        il.Emit(OpCodes.Br, defaultSpecies);
        il.MarkLabel(haveConstructor);
        EmitRejectPrimitive(
            il,
            new RejectPrimitiveInputs(inputs.CreateException, inputs.Symbols, inputs.TSTypeErrorCtor),
            constructor,
            "RegExp constructor property must be an object"
        );
        il.Emit(OpCodes.Ldloc, constructor);
        il.Emit(OpCodes.Ldsfld, inputs.Symbols.Species);
        il.Emit(OpCodes.Call, inputs.GetIndex);
        il.Emit(OpCodes.Stloc, species);
        il.Emit(OpCodes.Ldloc, species);
        il.Emit(OpCodes.Brfalse, defaultSpecies);
        il.Emit(OpCodes.Ldloc, species);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brfalse, haveSpecies);
        il.MarkLabel(defaultSpecies);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, species);
        il.Emit(OpCodes.Br, speciesReady);
        il.MarkLabel(haveSpecies);
        il.MarkLabel(speciesReady);

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "flags");
        il.Emit(OpCodes.Call, inputs.GetProperty);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Stloc, flags);

        il.Emit(OpCodes.Ldloc, flags);
        il.Emit(OpCodes.Ldstr, "g");
        il.Emit(OpCodes.Callvirt, contains);
        il.Emit(OpCodes.Stloc, global);

        // Construct the matcher. RegExpFromArgs is the intrinsic default and
        // observes regexp-like source access; custom species use JS Construct.
        var constructCustom = il.DefineLabel();
        var matcherReady = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, species);
        il.Emit(OpCodes.Brtrue, constructCustom);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, flags);
        il.Emit(OpCodes.Call, regExp.FromArguments);
        il.Emit(OpCodes.Stloc, matcher);
        il.Emit(OpCodes.Br, matcherReady);
        il.MarkLabel(constructCustom);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, args);
        il.Emit(OpCodes.Ldloc, args);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Ldloc, args);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldloc, flags);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Ldloc, species);
        il.Emit(OpCodes.Ldloc, args);
        il.Emit(OpCodes.Call, inputs.ConstructDynamicValue);
        il.Emit(OpCodes.Stloc, matcher);
        il.MarkLabel(matcherReady);
        il.Emit(OpCodes.Ldloc, matcher);
        il.Emit(OpCodes.Isinst, regExp.Type);
        il.Emit(OpCodes.Stloc, nativeMatcher);

        // ToLength(Get(rx, "lastIndex")); abrupt valueOf/toPrimitive results
        // escape before the iterator is created.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldstr, "lastIndex");
        il.Emit(OpCodes.Call, inputs.GetProperty);
        EmitToLengthInt(il, inputs.NumericCoercion, lastIndexNumber, lastIndex, isNaN, floor);
        EmitSetMatcherLastIndex();

        // For a native matcher with the intrinsic exec and global flags, the
        // String#matchAll materializer already produces spec-shaped match arrays
        // and a stateful iterator. Its intrinsic matcher branch avoids re-entering
        // this protocol.
        var materialize = il.DefineLabel();
        var execute = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, global);
        il.Emit(OpCodes.Brfalse, execute);
        il.Emit(OpCodes.Ldloc, nativeMatcher);
        il.Emit(OpCodes.Brfalse, execute);
        EmitBranchIfIntrinsicRegExpExec(il, regExps,
            new BranchIfIntrinsicRegExpExecInputs(inputs.DescriptorStorage, inputs.TSFunctionGetMethodInfo, inputs.TSFunctionType),
            nativeMatcher, materialize, execute);
        il.MarkLabel(materialize);
        il.Emit(OpCodes.Ldloc, s);
        il.Emit(OpCodes.Ldloc, matcher);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, regExp.StringMatchAllPrepared);
        il.Emit(OpCodes.Ret);

        // Otherwise collect RegExpExec(matcher, S) until null, or once when not global.
        il.MarkLabel(execute);
        il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.ListOfObject));
        il.Emit(OpCodes.Stloc, results);
        var nextMatch = il.DefineLabel();
        var finished = il.DefineLabel();
        il.MarkLabel(nextMatch);
        il.Emit(OpCodes.Ldloc, matcher);
        il.Emit(OpCodes.Ldloc, s);
        il.Emit(OpCodes.Call, regExp.Exec);
        il.Emit(OpCodes.Stloc, match);
        il.Emit(OpCodes.Ldloc, match);
        il.Emit(OpCodes.Brfalse, finished);
        il.Emit(OpCodes.Ldloc, results);
        il.Emit(OpCodes.Ldloc, match);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.Emit(OpCodes.Ldloc, global);
        il.Emit(OpCodes.Brfalse, finished);

        // An empty match must move lastIndex itself, by code point in a unicode mode.
        il.Emit(OpCodes.Ldloc, match);
        il.Emit(OpCodes.Ldstr, "0");
        il.Emit(OpCodes.Call, inputs.GetProperty);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, nextMatch);
        il.Emit(OpCodes.Ldloc, matcher);
        il.Emit(OpCodes.Ldstr, "lastIndex");
        il.Emit(OpCodes.Call, inputs.GetProperty);
        EmitToLengthInt(il, inputs.NumericCoercion, lastIndexNumber, lastIndex, isNaN, floor);
        il.Emit(OpCodes.Ldloc, s);
        il.Emit(OpCodes.Ldloc, lastIndex);
        il.Emit(OpCodes.Ldloc, flags);
        il.Emit(OpCodes.Ldstr, "u");
        il.Emit(OpCodes.Callvirt, contains);
        il.Emit(OpCodes.Ldloc, flags);
        il.Emit(OpCodes.Ldstr, "v");
        il.Emit(OpCodes.Callvirt, contains);
        il.Emit(OpCodes.Or);
        il.Emit(OpCodes.Call, regExp.AdvanceStringIndex);
        il.Emit(OpCodes.Stloc, lastIndex);
        EmitSetMatcherLastIndex();
        il.Emit(OpCodes.Br, nextMatch);

        il.MarkLabel(finished);
        il.Emit(OpCodes.Ldloc, results);
        il.Emit(OpCodes.Call, inputs.NormalizeToEnumerator);
        il.Emit(OpCodes.Ret);
        regExp.MarkMatchAllProtocolBodyEmitted();

        // Set(matcher, "lastIndex", lastIndex, true). The strict write would shadow a
        // native RegExp's typed slot with a descriptor that exec does not read, so
        // that receiver takes the writability check and the ordinary write.
        void EmitSetMatcherLastIndex()
        {
            var ordinary = il.DefineLabel();
            var written = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, nativeMatcher);
            il.Emit(OpCodes.Brfalse, ordinary);
            EmitStrictWritableCheck(il,
                new StrictWritableCheckInputs(inputs.CreateException, inputs.DescriptorStorage, inputs.ObjectStorage, inputs.TSTypeErrorCtor),
                matcher, "lastIndex");
            EmitLoadWrite();
            il.Emit(OpCodes.Call, inputs.SetProperty);
            il.Emit(OpCodes.Br, written);
            il.MarkLabel(ordinary);
            EmitLoadWrite();
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Call, inputs.SetPropertyStrict);
            il.MarkLabel(written);
        }

        void EmitLoadWrite()
        {
            il.Emit(OpCodes.Ldloc, matcher);
            il.Emit(OpCodes.Ldstr, "lastIndex");
            il.Emit(OpCodes.Ldloc, lastIndex);
            il.Emit(OpCodes.Conv_R8);
            il.Emit(OpCodes.Box, _types.Double);
        }
    }
}
