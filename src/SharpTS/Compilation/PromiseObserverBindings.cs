using System.Reflection.Emit;
using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

internal sealed partial class PromiseObserverBindings
{
    internal Dictionary<Stmt.Function, MethodBuilder> Methods { get; } = new(ReferenceEqualityComparer.Instance);
    internal Dictionary<MethodBuilder, FieldBuilder> CachedMethods { get; } = [];
    internal Dictionary<BindingSymbol, List<BindingSymbol>> Arguments { get; } = [];
    internal Dictionary<BindingSymbol, (Expr.ArrowFunction Arrow, int Length)> Histories { get; } = [];
    private bool _registeredArguments;

    // Visible callers provide candidates only. Even a single candidate
    // still requires a runtime check against the actual callback.
    internal void RegisterArguments(TypeMap types, RawCallStorageAnalysis storage)
    {
        if (_registeredArguments) return;
        _registeredArguments = true;
        HashSet<BindingSymbol> locals = [];
        foreach (var module in storage.Modules) AddLocals(module);
        foreach (var function in storage.Functions)
            if (function.Body != null) AddLocals(function.Body);

        void AddLocals(IReadOnlyList<Stmt> statements)
        {
            foreach (var stmt in statements)
                if (stmt is Stmt.Var { IsVar: false, IsDeclare: false, IsSourceConst: false } local &&
                    types.GetValueBinding(local.Name) is { } variable)
                    locals.Add(variable);
        }

        foreach (var call in storage.Calls)
        {
            if (storage.DirectTarget(call) is not Stmt.Function target) continue;
            for (int i = 0; i < Math.Min(call.Arguments.Count, target.Parameters.Count); i++)
            {
                if (call.Arguments[i] is not Expr.Variable arg || types.GetValueBinding(arg.Name) is not { } binding ||
                    types.GetValueBinding(target.Parameters[i].Name) is not { } parameter)
                    continue;
                if (!Arguments.TryGetValue(parameter, out var list)) Arguments[parameter] = list = [];
                if (list.Count < 8 && !list.Contains(binding)) list.Add(binding);
                var initializer = types.GetConstInitializer(binding);
                var factory = initializer is Expr.Call create ? storage.DirectTarget(create) as Stmt.Function : null;
                var arrow = initializer as Expr.ArrowFunction ??
                    (factory?.Body is [.., Stmt.Return { Value: Expr.ArrowFunction result }] ? result : null);
                if (arrow != null && HistoryLength(arrow, factory, types, locals) is int length)
                    Histories[binding] = (arrow, length);
            }
        }
    }

    // A chain of lexical copies (a = b, b = c, c = argument) retains
    // exactly the last k inputs. A conditional write-only output depending
    // on that history stabilizes after one more complete period. No read
    // may depend on a conditional output, a call or an unknown binding.
    private static int? HistoryLength(Expr.ArrowFunction arrow, Stmt.Function? factory,
        TypeMap types, HashSet<BindingSymbol> locals)
    {
        if (arrow is not { IsAsync: false, IsGenerator: false, HasOwnThis: false, TypeParams: null or { Count: 0 },
                Parameters: [{ IsRest: false, IsOptional: false, DefaultValue: null, HasBindingExpressions: false,
                    DestructuredProperties: null } arg], BlockBody: { Count: > 0 } body } ||
            types.GetValueBinding(arg.Name) is not { } parameter)
            return null;

        // A pure identity test can throw only on the first occurrence of
        // an input. The throw expression runs inside the original closure.
        if (body is [Stmt.If { ThenBranch: Stmt.Throw or Stmt.Block { Statements: [Stmt.Throw] },
                ElseBranch: null } check] && Pure(check.Condition)) return 1;

        HashSet<BindingSymbol> history = [];
        HashSet<BindingSymbol> conditions = [];
        HashSet<BindingSymbol> outputs = [];
        BindingSymbol? expected = null;
        foreach (var statement in body)
        {
            bool conditional = statement is Stmt.If;
            var step = statement;
            if (conditional)
            {
                if (step is not Stmt.If { Condition: Expr.Binary { Left: Expr.Variable left, Right: Expr.Variable right,
                        Operator.Type: TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL },
                        ElseBranch: null } branch || !types.IsConstBinding(right.Name) ||
                    types.GetValueBinding(left.Name) is not { } test)
                    return null;
                conditions.Add(test);
                step = branch.ThenBranch;
            }
            if (step is not Stmt.Expression { Expr: Expr.Assign { IsLexicalInitialization: false,
                    IsVarRedeclaration: false, Value: Expr.Variable value } save } ||
                types.GetValueBinding(save.Name) is not { } output || !locals.Contains(output) ||
                types.IsConstBinding(save.Name) || types.GetValueBinding(value.Name) is not { } input)
                return null;
            if (conditional)
            {
                if (input != parameter) return null;
                outputs.Add(output);
                continue;
            }
            if (!history.Add(output) || expected != null && expected != output) return null;
            expected = input;
        }
        if (expected != parameter || history.Overlaps(outputs) || !conditions.IsSubsetOf(history)) return null;
        return history.Count + (outputs.Count != 0 ? 1 : 0);

        bool Pure(Expr expression) => ExpressionUnwrapper.Unwrap(expression) switch
        {
            Expr.Logical { Operator.Type: TokenType.AND_AND or TokenType.OR_OR } test =>
                Pure(test.Left) && Pure(test.Right),
            Expr.Binary { Left: Expr.Variable left, Right: Expr.Variable right,
                Operator.Type: TokenType.EQUAL_EQUAL_EQUAL or TokenType.BANG_EQUAL_EQUAL } =>
                types.GetValueBinding(left.Name) == parameter && types.GetValueBinding(right.Name) is { } binding &&
                factory?.Parameters.Exists(p => types.GetValueBinding(p.Name) == binding) == true,
            _ => false
        };
    }
}
