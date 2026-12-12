using System.Collections.Immutable;
using System.Globalization;
using System.Text;

namespace Codalus.Godot;

/// <summary>Where a Godot text file stops making sense, worded as Godot words it (line from 1).</summary>
public sealed record GodotTextError(int Line, string Message)
{
    public override string ToString() => $"line {Line}: {Message}";
}

/// <summary>A tag of a Godot text file: <c>[name field=value …]</c>, or a ConfigFile section's <c>[name]</c>.</summary>
public sealed record GodotTag(string Name, ImmutableArray<KeyValuePair<string, GodotValue>> Fields, int Line)
{
    /// <summary>The value of a field (the last one of that name, as Godot keeps it).</summary>
    public GodotValue? this[string field]
    {
        get
        {
            for (var i = Fields.Length - 1; i >= 0; i--)
            {
                if (Fields[i].Key == field)
                {
                    return Fields[i].Value;
                }
            }

            return null;
        }
    }
}

/// <summary>
/// Godot's text Variant syntax, ported from <c>core/variant/variant_parser.cpp</c> (Godot 4.8, MIT): the tokenizer
/// (<c>get_token</c>), values (<c>parse_value</c>, kept as written rather than built into engine objects), tags
/// (<c>_parse_tag</c>, simple or with fields) and the loop of tags and assignments the text formats are made of
/// (<c>parse_tag_assign_eof</c>). Errors carry Godot's own messages.
/// </summary>
internal sealed class VariantText
{
    internal enum TokenType
    {
        CurlyBracketOpen,
        CurlyBracketClose,
        BracketOpen,
        BracketClose,
        ParenthesisOpen,
        ParenthesisClose,
        Identifier,
        String,
        StringName,
        Number,
        Color,
        Colon,
        Comma,
        Period,
        Equal,
        Eof,
    }

    internal readonly record struct Token(TokenType Type, string? Text = null, GodotValue? Value = null);

    /// <summary>One step of <see cref="NextEntry"/>: a tag, a <c>key=value</c> assignment, or the end of the text.</summary>
    internal readonly record struct Entry(GodotTag? Tag, string? Key, GodotValue? Value, int Line)
    {
        public bool IsEof => Tag is null && Key is null;
    }

    private static readonly string[] s_tokenNames =
    [
        "'{'", "'}'", "'['", "']'", "'('", "')'", "identifier", "string", "string_name", "number", "color", "':'", "','", "'.'", "'='", "EOF",
    ];

    private readonly string _text;
    private int _position;

    public VariantText(string text)
    {
        _text = text;

        // Godot skips a UTF-8 byte order mark at the start of the file.
        if (_text.Length > 0 && _text[0] == '﻿')
        {
            _position = 1;
        }
    }

    /// <summary>The current line, from 1.</summary>
    public int Line { get; private set; } = 1;

    public bool IsEof => _position >= _text.Length;

    private int Get() => _position < _text.Length ? _text[_position++] : -1;

    /// <summary>Godot's <c>saved</c> character: the one read last is read again.</summary>
    private void Unget(int c)
    {
        if (c >= 0)
        {
            _position--;
        }
    }

    private static GodotFormatException Error(string message, int line) => new(message, line);

    // ------------------------------------------------------------------ tokens (get_token)

    public Token NextToken()
    {
        while (true)
        {
            var c = Get();
            if (c is -1 or 0)
            {
                return new Token(TokenType.Eof);
            }

            switch (c)
            {
                case '\n':
                    Line++;
                    continue;
                case '{':
                    return new Token(TokenType.CurlyBracketOpen);
                case '}':
                    return new Token(TokenType.CurlyBracketClose);
                case '[':
                    return new Token(TokenType.BracketOpen);
                case ']':
                    return new Token(TokenType.BracketClose);
                case '(':
                    return new Token(TokenType.ParenthesisOpen);
                case ')':
                    return new Token(TokenType.ParenthesisClose);
                case ':':
                    return new Token(TokenType.Colon);
                case ';':
                    while (true)
                    {
                        var ch = Get();
                        if (ch < 0)
                        {
                            return new Token(TokenType.Eof);
                        }

                        if (ch == '\n')
                        {
                            Line++;
                            break;
                        }
                    }

                    continue;
                case ',':
                    return new Token(TokenType.Comma);
                case '.':
                    return new Token(TokenType.Period);
                case '=':
                    return new Token(TokenType.Equal);
                case '#':
                {
                    var color = new StringBuilder("#");
                    while (true)
                    {
                        var ch = Get();
                        if (ch < 0)
                        {
                            return new Token(TokenType.Eof);
                        }

                        if (char.IsAsciiHexDigit((char)ch))
                        {
                            color.Append((char)ch);
                        }
                        else
                        {
                            Unget(ch);
                            break;
                        }
                    }

                    return new Token(TokenType.Color, color.ToString(), new GodotHtmlColor(color.ToString()));
                }

                case '@': // Compatibility with 3.x StringNames.
                case '&': // StringName.
                    if (Get() != '"')
                    {
                        throw Error("Expected '\"' after '&'", Line);
                    }

                    return ReadString(stringName: true);
                case '"':
                    return ReadString(stringName: false);
                default:
                    if (c <= 32)
                    {
                        continue;
                    }

                    return ReadNumberOrIdentifier(c);
            }
        }
    }

    private Token ReadString(bool stringName)
    {
        var text = new StringBuilder();
        var lead = 0;
        while (true)
        {
            var ch = Get();
            if (ch is -1 or 0)
            {
                throw Error("Unterminated string", Line);
            }

            if (ch == '"')
            {
                break;
            }

            if (ch == '\\')
            {
                var next = Get();
                if (next is -1 or 0)
                {
                    throw Error("Unterminated string", Line);
                }

                int result;
                switch (next)
                {
                    case 'b':
                        result = 8;
                        break;
                    case 't':
                        result = 9;
                        break;
                    case 'n':
                        result = 10;
                        break;
                    case 'f':
                        result = 12;
                        break;
                    case 'r':
                        result = 13;
                        break;
                    case 'U':
                    case 'u':
                    {
                        // Hexadecimal sequence.
                        var length = next == 'U' ? 6 : 4;
                        result = 0;
                        for (var j = 0; j < length; j++)
                        {
                            var h = Get();
                            if (h is -1 or 0)
                            {
                                throw Error("Unterminated string", Line);
                            }

                            if (!char.IsAsciiHexDigit((char)h))
                            {
                                throw Error("Malformed hex constant in string", Line);
                            }

                            result = (result << 4) | HexValue(h);
                        }

                        break;
                    }

                    default:
                        result = next;
                        break;
                }

                // Parse UTF-16 pair.
                if ((result & 0xfffffc00) == 0xd800)
                {
                    if (lead == 0)
                    {
                        lead = result;
                        continue;
                    }

                    throw Error("Invalid UTF-16 sequence in string, unpaired lead surrogate", Line);
                }

                if ((result & 0xfffffc00) == 0xdc00)
                {
                    if (lead == 0)
                    {
                        throw Error("Invalid UTF-16 sequence in string, unpaired trail surrogate", Line);
                    }

                    result = (lead << 10) + result - ((0xd800 << 10) + 0xdc00 - 0x10000);
                    lead = 0;
                }

                if (lead != 0)
                {
                    throw Error("Invalid UTF-16 sequence in string, unpaired lead surrogate", Line);
                }

                if (result is >= 0 and <= 0x10FFFF and not (>= 0xd800 and <= 0xdfff))
                {
                    text.Append(char.ConvertFromUtf32(result));
                }
            }
            else
            {
                if (lead != 0)
                {
                    throw Error("Invalid UTF-16 sequence in string, unpaired lead surrogate", Line);
                }

                if (ch == '\n')
                {
                    Line++;
                }

                text.Append((char)ch);
            }
        }

        if (lead != 0)
        {
            throw Error("Invalid UTF-16 sequence in string, unpaired lead surrogate", Line);
        }

        var value = text.ToString();
        return stringName ? new Token(TokenType.StringName, value, new GodotString(value, IsStringName: true)) : new Token(TokenType.String, value, new GodotString(value));
    }

    private Token ReadNumberOrIdentifier(int c)
    {
        var token = new StringBuilder();
        if (c == '-')
        {
            token.Append('-');
            c = Get();
        }

        if (c is >= '0' and <= '9')
        {
            // A number: Godot's reading states.
            const int Int = 1, Dec = 2, Exp = 3, Done = 4;
            var reading = Int;
            bool expSign = false, expBegun = false, isFloat = false;
            while (true)
            {
                switch (reading)
                {
                    case Int:
                        if (c is >= '0' and <= '9')
                        {
                        }
                        else if (c == '.')
                        {
                            reading = Dec;
                            isFloat = true;
                        }
                        else if (c is 'e' or 'E')
                        {
                            reading = Exp;
                            isFloat = true;
                        }
                        else
                        {
                            reading = Done;
                        }

                        break;
                    case Dec:
                        if (c is >= '0' and <= '9')
                        {
                        }
                        else if (c is 'e' or 'E')
                        {
                            reading = Exp;
                        }
                        else
                        {
                            reading = Done;
                        }

                        break;
                    case Exp:
                        if (c is >= '0' and <= '9')
                        {
                            expBegun = true;
                        }
                        else if (c is '-' or '+' && !expSign && !expBegun)
                        {
                            expSign = true;
                        }
                        else
                        {
                            reading = Done;
                        }

                        break;
                }

                if (reading == Done)
                {
                    break;
                }

                token.Append((char)c);
                c = Get();
            }

            Unget(c);
            var text = token.ToString();
            if (!isFloat && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
            {
                return new Token(TokenType.Number, text, new GodotInteger(integer));
            }

            return new Token(TokenType.Number, text, new GodotReal(double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var real) ? real : 0));
        }

        if (char.IsAsciiLetter((char)c) || c == '_')
        {
            var first = true;
            while (c >= 0 && (char.IsAsciiLetter((char)c) || c == '_' || (!first && c is >= '0' and <= '9')))
            {
                token.Append((char)c);
                c = Get();
                first = false;
            }

            Unget(c);
            return new Token(TokenType.Identifier, token.ToString());
        }

        throw Error("Unexpected character", Line);
    }

    private static int HexValue(int c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    private (int Position, int Line) Mark() => (_position, Line);

    private void Reset((int Position, int Line) mark) => (_position, Line) = mark;

    // ------------------------------------------------------------------ values (parse_value)

    public GodotValue ParseValue() => ParseValue(NextToken(), bare: false);

    /// <param name="bare">Whether a bare identifier is a value here (an <c>Object(…)</c>'s class, a typed array's element type).</param>
    public GodotValue ParseValue(Token token, bool bare)
    {
        switch (token.Type)
        {
            case TokenType.CurlyBracketOpen:
                return ParseDictionary();
            case TokenType.BracketOpen:
                return ParseArray();
            case TokenType.Number or TokenType.String or TokenType.StringName or TokenType.Color:
                return token.Value!;
            case TokenType.Identifier:
                return ParseIdentifier(token.Text!, bare);
            default:
                throw Error($"Expected value, got {s_tokenNames[(int)token.Type]}.", Line);
        }
    }

    private GodotValue ParseIdentifier(string id, bool bare)
    {
        switch (id)
        {
            case "true":
                return new GodotBool(true);
            case "false":
                return new GodotBool(false);
            case "null" or "nil":
                return GodotValue.Null;
            case "inf":
                return new GodotReal(double.PositiveInfinity);
            case "-inf" or "inf_neg":
                return new GodotReal(double.NegativeInfinity);
            case "nan":
                return new GodotReal(double.NaN);
        }

        var mark = Mark();
        var next = NextToken();
        var typeArguments = ImmutableArray<GodotValue>.Empty;
        if (id is "Array" or "Dictionary" && next.Type == TokenType.BracketOpen)
        {
            typeArguments = ParseList(TokenType.BracketClose, "Expected ',' or ']'");
            next = NextToken();
            if (next.Type != TokenType.ParenthesisOpen)
            {
                throw Error("Expected '('", Line);
            }
        }

        if (next.Type == TokenType.ParenthesisOpen)
        {
            return new GodotConstruct(id, typeArguments, ParseList(TokenType.ParenthesisClose, "Expected ',' or ')' in constructor"));
        }

        Reset(mark);
        return bare ? new GodotIdentifier(id) : throw Error($"Unexpected identifier '{id}'.", Line);
    }

    /// <summary>Values separated by commas up to <paramref name="close"/>; a value followed by <c>:</c> and another makes a <see cref="GodotPair"/>.</summary>
    private ImmutableArray<GodotValue> ParseList(TokenType close, string expected)
    {
        var items = ImmutableArray.CreateBuilder<GodotValue>();
        var token = NextToken();
        if (token.Type == close)
        {
            return items.ToImmutable();
        }

        while (true)
        {
            var value = ParseValue(token, bare: true);
            var next = NextToken();
            if (next.Type == TokenType.Colon)
            {
                value = new GodotPair(value, ParseValue(NextToken(), bare: true));
                next = NextToken();
            }

            items.Add(value);
            if (next.Type == close)
            {
                return items.ToImmutable();
            }

            if (next.Type != TokenType.Comma)
            {
                throw Error(next.Type == TokenType.Eof ? "Unexpected EOF while parsing constructor" : expected, Line);
            }

            token = NextToken();
        }
    }

    private GodotArray ParseArray()
    {
        var items = ImmutableArray.CreateBuilder<GodotValue>();
        var needComma = false;
        while (true)
        {
            var token = NextToken();
            if (token.Type == TokenType.Eof)
            {
                throw Error("Unexpected EOF while parsing array", Line);
            }

            if (token.Type == TokenType.BracketClose)
            {
                return new GodotArray(items.ToImmutable());
            }

            if (needComma)
            {
                if (token.Type != TokenType.Comma)
                {
                    throw Error("Expected ','", Line);
                }

                needComma = false;
                continue;
            }

            items.Add(ParseValue(token, bare: false));
            needComma = true;
        }
    }

    private GodotDictionary ParseDictionary()
    {
        var entries = ImmutableArray.CreateBuilder<KeyValuePair<GodotValue, GodotValue>>();
        var needComma = false;
        while (true)
        {
            var token = NextToken();
            if (token.Type == TokenType.Eof)
            {
                throw Error("Unexpected EOF while parsing dictionary", Line);
            }

            if (token.Type == TokenType.CurlyBracketClose)
            {
                return new GodotDictionary(entries.ToImmutable());
            }

            if (needComma)
            {
                if (token.Type != TokenType.Comma)
                {
                    throw Error("Expected '}' or ','", Line);
                }

                needComma = false;
                continue;
            }

            var key = ParseValue(token, bare: false);
            if (NextToken().Type != TokenType.Colon)
            {
                throw Error("Expected ':'", Line);
            }

            entries.Add(new(key, ParseValue(NextToken(), bare: false)));
            needComma = true;
        }
    }

    // ------------------------------------------------------------------ tags (_parse_tag) and entries (parse_tag_assign_eof)

    /// <summary>A tag whose <c>[</c> was read; <paramref name="simple"/>: a ConfigFile section, its name read as written up to an unescaped <c>]</c>.</summary>
    private GodotTag ParseTag(bool simple, int line)
    {
        if (simple)
        {
            var name = new StringBuilder();
            var escaping = false;
            while (true)
            {
                var c = Get();
                if (c < 0)
                {
                    throw Error("Unexpected EOF while parsing simple tag", Line);
                }

                if (c == ']')
                {
                    if (escaping)
                    {
                        escaping = false;
                    }
                    else
                    {
                        break;
                    }
                }
                else if (c == '\\')
                {
                    escaping = true;
                }
                else
                {
                    escaping = false;
                }

                if (c == '\n')
                {
                    Line++;
                }

                name.Append((char)c);
            }

            return new GodotTag(name.ToString().Trim(), [], line);
        }

        var token = NextToken();
        if (token.Type != TokenType.Identifier)
        {
            throw Error("Expected identifier (tag name)", Line);
        }

        var tagName = token.Text!;
        var parsingTag = true;
        var fields = ImmutableArray.CreateBuilder<KeyValuePair<string, GodotValue>>();
        while (true)
        {
            if (IsEof)
            {
                throw Error($"Unexpected EOF while parsing tag '{tagName}'", Line);
            }

            token = NextToken();
            if (token.Type == TokenType.BracketClose)
            {
                break;
            }

            if (parsingTag && token.Type == TokenType.Period)
            {
                tagName += "."; // Support tags such as [someprop.Android] for specific platforms.
                token = NextToken();
            }
            else if (parsingTag && token.Type == TokenType.Colon)
            {
                tagName += ":";
                token = NextToken();
            }
            else
            {
                parsingTag = false;
            }

            if (token.Type != TokenType.Identifier)
            {
                throw Error("Expected identifier", Line);
            }

            var id = token.Text!;
            if (parsingTag)
            {
                tagName += id;
                continue;
            }

            if (NextToken().Type != TokenType.Equal)
            {
                throw Error("Expected '=' after identifier", Line);
            }

            fields.Add(new(id, ParseValue(NextToken(), bare: false)));
        }

        return new GodotTag(tagName, fields.ToImmutable(), line);
    }

    /// <summary>The next tag or <c>key=value</c> (Godot's <c>parse_tag_assign_eof</c>); <paramref name="simpleTags"/> for ConfigFile sections.</summary>
    public Entry NextEntry(bool simpleTags)
    {
        var what = new StringBuilder();
        var line = Line;
        while (true)
        {
            var c = Get();
            if (c is -1 or 0)
            {
                return default;
            }

            if (c == ';')
            {
                // A comment.
                while (true)
                {
                    var ch = Get();
                    if (ch < 0)
                    {
                        return default;
                    }

                    if (ch == '\n')
                    {
                        Line++;
                        break;
                    }
                }

                continue;
            }

            if (c == '[' && what.Length == 0)
            {
                // A tag.
                return new Entry(ParseTag(simpleTags, Line), null, null, Line);
            }

            if (c > 32)
            {
                if (what.Length == 0)
                {
                    line = Line;
                }

                if (c == '"')
                {
                    // A quoted key.
                    Unget(c);
                    var token = NextToken();
                    if (token.Type != TokenType.String)
                    {
                        throw Error("Error reading quoted string", Line);
                    }

                    what.Clear().Append(token.Text);
                }
                else if (c != '=')
                {
                    what.Append((char)c);
                }
                else
                {
                    var key = what.ToString();
                    return new Entry(null, key, ParseValue(NextToken(), bare: false), line);
                }
            }
            else if (c == '\n')
            {
                Line++;
            }
        }
    }
}

/// <summary>A Godot text file that doesn't parse, with Godot's message and the line.</summary>
public sealed class GodotFormatException(string message, int line) : FormatException(message)
{
    public int Line { get; } = line;

    public GodotTextError ToError() => new(Line, Message);
}
