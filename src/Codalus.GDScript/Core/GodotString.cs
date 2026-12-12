// The string and character helpers of Godot's core (core/string/ustring.cpp, core/string/char_utils.h) that the GDScript
// front end calls, at the tag 4.8-stable. Godot Engine is MIT-licensed: Copyright (c) 2014-present Godot Engine
// contributors; Copyright (c) 2007-2014 Juan Linietsky, Ariel Manzur.

using System.Globalization;
using System.Text;

namespace Codalus.GDScript;

/// <summary>Godot's <c>char_utils.h</c>, on code points (Godot's strings are UTF-32).</summary>
internal static class CharUtils
{
    public static bool IsDigit(int c) => c >= '0' && c <= '9';

    public static bool IsHexDigit(int c) => IsDigit(c) || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    public static bool IsBinaryDigit(int c) => c == '0' || c == '1';

    public static bool IsUnderscore(int c) => c == '_';

    public static bool IsAsciiAlphanumeric(int c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || IsDigit(c);

    /// <summary>
    /// Godot's <c>is_whitespace</c>: the white space characters of Unicode's <c>White_Space</c> property and the
    /// invisible format characters Godot adds to them.
    /// </summary>
    public static bool IsWhitespace(int c) =>
        c == ' ' || c == 0x00a0 || c == 0x1680 || (c >= 0x2000 && c <= 0x200b) || c == 0x202f || c == 0x205f
        || c == 0x3000 || c == 0x2028 || c == 0x2029 || (c >= 0x0009 && c <= 0x000d) || c == 0x0085;

    /// <summary>
    /// Godot's <c>is_unicode_identifier_start</c>: <c>XID_Start</c> and the underscore. Godot reads a table generated
    /// from the Unicode database; this asks .NET's Unicode data for the same property (letters, letter numbers and
    /// <c>Other_ID_Start</c>).
    /// </summary>
    public static bool IsUnicodeIdentifierStart(int c)
    {
        if (c < 128)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';
        }
        if (!Rune.IsValid(c))
        {
            return false;
        }
        if (c is 0x2118 or 0x212E or 0x309B or 0x309C)
        {
            return true; // Other_ID_Start.
        }
        return Rune.GetUnicodeCategory(new Rune(c)) switch
        {
            UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
                or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber => true,
            _ => false,
        };
    }

    /// <summary>Godot's <c>is_unicode_identifier_continue</c>: <c>XID_Continue</c>.</summary>
    public static bool IsUnicodeIdentifierContinue(int c)
    {
        if (c < 128)
        {
            return IsAsciiAlphanumeric(c) || c == '_';
        }
        if (IsUnicodeIdentifierStart(c))
        {
            return true;
        }
        if (!Rune.IsValid(c))
        {
            return false;
        }
        if (c is 0x00B7 or 0x0387 or (>= 0x1369 and <= 0x1371) or 0x19DA)
        {
            return true; // Other_ID_Continue.
        }
        return Rune.GetUnicodeCategory(new Rune(c)) switch
        {
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.DecimalDigitNumber
                or UnicodeCategory.ConnectorPunctuation => true,
            _ => false,
        };
    }
}

/// <summary>The <c>String</c> methods of Godot's core that the front end uses, with Godot's semantics.</summary>
internal static class GodotString
{
    /// <summary>Godot's <c>String::to_int()</c>: digits up to the first '.', a leading '-', saturating on overflow.</summary>
    public static long ToInt(string s)
    {
        if (s.Length == 0)
        {
            return 0;
        }
        var to = s.IndexOf('.', StringComparison.Ordinal);
        if (to < 0)
        {
            to = s.Length;
        }
        long integer = 0;
        long sign = 1;
        for (var i = 0; i < to; i++)
        {
            var c = s[i];
            if (CharUtils.IsDigit(c))
            {
                var overflow = integer > long.MaxValue / 10
                    || (integer == long.MaxValue / 10 && ((sign == 1 && c > '7') || (sign == -1 && c > '8')));
                if (overflow)
                {
                    return sign == 1 ? long.MaxValue : long.MinValue;
                }
                integer *= 10;
                integer += c - '0';
            }
            else if (integer == 0 && c == '-')
            {
                sign = -sign;
            }
        }
        return integer * sign;
    }

    /// <summary>Godot's <c>String::hex_to_int()</c>: an optional sign and "0x" prefix, then hexadecimal digits.</summary>
    public static long HexToInt(string s) => BaseToInt(s, 16, 'x');

    /// <summary>Godot's <c>String::bin_to_int()</c>: an optional sign and "0b" prefix, then binary digits.</summary>
    public static long BinToInt(string s) => BaseToInt(s, 2, 'b');

    private static long BaseToInt(string s, int numberBase, char prefix)
    {
        var len = s.Length;
        if (len == 0)
        {
            return 0;
        }
        var i = 0;
        long sign = 1;
        if (s[0] == '-')
        {
            sign = -1;
            i++;
        }
        else if (s[0] == '+')
        {
            i++;
        }
        if (len > i + 1 && s[i] == '0' && char.ToLowerInvariant(s[i + 1]) == prefix)
        {
            i += 2;
        }
        long value = 0;
        for (; i < len; i++)
        {
            var c = s[i];
            int digit;
            if (c >= '0' && c <= '9')
            {
                digit = c - '0';
            }
            else if (numberBase == 16 && c >= 'a' && c <= 'f')
            {
                digit = c - 'a' + 10;
            }
            else if (numberBase == 16 && c >= 'A' && c <= 'F')
            {
                digit = c - 'A' + 10;
            }
            else
            {
                return 0; // Godot: "Invalid hexadecimal/binary notation length in string".
            }
            if (digit >= numberBase)
            {
                return 0;
            }
            if (value > long.MaxValue / numberBase)
            {
                return sign == 1 ? long.MaxValue : long.MinValue;
            }
            value = (value * numberBase) + digit;
        }
        return value * sign;
    }

    /// <summary>Godot's <c>String::to_float()</c>.</summary>
    public static double ToFloat(string s)
    {
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return value;
        }
        // Godot's parser reads the longest valid prefix; trim from the end until something parses.
        for (var end = s.Length - 1; end > 0; end--)
        {
            if (double.TryParse(s.AsSpan(0, end), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                return value;
            }
        }
        return 0;
    }

    /// <summary>Godot's conversion of a <c>float</c> Variant to a String.</summary>
    public static string FloatToString(double d)
    {
        if (double.IsNaN(d))
        {
            return "nan";
        }
        if (double.IsPositiveInfinity(d))
        {
            return "inf";
        }
        if (double.IsNegativeInfinity(d))
        {
            return "-inf";
        }
        var text = d.ToString("R", CultureInfo.InvariantCulture);
        if (!text.Contains('.', StringComparison.Ordinal) && !text.Contains('E', StringComparison.Ordinal))
        {
            text += ".0";
        }
        return text;
    }

    /// <summary>Godot's <c>String::num_int64(value, 16)</c>: lowercase hexadecimal.</summary>
    public static string NumInt64Hex(long value) => value.ToString("x", CultureInfo.InvariantCulture);

    /// <summary>Godot's <c>String::quote()</c>.</summary>
    public static string Quote(string s) => "\"" + s + "\"";

    /// <summary>Godot's <c>String::is_valid_int()</c>.</summary>
    public static bool IsValidInt(string s)
    {
        var len = s.Length;
        if (len == 0)
        {
            return false;
        }
        var from = 0;
        if (len != 1 && (s[0] == '+' || s[0] == '-'))
        {
            from++;
        }
        for (var i = from; i < len; i++)
        {
            if (!CharUtils.IsDigit(s[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Godot's <c>String::c_escape()</c>.</summary>
    public static string CEscape(string s) => s
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\a", "\\a", StringComparison.Ordinal)
        .Replace("\b", "\\b", StringComparison.Ordinal)
        .Replace("\f", "\\f", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace("\r", "\\r", StringComparison.Ordinal)
        .Replace("\t", "\\t", StringComparison.Ordinal)
        .Replace("\v", "\\v", StringComparison.Ordinal)
        .Replace("'", "\\'", StringComparison.Ordinal)
        .Replace("?", "\\?", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal);

    /// <summary>Godot's <c>String::xml_escape()</c>.</summary>
    public static string XmlEscape(string s) => s
        .Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal);

    /// <summary>
    /// Godot's <c>String::capitalize()</c>: compound words (snake_case, camelCase, digits) separated, each word in title
    /// case, joined with spaces.
    /// </summary>
    public static string Capitalize(string s)
    {
        var aux = SeparateCompoundWords(s).Replace('_', ' ').Trim();
        var builder = new StringBuilder();
        foreach (var slice in aux.Split(' '))
        {
            if (slice.Length == 0)
            {
                continue;
            }
            if (builder.Length > 0)
            {
                builder.Append(' ');
            }
            builder.Append(char.ToUpperInvariant(slice[0]));
            builder.Append(slice.AsSpan(1).ToString().ToLowerInvariant());
        }
        return builder.ToString();
    }

    private static string SeparateCompoundWords(string s)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (i > 0)
            {
                var prev = s[i - 1];
                var next = i + 1 < s.Length ? s[i + 1] : '\0';
                var boundary = (char.IsLower(prev) && char.IsUpper(c))
                    || (char.IsUpper(prev) && char.IsUpper(c) && char.IsLower(next))
                    || (char.IsLetter(prev) && char.IsDigit(c))
                    || (char.IsDigit(prev) && char.IsLetter(c));
                if (boundary && prev != '_' && c != '_')
                {
                    builder.Append('_');
                }
            }
            builder.Append(c);
        }
        return builder.ToString();
    }

    /// <summary>Godot's <c>String::simplify_path()</c>.</summary>
    public static string SimplifyPath(string path)
    {
        var s = path;
        var drive = "";
        var found = false;
        var p = s.IndexOf("://", StringComparison.Ordinal);
        if (p > 0)
        {
            var onlyChars = true;
            for (var i = 0; i < p; i++)
            {
                if (!CharUtils.IsAsciiAlphanumeric(s[i]))
                {
                    onlyChars = false;
                    break;
                }
            }
            if (onlyChars)
            {
                found = true;
                drive = s[..(p + 3)];
                s = s[(p + 3)..];
            }
        }
        if (!found)
        {
            if (s.StartsWith("//", StringComparison.Ordinal) || s.StartsWith("\\\\", StringComparison.Ordinal))
            {
                drive = s[..2];
                s = s[2..];
            }
            else if (s.StartsWith('/') || s.StartsWith('\\'))
            {
                drive = s[..1];
                s = s[1..];
            }
            else
            {
                p = s.IndexOf(":/", StringComparison.Ordinal);
                if (p == -1)
                {
                    p = s.IndexOf(":\\", StringComparison.Ordinal);
                }
                if (p != -1 && p < s.IndexOf('/', StringComparison.Ordinal))
                {
                    drive = s[..(p + 2)];
                    s = s[(p + 2)..];
                }
            }
        }
        s = s.Replace('\\', '/');
        while (s.Contains("//", StringComparison.Ordinal))
        {
            s = s.Replace("//", "/", StringComparison.Ordinal);
        }
        var dirs = s.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        for (var i = 0; i < dirs.Count; i++)
        {
            var d = dirs[i];
            if (d == ".")
            {
                dirs.RemoveAt(i);
                i--;
            }
            else if (d == ".." && i != 0)
            {
                dirs.RemoveAt(i);
                dirs.RemoveAt(i - 1);
                i -= 2;
            }
        }
        return drive + string.Join('/', dirs);
    }

    /// <summary>Godot's <c>String::is_absolute_path()</c>.</summary>
    public static bool IsAbsolutePath(string s)
    {
        if (s.Length > 1)
        {
            return s[0] == '/' || s[0] == '\\' || s.Contains(":/", StringComparison.Ordinal)
                || s.Contains(":\\", StringComparison.Ordinal);
        }
        return s.Length == 1 && (s[0] == '/' || s[0] == '\\');
    }

    /// <summary>Godot's <c>String::is_relative_path()</c>.</summary>
    public static bool IsRelativePath(string s) => !IsAbsolutePath(s);

    /// <summary>Godot's <c>String::get_base_dir()</c>.</summary>
    public static string GetBaseDir(string s)
    {
        var end = 0;
        var rs = s.IndexOf("://", StringComparison.Ordinal);
        if (rs != -1)
        {
            end = rs + 3;
        }
        else if (s.StartsWith('/'))
        {
            end = 1;
        }
        var root = s[..end];
        var rest = s[end..];
        var sep = Math.Max(rest.LastIndexOf('/'), rest.LastIndexOf('\\'));
        return sep == -1 ? root : root + rest[..sep];
    }

    /// <summary>Godot's <c>String::path_join()</c>.</summary>
    public static string PathJoin(string s, string file)
    {
        if (s.Length == 0)
        {
            return file;
        }
        if (s.EndsWith('/') || (file.Length > 0 && file[0] == '/'))
        {
            return s + file;
        }
        return s + "/" + file;
    }

    /// <summary>Godot's <c>String::get_extension()</c>.</summary>
    public static string GetExtension(string s)
    {
        var pos = s.LastIndexOf('.');
        if (pos < 0 || pos < Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\')))
        {
            return "";
        }
        return s[(pos + 1)..];
    }

    /// <summary>Godot's <c>String::get_basename()</c>.</summary>
    public static string GetBasename(string s)
    {
        var pos = s.LastIndexOf('.');
        if (pos < 0 || pos < Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\')))
        {
            return s;
        }
        return s[..pos];
    }

    /// <summary>Godot's <c>String::get_file()</c>.</summary>
    public static string GetFile(string s)
    {
        var sep = Math.Max(s.LastIndexOf('/'), s.LastIndexOf('\\'));
        return sep == -1 ? s : s[(sep + 1)..];
    }

    /// <summary>Godot's <c>String::strip_edges()</c>: removes characters up to and including the space.</summary>
    public static string StripEdges(string s, bool left = true, bool right = true)
    {
        var begin = 0;
        var end = s.Length;
        if (left)
        {
            while (begin < end && s[begin] <= ' ')
            {
                begin++;
            }
        }
        if (right)
        {
            while (end > begin && s[end - 1] <= ' ')
            {
                end--;
            }
        }
        return s[begin..end];
    }
}
