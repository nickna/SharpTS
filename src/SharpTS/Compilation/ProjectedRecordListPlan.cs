using SharpTS.Parsing;

namespace SharpTS.Compilation;

/// <summary>
/// A private list populated by a counted append and consumed by an in-bounds traversal.
/// Only primitive fields and constant-index reads of fixed, dense numeric fields are
/// admitted. Neither the collection, a row nor its child arrays can escape.
/// </summary>
internal sealed class ProjectedRecordListPlan
{
    internal sealed record Slot(string Name, int? Element, Expr Value, Type Type);

    internal required Stmt.Var Counter { get; init; }
    internal required Expr.Variable CounterValue { get; init; }
    internal required Expr.ObjectLiteral Literal { get; init; }
    internal required Stmt.Const Alias { get; init; }
    internal required Expr.Get Length { get; init; }
    internal List<Slot> Slots { get; } = [];
    internal Dictionary<Expr, Slot> Reads { get; } = new(ReferenceEqualityComparer.Instance);

    internal static ProjectedRecordListPlan? Analyze(Stmt.Function function, Stmt.Const list)
    {
        // All accesses to the collection must follow its initialization in the same
        // ordinary activation. Keep the ordinary representation for state machines.
        if (function.IsAsync || function.IsGenerator || function.Body is not { } body)
            return null;
        int declaration = body.IndexOf(list);
        if (declaration < 0) return null;
        var loops = body.OfType<Stmt.For>().ToArray();
        if (loops.Length != 2 || body.IndexOf(loops[0]) <= declaration ||
            !CountedPushLoopAnalyzer.TryAnalyze(loops[0], out var push, allowRangeStart: true) ||
            push.Array.Name.Lexeme != list.Name.Lexeme || push.Value is not Expr.ObjectLiteral literal ||
            loops[0].Initializer is not Stmt.Var { IsVar: false } counter ||
            counter.Name.Lexeme == list.Name.Lexeme ||
            push.Bound.Name.Lexeme == list.Name.Lexeme ||
            counter.Initializer is Expr.Variable start && start.Name.Lexeme == list.Name.Lexeme ||
            loops[1] is not
            {
                Initializer: Stmt.Var { IsVar: false, Initializer: Expr.Literal { Value: 0.0 } } index,
                Condition: Expr.Binary { Left: Expr.Variable left, Operator.Type: TokenType.LESS,
                    Right: Expr.Get { Optional: false, Name.Lexeme: "length", Object: Expr.Variable source } length },
                Increment: Expr.PostfixIncrement { Operand: Expr.Variable increment, Operator.Type: TokenType.PLUS_PLUS },
                Body: Stmt.Block { Statements: [Stmt.Const { Initializer: Expr.GetIndex
                    { Optional: false, Object: Expr.Variable rows, Index: Expr.Variable lookup } } alias, ..] } traversal
            } || source.Name.Lexeme != list.Name.Lexeme || rows.Name.Lexeme != list.Name.Lexeme ||
            index.Name.Lexeme != left.Name.Lexeme || index.Name.Lexeme != increment.Name.Lexeme ||
            index.Name.Lexeme != lookup.Name.Lexeme || index.Name.Lexeme == list.Name.Lexeme ||
            alias.Name.Lexeme == index.Name.Lexeme || alias.Name.Lexeme == list.Name.Lexeme)
            return null;

        var plan = new ProjectedRecordListPlan { Counter = counter, CounterValue = push.Counter,
            Literal = literal, Alias = alias, Length = length };
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in literal.Properties)
        {
            if (property.IsSpread || property.Kind != Expr.ObjectPropertyKind.Value ||
                property.Key is not Expr.IdentifierKey key || key.Name.Lexeme == "__proto__" ||
                !keys.Add(key.Name.Lexeme)) return null;
            string name = key.Name.Lexeme;
            if (property.Value is Expr.ArrayLiteral array)
            {
                if (array.HoleIndices is { Count: > 0 } || !array.Elements.All(IsNumber)) return null;
                for (int i = 0; i < array.Elements.Count; i++)
                    plan.Slots.Add(new(name, i, array.Elements[i], typeof(double)));
            }
            else if (IsNumber(property.Value)) plan.Slots.Add(new(name, null, property.Value, typeof(double)));
            else if (IsString(property.Value)) plan.Slots.Add(new(name, null, property.Value, typeof(string)));
            else return null;
        }

        foreach (var statement in body)
        {
            if (ReferenceEquals(statement, list) || ReferenceEquals(statement, loops[0])) continue;
            if (ReferenceEquals(statement, loops[1]))
            {
                if (!traversal.Statements.Skip(1).All(s => AllowedStatement(s, inTraversal: true))) return null;
            }
            else if (!AllowedStatement(statement, inTraversal: false)) return null;
        }
        // Every admitted initializer is a pure expression over the native
        // counter and literals. Unobserved fields and elements therefore need
        // neither evaluation nor space in each row. Keep source order for the rest.
        var used = plan.Reads.Values.ToHashSet();
        plan.Slots.RemoveAll(slot => !used.Contains(slot));
        return plan.Slots.Count > 0 ? plan : null;

        bool IsNumber(Expr e) => e switch
        {
            Expr.Literal { Value: double } => true,
            Expr.Variable v => v.Name.Lexeme == counter.Name.Lexeme,
            Expr.Grouping g => IsNumber(g.Expression),
            Expr.Unary { Operator.Type: TokenType.MINUS or TokenType.PLUS } u => IsNumber(u.Right),
            Expr.Binary { Operator.Type: TokenType.PLUS or TokenType.MINUS or TokenType.STAR or
                TokenType.SLASH or TokenType.PERCENT } b => IsNumber(b.Left) && IsNumber(b.Right),
            _ => false
        };
        bool IsString(Expr e) => e is Expr.Literal { Value: string } ||
            e is Expr.Binary { Operator.Type: TokenType.PLUS } b &&
            ((b.Left is Expr.Literal { Value: string } && IsNumber(b.Right)) ||
             (b.Right is Expr.Literal { Value: string } && IsNumber(b.Left)));

        bool Available(string name) => name != list.Name.Lexeme && name != alias.Name.Lexeme;
        bool CanWrite(string name, bool inTraversal) => Available(name) && (!inTraversal || name != index.Name.Lexeme);
        bool AllowedStatement(Stmt s, bool inTraversal) => s switch
        {
            Stmt.Var { IsVar: false, Initializer: { } initial } v =>
                CanWrite(v.Name.Lexeme, inTraversal) && Read(initial, inTraversal),
            Stmt.Const c => CanWrite(c.Name.Lexeme, inTraversal) && Read(c.Initializer, inTraversal),
            Stmt.Expression { Expr: Expr.Assign a } =>
                CanWrite(a.Name.Lexeme, inTraversal) && Read(a.Value, inTraversal),
            Stmt.Expression { Expr: Expr.Call c } when !inTraversal => Read(c, false),
            Stmt.Return { Value: { } result } => Read(result, inTraversal),
            _ => false
        };

        bool Read(Expr expression, bool inTraversal)
        {
            (string Name, int? Element)? field = expression switch
            {
                Expr.Get { Optional: false, Object: Expr.Variable v } g when v.Name.Lexeme == alias.Name.Lexeme =>
                    (g.Name.Lexeme, null),
                Expr.GetIndex { Optional: false, Object: Expr.Get { Optional: false, Object: Expr.Variable v } g,
                    Index: Expr.Literal { Value: double i } } when v.Name.Lexeme == alias.Name.Lexeme &&
                    i is >= 0 and <= int.MaxValue && i == (int)i => (g.Name.Lexeme, (int)i),
                _ => null
            };
            if (field is { } f)
            {
                var slot = plan.Slots.Find(s => s.Name == f.Name && s.Element == f.Element);
                if (!inTraversal || slot == null) return false;
                plan.Reads[expression] = slot;
                return true;
            }
            return expression switch
            {
                Expr.Literal => true,
                Expr.Variable v => Available(v.Name.Lexeme),
                Expr.Grouping g => Read(g.Expression, inTraversal),
                Expr.Binary b => Read(b.Left, inTraversal) && Read(b.Right, inTraversal),
                Expr.Get { Optional: false, Name.Lexeme: "length" } g => Read(g.Object, inTraversal),
                Expr.Call { Optional: false, Callee: Expr.Get { Optional: false, Object: Expr.Variable receiver } } c
                    when !inTraversal => Available(receiver.Name.Lexeme) && c.Arguments.All(arg => Read(arg, false)),
                _ => false
            };
        }
    }
}
