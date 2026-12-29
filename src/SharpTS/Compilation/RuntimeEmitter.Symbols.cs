using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    /// <summary>
    /// Emits: private static Dictionary&lt;object, object?&gt; GetSymbolDict(object obj)
    /// Returns the symbol dictionary for an object from its storage table.
    /// </summary>
    private void EmitGetSymbolDict(TypeBuilder typeBuilder, EmittedSymbolRuntime symbols, FieldBuilder symbolStorageField,
        FieldBuilder typeSymbolStorageField, FieldInfo? promiseFieldsFlag)
    {
        var symbolDictType = _types.DictionaryObjectObject;
        var symbolStorageType = _types.MakeGenericType(_types.ConditionalWeakTableOpen, _types.Object, symbolDictType);
        var typeSymbolStorageType = typeSymbolStorageField.FieldType;
        var typeSymbolTryGet = _types.GetMethod(typeSymbolStorageType, "TryGetValue",
            [_types.Object, symbolDictType.MakeByRefType()]);
        var typeSymbolSetItem = _types.GetMethod(typeSymbolStorageType, "set_Item",
            _types.Object, symbolDictType);

        var method = typeBuilder.DefineMethod(
            "GetSymbolDict",
            MethodAttributes.Assembly | MethodAttributes.Static,
            symbolDictType,
            [_types.Object]
        );
        symbols.GetStorage = method;

        var il = method.GetILGenerator();

        EmitMarkPromiseFields(il, promiseFieldsFlag);
        var weakStorage = il.DefineLabel();
        var existingTypeDict = il.DefineLabel();
        var typeKey = il.DeclareLocal(_types.Type);
        var typeDict = il.DeclareLocal(symbolDictType);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Type);
        il.Emit(OpCodes.Stloc, typeKey);
        il.Emit(OpCodes.Ldloc, typeKey);
        il.Emit(OpCodes.Brfalse, weakStorage);
        il.Emit(OpCodes.Ldsfld, typeSymbolStorageField);
        il.Emit(OpCodes.Ldloc, typeKey);
        il.Emit(OpCodes.Ldloca, typeDict);
        il.Emit(OpCodes.Callvirt, typeSymbolTryGet);
        il.Emit(OpCodes.Brtrue, existingTypeDict);
        il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(symbolDictType));
        il.Emit(OpCodes.Stloc, typeDict);
        il.Emit(OpCodes.Ldsfld, typeSymbolStorageField);
        il.Emit(OpCodes.Ldloc, typeKey);
        il.Emit(OpCodes.Ldloc, typeDict);
        il.Emit(OpCodes.Callvirt, typeSymbolSetItem);
        il.MarkLabel(existingTypeDict);
        il.Emit(OpCodes.Ldloc, typeDict);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(weakStorage);
        // return _symbolStorage.GetOrCreateValue(obj);
        il.Emit(OpCodes.Ldsfld, symbolStorageField);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(symbolStorageType, "GetOrCreateValue", [_types.Object])!);
        il.Emit(OpCodes.Ret);

        // Iterator helpers can be emitted on a separate type in the same assembly.
        // Their read-only probes must not attach empty storage to inspected objects.
        var tryGet = typeBuilder.DefineMethod(
            "TryGetSymbolDict", MethodAttributes.Assembly | MethodAttributes.Static,
            symbolDictType, [_types.Object]);
        symbols.TryGetStorage = tryGet;
        var readIl = tryGet.GetILGenerator();
        var result = readIl.DeclareLocal(symbolDictType);
        var weakRead = readIl.DefineLabel();
        var readTypeKey = readIl.DeclareLocal(_types.Type);
        readIl.Emit(OpCodes.Ldarg_0);
        readIl.Emit(OpCodes.Isinst, _types.Type);
        readIl.Emit(OpCodes.Stloc, readTypeKey);
        readIl.Emit(OpCodes.Ldloc, readTypeKey);
        readIl.Emit(OpCodes.Brfalse, weakRead);
        readIl.Emit(OpCodes.Ldsfld, typeSymbolStorageField);
        readIl.Emit(OpCodes.Ldloc, readTypeKey);
        readIl.Emit(OpCodes.Ldloca, result);
        readIl.Emit(OpCodes.Callvirt, typeSymbolTryGet);
        readIl.Emit(OpCodes.Pop);
        readIl.Emit(OpCodes.Ldloc, result);
        readIl.Emit(OpCodes.Ret);
        readIl.MarkLabel(weakRead);
        readIl.Emit(OpCodes.Ldsfld, symbolStorageField);
        readIl.Emit(OpCodes.Ldarg_0);
        readIl.Emit(OpCodes.Ldloca, result);
        readIl.Emit(OpCodes.Callvirt, _types.GetMethod(symbolStorageType, "TryGetValue",
            [_types.Object, symbolDictType.MakeByRefType()])!);
        readIl.Emit(OpCodes.Pop);
        readIl.Emit(OpCodes.Ldloc, result);
        readIl.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: private static bool IsSymbol(object obj)
    /// Returns true if the object is a TSSymbol.
    /// </summary>
    private void EmitIsSymbol(TypeBuilder typeBuilder, EmittedSymbolRuntime symbols)
    {
        var method = typeBuilder.DefineMethod(
            "IsSymbol",
            MethodAttributes.Private | MethodAttributes.Static,
            _types.Boolean,
            [_types.Object]
        );
        symbols.IsSymbol = method;

        var il = method.GetILGenerator();
        var falseLabel = il.DefineLabel();
        var doneLabel = il.DefineLabel();

        // if (obj == null) return false;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, falseLabel);

        // return obj.GetType().Name == "$TSSymbol";
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Callvirt, _types.GetMethodNoParams(_types.Object, "GetType"));
        il.Emit(OpCodes.Callvirt, _types.GetProperty(_types.Type, "Name").GetGetMethod()!);
        il.Emit(OpCodes.Ldstr, "$TSSymbol");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "op_Equality", _types.String, _types.String));
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(falseLabel);
        il.Emit(OpCodes.Ldc_I4_0);

        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>Derives a declared method name from an already canonical property key.</summary>
    private void EmitSymbolMethodName(TypeBuilder typeBuilder, EmittedSymbolRuntime symbols)
    {
        var method = typeBuilder.DefineMethod(
            "GetSymbolMethodName", MethodAttributes.Assembly | MethodAttributes.Static,
            _types.String, [_types.Object, _types.String]);
        symbols.MethodName = method;
        var il = method.GetILGenerator();
        var symbol = il.DeclareLocal(symbols.Type);
        var description = il.DeclareLocal(_types.String);
        var ordinaryKey = il.DefineLabel();
        var noDescription = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, symbols.Type);
        il.Emit(OpCodes.Stloc, symbol);
        il.Emit(OpCodes.Ldloc, symbol);
        il.Emit(OpCodes.Brfalse, ordinaryKey);
        il.Emit(OpCodes.Ldloc, symbol);
        il.Emit(OpCodes.Callvirt, symbols.DescriptionGetter);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Stloc, description);
        il.Emit(OpCodes.Ldloc, description);
        il.Emit(OpCodes.Brfalse, noDescription);
        il.Emit(OpCodes.Ldstr, "[");
        il.Emit(OpCodes.Ldloc, description);
        il.Emit(OpCodes.Ldstr, "]");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String, _types.String));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(noDescription);
        il.Emit(OpCodes.Ldstr, "");
        il.Emit(OpCodes.Ret);
        il.MarkLabel(ordinaryKey);
        var fallbackName = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, fallbackName);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(fallbackName);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// Emits: public static void DisposeResource(object resource, object disposeSymbol)
    /// Disposes a resource using Symbol.dispose if available.
    /// </summary>
    private void EmitDisposeResource(
        TypeBuilder typeBuilder, EmittedResourceDisposalRuntime disposal,
        MethodInfo getIndex, Type undefinedType, MethodInfo invokeMethod)
    {
        var method = typeBuilder.DefineMethod(
            "DisposeResource",
            MethodAttributes.Public | MethodAttributes.Static,
            _types.Void,
            [_types.Object, _types.Object]
        );
        disposal.Dispose = method;

        var il = method.GetILGenerator();
        var doneLabel = il.DefineLabel();
        var noDisposeLabel = il.DefineLabel();
        var hasDisposeLabel = il.DefineLabel();
        var invokeLabel = il.DefineLabel();

        var disposeMethodLocal = il.DeclareLocal(_types.Object); // local 0: dispose method

        // if (resource == null) return;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Brfalse, doneLabel);

        // Use the shared indexed-get path so descriptor-backed symbol
        // properties yield their value and accessor descriptors invoke with
        // the resource as receiver.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, getIndex);
        il.Emit(OpCodes.Stloc, disposeMethodLocal);

        // if (disposeMethod == null) return;
        il.Emit(OpCodes.Ldloc, disposeMethodLocal);
        il.Emit(OpCodes.Brfalse, noDisposeLabel);
        il.Emit(OpCodes.Ldloc, disposeMethodLocal);
        il.Emit(OpCodes.Isinst, undefinedType);
        il.Emit(OpCodes.Brtrue, noDisposeLabel);

        // Invoke the dispose method with resource as the context
        // Use InvokeMethodValue(thisObj, method, args) which handles various function types
        il.Emit(OpCodes.Ldarg_0); // resource (for 'this' context)
        il.Emit(OpCodes.Ldloc, disposeMethodLocal);
        il.Emit(OpCodes.Ldc_I4_0); // no additional args
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Call, invokeMethod);
        il.Emit(OpCodes.Pop); // Discard return value
        il.Emit(OpCodes.Br, doneLabel);

        // No dispose method - check for .NET IDisposable
        il.MarkLabel(noDisposeLabel);
        var notDisposableLabel = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, typeof(IDisposable));
        il.Emit(OpCodes.Brfalse, notDisposableLabel);

        // Call IDisposable.Dispose()
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, typeof(IDisposable));
        il.Emit(OpCodes.Callvirt, _types.DisposableDispose);
        il.Emit(OpCodes.Br, doneLabel);

        il.MarkLabel(notDisposableLabel);
        // No disposal method - silently return (TypeScript allows this)

        il.MarkLabel(doneLabel);
        il.Emit(OpCodes.Ret);
    }
}

