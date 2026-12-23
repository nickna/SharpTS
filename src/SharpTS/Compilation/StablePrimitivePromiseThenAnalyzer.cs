using SharpTS.Parsing;
using SharpTS.TypeSystem;

namespace SharpTS.Compilation;

/// <summary>
/// Proves the deliberately narrow Promise.then shape used by the primitive-result
/// continuation fast path. A qualifying binding starts at intrinsic Promise.resolve,
/// never escapes or aliases, and is only advanced by assigning the result of its own
/// eligible <c>then</c> call. Any observable Promise/prototype mutation or direct eval
/// disables the optimization for the whole compilation.
/// </summary>
internal static class StablePrimitivePromiseThenAnalyzer
{
    public static void Analyze(
        List<Stmt> program,
        TypeMap? typeMap,
        ClosureAnalyzer? closures,
        bool hasObservablePromiseMutation)
    {
        if (typeMap is null)
            return;

        if (hasObservablePromiseMutation)
            return;

        var visitor = new BindingVisitor(typeMap);
        foreach (var statement in program)
            visitor.Visit(statement);

        foreach (var (key, calls) in visitor.Calls)
        {
            bool stable = visitor.Seeds.ContainsKey(key)
                && !visitor.Disqualified.Contains(key)
                && visitor.DeclarationCounts.GetValueOrDefault(key) == 1
                && visitor.TerminalCounts.GetValueOrDefault(key) == 1
                && closures?.IsVariableCaptured(key.Name) != true;
            if (stable)
            {
                foreach (var method in calls)
                    typeMap.MarkStablePrimitivePromiseThen(method);
            }

            // The loop may execute zero times. A parameter, assignment-form
            // loop or shadowed binding can supply any fulfillment despite its
            // annotation, even if a rejection handler is also present.
            if (!stable || !visitor.NumericFulfillmentSeeds.Contains(key))
            {
                foreach (var method in calls)
                    typeMap.MarkRawSeedPromiseHandler(visitor.Fulfillments[method]);
            }
            else if (!visitor.HasRejectionHandler.Contains(key)
                && visitor.TerminalAwaits.TryGetValue(key, out var terminalAwaits))
            {
                var handlers = calls.Select(method => visitor.Fulfillments[method]).ToArray();
                foreach (var expression in terminalAwaits)
                    typeMap.MarkStablePrimitivePromiseAwait(expression, handlers);
            }
        }

        foreach (var method in visitor.DirectSeedCalls)
            typeMap.MarkStablePrimitivePromiseThen(method);
    }

    private static bool TryGetEligibleThen(
        Expr expression,
        TypeMap typeMap,
        out Expr.Call call,
        out Expr.Get method)
    {
        call = null!;
        method = null!;
        if (expression is not Expr.Call
            {
                Optional: false,
                Callee: Expr.Get
                {
                    Optional: false,
                    Name.Lexeme: "then"
                } get,
                Arguments: var arguments
            } candidate
            || typeMap.Get(get.Object) is not TypeInfo.Promise receiver
            || !IsNumber(receiver.ValueType)
            || arguments.Count is < 1 or > 2
            || !IsEligibleNumericHandler(arguments[0], typeMap, requireNumericParameter: true)
            || arguments.Count == 2
                && !IsEligibleNumericHandler(arguments[1], typeMap, requireNumericParameter: false))
        {
            return false;
        }

        call = candidate;
        method = get;
        return true;
    }

    private static bool IsEligibleNumericHandler(
        Expr expression,
        TypeMap typeMap,
        bool requireNumericParameter)
    {
        if (expression is not Expr.ArrowFunction
            {
                IsAsync: false,
                IsGenerator: false,
                HasOwnThis: false,
                Parameters:
                [
                    {
                        IsRest: false,
                        IsOptional: false,
                        DefaultValue: null
                    }
                ]
            } handler
            || typeMap.Get(handler) is not TypeInfo.Function function
            || !IsNumber(function.ReturnType))
        {
            return false;
        }

        if (!requireNumericParameter)
            return true;

        return function.ParamTypes is [var parameterType]
            && IsNumber(parameterType);
    }

    private static bool IsNumber(TypeInfo type) => type is
        TypeInfo.Primitive { Type: TokenType.TYPE_NUMBER } or TypeInfo.NumberLiteral;

    // Only apply to a numeric-literal-seeded linear chain. By induction each handler
    // receives a Number if every link uses only its input, literals and numeric snapshots.
    internal static bool HasNumericBody(Expr.ArrowFunction handler, TypeMap types)
    {
        var parameter = handler.Parameters[0];
        return handler.ExpressionBody is { } body
            && !parameter.HasBindingExpressions && parameter.DestructuredProperties is null
            && IsNumeric(body);

        bool IsNumeric(Expr value) => value switch
        {
            Expr.Literal { Value: double } => true,
            Expr.Variable variable => variable.Name.Lexeme == parameter.Name.Lexeme
                || types.IsStableNumericCaptureField(handler, variable.Name.Lexeme),
            Expr.Grouping group => IsNumeric(group.Expression),
            Expr.Binary binary when binary.Operator.Type is TokenType.PLUS or TokenType.MINUS
                or TokenType.STAR or TokenType.SLASH or TokenType.PERCENT =>
                IsNumeric(binary.Left) && IsNumeric(binary.Right),
            _ => false
        };
    }

    // The append helper and the complete-loop entry must agree on which
    // handlers can be represented by a single independent numeric addend.
    internal static Expr? GetNumericAddend(Expr.ArrowFunction handler, TypeMap types)
    {
        if (!types.IsSingleSitePromiseHandler(handler) || handler.Name != null || !HasNumericBody(handler, types)
            || handler.ExpressionBody is not Expr.Binary
                { Operator.Type: TokenType.PLUS, Left: Expr.Variable input, Right: var operand }
            || input.Name.Lexeme != handler.Parameters[0].Name.Lexeme)
            return null;

        return operand switch
        {
            Expr.Literal { Value: double } => operand,
            Expr.Variable variable when variable.Name.Lexeme != input.Name.Lexeme
                && types.IsStableNumericCaptureField(handler, variable.Name.Lexeme) => operand,
            _ => null
        };
    }

    private static bool IsIntrinsicResolveSeed(Expr expression)
    {
        expression = ExpressionUnwrapper.Unwrap(expression);
        return expression is Expr.Call
        {
            Optional: false,
            Callee: Expr.Get
            {
                Optional: false,
                Object: Expr.Variable { Name.Lexeme: "Promise" },
                Name.Lexeme: "resolve"
            }
        };
    }

    private static bool HasOnlyNumericFulfillments(Expr seed, TypeMap types)
    {
        if (ExpressionUnwrapper.Unwrap(seed) is not Expr.Call
        {
            Callee: Expr.Get { Object: Expr.Variable promise },
            Arguments: [var value]
        } || !IsGlobalPromise(promise, types))
            return false;

        // Promise.resolve(Promise.reject(reason)) cannot call the fulfillment
        // handler. The rejection still enters through its normal object slot.
        return value is Expr.Literal { Value: double }
            || value is Expr.Call
            {
                Optional: false,
                Callee: Expr.Get { Optional: false, Object: Expr.Variable inner, Name.Lexeme: "reject" }
            } && IsGlobalPromise(inner, types);
    }

    internal static bool IsGlobalPromise(Expr.Variable promise, TypeMap types) =>
        // The CLI resolves the built-in constructor from the standard library.
        // With libraries disabled the same intrinsic has no source binding.
        promise.Name.Lexeme == "Promise" && (types.GetValueBinding(promise.Name) is null
            || types.GetValueBinding(promise.Name) is { Declarations.Count: 0 }
                && types.Get(promise) is TypeInfo.Interface { Name: "PromiseConstructor" });

    private sealed class BindingVisitor(TypeMap typeMap) : FunctionScopedBindingVisitor
    {
        private readonly TypeMap _typeMap = typeMap;
        private Expr.Assign? _linearAssignmentStatement;

        public Dictionary<FunctionScopedBinding, BindingSymbol> Seeds { get; } = [];
        public Dictionary<FunctionScopedBinding, int> TerminalCounts { get; } = [];
        public Dictionary<FunctionScopedBinding, List<Expr.Get>> Calls { get; } = [];
        public Dictionary<Expr.Get, Expr.ArrowFunction> Fulfillments { get; } = new(ReferenceEqualityComparer.Instance);
        public HashSet<FunctionScopedBinding> HasRejectionHandler { get; } = [];
        public HashSet<FunctionScopedBinding> NumericFulfillmentSeeds { get; } = [];
        public Dictionary<FunctionScopedBinding, List<Expr.Await>> TerminalAwaits { get; } = [];
        public HashSet<Expr.Get> DirectSeedCalls { get; } = new(ReferenceEqualityComparer.Instance);
        private HashSet<FunctionScopedBinding> Terminated { get; } = [];

        protected override void OnDeclaration(FunctionScopedBinding key, Token name, Expr? initializer)
        {
            // Top-level bindings can be observed through ESM exports (including
            // under an imported alias), so this deliberately remains a local-
            // binding optimization. Function-local bindings cannot become live
            // module cells unless another use below proves that they escape.
            if (key.Scope != 0
                && initializer is not null
                && IsIntrinsicResolveSeed(initializer)
                && _typeMap.GetValueBinding(name) is { } seed)
            {
                Seeds[key] = seed;
                if (HasOnlyNumericFulfillments(initializer, _typeMap))
                    NumericFulfillmentSeeds.Add(key);
            }
        }

        // The traversal key only identifies a function and a name. A block
        // declaration must never prove facts about an outer parameter.
        private void CheckSeed(FunctionScopedBinding key, Token token)
        {
            if (!Seeds.TryGetValue(key, out var seed) || !ReferenceEquals(seed, _typeMap.GetValueBinding(token)))
                Disqualified.Add(key);
        }

        protected override void VisitForOf(Stmt.ForOf statement)
        {
            if (!statement.IsDeclaration || statement.IsVar) OnVariableWrite(statement.Variable);
            base.VisitForOf(statement);
        }

        protected override void VisitForIn(Stmt.ForIn statement)
        {
            if (!statement.IsDeclaration || statement.IsVar) OnVariableWrite(statement.Variable);
            base.VisitForIn(statement);
        }

        protected override void VisitNew(Expr.New expression)
        {
            // The constructor expression can replace the seed before any
            // argument runs. The base visitor only walks the arguments.
            Visit(expression.Callee);
            base.VisitNew(expression);
        }

        protected override void VisitExpression(Stmt.Expression statement)
        {
            var saved = _linearAssignmentStatement;
            _linearAssignmentStatement = ExpressionUnwrapper.Unwrap(statement.Expr) as Expr.Assign;
            try
            {
                Visit(statement.Expr);
            }
            finally
            {
                _linearAssignmentStatement = saved;
            }
        }

        protected override void VisitAssign(Expr.Assign expression)
        {
            var key = Binding(expression.Name);
            // The assignment's resulting value is itself observable when it is
            // nested in another expression (for example, consume(chain = ...)).
            // Only a discarded expression statement proves that no intermediate
            // Promise identity escapes the linear binding.
            if (ReferenceEquals(expression, _linearAssignmentStatement)
                && TryGetEligibleThen(expression.Value, _typeMap, out var call, out var method)
                && method.Object is Expr.Variable receiver
                && receiver.Name.Lexeme == expression.Name.Lexeme)
            {
                CheckSeed(key, expression.Name);
                CheckSeed(key, receiver.Name);
                if (Terminated.Contains(key))
                    Disqualified.Add(key);
                RecordCall(key, method, call);
                VisitEligibleArguments(call);
                return;
            }

            base.VisitAssign(expression);
        }

        protected override void VisitCall(Expr.Call expression)
        {
            if (TryGetEligibleThen(expression, _typeMap, out var call, out var method))
            {
                if (method.Object is Expr.Variable receiver)
                {
                    // Only `chain = chain.then(handler)` is a linear append.
                    // A bare or sibling call observes a distinct intermediate
                    // Promise and therefore cannot share the fused carrier.
                    Disqualified.Add(Binding(receiver.Name));
                    VisitEligibleArguments(call);
                    return;
                }

                if (IsIntrinsicResolveSeed(method.Object))
                {
                    DirectSeedCalls.Add(method);
                    if (!HasOnlyNumericFulfillments(method.Object, _typeMap))
                        _typeMap.MarkRawSeedPromiseHandler((Expr.ArrowFunction)call.Arguments[0]);
                    Visit(method.Object);
                    VisitEligibleArguments(call);
                    return;
                }
            }

            base.VisitCall(expression);
        }

        private void RecordCall(FunctionScopedBinding key, Expr.Get method, Expr.Call call)
        {
            if (!Calls.TryGetValue(key, out var calls))
                Calls[key] = calls = [];
            calls.Add(method);
            Fulfillments[method] = (Expr.ArrowFunction)call.Arguments[0];
            if (call.Arguments.Count == 2) HasRejectionHandler.Add(key);
        }

        private void VisitEligibleArguments(Expr.Call call)
        {
            foreach (var argument in call.Arguments)
                Visit(argument);
        }

        protected override void VisitAwait(Expr.Await expression)
        {
            if (ExpressionUnwrapper.Unwrap(expression.Expression) is Expr.Variable variable)
            {
                var key = Binding(variable.Name);
                CheckSeed(key, variable.Name);
                RecordTerminal(key);
                if (!TerminalAwaits.TryGetValue(key, out var awaits))
                    TerminalAwaits[key] = awaits = [];
                awaits.Add(expression);
                return;
            }
            base.VisitAwait(expression);
        }

        protected override void VisitReturn(Stmt.Return statement)
        {
            if (statement.Value is not null
                && ExpressionUnwrapper.Unwrap(statement.Value) is Expr.Variable variable)
            {
                var key = Binding(variable.Name);
                CheckSeed(key, variable.Name);
                RecordTerminal(key);
                return;
            }
            base.VisitReturn(statement);
        }

        private void RecordTerminal(FunctionScopedBinding key)
        {
            TerminalCounts[key] = TerminalCounts.GetValueOrDefault(key) + 1;
            Terminated.Add(key);
        }

        protected override void VisitVariable(Expr.Variable expression) =>
            Disqualified.Add(Binding(expression.Name));
    }
}
