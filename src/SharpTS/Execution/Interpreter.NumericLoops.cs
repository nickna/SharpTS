using System.Runtime.CompilerServices;
using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    // The initializer has run. Handle a typed array operation or a numeric
    // reduction with no observable intermediate writes. Prove the expression
    // before doing a write. On a guard miss or after an interrupt, false
    // tells the caller to continue at the current loop condition.
    private bool TryExecuteNumericLoop(Stmt.For loop, out RuntimeValue last)
    {
        last = RuntimeValue.Undefined;
        var body = loop.Body is Stmt.Block { Statements: [var only] } ? only : loop.Body;
        if (body is not Stmt.Expression { HasEmptyCompletion: false, Expr: var expression }
            || expression is not (Expr.SetIndex or Expr.CompoundSetIndex
                or Expr.Assign { Value: Expr.Binary { Right: Expr.GetIndex or Expr.Grouping or Expr.Binary or Expr.Call } }
                or Expr.CompoundAssign { Operator.Type: TokenType.PLUS_EQUAL, Value: Expr.Call })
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
        var limit = bound as Expr.Variable;
        double stop;
        if (limit is not null && limit.Name.Lexeme != counter.Lexeme && TryRead(limit, out var end) && end.IsNumber)
            stop = end.AsNumber() - adjustment;
        else if (bound is Expr.Literal { Value: double literal })
            stop = literal - adjustment;
        else
            return false;
        double first = start.AsNumber();
        if (double.IsNegative(first) || !double.IsInteger(first) || !double.IsInteger(stop)
            || first >= stop || stop > int.MaxValue)
            return false;

        SharpTSTypedArray? view = null;
        Token? reduction = null;
        double initial = 0;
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
                when !left.Name.IsGeneratedTemporary && assign.Name.Lexeme == left.Name.Lexeme
                    && _locals.TryGetValue(left, out int source) && BindReduction(assign.Name, source):
                rhs = sum.Right;
                break;
            case Expr.CompoundAssign update when BindReduction(update.Name, null):
                rhs = update.Value;
                break;
            default:
                return false;
        }
        if (reduction is not null && rhs is Expr.Call call)
        {
            if (!TryBindCall(call, reduction.Lexeme, out var recurrence, out var argument)) return false;
            int index = (int)first;
            double sum = initial;
            try
            {
                SumNumericCalls(recurrence, argument, (int)stop, ref index, ref sum);
            }
            finally
            {
                // A later input may hit the stack limit. A catch outside the
                // loop must see precisely the additions completed before it.
                if (index > first) last = PublishStep(index, sum);
            }
            return FinishLoop(index);
        }
        if (!IsNumeric(rhs, 0) || view is null) return false;

        var (i, result) = RunTypedArrayLoop(view, rhs, add, reduction is not null, (int)first, (int)stop, initial);
        last = PublishStep(i, result);
        return FinishLoop(i);

        RuntimeValue PublishStep(int index, double number)
        {
            var value = RuntimeValue.FromNumber(number);
            if (reduction is not null)
                AssignSelectedVariable(SelectVariableAssignment(reduction, expression), reduction, value);
            _environment.AssignAt(0, counter, RuntimeValue.FromNumber(index));
            return value;
        }

        bool FinishLoop(int index)
        {
            // Publish the completed step before callbacks. They can mutate every
            // input (including the counter), so resume at the live condition.
            if (HasPendingLoopCallbacks)
            {
                ProcessPendingCallbacks(processMicrotasks: false);
                return false;
            }
            return index >= stop;
        }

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
            return owner.TryReadPlainLocal(name, out value);
        }

        bool BindReduction(Token name, int? source)
        {
            if (name.IsGeneratedTemporary || name.Lexeme == counter.Lexeme || name.Lexeme == limit?.Name.Lexeme
                || _typeMap?.IsConstBinding(name) == true
                || !_locals.TryGetValue(expression, out int depth) || (source.HasValue && source != depth)
                || !_environment.ResolveEvalBinding(name.Lexeme, depth).TryReadPlainLocal(name.Lexeme, out var value)
                || !value.IsNumber)
                return false;
            reduction = name;
            initial = value.AsNumber();
            return true;
        }

        // Only the counter and accumulator change before the next poll. A
        // previously verified numeric body cannot call out or read other state.
        bool TryBindCall(Expr.Call call, string accumulator, out NumericRecurrence recurrence, out double? argument)
        {
            recurrence = default;
            argument = null;
            if (call is not { Callee: Expr.Variable target, Optional: false, EvalObjectEnvironments: null,
                    IsCapturedIntrinsicEval: false } || !TryReadNumericBinding(_environment, target, 0, out var callee))
                return false;

            SharpTSFunction? function;
            if (call.Arguments.Count == 0 && callee.TryAsObject<SharpTSArrowFunction>(out var arrow)
                && arrow.GetType() == typeof(SharpTSArrowFunction))
            {
                function = arrow.GetNumericForwarder(this, out var input, out var name);
                if (function is null || name == accumulator || name == counter.Lexeme) return false;
                argument = input.AsNumber();
            }
            else if (call.Arguments is [Expr.Variable variable] && callee.TryAsObject(out function))
            {
                if (!IsCounter(variable))
                {
                    if (variable.Name.Lexeme == accumulator || !TryRead(variable, out var input) || !input.IsNumber)
                        return false;
                    argument = input.AsNumber();
                }
            }
            else return false;
            if (!function.CanForwardNumber || GetNumericReturnPlan(function) is not { } plan) return false;
            recurrence = plan.Recurrence;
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
    }

    // Keep the typed-array kernel independent of the call path's exception
    // handling and captured bindings. No calls, conversions or shared memory
    // can change the bindings or detach the buffer between polls.
    private (int Index, double Result) RunTypedArrayLoop(SharpTSTypedArray view, Expr rhs,
        bool add, bool reduce, int i, int stop, double result)
    {
        do
        {
            if (reduce)
                result += Evaluate(rhs, i);
            else
            {
                result = add ? Read(i) + Evaluate(rhs, i) : Evaluate(rhs, i);
                if (view is SharpTSFloat64Array doubles) doubles.WriteNumber(i, result);
                else ((SharpTSInt32Array)view).WriteNumber(i, result);
            }
            i++;
        } while (i < stop && CanOmitSynchronousScope);
        return (i, result);

        double Read(int index) => view is SharpTSFloat64Array doubles
            ? doubles.ReadNumber(index) : ((SharpTSInt32Array)view).ReadNumber(index);

        // Resolve leaves at the operand site without another recursive frame.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        double Evaluate(Expr node, int index) => node switch
        {
            Expr.Variable => index,
            Expr.Literal literal => (double)literal.Value!,
            _ => EvaluateExpression(node, index)
        };

        double EvaluateExpression(Expr node, int index)
        {
            switch (node)
            {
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

    // Keep JS addition order and evaluate every call, even for a constant
    // argument. A null argument denotes the current loop index.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void SumNumericCalls(NumericRecurrence recurrence, double? argument, int stop,
        ref int index, ref double result)
    {
        do
        {
            result += recurrence.Evaluate(argument ?? index);
            index++;
        } while (index < stop && CanOmitSynchronousScope);
    }
}
