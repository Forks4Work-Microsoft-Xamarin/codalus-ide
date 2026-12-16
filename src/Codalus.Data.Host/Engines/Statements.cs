using System.Text;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// Splits text into statements on top-level semicolons (outside strings, quoted names, comments and <c>$$</c> bodies),
/// for engines that run one statement per request (Cassandra, ClickHouse over HTTP).
/// </summary>
internal static class Statements
{
    /// <param name="backslashEscapes">A backslash escapes the next character in a string (ClickHouse's <c>'it\'s'</c>).</param>
    public static IReadOnlyList<string> Split(string text, bool backslashEscapes = false)
    {
        var statements = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            string? Until(string end, int skip)
            {
                var close = text.IndexOf(end, i + skip, StringComparison.Ordinal);
                while (backslashEscapes && end.Length == 1 && close > 0 && Escaped(close))
                {
                    close = text.IndexOf(end, close + 1, StringComparison.Ordinal);
                }

                var stop = close < 0 ? text.Length : close + end.Length;
                var span = text[i..stop];
                i = stop - 1;
                return span;
            }

            switch (c)
            {
                case '\'':
                case '"':
                    // '' and "" inside are two quotes in a row: the scan simply continues past them.
                    current.Append(Until(c.ToString(), 1));
                    continue;
                case '$' when i + 1 < text.Length && text[i + 1] == '$':
                    current.Append(Until("$$", 2));
                    continue;
                case '-' when i + 1 < text.Length && text[i + 1] == '-':
                case '/' when i + 1 < text.Length && text[i + 1] == '/':
                    current.Append(Until("\n", 2));
                    continue;
                case '/' when i + 1 < text.Length && text[i + 1] == '*':
                    current.Append(Until("*/", 2));
                    continue;
                case ';':
                    Flush();
                    continue;
                default:
                    current.Append(c);
                    continue;
            }
        }

        Flush();
        return statements;

        // Preceded by an odd number of backslashes.
        bool Escaped(int at)
        {
            var count = 0;
            while (at - 1 - count >= 0 && text[at - 1 - count] == '\\')
            {
                count++;
            }

            return count % 2 == 1;
        }

        void Flush()
        {
            var statement = current.ToString().Trim();
            if (statement.Length > 0 && !IsComment(statement))
            {
                statements.Add(statement);
            }

            current.Clear();
        }
    }

    private static bool IsComment(string statement) =>
        statement.Split('\n').All(l => l.Trim() is var line && (line.Length == 0 || line.StartsWith("--", StringComparison.Ordinal) || line.StartsWith("//", StringComparison.Ordinal)));
}
