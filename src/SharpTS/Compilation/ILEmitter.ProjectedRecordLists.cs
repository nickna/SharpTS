using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private sealed record ProjectedList(string Name, ProjectedRecordListPlan Plan, LocalBuilder Local,
        LocalBuilder Snapshot, Dictionary<ProjectedRecordListPlan.Slot, LocalBuilder> Fields);
    private ProjectedList? _projectedRecordList;

    private bool TryEmitProjectedRecordDeclaration(Stmt.Const declaration)
    {
        if (_projectedRecordList is { } source && ReferenceEquals(declaration, source.Plan.Alias))
        {
            // The alias is the first statement of a 0 <= index < Count traversal.
            IL.Emit(OpCodes.Ldloc, source.Local);
            EmitIndexAsInt32(((Expr.GetIndex)declaration.Initializer).Index);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(source.Local.LocalType, "get_Item", _ctx.Types.Int32));
            IL.Emit(OpCodes.Stloc, source.Snapshot);
            EmitProjectedRecordFields(source);
            return true;
        }

        if (_ctx.RuntimeFeatures is not { } features || !features.ProjectedRecordLists.TryGetValue(declaration, out var plan) ||
            _ctx.Locals.SymbolSink != null || _ctx.HasLoopBodyBindingAccess(plan.Counter.Name.Lexeme) ||
            _ctx.CellBindingLocals.ContainsKey(plan.Counter.Name.Lexeme))
            return false;
        // An opaque start may actually be a string, even with a number annotation.
        // Only a literal, native slot, or guarded Number entry establishes the initial
        // value. The initializer is followed exclusively by the validated ++ step.
        if (plan.Counter.Initializer is not Expr.Literal { Value: double } &&
            _ctx.NumericLoopBounds?.IsNumeric(plan.Counter.Name) != true &&
            !(plan.Counter.Initializer is Expr.Variable v && IsNativeNumericLiteralBinding(v.Name.Lexeme) &&
              !_ctx.HasLoopBodyBindingAccess(v.Name.Lexeme) && !_ctx.CellBindingLocals.ContainsKey(v.Name.Lexeme) &&
              !_ctx.ParameterCaptureCells.ContainsKey(v.Name.Lexeme)))
            return false;

        var listType = _ctx.Types.ListOfDouble;
        var list = new ProjectedList(declaration.Name.Lexeme, plan, IL.DeclareLocal(listType),
            IL.DeclareLocal(_ctx.Types.Double), plan.Slots.ToDictionary(s => s, s => IL.DeclareLocal(s.Type)));
        _projectedRecordList = list;
        IL.Emit(OpCodes.Newobj, _ctx.Types.GetDefaultConstructor(listType));
        IL.Emit(OpCodes.Stloc, list.Local);
        return true;
    }

    private bool TryEmitProjectedRecordPush(Expr.ObjectLiteral literal)
    {
        if (_projectedRecordList is not { } list || !ReferenceEquals(literal, list.Plan.Literal)) return false;
        IL.Emit(OpCodes.Ldloc, list.Local);
        EmitExpressionAsDouble(list.Plan.CounterValue);
        IL.Emit(OpCodes.Callvirt, _ctx.Types.GetMethod(list.Local.LocalType, "Add", _ctx.Types.Double));
        SetStackUnknown();
        return true;
    }

    // All fields are pure primitive expressions over the same counter. Preserve
    // its actual value at append time, then reconstruct the observed fields once
    // at the row read. The index of this traversal may have the same source name
    // and may currently occupy an Int64 slot; the observed producer was a Number.
    private void EmitProjectedRecordFields(ProjectedList list)
    {
        string name = list.Plan.Counter.Name.Lexeme;
        _ctx.Locals.EnterScope();
        bool wasInteger = _ctx.IntegerCounterLocals.Remove(name);
        try
        {
            _ctx.Locals.RegisterLocal(name, list.Snapshot);
            foreach (var slot in list.Plan.Slots)
            {
                if (slot.Type == _ctx.Types.Double) EmitExpressionAsDouble(slot.Value);
                else
                {
                    EmitExpression(slot.Value);
                    EmitConversionForParameter(slot.Value, slot.Type);
                }
                IL.Emit(OpCodes.Stloc, list.Fields[slot]);
            }
        }
        finally
        {
            if (wasInteger) _ctx.IntegerCounterLocals.Add(name);
            _ctx.Locals.ExitScope();
        }
    }

    private bool TryEmitProjectedRecordRead(Expr expression)
    {
        if (_projectedRecordList is not { } list) return false;
        if (list.Plan.Reads.TryGetValue(expression, out var slot))
        {
            IL.Emit(OpCodes.Ldloc, list.Fields[slot]);
            SetStackTypeForFieldType(slot.Type);
            return true;
        }
        if (ReferenceEquals(expression, list.Plan.Length))
        {
            IL.Emit(OpCodes.Ldloc, list.Local);
            IL.Emit(OpCodes.Callvirt, _ctx.Types.GetProperty(list.Local.LocalType, "Count").GetGetMethod()!);
            IL.Emit(OpCodes.Conv_R8);
            SetStackType(StackType.Double);
            return true;
        }
        return false;
    }
}
