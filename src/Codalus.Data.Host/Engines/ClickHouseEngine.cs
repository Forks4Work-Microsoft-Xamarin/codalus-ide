using System.Globalization;
using System.Data.Common;
using ClickHouse.Driver.ADO;
using Codalus.Data.Protocol;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// ClickHouse through ClickHouse.Driver, ClickHouse's own client (ADR 0130), over its HTTP interface. A database holds
/// tables with no schemas of their own. The primary key orders a table's parts and doesn't identify a row, so the grid
/// is read-only and the query editor runs anything, mutations included.
/// </summary>
internal sealed class ClickHouseEngine : DbEngine
{
    public override string Id => DataEngines.ClickHouse;

    public override DbConnection Create(string connectionString, string? database)
    {
        var builder = new ClickHouseConnectionStringBuilder(connectionString);
        if (database is { Length: > 0 })
        {
            builder.Database = database;
        }

        // A query editor's temporary tables and SET options last between runs, as on the other engines.
        builder.UseSession = true;
        var connection = new ClickHouseConnection(builder.ConnectionString);

        // A cancelled request closes its HTTP connection; this makes the server stop the query then.
        connection.CustomSettings["cancel_http_readonly_queries_on_client_close"] = 1;
        return connection;
    }

    /// <summary>The HTTP interface runs one statement per request.</summary>
    // ClickHouse.Driver's ServerVersion throws: it asks for a query instead.
    public override async Task<string> VersionAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT version()";
        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public override IReadOnlyList<string> Batches(string text) => Statements.Split(text, backslashEscapes: true);

    public override string Quote(string identifier) => "`" + identifier.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("`", "\\`", StringComparison.Ordinal) + "`";

    public override string Literal(object? value) => value switch
    {
        bool b => b ? "true" : "false",
        string text => "'" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'",
        _ => base.Literal(value),
    };

    /// <summary>ClickHouse's placeholders carry their type (<c>{p0:UInt32}</c>), and the parameter is named without braces.</summary>
    public override string Placeholder(int index, string columnType) => "{" + ParameterName(index) + ":" + columnType + "}";

    public override string ParameterName(int index) => "p" + index.ToString(CultureInfo.InvariantCulture);

    /// <summary>ClickHouse has no transactions (an experimental setting aside): an import inserts its rows one by one.</summary>
    public override bool Transactional => false;

    public override string? EditsUnsupported => "ClickHouse's primary key orders rows and doesn't identify one: change data with a query (ALTER TABLE … UPDATE, DELETE FROM).";

    public override async Task<bool> IsViewAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken) =>
        Text(await ScalarAsync(connection, $"SELECT engine FROM system.tables WHERE database = currentDatabase() AND name = {Literal(table.Name)}", cancellationToken).ConfigureAwait(false)) is "View" or "LiveView" or "WindowView";

    /// <summary>From <c>system.columns</c>: the driver's readers don't report a schema without running the query.</summary>
    public override async Task<(ResultColumn[] Columns, string[] Keys, Dictionary<string, Type> Types)> ShapeAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(connection, $"SELECT name, type, is_in_primary_key FROM system.columns WHERE database = currentDatabase() AND table = {Literal(table.Name)} ORDER BY position", cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException($"ClickHouse has no table {table.Name} in this database.");
        }

        return (
            [.. rows.Select(r => new ResultColumn(Text(r[0]), Text(r[1]), Text(r[1]).StartsWith("Nullable(", StringComparison.Ordinal)))],
            [.. rows.Where(r => Truthy(r[2])).Select(r => Text(r[0]))],
            rows.ToDictionary(r => Text(r[0]), _ => typeof(string), StringComparer.OrdinalIgnoreCase));
    }

    public override async Task<DatabasesResult> DatabasesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(connection, "SELECT name FROM system.databases WHERE name NOT IN ('system', 'INFORMATION_SCHEMA', 'information_schema') ORDER BY name", cancellationToken).ConfigureAwait(false);
        return new DatabasesResult([.. rows.Select(r => Text(r[0]))], Text(await ScalarAsync(connection, "SELECT currentDatabase()", cancellationToken).ConfigureAwait(false)));
    }

    public override async Task<SchemaResult> SchemaAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var objects = await RowsAsync(connection, """
            SELECT '', name, if(engine IN ('View', 'LiveView', 'WindowView'), 'view', 'table') FROM system.tables WHERE database = currentDatabase() AND NOT is_temporary
            UNION ALL SELECT '', name, 'function' FROM system.functions WHERE origin = 'SQLUserDefined'
            """, cancellationToken).ConfigureAwait(false);
        var columns = await RowsAsync(connection, """
            SELECT '', table, name, type, if(startsWith(type, 'Nullable('), 1, 0), if(default_kind = '', NULL, default_expression), 0
            FROM system.columns WHERE database = currentDatabase() ORDER BY table, position
            """, cancellationToken).ConfigureAwait(false);
        var keys = await RowsAsync(connection, """
            SELECT '', table, 'primary key', 'PRIMARY KEY', name, position, NULL, NULL, NULL
            FROM system.columns WHERE database = currentDatabase() AND is_in_primary_key
            """, cancellationToken).ConfigureAwait(false);

        // Data-skipping indexes: one column each where the expression is a column, else the expression.
        var indexes = (await RowsAsync(connection, "SELECT '', table, name, 0, expr, 1 FROM system.data_skipping_indices WHERE database = currentDatabase()", cancellationToken).ConfigureAwait(false))
            .Select(i => new[] { i[0], i[1], i[2], i[3], Text(i[4]).Trim('`'), i[5] }).ToList();
        var database = Text(await ScalarAsync(connection, "SELECT currentDatabase()", cancellationToken).ConfigureAwait(false));
        return new SchemaResult(database, null, Assemble(objects, columns, keys, indexes));
    }

    public override async Task<(PlanInfo Plan, List<ResultSetInfo>? Results)> PlanAsync(DbConnection connection, string text, bool actual, Func<DbCommand, Task<List<ResultSetInfo>>> read, CancellationToken cancellationToken)
    {
        if (actual)
        {
            throw new NotSupportedException("ClickHouse has no actual execution plan; use the estimated plan, and system.query_log for a query that ran.");
        }

        var json = string.Join('\n', (await RowsAsync(connection, "EXPLAIN json = 1, indexes = 1 " + text.Trim().TrimEnd(';'), cancellationToken).ConfigureAwait(false)).Select(r => Text(r[0])));
        return (new PlanInfo("json", json, Plans.ClickHouse(json), false), null);
    }
}
