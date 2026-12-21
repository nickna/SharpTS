using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private readonly record struct IteratorZipInputs(
        CollectionConsumerInputs Iteration, EmittedFunctionAttributesRuntime Attributes,
        FieldInfo Undefined, MethodInfo SetPrototype, ProxyOwnKeysCallInputs Keys);

    // TC39 Joint Iteration (May 29, 2026). Both factories acquire records
    // eagerly. Only MoveNext advances the inner records. A record whose own
    // step failed must be omitted from the reverse-order close operation.
    private readonly record struct ZipSource(
        Type Type, ConstructorBuilder Constructor, MethodBuilder Step, MethodBuilder Close,
        FieldBuilder Key, FieldBuilder Value, FieldBuilder Padding);

    private readonly record struct ZipState(
        FieldBuilder Sources, FieldBuilder Keyed, FieldBuilder Mode, FieldBuilder Current,
        FieldBuilder Running, FieldBuilder Completed);

    private enum ZipMode { Shortest, Strict, Longest }

    private Type EmitIteratorZip(TypeBuilder owner, ModuleBuilder module, EmittedIteratorHelpersRuntime helpers,
        IteratorZipInputs inputs)
    {
        var source = EmitZipSource(module, inputs);
        var type = EmitTypeDefinitions.DefineType(module, "$ZipIterator",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, _types.Object,
            [_types.IEnumeratorOfObject, _types.IEnumerator, _types.IDisposable,
             _types.IEnumerableOfObject, _types.IEnumerable]);
        var state = new ZipState(
            type.DefineField("_sources", _types.ListOfObject, FieldAttributes.Private | FieldAttributes.InitOnly),
            type.DefineField("_keyed", _types.Boolean, FieldAttributes.Private | FieldAttributes.InitOnly),
            type.DefineField("_mode", _types.Int32, FieldAttributes.Private | FieldAttributes.InitOnly),
            type.DefineField("_current", _types.Object, FieldAttributes.Private),
            type.DefineField("_running", _types.Boolean, FieldAttributes.Private),
            type.DefineField("_completed", _types.Boolean, FieldAttributes.Private));

        EmitCurrentProperty(type, state.Current);
        EmitResetThrows(type);
        EmitGetEnumeratorReturnsSelf(type);
        var close = EmitZipCloseAll(type, state, source);
        var ctor = EmitZipConstructor(type, inputs, state, source, close, EmitZipOwnKeys(owner, inputs));
        var row = EmitZipRow(type, inputs, state, source);
        EmitZipResume(type, inputs, state, row, close);
        type.CreateType();

        helpers.Zip = Factory("IteratorZip", false);
        helpers.ZipKeyed = Factory("IteratorZipKeyed", true);
        return type;

        MethodBuilder Factory(string name, bool keyed)
        {
            var method = owner.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static,
                _types.Object, [_types.ObjectArray]);
            method.SetCustomAttribute(inputs.Attributes.NonConstructibleCtor, CustomAttributeEncoder.EmptyBlob);
            var il = method.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(keyed ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Newobj, ctor);
            il.Emit(OpCodes.Ret);
            return method;
        }
    }

    private ZipSource EmitZipSource(ModuleBuilder module, IteratorZipInputs inputs)
    {
        var type = EmitTypeDefinitions.DefineType(module, "$ZipInput",
            TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, _types.Object);
        var key = type.DefineField("Key", _types.Object, FieldAttributes.Public | FieldAttributes.InitOnly);
        var padding = type.DefineField("Padding", _types.Object, FieldAttributes.Public);
        var value = type.DefineField("Value", _types.Object, FieldAttributes.Public);
        var active = type.DefineField("_iterator", _types.Object, FieldAttributes.Private);
        var method = type.DefineField("_next", _types.Object, FieldAttributes.Private | FieldAttributes.InitOnly);
        var position = type.DefineField("_index", _types.Int32, FieldAttributes.Private);
        var end = type.DefineField("_end", _types.Int32, FieldAttributes.Private | FieldAttributes.InitOnly);

        // (source, key, allowBareIterator). Use the same symbol lookup,
        // captured next method and intrinsic carriers as other consumers.
        var ctor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard,
            [_types.Object, _types.Object, _types.Boolean]);
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetDefaultConstructor(_types.Object));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stfld, key);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, inputs.Undefined);
        il.Emit(OpCodes.Stfld, padding);
        var bare = il.DefineLabel();
        var normal = il.DefineLabel();
        var captured = il.DefineLabel();
        var intrinsic = il.DefineLabel();
        var store = il.DefineLabel();
        var record = EmitAcquireCollectionIterator(il, inputs.Iteration, () =>
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, inputs.Iteration.Records.RequireObject);
        }, bare);
        il.Emit(OpCodes.Ldloc, record.Indexed);
        il.Emit(OpCodes.Brtrue, intrinsic);
        il.Emit(OpCodes.Ldloc, record.Enumerator);
        il.Emit(OpCodes.Brfalse, captured);
        il.Emit(OpCodes.Br, normal);

        // Only the inner inputs use GetIteratorFlattenable, which permits
        // an object with next but no @@iterator. A missing/non-callable
        // next is observed at step time, not when creating the record.
        il.MarkLabel(bare);
        var allow = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Brtrue, allow);
        EmitZipError(il, inputs, "Value is not iterable");
        il.MarkLabel(allow);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stloc, record.Iterator);
        il.MarkLabel(normal);
        il.Emit(OpCodes.Ldloc, record.Iterator);
        il.Emit(OpCodes.Call, inputs.Iteration.Records.NextMethod);
        il.Emit(OpCodes.Stloc, record.Next);
        il.MarkLabel(captured);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_M1);
        il.Emit(OpCodes.Stfld, end);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, record.Next);
        il.Emit(OpCodes.Stfld, method);
        il.Emit(OpCodes.Br, store);

        il.MarkLabel(intrinsic);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, record.IndexedLength);
        il.Emit(OpCodes.Stfld, end);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stloc, record.Iterator);
        il.MarkLabel(store);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, record.Iterator);
        il.Emit(OpCodes.Stfld, active);
        il.Emit(OpCodes.Ret);

        // Clear the active slot before stepping and restore it only for
        // successful values. A strict length probe skips the value getter.
        var step = type.DefineMethod("Step", MethodAttributes.Public, _types.Boolean, [_types.Boolean]);
        il = step.GetILGenerator();
        var iterator = il.DeclareLocal(_types.Object);
        var result = il.DeclareLocal(_types.Object);
        var indexed = il.DefineLabel();
        var advance = il.DefineLabel();
        var success = il.DefineLabel();
        var done = il.DefineLabel();
        LoadZipField(il, active);
        il.Emit(OpCodes.Stloc, iterator);
        il.Emit(OpCodes.Ldloc, iterator);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, active);
        LoadZipField(il, end);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Bge, indexed);
        il.Emit(OpCodes.Ldloc, iterator);
        LoadZipField(il, method);
        il.Emit(OpCodes.Call, inputs.Iteration.Records.InvokeNext);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Call, inputs.Iteration.Protocol.Done);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, success);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Call, inputs.Iteration.Protocol.Value);
        il.Emit(OpCodes.Stfld, value);
        il.Emit(OpCodes.Br, success);

        il.MarkLabel(indexed);
        LoadZipField(il, position);
        LoadZipField(il, end);
        il.Emit(OpCodes.Bge, done);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brfalse, advance);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, iterator);
        LoadZipField(il, position);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Call, inputs.Iteration.ObjectRead.Index);
        il.Emit(OpCodes.Stfld, value);
        il.MarkLabel(advance);
        il.Emit(OpCodes.Ldarg_0);
        LoadZipField(il, position);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stfld, position);
        il.MarkLabel(success);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, iterator);
        il.Emit(OpCodes.Stfld, active);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ldarg_0);
        LoadZipField(il, padding);
        il.Emit(OpCodes.Stfld, value);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);

        var close = type.DefineMethod("Close", MethodAttributes.Public, _types.Void, [_types.Boolean]);
        il = close.GetILGenerator();
        var closed = il.DefineLabel();
        LoadZipField(il, active);
        il.Emit(OpCodes.Brfalse, closed);
        LoadZipField(il, end);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Bge, closed);
        LoadZipField(il, active);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, active);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, inputs.Iteration.Protocol.Close);
        il.MarkLabel(closed);
        il.Emit(OpCodes.Ret);
        type.CreateType();
        return new(type, ctor, step, close, key, value, padding);
    }

    private static void LoadZipField(ILGenerator il, FieldBuilder field)
    {
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldfld, field);
    }

    private static void EmitZipError(ILGenerator il, IteratorZipInputs inputs, string reason) =>
        GuestErrorEmitter.ThrowError(il, inputs.Iteration.Errors.CreateException,
            inputs.Iteration.Errors.TypeErrorConstructor, reason);

    private void EmitZipForEach(ILGenerator il, ZipState state, ZipSource source, bool reverse,
        Action<LocalBuilder> body)
    {
        var index = il.DeclareLocal(_types.Int32);
        var item = il.DeclareLocal(source.Type);
        var loop = il.DefineLabel();
        var done = il.DefineLabel();
        void Count()
        {
            LoadZipField(il, state.Sources);
            il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
        }
        if (reverse) Count();
        else il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, index);
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, index);
        if (reverse)
        {
            il.Emit(OpCodes.Brfalse, done);
            AdvanceZipIndex(il, index, -1);
        }
        else
        {
            Count();
            il.Emit(OpCodes.Bge, done);
        }
        LoadZipField(il, state.Sources);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "get_Item", _types.Int32));
        il.Emit(OpCodes.Castclass, source.Type);
        il.Emit(OpCodes.Stloc, item);
        body(item);
        if (!reverse) AdvanceZipIndex(il, index, 1);
        il.Emit(OpCodes.Br, loop);
        il.MarkLabel(done);
    }

    private static void AdvanceZipIndex(ILGenerator il, LocalBuilder index, int delta)
    {
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldc_I4, delta);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, index);
    }

    private MethodBuilder EmitZipCloseAll(TypeBuilder type, ZipState state, ZipSource source)
    {
        // Resume retries cleanup with a throw completion if a return()
        // fails. The failing record is already closed and later errors
        // cannot replace the first one.
        var close = type.DefineMethod("CloseAll", MethodAttributes.Private, _types.Void, [_types.Boolean]);
        var il = close.GetILGenerator();
        EmitZipForEach(il, state, source, reverse: true, item =>
        {
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, source.Close);
        });
        il.Emit(OpCodes.Ret);
        return close;
    }

    private ConstructorBuilder EmitZipConstructor(TypeBuilder type, IteratorZipInputs inputs, ZipState state,
        ZipSource source, MethodBuilder close, MethodBuilder ownKeys)
    {
        var ctor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard,
            [_types.ObjectArray, _types.Boolean]);
        var il = ctor.GetILGenerator();
        var items = il.DeclareLocal(_types.Object);
        var options = il.DeclareLocal(_types.Object);
        var mode = il.DeclareLocal(_types.Object);
        var padding = il.DeclareLocal(_types.Object);
        var outer = il.DeclareLocal(source.Type);
        var acquired = il.DefineLabel();
        var ready = il.DefineLabel();
        var keyed = il.DefineLabel();
        var finish = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetDefaultConstructor(_types.Object));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.ListOfObject));
        il.Emit(OpCodes.Stfld, state.Sources);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stfld, state.Keyed);

        void LoadArgument(int index)
        {
            var present = il.DefineLabel();
            var loaded = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Bgt, present);
            il.Emit(OpCodes.Ldsfld, inputs.Undefined);
            il.Emit(OpCodes.Br, loaded);
            il.MarkLabel(present);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, index);
            il.Emit(OpCodes.Ldelem_Ref);
            il.MarkLabel(loaded);
        }
        LoadArgument(0);
        il.Emit(OpCodes.Call, inputs.Iteration.Records.RequireObject);
        il.Emit(OpCodes.Stloc, items);
        LoadArgument(1);
        il.Emit(OpCodes.Stloc, options);
        il.Emit(OpCodes.Ldloc, options);
        il.Emit(OpCodes.Isinst, inputs.Iteration.UndefinedType);
        il.Emit(OpCodes.Brtrue, ready);
        il.Emit(OpCodes.Ldloc, options);
        il.Emit(OpCodes.Call, inputs.Iteration.Records.RequireObject);
        il.Emit(OpCodes.Ldstr, "mode");
        il.Emit(OpCodes.Call, inputs.Iteration.ObjectRead.Property);
        il.Emit(OpCodes.Stloc, mode);
        il.Emit(OpCodes.Ldloc, mode);
        il.Emit(OpCodes.Isinst, inputs.Iteration.UndefinedType);
        il.Emit(OpCodes.Brtrue, ready);
        foreach (var (name, kind) in new[] { ("shortest", ZipMode.Shortest),
                     ("strict", ZipMode.Strict), ("longest", ZipMode.Longest) })
        {
            var next = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, mode);
            il.Emit(OpCodes.Isinst, _types.String);
            il.Emit(OpCodes.Ldstr, name);
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brfalse, next);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4, (int)kind);
            il.Emit(OpCodes.Stfld, state.Mode);
            if (kind == ZipMode.Longest)
            {
                var option = il.DeclareLocal(_types.Object);
                il.Emit(OpCodes.Ldloc, options);
                il.Emit(OpCodes.Ldstr, "padding");
                il.Emit(OpCodes.Call, inputs.Iteration.ObjectRead.Property);
                il.Emit(OpCodes.Stloc, option);
                il.Emit(OpCodes.Ldloc, option);
                il.Emit(OpCodes.Isinst, inputs.Iteration.UndefinedType);
                il.Emit(OpCodes.Brtrue, ready);
                il.Emit(OpCodes.Ldloc, option);
                il.Emit(OpCodes.Call, inputs.Iteration.Records.RequireObject);
                il.Emit(OpCodes.Stloc, padding);
            }
            il.Emit(OpCodes.Br, ready);
            il.MarkLabel(next);
        }
        EmitZipError(il, inputs, "Invalid iterator zip mode");

        il.MarkLabel(ready);
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Brtrue, keyed);

        // Capture the outer iterator first. An acquisition failure closes
        // the already acquired children before the outer iterator.
        il.Emit(OpCodes.Ldloc, items);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newobj, source.Constructor);
        il.Emit(OpCodes.Stloc, outer);
        var loop = il.DefineLabel();
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, outer);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, source.Step);
        il.Emit(OpCodes.Brfalse, acquired);
        LoadZipField(il, state.Sources);
        il.Emit(OpCodes.Ldloc, outer);
        il.Emit(OpCodes.Ldfld, source.Value);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newobj, source.Constructor);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.Emit(OpCodes.Br, loop);

        il.MarkLabel(keyed);
        EmitZipAcquireKeys(il, inputs, state, source, items, ownKeys);
        il.MarkLabel(acquired);
        il.Emit(OpCodes.Ldloc, padding);
        il.Emit(OpCodes.Brfalse, finish);
        EmitZipPadding(il, inputs, state, source, padding);
        il.MarkLabel(finish);
        var exit = il.DefineLabel();
        il.Emit(OpCodes.Leave, exit);
        il.BeginCatchBlock(_types.Exception);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, close);
        var rethrow = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, outer);
        il.Emit(OpCodes.Brfalse, rethrow);
        il.Emit(OpCodes.Ldloc, outer);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, source.Close);
        il.MarkLabel(rethrow);
        il.Emit(OpCodes.Rethrow);
        il.EndExceptionBlock();
        il.MarkLabel(exit);
        il.Emit(OpCodes.Ret);
        return ctor;
    }

    // Build the proxy callbacks on $Runtime, where private runtime
    // operations such as IsSymbol are visible.
    private MethodBuilder EmitZipOwnKeys(TypeBuilder owner, IteratorZipInputs inputs)
    {
        var method = owner.DefineMethod("IteratorZipOwnKeys", MethodAttributes.Assembly | MethodAttributes.Static,
            _types.ListOfObject, [_types.Object]);
        var il = method.GetILGenerator();
        var proxy = il.DefineLabel();
        var ordinary = il.DefineLabel();
        EmitProxyTypeCheck(il, () => il.Emit(OpCodes.Ldarg_0), proxy, ordinary);
        il.MarkLabel(proxy);
        EmitProxyOwnKeysCompiledCall(il, inputs.Keys, () => il.Emit(OpCodes.Ldarg_0));
        il.Emit(OpCodes.Ret);
        il.MarkLabel(ordinary);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Keys.OwnKeys);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private void EmitZipAcquireKeys(ILGenerator il, IteratorZipInputs inputs, ZipState state,
        ZipSource source, LocalBuilder items, MethodBuilder ownKeys)
    {
        var keys = il.DeclareLocal(_types.ListOfObject);
        var index = il.DeclareLocal(_types.Int32);
        var key = il.DeclareLocal(_types.Object);
        var value = il.DeclareLocal(_types.Object);
        var loop = il.DefineLabel();
        var skip = il.DefineLabel();
        var done = il.DefineLabel();
        // Snapshot [[OwnPropertyKeys]] once, including symbols, but read
        // enumerability and the value at each key's acquisition point.
        il.Emit(OpCodes.Ldloc, items);
        il.Emit(OpCodes.Call, ownKeys);
        il.Emit(OpCodes.Stloc, keys);
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.ListOfObject, "Count"));
        il.Emit(OpCodes.Bge, done);
        il.Emit(OpCodes.Ldloc, keys);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "get_Item", _types.Int32));
        il.Emit(OpCodes.Stloc, key);
        il.Emit(OpCodes.Ldloc, items);
        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Call, inputs.Keys.GetOwnPropertyDescriptor);
        il.Emit(OpCodes.Stloc, value);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Brfalse, skip);
        // A proxy may return a descriptor from the host runtime rather
        // than a generated dictionary. Read it through ordinary Get.
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Isinst, inputs.Iteration.UndefinedType);
        il.Emit(OpCodes.Brtrue, skip);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Ldstr, "enumerable");
        il.Emit(OpCodes.Call, inputs.Iteration.ObjectRead.Property);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Brfalse, skip);
        il.Emit(OpCodes.Ldloc, items);
        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Call, inputs.Iteration.ObjectRead.Index);
        il.Emit(OpCodes.Stloc, value);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Isinst, inputs.Iteration.UndefinedType);
        il.Emit(OpCodes.Brtrue, skip);
        LoadZipField(il, state.Sources);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Ldloc, key);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newobj, source.Constructor);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.MarkLabel(skip);
        AdvanceZipIndex(il, index, 1);
        il.Emit(OpCodes.Br, loop);
        il.MarkLabel(done);
    }

    private void EmitZipPadding(ILGenerator il, IteratorZipInputs inputs, ZipState state,
        ZipSource source, LocalBuilder padding)
    {
        var iterator = il.DeclareLocal(source.Type);
        var keyed = il.DefineLabel();
        var done = il.DefineLabel();
        LoadZipField(il, state.Keyed);
        il.Emit(OpCodes.Brtrue, keyed);
        il.Emit(OpCodes.Ldloc, padding);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Newobj, source.Constructor);
        il.Emit(OpCodes.Stloc, iterator);
        EmitZipForEach(il, state, source, reverse: false, item =>
        {
            il.Emit(OpCodes.Ldloc, iterator);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Call, source.Step);
            il.Emit(OpCodes.Brfalse, done);
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldloc, iterator);
            il.Emit(OpCodes.Ldfld, source.Value);
            il.Emit(OpCodes.Stfld, source.Padding);
        });
        // Close a still-active padding iterator without probing for excess.
        il.Emit(OpCodes.Ldloc, iterator);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, source.Close);
        il.Emit(OpCodes.Br, done);
        il.MarkLabel(keyed);
        EmitZipForEach(il, state, source, reverse: false, item =>
        {
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldloc, padding);
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldfld, source.Key);
            il.Emit(OpCodes.Call, inputs.Iteration.ObjectRead.Index);
            il.Emit(OpCodes.Stfld, source.Padding);
        });
        il.MarkLabel(done);
    }

    private MethodBuilder EmitZipRow(TypeBuilder type, IteratorZipInputs inputs, ZipState state, ZipSource source)
    {
        var method = type.DefineMethod("ReadRow", MethodAttributes.Private, _types.Object, Type.EmptyTypes);
        var il = method.GetILGenerator();
        var any = il.DeclareLocal(_types.Boolean);
        var probe = il.DeclareLocal(_types.Boolean);
        var done = il.DefineLabel();
        var mismatch = il.DefineLabel();
        EmitZipForEach(il, state, source, reverse: false, item =>
        {
            var exhausted = il.DefineLabel();
            var advance = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldloc, probe);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ceq);
            il.Emit(OpCodes.Call, source.Step);
            il.Emit(OpCodes.Brfalse, exhausted);
            il.Emit(OpCodes.Ldloc, probe);
            il.Emit(OpCodes.Brtrue, mismatch);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, any);
            il.Emit(OpCodes.Br, advance);

            il.MarkLabel(exhausted);
            LoadZipField(il, state.Mode);
            il.Emit(OpCodes.Brfalse, done);
            LoadZipField(il, state.Mode);
            il.Emit(OpCodes.Ldc_I4, (int)ZipMode.Longest);
            il.Emit(OpCodes.Beq, advance);
            // Strict: a later iterator ending first is a mismatch. If the
            // first one ended, probe only done on all remaining iterators.
            il.Emit(OpCodes.Ldloc, any);
            il.Emit(OpCodes.Brtrue, mismatch);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc, probe);
            il.MarkLabel(advance);
        });
        il.Emit(OpCodes.Ldloc, any);
        il.Emit(OpCodes.Brfalse, done);

        var keyed = il.DefineLabel();
        LoadZipField(il, state.Keyed);
        il.Emit(OpCodes.Brtrue, keyed);
        var row = il.DeclareLocal(_types.ListOfObject);
        il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.ListOfObject));
        il.Emit(OpCodes.Stloc, row);
        EmitZipForEach(il, state, source, reverse: false, item =>
        {
            il.Emit(OpCodes.Ldloc, row);
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldfld, source.Value);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        });
        il.Emit(OpCodes.Ldloc, row);
        il.Emit(OpCodes.Ret);

        // Define own data properties on a fresh null-prototype object. In
        // particular, "__proto__" is an ordinary key, not a prototype setter.
        il.MarkLabel(keyed);
        var obj = il.DeclareLocal(_types.DictionaryStringObject);
        NativePrototypeFieldsLookup.EmitCarrierCreate(_nativePrototypeFields, il, _types.DictionaryStringObjectCtor);
        il.Emit(OpCodes.Stloc, obj);
        il.Emit(OpCodes.Ldloc, obj);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Call, inputs.SetPrototype);
        EmitZipForEach(il, state, source, reverse: false, item =>
        {
            var symbol = il.DefineLabel();
            var stored = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldfld, source.Key);
            il.Emit(OpCodes.Isinst, _types.String);
            il.Emit(OpCodes.Brfalse, symbol);
            il.Emit(OpCodes.Ldloc, obj);
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldfld, source.Key);
            il.Emit(OpCodes.Castclass, _types.String);
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldfld, source.Value);
            il.Emit(OpCodes.Callvirt, _types.DictionaryStringObjectSetItem);
            il.Emit(OpCodes.Br, stored);
            il.MarkLabel(symbol);
            il.Emit(OpCodes.Ldloc, obj);
            il.Emit(OpCodes.Call, inputs.Iteration.Symbols.GetStorage);
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldfld, source.Key);
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Ldfld, source.Value);
            il.Emit(OpCodes.Callvirt, _types.DictionaryObjectObjectSetItem);
            il.MarkLabel(stored);
        });
        il.Emit(OpCodes.Ldloc, obj);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(mismatch);
        EmitZipError(il, inputs, "Iterator.zip inputs must have the same length");
        il.MarkLabel(done);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private void EmitZipResume(TypeBuilder type, IteratorZipInputs inputs, ZipState state, MethodBuilder row,
        MethodBuilder close)
    {
        // next and return share the reentrancy check, even before the first
        // step, when all acquired inputs are already subject to closing.
        var resume = type.DefineMethod("Resume", MethodAttributes.Private, _types.Boolean, [_types.Boolean]);
        var il = resume.GetILGenerator();
        var idle = il.DefineLabel();
        var finish = il.DefineLabel();
        var exit = il.DefineLabel();
        void Flag(FieldBuilder field, bool value)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stfld, field);
        }
        LoadZipField(il, state.Running);
        il.Emit(OpCodes.Brfalse, idle);
        EmitZipError(il, inputs, "Iterator helper is already running");
        il.MarkLabel(idle);
        LoadZipField(il, state.Completed);
        il.Emit(OpCodes.Brtrue, exit);
        Flag(state.Running, true);
        Flag(state.Completed, true);
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Brtrue, finish);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, row);
        il.Emit(OpCodes.Stfld, state.Current);
        LoadZipField(il, state.Current);
        il.Emit(OpCodes.Brfalse, finish);
        Flag(state.Completed, false);
        il.Emit(OpCodes.Leave, exit);
        il.MarkLabel(finish);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, close);
        il.Emit(OpCodes.Leave, exit);
        il.BeginCatchBlock(_types.Exception);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, close);
        il.Emit(OpCodes.Rethrow);
        il.BeginFinallyBlock();
        Flag(state.Running, false);
        il.EndExceptionBlock();
        il.MarkLabel(exit);
        var hasValue = il.DefineLabel();
        LoadZipField(il, state.Completed);
        il.Emit(OpCodes.Brfalse, hasValue);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, inputs.Undefined);
        il.Emit(OpCodes.Stfld, state.Current);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(hasValue);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        const MethodAttributes attributes = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig;
        il = type.DefineMethod("MoveNext", attributes, _types.Boolean, Type.EmptyTypes).GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, resume);
        il.Emit(OpCodes.Ret);
        il = type.DefineMethod("Dispose", attributes, _types.Void, Type.EmptyTypes).GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, resume);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ret);
    }
}
