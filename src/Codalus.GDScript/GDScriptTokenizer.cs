// Ported from Godot Engine's modules/gdscript/gdscript_tokenizer.h and gdscript_tokenizer.cpp (GDScriptTokenizerText),
// tag 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine contributors;
// Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.
//
// Not ported: GDScriptTokenizerBuffer (the binary token format of exported games). Godot's abstract GDScriptTokenizer and
// its text implementation are one class here. The comments Godot keeps only in editor builds (TOOLS_ENABLED) are always
// kept, and the keyword-confusable check of debug builds (DEBUG_ENABLED) always runs (UnicodeSecurity stands in for
// ICU). Godot's strings are UTF-32: the tokenizer works on code points, as Godot's does, and also records UTF-16 offsets.

using System.Globalization;
using System.Text;

namespace Codalus.GDScript;

/// <summary>Godot's <c>GDScriptTokenizerText</c>.</summary>
public sealed class GDScriptTokenizer
{
    private const int MinKeywordLength = 2;
    private const int MaxKeywordLength = 10;

    private static readonly Dictionary<string, TokenType> s_keywords = new(StringComparer.Ordinal)
    {
        ["as"] = TokenType.As,
        ["and"] = TokenType.And,
        ["assert"] = TokenType.Assert,
        ["await"] = TokenType.Await,
        ["break"] = TokenType.Break,
        ["breakpoint"] = TokenType.Breakpoint,
        ["class"] = TokenType.Class,
        ["class_name"] = TokenType.ClassName,
        ["const"] = TokenType.Const,
        ["continue"] = TokenType.Continue,
        ["elif"] = TokenType.Elif,
        ["else"] = TokenType.Else,
        ["enum"] = TokenType.Enum,
        ["extends"] = TokenType.Extends,
        ["for"] = TokenType.For,
        ["func"] = TokenType.Func,
        ["if"] = TokenType.If,
        ["in"] = TokenType.In,
        ["is"] = TokenType.Is,
        ["match"] = TokenType.Match,
        ["namespace"] = TokenType.Namespace,
        ["not"] = TokenType.Not,
        ["or"] = TokenType.Or,
        ["pass"] = TokenType.Pass,
        ["preload"] = TokenType.Preload,
        ["return"] = TokenType.Return,
        ["self"] = TokenType.Self,
        ["signal"] = TokenType.Signal,
        ["static"] = TokenType.Static,
        ["super"] = TokenType.Super,
        ["trait"] = TokenType.Trait,
        ["var"] = TokenType.Var,
        ["void"] = TokenType.Void,
        ["while"] = TokenType.While,
        ["when"] = TokenType.When,
        ["yield"] = TokenType.Yield,
        ["INF"] = TokenType.ConstInf,
        ["NAN"] = TokenType.ConstNan,
        ["PI"] = TokenType.ConstPi,
        ["TAU"] = TokenType.ConstTau,
    };

    // Godot's make_keyword_list(): the keywords in the order of the KEYWORDS macro.
    private static readonly string[] s_keywordList = [.. s_keywords.Keys];

    private string _sourceText = "";
    private int[] _source = []; // Code points.
    private int[] _utf16Offsets = [0]; // UTF-16 offset of each code point, plus the end.
    private readonly List<int> _lineStarts = [0, 0]; // Code point index of each line's start (1-based lines).
    private int _line = 1;
    private int _column = 1;
    private int _cursorLine = -1;
    private int _cursorColumn = -1;

    // Keep track of multichar tokens.
    private int _start;
    private int _startLine = 1;
    private int _startColumn = 1;

    // Info cache.
    private bool _lineContinuation; // Whether this line is a continuation of the previous, like when using '\'.
    private bool _multilineMode;
    private readonly List<Token> _errorStack = [];
    private bool _pendingNewline;
    private Token _lastToken = new();
    private Token _lastNewline = new();
    private int _pendingIndents;
    private List<int> _indentStack = [];
    private readonly List<List<int>> _indentStackStack = []; // For lambdas, which require manipulating the indentation point.
    private readonly List<int> _parenStack = [];
    private int _indentChar;
    private int _position;
    private int _length;
    private readonly List<int> _continuationLines = [];
    private readonly Dictionary<int, CommentData> _comments = [];

    /// <summary>
    /// The width of a tab when comparing indentation (Godot reads it from the editor setting
    /// <c>text_editor/behavior/indent/size</c>), so mixed indentation stays parseable for completion.
    /// </summary>
    public int TabSize { get; set; } = 4;

    /// <summary>Bugs Godot reports with <c>ERR_FAIL_*</c>/<c>ERR_PRINT</c> (not script errors).</summary>
    public List<string> InternalErrors { get; } = [];

    public IReadOnlyList<int> ContinuationLines => _continuationLines;

    /// <summary>The comments by line (Godot keeps them in editor builds, for documentation comments).</summary>
    public IReadOnlyDictionary<int, CommentData> Comments => _comments;

    /// <summary>The source's code point position of the scan (Godot's <c>get_current_position</c>).</summary>
    public int CurrentPosition => _position;

    public string SourceCode => _sourceText;

    private bool IsAtEnd => _position >= _length;

    private int Peek(int offset = 0) =>
        _position + offset >= 0 && _position + offset < _length ? _source[_position + offset] : '\0';

    private int IndentLevel => _indentStack.Count;

    private bool HasError => _errorStack.Count > 0;

    public void SetSourceCode(string sourceCode)
    {
        _sourceText = sourceCode;
        var codePoints = new List<int>(sourceCode.Length);
        var offsets = new List<int>(sourceCode.Length + 1);
        for (var i = 0; i < sourceCode.Length; i++)
        {
            offsets.Add(i);
            var c = sourceCode[i];
            if (char.IsHighSurrogate(c) && i + 1 < sourceCode.Length && char.IsLowSurrogate(sourceCode[i + 1]))
            {
                codePoints.Add(char.ConvertToUtf32(c, sourceCode[i + 1]));
                i++;
            }
            else
            {
                codePoints.Add(c);
            }
        }
        offsets.Add(sourceCode.Length);
        _source = [.. codePoints];
        _utf16Offsets = [.. offsets];
        _start = 0;
        _line = 1;
        _column = 1;
        _length = _source.Length;
        _position = 0;
        _lineStarts.Clear();
        _lineStarts.Add(0);
        _lineStarts.Add(0);
    }

    /// <summary>The 0-based UTF-16 offset of a Godot line and column (1-based, counting code points).</summary>
    public int GetOffset(int line, int column)
    {
        if (line < 1)
        {
            return 0;
        }
        if (line >= _lineStarts.Count)
        {
            return _sourceText.Length;
        }
        var index = Math.Clamp(_lineStarts[line] + column - 1, 0, _length);
        return _utf16Offsets[index];
    }

    public void SetCursorPosition(int line, int column)
    {
        _cursorLine = line;
        _cursorColumn = column;
    }

    public void SetMultilineMode(bool state) => _multilineMode = state;

    // For lambdas, or blocks inside expressions.
    public void PushExpressionIndentedBlock() => _indentStackStack.Add([.. _indentStack]);

    // For lambdas, or blocks inside expressions.
    public void PopExpressionIndentedBlock()
    {
        if (_indentStackStack.Count == 0)
        {
            InternalErrors.Add("Condition \"indent_stack_stack.is_empty()\" is true.");
            return;
        }
        _indentStack = _indentStackStack[^1];
        _indentStackStack.RemoveAt(_indentStackStack.Count - 1);
    }

    public int CursorLine => _cursorLine;

    public int CursorColumn => _cursorColumn;

    public bool IsPastCursor()
    {
        if (_line < _cursorLine)
        {
            return false;
        }
        if (_line > _cursorLine)
        {
            return true;
        }
        return _column >= _cursorColumn;
    }

    private int Advance()
    {
        if (IsAtEnd)
        {
            return '\0';
        }
        _column++;
        _position++;
        if (IsAtEnd)
        {
            // Add extra newline even if it's not there, to satisfy the parser.
            Newline(true);
            // Also add needed unindent.
            CheckIndent();
        }
        return Peek(-1);
    }

    private void PushParen(int c) => _parenStack.Add(c);

    private bool PopParen(int expected)
    {
        if (_parenStack.Count == 0)
        {
            return false;
        }
        var actual = _parenStack[^1];
        _parenStack.RemoveAt(_parenStack.Count - 1);
        return actual == expected;
    }

    private Token PopError()
    {
        var error = _errorStack[^1];
        _errorStack.RemoveAt(_errorStack.Count - 1);
        return error;
    }

    private string Substring(int start, int end) =>
        _sourceText[_utf16Offsets[Math.Clamp(start, 0, _length)].._utf16Offsets[Math.Clamp(end, 0, _length)]];

    private Token MakeToken(TokenType type)
    {
        var token = new Token(type)
        {
            StartLine = _startLine,
            EndLine = _line,
            StartColumn = _startColumn,
            EndColumn = _column,
            Source = Substring(_start, _position),
        };

        if (type != TokenType.Error && _cursorLine > -1)
        {
            // Also count whitespace after token.
            var offset = 0;
            while (Peek(offset) == ' ' || Peek(offset) == '\t')
            {
                offset++;
            }
            var lastColumn = _column + offset;
            // Check cursor position in token.
            if (_startLine == _line)
            {
                // Single line token.
                if (_cursorLine == _startLine && _cursorColumn >= _startColumn && _cursorColumn <= lastColumn)
                {
                    if (_cursorColumn == _startColumn)
                    {
                        token.CursorPlace = CursorPlace.Beginning;
                    }
                    else if (_cursorColumn < _column)
                    {
                        token.CursorPlace = CursorPlace.Middle;
                    }
                    else
                    {
                        token.CursorPlace = CursorPlace.End;
                    }
                }
            }
            else
            {
                // Multi line token.
                if (_cursorLine == _startLine && _cursorColumn >= _startColumn)
                {
                    // Is in first line.
                    token.CursorPlace = _cursorColumn == _startColumn ? CursorPlace.Beginning : CursorPlace.Middle;
                }
                else if (_cursorLine == _line && _cursorColumn <= lastColumn)
                {
                    // Is in last line.
                    token.CursorPlace = _cursorColumn < _column ? CursorPlace.Middle : CursorPlace.End;
                }
                else if (_cursorLine > _startLine && _cursorLine < _line)
                {
                    // Is in middle line.
                    token.CursorPlace = CursorPlace.Middle;
                }
            }
        }

        _lastToken = token;
        return token;
    }

    private Token MakeLiteral(Variant literal)
    {
        var token = MakeToken(TokenType.Literal);
        token.Literal = literal;
        return token;
    }

    private Token MakeIdentifier(string identifier)
    {
        var token = MakeToken(TokenType.Identifier);
        token.Literal = Variant.FromStringName(identifier);
        return token;
    }

    private Token MakeError(string message)
    {
        var error = MakeToken(TokenType.Error);
        error.Literal = message;
        return error;
    }

    private void PushError(string message) => _errorStack.Add(MakeError(message));

    private void PushError(Token error) => _errorStack.Add(error);

    private Token MakeParenError(int paren)
    {
        if (_parenStack.Count == 0)
        {
            return MakeError($"Closing \"{Chr(paren)}\" doesn't have an opening counterpart.");
        }
        var error = MakeError($"Closing \"{Chr(paren)}\" doesn't match the opening \"{Chr(_parenStack[^1])}\".");
        _parenStack.RemoveAt(_parenStack.Count - 1); // Remove opening one anyway.
        return error;
    }

    private Token CheckVcsMarker(int test, TokenType doubleType)
    {
        var next = _position + 1;
        var chars = 2; // Two already matched.

        // Test before consuming characters, since we don't want to consume more than needed.
        while (next < _length && _source[next] == test)
        {
            chars++;
            next++;
        }
        if (chars >= 7)
        {
            // It is a VCS conflict marker.
            while (chars > 1)
            {
                // Consume all characters (first was already consumed by scan()).
                Advance();
                chars--;
            }
            return MakeToken(TokenType.VcsConflictMarker);
        }
        // It is only a regular double character token, so we consume the second character.
        Advance();
        return MakeToken(doubleType);
    }

    private Token Annotation()
    {
        if (CharUtils.IsUnicodeIdentifierStart(Peek()))
        {
            Advance(); // Consume start character.
        }
        else
        {
            PushError("Expected annotation identifier after \"@\".");
        }
        while (CharUtils.IsUnicodeIdentifierContinue(Peek()))
        {
            // Consume all identifier characters.
            Advance();
        }
        var annotation = MakeToken(TokenType.Annotation);
        annotation.Literal = Variant.FromStringName(annotation.Source);
        return annotation;
    }

    private Token PotentialIdentifier()
    {
        var onlyAscii = Peek(-1) < 128;

        // Consume all identifier characters.
        while (CharUtils.IsUnicodeIdentifierContinue(Peek()))
        {
            var c = Advance();
            onlyAscii = onlyAscii && c < 128;
        }

        var len = _position - _start;

        if (len == 1 && Peek(-1) == '_')
        {
            // Lone underscore.
            var token = MakeToken(TokenType.Underscore);
            token.Literal = "_";
            return token;
        }

        var name = Substring(_start, _start + len);
        if (len < MinKeywordLength || len > MaxKeywordLength)
        {
            // Cannot be a keyword, as the length doesn't match any.
            return MakeIdentifier(name);
        }

        if (!onlyAscii)
        {
            // Kept here in case the order with push_error matters.
            var id = MakeIdentifier(name);

            // Additional checks for identifiers but only in debug and if it's available in TextServer.
            var confusable = UnicodeSecurity.IsConfusable(name, s_keywordList);
            if (confusable >= 0)
            {
                PushError($"Identifier \"{name}\" is visually similar to the GDScript keyword \"{s_keywordList[confusable]}\" and thus not allowed.");
            }

            // Cannot be a keyword, as keywords are ASCII only.
            return id;
        }

        // Find if it's a keyword.
        if (s_keywords.TryGetValue(name, out var keyword))
        {
            var kw = MakeToken(keyword);
            kw.Literal = name;
            return kw;
        }

        // Check if it's a special literal
        if (len == 4)
        {
            if (name == "true")
            {
                return MakeLiteral(true);
            }
            if (name == "null")
            {
                return MakeLiteral(Variant.Nil);
            }
        }
        else if (len == 5 && name == "false")
        {
            return MakeLiteral(false);
        }

        // Not a keyword, so must be an identifier.
        return MakeIdentifier(name);
    }

    private void Newline(bool makeToken)
    {
        // Don't overwrite previous newline, nor create if we want a line continuation.
        if (makeToken && !_pendingNewline && !_lineContinuation)
        {
            var newline = new Token(TokenType.Newline)
            {
                StartLine = _line,
                EndLine = _line,
                StartColumn = _column - 1,
                EndColumn = _column,
            };
            _pendingNewline = true;
            _lastToken = newline;
            _lastNewline = newline;
        }

        // Increment line/column counters.
        _line++;
        _column = 1;
        if (_lineStarts.Count <= _line)
        {
            _lineStarts.Add(_position);
        }
        else
        {
            _lineStarts[_line] = _position;
        }
    }

    // Godot sets an error's columns by hand; these keep the error on the column where it was found.
    private Token MakeErrorAtColumn(string message, int startColumn, int endColumn)
    {
        var error = MakeError(message);
        error.StartColumn = startColumn;
        error.EndColumn = endColumn;
        return error;
    }

    // A string's errors are on the line where they were found (a multiline string's token starts on an earlier one).
    private Token MakeErrorAtLine(string message, int line, int startColumn)
    {
        var error = MakeError(message);
        error.StartLine = line;
        error.StartColumn = startColumn;
        return error;
    }

    // An unpaired lead surrogate's error covers its escape, on the line where it was.
    private Token MakeLeadSurrogateError(string message, int line, int column)
    {
        var error = MakeError(message);
        error.StartLine = line;
        error.StartColumn = column;
        error.EndLine = line;
        error.EndColumn = column + 2;
        return error;
    }

    private Token Number()
    {
        var numberBase = 10;
        var hasDecimal = false;
        var hasExponent = false;
        var hasError = false;
        var needDigits = false;
        Func<int, bool> digitCheckFunc = CharUtils.IsDigit;

        // Sign before hexadecimal or binary.
        if ((Peek(-1) == '+' || Peek(-1) == '-') && Peek() == '0')
        {
            Advance();
        }

        if (Peek(-1) == '.')
        {
            hasDecimal = true;
        }
        else if (Peek(-1) == '0')
        {
            if (Peek() == 'x' || Peek() == 'X')
            {
                // Hexadecimal.
                numberBase = 16;
                digitCheckFunc = CharUtils.IsHexDigit;
                needDigits = true;
                Advance();
            }
            else if (Peek() == 'b' || Peek() == 'B')
            {
                // Binary.
                numberBase = 2;
                digitCheckFunc = CharUtils.IsBinaryDigit;
                needDigits = true;
                Advance();
            }
        }

        if (numberBase != 10 && CharUtils.IsUnderscore(Peek()))
        {
            // Disallow `0x_` and `0b_`.
            PushError(MakeErrorAtColumn($"Unexpected underscore after \"0{Chr(Peek(-1))}\".", _column, _column + 1));
            hasError = true;
        }
        var previousWasUnderscore = false; // Allow `_` to be used in a number, for readability.
        while (digitCheckFunc(Peek()) || CharUtils.IsUnderscore(Peek()))
        {
            if (CharUtils.IsUnderscore(Peek()))
            {
                if (previousWasUnderscore)
                {
                    PushError(MakeErrorAtColumn("Multiple underscores cannot be adjacent in a numeric literal.", _column, _column + 1));
                }
                previousWasUnderscore = true;
            }
            else
            {
                needDigits = false;
                previousWasUnderscore = false;
            }
            Advance();
        }

        // It might be a ".." token (instead of decimal point) so we check if it's not.
        if (Peek() == '.' && Peek(1) != '.')
        {
            if (numberBase == 10 && !hasDecimal)
            {
                hasDecimal = true;
            }
            else if (numberBase == 10)
            {
                PushError(MakeErrorAtColumn("Cannot use a decimal point twice in a number.", _column, _column + 1));
                hasError = true;
            }
            else if (numberBase == 16)
            {
                PushError(MakeErrorAtColumn("Cannot use a decimal point in a hexadecimal number.", _column, _column + 1));
                hasError = true;
            }
            else
            {
                PushError(MakeErrorAtColumn("Cannot use a decimal point in a binary number.", _column, _column + 1));
                hasError = true;
            }
            if (!hasError)
            {
                Advance();

                // Consume decimal digits.
                if (CharUtils.IsUnderscore(Peek()))
                {
                    // Disallow `10._`, but allow `10.`.
                    PushError(MakeErrorAtColumn("Unexpected underscore after decimal point.", _column, _column + 1));
                    hasError = true;
                }
                previousWasUnderscore = false;
                while (CharUtils.IsDigit(Peek()) || CharUtils.IsUnderscore(Peek()))
                {
                    if (CharUtils.IsUnderscore(Peek()))
                    {
                        if (previousWasUnderscore)
                        {
                            PushError(MakeErrorAtColumn("Multiple underscores cannot be adjacent in a numeric literal.", _column, _column + 1));
                        }
                        previousWasUnderscore = true;
                    }
                    else
                    {
                        previousWasUnderscore = false;
                    }
                    Advance();
                }
            }
        }
        if (numberBase == 10)
        {
            if (Peek() == 'e' || Peek() == 'E')
            {
                hasExponent = true;
                Advance();
                if (Peek() == '+' || Peek() == '-')
                {
                    // Exponent sign.
                    Advance();
                }
                // Consume exponent digits.
                if (!CharUtils.IsDigit(Peek()))
                {
                    PushError(MakeErrorAtColumn("Expected exponent value after \"e\".", _column, _column + 1));
                }
                previousWasUnderscore = false;
                while (CharUtils.IsDigit(Peek()) || CharUtils.IsUnderscore(Peek()))
                {
                    if (CharUtils.IsUnderscore(Peek()))
                    {
                        if (previousWasUnderscore)
                        {
                            PushError(MakeErrorAtColumn("Multiple underscores cannot be adjacent in a numeric literal.", _column, _column + 1));
                        }
                        previousWasUnderscore = true;
                    }
                    else
                    {
                        previousWasUnderscore = false;
                    }
                    Advance();
                }
            }
        }

        if (needDigits)
        {
            // No digits in hex or bin literal.
            return MakeErrorAtColumn(
                $"Expected {(numberBase == 16 ? "hexadecimal" : "binary")} digit after \"0{(numberBase == 16 ? 'x' : 'b')}\".",
                _column, _column + 1);
        }

        // Detect extra decimal point.
        if (!hasError && hasDecimal && Peek() == '.' && Peek(1) != '.')
        {
            PushError(MakeErrorAtColumn("Cannot use a decimal point twice in a number.", _column, _column + 1));
        }
        else if (CharUtils.IsUnicodeIdentifierStart(Peek()) || CharUtils.IsUnicodeIdentifierContinue(Peek()))
        {
            // Letter at the end of the number.
            PushError("Invalid numeric notation.");
        }

        // Create a string with the whole number.
        var number = Substring(_start, _position).Replace("_", "", StringComparison.Ordinal);

        // Convert to the appropriate literal type.
        if (numberBase == 16)
        {
            return MakeLiteral(GodotString.HexToInt(number));
        }
        if (numberBase == 2)
        {
            return MakeLiteral(GodotString.BinToInt(number));
        }
        if (hasDecimal || hasExponent)
        {
            return MakeLiteral(GodotString.ToFloat(number));
        }
        return MakeLiteral(GodotString.ToInt(number));
    }

    private enum StringType
    {
        Regular,
        Name,
        NodePath,
    }

    private Token String()
    {
        var isRaw = false;
        var isMultiline = false;
        var type = StringType.Regular;

        if (Peek(-1) == 'r')
        {
            isRaw = true;
            Advance();
        }
        else if (Peek(-1) == '&')
        {
            type = StringType.Name;
            Advance();
        }
        else if (Peek(-1) == '^')
        {
            type = StringType.NodePath;
            Advance();
        }

        var quoteChar = Peek(-1);

        if (Peek() == quoteChar && Peek(1) == quoteChar)
        {
            isMultiline = true;
            // Consume all quotes.
            Advance();
            Advance();
        }

        var result = new StringBuilder();
        var prev = 0;
        var prevPos = 0;
        var prevLine = 0;

        for (;;)
        {
            // Consume actual string.
            if (IsAtEnd)
            {
                return MakeError("Unterminated string.");
            }

            var ch = Peek();

            if (ch == 0x200E || ch == 0x200F || (ch >= 0x202A && ch <= 0x202E) || (ch >= 0x2066 && ch <= 0x2069))
            {
                var message = isRaw
                    ? "Invisible text direction control character present in the string, use regular string literal instead of r-string."
                    : "Invisible text direction control character present in the string, escape it (\"\\u" + GodotString.NumInt64Hex(ch) + "\") to avoid confusion.";
                var error = MakeErrorAtLine(message, _line, _column);
                error.EndColumn = _column + 1;
                PushError(error);
            }

            if (ch == '\\')
            {
                // Escape pattern.
                Advance();
                if (IsAtEnd)
                {
                    return MakeError("Unterminated string.");
                }

                if (isRaw)
                {
                    if (Peek() == quoteChar)
                    {
                        Advance();
                        if (IsAtEnd)
                        {
                            return MakeError("Unterminated string.");
                        }
                        result.Append('\\');
                        AppendCodePoint(result, quoteChar);
                    }
                    else if (Peek() == '\\')
                    {
                        // For `\\\"`.
                        Advance();
                        if (IsAtEnd)
                        {
                            return MakeError("Unterminated string.");
                        }
                        result.Append('\\');
                        result.Append('\\');
                    }
                    else
                    {
                        result.Append('\\');
                    }
                }
                else
                {
                    // Grab escape character.
                    var code = Peek();
                    Advance();
                    if (IsAtEnd)
                    {
                        return MakeError("Unterminated string.");
                    }

                    var escaped = 0;
                    var validEscape = true;

                    switch (code)
                    {
                        case 'a':
                            escaped = '\a';
                            break;
                        case 'b':
                            escaped = '\b';
                            break;
                        case 'f':
                            escaped = '\f';
                            break;
                        case 'n':
                            escaped = '\n';
                            break;
                        case 'r':
                            escaped = '\r';
                            break;
                        case 't':
                            escaped = '\t';
                            break;
                        case 'v':
                            escaped = '\v';
                            break;
                        case '\'':
                            escaped = '\'';
                            break;
                        case '\"':
                            escaped = '\"';
                            break;
                        case '\\':
                            escaped = '\\';
                            break;
                        case 'U':
                        case 'u':
                        {
                            // Hexadecimal sequence.
                            var hexLen = code == 'U' ? 6 : 4;
                            for (var j = 0; j < hexLen; j++)
                            {
                                if (IsAtEnd)
                                {
                                    return MakeError("Unterminated string.");
                                }

                                var digit = Peek();
                                int value;
                                if (CharUtils.IsDigit(digit))
                                {
                                    value = digit - '0';
                                }
                                else if (digit >= 'a' && digit <= 'f')
                                {
                                    value = digit - 'a' + 10;
                                }
                                else if (digit >= 'A' && digit <= 'F')
                                {
                                    value = digit - 'A' + 10;
                                }
                                else
                                {
                                    // Make error, but keep parsing the string.
                                    var error = MakeErrorAtLine("Invalid hexadecimal digit in unicode escape sequence.", _line, _column);
                                    error.EndColumn = _column + 1;
                                    PushError(error);
                                    validEscape = false;
                                    break;
                                }

                                escaped <<= 4;
                                escaped |= value;

                                Advance();
                            }
                            break;
                        }
                        case '\r':
                            if (Peek() != '\n')
                            {
                                // Carriage return without newline in string. (???)
                                // Just add it to the string and keep going.
                                AppendCodePoint(result, ch);
                                Advance();
                                break;
                            }
                            goto case '\n';
                        case '\n':
                            // Escaping newline.
                            Newline(false);
                            validEscape = false; // Don't add to the string.
                            break;
                        default:
                        {
                            var error = MakeErrorAtLine("Invalid escape in string.", _line, _column - 2);
                            PushError(error);
                            validEscape = false;
                            break;
                        }
                    }
                    // Parse UTF-16 pair.
                    if (validEscape)
                    {
                        if ((escaped & 0xfffffc00) == 0xd800)
                        {
                            if (prev == 0)
                            {
                                prev = escaped;
                                prevPos = _column - 2;
                                prevLine = _line;
                                continue;
                            }
                            var error = MakeErrorAtLine("Invalid UTF-16 sequence in string, unpaired lead surrogate.", _line, _column - 2);
                            PushError(error);
                            validEscape = false;
                            prev = 0;
                        }
                        else if ((escaped & 0xfffffc00) == 0xdc00)
                        {
                            if (prev == 0)
                            {
                                var error = MakeErrorAtLine("Invalid UTF-16 sequence in string, unpaired trail surrogate.", _line, _column - 2);
                                PushError(error);
                                validEscape = false;
                            }
                            else
                            {
                                escaped = (prev << 10) + escaped - ((0xd800 << 10) + 0xdc00 - 0x10000);
                                prev = 0;
                            }
                        }
                        if (prev != 0)
                        {
                            PushError(MakeLeadSurrogateError("Invalid UTF-16 sequence in string, unpaired lead surrogate.", prevLine, prevPos));
                            prev = 0;
                        }
                    }

                    if (validEscape)
                    {
                        AppendCodePoint(result, escaped);
                    }
                }
            }
            else if (ch == quoteChar)
            {
                if (prev != 0)
                {
                    PushError(MakeLeadSurrogateError("Invalid UTF-16 sequence in string, unpaired lead surrogate", prevLine, prevPos));
                    prev = 0;
                }
                Advance();
                if (isMultiline)
                {
                    if (Peek() == quoteChar && Peek(1) == quoteChar)
                    {
                        // Ended the multiline string. Consume all quotes.
                        Advance();
                        Advance();
                        break;
                    }
                    // Not a multiline string termination, add consumed quote.
                    AppendCodePoint(result, quoteChar);
                }
                else
                {
                    // Ended single-line string.
                    break;
                }
            }
            else
            {
                if (prev != 0)
                {
                    PushError(MakeLeadSurrogateError("Invalid UTF-16 sequence in string, unpaired lead surrogate", prevLine, prevPos));
                    prev = 0;
                }
                AppendCodePoint(result, ch);
                Advance();
                if (ch == '\n')
                {
                    Newline(false);
                }
            }
        }
        if (prev != 0)
        {
            PushError(MakeLeadSurrogateError("Invalid UTF-16 sequence in string, unpaired lead surrogate", prevLine, prevPos));
        }

        // Make the literal.
        var text = result.ToString();
        var literal = type switch
        {
            StringType.Name => Variant.FromStringName(text),
            StringType.NodePath => Variant.FromNodePath(text),
            _ => Variant.FromString(text),
        };

        return MakeLiteral(literal);
    }

    private void CheckIndent()
    {
        if (_column != 1)
        {
            InternalErrors.Add("Checking tokenizer indentation in the middle of a line.");
            return;
        }

        if (IsAtEnd)
        {
            // Send dedents for every indent level.
            _pendingIndents -= IndentLevel;
            _indentStack.Clear();
            return;
        }

        for (;;)
        {
            var currentIndentChar = Peek();
            var indentCount = 0;

            if (currentIndentChar != ' ' && currentIndentChar != '\t' && currentIndentChar != '\r'
                && currentIndentChar != '\n' && currentIndentChar != '#')
            {
                // First character of the line is not whitespace, so we clear all indentation levels.
                // Unless we are in a continuation or in multiline mode (inside expression).
                if (_lineContinuation || _multilineMode)
                {
                    return;
                }
                _pendingIndents -= IndentLevel;
                _indentStack.Clear();
                return;
            }

            if (Peek() == '\r')
            {
                Advance();
                if (Peek() != '\n')
                {
                    PushError("Stray carriage return character in source code.");
                }
            }
            if (Peek() == '\n')
            {
                // Empty line, keep going.
                Advance();
                Newline(false);
                continue;
            }

            // Check indent level.
            var mixed = false;
            while (!IsAtEnd)
            {
                var space = Peek();
                if (space == '\t')
                {
                    // Counting tab indent with the configured tab size, allows error tolerant parsing in the editor,
                    // so that autocompletion still is functional when a file contains mixed indentation.
                    indentCount += TabSize;
                }
                else if (space == ' ')
                {
                    indentCount += 1;
                }
                else
                {
                    break;
                }
                mixed = mixed || space != currentIndentChar;
                Advance();
            }

            if (IsAtEnd)
            {
                // Reached the end with an empty line, so just dedent as much as needed.
                _pendingIndents -= IndentLevel;
                _indentStack.Clear();
                return;
            }

            if (Peek() == '\r')
            {
                Advance();
                if (Peek() != '\n')
                {
                    PushError("Stray carriage return character in source code.");
                }
            }
            if (Peek() == '\n')
            {
                // Empty line, keep going.
                Advance();
                Newline(false);
                continue;
            }
            if (Peek() == '#')
            {
                // Comment. Advance to the next line.
                var comment = new StringBuilder();
                while (Peek() != '\n' && !IsAtEnd)
                {
                    AppendCodePoint(comment, Advance());
                }
                _comments[_line] = new CommentData(comment.ToString(), true);
                if (IsAtEnd)
                {
                    // Reached the end with an empty line, so just dedent as much as needed.
                    _pendingIndents -= IndentLevel;
                    _indentStack.Clear();
                    return;
                }
                Advance(); // Consume '\n'.
                Newline(false);
                continue;
            }

            if (mixed && !_lineContinuation && !_multilineMode)
            {
                var error = MakeError("Mixed use of tabs and spaces for indentation.");
                error.StartLine = _line;
                error.StartColumn = 1;
                PushError(error);
            }

            if (_lineContinuation || _multilineMode)
            {
                // We cleared up all the whitespace at the beginning of the line.
                // If this is a line continuation or we're in multiline mode then we don't want any indentation changes.
                return;
            }

            // Check if indentation character is consistent.
            if (_indentChar == '\0')
            {
                // First time indenting, choose character now.
                _indentChar = currentIndentChar;
            }
            else if (currentIndentChar != _indentChar)
            {
                var error = MakeError($"Used {GetIndentCharName(currentIndentChar)} character for indentation instead of {GetIndentCharName(_indentChar)} as used before in the file.");
                error.StartLine = _line;
                error.StartColumn = 1;
                PushError(error);
            }

            // Now we can do actual indentation changes.

            // Check if indent or dedent.
            var previousIndent = 0;
            if (IndentLevel > 0)
            {
                previousIndent = _indentStack[^1];
            }
            if (indentCount == previousIndent)
            {
                // No change in indentation.
                return;
            }
            if (indentCount > previousIndent)
            {
                // Indentation increased.
                _indentStack.Add(indentCount);
                _pendingIndents++;
            }
            else
            {
                // Indentation decreased (dedent).
                if (IndentLevel == 0)
                {
                    PushError("Tokenizer bug: trying to dedent without previous indent.");
                    return;
                }
                while (IndentLevel > 0 && _indentStack[^1] > indentCount)
                {
                    _indentStack.RemoveAt(_indentStack.Count - 1);
                    _pendingIndents--;
                }
                if ((IndentLevel > 0 && _indentStack[^1] != indentCount) || (IndentLevel == 0 && indentCount != 0))
                {
                    // Mismatched indentation alignment.
                    var error = MakeError("Unindent doesn't match the previous indentation level.");
                    error.StartLine = _line;
                    error.StartColumn = 1;
                    error.EndColumn = _column + 1;
                    PushError(error);
                    // Still, we'll be lenient and keep going, so keep this level in the stack.
                    _indentStack.Add(indentCount);
                }
            }
            break; // Get out of the loop in any case.
        }
    }

    private string GetIndentCharName(int ch)
    {
        if (ch != ' ' && ch != '\t')
        {
            InternalErrors.Add("Condition \"ch != ' ' && ch != '\\t'\" is true.");
            return GodotString.CEscape(Chr(ch));
        }
        return ch == ' ' ? "space" : "tab";
    }

    private void SkipWhitespace()
    {
        if (_pendingIndents != 0)
        {
            // Still have some indent/dedent tokens to give.
            return;
        }

        var isBol = _column == 1; // Beginning of line.

        if (isBol)
        {
            CheckIndent();
            return;
        }

        for (;;)
        {
            var c = Peek();
            switch (c)
            {
                case ' ':
                case '\t':
                    Advance();
                    break;
                case '\r':
                    Advance(); // Consume either way.
                    if (Peek() != '\n')
                    {
                        PushError("Stray carriage return character in source code.");
                        return;
                    }
                    break;
                case '\n':
                    Advance();
                    Newline(!isBol); // Don't create new line token if line is empty.
                    CheckIndent();
                    break;
                case '#':
                {
                    // Comment.
                    var comment = new StringBuilder();
                    while (Peek() != '\n' && !IsAtEnd)
                    {
                        AppendCodePoint(comment, Advance());
                    }
                    _comments[_line] = new CommentData(comment.ToString(), isBol);
                    if (IsAtEnd)
                    {
                        return;
                    }
                    Advance(); // Consume '\n'
                    Newline(!isBol);
                    CheckIndent();
                    break;
                }
                default:
                    return;
            }
        }
    }

    /// <summary>Godot's <c>scan()</c>: the next token, with its UTF-16 offsets filled in.</summary>
    public Token Scan()
    {
        var token = ScanToken();
        token.StartOffset = GetOffset(token.StartLine, token.StartColumn);
        token.EndOffset = Math.Max(token.StartOffset, GetOffset(token.EndLine, token.EndColumn));
        return token;
    }

    private Token ScanToken()
    {
        if (HasError)
        {
            return PopError();
        }

        SkipWhitespace();

        if (_pendingNewline)
        {
            _pendingNewline = false;
            if (!_multilineMode)
            {
                // Don't return newline tokens on multiline mode.
                return _lastNewline;
            }
        }

        // Check for potential errors after skipping whitespace().
        if (HasError)
        {
            return PopError();
        }

        _start = _position;
        _startLine = _line;
        _startColumn = _column;

        if (_pendingIndents != 0)
        {
            // Adjust position for indent.
            _start -= _startColumn - 1;
            _startColumn = 1;
            if (_pendingIndents > 0)
            {
                // Indents.
                _pendingIndents--;
                return MakeToken(TokenType.Indent);
            }
            // Dedents.
            _pendingIndents++;
            var dedent = MakeToken(TokenType.Dedent);
            dedent.EndColumn += 1;
            return dedent;
        }

        if (IsAtEnd)
        {
            return MakeToken(TokenType.Eof);
        }

        var c = Advance();

        if (c == '\\')
        {
            // Line continuation with backslash.
            if (Peek() == '\r')
            {
                if (Peek(1) != '\n')
                {
                    return MakeError("Unexpected carriage return character.");
                }
                Advance();
            }
            if (Peek() != '\n')
            {
                return MakeError("Expected new line after \"\\\".");
            }
            Advance();
            Newline(false);
            _lineContinuation = true;
            SkipWhitespace(); // Skip whitespace/comment lines after `\`. See GH-89403.
            _continuationLines.Add(_line);
            return ScanToken(); // Recurse to get next token.
        }

        _lineContinuation = false;

        if (CharUtils.IsDigit(c))
        {
            return Number();
        }
        if (c == 'r' && (Peek() == '"' || Peek() == '\''))
        {
            // Raw string literals.
            return String();
        }
        if (CharUtils.IsUnicodeIdentifierStart(c))
        {
            return PotentialIdentifier();
        }

        switch (c)
        {
            // String literals.
            case '"':
            case '\'':
                return String();

            // Annotation.
            case '@':
                return Annotation();

            // Single characters.
            case '~':
                return MakeToken(TokenType.Tilde);
            case ',':
                return MakeToken(TokenType.Comma);
            case ':':
                return MakeToken(TokenType.Colon);
            case ';':
                return MakeToken(TokenType.Semicolon);
            case '$':
                return MakeToken(TokenType.Dollar);
            case '?':
                return MakeToken(TokenType.QuestionMark);
            case '`':
                return MakeToken(TokenType.Backtick);

            // Parens.
            case '(':
                PushParen('(');
                return MakeToken(TokenType.ParenthesisOpen);
            case '[':
                PushParen('[');
                return MakeToken(TokenType.BracketOpen);
            case '{':
                PushParen('{');
                return MakeToken(TokenType.BraceOpen);
            case ')':
                if (!PopParen('('))
                {
                    return MakeParenError(c);
                }
                return MakeToken(TokenType.ParenthesisClose);
            case ']':
                if (!PopParen('['))
                {
                    return MakeParenError(c);
                }
                return MakeToken(TokenType.BracketClose);
            case '}':
                if (!PopParen('{'))
                {
                    return MakeParenError(c);
                }
                return MakeToken(TokenType.BraceClose);

            // Double characters.
            case '!':
                if (Peek() == '=')
                {
                    Advance();
                    return MakeToken(TokenType.BangEqual);
                }
                return MakeToken(TokenType.Bang);
            case '.':
                if (Peek() == '.')
                {
                    Advance();
                    if (Peek() == '.')
                    {
                        Advance();
                        return MakeToken(TokenType.PeriodPeriodPeriod);
                    }
                    return MakeToken(TokenType.PeriodPeriod);
                }
                if (CharUtils.IsDigit(Peek()))
                {
                    // Number starting with '.'.
                    return Number();
                }
                return MakeToken(TokenType.Period);
            case '+':
                if (Peek() == '=')
                {
                    Advance();
                    return MakeToken(TokenType.PlusEqual);
                }
                if (CharUtils.IsDigit(Peek()) && !_lastToken.CanPrecedeBinOp())
                {
                    // Number starting with '+'.
                    return Number();
                }
                return MakeToken(TokenType.Plus);
            case '-':
                if (Peek() == '=')
                {
                    Advance();
                    return MakeToken(TokenType.MinusEqual);
                }
                if (CharUtils.IsDigit(Peek()) && !_lastToken.CanPrecedeBinOp())
                {
                    // Number starting with '-'.
                    return Number();
                }
                if (Peek() == '>')
                {
                    Advance();
                    return MakeToken(TokenType.ForwardArrow);
                }
                return MakeToken(TokenType.Minus);
            case '*':
                if (Peek() == '=')
                {
                    Advance();
                    return MakeToken(TokenType.StarEqual);
                }
                if (Peek() == '*')
                {
                    if (Peek(1) == '=')
                    {
                        Advance();
                        Advance(); // Advance both '*' and '='
                        return MakeToken(TokenType.StarStarEqual);
                    }
                    Advance();
                    return MakeToken(TokenType.StarStar);
                }
                return MakeToken(TokenType.Star);
            case '/':
                if (Peek() == '=')
                {
                    Advance();
                    return MakeToken(TokenType.SlashEqual);
                }
                return MakeToken(TokenType.Slash);
            case '%':
                if (Peek() == '=')
                {
                    Advance();
                    return MakeToken(TokenType.PercentEqual);
                }
                return MakeToken(TokenType.Percent);
            case '^':
                if (Peek() == '=')
                {
                    Advance();
                    return MakeToken(TokenType.CaretEqual);
                }
                if (Peek() == '"' || Peek() == '\'')
                {
                    // Node path
                    return String();
                }
                return MakeToken(TokenType.Caret);
            case '&':
                if (Peek() == '&')
                {
                    Advance();
                    return MakeToken(TokenType.AmpersandAmpersand);
                }
                if (Peek() == '=')
                {
                    Advance();
                    return MakeToken(TokenType.AmpersandEqual);
                }
                if (Peek() == '"' || Peek() == '\'')
                {
                    // String Name
                    return String();
                }
                return MakeToken(TokenType.Ampersand);
            case '|':
                if (Peek() == '|')
                {
                    Advance();
                    return MakeToken(TokenType.PipePipe);
                }
                if (Peek() == '=')
                {
                    Advance();
                    return MakeToken(TokenType.PipeEqual);
                }
                return MakeToken(TokenType.Pipe);

            // Potential VCS conflict markers.
            case '=':
                if (Peek() == '=')
                {
                    return CheckVcsMarker('=', TokenType.EqualEqual);
                }
                return MakeToken(TokenType.Equal);
            case '<':
                if (Peek() == '=')
                {
                    Advance();
                    return MakeToken(TokenType.LessEqual);
                }
                if (Peek() == '<')
                {
                    if (Peek(1) == '=')
                    {
                        Advance();
                        Advance(); // Advance both '<' and '='
                        return MakeToken(TokenType.LessLessEqual);
                    }
                    return CheckVcsMarker('<', TokenType.LessLess);
                }
                return MakeToken(TokenType.Less);
            case '>':
                if (Peek() == '=')
                {
                    Advance();
                    return MakeToken(TokenType.GreaterEqual);
                }
                if (Peek() == '>')
                {
                    if (Peek(1) == '=')
                    {
                        Advance();
                        Advance(); // Advance both '>' and '='
                        return MakeToken(TokenType.GreaterGreaterEqual);
                    }
                    return CheckVcsMarker('>', TokenType.GreaterGreater);
                }
                return MakeToken(TokenType.Greater);

            default:
                if (CharUtils.IsWhitespace(c))
                {
                    return MakeError(string.Create(CultureInfo.InvariantCulture, $"Invalid white space character U+{c:X4}."));
                }
                return MakeError(string.Create(CultureInfo.InvariantCulture, $"Invalid character \"{Chr(c)}\" (U+{c:X4})."));
        }
    }

    private static string Chr(int c) => Rune.IsValid(c) ? char.ConvertFromUtf32(c) : ((char)c).ToString();

    private static void AppendCodePoint(StringBuilder builder, int c)
    {
        if (Rune.IsValid(c))
        {
            builder.Append(char.ConvertFromUtf32(c));
        }
        else if (c is >= 0 and <= 0xFFFF)
        {
            builder.Append((char)c); // A lone surrogate, as Godot keeps it.
        }
        else
        {
            builder.Append('\uFFFD'); // Beyond Unicode: Godot keeps the value, a .NET string can't.
        }
    }
}
