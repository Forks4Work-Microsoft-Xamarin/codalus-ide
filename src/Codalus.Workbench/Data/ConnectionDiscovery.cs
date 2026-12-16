using System.Text.Json;
using Codalus.Workbench.Web;

namespace Codalus.Workbench.Data;

/// <summary>The database engines the data tooling knows first (D15).</summary>
public static class DatabaseEngines
{
    public const string SqlServer = "sqlserver";
    public const string PostgreSql = "postgresql";
    public const string Sqlite = "sqlite";
    public const string MySql = "mysql";
    public const string DuckDb = "duckdb";
    public const string ClickHouse = "clickhouse";
    public const string Redshift = "redshift";
    public const string Snowflake = "snowflake";
    public const string Cassandra = "cassandra";
    public const string MongoDb = "mongodb";
    public const string Redis = "redis";

    public static IReadOnlyList<string> All { get; } = [SqlServer, PostgreSql, MySql, Sqlite, DuckDb, ClickHouse, Redshift, Snowflake, Cassandra, MongoDb, Redis];

    public static string DisplayName(string? engine) => engine switch
    {
        SqlServer => "SQL Server",
        PostgreSql => "PostgreSQL",
        Sqlite => "SQLite",
        MySql => "MySQL/MariaDB",
        DuckDb => "DuckDB",
        ClickHouse => "ClickHouse",
        Redshift => "Amazon Redshift",
        Snowflake => "Snowflake",
        Cassandra => "Apache Cassandra",
        MongoDb => "MongoDB",
        Redis => "Redis",
        _ => "Unknown",
    };

    /// <summary>Engines whose databases are files on this machine (no server, no tunnel).</summary>
    public static bool IsFile(string? engine) => engine is Sqlite or DuckDb;

    /// <summary>Engines whose native library a package downloads on first use instead of carrying it (DuckDB's, ADR 0130).</summary>
    public static bool NeedsLibrary(string? engine) => engine is DuckDb;

    /// <summary>
    /// Engines whose commits run without a transaction: the statements are shown first, and apply one by one (D62).
    /// MongoDB's are transactional on a replica set or a sharded cluster only, which the host tells when it previews them;
    /// Redis's run in one MULTI/EXEC, which applies them all but doesn't roll back one that fails.
    /// </summary>
    public static bool Transactional(string? engine) => engine is not (Cassandra or ClickHouse or MongoDb or Redis);

    /// <summary>Engines of documents or keys rather than tables of rows (ADR 0131).</summary>
    public static bool IsDocuments(string? engine) => engine is MongoDb;

    /// <summary>Whether a connection string is a URL (MongoDB's <c>mongodb://</c>, Redis's <c>redis://</c>) rather than keywords.</summary>
    public static bool IsUrl(string connectionString) =>
        connectionString.TrimStart().StartsWith("mongodb://", StringComparison.OrdinalIgnoreCase)
        || connectionString.TrimStart().StartsWith("mongodb+srv://", StringComparison.OrdinalIgnoreCase)
        || connectionString.TrimStart().StartsWith("redis://", StringComparison.OrdinalIgnoreCase)
        || connectionString.TrimStart().StartsWith("rediss://", StringComparison.OrdinalIgnoreCase);

    /// <summary>The engine of an EF Core provider package (<c>Microsoft.EntityFrameworkCore.Sqlite</c> → sqlite).</summary>
    public static string? FromEfProvider(string? provider) => provider switch
    {
        "Microsoft.EntityFrameworkCore.SqlServer" => SqlServer,
        "Microsoft.EntityFrameworkCore.Sqlite" => Sqlite,
        "Npgsql.EntityFrameworkCore.PostgreSQL" => PostgreSql,
        "Pomelo.EntityFrameworkCore.MySql" or "MySql.EntityFrameworkCore" => MySql,
        _ => null,
    };

    /// <summary>The EF Core provider package that scaffolds an engine's databases.</summary>
    public static string? EfProvider(string? engine) => engine switch
    {
        SqlServer => "Microsoft.EntityFrameworkCore.SqlServer",
        Sqlite => "Microsoft.EntityFrameworkCore.Sqlite",
        PostgreSql => "Npgsql.EntityFrameworkCore.PostgreSQL",
        MySql => "Pomelo.EntityFrameworkCore.MySql",
        _ => null,
    };

    /// <summary>
    /// The engine a connection string most likely belongs to, from its keywords: a file data source is SQLite, <c>Host=</c>
    /// PostgreSQL, a MySQL port or MySQL-only keywords MySQL, and other <c>Server=</c>/<c>Data Source=</c> strings SQL Server.
    /// </summary>
    public static string? Guess(string connectionString)
    {
        var trimmed = connectionString.TrimStart();
        if (trimmed.StartsWith("mongodb://", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("mongodb+srv://", StringComparison.OrdinalIgnoreCase))
        {
            return MongoDb;
        }

        if (trimmed.StartsWith("redis://", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase))
        {
            return Redis;
        }

        var keys = Parse(connectionString);
        string? Value(params string[] names) => names.Select(n => keys.GetValueOrDefault(n)).FirstOrDefault(v => v is not null);
        var source = Value("data source", "datasource", "filename");
        if (source is not null && (source.EndsWith(".duckdb", StringComparison.OrdinalIgnoreCase) || source.EndsWith(".ddb", StringComparison.OrdinalIgnoreCase)))
        {
            return DuckDb;
        }

        if (keys.ContainsKey("account"))
        {
            return Snowflake;
        }

        if (keys.ContainsKey("contact points") || keys.ContainsKey("contactpoints") || keys.ContainsKey("keyspace"))
        {
            return Cassandra;
        }

        if (Value("port") == "6379")
        {
            return Redis;
        }

        if (Value("host", "server") is { } server && server.Contains(".redshift", StringComparison.OrdinalIgnoreCase) || Value("port") == "5439")
        {
            return Redshift;
        }

        if (Value("port") is "8123" or "8443" || keys.ContainsKey("protocol") && keys.ContainsKey("host"))
        {
            return ClickHouse;
        }

        if (source is not null && (source.EndsWith(".db", StringComparison.OrdinalIgnoreCase) || source.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
            || source.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase) || source.Equals(":memory:", StringComparison.OrdinalIgnoreCase) || keys.ContainsKey("filename")))
        {
            return Sqlite;
        }

        if (keys.ContainsKey("host"))
        {
            return PostgreSql;
        }

        if (Value("port") == "3306" || keys.ContainsKey("uid") || keys.ContainsKey("sslmode") || keys.ContainsKey("allowuservariables") || keys.ContainsKey("allowpublickeyretrieval"))
        {
            return MySql;
        }

        if (keys.ContainsKey("server") || keys.ContainsKey("initial catalog") || source is not null)
        {
            return SqlServer;
        }

        return null;
    }

    /// <summary>A connection string's keywords, lower-cased, with their values (quotes removed).</summary>
    public static Dictionary<string, string> Parse(string connectionString)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = part.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                continue;
            }

            result[part[..equals].Trim().ToLowerInvariant()] = part[(equals + 1)..].Trim().Trim('"', '\'');
        }

        return result;
    }
}

/// <summary>
/// A connection string a project already has: a <c>ConnectionStrings</c> entry of its <c>appsettings*.json</c> or of
/// its user secrets. The value stays where the user put it; nothing is copied into settings.
/// </summary>
public sealed record DiscoveredConnection(string Name, string ConnectionString, string Source, string ProjectPath, string? Engine)
{
    /// <summary>"Blogging (appsettings.json)".</summary>
    public string Label => $"{Name} ({Source})";

    /// <summary>The connection string with any password replaced, for display.</summary>
    public string Masked => ConnectionDiscovery.Mask(ConnectionString);
}

/// <summary>Finds a project's connection strings (M27): appsettings files and user secrets.</summary>
public static class ConnectionDiscovery
{
    private static readonly JsonDocumentOptions s_options = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static IReadOnlyList<DiscoveredConnection> ForProject(string projectPath, Func<string, string?>? engineOfName = null)
    {
        var folder = Path.GetDirectoryName(projectPath)!;
        var result = new List<DiscoveredConnection>();
        if (Directory.Exists(folder))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "appsettings*.json").Order(StringComparer.OrdinalIgnoreCase))
            {
                result.AddRange(Read(file, Path.GetFileName(file), projectPath, engineOfName));
            }
        }

        if (WebDevelopmentService.UserSecretsId(projectPath) is { } id && File.Exists(WebDevelopmentService.SecretsPath(id)))
        {
            result.AddRange(Read(WebDevelopmentService.SecretsPath(id), "user secrets", projectPath, engineOfName));
        }

        return result;
    }

    /// <summary>The <c>ConnectionStrings</c> section of a JSON configuration file: nested, or flattened (<c>"ConnectionStrings:Name"</c>).</summary>
    public static IReadOnlyList<DiscoveredConnection> Read(string file, string source, string projectPath, Func<string, string?>? engineOfName = null)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file), s_options);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return [];
            }

            var entries = new List<(string Name, string Value)>();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.NameEquals("ConnectionStrings") || property.Name.Equals("ConnectionStrings", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value.ValueKind == JsonValueKind.Object)
                    {
                        entries.AddRange(property.Value.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String).Select(p => (p.Name, p.Value.GetString()!)));
                    }
                }
                else if (property.Name.StartsWith("ConnectionStrings:", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                {
                    entries.Add((property.Name["ConnectionStrings:".Length..], property.Value.GetString()!));
                }
            }

            return [.. entries.Where(e => e.Value.Length > 0).Select(e => new DiscoveredConnection(e.Name, e.Value, source, projectPath, engineOfName?.Invoke(e.Name) ?? DatabaseEngines.Guess(e.Value)))];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Replaces password values (<c>Password</c>, <c>Pwd</c>, Snowflake's <c>Private_Key_Pwd</c>) with <c>•••</c>.</summary>
    public static string Mask(string connectionString)
    {
        var parts = connectionString.Split(';');
        for (var i = 0; i < parts.Length; i++)
        {
            var equals = parts[i].IndexOf('=', StringComparison.Ordinal);
            if (equals > 0 && parts[i][..equals].Trim().ToLowerInvariant() is "password" or "pwd" or "private_key_pwd")
            {
                parts[i] = parts[i][..(equals + 1)] + "•••";
            }
        }

        return string.Join(';', parts);
    }
}
