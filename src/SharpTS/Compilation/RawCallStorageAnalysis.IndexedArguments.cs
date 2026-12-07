using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed partial class RawCallStorageAnalysis
{
    // An array annotation proves neither presence nor the runtime element kind.
    // Track reads reaching primitive arguments, including through local copies.
    private readonly HashSet<Expr> _arrayReadReceivers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Expr.GetIndex, BindingSymbol> _boundedReads = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<BindingSymbol> _writtenIndices = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<BindingSymbol> _iterationBindings = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Stmt.Function> _recursiveFunctions = new(ReferenceEqualityComparer.Instance);

    private void SeedIndexedArguments()
    {
        var escaped = new HashSet<BindingSymbol>(ReferenceEqualityComparer.Instance);
        foreach (var reference in _references)
            if (!_arrayReadReceivers.Contains(reference) && _map.GetValueBinding(reference.Name) is { } binding)
                escaped.Add(binding);

        var sources = _flows.Where(flow => _map.GetValueBinding(flow.Target) != null)
            .ToLookup(flow => _map.GetValueBinding(flow.Target)!, flow => flow.Value);
        var seen = new HashSet<Expr>(ReferenceEqualityComparer.Instance);
        // A direct recursive call can share its numeric return representation
        // with the base cases only if those cases have no raw element source.
        foreach (var function in _recursiveFunctions)
            foreach (var result in ForwardedReturnValueAnalyzer.ReturnValues(function.Body!))
                Check(result);
        // An omitted argument (or explicit undefined) evaluates the parameter's
        // initializer. Follow the same sources as for an explicit argument.
        foreach (var parameter in _sourceParameters)
            if (parameter.DefaultValue is { } value &&
                (IsNumericDestination(_map.GetDeclaredValueType(parameter.Name)) || IsStringSourceParameter(parameter)))
                Check(value);
        foreach (var site in _argumentSites)
        {
            if (site.Callee is null) continue;
            foreach (var target in Producers(site.Callee).Values)
                for (int i = 0; i < target.Parameters.Count && i < site.Arguments.Count; i++)
                {
                    var parameter = target.Parameters[i];
                    var type = _map.GetDeclaredValueType(parameter.Name);
                    if (IsNumericDestination(type) || IsStringSourceParameter(parameter)) Check(site.Arguments[i]);
                    else if (parameter.IsRest && type is TypeInfo.Array array &&
                        (IsNumericDestination(array.ElementType) || IsStringDestination(array.ElementType)))
                        foreach (var argument in site.Arguments.Skip(i)) Check(argument);
                }
        }

        void Check(Expr expression)
        {
            var value = ExpressionUnwrapper.Unwrap(expression);
            if (!seen.Add(value)) return;
            switch (value)
            {
                case Expr.Variable variable when _map.GetValueBinding(variable.Name) is { } binding:
                    // An iterator supplies the actual element independently of
                    // its annotation. This also applies to an existing target.
                    if (_iterationBindings.Contains(binding))
                    {
                        Preserve(variable);
                        MarkRawFlow(variable.Name, null, true, false, true);
                        _map.MarkRawNumericStorage(variable.Name);
                    }
                    foreach (var source in sources[binding]) Check(source);
                    break;
                case Expr.Ternary conditional:
                    Check(conditional.ThenBranch);
                    Check(conditional.ElseBranch);
                    break;
                case Expr.NullishCoalescing coalesce:
                    Check(coalesce.Left);
                    Check(coalesce.Right);
                    break;
                case Expr.Logical logical:
                    Check(logical.Left);
                    Check(logical.Right);
                    break;
                case Expr.Binary binary:
                    Check(binary.Left);
                    Check(binary.Right);
                    break;
                case Expr.Unary unary:
                    Check(unary.Right);
                    break;
                case Expr.Comma comma:
                    Check(comma.Right);
                    break;
                case Expr.Assign assignment:
                    Check(assignment.Value);
                    break;
                case Expr.Call call:
                    foreach (var producer in Producers(call.Callee).Values)
                    {
                        if (producer.Owner is Expr.ArrowFunction { ExpressionBody: { } body }) Check(body);
                        else if (producer.Owner is Stmt.Function { Body: { } statements })
                            foreach (var result in ForwardedReturnValueAnalyzer.ReturnValues(statements)) Check(result);
                    }
                    break;
                case Expr.Get member when _map.Get(member.Object) is TypeInfo.Record or TypeInfo.Interface or TypeInfo.Instance:
                    Preserve(member);
                    break;
                case Expr.GetIndex read when _map.Get(read.Object) is TypeInfo.Array or TypeInfo.Tuple
                    or TypeInfo.Record or TypeInfo.Interface or TypeInfo.Instance:
                    if (read.Object is Expr.Variable receiver && _map.GetValueBinding(receiver.Name) is { } owner &&
                        !escaped.Contains(owner) && _map.GetConstInitializer(receiver.Name) is Expr.ArrayLiteral literal &&
                        literal.HoleIndices is not { Count: > 0 } && literal.Elements.All(e => e is Expr.Literal { Value: double }) &&
                        (read.Index is Expr.Literal { Value: double n } && n >= 0 && n < literal.Elements.Count && n == Math.Truncate(n)
                         || _boundedReads.TryGetValue(read, out var index) && !_writtenIndices.Contains(index)))
                        break;
                    Preserve(read);
                    break;
            }
        }

        void Preserve(Expr read)
        {
            MarkDynamicNumericArgument(read);
            foreach (var expression in EquivalentExpressions(read))
                _map.MarkUndefinedReachableReturn(expression);
        }
    }

    private partial class Inventory
    {
        private (BindingSymbol Index, BindingSymbol Array, Expr Increment)? _boundedLoop;

        protected override void VisitFor(Stmt.For loop)
        {
            var previous = _boundedLoop;
            if (collect && loop.Initializer is Stmt.Var { IsVar: false, Initializer: Expr.Literal { Value: 0d } } counter &&
                loop.Condition is Expr.Binary { Operator.Type: TokenType.LESS, Left: Expr.Variable test,
                    Right: Expr.Get { Object: Expr.Variable array, Name.Lexeme: "length" } } &&
                loop.Increment is Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable step } &&
                Analysis._map.GetValueBinding(counter.Name) is { } index &&
                ReferenceEquals(index, Analysis._map.GetValueBinding(test.Name)) &&
                ReferenceEquals(index, Analysis._map.GetValueBinding(step.Name)) &&
                Analysis._map.GetValueBinding(array.Name) is { } owner)
                _boundedLoop = (index, owner, loop.Increment);
            base.VisitFor(loop);
            _boundedLoop = previous;
        }

        private void RecordWrite(Token name)
        {
            if (collect && Analysis._map.GetValueBinding(name) is { } binding)
                Analysis._writtenIndices.Add(binding);
        }

        protected override void VisitCompoundAssign(Expr.CompoundAssign expression)
        {
            RecordWrite(expression.Name);
            base.VisitCompoundAssign(expression);
        }

        protected override void VisitForOf(Stmt.ForOf statement)
        {
            RecordWrite(statement.Variable);
            if (collect && Analysis._map.GetValueBinding(statement.Variable) is { } binding)
                Analysis._iterationBindings.Add(binding);
            base.VisitForOf(statement);
        }

        protected override void VisitForIn(Stmt.ForIn statement)
        {
            RecordWrite(statement.Variable);
            base.VisitForIn(statement);
        }

        protected override void VisitDelete(Expr.Delete expression)
        {
            base.VisitDelete(expression);
            RejectMutatedReceiver(expression.Operand);
        }

        private void RejectMutatedReceiver(Expr operand)
        {
            if (!collect) return;
            switch (ExpressionUnwrapper.Unwrap(operand))
            {
                case Expr.Get member: Analysis._arrayReadReceivers.Remove(member.Object); break;
                case Expr.GetIndex read: Analysis._arrayReadReceivers.Remove(read.Object); break;
            }
        }
    }
}
