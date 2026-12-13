namespace SharpTS.Parsing;

public partial class Parser
{
    private bool IsConstructorPropertyName()
        => Check(TokenType.CONSTRUCTOR)
            || Check(TokenType.STRING) && Peek().Literal is "constructor";

    private static bool IsContextualClassDeclarationName(TokenType type) => type switch
    {
        // These identifier-like type keywords cannot introduce a class (TS2414).
        TokenType.TYPE_STRING or TokenType.TYPE_NUMBER or TokenType.TYPE_BOOLEAN or
        TokenType.TYPE_SYMBOL or TokenType.TYPE_BIGINT or TokenType.UNKNOWN or
        TokenType.NEVER or TokenType.UNDEFINED => false,
        _ => IsContextualKeyword(type),
    };

    private Token ConsumeClassDeclarationName()
    {
        if (Check(TokenType.IDENTIFIER)) return Advance();
        Token written = Peek();
        if (!IsContextualClassDeclarationName(written.Type))
            throw new Exception("Expect class name.");
        Advance();
        return AliasEditorToken(new Token(TokenType.IDENTIFIER, written.Lexeme, null, written.Line, written.Start)
        {
            SourceIdentity = written.SourceIdentity,
            SourceOrderOffset = written.SourceOrderOffset,
        }, written);
    }

    private Token ParseQualifiedImplementedTypeName()
    {
        Token first = ConsumeIdentifierName("Expect interface name.");
        string name = first.Lexeme;
        while (Match(TokenType.DOT))
            name += "." + ConsumeIdentifierName(
                "Expect identifier after '.' in implemented type.").Lexeme;
        return new Token(TokenType.IDENTIFIER, name, null, first.Line);
    }

    private Stmt ClassDeclaration(bool isAbstract, List<Decorator>? classDecorators = null, bool isDeclare = false)
    {
        int headerStart = _current > 0 ? _tokens[_current - 1].Start : CurrentSourceStart();
        Token name = ConsumeClassDeclarationName();
        var parts = ParseClassContents(isExpression: false, isAbstract, isAmbient: isDeclare || _isDeclarationFile);
        var declaration = new Stmt.Class(name, parts.TypeParams, parts.Superclass, parts.SuperclassTypeArgs,
            parts.Methods, parts.Fields, parts.Accessors, parts.AutoAccessors, parts.Interfaces, parts.InterfaceTypeArgs,
            isAbstract, classDecorators, parts.IsAmbient, parts.StaticInitializers, parts.IndexSignatures,
            parts.SuperclassTypeArgNodes, parts.InterfaceTypeArgNodes);
        RecordClassSyntax(declaration, name, headerStart, parts.BodyStart, ConsumedSourceEnd);
        return declaration;
    }

    private Expr ClassExpression()
    {
        int headerStart = _current > 0 ? _tokens[_current - 1].Start : CurrentSourceStart();
        // A class expression's optional name is local to the class.
        Token? name = Match(TokenType.IDENTIFIER) ? Previous() : null;
        var parts = ParseClassContents(isExpression: true);
        var expression = new Expr.ClassExpr(name, parts.TypeParams, parts.Superclass, parts.SuperclassTypeArgs,
            parts.Methods, parts.Fields, parts.Accessors, parts.AutoAccessors, parts.Interfaces, parts.InterfaceTypeArgs,
            IsAbstract: false, parts.StaticInitializers, parts.SuperclassTypeArgNodes, parts.InterfaceTypeArgNodes,
            parts.IndexSignatures);
        RecordClassSyntax(expression, name, headerStart, parts.BodyStart, ConsumedSourceEnd);
        return expression;
    }

    // Local to one parse, including when a class expression is nested in another class member.
    private sealed class ClassParts(bool isExpression, bool isAbstract, bool isAmbient)
    {
        public bool IsExpression { get; } = isExpression;
        public bool IsAbstract { get; } = isAbstract;
        public bool IsAmbient { get; } = isAmbient;
        public int BodyStart;
        public List<TypeParam>? TypeParams;
        public Expr? Superclass;
        public List<string>? SuperclassTypeArgs;
        public List<TypeNode?>? SuperclassTypeArgNodes;
        public List<Token>? Interfaces;
        public List<List<string>>? InterfaceTypeArgs;
        public List<List<TypeNode?>>? InterfaceTypeArgNodes;
        public readonly List<Stmt.Function> Methods = [];
        public readonly List<Stmt.Field> Fields = [];
        public List<Stmt.Accessor>? Accessors;
        public List<Stmt.AutoAccessor>? AutoAccessors;
        public List<Stmt.IndexSignature>? IndexSignatures;
        public List<Stmt>? StaticInitializers;

        public void AddField(Stmt.Field field)
        {
            Fields.Add(field);
            if (field.IsStatic) (StaticInitializers ??= []).Add(field);
        }
    }

    private ClassParts ParseClassContents(bool isExpression, bool isAbstract = false, bool isAmbient = false)
    {
        var parts = new ClassParts(isExpression, isAbstract, isAmbient) { TypeParams = ParseTypeParameters() };
        if (Match(TokenType.EXTENDS))
        {
            parts.Superclass = Call();
            parts.SuperclassTypeArgs = TryParseTypeArguments(out parts.SuperclassTypeArgNodes);
        }

        if (Match(TokenType.IMPLEMENTS))
        {
            parts.Interfaces = [];
            parts.InterfaceTypeArgs = [];
            parts.InterfaceTypeArgNodes = [];
            do
            {
                parts.Interfaces.Add(ParseQualifiedImplementedTypeName());
                parts.InterfaceTypeArgs.Add(TryParseTypeArguments(out var nodes) ?? []);
                parts.InterfaceTypeArgNodes.Add(nodes ?? []);
            } while (Match(TokenType.COMMA));
        }

        parts.BodyStart = Consume(TokenType.LEFT_BRACE, "Expect '{' before class body.").Start;
        if (isAmbient) _ambientClassDepth++;
        try
        {
            ParseClassMembers(parts);
        }
        finally
        {
            if (isAmbient) _ambientClassDepth--;
        }

        ValidatePrivateAccessorNames(parts.Methods, parts.Fields);
        Consume(TokenType.RIGHT_BRACE, "Expect '}' after class body.");
        return parts;
    }

    private void ParseClassMembers(ClassParts parts)
    {
        while (!Check(TokenType.RIGHT_BRACKET) && !Check(TokenType.RIGHT_BRACE) && !IsAtEnd())
        {
            if (Match(TokenType.SEMICOLON)) continue;
            try
            {
                ParseClassMember(parts);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                RecordError(ex.Message);
                SynchronizeInClassBody();
            }
            if (_diagnostics.HitErrorLimit) break;
        }
    }

    // A closing brace terminates a final bare field through automatic semicolon insertion.
    private static bool IsFieldDeclarationOpener(TokenType type) =>
        type is TokenType.COLON or TokenType.QUESTION or TokenType.BANG or
            TokenType.EQUAL or TokenType.SEMICOLON or TokenType.RIGHT_BRACE;

    private static bool IsMethodOrFieldOpener(TokenType type) =>
        type is TokenType.LEFT_PAREN or TokenType.LESS || IsFieldDeclarationOpener(type);

    private struct ClassMemberModifiers
    {
        public List<Decorator>? Decorators;
        public AccessModifier? ExplicitAccess;
        public bool IsStatic;
        public bool IsReadonly;
        public bool IsAbstract;
        public bool IsOverride;
        public bool IsAsync;
        public bool IsDeclare;
        public bool IsGenerator;

        public readonly AccessModifier Access => ExplicitAccess ?? AccessModifier.Public;
        public readonly bool HasNonStaticModifiers =>
            ExplicitAccess.HasValue || IsReadonly || IsAbstract || IsOverride || IsAsync || IsDeclare;
    }

    private ClassMemberModifiers ParseClassMemberModifiers(ClassParts parts, out string? error)
    {
        // Defer the first error until we know whether a static block needs to be consumed.
        error = null;
        var modifiers = new ClassMemberModifiers
        {
            Decorators = parts.IsExpression ? null : ParseDecorators()
        };

        // A contextual keyword can also be a method name or a final bare field.
        while (!IsMethodOrFieldOpener(PeekNext().Type) &&
               Match(TokenType.PUBLIC, TokenType.PRIVATE, TokenType.PROTECTED, TokenType.STATIC,
                   TokenType.READONLY, TokenType.ABSTRACT, TokenType.OVERRIDE, TokenType.ASYNC, TokenType.DECLARE))
        {
            switch (Previous().Type)
            {
                case TokenType.PUBLIC: modifiers.ExplicitAccess = AccessModifier.Public; break;
                case TokenType.PRIVATE: modifiers.ExplicitAccess = AccessModifier.Private; break;
                case TokenType.PROTECTED: modifiers.ExplicitAccess = AccessModifier.Protected; break;
                case TokenType.STATIC:
                    if (modifiers.IsOverride)
                        error = "Parse Error: 'static' modifier must precede 'override' modifier.";
                    modifiers.IsStatic = true;
                    break;
                case TokenType.READONLY: modifiers.IsReadonly = true; break;
                case TokenType.ABSTRACT: modifiers.IsAbstract = true; break;
                case TokenType.OVERRIDE: modifiers.IsOverride = true; break;
                case TokenType.ASYNC: modifiers.IsAsync = true; break;
                case TokenType.DECLARE: modifiers.IsDeclare = true; break;
            }
        }

        if (modifiers.IsAbstract && !parts.IsAbstract)
            error ??= "Parse Error: Abstract methods can only appear within an abstract class.";
        if (modifiers.IsAbstract && modifiers.IsStatic)
            error ??= "Parse Error: A method cannot be both abstract and static.";
        if (modifiers.IsOverride && parts.Superclass == null)
            error ??= "Parse Error: Cannot use 'override' modifier in a class that does not extend another class.";
        if (modifiers.IsDeclare && modifiers.IsAbstract)
            error ??= "Parse Error: 'declare' modifier cannot be used with 'abstract'.";
        if (modifiers.IsDeclare && modifiers.IsOverride)
            error ??= "Parse Error: 'declare' modifier cannot be used with 'override'.";

        return modifiers;
    }

    private void ParseClassMember(ClassParts parts)
    {
        var modifiers = ParseClassMemberModifiers(parts, out string? error);
        if (modifiers.IsStatic && Check(TokenType.LEFT_BRACE))
        {
            ParseStaticBlock(parts, modifiers, error);
            return;
        }
        if (error != null) throw new Exception(error);

        modifiers.IsGenerator = Match(TokenType.STAR);
        // Before a field or method continuation, accessor, get and set are names.
        if (!IsMethodOrFieldOpener(PeekNext().Type))
        {
            if (Check(TokenType.ACCESSOR))
            {
                var accessor = ParseAutoAccessor(modifiers);
                (parts.AutoAccessors ??= []).Add(accessor);
                // Declarations initialize static auto-accessors separately.
                if (parts.IsExpression && accessor.IsStatic)
                    (parts.StaticInitializers ??= []).Add(accessor);
                return;
            }
            if (Check(TokenType.GET) || Check(TokenType.SET))
            {
                ParseClassAccessor(parts, modifiers);
                return;
            }
        }

        if (Check(TokenType.PRIVATE_IDENTIFIER))
        {
            ParsePrivateClassMember(parts, modifiers);
        }
        else if (Check(TokenType.LEFT_BRACKET))
        {
            if (TryParseClassIndexSignature(modifiers.IsStatic, modifiers.IsReadonly) is { } signature)
                (parts.IndexSignatures ??= []).Add(signature);
            else
                ParseComputedClassMember(parts, modifiers);
        }
        else if (IsPropertyNameStart(Peek().Type) && IsFieldDeclarationOpener(PeekNext().Type) &&
                 !(PeekNext().Type == TokenType.QUESTION && PeekAt(2).Type is TokenType.LEFT_PAREN or TokenType.LESS))
        {
            // Consuming a literal normalizes its key and aliases the written token for the editor.
            bool literal = Peek().Type is TokenType.STRING or TokenType.NUMBER;
            var name = ConsumePropertyNameOrLiteral("Expect field name.");
            ParseClassField(parts, modifiers, name, isLiteralName: literal);
        }
        else
        {
            ParseClassMethod(parts, modifiers);
        }
    }

    private void ParseStaticBlock(ClassParts parts, ClassMemberModifiers modifiers, string? error)
    {
        if (modifiers.HasNonStaticModifiers)
            error ??= $"Parse Error at line {Previous().Line}: Static blocks cannot have access modifiers or other keywords.";
        else if (modifiers.Decorators != null)
            error = $"Parse Error at line {Previous().Line}: Static blocks cannot have decorators.";
        if (error != null) RecordError(error);

        // Consume even an invalid block so its closing brace cannot end the class during recovery.
        var open = Consume(TokenType.LEFT_BRACE, "Expect '{' after 'static'.");
        var body = Block();
        if (error != null) return;
        var block = new Stmt.StaticBlock(body);
        RecordEditorRange(block, new SourceSpan(open.Start, ConsumedSourceEnd), EditorSyntaxKind.Block, EditorSyntaxRole.Body);
        (parts.StaticInitializers ??= []).Add(block);
    }

    // Take the structured node before an initializer or method body parses another annotation.
    private (string? Text, TypeNode? Node) ParseClassAnnotation()
    {
        if (!Match(TokenType.COLON)) return (null, null);
        string text = ParseTypeAnnotation();
        return (text, TakeTypeNode());
    }

    private void ParseClassField(ClassParts parts, ClassMemberModifiers modifiers, Token name,
        bool isLiteralName = false, Expr? computedKey = null)
    {
        if (modifiers.IsGenerator)
            throw new Exception($"Parse Error at line {name.Line}: Generator marker '*' can only be used with methods, not fields.");

        bool isPrivate = name.Type == TokenType.PRIVATE_IDENTIFIER;
        bool optional = !isPrivate && Match(TokenType.QUESTION);
        bool definite = computedKey == null && Match(TokenType.BANG);
        if (optional && definite)
            throw new Exception($"Parse Error at line {name.Line}: A property cannot be both optional and have a definite assignment assertion.");

        var (type, typeNode) = ParseClassAnnotation();
        Expr? initializer = null;
        if (Match(TokenType.EQUAL))
        {
            if (modifiers.IsDeclare)
                throw new Exception($"Parse Error at line {name.Line}: 'declare' fields cannot have an initializer.");
            initializer = Expression();
        }

        if (definite && initializer != null)
            throw new Exception($"Parse Error at line {name.Line}: Definite assignment assertion '!' cannot be used with an initializer.");

        if (parts.IsAmbient)
            Match(TokenType.SEMICOLON);
        else
            ConsumeSemicolon(isPrivate ? "Expect ';' after private field declaration." :
                computedKey != null ? "Expect ';' after computed property field declaration." : "Expect ';' after field declaration.");

        var field = new Stmt.Field(name, type, initializer, modifiers.IsStatic, modifiers.Access,
            modifiers.IsReadonly, optional, definite, modifiers.Decorators, IsPrivate: isPrivate,
            IsDeclare: modifiers.IsDeclare || (parts.IsAmbient && computedKey != null),
            ComputedKey: computedKey, TypeAnnotationNode: typeNode, IsLiteralName: isLiteralName);
        RecordWrittenMember(field, name);
        parts.AddField(field);
    }

    private Stmt.AutoAccessor ParseAutoAccessor(ClassMemberModifiers modifiers)
    {
        if (modifiers.IsGenerator)
            throw new Exception($"Parse Error at line {Peek().Line}: Auto-accessors cannot be generators.");
        if (modifiers.IsAbstract)
            throw new Exception($"Parse Error at line {Peek().Line}: An auto-accessor cannot be abstract.");

        Advance(); // accessor
        if (Check(TokenType.PRIVATE_IDENTIFIER))
            throw new Exception($"Parse Error at line {Peek().Line}: Auto-accessors cannot use private identifiers (#name).");

        Token name = Consume(TokenType.IDENTIFIER, "Expect property name after 'accessor'.");
        var (type, typeNode) = ParseClassAnnotation();
        Expr? initializer = Match(TokenType.EQUAL) ? Expression() : null;
        ConsumeSemicolon("Expect ';' after auto-accessor declaration.");

        var accessor = new Stmt.AutoAccessor(name, type, initializer, modifiers.IsStatic, modifiers.Access,
            modifiers.IsReadonly, modifiers.IsOverride, modifiers.Decorators, typeNode);
        RecordWrittenMember(accessor, name);
        return accessor;
    }

    private void ParseClassAccessor(ClassParts parts, ClassMemberModifiers modifiers)
    {
        if (modifiers.IsGenerator)
            throw new Exception($"Parse Error at line {Peek().Line}: Getters and setters cannot be generators.");

        Token kind = Advance();
        if (Match(TokenType.PRIVATE_IDENTIFIER))
        {
            parts.Methods.Add(ParsePrivateClassAccessor(kind, Previous(), modifiers.IsStatic, parts.IsAmbient,
                modifiers.HasNonStaticModifiers || modifiers.Decorators != null));
            return;
        }

        var (name, computedKey) = ParseAccessorName();
        Token open = Consume(TokenType.LEFT_PAREN, "Expect '(' after accessor name.");
        Stmt.Parameter? setterParam = null;
        if (kind.Type == TokenType.SET)
        {
            Token paramName = Consume(TokenType.IDENTIFIER, "Expect parameter name in setter.");
            var (type, typeNode) = ParseClassAnnotation();
            setterParam = new Stmt.Parameter(paramName, type, null, TypeAnnotationNode: typeNode);
            RecordEditorRange(setterParam, new SourceSpan(paramName.Start, ConsumedSourceEnd), EditorSyntaxKind.Name, EditorSyntaxRole.Parameter);
            RecordEditorName(paramName, setterParam, EditorSyntaxRole.DeclarationName);
        }

        Token close = Consume(TokenType.RIGHT_PAREN, "Expect ')' after accessor parameters.");
        var (returnType, returnTypeNode) = ParseClassAnnotation();
        List<Stmt> body;
        SourceSpan? bodySpan = null;
        if (parts.IsAmbient || modifiers.IsAbstract)
        {
            if (parts.IsAmbient) Match(TokenType.SEMICOLON);
            else ConsumeSemicolon("Expect ';' after abstract accessor declaration.");
            body = [];
        }
        else
        {
            Token bodyOpen = Consume(TokenType.LEFT_BRACE, "Expect '{' before accessor body.");
            body = VarHoister.Hoist(Block(), _spans);
            bodySpan = new SourceSpan(bodyOpen.Start, ConsumedSourceEnd);
        }

        var accessor = new Stmt.Accessor(name, kind, setterParam, body, returnType, modifiers.Access,
            modifiers.IsAbstract, modifiers.IsOverride, modifiers.Decorators, modifiers.IsStatic, computedKey, returnTypeNode);
        RecordWrittenMember(accessor, name);
        RecordAccessorSyntax(accessor, kind, open, close, bodySpan);
        (parts.Accessors ??= []).Add(accessor);
    }

    private void ParsePrivateClassMember(ClassParts parts, ClassMemberModifiers modifiers)
    {
        if (modifiers.ExplicitAccess.HasValue || modifiers.Decorators != null)
            throw new Exception($"Parse Error at line {Peek().Line}: ES2022 private fields (#name) cannot have access modifiers or decorators.");
        if (modifiers.IsDeclare)
            throw new Exception($"Parse Error at line {Peek().Line}: 'declare' modifier cannot be used with private fields (#name).");

        Token name = Advance();
        if (!Check(TokenType.LEFT_PAREN) && !Check(TokenType.LESS))
        {
            ParseClassField(parts, modifiers, name);
            return;
        }

        var typeParams = ParseTypeParameters();
        Token open = Consume(TokenType.LEFT_PAREN, "Expect '(' after private method name.");
        var (parameters, destructured, thisType, thisTypeNode) =
            ParseRuntimeParameters(allowParameterDecoratorsAndProperties: false);
        Token close = Consume(TokenType.RIGHT_PAREN, "Expect ')' after parameters.");
        var (returnType, returnTypeNode) = ParseClassAnnotation();

        Token bodyOpen = Consume(TokenType.LEFT_BRACE, "Expect '{' before private method body.");
        var body = PrependDestructuringPrologue(destructured, Block());
        var method = new Stmt.Function(name, typeParams, thisType, parameters, body, returnType,
            modifiers.IsStatic, IsOverride: modifiers.IsOverride, IsAsync: modifiers.IsAsync,
            IsGenerator: modifiers.IsGenerator, IsPrivate: true, ThisTypeNode: thisTypeNode);
        AttachEditorSyntax(method, thisTypeNode);
        AttachEditorSyntax(method, returnTypeNode);
        RecordFunctionSyntax(method, name.Start, open, close, bodyOpen.Start, new SourceSpan(bodyOpen.Start, ConsumedSourceEnd));
        parts.Methods.Add(method);
    }

    private void ParseComputedClassMember(ClassParts parts, ClassMemberModifiers modifiers)
    {
        Advance(); // [
        Expr key = Expression();
        Token close = Consume(TokenType.RIGHT_BRACKET, "Expect ']' after computed property name.");
        var name = new Token(TokenType.IDENTIFIER, "<computed>", null, close.Line, close.Start);

        if (Check(TokenType.LEFT_PAREN) || Check(TokenType.LESS))
            ParseClassMethod(parts, modifiers, (name, key));
        else
            ParseClassField(parts, modifiers, name, computedKey: key);
    }

    private void ParseClassMethod(ClassParts parts, ClassMemberModifiers modifiers,
        (Token Name, Expr ComputedKey)? computedMethod = null)
    {
        if (modifiers.IsDeclare)
            throw new Exception("Parse Error: 'declare' modifier is only valid on fields, not methods.");

        bool isConstructor = computedMethod == null && IsConstructorPropertyName();
        if (isConstructor)
        {
            if (modifiers.IsAbstract)
                throw new Exception("Parse Error: A constructor cannot be abstract.");
            if (modifiers.IsOverride)
                throw new Exception("Parse Error: A constructor cannot use the 'override' modifier.");
            if (modifiers.IsAsync && !modifiers.IsStatic)
                throw new Exception("Parse Error: A constructor cannot be async.");
            if (modifiers.IsGenerator)
                throw new Exception("Parse Error: A constructor cannot be a generator.");
        }

        if (modifiers.IsAbstract && computedMethod == null)
        {
            parts.Methods.Add(ParseAbstractClassMethod(modifiers));
            return;
        }

        var original = (Stmt.Function)FunctionDeclaration(isConstructor ? "constructor" : "method",
            modifiers.IsAsync, modifiers.IsGenerator, isDeclare: parts.IsAmbient, computedMethod: computedMethod);
        var method = original with
        {
            IsStatic = modifiers.IsStatic, Access = modifiers.Access,
            IsOverride = modifiers.IsOverride, Decorators = modifiers.Decorators
        };
        CopyEditorSyntax(original, method);
        parts.Methods.Add(method);

        if (!isConstructor) return;
        foreach (var param in method.Parameters)
        {
            if (!param.IsParameterProperty) continue;
            if (parts.Fields.Any(f => f.Name.Lexeme == param.Name.Lexeme))
                throw new Exception($"Parse Error: Parameter property '{param.Name.Lexeme}' conflicts with existing field declaration.");
            parts.AddField(CreateParameterPropertyField(param));
        }
    }

    private Stmt.Function ParseAbstractClassMethod(ClassMemberModifiers modifiers)
    {
        int start = CurrentSourceStart();
        Token name = ConsumePropertyNameOrLiteral("Expect method name.");
        var typeParams = ParseTypeParameters();
        Token open = Consume(TokenType.LEFT_PAREN, "Expect '(' after method name.");

        string? thisType = null;
        TypeNode? thisTypeNode = null;
        if (Match(TokenType.THIS))
        {
            Consume(TokenType.COLON, "Expect ':' after 'this' in this parameter.");
            thisType = ParseTypeAnnotation();
            thisTypeNode = TakeTypeNode();
            Match(TokenType.COMMA);
        }

        var parameters = ParseMethodParameters();
        Token close = Consume(TokenType.RIGHT_PAREN, "Expect ')' after parameters.");
        var (returnType, returnTypeNode) = ParseClassAnnotation();
        ConsumeSemicolon("Expect ';' after abstract method declaration.");

        var method = new Stmt.Function(name, typeParams, thisType, parameters, null, returnType,
            modifiers.IsStatic, modifiers.Access, IsAbstract: true, IsOverride: modifiers.IsOverride,
            IsAsync: modifiers.IsAsync, IsGenerator: modifiers.IsGenerator, Decorators: modifiers.Decorators);
        AttachEditorSyntax(method, thisTypeNode);
        AttachEditorSyntax(method, returnTypeNode);
        RecordFunctionSyntax(method, start, open, close, ConsumedSourceEnd, null);
        return method;
    }

    /// <summary>
    /// Probes for a class index signature: <c>[key: string|number|symbol]: ValueType</c>.
    /// Must be called positioned at the opening <c>[</c>. On a match, consumes the whole signature
    /// (and its terminator) and returns the parsed <see cref="Stmt.IndexSignature"/>; on no match,
    /// restores position and returns null so the caller can fall through to computed-property-name
    /// parsing.
    /// </summary>
    private Stmt.IndexSignature? TryParseClassIndexSignature(bool isStatic, bool isReadonly)
    {
        int saved = _current;

        if (!Match(TokenType.LEFT_BRACKET)) { _current = saved; return null; }
        if (!Check(TokenType.IDENTIFIER)) { _current = saved; return null; }
        Token keyName = Advance(); // key name
        if (!Match(TokenType.COLON)) { _current = saved; return null; }
        if (!Match(TokenType.TYPE_STRING, TokenType.TYPE_NUMBER, TokenType.TYPE_SYMBOL))
        {
            _current = saved;
            return null;
        }
        TokenType keyType = Previous().Type;
        if (!Match(TokenType.RIGHT_BRACKET)) { _current = saved; return null; }
        if (!Match(TokenType.COLON)) { _current = saved; return null; }

        string valueType = ParseTypeAnnotation();
        TypeNode? valueTypeNode = TakeTypeNode();
        ConsumeSemicolon("Expect ';' after index signature.");
        var signature = new Stmt.IndexSignature(keyName, keyType, valueType, valueTypeNode, isStatic, isReadonly);
        if (EditorSyntaxEnabled)
        {
            var span = new SourceSpan(_tokens[saved].Start, ConsumedSourceEnd);
            _spans.Record(signature, span);
            RecordEditorRange(signature, span, EditorSyntaxKind.Type);
            RecordEditorName(keyName, signature, EditorSyntaxRole.DeclarationName);
        }
        return signature;
    }

    /// <summary>
    /// Synchronizes within a class body, stopping at member boundaries or the closing brace.
    /// </summary>
    private void SynchronizeInClassBody()
    {
        while (!IsAtEnd())
        {
            // Stop at closing brace (end of class body)
            if (Check(TokenType.RIGHT_BRACE)) return;

            // Check if we're at a token that starts a new member
            switch (Peek().Type)
            {
                case TokenType.PUBLIC:
                case TokenType.PRIVATE:
                case TokenType.PROTECTED:
                case TokenType.STATIC:
                case TokenType.READONLY:
                case TokenType.ABSTRACT:
                case TokenType.OVERRIDE:
                case TokenType.ASYNC:
                case TokenType.GET:
                case TokenType.SET:
                case TokenType.CONSTRUCTOR:
                    return;
                case TokenType.IDENTIFIER:
                case TokenType.PRIVATE_IDENTIFIER:
                    // Could be the start of a field or method
                    return;
            }

            Advance();

            // Check if we just passed a semicolon (field boundary)
            if (Previous().Type == TokenType.SEMICOLON) return;
        }
    }

    private static Stmt.Field CreateParameterPropertyField(Stmt.Parameter parameter)
    {
        string? type = parameter.Type;
        if (parameter.IsOptional)
        {
            // Parameter properties receive the parameter's value type, including undefined,
            // even with exactOptionalPropertyTypes enabled. Defaults alone do not widen it.
            if (type is not null) type = $"({type}) | undefined";
        }
        return new Stmt.Field(parameter.Name, type, null,
            Access: parameter.Access ?? AccessModifier.Public,
            IsReadonly: parameter.IsReadonly,
            IsOptional: parameter.IsOptional);
    }

    private Stmt.Function ParsePrivateClassAccessor(Token kind, Token name, bool isStatic, bool isDeclare, bool hasInvalidModifiers)
    {
        if (hasInvalidModifiers)
            throw new Exception($"Parse Error at line {name.Line}: Private accessors only allow the 'static' modifier.");
        if (name.Lexeme == "#constructor")
            throw new Exception($"Parse Error at line {name.Line}: '#constructor' is not a valid private name.");

        bool isSetter = kind.Type == TokenType.SET;
        var open = Consume(TokenType.LEFT_PAREN, "Expect '(' after accessor name.");
        if (Check(TokenType.THIS))
            throw new Exception($"Parse Error at line {name.Line}: Private accessors cannot have a 'this' parameter.");
        var (parameters, destructured, _, _) = ParseRuntimeParameters(allowParameterDecoratorsAndProperties: false);
        var close = Consume(TokenType.RIGHT_PAREN, "Expect ')' after accessor parameters.");
        if (parameters.Count != (isSetter ? 1 : 0) || parameters.Any(parameter => parameter.IsRest || parameter.IsOptional))
            throw new Exception($"Parse Error at line {name.Line}: Invalid parameter list for private {kind.Lexeme} accessor.");

        string? returnType = null;
        TypeNode? returnTypeNode = null;
        if (Match(TokenType.COLON))
        {
            if (isSetter)
                throw new Exception($"Parse Error at line {name.Line}: A setter cannot have a return type annotation.");
            returnType = ParseTypeAnnotation();
            returnTypeNode = TakeTypeNode();
        }

        int headerEnd = ConsumedSourceEnd;
        SourceSpan? bodySpan = null;
        List<Stmt>? body = null;
        if (isDeclare)
            Match(TokenType.SEMICOLON);
        else
        {
            var bodyOpen = Consume(TokenType.LEFT_BRACE, "Expect '{' before accessor body.");
            body = PrependDestructuringPrologue(destructured, VarHoister.Hoist(Block(), _spans));
            bodySpan = new SourceSpan(bodyOpen.Start, ConsumedSourceEnd);
            headerEnd = bodyOpen.Start;
        }

        string key = isSetter ? PrivateAccessorNames.Setter(name.Lexeme) : PrivateAccessorNames.Getter(name.Lexeme);
        var internalName = new Token(TokenType.PRIVATE_IDENTIFIER, key, null, name.Line) { SourceOrderOffset = name.Start };
        var method = new Stmt.Function(internalName, null, null, parameters, body, returnType, isStatic,
            IsPrivate: true, IsDeclare: isDeclare, ReturnTypeNode: returnTypeNode) { PrivateAccessorName = name };
        RecordFunctionSyntax(method, kind.Start, open, close, headerEnd, bodySpan);
        return method;
    }

    private void ValidatePrivateAccessorNames(List<Stmt.Function> methods, List<Stmt.Field> fields)
    {
        foreach (var group in methods.Where(method => method.PrivateAccessorName is not null)
                     .GroupBy(method => method.PrivateAccessorName!.Lexeme, StringComparer.Ordinal))
        {
            var accessor = group.First();
            string name = group.Key;
            if (group.Any(other => other.IsStatic != accessor.IsStatic) ||
                group.GroupBy(other => other.Name.Lexeme).Any(facet => facet.Count() > 1) ||
                methods.Any(method => method.IsPrivate && method.Name.Lexeme == name) ||
                fields.Any(field => field.IsPrivate && field.Name.Lexeme == name))
                RecordError($"Parse Error at line {accessor.Name.Line}: Duplicate private name '{name}'.");
        }
    }

    private void RecordAccessorSyntax(Stmt.Accessor accessor, Token kind, Token open, Token close, SourceSpan? body)
    {
        if (!EditorSyntaxEnabled) return;
        RecordEditorRange(accessor, new SourceSpan(kind.Start, ConsumedSourceEnd), EditorSyntaxKind.Function);
        RecordEditorRange(accessor, new SourceSpan(kind.Start, body?.Start ?? ConsumedSourceEnd), EditorSyntaxKind.Function, EditorSyntaxRole.Header);
        RecordEditorRange(accessor, new SourceSpan(open.Start, close.End), EditorSyntaxKind.ParameterList);
        if (body is { } bodySpan) RecordEditorRange(accessor, bodySpan, EditorSyntaxKind.Function, EditorSyntaxRole.Body);
    }

    private void RecordClassSyntax(object owner, Token? name, int start, int bodyStart, int end)
    {
        if (!EditorSyntaxEnabled) return;
        if (name is not null) RecordEditorName(name, owner, EditorSyntaxRole.DeclarationName);
        RecordEditorRange(owner, new SourceSpan(start, end), EditorSyntaxKind.Class);
        RecordEditorRange(owner, new SourceSpan(start, bodyStart), EditorSyntaxKind.Class, EditorSyntaxRole.Header);
        RecordEditorRange(owner, new SourceSpan(bodyStart, end), EditorSyntaxKind.Class, EditorSyntaxRole.Body);
    }

    private void RecordWrittenMember(object owner, Token name)
    {
        if (!EditorSyntaxEnabled) return;
        if (owner is Stmt.Accessor { ComputedKey: not null } or Stmt.Field { ComputedKey: not null }) return;
        RecordEditorName(name, owner, name.Type == TokenType.PRIVATE_IDENTIFIER ? EditorSyntaxRole.PrivateName :
            owner is Stmt.Field { IsLiteralName: true } || name.Type is TokenType.STRING or TokenType.NUMBER
                ? EditorSyntaxRole.LiteralKey : EditorSyntaxRole.MemberName);
    }
}
