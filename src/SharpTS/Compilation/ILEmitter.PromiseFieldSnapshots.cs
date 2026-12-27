using System.Reflection.Emit;
using System.Runtime.InteropServices;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // Only a dense, ordinary object array can be updated without guest
    // dispatch. In particular, an arguments object or sparse tail can have
    // a length independent of the list backing its indexed elements.
    private LocalBuilder PreparePromiseSnapshot(Expr.SetIndex write, LocalBuilder count, LocalBuilder? first,
        Label fallback)
    {
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Ldc_I4, 1_000_000);
        IL.Emit(OpCodes.Bgt, fallback);
        EmitExpression(write.Object);
        EnsureBoxed();
        var list = CheckPromiseArrayStorage(fallback);
        var length = _ctx.Types.GetProperty(list.LocalType, "Count").GetMethod!;

        if (first != null)
        {
            // The second source binding can throw or fail its task guard.
            // Make only the first element visible until it succeeds.
            var overwrite = IL.DefineLabel();
            var done = IL.DefineLabel();
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Callvirt, length);
            IL.Emit(OpCodes.Brtrue, overwrite);
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Ldloc, count);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(list.LocalType, "EnsureCapacity", _ctx.Types.Int32));
            IL.Emit(OpCodes.Pop);
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Ldloc, first);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(list.LocalType, "Add", _ctx.Types.Object));
            IL.Emit(OpCodes.Br, done);
            IL.MarkLabel(overwrite);
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Ldc_I4_0);
            IL.Emit(OpCodes.Ldloc, first);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(list.LocalType, "set_Item", _ctx.Types.Int32, _ctx.Types.Object));
            IL.MarkLabel(done);
        }
        return list;
    }

    private LocalBuilder CheckPromiseArrayStorage(Label fallback)
    {
        var storage = _ctx.Runtime!.ArrayStorage;
        var list = IL.DeclareLocal(_ctx.Types.ListOfObject);
        IL.Emit(OpCodes.Isinst, storage.Type);
        IL.Emit(OpCodes.Stloc, list);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Brfalse, fallback);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethodNoParams(_ctx.Types.Object, "GetType"));
        IL.Emit(OpCodes.Ldtoken, storage.Type);
        IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
        IL.Emit(OpCodes.Bne_Un, fallback);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Castclass, storage.Type);
        IL.Emit(OpCodes.Callvirt, storage.IsNumericGetter);
        IL.Emit(OpCodes.Brtrue, fallback);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Castclass, storage.Type);
        IL.Emit(OpCodes.Callvirt, storage.LongLengthGetter);
        var length = _ctx.Types.GetProperty(list.LocalType, "Count").GetMethod!;
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Callvirt, length);
        IL.Emit(OpCodes.Conv_I8);
        IL.Emit(OpCodes.Bne_Un, fallback);
        return list;
    }

    private bool TryEmitPromiseArrayClear(Expr expression, bool discardResult = true)
    {
        Expr? key = null;
        Expr? value = null;
        Expr log;
        switch (expression)
        {
            case Expr.Set { Object: Expr.Variable receiver, Name.Lexeme: "length", Value: Expr.Literal { Value: 0d } }:
                log = receiver;
                break;
            case Expr.SetIndex { Object: Expr.Variable receiver, Index: Expr.Literal { Value: "length" }, Value: Expr.Literal { Value: 0d } }:
                log = receiver;
                break;
            case Expr.SetIndex write when RuntimeFeatureDetector.IsComputedPromiseReset(write, _ctx.TypeMap):
                log = write.Object;
                key = write.Index;
                if (write.Value is not Expr.Literal) value = write.Value;
                break;
            default:
                return false;
        }
        // An ordinary array's length is an own property. Replacing a method
        // on its prototype cannot change length assignment.
        if (_ctx.RuntimeFeatures is not { MayRedefineClassFields: false } ||
            (key == null && _ctx.TypeMap?.Get(log) is not TypeInfo.Array { ElementType: TypeInfo.Promise }))
            return false;

        EmitPromiseArrayClear(log, key, value, discardResult);
        return true;
    }

    // Reusing a log starts with length = 0. An ordinary dense
    // array derives its length from Count. Clear releases the references
    // while retaining capacity. Other representations need normal PutValue.
    private void EmitPromiseArrayClear(Expr log, Expr? key, Expr? value, bool discardResult)
    {
        var fallback = IL.DefineLabel();
        var done = IL.DefineLabel();
        // Evaluate the reference and RHS exactly once before any checks.
        // Either expression can change storage. Leave coercion to PutValue.
        var receiver = SpillBoxed(log);
        var index = key == null ? null : SpillBoxed(key);
        var rhs = value == null ? null : SpillNumberOrObject(value);
        bool native = rhs == null || rhs.LocalType == _ctx.Types.Double;
        void LoadValue()
        {
            if (rhs == null) IL.Emit(OpCodes.Ldc_R8, 0d);
            else IL.Emit(OpCodes.Ldloc, rhs);
        }
        if (index != null)
        {
            IL.Emit(OpCodes.Ldloc, index);
            IL.Emit(OpCodes.Isinst, _ctx.Types.String);
            IL.Emit(OpCodes.Ldstr, "length");
            IL.Emit(OpCodes.Call, _ctx.Types.StringOpEquality);
            IL.Emit(OpCodes.Brfalse, fallback);
        }
        if (rhs != null)
        {
            if (!native)
            {
                IL.Emit(OpCodes.Ldloc, rhs);
                IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
                IL.Emit(OpCodes.Brfalse, fallback);
            }
            IL.Emit(OpCodes.Ldloc, rhs);
            if (!native) IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
            IL.Emit(OpCodes.Ldc_R8, 0d);
            IL.Emit(OpCodes.Bne_Un, fallback);
        }
        IL.Emit(OpCodes.Ldloc, receiver);
        var list = CheckPromiseArrayStorage(fallback);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethodNoParams(list.LocalType, "Clear"));
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(fallback);
        if (!IsNullPlaceholderGlobal(log))
        {
            if (index != null) EmitThrowIfUndefinedIndexReceiver(receiver, index, isWrite: true);
            else EmitThrowIfReceiverUndefined(receiver, "length", isWrite: true);
        }
        IL.Emit(OpCodes.Ldloc, receiver);
        if (index != null) IL.Emit(OpCodes.Ldloc, index);
        else IL.Emit(OpCodes.Ldstr, "length");
        LoadValue();
        if (native) IL.Emit(OpCodes.Box, _ctx.Types.Double);
        EmitPropertyWrite(indexed: index != null);
        IL.MarkLabel(done);
        SetStackUnknown();
        if (!discardResult)
        {
            // Assignment returns the original RHS, including negative zero.
            LoadValue();
            if (native) SetStackType(StackType.Double);
        }
    }

    private void EmitGuardedPromiseArrayPush(Expr log, List<Expr> arguments, FieldBuilder invalidated)
    {
        var ordinary = IL.DefineLabel();
        var evaluate = IL.DefineLabel();
        var invoke = IL.DefineLabel();
        var done = IL.DefineLabel();
        var receiver = SpillBoxed(log);
        var builtin = IL.DeclareLocal(_ctx.Types.Boolean);
        var method = IL.DeclareLocal(_ctx.Types.Object);
        // Resolve push before the argument. A typed parameter can receive
        // a proxy, ordinary object or subclass through an unchecked caller.
        IL.Emit(OpCodes.Ldsfld, invalidated);
        IL.Emit(OpCodes.Brtrue, ordinary);
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Brfalse, ordinary);
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethodNoParams(_ctx.Types.Object, "GetType"));
        IL.Emit(OpCodes.Ldtoken, _ctx.Runtime!.ArrayStorage.Type);
        IL.Emit(OpCodes.Call, _ctx.Types.TypeGetTypeFromHandle);
        IL.Emit(OpCodes.Bne_Un, ordinary);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Stloc, builtin);
        IL.Emit(OpCodes.Br, evaluate);

        IL.MarkLabel(ordinary);
        EmitThrowIfReceiverUndefined(receiver, "push");
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Ldstr, "push");
        IL.Emit(OpCodes.Call, _ctx.Runtime.ObjectRead.Property);
        IL.Emit(OpCodes.Stloc, method);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Stloc, builtin);

        // The argument can replace push or change the array's representation.
        // Use the saved method binding and check storage after evaluating it.
        IL.MarkLabel(evaluate);
        var value = SpillBoxed(arguments[0]);
        IL.Emit(OpCodes.Ldloc, builtin);
        IL.Emit(OpCodes.Brfalse, invoke);
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Ldloc, value);
        EmitPromiseArrayPush();
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(invoke);
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Ldloc, method);
        EmitBoxedArgsArray(arguments, [value]);
        IL.Emit(OpCodes.Call, _ctx.Runtime.Invocation.Method);
        IL.Emit(OpCodes.Pop);
        IL.MarkLabel(done);
        SetStackUnknown();
    }

    // A discarded append to a stable array literal needs no integrity
    // table lookups when the program cannot freeze, seal or redefine it.
    // Keep the receiver and argument evaluated exactly once before testing
    // the current representation, since evaluation may change the array.
    private void EmitPromiseArrayPush()
    {
        var fallback = IL.DefineLabel();
        var done = IL.DefineLabel();
        var item = IL.DeclareLocal(_ctx.Types.Object);
        var receiver = IL.DeclareLocal(_ctx.Types.Object);
        IL.Emit(OpCodes.Stloc, item);
        IL.Emit(OpCodes.Stloc, receiver);
        IL.Emit(OpCodes.Ldloc, receiver);
        var list = CheckPromiseArrayStorage(fallback);
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Ldloc, item);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(list.LocalType, "Add", _ctx.Types.Object));
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(fallback);
        IL.Emit(OpCodes.Ldloc, receiver);
        IL.Emit(OpCodes.Ldloc, item);
        IL.Emit(OpCodes.Call, _ctx.Runtime!.ArrayOperations.PushOneDiscarded);
        IL.MarkLabel(done);
    }

    // Keep the original references in every slot. Growing a short list is
    // safe here, but a longer destination must retain its untouched suffix.
    private void EmitPromiseSnapshot(LocalBuilder list, LocalBuilder count, LocalBuilder even, LocalBuilder? odd,
        LocalBuilder? offset)
    {
        var ready = IL.DefineLabel();
        if (offset == null)
        {
            IL.Emit(OpCodes.Ldloc, list);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(list.LocalType, "Count").GetMethod!);
            IL.Emit(OpCodes.Ldloc, count);
            IL.Emit(OpCodes.Bge, ready);
        }
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Ldloc, count);
        if (offset != null)
        {
            IL.Emit(OpCodes.Ldloc, offset);
            IL.Emit(OpCodes.Add);
        }
        IL.Emit(OpCodes.Call, EmitGenerics.MakeGenericMethod(
            typeof(CollectionsMarshal).GetMethod(nameof(CollectionsMarshal.SetCount))!, typeof(object)));
        IL.MarkLabel(ready);
        var span = IL.DeclareLocal(typeof(Span<object>));
        IL.Emit(OpCodes.Ldloc, list);
        IL.Emit(OpCodes.Call, ObjectListAsSpan);
        IL.Emit(OpCodes.Stloc, span);
        if (offset != null)
        {
            IL.Emit(OpCodes.Ldloca, span);
            IL.Emit(OpCodes.Ldloc, offset);
            IL.Emit(OpCodes.Call, typeof(Span<object>).GetMethod("Slice", [typeof(int)])!);
            IL.Emit(OpCodes.Stloc, span);
        }
        // Seed the first pair, then duplicate the completed prefix with
        // the runtime's bulk reference copy (including GC write barriers).
        // Every complete prefix is even, so a partial tail also starts even.
        if (odd == null) Put(0, even);
        Put(1, odd ?? even);
        var size = IL.DeclareLocal(_ctx.Types.Int32);
        var source = IL.DeclareLocal(span.LocalType);
        var slice = typeof(Span<object>).GetMethod("Slice", [typeof(int), typeof(int)])!;
        var next = IL.DefineLabel();
        var test = IL.DefineLabel();
        IL.Emit(OpCodes.Ldc_I4_2);
        IL.Emit(OpCodes.Stloc, size);
        IL.Emit(OpCodes.Br, test);
        IL.MarkLabel(next);
        IL.Emit(OpCodes.Ldloca, span);
        IL.Emit(OpCodes.Ldc_I4_0);
        IL.Emit(OpCodes.Ldloc, size);
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Ldloc, size);
        IL.Emit(OpCodes.Sub);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Math, "Min", _ctx.Types.Int32, _ctx.Types.Int32));
        IL.Emit(OpCodes.Call, slice);
        IL.Emit(OpCodes.Stloc, source);
        IL.Emit(OpCodes.Ldloca, source);
        IL.Emit(OpCodes.Ldloca, span);
        IL.Emit(OpCodes.Ldloc, size);
        IL.Emit(OpCodes.Call, typeof(Span<object>).GetMethod("Slice", [typeof(int)])!);
        IL.Emit(OpCodes.Call, typeof(Span<object>).GetMethod("CopyTo")!);
        IL.Emit(OpCodes.Ldloc, size);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Shl);
        IL.Emit(OpCodes.Stloc, size);
        IL.MarkLabel(test);
        IL.Emit(OpCodes.Ldloc, size);
        IL.Emit(OpCodes.Ldloc, count);
        IL.Emit(OpCodes.Blt, next);

        void Put(int index, LocalBuilder value)
        {
            IL.Emit(OpCodes.Ldloca, span);
            IL.Emit(OpCodes.Ldc_I4, index);
            IL.Emit(OpCodes.Call, typeof(Span<object>).GetProperty("Item")!.GetMethod!);
            IL.Emit(OpCodes.Ldloc, value);
            IL.Emit(OpCodes.Stind_Ref);
        }
    }
}
