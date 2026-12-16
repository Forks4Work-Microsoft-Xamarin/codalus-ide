using System.Text;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Bson.Serialization;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// The MongoDB shell's statements that the query editor runs, read by a parser of our own (D62 (8)): no JavaScript runs.
/// A statement is <c>show dbs</c>, <c>show collections</c>, a database method (<c>db.runCommand({…})</c>,
/// <c>db.createCollection("x")</c>, <c>db.getCollectionNames()</c>) or a collection's method
/// (<c>db.orders.find({…})</c>, <c>db.getCollection("orders").aggregate([…])</c>) with the cursor's methods after it
/// (<c>.sort({…}).skip(10).limit(5)</c>, <c>.explain()</c>). Arguments are the shell's relaxed JSON, read by
/// MongoDB.Bson's own reader: unquoted keys, single quotes, <c>ObjectId("…")</c>, <c>ISODate("…")</c>,
/// <c>NumberLong(…)</c>, <c>NumberDecimal("…")</c>, <c>UUID("…")</c> and <c>/regex/i</c>.
/// </summary>
internal static class MongoShell
{
    /// <summary>A parsed statement. <see cref="Collection"/> is null for a database's method or <c>show</c>.</summary>
    public sealed record Statement(string? Collection, string Method, BsonArray Arguments, IReadOnlyList<Call> Cursor)
    {
        public Call? Find(string name) => Cursor.LastOrDefault(c => c.Name == name);
    }

    public sealed record Call(string Name, BsonArray Arguments);

    /// <summary>The statements of a text, each as its own text: separated by <c>;</c> or by a line that starts a new one.</summary>
    public static IReadOnlyList<string> Split(string text)
    {
        var statements = new List<string>();
        var current = new StringBuilder();
        var depth = 0;
        var i = 0;
        void End()
        {
            var statement = current.ToString().Trim();
            if (statement.Length > 0)
            {
                statements.Add(statement);
            }

            current.Clear();
        }

        while (i < text.Length)
        {
            var c = text[i];
            if (c is '"' or '\'')
            {
                var end = SkipString(text, i);
                current.Append(text, i, end - i);
                i = end;
                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? text.Length : close + 2;
                continue;
            }

            if (c == '/' && depth > 0 && StartsRegex(current))
            {
                var end = SkipRegex(text, i);
                current.Append(text, i, end - i);
                i = end;
                continue;
            }

            if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}')
            {
                depth = Math.Max(0, depth - 1);
            }

            if (depth == 0 && c == ';')
            {
                End();
                i++;
                continue;
            }

            // A new line ends a statement unless the next one goes on with it (.limit(5) on its own line).
            if (depth == 0 && c == '\n' && current.ToString().Trim().Length > 0 && !NextLineContinues(text, i + 1))
            {
                End();
                i++;
                continue;
            }

            current.Append(c);
            i++;
        }

        End();
        return statements;
    }

    private static bool NextLineContinues(string text, int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at]))
        {
            at++;
        }

        return at < text.Length && text[at] == '.';
    }

    /// <summary>Reads one statement; a <see cref="FormatException"/> says what isn't the shell's.</summary>
    public static Statement Parse(string text)
    {
        var reader = new Cursor(text.Trim().TrimEnd(';').Trim());
        if (reader.TryWord("show"))
        {
            var what = reader.Word() ?? throw new FormatException("'show' takes dbs, databases or collections.");
            reader.End();
            return what switch
            {
                "dbs" or "databases" => new Statement(null, "show dbs", [], []),
                "collections" or "tables" => new Statement(null, "show collections", [], []),
                _ => throw new FormatException($"'show {what}' isn't supported here: use show dbs or show collections."),
            };
        }

        if (!reader.TryWord("db"))
        {
            throw new FormatException("A statement starts with db (db.orders.find({…})) or show. JavaScript isn't run here: only the shell's database and collection methods.");
        }

        reader.Expect('.');
        var name = reader.Word() ?? throw new FormatException("Expected a collection or a method after 'db.'.");
        string? collection = null;
        if (name == "getCollection" || name == "getSiblingDB")
        {
            var arguments = reader.Arguments();
            if (name == "getSiblingDB" || arguments.Count != 1 || !arguments[0].IsString)
            {
                throw new FormatException(name == "getSiblingDB" ? "Choose the database in the editor's toolbar instead of getSiblingDB." : "getCollection takes the collection's name.");
            }

            collection = arguments[0].AsString;
            reader.Expect('.');
            name = reader.Word() ?? throw new FormatException("Expected a method after getCollection(…).");
        }
        else if (!reader.Peek('('))
        {
            collection = name;
            while (reader.Peek('.') && !reader.NextIsCall())
            {
                // A dotted collection name: db.system.profile.find().
                reader.Expect('.');
                collection += "." + (reader.Word() ?? throw new FormatException("Expected a name after '.'."));
            }

            reader.Expect('.');
            name = reader.Word() ?? throw new FormatException($"Expected a method after db.{collection}.");
        }

        var args = reader.Arguments();
        var cursor = new List<Call>();
        while (reader.Peek('.'))
        {
            reader.Expect('.');
            var call = reader.Word() ?? throw new FormatException("Expected a method after '.'.");
            cursor.Add(new Call(call, reader.Arguments()));
        }

        reader.End();
        return new Statement(collection, name, args, cursor);
    }

    /// <summary>A value of the shell's relaxed JSON (<c>{ age: { $gt: 3 } }</c>, <c>ObjectId("…")</c>).</summary>
    public static BsonValue Value(string text)
    {
        var values = Values(text);
        return values.Count == 1 ? values[0] : throw new FormatException("Expected one value.");
    }

    /// <summary>A document of the shell's relaxed JSON; empty text is an empty document.</summary>
    public static BsonDocument Document(string? text) =>
        string.IsNullOrWhiteSpace(text) ? [] : Value(text) is BsonDocument document ? document : throw new FormatException("Expected a document ({ … }).");

    private static BsonArray Values(string text)
    {
        try
        {
            using var reader = new JsonReader("[" + text + "]");
            return BsonSerializer.Deserialize<BsonArray>(reader);
        }
        catch (Exception ex) when (ex is FormatException or BsonException or InvalidOperationException or ArgumentException)
        {
            throw new FormatException("Not the shell's JSON: " + ex.Message, ex);
        }
    }

    /// <summary>A value as the shell writes it, for statements shown before they run (<c>ObjectId("…")</c>).</summary>
    public static string Write(BsonValue value) => value.ToJson(s_shell);

    public static string Pretty(BsonValue value) => value.ToJson(s_pretty);

    private static readonly JsonWriterSettings s_shell = new() { OutputMode = JsonOutputMode.Shell };
    private static readonly JsonWriterSettings s_pretty = new() { OutputMode = JsonOutputMode.Shell, Indent = true, IndentChars = "  " };

    private static int SkipString(string text, int at)
    {
        var quote = text[at];
        var i = at + 1;
        while (i < text.Length && text[i] != quote)
        {
            i += text[i] == '\\' ? 2 : 1;
        }

        return Math.Min(text.Length, i + 1);
    }

    /// <summary>A <c>/</c> starts a regular expression where a value starts (after <c>( [ { : ,</c>), not a division.</summary>
    private static bool StartsRegex(StringBuilder before)
    {
        for (var i = before.Length - 1; i >= 0; i--)
        {
            if (!char.IsWhiteSpace(before[i]))
            {
                return before[i] is '(' or '[' or '{' or ':' or ',';
            }
        }

        return true;
    }

    private static int SkipRegex(string text, int at)
    {
        var i = at + 1;
        var inClass = false;
        while (i < text.Length && (inClass || text[i] != '/') && text[i] != '\n')
        {
            if (text[i] == '\\')
            {
                i++;
            }
            else if (text[i] == '[')
            {
                inClass = true;
            }
            else if (text[i] == ']')
            {
                inClass = false;
            }

            i++;
        }

        i++;
        while (i < text.Length && char.IsAsciiLetter(text[i]))
        {
            i++;
        }

        return Math.Min(text.Length, i);
    }

    private sealed class Cursor(string text)
    {
        private int _at;

        private void Space()
        {
            while (_at < text.Length && char.IsWhiteSpace(text[_at]))
            {
                _at++;
            }
        }

        public bool Peek(char c)
        {
            Space();
            return _at < text.Length && text[_at] == c;
        }

        public void Expect(char c)
        {
            if (!Peek(c))
            {
                throw new FormatException($"Expected '{c}' at column {_at + 1}{(_at < text.Length ? $", found '{text[_at]}'" : string.Empty)}.");
            }

            _at++;
        }

        public string? Word()
        {
            Space();
            var start = _at;
            while (_at < text.Length && (char.IsLetterOrDigit(text[_at]) || text[_at] is '_' or '$' or '-'))
            {
                _at++;
            }

            return _at > start ? text[start.._at] : null;
        }

        public bool TryWord(string word)
        {
            Space();
            if (string.CompareOrdinal(text, _at, word, 0, word.Length) == 0 && (_at + word.Length == text.Length || !char.IsLetterOrDigit(text[_at + word.Length])))
            {
                _at += word.Length;
                return true;
            }

            return false;
        }

        /// <summary>After a <c>.</c>: whether the name that follows is called (<c>.find(</c>) rather than part of a collection's name.</summary>
        public bool NextIsCall()
        {
            var save = _at;
            _at++;
            Word();
            var call = Peek('(');
            _at = save;
            return call;
        }

        public BsonArray Arguments()
        {
            Expect('(');
            var start = _at;
            var depth = 1;
            while (_at < text.Length)
            {
                var c = text[_at];
                if (c is '"' or '\'')
                {
                    _at = SkipString(text, _at);
                    continue;
                }

                if (c == '/' && StartsRegex(new StringBuilder(text[start.._at]).Insert(0, '(')))
                {
                    _at = SkipRegex(text, _at);
                    continue;
                }

                if (c is '(' or '[' or '{')
                {
                    depth++;
                }
                else if (c is ')' or ']' or '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        var inside = text[start.._at];
                        _at++;
                        return inside.Trim().Length == 0 ? [] : Values(inside);
                    }
                }

                _at++;
            }

            throw new FormatException("A '(' isn't closed.");
        }

        public void End()
        {
            Space();
            if (_at < text.Length)
            {
                throw new FormatException($"Unexpected '{text[_at..Math.Min(text.Length, _at + 20)]}' at column {_at + 1}.");
            }
        }
    }
}
