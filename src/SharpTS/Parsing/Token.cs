namespace SharpTS.Parsing;

/// <summary>
/// Enumeration of all token types recognized by the lexer.
/// </summary>
/// <remarks>
/// Categorized into single-character tokens, multi-character operators, literals
/// (identifiers, strings, numbers, template strings), keywords (TypeScript and JavaScript),
/// and TypeScript-specific type keywords. Used by <see cref="Lexer"/> to classify tokens
/// and by <see cref="Parser"/> to match expected syntax.
/// </remarks>
public enum TokenType
{
    // Single-character tokens
    LEFT_PAREN, RIGHT_PAREN, LEFT_BRACE, RIGHT_BRACE,
    LEFT_BRACKET, RIGHT_BRACKET,
    COMMA, DOT, MINUS, PLUS, SEMICOLON, SLASH, STAR, PERCENT,
    COLON, QUESTION,
    AT,  // @ for decorators

    // One or two character tokens
    BANG, BANG_EQUAL, BANG_EQUAL_EQUAL,
    EQUAL, EQUAL_EQUAL, EQUAL_EQUAL_EQUAL, ARROW,
    GREATER, GREATER_EQUAL,
    LESS, LESS_EQUAL,
    AND_AND, OR_OR,
    AND_AND_EQUAL, OR_OR_EQUAL,  // Logical assignment operators
    QUESTION_QUESTION, QUESTION_DOT,
    QUESTION_QUESTION_EQUAL,  // Nullish coalescing assignment
    PLUS_PLUS, MINUS_MINUS,
    PLUS_EQUAL, MINUS_EQUAL, STAR_EQUAL, SLASH_EQUAL, PERCENT_EQUAL,
    STAR_STAR, STAR_STAR_EQUAL,
    DOT_DOT_DOT,
    // Bitwise operators
    AMPERSAND, PIPE, CARET, TILDE,
    LESS_LESS, GREATER_GREATER, GREATER_GREATER_GREATER,
    AMPERSAND_EQUAL, PIPE_EQUAL, CARET_EQUAL,
    LESS_LESS_EQUAL, GREATER_GREATER_EQUAL, GREATER_GREATER_GREATER_EQUAL,

    // Literals
    IDENTIFIER, PRIVATE_IDENTIFIER, STRING, NUMBER,
    TEMPLATE_HEAD, TEMPLATE_MIDDLE, TEMPLATE_TAIL, TEMPLATE_FULL,

    // Keywords
    ABSTRACT, ACCESSOR, AS, ASSERTS, ASYNC, AWAIT, BREAK, CASE, CONST, CLASS, CONSTRUCTOR, CONTINUE, DECLARE, DEFAULT, DO, ELSE, ENUM, EXPORT, EXTENDS, FALSE, FROM, FUNCTION, FOR, GET, GLOBAL, IF,
    IMPLEMENTS, IMPORT, IN, INFER, INSTANCEOF, INTERFACE, IS, KEYOF, LET, MODULE, NAMESPACE, NEVER,
    NEW, NULL, OF, OVERRIDE, PRIVATE, PROTECTED, PUBLIC, READONLY, RETURN, SET, STATIC, SUPER, SWITCH, THIS, THROW, TRUE, TRY, CATCH, FINALLY, TYPE, TYPEOF, UNDEFINED, UNIQUE, UNKNOWN, VAR, WHILE,
    WITH,
    YIELD,  // yield expression for generators
    SATISFIES,  // satisfies operator (TS 4.9+)
    USING,  // 'using' keyword for explicit resource management (TS 5.2+)
    VOID,  // void operator
    DELETE,  // delete operator

    // Variance modifiers (IN already exists for mapped types)
    OUT,  // out T (covariant)

    // TypeScript Specific
    TYPE_STRING, TYPE_NUMBER, TYPE_BOOLEAN, TYPE_SYMBOL, TYPE_BIGINT,
    SYMBOL,  // Symbol() constructor
    BIGINT,  // BigInt() constructor
    BIGINT_LITERAL,  // 123n literal (stores BigInteger value)
    REGEX,  // Regex literal /pattern/flags

    EOF,

    // Parser-only lowering operation; never produced by the lexer.
    INTERNAL_TO_PROPERTY_KEY
}

/// <summary>
/// Value type for regex literal tokens, containing the pattern and flags.
/// </summary>
public record RegexLiteralValue(string Pattern, string Flags);

/// <summary>
/// Holds both cooked and raw versions of a template string segment.
/// Cooked is null for invalid escape sequences (ES2018 tagged template revision).
/// </summary>
public record TemplateStringValue(string? Cooked, string Raw);

/// <summary>
/// Represents a single token from the source code.
/// </summary>
/// <remarks>
/// Produced by <see cref="Lexer"/> during lexical analysis. Contains the token type,
/// the original source text (lexeme), any literal value (for strings/numbers), and
/// the source line number for error reporting. Consumed by <see cref="Parser"/> to
/// build the AST and preserved in AST nodes for runtime error messages.
/// </remarks>
/// <seealso cref="TokenType"/>
/// <seealso cref="Lexer"/>
public class Token(TokenType type, string lexeme, object? literal, int line, int start = -1)
{
    public TokenType Type { get; } = type;
    public string Lexeme { get; } = lexeme;
    public object? Literal { get; } = literal;
    public int Line { get; } = line;

    /// <summary>
    /// Character offset in the source string where this token begins.
    /// Used for syntax highlighting. -1 if not set.
    /// </summary>
    public int Start { get; } = start;

    // Normalized member names can retain declaration order without claiming
    // that their synthesized spelling occupies a source span.
    internal int SourceOrderOffset { get; init; } = start;

    /// <summary>Parse origin for comparing offsets when no source document is available.</summary>
    internal object? SourceIdentity { get; init; }

    // Local storage and debug symbols can retain only the spelling. Use a
    // prefix that cannot occur in a TypeScript binding identifier.
    internal const string DestructuringTemporaryPrefix = "<dest:";

    /// <summary>Parser-owned temporary, never a declared public export.</summary>
    internal bool IsGeneratedTemporary { get; init; }

    /// <summary>
    /// Exclusive character offset where this token ends, or -1 when <see cref="Start"/> is unset.
    /// </summary>
    /// <remarks>
    /// The lexer builds every lexeme as the exact source slice it consumed, so the end is always
    /// <see cref="Start"/> plus the lexeme's length — including the quotes on a string literal and
    /// the delimiters on a template or regex. Tokens the parser synthesizes must keep that
    /// relationship to stay locatable.
    /// </remarks>
    public int End => Start < 0 ? -1 : Start + Lexeme.Length;

    /// <summary>The token's extent, or <see cref="SourceSpan.Hidden"/> when it has no source position.</summary>
    public SourceSpan Span => Start < 0 ? SourceSpan.Hidden : new SourceSpan(Start, End);

    public override string ToString() => $"{Type} {Lexeme} {Literal}";
}
