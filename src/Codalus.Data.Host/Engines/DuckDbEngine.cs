using System.Collections;
using System.Data.Common;
using System.Text.Json;
using Codalus.Data.Protocol;
using DuckDB.NET.Data;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// DuckDB through DuckDB.NET (ADR 0130): a database file or <c>:memory:</c>, in this process like SQLite. The catalog
/// comes from DuckDB's own <c>duckdb_*()</c> functions, whose types keep their sizes and whose constraints list their
/// columns. Its engine is a native library that packages download on first use (<see cref="NativeLibraries"/>).
/// </summary>
internal sealed class DuckDbEngine : DbEngine
{
    public override string Id => DataEngines.DuckDb;

    /// <summary>Attached databases are named in the query; a connection opens its own file.</summary>
    public override DbConnection Create(string connectionString, string? database) => new DuckDBConnection(connectionString);

    public override string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public override string Parameter(int index) => "$p" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public override string ParameterName(int index) => "p" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public override string? DefaultSchema => "main";

    /// <summary>DuckDB.NET runs a statement to the end: <c>duckdb_interrupt</c> (a command's <c>Cancel</c>) stops the connection's.</summary>
    public override IDisposable? OnCancel(DbConnection connection, CancellationToken cancellationToken) =>
        cancellationToken.Register(() =>
        {
            using var command = (DuckDBCommand)connection.CreateCommand();
            command.Cancel();
        });

    public override async Task<bool> IsViewAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken) =>
        (await RowsAsync(connection, "SELECT 1 FROM duckdb_views() WHERE NOT internal AND database_name = current_database() AND view_name = $p0 AND schema_name = $p1", cancellationToken, ("p0", table.Name), ("p1", table.Schema ?? "main")).ConfigureAwait(false)).Count > 0;

    protected override async Task<string[]> KeysAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(connection, "SELECT constraint_column_names FROM duckdb_constraints() WHERE constraint_type = 'PRIMARY KEY' AND database_name = current_database() AND table_name = $p0 AND schema_name = $p1", cancellationToken, ("p0", table.Name), ("p1", table.Schema ?? "main")).ConfigureAwait(false);
        return rows is [var row, ..] ? List(row[0]) : [];
    }

    public override async Task<DatabasesResult> DatabasesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(connection, "SELECT database_name FROM duckdb_databases() WHERE NOT internal ORDER BY database_name", cancellationToken).ConfigureAwait(false);
        return new DatabasesResult([.. rows.Select(r => Text(r[0]))], Text(await ScalarAsync(connection, "SELECT current_database()", cancellationToken).ConfigureAwait(false)));
    }

    public override async Task<SchemaResult> SchemaAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        const string Mine = "database_name = current_database() AND NOT internal";
        var objects = await RowsAsync(connection, $"""
            SELECT schema_name, table_name, 'table' FROM duckdb_tables() WHERE {Mine}
            UNION ALL SELECT schema_name, view_name, 'view' FROM duckdb_views() WHERE {Mine}
            UNION ALL SELECT DISTINCT schema_name, function_name, 'function' FROM duckdb_functions() WHERE {Mine} AND function_type IN ('macro', 'table_macro')
            """, cancellationToken).ConfigureAwait(false);
        var columns = await RowsAsync(connection, $"""
            SELECT schema_name, table_name, column_name, data_type, CASE WHEN is_nullable THEN 1 ELSE 0 END, column_default,
                   CASE WHEN column_default LIKE 'nextval(%' THEN 1 ELSE 0 END
            FROM duckdb_columns() WHERE {Mine} ORDER BY schema_name, table_name, column_index
            """, cancellationToken).ConfigureAwait(false);

        // Constraints list their columns: one row per column, in the shape Assemble reads.
        var constraints = new List<object?[]>();
        foreach (var row in await RowsAsync(connection, """
            SELECT schema_name, table_name, constraint_name, constraint_type, constraint_column_names, referenced_table, referenced_column_names
            FROM duckdb_constraints() WHERE database_name = current_database() AND constraint_type IN ('PRIMARY KEY', 'FOREIGN KEY', 'UNIQUE')
            """, cancellationToken).ConfigureAwait(false))
        {
            var names = List(row[4]);
            var referenced = List(row[6]);
            for (var i = 0; i < names.Length; i++)
            {
                constraints.Add([row[0], row[1], row[2], row[3], names[i], i + 1, row[5] is null ? null : row[0], row[5], i < referenced.Length ? referenced[i] : null]);
            }
        }

        var indexes = new List<object?[]>();
        foreach (var row in await RowsAsync(connection, "SELECT schema_name, table_name, index_name, is_unique, expressions FROM duckdb_indexes() WHERE database_name = current_database()", cancellationToken).ConfigureAwait(false))
        {
            var names = Expressions(row[4]);
            for (var i = 0; i < names.Length; i++)
            {
                indexes.Add([row[0], row[1], row[2], row[3], names[i], i + 1]);
            }
        }

        var schema = Text(await ScalarAsync(connection, "SELECT current_schema()", cancellationToken).ConfigureAwait(false));
        return new SchemaResult(Text(await ScalarAsync(connection, "SELECT current_database()", cancellationToken).ConfigureAwait(false)), schema, Assemble(objects, columns, constraints, indexes));
    }

    /// <summary>A DuckDB <c>LIST</c> of names, as DuckDB.NET reads it.</summary>
    private static string[] List(object? value) => value switch
    {
        null => [],
        string text => [.. text.Trim('[', ']').Split(", ", StringSplitOptions.RemoveEmptyEntries)],
        IEnumerable items => [.. items.Cast<object?>().Select(Text)],
        _ => [Text(value)],
    };

    /// <summary>An index's expressions (<c>[name, "Other"]</c>, or a list) as its column names.</summary>
    private static string[] Expressions(object? value) =>
        [.. List(value).Select(e => e.Trim().Trim('\'')).Select(e => e.Length > 1 && e[0] == '"' && e[^1] == '"' ? e[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : e)];

    public override async Task<(PlanInfo Plan, List<ResultSetInfo>? Results)> PlanAsync(DbConnection connection, string text, bool actual, Func<DbCommand, Task<List<ResultSetInfo>>> read, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(connection, (actual ? "EXPLAIN (ANALYZE, FORMAT JSON) " : "EXPLAIN (FORMAT JSON) ") + text.Trim().TrimEnd(';'), cancellationToken).ConfigureAwait(false);
        var json = rows is [var row, ..] ? Text(row[^1]) : "[]";
        return (new PlanInfo("json", json, Plans.DuckDb(json), actual), null);
    }
}
