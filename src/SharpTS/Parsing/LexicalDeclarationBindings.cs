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
