using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    private readonly record struct IteratorConcatInputs(
        CollectionConsumerInputs Iteration, EmittedIteratorHelpersRuntime IteratorHelpers,
        EmittedFunctionAttributesRuntime FunctionAttributes, MethodInfo GetOrCreate,
        FieldInfo UndefinedInstance, MethodInfo ToNumber, EmittedOperatorRuntime Operators);

    /// <summary>
    /// Iterator.concat captures a sequence of (receiver, @@iterator) pairs.
    /// The live iterator and its next method belong to just one input at a
    /// time. Construction must not invoke any of the captured methods.
    /// </summary>
    private void EmitIteratorConcat(TypeBuilder owner, ModuleBuilder module, IteratorConcatInputs inputs,
        MethodBuilder lookup, Type zip)
    {
        var type = EmitTypeDefinitions.DefineType(module, "$ConcatIterator",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, _types.Object,
            [_types.IEnumeratorOfObject, _types.IEnumerator, _types.IDisposable,
             _types.IEnumerableOfObject, _types.IEnumerable]);
        var items = type.DefineField("_items", _types.ObjectArray, FieldAttributes.Private | FieldAttributes.InitOnly);
        var methods = type.DefineField("_methods", _types.ObjectArray, FieldAttributes.Private | FieldAttributes.InitOnly);
        var position = type.DefineField("_position", _types.Int32, FieldAttributes.Private);
        var active = type.DefineField("_iterator", _types.Object, FieldAttributes.Private);
        var next = type.DefineField("_next", _types.Object, FieldAttributes.Private);
        var current = type.DefineField("_current", _types.Object, FieldAttributes.Private);
        var running = type.DefineField("_running", _types.Boolean, FieldAttributes.Private);
        var completed = type.DefineField("_completed", _types.Boolean, FieldAttributes.Private);
        var element = type.DefineField("_element", _types.Int32, FieldAttributes.Private);
        var ctor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard,
            [_types.ObjectArray, _types.ObjectArray]);
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetDefaultConstructor(_types.Object));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, items);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stfld, methods);
        il.Emit(OpCodes.Ret);

        EmitCurrentProperty(type, current);
        EmitResetThrows(type);
        EmitGetEnumeratorReturnsSelf(type);

        void Load(FieldBuilder field)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
        }

        void Flag(FieldBuilder field, bool value)
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stfld, field);
        }

        void Increment(FieldBuilder field)
        {
            il.Emit(OpCodes.Ldarg_0);
            Load(field);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stfld, field);
        }

        void CheckRunning()
        {
            var idle = il.DefineLabel();
            Load(running);
            il.Emit(OpCodes.Brfalse, idle);
            GuestErrorEmitter.ThrowError(il, inputs.Iteration.Errors.CreateException,
                inputs.Iteration.Errors.TypeErrorConstructor, "Iterator helper is already running");
            il.MarkLabel(idle);
        }

        var move = type.DefineMethod("MoveNext", MethodAttributes.Public | MethodAttributes.Virtual |
            MethodAttributes.HideBySig, _types.Boolean, Type.EmptyTypes);
        il = move.GetILGenerator();
        var item = il.DeclareLocal(_types.Object);
        var method = il.DeclareLocal(_types.Object);
        var result = il.DeclareLocal(_types.Object);
        var open = il.DefineLabel();
        var acquire = il.DefineLabel();
        var read = il.DefineLabel();
        var yielded = il.DefineLabel();
        var exhausted = il.DefineLabel();
        var exit = il.DefineLabel();
        CheckRunning();
        Load(completed);
        il.Emit(OpCodes.Brtrue, exit);
        Flag(running, true);
        // A failure in opening, next(), done or value permanently completes
        // this helper. Only a successful yield allows another resumption.
        Flag(completed, true);
        il.BeginExceptionBlock();
        Load(active);
        il.Emit(OpCodes.Brtrue, read);
        il.MarkLabel(open);
        Load(position);
        Load(items);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge, exhausted);
        Load(items);
        Load(position);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, item);
        Load(methods);
        Load(position);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, method);
        Increment(position);

        // A null entry denotes an intrinsic iterator with no guest symbol
        // slot. This selection was made at capture time, never re-read here.
        var native = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, method);
        il.Emit(OpCodes.Brfalse, native);
        il.Emit(OpCodes.Ldloc, item);
        il.Emit(OpCodes.Ldloc, method);
        il.Emit(OpCodes.Call, inputs.Iteration.Invocation.Method0);
        il.Emit(OpCodes.Stloc, item);
        il.Emit(OpCodes.Br, acquire);
        il.MarkLabel(native);
        il.Emit(OpCodes.Ldloc, item);
        il.Emit(OpCodes.Isinst, _types.IEnumeratorOfObject);
        il.Emit(OpCodes.Brtrue, acquire);
        EmitOpenNativeCollection(il, inputs.Iteration, item, item, acquire);
        // Typed arrays and buffers are live indexed carriers, not enumerators.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, item);
        il.Emit(OpCodes.Stfld, active);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stfld, next);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stfld, element);
        il.Emit(OpCodes.Br, read);

        il.MarkLabel(acquire);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, item);
        il.Emit(OpCodes.Stfld, active);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, item);
        il.Emit(OpCodes.Call, inputs.Iteration.Records.NextMethod);
        il.Emit(OpCodes.Stfld, next);
        // Null is not a callable next method. Only the native indexed path
        // above is allowed to use null as an internal dispatch marker.
        Load(next);
        il.Emit(OpCodes.Brtrue, read);
        GuestErrorEmitter.ThrowError(il, inputs.Iteration.Errors.CreateException,
                inputs.Iteration.Errors.TypeErrorConstructor, "Iterator.next must be callable");
        il.MarkLabel(read);
        var indexed = il.DefineLabel();
        Load(next);
        il.Emit(OpCodes.Brfalse, indexed);
        Load(active);
        Load(next);
        il.Emit(OpCodes.Call, inputs.Iteration.Records.InvokeNext);
        il.Emit(OpCodes.Stloc, result);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Call, inputs.Iteration.Protocol.Done);
        il.Emit(OpCodes.Brtrue, open);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Call, inputs.Iteration.Protocol.Value);
        il.Emit(OpCodes.Stfld, current);
        il.Emit(OpCodes.Br, yielded);

        il.MarkLabel(indexed);
        Load(element);
        il.Emit(OpCodes.Conv_R8);
        Load(active);
        il.Emit(OpCodes.Ldstr, "length");
        il.Emit(OpCodes.Call, inputs.Iteration.ObjectRead.Property);
        il.Emit(OpCodes.Call, inputs.ToNumber);
        il.Emit(OpCodes.Bge_Un, open);
        il.Emit(OpCodes.Ldarg_0);
        Load(active);
        Load(element);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Box, _types.Double);
        il.Emit(OpCodes.Call, inputs.Iteration.ObjectRead.Index);
        il.Emit(OpCodes.Stfld, current);
        Increment(element);
        il.MarkLabel(yielded);
        Flag(completed, false);
        il.Emit(OpCodes.Leave, exit);
        il.MarkLabel(exhausted);
        il.Emit(OpCodes.Leave, exit);
        il.BeginFinallyBlock();
        Flag(running, false);
        il.EndExceptionBlock();
        il.MarkLabel(exit);
        Load(completed);
        var hasValue = il.DefineLabel();
        il.Emit(OpCodes.Brfalse, hasValue);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
        il.Emit(OpCodes.Stfld, current);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(hasValue);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Ret);

        var dispose = type.DefineMethod("Dispose", MethodAttributes.Public | MethodAttributes.Virtual |
            MethodAttributes.HideBySig, _types.Void, Type.EmptyTypes);
        il = dispose.GetILGenerator();
        var closed = il.DefineLabel();
        CheckRunning();
        Load(completed);
        il.Emit(OpCodes.Brtrue, closed);
        Flag(completed, true);
        Load(next);
        il.Emit(OpCodes.Brfalse, closed);
        Flag(running, true);
        il.BeginExceptionBlock();
        Load(active);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, inputs.Iteration.Protocol.Close);
        il.BeginFinallyBlock();
        Flag(running, false);
        il.EndExceptionBlock();
        il.MarkLabel(closed);
        il.Emit(OpCodes.Ret);
        type.CreateType();

        EmitIteratorConcatFactory(owner, inputs, ctor);
        EmitIteratorHelperLookup(owner, inputs, lookup, type, zip);
    }

    private void EmitIteratorConcatFactory(TypeBuilder owner, IteratorConcatInputs inputs, ConstructorBuilder ctor)
    {
        var factory = owner.DefineMethod("IteratorConcat", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.ObjectArray]);
        inputs.IteratorHelpers.Concat = factory;
        factory.SetCustomAttribute(inputs.FunctionAttributes.NonConstructibleCtor, CustomAttributeEncoder.EmptyBlob);
        inputs.IteratorHelpers.From.SetCustomAttribute(inputs.FunctionAttributes.NonConstructibleCtor, CustomAttributeEncoder.EmptyBlob);
        var il = factory.GetILGenerator();
        var methods = il.DeclareLocal(_types.ObjectArray);
        var position = il.DeclareLocal(_types.Int32);
        var item = il.DeclareLocal(_types.Object);
        var method = il.DeclareLocal(_types.Object);
        var requireMethod = il.DeclareLocal(_types.Boolean);
        var capture = il.DefineLabel();
        var readMethod = il.DefineLabel();
        var absent = il.DefineLabel();
        var native = il.DefineLabel();
        var invalid = il.DefineLabel();
        var store = il.DefineLabel();
        var done = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Newarr, _types.Object);
        il.Emit(OpCodes.Stloc, methods);
        il.MarkLabel(capture);
        il.Emit(OpCodes.Ldloc, position);
        il.Emit(OpCodes.Ldloc, methods);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Bge, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, position);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Call, inputs.Iteration.Records.RequireObject);
        il.Emit(OpCodes.Stloc, item);

        // Only native carriers can fall back to iteration without a symbol
        // slot. Check before Get, since the getter may delete its own slot.
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, requireMethod);
        foreach (var carrier in new Type?[] {
            _types.IEnumeratorOfObject,
            inputs.Iteration.MapIteratorConstructor is null ? null : _types.DictionaryObjectObject,
            inputs.Iteration.SetIteratorConstructor is null ? null : _types.HashSetOfObject,
            inputs.Iteration.TypedArrays?.BaseType, inputs.Iteration.Buffer?.Type })
        {
            if (carrier is null) continue;
            il.Emit(OpCodes.Ldloc, item);
            il.Emit(OpCodes.Isinst, carrier);
            il.Emit(OpCodes.Brtrue, native);
        }
        il.Emit(OpCodes.Br, readMethod);
        il.MarkLabel(native);
        il.Emit(OpCodes.Ldsfld, inputs.Iteration.Symbols.Iterator);
        il.Emit(OpCodes.Ldloc, item);
        il.Emit(OpCodes.Call, inputs.Operators.HasIn);
        il.Emit(OpCodes.Stloc, requireMethod);

        il.MarkLabel(readMethod);
        il.Emit(OpCodes.Ldloc, item);
        il.Emit(OpCodes.Ldsfld, inputs.Iteration.Symbols.Iterator);
        il.Emit(OpCodes.Call, inputs.Iteration.ObjectRead.Index);
        il.Emit(OpCodes.Stloc, method);
        il.Emit(OpCodes.Ldloc, method);
        il.Emit(OpCodes.Isinst, inputs.Iteration.UndefinedType);
        il.Emit(OpCodes.Brtrue, absent);
        il.Emit(OpCodes.Ldloc, method);
        il.Emit(OpCodes.Call, inputs.Operators.TypeOf);
        il.Emit(OpCodes.Ldstr, "function");
        il.Emit(OpCodes.Call, _types.StringOpEquality);
        il.Emit(OpCodes.Brtrue, store);
        il.MarkLabel(invalid);
        GuestErrorEmitter.ThrowError(il, inputs.Iteration.Errors.CreateException,
                inputs.Iteration.Errors.TypeErrorConstructor, "Iterator.concat requires iterable objects");
        il.MarkLabel(absent);
        il.Emit(OpCodes.Ldloc, requireMethod);
        il.Emit(OpCodes.Brtrue, invalid);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stloc, method);
        il.MarkLabel(store);
        il.Emit(OpCodes.Ldloc, methods);
        il.Emit(OpCodes.Ldloc, position);
        il.Emit(OpCodes.Ldloc, method);
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Ldloc, position);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc, position);
        il.Emit(OpCodes.Br, capture);

        il.MarkLabel(done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, methods);
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Ret);
    }

    private void EmitIteratorHelperLookup(TypeBuilder owner, IteratorConcatInputs inputs, MethodBuilder lookup,
        Type? concat, Type? zip)
    {
        var helpers = inputs.IteratorHelpers;
        var close = owner.DefineMethod("IteratorHelperReturn", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object]);
        var il = close.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, inputs.Iteration.Protocol.Close);
        il.Emit(OpCodes.Newobj, _types.DictionaryStringObjectCtor);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldstr, "value");
        il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
        il.Emit(OpCodes.Callvirt, _types.DictionaryStringObjectSetItem);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldstr, "done");
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Box, _types.Boolean);
        il.Emit(OpCodes.Callvirt, _types.DictionaryStringObjectSetItem);
        il.Emit(OpCodes.Ret);

        il = lookup.GetILGenerator();
        void Expose(string name, MethodBuilder method, int arity)
        {
            method.SetCustomAttribute(inputs.FunctionAttributes.ExpectsThisCtor, CustomAttributeEncoder.EmptyBlob);
            method.SetCustomAttribute(inputs.FunctionAttributes.NonConstructibleCtor, CustomAttributeEncoder.EmptyBlob);
            var skip = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldstr, name);
            il.Emit(OpCodes.Call, _types.StringOpEquality);
            il.Emit(OpCodes.Brfalse, skip);
            var parameters = EmitReflectedMethodLiteral(il, method);
            il.Emit(OpCodes.Ldstr, name);
            il.Emit(OpCodes.Ldc_I4, arity);
            EmitReflectedFunctionFactory(il, inputs.GetOrCreate, parameters);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(skip);
        }

        // Untyped, computed and aliased chains cannot use IteratorEmitter's
        // compile-time dispatch. Reuse the exact same operations dynamically.
        Expose("toArray", helpers.ToArray, 0);
        Expose("map", helpers.Map, 1);
        Expose("take", helpers.Take, 1);
        Expose("filter", helpers.Filter, 1);
        Expose("drop", helpers.Drop, 1);
        Expose("flatMap", helpers.FlatMap, 1);
        Expose("forEach", helpers.ForEach, 1);
        Expose("some", helpers.Some, 1);
        Expose("every", helpers.Every, 1);
        Expose("find", helpers.Find, 1);
        // chunks, join and includes are ordinary writable properties on
        // Iterator.prototype. Let the receiver's prototype chain resolve them.
        var helper = il.DefineLabel();
        var missing = il.DefineLabel();
        foreach (var carrier in new[] { concat, zip, helpers.MapIteratorCtor.DeclaringType!,
            helpers.ChunksIteratorCtor.DeclaringType!,
            helpers.FilterIteratorCtor.DeclaringType!, helpers.DropIteratorCtor.DeclaringType!,
            helpers.TakeIteratorCtor.DeclaringType!, helpers.FlatMapIteratorCtor.DeclaringType! })
        {
            if (carrier is null) continue;
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, carrier);
            il.Emit(OpCodes.Brtrue, helper);
        }
        il.Emit(OpCodes.Br, missing);
        il.MarkLabel(helper);
        Expose("next", helpers.Next, 0);
        Expose("return", close, 0);
        il.MarkLabel(missing);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);
    }
}
