using System.Data.Common;
using Codalus.Data.Protocol;
using Npgsql;

namespace Codalus.Data.Host.Engines;

/// <summary>
/// Amazon Redshift through Npgsql (ADR 0130): PostgreSQL's protocol, with Npgsql's type loading off (its catalog query
/// uses what Redshift doesn't have), so a data source per connection string keeps the pool. Redshift is PostgreSQL 8.0's catalog with its own additions: no indexes (sort and distribution
/// keys instead), constraints that are informational, a text plan only, and no <c>EXPLAIN ANALYZE</c>.
/// </summary>
internal sealed class RedshiftEngine : PostgresEngine
{
    public override string Id => DataEngines.Redshift;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, NpgsqlDataSource> s_sources = new(StringComparer.Ordinal);

    public override DbConnection Create(string connectionString, string? database) =>
        s_sources.GetOrAdd(Builder(connectionString, database).ConnectionString, text =>
        {
            var builder = new NpgsqlDataSourceBuilder(text);
            builder.ConfigureTypeLoading(types => types.EnableTypeLoading(false));
            return builder.Build();
        }).CreateConnection();

    /// <summary>Disposes the sources of every database of the connection (the explorer opens one per database).</summary>
    public override async Task ReleaseAsync(string connectionString)
    {
        var server = Builder(connectionString, "-").ConnectionString;
        foreach (var key in s_sources.Keys.Where(k => Builder(k, "-").ConnectionString == server).ToList())
        {
            if (s_sources.TryRemove(key, out var source))
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Npgsql's key information reads <c>pg_index</c> in ways Redshift doesn't have.</summary>
    protected override bool ReaderKnowsKeys => false;

    private static string User(string column) => $"{column} NOT IN ('pg_catalog', 'information_schema', 'pg_internal', 'pg_automv') AND {column} NOT LIKE 'pg_toast%' AND {column} NOT LIKE 'pg_temp%'";

    protected override async Task<string[]> KeysAsync(DbConnection connection, DbTableRef table, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(connection, """
            SELECT kcu.column_name FROM information_schema.table_constraints tc
            JOIN information_schema.key_column_usage kcu ON kcu.constraint_schema = tc.constraint_schema AND kcu.constraint_name = tc.constraint_name AND kcu.table_name = tc.table_name
            WHERE tc.constraint_type = 'PRIMARY KEY' AND tc.table_name = @n AND tc.table_schema = @s ORDER BY kcu.ordinal_position
            """, cancellationToken, ("@n", table.Name), ("@s", table.Schema ?? "public")).ConfigureAwait(false);
        return [.. rows.Select(r => Text(r[0]))];
    }

    public override async Task<DatabasesResult> DatabasesAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(connection, "SELECT datname FROM pg_database WHERE datname NOT IN ('template0', 'template1', 'padb_harvest') ORDER BY datname", cancellationToken).ConfigureAwait(false);
        return new DatabasesResult([.. rows.Select(r => Text(r[0]))], connection.Database);
    }

    public override async Task<SchemaResult> SchemaAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var objects = await RowsAsync(connection, $"""
            SELECT table_schema, table_name, CASE table_type WHEN 'VIEW' THEN 'view' ELSE 'table' END FROM information_schema.tables WHERE {User("table_schema")}
            UNION ALL
            SELECT routine_schema, routine_name, CASE routine_type WHEN 'PROCEDURE' THEN 'procedure' ELSE 'function' END FROM information_schema.routines WHERE {User("routine_schema")}
            """, cancellationToken).ConfigureAwait(false);
        var columns = (await RowsAsync(connection, $"""
            SELECT table_schema, table_name, column_name, data_type, CASE is_nullable WHEN 'YES' THEN 1 ELSE 0 END, column_default,
                   CASE WHEN column_default LIKE '%identity%' OR column_default LIKE 'nextval(%' THEN 1 ELSE 0 END,
                   character_maximum_length, numeric_precision, numeric_scale
            FROM information_schema.columns WHERE {User("table_schema")} ORDER BY table_schema, table_name, ordinal_position
            """, cancellationToken).ConfigureAwait(false))
            .Select(c => new[] { c[0], c[1], c[2], TypeName(c[3], c[7], c[8], c[9]), c[4], c[5], c[6] }).ToList();

        // The referenced columns by their position in the referenced key (Redshift's catalog has no position_in_unique_constraint).
        var constraints = await RowsAsync(connection, $"""
            SELECT tc.table_schema, tc.table_name, tc.constraint_name, tc.constraint_type, kcu.column_name, kcu.ordinal_position,
                   ruk.table_schema, ruk.table_name, ruk.column_name
            FROM information_schema.table_constraints tc
            JOIN information_schema.key_column_usage kcu ON kcu.constraint_schema = tc.constraint_schema AND kcu.constraint_name = tc.constraint_name AND kcu.table_name = tc.table_name
            LEFT JOIN information_schema.referential_constraints rc ON rc.constraint_schema = tc.constraint_schema AND rc.constraint_name = tc.constraint_name
            LEFT JOIN information_schema.key_column_usage ruk ON ruk.constraint_schema = rc.unique_constraint_schema AND ruk.constraint_name = rc.unique_constraint_name AND ruk.ordinal_position = kcu.ordinal_position
            WHERE tc.constraint_type IN ('PRIMARY KEY', 'FOREIGN KEY', 'UNIQUE') AND {User("tc.table_schema")}
            """, cancellationToken).ConfigureAwait(false);
        var schema = Text(await ScalarAsync(connection, "SELECT current_schema()", cancellationToken).ConfigureAwait(false));
        return new SchemaResult(connection.Database, schema, Assemble(objects, columns, constraints, []));
    }

    public override async Task<(PlanInfo Plan, List<ResultSetInfo>? Results)> PlanAsync(DbConnection connection, string text, bool actual, Func<DbCommand, Task<List<ResultSetInfo>>> read, CancellationToken cancellationToken)
    {
        if (actual)
        {
            throw new NotSupportedException("Redshift has no actual execution plan; use the estimated plan, and SVL_QUERY_SUMMARY for a query that ran.");
        }

        var plan = string.Join('\n', (await RowsAsync(connection, "EXPLAIN " + text.Trim().TrimEnd(';'), cancellationToken).ConfigureAwait(false)).Select(r => Text(r[0])));
        return (new PlanInfo("text", plan, Plans.PostgresText(plan), false), null);
    }
}
