using SharpTS.Parsing;

namespace SharpTS.Compilation;

public partial class ILCompiler
{
    // Keep a private induction variable in a double field across explicit awaits.
    // The async stub still accepts raw values, including a non-Number bound.
    private IReadOnlyDictionary<string, Type>? GetAsyncCounterFieldTypes(
        Stmt.Function function, AsyncStateAnalyzer.AsyncFunctionAnalysis analysis)
    {
        if (EmitDebugSymbols || _typeMap is not { } types || _features is not { UsesWithEnvironment: false } ||
            _staticDirectEvalStatements.Count != 0 || function.Body is not { } body ||
            analysis.AwaitPointCount != 1 || analysis.HasTryCatch || analysis.AsyncArrows.Count != 0 ||
            analysis.BlockScopeRenames is { Count: > 0 } ||
            function.Parameters.Exists(p => p.HasBindingExpressions || p.DefaultValue != null))
            return null;

        if (body.Find(s => s is Stmt.For) is not Stmt.For
            {
                Initializer: Stmt.Var { IsVar: false, IsSourceConst: false, IsDeclare: false,
                    TypeAnnotation: null or "number", Initializer: Expr.Literal { Value: 0d } } declaration,
                Condition: Expr.Binary { Operator.Type: TokenType.LESS,
                    Left: Expr.Variable index, Right: Expr.Variable bound },
                Increment: Expr.PostfixIncrement { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable step }
            } loop)
            return null;

        var name = declaration.Name.Lexeme;
        var closures = _closures.Analyzer;
        if (name == "arguments" || !analysis.HoistedLocals.Contains(name) || analysis.HoistedParameters.Contains(name) ||
            !analysis.HoistedParameters.Contains(bound.Name.Lexeme) ||
            types.GetValueBinding(declaration.Name) is not { } binding ||
            types.GetValueBinding(index.Name) != binding || types.GetValueBinding(step.Name) != binding ||
            !closures.IsUncapturedFunctionBinding(index, binding, types) ||
            closures.IsLoopBodyCellDeclaration(declaration.Name) || closures.GetForLoopCells(loop).Count != 0 ||
            types.GetValueBinding(bound.Name) is not { } parameter ||
            !closures.IsUncapturedFunctionBinding(bound, parameter, types, requireParameter: true))
            return null;

        // Fields are keyed by storage name. Sibling blocks, another loop or an
        // out-of-scope read of a same-named outer binding could share that key.
        string? counter = null;
        foreach (var statement in body)
        {
            if (ReferenceEquals(statement, loop)) continue;
            if (!(statement switch
            {
                Stmt.Var variable => variable.Name.Lexeme != name && Independent(variable.Initializer),
                Stmt.Const constant => constant.Name.Lexeme != name && Independent(constant.Initializer),
                Stmt.Return result => Independent(result.Value),
                _ => false
            })) return null;
        }

        // Only a value may cross the call boundary. No assignment, closure,
        // eval or second update can change the binding during suspension.
        var single = SingleStatement(loop.Body);
        Expr value;
        if (single is Stmt.If { ElseBranch: null } test)
        {
            // A conditional tally stays numeric when its only write after
            // initialization is ++. Keep the test and await in the normal emitter.
            if (body is not [Stmt.Var { IsVar: false, IsSourceConst: false, IsDeclare: false,
                    TypeAnnotation: null or "number", Initializer: Expr.Literal { Value: double } } local,
                    Stmt.For, Stmt.Return { Value: Expr.Variable result }] ||
                SingleStatement(test.ThenBranch) is not Stmt.Expression { Expr: Expr.PostfixIncrement
                    { Operator.Type: TokenType.PLUS_PLUS, Operand: Expr.Variable target } } ||
                types.GetValueBinding(local.Name) is not { } tally ||
                types.GetValueBinding(target.Name) != tally || types.GetValueBinding(result.Name) != tally ||
                !closures.IsUncapturedFunctionBinding(target, tally, types))
                return null;
            counter = local.Name.Lexeme;
            if (counter == "arguments" || counter == name || !analysis.HoistedLocals.Contains(counter) ||
                analysis.HoistedParameters.Contains(counter))
                return null;

            value = test.Condition switch
            {
                Expr.Binary { Right: Expr.Literal } comparison => comparison.Left,
                Expr.Binary { Left: Expr.Literal } comparison => comparison.Right,
                _ => test.Condition
            };
            while (value is Expr.Grouping group) value = group.Expression;
        }
        else
        {
            if (single is not Stmt.Expression { Expr: var update }) return null;
            Token target;
            if (AsyncMoveNextEmitter.MatchAwaitSumUpdate(update) is { } sum)
                (target, value) = (sum.Target, sum.Operand);
            else if (update is Expr.Assign { IsVarRedeclaration: false, IsLexicalInitialization: false } assignment)
                (target, value) = (assignment.Name, assignment.Value);
            else return null;
            if (target.Lexeme == name || target.Lexeme == bound.Name.Lexeme) return null;
        }
        if (value is not Expr.Await { Expression: var operand } ||
            !(Independent(operand) ||
                operand is Expr.Variable read && types.GetValueBinding(read.Name) == binding ||
                operand is Expr.Call { Arguments: [Expr.Variable argument] } call &&
                SafeCall(call) && types.GetValueBinding(argument.Name) == binding))
            return null;

        var fields = new Dictionary<string, Type> { [name] = _types.Double };
        if (counter != null) fields.Add(counter, _types.Double);
        return fields;

        static Stmt SingleStatement(Stmt body) => body is Stmt.Block { Statements: [var only] } ? only : body;

        bool Independent(Expr? expression) => expression switch
        {
            null or Expr.Literal => true,
            Expr.Variable variable => variable.Name.Lexeme != name && variable.Name.Lexeme != counter,
            Expr.Get { Optional: false, Object: Expr.Variable receiver } => Independent(receiver),
            Expr.Get { Optional: false, Object: Expr.This } => true,
            Expr.Call call => SafeCall(call) && call.Arguments.TrueForAll(arg => arg is Expr.Literal),
            _ => false
        };

        bool SafeCall(Expr.Call call) => !call.Optional && call.PreparedEvalStatements == null &&
            !call.IsCapturedIntrinsicEval && call.Callee switch
            {
                Expr.Variable callee => callee.Name.Lexeme != "eval" && Independent(callee),
                Expr.Get { Optional: false, Object: Expr.Variable receiver } => Independent(receiver),
                _ => false
            };
    }
}
