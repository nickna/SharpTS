using System.Reflection;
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
    private void EmitRegExpSymbolMatchAllProtocol(
        ModuleBuilder moduleBuilder,
        EmittedRegExpRuntime regExps,
        RegExpSymbolMatchAllProtocolInputs inputs
    )
    {
        var regExp = regExps.RequireImplementation();
        var iteratorCtor = EmitRegExpStringIteratorType(moduleBuilder, regExp, inputs);
        var il = regExp.SymbolMatchAllProtocol.GetILGenerator();
        var s = il.DeclareLocal(_types.String);
        var constructor = il.DeclareLocal(_types.Object);
        var species = il.DeclareLocal(_types.Object);
        var flags = il.DeclareLocal(_types.String);
        var matcher = il.DeclareLocal(_types.Object);
        var nativeMatcher = il.DeclareLocal(regExp.Type);
        var args = il.DeclareLocal(_types.ObjectArray);
        var lastIndex = il.DeclareLocal(_types.Double);
        var global = il.DeclareLocal(_types.Boolean);
        var contains = _types.GetMethod(_types.String, "Contains", _types.String);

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
        EmitToLength(il, inputs.NumericCoercion, lastIndex);
        EmitSetMatcherLastIndex(il, regExp, inputs, matcher, lastIndex);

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
        // The Matches-based materializer is not Unicode-aware; use the exec
        // iterator so surrogate pairs stay on code-point boundaries.
        il.Emit(OpCodes.Ldloc, flags);
        il.Emit(OpCodes.Ldstr, "u");
        il.Emit(OpCodes.Callvirt, contains);
        il.Emit(OpCodes.Brtrue, execute);
        il.Emit(OpCodes.Ldloc, flags);
        il.Emit(OpCodes.Ldstr, "v");
        il.Emit(OpCodes.Callvirt, contains);
        il.Emit(OpCodes.Brtrue, execute);
        il.Emit(OpCodes.Ldloc, s);
        il.Emit(OpCodes.Ldloc, matcher);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, regExp.StringMatchAllPrepared);
        il.Emit(OpCodes.Ret);

        // Otherwise return a lazy iterator, so that each next() calls the matcher's exec once.
        il.MarkLabel(execute);
        il.Emit(OpCodes.Ldloc, matcher);
        il.Emit(OpCodes.Ldloc, s);
        il.Emit(OpCodes.Ldloc, global);
        il.Emit(OpCodes.Ldloc, flags);
        il.Emit(OpCodes.Ldstr, "u");
        il.Emit(OpCodes.Callvirt, contains);
        il.Emit(OpCodes.Ldloc, flags);
        il.Emit(OpCodes.Ldstr, "v");
        il.Emit(OpCodes.Callvirt, contains);
        il.Emit(OpCodes.Or);
        il.Emit(OpCodes.Newobj, iteratorCtor);
        il.Emit(OpCodes.Ret);
        regExp.MarkMatchAllProtocolBodyEmitted();
    }

    /// <summary>
    /// Emits $RegExpStringIterator, whose MoveNext is %RegExpStringIteratorPrototype%.next.
    /// Returns its constructor (matcher, string, global, unicode).
    /// </summary>
    private ConstructorBuilder EmitRegExpStringIteratorType(
        ModuleBuilder moduleBuilder,
        EmittedRegExpImplementation regExp,
        RegExpSymbolMatchAllProtocolInputs inputs
    )
    {
        var typeBuilder = EmitTypeDefinitions.DefineType(moduleBuilder,
            "$RegExpStringIterator",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _types.Object,
            [_types.IEnumeratorOfObject, _types.IEnumerator, _types.IDisposable,
             _types.IEnumerableOfObject, _types.IEnumerable]
        );

        var matcherField = typeBuilder.DefineField("_matcher", _types.Object, FieldAttributes.Private);
        var stringField = typeBuilder.DefineField("_string", _types.String, FieldAttributes.Private);
        var globalField = typeBuilder.DefineField("_global", _types.Boolean, FieldAttributes.Private);
        var unicodeField = typeBuilder.DefineField("_unicode", _types.Boolean, FieldAttributes.Private);
        var currentField = typeBuilder.DefineField("_current", _types.Object, FieldAttributes.Private);
        var doneField = typeBuilder.DefineField("_done", _types.Boolean, FieldAttributes.Private);

        var ctor = typeBuilder.DefineConstructor(
            MethodAttributes.Public, CallingConventions.Standard,
            [_types.Object, _types.String, _types.Boolean, _types.Boolean]);
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetConstructor(_types.Object, Type.EmptyTypes)!);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, matcherField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stfld, stringField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Stfld, globalField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_S, (byte)4);
        il.Emit(OpCodes.Stfld, unicodeField);
        il.Emit(OpCodes.Ret);

        var moveNext = typeBuilder.DefineMethod(
            "MoveNext", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            _types.Boolean, Type.EmptyTypes);
        il = moveNext.GetILGenerator();
        var matcher = il.DeclareLocal(_types.Object);
        var match = il.DeclareLocal(_types.Object);
        var lastIndex = il.DeclareLocal(_types.Double);
        var completed = il.DefineLabel();
        var matched = il.DefineLabel();
        var advance = il.DefineLabel();
        var returnMatch = il.DefineLabel();

        // IteratorNext reports a Current left over from the last match as the completion value.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, currentField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, doneField);
        il.Emit(OpCodes.Brtrue, completed);

        // An exception from exec leaves _done unset, so the next call tries again.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, matcherField);
        il.Emit(OpCodes.Stloc, matcher);
        il.Emit(OpCodes.Ldloc, matcher);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, stringField);
        il.Emit(OpCodes.Call, regExp.Exec);
        il.Emit(OpCodes.Stloc, match);
        il.Emit(OpCodes.Ldloc, match);
        il.Emit(OpCodes.Brtrue, matched);
        EmitSetDone();
        il.MarkLabel(completed);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(matched);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, globalField);
        il.Emit(OpCodes.Brtrue, advance);
        EmitSetDone();
        il.Emit(OpCodes.Br, returnMatch);

        // An empty match must move lastIndex itself, by code point in a unicode mode.
        il.MarkLabel(advance);
        il.Emit(OpCodes.Ldloc, match);
        il.Emit(OpCodes.Ldstr, "0");
        il.Emit(OpCodes.Call, inputs.GetProperty);
        il.Emit(OpCodes.Call, inputs.StringCoercion.ToJsString);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetGetMethod()!);
        il.Emit(OpCodes.Brtrue, returnMatch);
        il.Emit(OpCodes.Ldloc, matcher);
        il.Emit(OpCodes.Ldstr, "lastIndex");
        il.Emit(OpCodes.Call, inputs.GetProperty);
        EmitToLength(il, inputs.NumericCoercion, lastIndex);

        // AdvanceStringIndex takes an int, which holds any index inside the string but not every length.
        var pastEnd = il.DefineLabel();
        var advanced = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, lastIndex);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, stringField);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.String, "Length").GetGetMethod()!);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Bge, pastEnd);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, stringField);
        il.Emit(OpCodes.Ldloc, lastIndex);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, unicodeField);
        il.Emit(OpCodes.Call, regExp.AdvanceStringIndex);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Stloc, lastIndex);
        il.Emit(OpCodes.Br, advanced);
        il.MarkLabel(pastEnd);
        il.Emit(OpCodes.Ldloc, lastIndex);
        il.Emit(OpCodes.Ldc_R8, 1.0);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, lastIndex);
        il.MarkLabel(advanced);
        EmitSetMatcherLastIndex(il, regExp, inputs, matcher, lastIndex);

        il.MarkLabel(returnMatch);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, match);
        il.Emit(OpCodes.Stfld, currentField);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        // %RegExpStringIteratorPrototype% has no return method, so leaving a for...of keeps the iterator usable.
        var dispose = typeBuilder.DefineMethod(
            "Dispose", MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            _types.Void, Type.EmptyTypes);
        dispose.GetILGenerator().Emit(OpCodes.Ret);

        EmitCurrentProperty(typeBuilder, currentField);
        EmitResetThrows(typeBuilder);
        EmitGetEnumeratorReturnsSelf(typeBuilder);

        typeBuilder.CreateType();
        return ctor;

        void EmitSetDone()
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stfld, doneField);
        }
    }

    /// <summary>
    /// Emits ToLength: consumes the boxed value on the stack and stores the length as a
    /// double, because a custom matcher observes lengths past the int range.
    /// </summary>
    private void EmitToLength(ILGenerator il, EmittedNumericCoercionRuntime numericCoercion, LocalBuilder length)
    {
        var positive = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Call, numericCoercion.ToNumber);
        il.Emit(OpCodes.Stloc, length);
        // The comparison is false for NaN, which becomes 0 like the negative values.
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Bgt, positive);
        il.Emit(OpCodes.Ldc_R8, 0.0);
        il.Emit(OpCodes.Stloc, length);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(positive);
        il.Emit(OpCodes.Ldloc, length);
        il.Emit(OpCodes.Ldc_R8, 9007199254740991.0);
        il.Emit(OpCodes.Call, _types.GetMethod(typeof(Math), "Min", _types.Double, _types.Double));
        il.Emit(OpCodes.Call, _types.GetMethod(typeof(Math), "Floor", _types.Double));
        il.Emit(OpCodes.Stloc, length);
        il.MarkLabel(done);
    }

    /// <summary>
    /// Emits Set(matcher, "lastIndex", lastIndex, true). The strict write would shadow a
    /// native RegExp's typed slot with a descriptor that exec does not read, so that
    /// receiver takes the writability check and the ordinary write.
    /// </summary>
    private void EmitSetMatcherLastIndex(
        ILGenerator il,
        EmittedRegExpImplementation regExp,
        RegExpSymbolMatchAllProtocolInputs inputs,
        LocalBuilder matcher,
        LocalBuilder lastIndex
    )
    {
        var ordinary = il.DefineLabel();
        var written = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, matcher);
        il.Emit(OpCodes.Isinst, regExp.Type);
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

        void EmitLoadWrite()
        {
            il.Emit(OpCodes.Ldloc, matcher);
            il.Emit(OpCodes.Ldstr, "lastIndex");
            il.Emit(OpCodes.Ldloc, lastIndex);
            il.Emit(OpCodes.Box, _types.Double);
        }
    }
}
