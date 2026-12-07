using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Proves shared numeric display-class fields independently of iterator protocol
/// stability. These are live function-owned cells, not per-iteration snapshots.
/// </summary>
internal static class StableNumericFunctionCaptureAnalyzer
{
    internal static void MarkCaptures(
        Expr.ArrowFunction next,
        object? owner,
        ClosureAnalyzer closures,
        TypeMap typeMap,
        bool isClassConstructor = false)
    {
        if (owner is not Stmt.Function source || source.Body is null || source.IsAsync || source.IsGenerator ||
            next.IsAsync || next.IsGenerator)
            return;

        int iteratorDeclaration = source.Body.FindIndex(statement => statement switch
        {
            Stmt.Var { Initializer: Expr.ObjectLiteral literal } =>
                literal.Properties.Any(property => ReferenceEquals(property.Value, next)),
            Stmt.Const { Initializer: Expr.ObjectLiteral literal } =>
                literal.Properties.Any(property => ReferenceEquals(property.Value, next)),
            _ => false
        });
        if (iteratorDeclaration < 0)
            return;

        foreach (string name in closures.GetCaptures(next))
        {
            // Guest constructor parameters retain supplied null/undefined in
            // object slots; their annotations cannot prove a numeric capture.
            if (isClassConstructor && source.Parameters.Any(parameter => parameter.Name.Lexeme == name))
                continue;
            if (!ReferenceEquals(closures.GetCaptureSource(next, name), source) ||
                IsCapturedByAnotherCallable(source.Body, next, name, closures) ||
                HasAmbiguousBinding(source, name) ||
                StableNumericBinding(source, name, iteratorDeclaration, typeMap) is not { } declaration)
                continue;

            typeMap.MarkStableNumericFunctionCaptureField(source, declaration);
        }
    }

    private static Token? StableNumericBinding(
        Stmt.Function source,
        string name,
        int iteratorDeclaration,
        TypeMap typeMap)
    {
        Token? initialized = source.Parameters.FirstOrDefault(parameter =>
            parameter.Name.Lexeme == name && parameter.Type == "number" &&
            !parameter.IsOptional && !parameter.IsRest &&
            !typeMap.IsUndefinedReachableNumericParam(parameter))?.Name;

        if (initialized is null)
        {
            var earlyUses = new BeforeInitializationVisitor(name);
            for (int index = 0; index < iteratorDeclaration && initialized is null; index++)
            {
                var statement = source.Body![index];
                // Include the initializer itself. A lexical binding can still
                // hold the TDZ sentinel until its initializer has returned.
                earlyUses.Visit(statement);
                if (earlyUses.Observed) return null;
                initialized = statement switch
                {
                    Stmt.Var declaration when declaration.Name.Lexeme == name &&
                        declaration.TypeAnnotation == "number" &&
                        declaration.Initializer is not null &&
                        !typeMap.IsUndefinedReachableNumericLocal(declaration) &&
                        !typeMap.IsUndefinedReachableNumericLocal(declaration.Initializer) &&
                        IsNumber(typeMap.Get(declaration.Initializer)) => declaration.Name,
                    Stmt.Const declaration when declaration.Name.Lexeme == name &&
                        declaration.TypeAnnotation == "number" &&
                        !typeMap.IsUndefinedReachableNumericLocal(declaration.Initializer) &&
                        IsNumber(typeMap.Get(declaration.Initializer)) => declaration.Name,
                    _ => initialized
                };
            }
        }

        if (initialized is null || typeMap.IsRawNumericStorage(initialized) ||
            typeMap.IsAssertedAssignmentStorage(initialized))
            return null;

        var writes = new NumericWriteVisitor(name, typeMap);
        foreach (var statement in source.Body!)
            writes.Visit(statement);
        return writes.Valid ? initialized : null;
    }

    private sealed class BeforeInitializationVisitor(string name) : VariableWriteVisitor
    {
        public bool Observed { get; private set; }

        protected override void VisitVariable(Expr.Variable variable) =>
            Observed |= variable.Name.Lexeme == name;

        protected override void OnVariableWrite(Token target) =>
            Observed |= target.Lexeme == name;
    }

    private static bool IsCapturedByAnotherCallable(
        IEnumerable<Stmt> body,
        Expr.ArrowFunction next,
        string name,
        ClosureAnalyzer closures)
    {
        var visitor = new OtherCaptureVisitor(next, name, closures);
        foreach (var statement in body)
            visitor.Visit(statement);
        return visitor.Found;
    }

    internal static bool IsNumber(TypeInfo? type) => type is
        TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral;

    internal sealed class NumericWriteVisitor(
        string name,
        TypeMap typeMap,
        Expr.Assign? allowedUnknownAssignment = null) : AstVisitorBase
    {
        public bool Valid { get; private set; } = true;

        protected override void VisitAssign(Expr.Assign expression)
        {
            if (expression.Name.Lexeme == name &&
                !ReferenceEquals(expression, allowedUnknownAssignment) &&
                !IsNumber(typeMap.Get(expression.Value)))
                Valid = false;
            base.VisitAssign(expression);
        }

        protected override void VisitCompoundAssign(Expr.CompoundAssign expression)
        {
            if (expression.Name.Lexeme == name &&
                (expression.Operator.Type is not (TokenType.PLUS_EQUAL or TokenType.MINUS_EQUAL or
                    TokenType.STAR_EQUAL or TokenType.SLASH_EQUAL or TokenType.PERCENT_EQUAL) ||
                 !IsNumber(typeMap.Get(expression.Value))))
                Valid = false;
            base.VisitCompoundAssign(expression);
        }

        protected override void VisitLogicalAssign(Expr.LogicalAssign expression)
        {
            if (expression.Name.Lexeme == name)
                Valid = false;
            base.VisitLogicalAssign(expression);
        }

        protected override void VisitForOf(Stmt.ForOf statement)
        {
            if (statement.Variable.Lexeme == name)
                Valid = false;
            base.VisitForOf(statement);
        }

        protected override void VisitForIn(Stmt.ForIn statement)
        {
            if (statement.Variable.Lexeme == name)
                Valid = false;
            base.VisitForIn(statement);
        }
    }

    private sealed class OtherCaptureVisitor(
        Expr.ArrowFunction next, string name, ClosureAnalyzer closures) : AstVisitorBase
    {
        public bool Found { get; private set; }

        protected override void VisitFunction(Stmt.Function statement)
        {
            if (closures.GetCaptures(statement).Contains(name))
                Found = true;
            base.VisitFunction(statement);
        }

        protected override void VisitArrowFunction(Expr.ArrowFunction expression)
        {
            if (!ReferenceEquals(expression, next) &&
                closures.GetCaptures(expression).Contains(name))
                Found = true;
            base.VisitArrowFunction(expression);
        }
    }

    public static void Analyze(List<Stmt> program, TypeMap? typeMap, ClosureAnalyzer? closures)
    {
        if (typeMap is null || closures is null) return;
        var visitor = new FunctionVisitor();
        foreach (var statement in program) visitor.Visit(statement);
        if (visitor.HasEval) return;
        foreach (var function in visitor.Functions)
        {
            if (function.Body is null || function.IsAsync || function.IsGenerator) continue;
            foreach (var statement in function.Body)
            {
                Expr.ObjectLiteral? literal = statement switch
                {
                    Stmt.Var { Initializer: Expr.ObjectLiteral value } => value,
                    Stmt.Const { Initializer: Expr.ObjectLiteral value } => value,
                    _ => null
                };
                if (literal is null) continue;
                foreach (var property in literal.Properties)
                    if (property.Value is Expr.ArrowFunction method)
                        MarkCaptures(
                            method, function, closures, typeMap, visitor.Constructors.Contains(function));
            }
        }
    }

    internal static bool HasAmbiguousBinding(Stmt.Function source, string name)
    {
        var visitor = new BindingVisitor(name);
        visitor.Count = source.Parameters.Count(parameter => parameter.Name.Lexeme == name);
        foreach (var statement in source.Body!) visitor.Visit(statement);
        return visitor.Count != 1;
    }

    private sealed class FunctionVisitor : AstVisitorBase
    {
        public List<Stmt.Function> Functions { get; } = [];
        public HashSet<Stmt.Function> Constructors { get; } = new(ReferenceEqualityComparer.Instance);
        public bool HasEval { get; private set; }
        protected override void VisitClass(Stmt.Class statement)
        {
            RecordConstructors(statement.Methods);
            base.VisitClass(statement);
        }
        protected override void VisitClassExpr(Expr.ClassExpr expression)
        {
            RecordConstructors(expression.Methods);
            base.VisitClassExpr(expression);
        }
        private void RecordConstructors(IEnumerable<Stmt.Function> methods)
        {
            foreach (var method in methods)
                if (!method.IsStatic && method.Name.Lexeme == "constructor" && method.Body != null)
                    Constructors.Add(method);
        }
        protected override void VisitFunction(Stmt.Function statement)
        {
            Functions.Add(statement);
            base.VisitFunction(statement);
        }
        protected override void VisitCall(Expr.Call expression)
        {
            if (expression.Callee is Expr.Variable { Name.Lexeme: "eval" }) HasEval = true;
            base.VisitCall(expression);
        }
    }

    private sealed class BindingVisitor(string name) : AstVisitorBase
    {
        public int Count { get; set; }
        protected override void VisitTryCatch(Stmt.TryCatch statement)
        {
            if (statement.CatchParam?.Lexeme == name) Count++;
            base.VisitTryCatch(statement);
        }
        protected override void VisitClass(Stmt.Class statement)
        {
            if (statement.Name.Lexeme == name) Count++;
            base.VisitClass(statement);
        }
        protected override void VisitVar(Stmt.Var statement)
        {
            if (statement.Name.Lexeme == name) Count++;
            base.VisitVar(statement);
        }
        protected override void VisitConst(Stmt.Const statement)
        {
            if (statement.Name.Lexeme == name) Count++;
            base.VisitConst(statement);
        }
        protected override void VisitArrowFunction(Expr.ArrowFunction expression)
        {
            Count += expression.Parameters.Count(parameter => parameter.Name.Lexeme == name);
            base.VisitArrowFunction(expression);
        }
        protected override void VisitFunction(Stmt.Function statement)
        {
            if (statement.Name.Lexeme == name) Count++;
            Count += statement.Parameters.Count(parameter => parameter.Name.Lexeme == name);
            base.VisitFunction(statement);
        }
    }
}
