using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class AsyncMoveNextEmitter
{
    // EmitWhile: inherited from StatementEmitterBase (identical logic)

    protected override void EmitConditionCheck(Expr condition)
    {
        if (condition is not Expr.Binary { Operator.Type: TokenType.LESS,
                Left: Expr.Variable index, Right: Expr.Variable bound } ||
            !_builder.HoistedLocals.TryGetValue(index.Name.Lexeme, out var counter) ||
            counter.FieldType != Types.Double)
        {
            base.EmitConditionCheck(condition);
            return;
        }

        // A number annotation does not prove that the caller passed a Number.
        // Read the bound on every trip, including the final comparison. Only
        // box the counter if the general relational comparison is required.
        var right = IL.DeclareLocal(Types.Object);
        var dynamicBound = IL.DefineLabel();
        var done = IL.DefineLabel();
        EmitVariable(bound);
        EnsureBoxed();
        IL.Emit(OpCodes.Stloc, right);
        IL.Emit(OpCodes.Ldarg_0);
        IL.Emit(OpCodes.Ldfld, counter);
        IL.Emit(OpCodes.Ldloc, right);
        IL.Emit(OpCodes.Isinst, Types.Double);
        IL.Emit(OpCodes.Brfalse, dynamicBound);
        IL.Emit(OpCodes.Ldloc, right);
        IL.Emit(OpCodes.Unbox_Any, Types.Double);
        IL.Emit(OpCodes.Clt);
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(dynamicBound);
        IL.Emit(OpCodes.Box, Types.Double);
        IL.Emit(OpCodes.Ldloc, right);
        IL.Emit(OpCodes.Call, Ctx.Runtime!.Operators.LessThan);
        IL.MarkLabel(done);
        SetStackType(StackType.Boolean);
    }

    protected override void EmitForOf(Stmt.ForOf f)
    {
        if (f.IsAsync)
        {
            // The shared async-function lowering suspends for iterator next()/return().
            EmitForAwaitOf(f);
            return;
        }

        // Sync for...of: delegate to base (uses DeclareLoopVariable/EmitStoreLoopVariable
        // overrides in this class to handle hoisted state machine fields)
        base.EmitForOf(f);
    }

    // EmitDoWhile: inherited from StatementEmitterBase (identical logic)
    // EmitForIn: inherited from StatementEmitterBase (uses DeclareLoopVariable/EmitStoreLoopVariable
    // overrides in this class to handle hoisted state machine fields)
}
