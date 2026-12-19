using System.Runtime.CompilerServices;

namespace SharpTS.Parsing;

/// <summary>Finds lexical bindings owned by one statement-list scope.</summary>
internal static class LexicalDeclarationBindings
{
    internal static IEnumerable<Token> Collect(IEnumerable<Stmt> statements)
    {
        foreach (var statement in statements)
            foreach (var name in Collect(statement))
                yield return name;
    }

    internal static Token? SingleBinding(Stmt statement) => statement switch
    {
        Stmt.Var { IsVar: false, IsDeclare: false } variable => variable.Name,
        Stmt.Const constant => constant.Name,
        _ => null
    };

    internal sealed record SmallLayout(string First, string Second, string? Third);

    // Cache just the names by syntax identity. The generated source temporary in
    // a lowered destructuring declaration occupies a slot like any other local.
    private static readonly ConditionalWeakTable<Stmt.Block, SmallLayout?> SmallLayouts = new();

    internal static SmallLayout? GetSmallLayout(Stmt.Block block) =>
        SmallLayouts.GetValue(block, static body =>
        {
            string? first = null, second = null, third = null;
            foreach (var statement in body.Statements)
            {
                if (statement is Stmt.Expression) continue;
                if (statement is Stmt.Sequence { ParameterName: null } sequence)
                {
                    // Only flat groups of lexical declarations can skip the
                    // general declaration reservation and hoisting pass.
                    foreach (var declaration in sequence.Statements)
                        if (!AddBinding(declaration)) return null;
                }
                else if (!AddBinding(statement)) return null;
            }
            return second is null ? null : new SmallLayout(first!, second, third);

            bool AddBinding(Stmt declaration)
            {
                if (SingleBinding(declaration) is not { Lexeme: var name } ||
                    third is not null || name == first || name == second)
                    return false;
                if (first is null) first = name;
                else if (second is null) second = name;
                else third = name;
                return true;
            }
        });

    internal static IEnumerable<Token> Collect(Stmt statement)
    {
        if (SingleBinding(statement) is { } name)
        {
            yield return name;
            yield break;
        }
        switch (statement)
        {
            case Stmt.Using resource:
                foreach (var binding in resource.Bindings)
                    if (binding.Name is { } resourceName) yield return resourceName;
                break;
            case Stmt.Sequence sequence:
                foreach (var nested in Collect(sequence.Statements))
                    yield return nested;
                break;
            case Stmt.Export { Declaration: { } declaration }:
                foreach (var nested in Collect(declaration))
                    yield return nested;
                break;
        }
    }
}
