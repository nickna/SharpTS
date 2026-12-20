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
            !IsNativeCounter(index))
        {
            base.EmitConditionCheck(condition);
            return;
        }

        // A number annotation does not prove that the caller passed a Number.
        // Read the bound on every trip, including the final comparison. Only
        // box the counter if the general relational comparison is required.
        EmitVariable(index);
        EmitVariable(bound);
        if (StackType == StackType.Double)
        {
            IL.Emit(OpCodes.Clt);
            SetStackType(StackType.Boolean);
            return;
        }

        var right = IL.DeclareLocal(Types.Object);
        var dynamicBound = IL.DefineLabel();
        var done = IL.DefineLabel();
        EnsureBoxed();
        IL.Emit(OpCodes.Stloc, right);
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

    private bool IsNativeCounter(Expr.Variable index)
    {
        // Follow the variable resolver's priority. A field survives an await,
        // while a loop building a chain before its final await uses an IL local.
        string name = index.Name.Lexeme;
        return !BlockScopeRenames.ContainsKey(index) && !Ctx.HasLoopBodyBindingAccess(name)
            && !Ctx.CellBindingLocals.ContainsKey(name) && !TryGetFunctionDCField(name, out _)
            && (GetHoistedVariableField(name)?.FieldType ?? Ctx.Locals.GetLocal(name)?.LocalType) == Types.Double;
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
