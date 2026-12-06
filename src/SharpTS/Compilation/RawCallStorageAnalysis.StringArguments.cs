using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed partial class RawCallStorageAnalysis
{
    private HashSet<Stmt.Parameter>? _closedStringInputs;

    private bool SeedDynamicStringArguments()
    {
        var parameters = _sourceParameters.Where(IsStringSourceParameter).ToArray();
        if (parameters.Length == 0) return false;
        _closedStringInputs ??= FindClosedStringInputs();

        bool changed = false;
        foreach (var site in _argumentSites)
        {
            bool possible = site.Callee is null
                ? site.Arguments.Any(IsDynamicStringInput)
                : Producers(site.Callee).Values.Any(producer =>
                    producer.Parameters.Select((parameter, index) => (parameter, index)).Any(item =>
                        IsStringSourceParameter(item.parameter) &&
                        item.index < site.Arguments.Count && !IsProvenStringArgument(site.Arguments[item.index])))
                    || _map.Get(site.Callee) switch
                    {
                        TypeInfo.Function signature => signature.ParamTypes.Select((type, index) => (type, index)).Any(item =>
                            IsStringDestination(item.type) && item.index < site.Arguments.Count &&
                            !IsProvenStringArgument(site.Arguments[item.index])),
                        TypeInfo.Any or TypeInfo.Unknown or TypeInfo.Inferred =>
                            site.Arguments.Any(argument => !IsProvenStringArgument(argument)),
                        _ => site.Arguments.Any(IsDynamicStringInput)
                    };
            if (!possible) continue;

            // These are possible source destinations, never native-call authority.
            // Unknown or mutable callees cannot reach a direct-only function.
            // Its string slots still widen at its own unproven argument sites.
            var direct = DirectCallable(site.Callee);
            foreach (var parameter in parameters)
            {
                if (_closedStringInputs.Contains(parameter) &&
                    (direct is null || !direct.Parameters.Any(p => ReferenceEquals(p, parameter))))
                    continue;
                changed |= MarkRawFlow(parameter.Name, parameter, true, false, true);
            }
            foreach (var argument in site.Arguments.Where(IsDynamicStringInput))
            {
                foreach (var expression in EquivalentExpressions(argument))
                    changed |= _map.MarkRawNumericResult(expression);
                if (ExpressionUnwrapper.Unwrap(argument) is Expr.Variable variable)
                    changed |= MarkRawFlow(variable.Name, null, true, false, true);
            }
        }
        return changed;
    }

    // A string annotation is insufficient here. In particular, an aliased
    // string[] may supply arbitrary values through an indexed read. Only
    // exempt direct destinations whose actual arguments have string producers.
    private HashSet<Stmt.Parameter> FindClosedStringInputs()
    {
        var candidates = new HashSet<Stmt.Parameter>(
            _directParameters.Where(IsStringSourceParameter), ReferenceEqualityComparer.Instance);
        if (candidates.Count == 0) return candidates;
        var writes = new OtherWrites(_map);
        foreach (var module in Modules)
            foreach (var statement in module) writes.Visit(statement);
        var sources = _flows.ToLookup(flow => _map.GetValueBinding(flow.Target),
            ReferenceEqualityComparer.Instance);
        var visiting = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var proven = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var site in _argumentSites)
        {
            if (DirectCallable(site.Callee) is not { } target) continue;
            for (int i = 0; i < target.Parameters.Count; i++)
                if (candidates.Contains(target.Parameters[i]) &&
                    (i >= site.Arguments.Count || !ProducesString(site.Arguments[i])))
                    candidates.Remove(target.Parameters[i]);
        }
        return candidates;

        bool ProducesString(Expr expression)
        {
            switch (ExpressionUnwrapper.Unwrap(expression))
            {
                case Expr.Literal { Value: string }:
                    return true;
                case Expr.Binary { Operator.Type: TokenType.PLUS } add:
                    return ProducesString(add.Left) || ProducesString(add.Right);
                case Expr.Variable variable when _map.GetValueBinding(variable.Name) is { } binding:
                    if (proven.Contains(binding)) return true;
                    if (!visiting.Add(binding)) return false;
                    bool stable = !writes.Unknown.Contains(binding)
                        && sources[binding].Count(flow => flow.Declaration is Stmt.Var { IsVar: false } or Stmt.Const) == 1
                        && sources[binding].All(flow => ProducesString(flow.Value));
                    visiting.Remove(binding);
                    if (stable) proven.Add(binding);
                    return stable;
                case Expr.Call { Optional: false } call when DirectTarget(call) is Stmt.Function
                    { IsAsync: false, IsGenerator: false, Body: [.., Stmt.Return { Value: { } value }] } function:
                    if (proven.Contains(function)) return true;
                    if (!visiting.Add(function)) return false;
                    var returns = new ReturnCount();
                    foreach (var statement in function.Body) returns.Visit(statement);
                    bool single = returns.Count == 1 && ProducesString(value);
                    visiting.Remove(function);
                    if (single) proven.Add(function);
                    return single;
                default:
                    return false;
            }
        }
    }

    private sealed class ReturnCount : Parsing.Visitors.AstVisitorBase
    {
        internal int Count;
        protected override void VisitReturn(Stmt.Return statement) => Count++;
    }

    // Plain assignments already contribute their RHS to _flows. Other writes
    // (including ++ and compound assignments) cannot establish this proof.
    private sealed class OtherWrites(TypeMap map) : VariableWriteVisitor
    {
        internal HashSet<BindingSymbol> Unknown { get; } = new(ReferenceEqualityComparer.Instance);

        protected override void VisitAssign(Expr.Assign expression) => Visit(expression.Value);
        protected override void VisitForOf(Stmt.ForOf statement)
        {
            if (!statement.IsDeclaration) OnVariableWrite(statement.Variable);
            base.VisitForOf(statement);
        }

        protected override void OnVariableWrite(Token name)
        {
            if (map.GetValueBinding(name) is { } binding) Unknown.Add(binding);
        }
    }

    private bool IsStringSourceParameter(Stmt.Parameter parameter) =>
        IsStringDestination(_sourceParameterTypes.GetValueOrDefault(parameter)
            ?? _map.GetDeclaredValueType(parameter.Name));

    private static bool IsStringDestination(TypeInfo? type) => type is
        TypeInfo.Primitive { Type: TokenType.TYPE_STRING } or TypeInfo.String
        or TypeInfo.StringLiteral or TypeInfo.TemplateLiteralType;

    private bool IsProvenStringArgument(Expr expression)
    {
        var actual = ExpressionUnwrapper.Unwrap(expression);
        return IsStringDestination(_map.Get(actual)) && !_map.IsRawNumericResult(actual)
            && !_map.IsUndefinedReachableReturn(actual)
            && (actual is not Expr.Variable variable ||
                !IsRawBinding(variable.Name, Evidence.Any) && !_map.IsRawNumericStorage(variable.Name));
    }

    private bool IsDynamicStringInput(Expr expression)
    {
        var actual = ExpressionUnwrapper.Unwrap(expression);
        return _map.Get(expression) is TypeInfo.Any or TypeInfo.Unknown or TypeInfo.Inferred
            || _map.IsRawNumericResult(actual) || _map.IsUndefinedReachableReturn(actual)
            || actual is Expr.Variable variable && IsRawBinding(variable.Name, Evidence.Any);
    }
}
