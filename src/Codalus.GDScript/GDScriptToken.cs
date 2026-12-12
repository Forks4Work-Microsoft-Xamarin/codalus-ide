// Ported from Godot Engine's modules/gdscript/gdscript_tokenizer.h and gdscript_tokenizer.cpp (GDScriptTokenizer::Token),
// tag 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

namespace Codalus.GDScript;

/// <summary>Godot's <c>GDScriptTokenizer::CursorPlace</c>.</summary>
public enum CursorPlace
{
    None,
    Beginning,
    Middle,
    End,
}

/// <summary>Godot's <c>GDScriptTokenizer::Token::Type</c>.</summary>
public enum TokenType
{
    Empty,
    // Basic
    Annotation,
    Identifier,
    Literal,
    // Comparison
    Less,
    LessEqual,
    Greater,
    GreaterEqual,
    EqualEqual,
    BangEqual,
    // Logical
    And,
    Or,
    Not,
    AmpersandAmpersand,
    PipePipe,
    Bang,
    // Bitwise
    Ampersand,
    Pipe,
    Tilde,
    Caret,
    LessLess,
    GreaterGreater,
    // Math
    Plus,
    Minus,
    Star,
    StarStar,
    Slash,
    Percent,
    // Assignment
    Equal,
    PlusEqual,
    MinusEqual,
    StarEqual,
    StarStarEqual,
    SlashEqual,
    PercentEqual,
    LessLessEqual,
    GreaterGreaterEqual,
    AmpersandEqual,
    PipeEqual,
    CaretEqual,
    // Control flow
    If,
    Elif,
    Else,
    For,
    While,
    Break,
    Continue,
    Pass,
    Return,
    Match,
    When,
    // Keywords
    As,
    Assert,
    Await,
    Breakpoint,
    Class,
    ClassName,
    Const,
    Enum,
    Extends,
    Func,
    In,
    Is,
    Namespace,
    Preload,
    Self,
    Signal,
    Static,
    Super,
    Trait,
    Var,
    Void,
    Yield,
    // Punctuation
    BracketOpen,
    BracketClose,
    BraceOpen,
    BraceClose,
    ParenthesisOpen,
    ParenthesisClose,
    Comma,
    Semicolon,
    Period,
    PeriodPeriod,
    PeriodPeriodPeriod,
    Colon,
    Dollar,
    ForwardArrow,
    Underscore,
    // Whitespace
    Newline,
    Indent,
    Dedent,
    // Constants
    ConstPi,
    ConstTau,
    ConstInf,
    ConstNan,
    // Error message improvement
    VcsConflictMarker,
    Backtick,
    QuestionMark,
    // Special
    Error,
    Eof,
    /// <summary><c>TK_MAX</c>.</summary>
    Max,
}

/// <summary>
/// Godot's <c>GDScriptTokenizer::Token</c>: a value type, as in Godot, so copies don't alias. Lines and columns are
/// 1-based as Godot reports them (a column counts code points); offsets are 0-based UTF-16 indexes into the source, for
/// the language server.
/// </summary>
public struct Token
{
    private static readonly string[] s_tokenNames =
    [
        "Empty", // EMPTY,
        // Basic
        "Annotation", // ANNOTATION
        "Identifier", // IDENTIFIER,
        "Literal", // LITERAL,
        // Comparison
        "<", // LESS,
        "<=", // LESS_EQUAL,
        ">", // GREATER,
        ">=", // GREATER_EQUAL,
        "==", // EQUAL_EQUAL,
        "!=", // BANG_EQUAL,
        // Logical
        "and", // AND,
        "or", // OR,
        "not", // NOT,
        "&&", // AMPERSAND_AMPERSAND,
        "||", // PIPE_PIPE,
        "!", // BANG,
        // Bitwise
        "&", // AMPERSAND,
        "|", // PIPE,
        "~", // TILDE,
        "^", // CARET,
        "<<", // LESS_LESS,
        ">>", // GREATER_GREATER,
        // Math
        "+", // PLUS,
        "-", // MINUS,
        "*", // STAR,
        "**", // STAR_STAR,
        "/", // SLASH,
        "%", // PERCENT,
        // Assignment
        "=", // EQUAL,
        "+=", // PLUS_EQUAL,
        "-=", // MINUS_EQUAL,
        "*=", // STAR_EQUAL,
        "**=", // STAR_STAR_EQUAL,
        "/=", // SLASH_EQUAL,
        "%=", // PERCENT_EQUAL,
        "<<=", // LESS_LESS_EQUAL,
        ">>=", // GREATER_GREATER_EQUAL,
        "&=", // AMPERSAND_EQUAL,
        "|=", // PIPE_EQUAL,
        "^=", // CARET_EQUAL,
        // Control flow
        "if", // IF,
        "elif", // ELIF,
        "else", // ELSE,
        "for", // FOR,
        "while", // WHILE,
        "break", // BREAK,
        "continue", // CONTINUE,
        "pass", // PASS,
        "return", // RETURN,
        "match", // MATCH,
        "when", // WHEN,
        // Keywords
        "as", // AS,
        "assert", // ASSERT,
        "await", // AWAIT,
        "breakpoint", // BREAKPOINT,
        "class", // CLASS,
        "class_name", // CLASS_NAME,
        "const", // TK_CONST,
        "enum", // ENUM,
        "extends", // EXTENDS,
        "func", // FUNC,
        "in", // TK_IN,
        "is", // IS,
        "namespace", // NAMESPACE
        "preload", // PRELOAD,
        "self", // SELF,
        "signal", // SIGNAL,
        "static", // STATIC,
        "super", // SUPER,
        "trait", // TRAIT,
        "var", // VAR,
        "void", // TK_VOID,
        "yield", // YIELD,
        // Punctuation
        "[", // BRACKET_OPEN,
        "]", // BRACKET_CLOSE,
        "{", // BRACE_OPEN,
        "}", // BRACE_CLOSE,
        "(", // PARENTHESIS_OPEN,
        ")", // PARENTHESIS_CLOSE,
        ",", // COMMA,
        ";", // SEMICOLON,
        ".", // PERIOD,
        "..", // PERIOD_PERIOD,
        "...", // PERIOD_PERIOD_PERIOD,
        ":", // COLON,
        "$", // DOLLAR,
        "->", // FORWARD_ARROW,
        "_", // UNDERSCORE,
        // Whitespace
        "Newline", // NEWLINE,
        "Indent", // INDENT,
        "Dedent", // DEDENT,
        // Constants
        "PI", // CONST_PI,
        "TAU", // CONST_TAU,
        "INF", // CONST_INF,
        "NaN", // CONST_NAN,
        // Error message improvement
        "VCS conflict marker", // VCS_CONFLICT_MARKER,
        "`", // BACKTICK,
        "?", // QUESTION_MARK,
        // Special
        "Error", // ERROR,
        "End of file", // EOF,
    ];

    public TokenType Type = TokenType.Empty;
    public Variant Literal;

    // The parser positions errors based on the previous token. This needs to
    // be default initialized so that errors on the first token don't access
    // uninitialized memory.
    public int StartLine = 1;
    public int StartColumn = 1;
    public int EndLine = 1;
    public int EndColumn = 1;

    /// <summary>The token's start, as a 0-based UTF-16 offset into the source (not in Godot).</summary>
    public int StartOffset;

    /// <summary>The token's end (exclusive), as a 0-based UTF-16 offset into the source (not in Godot).</summary>
    public int EndOffset;

    public CursorPlace CursorPlace = CursorPlace.None;
    public string Source = "";

    public Token()
    {
    }

    public Token(TokenType type)
    {
        Type = type;
    }

    public readonly string GetName()
    {
        if ((int)Type < 0 || Type >= TokenType.Max)
        {
            return "<error>"; // Godot: "Using token type out of the enum."
        }
        return s_tokenNames[(int)Type];
    }

    public readonly string GetDebugName() => Type switch
    {
        TokenType.Identifier => $"identifier \"{Source}\"",
        _ => $"\"{GetName()}\"",
    };

    public readonly bool CanPrecedeBinOp() => Type switch
    {
        TokenType.Identifier or TokenType.Literal or TokenType.Self or TokenType.BracketClose or TokenType.BraceClose
            or TokenType.ParenthesisClose or TokenType.ConstPi or TokenType.ConstTau or TokenType.ConstInf
            or TokenType.ConstNan => true,
        _ => false,
    };

    public readonly bool IsIdentifier() => Type switch
    {
        // Note: Most keywords should not be recognized as identifiers.
        // These are only exceptions for stuff that already is on the engine's API.
        TokenType.Identifier or TokenType.Match // Used in String.match().
            or TokenType.When // New keyword, avoid breaking existing code.
            // Allow constants to be treated as regular identifiers.
            or TokenType.ConstPi or TokenType.ConstInf or TokenType.ConstNan or TokenType.ConstTau => true,
        _ => false,
    };

    public readonly bool IsNodeName() => Type switch
    {
        // This is meant to allow keywords with the $ notation, but not as general identifiers.
        TokenType.Identifier or TokenType.And or TokenType.As or TokenType.Assert or TokenType.Await or TokenType.Break
            or TokenType.Breakpoint or TokenType.ClassName or TokenType.Class or TokenType.Const or TokenType.ConstPi
            or TokenType.ConstInf or TokenType.ConstNan or TokenType.ConstTau or TokenType.Continue or TokenType.Elif
            or TokenType.Else or TokenType.Enum or TokenType.Extends or TokenType.For or TokenType.Func or TokenType.If
            or TokenType.In or TokenType.Is or TokenType.Match or TokenType.Namespace or TokenType.Not or TokenType.Or
            or TokenType.Pass or TokenType.Preload or TokenType.Return or TokenType.Self or TokenType.Signal
            or TokenType.Static or TokenType.Super or TokenType.Trait or TokenType.Underscore or TokenType.Var
            or TokenType.Void or TokenType.While or TokenType.When or TokenType.Yield => true,
        _ => false,
    };

    /// <summary>Godot's <c>get_identifier()</c>: the literal as a StringName.</summary>
    public readonly string GetIdentifier() => Literal.Type == VariantType.Nil ? "" : Literal.ToString();

    /// <summary>Godot's <c>GDScriptTokenizer::get_token_name</c>.</summary>
    public static string GetTokenName(TokenType type) => new Token(type).GetName();

    public override readonly string ToString() => $"{GetName()} {StartLine}:{StartColumn}-{EndLine}:{EndColumn}";
}

/// <summary>Godot's <c>GDScriptTokenizer::CommentData</c> (kept for the editor: documentation comments, folding).</summary>
public readonly record struct CommentData(string Comment, bool NewLine)
{
    // NewLine: true when the comment starts at the beginning of a line or after indentation, false for an inline
    // comment (after some code).
}
