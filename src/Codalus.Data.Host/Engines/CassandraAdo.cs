using System.Collections;
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using Cassandra;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// A Cassandra session as an ADO.NET connection, so the data host's reads, edits and queries run on it as on the SQL
/// engines (ADR 0130). The DataStax driver has no async ADO.NET provider of its own: its <c>Cassandra.Data</c> is
/// synchronous and opens a cluster per connection. Here a cluster and a session per keyspace are kept for the
/// connection string and shared by every connection to it, as a provider's pool would, until
/// <see cref="Release"/>. Connection string: <c>Contact Points</c> (or <c>Host</c>), <c>Port</c>, <c>Username</c>,
/// <c>Password</c>, <c>Keyspace</c>, <c>Ssl</c>.
/// </summary>
internal sealed class CassandraConnection(string connectionString, string? keyspace) : DbConnection
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<ICluster>>> s_clusters = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string Cluster, string Keyspace), Lazy<Task<ISession>>> s_sessions = new();

    private ConnectionState _state = ConnectionState.Closed;
    private string _serverVersion = string.Empty;

    public ISession? Session { get; private set; }

    [AllowNull]
    public override string ConnectionString
    {
        get => connectionString;
        set => throw new NotSupportedException();
    }

    public override string Database => keyspace ?? string.Empty;

    public override string DataSource => Parse(connectionString).Hosts;

    public override string ServerVersion => _serverVersion;

    public override ConnectionState State => _state;

    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();

    public override void Open() => OpenAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task OpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            var key = Parse(connectionString).Key;
            var cluster = await s_clusters.GetOrAdd(key, _ => new Lazy<Task<ICluster>>(() => Task.FromResult<ICluster>(Build(connectionString)))).Value.ConfigureAwait(false);
            var session = s_sessions.GetOrAdd((key, keyspace ?? string.Empty), k => new Lazy<Task<ISession>>(() => k.Keyspace.Length == 0 ? cluster.ConnectAsync() : cluster.ConnectAsync(k.Keyspace)));
            try
            {
                Session = await session.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch when (!cancellationToken.IsCancellationRequested)
            {
                // A session that failed to connect isn't kept: the next open tries again.
                s_sessions.TryRemove(new KeyValuePair<(string, string), Lazy<Task<ISession>>>((key, keyspace ?? string.Empty), session));
                if (s_sessions.Keys.All(k => k.Cluster != key) && s_clusters.TryRemove(key, out var failed))
                {
                    await (await failed.Value.ConfigureAwait(false)).ShutdownAsync().ConfigureAwait(false);
                }

                throw;
            }

            var version = await Session.ExecuteAsync(new SimpleStatement("SELECT release_version FROM system.local")).WaitAsync(cancellationToken).ConfigureAwait(false);
            _serverVersion = version.FirstOrDefault()?.GetValue<string>(0) ?? string.Empty;
            _state = ConnectionState.Open;
        }
        catch (DriverException ex)
        {
            throw new CassandraDbException(ex);
        }
    }

    private static Cluster Build(string connectionString)
    {
        var settings = Parse(connectionString);
        var builder = Cluster.Builder()
            .AddContactPoints(settings.Hosts.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .WithPort(settings.Port)
            // No client-side read timeout: a long query runs until it ends or its request is cancelled (the server
            // keeps its own timeouts).
            .WithSocketOptions(new SocketOptions().SetReadTimeoutMillis(0).SetConnectTimeoutMillis(15_000))
            .WithQueryTimeout(Timeout.Infinite);
        if (settings.Username is { Length: > 0 } user)
        {
            builder = builder.WithCredentials(user, settings.Password ?? string.Empty);
        }

        if (settings.Ssl)
        {
            builder = builder.WithSSL();
        }

        return builder.Build();
    }

    /// <summary>Ends the cluster and sessions kept for <paramref name="connectionString"/> (the connection was closed in the explorer).</summary>
    public static async Task Release(string connectionString)
    {
        var key = Parse(connectionString).Key;
        foreach (var session in s_sessions.Keys.Where(k => k.Cluster == key).ToList())
        {
            s_sessions.TryRemove(session, out _);
        }

        if (s_clusters.TryRemove(key, out var cluster) && cluster.Value.IsCompletedSuccessfully)
        {
            await cluster.Value.Result.ShutdownAsync().ConfigureAwait(false);
        }
    }

    internal sealed record Settings(string Hosts, int Port, string? Username, string? Password, string? Keyspace, bool Ssl)
    {
        /// <summary>What identifies a cluster: everything but the keyspace.</summary>
        public string Key => string.Join('\u001f', Hosts, Port.ToString(CultureInfo.InvariantCulture), Username ?? string.Empty, Password ?? string.Empty, Ssl ? "1" : "0");
    }

    internal static Settings Parse(string connectionString)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        string? Get(params string[] names) => names.Select(n => builder.TryGetValue(n, out var value) ? Convert.ToString(value, CultureInfo.InvariantCulture) : null).FirstOrDefault(v => v is { Length: > 0 });
        var port = int.TryParse(Get("Port"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p) ? p : 9042;
        var ssl = Get("Ssl", "SSL", "Use SSL") is { } value && (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1" || value.Equals("yes", StringComparison.OrdinalIgnoreCase));
        return new Settings(Get("Contact Points", "ContactPoints", "Host", "Server") ?? "localhost", port, Get("Username", "User ID", "User"), Get("Password"), Get("Keyspace", "Default Keyspace", "Database"), ssl);
    }

    public override void Close()
    {
        // The session stays for the next connection, as a pooled provider's does.
        Session = null;
        _state = ConnectionState.Closed;
    }

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        throw new NotSupportedException("Cassandra has no transactions: changes apply one by one.");

    protected override DbCommand CreateDbCommand() => new CassandraCommand(this);
}

/// <summary>A CQL statement with positional (<c>?</c>) parameters.</summary>
internal sealed class CassandraCommand(CassandraConnection connection) : DbCommand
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

    /// <summary>Runs the statement; the driver can't cancel a request, so a cancelled one is left to the server and dropped.</summary>
    internal async Task<RowSet> RunAsync(CancellationToken cancellationToken)
    {
        var session = connection.Session ?? throw new InvalidOperationException("The connection isn't open.");
        var statement = new SimpleStatement(CommandText, [.. _parameters.Items.Select(p => Driver(p.Value))]);
        statement.SetPageSize(1000);
        try
        {
            return await session.ExecuteAsync(statement).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DriverException ex)
        {
            throw new CassandraDbException(ex);
        }
    }

    /// <summary>A value as the driver writes it: dates and times as its own types.</summary>
    private static object? Driver(object? value) => value switch
    {
        DBNull => null,
        DateOnly date => new LocalDate(date.Year, date.Month, date.Day),
        TimeOnly time => new LocalTime(time.Ticks * 100),
        DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(dateTime, dateTime.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dateTime.Kind)),
        _ => value,
    };

    /// <summary>
    /// 1 for a statement that applied, 0 for a lightweight transaction (<c>IF EXISTS</c>, <c>IF NOT EXISTS</c>) that
    /// didn't: its row was gone, or there already.
    /// </summary>
    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        var rows = await RunAsync(cancellationToken).ConfigureAwait(false);
        if (rows.Columns.Any(c => c.Name == "[applied]"))
        {
            return rows.FirstOrDefault() is { } row && row.GetValue<bool>("[applied]") ? 1 : 0;
        }

        return 1;
    }

    public override int ExecuteNonQuery() => ExecuteNonQueryAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override object? ExecuteScalar() => ExecuteScalarAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        await using var reader = await ExecuteDbDataReaderAsync(CommandBehavior.Default, cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && reader.FieldCount > 0 ? reader.GetValue(0) : null;
    }

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => ExecuteDbDataReaderAsync(behavior, CancellationToken.None).GetAwaiter().GetResult();

    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken) =>
        new CassandraReader(await RunAsync(cancellationToken).ConfigureAwait(false));
}

internal sealed class CassandraParameter : DbParameter
{
    public override DbType DbType { get; set; } = DbType.Object;

    public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;

    public override bool IsNullable { get; set; } = true;

    [AllowNull]
    public override string ParameterName { get; set; } = string.Empty;

    [AllowNull]
    public override string SourceColumn { get; set; } = string.Empty;

    public override object? Value { get; set; }

    public override bool SourceColumnNullMapping { get; set; }

    public override int Size { get; set; }

    public override void ResetDbType() => DbType = DbType.Object;
}

/// <summary>The parameters in the order they were added, which is the order of the statement's <c>?</c>.</summary>
internal sealed class CassandraParameters : DbParameterCollection, IEnumerable<DbParameter>
{
    public List<DbParameter> Items { get; } = [];

    public override int Count => Items.Count;

    public override object SyncRoot => Items;

    public override int Add(object value)
    {
        Items.Add((DbParameter)value);
        return Items.Count - 1;
    }

    public override void AddRange(Array values)
    {
        foreach (var value in values)
        {
            Add(value!);
        }
    }

    public override void Clear() => Items.Clear();

    public override bool Contains(object value) => Items.Contains((DbParameter)value);

    public override bool Contains(string value) => IndexOf(value) >= 0;

    public override void CopyTo(Array array, int index) => ((ICollection)Items).CopyTo(array, index);

    public override IEnumerator GetEnumerator() => Items.GetEnumerator();

    IEnumerator<DbParameter> IEnumerable<DbParameter>.GetEnumerator() => Items.GetEnumerator();

    public override int IndexOf(object value) => Items.IndexOf((DbParameter)value);

    public override int IndexOf(string parameterName) => Items.FindIndex(p => p.ParameterName == parameterName);

    public override void Insert(int index, object value) => Items.Insert(index, (DbParameter)value);

    public override void Remove(object value) => Items.Remove((DbParameter)value);

    public override void RemoveAt(int index) => Items.RemoveAt(index);

    public override void RemoveAt(string parameterName) => Items.RemoveAt(IndexOf(parameterName));

    protected override DbParameter GetParameter(int index) => Items[index];

    protected override DbParameter GetParameter(string parameterName) => Items[IndexOf(parameterName)];

    protected override void SetParameter(int index, DbParameter value) => Items[index] = value;

    protected override void SetParameter(string parameterName, DbParameter value) => Items[IndexOf(parameterName)] = value;
}

/// <summary>A result's rows, its pages fetched as they are read.</summary>
internal sealed class CassandraReader(RowSet rows) : DbDataReader
{
    private readonly IEnumerator<Row> _rows = rows.GetEnumerator();
    private Row? _row;
    private bool _closed;

    public override int FieldCount => rows.Columns?.Length ?? 0;

    public override bool HasRows => !rows.IsExhausted();

    public override bool IsClosed => _closed;

    public override int RecordsAffected => -1;

    public override int Depth => 0;

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override string GetName(int ordinal) => rows.Columns[ordinal].Name;

    public override int GetOrdinal(string name) => Array.FindIndex(rows.Columns, c => c.Name == name);

    public override string GetDataTypeName(int ordinal) => TypeName(rows.Columns[ordinal]);

    public override Type GetFieldType(int ordinal) => rows.Columns[ordinal].Type ?? typeof(object);

    public override bool Read() => ReadAsync(CancellationToken.None).GetAwaiter().GetResult();

    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        // The next page is fetched here, cancellably, rather than by the enumerator, which would block on it.
        if (rows.GetAvailableWithoutFetching() == 0 && !rows.IsFullyFetched)
        {
            try
            {
                await rows.FetchMoreResultsAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DriverException ex)
            {
                throw new CassandraDbException(ex);
            }
        }

        _row = _rows.MoveNext() ? _rows.Current : null;
        return _row is not null;
    }

    public override bool NextResult() => false;

    public override bool IsDBNull(int ordinal) => Current.IsNull(ordinal);

    public override object GetValue(int ordinal) => Current.IsNull(ordinal) ? DBNull.Value : Value(Current.GetValue<object>(ordinal));

    public override int GetValues(object[] values)
    {
        var count = Math.Min(values.Length, FieldCount);
        for (var i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    private Row Current => _row ?? throw new InvalidOperationException("No row.");

    /// <summary>Driver values as the host shows them: dates and times as .NET's, collections and tuples as CQL literals.</summary>
    private static object Value(object value) => value switch
    {
        LocalDate date => new DateOnly(date.Year, date.Month, date.Day),
        LocalTime time => new TimeOnly(time.TotalNanoseconds / 100),
        string or byte[] => value,
        IDictionary map => "{" + string.Join(", ", map.Keys.Cast<object>().Select(k => Literal(k) + ": " + Literal(map[k]))) + "}",
        IEnumerable items when value.GetType().Name.Contains("Set", StringComparison.Ordinal) => "{" + string.Join(", ", items.Cast<object?>().Select(Literal)) + "}",
        IEnumerable items => "[" + string.Join(", ", items.Cast<object?>().Select(Literal)) + "]",
        System.Runtime.CompilerServices.ITuple tuple => "(" + string.Join(", ", Enumerable.Range(0, tuple.Length).Select(i => Literal(tuple[i]))) + ")",
        System.Net.IPAddress or System.Numerics.BigInteger or Duration => value.ToString() ?? string.Empty,
        _ => value,
    };

    private static string Literal(object? value) => value switch
    {
        null => "null",
        string text => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'",
        _ => Values.Format(Value(value)) ?? "null",
    };

    internal static string TypeName(CqlColumn column) => column.TypeCode switch
    {
        ColumnTypeCode.List or ColumnTypeCode.Set or ColumnTypeCode.Map or ColumnTypeCode.Tuple or ColumnTypeCode.Udt => column.TypeCode.ToString().ToLowerInvariant(),
        ColumnTypeCode.Custom => "custom",
        var code => code.ToString().ToLowerInvariant(),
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

    public override Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);

    public override short GetInt16(int ordinal) => Convert.ToInt16(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override int GetInt32(int ordinal) => Convert.ToInt32(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override long GetInt64(int ordinal) => Convert.ToInt64(GetValue(ordinal), CultureInfo.InvariantCulture);

    public override string GetString(int ordinal) => Convert.ToString(GetValue(ordinal), CultureInfo.InvariantCulture) ?? string.Empty;

    public override IEnumerator GetEnumerator() => new DbEnumerator(this);

    public override void Close()
    {
        _closed = true;
        _rows.Dispose();
    }
}

/// <summary>A driver error as a database error, so the host reports its message as it does the other engines'.</summary>
internal sealed class CassandraDbException(DriverException inner) : DbException(inner.Message, inner);
