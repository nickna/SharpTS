using SharpTS.Compilation.Emitters;
using SharpTS.Parsing;
using SharpTS.Parsing.Visitors;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Proves the narrow ordinary-object iterator shape used by the direct for-of path.
/// The binding may only feed for-of, the iterator method must return its receiver,
/// and every next return must be the same compact numeric result record.
/// </summary>
internal static class StableCustomIteratorAnalyzer
{
    public static void Analyze(
        List<Stmt> program,
        TypeMap? typeMap,
        ClosureAnalyzer? closures,
        RuntimeFeatureSet? features)
    {
        if (typeMap is null || features is null || features.UsesWithEnvironment ||
            features.UsesDynamicPropertyDescriptors ||
            features.UsesClassPrototypeMutation)
            return;

        var visitor = new CandidateVisitor(typeMap, features, verifyResultStorage: closures is not null);
        foreach (var statement in program)
            visitor.Visit(statement);
        if (visitor.ContainsDirectEval)
            return;

        foreach (var (key, candidate) in visitor.Candidates)
        {
            if (visitor.Disqualified.Contains(key) ||
                visitor.DeclarationCounts.GetValueOrDefault(key) != 1 ||
                closures?.IsVariableCaptured(key.Name) == true ||
                !visitor.Loops.TryGetValue(key, out var loops))
                continue;

            foreach (var loop in loops)
            {
                if (!loop.IsAsync && loop.Variable.Lexeme != key.Name &&
                    loop.Iterable is Expr.Variable receiver &&
                    ReferenceEquals(typeMap.GetValueBinding(receiver.Name), candidate.Binding))
                {
                    features.CompactObjectRecordStableIteratorShapes.Add(
                        candidate.Info.ResultFingerprint);
                    // The pre-runtime pass has no closure information and is
                    // intentionally feature-only. Persist eligibility hints only
                    // after the closure pass re-proves non-capture/non-escape.
                    if (closures is not null)
                    {
                        typeMap.MarkStableCustomIterator(loop, candidate.Info);
                        MarkStableNumericAccumulator(loop, candidate.Owner, typeMap);
                    }
                }
            }

        }
    }

    private static void MarkStableNumericAccumulator(
        Stmt.ForOf loop, object? owner, TypeMap typeMap)
    {
        if (owner is not Stmt.Function { IsAsync: false, Body: { } body } ||
            loop.Body is not Stmt.Expression
            {
                Expr: Expr.Assign assignment and
                {
                    Name: var accumulatorName,
                    Value: Expr.Binary
                    {
                        Operator.Type: TokenType.PLUS,
                        Left: Expr.Variable left,
                        Right: Expr.Variable right
                    }
                }
            } ||
            left.Name.Lexeme != accumulatorName.Lexeme ||
            right.Name.Lexeme != loop.Variable.Lexeme)
            return;

        int loopIndex = body.FindIndex(statement => ReferenceEquals(statement, loop));
        if (loopIndex < 0)
            return;

        var writes = new StableNumericFunctionCaptureAnalyzer.NumericWriteVisitor(
            accumulatorName.Lexeme, typeMap, assignment);
        foreach (var statement in body)
            writes.Visit(statement);
        if (!writes.Valid)
            return;

        for (int index = 0; index < loopIndex; index++)
        {
            Token? declarationName = body[index] switch
            {
                Stmt.Var declaration when declaration.Name.Lexeme == accumulatorName.Lexeme &&
                    declaration.TypeAnnotation == "number" &&
                    declaration.Initializer is not null &&
                    StableNumericFunctionCaptureAnalyzer.IsNumber(typeMap.Get(declaration.Initializer)) => declaration.Name,
                Stmt.Const declaration when declaration.Name.Lexeme == accumulatorName.Lexeme &&
                    declaration.TypeAnnotation == "number" &&
                    StableNumericFunctionCaptureAnalyzer.IsNumber(typeMap.Get(declaration.Initializer)) => declaration.Name,
                _ => null
            };
            if (declarationName is not null)
            {
                if (typeMap.IsRawCallStorage(declarationName) || typeMap.IsRawNumericStorage(declarationName)) return;
                typeMap.MarkStableCustomIteratorNumericAccumulator(declarationName);
                return;
            }
        }
    }

    private sealed class CandidateVisitor(
        TypeMap typeMap, RuntimeFeatureSet features, bool verifyResultStorage) : AstVisitorBase
    {
        private int _scope;
        private int _nextScope;

        public Dictionary<(int Scope, string Name), Candidate> Candidates { get; } = [];
        public HashSet<(int Scope, string Name)> Disqualified { get; } = [];
        public Dictionary<(int Scope, string Name), int> DeclarationCounts { get; } = [];
        public Dictionary<(int Scope, string Name), List<Stmt.ForOf>> Loops { get; } = [];
        public bool ContainsDirectEval { get; private set; }

        private object? _currentCallable;

        protected override void VisitFunction(Stmt.Function statement) =>
            InCallableScope(statement, () => base.VisitFunction(statement));

        protected override void VisitArrowFunction(Expr.ArrowFunction expression) =>
            InCallableScope(expression, () => base.VisitArrowFunction(expression));

        private void InCallableScope(object callable, Action visit)
        {
            int saved = _scope;
            object? savedCallable = _currentCallable;
            _scope = ++_nextScope;
            _currentCallable = callable;
            visit();
            _scope = saved;
            _currentCallable = savedCallable;
        }

        protected override void VisitVar(Stmt.Var statement) =>
            HandleDeclaration(statement.Name, statement.Initializer);

        protected override void VisitConst(Stmt.Const statement) =>
            HandleDeclaration(statement.Name, statement.Initializer);

        private void HandleDeclaration(Token name, Expr? initializer)
        {
            var key = (_scope, name.Lexeme);
            DeclarationCounts[key] = DeclarationCounts.GetValueOrDefault(key) + 1;
            if (initializer is Expr.ObjectLiteral literal && typeMap.GetValueBinding(name) is { } binding &&
                TryAnalyzeLiteral(literal, typeMap, features, CanStoreValueAsDouble, out var info))
                Candidates[key] = new Candidate(info, _currentCallable, binding);
            if (initializer is not null)
                Visit(initializer);
        }

        private bool CanStoreValueAsDouble(Expr expression)
        {
            if (!verifyResultStorage) return true;
            // The annotation on an iterator result does not convert its value.
            // Follow const snapshots back to a number literal or a live double
            // capture. Let the generic protocol carry every other guest value.
            HashSet<Expr>? visited = null;
            while (true)
            {
                expression = ExpressionUnwrapper.Unwrap(expression);
                if (expression is Expr.Literal { Value: double }) return true;
                if (expression is not Expr.Variable variable || typeMap.IsRawNumericStorage(variable.Name)
                    || typeMap.IsAssertedAssignmentStorage(variable.Name)) return false;
                if (typeMap.IsStableNumericCaptureBinding(variable.Name)) return true;
                if (typeMap.GetConstInitializer(variable.Name) is not { } initializer) return false;
                visited ??= new(ReferenceEqualityComparer.Instance);
                if (!visited.Add(initializer)) return false;
                expression = initializer;
            }
        }

        protected override void VisitForOf(Stmt.ForOf statement)
        {
            if (statement.Iterable is Expr.Variable receiver)
            {
                var key = (_scope, receiver.Name.Lexeme);
                if (!Loops.TryGetValue(key, out var loops))
                    Loops[key] = loops = [];
                loops.Add(statement);
                Visit(statement.Body);
                return;
            }
            base.VisitForOf(statement);
        }

        protected override void VisitCall(Expr.Call expression)
        {
            if (!expression.Optional &&
                expression.Callee is Expr.Variable { Name.Lexeme: "eval" })
                ContainsDirectEval = true;
            base.VisitCall(expression);
        }

        protected override void VisitVariable(Expr.Variable expression) =>
            Disqualified.Add((_scope, expression.Name.Lexeme));

        protected override void VisitAssign(Expr.Assign expression)
        {
            Disqualified.Add((_scope, expression.Name.Lexeme));
            base.VisitAssign(expression);
        }

        protected override void VisitCompoundAssign(Expr.CompoundAssign expression)
        {
            Disqualified.Add((_scope, expression.Name.Lexeme));
            base.VisitCompoundAssign(expression);
        }

        protected override void VisitLogicalAssign(Expr.LogicalAssign expression)
        {
            Disqualified.Add((_scope, expression.Name.Lexeme));
            base.VisitLogicalAssign(expression);
        }
    }

    private sealed record Candidate(StableCustomIteratorInfo Info, object? Owner, BindingSymbol Binding);

    private static bool TryAnalyzeLiteral(
        Expr.ObjectLiteral literal,
        TypeMap typeMap,
        RuntimeFeatureSet features,
        Func<Expr, bool> canStoreValueAsDouble,
        out StableCustomIteratorInfo info)
    {
        info = null!;
        Expr.ArrowFunction? iterator = null;
        Expr.ArrowFunction? next = null;
        foreach (var property in literal.Properties)
        {
            if (property.IsSpread || property.Kind is Expr.ObjectPropertyKind.Getter or Expr.ObjectPropertyKind.Setter)
                return false;
            if (property.Key is Expr.ComputedKey computed)
            {
                // Any other computed key might overwrite either method.
                if (iterator is not null || !IsSymbolIterator(computed.Expression, typeMap) ||
                    property.Value is not Expr.ArrowFunction method)
                    return false;
                iterator = method;
            }
            else if (HasStaticName(property.Key, "next"))
            {
                if (next is not null || property.Value is not Expr.ArrowFunction method)
                    return false;
                next = method;
            }
            else if (property.Kind == Expr.ObjectPropertyKind.Value && HasStaticName(property.Key, "__proto__"))
                return false;
        }

        if (iterator is null || next is null ||
            iterator.IsAsync || iterator.IsGenerator || iterator.Parameters.Count != 0 ||
            !iterator.HasOwnThis ||
            next.IsAsync || next.IsGenerator || next.Parameters.Count != 0 ||
            !ReturnsOnlyThis(iterator) ||
            !TryGetResultShape(next, typeMap, canStoreValueAsDouble, out var fingerprint,
                out int valueIndex, out int doneIndex) ||
            !features.CanAssumeCompactObjectRecordIsUnmaterialized(fingerprint))
            return false;

        info = new StableCustomIteratorInfo(
            iterator, next, fingerprint, valueIndex, doneIndex);
        return true;
    }

    // A lexical Symbol can supply an arbitrary key, including "next".
    private static bool IsSymbolIterator(Expr expression, TypeMap types) =>
        ExpressionUnwrapper.Unwrap(expression) is Expr.Get
        {
            Object: Expr.Variable { Name.Lexeme: "Symbol" } symbol,
            Name.Lexeme: "iterator", Optional: false
        } && (types.GetValueBinding(symbol.Name) is null ||
            types.GetValueBinding(symbol.Name) is { Declarations.Count: 0 } &&
            types.Get(symbol) is TypeInfo.Interface { Name: "SymbolConstructor" });

    private static bool ReturnsOnlyThis(Expr.ArrowFunction method)
    {
        if (method.ExpressionBody is Expr.This)
            return true;
        return method.BlockBody is [Stmt.Return { Value: Expr.This }];
    }

    private static bool TryGetResultShape(
        Expr.ArrowFunction next,
        TypeMap typeMap,
        Func<Expr, bool> canStoreValueAsDouble,
        out string fingerprint,
        out int valueIndex,
        out int doneIndex)
    {
        var returns = new ResultReturnVisitor();
        if (next.ExpressionBody is not null)
            returns.Add(next.ExpressionBody);
        else if (next.BlockBody is not null)
        {
            // A typed value-result ABI has no `undefined` representation. Require
            // an unconditional trailing result return so falling off the method
            // cannot change from a protocol TypeError into a default struct value.
            if (next.BlockBody.Count == 0 ||
                next.BlockBody[^1] is not Stmt.Return { Value: Expr.ObjectLiteral })
            {
                fingerprint = "";
                valueIndex = -1;
                doneIndex = -1;
                return false;
            }
            foreach (var statement in next.BlockBody)
                returns.Visit(statement);
        }

        fingerprint = "";
        valueIndex = -1;
        doneIndex = -1;
        if (!returns.Valid || returns.Values.Count == 0)
            return false;

        foreach (var value in returns.Values)
        {
            if (value is not Expr.ObjectLiteral { Properties: [var valueField, var doneField] } literal ||
                !IsDataField(valueField, "value") || !IsDataField(doneField, "done") ||
                !canStoreValueAsDouble(valueField.Value) ||
                !JsonSerializationShapeAnalyzer.TryAnalyze(
                    typeMap.Get(literal), out var analyzed) ||
                analyzed is not JsonSerializationShape.Record shape ||
                shape.Fields.Count != 2)
                return false;

            string current = JsonSerializationShapeAnalyzer.Fingerprint(shape);
            if (fingerprint.Length == 0)
            {
                fingerprint = current;
                for (int index = 0; index < shape.Fields.Count; index++)
                {
                    if (shape.Fields[index].Key == "value" &&
                        shape.Fields[index].Value is JsonSerializationShape.Number)
                        valueIndex = index;
                    if (shape.Fields[index].Key == "done" &&
                        shape.Fields[index].Value is JsonSerializationShape.Boolean)
                        doneIndex = index;
                }
            }
            else if (current != fingerprint)
            {
                return false;
            }
        }

        // The specialized return ABI evaluates value then done. Restrict the proof
        // to that source order so object-literal evaluation order is unchanged.
        return valueIndex == 0 && doneIndex == 1;
    }

    // A candidate for a guarded call only. The literal can escape and either
    // protocol method can be replaced before the loop captures its next method.
    internal static Expr.ArrowFunction? GetNextCandidate(Stmt.ForOf loop, TypeMap types)
    {
        if (loop.Iterable is not Expr.Variable receiver ||
            types.GetConstInitializer(receiver.Name) is not Expr.ObjectLiteral literal)
            return null;

        foreach (var property in literal.Properties)
        {
            if (HasStaticName(property.Key, "next") &&
                property.Kind is Expr.ObjectPropertyKind.Value or Expr.ObjectPropertyKind.Method &&
                property.Value is Expr.ArrowFunction
                    { IsAsync: false, IsGenerator: false, HasOwnThis: true, Parameters.Count: 0 } method)
                return method;
        }
        return null;
    }

    internal static bool IsDataField(Expr.Property property, string name) =>
        property.Kind == Expr.ObjectPropertyKind.Value && HasStaticName(property.Key, name);

    private static bool HasStaticName(Expr.PropertyKey? key, string name) =>
        key switch
        {
            Expr.IdentifierKey identifier => identifier.Name.Lexeme == name,
            Expr.LiteralKey { Literal.Literal: string text } => text == name,
            _ => false
        };

    private sealed class ResultReturnVisitor : AstVisitorBase
    {
        public List<Expr> Values { get; } = [];
        public bool Valid { get; private set; } = true;

        public void Add(Expr value) => Values.Add(value);

        protected override void VisitReturn(Stmt.Return statement)
        {
            if (statement.Value is null)
                Valid = false;
            else
                Values.Add(statement.Value);
        }

        protected override void VisitFunction(Stmt.Function statement) { }
        protected override void VisitArrowFunction(Expr.ArrowFunction expression) { }
    }
}
