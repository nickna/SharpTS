using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    // Iterator.prototype methods take an iterator directly, without consulting
    // @@iterator. Capture the guest's next once, after argument validation.
    private void EmitIteratorInstanceMethods(TypeBuilder owner, ModuleBuilder module,
        IteratorConcatInputs inputs, MethodInfo toJsString)
    {
        var helpers = inputs.IteratorHelpers;
        helpers.ChunksIteratorCtor = EmitChunksIterator(module, inputs);
        helpers.Chunks = owner.DefineMethod("IteratorChunks", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object]);
        var il = helpers.Chunks.GetILGenerator();
        var size = EmitValidatedIteratorCount(il, inputs.Iteration, chunks: true);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Iteration.Records.NextMethod);
        il.Emit(OpCodes.Ldloc, size);
        il.Emit(OpCodes.Newobj, helpers.ChunksIteratorCtor);
        il.Emit(OpCodes.Ret);

        helpers.Join = EmitIteratorJoin(owner, inputs.Iteration, toJsString);
        helpers.Includes = EmitIteratorIncludes(owner, inputs);
        // Reflected aliases must preserve the distinction between omitted
        // arguments and explicit null, including a missing search element.
        foreach (var method in new[] { helpers.Chunks, helpers.Join, helpers.Includes })
        {
            method.SetCustomAttribute(inputs.FunctionAttributes.ExpectsThisCtor, CustomAttributeEncoder.EmptyBlob);
            method.SetCustomAttribute(inputs.FunctionAttributes.NonConstructibleCtor, CustomAttributeEncoder.EmptyBlob);
            method.SetCustomAttribute(inputs.FunctionAttributes.PadUndefinedCtor, CustomAttributeEncoder.EmptyBlob);
        }
    }

    // No ToNumber conversion. chunks accepts 1..2^32-1, includes accepts
    // nonnegative safe integers or +Infinity. Both close before throwing.
    private LocalBuilder EmitValidatedIteratorCount(ILGenerator il, CollectionConsumerInputs inputs, bool chunks)
    {
        var count = il.DeclareLocal(_types.Double);
        var typeError = il.DefineLabel();
        var rangeError = il.DefineLabel();
        var valid = il.DefineLabel();
        var argument = chunks ? OpCodes.Ldarg_1 : OpCodes.Ldarg_2;
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Records.RequireObject);
        il.Emit(OpCodes.Pop);
        if (!chunks)
        {
            il.Emit(argument);
            il.Emit(OpCodes.Isinst, inputs.UndefinedType);
            il.Emit(OpCodes.Brtrue, valid);
        }
        il.Emit(argument);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, typeError);
        il.Emit(argument);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Stloc, count);
        if (!chunks)
        {
            il.Emit(OpCodes.Ldloc, count);
            il.Emit(OpCodes.Ldc_R8, double.PositiveInfinity);
            il.Emit(OpCodes.Beq, valid);
            il.Emit(OpCodes.Ldloc, count);
            il.Emit(OpCodes.Ldc_R8, double.NegativeInfinity);
            il.Emit(OpCodes.Beq, rangeError);
        }
        il.Emit(OpCodes.Ldloc, count);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.Double, "IsInteger", _types.Double));
        il.Emit(OpCodes.Brfalse, typeError);
        il.Emit(OpCodes.Ldloc, count);
        il.Emit(OpCodes.Ldc_R8, chunks ? 1d : 0d);
        il.Emit(OpCodes.Blt, rangeError);
        il.Emit(OpCodes.Ldloc, count);
        il.Emit(OpCodes.Ldc_R8, chunks ? uint.MaxValue : 9007199254740991d);
        il.Emit(OpCodes.Ble, valid);
        il.MarkLabel(rangeError);
        Close();
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.RangeErrorConstructor,
            chunks ? "Chunk size out of range" : "Skip count out of range");
        il.MarkLabel(typeError);
        Close();
        GuestErrorEmitter.ThrowError(il, inputs.Errors.CreateException, inputs.Errors.TypeErrorConstructor,
            chunks ? "Chunk size must be an integer" : "Skip count must be an integer or Infinity");
        il.MarkLabel(valid);
        return count;

        void Close()
        {
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Call, inputs.Protocol.Close);
        }
    }

    // With iterator and captured next on the stack, branch if done or leave
    // the next value on the stack. Failed steps never trigger IteratorClose.
    private void EmitDirectIteratorStep(ILGenerator il, CollectionConsumerInputs inputs, Label done)
    {
        var step = il.DeclareLocal(_types.Object);
        il.Emit(OpCodes.Call, inputs.Records.InvokeNext);
        il.Emit(OpCodes.Stloc, step);
        il.Emit(OpCodes.Ldloc, step);
        il.Emit(OpCodes.Call, inputs.Protocol.Done);
        il.Emit(OpCodes.Brtrue, done);
        il.Emit(OpCodes.Ldloc, step);
        il.Emit(OpCodes.Call, inputs.Protocol.Value);
    }

    private MethodBuilder EmitIteratorIncludes(TypeBuilder owner, IteratorConcatInputs inputs)
    {
        var method = owner.DefineMethod("IteratorIncludes", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object, _types.Object]);
        var il = method.GetILGenerator();
        var remaining = EmitValidatedIteratorCount(il, inputs.Iteration, chunks: false);
        var next = il.DeclareLocal(_types.Object);
        var value = il.DeclareLocal(_types.Object);
        var loop = il.DefineLabel();
        var compare = il.DefineLabel();
        var matched = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Iteration.Records.NextMethod);
        il.Emit(OpCodes.Stloc, next);
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, next);
        EmitDirectIteratorStep(il, inputs.Iteration, done);
        il.Emit(OpCodes.Stloc, value);
        il.Emit(OpCodes.Ldloc, remaining);
        il.Emit(OpCodes.Ldc_R8, 0d);
        il.Emit(OpCodes.Beq, compare);
        il.Emit(OpCodes.Ldloc, remaining);
        il.Emit(OpCodes.Ldc_R8, 1d);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Stloc, remaining);
        il.Emit(OpCodes.Br, loop);
        il.MarkLabel(compare);
        EmitIncludesMatch(il, value, inputs.Operators.StrictEquals, matched);
        il.Emit(OpCodes.Br, loop);
        il.MarkLabel(matched);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, inputs.Iteration.Protocol.Close);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Box, _types.Boolean);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Box, _types.Boolean);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private MethodBuilder EmitIteratorJoin(TypeBuilder owner, CollectionConsumerInputs inputs, MethodInfo toJsString)
    {
        // Close on abrupt ToString of the separator or an element, preserving
        // the initial failure even if the return method throws.
        var convert = owner.DefineMethod("IteratorJoinString", MethodAttributes.Private | MethodAttributes.Static,
            _types.String, [_types.Object, _types.Object]);
        var il = convert.GetILGenerator();
        var text = il.DeclareLocal(_types.String);
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, toJsString);
        il.Emit(OpCodes.Stloc, text);
        il.BeginCatchBlock(_types.Exception);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Call, inputs.Protocol.Close);
        il.Emit(OpCodes.Rethrow);
        il.EndExceptionBlock();
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Ret);

        var method = owner.DefineMethod("IteratorJoin", MethodAttributes.Public | MethodAttributes.Static,
            _types.Object, [_types.Object, _types.Object]);
        il = method.GetILGenerator();
        var result = il.DeclareLocal(_types.StringBuilder);
        var separator = il.DeclareLocal(_types.String);
        var next = il.DeclareLocal(_types.Object);
        var value = il.DeclareLocal(_types.Object);
        var started = il.DeclareLocal(_types.Boolean);
        var ready = il.DefineLabel();
        var loop = il.DefineLabel();
        var first = il.DefineLabel();
        var done = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Records.RequireObject);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldstr, ",");
        il.Emit(OpCodes.Stloc, separator);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, ready);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, convert);
        il.Emit(OpCodes.Stloc, separator);
        il.MarkLabel(ready);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, inputs.Records.NextMethod);
        il.Emit(OpCodes.Stloc, next);
        il.Emit(OpCodes.Newobj, _types.StringBuilderDefaultCtor);
        il.Emit(OpCodes.Stloc, result);
        il.MarkLabel(loop);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, next);
        EmitDirectIteratorStep(il, inputs, done);
        il.Emit(OpCodes.Stloc, value);
        il.Emit(OpCodes.Ldloc, started);
        il.Emit(OpCodes.Brfalse, first);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ldloc, separator);
        il.Emit(OpCodes.Callvirt, _types.StringBuilderAppendString);
        il.Emit(OpCodes.Pop);
        il.MarkLabel(first);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, started);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Brfalse, loop);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Isinst, inputs.UndefinedType);
        il.Emit(OpCodes.Brtrue, loop);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Call, convert);
        il.Emit(OpCodes.Callvirt, _types.StringBuilderAppendString);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Br, loop);
        il.MarkLabel(done);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Callvirt, _types.StringBuilderToString);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private ConstructorBuilder EmitChunksIterator(ModuleBuilder module, IteratorConcatInputs inputs)
    {
        var type = EmitTypeDefinitions.DefineType(module, "$ChunksIterator",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, _types.Object,
            [_types.IEnumeratorOfObject, _types.IEnumerator, _types.IDisposable,
             _types.IEnumerableOfObject, _types.IEnumerable]);
        var source = type.DefineField("_source", _types.Object, FieldAttributes.Private | FieldAttributes.InitOnly);
        var next = type.DefineField("_next", _types.Object, FieldAttributes.Private | FieldAttributes.InitOnly);
        var size = type.DefineField("_size", _types.Double, FieldAttributes.Private | FieldAttributes.InitOnly);
        var current = type.DefineField("_current", _types.Object, FieldAttributes.Private);
        var completed = type.DefineField("_completed", _types.Boolean, FieldAttributes.Private);
        var running = type.DefineField("_running", _types.Boolean, FieldAttributes.Private);
        var ctor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard,
            [_types.Object, _types.Object, _types.Double]);
        var il = ctor.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _types.GetDefaultConstructor(_types.Object));
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Stfld, source);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Stfld, next);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_3);
        il.Emit(OpCodes.Stfld, size);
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
        var chunk = il.DeclareLocal(_types.ListOfObject);
        var value = il.DeclareLocal(_types.Object);
        var produced = il.DeclareLocal(_types.Boolean);
        var loop = il.DefineLabel();
        var final = il.DefineLabel();
        var yield = il.DefineLabel();
        var exit = il.DefineLabel();
        var count = _types.GetPropertyGetter(_types.ListOfObject, "Count");
        CheckRunning();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldsfld, inputs.UndefinedInstance);
        il.Emit(OpCodes.Stfld, current);
        Load(completed);
        il.Emit(OpCodes.Brtrue, exit);
        Flag(running, true);
        // Only a full chunk leaves this cursor open. Neither a failed step
        // nor a final partial chunk may trigger another next() or return().
        Flag(completed, true);
        il.BeginExceptionBlock();
        il.Emit(OpCodes.Newobj, _types.GetDefaultConstructor(_types.ListOfObject));
        il.Emit(OpCodes.Stloc, chunk);
        il.MarkLabel(loop);
        Load(source);
        Load(next);
        EmitDirectIteratorStep(il, inputs.Iteration, final);
        il.Emit(OpCodes.Stloc, value);
        il.Emit(OpCodes.Ldloc, chunk);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Callvirt, _types.GetMethod(_types.ListOfObject, "Add", _types.Object));
        il.Emit(OpCodes.Ldloc, chunk);
        il.Emit(OpCodes.Callvirt, count);
        il.Emit(OpCodes.Conv_R8);
        Load(size);
        il.Emit(OpCodes.Blt, loop);
        Flag(completed, false);
        il.Emit(OpCodes.Br, yield);
        il.MarkLabel(final);
        il.Emit(OpCodes.Ldloc, chunk);
        il.Emit(OpCodes.Callvirt, count);
        il.Emit(OpCodes.Brtrue, yield);
        il.Emit(OpCodes.Leave, exit);
        il.MarkLabel(yield);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldloc, chunk);
        il.Emit(OpCodes.Stfld, current);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc, produced);
        il.Emit(OpCodes.Leave, exit);
        il.BeginFinallyBlock();
        Flag(running, false);
        il.EndExceptionBlock();
        il.MarkLabel(exit);
        il.Emit(OpCodes.Ldloc, produced);
        il.Emit(OpCodes.Ret);

        var dispose = type.DefineMethod("Dispose", MethodAttributes.Public | MethodAttributes.Virtual |
            MethodAttributes.HideBySig, _types.Void, Type.EmptyTypes);
        il = dispose.GetILGenerator();
        var closed = il.DefineLabel();
        CheckRunning();
        Load(completed);
        il.Emit(OpCodes.Brtrue, closed);
        Flag(completed, true);
        Flag(running, true);
        il.BeginExceptionBlock();
        Load(source);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Call, inputs.Iteration.Protocol.Close);
        il.BeginFinallyBlock();
        Flag(running, false);
        il.EndExceptionBlock();
        il.MarkLabel(closed);
        il.Emit(OpCodes.Ret);
        type.CreateType();
        return ctor;
    }
}
