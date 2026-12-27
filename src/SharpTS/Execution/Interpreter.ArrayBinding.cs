using SharpTS.Parsing;
using SharpTS.Runtime;
using SharpTS.Runtime.BuiltIns;
using SharpTS.Runtime.Exceptions;
using SharpTS.Runtime.Types;

namespace SharpTS.Execution;

public partial class Interpreter
{
    // Fixed lexical patterns lower to start, one next per name, and close.
    // Keep the cursor in a local across those operations instead of dispatching
    // a global function and looking up the generated temporary for every step.
    private bool TryExecuteFixedArrayBinding(Stmt.Sequence sequence)
    {
        // Debuggers need the individual statement safe points. VM scripts also
        // have their own temporary storage and error origins.
        if (DebugController is not null || _vmEvaluation is not null || _environment.VmLexicalBindings is not null)
            return false;

        var steps = sequence.Statements;
        if (sequence.ParameterName is not null || steps.Count < 3
            || steps[0] is not Stmt.Var { IsVar: false, IsDeclare: false, Name.IsGeneratedTemporary: true,
                DestructuringSource: DestructuringSourceKind.Array } temp
            || BindingArguments(temp.Initializer) is not [Expr.Literal { Value: "start" }, Expr.Literal { Value: null }, var source]
            || steps[^1] is not Stmt.Expression { HasEmptyCompletion: true } close
            || BindingArguments(close.Expr) is not [Expr.Literal { Value: "close" }, Expr.Variable end]
            || !ReferenceEquals(end.Name, temp.Name))
            return false;

        // Check the entire lowering before evaluating anything. Defaults, holes,
        // nested bindings and var declarations retain normal statement dispatch.
        for (int i = 1; i < steps.Count - 1; i++)
        {
            if (steps[i] is not Stmt.Var { IsVar: false, IsDeclare: false, Name.IsGeneratedTemporary: false } binding
                || BindingArguments(binding.Initializer) is not [Expr.Literal { Value: "next" }, Expr.Variable cursor,
                    Expr.Literal { Value: double index }, Expr.Literal { Value: true }]
                || !ReferenceEquals(cursor.Name, temp.Name) || index != i - 1)
                return false;
        }

        // Reacquire the iterator on every execution. A later next() or return()
        // can observe earlier bindings, so publish each value as it is read.
        var state = ExecuteArrayBinding("start", null, EvaluateRV(source).ToObject())!;
        _environment.DefineRV(temp.Name.Lexeme, RuntimeValue.FromObject(state));
        for (int i = 1; i < steps.Count - 1; i++)
        {
            var value = ReadArrayBinding(state, i - 1, true);
            _environment.DefineRV(((Stmt.Var)steps[i]).Name.Lexeme, value);
            ObserveDiscardedReactionResult(value);
        }
        ExecuteArrayBinding("close", state, null);
        return true;

        static List<Expr>? BindingArguments(Expr? expression) => expression is Expr.Call
        {
            Callee: Expr.Variable { Name: { IsGeneratedTemporary: true, Lexeme: BuiltInNames.ArrayBinding } },
            Optional: false, EvalObjectEnvironments: null, IsCapturedIntrinsicEval: false
        } call ? call.Arguments : null;
    }

    internal RuntimeValue ReadArrayBinding(object state, long index, bool readValue)
    {
        if (state is SharpTSArray array)
        {
            // Even an elision advances the native iterator and can run an index getter.
            if (!array.TryGetPresentDataIndexRV(index, out var value))
                value = GetArrayIndexValue(array, index);
            return readValue ? LocalizeBuiltInValue(value) : RuntimeValue.Undefined;
        }
        return RuntimeValue.FromBoxed(StepSyncIterator((SyncIteratorCursor)state, readValue));
    }

    internal object? ExecuteArrayBinding(string operation, object? state, object? source)
    {
        switch (operation)
        {
            case "scope": return new List<SyncIteratorCursor>();
            case "start":
            {
                // Unmodified arrays can use positional reads without constructing
                // an iterator. An exposed iterator prototype may override next or return.
                if (state is null && source is SharpTSArray array && _arrayIteratorPrototype is null
                    && !RequiresArrayIteratorProtocol(array))
                    return array;
                object iterator = TryAcquireSyncIterator(source)
                    ?? throw new ThrowException(new SharpTSTypeError("source is not iterable"));
                // A noncallable next fails on stepping, not on acquisition (even []
                // acquires next before closing, but it does not invoke that value).
                var cursor = new SyncIteratorCursor(iterator, GetPropertyValue(iterator, "next"));
                ((List<SyncIteratorCursor>?)state)?.Add(cursor);
                return cursor;
            }
            case "rest":
            {
                var cursor = (SyncIteratorCursor)state!;
                var result = new List<object?>();
                while (!cursor.Done)
                {
                    object? value = StepSyncIterator(cursor, true);
                    if (!cursor.Done) result.Add(value);
                }
                return new SharpTSArray(result);
            }
            case "close":
                if (state is SyncIteratorCursor active) CloseSyncIterator(active, false);
                break;
            case "abort": CloseSyncIterators((List<SyncIteratorCursor>)state!, true); break;
            case "finish": CloseSyncIterators((List<SyncIteratorCursor>)state!, false); break;
            default: throw new InvalidOperationException("Unknown array binding operation");
        }
        return SharpTSUndefined.Instance;
    }
}
