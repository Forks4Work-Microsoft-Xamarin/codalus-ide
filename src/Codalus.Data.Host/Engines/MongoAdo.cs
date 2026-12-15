using System.Collections;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// A reader whose rows are documents: the data host keeps each row's whole document for the JSON pane beside the grid
/// (M70b). <see cref="CurrentJson"/> is the shell's JSON of the row just read, <see cref="CurrentExtendedJson"/> the
/// same document as JSON other tools read (MongoDB's relaxed Extended JSON), for an export.
/// </summary>
internal interface IDocumentReader
{
    string CurrentJson { get; }

    string CurrentExtendedJson { get; }
}

/// <summary>
/// A MongoDB database as an ADO.NET connection, so the data host's reads, edits and queries run on it as on the other
/// engines (ADR 0131). A command's text is a shell statement (<see cref="MongoShell"/>). The client, which is the
/// driver's pool, is kept per connection string until <see cref="Release"/>. A transaction is a session's, on a replica
/// set or a sharded cluster only (<see cref="SupportsTransactions"/>).
/// </summary>
internal sealed class MongoConnection(string connectionString, string? database) : DbConnection
{
    private static readonly ConcurrentDictionary<string, Lazy<MongoClient>> s_clients = new(StringComparer.Ordinal);

    private ConnectionState _state = ConnectionState.Closed;
    private string _serverVersion = string.Empty;
    private string _database = string.Empty;

    public MongoClient? Client { get; private set; }

    public IMongoDatabase Db => Client?.GetDatabase(_database) ?? throw new InvalidOperationException("The connection isn't open.");

    /// <summary>The session of the transaction under way, if any: every command of the connection runs in it.</summary>
    public IClientSessionHandle? Session { get; set; }

    /// <summary>A replica set or a sharded cluster: MongoDB's transactions need one.</summary>
    public bool SupportsTransactions { get; private set; }

    [AllowNull]
    public override string ConnectionString
    {
        get => connectionString;
        set => throw new NotSupportedException();
    }

    public override string Database => _database;

    public override string DataSource => string.Join(",", MongoUrl.Create(connectionString).Servers.Select(s => s.ToString()));

    public override string ServerVersion => _serverVersion;

    public override ConnectionState State => _state;

    public override void ChangeDatabase(string databaseName) => _database = databaseName;

    public override void Open() => OpenAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task OpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            var url = MongoUrl.Create(connectionString);
            _database = database is { Length: > 0 } named ? named : url.DatabaseName is { Length: > 0 } own ? own : "test";
            Client = s_clients.GetOrAdd(connectionString, s => new Lazy<MongoClient>(() => new MongoClient(Settings(s)))).Value;
            var admin = Client.GetDatabase("admin");
            var hello = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("hello", 1), cancellationToken: cancellationToken).ConfigureAwait(false);
            SupportsTransactions = hello.Contains("setName") || hello.GetValue("msg", BsonNull.Value) == "isdbgrid";
            var build = await admin.RunCommandAsync<BsonDocument>(new BsonDocument("buildInfo", 1), cancellationToken: cancellationToken).ConfigureAwait(false);
            _serverVersion = build.GetValue("version", string.Empty).ToString() ?? string.Empty;
            _state = ConnectionState.Open;
        }
        catch (MongoException ex)
        {
            throw new MongoDbException(ex);
        }
    }

    /// <summary>The driver's settings: a server that doesn't answer fails in 15 s, not the driver's 30.</summary>
    private static MongoClientSettings Settings(string connectionString)
    {
        var settings = MongoClientSettings.FromConnectionString(connectionString);
        if (!connectionString.Contains("serverSelectionTimeoutMS", StringComparison.OrdinalIgnoreCase))
        {
            settings.ServerSelectionTimeout = TimeSpan.FromSeconds(15);
        }

        settings.ApplicationName ??= "Codalus IDE";
        return settings;
    }

    /// <summary>Ends the client kept for <paramref name="connectionString"/> (the connection was closed in the explorer).</summary>
    public static Task Release(string connectionString)
    {
        if (s_clients.TryRemove(connectionString, out var client) && client.IsValueCreated)
        {
            client.Value.Dispose();
        }

        return Task.CompletedTask;
    }

    public override void Close()
    {
        // The client stays for the next connection, as a pooled provider's does.
        Session?.Dispose();
        Session = null;
        _state = ConnectionState.Closed;
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => BeginDbTransactionAsync(isolationLevel, CancellationToken.None).AsTask().GetAwaiter().GetResult();

    protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(IsolationLevel isolationLevel, CancellationToken cancellationToken)
    {
        if (!SupportsTransactions)
        {
            throw new NotSupportedException("MongoDB has transactions on a replica set or a sharded cluster only: changes apply one by one here.");
        }

        var session = await (Client ?? throw new InvalidOperationException("The connection isn't open.")).StartSessionAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        session.StartTransaction();
        Session = session;
        return new MongoTransaction(this, session);
    }

    protected override DbCommand CreateDbCommand() => new MongoCommand(this);
}

internal sealed class MongoTransaction(MongoConnection connection, IClientSessionHandle session) : DbTransaction
{
    public override IsolationLevel IsolationLevel => IsolationLevel.Snapshot;

    protected override DbConnection DbConnection => connection;

    public override void Commit() => CommitAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await session.CommitTransactionAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (MongoException ex)
        {
            throw new MongoDbException(ex);
        }
        finally
        {
            End();
        }
    }

    public override void Rollback() => RollbackAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            if (!_ended && session.IsInTransaction)
            {
                await session.AbortTransactionAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            End();
        }
    }

    /// <summary>Committed or rolled back: the session is disposed, and disposing the transaction does nothing more.</summary>
    private bool _ended;

    private bool Open => !_ended && session.IsInTransaction;

    private void End()
    {
        if (_ended)
        {
            return;
        }

        _ended = true;
        if (ReferenceEquals(connection.Session, session))
        {
            connection.Session = null;
        }

        session.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Open)
        {
            Rollback();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Open)
        {
            await RollbackAsync().ConfigureAwait(false);
        }

        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>A shell statement (<see cref="MongoShell"/>); parameters aren't used: values are written into the text.</summary>
internal sealed class MongoCommand(MongoConnection connection) : DbCommand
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

    public override void Cancel()
    {
    }

    public override void Prepare()
    {
    }

    protected override DbParameter CreateDbParameter() => new CassandraParameter();

    private async Task<MongoRunner.Result> RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await MongoRunner.RunAsync(connection, MongoShell.Parse(CommandText), cancellationToken).ConfigureAwait(false);
        }
        catch (MongoException ex)
        {
            throw new MongoDbException(ex);
        }
        catch (FormatException ex)
        {
            throw new MongoDbException(ex.Message, ex);
        }
    }

    /// <summary>The documents a write matched (an update's, a delete's) or inserted; 0 for a query.</summary>
    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync(cancellationToken).ConfigureAwait(false);
        if (result.Documents is { } documents)
        {
            await documents.DisposeAsync().ConfigureAwait(false);
        }

        return (int)Math.Min(int.MaxValue, Math.Max(0, result.Affected));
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
        var result = await RunAsync(cancellationToken).ConfigureAwait(false);
        return await MongoReader.CreateAsync(result, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Documents as rows: the columns are the top-level fields of the first batch, <c>_id</c> first; a field that first
/// appears later is in the row's document (the JSON pane) but not a column. Strings are text; numbers and booleans are
/// themselves; other values are the shell's JSON (<c>ObjectId("…")</c>, <c>ISODate("…")</c>, <c>{ … }</c>), and
/// <c>_id</c> always is, so a string id reads <c>"a1"</c> and can't be taken for a number.
/// </summary>
internal sealed class MongoReader : DbDataReader, IDocumentReader
{
    private readonly IAsyncEnumerator<BsonDocument>? _documents;
    private readonly List<BsonDocument> _first;
    private readonly string[] _names;
    private readonly string[] _types;
    private readonly long _affected;
    private int _at = -1;
    private BsonDocument? _row;
    private bool _closed;

    private MongoReader(IAsyncEnumerator<BsonDocument>? documents, List<BsonDocument> first, long affected)
    {
        _documents = documents;
        _first = first;
        _affected = affected;
        var names = new List<string>();
        if (documents is not null && first.Any(d => d.Contains("_id")))
        {
            names.Add("_id");
        }

        foreach (var name in first.SelectMany(d => d.Names))
        {
            if (!names.Contains(name))
            {
                names.Add(name);
            }
        }

        _names = documents is null ? [] : names.Count > 0 ? [.. names] : ["(empty)"];
        _types = [.. _names.Select(n => TypeName(first.Select(d => d.GetValue(n, BsonNull.Value)).Where(v => !v.IsBsonNull).Select(v => v.BsonType).Distinct().ToList()))];
    }

    public static async Task<MongoReader> CreateAsync(MongoRunner.Result result, CancellationToken cancellationToken)
    {
        if (result.Documents is not { } documents)
        {
            return new MongoReader(null, [], result.Affected);
        }

        // The first batch decides the columns.
        var first = new List<BsonDocument>();
        var more = false;
        while (first.Count < 200 && (more = await documents.MoveNextAsync().ConfigureAwait(false)))
        {
            first.Add(documents.Current);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new MongoReader(more ? documents : new Done(documents), first, result.Affected);
    }

    public string CurrentJson => MongoShell.Pretty(Current);

    public string CurrentExtendedJson => Current.ToJson(s_relaxed);

    private static readonly MongoDB.Bson.IO.JsonWriterSettings s_relaxed = new() { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson };

    public override int FieldCount => _names.Length;

    public override bool HasRows => _first.Count > 0;

    public override bool IsClosed => _closed;

    public override int RecordsAffected => (int)Math.Min(int.MaxValue, _affected);

    public override int Depth => 0;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override string GetName(int ordinal) => _names[ordinal];

    public override int GetOrdinal(string name) => Array.IndexOf(_names, name);

    public override string GetDataTypeName(int ordinal) => _types[ordinal];

    public override Type GetFieldType(int ordinal) => typeof(object);

    public override bool Read() => ReadAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (++_at < _first.Count)
        {
            _row = _first[_at];
            return true;
        }

        try
        {
            _row = _documents is not null && await _documents.MoveNextAsync().ConfigureAwait(false) ? _documents.Current : null;
        }
        catch (MongoException ex)
        {
            throw new MongoDbException(ex);
        }

        return _row is not null;
    }

    public override bool NextResult() => false;

    public override bool IsDBNull(int ordinal) => !Current.TryGetValue(_names[ordinal], out var value) || value.IsBsonNull;

    public override object GetValue(int ordinal) =>
        Current.TryGetValue(_names[ordinal], out var value) && !value.IsBsonNull ? Cell(value, _names[ordinal] == "_id") : DBNull.Value;

    public override int GetValues(object[] values)
    {
        var count = Math.Min(values.Length, FieldCount);
        for (var i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    private BsonDocument Current => _row ?? throw new InvalidOperationException("No row.");

    /// <summary>A value as a grid cell (see the class's summary).</summary>
    internal static object Cell(BsonValue value, bool id = false) => value.BsonType switch
    {
        BsonType.String when !id => value.AsString,
        BsonType.Int32 => value.AsInt32,
        BsonType.Int64 => value.AsInt64,
        BsonType.Double => value.AsDouble,
        BsonType.Boolean => value.AsBoolean,
        _ => MongoShell.Write(value),
    };

    internal static string TypeName(IReadOnlyList<BsonType> types) => types.Count switch
    {
        0 => "null",
        1 => TypeName(types[0]),
        _ => "mixed",
    };

    internal static string TypeName(BsonType type) => type switch
    {
        BsonType.ObjectId => "objectId",
        BsonType.String => "string",
        BsonType.Int32 => "int",
        BsonType.Int64 => "long",
        BsonType.Double => "double",
        BsonType.Decimal128 => "decimal",
        BsonType.Boolean => "bool",
        BsonType.DateTime => "date",
        BsonType.Document => "object",
        BsonType.Array => "array",
        BsonType.Binary => "binData",
        BsonType.RegularExpression => "regex",
        BsonType.Timestamp => "timestamp",
        _ => type.ToString().ToLowerInvariant(),
    };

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

    public override IEnumerator GetEnumerator() => new DbEnumerator(this);

    public override void Close()
    {
        if (!_closed)
        {
            _closed = true;
            _documents?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    public override async Task CloseAsync()
    {
        if (!_closed)
        {
            _closed = true;
            if (_documents is not null)
            {
                await _documents.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>The cursor of a result that fit in its first batch: nothing more to read, and disposed with the reader.</summary>
    private sealed class Done(IAsyncEnumerator<BsonDocument> inner) : IAsyncEnumerator<BsonDocument>
    {
        public BsonDocument Current => throw new InvalidOperationException();

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(false);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

/// <summary>A driver error as a database error, so the host reports its message as it does the other engines'.</summary>
internal sealed class MongoDbException : DbException
{
    public MongoDbException(MongoException inner)
        : base(Describe(inner), inner)
    {
    }

    public MongoDbException(string message, Exception inner)
        : base(message, inner)
    {
    }

    private static string Describe(MongoException ex) => ex switch
    {
        MongoCommandException command => command.ErrorMessage ?? command.Message,
        MongoWriteException write when write.WriteError is { } error => error.Message,
        MongoBulkWriteException bulk when bulk.WriteErrors.Count > 0 => bulk.WriteErrors[0].Message,
        _ => ex.Message,
    };
}
