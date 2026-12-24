using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class AsyncMoveNextEmitter
{
    // EmitWhile: inherited from StatementEmitterBase (identical logic)

    private FieldBuilder? _awaitCounter;

    // A repeated await can have an independent, block-scoped trip counter
    // even when the enclosing function has other loops and suspension sites.
    // Keep the ordinary loop emitter's bound checks, spills and cancellation.
    private bool TryEmitAwaitCounter(Stmt.For loop)
    {
        if (Ctx.TypeMap is not { } types || Ctx.ClosureAnalyzer is not { } closures ||
            Ctx.RuntimeFeatures is not { UsesWithEnvironment: false } ||
            Ctx.StaticDirectEvalStatements is { Count: > 0 } || Ctx.DebugScope != null ||
            Ctx.HoistedDebugSymbols != null ||
            loop.Initializer is not Stmt.Var { IsVar: false, IsSourceConst: false, IsDeclare: false,
                TypeAnnotation: null or "number", Initializer: Expr.Literal { Value: 0d } } declaration ||
            loop.Condition is not Expr.Binary { Operator.Type: TokenType.LESS,
                Left: Expr.Variable index, Right: Expr.Variable bound } ||
            loop.Increment is not Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable step })
            return false;

        string name = declaration.Name.Lexeme;
        if (name == "arguments" || name == bound.Name.Lexeme ||
            types.GetValueBinding(declaration.Name) is not { } binding ||
            types.GetValueBinding(index.Name) != binding || types.GetValueBinding(step.Name) != binding ||
            !closures.IsUncapturedFunctionBinding(index, binding, types) ||
            closures.GetForLoopCells(loop).Count != 0 || closures.IsLoopBodyCellDeclaration(declaration.Name) ||
            BlockScopeRenames.ContainsKey(declaration) || BlockScopeRenames.ContainsKey(index) ||
            BlockScopeRenames.ContainsKey(step) || Ctx.HasLoopBodyBindingAccess(name) ||
            Ctx.CellBindingLocals.ContainsKey(name) || LexicalEnvironmentCellAccess.HasOwnAccess(Ctx, name) ||
            TryGetFunctionDCField(name, out _) || !_builder.HoistedLocals.TryGetValue(name, out var boxed) ||
            boxed.FieldType != Types.Object || _builder.GetVariableField(name) != boxed)
            return false;

        // Nothing in the body may observe or update the induction variable.
        var statement = loop.Body is Stmt.Block { Statements: [var only] } ? only : loop.Body;
        if (statement is not Stmt.Expression { Expr: var expression }) return false;
        if (expression is Expr.Assign { IsVarRedeclaration: false, IsLexicalInitialization: false } assign &&
            assign.Name.Lexeme != name)
            expression = assign.Value;
        if (expression is Expr.Binary { Left: Expr.Variable left } binary && left.Name.Lexeme != name)
            expression = binary.Right;
        if (expression is not Expr.Await { Expression: Expr.Call { Optional: false,
                PreparedEvalStatements: null, IsCapturedIntrinsicEval: false, Arguments.Count: 0,
                Callee: Expr.Variable callback } } || callback.Name.Lexeme == name || callback.Name.Lexeme == "eval")
            return false;

        // Only one such loop can be live in this machine (its body is a
        // single expression). Sibling scopes may reuse the boxed slot.
        _awaitCounter ??= DefineStateMachineField("<>awaitCounter", Types.Double);
        _builder.HoistedLocals[name] = _awaitCounter;
        try { base.EmitFor(loop); }
        finally { _builder.HoistedLocals[name] = boxed; }
        return true;
    }

    protected override void EmitConditionCheck(Expr condition)
    {
        // A literal null has no effects and can be loaded after a suspension.
        // Compare the actual result by reference, keeping undefined distinct.
        if (condition is Expr.Binary { Operator.Type: TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL } test &&
            (test.Left is Expr.Literal { Value: null } || test.Right is Expr.Literal { Value: null }))
        {
            EmitExpression(test.Left is Expr.Literal { Value: null } ? test.Right : test.Left);
            EnsureBoxed();
            IL.Emit(OpCodes.Ldnull);
            IL.Emit(test.Operator.Type == TokenType.EQUAL_EQUAL_EQUAL ? OpCodes.Ceq : OpCodes.Cgt_Un);
            SetStackType(StackType.Boolean);
            return;
        }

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
