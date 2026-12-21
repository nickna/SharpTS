namespace SharpTS.Parsing;

public partial class Parser
{
    private Expr Expression() => Assignment();

    /// <summary>
    /// Parses a function-like block body with its own directive prologue and
    /// restores the surrounding parser strictness afterward. Function
    /// expressions, methods, accessors, and block-bodied arrows all use this
    /// path so a leading <c>"use strict"</c> is retained in the AST and applies
    /// while the remainder of that body is parsed.
    /// </summary>
    private List<Stmt> ParseFunctionExpressionBody(
        List<Stmt.Parameter>? parameters = null)
    {
        bool previousStrictMode = _isStrictMode;
        try
        {
            var body = Block(parseFunctionPrologue: true, setStrictMode: true);
            if (_isStrictMode && parameters is not null)
                ValidateNoDuplicateParameters(parameters);
            return body;
        }
        finally
        {
            _isStrictMode = previousStrictMode;
        }
    }

    /// <summary>
    /// Parses a comma (sequence) expression. Lowest precedence operator.
    /// Evaluates all operands left-to-right, returns the last value.
    /// Only called from contexts where comma is an operator, not a separator
    /// (expression statements, for loop increment, parenthesized groups).
    /// </summary>
    private Expr CommaExpression()
    {
        int start = CurrentSourceStart();
        Expr expr = Assignment();

        while (Match(TokenType.COMMA))
        {
            Expr right = Assignment();
            expr = CompleteExpression(new Expr.Comma(expr, right), start);
        }

        return expr;
    }

    private Expr Assignment()
    {
        int start = CurrentSourceStart();
        Expr expression = CompleteExpression(AssignmentCore(), start);
        Token? name = expression switch
        {
            Expr.Assign assign => assign.Name,
            Expr.CompoundAssign assign => assign.Name,
            Expr.LogicalAssign assign => assign.Name,
            Expr.AssertedAssignment { LoweredAssignment: Expr.Assign assign } => assign.Name,
            Expr.AssertedAssignment { LoweredAssignment: Expr.CompoundAssign assign } => assign.Name,
            Expr.AssertedAssignment { LoweredAssignment: Expr.LogicalAssign assign } => assign.Name,
            _ => null,
        };
        if (name is not null) RecordEditorName(name, expression);
        return expression;
    }

    private Expr AssignmentCore()
    {
        bool singleAsyncArrow = Check(TokenType.ASYNC)
            && Peek().Line == PeekNext().Line
            && CanBeIdentifier(PeekNext().Type)
            && PeekAt(2).Type == TokenType.ARROW
            && PeekNext().Line == PeekAt(2).Line;
        int arrowStart = CurrentSourceStart();
        if (singleAsyncArrow) Advance();
        // Check for single-parameter arrow function without parentheses: x => expr.
        // Also accept TS contextual keywords as the param name (e.g.
        // `namespace => …`, `type => …`), since they are valid JS identifiers.
        if (CanBeIdentifier(Peek().Type)
            && CheckNext(TokenType.ARROW) && Peek().Line == PeekNext().Line)
        {
            Token raw = Advance(); // consume identifier/contextual keyword
            Token paramName = raw.Type == TokenType.IDENTIFIER
                ? raw
                : new Token(TokenType.IDENTIFIER, raw.Lexeme, null, raw.Line, raw.Start)
                    { SourceIdentity = raw.SourceIdentity };
            Advance(); // consume '=>'
            int headerEnd = ConsumedSourceEnd;
            int bodyStart = CurrentSourceStart();

            // Parse the body - either block or expression
            List<Stmt>? body = null;
            Expr? exprBody = null;

            if (Match(TokenType.LEFT_BRACE))
            {
                body = ParseFunctionExpressionBody();
                body = VarHoister.Hoist(body, _spans);
            }
            else
            {
                exprBody = Assignment(); // Use Assignment for proper precedence (allows nested arrows)
            }

            var param = new Stmt.Parameter(paramName, null, null);
            RecordEditorRange(param, raw.Span, EditorSyntaxKind.ParameterList, EditorSyntaxRole.Parameter);
            RecordEditorName(paramName, param, EditorSyntaxRole.DeclarationName);
            var arrow = new Expr.ArrowFunction(Name: null, TypeParams: null, ThisType: null, Parameters: [param], ExpressionBody: exprBody, BlockBody: body, ReturnType: null, IsAsync: singleAsyncArrow);
            RecordFunctionExpressionSyntax(arrow, arrowStart, raw.Start, raw.End, headerEnd, bodyStart);
            return arrow;
        }

        Expr expr = Ternary();

        if (Match(TokenType.EQUAL))
        {
            Token equals = Previous();
            Expr value = Assignment();
            // Array/object literal on the left of `=` is assignment destructuring (#754): the targets
            // are existing l-values, lowered to assignment statements reusing the #685 iterator path.
            if (IsDestructuringAssignmentTarget(expr))
                return BuildDestructuringAssignment(expr, value, equals.Line);
            return DispatchAssignmentTarget(expr, value, "Invalid assignment target.",
                onVariable: (name, val) => new Expr.Assign(name, val),
                onGet: (get, val) => new Expr.Set(get.Object, get.Name, val),
                onGetPrivate: (gp, val) => new Expr.SetPrivate(gp.Object, gp.Name, val),
                onGetIndex: (gi, val) => new Expr.SetIndex(gi.Object, gi.Index, val),
                onSuper: (reference, val) => new Expr.SetSuper(reference, val));
        }

        // Compound assignment operators
        if (Match(TokenType.PLUS_EQUAL, TokenType.MINUS_EQUAL, TokenType.STAR_EQUAL,
                  TokenType.STAR_STAR_EQUAL, TokenType.SLASH_EQUAL, TokenType.PERCENT_EQUAL,
                  TokenType.AMPERSAND_EQUAL, TokenType.PIPE_EQUAL, TokenType.CARET_EQUAL,
                  TokenType.LESS_LESS_EQUAL, TokenType.GREATER_GREATER_EQUAL, TokenType.GREATER_GREATER_GREATER_EQUAL))
        {
            Token op = Previous();
            Expr value = Assignment();
            return DispatchAssignmentTarget(expr, value, "Invalid compound assignment target.",
                onVariable: (name, val) => new Expr.CompoundAssign(name, op, val),
                onGet: (get, val) => new Expr.CompoundSet(get.Object, get.Name, op, val),
                onGetIndex: (gi, val) => new Expr.CompoundSetIndex(gi.Object, gi.Index, op, val),
                onGetPrivate: (gp, val) => new Expr.CompoundSetPrivate(gp.Object, gp.Name, op, val),
                onSuper: (reference, val) => new Expr.SetSuper(reference, val, op));
        }

        // Logical assignment operators (&&=, ||=, ??=) - have short-circuit semantics
        if (Match(TokenType.AND_AND_EQUAL, TokenType.OR_OR_EQUAL, TokenType.QUESTION_QUESTION_EQUAL))
        {
            Token op = Previous();
            Expr value = Assignment();
            return DispatchAssignmentTarget(expr, value, "Invalid logical assignment target.",
                onVariable: (name, val) => new Expr.LogicalAssign(name, op, val),
                onGet: (get, val) => new Expr.LogicalSet(get.Object, get.Name, op, val),
                onGetIndex: (gi, val) => new Expr.LogicalSetIndex(gi.Object, gi.Index, op, val),
                onGetPrivate: (gp, val) => new Expr.LogicalSetPrivate(gp.Object, gp.Name, op, val),
                onSuper: (reference, val) => new Expr.SetSuper(reference, val, op));
        }

        return expr;
    }

    /// <summary>
    /// Dispatches an assignment to the correct AST node based on the target expression type.
    /// Validates strict mode restrictions for variable assignments.
    /// </summary>
    private Expr DispatchAssignmentTarget(
        Expr target, Expr value, string errorMessage,
        Func<Token, Expr, Expr> onVariable,
        Func<Expr.Get, Expr, Expr> onGet,
        Func<Expr.GetIndex, Expr, Expr> onGetIndex,
        Func<Expr.GetPrivate, Expr, Expr>? onGetPrivate = null,
        Func<Expr.Super, Expr, Expr>? onSuper = null,
        Expr? writtenTarget = null)
    {
        if (writtenTarget is null && HasAssignmentAssertion(target)) writtenTarget = target;
        Expr Finish(Expr assignment)
        {
            if (writtenTarget is null) return assignment;
            int start = _spans.GetSpan(writtenTarget)?.Start ?? CurrentSourceStart();
            CompleteExpression(assignment, start);
            return new Expr.AssertedAssignment(writtenTarget, assignment);
        }
        // Destructuring defaults are parsed as ordinary assignments first.
        // Reject an optional target before Get/GetIndex loses its Optional
        // flag when it becomes Set/SetIndex.
        ValidateOptionalAssignmentTarget(target);
        switch (target)
        {
            // Parens don't change whether an expression is a valid reference — `(a.b) = v`,
            // `(a.b) &&= v`, etc. are all valid; unwrap (recursively, for `((a.b))`) before dispatch.
            case Expr.Grouping grouping:
                return DispatchAssignmentTarget(grouping.Expression, value, errorMessage, onVariable, onGet, onGetIndex, onGetPrivate, onSuper, writtenTarget);
            case Expr.TypeAssertion assertion:
                return DispatchAssignmentTarget(assertion.Expression, value, errorMessage, onVariable, onGet, onGetIndex, onGetPrivate, onSuper, writtenTarget);
            case Expr.NonNullAssertion assertion:
                return DispatchAssignmentTarget(assertion.Expression, value, errorMessage, onVariable, onGet, onGetIndex, onGetPrivate, onSuper, writtenTarget);
            case Expr.Satisfies assertion:
                return DispatchAssignmentTarget(assertion.Expression, value, errorMessage, onVariable, onGet, onGetIndex, onGetPrivate, onSuper, writtenTarget);
            case Expr.Variable variable:
                if (_isStrictMode && (variable.Name.Lexeme == "eval" || variable.Name.Lexeme == "arguments"))
                    throw new Exception("SyntaxError: Unexpected eval or arguments in strict mode");
                return Finish(onVariable(variable.Name, value));
            // `undefined = v` must PARSE (it's an identifier-shaped target) and fail in the
            // CHECKER with TS2539 ("Cannot assign to 'undefined' because it is not a variable")
            // — tsc treats this as a semantic error, not a parse error.
            case Expr.Literal lit when lit.Value is SharpTS.Runtime.Types.SharpTSUndefined:
                return Finish(onVariable(new Token(TokenType.IDENTIFIER, "undefined", null, Previous().Line), value));
            case Expr.ImportMeta importMeta:
                // Keep the syntactically-recoverable but illegal
                // `import.meta = value` form in the AST; the checker reports it
                // as an invalid/unknown assignment instead of the parser
                // abandoning the rest of the file.
                return Finish(onVariable(
                    new Token(TokenType.IDENTIFIER, "import.meta", null, importMeta.Keyword.Line),
                    value));
            case Expr.Get get:
                Expr set = onGet(get, value);
                CopyEditorSyntax(get, set);
                return Finish(set);
            case Expr.GetPrivate getPrivate when onGetPrivate != null:
                Expr privateSet = onGetPrivate(getPrivate, value);
                CopyEditorSyntax(getPrivate, privateSet);
                return Finish(privateSet);
            case Expr.GetIndex getIndex:
                Expr indexSet = onGetIndex(getIndex, value);
                CopyEditorSyntax(getIndex, indexSet);
                return Finish(indexSet);
            case Expr.Super { Method: not null } super when onSuper != null:
                Expr superSet = onSuper(super, value);
                CopyEditorSyntax(super, superSet);
                return Finish(superSet);
            default:
                throw new Exception(errorMessage);
        }
    }

    private static bool HasAssignmentAssertion(Expr expression) => expression switch
    {
        Expr.Grouping grouping => HasAssignmentAssertion(grouping.Expression),
        Expr.TypeAssertion or Expr.NonNullAssertion or Expr.Satisfies => true,
        _ => false
    };

    private Expr Ternary()
    {
        int start = CurrentSourceStart();
        Expr expr = NullishCoalescing();

        if (Match(TokenType.QUESTION))
        {
            Expr thenBranch = Ternary();
            Consume(TokenType.COLON, "Expect ':' in ternary expression.");
            Expr elseBranch = Ternary();
            expr = CompleteExpression(new Expr.Ternary(expr, thenBranch, elseBranch), start);
        }

        return expr;
    }

    private Expr NullishCoalescing()
    {
        int start = CurrentSourceStart();
        Expr expr = Or();

        while (Match(TokenType.QUESTION_QUESTION))
        {
            Expr right = Or();
            expr = CompleteExpression(new Expr.NullishCoalescing(expr, right), start);
        }

        return expr;
    }

    private Expr Or()
    {
        int start = CurrentSourceStart();
        Expr expr = And();

        while (Match(TokenType.OR_OR))
        {
            Token op = Previous();
            Expr right = And();
            expr = CompleteExpression(new Expr.Logical(expr, op, right), start);
        }

        return expr;
    }

    private Expr And()
    {
        int start = CurrentSourceStart();
        Expr expr = BitwiseOr();

        while (Match(TokenType.AND_AND))
        {
            Token op = Previous();
            Expr right = BitwiseOr();
            expr = CompleteExpression(new Expr.Logical(expr, op, right), start);
        }

        return expr;
    }

    private Expr BitwiseOr()
    {
        int start = CurrentSourceStart();
        Expr expr = BitwiseXor();

        while (Match(TokenType.PIPE))
        {
            Token op = Previous();
            Expr right = BitwiseXor();
            expr = CompleteExpression(new Expr.Binary(expr, op, right), start);
        }

        return expr;
    }

    private Expr BitwiseXor()
    {
        int start = CurrentSourceStart();
        Expr expr = BitwiseAnd();

        while (Match(TokenType.CARET))
        {
            Token op = Previous();
            Expr right = BitwiseAnd();
            expr = CompleteExpression(new Expr.Binary(expr, op, right), start);
        }

        return expr;
    }

    private Expr BitwiseAnd()
    {
        int start = CurrentSourceStart();
        Expr expr = Equality();

        while (Match(TokenType.AMPERSAND))
        {
            Token op = Previous();
            Expr right = Equality();
            expr = CompleteExpression(new Expr.Binary(expr, op, right), start);
        }

        return expr;
    }

    private Expr Equality()
    {
        int start = CurrentSourceStart();
        Expr expr = Comparison();

        while (Match(TokenType.BANG_EQUAL, TokenType.EQUAL_EQUAL,
                     TokenType.BANG_EQUAL_EQUAL, TokenType.EQUAL_EQUAL_EQUAL))
        {
            Token op = Previous();
            Expr right = Comparison();
            expr = CompleteExpression(new Expr.Binary(expr, op, right), start);
        }

        return expr;
    }

    private Expr Comparison()
    {
        int start = CurrentSourceStart();
        Expr expr;
        if (Match(TokenType.PRIVATE_IDENTIFIER))
        {
            Token name = Previous();
            Consume(TokenType.IN, "Private identifier must be followed by 'in'.");
            expr = CompleteExpression(new Expr.PrivateIn(name, Shift()), start);
            RecordEditorName(name, expr, EditorSyntaxRole.PrivateName);
        }
        else expr = Shift();

        // In TSX, adjacent JSX roots are not a less-than comparison. tsc commits to both
        // elements, reports TS2657 on the first root, and retains both ASTs so their normal
        // JSX diagnostics still run. This covers both a newline-separated expression
        // statement and `<div></div><div></div>` inside an initializer.
        while (_jsx is not null && IsJsxRootExpression(expr) && IsJsxElementStart())
        {
            RecordErrorAt(JsxRootLine(expr),
                "JSX expressions must have one parent element.", "TS2657");
            Expr right = ParseJsxElement();
            expr = CompleteExpression(new Expr.Comma(expr, right), start);
        }

        while (Match(TokenType.GREATER, TokenType.GREATER_EQUAL, TokenType.LESS, TokenType.LESS_EQUAL, TokenType.IN, TokenType.INSTANCEOF))
        {
            Token op = Previous();
            Expr right = Shift();
            expr = CompleteExpression(new Expr.Binary(expr, op, right), start);
        }

        return expr;
    }

    private static bool IsJsxRootExpression(Expr expr) => expr switch
    {
        Expr.Call { JsxOrigin: not null } => true,
        Expr.Comma comma => IsJsxRootExpression(comma.Right),
        _ => false,
    };

    private static int JsxRootLine(Expr expr) => expr switch
    {
        Expr.Call { JsxOrigin: { } jsx } => jsx.Line,
        Expr.Comma comma => JsxRootLine(comma.Left),
        _ => 1,
    };

    private bool IsJsxElementStart()
    {
        if (!Check(TokenType.LESS)) return false;
        TokenType next = PeekNext().Type;
        return next == TokenType.GREATER || CanBeIdentifier(next);
    }

    private Expr Shift()
    {
        int start = CurrentSourceStart();
        Expr expr = Term();

        while (Match(TokenType.LESS_LESS, TokenType.GREATER_GREATER, TokenType.GREATER_GREATER_GREATER))
        {
            Token op = Previous();
            Expr right = Term();
            expr = CompleteExpression(new Expr.Binary(expr, op, right), start);
        }

        return expr;
    }

    private Expr Term()
    {
        int start = CurrentSourceStart();
        Expr expr = Factor();

        while (Match(TokenType.MINUS, TokenType.PLUS))
        {
            Token op = Previous();
            Expr right = Factor();
            expr = CompleteExpression(new Expr.Binary(expr, op, right), start);
        }

        return expr;
    }

    private Expr Factor()
    {
        int start = CurrentSourceStart();
        Expr expr = Exponentiation();

        while (Match(TokenType.SLASH, TokenType.STAR, TokenType.PERCENT))
        {
            Token op = Previous();
            Expr right = Exponentiation();
            expr = CompleteExpression(new Expr.Binary(expr, op, right), start);
        }

        return expr;
    }

    private Expr Exponentiation()
    {
        int start = CurrentSourceStart();
        Expr expr = Unary();

        // ** is right-associative, so we use recursion instead of a loop
        if (Match(TokenType.STAR_STAR))
        {
            Token op = Previous();
            Expr right = Exponentiation(); // Right-associative
            expr = CompleteExpression(new Expr.Binary(expr, op, right), start);
        }

        return expr;
    }

    private Expr Unary()
    {
        int start = CurrentSourceStart();
        return CompleteExpression(UnaryCore(), start);
    }

    private Expr UnaryCore()
    {
        int start = CurrentSourceStart();
        // Check for generic arrow function: <T>(x) => ...
        if (Check(TokenType.LESS))
        {
            if (_jsx is not null && PeekNext().Type == TokenType.SLASH)
            {
                int line = Peek().Line;
                RecordErrorAt(line, "Declaration or statement expected.", "TS1128");
                RecordErrorAt(line, "Expression expected.", "TS1109");
                while (!IsAtEnd() && !Check(TokenType.SEMICOLON)) Advance();
                return new Expr.Literal(SharpTS.Runtime.Types.SharpTSUndefined.Instance);
            }
            if (_jsx is not null && PeekNext().Type == TokenType.DOT)
            {
                int line = Peek().Line;
                RecordErrorAt(line, "Expression expected.", "TS1109");
                RecordErrorAt(line, "Declaration or statement expected.", "TS1128");
                while (!IsAtEnd() && !Check(TokenType.SEMICOLON)) Advance();
                return new Expr.Literal(SharpTS.Runtime.Types.SharpTSUndefined.Instance);
            }

            var genericArrow = TryParseGenericArrowFunction();
            if (genericArrow != null) return genericArrow;

            if (_jsx is not null)
            {
                // TSX dialect: '<' at expression start commits to JSX (angle-bracket
                // assertions do not exist in .tsx — tsc's rule). Real parse errors
                // propagate rather than being swallowed into a confusing fallback.
                if (_jsx.Mode == JsxMode.None)
                    throw new ParseError(
                        "Cannot use JSX unless the '--jsx' flag is provided.", "TS17004");
                return ParseJsxElement();
            }

            // .ts dialect: JSX is not legal syntax; '<' here is an angle-bracket
            // type assertion (`<Type>expr`).
            var assertion = TryParseAngleBracketAssertion();
            if (assertion != null) return assertion;
        }

        // Prefix increment/decrement
        if (Match(TokenType.PLUS_PLUS, TokenType.MINUS_MINUS))
        {
            Token op = Previous();
            Expr operand = Unary();
            ValidateOptionalAssignmentTarget(operand);
            if (operand is not (Expr.Variable or Expr.Get or Expr.GetIndex or Expr.GetPrivate))
            {
                throw new Exception("Invalid operand for prefix increment/decrement.");
            }
            return new Expr.PrefixIncrement(op, operand);
        }

        if (Match(TokenType.BANG, TokenType.PLUS, TokenType.MINUS,
                  TokenType.TYPEOF, TokenType.TILDE, TokenType.VOID))
        {
            Token op = Previous();
            Expr right = Unary();
            return new Expr.Unary(op, right);
        }

        // delete operator: delete expr
        if (Match(TokenType.DELETE))
        {
            Token keyword = Previous();
            Expr operand = Unary();
            return new Expr.Delete(keyword, operand);
        }

        // await expression: await expr
        if (Match(TokenType.AWAIT))
        {
            Token keyword = Previous();
            Expr expression = Unary();
            return new Expr.Await(keyword, expression);
        }

        // yield expression: yield expr or yield* expr
        if (Match(TokenType.YIELD))
        {
            Token keyword = Previous();
            // Reject here rather than leaving '*' for the multiplicative parser:
            // an unparenthesized bare yield cannot be its left operand either.
            if (Check(TokenType.STAR) && HasLineTerminatorBeforeCurrent())
                throw new ParseError("A line terminator is not allowed between 'yield' and '*'.", "TS1109");
            bool isDelegating = Match(TokenType.STAR);  // yield* delegates to another iterable

            // yield can be bare (yields undefined) or have an expression
            // Restricted production: yield [no LineTerminator here] Expression
            Expr? value = null;
            if (isDelegating || (!HasLineTerminatorBeforeCurrent() &&
                !Check(TokenType.SEMICOLON) && !Check(TokenType.RIGHT_BRACE) &&
                !Check(TokenType.RIGHT_PAREN) && !Check(TokenType.COMMA) &&
                !Check(TokenType.RIGHT_BRACKET) && !Check(TokenType.COLON) &&
                !Check(TokenType.TEMPLATE_MIDDLE) && !Check(TokenType.TEMPLATE_TAIL) && !IsAtEnd()))
            {
                value = Assignment();  // Use Assignment to handle full expressions
            }

            return new Expr.Yield(keyword, value, isDelegating);
        }

        if (Match(TokenType.NEW))
        {
            Token keyword = Previous();
            if (Match(TokenType.DOT))
                return ParseCallChain(ParseNewTarget(keyword));
            // Parse the callee expression: can be identifier, member access, or parenthesized expression
            // Examples: new ClassName(), new Namespace.Class(), new (condition ? A : B)()
            Expr callee = ParseNewCallee();

            // Parse optional type arguments: new Class<T>()
            List<string>? typeArgs = TryParseTypeArguments(out var typeArgNodes);

            // Parse arguments. `new X` without parens is valid JS —
            // equivalent to `new X()`. Spread args (`new X(...iter)`) are allowed.
            List<Expr> arguments = [];
            List<Token>? commas = EditorSyntaxEnabled ? [] : null;
            Token? open = null;
            Token? close = null;
            int repairs = _editorRecoveryCount;
            if (Match(TokenType.LEFT_PAREN))
            {
                open = Previous();
                close = ParseInvocationArguments(arguments, commas);
            }

            Expr newExpr = CompleteRecoveredExpression(new Expr.New(callee, typeArgs, arguments, typeArgNodes),
                start, repairs != _editorRecoveryCount);
            if (open is not null) RecordCallSyntax(newExpr, callee, open, close?.Start < 0 ? null : close,
                commas ?? [], isNew: true, recovered: repairs != _editorRecoveryCount);
            return ParseCallChain(newExpr);
        }

        return Call();
    }

    private Expr Call()
    {
        Expr expr = Primary();
        return ParseCallChain(expr);
    }

    /// <summary>
    /// Parses postfix operations on an expression: method calls, property access,
    /// index access, type assertions, non-null assertions, and tagged templates.
    /// This is extracted to allow reuse after parsing new expressions.
    /// </summary>
    private Expr ParseCallChain(Expr expr)
    {
        int start = ExpressionStart(expr);
        while (true)
        {
            Token operation = Peek();
            Expr receiver = expr;
            List<string>? typeArgs = null;
            List<TypeNode?>? typeArgNodes = null;
            if (Check(TokenType.LESS)) typeArgs = TryParseTypeArgumentsForCall(out typeArgNodes);

            if (typeArgs != null || Match(TokenType.LEFT_PAREN))
            {
                expr = FinishCall(expr, typeArgs, typeArgNodes: typeArgNodes);
            }
            else if (Check(TokenType.LESS) && TryParseTypeArgumentsForInstantiation(out typeArgNodes) is { } instantiationArgs)
            {
                expr = CompleteExpression(new Expr.Instantiation(receiver, operation, instantiationArgs, typeArgNodes), start);
            }
            else if (Match(TokenType.DOT))
            {
                if (Match(TokenType.PRIVATE_IDENTIFIER))
                {
                    Token name = Previous();
                    if (Match(TokenType.LEFT_PAREN))
                    {
                        Token open = Previous();
                        int repairs = _editorRecoveryCount;
                        List<Expr> args = [];
                        List<Token>? commas = EditorSyntaxEnabled ? [] : null;
                        Token close = ParseInvocationArguments(args, commas);
                        expr = CompleteRecoveredExpression(new Expr.CallPrivate(receiver, name, args), start,
                            repairs != _editorRecoveryCount);
                        RecordMemberSyntax(expr, receiver, name, operation.Span, isPrivate: true);
                        RecordCallSyntax(expr, receiver, open, close.Start < 0 ? null : close,
                            commas ?? [], recovered: repairs != _editorRecoveryCount);
                    }
                    else
                    {
                        expr = CompleteExpression(new Expr.GetPrivate(receiver, name), start);
                        RecordMemberSyntax(expr, receiver, name, operation.Span, isPrivate: true);
                    }
                }
                else
                {
                    Token name = ConsumeEditorMemberName("Expect property name after '.'.");
                    expr = receiver is Expr.Variable v && v.Name.Lexeme == "console" && name.Lexeme == "log"
                        && Check(TokenType.LEFT_PAREN)
                        ? new Expr.Variable(new Token(TokenType.IDENTIFIER, "console.log", null, name.Line))
                        : new Expr.Get(receiver, name);
                    CompleteRecoveredExpression(expr, start, name.Start < 0 && EditorRecoveryEnabled);
                    RecordMemberSyntax(expr, receiver, name, operation.Span,
                        recovered: name.Start < 0 && EditorRecoveryEnabled);
                }
            }
            else if (Match(TokenType.QUESTION_DOT))
            {
                if (Match(TokenType.LEFT_PAREN)) expr = FinishCall(expr, optional: true);
                else if (Match(TokenType.LEFT_BRACKET))
                {
                    Token key = Peek();
                    Expr index = Expression();
                    Consume(TokenType.RIGHT_BRACKET, "Expect ']' after index.");
                    expr = CompleteExpression(new Expr.GetIndex(receiver, index, Optional: true), start);
                    if (index is Expr.Literal && key.Type is TokenType.STRING or TokenType.NUMBER)
                        RecordMemberSyntax(expr, receiver, key, operation.Span, optional: true, isIndex: true);
                }
                else
                {
                    Token name = ConsumeEditorMemberName("Expect property name after '?.'.");
                    expr = CompleteRecoveredExpression(new Expr.Get(receiver, name, Optional: true), start,
                        name.Start < 0 && EditorRecoveryEnabled);
                    RecordMemberSyntax(expr, receiver, name, operation.Span, optional: true,
                        recovered: name.Start < 0 && EditorRecoveryEnabled);
                }
            }
            else if (Match(TokenType.LEFT_BRACKET))
            {
                Token key = Peek();
                Expr index = Expression();
                Consume(TokenType.RIGHT_BRACKET, "Expect ']' after index.");
                expr = CompleteExpression(new Expr.GetIndex(receiver, index), start);
                if (index is Expr.Literal && key.Type is TokenType.STRING or TokenType.NUMBER)
                    RecordMemberSyntax(expr, receiver, key, operation.Span, isIndex: true);
            }
            else if (!HasLineTerminatorBeforeCurrent() && Match(TokenType.PLUS_PLUS, TokenType.MINUS_MINUS))
            {
                Token op = Previous();
                if (expr is not (Expr.Variable or Expr.Get or Expr.GetIndex or Expr.GetPrivate))
                    throw new Exception("Invalid operand for postfix increment/decrement.");
                ValidateOptionalAssignmentTarget(expr);
                expr = CompleteExpression(new Expr.PostfixIncrement(expr, op), start);
            }
            else if (Match(TokenType.AS))
            {
                if (Check(TokenType.CONST))
                {
                    Advance();
                    expr = CompleteExpression(new Expr.TypeAssertion(expr, "const"), start);
                }
                else
                {
                    string targetType = ParseTypeAnnotation();
                    expr = CompleteExpression(new Expr.TypeAssertion(expr, targetType, TakeTypeNode()), start);
                }
            }
            else if (Match(TokenType.SATISFIES))
            {
                string constraintType = ParseTypeAnnotation();
                expr = CompleteExpression(new Expr.Satisfies(expr, constraintType, TakeTypeNode()), start);
            }
            else if (Match(TokenType.BANG))
                expr = CompleteExpression(new Expr.NonNullAssertion(expr), start);
            else if (Check(TokenType.TEMPLATE_FULL) || Check(TokenType.TEMPLATE_HEAD))
                expr = CompleteExpression(ParseTaggedTemplateLiteral(expr), start);
            else break;
        }
        return expr;
    }

    private Expr FinishCall(Expr callee, List<string>? typeArgs = null, bool optional = false, List<TypeNode?>? typeArgNodes = null)
    {
        Token open = Previous();
        int start = ExpressionStart(callee);
        int repairs = _editorRecoveryCount;
        List<Expr> arguments = [];
        List<Token>? commas = EditorSyntaxEnabled ? [] : null;
        Token close = ParseInvocationArguments(arguments, commas);
        var call = CompleteRecoveredExpression(new Expr.Call(callee, close, typeArgs, arguments, optional, typeArgNodes),
            start, repairs != _editorRecoveryCount);
        RecordCallSyntax(call, callee, open, close.Start < 0 ? null : close, commas ?? [],
            optional: optional, recovered: repairs != _editorRecoveryCount);
        return call;
    }

    private Token ParseInvocationArguments(List<Expr> arguments, List<Token>? commas)
    {
        bool recovery = EditorRecoveryEnabled;
        if (recovery) _editorArgumentDepth++;
        try
        {
            if (!Check(TokenType.RIGHT_PAREN))
            {
                while (true)
                {
                    if (AtEditorRecoveryBoundary() && !Check(TokenType.COMMA)) break;
                    if (Match(TokenType.DOT_DOT_DOT))
                    {
                        int spreadStart = Previous().Start;
                        arguments.Add(CompleteExpression(new Expr.Spread(Expression()), spreadStart));
                    }
                    else if (TryEditorArgumentHole(out Expr hole)) arguments.Add(hole);
                    else arguments.Add(Expression());
                    if (!Match(TokenType.COMMA)) break;
                    commas?.Add(Previous());
                    if (Check(TokenType.RIGHT_PAREN)) break;
                }
            }
            return ConsumeEditorClosingParen("Expect ')' after arguments.");
        }
        finally { if (recovery) _editorArgumentDepth--; }
    }

    private Expr ParseSourceImportCall(Token keyword)
    {
        if (Check(TokenType.QUESTION_DOT) && CheckNext(TokenType.LEFT_PAREN))
            throw new ParseError("Optional chaining cannot be used with 'import.source'.", "TS18114");
        if (Check(TokenType.LESS))
            throw new ParseError("This use of 'import' is invalid. 'import()' calls can be written, but they must have parentheses and cannot have type arguments.", "TS1326");
        if (!Match(TokenType.LEFT_PAREN))
            throw new ParseError("'(' expected.", "TS1005");
        if (Check(TokenType.COMMA))
            throw new ParseError("Argument expression expected.", "TS1135");

        List<Expr> arguments = [];
        ParseInvocationArguments(arguments, commas: null);
        if (arguments.Count is < 1 or > 2)
            throw new ParseError("Dynamic imports can only accept a module specifier and an optional set of attributes as arguments", "TS1450");
        if (arguments.Any(argument => argument is Expr.Spread))
            throw new ParseError("Argument of dynamic import cannot be spread element.", "TS1325");
        FirstDynamicSourceImport ??= keyword;
        return new Expr.DynamicImport(keyword, arguments[0])
        {
            IsSourcePhase = true,
            Options = arguments.Count == 2 ? arguments[1] : null,
        };
    }

    /// <summary>
    /// Parses the callee expression for a 'new' expression — a MemberExpression per
    /// ECMA-262 §13.3. Accepts any PrimaryExpression (identifier, literal, function/class
    /// expression, parenthesized expression, this, etc.), followed by a member-access
    /// chain of `.name` and `[index]` (but NOT call arguments — those bind to the `new`).
    /// Also handles nested `new` (e.g. `new new X()`).
    /// </summary>
    private Expr ParseNewCallee()
    {
        int start = CurrentSourceStart();
        Expr callee;

        if (Check(TokenType.IMPORT) && CheckNext(TokenType.DOT) && PeekAt(2).Lexeme == "source")
        {
            Advance();
            throw new ParseError("Expression expected.", "TS1109");
        }

        // Nested `new`: `new new X()` parses as `new (new X())` — the inner `new X()`
        // is itself a MemberExpression callee.
        if (Check(TokenType.NEW) && CheckNext(TokenType.DOT))
        {
            Token keyword = Advance();
            Advance();
            callee = ParseNewTarget(keyword);
        }
        else if (Match(TokenType.NEW))
        {
            Expr innerCallee = ParseNewCallee();
            List<string>? innerTypeArgs = TryParseTypeArguments(out var innerTypeArgNodes);
            List<Expr> innerArgs = [];
            List<Token>? commas = EditorSyntaxEnabled ? [] : null;
            Token? open = null;
            Token? close = null;
            int repairs = _editorRecoveryCount;
            if (Match(TokenType.LEFT_PAREN))
            {
                open = Previous();
                close = ParseInvocationArguments(innerArgs, commas);
            }
            callee = CompleteRecoveredExpression(new Expr.New(innerCallee, innerTypeArgs, innerArgs, innerTypeArgNodes),
                start, repairs != _editorRecoveryCount);
            if (open is not null) RecordCallSyntax(callee, innerCallee, open, close?.Start < 0 ? null : close,
                commas ?? [], isNew: true, recovered: repairs != _editorRecoveryCount);
        }
        else
        {
            // Any PrimaryExpression: literals (`new true`, `new 1`), function/class
            // expressions (`new function() {}(...)`), identifiers, parenthesized exprs,
            // `this`, array/object literals, etc.
            callee = Primary();
        }

        // Member-access chain (no call args — those bind to the enclosing `new`).
        // Property-name position after `.` accepts any keyword (JS semantics).
        while (true)
        {
            if (Match(TokenType.DOT))
            {
                Token operation = Previous();
                Expr receiver = callee;
                Token name = ConsumeEditorMemberName("Expect identifier after '.' in new expression.");
                callee = CompleteRecoveredExpression(new Expr.Get(receiver, name), start,
                    name.Start < 0 && EditorRecoveryEnabled);
                RecordMemberSyntax(callee, receiver, name, operation.Span,
                    recovered: name.Start < 0 && EditorRecoveryEnabled);
            }
            else if (Match(TokenType.LEFT_BRACKET))
            {
                Token operation = Previous();
                Token key = Peek();
                Expr receiver = callee;
                Expr index = Expression();
                Consume(TokenType.RIGHT_BRACKET, "Expect ']' after index in new expression.");
                callee = CompleteExpression(new Expr.GetIndex(receiver, index), start);
                if (index is Expr.Literal && key.Type is TokenType.STRING or TokenType.NUMBER)
                    RecordMemberSyntax(callee, receiver, key, operation.Span, isIndex: true);
            }
            else
            {
                break;
            }
        }

        return callee;
    }

    private Expr ParseNewTarget(Token keyword)
    {
        Token property = ConsumePropertyName("Expect 'target' after 'new.'.");
        if (property.Lexeme != "target")
            throw new ParseError("'target' is the only valid meta property for 'new'.", "TS17012");
        return CompleteExpression(new Expr.NewTarget(keyword), keyword.Start);
    }

    private Expr Primary()
    {
        int start = CurrentSourceStart();
        Token first = Peek();
        return CompletePrimaryExpression(PrimaryCore(), start, first);
    }

    private Expr PrimaryCore()
    {
        if (Match(TokenType.FALSE)) return new Expr.Literal(false);
        if (Match(TokenType.TRUE)) return new Expr.Literal(true);
        if (Match(TokenType.NULL)) return new Expr.Literal(null);
        if (Match(TokenType.UNDEFINED)) return new Expr.Variable(Previous());
        if (Match(TokenType.NUMBER, TokenType.STRING, TokenType.BIGINT_LITERAL)) return new Expr.Literal(Previous().Literal);
        if (Match(TokenType.REGEX))
        {
            var value = (RegexLiteralValue)Previous().Literal!;
            return new Expr.RegexLiteral(value.Pattern, value.Flags);
        }
        if (Match(TokenType.THIS)) return new Expr.This(Previous());
        if (Match(TokenType.SUPER))
        {
            Token keyword = Previous();
            // The postfix parser builds a computed read around this lexical-home
            // marker; it must not evaluate the marker as a constructor call.
            if (Check(TokenType.LEFT_PAREN) || Check(TokenType.LEFT_BRACKET))
            {
                return new Expr.Super(keyword, null);
            }
            Token operation = Consume(TokenType.DOT, "Expect '.', '[' or '(' after 'super'.");
            Token method;
            if (AtEditorRecoveryBoundary())
            {
                method = ConsumeEditorMemberName("Expect superclass method name.");
            }
            else if (Match(TokenType.IDENTIFIER, TokenType.CONSTRUCTOR))
            {
                method = Previous();
            }
            else
            {
                throw new Exception("Expect superclass method name.");
            }
            bool recovered = method.Start < 0;
            var superMember = CompleteRecoveredExpression(new Expr.Super(keyword, method), keyword.Start, recovered);
            RecordMemberSyntax(superMember, superMember, method, operation.Span, recovered: recovered);
            return superMember;
        }

        // Dynamic imports and import.meta
        if (Match(TokenType.IMPORT))
        {
            Token keyword = Previous();

            if (Match(TokenType.DOT))
            {
                Token meta = ConsumePropertyName("Expect property name after 'import.'.");
                if (meta.Lexeme == "meta")
                    return new Expr.ImportMeta(keyword);
                if (meta.Lexeme == "source")
                    return ParseSourceImportCall(keyword);

                // Invalid `import.foo` forms are syntactically recoverable.
                // Record tsc's dedicated diagnostic and retain import.meta's
                // object shape so any following access is checked normally.
                bool call = Check(TokenType.LEFT_PAREN) || Check(TokenType.LESS) ||
                    (Check(TokenType.QUESTION_DOT) && CheckNext(TokenType.LEFT_PAREN));
                string suggestion = call ? "'meta', 'defer', or 'source'" : "'meta'";
                RecordErrorAt(meta.Line,
                    $"'{meta.Lexeme}' is not a valid meta-property for keyword 'import'. Did you mean {suggestion}?",
                    call ? "TS18061" : "TS17012");
                return new Expr.ImportMeta(keyword, IsInvalidProperty: true);
            }

            // Dynamic import: import(pathExpr)
            Consume(TokenType.LEFT_PAREN, "Expect '(' after 'import' for dynamic import.");
            Expr pathExpr = Expression();
            Consume(TokenType.RIGHT_PAREN, "Expect ')' after import path.");
            return new Expr.DynamicImport(keyword, pathExpr);
        }

        // Class expression: class [Name] { ... }
        if (Match(TokenType.CLASS))
        {
            return ClassExpression();
        }

        // Anonymous function expression: function(params) { body } or function name(params) { body }
        if (Match(TokenType.FUNCTION))
        {
            return FunctionExpression();
        }

        if (Match(TokenType.IDENTIFIER)) return new Expr.Variable(Previous());

        // Symbol and BigInt are special callable constructors
        if (Match(TokenType.SYMBOL, TokenType.BIGINT)) return new Expr.Variable(Previous());

        // Contextual keywords accepted as identifiers in expression context
        // (e.g. `module.exports = X` in CommonJS, `var type = typeof val` in npm packages).
        if (IsContextualKeyword(Peek().Type)
            && !(Check(TokenType.ASYNC)
                 && PeekNext().Type is TokenType.FUNCTION
                     or TokenType.LESS
                     or TokenType.LEFT_PAREN))
        {
            var token = Advance();
            return new Expr.Variable(new Token(TokenType.IDENTIFIER, token.Lexeme, null, token.Line, token.Start)
                { SourceIdentity = token.SourceIdentity });
        }

        if (Match(TokenType.LEFT_BRACKET))
        {
            List<Expr> elements = [];
            HashSet<int>? holeIndices = null;
            // Array literal supports holes (elisions): [,,1] or [,-0].
            // Leading/interior commas without a preceding element produce
            // holes (undefined literal + index in HoleIndices); a trailing
            // comma does not.
            while (!Check(TokenType.RIGHT_BRACKET))
            {
                if (Match(TokenType.COMMA))
                {
                    // Elided slot before anything — record a hole.
                    (holeIndices ??= []).Add(elements.Count);
                    elements.Add(new Expr.Literal(SharpTS.Runtime.Types.SharpTSUndefined.Instance));
                    continue;
                }

                if (Match(TokenType.DOT_DOT_DOT))
                {
                    int spreadStart = Previous().Start;
                    elements.Add(CompleteExpression(new Expr.Spread(Expression()), spreadStart));
                }
                else
                {
                    elements.Add(Expression());
                }

                // If next is `,`, consume and continue (may be trailing).
                if (!Match(TokenType.COMMA)) break;
            }
            bool hasTrailingComma = Previous().Type == TokenType.COMMA;
            Consume(TokenType.RIGHT_BRACKET, "Expect ']' after array elements.");
            var array = new Expr.ArrayLiteral(elements, holeIndices);
            if (hasTrailingComma) _literalsWithTrailingComma.Add(array);
            return array;
        }

        if (Match(TokenType.LEFT_BRACE))
        {
            List<Expr.Property> properties = [];
            if (!Check(TokenType.RIGHT_BRACE))
            {
                do
                {
                    // Handle trailing comma: { a: 1, b: 2, }
                    if (Check(TokenType.RIGHT_BRACE)) break;
                    int propertyStart = CurrentSourceStart();

                    // Check for spread: { ...obj }
                    if (Match(TokenType.DOT_DOT_DOT))
                    {
                        Expr spreadExpr = Expression();
                        properties.Add(new Expr.Property(null, spreadExpr, IsSpread: true));
                        continue;
                    }

                    // Generator / async method modifiers: { *gen() {} }, { async fn() {} },
                    // { async *gen() {} } and their computed/string/number-keyed forms (#757). The key
                    // forms below already dispatch to ParseObjectMethodShorthand on a following '(', so
                    // the modifiers just need to be threaded through. `async` is a modifier only when
                    // followed by a property-name start or `*`; otherwise it is a property named `async`
                    // ({ async }, { async: 1 }, { async() {} }).
                    bool isMethodAsync = false;
                    bool isMethodGenerator = false;
                    if (Check(TokenType.ASYNC) && (IsPropertyNameStart(PeekNext().Type) || PeekNext().Type == TokenType.STAR))
                    {
                        Advance();
                        isMethodAsync = true;
                    }
                    if (Match(TokenType.STAR))
                    {
                        isMethodGenerator = true;
                    }

                    // Accessor shorthand: { get foo() {} }, { set foo(v) {} }.
                    // Disambiguate from a property literally named `get`/`set`:
                    //   { get }       shorthand            (next is `,` or `}`)
                    //   { get: v }    explicit property    (next is `:`)
                    //   { get() {} }  method shorthand     (next is `(`)
                    // Only enter the accessor path when `get`/`set` is followed by
                    // a property-name starter (identifier, keyword, string, number,
                    // or `[` for a computed key).
                    if ((Check(TokenType.GET) || Check(TokenType.SET)) && IsPropertyNameStart(PeekNext().Type))
                    {
                        var kindToken = Advance(); // consume 'get' or 'set'
                        bool isGetter = kindToken.Type == TokenType.GET;

                        Expr.PropertyKey accessorKey;
                        if (Match(TokenType.LEFT_BRACKET))
                        {
                            Expr keyExpr = Expression();
                            Consume(TokenType.RIGHT_BRACKET, "Expect ']' after computed accessor key.");
                            accessorKey = new Expr.ComputedKey(keyExpr);
                        }
                        else if (Match(TokenType.STRING) || Match(TokenType.NUMBER))
                        {
                            accessorKey = new Expr.LiteralKey(Previous());
                        }
                        else
                        {
                            Token propName = ConsumePropertyName("Expect property name after 'get'/'set'.");
                            accessorKey = new Expr.IdentifierKey(propName);
                        }

                        int parameterStart = CurrentSourceStart();
                        Consume(TokenType.LEFT_PAREN, isGetter
                            ? "Expect '(' after getter name."
                            : "Expect '(' after setter name.");

                        List<Stmt.Parameter> accessorParams = [];
                        Stmt.Parameter? setterParam = null;
                        if (isGetter)
                        {
                            Consume(TokenType.RIGHT_PAREN, "Expect ')' after getter parameters (getters take no parameters).");
                        }
                        else
                        {
                            Token paramName = ConsumeIdentifierName("Expect setter parameter name.");
                            string? paramType = null;
                            TypeNode? paramTypeNode = null;
                            if (Match(TokenType.COLON))
                            {
                                paramType = ParseTypeAnnotation();
                                paramTypeNode = TakeTypeNode();
                            }
                            setterParam = new Stmt.Parameter(paramName, paramType, null, false, TypeAnnotationNode: paramTypeNode);
                            RecordEditorRange(setterParam, new SourceSpan(paramName.Start, ConsumedSourceEnd),
                                EditorSyntaxKind.ParameterList, EditorSyntaxRole.Parameter);
                            RecordEditorName(paramName, setterParam, EditorSyntaxRole.DeclarationName);
                            accessorParams.Add(setterParam);
                            Consume(TokenType.RIGHT_PAREN, "Expect ')' after setter parameter.");
                        }

                        int parameterEnd = ConsumedSourceEnd;
                        string? accessorReturnType = null;
                        TypeNode? accessorReturnTypeNode = null;
                        if (Match(TokenType.COLON))
                        {
                            accessorReturnType = ParseTypeAnnotation();
                            accessorReturnTypeNode = TakeTypeNode();
                        }

                        int headerEnd = ConsumedSourceEnd;
                        int bodyStart = CurrentSourceStart();
                        Consume(TokenType.LEFT_BRACE, isGetter
                            ? "Expect '{' before getter body."
                            : "Expect '{' before setter body.");
                        List<Stmt> accessorBody =
                            ParseFunctionExpressionBody(accessorParams);
                        accessorBody = VarHoister.Hoist(accessorBody, _spans);

                        var accessorExpr = new Expr.ArrowFunction(
                            Name: null,
                            TypeParams: null,
                            ThisType: null,
                            Parameters: accessorParams,
                            ExpressionBody: null,
                            BlockBody: accessorBody,
                            ReturnType: accessorReturnType,
                            HasOwnThis: true,
                            ReturnTypeNode: accessorReturnTypeNode
                        ) { IsMethod = true };
                        RecordFunctionExpressionSyntax(accessorExpr, propertyStart, parameterStart,
                            parameterEnd, headerEnd, bodyStart);
                        properties.Add(new Expr.Property(
                            accessorKey,
                            accessorExpr,
                            IsSpread: false,
                            Kind: isGetter ? Expr.ObjectPropertyKind.Getter : Expr.ObjectPropertyKind.Setter,
                            SetterParam: setterParam));
                        continue;
                    }

                    // Computed property key: { [expr]: value } or method shorthand { [expr]() {} }
                    if (Match(TokenType.LEFT_BRACKET))
                    {
                        Expr keyExpr = Expression();
                        Consume(TokenType.RIGHT_BRACKET, "Expect ']' after computed property key.");

                        if (Check(TokenType.LEFT_PAREN) || Check(TokenType.LESS))
                        {
                            var methodExpr = ParseObjectMethodShorthand(isMethodAsync, isMethodGenerator, propertyStart);
                            properties.Add(new Expr.Property(new Expr.ComputedKey(keyExpr), methodExpr));
                            continue;
                        }

                        // Regular computed property: { [expr]: value }
                        Consume(TokenType.COLON, "Expect ':' after computed property key.");
                        Expr computedValue = Expression();
                        properties.Add(new Expr.Property(new Expr.ComputedKey(keyExpr), computedValue));
                        continue;
                    }

                    // String literal key: { "key": value } or method shorthand { "key"() {} }
                    if (Match(TokenType.STRING))
                    {
                        Token stringKey = Previous();
                        var key = new Expr.LiteralKey(stringKey);

                        if (Check(TokenType.LEFT_PAREN) || Check(TokenType.LESS))
                        {
                            var methodExpr = ParseObjectMethodShorthand(isMethodAsync, isMethodGenerator, propertyStart);
                            properties.Add(new Expr.Property(key, methodExpr));
                            continue;
                        }

                        Consume(TokenType.COLON, "Expect ':' after string property key.");
                        Expr stringValue = Expression();
                        properties.Add(new Expr.Property(key, stringValue,
                            IsPrototypeSetter: stringKey.Literal is "__proto__"));
                        continue;
                    }

                    // Number literal key: { 123: value } or method shorthand { 123() {} }
                    if (Match(TokenType.NUMBER))
                    {
                        Token numberKey = Previous();
                        var key = new Expr.LiteralKey(numberKey);

                        if (Check(TokenType.LEFT_PAREN) || Check(TokenType.LESS))
                        {
                            var methodExpr = ParseObjectMethodShorthand(isMethodAsync, isMethodGenerator, propertyStart);
                            properties.Add(new Expr.Property(key, methodExpr));
                            continue;
                        }

                        Consume(TokenType.COLON, "Expect ':' after number property key.");
                        Expr numberValue = Expression();
                        properties.Add(new Expr.Property(key, numberValue));
                        continue;
                    }

                    // Parse regular identifier (including 'get' and 'set' as property names)
                    Token name = ConsumePropertyName("Expect property name.");
                    Expr value;
                    bool isShorthandDefault = false;
                    bool isPrototypeSetter = false;

                    if (Check(TokenType.LEFT_PAREN) || Check(TokenType.LESS))
                    {
                        // Method shorthand: { fn() {} }
                        value = ParseObjectMethodShorthand(isMethodAsync, isMethodGenerator, propertyStart);
                    }
                    else if (Match(TokenType.COLON))
                    {
                        // Explicit property: { x: value }
                        isPrototypeSetter = name.Lexeme == "__proto__";
                        value = Expression();
                    }
                    else if (Match(TokenType.EQUAL))
                    {
                        // Cover-grammar shorthand-with-default: `{ x = 5 }` (an ES CoverInitializedName).
                        // Only valid as an object DESTRUCTURING pattern; stored as `{ x: (x = 5) }` so the
                        // #754 assignment-destructuring lowering recovers the `(target, default)`. A
                        // pure-expression `{ x = 5 }` is rejected in CheckObject via IsShorthandDefault (#780).
                        value = CompleteExpression(new Expr.Assign(name, Expression()), name.Start);
                        RecordEditorName(name, value);
                        isShorthandDefault = true;
                    }
                    else
                    {
                        // Shorthand property: { x } -> { x: x }
                        value = CompletePrimaryExpression(new Expr.Variable(name), name.Start, name);
                    }

                    properties.Add(new Expr.Property(new Expr.IdentifierKey(name), value,
                        IsShorthandDefault: isShorthandDefault,
                        IsPrototypeSetter: isPrototypeSetter));
                } while (Match(TokenType.COMMA));
            }
            if (Check(TokenType.SEMICOLON))
            {
                // Recover an object-literal property terminated with `;`: keep the TS1005
                // grammar diagnostic, but consume the delimiter so declarations after the
                // object remain in the AST (tsc also continues past this error).
                RecordError("',' expected.", "TS1005");
                Advance();
            }
            bool hasTrailingComma = Previous().Type == TokenType.COMMA;
            Consume(TokenType.RIGHT_BRACE, "Expect '}' after object literal.");
            var obj = new Expr.ObjectLiteral(properties);
            if (hasTrailingComma) _literalsWithTrailingComma.Add(obj);
            return obj;
        }

        // async function expression: async function [name]() {} or async function*() {}
        // async arrow function:       async () => {} or async (x) => x
        // `async` is also a valid plain identifier (e.g. a destructured binding named `async`,
        // `if (async)`) when it isn't immediately followed by one of the tokens above — only
        // commit to the async-function forms when one of those follows.
        if (Check(TokenType.ASYNC) && Peek().Line == PeekNext().Line &&
            (PeekNext().Type == TokenType.FUNCTION || PeekNext().Type == TokenType.LESS || PeekNext().Type == TokenType.LEFT_PAREN))
        {
            var asyncCursor = SaveCursor();
            Advance(); // consume 'async'

            // `async function ...` is an async function expression — defer to the shared
            // FunctionExpression parser (which also handles the `*` for async generators),
            // mirroring the statement-level `async function` declaration path.
            if (Match(TokenType.FUNCTION))
            {
                return FunctionExpression(isAsync: true);
            }

            if (Check(TokenType.LESS))
            {
                Expr? genericArrow = TryParseGenericArrowFunction(isAsync: true);
                if (genericArrow != null) return genericArrow;
            }

            if (Match(TokenType.LEFT_PAREN))
            {
                Expr? arrowFunc = TryParseArrowFunction(isAsync: true);
                if (arrowFunc != null) return arrowFunc;
            }
            // Without an arrow this is the contextual identifier `async`,
            // possibly followed by an ordinary call or type argument list.
            RestoreCursor(asyncCursor);
            return new Expr.Variable(Advance());
        }
        if (Check(TokenType.ASYNC))
        {
            // Not followed by a function-introducing token — a bare reference to an identifier
            // named `async`.
            return new Expr.Variable(Advance());
        }

        if (Match(TokenType.LEFT_PAREN))
        {
            // Parenthesized async arrows are common in immediately-invoked
            // expressions: `(async () => { ... })()`. Parse this unambiguous
            // prefix before the ordinary parenthesized-arrow speculation;
            // otherwise the outer speculation can consume `async` as a
            // would-be parameter and leave the nested parameter list to the
            // grouping parser.
            if (Check(TokenType.ASYNC) && PeekNext().Type == TokenType.LEFT_PAREN && Peek().Line == PeekNext().Line)
            {
                int asyncStart = _current;
                Advance();
                Advance();
                Expr? asyncArrow = TryParseArrowFunction(isAsync: true);
                if (asyncArrow != null)
                {
                    Consume(TokenType.RIGHT_PAREN, "Expect ')' after async arrow function.");
                    return new Expr.Grouping(asyncArrow);
                }
                _current = asyncStart;
            }

            // Try to parse as arrow function first
            Expr? arrowFunc = TryParseArrowFunction(isAsync: false);
            if (arrowFunc != null) return arrowFunc;

            // Otherwise, parse as grouping (allows comma operator inside parens)
            Expr expr = CommaExpression();
            Consume(TokenType.RIGHT_PAREN, "Expect ')' after expression.");
            return new Expr.Grouping(expr);
        }

        // Template literals
        if (Match(TokenType.TEMPLATE_FULL))
        {
            var value = (TemplateStringValue)Previous().Literal!;
            // For untagged templates, an invalid escape (`\xtraordinary`, `\u{hello}`, ...) is a real
            // syntax error (TS1125) — but recoverable, not a reason to abort the whole file. Substitute
            // an empty string and let the checker report it against this line.
            if (value.Cooked == null)
            {
                return new Expr.TemplateLiteral([""], [], [Previous().Line]);
            }
            return new Expr.TemplateLiteral([value.Cooked], []);
        }
        if (Match(TokenType.TEMPLATE_HEAD))
        {
            return ParseTemplateLiteral();
        }

        throw new Exception("Expect expression.");
    }

    /// <summary>
    /// Parses an object-literal method-shorthand tail starting at <c>(</c>:
    /// the parameter list, optional return-type annotation, and brace body.
    /// Supports array/object destructuring patterns, rest parameters, default
    /// values, and an optional <c>this:</c> parameter (TypeScript).
    /// Returns an ArrowFunction with <c>HasOwnThis=true</c>.
    /// </summary>
    private Expr.ArrowFunction ParseObjectMethodShorthand(bool isAsync = false, bool isGenerator = false,
        int sourceStart = -1)
    {
        int start = sourceStart >= 0 ? sourceStart : CurrentSourceStart();
        List<TypeParam>? typeParams = ParseTypeParameters();
        int parameterStart = CurrentSourceStart();
        Consume(TokenType.LEFT_PAREN, "Expect '(' in method shorthand.");

        string? thisType = null;
        TypeNode? thisTypeNode = null;
        List<Stmt.Parameter> parameters = [];
        List<(Token SynthName, DestructurePattern Pattern)> destructuredParams = [];

        // Optional `this:` annotation parameter (TS).
        if (Check(TokenType.THIS))
        {
            Advance();
            Consume(TokenType.COLON, "Expect ':' after 'this' in this parameter.");
            thisType = ParseTypeAnnotation();
            thisTypeNode = TakeTypeNode();
            if (Check(TokenType.COMMA))
            {
                Advance();
            }
        }

        if (!Check(TokenType.RIGHT_PAREN))
        {
            do
            {
                // Destructuring patterns in method parameters
                // (e.g. yaml's `stringify({source, value}, ctx) {...}`).
                if (Check(TokenType.LEFT_BRACKET) || Check(TokenType.LEFT_BRACE))
                {
                    var (parameter, pattern) = ParseDestructuredParameter(parameters.Count);
                    parameters.Add(parameter);
                    destructuredParams.Add((parameter.Name, pattern));
                    continue;
                }

                bool isRest = Match(TokenType.DOT_DOT_DOT);
                Token paramName = ConsumeIdentifierName("Expect parameter name.");
                parameters.Add(ParseNamedRuntimeParameterTail(paramName, isRest));

                if (isRest && Check(TokenType.COMMA))
                {
                    throw new Exception("Parse Error: Rest parameter must be last.");
                }
            } while (Match(TokenType.COMMA));
        }
        Consume(TokenType.RIGHT_PAREN, "Expect ')' after method parameters.");
        int parameterEnd = ConsumedSourceEnd;

        string? returnType = null;
        TypeNode? returnTypeNode = null;
        if (Match(TokenType.COLON))
        {
            returnType = ParseTypeAnnotation();
            returnTypeNode = TakeTypeNode();
        }

        int headerEnd = ConsumedSourceEnd;
        int bodyStart = CurrentSourceStart();
        Consume(TokenType.LEFT_BRACE, "Expect '{' before method body.");
        List<Stmt> body = ParseFunctionExpressionBody(parameters);

        body = PrependDestructuringPrologue(destructuredParams, body);
        body = VarHoister.Hoist(body, _spans);

        var arrow = new Expr.ArrowFunction(
            Name: null,
            TypeParams: typeParams,
            ThisType: thisType,
            Parameters: parameters,
            ExpressionBody: null,
            BlockBody: body,
            ReturnType: returnType,
            HasOwnThis: true,
            IsAsync: isAsync,
            IsGenerator: isGenerator,
            ThisTypeNode: thisTypeNode,
            ReturnTypeNode: returnTypeNode) { IsMethod = true };
        RecordFunctionExpressionSyntax(arrow, start, parameterStart, parameterEnd, headerEnd, bodyStart);
        return arrow;
    }

    private Expr ParseTemplateLiteral()
    {
        var headValue = (TemplateStringValue)Previous().Literal!;
        List<string> strings = [];
        List<int>? invalidEscapeLines = null;
        void AddPart(TemplateStringValue value, int line)
        {
            if (value.Cooked == null)
            {
                strings.Add("");
                (invalidEscapeLines ??= []).Add(line);
            }
            else
            {
                strings.Add(value.Cooked);
            }
        }
        AddPart(headValue, Previous().Line);
        List<Expr> expressions = [];

        // Parse first expression
        expressions.Add(ParseTemplateInterpolation());

        // Parse middle parts
        while (Match(TokenType.TEMPLATE_MIDDLE))
        {
            AddPart((TemplateStringValue)Previous().Literal!, Previous().Line);
            expressions.Add(ParseTemplateInterpolation());
        }

        // Expect tail
        Consume(TokenType.TEMPLATE_TAIL, "Expect end of template literal.");
        AddPart((TemplateStringValue)Previous().Literal!, Previous().Line);

        return new Expr.TemplateLiteral(strings, expressions, invalidEscapeLines);
    }

    private Expr ParseTaggedTemplateLiteral(Expr tag)
    {
        if (Match(TokenType.TEMPLATE_FULL))
        {
            var value = (TemplateStringValue)Previous().Literal!;
            return new Expr.TaggedTemplateLiteral(
                tag,
                CookedStrings: [value.Cooked],
                RawStrings: [value.Raw],
                Expressions: []
            );
        }

        // Must be TEMPLATE_HEAD
        Advance(); // consume TEMPLATE_HEAD
        var firstValue = (TemplateStringValue)Previous().Literal!;
        List<string?> cooked = [firstValue.Cooked];
        List<string> raw = [firstValue.Raw];
        List<Expr> expressions = [];

        // Parse first expression
        expressions.Add(ParseTemplateInterpolation());

        // Parse middle parts
        while (Match(TokenType.TEMPLATE_MIDDLE))
        {
            var midValue = (TemplateStringValue)Previous().Literal!;
            cooked.Add(midValue.Cooked);
            raw.Add(midValue.Raw);
            expressions.Add(ParseTemplateInterpolation());
        }

        // Expect tail
        Consume(TokenType.TEMPLATE_TAIL, "Expect end of template literal.");
        var tailValue = (TemplateStringValue)Previous().Literal!;
        cooked.Add(tailValue.Cooked);
        raw.Add(tailValue.Raw);

        return new Expr.TaggedTemplateLiteral(tag, cooked, raw, expressions);
    }

    // Try to parse arrow function after seeing '('
    // Returns null if not an arrow function (caller should parse as grouping)
    private Expr? TryParseArrowFunction(bool isAsync = false)
    {
        int repairs = _editorRecoveryCount;
        Expr? expression = TryParseArrowFunctionCore(isAsync);
        if (expression is null) _editorRecoveryCount = repairs;
        return expression;
    }

    private Expr? TryParseArrowFunctionCore(bool isAsync)
    {
        int savedPosition = _current;
        ParserCursorCheckpoint savedCursor = SaveCursor();
        int parameterStart = Previous().Start;
        int start = isAsync && _current >= 2 && _tokens[_current - 2].Type == TokenType.ASYNC
            ? _tokens[_current - 2].Start : parameterStart;

        // Try to parse parameter list
        List<Stmt.Parameter> parameters = [];
        List<(Token SynthName, DestructurePattern Pattern)> destructuredParams = [];

        if (!Check(TokenType.RIGHT_PAREN))
        {
            // Must start with identifier (or contextual keyword usable as one), [, {, or ...
            if (!CanBeIdentifier(Peek().Type) &&
                !Check(TokenType.LEFT_BRACKET) && !Check(TokenType.LEFT_BRACE) && !Check(TokenType.DOT_DOT_DOT))
            {
                RestoreCursor(savedCursor);
                return null;
            }

            do
            {
                if (Check(TokenType.LEFT_BRACKET) || Check(TokenType.LEFT_BRACE))
                {
                    // Destructure parameter: ([a, b]) => ... / ({ x, y }) => ...
                    // Speculative: an invalid pattern (e.g. it's really an array/object literal
                    // in a grouping) must BACKTRACK, not throw — the shared component parses,
                    // this candidate parse owns the failure policy.
                    try
                    {
                        var (parameter, pattern) = ParseDestructuredParameter(parameters.Count);
                        parameters.Add(parameter);
                        destructuredParams.Add((parameter.Name, pattern));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        RestoreCursor(savedCursor);
                        return null;
                    }
                }
                else
                {
                    // Check for rest parameter
                    bool isRest = Match(TokenType.DOT_DOT_DOT);

                    if (!CanBeIdentifier(Peek().Type))
                    {
                        RestoreCursor(savedCursor);
                        return null;
                    }

                    Token paramTok = Advance();
                    Token paramName = paramTok.Type == TokenType.IDENTIFIER
                        ? paramTok
                        : new Token(TokenType.IDENTIFIER, paramTok.Lexeme, null, paramTok.Line, paramTok.Start)
                            { SourceIdentity = paramTok.SourceIdentity };
                    // The shared tail consumes '?'/type/default: (x?: T = v) => ...  (if this
                    // isn't an arrow, the outer speculative parse backtracks, so consuming here
                    // is safe).
                    parameters.Add(ParseNamedRuntimeParameterTail(paramName, isRest));

                    // Rest parameter must be last
                    if (isRest && Check(TokenType.COMMA))
                    {
                        RestoreCursor(savedCursor);
                        return null; // Invalid: rest must be last
                    }
                }
            } while (Match(TokenType.COMMA));
        }

        if (!Match(TokenType.RIGHT_PAREN))
        {
            RestoreCursor(savedCursor);
            return null;
        }

        int parameterEnd = ConsumedSourceEnd;

        // Check for optional return type
        string? returnType = null;
        TypeNode? returnTypeNode = null;
        if (Match(TokenType.COLON))
        {
            // This could be return type OR ternary colon - need to check for arrow after
            int beforeType = _current;
            try
            {
                returnType = ParseFunctionTypeAnnotation();
                returnTypeNode = TakeTypeNode();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                RestoreCursor(savedCursor);
                return null;
            }
        }

        // Async arrow headers cannot cross a line terminator before =>.
        if (isAsync && Previous().Line != Peek().Line)
        {
            RestoreCursor(savedCursor);
            return null;
        }

        // Must see '=>' for it to be an arrow function
        if (!Match(TokenType.ARROW))
        {
            RestoreCursor(savedCursor);
            return null;
        }

        int headerEnd = ConsumedSourceEnd;
        int bodyStart = CurrentSourceStart();

        // Parse body - either block or expression
        List<Stmt>? body = null;
        Expr? exprBody = null;

        if (Match(TokenType.LEFT_BRACE))
        {
            body = ParseFunctionExpressionBody(parameters);
        }
        else
        {
            exprBody = Expression();
        }

        // If we have destructured parameters, prepend desugaring to body
        if (destructuredParams.Count > 0)
        {
            if (body != null)
            {
                body = PrependDestructuringPrologue(destructuredParams, body);
            }
            else if (exprBody != null)
            {
                // For expression body, wrap in a block with prologue + return
                body = PrependDestructuringPrologue(destructuredParams,
                    [new Stmt.Return(new Token(TokenType.RETURN, "return", null, 0), exprBody)]);
                exprBody = null;
            }
        }

        // Validate duplicate parameter names in strict mode
        if (_isStrictMode)
        {
            ValidateNoDuplicateParameters(parameters);
        }

        if (body != null)
            body = VarHoister.Hoist(body, _spans);

        var arrow = new Expr.ArrowFunction(Name: null, TypeParams: null, ThisType: null, Parameters: parameters, ExpressionBody: exprBody, BlockBody: body, ReturnType: returnType, IsAsync: isAsync, ReturnTypeNode: returnTypeNode);
        RecordFunctionExpressionSyntax(arrow, start, parameterStart, parameterEnd, headerEnd, bodyStart);
        return arrow;
    }

    /// <summary>
    /// Tries to parse a generic arrow function starting with type parameters: &lt;T&gt;(x) => ...
    /// Returns null if not a generic arrow function (backtracking safe).
    /// </summary>
    private Expr? TryParseGenericArrowFunction(bool isAsync = false)
    {
        int repairs = _editorRecoveryCount;
        Expr? expression = TryParseGenericArrowFunctionCore(isAsync);
        if (expression is null) _editorRecoveryCount = repairs;
        return expression;
    }

    private Expr? TryParseGenericArrowFunctionCore(bool isAsync)
    {
        int savedPosition = _current;
        ParserCursorCheckpoint savedCursor = SaveCursor();
        try
        {
            List<TypeParam>? typeParams = ParseTypeParameters();
            if (typeParams == null || typeParams.Count == 0)
            {
                RestoreCursor(savedCursor);
                return null;
            }

            // In TSX a lone unconstrained `<T>` is committed to JSX, even when the
            // following tokens could form an arrow. A constraint, default, second type
            // parameter, or trailing comma disambiguates the construct as a generic arrow.
            // Preserve the token-level comma because ParseTypeParameters intentionally
            // does not retain whether a single-parameter list ended in one.
            bool hasTypeParameterComma = false;
            for (int i = savedPosition; i < _current; i++)
            {
                CheckCancellation();
                hasTypeParameterComma |= _tokens[i].Type == TokenType.COMMA;
            }
            if (_jsx is not null &&
                typeParams.Count == 1 &&
                typeParams[0].Constraint is null &&
                typeParams[0].Default is null &&
                !hasTypeParameterComma)
            {
                RestoreCursor(savedCursor);
                return null;
            }

            if (!Match(TokenType.LEFT_PAREN))
            {
                RestoreCursor(savedCursor);
                return null;
            }

            Expr? arrowExpr = TryParseArrowFunction(isAsync);
            if (arrowExpr is Expr.ArrowFunction arrow)
            {
                var genericArrow = arrow with { TypeParams = typeParams };
                CopyEditorSyntax(arrow, genericArrow);
                if (_editorFunctionHeaders?.TryGetValue(arrow, out var header) == true)
                    RecordFunctionExpressionSyntax(genericArrow,
                        _tokens[isAsync && savedPosition > 0 && _tokens[savedPosition - 1].Type == TokenType.ASYNC
                            ? savedPosition - 1 : savedPosition].Start,
                        header.ParameterStart, header.ParameterEnd, header.HeaderEnd, header.BodyStart);
                return genericArrow;
            }

            RestoreCursor(savedCursor);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            RestoreCursor(savedCursor);
            return null;
        }
    }

    /// <summary>
    /// Parses a function expression: function [name](params) { body }
    /// Supports optional name (for named function expressions), generator syntax (function*),
    /// this parameter, and type annotations.
    /// </summary>
    private Expr FunctionExpression(bool isAsync = false)
    {
        int start = isAsync && _current >= 2 ? _tokens[_current - 2].Start : Previous().Start;
        // Check for generator function: function* () { } (or async function* () {})
        bool isGenerator = Match(TokenType.STAR);

        // Optional function name (for named function expressions)
        // Named function expressions have their name visible inside the function body for recursion
        Token? functionName = null;
        if (Check(TokenType.IDENTIFIER))
        {
            functionName = Advance();
        }

        // Parse type parameters: function<T, U>(params) { }
        List<TypeParam>? typeParams = ParseTypeParameters();

        int parameterStart = CurrentSourceStart();
        Consume(TokenType.LEFT_PAREN, "Expect '(' after function name.");
        List<Stmt.Parameter> parameters = [];
        List<(Token SynthName, DestructurePattern Pattern)> destructuredParams = [];

        // Check for 'this' parameter (explicit this type annotation)
        string? thisType = null;
        TypeNode? thisTypeNode = null;
        if (Check(TokenType.THIS))
        {
            Advance(); // consume 'this'
            if (Match(TokenType.COLON))
            {
                thisType = ParseTypeAnnotation();
                thisTypeNode = TakeTypeNode();
            }
            // If there are more parameters, consume the comma
            if (Check(TokenType.COMMA))
            {
                Advance();
            }
        }

        if (!Check(TokenType.RIGHT_PAREN))
        {
            do
            {
                // Handle trailing comma: function(a, b,) {}
                if (Check(TokenType.RIGHT_PAREN)) break;

                // Check for destructuring pattern parameter
                if (Check(TokenType.LEFT_BRACKET) || Check(TokenType.LEFT_BRACE))
                {
                    // function([a, b]) {} / function({ x, y }) {}
                    var (parameter, pattern) = ParseDestructuredParameter(parameters.Count);
                    parameters.Add(parameter);
                    destructuredParams.Add((parameter.Name, pattern));
                }
                else
                {
                    // Check for rest parameter
                    bool isRest = Match(TokenType.DOT_DOT_DOT);

                    Token paramName = ConsumeIdentifierName("Expect parameter name.");
                    parameters.Add(ParseNamedRuntimeParameterTail(paramName, isRest));

                    // Rest parameter must be last
                    if (isRest && Check(TokenType.COMMA))
                    {
                        throw new Exception("Parse Error: Rest parameter must be last.");
                    }
                }
            } while (Match(TokenType.COMMA));
        }
        Consume(TokenType.RIGHT_PAREN, "Expect ')' after parameters.");
        int parameterEnd = ConsumedSourceEnd;

        string? returnType = null;
        TypeNode? returnTypeNode = null;
        if (Match(TokenType.COLON))
        {
            returnType = ParseTypeAnnotation();
            returnTypeNode = TakeTypeNode();
        }

        int headerEnd = ConsumedSourceEnd;
        int bodyStart = CurrentSourceStart();
        Consume(TokenType.LEFT_BRACE, "Expect '{' before function body.");
        List<Stmt> body = ParseFunctionExpressionBody(parameters);

        // Prepend destructuring statements for patterned parameters
        body = PrependDestructuringPrologue(destructuredParams, body);

        body = VarHoister.Hoist(body, _spans);

        // Return as ArrowFunction with block body (HasOwnThis=true for function expressions)
        var arrow = new Expr.ArrowFunction(
            Name: functionName,
            TypeParams: typeParams,
            ThisType: thisType,
            Parameters: parameters,
            ExpressionBody: null,
            BlockBody: body,
            ReturnType: returnType,
            HasOwnThis: true,
            IsAsync: isAsync,
            IsGenerator: isGenerator,
            ThisTypeNode: thisTypeNode,
            ReturnTypeNode: returnTypeNode
        );
        RecordFunctionExpressionSyntax(arrow, start, parameterStart, parameterEnd, headerEnd, bodyStart);
        return arrow;
    }

    // Parse function type annotation like "(number) => number" or "(this: Window, e: Event) => void"
    private string ParseFunctionTypeAnnotation()
    {
        // Check if it's a function type: (params) => returnType
        if (Check(TokenType.LEFT_PAREN))
        {
            Advance(); // consume '('
            return ParseFunctionTypeBody();
        }

        // Otherwise regular type
        return ParseTypeAnnotation();
    }
}
