using System.Reflection;
using System.Reflection.Emit;

namespace SharpTS.Compilation;

public partial class RuntimeEmitter
{
    // Null means the caller should continue its ordinary display path.
    private static void EmitTryInspectPromise(ILGenerator il, MethodBuilder inspectPromise, OpCode loadDepth, bool continuePath = false)
    {
        var ordinary = il.DefineLabel();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(loadDepth);
        if (continuePath)
            il.Emit(OpCodes.Ldarg_2);
        else
            il.Emit(OpCodes.Ldloca, il.DeclareLocal(InspectionPathType));
        il.Emit(OpCodes.Call, inspectPromise);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brfalse, ordinary);
        il.Emit(OpCodes.Ret);
        il.MarkLabel(ordinary);
        il.Emit(OpCodes.Pop);
    }

    private void EmitInspectPromise(TypeBuilder type, MethodBuilder method, EmittedRuntime runtime)
    {
        var promise = runtime.RequirePromise();
        var reference = EmitInspectionReference(type);
        var il = method.GetILGenerator();
        var task = il.DeclareLocal(_types.TaskOfObject);
        var status = il.DeclareLocal(typeof(TaskStatus));
        var prefix = il.DeclareLocal(_types.String);
        var value = il.DeclareLocal(_types.Object);
        var wrapped = il.DefineLabel();
        var inspect = il.DefineLabel();
        var withinDepth = il.DefineLabel();
        var fulfilled = il.DefineLabel();
        var rejected = il.DefineLabel();
        var pending = il.DefineLabel();
        var display = il.DefineLabel();
        var fields = il.DefineLabel();
        var done = il.DefineLabel();

        // Both raw tasks (including async function results) and $Promise
        // wrappers expose a task without a guest property lookup.
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.TaskOfObject);
        il.Emit(OpCodes.Stloc, task);
        il.Emit(OpCodes.Ldloc, task);
        il.Emit(OpCodes.Brtrue, inspect);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, promise.Type);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Brtrue, wrapped);
        il.Emit(OpCodes.Pop);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(wrapped);
        il.Emit(OpCodes.Callvirt, promise.TaskGetter);
        il.Emit(OpCodes.Stloc, task);
        il.MarkLabel(inspect);
        EmitEnterInspection(il, reference);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Ble, withinDepth);
        il.Emit(OpCodes.Ldstr, "[Promise]");
        il.Emit(OpCodes.Ret);

        // Take one snapshot. Never wait, enqueue an observer, mark a guest
        // rejection handled, or read Result unless success is already final.
        il.MarkLabel(withinDepth);
        il.Emit(OpCodes.Ldloc, task);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.Task, "Status"));
        il.Emit(OpCodes.Stloc, status);
        il.Emit(OpCodes.Ldloc, status);
        il.Emit(OpCodes.Ldc_I4, (int)TaskStatus.RanToCompletion);
        il.Emit(OpCodes.Beq, fulfilled);
        il.Emit(OpCodes.Ldloc, status);
        il.Emit(OpCodes.Ldc_I4, (int)TaskStatus.Faulted);
        il.Emit(OpCodes.Beq, rejected);
        il.Emit(OpCodes.Ldloc, status);
        il.Emit(OpCodes.Ldc_I4, (int)TaskStatus.Canceled);
        il.Emit(OpCodes.Bne_Un, pending);
        il.Emit(OpCodes.Ldstr, "Promise { <rejected> }");
        il.Emit(OpCodes.Br, fields);
        il.MarkLabel(pending);
        il.Emit(OpCodes.Ldstr, "Promise { <pending> }");
        il.Emit(OpCodes.Br, fields);

        il.MarkLabel(fulfilled);
        il.Emit(OpCodes.Ldstr, "Promise { ");
        il.Emit(OpCodes.Stloc, prefix);
        il.Emit(OpCodes.Ldloc, task);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.TaskOfObject, "Result"));
        il.Emit(OpCodes.Stloc, value);
        EmitCommonFulfillment(il, type, runtime, value, display, fields);

        il.MarkLabel(rejected);
        il.Emit(OpCodes.Ldstr, "Promise { <rejected> ");
        il.Emit(OpCodes.Stloc, prefix);
        il.Emit(OpCodes.Ldloc, task);
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.Task, "Exception"));
        il.Emit(OpCodes.Callvirt, _types.GetPropertyGetter(_types.Exception, "InnerException"));
        il.Emit(OpCodes.Call, runtime.Errors.WrapException);
        il.Emit(OpCodes.Stloc, value);

        il.MarkLabel(display);
        il.Emit(OpCodes.Ldloc, prefix);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Ldarg_2);
        var inspectSettlement = EmitInspectSettlement(type, runtime, method, reference);
        il.Emit(OpCodes.Call, inspectSettlement);
        il.Emit(OpCodes.Ldstr, " }");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String, _types.String));

        // Even cached status strings may belong to a Promise with mutable
        // fields. Attach them before deciding whether this node needs a ref.
        il.MarkLabel(fields);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldsfld, promise.MayHavePromiseFields);
        il.Emit(OpCodes.Brfalse, done);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, EmitAppendPromiseFields(type, runtime, inspectSettlement));
        il.MarkLabel(done);
        EmitInspectionPrefix(il, reference);
        il.Emit(OpCodes.Ret);
    }

    // Cache only immutable display text. A log still reads the current state
    // and result every time. No task, wrapper or guest object stays alive.
    private void EmitCommonFulfillment(ILGenerator il, TypeBuilder type, EmittedRuntime runtime,
        LocalBuilder value, Label display, Label fields)
    {
        var present = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Brtrue, present);
        il.Emit(OpCodes.Ldstr, "Promise { null }");
        il.Emit(OpCodes.Br, fields);
        il.MarkLabel(present);

        var other = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, other);

        // Lazily populate a table for the byte range. Require a bitwise
        // round trip so -0, fractions, infinities and NaN always fall back.
        var bits = _types.GetMethod(typeof(BitConverter), "DoubleToInt64Bits", _types.Double);
        var index = il.DeclareLocal(typeof(byte));
        var cache = type.DefineField("_smallFulfillments", typeof(string[]), FieldAttributes.Private | FieldAttributes.Static);
        var table = il.DeclareLocal(typeof(string[]));
        var text = il.DeclareLocal(_types.String);
        var lookup = il.DefineLabel();
        var hit = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Conv_U1);
        il.Emit(OpCodes.Stloc, index);
        il.Emit(OpCodes.Call, bits);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Call, bits);
        il.Emit(OpCodes.Bne_Un, display);
        // Racing initializations can only duplicate work. Each slot always
        // has the same string, regardless of which thread first fills it.
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Ldsfld, cache);
        il.Emit(OpCodes.Stloc, table);
        il.Emit(OpCodes.Ldloc, table);
        il.Emit(OpCodes.Brtrue, lookup);
        il.Emit(OpCodes.Ldc_I4, byte.MaxValue + 1);
        il.Emit(OpCodes.Newarr, _types.String);
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Stloc, table);
        il.Emit(OpCodes.Volatile);
        il.Emit(OpCodes.Stsfld, cache);
        il.MarkLabel(lookup);
        il.Emit(OpCodes.Ldloc, table);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldelem_Ref);
        il.Emit(OpCodes.Stloc, text);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Brtrue, hit);
        il.Emit(OpCodes.Ldstr, "Promise { ");
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Conv_R8);
        il.Emit(OpCodes.Call, runtime.Numbers.Format);
        il.Emit(OpCodes.Ldstr, " }");
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String, _types.String));
        il.Emit(OpCodes.Stloc, text);
        il.Emit(OpCodes.Ldloc, table);
        il.Emit(OpCodes.Ldloc, index);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Stelem_Ref);
        il.MarkLabel(hit);
        il.Emit(OpCodes.Ldloc, text);
        il.Emit(OpCodes.Br, fields);

        il.MarkLabel(other);
        var boolean = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Isinst, runtime.Sentinels.UndefinedType);
        il.Emit(OpCodes.Brfalse, boolean);
        il.Emit(OpCodes.Ldstr, "Promise { undefined }");
        il.Emit(OpCodes.Br, fields);
        il.MarkLabel(boolean);
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Isinst, _types.Boolean);
        il.Emit(OpCodes.Brfalse, display);
        var whenTrue = il.DefineLabel();
        il.Emit(OpCodes.Ldloc, value);
        il.Emit(OpCodes.Unbox_Any, _types.Boolean);
        il.Emit(OpCodes.Brtrue, whenTrue);
        il.Emit(OpCodes.Ldstr, "Promise { false }");
        il.Emit(OpCodes.Br, fields);
        il.MarkLabel(whenTrue);
        il.Emit(OpCodes.Ldstr, "Promise { true }");
        il.Emit(OpCodes.Br, fields);
    }

    private MethodBuilder EmitInspectSettlement(TypeBuilder type, EmittedRuntime runtime,
        MethodBuilder inspectPromise, MethodBuilder reference)
    {
        var method = type.DefineMethod("InspectSettlement", MethodAttributes.Private | MethodAttributes.Static,
            _types.String, [_types.Object, _types.Int32, InspectionPathType.MakeByRefType()]);
        var il = method.GetILGenerator();
        var number = il.DefineLabel();
        var scalar = il.DefineLabel();
        var inspect = il.DefineLabel();

        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.String);
        il.Emit(OpCodes.Brfalse, number);
        EmitQuotedInspectionString(il);

        il.MarkLabel(number);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.BigInteger);
        il.Emit(OpCodes.Brtrue, scalar);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Isinst, _types.Double);
        il.Emit(OpCodes.Brfalse, inspect);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Unbox_Any, _types.Double);
        il.Emit(OpCodes.Call, _types.GetMethod(typeof(BitConverter), "DoubleToInt64Bits", _types.Double));
        il.Emit(OpCodes.Ldc_I8, long.MinValue);
        il.Emit(OpCodes.Bne_Un, scalar);
        il.Emit(OpCodes.Ldstr, "-0");
        il.Emit(OpCodes.Ret);

        il.MarkLabel(scalar);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, runtime.StringCoercion.Stringify);
        il.Emit(OpCodes.Ret);

        // Inspect only stored data. Property reads or Stringify on a
        // container could invoke a guest accessor or conversion hook.
        il.MarkLabel(inspect);
        var accessor = EmitInspectionAccessor(type, runtime);
        var array = EmitInspectSettlementContainer(type, runtime, method, accessor, reference, isArray: true);
        var obj = EmitInspectSettlementContainer(type, runtime, method, accessor, reference, isArray: false);
        foreach (var (kind, formatter) in new[] {
            (runtime.ArrayStorage.Type, array), (runtime.ObjectStorage.Type, obj), (_types.DictionaryStringObject, obj) })
        {
            var next = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, kind);
            il.Emit(OpCodes.Brfalse, next);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Call, formatter);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(next);
        }

        // Keep the same path across nested Promises.
        EmitTryInspectPromise(il, inspectPromise, OpCodes.Ldarg_1, continuePath: true);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldc_I4_3);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, runtime.Inspection.InspectValue);
        il.Emit(OpCodes.Ret);
        return method;
    }

    private void EmitQuotedInspectionString(ILGenerator il)
    {
        var quote = il.DeclareLocal(_types.String);
        var single = il.DefineLabel();
        var ready = il.DefineLabel();
        var contains = _types.GetMethod(_types.String, "Contains", _types.Char);
        var replace = _types.GetMethod(_types.String, "Replace", _types.String, _types.String);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Ldc_I4, (int)'\'');
        il.Emit(OpCodes.Callvirt, contains);
        il.Emit(OpCodes.Brfalse, single);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.String);
        il.Emit(OpCodes.Ldc_I4, (int)'"');
        il.Emit(OpCodes.Callvirt, contains);
        il.Emit(OpCodes.Brtrue, single);
        il.Emit(OpCodes.Ldstr, "\"");
        il.Emit(OpCodes.Br, ready);
        il.MarkLabel(single);
        il.Emit(OpCodes.Ldstr, "'");
        il.MarkLabel(ready);
        il.Emit(OpCodes.Stloc, quote);

        il.Emit(OpCodes.Ldloc, quote);
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, _types.String);
        foreach (var (from, to) in new[] { ("\\", "\\\\"), ("\n", "\\n"), ("\r", "\\r"),
            ("\t", "\\t"), ("\b", "\\b"), ("\f", "\\f") })
        {
            il.Emit(OpCodes.Ldstr, from);
            il.Emit(OpCodes.Ldstr, to);
            il.Emit(OpCodes.Callvirt, replace);
        }
        il.Emit(OpCodes.Ldloc, quote);
        il.Emit(OpCodes.Ldstr, "\\");
        il.Emit(OpCodes.Ldloc, quote);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String));
        il.Emit(OpCodes.Callvirt, replace);
        il.Emit(OpCodes.Ldloc, quote);
        il.Emit(OpCodes.Call, _types.GetMethod(_types.String, "Concat", _types.String, _types.String, _types.String));
        il.Emit(OpCodes.Ret);
    }
}
