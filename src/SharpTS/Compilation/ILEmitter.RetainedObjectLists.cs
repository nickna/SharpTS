using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private sealed record RetainedList(RetainedObjectListPlan Plan, LocalBuilder Rows, ObjectShapeTypeInfo Shape);
    private RetainedList? _retainedList;

    private bool TryEmitRetainedRecordDeclaration(Stmt.Const declaration)
    {
        if (_ctx.NumericLoopBounds?.RetainedList is not { } plan || !ReferenceEquals(declaration, plan.List) ||
            _ctx.TryGetObjectShapeType(plan.Shape.CanonicalKey) is not { } shape)
            return false;
        var open = _ctx.Types.ListOpen;
        var list = EmitGenerics.MakeGenericType(open, shape.ClrType);
        var rows = IL.DeclareLocal(list);
        _retainedList = new(plan, rows, shape);

        // Cap eager storage at a million rows and 32 MB of numeric fields.
        // Negative, NaN and large bounds use normal growth.
        double maxRows = Math.Min(1_000_000, 4_000_000 / shape.Fields.Count);
        var capacity = IL.DeclareLocal(_ctx.Types.Int32);
        var create = IL.DefineLabel();
        EmitExpressionAsDouble(plan.Bound);
        IL.Emit(OpCodes.Ldc_R8, 0.0);
        IL.Emit(OpCodes.Ble_Un, create);
        EmitExpressionAsDouble(plan.Bound);
        IL.Emit(OpCodes.Ldc_R8, maxRows);
        IL.Emit(OpCodes.Bgt_Un, create);
        EmitExpressionAsDouble(plan.Bound);
        IL.Emit(OpCodes.Call, _ctx.Types.GetMethod(_ctx.Types.Math, "Ceiling", _ctx.Types.Double));
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Stloc, capacity);
        IL.MarkLabel(create);
        IL.Emit(OpCodes.Ldloc, capacity);
        IL.Emit(OpCodes.Newobj, EmitterTypeHelpers.ResolveConstructor(list, _ctx.Types.GetConstructor(open, _ctx.Types.Int32)));
        IL.Emit(OpCodes.Stloc, rows);
        SetStackUnknown();
        return true;
    }

    private bool TryEmitRetainedRecordPush(Expr.Call call)
    {
        if (_retainedList is not { } list || !ReferenceEquals(call, list.Plan.Push)) return false;
        var name = ((Expr.Variable)call.Arguments[0]).Name.Lexeme;
        var row = _ctx.TryGetPromotedObjectLocal(name)
            ?? throw new InvalidOperationException("Retained row lacks a promoted local");
        IL.Emit(OpCodes.Ldloc, list.Rows);
        IL.Emit(OpCodes.Ldloc, row.Local);
        IL.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(list.Rows.LocalType,
            _ctx.Types.GetMethod(_ctx.Types.ListOpen, "Add")));
        SetStackUnknown();
        return true;
    }

    private bool TryEmitRetainedRecordConsumer(Expr.Call call)
    {
        if (_retainedList is not { } list || !list.Plan.Consumers.TryGetValue(call, out var summary)) return false;
        var index = IL.DeclareLocal(_ctx.Types.Int32);
        EmitExpressionAsDouble(((Expr.GetIndex)call.Arguments[0]).Index);
        IL.Emit(OpCodes.Conv_I4);
        IL.Emit(OpCodes.Stloc, index);
        var row = IL.DeclareLocal(list.Shape.ClrType);
        IL.Emit(OpCodes.Ldloc, list.Rows);
        IL.Emit(OpCodes.Ldloc, index);
        IL.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(list.Rows.LocalType,
            _ctx.Types.GetMethod(_ctx.Types.ListOpen, "get_Item")));
        IL.Emit(OpCodes.Stloc, row);
        EmitShapeConsumer(summary, (row, list.Shape));
        if (summary.Writes.Count != 0)
        {
            // List<T> returns a copy. Keep the result on the stack while committing
            // mutations for later calls on this row, including other traversals.
            IL.Emit(OpCodes.Ldloc, list.Rows);
            IL.Emit(OpCodes.Ldloc, index);
            IL.Emit(OpCodes.Ldloc, row);
            IL.Emit(OpCodes.Callvirt, EmitterTypeHelpers.ResolveMethod(list.Rows.LocalType,
                _ctx.Types.GetMethod(_ctx.Types.ListOpen, "set_Item")));
        }
        return true;
    }
}
