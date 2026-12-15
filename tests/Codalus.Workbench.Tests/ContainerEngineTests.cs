using System.Diagnostics;
using Codalus.Data.Protocol;
using Codalus.Platform;
using Codalus.Platform.Credentials;
using Codalus.Rpc;
using Codalus.Workbench.Data;
using Codalus.Workbench.Secrets;

namespace Codalus.Workbench.Tests;

/// <summary>
/// A database server in a throwaway container (docker, or podman's docker command), removed afterwards. Without a
/// container runtime, or when the image can't run here (SQL Server needs 2 GB of memory), the test is skipped with the
/// reason; in CI it fails instead.
/// </summary>
internal sealed class ContainerDatabase : IAsyncDisposable
{
    private readonly string _id;

    private ContainerDatabase(string id, int port)
    {
        _id = id;
        Port = port;
    }

    public int Port { get; }

    public static async Task<ContainerDatabase> StartAsync(string image, int containerPort, string[] environment, string[]? command = null)
    {
        if (Run("version", "--format", "{{.Server.Version}}") is not (0, _))
        {
            Skip("No container runtime (docker or podman) is available");
        }

        if (await PullAsync(image) is { } pullError)
        {
            Skip($"The image {image} couldn't be pulled: {pullError}");
        }

        var name = "codalus-test-" + Guid.NewGuid().ToString("N")[..12];
        var arguments = new List<string> { "run", "-d", "--rm", "--name", name, "-p", $"127.0.0.1::{containerPort}" };
        foreach (var variable in environment)
        {
            arguments.AddRange(["-e", variable]);
        }

        arguments.Add(image);
        arguments.AddRange(command ?? []);
        var (code, output) = Run([.. arguments], timeoutSeconds: 600);
        if (code != 0)
        {
            Run("rm", "-f", "-v", name); // a run that timed out (pulling) may still start it
            Skip($"The container {image} didn't start: {output.Trim()}");
        }

        var id = name; // not the printed id: a docker shim may print more than the id
        var (portCode, mapping) = Run("port", id, $"{containerPort}/tcp");
        var port = 0;
        if (portCode != 0 || !int.TryParse(mapping.Trim().Split('\n')[0].Split(':')[^1], out port))
        {
            Run("rm", "-f", "-v", id);
            Skip($"The container {image} has no port mapping: {mapping.Trim()}");
        }

        return new ContainerDatabase(id, port);
    }

    /// <summary>
    /// Pulls <paramref name="image"/> unless it's here already: null once it is, else what the last attempt said. A
    /// download, so a network error mid-pull is tried again, as <c>curl --retry</c> in <c>eng/</c>, up to three times:
    /// the runner's pull of SQL Server's image from mcr.microsoft.com was reset mid-download twice (runs 43498568208
    /// and 49610969092, docs/ci-flakes.md) before any of the test's code ran. Any other error is the first attempt's.
    /// </summary>
    private static async Task<string?> PullAsync(string image)
    {
        if (Run("image", "inspect", "--format", "{{.Id}}", image) is (0, _))
        {
            return null;
        }

        string? error = null;
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var (code, output) = Run(["pull", "--quiet", image], timeoutSeconds: 600);
            if (code == 0)
            {
                return null;
            }

            error = $"attempt {attempt}: {output.Trim()}";
            if (!IsNetworkError(output))
            {
                return error;
            }

            await Task.Delay(TimeSpan.FromSeconds(5 * attempt));
        }

        return error;
    }

    /// <summary>Whether a pull's output is a network failure that another attempt may not meet (a reset, a timeout, a dropped TLS session, a registry's 5xx).</summary>
    internal static bool IsNetworkError(string output) => s_networkErrors.Any(text => output.Contains(text, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] s_networkErrors =
        ["connection reset", "i/o timeout", "TLS handshake timeout", "unexpected EOF", "connection refused", "timed out", "net/http", "503 Service Unavailable", "502 Bad Gateway", "500 Internal Server Error", "504 Gateway Timeout"];

    /// <summary>Waits until the server answers, or skips (with the container's log) after <paramref name="seconds"/>.</summary>
    public async Task WaitAsync(DataService data, string engine, string connectionString, int seconds = 180)
    {
        var watch = Stopwatch.StartNew();
        string? error = null;
        while (watch.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            var test = await data.TestAsync(engine, connectionString, CancellationToken.None);
            if (test.Succeeded)
            {
                return;
            }

            error = test.Error;
            if (Run("inspect", "-f", "{{.State.Running}}", _id) is not (0, var running) || running.Trim() != "true")
            {
                break;
            }

            await Task.Delay(2000);
        }

        var log = Run("logs", "--tail", "15", _id).Output;
        await DisposeAsync();
        Skip($"The {engine} container never accepted connections ({error}). Its log: {log.Trim()}");
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Skip(string reason)
    {
        // CI runs Linux containers on its Linux runner only (M27's plan); the Windows runner's Docker runs Windows
        // containers, and the macOS runner has no engine.
        if (Environment.GetEnvironmentVariable("CI") == "true" && OperatingSystem.IsLinux())
        {
            Assert.Fail(reason);
        }

        Assert.Skip(reason);
        throw new InvalidOperationException(reason);
    }

    private static (int Code, string Output) Run(params string[] arguments) => Run(arguments, 60);

    private static (int Code, string Output) Run(string[] arguments, int timeoutSeconds)
    {
        var start = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(timeoutSeconds)))
            {
                ProcessTree.Kill(process);
                return (-1, "timed out");
            }

            // podman's docker shim notes on stderr that it emulates docker: not output to parse.
            var notes = string.Join('\n', stderr.Result.Split('\n').Where(l => !l.StartsWith("Emulate Docker CLI using podman", StringComparison.Ordinal)));
            return (process.ExitCode, stdout.Result + notes);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    public ValueTask DisposeAsync()
    {
        // -v: the anonymous volumes the database images declare (their data folders) go with the container.
        Run("rm", "-f", "-v", _id);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// The data host against real servers in containers (M27b, ADR 0037): PostgreSQL, MySQL, MariaDB and SQL Server, each
/// with its schema, table edits, messages, plans and cancellation. Skipped where no container runtime can run them.
/// </summary>
public sealed class ContainerEngineTests : IAsyncLifetime
{
    private const string Password = "Codalus-Test-1";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codalus-engines-" + Guid.NewGuid().ToString("N"));
    private DataService _data = null!;

    private static CancellationToken Timeout(int seconds = 120) =>
        CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token).Token;

    [Theory]
    [InlineData("docker: failed to copy: read tcp 10.1.0.137:52504->150.171.69.10:443: read: connection reset by peer", true)]
    [InlineData("Error response from daemon: Get \"https://mcr.microsoft.com/v2/\": net/http: TLS handshake timeout", true)]
    [InlineData("Error response from daemon: received unexpected HTTP status: 503 Service Unavailable", true)]
    [InlineData("Error response from daemon: manifest for mcr.microsoft.com/mssql/server:9999 not found: manifest unknown", false)]
    [InlineData("Error response from daemon: pull access denied for contoso/db, repository does not exist", false)]
    public void An_image_pull_is_tried_again_only_after_a_network_error(string output, bool network) =>
        Assert.Equal(network, ContainerDatabase.IsNetworkError(output));

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _data = new DataService(() => ProcessLaunchInfo.FromPath(DataHostTests.HostPath), _root, new SecretStorage(new InMemoryCredentialStore(), "Codalus IDE (tests)"));
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _data.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task PostgreSql()
    {
        await using var server = await ContainerDatabase.StartAsync("docker.io/library/postgres:17-alpine", 5432, [$"POSTGRES_PASSWORD={Password}", "POSTGRES_DB=shop"]);
        var connectionString = $"Host=127.0.0.1;Port={server.Port};Database=shop;Username=postgres;Password={Password}";
        await server.WaitAsync(_data, DataEngines.PostgreSql, connectionString);
        await ExerciseAsync(DataEngines.PostgreSql, connectionString, """
            CREATE TABLE categories (id integer PRIMARY KEY, name text NOT NULL);
            CREATE TABLE products (id integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY, name varchar(100) NOT NULL, category_id integer NOT NULL REFERENCES categories (id), price numeric(10,2));
            CREATE UNIQUE INDEX ix_products_name ON products (name);
            CREATE VIEW cheap AS SELECT name FROM products WHERE price < 10;
            CREATE FUNCTION product_count() RETURNS bigint LANGUAGE sql AS 'SELECT count(*) FROM products';
            INSERT INTO categories VALUES (1, 'Tea'), (2, 'Coffee');
            INSERT INTO products (name, category_id, price) VALUES ('Chai', 1, 18), ('Earl Grey', 1, 9.5), ('Espresso', 2, 3);
            """,
            schema: "public",
            notice: "DO $$ BEGIN RAISE NOTICE 'hello from postgres'; END $$;",
            noticeText: "hello from postgres",
            slow: "SELECT pg_sleep(60)",
            insertId: false);
    }

    [Fact]
    public async Task MySql()
    {
        await using var server = await ContainerDatabase.StartAsync("docker.io/library/mysql:8.4", 3306, [$"MYSQL_ROOT_PASSWORD={Password}", "MYSQL_DATABASE=shop"]);
        var connectionString = $"Server=127.0.0.1;Port={server.Port};Database=shop;User ID=root;Password={Password};AllowPublicKeyRetrieval=true;SslMode=None";
        await server.WaitAsync(_data, DataEngines.MySql, connectionString);
        await ExerciseMySqlAsync(connectionString);
    }

    [Fact]
    public async Task MariaDb()
    {
        await using var server = await ContainerDatabase.StartAsync("docker.io/library/mariadb:11", 3306, [$"MARIADB_ROOT_PASSWORD={Password}", "MARIADB_DATABASE=shop"]);
        var connectionString = $"Server=127.0.0.1;Port={server.Port};Database=shop;User ID=root;Password={Password};SslMode=None";
        await server.WaitAsync(_data, DataEngines.MySql, connectionString);
        await ExerciseMySqlAsync(connectionString);
    }

    [Fact]
    public async Task DuckDb()
    {
        // In this process like SQLite, so it runs everywhere, with no container.
        var file = Path.Combine(_root, "shop.duckdb");
        await ExerciseAsync(DataEngines.DuckDb, $"Data Source={file}", """
            CREATE SEQUENCE product_ids START 1;
            CREATE TABLE categories (id INTEGER PRIMARY KEY, name VARCHAR NOT NULL);
            CREATE TABLE products (id INTEGER PRIMARY KEY DEFAULT nextval('product_ids'), name VARCHAR(100) NOT NULL, category_id INTEGER NOT NULL REFERENCES categories (id), price DECIMAL(10,2));
            CREATE UNIQUE INDEX ix_products_name ON products (name);
            CREATE VIEW cheap AS SELECT name FROM products WHERE price < 10;
            CREATE MACRO product_count() AS (SELECT count(*) FROM products);
            INSERT INTO categories VALUES (1, 'Tea'), (2, 'Coffee');
            INSERT INTO products (name, category_id, price) VALUES ('Chai', 1, 18), ('Earl Grey', 1, 9.5), ('Espresso', 2, 3);
            """,
            schema: "main",
            notice: "SELECT * FROM no_such_table",
            noticeText: null,
            slow: "SELECT count(*) FROM range(1000000000000) a, range(10) b WHERE a.range % 7 = b.range",
            insertId: false,
            new Abilities(Sizes: false));
    }

    [Fact]
    public async Task ClickHouse()
    {
        await using var server = await ContainerDatabase.StartAsync("docker.io/clickhouse/clickhouse-server:25.8-alpine", 8123, ["CLICKHOUSE_DB=shop", "CLICKHOUSE_USER=codalus", $"CLICKHOUSE_PASSWORD={Password}", "CLICKHOUSE_DEFAULT_ACCESS_MANAGEMENT=1"]);
        var connectionString = $"Host=127.0.0.1;Port={server.Port};Database=shop;Username=codalus;Password={Password}";
        await server.WaitAsync(_data, DataEngines.ClickHouse, connectionString);
        await ExerciseAsync(DataEngines.ClickHouse, connectionString, """
            CREATE TABLE categories (id UInt32, name String) ENGINE = MergeTree ORDER BY id;
            CREATE TABLE products (id UInt32, name String, category_id UInt32, price Nullable(Decimal(10, 2)), INDEX ix_products_name name TYPE bloom_filter GRANULARITY 1) ENGINE = MergeTree ORDER BY id;
            CREATE VIEW cheap AS SELECT name FROM products WHERE price < 10;
            CREATE FUNCTION product_count AS () -> 3;
            INSERT INTO categories VALUES (1, 'Tea'), (2, 'Coffee');
            INSERT INTO products VALUES (1, 'Chai', 1, 18), (2, 'Earl Grey', 1, 9.5), (3, 'Espresso', 2, 3);
            """,
            schema: null,
            notice: "SELECT * FROM no_such_table",
            noticeText: null,
            slow: "SELECT sleepEachRow(1) FROM numbers(60) SETTINGS max_block_size = 1",
            insertId: false,
            new Abilities(Identity: false, ForeignKeys: false, Indexes: false, Edits: false, ActualPlan: false, Sizes: false));
    }

    [Fact]
    public async Task Redshift_catalog_on_PostgreSql()
    {
        // Redshift has no image: its engine's catalog queries are PostgreSQL 8.0's, so they run on PostgreSQL too. A real
        // Redshift cluster is checked by hand at the checkpoint (D62).
        await using var server = await ContainerDatabase.StartAsync("docker.io/library/postgres:17-alpine", 5432, [$"POSTGRES_PASSWORD={Password}", "POSTGRES_DB=shop"]);
        var connectionString = $"Host=127.0.0.1;Port={server.Port};Database=shop;Username=postgres;Password={Password}";
        await server.WaitAsync(_data, DataEngines.Redshift, connectionString);
        await ExerciseAsync(DataEngines.Redshift, connectionString, """
            CREATE TABLE categories (id integer PRIMARY KEY, name text NOT NULL);
            CREATE TABLE products (id serial PRIMARY KEY, name varchar(100) NOT NULL, category_id integer NOT NULL REFERENCES categories (id), price numeric(10,2));
            CREATE VIEW cheap AS SELECT name FROM products WHERE price < 10;
            CREATE FUNCTION product_count() RETURNS bigint LANGUAGE sql AS 'SELECT count(*) FROM products';
            INSERT INTO categories VALUES (1, 'Tea'), (2, 'Coffee');
            INSERT INTO products (name, category_id, price) VALUES ('Chai', 1, 18), ('Earl Grey', 1, 9.5), ('Espresso', 2, 3);
            """,
            schema: "public",
            notice: "DO $$ BEGIN RAISE NOTICE 'hello from redshift'; END $$;",
            noticeText: "hello from redshift",
            slow: "SELECT pg_sleep(60)",
            insertId: false,
            new Abilities(Indexes: false, ActualPlan: false));
    }

    [Fact]
    public async Task Cassandra()
    {
        // User-defined functions are off by default: on, so the explorer's functions have one to list.
        await using var server = await ContainerDatabase.StartAsync("docker.io/library/cassandra:5.0", 9042, ["MAX_HEAP_SIZE=512M", "HEAP_NEWSIZE=128M", "CASSANDRA_NUM_TOKENS=1"],
            ["bash", "-c", "sed -i 's/^user_defined_functions_enabled: false/user_defined_functions_enabled: true/' /etc/cassandra/cassandra.yaml && exec docker-entrypoint.sh cassandra -f"]);
        var connectionString = $"Contact Points=127.0.0.1;Port={server.Port}";
        await server.WaitAsync(_data, DataEngines.Cassandra, connectionString, seconds: 240);
        await _data.SaveAsync(new DataConnection("setup", "setup", DataEngines.Cassandra, connectionString), null, Timeout());
        var created = await _data.ExecuteAsync(new ExecuteParams("setup", "CREATE KEYSPACE shop WITH replication = {'class': 'SimpleStrategy', 'replication_factor': 1}"), Timeout());
        Assert.DoesNotContain(created.Messages, m => m.Kind == "error");
        await ExerciseAsync(DataEngines.Cassandra, connectionString + ";Keyspace=shop", """
            CREATE TABLE categories (id int PRIMARY KEY, name text);
            CREATE TABLE products (id int PRIMARY KEY, name text, category_id int, price decimal);
            CREATE INDEX ix_products_name ON products (name);
            CREATE FUNCTION product_count (x int) RETURNS NULL ON NULL INPUT RETURNS int LANGUAGE java AS 'return x;';
            INSERT INTO categories (id, name) VALUES (1, 'Tea');
            INSERT INTO categories (id, name) VALUES (2, 'Coffee');
            INSERT INTO products (id, name, category_id, price) VALUES (1, 'Chai', 1, 18);
            INSERT INTO products (id, name, category_id, price) VALUES (2, 'Earl Grey', 1, 9.5);
            INSERT INTO products (id, name, category_id, price) VALUES (3, 'Espresso', 2, 3);
            """,
            schema: "shop",
            notice: "SELECT * FROM no_such_table",
            noticeText: null,
            // No sleep in CQL: a scan of a table the cancel comes long before the end of (the driver can't cancel a
            // request, so the host stops waiting for it).
            slow: "SELECT * FROM system_schema.columns WHERE type = 'none' ALLOW FILTERING; " + string.Concat(Enumerable.Repeat("SELECT * FROM system_schema.columns WHERE type = 'none' ALLOW FILTERING; ", 2000)),
            insertId: false,
            new Abilities(Identity: false, ForeignKeys: false, UniqueIndexes: false, ActualPlan: false, Plans: false, Sorted: false, Views: false, Sizes: false, NotNull: false, DeclaredOrder: false, Ping: "SELECT count(*) FROM system.local"));
    }

    [Fact]
    public async Task MongoDb()
    {
        // One server: no transactions, so a commit shows its statements first and applies them one by one (D62).
        await using var server = await ContainerDatabase.StartAsync("docker.io/library/mongo:8.0", 27017, []);
        var connectionString = $"mongodb://127.0.0.1:{server.Port}/shop";
        await server.WaitAsync(_data, DataEngines.MongoDb, connectionString);
        await _data.SaveAsync(new DataConnection("db", "db", DataEngines.MongoDb, connectionString), null, Timeout());
        var created = await _data.ExecuteAsync(new ExecuteParams("db", """
            db.categories.insertMany([{ _id: 1, name: "Tea" }, { _id: 2, name: "Coffee" }])
            db.products.insertMany([
              { _id: 1, name: "Chai", category_id: 1, price: 18, tags: ["spiced"] },
              { _id: 2, name: "Earl Grey", category_id: 1, price: 9.5 },
              { _id: 3, name: "Espresso", category_id: 2, price: 3, origin: { country: "IT" } }])
            db.products.createIndex({ name: 1 }, { unique: true })
            db.createCollection("cheap", { viewOn: "products", pipeline: [{ $match: { price: { $lt: 10 } } }] })
            """), Timeout());
        Assert.DoesNotContain(created.Messages, m => m.Kind == "error");

        // The explorer: collections with their sampled fields, _id as the key, indexes, and views.
        var info = await _data.SchemaAsync("db", null, refresh: true, Timeout());
        var products = info.Objects.Single(o => o is { Name: "products", Kind: DbObjectKinds.Table });
        Assert.Equal(["_id", "name", "category_id", "price", "tags", "origin"], products.Columns.Select(c => c.Name));
        Assert.True(products.Columns[0].IsKey);
        Assert.Equal("mixed", products.Columns.Single(c => c.Name == "price").Type);
        Assert.Contains(products.Indexes, i => i is { IsUnique: true, Columns: ["name"] });
        Assert.Contains(info.Objects, o => o is { Name: "cheap", Kind: DbObjectKinds.View });
        Assert.Contains("shop", (await _data.DatabasesAsync("db", Timeout())).Databases);

        // A page: its documents' fields as columns, each document as JSON beside it, and a filter in the shell's JSON.
        var table = new DbTableRef(null, "products");
        var page = await _data.ReadAsync(new ReadParams("db", null, table, 1, 2, OrderBy: "_id"), Timeout());
        Assert.Equal(["_id"], page.KeyColumns);
        Assert.Equal(["2", "3"], page.Rows.Select(r => r[0]!));
        Assert.Equal(2, page.Documents!.Length);
        Assert.Contains("\"IT\"", page.Documents[1], StringComparison.Ordinal);
        Assert.Contains(page.Columns, c => c.Name == "origin");
        var cheap = await _data.ReadAsync(new ReadParams("db", null, table, 0, 10, Filter: "{ price: { $lt: 10 } }"), Timeout());
        Assert.Equal(2, cheap.Rows.Length);
        Assert.Equal(2, (await _data.CountAsync(new CountParams("db", null, table, "{ price: { $lt: 10 } }"), Timeout())).Count);

        // Edits: a cell keeps its field's type (a fraction in a whole number's field makes it a double), a document
        // edited as JSON replaces it, and the statements are shown first.
        RowChange[] changes =
        [
            new RowChange(RowChangeKinds.Update, new() { ["_id"] = "1" }, new() { ["price"] = "19.25", ["name"] = "Masala Chai" }),
            new RowChange(RowChangeKinds.Insert, Values: new() { ["_id"] = "4", ["name"] = "Sencha", ["category_id"] = "1", ["price"] = null }),
            new RowChange(RowChangeKinds.Update, new() { ["_id"] = "3" }, Document: """{ _id: 3, name: "Ristretto", category_id: 2, price: NumberDecimal("2.50") }"""),
            new RowChange(RowChangeKinds.Delete, new() { ["_id"] = "2" }),
        ];
        var preview = await _data.CommitPreviewAsync(new CommitParams("db", null, table, changes), Timeout());
        Assert.False(preview.Transactional);
        Assert.Equal(4, preview.Statements.Length);
        Assert.Contains("updateOne({ \"_id\" : 1 }, { \"$set\" : { \"price\" : 19.25, \"name\" : \"Masala Chai\" } })", preview.Statements[0], StringComparison.Ordinal);
        Assert.Contains("insertOne(", preview.Statements[1], StringComparison.Ordinal);
        Assert.Contains("replaceOne(", preview.Statements[2], StringComparison.Ordinal);
        Assert.Contains("deleteOne(", preview.Statements[3], StringComparison.Ordinal);
        Assert.Equal(4, (await _data.CommitAsync(new CommitParams("db", null, table, changes), Timeout())).Affected);

        var stored = await _data.ExecuteAsync(new ExecuteParams("db", "db.products.find({}, { _id: 1, name: 1, price: 1, category_id: 1 }).sort({ _id: 1 })"), Timeout());
        var rows = stored.ResultSets[0].Rows;
        Assert.Equal(["1", "3", "4"], rows.Select(r => r[0]!));
        Assert.Equal("19.25", rows[0][Array.FindIndex(stored.ResultSets[0].Columns, c => c.Name == "price")]);
        Assert.Equal("Ristretto", rows[1][Array.FindIndex(stored.ResultSets[0].Columns, c => c.Name == "name")]);
        var types = await _data.ExecuteAsync(new ExecuteParams("db", """db.products.aggregate([{ $sort: { _id: 1 } }, { $project: { p: { $type: "$price" }, c: { $type: "$category_id" } } }])"""), Timeout());
        Assert.Equal(["double", "decimal", "null"], types.ResultSets[0].Rows.Select(r => r[1]!));
        Assert.Equal("int", types.ResultSets[0].Rows[2][2]);

        // A document that can't be written is the server's error, in the messages.
        var duplicate = await _data.ExecuteAsync(new ExecuteParams("db", """db.products.insertOne({ _id: 9, name: "Sencha" })""", Session: "s"), Timeout());
        Assert.Contains(duplicate.Messages, m => m.Kind == "error" && m.Text.Contains("duplicate key", StringComparison.OrdinalIgnoreCase));
        var refused = await _data.ExecuteAsync(new ExecuteParams("db", "products.find()", Session: "s"), Timeout());
        Assert.Contains(refused.Messages, m => m.Kind == "error" && m.Text.Contains("JavaScript", StringComparison.Ordinal));

        // Plans: the winning plan, and the documents each stage returned.
        var query = """db.products.find({ name: "Sencha" })""";
        var estimated = await _data.ExecuteAsync(new ExecuteParams("db", query, Session: "s", Plan: PlanKinds.Estimated), Timeout());
        // MongoDB 8 finds a document by a unique key's value in one stage of its own (EXPRESS_IXSCAN).
        Assert.Contains(Flatten(estimated.Plan!.Roots), n => n.Operation.EndsWith("IXSCAN", StringComparison.Ordinal) && n.Detail!.Contains("name_1", StringComparison.Ordinal));
        var actual = await _data.ExecuteAsync(new ExecuteParams("db", query, Session: "s", Plan: PlanKinds.Actual), Timeout());
        Assert.True(actual.Plan!.Actual);
        Assert.Contains(Flatten(actual.Plan.Roots), n => n.ActualRows == 1);
        Assert.Contains("executionStats", actual.Plan.Raw, StringComparison.Ordinal);

        // Cancel a slow query in the server ($where runs its JavaScript there, a minute a document).
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var watch = Stopwatch.StartNew();
        var run = _data.ExecuteAsync(new ExecuteParams("db", """db.products.find({ $where: "sleep(60000) || true" })""", Session: "slow"), cancellation.Token);
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"Cancel took {watch.Elapsed}.");
        Assert.Equal("1", (await _data.ExecuteAsync(new ExecuteParams("db", "db.runCommand({ ping: 1 })"), Timeout())).ResultSets[0].Rows[0][0]);

        // Export and import: JSON documents, and CSV rows read back as the shell's JSON where they are JSON.
        var csv = Path.Combine(_root, "mongo.csv");
        Assert.Equal(3, (await _data.ExportAsync(new ExportParams("db", null, "csv", csv, table), Timeout())).Rows);
        var copy = new DbTableRef(null, "copy");
        Assert.Equal(3, (await _data.ImportAsync(new ImportParams("db", null, copy, "csv", csv), Timeout())).Rows);
        Assert.Equal(3, (await _data.CountAsync(new CountParams("db", null, copy), Timeout())).Count);
        var json = Path.Combine(_root, "mongo.json");
        Assert.Equal(3, (await _data.ExportAsync(new ExportParams("db", null, "json", json, table), Timeout())).Rows);
        Assert.Contains("\"$numberDecimal\"", File.ReadAllText(json), StringComparison.Ordinal);
        var again = new DbTableRef(null, "again");
        Assert.Equal(3, (await _data.ImportAsync(new ImportParams("db", null, again, "json", json), Timeout())).Rows);
        var kept = await _data.ExecuteAsync(new ExecuteParams("db", """db.again.aggregate([{ $match: { _id: 3 } }, { $project: { p: { $type: "$price" } } }])"""), Timeout());
        Assert.Equal("decimal", kept.ResultSets[0].Rows[0][1]);
    }

    [Fact]
    public async Task MongoDb_replica_set_commits_in_a_transaction()
    {
        await using var server = await ContainerDatabase.StartAsync("docker.io/library/mongo:8.0", 27017, [], ["--replSet", "rs0", "--bind_ip_all"]);
        var connectionString = $"mongodb://127.0.0.1:{server.Port}/shop?directConnection=true";
        await server.WaitAsync(_data, DataEngines.MongoDb, connectionString);
        await _data.SaveAsync(new DataConnection("db", "db", DataEngines.MongoDb, connectionString), null, Timeout());
        var initiated = await _data.ExecuteAsync(new ExecuteParams("db", """db.adminCommand({ replSetInitiate: { _id: "rs0", members: [{ _id: 0, host: "localhost:27017" }] } })"""), Timeout());
        Assert.DoesNotContain(initiated.Messages, m => m.Kind == "error");
        var watch = Stopwatch.StartNew();
        while ((await _data.ExecuteAsync(new ExecuteParams("db", "db.runCommand({ hello: 1 })"), Timeout())) is var hello
               && hello.ResultSets[0].Rows[0][Array.FindIndex(hello.ResultSets[0].Columns, c => c.Name == "isWritablePrimary")] != "true")
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), "The replica set never elected its primary.");
            await Task.Delay(500, TestContext.Current.CancellationToken);
        }

        await _data.ExecuteAsync(new ExecuteParams("db", """db.products.insertMany([{ _id: 1, name: "Chai", price: 18 }, { _id: 2, name: "Earl Grey", price: 9.5 }])"""), Timeout());
        var table = new DbTableRef(null, "products");
        RowChange[] changes =
        [
            new RowChange(RowChangeKinds.Update, new() { ["_id"] = "1" }, new() { ["price"] = "20" }),
            new RowChange(RowChangeKinds.Insert, Values: new() { ["_id"] = "2", ["name"] = "Again" }),
        ];

        // In a transaction: nothing to confirm first, and a change that fails takes the others back with it.
        Assert.True((await _data.CommitPreviewAsync(new CommitParams("db", null, table, changes), Timeout())).Transactional);
        await Assert.ThrowsAnyAsync<Exception>(() => _data.CommitAsync(new CommitParams("db", null, table, changes), Timeout()));
        var after = await _data.ExecuteAsync(new ExecuteParams("db", "db.products.findOne({ _id: 1 })"), Timeout());
        Assert.Equal("18", after.ResultSets[0].Rows[0][Array.FindIndex(after.ResultSets[0].Columns, c => c.Name == "price")]);

        Assert.Equal(1, (await _data.CommitAsync(new CommitParams("db", null, table, [changes[0]]), Timeout())).Affected);
        Assert.Equal(1, (await _data.CountAsync(new CountParams("db", null, table, "{ price: 20 }"), Timeout())).Count);
    }

    [Fact]
    public async Task Redis()
    {
        await using var server = await ContainerDatabase.StartAsync("docker.io/library/redis:7.4-alpine", 6379, [], ["redis-server", "--requirepass", Password]);
        var connectionString = $"Host=127.0.0.1;Port={server.Port};User=default;Password={Password}";
        await server.WaitAsync(_data, DataEngines.Redis, connectionString);
        await _data.SaveAsync(new DataConnection("db", "db", DataEngines.Redis, connectionString), null, Timeout());
        Assert.DoesNotContain(Password, _data.Find("db")!.ConnectionString, StringComparison.Ordinal);
        var created = await _data.ExecuteAsync(new ExecuteParams("db", """
            # a key of each type
            SET greeting "hello world"
            HSET user:1 name Ada lang en
            RPUSH queue a b c
            SADD tags red blue
            ZADD scores 1 ann 2 bob
            XADD events * kind login
            SET temp x EX 100
            """), Timeout());
        Assert.DoesNotContain(created.Messages, m => m.Kind == "error");

        // The databases, with their keys.
        var databases = await _data.DatabasesAsync("db", Timeout());
        Assert.Equal(16, databases.Databases.Length);
        Assert.Equal("db0", databases.Databases[0]);
        Assert.Equal(7, databases.Counts![0]);

        // Keys a page at a time, with their types and times to live.
        var users = await _data.KeysAsync(new KeysParams("db", null, "user:*", "0"), Timeout());
        var all = new List<KeyInfo>(users.Keys);
        Assert.Contains(all, k => k is { Key: "user:1", Type: KeyTypes.Hash, Ttl: null });
        all.Clear();
        var cursor = "0";
        do
        {
            var page = await _data.KeysAsync(new KeysParams("db", null, "*", cursor, Count: 2), Timeout());
            all.AddRange(page.Keys);
            cursor = page.Cursor;
        }
        while (cursor != "0");
        Assert.Equal(["events", "greeting", "queue", "scores", "tags", "temp", "user:1"], all.Select(k => k.Key).Distinct().Order(StringComparer.Ordinal));
        Assert.InRange(all.First(k => k.Key == "temp").Ttl!.Value, 90, 100);

        // Values by type.
        async Task<KeyValueResult> Value(string key) => await _data.KeyValueAsync(new KeyValueParams("db", null, key), Timeout());
        Assert.Equal("hello world", (await Value("greeting")).Text);
        Assert.Equal([("lang", "en"), ("name", "Ada")], (await Value("user:1")).Entries!.Select(e => (e.Field, e.Value)));
        Assert.Equal(["a", "b", "c"], (await Value("queue")).Entries!.Select(e => e.Value));
        Assert.Equal([("ann", 1.0), ("bob", 2.0)], (await Value("scores")).Entries!.Select(e => (e.Value, e.Score!.Value)));
        var events = await Value("events");
        Assert.True(events.ReadOnly);
        Assert.Equal("{\"kind\": \"login\"}", Assert.Single(events.Entries!).Value);
        Assert.Null((await Value("nothing")).Type);

        // Edits: shown first as the commands they are, then sent in one MULTI/EXEC.
        KeyEdit[] edits =
        [
            new(KeyEditKinds.SetField, "user:1", Field: "name", Value: "Ada Lovelace"),
            new(KeyEditKinds.RemoveIndex, "queue", Index: 1, Value: "b"),
            new(KeyEditKinds.AddMember, "scores", Value: "cat", Score: 3),
            new(KeyEditKinds.RemoveMember, "tags", Value: "red", Type: KeyTypes.Set),
            new(KeyEditKinds.SetString, "greeting", Value: "hi"),
            new(KeyEditKinds.Expire, "greeting", Ttl: 60),
            new(KeyEditKinds.Rename, "temp", NewKey: "temp2"),
            new(KeyEditKinds.Create, "new:1", Field: "f", Value: "v", Type: KeyTypes.Hash),
        ];
        var preview = await _data.KeyCommitPreviewAsync(new KeyCommitParams("db", null, edits), Timeout());
        Assert.Equal("HSET user:1 name \"Ada Lovelace\"", preview.Commands[0]);
        Assert.StartsWith("LSET queue 1 __codalus_removed__", preview.Commands[1], StringComparison.Ordinal);
        Assert.StartsWith("LREM queue 1 __codalus_removed__", preview.Commands[2], StringComparison.Ordinal);
        Assert.Equal("SET greeting hi KEEPTTL", preview.Commands[5]);
        Assert.Equal(8, (await _data.KeyCommitAsync(new KeyCommitParams("db", null, edits), Timeout())).Applied);
        Assert.Equal("Ada Lovelace", (await Value("user:1")).Entries!.Single(e => e.Field == "name").Value);
        Assert.Equal(["a", "c"], (await Value("queue")).Entries!.Select(e => e.Value));
        Assert.Equal(["ann", "bob", "cat"], (await Value("scores")).Entries!.Select(e => e.Value));
        Assert.Equal(["blue"], (await Value("tags")).Entries!.Select(e => e.Value));
        var greeting = await Value("greeting");
        Assert.Equal("hi", greeting.Text);
        Assert.InRange(greeting.Ttl!.Value, 50, 60);
        Assert.Null((await Value("temp")).Type);
        Assert.Equal("x", (await Value("temp2")).Text);
        Assert.Equal(KeyTypes.Hash, (await Value("new:1")).Type);

        // A command that fails doesn't take back the others (Redis has no rollback): the error says which.
        KeyEdit[] partly = [new(KeyEditKinds.SetIndex, "queue", Index: 99, Value: "z"), new(KeyEditKinds.Append, "queue", Value: "d")];
        var failed = await Assert.ThrowsAsync<JsonRpcRemoteException>(() => _data.KeyCommitAsync(new KeyCommitParams("db", null, partly), Timeout()));
        Assert.Contains("LSET queue 99 z", failed.Message, StringComparison.Ordinal);
        Assert.Equal(["a", "c", "d"], (await Value("queue")).Entries!.Select(e => e.Value));

        // The query editor: a command a line, replies as rows.
        var hash = await _data.ExecuteAsync(new ExecuteParams("db", "HGETALL user:1", Session: "s"), Timeout());
        Assert.Equal(["field", "value"], hash.ResultSets[0].Columns.Select(c => c.Name));
        Assert.Contains(hash.ResultSets[0].Rows, r => r[0] == "name" && r[1] == "Ada Lovelace");
        var scan = await _data.ExecuteAsync(new ExecuteParams("db", "SCAN 0 MATCH user:* COUNT 100", Session: "s"), Timeout());
        Assert.Equal(["value", "next cursor"], scan.ResultSets[0].Columns.Select(c => c.Name));
        Assert.Null((await _data.ExecuteAsync(new ExecuteParams("db", "GET nothing", Session: "s"), Timeout())).ResultSets[0].Rows[0][0]);
        var wrong = await _data.ExecuteAsync(new ExecuteParams("db", "LPUSH greeting x", Session: "s"), Timeout());
        Assert.Contains(wrong.Messages, m => m.Kind == "error" && m.Text.Contains("WRONGTYPE", StringComparison.Ordinal));
        var select = await _data.ExecuteAsync(new ExecuteParams("db", "SELECT 2", Session: "s"), Timeout());
        Assert.Contains(select.Messages, m => m.Kind == "error" && m.Text.Contains("toolbar", StringComparison.Ordinal));
        var other = await _data.ExecuteAsync(new ExecuteParams("db", "DBSIZE", Database: "db3", Session: "s3"), Timeout());
        Assert.Equal("0", other.ResultSets[0].Rows[0][0]);

        // A blocking command, cancelled: its connection ends, and the next command connects again.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var watch = Stopwatch.StartNew();
        var run = _data.ExecuteAsync(new ExecuteParams("db", "BLPOP nothing 60", Session: "slow"), cancellation.Token);
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"Cancel took {watch.Elapsed}.");
        Assert.Equal("PONG", (await _data.ExecuteAsync(new ExecuteParams("db", "PING", Session: "slow"), Timeout())).ResultSets[0].Rows[0][0]);
    }

    private Task ExerciseMySqlAsync(string connectionString) => ExerciseAsync(DataEngines.MySql, connectionString, """
        CREATE TABLE categories (id int PRIMARY KEY, name varchar(50) NOT NULL);
        CREATE TABLE products (id int AUTO_INCREMENT PRIMARY KEY, name varchar(100) NOT NULL, category_id int NOT NULL, price decimal(10,2), UNIQUE KEY ix_products_name (name), CONSTRAINT fk_category FOREIGN KEY (category_id) REFERENCES categories (id));
        CREATE VIEW cheap AS SELECT name FROM products WHERE price < 10;
        CREATE FUNCTION product_count() RETURNS int READS SQL DATA RETURN (SELECT count(*) FROM products);
        INSERT INTO categories VALUES (1, 'Tea'), (2, 'Coffee');
        INSERT INTO products (name, category_id, price) VALUES ('Chai', 1, 18), ('Earl Grey', 1, 9.5), ('Espresso', 2, 3);
        """,
        schema: null,
        notice: "SELECT * FROM no_such_table",
        noticeText: null,
        slow: "SELECT SLEEP(60)",
        insertId: false);

    [Fact]
    public async Task SqlServer()
    {
        await using var server = await ContainerDatabase.StartAsync("mcr.microsoft.com/mssql/server:2022-latest", 1433, ["ACCEPT_EULA=Y", $"MSSQL_SA_PASSWORD={Password}", "MSSQL_PID=Developer"]);
        var master = $"Server=127.0.0.1,{server.Port};User ID=sa;Password={Password};TrustServerCertificate=true";
        await server.WaitAsync(_data, DataEngines.SqlServer, master, seconds: 240);
        await _data.SaveAsync(new DataConnection("master", "master", DataEngines.SqlServer, master), null, Timeout());
        await _data.ExecuteAsync(new ExecuteParams("master", "CREATE DATABASE shop"), Timeout());
        await ExerciseAsync(DataEngines.SqlServer, master + ";Database=shop", """
            CREATE TABLE dbo.categories (id int PRIMARY KEY, name nvarchar(50) NOT NULL);
            CREATE TABLE dbo.products (id int IDENTITY PRIMARY KEY, name nvarchar(100) NOT NULL, category_id int NOT NULL REFERENCES dbo.categories (id), price decimal(10,2));
            CREATE UNIQUE INDEX ix_products_name ON dbo.products (name);
            GO
            CREATE VIEW dbo.cheap AS SELECT name FROM dbo.products WHERE price < 10;
            GO
            CREATE FUNCTION dbo.product_count() RETURNS int AS BEGIN RETURN (SELECT count(*) FROM dbo.products) END;
            GO
            INSERT INTO dbo.categories VALUES (1, 'Tea'), (2, 'Coffee');
            INSERT INTO dbo.products (name, category_id, price) VALUES ('Chai', 1, 18), ('Earl Grey', 1, 9.5), ('Espresso', 2, 3);
            """,
            schema: "dbo",
            notice: "PRINT 'hello from sql server'",
            noticeText: "hello from sql server",
            // A minute of short waits, not one WAITFOR of a minute: SQL Server may end a WAITFOR before its time (it
            // ends WAITFOR threads when it runs short of workers), and one that ended early would leave nothing to cancel.
            slow: "DECLARE @waits int = 0; WHILE @waits < 600 BEGIN WAITFOR DELAY '00:00:00.100'; SET @waits += 1; END",
            insertId: false);

        // Databases of the server.
        var databases = await _data.DatabasesAsync("master", Timeout());
        Assert.Contains("shop", databases.Databases);
    }

    /// <summary>What an engine has of the checks <see cref="ExerciseAsync"/> makes.</summary>
    /// <param name="Sizes">Types carry their sizes (DuckDB drops VARCHAR's).</param>
    /// <param name="NotNull">NOT NULL is kept.</param>
    /// <param name="UniqueIndexes">Indexes can be unique (Cassandra's secondary indexes can't).</param>
    /// <param name="DeclaredOrder">Columns come in the order they were declared (Cassandra's: the key's, then by name).</param>
    /// <param name="Ping">A query that returns 1, after a cancel.</param>
    private sealed record Abilities(bool Identity = true, bool ForeignKeys = true, bool Indexes = true, bool UniqueIndexes = true, bool Edits = true, bool ActualPlan = true, bool Plans = true, bool Functions = true, bool Sorted = true, bool Views = true, bool Sizes = true, bool NotNull = true, bool DeclaredOrder = true, string Ping = "SELECT 1");

    /// <summary>The same checks on every engine.</summary>
    private async Task ExerciseAsync(string engine, string connectionString, string setup, string? schema, string notice, string? noticeText, string slow, bool insertId, Abilities? abilities = null)
    {
        _ = insertId;
        var can = abilities ?? new Abilities();
        await _data.SaveAsync(new DataConnection("db", engine, engine, connectionString), null, Timeout());
        var created = await _data.ExecuteAsync(new ExecuteParams("db", setup), Timeout());
        Assert.DoesNotContain(created.Messages, m => m.Kind == "error");

        var info = await _data.SchemaAsync("db", null, refresh: true, Timeout());
        var products = info.Objects.Single(o => o.Name == "products" && o.Kind == DbObjectKinds.Table);
        Assert.Equal(schema, products.Schema);
        string[] declared = ["id", "name", "category_id", "price"];
        var order = can.DeclaredOrder ? declared : ["id", "category_id", "name", "price"];
        Assert.Equal(order, products.Columns.Select(c => c.Name));
        Assert.True(products.Columns[0].IsKey);
        if (can.Identity)
        {
            Assert.True(products.Columns[0].IsIdentity);
        }

        var name = products.Columns.Single(c => c.Name == "name");
        if (can.NotNull)
        {
            Assert.False(name.Nullable);
        }
        if (can.Sizes)
        {
            Assert.Contains("100", name.Type, StringComparison.Ordinal);
        }
        if (can.ForeignKeys)
        {
            var foreign = Assert.Single(products.Keys, k => k.Kind == "foreign");
            Assert.Equal("categories", foreign.ReferencedTable);
            Assert.Equal(["id"], foreign.ReferencedColumns!);
        }

        if (can.Indexes)
        {
            Assert.Contains(products.Indexes, i => i.IsUnique == can.UniqueIndexes && i.Columns is ["name"]);
        }

        if (can.Views)
        {
            Assert.Contains(info.Objects, o => o is { Name: "cheap", Kind: DbObjectKinds.View });
        }

        if (can.Functions)
        {
            Assert.Contains(info.Objects, o => o is { Name: "product_count", Kind: DbObjectKinds.Function });
        }

        // A page, an edit and a count.
        var table = new DbTableRef(schema, "products");
        var page = await _data.ReadAsync(new ReadParams("db", null, table, 1, 2), Timeout());
        Assert.Equal(["id"], page.KeyColumns);
        Assert.Equal(2, page.Rows.Length);
        if (can.Sorted)
        {
            Assert.Equal(["Earl Grey", "Espresso"], page.Rows.Select(r => r[1]!));
        }

        if (can.Edits)
        {
            var inserted = new Dictionary<string, string?> { ["name"] = "Sencha", ["category_id"] = "1", ["price"] = null };
            if (!can.Identity)
            {
                inserted["id"] = "4";
            }

            RowChange[] changes =
            [
                new RowChange(RowChangeKinds.Update, new() { ["id"] = "1" }, new() { ["price"] = "19.25", ["name"] = "Masala Chai" }),
                new RowChange(RowChangeKinds.Insert, Values: inserted),
            ];

            // What a commit without a transaction shows first (D62): the statements, as they'll run.
            var preview = await _data.CommitPreviewAsync(new CommitParams("db", null, table, changes), Timeout());
            Assert.Equal(DatabaseEngines.Transactional(engine), preview.Transactional);
            Assert.Equal(2, preview.Statements.Length);
            Assert.Contains("'Masala Chai'", preview.Statements[0], StringComparison.Ordinal);
            Assert.Contains("'Sencha'", preview.Statements[1], StringComparison.Ordinal);
            if (!preview.Transactional)
            {
                Assert.EndsWith("IF EXISTS", preview.Statements[0], StringComparison.Ordinal);
                Assert.EndsWith("IF NOT EXISTS", preview.Statements[1], StringComparison.Ordinal);
            }

            await _data.CommitAsync(new CommitParams("db", null, table, changes), Timeout());
            var after = await _data.ReadAsync(new ReadParams("db", null, table, 0, 10), Timeout());
            int Column(string column) => Array.FindIndex(after.Columns, c => c.Name == column);
            Assert.Contains(after.Rows, r => r[Column("name")] == "Masala Chai" && r[Column("price")] == "19.25");
            Assert.Contains(after.Rows, r => r[Column("name")] == "Sencha" && r[Column("price")] is null);
            Assert.Equal(4, (await _data.CountAsync(new CountParams("db", null, table), Timeout())).Count);
        }
        else
        {
            Assert.True(page.ReadOnly);
            Assert.NotNull(page.ReadOnlyReason);
            Assert.Equal(3, (await _data.CountAsync(new CountParams("db", null, table), Timeout())).Count);
        }

        // Messages: the engine's notices, or its error.
        var messages = await _data.ExecuteAsync(new ExecuteParams("db", notice, Session: "s"), Timeout());
        Assert.Contains(messages.Messages, m => noticeText is null ? m.Kind is "error" or "warning" or "info" : m.Text.Contains(noticeText, StringComparison.Ordinal));

        // Plans: estimated and actual.
        var query = $"SELECT p.name FROM {(schema is null ? string.Empty : schema + ".")}products p JOIN {(schema is null ? string.Empty : schema + ".")}categories c ON c.id = p.category_id WHERE c.name = 'Tea'";
        if (can.Plans)
        {
            var estimated = await _data.ExecuteAsync(new ExecuteParams("db", query, Session: "s", Plan: PlanKinds.Estimated), Timeout());
            Assert.NotNull(estimated.Plan);
            Assert.NotEmpty(estimated.Plan!.Roots);
            Assert.NotEmpty(estimated.Plan.Raw);
        }

        if (can.ActualPlan)
        {
            var actual = await _data.ExecuteAsync(new ExecuteParams("db", query, Session: "s", Plan: PlanKinds.Actual), Timeout());
            Assert.True(actual.Plan!.Actual);
            Assert.Contains(Flatten(actual.Plan.Roots), n => n.ActualRows is not null || n.EstimatedRows is not null);
        }

        // Cancel a slow statement in the server.
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var watch = Stopwatch.StartNew();
        var run = _data.ExecuteAsync(new ExecuteParams("db", slow, Session: "slow"), cancellation.Token);
        await Task.Delay(1000, TestContext.Current.CancellationToken);
        await cancellation.CancelAsync();
        try
        {
            var ended = await run;
            Assert.Fail($"The slow statement ended by itself {watch.Elapsed.TotalMilliseconds:0} ms after it was sent ({ended.ElapsedMilliseconds:0} ms in the host) instead of being cancelled; its messages: {string.Join(" | ", ended.Messages.Select(m => m.Kind + ": " + m.Text))}");
        }
        catch (OperationCanceledException)
        {
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"Cancel took {watch.Elapsed}.");
        Assert.Equal("1", (await _data.ExecuteAsync(new ExecuteParams("db", can.Ping), Timeout())).ResultSets[0].Rows[0][0]);

        // Export.
        var csv = Path.Combine(_root, engine + ".csv");
        Assert.Equal(can.Edits ? 4 : 3, (await _data.ExportAsync(new ExportParams("db", null, "csv", csv, table), Timeout())).Rows);
        Assert.StartsWith(string.Join(',', order), File.ReadAllLines(csv)[0], StringComparison.Ordinal);

        // Import, into a table whose key doesn't refuse the same rows again (ClickHouse's orders them): an engine without
        // transactions inserts them one by one.
        if (!can.Edits)
        {
            Assert.Equal(3, (await _data.ImportAsync(new ImportParams("db", null, table, "csv", csv), Timeout())).Rows);
            Assert.Equal(6, (await _data.CountAsync(new CountParams("db", null, table, null), Timeout())).Count);
        }
    }

    private static IEnumerable<PlanNode> Flatten(IEnumerable<PlanNode> nodes) => nodes.SelectMany(n => Flatten(n.Children).Prepend(n));
}
