using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed partial class RawCallStorageAnalysis
{
    private readonly List<Token> _keyLengthUses = [];
    private readonly HashSet<Expr.Variable> _keyOwners = new(ReferenceEqualityComparer.Instance);

    internal void RecordKeyOwner(Expr.Variable owner) => _keyOwners.Add(owner);

    // A fresh Object.keys result can retain only its count if the entire
    // binding is consumed by length reads. The receiver may be completely
    // dynamic: enumeration can throw, but cannot supply the result array.
    internal void IdentifyKeyCounts()
    {
        // A shadowed Object is excluded by the intrinsic binding pass. Any
        // other use of the global could replace keys, including via an alias.
        if (_keyOwners.Count == 0 || _keyLengthUses.Count == 0 || _hasIndirectBindings ||
            _flows.Any(f => f.Target.Lexeme == "Object") ||
            _references.Any(v => v.Name.Lexeme is "eval" or "globalThis" or "Function" or "require"
                || v.Name.Lexeme == "Object" && !_keyOwners.Contains(v)))
            return;

        Dictionary<BindingSymbol, HashSet<Token>> candidates = new(ReferenceEqualityComparer.Instance);
        foreach (var slot in _slots)
            if (slot.Declaration is Stmt.Const && _map.GetValueBinding(slot.Name) is { } binding &&
                _map.GetConstInitializer(slot.Name) is Expr.Call { Arguments: [Expr.Variable],
                    Callee: Expr.Get { Object: Expr.Variable owner } } && _keyOwners.Contains(owner))
                candidates[binding] = new(ReferenceEqualityComparer.Instance) { slot.Name };
        if (candidates.Count == 0) return;
        foreach (var use in _keyLengthUses)
            if (_map.GetValueBinding(use) is { } binding && candidates.TryGetValue(binding, out var uses))
                uses.Add(use);
        _map.RemoveBindingsWithUntrackedUses(candidates, uses => uses);
        foreach (var (binding, uses) in candidates)
            if (uses.Count > 1)
                _map.MarkObjectKeyCount(binding);
    }

    private partial class Inventory
    {
        private void RecordLengthUse(Expr? expression)
        {
            if (collect && expression is Expr.Get { Optional: false, Name.Lexeme: "length", Object: Expr.Variable array })
                Analysis._keyLengthUses.Add(array.Name);
        }

        protected override void VisitBinary(Expr.Binary expression)
        {
            RecordLengthUse(expression.Left);
            RecordLengthUse(expression.Right);
            base.VisitBinary(expression);
        }
    }
}
