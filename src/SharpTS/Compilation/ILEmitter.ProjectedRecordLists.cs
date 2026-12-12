using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private sealed record ProjectedList(ProjectedRecordListPlan Plan, LocalBuilder Count,
        LocalBuilder Snapshot, Dictionary<ProjectedRecordListPlan.Slot, LocalBuilder> Fields);
    private ProjectedList? _projectedRecordList;

    private bool TryEmitProjectedRecordDeclaration(Stmt.Const declaration)
    {
        if (_projectedRecordList is { } source && ReferenceEquals(declaration, source.Plan.Alias))
        {
            // Replay each Number increment, including rounding at 2^53. Adding
            // the index once would also change fractional starts and initial -0.
            EmitProjectedRecordFields(source);
            IL.Emit(OpCodes.Ldloc, source.Snapshot);
            IL.Emit(OpCodes.Ldc_R8, 1d);
            IL.Emit(OpCodes.Add);
            IL.Emit(OpCodes.Stloc, source.Snapshot);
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

        var list = new ProjectedList(plan, IL.DeclareLocal(_ctx.Types.Int64),
            IL.DeclareLocal(_ctx.Types.Double), plan.Slots.ToDictionary(s => s, s => IL.DeclareLocal(s.Type)));
        _projectedRecordList = list;
        IL.Emit(OpCodes.Ldc_I8, 0L);
        IL.Emit(OpCodes.Stloc, list.Count);
        return true;
    }

    private bool TryEmitProjectedRecordPush(Expr.ObjectLiteral literal)
    {
        if (_projectedRecordList is not { } list || !ReferenceEquals(literal, list.Plan.Literal)) return false;
        // Count actual pushes instead of deriving a length from the bound. Its
        // coercion and cancellation checks must still happen on every iteration.
        var append = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, list.Count);
        IL.Emit(OpCodes.Brtrue, append);
        EmitExpressionAsDouble(list.Plan.CounterValue);
        IL.Emit(OpCodes.Stloc, list.Snapshot);
        IL.MarkLabel(append);
        var fits = IL.DefineLabel();
        IL.Emit(OpCodes.Ldloc, list.Count);
        IL.Emit(OpCodes.Ldc_I8, (long)uint.MaxValue);
        IL.Emit(OpCodes.Blt, fits);
        GuestErrorEmitter.ThrowRangeError(IL, _ctx.Runtime!, "Invalid array length");
        IL.MarkLabel(fits);
        IL.Emit(OpCodes.Ldloc, list.Count);
        IL.Emit(OpCodes.Ldc_I8, 1L);
        IL.Emit(OpCodes.Add);
        IL.Emit(OpCodes.Stloc, list.Count);
        SetStackUnknown();
        return true;
    }

    // Reconstruct the observed fields once from the current producer value.
    // The index of this traversal may have the same source name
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
            IL.Emit(OpCodes.Ldloc, list.Count);
            IL.Emit(OpCodes.Conv_R8);
            SetStackType(StackType.Double);
            return true;
        }
        return false;
    }
}
