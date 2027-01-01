namespace SharpTS.Parsing;

public partial class Parser
{
    // ============== MODULE PARSING ==============

    /// <summary>
    /// Parses import declarations:
    /// - import './module';                          (side-effect import)
    /// - import { x, y } from './module';           (named imports)
    /// - import { x as alias } from './module';     (aliased imports)
    /// - import Default from './module';            (default import)
    /// - import source mod from './module.wasm';    (source phase import)
    /// - import * as Module from './module';        (namespace import)
    /// - import Default, { x, y } from './module';  (combined)
    /// - import type { x } from './module';         (type-only import)
    /// - import { type x, y } from './module';      (inline type specifiers)
    /// </summary>
    private Stmt ImportDeclaration()
    {
        Token keyword = Previous();

        // Check for 'import type' (statement-level type-only import)
        bool isTypeOnlyImport = Match(TokenType.TYPE);

        // "source" remains a default binding before a comma or from "path".
        // The second token matters because the source binding can itself be
        // named "from", as in import source from from "path".
        Token? sourcePhase = !isTypeOnlyImport && Check(TokenType.IDENTIFIER) &&
            Peek().Lexeme == "source" && !CheckNext(TokenType.COMMA) &&
            !(CheckNext(TokenType.FROM) && PeekAt(2).Type == TokenType.STRING)
                ? Advance() : null;

        // import './module' (side-effect import)
        if (Check(TokenType.STRING))
        {
            if (sourcePhase is not null)
                RecordErrorAt(sourcePhase.Line, "A source phase import must specify a local binding.", "TS18111");
            string path = (string)Consume(TokenType.STRING, "Expect module path.").Literal!;
            var attributes = ParseImportAttributes();
            ConsumeSemicolon("Expect ';' after import.");
            return new Stmt.Import(keyword, null, null, null, path, isTypeOnlyImport, attributes)
                { IsSourcePhase = sourcePhase is not null };
        }

        Token? defaultImport = null;
        Token? namespaceImport = null;
        List<Stmt.ImportSpecifier>? namedImports = null;

        // import * as Namespace from './module'
        if (Match(TokenType.STAR))
        {
            Consume(TokenType.AS, "Expect 'as' after '*'.");
            namespaceImport = Consume(TokenType.IDENTIFIER, "Expect namespace name.");
        }
        // import { x, y } or import Default or import Default, { x, y }
        else if (CanBeIdentifier(Peek().Type))
        {
            defaultImport = ConsumeIdentifierName("Expect default import name.");

            // Check for combined: import Default, { named } or import Default, * as NS
            if (Match(TokenType.COMMA))
            {
                if (Match(TokenType.STAR))
                {
                    Consume(TokenType.AS, "Expect 'as' after '*'.");
                    namespaceImport = Consume(TokenType.IDENTIFIER, "Expect namespace name.");
                }
                else if (Match(TokenType.LEFT_BRACE))
                {
                    namedImports = ParseImportSpecifiers();
                }
                else
                {
                    throw new Exception($"Line {Peek().Line}: Expect '{{' or '*' after ',' in import.");
                }
            }
        }
        else if (Match(TokenType.LEFT_BRACE))
        {
            namedImports = ParseImportSpecifiers();
        }
        else
        {
            throw new Exception($"Line {Peek().Line}: Expect import specifiers.");
        }

        if (sourcePhase is not null && (namedImports is not null || namespaceImport is not null))
            RecordErrorAt(sourcePhase.Line,
                "Named and namespace imports are not allowed in a source phase import.", "TS18112");
        if (!Match(TokenType.FROM))
            throw new ParseError("'from' expected.", "TS1005");
        string modulePath = (string)Consume(TokenType.STRING, "Expect module path string.").Literal!;
        var importAttributes = ParseImportAttributes();
        ConsumeSemicolon("Expect ';' after import declaration.");

        return new Stmt.Import(keyword, namedImports, defaultImport, namespaceImport, modulePath, isTypeOnlyImport, importAttributes)
            { IsSourcePhase = sourcePhase is not null };
    }

    // Import and re-export clauses are lists of string-valued attributes.
    // Ambient modules use a type literal with string literal property types.
    // An import type writes them as an object: import("x", { with: { ... } }).
    private IReadOnlyDictionary<string, string>? ParseImportAttributes(bool ambient = false, bool importType = false)
    {
        if (!Match(TokenType.WITH)) return null;
        if (importType && !Match(TokenType.COLON)) throw new ParseError("':' expected.", "TS1005");
        if (!Match(TokenType.LEFT_BRACE)) throw new ParseError("'{' expected.", "TS1005");

        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        while (!Check(TokenType.RIGHT_BRACE) && !IsAtEnd())
        {
            if (ambient && Check(TokenType.READONLY) && IsPropertyNameStart(PeekNext().Type))
                throw new ParseError("An import attributes property cannot have a 'readonly' modifier.", "TS1558");
            if (ambient && (Check(TokenType.LEFT_PAREN) ||
                (Check(TokenType.LEFT_BRACKET) && PeekAt(2).Type == TokenType.COLON)))
                throw new ParseError("An import attributes type may only contain property signatures.", "TS1552");
            if (!Check(TokenType.STRING) && !IsIdentifierOrKeyword(Peek().Type))
                throw ambient
                    ? new ParseError("An import attributes property must have a string literal or identifier name.", "TS1554")
                    : new ParseError("Identifier or string literal expected.", "TS1478");

            Token name = ConsumePropertyNameOrLiteral("Expect import attribute name.");
            if (ambient && Check(TokenType.QUESTION))
                throw new ParseError("An import attributes property cannot be optional.", "TS1556");
            if (ambient && (Check(TokenType.LEFT_PAREN) || Check(TokenType.LESS)))
                throw new ParseError("An import attributes type may only contain property signatures.", "TS1552");
            if (!Match(TokenType.COLON))
                throw ambient
                    ? new ParseError("An import attributes property must have a type annotation.", "TS1553")
                    : new ParseError("':' expected.", "TS1005");

            if (!Check(TokenType.STRING) ||
                (ambient && PeekNext().Type is TokenType.PIPE or TokenType.AMPERSAND or TokenType.LEFT_BRACKET))
                throw ambient
                    ? new ParseError("An import attributes property must have a string literal type annotation.", "TS1555")
                    : new ParseError("Import attribute values must be string literal expressions.", "TS2858");

            string value = (string)Advance().Literal!;
            // TypeScript resolves repeated import keys using the last value.
            // Repeated property declarations in the ambient type are errors.
            if (ambient && attributes.ContainsKey(name.Lexeme))
                RecordErrorAt(name.Line, $"Duplicate identifier '{name.Lexeme}'.", "TS2300");
            attributes[name.Lexeme] = value;
            if (ambient)
                ConsumeInterfaceMemberSeparator();
            else if (!Match(TokenType.COMMA) && !Check(TokenType.RIGHT_BRACE) && !IsAtEnd())
                throw new ParseError("',' expected.", "TS1005");
        }
        if (!Match(TokenType.RIGHT_BRACE)) throw new ParseError("'}' expected.", "TS1005");
        return attributes;
    }

    /// <summary>
    /// Parses the list of import specifiers inside { }.
    /// Supports inline type specifiers: { type Foo, bar }
    /// </summary>
    private List<Stmt.ImportSpecifier> ParseImportSpecifiers()
    {
        // Already consumed LEFT_BRACE
        List<Stmt.ImportSpecifier> specifiers = [];

        if (!Check(TokenType.RIGHT_BRACE))
        {
            do
            {
                // Check for inline type specifier: { type Foo }.
                // But `type` is also a valid identifier (e.g. `{ type as myType }`),
                // so only consume it as the modifier when the following token would
                // begin a new specifier — not `as`, `,`, or `}`.
                bool isTypeOnly = false;
                if (Check(TokenType.TYPE))
                {
                    var nextType = PeekNext().Type;
                    if ((nextType != TokenType.AS && nextType != TokenType.COMMA && nextType != TokenType.RIGHT_BRACE) ||
                        (nextType == TokenType.AS && PeekAt(2).Type == TokenType.AS))
                    {
                        Advance();
                        isTypeOnly = true;
                    }
                }

                Token imported = ConsumeSpecifierName("Expect import name.");
                Token? localName = null;

                if (Match(TokenType.AS))
                {
                    if (Check(TokenType.STRING))
                    {
                        Token invalidLocal = Advance();
                        RecordErrorAt(invalidLocal.Line, "Identifier expected.", "TS1003");
                        localName = invalidLocal;
                    }
                    else
                    {
                        localName = ConsumeIdentifierName("Expect local name after 'as'.");
                    }
                }
                else if (imported.Type == TokenType.STRING)
                {
                    RecordErrorAt(imported.Line, "Identifier expected.", "TS1003");
                }

                specifiers.Add(new Stmt.ImportSpecifier(imported, localName, isTypeOnly));
                // Trailing comma before '}' is allowed: { a, b, }
                if (!Match(TokenType.COMMA)) break;
            } while (!Check(TokenType.RIGHT_BRACE));
        }

        Consume(TokenType.RIGHT_BRACE, "Expect '}' after import specifiers.");
        return specifiers;
    }

    /// <summary>
    /// Parses after seeing 'import IDENTIFIER ='.
    /// Distinguishes: import X = require('path') vs import X = Namespace.Member
    /// </summary>
    /// <param name="isExported">True if prefixed with 'export'</param>
    private Stmt ParseImportWithEquals(bool isExported)
    {
        Token keyword = Previous(); // 'import' token

        // Parse alias name
        Token aliasName = ConsumeIdentifierName("Expect alias name after 'import'.");

        // Consume '='
        Consume(TokenType.EQUAL, "Expect '=' after alias name in import alias.");

        // Check for require('path')
        if (Check(TokenType.IDENTIFIER) && Peek().Lexeme == "require")
        {
            Advance(); // consume 'require'
            Consume(TokenType.LEFT_PAREN, "Expect '(' after 'require'.");
            string modulePath = (string)Consume(TokenType.STRING, "Expect module path string in require().").Literal!;
            Consume(TokenType.RIGHT_PAREN, "Expect ')' after module path.");
            ConsumeSemicolon("Expect ';' after import require.");
            return new Stmt.ImportRequire(keyword, aliasName, modulePath, isExported);
        }

        // Otherwise namespace alias: import X = Namespace.Member
        return ImportAliasDeclarationAfterEquals(keyword, aliasName, isExported);
    }

    /// <summary>
    /// Parses import alias declaration after the '=' has been consumed: A.B.C.member;
    /// </summary>
    /// <param name="keyword">The 'import' token for error reporting</param>
    /// <param name="aliasName">The alias name token</param>
    /// <param name="isExported">True if prefixed with 'export'</param>
    private Stmt ImportAliasDeclarationAfterEquals(Token keyword, Token aliasName, bool isExported)
    {
        // Parse qualified path: A.B.C.member
        List<Token> path = [ConsumeIdentifierName("Expect namespace path after '='.")];

        while (Match(TokenType.DOT))
        {
            path.Add(ConsumeIdentifierName("Expect identifier after '.' in namespace path."));
        }

        ConsumeSemicolon("Expect ';' after import alias.");

        return new Stmt.ImportAlias(keyword, aliasName, path, isExported);
    }

    /// <summary>
    /// Legacy entry point for import alias declaration (for backward compatibility).
    /// Redirects to ParseImportWithEquals which handles both require() and namespace alias.
    /// </summary>
    /// <param name="isExported">True if prefixed with 'export'</param>
    private Stmt ImportAliasDeclaration(bool isExported)
    {
        return ParseImportWithEquals(isExported);
    }

    /// <summary>
    /// Parses export declarations:
    /// - export const x = 5;                        (declaration export)
    /// - export function foo() {}                   (function export)
    /// - export class MyClass {}                    (class export)
    /// - export { x, y };                           (named exports)
    /// - export { x as alias };                     (aliased exports)
    /// - export { x } from './module';              (re-export)
    /// - export * from './module';                  (re-export all)
    /// - export default expression;                 (default export)
    /// - export default class {}                    (default class export)
    /// - export = expression;                       (CommonJS export assignment)
    /// </summary>
    /// <param name="classDecorators">
    /// Decorators parsed before the `export` keyword (`@decorator export class …`). Only the
    /// class-producing forms — `export [default|abstract] class` and `export declare [abstract]
    /// class` — accept them; every other export form rejects them via <see cref="RejectDecorators"/>,
    /// matching TypeScript's "decorators can only be applied to classes and class members" rule.
    /// </param>
    private Stmt ExportDeclaration(List<Decorator>? classDecorators = null)
    {
        Token keyword = Previous();
        bool isTypeOnlyExport = false;
        if (Check(TokenType.TYPE) &&
            PeekNext().Type is TokenType.LEFT_BRACE or TokenType.STAR)
        {
            Advance();
            isTypeOnlyExport = true;
        }

        // Decorators are only valid on the class-producing export forms below. Every other
        // branch calls this first so `@dec export function/const/{…}/…` reports the same
        // "not valid here" error TypeScript does, instead of silently dropping the decorators.
        void RejectDecorators()
        {
            if (classDecorators is { Count: > 0 })
            {
                throw new Exception($"Parse Error at line {classDecorators[0].AtToken.Line}: Decorators are not valid here. Decorators can only be applied to classes and class members.");
            }
        }

        // `export as namespace Name` exposes a UMD declaration module under a
        // global name when consumed from a script. It has no runtime statement
        // body, but retaining it in the AST lets the program checker install
        // the module's type/value surface in the shared global environment.
        if (Match(TokenType.AS))
        {
            RejectDecorators();
            Consume(TokenType.NAMESPACE, "Expect 'namespace' after 'export as'.");
            Token globalName = ConsumeIdentifierName("Expect global namespace name.");
            ConsumeSemicolon("Expect ';' after global namespace export.");
            return new Stmt.Export(
                keyword, null, null, null, null, IsDefaultExport: false,
                GlobalNamespaceName: globalName);
        }

        // export = <expression> (CommonJS export assignment)
        if (Match(TokenType.EQUAL))
        {
            RejectDecorators();
            Expr exportValue = Expression();
            ConsumeSemicolon("Expect ';' after export assignment.");
            return new Stmt.Export(keyword, null, null, null, null, false, exportValue);
        }

        // export default ...
        if (Match(TokenType.DEFAULT))
        {
            Expr? defaultExpr = null;
            Stmt? declaration = null;

            // export default class Name { }
            // export default function name() { } / function* name() { }
            // export default async function name() { } / async function* name() { }
            if (Match(TokenType.CLASS))
            {
                declaration = ClassDeclaration(isAbstract: false, classDecorators: classDecorators);
            }
            else if (Check(TokenType.ASYNC) && PeekNext().Type == TokenType.FUNCTION)
            {
                // `export default async function ...` — only claim ASYNC here when a
                // `function` follows, so `export default async () => {}` still parses
                // as a default async-arrow expression below.
                RejectDecorators();
                Advance(); // consume 'async'
                Advance(); // consume 'function'
                bool isGenerator = Match(TokenType.STAR);
                declaration = FunctionDeclaration("function", isAsync: true, isGenerator: isGenerator);
            }
            else if (Match(TokenType.FUNCTION))
            {
                RejectDecorators();
                bool isGenerator = Match(TokenType.STAR);
                declaration = FunctionDeclaration("function", isAsync: false, isGenerator: isGenerator);
            }
            else
            {
                // export default <expression>;
                RejectDecorators();
                defaultExpr = Expression();
                ConsumeSemicolon("Expect ';' after export default expression.");
            }

            return new Stmt.Export(keyword, declaration, null, defaultExpr, null, IsDefaultExport: true);
        }

        // export { x, y } or export { x } from './module'
        if (Match(TokenType.LEFT_BRACE))
        {
            RejectDecorators();
            var namedExports = ParseExportSpecifiers();

            // Re-export: export { x } from './module'
            string? fromPath = null;
            if (Match(TokenType.FROM))
            {
                fromPath = (string)Consume(TokenType.STRING, "Expect module path.").Literal!;
            }

            if (fromPath is null)
            {
                foreach (Stmt.ExportSpecifier specifier in namedExports)
                {
                    if (specifier.LocalName.Type == TokenType.STRING)
                        RecordErrorAt(specifier.LocalName.Line, "Identifier expected.", "TS1003");
                }
            }

            var attributes = fromPath is null || HasLineTerminatorBeforeCurrent() ? null : ParseImportAttributes();
            ConsumeSemicolon("Expect ';' after export.");
            return new Stmt.Export(keyword, null, namedExports, null, fromPath,
                IsDefaultExport: false, IsTypeOnly: isTypeOnlyExport, ImportAttributes: attributes);
        }

        // export * from './module' (re-export all) or
        // export * as ns from './module' (re-export the whole module as a named namespace)
        if (Match(TokenType.STAR))
        {
            RejectDecorators();
            Token? namespaceExportName = null;
            if (Match(TokenType.AS))
            {
                // `default` is a legal namespace export name:
                // `export * as default from "./declarations"`.
                namespaceExportName = ConsumeSpecifierName("Expect namespace name after 'as'.");
            }
            Consume(TokenType.FROM, "Expect 'from' after '*'.");
            string fromPath = (string)Consume(TokenType.STRING, "Expect module path.").Literal!;
            var attributes = HasLineTerminatorBeforeCurrent() ? null : ParseImportAttributes();
            ConsumeSemicolon("Expect ';' after export.");

            // Represent as export with null named exports and a fromPath (meaning all)
            return new Stmt.Export(keyword, null, null, null, fromPath, IsDefaultExport: false,
                NamespaceExportName: namespaceExportName, IsTypeOnly: isTypeOnlyExport, ImportAttributes: attributes);
        }

        // export import X = Namespace.Member (re-export alias)
        // export import X = require('path') (re-export require)
        if (Match(TokenType.IMPORT))
        {
            RejectDecorators();
            if (CanBeIdentifier(Peek().Type)
                && PeekNext().Type == TokenType.EQUAL)
            {
                return ParseImportWithEquals(isExported: true);
            }
            throw new Exception($"Parse Error at line {Peek().Line}: Expected import alias after 'export import' (e.g., 'export import X = Namespace.Member' or 'export import X = require(\"...\")')).");
        }

        // export function/class/const/let/interface/type/enum
        Stmt? decl = null;
        if (Match(TokenType.ASYNC))
        {
            // export async function foo() {}  /  export async function* foo() {}
            RejectDecorators();
            Consume(TokenType.FUNCTION, "Expect 'function' after 'async'.");
            bool isGenerator = Match(TokenType.STAR);
            decl = FunctionDeclaration("function", isAsync: true, isGenerator: isGenerator);
        }
        else if (Match(TokenType.FUNCTION))
        {
            // export function foo() {}  /  export function* foo() {}
            RejectDecorators();
            bool isGenerator = Match(TokenType.STAR);
            decl = FunctionDeclaration("function", isAsync: false, isGenerator: isGenerator);
        }
        else if (Match(TokenType.CLASS))
        {
            decl = ClassDeclaration(isAbstract: false, classDecorators: classDecorators);
        }
        else if (Match(TokenType.ABSTRACT))
        {
            Consume(TokenType.CLASS, "Expect 'class' after 'abstract'.");
            decl = ClassDeclaration(isAbstract: true, classDecorators: classDecorators);
        }
        else if (Match(TokenType.CONST))
        {
            RejectDecorators();
            if (Match(TokenType.ENUM))
            {
                decl = EnumDeclaration(isConst: true);
            }
            else
            {
                // Pass isConst:true so `export const x = 5` produces a Stmt.Const, matching
                // the bare-`const` path (Parser.Declarations.cs). Without it the declaration
                // was a mutable Stmt.Var — reassignment went unflagged and the literal type was
                // widened (`export const x = 5` inferred `number` instead of `5`). See #428.
                decl = _isDeclarationFile
                    ? AmbientVarDeclaration(isConst: true)
                    : VarDeclaration(isConst: true);
            }
        }
        else if (Match(TokenType.LET))
        {
            RejectDecorators();
            decl = _isDeclarationFile
                ? AmbientVarDeclaration(isConst: false)
                : VarDeclaration();
        }
        else if (Match(TokenType.VAR))
        {
            RejectDecorators();
            // IsVar so the declaration participates in var hoisting (VarHoister).
            decl = _isDeclarationFile
                ? AmbientVarDeclaration(isConst: false)
                : VarDeclaration(isConst: false, isVar: true);
        }
        else if (Match(TokenType.INTERFACE))
        {
            RejectDecorators();
            decl = InterfaceDeclaration();
        }
        else if (Match(TokenType.TYPE))
        {
            RejectDecorators();
            decl = TypeAliasDeclaration();
        }
        else if (Match(TokenType.ENUM))
        {
            RejectDecorators();
            decl = EnumDeclaration(isConst: false);
        }
        else if (Match(TokenType.NAMESPACE))
        {
            RejectDecorators();
            decl = NamespaceDeclaration(isExported: true);
        }
        else if (Match(TokenType.DECLARE))
        {
            // `export declare [abstract] class …` — an exported ambient class declaration
            // (the form `--gen-decl` and docs/dotnet-types.md emit, e.g.
            // `@DotNetType(...) export declare class X {}`). Handle the class forms here,
            // mirroring the bare `declare class` path in Declaration(), so decorators reach
            // the class body; other ambient forms go through AmbientDeclaration() and reject
            // decorators.
            if (Match(TokenType.ABSTRACT))
            {
                Consume(TokenType.CLASS, "Expect 'class' after 'declare abstract'.");
                decl = ClassDeclaration(isAbstract: true, classDecorators: classDecorators, isDeclare: true);
            }
            else if (Match(TokenType.CLASS))
            {
                decl = ClassDeclaration(isAbstract: false, classDecorators: classDecorators, isDeclare: true);
            }
            else
            {
                // `export declare function/const/…` — a non-class exported ambient declaration.
                RejectDecorators();
                decl = AmbientDeclaration();
            }
        }
        else
        {
            throw new Exception($"Line {Peek().Line}: Expect declaration after 'export'.");
        }

        return new Stmt.Export(keyword, decl, null, null, null, IsDefaultExport: false);
    }

    /// <summary>
    /// Parses the list of export specifiers inside { }.
    /// </summary>
    private List<Stmt.ExportSpecifier> ParseExportSpecifiers()
    {
        // Already consumed LEFT_BRACE
        List<Stmt.ExportSpecifier> specifiers = [];

        if (!Check(TokenType.RIGHT_BRACE))
        {
            do
            {
                bool isTypeOnly = false;
                // `type` is a modifier when another specifier name follows,
                // but remains a legal exported name in `export { type }`.
                if (Check(TokenType.TYPE))
                {
                    TokenType nextType = PeekNext().Type;
                    if (nextType != TokenType.AS &&
                        nextType != TokenType.COMMA &&
                        nextType != TokenType.RIGHT_BRACE)
                    {
                        Advance();
                        isTypeOnly = true;
                    }
                }

                Token localName = ConsumeSpecifierName("Expect export name.");
                Token? exportedName = null;

                if (Match(TokenType.AS))
                {
                    exportedName = ConsumeSpecifierName("Expect exported name after 'as'.");
                }

                specifiers.Add(new Stmt.ExportSpecifier(localName, exportedName, isTypeOnly));
                if (!Match(TokenType.COMMA)) break;
            } while (!Check(TokenType.RIGHT_BRACE));
        }

        Consume(TokenType.RIGHT_BRACE, "Expect '}' after export specifiers.");
        return specifiers;
    }

    /// <summary>
    /// Consumes a specifier name in import/export braces. Accepts identifiers, the
    /// <c>default</c> keyword (per ECMAScript spec), and TypeScript contextual
    /// keywords like <c>type</c>, <c>from</c>, <c>of</c> — any of which may appear
    /// as a real export name (e.g., <c>export { type }</c>, <c>import { type as t }</c>).
    /// </summary>
    private Token ConsumeSpecifierName(string errorMessage)
    {
        if (Check(TokenType.STRING))
        {
            Token token = Advance();
            // Import/export names use the StringValue rather than the quoted source
            // spelling as their module namespace key. Keep STRING as a marker for
            // declaration emitters, but synthesize the decoded name for all binding
            // and module-map consumers.
            return new Token(TokenType.STRING, (string)token.Literal!, token.Literal, token.Line);
        }
        if (Check(TokenType.DEFAULT)) return Advance();
        return TryConsumeIdentifierName() ?? throw new Exception($"Parse Error at line {Peek().Line}: {errorMessage}");
    }
}
