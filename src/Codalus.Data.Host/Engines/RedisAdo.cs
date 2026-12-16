using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using StackExchange.Redis;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// A Redis database as an ADO.NET connection (ADR 0131), so the query editor's commands run on it as on the other
/// engines. The explorer's keys and values go through the connection kept per connection string
/// (<see cref="Shared"/>, StackExchange.Redis's multiplexer, which pipelines everyone's commands); a command the user
/// typed goes through one of this connection's own (<see cref="OwnAsync"/>), so a blocking one (<c>BLPOP</c>) holds
/// only it, and a cancel ends it (<see cref="Abort"/>).
/// </summary>
internal sealed class RedisConnection(string connectionString, string? database) : DbConnection
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<ConnectionMultiplexer>>> s_shared = new(StringComparer.Ordinal);

    private ConnectionState _state = ConnectionState.Closed;
    private string _serverVersion = string.Empty;
    private ConnectionMultiplexer? _own;

    public ConnectionMultiplexer? Shared { get; private set; }

    /// <summary>The database's number (<c>SELECT</c>'s), 0 to the server's <c>databases</c> setting.</summary>
    public int Number { get; private set; }

    public IDatabase Db => Shared?.GetDatabase(Number) ?? throw new InvalidOperationException("The connection isn't open.");

    [AllowNull]
    public override string ConnectionString
    {
        get => connectionString;
        set => throw new NotSupportedException();
    }

    public override string Database => Name(Number);

    public override string DataSource => string.Join(",", Options(connectionString).EndPoints.Select(e => e.ToString()));

    public override string ServerVersion => _serverVersion;

    public override ConnectionState State => _state;

    /// <summary>A database's name in the explorer: <c>db0</c>.</summary>
    public static string Name(int number) => "db" + number.ToString(CultureInfo.InvariantCulture);

    /// <summary>A database named <c>db3</c> or <c>3</c>.</summary>
    public static int? NumberOf(string? name) =>
        name is { Length: > 0 } && int.TryParse(name.StartsWith("db", StringComparison.OrdinalIgnoreCase) ? name[2..] : name, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

    public override void ChangeDatabase(string databaseName) => Number = NumberOf(databaseName) ?? throw new ArgumentException($"'{databaseName}' isn't a Redis database (db0, db1, …).");

    public override void Open() => OpenAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task OpenAsync(CancellationToken cancellationToken)
    {
        var options = Options(connectionString);
        Number = NumberOf(database) ?? options.DefaultDatabase ?? 0;
        var shared = s_shared.GetOrAdd(connectionString, s => new Lazy<Task<ConnectionMultiplexer>>(() => ConnectionMultiplexer.ConnectAsync(Options(s))));
        try
        {
            Shared = await shared.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            await Shared.GetDatabase(Number).PingAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            _serverVersion = Shared.GetServer(Shared.GetEndPoints()[0]).Version.ToString();
            _state = ConnectionState.Open;
        }
        catch (Exception ex) when (ex is RedisException or ArgumentException)
        {
            if (shared.IsValueCreated && shared.Value.IsFaulted)
            {
                s_shared.TryRemove(new KeyValuePair<string, Lazy<Task<ConnectionMultiplexer>>>(connectionString, shared));
            }

            throw new RedisDbException(ex);
        }
    }

    /// <summary>This connection's own, for a command the user typed: made when the first one runs.</summary>
    public async Task<IDatabase> OwnAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _own) is not { } own)
        {
            own = await ConnectionMultiplexer.ConnectAsync(Options(connectionString)).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (Interlocked.CompareExchange(ref _own, own, null) is { } other)
            {
                await own.DisposeAsync().ConfigureAwait(false);
                own = other;
            }
        }

        return own.GetDatabase(Number);
    }

    /// <summary>Ends this connection's own, and with it a command it waits on: the next command connects again.</summary>
    public void Abort()
    {
        if (Interlocked.Exchange(ref _own, null) is { } own)
        {
            // Without waiting for its commands: the one cancelled may block for minutes (BLPOP).
            own.Close(allowCommandsToComplete: false);
            own.Dispose();
        }
    }

    /// <summary>Ends the connection kept for <paramref name="connectionString"/> (the connection was closed in the explorer).</summary>
    public static async Task Release(string connectionString)
    {
        if (s_shared.TryRemove(connectionString, out var shared) && shared.IsValueCreated && shared.Value.IsCompletedSuccessfully)
        {
            await shared.Value.Result.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The connection string's options: a URL (<c>redis://user:password@host:6379/2</c>, <c>rediss://</c> with TLS), the
    /// keywords the connection form writes (<c>Host=…;Port=…;User=…;Password=…;Database=…;Ssl=true</c>), or
    /// StackExchange.Redis's own (<c>host:6379,password=…,ssl=true</c>). A server that doesn't answer fails in 10 s.
    /// </summary>
    public static ConfigurationOptions Options(string connectionString)
    {
        var text = connectionString.Trim();
        ConfigurationOptions options;
        if (text.StartsWith("redis://", StringComparison.OrdinalIgnoreCase) || text.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase))
        {
            var url = new Uri(text);
            options = new ConfigurationOptions { Ssl = url.Scheme.Equals("rediss", StringComparison.OrdinalIgnoreCase) };
            options.EndPoints.Add(url.Host.Length > 0 ? url.Host : "localhost", url.IsDefaultPort || url.Port < 0 ? 6379 : url.Port);
            if (url.UserInfo is { Length: > 0 } info)
            {
                var colon = info.IndexOf(':', StringComparison.Ordinal);
                var user = Uri.UnescapeDataString(colon < 0 ? info : info[..colon]);
                options.User = user is { Length: > 0 } and not "default" ? user : null;
                options.Password = colon < 0 ? null : Uri.UnescapeDataString(info[(colon + 1)..]);
            }

            if (NumberOf(url.AbsolutePath.Trim('/')) is { } number)
            {
                options.DefaultDatabase = number;
            }
        }
        else if (Keywords(text) is { } keys)
        {
            options = new ConfigurationOptions();
            var port = keys.TryGetValue("port", out var p) && int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 6379;
            options.EndPoints.Add(keys.GetValueOrDefault("host") ?? keys.GetValueOrDefault("server") ?? "localhost", port);
            var user = keys.GetValueOrDefault("user") ?? keys.GetValueOrDefault("username") ?? keys.GetValueOrDefault("user id");
            options.User = user is { Length: > 0 } and not "default" ? user : null;
            options.Password = keys.GetValueOrDefault("password") is { Length: > 0 } password ? password : null;
            options.Ssl = keys.GetValueOrDefault("ssl") is { } ssl && (ssl.Equals("true", StringComparison.OrdinalIgnoreCase) || ssl == "1");
            if (NumberOf(keys.GetValueOrDefault("database")) is { } number)
            {
                options.DefaultDatabase = number;
            }
        }
        else
        {
            options = ConfigurationOptions.Parse(text);
        }

        options.AbortOnConnectFail = true;
        options.ConnectTimeout = options.ConnectTimeout is > 0 and < 10_000 ? options.ConnectTimeout : 10_000;
        options.ConnectRetry = 1;
        // The query editor runs any command the user types, CONFIG and INFO included.
        options.AllowAdmin = true;
        options.ClientName ??= "codalus-ide";
        return options;
    }

    /// <summary>The <c>key=value;…</c> form, when the text is that: it has a <c>host</c> or a <c>server</c>.</summary>
    private static Dictionary<string, string>? Keywords(string text)
    {
        if (!text.Contains('=', StringComparison.Ordinal) || text.Contains(',', StringComparison.Ordinal) && !text.Contains(';', StringComparison.Ordinal))
        {
            return null;
        }

        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.IndexOf('=', StringComparison.Ordinal) is > 0 and var equals)
            {
                keys[part[..equals].Trim()] = part[(equals + 1)..].Trim();
            }
        }

        return keys.ContainsKey("host") || keys.ContainsKey("server") ? keys : null;
    }

    public override void Close()
    {
        Abort();
        _state = ConnectionState.Closed;
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        throw new NotSupportedException("Redis's MULTI/EXEC applies its commands together but has no rollback: the key editor's Commit uses it.");

    protected override DbCommand CreateDbCommand() => new RedisCommand(this);
}

/// <summary>One command line, as redis-cli takes it: <c>HSET user:1 name "Ada Lovelace"</c>.</summary>
internal sealed class RedisCommand(RedisConnection connection) : DbCommand
{
    private readonly CassandraParameters _parameters = [];

    [AllowNull]
    public override string CommandText { get; set; } = string.Empty;

    public override int CommandTimeout { get; set; }

    public override CommandType CommandType { get; set; } = CommandType.Text;

    public override bool DesignTimeVisible { get; set; }

    public override UpdateRowSource UpdatedRowSource { get; set; }

    protected override DbConnection? DbConnection
    {
        get => connection;
        set => throw new NotSupportedException();
    }

    protected override DbParameterCollection DbParameterCollection => _parameters;

    protected override DbTransaction? DbTransaction { get; set; }

    public override void Cancel() => connection.Abort();

    public override void Prepare()
    {
    }

    protected override DbParameter CreateDbParameter() => new CassandraParameter();

    private async Task<(string Command, RedisResult Result)> RunAsync(CancellationToken cancellationToken)
    {
        var words = RedisCommandLine.Split(CommandText);
        if (words.Count == 0)
        {
            throw new RedisDbException("Type a command, such as GET key or SCAN 0 MATCH user:*.", null);
        }

        var command = words[0].ToUpperInvariant();
        if (command is "SUBSCRIBE" or "PSUBSCRIBE" or "SSUBSCRIBE" or "MONITOR" or "MULTI" or "EXEC" or "DISCARD" or "WATCH" or "SELECT" or "QUIT" or "RESET")
        {
            throw new RedisDbException(command switch
            {
                "SELECT" => "Choose the database in the editor's toolbar instead of SELECT.",
                "MULTI" or "EXEC" or "DISCARD" or "WATCH" => "Transactions aren't run from the editor: the key editor's Commit sends its changes in one MULTI/EXEC.",
                _ => $"{command} streams messages, which the editor doesn't show: use redis-cli in the terminal.",
            }, null);
        }

        var database = await connection.OwnAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var result = await database.ExecuteAsync(words[0], [.. words.Skip(1).Cast<object>()], CommandFlags.None).WaitAsync(cancellationToken).ConfigureAwait(false);
            return (command, result);
        }
        catch (OperationCanceledException)
        {
            // Ended here, before the session takes its next command: the engine's own cancel (OnCancel) may run after
            // the wait has given up, and a command sent meanwhile would queue behind the one cancelled.
            connection.Abort();
            throw;
        }
        catch (RedisException ex)
        {
            throw new RedisDbException(ex);
        }
    }

    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        var (_, result) = await RunAsync(cancellationToken).ConfigureAwait(false);
        return result.Resp2Type == ResultType.Integer ? (int)Math.Clamp((long)result, 0, int.MaxValue) : 0;
    }

    public override int ExecuteNonQuery() => ExecuteNonQueryAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override object? ExecuteScalar() => ExecuteScalarAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        await using var reader = await ExecuteDbDataReaderAsync(CommandBehavior.Default, cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.FieldCount > 0 ? reader.GetValue(0) : null;
    }

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteDbDataReaderAsync(behavior, CancellationToken.None).GetAwaiter().GetResult();

    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
    {
        var (command, result) = await RunAsync(cancellationToken).ConfigureAwait(false);
        var words = RedisCommandLine.Split(CommandText);
        return RedisReader.Of(command, words, result);
    }
}

/// <summary>A reply as rows: a value is one row of <c>value</c>; a list one row each; a hash's or a sorted set's pairs field and value.</summary>
internal sealed class RedisReader(string[] names, List<object?[]> rows) : DbDataReader
{
    private int _at = -1;
    private bool _closed;

    public static RedisReader Of(string command, IReadOnlyList<string> words, RedisResult result)
    {
        if (result.IsNull)
        {
            return new RedisReader(["value"], [[null]]);
        }

        if (result.Resp2Type is not ResultType.Array && result.Resp3Type is not (ResultType.Map or ResultType.Set or ResultType.Array))
        {
            return new RedisReader(["value"], [[Scalar(result)]]);
        }

        var items = (RedisResult[])result!;
        var withScores = words.Any(w => w.Equals("WITHSCORES", StringComparison.OrdinalIgnoreCase));
        var pairs = result.Resp3Type == ResultType.Map || withScores || command is "HGETALL" or "CONFIG" or "HRANDFIELD" && words.Any(w => w.Equals("WITHVALUES", StringComparison.OrdinalIgnoreCase));
        if (pairs && items.Length % 2 == 0)
        {
            var rows = new List<object?[]>();
            for (var i = 0; i < items.Length; i += 2)
            {
                rows.Add([Text(items[i]), withScores ? Scalar(items[i + 1]) is string score && double.TryParse(score, NumberStyles.Float, CultureInfo.InvariantCulture, out var s) ? s : Scalar(items[i + 1]) : Text(items[i + 1])]);
            }

            return new RedisReader(withScores ? ["member", "score"] : ["field", "value"], rows);
        }

        // SCAN's reply is the next cursor and the page's keys.
        if (command is "SCAN" or "HSCAN" or "SSCAN" or "ZSCAN" && items.Length == 2 && items[1].Resp2Type is ResultType.Array)
        {
            var page = (RedisResult[])items[1]!;
            var cursor = Text(items[0]);
            if (command == "HSCAN" || command == "ZSCAN")
            {
                var rows = new List<object?[]>();
                for (var i = 0; i + 1 < page.Length; i += 2)
                {
                    rows.Add([Text(page[i]), Text(page[i + 1]), cursor]);
                }

                return new RedisReader([command == "HSCAN" ? "field" : "member", command == "HSCAN" ? "value" : "score", "next cursor"], rows);
            }

            return new RedisReader(["value", "next cursor"], [.. page.Select(p => new object?[] { Text(p), cursor })]);
        }

        return new RedisReader(["value"], [.. items.Select(i => new object?[] { Scalar(i) })]);
    }

    /// <summary>A reply's value: a number as itself, text as text, a nested reply as JSON.</summary>
    private static object? Scalar(RedisResult result)
    {
        if (result.IsNull)
        {
            return null;
        }

        return result.Resp2Type switch
        {
            ResultType.Integer => (long)result,
            ResultType.Array => Json(result),
            _ when result.Resp3Type == ResultType.Double => (double)result,
            _ when result.Resp3Type == ResultType.Boolean => (bool)result,
            _ => result.ToString(),
        };
    }

    private static string? Text(RedisResult result) => result.IsNull ? null : result.Resp2Type is ResultType.Array ? Json(result) : result.ToString();

    private static string Json(RedisResult result)
    {
        var text = new StringBuilder("[");
        foreach (var item in (RedisResult[])result!)
        {
            if (text.Length > 1)
            {
                text.Append(", ");
            }

            text.Append(item.IsNull ? "null" : item.Resp2Type switch
            {
                ResultType.Integer => item.ToString(),
                ResultType.Array => Json(item),
                _ => "\"" + System.Text.Json.JsonEncodedText.Encode(item.ToString() ?? string.Empty, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).Value + "\"",
            });
        }

        return text.Append(']').ToString();
    }

    public override int FieldCount => names.Length;

    public override bool HasRows => rows.Count > 0;

    public override bool IsClosed => _closed;

    public override int RecordsAffected => -1;

    public override int Depth => 0;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override string GetName(int ordinal) => names[ordinal];

    public override int GetOrdinal(string name) => Array.IndexOf(names, name);

    public override string GetDataTypeName(int ordinal) => names[ordinal] == "score" ? "double" : "string";

    public override Type GetFieldType(int ordinal) => typeof(object);

    public override bool Read() => ++_at < rows.Count;

    public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());

    public override bool NextResult() => false;

    public override object GetValue(int ordinal) => rows[_at][ordinal] ?? DBNull.Value;

    public override int GetValues(object[] values)
    {
        var count = Math.Min(values.Length, FieldCount);
        for (var i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    public override bool IsDBNull(int ordinal) => rows[_at][ordinal] is null;

    public override void Close() => _closed = true;

    public override bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);

    public override byte GetByte(int ordinal) => Convert.ToByte(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

    public override char GetChar(int ordinal) => Convert.ToChar(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();

    public override DateTime GetDateTime(int ordinal) => Convert.ToDateTime(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override decimal GetDecimal(int ordinal) => Convert.ToDecimal(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override double GetDouble(int ordinal) => Convert.ToDouble(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override float GetFloat(int ordinal) => Convert.ToSingle(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override Guid GetGuid(int ordinal) => Guid.Parse(GetString(ordinal));

    public override short GetInt16(int ordinal) => Convert.ToInt16(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override int GetInt32(int ordinal) => Convert.ToInt32(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override long GetInt64(int ordinal) => Convert.ToInt64(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override string GetString(int ordinal) => Convert.ToString(GetValue(ordinal), CultureInfo.InvariantCulture) ?? string.Empty;

    public override System.Collections.IEnumerator GetEnumerator() => throw new NotSupportedException();
}

/// <summary>redis-cli's words: spaces between them, <c>"…"</c> with <c>\n</c>, <c>\"</c>, <c>\xHH</c>, and <c>'…'</c> as it is.</summary>
internal static class RedisCommandLine
{
    public static List<string> Split(string line)
    {
        var words = new List<string>();
        var i = 0;
        while (true)
        {
            while (i < line.Length && char.IsWhiteSpace(line[i]))
            {
                i++;
            }

            if (i >= line.Length)
            {
                return words;
            }

            var word = new StringBuilder();
            if (line[i] is '"' or '\'')
            {
                var quote = line[i++];
                var closed = false;
                while (i < line.Length)
                {
                    var c = line[i++];
                    if (c == quote)
                    {
                        closed = true;
                        break;
                    }

                    if (c == '\\' && i < line.Length && quote == '"')
                    {
                        var next = line[i++];
                        if (next == 'x' && i + 1 < line.Length && byte.TryParse(line.AsSpan(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
                        {
                            word.Append((char)hex);
                            i += 2;
                            continue;
                        }

                        word.Append(next switch { 'n' => '\n', 'r' => '\r', 't' => '\t', 'b' => '\b', 'a' => '\a', _ => next });
                    }
                    else if (c == '\\' && i < line.Length && quote == '\'' && line[i] == '\'')
                    {
                        word.Append('\'');
                        i++;
                    }
                    else
                    {
                        word.Append(c);
                    }
                }

                if (!closed)
                {
                    throw new RedisDbException($"A {quote} isn't closed.", null);
                }

                if (i < line.Length && !char.IsWhiteSpace(line[i]))
                {
                    throw new RedisDbException("A closing quote must be followed by a space.", null);
                }
            }
            else
            {
                while (i < line.Length && !char.IsWhiteSpace(line[i]))
                {
                    word.Append(line[i++]);
                }
            }

            words.Add(word.ToString());
        }
    }

    /// <summary>A command as redis-cli would take it back: a word with spaces, quotes or control characters is quoted.</summary>
    public static string Join(IEnumerable<string> words) => string.Join(' ', words.Select(Quote));

    public static string Quote(string word)
    {
        if (word.Length > 0 && !word.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or '\\' || char.IsControl(c)))
        {
            return word;
        }

        var text = new StringBuilder("\"");
        foreach (var c in word)
        {
            text.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when char.IsControl(c) => "\\x" + ((int)c).ToString("x2", CultureInfo.InvariantCulture),
                _ => c.ToString(),
            });
        }

        return text.Append('"').ToString();
    }
}

internal sealed class RedisDbException : DbException
{
    public RedisDbException(Exception inner)
        : base(inner is RedisConnectionException connection ? "Redis didn't answer: " + (connection.InnerException?.Message ?? connection.Message) : inner.Message, inner)
    {
    }

    public RedisDbException(string message, Exception? inner)
        : base(message, inner)
    {
    }
}
