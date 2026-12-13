using System.Reflection.Emit;
using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILEmitter
{
    // An uncaptured catch binding observed only by strict comparisons with
    // actual Numbers needs just its numeric payload. Keep the object path for
    // all other uses, including loose comparisons, assignments and captures.
    private bool CanUseNumericCatch(Stmt.TryCatch statement)
    {
        if (_ctx.DebugScope is not null || statement.CatchParam is not { } parameter ||
            statement.CatchBlock is not { } body || NeedsLexicalCellBinding(statement, parameter, ordinaryHandler: true))
            return false;

        string name = parameter.Lexeme;
        bool compared = false;
        foreach (var item in body)
        {
            if (item is not (Stmt.Expression or Stmt.Return)) return false;
            var value = item is Stmt.Expression expression ? expression.Expr : ((Stmt.Return)item).Value;
            if (value is not null && !Eligible(value)) return false;
        }
        return compared;

        bool Eligible(Expr expression) => expression switch
        {
            Expr.Literal => true,
            Expr.Variable variable => variable.Name.Lexeme != name,
            Expr.Grouping group => Eligible(group.Expression),
            Expr.Unary unary => Eligible(unary.Right),
            Expr.Assign assignment => assignment.Name.Lexeme != name && Eligible(assignment.Value),
            Expr.Ternary choice => Eligible(choice.Condition) && Eligible(choice.ThenBranch) && Eligible(choice.ElseBranch),
            Expr.Binary { Operator.Type: TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL } binary
                when IsCaught(binary.Left) || IsCaught(binary.Right) =>
                    HasNumberStorage(IsCaught(binary.Left) ? binary.Right : binary.Left),
            Expr.Binary binary => Eligible(binary.Left) && Eligible(binary.Right),
            _ => false
        };

        bool IsCaught(Expr expression) => expression is Expr.Variable variable && variable.Name.Lexeme == name;

        bool HasNumberStorage(Expr expression)
        {
            compared = true;
            if (expression is Expr.Literal { Value: double }) return true;
            if (expression is not Expr.Variable variable) return false;
            string other = variable.Name.Lexeme;
            if (other == name || _ctx.HasLoopBodyBindingAccess(other) || _ctx.CellBindingLocals.ContainsKey(other) ||
                _ctx.Locals.GetNestedScopeLocal(other) is not { } local)
                return false;
            return local.LocalType == _ctx.Types.Double ||
                local.LocalType == _ctx.Types.Int64 && _ctx.IntegerCounterLocals.Contains(other);
        }
    }

    // For === or !== with a Number, a non-number has exactly NaN's comparison
    // behavior. Unbox only actual Numbers, never invoking guest coercion.
    private void EmitNumericCatchProjection()
    {
        var number = IL.DefineLabel();
        var done = IL.DefineLabel();
        IL.Emit(OpCodes.Isinst, _ctx.Types.Double);
        IL.Emit(OpCodes.Dup);
        IL.Emit(OpCodes.Brtrue, number);
        IL.Emit(OpCodes.Pop);
        IL.Emit(OpCodes.Ldc_R8, double.NaN);
        IL.Emit(OpCodes.Br, done);
        IL.MarkLabel(number);
        IL.Emit(OpCodes.Unbox_Any, _ctx.Types.Double);
        IL.MarkLabel(done);
    }
}
