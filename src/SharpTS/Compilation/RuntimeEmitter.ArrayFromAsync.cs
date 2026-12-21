using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    /// <summary>
    /// Each invocation owns one resumable iterator record. Only the current item
    /// is in flight. Completed tasks also resume through the Promise job queue so
    /// mapper side effects are observed by the next read, even for plain arrays.
    /// </summary>
    private void EmitArrayFromAsync(ModuleBuilder module, TypeBuilder owner, EmittedRuntime runtime)
    {
        var promise = runtime.RequirePromise();
        var method = owner.DefineMethod("ArrayFromAsync", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.ObjectArray]);
        runtime.ArrayOperations.FromAsync = method;
        method.DefineParameter(1, ParameterAttributes.None, "__this");
        method.DefineParameter(2, ParameterAttributes.None, "args");
        method.SetCustomAttribute(runtime.FunctionAttributes.ExpectsThisCtor, CustomAttributeEncoder.EmptyBlob);
        method.SetCustomAttribute(runtime.FunctionAttributes.NonConstructibleCtor, CustomAttributeEncoder.EmptyBlob);

        var machine = EmitTypeDefinitions.DefineType(module, "$ArrayFromAsync",
            TypeAttributes.Sealed | TypeAttributes.NotPublic);
        var ctor = machine.DefineDefaultConstructor(MethodAttributes.Public);
        FieldBuilder Field(string name, Type? type = null) =>
            machine.DefineField(name, type ?? _types.Object, FieldAttributes.Assembly);
        var source = Field("source");
        var mapper = Field("mapper");
        var thisArg = Field("thisArg");
        var receiver = Field("receiver");
        var output = Field("output");
        var iterator = Field("iterator");
        var next = Field("next");
        var isAsync = Field("isAsync", _types.Boolean);
        var isArrayLike = Field("isArrayLike", _types.Boolean);
        var done = Field("done", _types.Boolean);
        var closeOnError = Field("closeOnError", _types.Boolean);
        var error = Field("error", _types.Exception);
        var index = Field("index", _types.Double);
        var length = Field("length", _types.Double);
        var state = Field("state", _types.Int32);
        var pending = Field("pending", _types.TaskOfObject);
        var completion = Field("completion", _types.TaskCompletionSourceOfObject);
        var resume = Field("resume", typeof(Action));
        var run = machine.DefineMethod("Run", MethodAttributes.Assembly, _types.Void, Type.EmptyTypes);
        var enqueue = machine.DefineMethod("Enqueue", MethodAttributes.Private, _types.Void, Type.EmptyTypes);
        var suspend = machine.DefineMethod("Await", MethodAttributes.Private, _types.Void, [_types.Object, _types.Int32]);
        var actionCtor = _types.GetConstructor(typeof(Action), _types.Object, _types.IntPtr);
        var awaiterType = _types.TaskAwaiterOfObject;
        var getAwaiter = _types.TaskOfObjectGetAwaiter;

        var il = method.GetILGenerator();
        var instance = il.DeclareLocal(machine);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Stloc, instance);
        il.Emit(OpCodes.Ldloc, instance);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Stfld, receiver);
        FieldBuilder[] arguments = [source, mapper, thisArg];
        for (int i = 0; i < arguments.Length; i++)
        {
            var missing = il.DefineLabel();
            var store = il.DefineLabel();
            il.Emit(OpCodes.Ldloc, instance);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldlen);
            il.Emit(OpCodes.Conv_I4);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ble, missing);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldc_I4, i);
            il.Emit(OpCodes.Ldelem_Ref);
            il.Emit(OpCodes.Br, store);
            il.MarkLabel(missing);
            il.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
            il.MarkLabel(store);
            il.Emit(OpCodes.Stfld, arguments[i]);
        }
        il.Emit(OpCodes.Ldloc, instance);
        il.Emit(OpCodes.Ldloc, instance);
        il.Emit(OpCodes.Ldftn, run);
        il.Emit(OpCodes.Newobj, actionCtor);
        il.Emit(OpCodes.Stfld, resume);
        il.Emit(OpCodes.Ldloc, instance);
        il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.TaskCompletionSourceOfObject));
        il.Emit(OpCodes.Stfld, completion);
        il.Emit(OpCodes.Ldloc, instance);
        il.Emit(OpCodes.Call, run);
        il.Emit(OpCodes.Ldloc, instance);
        il.Emit(OpCodes.Ldfld, completion);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.TaskCompletionSourceOfObject, "Task"));
        // Apply the normal Promise resolving functions to the completed result,
        // including a custom construction that supplied a thenable.
        il.Emit(OpCodes.Call, promise.AdoptPromiseCombinatorResultMethod);
        il.Emit(OpCodes.Ret);

        void Load(FieldBuilder field)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
        }

        void Set(FieldBuilder field, Action emitValue)
        {
            il.Emit(OpCodes.Ldarg_0);
            emitValue();
            il.Emit(OpCodes.Stfld, field);
        }

        il = enqueue.GetILGenerator();
        Load(resume);
        il.Emit(OpCodes.Call, runtime.Microtasks.QueuePromiseJob);
        il.Emit(OpCodes.Ret);

        il = suspend.GetILGenerator();
        var completed = il.DeclareLocal(_types.Boolean);
        var awaiter = il.DeclareLocal(awaiterType);
        var wait = il.DefineLabel();
        Set(state, () => il.Emit(OpCodes.Ldarg_2));
        Set(pending, () =>
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca, completed);
            il.Emit(OpCodes.Call, promise.PrepareAwait);
        });
        il.Emit(OpCodes.Ldloc, completed);
        il.Emit(OpCodes.Brfalse, wait);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, enqueue);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(wait);
        Load(pending);
        il.Emit(OpCodes.Callvirt, getAwaiter);
        il.Emit(OpCodes.Stloc, awaiter);
        il.Emit(OpCodes.Ldloca, awaiter);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldftn, enqueue);
        il.Emit(OpCodes.Newobj, actionCtor);
        il.Emit(OpCodes.Call, _types.GetMethod(awaiterType, "OnCompleted", typeof(Action)));
        il.Emit(OpCodes.Ret);

        il = run.GetILGenerator();
        var value = il.DeclareLocal(_types.Object);
        var result = il.DeclareLocal(_types.Object);
        var fn = il.DeclareLocal(_types.Object);
        var caught = il.DeclareLocal(_types.Exception);
        var taskAwaiter = il.DeclareLocal(awaiterType);
        var initialize = il.DefineLabel();
        var step = il.DefineLabel();
        var asyncResult = il.DefineLabel();
        var map = il.DefineLabel();
        var append = il.DefineLabel();
        var reject = il.DefineLabel();
        var syncResult = il.DefineLabel();
        var syncStep = il.DefineLabel();
        var finish = il.DefineLabel();
        var exit = il.DefineLabel();
        Label[] states = [initialize, asyncResult, map, append, reject, syncResult, syncStep];

        void Await(Label destination)
        {
            il.Emit(OpCodes.Stloc, value);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldloc, value);
            il.Emit(OpCodes.Ldc_I4, Array.IndexOf(states, destination));
            il.Emit(OpCodes.Call, suspend);
            il.Emit(OpCodes.Leave, exit);
        }

        void LoadIndex()
        {
            Load(index);
            il.Emit(OpCodes.Box, _types.Double);
        }

        void SetFlag(FieldBuilder field, bool flag) =>
            Set(field, () => il.Emit(flag ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));

        il.BeginExceptionBlock();
        Load(state);
        il.Emit(OpCodes.Brfalse, initialize);
        Load(pending);
        il.Emit(OpCodes.Callvirt, getAwaiter);
        il.Emit(OpCodes.Stloc, taskAwaiter);
        il.Emit(OpCodes.Ldloca, taskAwaiter);
        il.Emit(OpCodes.Call, _types.GetMethodNoParams(awaiterType, "GetResult"));
        il.Emit(OpCodes.Stloc, value);
        Load(state);
        il.Emit(OpCodes.Switch, states);

        il.MarkLabel(initialize);
        var valid = il.DefineLabel();
        Load(mapper);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brtrue, valid);
        Load(mapper);
        il.Emit(OpCodes.Call, runtime.Operators.TypeOf);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, valid);
        GuestErrorEmitter.ThrowTypeError(il, runtime, "Array.fromAsync mapper must be callable");
        il.MarkLabel(valid);
        var trySync = il.DefineLabel();
        var arrayLike = il.DefineLabel();
        var construct = il.DefineLabel();
        Load(source);
        il.Emit(OpCodes.Ldsfld, runtime.Symbols.AsyncIterator);
        il.Emit(OpCodes.Call, runtime.IteratorProtocol.Function);
        il.Emit(OpCodes.Stloc, fn);
        il.Emit(OpCodes.Ldloc, fn);
        il.Emit(OpCodes.Brfalse, trySync);
        il.Emit(OpCodes.Ldloc, fn);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brtrue, trySync);
        Set(iterator, () =>
        {
            Load(source);
            il.Emit(OpCodes.Ldloc, fn);
            il.Emit(OpCodes.Call, runtime.Invocation.Method0);
        });
        Set(next, () =>
        {
            Load(iterator);
            il.Emit(OpCodes.Call, runtime.IteratorRecords.NextMethod);
        });
        SetFlag(isAsync, true);
        il.Emit(OpCodes.Br, construct);

        il.MarkLabel(trySync);
        if (runtime.AsyncGenerators is { } generators)
        {
            var notGenerator = il.DefineLabel();
            Load(source);
            il.Emit(OpCodes.Isinst, generators.Type);
            il.Emit(OpCodes.Brfalse, notGenerator);
            Set(iterator, () => Load(source));
            SetFlag(isAsync, true);
            il.Emit(OpCodes.Br, construct);
            il.MarkLabel(notGenerator);
        }

        var record = EmitAcquireCollectionIterator(il, GetCollectionConsumerInputs(runtime),
            () => Load(source), arrayLike);
        var ordinaryIterator = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, record.Indexed);
        il.Emit(OpCodes.Brfalse, ordinaryIterator);
        Set(length, () =>
        {
            il.Emit(OpCodes.Ldloc, record.IndexedLength);
            il.Emit(OpCodes.Conv_R8);
        });
        il.Emit(OpCodes.Br, construct);
        il.MarkLabel(ordinaryIterator);
        Set(iterator, () => il.Emit(OpCodes.Ldloc, record.Iterator));
        var captured = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, record.Enumerator);
        il.Emit(OpCodes.Brfalse, captured);
        Load(iterator);
        il.Emit(OpCodes.Call, runtime.IteratorRecords.NextMethod);
        il.Emit(OpCodes.Stloc, record.Next);
        il.MarkLabel(captured);
        Set(next, () => il.Emit(OpCodes.Ldloc, record.Next));
        il.Emit(OpCodes.Br, construct);

        il.MarkLabel(arrayLike);
        SetFlag(isArrayLike, true);
        var (items, len) = EmitGenericArrayReceiverAndLength(il, runtime, () => Load(source));
        Set(source, () => il.Emit(OpCodes.Ldloc, items));
        Set(length, () => il.Emit(OpCodes.Ldloc, len));

        il.MarkLabel(construct);
        var intrinsic = il.DefineLabel();
        Load(receiver);
        il.Emit(OpCodes.Ldtoken, _types.IListOfObject);
        il.Emit(OpCodes.Call, _types.TypeGetTypeFromHandle);
        il.Emit(OpCodes.Beq, intrinsic);
        Load(receiver);
        il.Emit(OpCodes.Call, runtime.FunctionIntrospection.IsConstructor);
        il.Emit(OpCodes.Brfalse, intrinsic);
        Set(output, () =>
        {
            Load(receiver);
            Load(isArrayLike);
            il.Emit(OpCodes.Newarr, _types.Object);
            var noLength = il.DefineLabel();
            Load(isArrayLike);
            il.Emit(OpCodes.Brfalse, noLength);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4_0);
            Load(length);
            il.Emit(OpCodes.Box, _types.Double);
            il.Emit(OpCodes.Stelem_Ref);
            il.MarkLabel(noLength);
            il.Emit(OpCodes.Call, runtime.DynamicConstruction.Value);
        });
        il.Emit(OpCodes.Br, step);
        il.MarkLabel(intrinsic);
        var lengthOk = il.DefineLabel();
        Load(length);
        il.Emit(OpCodes.Ldc_R8, (double)uint.MaxValue);
        il.Emit(OpCodes.Ble, lengthOk);
        GuestErrorEmitter.ThrowError(il, runtime.Errors.CreateException, runtime.Errors.RangeErrorConstructor,
            "Invalid array length");
        il.MarkLabel(lengthOk);
        // Only the intrinsic result is unobservable until completion.
        Set(output, () =>
        {
            il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.ListOfObject));
            il.Emit(OpCodes.Newobj, runtime.ArrayStorage.Ctor);
        });
        Set(receiver, () => il.Emit(OpCodes.Ldnull));

        il.MarkLabel(step);
        SetFlag(closeOnError, false);
        var iterable = il.DefineLabel();
        Load(iterator);
        il.Emit(OpCodes.Brtrue, iterable);
        Load(index);
        Load(length);
        il.Emit(OpCodes.Bge, finish);
        Load(source);
        LoadIndex();
        il.Emit(OpCodes.Call, runtime.ObjectRead.Index);
        Await(map);

        il.MarkLabel(iterable);
        var sync = il.DefineLabel();
        Load(isAsync);
        il.Emit(OpCodes.Brfalse, sync);
        EmitIteratorCall(false);
        Await(asyncResult);

        il.MarkLabel(asyncResult);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Call, runtime.IteratorRecords.RequireObject);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Call, runtime.IteratorProtocol.Done);
        il.Emit(OpCodes.Brtrue, finish);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Call, runtime.IteratorProtocol.Value);
        il.Emit(OpCodes.Stloc, value);
        // A genuine async iterator's value is passed through verbatim.
        il.Emit(OpCodes.Br, map);

        il.MarkLabel(sync);
        Load(iterator);
        Load(next);
        il.Emit(OpCodes.Call, runtime.IteratorRecords.InvokeNext);
        il.Emit(OpCodes.Stloc, result);
        Set(done, () =>
        {
            il.Emit(OpCodes.Ldloc, result);
            il.Emit(OpCodes.Call, runtime.IteratorProtocol.Done);
        });
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Call, runtime.IteratorProtocol.Value);
        il.Emit(OpCodes.Stloc, value);
        Set(closeOnError, () =>
        {
            Load(done);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ceq);
        });
        il.Emit(OpCodes.Ldloc, value);
        Await(syncResult);

        il.MarkLabel(syncResult);
        // Async-from-sync first resolves the yielded value and then the
        // consumer awaits next(). Resume on a second job, using the same
        // settled task so a thenable's getter is only observed once.
        Set(state, () => il.Emit(OpCodes.Ldc_I4, Array.IndexOf(states, syncStep)));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, enqueue);
        il.Emit(OpCodes.Leave, exit);

        il.MarkLabel(syncStep);
        Load(done);
        il.Emit(OpCodes.Brtrue, finish);

        il.MarkLabel(map);
        SetFlag(closeOnError, true);
        Load(mapper);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brtrue, append);
        Load(thisArg);
        Load(mapper);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_1);
        LoadIndex();
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Call, runtime.Invocation.Method);
        Await(append);

        il.MarkLabel(append);
        var custom = il.DefineLabel();
        var advance = il.DefineLabel();
        Load(receiver);
        il.Emit(OpCodes.Brtrue, custom);
        Load(output);
        il.Emit(OpCodes.Castclass, _types.ListOfObject);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.Emit(OpCodes.Br, advance);
        il.MarkLabel(custom);
        var descriptor = EmitWritableDataDescriptor(il, runtime.DescriptorStorage, value);
        Load(output);
        LoadIndex();
        il.Emit(OpCodes.Ldloc, descriptor);
        il.Emit(OpCodes.Call, runtime.ObjectDescriptors.DefineProperty);
        il.Emit(OpCodes.Pop);
        il.MarkLabel(advance);
        Set(index, () =>
        {
            Load(index);
            il.Emit(OpCodes.Ldc_R8, 1.0);
            il.Emit(OpCodes.Add);
        });
        il.Emit(OpCodes.Br, step);

        il.MarkLabel(finish);
        var resolve = il.DefineLabel();
        SetFlag(closeOnError, false);
        Load(receiver);
        il.Emit(OpCodes.Brfalse, resolve);
        Load(output);
        il.Emit(OpCodes.Ldstr, "length");
        LoadIndex();
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, runtime.ObjectWrite.PropertyStrict);
        il.MarkLabel(resolve);
        Load(completion);
        Load(output);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.TaskCompletionSourceOfObject, "SetResult", _types.Object));
        il.Emit(OpCodes.Leave, exit);

        // A close operation never replaces the original throw completion.
        il.MarkLabel(reject);
        Reject();
        il.Emit(OpCodes.Leave, exit);
        il.BeginCatchBlock(_types.Exception);
        il.Emit(OpCodes.Stloc, caught);
        var fail = il.DefineLabel();
        Load(error);
        il.Emit(OpCodes.Brtrue, fail);
        Set(error, () => il.Emit(OpCodes.Ldloc, caught));
        Load(closeOnError);
        il.Emit(OpCodes.Brfalse, fail);
        Load(iterator);
        il.Emit(OpCodes.Brfalse, fail);
        il.BeginExceptionBlock();
        EmitIteratorCall(true);
        var awaitClose = il.DefineLabel();
        Load(isAsync);
        il.Emit(OpCodes.Brtrue, awaitClose);
        il.Emit(OpCodes.Call, runtime.IteratorRecords.RequireObject);
        il.Emit(OpCodes.Call, runtime.IteratorProtocol.Value);
        il.MarkLabel(awaitClose);
        Await(reject);
        il.BeginCatchBlock(_types.Exception);
        il.Emit(OpCodes.Pop);
        il.EndExceptionBlock();
        il.MarkLabel(fail);
        Reject();
        il.EndExceptionBlock();
        il.MarkLabel(exit);
        il.Emit(OpCodes.Ret);
        machine.CreateType();

        void Reject()
        {
            Load(completion);
            Load(error);
            il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.TaskCompletionSourceOfObject, "SetException", _types.Exception));
        }

        // Async generators use the emitted interface. All other iterators
        // use the captured next method and a live lookup on early return.
        void EmitIteratorCall(bool close)
        {
            var called = il.DefineLabel();
            if (runtime.AsyncGenerators is { } native)
            {
                var ordinary = il.DefineLabel();
                Load(iterator);
                il.Emit(OpCodes.Isinst, native.Type);
                il.Emit(OpCodes.Brfalse, ordinary);
                Load(iterator);
                il.Emit(OpCodes.Castclass, native.Type);
                il.Emit(OpCodes.Ldsfld, runtime.Sentinels.UndefinedInstance);
                il.Emit(OpCodes.Callvirt, close ? native.Return : native.Next);
                il.Emit(OpCodes.Br, called);
                il.MarkLabel(ordinary);
            }
            Load(iterator);
            if (close)
            {
                Load(iterator);
                il.Emit(OpCodes.Ldstr, "return");
                il.Emit(OpCodes.Call, runtime.ObjectRead.Property);
            }
            else
                Load(next);
            il.Emit(OpCodes.Call, runtime.Invocation.Method0);
            il.MarkLabel(called);
        }
    }
}
