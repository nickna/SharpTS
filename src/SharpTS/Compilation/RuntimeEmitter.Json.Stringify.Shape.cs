using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private readonly record struct JsonShapePrototypesSafeHelperInputs(
        EmittedArrayOperationsRuntime ArrayOperations,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        FieldBuilder ObjectPrototypeField,
        MethodBuilder ObjectPrototypePopulateMethod
    );

    private readonly record struct PrototypeHasNoJsonHookInputs(
        EmittedDescriptorStorageRuntime DescriptorStorage,
        FieldBuilder ObjectPrototypeField
    );

    private readonly record struct CanUseJsonShapeHelperInputs(
        EmittedArrayStorageRuntime ArrayStorage,
        EmittedDescriptorStorageRuntime DescriptorStorage
    );

    private readonly record struct AppendJsonShapedValueHelperInputs(
        EmittedArrayStorageRuntime ArrayStorage,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        MethodBuilder JsonScalarRecordGetValue,
        MethodBuilder JsonScalarRecordIsMaterializedGetter,
        MethodBuilder JsonScalarRecordShapeGetter,
        TypeBuilder JsonScalarRecordType,
        IReadOnlyDictionary<string, FieldBuilder> JsonTypedScalarRecordShapeFields,
        IReadOnlyDictionary<string, TypeBuilder> JsonTypedScalarRecordTypes,
        IReadOnlyDictionary<(string Fingerprint, int Index), FieldBuilder> JsonTypedScalarRecordValueFields,
        EmittedNumberRuntime Numbers,
        IReadOnlyDictionary<string, JsonSerializationShape.Record> JsonScalarRecordShapes,
        bool PotentiallyMaterializesUnknownCompactObjectRecordShape,
        bool UsesArrayPrototypeMutation,
        bool UsesClassPrototypeMutation,
        bool UsesDynamicPropertyDescriptors,
        bool UsesObjectIntegrityMutation
    );

    private readonly record struct JsonStringifyShapedMethodInputs(
        EmittedArrayOperationsRuntime ArrayOperations,
        EmittedArrayStorageRuntime ArrayStorage,
        EmittedDescriptorStorageRuntime DescriptorStorage,
        MethodBuilder JsonScalarRecordGetValue,
        MethodBuilder JsonScalarRecordIsMaterializedGetter,
        MethodBuilder JsonScalarRecordShapeGetter,
        TypeBuilder JsonScalarRecordType,
        IReadOnlyDictionary<string, FieldBuilder> JsonTypedScalarRecordShapeFields,
        IReadOnlyDictionary<string, TypeBuilder> JsonTypedScalarRecordTypes,
        IReadOnlyDictionary<(string Fingerprint, int Index), FieldBuilder> JsonTypedScalarRecordValueFields,
        EmittedNumberRuntime Numbers,
        FieldBuilder ObjectPrototypeField,
        MethodBuilder ObjectPrototypePopulateMethod,
        FieldInfo UndefinedInstance,
        IReadOnlyDictionary<string, JsonSerializationShape.Record> JsonScalarRecordShapes,
        bool PotentiallyMaterializesUnknownCompactObjectRecordShape,
        bool UsesArrayPrototypeMutation,
        bool UsesClassPrototypeMutation,
        bool UsesDynamicPropertyDescriptors,
        bool UsesObjectIntegrityMutation
    );


    private (MethodBuilder Register, MethodBuilder TryGet) EmitJsonShapeAssociationHelpers(
        TypeBuilder typeBuilder, EmittedJsonImplementation json)
    {
        if (json.IsRegisterShapeDeclared && json.IsTryGetShapeDeclared)
            return (json.RegisterShape, json.TryGetShape);

        var tableOpenType = typeof(System.Runtime.CompilerServices.ConditionalWeakTable<,>);
        var tableOpenArguments = tableOpenType.GetGenericArguments();
        var tableType = EmitGenerics.MakeGenericType(
            tableOpenType,
            _types.String,
            _types.Object);
        var tableConstructor = EmitterTypeHelpers.ResolveConstructor(
            tableType,
            tableOpenType.GetConstructor(Type.EmptyTypes)!);
        var tableRemove = EmitterTypeHelpers.ResolveMethod(
            tableType,
            tableOpenType.GetMethod("Remove", [tableOpenArguments[0]])!);
        var tableAdd = EmitterTypeHelpers.ResolveMethod(
            tableType,
            tableOpenType.GetMethod("Add", [tableOpenArguments[0], tableOpenArguments[1]])!);
        var tableTryGetValue = EmitterTypeHelpers.ResolveMethod(
            tableType,
            tableOpenType.GetMethod(
                "TryGetValue",
                [tableOpenArguments[0], tableOpenArguments[1].MakeByRefType()])!);
        var jsonShapeTableField = typeBuilder.DefineField(
            "_jsonShapes", tableType, FieldAttributes.Private | FieldAttributes.Static);

        var getTable = typeBuilder.DefineMethod(
            "GetJsonShapeTable",
            MethodAttributes.Private | MethodAttributes.Static,
            tableType,
            Type.EmptyTypes);
        var getIl = getTable.GetILGenerator();
        var ready = getIl.DefineLabel();
        getIl.Emit(OpCodes.Ldsfld, jsonShapeTableField);
        getIl.Emit(OpCodes.Dup);
        getIl.Emit(OpCodes.Brtrue, ready);
        getIl.Emit(OpCodes.Pop);
        getIl.Emit(OpCodes.Ldsflda, jsonShapeTableField);
        getIl.Emit(OpCodes.Newobj, tableConstructor);
        getIl.Emit(OpCodes.Ldnull);
        var compareExchangeDefinition = typeof(System.Threading.Interlocked).GetMethods()
            .Single(candidate => candidate.Name == "CompareExchange" &&
                candidate.IsGenericMethodDefinition &&
                candidate.GetParameters().Length == 3);
        var compareExchange = EmitGenerics.MakeGenericMethod(
            compareExchangeDefinition, tableType);
        getIl.Emit(OpCodes.Call, compareExchange);
        getIl.Emit(OpCodes.Pop);
        getIl.Emit(OpCodes.Ldsfld, jsonShapeTableField);
        getIl.MarkLabel(ready);
        getIl.Emit(OpCodes.Ret);

        var register = typeBuilder.DefineMethod(
            "RegisterJsonShape",
            MethodAttributes.Private | MethodAttributes.Static,
            _types.Void,
            [_types.String, _types.Object]);
        json.RegisterShape = register;
        var registerIl = register.GetILGenerator();
        var tableLocal = registerIl.DeclareLocal(tableType);
        registerIl.Emit(OpCodes.Call, getTable);
        registerIl.Emit(OpCodes.Stloc, tableLocal);
        registerIl.Emit(OpCodes.Ldloc, tableLocal);
        registerIl.Emit(OpCodes.Ldarg_0);
        registerIl.Emit(OpCodes.Callvirt, tableRemove);
        registerIl.Emit(OpCodes.Pop);
        registerIl.Emit(OpCodes.Ldloc, tableLocal);
        registerIl.Emit(OpCodes.Ldarg_0);
        registerIl.Emit(OpCodes.Ldarg_1);
        registerIl.Emit(OpCodes.Callvirt, tableAdd);
        registerIl.Emit(OpCodes.Ret);

        var tryGet = typeBuilder.DefineMethod(
            "TryGetJsonShape",
            MethodAttributes.Private | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.Object.MakeByRefType()]);
        json.TryGetShape = tryGet;
        var tryIl = tryGet.GetILGenerator();
        var stringLocal = tryIl.DeclareLocal(_types.String);
        var miss = tryIl.DefineLabel();
        var missWithResidual = tryIl.DefineLabel();
        tryIl.Emit(OpCodes.Ldarg_0);
        tryIl.Emit(OpCodes.Isinst, _types.String);
        tryIl.Emit(OpCodes.Stloc, stringLocal);
        tryIl.Emit(OpCodes.Ldloc, stringLocal);
        tryIl.Emit(OpCodes.Brfalse, miss);
        tryIl.Emit(OpCodes.Ldsfld, jsonShapeTableField);
        tryIl.Emit(OpCodes.Dup);
        tryIl.Emit(OpCodes.Brfalse, missWithResidual);
        tryIl.Emit(OpCodes.Ldloc, stringLocal);
        tryIl.Emit(OpCodes.Ldarg_1);
        tryIl.Emit(OpCodes.Callvirt, tableTryGetValue);
        tryIl.Emit(OpCodes.Ret);
        tryIl.MarkLabel(missWithResidual);
        tryIl.Emit(OpCodes.Pop);
        tryIl.MarkLabel(miss);
        tryIl.Emit(OpCodes.Ldarg_1);
        tryIl.Emit(OpCodes.Ldnull);
        tryIl.Emit(OpCodes.Stind_Ref);
        tryIl.Emit(OpCodes.Ldc_I4_0);
        tryIl.Emit(OpCodes.Ret);
        return (register, tryGet);
    }

    /// <summary>
    /// Ensures the implicit Array/Object prototype chain cannot introduce a
    /// toJSON hook. The check reads only dictionaries and descriptor metadata;
    /// it never invokes a getter, so a failed guard can fall back exactly once.
    /// </summary>
    private MethodBuilder EmitJsonShapePrototypesSafeHelper(
        TypeBuilder typeBuilder,
        EmittedJsonImplementation json, JsonShapePrototypesSafeHelperInputs inputs)
    {
        if (json.IsShapePrototypesSafeDeclared)
            return json.ShapePrototypesSafe;

        var method = typeBuilder.DefineMethod(
            "JsonShapePrototypesSafe",
            MethodAttributes.Private | MethodAttributes.Static,
            _types.Boolean,
            Type.EmptyTypes);
        json.ShapePrototypesSafe = method;

        var il = method.GetILGenerator();
        var scratch = il.DeclareLocal(_types.Object);
        var unsafeLabel = il.DefineLabel();

        il.Emit(OpCodes.Call, inputs.ObjectPrototypePopulateMethod);
        EmitPrototypeHasNoJsonHook(
            il,
            inputs.ObjectPrototypeField,
            scratch,
            unsafeLabel,
            new PrototypeHasNoJsonHookInputs(inputs.DescriptorStorage, inputs.ObjectPrototypeField),
            expectsObjectPrototype: false
        );
        il.Emit(OpCodes.Call, inputs.ArrayOperations.PrototypePopulateMethod);
        EmitPrototypeHasNoJsonHook(
            il,
            inputs.ArrayOperations.PrototypeField,
            scratch,
            unsafeLabel,
            new PrototypeHasNoJsonHookInputs(inputs.DescriptorStorage, inputs.ObjectPrototypeField),
            expectsObjectPrototype: true
        );
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(unsafeLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private void EmitPrototypeHasNoJsonHook(
        ILGenerator il,
        FieldBuilder prototypeField,
        LocalBuilder scratch,
        Label unsafeLabel,
        PrototypeHasNoJsonHookInputs inputs,
        bool expectsObjectPrototype)
    {
        il.Emit(OpCodes.Ldsfld, prototypeField);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPrototype);
        if (expectsObjectPrototype)
        {
            il.Emit(OpCodes.Ldsfld, inputs.ObjectPrototypeField);
            il.Emit(OpCodes.Bne_Un, unsafeLabel);
        }
        else
        {
            il.Emit(OpCodes.Brtrue, unsafeLabel);
        }

        il.Emit(OpCodes.Ldsfld, prototypeField);
        il.Emit(OpCodes.Ldstr, "toJSON");
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.GetPropertyDescriptor);
        il.Emit(OpCodes.Brtrue, unsafeLabel);

        il.Emit(OpCodes.Ldsfld, prototypeField);
        il.Emit(OpCodes.Ldstr, "toJSON");
        il.Emit(OpCodes.Ldloca, scratch);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.DictionaryStringObject,
            "TryGetValue",
            [_types.String, _types.Object.MakeByRefType()])!);
        il.Emit(OpCodes.Brtrue, unsafeLabel);
    }

    /// <summary>
    /// Side-effect-free whole-graph preflight for the typed JSON path. A true
    /// result proves every shaped node still has the exact ordinary runtime
    /// representation, descriptor/prototype state, key set and key order the
    /// compiler observed. Generic leaves impose no assumption.
    /// </summary>
    private MethodBuilder EmitCanUseJsonShapeHelper(
        TypeBuilder typeBuilder,
        EmittedJsonImplementation json, CanUseJsonShapeHelperInputs inputs)
    {
        if (json.IsCanUseShapeDeclared)
            return json.CanUseShape;

        var method = typeBuilder.DefineMethod(
            "CanUseJsonShape",
            MethodAttributes.Private | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object, _types.Object, _types.Int32]);
        json.CanUseShape = method;

        var il = method.GetILGenerator();
        var tagLocal = il.DeclareLocal(_types.String);
        var shapeLocal = il.DeclareLocal(_types.ObjectArray);
        var listLocal = il.DeclareLocal(_types.ListOfObject);
        var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        var indexLocal = il.DeclareLocal(_types.Int32);
        var valueLocal = il.DeclareLocal(_types.Object);
        var keyLocal = il.DeclareLocal(_types.String);

        var getEnumerator = _types.GetMethod(
            _types.DictionaryStringObject, "GetEnumerator", Type.EmptyTypes)!;
        var enumeratorType = getEnumerator.ReturnType;
        var enumeratorLocal = il.DeclareLocal(enumeratorType);
        var currentGetter = _types.GetProperty(enumeratorType, "Current").GetGetMethod()!;
        var pairType = currentGetter.ReturnType;
        var pairLocal = il.DeclareLocal(pairType);
        var pairKeyGetter = _types.GetProperty(pairType, "Key").GetGetMethod()!;
        var moveNext = _types.GetMethod(enumeratorType, "MoveNext", Type.EmptyTypes)!;

        var falseLabel = il.DefineLabel();
        var shapeNode = il.DefineLabel();
        var genericTag = il.DefineLabel();
        var numberTag = il.DefineLabel();
        var stringTag = il.DefineLabel();
        var boolTag = il.DefineLabel();
        var arrayNode = il.DefineLabel();
        var objectNode = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4, 512);
        il.Emit(OpCodes.Bge, falseLabel);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, shapeNode);
        il.Emit(OpCodes.Stloc, tagLocal);
        EmitStringTagBranch(il, tagLocal, "$g", genericTag);
        EmitStringTagBranch(il, tagLocal, "$n", numberTag);
        EmitStringTagBranch(il, tagLocal, "$N", numberTag);
        EmitStringTagBranch(il, tagLocal, "$s", stringTag);
        EmitStringTagBranch(il, tagLocal, "$S", stringTag);
        EmitStringTagBranch(il, tagLocal, "$b", boolTag);
        EmitStringTagBranch(il, tagLocal, "$B", boolTag);
        il.Emit(OpCodes.Br, falseLabel);

        il.MarkLabel(genericTag);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(numberTag);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Cgt_Un);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(stringTag);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Cgt_Un);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(boolTag);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Cgt_Un);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(shapeNode);
        il.Emit(OpCodes.Pop); // null left by isinst string
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.ObjectArray);
        il.Emit(OpCodes.Stloc, shapeLocal);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Stloc, tagLocal);
        EmitStringTagBranch(il, tagLocal, "$a", arrayNode);
        EmitStringTagBranch(il, tagLocal, "$A", arrayNode);
        EmitStringTagBranch(il, tagLocal, "$o", objectNode);
        EmitStringTagBranch(il, tagLocal, "$O", objectNode);
        il.Emit(OpCodes.Br, falseLabel);

        il.MarkLabel(arrayNode);
        EmitExactRuntimeTypeCheck(il, 0, _types.ListOfObject, falseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPropertyDescriptors);
        il.Emit(OpCodes.Brtrue, falseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
        il.Emit(OpCodes.Brtrue, falseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);
        il.Emit(OpCodes.Stloc, listLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, indexLocal);

        var arrayLoop = il.DefineLabel();
        var arrayDone = il.DefineLabel();
        il.MarkLabel(arrayLoop);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Bge, arrayDone);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "get_Item", [_types.Int32])!);
        il.Emit(OpCodes.Stloc, valueLocal);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.HoleType);
        il.Emit(OpCodes.Brtrue, falseLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Call, method);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, arrayLoop);
        il.MarkLabel(arrayDone);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(objectNode);
        EmitExactRuntimeTypeCheck(il, 0, _types.DictionaryStringObject, falseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPropertyDescriptors);
        il.Emit(OpCodes.Brtrue, falseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
        il.Emit(OpCodes.Brtrue, falseLabel);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Stloc, dictLocal);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.DictionaryStringObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bne_Un, falseLabel);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Callvirt, getEnumerator);
        il.Emit(OpCodes.Stloc, enumeratorLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, indexLocal);

        var objectLoop = il.DefineLabel();
        var objectDone = il.DefineLabel();
        il.MarkLabel(objectLoop);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge, objectDone);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, moveNext);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, currentGetter);
        il.Emit(OpCodes.Stloc, pairLocal);
        il.Emit(OpCodes.Ldloca, pairLocal);
        il.Emit(OpCodes.Call, pairKeyGetter);
        il.Emit(OpCodes.Stloc, keyLocal);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Call, _types.GetMethod(
            _types.String, "op_Equality", [_types.String, _types.String])!);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.DictionaryStringObject,
            "TryGetValue",
            [_types.String, _types.Object.MakeByRefType()])!);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Call, method);
        il.Emit(OpCodes.Brfalse, falseLabel);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, objectLoop);

        il.MarkLabel(objectDone);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(falseLabel);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private void EmitStringTagBranch(
        ILGenerator il,
        LocalBuilder tag,
        string expected,
        Label target)
    {
        il.Emit(OpCodes.Ldloc, tag);
        il.Emit(OpCodes.Ldstr, expected);
        il.Emit(OpCodes.Call, _types.GetMethod(
            _types.String, "op_Equality", [_types.String, _types.String])!);
        il.Emit(OpCodes.Brtrue, target);
    }

    private void EmitExactRuntimeTypeCheck(
        ILGenerator il,
        int argument,
        Type exactType,
        Label failure)
    {
        il.Emit(OpCodes.Ldarg, argument);
        il.Emit(OpCodes.Brfalse, failure);
        il.Emit(OpCodes.Ldarg, argument);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.Object, "GetType", Type.EmptyTypes)!);
        il.Emit(OpCodes.Ldtoken, exactType);
        il.Emit(OpCodes.Call, _types.GetMethod(
            _types.Type, "GetTypeFromHandle", [_types.RuntimeTypeHandle])!);
        il.Emit(OpCodes.Bne_Un, failure);
    }

    private MethodBuilder EmitAppendJsonShapedValueHelper(
        TypeBuilder typeBuilder,
        EmittedJsonImplementation json, AppendJsonShapedValueHelperInputs inputs,
        MethodBuilder appendValue)
    {
        if (json.IsAppendShapedValueDeclared)
            return json.AppendShapedValue;

        var appendNumber = EmitAppendJsonNumberHelper(typeBuilder, json, new AppendJsonNumberHelperInputs(inputs.Numbers));
        var method = typeBuilder.DefineMethod(
            "AppendJsonShapedValue",
            MethodAttributes.Private | MethodAttributes.Static,
            _types.Boolean,
            [
                _types.StringBuilder,
                _types.Object,
                _types.Object,
                _types.Int32,
                _types.String,
                _types.Int32,
                _types.Boolean,
                _types.Boolean,
                _types.Boolean,
                JsonPathType.MakeByRefType()
            ]);
        method.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
        json.AppendShapedValue = method;

        var typedRecordAppenders = inputs.JsonScalarRecordShapes
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Where(pair => inputs.JsonTypedScalarRecordTypes.ContainsKey(pair.Key))
            .Select((pair, ordinal) =>
            {
                TypeBuilder exactType = inputs.JsonTypedScalarRecordTypes[pair.Key];
                return (
                    Fingerprint: pair.Key,
                    Shape: pair.Value,
                    Method: typeBuilder.DefineMethod(
                        $"AppendJsonTypedScalarRecord{ordinal}",
                        MethodAttributes.Private | MethodAttributes.Static,
                        _types.Boolean,
                        [
                            _types.StringBuilder,
                            exactType,
                            _types.ObjectArray,
                            _types.Int32,
                            JsonPathType.MakeByRefType()
                        ]),
                    ArrayMethod: typeBuilder.DefineMethod(
                        $"AppendJsonTypedScalarRecordArray{ordinal}",
                        MethodAttributes.Private | MethodAttributes.Static,
                        _types.Boolean,
                        [
                            _types.StringBuilder,
                            _types.ListOfObject,
                            _types.ObjectArray,
                            _types.Int32,
                            JsonPathType.MakeByRefType()
                        ]));
            })
            .ToArray();
        foreach (var appender in typedRecordAppenders)
        {
            appender.Method.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
            appender.ArrayMethod.SetImplementationFlags(
                MethodImplAttributes.AggressiveOptimization);
        }

        var il = method.GetILGenerator();
        var tagLocal = il.DeclareLocal(_types.String);
        var shapeLocal = il.DeclareLocal(_types.ObjectArray);
        var childShapeLocal = il.DeclareLocal(_types.ObjectArray);
        var listLocal = il.DeclareLocal(_types.ListOfObject);
        var dictLocal = il.DeclareLocal(_types.DictionaryStringObject);
        var scalarLocal = il.DeclareLocal(inputs.JsonScalarRecordType);
        var valueLocal = il.DeclareLocal(_types.Object);
        var keyLocal = il.DeclareLocal(_types.String);
        var indexLocal = il.DeclareLocal(_types.Int32);
        var firstLocal = il.DeclareLocal(_types.Boolean);
        var closedLocal = il.DeclareLocal(_types.Boolean);
        var getEnumerator = _types.GetMethod(
            _types.DictionaryStringObject, "GetEnumerator", Type.EmptyTypes)!;
        var enumeratorType = getEnumerator.ReturnType;
        var enumeratorLocal = il.DeclareLocal(enumeratorType);
        var currentGetter = _types.GetProperty(enumeratorType, "Current").GetGetMethod()!;
        var pairType = currentGetter.ReturnType;
        var pairLocal = il.DeclareLocal(pairType);
        var pairKeyGetter = _types.GetProperty(pairType, "Key").GetGetMethod()!;
        var pairValueGetter = _types.GetProperty(pairType, "Value").GetGetMethod()!;
        var moveNext = _types.GetMethod(enumeratorType, "MoveNext", Type.EmptyTypes)!;

        var genericTag = il.DefineLabel();
        var numberTag = il.DefineLabel();
        var stringTag = il.DefineLabel();
        var boolTag = il.DefineLabel();
        var shapeNode = il.DefineLabel();
        var arrayNode = il.DefineLabel();
        var objectNode = il.DefineLabel();
        var invalidShape = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, shapeNode);
        il.Emit(OpCodes.Stloc, tagLocal);
        EmitStringTagBranch(il, tagLocal, "$g", genericTag);
        EmitStringTagBranch(il, tagLocal, "$n", numberTag);
        EmitStringTagBranch(il, tagLocal, "$N", numberTag);
        EmitStringTagBranch(il, tagLocal, "$s", stringTag);
        EmitStringTagBranch(il, tagLocal, "$S", stringTag);
        EmitStringTagBranch(il, tagLocal, "$b", boolTag);
        EmitStringTagBranch(il, tagLocal, "$B", boolTag);
        il.Emit(OpCodes.Br, invalidShape);

        il.MarkLabel(genericTag);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Ldarg, 4);
        il.Emit(OpCodes.Ldarg, 5);
        il.Emit(OpCodes.Ldarg, 6);
        il.Emit(OpCodes.Ldarg, 7);
        il.Emit(OpCodes.Ldarg, 8);
        il.Emit(OpCodes.Ldarg, 9);
        il.Emit(OpCodes.Call, appendValue);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(numberTag);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, invalidShape);
        EmitAppendShapedPropertyPrefix(il, json);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Call, appendNumber);
        EmitTrueReturn(il);

        il.MarkLabel(stringTag);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, invalidShape);
        EmitAppendShapedPropertyPrefix(il, json);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Call, json.AppendEscapedString!);
        EmitTrueReturn(il);

        il.MarkLabel(boolTag);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brfalse, invalidShape);
        EmitAppendShapedPropertyPrefix(il, json);
        var appendFalse = il.DefineLabel();
        var boolDone = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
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

        il.MarkLabel(shapeNode);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Castclass, _types.ObjectArray);
        il.Emit(OpCodes.Stloc, shapeLocal);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Stloc, tagLocal);
        EmitStringTagBranch(il, tagLocal, "$a", arrayNode);
        EmitStringTagBranch(il, tagLocal, "$A", arrayNode);
        EmitStringTagBranch(il, tagLocal, "$o", objectNode);
        EmitStringTagBranch(il, tagLocal, "$O", objectNode);
        il.Emit(OpCodes.Br, invalidShape);

        il.MarkLabel(arrayNode);
        il.Emit(OpCodes.Ldloc, tagLocal);
        il.Emit(OpCodes.Ldstr, "$A");
        il.Emit(OpCodes.Call, _types.GetMethod(
            _types.String, "op_Equality", [_types.String, _types.String])!);
        il.Emit(OpCodes.Stloc, closedLocal);
        EmitOpenContainerCheck();
        var arrayGuarded = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, closedLocal);
        il.Emit(OpCodes.Brfalse, arrayGuarded);
        var arrayTypeAccepted = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Brtrue, arrayTypeAccepted);
        EmitExactRuntimeTypeCheck(il, 1, _types.ListOfObject, invalidShape);
        il.MarkLabel(arrayTypeAccepted);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPropertyDescriptors);
        il.Emit(OpCodes.Brtrue, invalidShape);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
        il.Emit(OpCodes.Brtrue, invalidShape);
        il.MarkLabel(arrayGuarded);
        var arrayNotTsArray = il.DefineLabel();
        var arrayBoxed = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.ArrayStorage.Type);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, arrayNotTsArray);
        il.Emit(OpCodes.Callvirt, inputs.ArrayStorage.EnsureBoxed);
        il.Emit(OpCodes.Br, arrayBoxed);
        il.MarkLabel(arrayNotTsArray);
        il.Emit(OpCodes.Pop);
        il.MarkLabel(arrayBoxed);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);
        il.Emit(OpCodes.Stloc, listLocal);

        // A closed array of exact scalar-record carriers is the dominant JSON
        // workload shape. Select the emitted record writer once for the array,
        // then keep the element loop out of the generic shape-tag dispatcher.
        // Each helper still validates the exact carrier, materialization state,
        // and descriptor identity and reports a miss to the whole-call fallback.
        var genericArrayPath = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, closedLocal);
        il.Emit(OpCodes.Brfalse, genericArrayPath);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Isinst, _types.ObjectArray);
        il.Emit(OpCodes.Stloc, childShapeLocal);
        il.Emit(OpCodes.Ldloc, childShapeLocal);
        il.Emit(OpCodes.Brfalse, invalidShape);
        foreach (var appender in typedRecordAppenders)
        {
            var nextArrayAppender = il.DefineLabel();
            il.Emit(OpCodes.Ldsfld,
                inputs.JsonTypedScalarRecordShapeFields[appender.Fingerprint]);
            il.Emit(OpCodes.Ldloc, childShapeLocal);
            il.Emit(OpCodes.Bne_Un, nextArrayAppender);
            EmitAppendShapedPropertyPrefix(il, json);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, listLocal);
            il.Emit(OpCodes.Ldloc, childShapeLocal);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldarg, 9);
            il.Emit(OpCodes.Call, appender.ArrayMethod);
            il.Emit(OpCodes.Brfalse, invalidShape);
            EmitTrueReturn(il);
            il.MarkLabel(nextArrayAppender);
        }
        il.MarkLabel(genericArrayPath);
        EmitAppendShapedPropertyPrefix(il, json);
        EmitAppendChar(il, '[');
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, indexLocal);

        var arrayLoop = il.DefineLabel();
        var arrayDone = il.DefineLabel();
        var arrayNoComma = il.DefineLabel();
        var arrayAppended = il.DefineLabel();
        il.MarkLabel(arrayLoop);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Bge, arrayDone);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Brfalse, arrayNoComma);
        EmitAppendChar(il, ',');
        il.MarkLabel(arrayNoComma);
        il.Emit(OpCodes.Ldloc, listLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "get_Item", [_types.Int32])!);
        il.Emit(OpCodes.Stloc, valueLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldarg, 9);
        il.Emit(OpCodes.Call, method);
        il.Emit(OpCodes.Brtrue, arrayAppended);
        il.Emit(OpCodes.Ldloc, closedLocal);
        il.Emit(OpCodes.Brtrue, invalidShape);
        EmitAppendNullLiteral(il);
        il.MarkLabel(arrayAppended);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, arrayLoop);
        il.MarkLabel(arrayDone);
        EmitAppendChar(il, ']');
        EmitTrueReturn(il);

        il.MarkLabel(objectNode);
        il.Emit(OpCodes.Ldloc, tagLocal);
        il.Emit(OpCodes.Ldstr, "$O");
        il.Emit(OpCodes.Call, _types.GetMethod(
            _types.String, "op_Equality", [_types.String, _types.String])!);
        il.Emit(OpCodes.Stloc, closedLocal);
        EmitOpenContainerCheck();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.JsonScalarRecordType);
        il.Emit(OpCodes.Stloc, scalarLocal);
        var dictionaryObject = il.DefineLabel();
        var objectStorageReady = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, scalarLocal);
        il.Emit(OpCodes.Brfalse, dictionaryObject);
        il.Emit(OpCodes.Ldloc, closedLocal);
        il.Emit(OpCodes.Brfalse, invalidShape);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPropertyDescriptors);
        il.Emit(OpCodes.Brtrue, invalidShape);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
        il.Emit(OpCodes.Brtrue, invalidShape);
        il.Emit(OpCodes.Ldloc, scalarLocal);
        il.Emit(OpCodes.Callvirt, inputs.JsonScalarRecordIsMaterializedGetter);
        il.Emit(OpCodes.Brtrue, invalidShape);
        il.Emit(OpCodes.Ldloc, scalarLocal);
        il.Emit(OpCodes.Callvirt, inputs.JsonScalarRecordShapeGetter);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Bne_Un, invalidShape);
        foreach (var appender in typedRecordAppenders)
        {
            var exactType = inputs.JsonTypedScalarRecordTypes[appender.Fingerprint];
            var exactLocal = il.DeclareLocal(exactType);
            var nextAppender = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, scalarLocal);
            il.Emit(OpCodes.Isinst, exactType);
            il.Emit(OpCodes.Stloc, exactLocal);
            il.Emit(OpCodes.Ldloc, exactLocal);
            il.Emit(OpCodes.Brfalse, nextAppender);
            EmitAppendShapedPropertyPrefix(il, json);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, exactLocal);
            il.Emit(OpCodes.Ldloc, shapeLocal);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldarg, 9);
            il.Emit(OpCodes.Call, appender.Method);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(nextAppender);
        }
        il.Emit(OpCodes.Br, objectStorageReady);

        il.MarkLabel(dictionaryObject);
        var objectGuarded = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, closedLocal);
        il.Emit(OpCodes.Brfalse, objectGuarded);
        EmitExactRuntimeTypeCheck(il, 1, _types.DictionaryStringObject, invalidShape);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPropertyDescriptors);
        il.Emit(OpCodes.Brtrue, invalidShape);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
        il.Emit(OpCodes.Brtrue, invalidShape);
        il.MarkLabel(objectGuarded);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Castclass, _types.DictionaryStringObject);
        il.Emit(OpCodes.Stloc, dictLocal);
        var objectCountReady = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, closedLocal);
        il.Emit(OpCodes.Brfalse, objectCountReady);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Callvirt, _types.GetProperty(
            _types.DictionaryStringObject, "Count").GetGetMethod()!);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Mul);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bne_Un, invalidShape);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Callvirt, getEnumerator);
        il.Emit(OpCodes.Stloc, enumeratorLocal);
        il.MarkLabel(objectCountReady);
        il.MarkLabel(objectStorageReady);
        EmitAppendShapedPropertyPrefix(il, json);
        EmitAppendChar(il, '{');
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, firstLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, indexLocal);

        var objectLoop = il.DefineLabel();
        var objectDone = il.DefineLabel();
        var objectOmitted = il.DefineLabel();
        il.MarkLabel(objectLoop);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge, objectDone);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Stloc, keyLocal);
        var openObjectRead = il.DefineLabel();
        var objectValueReady = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, scalarLocal);
        il.Emit(OpCodes.Brfalse, openObjectRead);
        il.Emit(OpCodes.Ldloc, scalarLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Div);
        il.Emit(OpCodes.Callvirt, inputs.JsonScalarRecordGetValue);
        il.Emit(OpCodes.Stloc, valueLocal);
        il.Emit(OpCodes.Br, objectValueReady);
        il.MarkLabel(openObjectRead);
        var openDictionaryRead = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, closedLocal);
        il.Emit(OpCodes.Brfalse, openDictionaryRead);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, moveNext);
        il.Emit(OpCodes.Brfalse, invalidShape);
        il.Emit(OpCodes.Ldloca, enumeratorLocal);
        il.Emit(OpCodes.Call, currentGetter);
        il.Emit(OpCodes.Stloc, pairLocal);
        il.Emit(OpCodes.Ldloca, pairLocal);
        il.Emit(OpCodes.Call, pairKeyGetter);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Call, _types.GetMethod(
            _types.String, "op_Equality", [_types.String, _types.String])!);
        il.Emit(OpCodes.Brfalse, invalidShape);
        il.Emit(OpCodes.Ldloca, pairLocal);
        il.Emit(OpCodes.Call, pairValueGetter);
        il.Emit(OpCodes.Stloc, valueLocal);
        il.Emit(OpCodes.Br, objectValueReady);
        il.MarkLabel(openDictionaryRead);
        il.Emit(OpCodes.Ldloc, dictLocal);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldloca, valueLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.DictionaryStringObject,
            "TryGetValue",
            [_types.String, _types.Object.MakeByRefType()])!);
        il.Emit(OpCodes.Pop);
        il.MarkLabel(objectValueReady);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, valueLocal);
        il.Emit(OpCodes.Ldloc, shapeLocal);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldloc, keyLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ldloc, firstLocal);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ceq);
        il.Emit(OpCodes.Ldarg, 9);
        il.Emit(OpCodes.Call, method);
        il.Emit(OpCodes.Brfalse, objectOmitted);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, firstLocal);
        var objectContinue = il.DefineLabel();
        il.Emit(OpCodes.Br, objectContinue);
        il.MarkLabel(objectOmitted);
        il.Emit(OpCodes.Ldloc, closedLocal);
        il.Emit(OpCodes.Brtrue, invalidShape);
        il.MarkLabel(objectContinue);
        il.Emit(OpCodes.Ldloc, indexLocal);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, indexLocal);
        il.Emit(OpCodes.Br, objectLoop);
        il.MarkLabel(objectDone);
        EmitAppendChar(il, '}');
        EmitTrueReturn(il);

        il.MarkLabel(invalidShape);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        foreach (var appender in typedRecordAppenders)
        {
            EmitTypedRecordAppender(
                appender.Fingerprint, appender.Shape, appender.Method);
            EmitTypedRecordArrayAppender(
                appender.Fingerprint, appender.Method, appender.ArrayMethod);
        }
        return method;

        // Only open shapes can reach a generic child. Keep its shaped
        // ancestors in the same path as the ordinary compact writer.
        void EmitOpenContainerCheck()
        {
            var closed = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, closedLocal);
            il.Emit(OpCodes.Brtrue, closed);
            il.Emit(OpCodes.Ldarg, 9);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Call, json.EnterValue);
            il.MarkLabel(closed);
        }

        void EmitTypedRecordAppender(
            string fingerprint,
            JsonSerializationShape.Record shape,
            MethodBuilder appenderMethod)
        {
            var appenderIl = appenderMethod.GetILGenerator();
            for (int index = 0; index < shape.Fields.Count; index++)
            {
                appenderIl.Emit(OpCodes.Ldarg_0);
                appenderIl.Emit(OpCodes.Ldstr, string.Concat(
                    index == 0 ? "{" : ",",
                    Runtime.BuiltIns.JsonStringEscaper.Quote(
                        shape.Fields[index].Key),
                    ":"));
                EmitStringBuilderAppendString(appenderIl);

                FieldBuilder valueField =
                    inputs.JsonTypedScalarRecordValueFields[(fingerprint, index)];
                switch (shape.Fields[index].Value)
                {
                    case JsonSerializationShape.Number:
                        appenderIl.Emit(OpCodes.Ldarg_0);
                        appenderIl.Emit(OpCodes.Ldarg_1);
                        appenderIl.Emit(OpCodes.Ldfld, valueField);
                        appenderIl.Emit(OpCodes.Call, appendNumber);
                        break;
                    case JsonSerializationShape.String:
                        appenderIl.Emit(OpCodes.Ldarg_0);
                        appenderIl.Emit(OpCodes.Ldarg_1);
                        appenderIl.Emit(OpCodes.Ldfld, valueField);
                        appenderIl.Emit(OpCodes.Call, json.AppendEscapedString!);
                        break;
                    case JsonSerializationShape.Boolean:
                    {
                        var appendFalse = appenderIl.DefineLabel();
                        var boolDone = appenderIl.DefineLabel();
                        appenderIl.Emit(OpCodes.Ldarg_1);
                        appenderIl.Emit(OpCodes.Ldfld, valueField);
                        appenderIl.Emit(OpCodes.Brfalse, appendFalse);
                        appenderIl.Emit(OpCodes.Ldarg_0);
                        appenderIl.Emit(OpCodes.Ldstr, "true");
                        EmitStringBuilderAppendString(appenderIl);
                        appenderIl.Emit(OpCodes.Br, boolDone);
                        appenderIl.MarkLabel(appendFalse);
                        appenderIl.Emit(OpCodes.Ldarg_0);
                        appenderIl.Emit(OpCodes.Ldstr, "false");
                        EmitStringBuilderAppendString(appenderIl);
                        appenderIl.MarkLabel(boolDone);
                        break;
                    }
                    default:
                    {
                        var appended = appenderIl.DefineLabel();
                        appenderIl.Emit(OpCodes.Ldarg_0);
                        appenderIl.Emit(OpCodes.Ldarg_1);
                        appenderIl.Emit(OpCodes.Ldfld, valueField);
                        appenderIl.Emit(OpCodes.Ldarg_2);
                        appenderIl.Emit(OpCodes.Ldc_I4, 2 + index * 2);
                        appenderIl.Emit(OpCodes.Ldelem_Ref);
                        appenderIl.Emit(OpCodes.Ldarg_3);
                        appenderIl.Emit(OpCodes.Ldc_I4_1);
                        appenderIl.Emit(OpCodes.Add);
                        appenderIl.Emit(OpCodes.Ldnull);
                        appenderIl.Emit(OpCodes.Ldc_I4_0);
                        appenderIl.Emit(OpCodes.Ldc_I4_0);
                        appenderIl.Emit(OpCodes.Ldc_I4_0);
                        appenderIl.Emit(OpCodes.Ldc_I4_0);
                        appenderIl.Emit(OpCodes.Ldarg, 4);
                        appenderIl.Emit(OpCodes.Call, method);
                        appenderIl.Emit(OpCodes.Brtrue, appended);
                        appenderIl.Emit(OpCodes.Ldc_I4_0);
                        appenderIl.Emit(OpCodes.Ret);
                        appenderIl.MarkLabel(appended);
                        break;
                    }
                }
            }
            EmitAppendChar(appenderIl, '}');
            appenderIl.Emit(OpCodes.Ldc_I4_1);
            appenderIl.Emit(OpCodes.Ret);
        }

        void EmitTypedRecordArrayAppender(
            string fingerprint,
            MethodBuilder recordAppender,
            MethodBuilder arrayAppender)
        {
            TypeBuilder exactType = inputs.JsonTypedScalarRecordTypes[fingerprint];
            bool mayHaveDescriptors =
                inputs.UsesDynamicPropertyDescriptors ||
                inputs.UsesObjectIntegrityMutation ||
                inputs.PotentiallyMaterializesUnknownCompactObjectRecordShape;
            bool mayHavePrototypeEntry =
                inputs.UsesArrayPrototypeMutation ||
                inputs.UsesClassPrototypeMutation ||
                inputs.UsesObjectIntegrityMutation ||
                inputs.PotentiallyMaterializesUnknownCompactObjectRecordShape;

            var appenderIl = arrayAppender.GetILGenerator();
            var index = appenderIl.DeclareLocal(_types.Int32);
            var exact = appenderIl.DeclareLocal(exactType);
            var loop = appenderIl.DefineLabel();
            var noComma = appenderIl.DefineLabel();
            var failed = appenderIl.DefineLabel();
            var done = appenderIl.DefineLabel();

            EmitAppendChar(appenderIl, '[');
            appenderIl.Emit(OpCodes.Ldc_I4_0);
            appenderIl.Emit(OpCodes.Stloc, index);
            appenderIl.MarkLabel(loop);
            appenderIl.Emit(OpCodes.Ldloc, index);
            appenderIl.Emit(OpCodes.Ldarg_1);
            appenderIl.Emit(OpCodes.Callvirt, _types.GetProperty(
                _types.ListOfObject, "Count").GetGetMethod()!);
            appenderIl.Emit(OpCodes.Bge, done);
            appenderIl.Emit(OpCodes.Ldloc, index);
            appenderIl.Emit(OpCodes.Brfalse, noComma);
            EmitAppendChar(appenderIl, ',');
            appenderIl.MarkLabel(noComma);

            appenderIl.Emit(OpCodes.Ldarg_1);
            appenderIl.Emit(OpCodes.Ldloc, index);
            appenderIl.Emit(OpCodes.Callvirt, _types.GetMethod(
                _types.ListOfObject, "get_Item", [_types.Int32])!);
            appenderIl.Emit(OpCodes.Isinst, exactType);
            appenderIl.Emit(OpCodes.Stloc, exact);
            appenderIl.Emit(OpCodes.Ldloc, exact);
            appenderIl.Emit(OpCodes.Brfalse, failed);

            if (mayHaveDescriptors)
            {
                appenderIl.Emit(OpCodes.Ldloc, exact);
                appenderIl.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPropertyDescriptors);
                appenderIl.Emit(OpCodes.Brtrue, failed);
            }
            if (mayHavePrototypeEntry)
            {
                appenderIl.Emit(OpCodes.Ldloc, exact);
                appenderIl.Emit(OpCodes.Call, inputs.DescriptorStorage.HasPrototypeEntry);
                appenderIl.Emit(OpCodes.Brtrue, failed);
            }

            appenderIl.Emit(OpCodes.Ldloc, exact);
            appenderIl.Emit(OpCodes.Callvirt,
                inputs.JsonScalarRecordIsMaterializedGetter);
            appenderIl.Emit(OpCodes.Brtrue, failed);
            appenderIl.Emit(OpCodes.Ldloc, exact);
            appenderIl.Emit(OpCodes.Callvirt, inputs.JsonScalarRecordShapeGetter);
            appenderIl.Emit(OpCodes.Ldarg_2);
            appenderIl.Emit(OpCodes.Bne_Un, failed);

            appenderIl.Emit(OpCodes.Ldarg_0);
            appenderIl.Emit(OpCodes.Ldloc, exact);
            appenderIl.Emit(OpCodes.Ldarg_2);
            appenderIl.Emit(OpCodes.Ldarg_3);
            appenderIl.Emit(OpCodes.Ldc_I4_1);
            appenderIl.Emit(OpCodes.Add);
            appenderIl.Emit(OpCodes.Ldarg, 4);
            appenderIl.Emit(OpCodes.Call, recordAppender);
            appenderIl.Emit(OpCodes.Brfalse, failed);

            appenderIl.Emit(OpCodes.Ldloc, index);
            appenderIl.Emit(OpCodes.Ldc_I4_1);
            appenderIl.Emit(OpCodes.Add);
            appenderIl.Emit(OpCodes.Stloc, index);
            appenderIl.Emit(OpCodes.Br, loop);

            appenderIl.MarkLabel(done);
            EmitAppendChar(appenderIl, ']');
            appenderIl.Emit(OpCodes.Ldc_I4_1);
            appenderIl.Emit(OpCodes.Ret);
            appenderIl.MarkLabel(failed);
            appenderIl.Emit(OpCodes.Ldc_I4_0);
            appenderIl.Emit(OpCodes.Ret);
        }
    }

    private void EmitAppendShapedPropertyPrefix(ILGenerator il, EmittedJsonImplementation json)
    {
        var noPrefix = il.DefineLabel();
        var noComma = il.DefineLabel();
        il.Emit(OpCodes.Ldarg, 7);
        il.Emit(OpCodes.Brfalse, noPrefix);
        il.Emit(OpCodes.Ldarg, 8);
        il.Emit(OpCodes.Brfalse, noComma);
        EmitAppendChar(il, ',');
        il.MarkLabel(noComma);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg, 4);
        il.Emit(OpCodes.Call, json.AppendEscapedString!);
        EmitAppendChar(il, ':');
        il.MarkLabel(noPrefix);
    }

    private void EmitAppendChar(ILGenerator il, char value)
    {
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4, (int)value);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(
            _types.StringBuilder, "Append", [_types.Char]));
        il.Emit(OpCodes.Pop);
    }

    // Only the first direct record-array field of the root gets a count.
    // Descriptor identity selects the same field in the parser, without
    // walking the graph again or retaining any of the serialized objects.
    private static int JsonArrayHintField(JsonSerializationShape.Record shape)
    {
        for (int i = 0; i < shape.Fields.Count; i++)
            if (shape.Fields[i].Value is JsonSerializationShape.Array { Element: JsonSerializationShape.Record })
                return i;
        return -1;
    }

    private void EmitJsonShapeAssociation(ILGenerator il, JsonStringifyShapedMethodInputs inputs)
    {
        var done = il.DefineLabel();
        var descriptorOnly = il.DefineLabel();
        foreach (var (fingerprint, shape) in inputs.JsonScalarRecordShapes.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            int field = JsonArrayHintField(shape);
            if (field < 0 || !inputs.JsonTypedScalarRecordTypes.TryGetValue(fingerprint, out var carrier) ||
                !IsDirectlyParseableJsonShape(shape))
                continue;

            var next = il.DefineLabel();
            var root = il.DeclareLocal(carrier);
            var count = il.DeclareLocal(_types.Int32);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, carrier);
            il.Emit(OpCodes.Stloc, root);
            il.Emit(OpCodes.Ldloc, root);
            il.Emit(OpCodes.Brfalse, next);
            // The successful closed writer already verified this field's
            // representation and synchronized the dense backing list.
            il.Emit(OpCodes.Ldloc, root);
            il.Emit(OpCodes.Ldfld, inputs.JsonTypedScalarRecordValueFields[(fingerprint, field)]);
            il.Emit(OpCodes.Castclass, _types.ListOfObject);
            il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.ListOfObject, "Count").GetGetMethod()!);
            il.Emit(OpCodes.Stloc, count);
            // A list's first allocation already accommodates four items.
            // Use the same eager reservation ceiling as counted push loops.
            il.Emit(OpCodes.Ldloc, count);
            il.Emit(OpCodes.Ldc_I4_4);
            il.Emit(OpCodes.Ble, descriptorOnly);
            il.Emit(OpCodes.Ldloc, count);
            il.Emit(OpCodes.Ldc_I4, 1_000_000);
            il.Emit(OpCodes.Bgt, descriptorOnly);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloc, count);
            il.Emit(OpCodes.Newobj, typeof(Tuple<object, int>).GetConstructor([typeof(object), typeof(int)])!);
            il.Emit(OpCodes.Br, done);
            il.MarkLabel(next);
        }
        il.MarkLabel(descriptorOnly);
        il.Emit(OpCodes.Ldarg_1);
        il.MarkLabel(done);
    }

    private void EmitJsonStringifyShapedMethod(
        TypeBuilder typeBuilder,
        EmittedJsonImplementation json, JsonStringifyShapedMethodInputs inputs,
        MethodBuilder appendValue)
    {
        var (registerShape, _) = EmitJsonShapeAssociationHelpers(typeBuilder, json);
        var prototypesSafe = EmitJsonShapePrototypesSafeHelper(
            typeBuilder,
            json,
            new JsonShapePrototypesSafeHelperInputs(
                inputs.ArrayOperations,
                inputs.DescriptorStorage,
                inputs.ObjectPrototypeField,
                inputs.ObjectPrototypePopulateMethod
            )
        );
        var canUseShape = EmitCanUseJsonShapeHelper(
            typeBuilder,
            json,
            new CanUseJsonShapeHelperInputs(inputs.ArrayStorage, inputs.DescriptorStorage)
        );
        var appendShaped = EmitAppendJsonShapedValueHelper(
            typeBuilder,
            json,
            new AppendJsonShapedValueHelperInputs(
                inputs.ArrayStorage,
                inputs.DescriptorStorage,
                inputs.JsonScalarRecordGetValue,
                inputs.JsonScalarRecordIsMaterializedGetter,
                inputs.JsonScalarRecordShapeGetter,
                inputs.JsonScalarRecordType,
                inputs.JsonTypedScalarRecordShapeFields,
                inputs.JsonTypedScalarRecordTypes,
                inputs.JsonTypedScalarRecordValueFields,
                inputs.Numbers,
                inputs.JsonScalarRecordShapes,
                inputs.PotentiallyMaterializesUnknownCompactObjectRecordShape,
                inputs.UsesArrayPrototypeMutation,
                inputs.UsesClassPrototypeMutation,
                inputs.UsesDynamicPropertyDescriptors,
                inputs.UsesObjectIntegrityMutation
            ),
            appendValue
        );
        var method = typeBuilder.DefineMethod(
            "JsonStringifyShaped",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Object,
            [_types.Object, _types.Object, _types.Boolean]);
        method.SetImplementationFlags(MethodImplAttributes.AggressiveOptimization);
        json.StringifyShaped = method;

        var il = method.GetILGenerator();
        var fallback = il.DefineLabel();
        var undefinedRoot = il.DefineLabel();
        var cleanupDone = il.DefineLabel();
        var builderLocal = il.DeclareLocal(_types.StringBuilder);
        var resultLocal = il.DeclareLocal(_types.Object);
        var fallbackLocal = il.DeclareLocal(_types.Boolean);

        il.Emit(OpCodes.Call, prototypesSafe);
        il.Emit(OpCodes.Brfalse, fallback);
        var shapeReady = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Brtrue, shapeReady);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, canUseShape);
        il.Emit(OpCodes.Brfalse, fallback);
        il.MarkLabel(shapeReady);

        il.Emit(OpCodes.Call, json.RentStringBuilder!);
        il.Emit(OpCodes.Stloc, builderLocal);
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldloc, builderLocal);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldstr, "");
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloca, il.DeclareLocal(JsonPathType));
        il.Emit(OpCodes.Call, appendShaped);
        il.Emit(OpCodes.Brfalse, undefinedRoot);
        il.Emit(OpCodes.Ldloc, builderLocal);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "ToString"));
        il.Emit(OpCodes.Stloc, resultLocal);
        var resultRegistered = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Brfalse, resultRegistered);
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Castclass, _types.String);
        EmitJsonShapeAssociation(il, inputs);
        il.Emit(OpCodes.Call, registerShape);
        il.MarkLabel(resultRegistered);
        il.Emit(OpCodes.Leave, cleanupDone);

        il.MarkLabel(undefinedRoot);
        var storeUndefined = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Brfalse, storeUndefined);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, fallbackLocal);
        il.Emit(OpCodes.Leave, cleanupDone);
        il.MarkLabel(storeUndefined);
        il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
        il.Emit(OpCodes.Stloc, resultLocal);
        il.Emit(OpCodes.Leave, cleanupDone);

        il.BeginFinallyBlock();
        il.Emit(OpCodes.Ldloc, builderLocal);
        il.Emit(OpCodes.Call, json.ReturnStringBuilder!);
        il.EndExceptionBlock();
        il.MarkLabel(cleanupDone);
        il.Emit(OpCodes.Ldloc, fallbackLocal);
        il.Emit(OpCodes.Brtrue, fallback);
        il.Emit(OpCodes.Ldloc, resultLocal);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(fallback);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, json.Stringify);
        il.Emit(OpCodes.Ret);
    }
}
