using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    private sealed record LiteralScan(PromiseLiteralProjection Plan, Dictionary<BindingSymbol, LocalBuilder> Captures);
    private Dictionary<Expr, LiteralScan>? _literalScans;

    private void EmitLiteralFill(PromiseLiteralProjection plan)
    {
        // The fill has a positive constant trip count. Keep the first reads
        // in source order (including TDZ checks) and every cancellation poll.
        EmitCancellationCheck();
        EmitExpression(plan.Bound);
        IL.Emit(OpCodes.Pop);
        EmitExpression(plan.Array);
        IL.Emit(OpCodes.Pop);
        var locals = new Dictionary<BindingSymbol, LocalBuilder>(ReferenceEqualityComparer.Instance);
        foreach (var capture in plan.Captures)
        {
            var binding = _ctx.TypeMap!.GetValueBinding(capture.Name)!;
            if (locals.ContainsKey(binding)) continue;
            EmitExpression(capture);
            EnsureBoxed();
            var local = IL.DeclareLocal(_ctx.Types.Object);
            IL.Emit(OpCodes.Stloc, local);
            locals.Add(binding, local);
        }

        var remaining = IL.DeclareLocal(_ctx.Types.Int32);
        var repeat = IL.DefineLabel();
        IL.Emit(OpCodes.Ldc_I4, plan.Length);
        IL.Emit(OpCodes.Stloc, remaining);
        IL.MarkLabel(repeat);
        EmitCancellationCheck();
        IL.Emit(OpCodes.Ldloc, remaining);
        IL.Emit(OpCodes.Ldc_I4_1);
        IL.Emit(OpCodes.Sub);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Stloc, remaining);
        IL.Emit(OpCodes.Brtrue, repeat);

        _literalScans ??= new(ReferenceEqualityComparer.Instance);
        _literalScans[plan.Condition] = new(plan, locals);
    }

    private void EmitLiteralCondition(Expr expression, LiteralScan scan)
    {
        if (expression is Expr.Grouping group)
            EmitLiteralCondition(group.Expression, scan);
        else if (expression is Expr.Logical logical)
        {
            var done = IL.DefineLabel();
            EmitLiteralCondition(logical.Left, scan);
            IL.Emit(OpCodes.Dup);
            IL.Emit(logical.Operator.Type == TokenType.AND_AND ? OpCodes.Brfalse : OpCodes.Brtrue, done);
            IL.Emit(OpCodes.Pop);
            EmitLiteralCondition(logical.Right, scan);
            IL.MarkLabel(done);
        }
        else if (expression is Expr.Binary test && scan.Plan.Comparisons.TryGetValue(test, out var comparison))
        {
            var (left, right) = comparison;
            if (left.Source is Expr.Call || right.Source is Expr.Call)
            {
                // Each intrinsic allocation is unique to its site and iteration.
                // Still evaluate a non-row operand at its original sequence point.
                if (left.Source is Expr.Variable a) { Load(a); IL.Emit(OpCodes.Pop); }
                if (right.Source is Expr.Variable b) { Load(b); IL.Emit(OpCodes.Pop); }
                bool same = ReferenceEquals(left.Source, right.Source) && left.Offset == right.Offset;
                IL.Emit(same ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
            }
            else
            {
                Load((Expr.Variable)left.Source);
                Load((Expr.Variable)right.Source);
                IL.Emit(OpCodes.Call, _ctx.Runtime!.Operators.StrictEquals);
            }
            if (test.Operator.Type == TokenType.BANG_EQUAL_EQUAL)
            {
                IL.Emit(OpCodes.Ldc_I4_0);
                IL.Emit(OpCodes.Ceq);
            }
        }
        else
            EmitConditionCheck(expression); // induction variable guard
        _stackType = StackType.Boolean;

        void Load(Expr.Variable value)
        {
            if (scan.Captures.TryGetValue(_ctx.TypeMap!.GetValueBinding(value.Name)!, out var local))
                IL.Emit(OpCodes.Ldloc, local);
            else
            {
                EmitExpression(value);
                EnsureBoxed();
            }
        }
    }
}
