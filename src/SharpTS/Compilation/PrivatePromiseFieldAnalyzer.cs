using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

// A captured instance cannot use the compact class layout, but it can still
// have a permanent own data field. Prove that separately for each binding.
// This only proves the location of the field, never the value stored there.
internal sealed class PrivatePromiseFieldAnalyzer(
    TypeMap types, IReadOnlyDictionary<string, Stmt.Class> classes, IReadOnlySet<string> exports)
    : StableFunctionBindingAnalyzer.WrittenNameCollector
{
    private sealed class Receiver(Stmt.Class owner, BindingSymbol constructor, Token name)
    {
        public Stmt.Class Owner { get; } = owner;
        public BindingSymbol Constructor { get; } = constructor;
        public HashSet<Token> Uses { get; } = new(ReferenceEqualityComparer.Instance) { name };
        public Dictionary<Expr, Stmt.Field> Reads { get; } = new(ReferenceEqualityComparer.Instance);
    }

    private readonly Dictionary<BindingSymbol, Receiver> _instances = [];
    private readonly Dictionary<BindingSymbol, HashSet<Token>> _constructors = [];

    public static void Analyze(List<Stmt> program, TypeMap types, RuntimeFeatureSet features,
        IReadOnlyDictionary<string, Stmt.Class> classes, IReadOnlySet<string> exports)
    {
        var visitor = new PrivatePromiseFieldAnalyzer(types, classes, exports);
        foreach (var statement in program) visitor.Visit(statement);
        if (visitor.MayWriteUnknownBinding || visitor._instances.Count == 0) return;

        // Check *all* source references, including earlier closures, computed
        // keys and initializers. An alias, delete or method call can expose the
        // receiver or replace the property without assigning the binding.
        types.RemoveBindingsWithUntrackedUses(visitor._instances, instance => instance.Uses);
        types.RemoveBindingsWithUntrackedUses(visitor._constructors, uses => uses);
        foreach (var instance in visitor._instances.Values)
        {
            if (!visitor._constructors.ContainsKey(instance.Constructor)) continue;
            foreach (var (read, field) in instance.Reads)
                features.PromiseFieldReads[read] = (field, RequiresGuard: false);
        }
    }

    protected override void VisitExport(Stmt.Export stmt)
    {
        // Named exports are in the declaration collector. An exported const
        // declaration can escape even without any other source reference.
        if (stmt.Declaration is not Stmt.Const) base.VisitExport(stmt);
    }

    protected override void VisitConst(Stmt.Const stmt)
    {
        if (stmt.Initializer is Expr.New { Callee: Expr.Variable name } creation &&
            classes.TryGetValue(name.Name.Lexeme, out var owner) &&
            IsSimpleConstruction(owner) && !exports.Contains(stmt.Name.Lexeme) &&
            types.GetValueBinding(owner.Name) is { } constructor &&
            types.GetValueBinding(name.Name) == constructor &&
            types.GetValueBinding(stmt.Name) is { } binding &&
            ReferenceEquals(types.GetConstInitializer(binding), creation))
        {
            if (!_constructors.TryGetValue(constructor, out var uses))
                _constructors[constructor] = uses = new(ReferenceEqualityComparer.Instance) { owner.Name };
            uses.Add(name.Name);
            _instances[binding] = new Receiver(owner, constructor, stmt.Name);
        }
        TrackRead(stmt.Initializer);
        base.VisitConst(stmt);
    }

    // Do not let the constructor or an initializer publish 'this' indirectly,
    // including through a computed callee or a nested class expression.
    private static bool IsSimpleConstruction(Stmt.Class owner) =>
        owner.Methods.TrueForAll(method => ReturnedField(method) != null) &&
        owner.Accessors is not { Count: > 0 } &&
        owner.StaticInitializers is not { Count: > 0 } &&
        owner.Fields.TrueForAll(f => f.Initializer is null or Expr.Variable or Expr.Literal ||
            f.Initializer is Expr.Call { Callee: Expr.Get { Object: Expr.Variable }, Arguments: var args } &&
            args.TrueForAll(a => a is Expr.Variable or Expr.Literal));

    // Only a direct, parameterless return of an instance field is transparent.
    // The receiver and its constructor must still pass the full escape check.
    internal static Token? ReturnedField(Stmt.Function method) =>
        method is { IsStatic: false, IsAsync: false, IsGenerator: false, IsDeclare: false,
            Name.Lexeme: not "constructor", Parameters: [], Body: [Stmt.Return {
                Value: Expr.Get { Object: Expr.This, Optional: false, Defaulted: false } read }] }
            ? read.Name : null;

    protected override void VisitAwait(Expr.Await expr)
    {
        TrackRead(expr.Expression);
        base.VisitAwait(expr);
    }

    protected override void VisitBinary(Expr.Binary expr)
    {
        TrackRead(expr.Left);
        TrackRead(expr.Right);
        base.VisitBinary(expr);
    }

    protected override void VisitGet(Expr.Get expr)
    {
        TrackRead(expr.Object);
        base.VisitGet(expr);
    }

    protected override void VisitSet(Expr.Set expr)
    {
        Track(expr.Object, expr.Name, null);
        base.VisitSet(expr);
    }

    private void TrackRead(Expr expr)
    {
        if (expr is Expr.Get { Optional: false } read && types.Get(read) is TypeInfo.Promise)
            Track(read.Object, read.Name, read);
        else if (expr is Expr.Call { Optional: false, Arguments: [], Callee: Expr.Get {
                     Optional: false, Object: Expr.Variable receiver } callee } &&
                 types.Get(expr) is TypeInfo.Promise && types.GetValueBinding(receiver.Name) is { } binding &&
                 _instances.TryGetValue(binding, out var instance) &&
                 instance.Owner.Methods.Find(m => m.Name.Lexeme == callee.Name.Lexeme) is { } method &&
                 ReturnedField(method) is { } name)
            Track(receiver, name, expr);
    }

    private void Track(Expr obj, Token name, Expr? read)
    {
        if (obj is not Expr.Variable receiver || types.GetValueBinding(receiver.Name) is not { } binding ||
            !_instances.TryGetValue(binding, out var instance) ||
            instance.Owner.Fields.Find(f => !f.IsStatic && !f.IsDeclare && f.Initializer != null &&
                f.Name.Lexeme == name.Lexeme) is not { } field) return;

        instance.Uses.Add(receiver.Name);
        if (read != null) instance.Reads[read] = field;
    }
}
