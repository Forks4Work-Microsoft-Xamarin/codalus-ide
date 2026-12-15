using System.Data.Common;
using System.Globalization;
using Codalus.Data.Protocol;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// Apache Cassandra through the DataStax driver (ADR 0130), on <see cref="CassandraConnection"/>. A keyspace is the
/// explorer's database. CQL has no <c>OFFSET</c>, sorts only within a partition, filters only with
/// <c>ALLOW FILTERING</c>, and has no transactions: a page reads from the start and skips the rows before it, the grid
/// doesn't sort, and edits apply one by one, each a lightweight transaction (<c>IF EXISTS</c>, <c>IF NOT EXISTS</c>)
/// so that a row changed by someone else is a conflict rather than overwritten (D62).
/// </summary>
internal sealed class CassandraEngine : DbEngine
{
    public override string Id => DataEngines.Cassandra;

    public override DbConnection Create(string connectionString, string? database) =>
        new CassandraConnection(connectionString, database is { Length: > 0 } ? database : CassandraConnection.Parse(connectionString).Keyspace);

    public override Task ReleaseAsync(string connectionString) => CassandraConnection.Release(connectionString);

    public override string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public override string Parameter(int index) => "?";

    public override string ParameterName(int index) => "p" + index.ToString(CultureInfo.InvariantCulture);

    public override bool Transactional => false;

    public override IReadOnlyList<string> Batches(string text) => Statements.Split(text);

    public override string Page(DbTableRef table, string? filter, IReadOnlyList<string> order, bool descending, int offset, int count) =>
        "SELECT * FROM " + Qualified(table) + Where(filter) + " LIMIT " + ((long)offset + count).ToString(CultureInfo.InvariantCulture) + (filter is { Length: > 0 } ? " ALLOW FILTERING" : string.Empty);

    public override int PageSkip(int offset) => offset;

    public override string Count(DbTableRef table, string? filter) =>
        "SELECT COUNT(*) FROM " + Qualified(table) + Where(filter) + (filter is { Length: > 0 } ? " ALLOW FILTERING" : string.Empty);

    private static string Where(string? filter) => filter is { Length: > 0 } ? " WHERE " + filter : string.Empty;

    public override string Insert(DbTableRef table, IReadOnlyList<string> columns, IReadOnlyList<string> values) =>
        columns.Count == 0
            ? throw new NotSupportedException("A Cassandra row needs its primary key's values.")
            : base.Insert(table, columns, values) + " IF NOT EXISTS";

    public override string Update(DbTableRef table, string set, string where) => base.Update(table, set, where) + " IF EXISTS";

    public override string Delete(DbTableRef table, string where) => base.Delete(table, where) + " IF EXISTS";

    public override string Literal(object? value) => value switch
    {
        Guid guid => guid.ToString("D"),
        byte[] bytes => "0x" + Convert.ToHexString(bytes),
        bool b => b ? "true" : "false",
        DateTimeOffset time => "'" + time.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture) + "'",
        _ => base.Literal(value),
    };

    public override async Task<bool> IsViewAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken) =>
        (await RowsAsync(connection, "SELECT view_name FROM system_schema.views WHERE keyspace_name = ? AND view_name = ?", cancellationToken, ("k", Keyspace(connection, table)), ("v", table.Name)).ConfigureAwait(false)).Count > 0;

    private static string Keyspace(DbConnection connection, DbTableRef table) =>
        table.Schema is { Length: > 0 } schema ? schema : connection.Database is { Length: > 0 } database ? database : throw new InvalidOperationException("Choose a keyspace: the connection has none.");

    /// <summary>From <c>system_schema.columns</c>: the partition key's columns, then the clustering ones, are the row's key.</summary>
    public override async Task<(ResultColumn[] Columns, string[] Keys, Dictionary<string, Type> Types)> ShapeAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(connection, "SELECT column_name, type, kind, position FROM system_schema.columns WHERE keyspace_name = ? AND table_name = ?", cancellationToken, ("k", Keyspace(connection, table)), ("t", table.Name)).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException($"The keyspace has no table {table.Name}.");
        }

        // The columns as SELECT * returns them: the key's, then the others by name.
        var ordered = rows.OrderBy(r => KindOrder(Text(r[2]))).ThenBy(r => Position(r[3])).ThenBy(r => Text(r[0]), StringComparer.Ordinal).ToList();
        return (
            [.. ordered.Select(r => new ResultColumn(Text(r[0]), Text(r[1]), KindOrder(Text(r[2])) > 1))],
            [.. ordered.Where(r => KindOrder(Text(r[2])) <= 1).Select(r => Text(r[0]))],
            ordered.ToDictionary(r => Text(r[0]), r => ValueType(Text(r[1])), StringComparer.OrdinalIgnoreCase));
    }

    private static int KindOrder(string kind) => kind switch
    {
        "partition_key" => 0,
        "clustering" => 1,
        "static" => 2,
        _ => 3,
    };

    private static int Position(object? value) => value is null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);

    /// <summary>The .NET type the driver writes for a CQL type; others (collections, user types) go as text, which the server refuses with its reason.</summary>
    private static Type ValueType(string cql) => cql switch
    {
        "int" => typeof(int),
        "bigint" or "counter" => typeof(long),
        "smallint" => typeof(short),
        "tinyint" => typeof(sbyte),
        "float" => typeof(float),
        "double" => typeof(double),
        "decimal" => typeof(decimal),
        "boolean" => typeof(bool),
        "uuid" or "timeuuid" => typeof(Guid),
        "timestamp" => typeof(DateTimeOffset),
        "date" => typeof(DateOnly),
        "time" => typeof(TimeOnly),
        "blob" => typeof(byte[]),
        "text" or "varchar" or "ascii" => typeof(string),
        _ => typeof(string),
    };

    public override async Task<DatabasesResult> DatabasesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(connection, "SELECT keyspace_name FROM system_schema.keyspaces", cancellationToken).ConfigureAwait(false);
        return new DatabasesResult([.. rows.Select(r => Text(r[0])).Where(k => !IsSystem(k)).Order(StringComparer.Ordinal)], connection.Database is { Length: > 0 } current ? current : null);
    }

    private static bool IsSystem(string keyspace) => keyspace.StartsWith("system", StringComparison.Ordinal) || keyspace is "dse_system" or "dse_security" or "dse_perf" or "dse_leases" or "dse_insights" or "dse_insights_local";

    public override async Task<SchemaResult> SchemaAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (connection.Database is not { Length: > 0 } keyspace)
        {
            return new SchemaResult(null, null, []);
        }

        var k = ("k", (object)keyspace);
        var objects = (await RowsAsync(connection, "SELECT table_name FROM system_schema.tables WHERE keyspace_name = ?", cancellationToken, k).ConfigureAwait(false)).Select(r => new object?[] { keyspace, r[0], DbObjectKinds.Table })
            .Concat((await RowsAsync(connection, "SELECT view_name FROM system_schema.views WHERE keyspace_name = ?", cancellationToken, k).ConfigureAwait(false)).Select(r => new object?[] { keyspace, r[0], DbObjectKinds.View }))
            .Concat((await RowsAsync(connection, "SELECT function_name FROM system_schema.functions WHERE keyspace_name = ?", cancellationToken, k).ConfigureAwait(false)).Select(r => new object?[] { keyspace, r[0], DbObjectKinds.Function }))
            .Concat((await RowsAsync(connection, "SELECT aggregate_name FROM system_schema.aggregates WHERE keyspace_name = ?", cancellationToken, k).ConfigureAwait(false)).Select(r => new object?[] { keyspace, r[0], DbObjectKinds.Function }))
            .ToList();
        var all = await RowsAsync(connection, "SELECT table_name, column_name, type, kind, position FROM system_schema.columns WHERE keyspace_name = ?", cancellationToken, k).ConfigureAwait(false);
        var ordered = all.OrderBy(r => Text(r[0]), StringComparer.Ordinal).ThenBy(r => KindOrder(Text(r[3]))).ThenBy(r => Position(r[4])).ThenBy(r => Text(r[1]), StringComparer.Ordinal).ToList();
        var columns = ordered.Select(r => new object?[] { keyspace, r[0], r[1], r[2], KindOrder(Text(r[3])) > 1 ? 1 : 0, null, 0 }).ToList();

        // One primary key per table: the partition key's columns, then the clustering ones.
        var keys = ordered.Where(r => KindOrder(Text(r[3])) <= 1).GroupBy(r => Text(r[0]))
            .SelectMany(g => g.Select((r, i) => new object?[] { keyspace, r[0], "primary key", "PRIMARY KEY", r[1], i + 1, null, null, null }))
            .ToList();
        var indexes = (await RowsAsync(connection, "SELECT table_name, index_name, options FROM system_schema.indexes WHERE keyspace_name = ?", cancellationToken, k).ConfigureAwait(false))
            .Select(r => new object?[] { keyspace, r[0], r[1], 0, Target(r[2]), 1 }).ToList();
        return new SchemaResult(keyspace, keyspace, Assemble(objects, columns, keys, indexes));
    }

    /// <summary>A secondary index's column, from its options' <c>target</c> (the reader shows maps as <c>{'target': 'name'}</c>).</summary>
    private static string Target(object? options)
    {
        var text = Text(options);
        var at = text.IndexOf("'target': ", StringComparison.Ordinal);
        if (at < 0)
        {
            return text;
        }

        var target = text[(at + "'target': ".Length)..].TrimEnd('}').Split(", '", 2)[0].Trim('\'');
        return target.StartsWith("values(", StringComparison.Ordinal) || target.StartsWith("keys(", StringComparison.Ordinal) || target.StartsWith("entries(", StringComparison.Ordinal) || target.StartsWith("full(", StringComparison.Ordinal)
            ? target
            : target.Trim('"');
    }

    public override Task<(PlanInfo Plan, List<ResultSetInfo>? Results)> PlanAsync(DbConnection connection, string text, bool actual, Func<DbCommand, Task<List<ResultSetInfo>>> read, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Cassandra has no execution plans; cqlsh's TRACING ON shows the steps of a query that ran.");
}
