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
        var single = loop.Body is Stmt.Block { Statements: [var only] } ? only : loop.Body;
        if (single is not Stmt.Expression { Expr: Expr.Assign
            { IsVarRedeclaration: false, IsLexicalInitialization: false } update } ||
            update.Name.Lexeme == name || update.Name.Lexeme == bound.Name.Lexeme)
            return null;
        var value = update.Value is Expr.Binary
            { Operator.Type: TokenType.PLUS, Left: Expr.Variable left } sum && left.Name.Lexeme == update.Name.Lexeme
            ? sum.Right : update.Value;
        if (value is not Expr.Await { Expression: var operand } ||
            !(Independent(operand) ||
                operand is Expr.Variable read && types.GetValueBinding(read.Name) == binding ||
                operand is Expr.Call { Arguments: [Expr.Variable argument] } call &&
                SafeCall(call) && types.GetValueBinding(argument.Name) == binding))
            return null;

        return new Dictionary<string, Type> { [name] = _types.Double };

        bool Independent(Expr? expression) => expression switch
        {
            null or Expr.Literal => true,
            Expr.Variable variable => variable.Name.Lexeme != name,
            Expr.Call call => SafeCall(call) && call.Arguments.TrueForAll(arg => arg is Expr.Literal),
            _ => false
        };

        bool SafeCall(Expr.Call call) => !call.Optional && call.PreparedEvalStatements == null &&
            !call.IsCapturedIntrinsicEval && call.Callee switch
            {
                Expr.Variable callee => callee.Name.Lexeme != name && callee.Name.Lexeme != "eval",
                Expr.Get { Optional: false, Object: Expr.Variable receiver } => receiver.Name.Lexeme != name,
                _ => false
            };
    }
}
