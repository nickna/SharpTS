using SharpTS.Parsing;
using SharpTS.TypeSystem.Narrowing;

namespace SharpTS.TypeSystem;

public partial class TypeChecker
{
    private NarrowingPath? ExtractNarrowingPath(Expr expression)
    {
        if (expression is Expr.GetIndex { Index: Expr.Variable key } index &&
            _typeMap.Get(index.Object) is TypeInfo.Record { SymbolFields: { } fields } &&
            _typeMap.Get(key) is { } keyType && GetSymbolKeyBinding(key.Name, keyType) is { } binding &&
            fields.ContainsKey(binding) && ExtractNarrowingPath(index.Object) is { } parent)
            return new NarrowingPath.SymbolAccess(parent, binding);
        return NarrowingPathExtractor.TryExtract(expression, name => FindLexicalPrivateOwner(name.Lexeme)?.Core.DeclarationId);
    }

    private void InvalidatePrivateNarrowing(Expr receiver, Token name)
    {
        if (ExtractNarrowingPath(new Expr.GetPrivate(receiver, name)) is { } path)
            InvalidateNarrowingsFor(path);
    }
}
