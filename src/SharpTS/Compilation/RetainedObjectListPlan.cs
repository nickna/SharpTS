using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// A private list of promoted rows. The producer and each traversal visit the same
/// indices because their bound is one unchanged, native or guarded Number parameter.
/// Only straight-line numeric reductions can observe rows, through exact consumers.
/// </summary>
internal sealed record RetainedObjectListPlan(Stmt.Const List, Expr.Variable Bound, Expr.Call Push,
    ObjectShapeInfo Shape, Dictionary<Expr.Call, ObjectConsumerInfo> Consumers)
{
    internal static RetainedObjectListPlan? Analyze(IReadOnlyList<Stmt> body, TypeMap types,
        IReadOnlyDictionary<Expr.Call, ObjectConsumerInfo> candidates, HashSet<BindingSymbol> parameters)
    {
        // The terminal argument proof already excludes other calls, branching,
        // aliases, and unproven field values throughout the producer body.
        if (body is not [Stmt.Const { Initializer: Expr.ArrayLiteral { Elements.Count: 0 } } list,
                Stmt.For { Body: Stmt.Block producer, Condition: Expr.Binary { Right: Expr.Variable bound } } fill,
                .., Stmt.Return { Value: Expr.Variable result }] ||
            types.GetValueBinding(list.Name) is not { } rows ||
            types.GetValueBinding(bound.Name) is not { } limit || !parameters.Contains(limit) ||
            Counter(fill, limit) is null ||
            producer.Statements.LastOrDefault() is not Stmt.Expression { Expr: Expr.Call
                { Callee: Expr.Get { Object: Expr.Variable target }, Arguments: [Expr.Variable row] } push } ||
            types.GetValueBinding(target.Name) != rows || !types.IsMaterializedObjectArgument(row) ||
            types.GetValueBinding(row.Name) is not { } item ||
            producer.Statements.OfType<Stmt.Const>().FirstOrDefault(c => types.GetValueBinding(c.Name) == item)
                is not { } declaration || !types.IsPromotableObjectLocal(declaration.Name, out var shape))
            return null;

        var accumulators = new HashSet<BindingSymbol>();
        var consumers = new Dictionary<Expr.Call, ObjectConsumerInfo>(ReferenceEqualityComparer.Instance);
        foreach (var statement in body.Skip(2).SkipLast(1))
        {
            if (statement is Stmt.Var { IsVar: false, Initializer: Expr.Literal { Value: double } } local &&
                types.GetValueBinding(local.Name) is { } slot && accumulators.Add(slot))
                continue;
            if (statement is not Stmt.For { Body: Stmt.Block block } loop ||
                Counter(loop, limit) is not { } index) return null;
            foreach (var step in block.Statements)
                if (step is not Stmt.Expression { Expr: Expr.Assign update } ||
                    types.GetValueBinding(update.Name) is not { } destination ||
                    !accumulators.Contains(destination) || !Numeric(update.Value, index))
                    return null;
        }
        return consumers.Count > 0 && types.GetValueBinding(result.Name) is { } returned && accumulators.Contains(returned)
            ? new(list, bound, push, shape, consumers) : null;

        BindingSymbol? Counter(Stmt.For loop, BindingSymbol upper) => loop is
            {
                Initializer: Stmt.Var { IsVar: false, Initializer: Expr.Literal { Value: 0.0 } } counter,
                Condition: Expr.Binary { Operator.Type: TokenType.LESS, Left: Expr.Variable left, Right: Expr.Variable right },
                Increment: Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable step }
            } && types.GetValueBinding(counter.Name) is { } symbol && types.GetValueBinding(left.Name) == symbol &&
            types.GetValueBinding(step.Name) == symbol && types.GetValueBinding(right.Name) == upper ? symbol : null;

        bool Numeric(Expr expression, BindingSymbol index) => expression switch
        {
            Expr.Literal { Value: double } => true,
            Expr.Variable v => types.GetValueBinding(v.Name) is { } binding &&
                (binding == index || parameters.Contains(binding) || accumulators.Contains(binding)),
            Expr.Grouping g => Numeric(g.Expression, index),
            Expr.Binary { Operator.Type: TokenType.PLUS or TokenType.MINUS or TokenType.STAR or
                TokenType.SLASH or TokenType.PERCENT } b => Numeric(b.Left, index) && Numeric(b.Right, index),
            Expr.Call { Arguments: [Expr.GetIndex { Optional: false, Object: Expr.Variable source,
                Index: Expr.Variable key }] } call when types.GetValueBinding(source.Name) == rows &&
                types.GetValueBinding(key.Name) == index && candidates.TryGetValue(call, out var summary) &&
                types.Get(call) is TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } &&
                summary.NumericFields.All(name => shape.Fields.Any(f => f.Name == name && f.Kind == TokenType.TYPE_NUMBER))
                => consumers.TryAdd(call, summary),
            _ => false
        };
    }
}
