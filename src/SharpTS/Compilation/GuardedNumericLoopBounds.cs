using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>Numeric storage facts for a function with native or runtime-guarded Number arguments.</summary>
internal sealed class GuardedNumericLoopBounds(TypeMap types) : AstVisitorBase
{
    private readonly HashSet<BindingSymbol> _guardedArguments = [];
    private readonly Dictionary<BindingSymbol, List<Expr>> _stores = [];
    private readonly HashSet<BindingSymbol> _updated = [];
    private readonly HashSet<BindingSymbol> _numeric = [];
    private readonly HashSet<BindingSymbol> _seenReferences = [];
    private readonly List<Expr?> _returns = [];
    private readonly List<Stmt.For> _loops = [];
    private readonly HashSet<BindingSymbol> _localRecords = [];
    private readonly HashSet<Expr.Call> _recordCalls = new(ReferenceEqualityComparer.Instance);

    internal bool ReturnsNumber { get; private set; }
    internal RetainedObjectListPlan? RetainedList { get; private set; }
    internal bool IsNumeric(Token name) => types.GetValueBinding(name) is { } symbol && _numeric.Contains(symbol);

    internal bool IsNumeric(Expr value) => value switch
    {
        Expr.Literal { Value: double } => true,
        Expr.Variable v when types.GetValueBinding(v.Name) is { } binding => _numeric.Contains(binding) ||
            (!_stores.ContainsKey(binding) && types.GetConstInitializer(v.Name) is Expr.Literal { Value: double }),
        Expr.Grouping g => IsNumeric(g.Expression),
        Expr.Call call => _recordCalls.Contains(call),
        Expr.Binary b when b.Operator.Type is TokenType.PLUS or TokenType.MINUS or
            TokenType.STAR or TokenType.SLASH or TokenType.PERCENT => IsNumeric(b.Left) && IsNumeric(b.Right),
        _ => false
    };

    internal bool IsNumberAndStringLiteralConcat(Expr.Binary sum) => sum.Operator.Type == TokenType.PLUS &&
        ((Ungroup(sum.Left) is Expr.Literal { Value: string } && IsNumeric(sum.Right)) ||
         (Ungroup(sum.Right) is Expr.Literal { Value: string } && IsNumeric(sum.Left)));

    internal bool FitsRecordField(Expr expression, JsonSerializationShape shape) => (Ungroup(expression), shape) switch
    {
        ({ } value, JsonSerializationShape.Number) => IsNumeric(value),
        (Expr.Literal { Value: bool }, JsonSerializationShape.Boolean) => true,
        (Expr.Literal { Value: string }, JsonSerializationShape.String) => true,
        (Expr.Binary sum, JsonSerializationShape.String) => IsNumberAndStringLiteralConcat(sum),
        (Expr.ArrayLiteral array, JsonSerializationShape.Array { Element: JsonSerializationShape.Number }) =>
            array.HoleIndices is not { Count: > 0 } && array.Elements.All(IsNumeric),
        _ => false
    };

    internal static GuardedNumericLoopBounds? Analyze(Stmt.Function function, TypeMap types,
        RuntimeFeatureSet? features, Func<int, bool> hasBoxedSlot)
    {
        if (function.Body is not { Count: > 0 } body || !body.Any(s => s is Stmt.For or Stmt.Block or Stmt.If) ||
            function.TypeParams is { Count: > 0 } || function.HasDynamicThis || function.ThisType is not null ||
            function.Decorators is { Count: > 0 })
            return null;

        var facts = new GuardedNumericLoopBounds(types);
        for (int i = 0; i < function.Parameters.Count; i++)
        {
            var p = function.Parameters[i];
            if (p.Type != "number" || p.DefaultValue != null || p.IsOptional || p.IsRest ||
                p.HasBindingExpressions || p.DestructuredProperties != null || p.Decorators is { Count: > 0 } ||
                types.GetValueBinding(p.Name) is not { } symbol || !facts._numeric.Add(symbol))
                return null;
            if (hasBoxedSlot(i))
                facts._guardedArguments.Add(symbol);
        }
        if (features?.IndexedObjectConsumers.Count > 0)
            facts.RetainedList = RetainedObjectListPlan.Analyze(body, types, features.IndexedObjectConsumers, facts._numeric);
        foreach (var statement in body)
            facts.Visit(statement);
        // For an all-double entry, the existing signature already proves the
        // parameters. Only specialize these bodies for inlined record consumers.
        if (!facts.ShouldContinue || (facts._guardedArguments.Count == 0
            ? facts._recordCalls.Count == 0 || facts._loops.Count == 0
            : !facts._loops.Any(facts.HasGuardedBound)))
            return null;

        // Every store must preserve Number, including writes inside loops. Removing a binding
        // invalidates downstream copies/arithmetic as well. Self-updating accumulators retain
        // their fact when their initializers and all other operands are proven Numbers.
        foreach (var binding in facts._stores.Keys)
            facts._numeric.Add(binding);
        bool changed;
        do
        {
            changed = false;
            foreach (var (binding, values) in facts._stores)
                if (facts._numeric.Contains(binding) && !values.All(facts.IsNumeric))
                    changed |= facts._numeric.Remove(binding);
        } while (changed);
        facts.ReturnsNumber = body[^1] is Stmt.Return &&
            facts._returns.All(result => result != null && facts.IsNumeric(result));
        return facts;
    }

    private static Expr? Ungroup(Expr? expression)
    {
        while (expression is Expr.Grouping group) expression = group.Expression;
        return expression;
    }

    private BindingSymbol? VariableBinding(Expr? expression) =>
        Ungroup(expression) is Expr.Variable v ? types.GetValueBinding(v.Name) : null;

    private bool HasGuardedBound(Stmt.For loop)
    {
        if (Ungroup(loop.Condition) is not Expr.Binary { Operator.Type: TokenType.LESS or TokenType.LESS_EQUAL or
            TokenType.GREATER or TokenType.GREATER_EQUAL } comparison)
            return false;
        var counter = Ungroup(loop.Increment) switch
        {
            Expr.PostfixIncrement step => VariableBinding(step.Operand),
            Expr.PrefixIncrement step => VariableBinding(step.Operand),
            Expr.Assign step => types.GetValueBinding(step.Name),
            _ => null
        };
        if (counter == null || !_stores.TryGetValue(counter, out var writes))
            return false;
        var left = VariableBinding(comparison.Left);
        var right = VariableBinding(comparison.Right);
        if (left != counter && right != counter) return false;
        return IsGuardedArgumentCopy(left == counter ? right : left) ||
            IsGuardedArgumentCopy(VariableBinding(writes[0]));
    }

    private bool IsGuardedArgumentCopy(BindingSymbol? binding)
    {
        // The declaration-order check in Declare excludes self/forward references,
        // so a chain of single-initializer copies always ends at an earlier binding.
        while (binding != null)
        {
            if (_guardedArguments.Contains(binding)) return true;
            if (_updated.Contains(binding) || !_stores.TryGetValue(binding, out var writes) || writes.Count != 1)
                return false;
            binding = VariableBinding(writes[0]);
        }
        return false;
    }

    public override void Visit(Stmt statement)
    {
        if (!ShouldContinue) return;
        switch (statement)
        {
            case Stmt.Var { IsVar: false, Initializer: { } initial, PreserveRawInitializerValue: false } v:
                Declare(v.Name, initial);
                return;
            case Stmt.Const c:
                Declare(c.Name, c.Initializer);
                if (types.IsPromotableObjectLocal(c.Name, out _) &&
                    types.GetValueBinding(c.Name) is { } record)
                    _localRecords.Add(record);
                return;
            case Stmt.For loop:
                _loops.Add(loop);
                break;
            case Stmt.Return result:
                _returns.Add(result.Value);
                break;
            case Stmt.Block or Stmt.Expression or Stmt.If or Stmt.Break or Stmt.Continue:
                break;
            default:
                // Other declarations, closures, dynamic scopes and control transfers need
                // their own initialization and write analysis before narrowing is possible.
                ShouldContinue = false;
                return;
        }
        base.Visit(statement);
    }

    private void Declare(Token name, Expr initial)
    {
        Visit(initial);
        if (types.GetValueBinding(name) is not { } symbol || _seenReferences.Contains(symbol) ||
            _numeric.Contains(symbol) || !_stores.TryAdd(symbol, [initial]))
            ShouldContinue = false;
    }

    public override void Visit(Expr expression)
    {
        if (!ShouldContinue) return;
        switch (expression)
        {
            case Expr.Variable v when v.Name.Lexeme is not ("arguments" or "eval") &&
                types.GetValueBinding(v.Name) is { } symbol:
                _seenReferences.Add(symbol);
                break;
            case Expr.Assign a when types.GetValueBinding(a.Name) is { } assigned &&
                _stores.TryGetValue(assigned, out var stores):
                stores.Add(a.Value);
                break;
            case Expr.PostfixIncrement step when TrackLocalUpdate(step.Operand):
            case Expr.PrefixIncrement prefix when TrackLocalUpdate(prefix.Operand):
                // A numeric value stays numeric after ++/--. Other stores still need to be proven.
                break;
            case Expr.Literal or Expr.Grouping or Expr.Binary or Expr.Unary or Expr.ArrayLiteral or
                Expr.Get or Expr.GetIndex or Expr.Set or Expr.SetIndex:
                break;
            // Match the exact local and call for which the emitter substitutes
            // numeric field operations. Other calls to this helper may return
            // arbitrary guest values through its public object ABI.
            case Expr.Call { Arguments: [Expr.Variable receiver] } call when
                types.TryGetPromotedObjectCall(call, out _) &&
                types.GetValueBinding(receiver.Name) is { } argument && _localRecords.Contains(argument):
                _recordCalls.Add(call);
                break;
            case Expr.Call indexed when RetainedList?.Consumers.ContainsKey(indexed) == true:
                _recordCalls.Add(indexed);
                break;
            case Expr.Call { Callee: Expr.Get, EvalObjectEnvironments: null, PreparedEvalStatements: null,
                IsCapturedIntrinsicEval: false }:
                break;
            case Expr.ObjectLiteral obj when obj.Properties.All(p => p.Kind == Expr.ObjectPropertyKind.Value):
                break;
            default:
                // Reject implicit writes, direct eval, arguments aliases, and nested callables.
                ShouldContinue = false;
                return;
        }
        base.Visit(expression);
    }

    private bool TrackLocalUpdate(Expr operand)
    {
        if (VariableBinding(operand) is not { } symbol || !_stores.ContainsKey(symbol)) return false;
        _updated.Add(symbol);
        return true;
    }
}
