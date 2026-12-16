using System.Data.Common;
using System.Globalization;
using Codalus.Data.Protocol;
using StackExchange.Redis;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// Redis through StackExchange.Redis (ADR 0131), on <see cref="RedisConnection"/>. It has no tables: the explorer lists
/// the server's databases (<c>db0</c>…) with their keys' counts, and a database's keys are paged with <c>SCAN</c>
/// (<see cref="KeysAsync"/>), each key's value read by its type (<see cref="ValueAsync"/>), and edits sent as the
/// commands they are, together in one <c>MULTI</c>/<c>EXEC</c> (<see cref="CommitAsync"/>), which applies them all but
/// doesn't take back one that fails: the commands are shown first (D62). The query editor runs a command a line.
/// </summary>
internal sealed class RedisEngine : DbEngine
{
    public override string Id => DataEngines.Redis;

    public override DbConnection Create(string connectionString, string? database) => new RedisConnection(connectionString, database);

    public override string Quote(string identifier) => RedisCommandLine.Quote(identifier);

    public override bool Transactional => false;

    public override string? EditsUnsupported => "Redis's keys are edited in the database's Keys page.";

    public override Task ReleaseAsync(string connectionString) => RedisConnection.Release(connectionString);

    /// <summary>A command a line; empty lines and <c>#</c> or <c>//</c> comments aren't commands.</summary>
    public override IReadOnlyList<string> Batches(string text) =>
        [.. text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith("//", StringComparison.Ordinal))];

    /// <summary>A cancel ends the connection the command waits on (Redis can't stop a command it runs).</summary>
    public override IDisposable? OnCancel(DbConnection connection, CancellationToken cancellationToken) =>
        cancellationToken.Register(((RedisConnection)connection).Abort);

    public override string Page(DbTableRef table, string? filter, IReadOnlyList<string> order, bool descending, int offset, int count) =>
        throw new NotSupportedException("Redis has keys, not tables: open a database's Keys page.");

    public override string Count(DbTableRef table, string? filter) => throw new NotSupportedException("Redis has keys, not tables.");

    public override Task<(PlanInfo Plan, List<ResultSetInfo>? Results)> PlanAsync(DbConnection connection, string text, bool actual, Func<DbCommand, Task<List<ResultSetInfo>>> read, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Redis has no query plans: SLOWLOG GET and LATENCY DOCTOR say what was slow.");

    /// <summary>The server's databases (<c>CONFIG GET databases</c>, 16 where it's refused) and each one's keys (<c>INFO keyspace</c>).</summary>
    public override async Task<DatabasesResult> DatabasesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var redis = (RedisConnection)connection;
        var db = redis.Db;
        var count = 16;
        try
        {
            var config = (RedisResult[])(await db.ExecuteAsync("CONFIG", "GET", "databases").WaitAsync(cancellationToken).ConfigureAwait(false))!;
            if (config.Length == 2 && int.TryParse(config[1].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var configured))
            {
                count = configured;
            }
        }
        catch (RedisServerException)
        {
            // Managed services refuse CONFIG: their 16, or the one database a cluster has.
        }

        var keys = new long[count];
        var info = (await db.ExecuteAsync("INFO", "keyspace").WaitAsync(cancellationToken).ConfigureAwait(false)).ToString() ?? string.Empty;
        foreach (var line in info.Split('\n'))
        {
            // db0:keys=12,expires=0,avg_ttl=0
            if (line.StartsWith("db", StringComparison.Ordinal) && line.IndexOf(':', StringComparison.Ordinal) is > 2 and var colon
                && int.TryParse(line.AsSpan(2, colon - 2), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number < count
                && line[(colon + 1)..].Split(',').FirstOrDefault(p => p.StartsWith("keys=", StringComparison.Ordinal)) is { } part
                && long.TryParse(part.AsSpan(5).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
            {
                keys[number] = n;
            }
        }

        return new DatabasesResult([.. Enumerable.Range(0, count).Select(RedisConnection.Name)], redis.Database, keys);
    }

    public override Task<SchemaResult> SchemaAsync(DbConnection connection, CancellationToken cancellationToken) =>
        Task.FromResult(new SchemaResult(connection.Database, null, []));

    /// <summary>A page of the keys that match a pattern, each with its type and time to live, asked for together.</summary>
    public static async Task<KeysResult> KeysAsync(RedisConnection connection, KeysParams parameters, CancellationToken cancellationToken)
    {
        var db = connection.Db;
        var pattern = parameters.Pattern is { Length: > 0 } p ? p : "*";
        var reply = (RedisResult[])(await Run(db.ExecuteAsync("SCAN", parameters.Cursor is { Length: > 0 } c ? c : "0", "MATCH", pattern, "COUNT", Math.Clamp(parameters.Count, 1, 10_000)), cancellationToken).ConfigureAwait(false))!;
        var names = ((RedisResult[])reply[1]!).Select(k => (RedisKey)k.ToString()).Distinct().ToArray();
        var types = names.Select(k => db.KeyTypeAsync(k)).ToArray();
        var ttls = names.Select(k => db.KeyTimeToLiveAsync(k)).ToArray();
        await Run(Task.WhenAll(Task.WhenAll(types), Task.WhenAll(ttls)), cancellationToken).ConfigureAwait(false);
        var keys = names.Select((k, i) => new KeyInfo(k.ToString(), TypeName(types[i].Result, k), ttls[i].Result is { } ttl ? (long)Math.Ceiling(ttl.TotalSeconds) : null))
            .Where(k => k.Type != "none")
            .OrderBy(k => k.Key, StringComparer.Ordinal)
            .ToArray();
        return new KeysResult(keys, reply[0].ToString() ?? "0");
    }

    /// <summary>A key's value by its type, up to <see cref="KeyValueParams.MaxEntries"/> entries.</summary>
    public static async Task<KeyValueResult> ValueAsync(RedisConnection connection, KeyValueParams parameters, CancellationToken cancellationToken)
    {
        var db = connection.Db;
        RedisKey key = parameters.Key;
        var max = Math.Clamp(parameters.MaxEntries, 1, 100_000);
        var typeTask = db.ExecuteAsync("TYPE", key);
        var ttlTask = db.KeyTimeToLiveAsync(key);
        var type = (await Run(typeTask, cancellationToken).ConfigureAwait(false)).ToString();
        var ttl = await Run(ttlTask, cancellationToken).ConfigureAwait(false) is { } left ? (long?)Math.Ceiling(left.TotalSeconds) : null;
        switch (type)
        {
            case "none":
                return new KeyValueResult(parameters.Key, null, null, null, null, 0, false, false);
            case KeyTypes.String:
            {
                var length = await Run(db.StringLengthAsync(key), cancellationToken).ConfigureAwait(false);
                // A megabyte of a string at most; a longer one is shown cut, and can't be edited.
                const int MaxText = 1024 * 1024;
                var text = length > MaxText ? (await Run(db.StringGetRangeAsync(key, 0, MaxText - 1), cancellationToken).ConfigureAwait(false)).ToString() : (await Run(db.StringGetAsync(key), cancellationToken).ConfigureAwait(false)).ToString();
                return new KeyValueResult(parameters.Key, type, ttl, text, null, length, length > MaxText, length > MaxText);
            }

            case KeyTypes.Hash:
            {
                var length = await Run(db.HashLengthAsync(key), cancellationToken).ConfigureAwait(false);
                var entries = new List<KeyEntry>();
                await foreach (var entry in db.HashScanAsync(key, pageSize: Math.Min(max, 1000)).WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    entries.Add(new KeyEntry(entry.Name.ToString(), entry.Value.ToString()));
                    if (entries.Count >= max)
                    {
                        break;
                    }
                }

                return new KeyValueResult(parameters.Key, type, ttl, null, [.. entries.OrderBy(e => e.Field, StringComparer.Ordinal)], length, length > entries.Count, false);
            }

            case KeyTypes.List:
            {
                var length = await Run(db.ListLengthAsync(key), cancellationToken).ConfigureAwait(false);
                var values = await Run(db.ListRangeAsync(key, 0, max - 1), cancellationToken).ConfigureAwait(false);
                return new KeyValueResult(parameters.Key, type, ttl, null, [.. values.Select((v, i) => new KeyEntry(i.ToString(CultureInfo.InvariantCulture), v.ToString()))], length, length > values.Length, false);
            }

            case KeyTypes.Set:
            {
                var length = await Run(db.SetLengthAsync(key), cancellationToken).ConfigureAwait(false);
                var members = new List<string>();
                await foreach (var member in db.SetScanAsync(key, pageSize: Math.Min(max, 1000)).WithCancellation(cancellationToken).ConfigureAwait(false))
                {
                    members.Add(member.ToString());
                    if (members.Count >= max)
                    {
                        break;
                    }
                }

                return new KeyValueResult(parameters.Key, type, ttl, null, [.. members.Order(StringComparer.Ordinal).Select(m => new KeyEntry(null, m))], length, length > members.Count, false);
            }

            case KeyTypes.SortedSet:
            {
                var length = await Run(db.SortedSetLengthAsync(key), cancellationToken).ConfigureAwait(false);
                var members = await Run(db.SortedSetRangeByRankWithScoresAsync(key, 0, max - 1), cancellationToken).ConfigureAwait(false);
                return new KeyValueResult(parameters.Key, type, ttl, null, [.. members.Select(m => new KeyEntry(null, m.Element.ToString(), m.Score))], length, length > members.Length, false);
            }

            case KeyTypes.Stream:
            {
                // Read-only: a stream's entries are appended by its producers, with ids the server gives.
                var length = await Run(db.StreamLengthAsync(key), cancellationToken).ConfigureAwait(false);
                var entries = await Run(db.StreamRangeAsync(key, count: max), cancellationToken).ConfigureAwait(false);
                return new KeyValueResult(parameters.Key, type, ttl, null, [.. entries.Select(e => new KeyEntry(e.Id.ToString(), Json(e.Values)))], length, length > entries.Length, true);
            }

            default:
                // A module's type (ReJSON-RL, a probabilistic structure, a vector set): its own commands read it.
                return new KeyValueResult(parameters.Key, type, ttl, null, null, 0, false, true);
        }
    }

    /// <summary>The commands of the edits, as redis-cli would take them: shown first, and sent together.</summary>
    public static List<string[]> Commands(KeyEdit[] edits)
    {
        var commands = new List<string[]>();
        foreach (var edit in edits)
        {
            string Value() => edit.Value ?? throw new ArgumentException($"The edit of {edit.Key} has no value.");
            string Field() => edit.Field ?? throw new ArgumentException($"The edit of {edit.Key} has no field.");
            string Index() => (edit.Index ?? throw new ArgumentException($"The edit of {edit.Key} has no index.")).ToString(CultureInfo.InvariantCulture);
            string Score() => (edit.Score ?? throw new ArgumentException($"The edit of {edit.Key} has no score.")).ToString("R", CultureInfo.InvariantCulture);
            switch (edit.Kind)
            {
                case KeyEditKinds.SetString:
                    // KEEPTTL: a new value keeps the key's time to live.
                    commands.Add(["SET", edit.Key, Value(), "KEEPTTL"]);
                    break;
                case KeyEditKinds.SetField:
                    commands.Add(["HSET", edit.Key, Field(), Value()]);
                    break;
                case KeyEditKinds.RemoveField:
                    commands.Add(["HDEL", edit.Key, Field()]);
                    break;
                case KeyEditKinds.SetIndex:
                    commands.Add(["LSET", edit.Key, Index(), Value()]);
                    break;
                case KeyEditKinds.Append:
                    commands.Add(["RPUSH", edit.Key, Value()]);
                    break;
                case KeyEditKinds.RemoveIndex:
                {
                    // A list has no remove-by-index: the element is marked, then the mark removed, in the same MULTI.
                    var mark = "__codalus_removed__" + Guid.NewGuid().ToString("N");
                    commands.Add(["LSET", edit.Key, Index(), mark]);
                    commands.Add(["LREM", edit.Key, "1", mark]);
                    break;
                }

                case KeyEditKinds.AddMember:
                    commands.Add(edit.Score is null ? ["SADD", edit.Key, Value()] : ["ZADD", edit.Key, Score(), Value()]);
                    break;
                case KeyEditKinds.RemoveMember:
                    commands.Add([edit.Type == KeyTypes.SortedSet ? "ZREM" : "SREM", edit.Key, Value()]);
                    break;
                case KeyEditKinds.Expire:
                    commands.Add(edit.Ttl is { } ttl ? ["EXPIRE", edit.Key, Math.Max(1, ttl).ToString(CultureInfo.InvariantCulture)] : ["PERSIST", edit.Key]);
                    break;
                case KeyEditKinds.Rename:
                    commands.Add(["RENAMENX", edit.Key, edit.NewKey is { Length: > 0 } to ? to : throw new ArgumentException($"Renaming {edit.Key} needs its new name.")]);
                    break;
                case KeyEditKinds.Delete:
                    commands.Add(["DEL", edit.Key]);
                    break;
                case KeyEditKinds.Create:
                    commands.Add(edit.Type switch
                    {
                        KeyTypes.String => ["SET", edit.Key, Value(), "NX"],
                        KeyTypes.Hash => ["HSET", edit.Key, Field(), Value()],
                        KeyTypes.List => ["RPUSH", edit.Key, Value()],
                        KeyTypes.Set => ["SADD", edit.Key, Value()],
                        KeyTypes.SortedSet => ["ZADD", edit.Key, Score(), Value()],
                        _ => throw new ArgumentException($"A new key is a string, a hash, a list, a set or a sorted set, not '{edit.Type}'."),
                    });
                    if (edit.Ttl is { } created)
                    {
                        commands.Add(["EXPIRE", edit.Key, Math.Max(1, created).ToString(CultureInfo.InvariantCulture)]);
                    }

                    break;
                default:
                    throw new ArgumentException($"Unknown key edit '{edit.Kind}'.");
            }
        }

        return commands;
    }

    /// <summary>
    /// The edits' commands in one <c>MULTI</c>/<c>EXEC</c>: none runs until all are queued, and no other client's command
    /// runs between them. Redis doesn't take back the others when one fails (a list's index past its end): the error
    /// says which failed, and the rest applied.
    /// </summary>
    public static async Task<KeyCommitResult> CommitAsync(RedisConnection connection, KeyCommitParams parameters, CancellationToken cancellationToken)
    {
        var commands = Commands(parameters.Edits);
        var transaction = connection.Db.CreateTransaction();
        var replies = commands.Select(c => transaction.ExecuteAsync(c[0], [.. c.Skip(1).Cast<object>()], CommandFlags.None)).ToList();
        if (!await Run(transaction.ExecuteAsync(), cancellationToken).ConfigureAwait(false))
        {
            throw new RedisDbException("Redis didn't run the changes (the transaction was discarded): nothing was applied.", null);
        }

        var failed = new List<string>();
        for (var i = 0; i < replies.Count; i++)
        {
            try
            {
                var reply = await replies[i].ConfigureAwait(false);
                if (commands[i][0] == "RENAMENX" && (long)reply == 0)
                {
                    failed.Add($"{RedisCommandLine.Join(commands[i])}: {commands[i][2]} exists already");
                }
                else if (commands[i][0] == "SET" && commands[i][^1] == "NX" && reply.IsNull)
                {
                    failed.Add($"{RedisCommandLine.Join(commands[i])}: {commands[i][1]} exists already");
                }
            }
            catch (RedisException ex)
            {
                failed.Add($"{RedisCommandLine.Join(commands[i])}: {ex.Message}");
            }
        }

        if (failed.Count > 0)
        {
            throw new RedisDbException($"{failed.Count} of the {commands.Count} commands failed, and Redis applied the others: {string.Join("; ", failed)}", null);
        }

        return new KeyCommitResult([.. commands.Select(RedisCommandLine.Join)], parameters.Edits.Length);
    }

    private static string TypeName(RedisType type, RedisKey key) => type switch
    {
        RedisType.String => KeyTypes.String,
        RedisType.Hash => KeyTypes.Hash,
        RedisType.List => KeyTypes.List,
        RedisType.Set => KeyTypes.Set,
        RedisType.SortedSet => KeyTypes.SortedSet,
        RedisType.Stream => KeyTypes.Stream,
        RedisType.None => "none",
        _ => type.ToString().ToLowerInvariant(),
    };

    private static string Json(NameValueEntry[] values) =>
        "{" + string.Join(", ", values.Select(v => JsonText(v.Name.ToString()) + ": " + JsonText(v.Value.ToString()))) + "}";

    private static string JsonText(string text) =>
        "\"" + System.Text.Json.JsonEncodedText.Encode(text, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).Value + "\"";

    /// <summary>A command's reply, or the database's error; a cancel stops waiting for it.</summary>
    private static async Task<T> Run<T>(Task<T> task, CancellationToken cancellationToken)
    {
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RedisException ex)
        {
            throw new RedisDbException(ex);
        }
    }

    private static async Task Run(Task task, CancellationToken cancellationToken)
    {
        try
        {
            await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RedisException ex)
        {
            throw new RedisDbException(ex);
        }
    }
}
