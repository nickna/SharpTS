using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed partial class RawCallStorageAnalysis
{
    // An asserted boolean can still be any guest value. Decide this before
    // defining either a public CLR signature or a suspension-free async core.
    private bool SeedDynamicBooleanArguments(Func<Expr, Evidence, bool> passesRawValue)
    {
        if (!_sourceParameters.Any(IsBooleanParameter)) return false;
        bool changed = false;
        foreach (var flow in _flows)
            if (IsBooleanDestination(_map.GetDeclaredValueType(flow.Target)) && !Proven(flow.Value))
                changed |= MarkRawFlow(flow.Target, flow.Declaration, true, false, false);

        foreach (var site in _argumentSites)
        {
            if (site.Callee is null) continue;
            var producers = Producers(site.Callee);
            foreach (var target in producers.Values)
                for (int i = 0; i < target.Parameters.Count; i++)
                {
                    var parameter = target.Parameters[i];
                    if (IsBooleanParameter(parameter) && UnsafeArgument(i))
                        changed |= MarkRawFlow(parameter.Name, parameter, true, false, false);
                }

            // An indirect reference (e.g. a method stored on an object) may
            // be only one branch of an alias. Keep its unknown destinations
            // even when the other branch resolves to a known declaration.
            if (!producers.Unknown || DirectCallable(site.Callee) is not null) continue;
            bool possible = _map.Get(site.Callee) switch
            {
                // A callback accepting any can also hold a boolean declaration.
                TypeInfo.Function signature => signature.ParamTypes
                    .Where((type, index) => (IsBooleanDestination(type)
                        || type is TypeInfo.Any or TypeInfo.Unknown or TypeInfo.Inferred)
                        && UnsafeArgument(index)).Any(),
                TypeInfo.Any or TypeInfo.Unknown or TypeInfo.Inferred =>
                    site.Arguments.Any(argument => !Proven(argument)),
                _ => false
            };
            if (possible)
                foreach (var parameter in _sourceParameters)
                    if (!_directParameters.Contains(parameter) && IsBooleanParameter(parameter))
                        changed |= MarkRawFlow(parameter.Name, parameter, true, false, false);

            bool UnsafeArgument(int index) =>
                site.Arguments.Take(index + 1).Any(argument => argument is Expr.Spread)
                || index >= site.Arguments.Count || !Proven(site.Arguments[index]);
        }
        return changed;

        bool Proven(Expr expression) =>
            HasBooleanSource(expression) && !passesRawValue(expression, Evidence.Any);

        // These operators return one of their operands unchanged. Check each
        // possible result so a nested property read cannot hide behind the
        // checked boolean type of the whole expression.
        bool HasBooleanSource(Expr expression)
        {
            var actual = ExpressionUnwrapper.Unwrap(expression);
            if (!IsBooleanDestination(_map.Get(actual)) || _map.IsRawNumericResult(actual)) return false;
            return actual switch
            {
                Expr.Get or Expr.GetIndex or Expr.Await => false,
                Expr.Ternary conditional => HasBooleanSource(conditional.ThenBranch) && HasBooleanSource(conditional.ElseBranch),
                Expr.Logical logical => HasBooleanSource(logical.Left) && HasBooleanSource(logical.Right),
                Expr.NullishCoalescing coalesce => HasBooleanSource(coalesce.Left) && HasBooleanSource(coalesce.Right),
                Expr.Comma comma => HasBooleanSource(comma.Right),
                Expr.Assign assignment => HasBooleanSource(assignment.Value),
                Expr.Set assignment => HasBooleanSource(assignment.Value),
                Expr.SetIndex assignment => HasBooleanSource(assignment.Value),
                Expr.SetPrivate assignment => HasBooleanSource(assignment.Value),
                Expr.SetSuper assignment => HasBooleanSource(assignment.Value),
                Expr.LogicalAssign assignment => HasBooleanSource(assignment.Value),
                // A short-circuiting property assignment may retain the old property value.
                Expr.LogicalSet or Expr.LogicalSetIndex or Expr.LogicalSetPrivate => false,
                _ => true
            };
        }

        bool IsBooleanParameter(Stmt.Parameter parameter) =>
            IsBooleanDestination(_sourceParameterTypes.GetValueOrDefault(parameter)
                ?? _map.GetDeclaredValueType(parameter.Name));

        static bool IsBooleanDestination(TypeInfo? type) =>
            type is TypeInfo.Primitive { Type: TokenType.TYPE_BOOLEAN } or TypeInfo.BooleanLiteral;
    }
}
