namespace SharpTS.Parsing;

/// <summary>Original public declarations in a same-scope lowered export list.</summary>
internal static class ExportDeclarationSequence
{
    internal static IEnumerable<Stmt> Declarations(Stmt declaration)
    {
        if (declaration is Stmt.Sequence sequence)
        {
            foreach (var child in sequence.Statements)
                foreach (var item in Declarations(child))
                    yield return item;
            yield break;
        }

        // Lowered elisions and iterator closes run with the declaration but
        // contribute no public binding.
        if (declaration is Stmt.Expression
            or Stmt.Var { Name.IsGeneratedTemporary: true }
            or Stmt.Const { Name.IsGeneratedTemporary: true })
            yield break;
        yield return declaration;
    }
}
