using System.Data.Common;
using System.Globalization;
using Codalus.Data.Protocol;
using Snowflake.Data.Client;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// Snowflake through Snowflake.Data (ADR 0130), signed in with a password or a key pair (the connector's
/// <c>snowflake_jwt</c>); a browser sign-in comes with M70c. A database holds schemas; constraints are informational
/// and listed by <c>SHOW … KEYS</c>, since its <c>INFORMATION_SCHEMA</c> has no key columns. Values are bound by
/// position (<c>:1</c>).
/// </summary>
internal sealed class SnowflakeEngine : DbEngine
{
    public override string Id => DataEngines.Snowflake;

    public override DbConnection Create(string connectionString, string? database)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        if (database is { Length: > 0 })
        {
            builder["db"] = database;
        }

        return new SnowflakeDbConnection { ConnectionString = builder.ConnectionString };
    }

    public override string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public override string Parameter(int index) => ":" + (index + 1).ToString(CultureInfo.InvariantCulture);

    public override string ParameterName(int index) => (index + 1).ToString(CultureInfo.InvariantCulture);

    public override string? DefaultSchema => "PUBLIC";

    /// <summary>The connector's readers don't report keys: <c>SHOW PRIMARY KEYS</c> does.</summary>
    protected override bool ReaderKnowsKeys => false;

    protected override async Task<string[]> KeysAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken) =>
        [.. (await ShowAsync(connection, "SHOW PRIMARY KEYS IN TABLE " + Qualified(table), cancellationToken).ConfigureAwait(false))
            .OrderBy(r => Number(r, "key_sequence"))
            .Select(r => Text(r.GetValueOrDefault("column_name")))];

    public override async Task<DatabasesResult> DatabasesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var rows = await ShowAsync(connection, "SHOW TERSE DATABASES", cancellationToken).ConfigureAwait(false);
        return new DatabasesResult([.. rows.Select(r => Text(r.GetValueOrDefault("name"))).Order(StringComparer.Ordinal)], connection.Database is { Length: > 0 } current ? current : null);
    }

    public override async Task<SchemaResult> SchemaAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        const string User = "<> 'INFORMATION_SCHEMA'";
        var objects = await RowsAsync(connection, $"""
            SELECT table_schema, table_name, CASE WHEN table_type LIKE '%VIEW' THEN 'view' ELSE 'table' END FROM information_schema.tables WHERE table_schema {User}
            UNION ALL SELECT function_schema, function_name, 'function' FROM information_schema.functions WHERE function_schema {User}
            UNION ALL SELECT procedure_schema, procedure_name, 'procedure' FROM information_schema.procedures WHERE procedure_schema {User}
            """, cancellationToken).ConfigureAwait(false);
        var columns = (await RowsAsync(connection, $"""
            SELECT table_schema, table_name, column_name, data_type, CASE is_nullable WHEN 'YES' THEN 1 ELSE 0 END, column_default,
                   CASE is_identity WHEN 'YES' THEN 1 ELSE 0 END, character_maximum_length, numeric_precision, numeric_scale
            FROM information_schema.columns WHERE table_schema {User} ORDER BY table_schema, table_name, ordinal_position
            """, cancellationToken).ConfigureAwait(false))
            .Select(c => new[] { c[0], c[1], c[2], SnowflakeType(c[3], c[7], c[8], c[9]), c[4], c[5], c[6] }).ToList();

        // SHOW … KEYS IN DATABASE: one row per key column, in Assemble's shape.
        var constraints = new List<object?[]>();
        foreach (var (show, kind) in new[] { ("SHOW PRIMARY KEYS IN DATABASE", "PRIMARY KEY"), ("SHOW UNIQUE KEYS IN DATABASE", "UNIQUE") })
        {
            foreach (var row in await ShowAsync(connection, show, cancellationToken).ConfigureAwait(false))
            {
                constraints.Add([row.GetValueOrDefault("schema_name"), row.GetValueOrDefault("table_name"), row.GetValueOrDefault("constraint_name"), kind, row.GetValueOrDefault("column_name"), Number(row, "key_sequence"), null, null, null]);
            }
        }

        foreach (var row in await ShowAsync(connection, "SHOW IMPORTED KEYS IN DATABASE", cancellationToken).ConfigureAwait(false))
        {
            constraints.Add([row.GetValueOrDefault("fk_schema_name"), row.GetValueOrDefault("fk_table_name"), row.GetValueOrDefault("fk_name"), "FOREIGN KEY", row.GetValueOrDefault("fk_column_name"), Number(row, "key_sequence"), row.GetValueOrDefault("pk_schema_name"), row.GetValueOrDefault("pk_table_name"), row.GetValueOrDefault("pk_column_name")]);
        }

        var schema = Text(await ScalarAsync(connection, "SELECT CURRENT_SCHEMA()", cancellationToken).ConfigureAwait(false));
        return new SchemaResult(connection.Database, schema.Length == 0 ? null : schema, Assemble(objects, columns, constraints, []));
    }

    /// <summary>Snowflake's type names with their sizes: <c>VARCHAR(100)</c> for TEXT, <c>NUMBER(38,0)</c>.</summary>
    private static string SnowflakeType(object? type, object? length, object? precision, object? scale) => Text(type) switch
    {
        "TEXT" when length is not null => $"VARCHAR({Text(length)})",
        "NUMBER" when precision is not null => $"NUMBER({Text(precision)},{Text(scale ?? 0)})",
        var name => name,
    };

    /// <summary>A <c>SHOW</c> command's rows by column name (their columns vary between versions; names don't).</summary>
    private static async Task<List<Dictionary<string, object?>>> ShowAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var rows = new List<Dictionary<string, object?>>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }

            rows.Add(row);
        }

        return rows;
    }

    private static int Number(Dictionary<string, object?> row, string column) =>
        int.TryParse(Text(row.GetValueOrDefault(column)), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : 0;

    public override async Task<(PlanInfo Plan, List<ResultSetInfo>? Results)> PlanAsync(DbConnection connection, string text, bool actual, Func<DbCommand, Task<List<ResultSetInfo>>> read, CancellationToken cancellationToken)
    {
        if (actual)
        {
            throw new NotSupportedException("Snowflake has no actual execution plan here; use the estimated plan, and the query's profile in Snowsight for a query that ran.");
        }

        var json = Text(await ScalarAsync(connection, "EXPLAIN USING JSON " + text.Trim().TrimEnd(';'), cancellationToken).ConfigureAwait(false));
        return (new PlanInfo("json", json, Plans.Snowflake(json), false), null);
    }
}
