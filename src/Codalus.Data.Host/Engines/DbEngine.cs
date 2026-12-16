using System.Data.Common;
using System.Text;
using Codalus.Data.Protocol;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// What differs between the engines (ADR 0037): opening a connection on a database, the catalog queries, identifier
/// quoting, paging, and plans. Everything else is ADO.NET.
/// </summary>
internal abstract class DbEngine
{
    public abstract string Id { get; }

    public static DbEngine For(string engine) => engine switch
    {
        DataEngines.Sqlite => new SqliteEngine(),
        DataEngines.SqlServer => new SqlServerEngine(),
        DataEngines.PostgreSql => new PostgresEngine(),
        DataEngines.MySql => new MySqlEngine(),
        DataEngines.DuckDb => new DuckDbEngine(),
        DataEngines.ClickHouse => new ClickHouseEngine(),
        DataEngines.Redshift => new RedshiftEngine(),
        DataEngines.Snowflake => new SnowflakeEngine(),
        DataEngines.Cassandra => new CassandraEngine(),
        DataEngines.MongoDb => new MongoEngine(),
        DataEngines.Redis => new RedisEngine(),
        _ => throw new ArgumentException($"Unknown database engine '{engine}'."),
    };

    /// <summary>A connection (not open) to <paramref name="database"/>, or to the connection string's own database.</summary>
    public abstract DbConnection Create(string connectionString, string? database);

    public async Task<DbConnection> OpenAsync(string connectionString, string? database, CancellationToken cancellationToken)
    {
        var connection = Create(connectionString, database);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public abstract string Quote(string identifier);

    /// <summary>Every row of a table, for an export.</summary>
    public virtual string SelectAll(DbTableRef table) => "SELECT * FROM " + Qualified(table);

    /// <summary>
    /// A document engine's insert of one object of an imported JSON file as it is (its nested values, its types), or
    /// null where a row is its columns' values.
    /// </summary>
    public virtual string? InsertDocument(DbTableRef table, string json) => null;

    public string Qualified(DbTableRef table) => table.Schema is { Length: > 0 } schema ? Quote(schema) + "." + Quote(table.Name) : Quote(table.Name);

    /// <summary>A page query: <c>SELECT *</c> with the filter, the order and the page.</summary>
    public virtual string Page(DbTableRef table, string? filter, IReadOnlyList<string> order, bool descending, int offset, int count)
    {
        var sql = new StringBuilder("SELECT * FROM ").Append(Qualified(table));
        if (filter is { Length: > 0 })
        {
            sql.Append(" WHERE ").Append(filter);
        }

        if (order.Count > 0)
        {
            sql.Append(" ORDER BY ").Append(string.Join(", ", order.Select(c => Quote(c) + (descending ? " DESC" : string.Empty))));
        }

        return sql.Append(" LIMIT ").Append(count).Append(" OFFSET ").Append(offset).ToString();
    }

    /// <summary>The placeholder of a statement's <paramref name="index"/>th parameter, counted from 0 in the text's order (<c>@p0</c>).</summary>
    public virtual string Parameter(int index) => "@p" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The <see cref="DbParameter.ParameterName"/> of the <paramref name="index"/>th parameter.</summary>
    public virtual string ParameterName(int index) => Parameter(index);

    /// <summary>
    /// The <paramref name="index"/>th parameter's placeholder for a value of a column of <paramref name="columnType"/>
    /// (as the table's reader names it): <see cref="Parameter"/>, unless the engine's placeholders carry their type.
    /// </summary>
    public virtual string Placeholder(int index, string columnType) => Parameter(index);

    /// <summary>The schema a connection starts in, when the engine has schemas (<c>dbo</c>, <c>public</c>).</summary>
    public virtual string? DefaultSchema => null;

    /// <summary>
    /// Whether a commit's statements run in one transaction. Without (Cassandra), they apply one by one and the shell
    /// shows them before they run (D62).
    /// </summary>
    public virtual bool Transactional => true;

    /// <summary>
    /// Whether this connection's commits run in one transaction: <see cref="Transactional"/>, unless it depends on the
    /// server (MongoDB has transactions on a replica set or a sharded cluster only).
    /// </summary>
    public virtual bool IsTransactional(DbConnection connection) => Transactional;

    /// <summary>
    /// Whether a page's columns are its reader's rather than the table's shape (MongoDB's are its documents' fields);
    /// then a reader that is an <see cref="IDocumentReader"/> also gives each row's document.
    /// </summary>
    public virtual bool ColumnsFromPage => false;

    /// <summary>
    /// A commit's statements when the engine writes its own (MongoDB's shell statements, each with its values in its
    /// text); null for the SQL ones <see cref="DataServer"/> builds.
    /// </summary>
    public virtual Task<List<DataServer.Statement>?> CommitStatementsAsync(DbConnection connection, CommitParams parameters, CancellationToken cancellationToken) =>
        Task.FromResult<List<DataServer.Statement>?>(null);

    /// <summary>An import's row as a statement with its values in its text, when the engine writes its own; null for SQL's <c>INSERT</c>.</summary>
    public virtual string? InsertText(DbTableRef table, IReadOnlyList<KeyValuePair<string, string?>> values) => null;

    /// <summary>Why a table's rows can't be edited on this engine whatever its keys, or null (ClickHouse: keys don't identify rows).</summary>
    public virtual string? EditsUnsupported => null;

    /// <summary>The <c>COUNT(*)</c> of a table, with the filter.</summary>
    public virtual string Count(DbTableRef table, string? filter) =>
        "SELECT COUNT(*) FROM " + Qualified(table) + (filter is { Length: > 0 } ? " WHERE " + filter : string.Empty);

    /// <summary>An insert's statement (Cassandra adds <c>IF NOT EXISTS</c>: its inserts would replace a row with the same key).</summary>
    public virtual string Insert(DbTableRef table, IReadOnlyList<string> columns, IReadOnlyList<string> values) =>
        columns.Count == 0
            ? $"INSERT INTO {Qualified(table)} DEFAULT VALUES"
            : $"INSERT INTO {Qualified(table)} ({string.Join(", ", columns.Select(Quote))}) VALUES ({string.Join(", ", values)})";

    /// <summary>
    /// Rows a page's reader skips before the page: 0 where the query has an <c>OFFSET</c>; the offset where the engine
    /// has none (Cassandra reads from the start and drops them).
    /// </summary>
    public virtual int PageSkip(int offset) => 0;

    /// <summary>Lets go of what the engine keeps for a connection string once it's disconnected (pooled connections, clusters).</summary>
    public virtual Task ReleaseAsync(string connectionString) => Task.CompletedTask;

    /// <summary>The server's version, for the connection's tooltip and the test result.</summary>
    public virtual Task<string> VersionAsync(DbConnection connection, CancellationToken cancellationToken) => Task.FromResult(connection.ServerVersion);

    /// <summary>An update's or a delete's statement (Cassandra adds <c>IF EXISTS</c>, so a row gone since it was read is a conflict).</summary>
    public virtual string Update(DbTableRef table, string set, string where) => $"UPDATE {Qualified(table)} SET {set} WHERE {where}";

    /// <inheritdoc cref="Update"/>
    public virtual string Delete(DbTableRef table, string where) => $"DELETE FROM {Qualified(table)} WHERE {where}";

    /// <summary>A value as a literal of the engine's SQL, for a commit's preview.</summary>
    public virtual string Literal(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "TRUE" : "FALSE",
        byte[] bytes => "X'" + Convert.ToHexString(bytes) + "'",
        string text => "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'",
        sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal => Values.Format(value)!,
        _ => "'" + (Values.Format(value) ?? string.Empty).Replace("'", "''", StringComparison.Ordinal) + "'",
    };

    /// <summary>Whether <paramref name="table"/> is a view (its rows are read-only).</summary>
    public virtual async Task<bool> IsViewAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken)
    {
        var sql = "SELECT TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = " + Parameter(0) + (table.Schema is { Length: > 0 } ? " AND TABLE_SCHEMA = " + Parameter(1) : string.Empty);
        var parameters = table.Schema is { Length: > 0 } schema ? new[] { (ParameterName(0), (object)table.Name), (ParameterName(1), schema) } : [(ParameterName(0), table.Name)];
        var rows = await RowsAsync(connection, sql, cancellationToken, parameters).ConfigureAwait(false);
        return rows.Count > 0 && Text(rows[0][0]).Contains("VIEW", StringComparison.OrdinalIgnoreCase);
    }

    public abstract Task<DatabasesResult> DatabasesAsync(DbConnection connection, CancellationToken cancellationToken);

    public abstract Task<SchemaResult> SchemaAsync(DbConnection connection, CancellationToken cancellationToken);

    /// <summary>SQL Server splits batches on <c>GO</c>; the others run the text as one command.</summary>
    public virtual IReadOnlyList<string> Batches(string text) => [text];

    /// <summary>
    /// Interrupts the connection's running statement when the token is cancelled, for providers whose commands don't
    /// watch the token themselves (SQLite).
    /// </summary>
    public virtual IDisposable? OnCancel(DbConnection connection, CancellationToken cancellationToken) => null;

    /// <summary>The table's columns, key columns and .NET types, from an empty <c>SELECT</c> with key information.</summary>
    public virtual async Task<(ResultColumn[] Columns, string[] Keys, Dictionary<string, Type> Types)> ShapeAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken)
    {
        var columns = new List<ResultColumn>();
        var keys = new List<string>();
        var types = new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
        System.Collections.ObjectModel.ReadOnlyCollection<System.Data.Common.DbColumn> schema;
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = EmptySelect(table);
            var behavior = ReaderKnowsKeys ? System.Data.CommandBehavior.KeyInfo | System.Data.CommandBehavior.SchemaOnly : System.Data.CommandBehavior.SchemaOnly;
            await using var reader = await command.ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false);
            schema = await reader.GetColumnSchemaAsync(cancellationToken).ConfigureAwait(false);
        }

        // The reader is closed first: KeysAsync runs its own query on the same connection.
        foreach (var column in schema)
        {
            columns.Add(new ResultColumn(column.ColumnName, column.DataTypeName ?? column.DataType?.Name ?? "?", column.AllowDBNull));
            types[column.ColumnName] = ValueType(column);
            if (column.IsKey == true)
            {
                keys.Add(column.ColumnName);
            }
        }

        if (keys.Count == 0)
        {
            keys.AddRange(await KeysAsync(connection, table, cancellationToken).ConfigureAwait(false));
        }

        return ([.. columns], [.. keys], types);
    }

    /// <summary>Whether the provider's reader reports key columns (<c>KeyInfo</c>); else <see cref="KeysAsync"/> does.</summary>
    protected virtual bool ReaderKnowsKeys => true;

    /// <summary>A query that returns the table's columns and no rows.</summary>
    protected virtual string EmptySelect(DbTableRef table) => "SELECT * FROM " + Qualified(table) + " LIMIT 0";

    /// <summary>The primary key's columns from the catalog, for providers whose readers don't report keys.</summary>
    protected virtual Task<string[]> KeysAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken) => Task.FromResult<string[]>([]);

    /// <summary>The .NET type a column's values are converted to before they are sent (edits and imports).</summary>
    public virtual Type ValueType(System.Data.Common.DbColumn column) => column.DataType ?? typeof(string);

    /// <summary>Reports the engine's messages (PRINT, notices) while a command runs.</summary>
    public virtual IDisposable? Listen(DbConnection connection, Action<QueryMessage> message) => null;

    /// <summary>
    /// The plan of <paramref name="text"/>: estimated (nothing runs) or actual (the statements run). <c>Results</c> are the
    /// result sets of an actual run when the engine returns them with the plan (SQL Server), else null.
    /// <paramref name="read"/> runs a command and reads its result sets the way <c>data/execute</c> does.
    /// </summary>
    public abstract Task<(PlanInfo Plan, List<ResultSetInfo>? Results)> PlanAsync(DbConnection connection, string text, bool actual, Func<DbCommand, Task<List<ResultSetInfo>>> read, CancellationToken cancellationToken);

    protected static DbCommand Command(DbConnection connection, string text)
    {
        var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 0;
        return command;
    }

    protected static async Task ExecuteAsync(DbConnection connection, string text, CancellationToken cancellationToken)
    {
        await using var command = Command(connection, text);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ catalog helpers

    protected static async Task<List<object?[]>> RowsAsync(DbConnection connection, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        var rows = new List<object?[]>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    protected static async Task<object?> ScalarAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is DBNull ? null : value;
    }

    protected static string Text(object? value) => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;

    protected static bool Truthy(object? value) => value switch
    {
        bool b => b,
        null => false,
        string s => s is "1" or "YES" or "yes" or "true" or "True" or "t",
        _ => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) != 0,
    };

    /// <summary>
    /// Builds objects from the <c>INFORMATION_SCHEMA</c>-shaped rows the server engines share: objects
    /// (schema, name, kind), columns (schema, table, name, type, nullable, default, identity), constraint columns
    /// (schema, table, name, kind, column, position, referenced schema, table, column), and index columns (schema, table,
    /// name, unique, column, position).
    /// </summary>
    protected static DbObjectInfo[] Assemble(
        IEnumerable<object?[]> objects,
        IEnumerable<object?[]> columns,
        IEnumerable<object?[]> constraints,
        IEnumerable<object?[]> indexes)
    {
        static (string, string) Key(object? schema, object? name) => (Text(schema), Text(name));
        var columnsByObject = columns.GroupBy(c => Key(c[0], c[1])).ToDictionary(g => g.Key, g => g.ToList());
        var keysByObject = constraints.GroupBy(c => Key(c[0], c[1])).ToDictionary(
            g => g.Key,
            g => g.GroupBy(c => (Name: Text(c[2]), Kind: Text(c[3])))
                .Select(k =>
                {
                    var ordered = k.OrderBy(c => Convert.ToInt32(c[5] ?? 0, System.Globalization.CultureInfo.InvariantCulture)).ToList();
                    var kind = k.Key.Kind switch
                    {
                        "PRIMARY KEY" => "primary",
                        "FOREIGN KEY" => "foreign",
                        _ => "unique",
                    };
                    return kind == "foreign"
                        ? new DbKeyInfo(k.Key.Name, kind, [.. ordered.Select(c => Text(c[4]))], NullIfEmpty(Text(ordered[0][6])), NullIfEmpty(Text(ordered[0][7])), [.. ordered.Select(c => Text(c[8]))])
                        : new DbKeyInfo(k.Key.Name, kind, [.. ordered.Select(c => Text(c[4]))]);
                })
                .ToArray());
        var indexesByObject = indexes.GroupBy(i => Key(i[0], i[1])).ToDictionary(
            g => g.Key,
            g => g.GroupBy(i => Text(i[2])).Select(i => new DbIndexInfo(i.Key, [.. i.OrderBy(c => Convert.ToInt32(c[5] ?? 0, System.Globalization.CultureInfo.InvariantCulture)).Select(c => Text(c[4]))], Truthy(i.First()[3]))).ToArray());

        return [.. objects.Select(o =>
        {
            var key = Key(o[0], o[1]);
            var keys = keysByObject.GetValueOrDefault(key) ?? [];
            var primary = keys.FirstOrDefault(k => k.Kind == "primary")?.Columns ?? [];
            var cols = (columnsByObject.GetValueOrDefault(key) ?? [])
                .Select(c => new DbColumnInfo(Text(c[2]), Text(c[3]), Truthy(c[4]), primary.Contains(Text(c[2]), StringComparer.Ordinal), Truthy(c[6]), c[5] is null ? null : Text(c[5])))
                .ToArray();
            return new DbObjectInfo(NullIfEmpty(Text(o[0])), Text(o[1]), Text(o[2]), cols, keys, indexesByObject.GetValueOrDefault(key) ?? []);
        }).OrderBy(o => o.Kind is DbObjectKinds.Table or DbObjectKinds.View ? 0 : 1).ThenBy(o => o.Schema, StringComparer.OrdinalIgnoreCase).ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)];
    }

    protected static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    /// <summary>A type name with its size: <c>varchar(50)</c>, <c>decimal(18,2)</c>.</summary>
    protected static string TypeName(object? type, object? length, object? precision, object? scale)
    {
        var name = Text(type);
        if (length is not null && Convert.ToInt64(length, System.Globalization.CultureInfo.InvariantCulture) is var size and (> 0 or -1))
        {
            return $"{name}({(size == -1 ? "max" : size.ToString(System.Globalization.CultureInfo.InvariantCulture))})";
        }

        if (name is "decimal" or "numeric" && precision is not null)
        {
            return $"{name}({Text(precision)},{Text(scale ?? 0)})";
        }

        return name;
    }
}
