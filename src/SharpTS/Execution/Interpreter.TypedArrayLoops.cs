using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    // The initializer has run. Only handle a single store, compound update or
    // reduction over one ordinary numeric view. Prove the entire expression
    // before doing a write. On a guard miss or after an interrupt, false
    // tells the caller to continue at the current loop condition.
    private bool TryExecuteTypedArrayLoop(Stmt.For loop, ref ExecutionResult completion)
    {
        var body = loop.Body is Stmt.Block { Statements: [var only] } ? only : loop.Body;
        if (body is not Stmt.Expression { HasEmptyCompletion: false, Expr: var expression }
            || expression is not (Expr.SetIndex or Expr.CompoundSetIndex
                or Expr.Assign { Value: Expr.Binary { Right: Expr.GetIndex or Expr.Grouping or Expr.Binary } })
            || loop.Initializer is not Stmt.Var { IsVar: false, IsSourceConst: false, IsDeclare: false,
                Initializer: Expr.Literal { Value: double }, Name: var counter }
            || counter.IsGeneratedTemporary
            || loop.Condition is not Expr.Binary { Left: Expr.Variable test, Operator.Type: TokenType.LESS } condition
            || loop.Increment is not Expr.PostfixIncrement { Operand: Expr.Variable step, Operator.Type: TokenType.PLUS_PLUS }
            || !CanOmitSynchronousScope || !IsCounter(test) || !IsCounter(step)
            || !TryRead(test, out var start) || !start.IsNumber)
            return false;

        var bound = condition.Right;
        double adjustment = 0;
        if (bound is Expr.Binary { Operator.Type: TokenType.MINUS, Right: Expr.Literal { Value: double delta } } minus)
        {
            bound = minus.Left;
            adjustment = delta;
        }
        if (bound is not Expr.Variable limit || limit.Name.Lexeme == counter.Lexeme
            || !TryRead(limit, out var end) || !end.IsNumber)
            return false;
        double first = start.AsNumber(), stop = end.AsNumber() - adjustment;
        if (double.IsNegative(first) || !double.IsInteger(first) || !double.IsInteger(stop)
            || first >= stop || stop > int.MaxValue)
            return false;

        SharpTSTypedArray? view = null;
        Expr.Assign? reduction = null;
        double result = 0;
        bool add = false;
        Expr rhs;
        switch (expression)
        {
            case Expr.SetIndex { Object: Expr.Variable target, Index: Expr.Variable key } store
                when IsCounter(key) && BindView(target, 0):
                rhs = store.Value;
                break;
            case Expr.CompoundSetIndex { Object: Expr.Variable target, Index: Expr.Variable key,
                Operator.Type: TokenType.PLUS_EQUAL } update when IsCounter(key) && BindView(target, 0):
                rhs = update.Value;
                add = true;
                break;
            case Expr.Assign { IsLexicalInitialization: false, IsVarRedeclaration: false,
                Value: Expr.Binary { Left: Expr.Variable left, Operator.Type: TokenType.PLUS } sum } assign
                when !assign.Name.IsGeneratedTemporary && assign.Name.Lexeme == left.Name.Lexeme
                    && left.Name.Lexeme != limit.Name.Lexeme && left.Name.Lexeme != counter.Lexeme
                    && _typeMap?.IsConstBinding(assign.Name) != true
                    && _locals.TryGetValue(assign, out int destination)
                    && _locals.TryGetValue(left, out int source) && source == destination
                    && TryRead(left, out var initial) && initial.IsNumber:
                reduction = assign;
                result = initial.AsNumber();
                rhs = sum.Right;
                break;
            default:
                return false;
        }
        if (!IsNumeric(rhs, 0) || view is null) return false;

        // No calls, conversions, or shared memory can change the bindings or
        // detach the buffer between polls. Keep JS evaluation order and use
        // the view's ordinary element conversion (including Int32 wrapping).
        int i = (int)first;
        do
        {
            if (reduction is not null)
                result += Evaluate(rhs, i);
            else
            {
                result = add ? Read(i) + Evaluate(rhs, i) : Evaluate(rhs, i);
                if (view is SharpTSFloat64Array doubles) doubles.WriteNumber(i, result);
                else ((SharpTSInt32Array)view).WriteNumber(i, result);
            }
            i++;
        } while (i < stop && CanOmitSynchronousScope);

        var value = RuntimeValue.FromNumber(result);
        completion = ExecutionResult.Success(value);
        if (reduction is not null)
            AssignSelectedVariable(SelectVariableAssignment(reduction.Name, reduction), reduction.Name, value);
        _environment.AssignAt(0, counter, RuntimeValue.FromNumber(i));

        // Publish the completed step before callbacks. They can mutate every
        // input (including the counter), so resume at the live condition.
        if (HasPendingLoopCallbacks)
        {
            ProcessPendingCallbacks(processMicrotasks: false);
            return false;
        }
        return i >= stop;

        bool IsCounter(Expr.Variable variable) =>
            !variable.Name.IsGeneratedTemporary && variable.Name.Lexeme == counter.Lexeme
            && _locals.TryGetValue(variable, out int depth) && depth == 0;

        bool TryRead(Expr.Variable variable, out RuntimeValue value)
        {
            value = default;
            if (variable.Name.IsGeneratedTemporary || !_locals.TryGetValue(variable, out int distance))
                return false;
            string name = variable.Name.Lexeme;
            var owner = _environment.ResolveEvalBinding(name, distance);
            if (owner.VmLexicalBindings is not null || owner.HasObjectBinding(name) || owner.IsUninitializedLocally(name))
                return false;
            value = owner.GetAt(0, name);
            return true;
        }

        bool BindView(Expr.Variable variable, double offset)
        {
            if (!TryRead(variable, out var receiver) || !receiver.TryAsObject<SharpTSTypedArray>(out var array)
                || array.GetType() != typeof(SharpTSFloat64Array) && array.GetType() != typeof(SharpTSInt32Array)
                || array.IsShared || array.ArrayBuffer is not { IsDetached: false }
                || !double.IsInteger(offset) || first + offset < 0 || stop + offset > array.Length)
                return false;
            view ??= array;
            return ReferenceEquals(view, array);
        }

        bool IsNumeric(Expr node, int depth)
        {
            if (depth > 12) return false;
            return node switch
            {
                Expr.Literal { Value: double } => true,
                Expr.Variable variable => IsCounter(variable),
                Expr.Grouping group => IsNumeric(group.Expression, depth + 1),
                Expr.Binary binary => binary.Operator.Type is TokenType.PLUS or TokenType.MINUS
                        or TokenType.STAR or TokenType.SLASH or TokenType.PERCENT
                    && IsNumeric(binary.Left, depth + 1) && IsNumeric(binary.Right, depth + 1),
                Expr.GetIndex { Optional: false, Object: Expr.Variable array, Index: Expr.Variable key } =>
                    IsCounter(key) && BindView(array, 0),
                Expr.GetIndex { Optional: false, Object: Expr.Variable array, Index: Expr.Binary {
                    Left: Expr.Variable key, Operator.Type: TokenType.MINUS or TokenType.PLUS,
                    Right: Expr.Literal { Value: double offset } } index } =>
                    IsCounter(key) && BindView(array, index.Operator.Type == TokenType.MINUS ? -offset : offset),
                _ => false
            };
        }

        double Read(int index) => view is SharpTSFloat64Array doubles
            ? doubles.ReadNumber(index) : ((SharpTSInt32Array)view!).ReadNumber(index);

        double Evaluate(Expr node, int index)
        {
            switch (node)
            {
                case Expr.Variable: return index;
                case Expr.Literal literal: return (double)literal.Value!;
                case Expr.Grouping group: return Evaluate(group.Expression, index);
                case Expr.GetIndex get: return Read((int)Evaluate(get.Index, index));
                case Expr.Binary binary:
                    double left = Evaluate(binary.Left, index);
                    double right = Evaluate(binary.Right, index);
                    return binary.Operator.Type == TokenType.PLUS
                        ? left + right : EvaluateArithmetic(binary.Operator.Type, left, right);
                default: throw new System.Diagnostics.UnreachableException();
            }
        }
    }
}
