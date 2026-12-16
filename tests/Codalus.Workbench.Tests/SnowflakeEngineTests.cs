using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Codalus.Data.Protocol;
using Codalus.Platform;
using Codalus.Platform.Credentials;
using Codalus.Rpc;
using Codalus.Tests;
using Codalus.Workbench.Data;
using Codalus.Workbench.Secrets;

namespace Codalus.Workbench.Tests;

/// <summary>
/// Snowflake has no image to run (D62), so a stand-in answers its REST protocol on loopback: the connector's
/// <c>login-request</c>, <c>query-request</c> (a JSON row set, the shape Snowflake sends for small results), the
/// logout and telemetry. Each query is answered from <see cref="SnowflakeStandIn.Answers"/> by its text; the
/// tests check what the data host sent (the statements, their bound values, the key pair's JWT) and what it made of
/// the rows. A real account is checked by hand at the checkpoint.
/// </summary>
public sealed class SnowflakeEngineTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codalus-snowflake-" + Guid.NewGuid().ToString("N"));
    private DataService _data = null!;

    private static CancellationToken Timeout(int seconds = 60) =>
        CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token).Token;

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
    public async Task Catalog_page_edit_and_plan()
    {
        await using var server = new SnowflakeStandIn();
        server.Answers["SHOW TERSE DATABASES"] = Rows(["created_on", "name", "kind", "database_name", "schema_name"], ["2026-01-01", "SHOP", "STANDARD", null, null], ["2026-01-01", "ARCHIVE", "STANDARD", null, null]);
        server.Answers["FROM information_schema.tables"] = Rows(["TABLE_SCHEMA", "TABLE_NAME", "KIND"], ["PUBLIC", "PRODUCTS", "table"], ["PUBLIC", "CHEAP", "view"], ["PUBLIC", "PRODUCT_COUNT", "function"]);
        server.Answers["FROM information_schema.columns"] = Rows(["TABLE_SCHEMA", "TABLE_NAME", "COLUMN_NAME", "DATA_TYPE", "NULLABLE", "COLUMN_DEFAULT", "IDENTITY", "LENGTH", "PRECISION", "SCALE"],
            ["PUBLIC", "PRODUCTS", "ID", "NUMBER", "0", null, "1", null, "38", "0"],
            ["PUBLIC", "PRODUCTS", "NAME", "TEXT", "0", null, "0", "100", null, null],
            ["PUBLIC", "PRODUCTS", "PRICE", "NUMBER", "1", null, "0", null, "10", "2"],
            ["PUBLIC", "CHEAP", "NAME", "TEXT", "1", null, "0", "100", null, null]);
        server.Answers["SHOW PRIMARY KEYS IN DATABASE"] = Rows(["created_on", "database_name", "schema_name", "table_name", "column_name", "key_sequence", "constraint_name"], ["2026-01-01", "SHOP", "PUBLIC", "PRODUCTS", "ID", "1", "PK_PRODUCTS"]);
        server.Answers["SHOW UNIQUE KEYS IN DATABASE"] = Rows(["created_on", "database_name", "schema_name", "table_name", "column_name", "key_sequence", "constraint_name"], ["2026-01-01", "SHOP", "PUBLIC", "PRODUCTS", "NAME", "1", "UQ_PRODUCTS_NAME"]);
        server.Answers["SHOW IMPORTED KEYS IN DATABASE"] = Rows(["created_on", "pk_database_name", "pk_schema_name", "pk_table_name", "pk_column_name", "fk_database_name", "fk_schema_name", "fk_table_name", "fk_column_name", "key_sequence", "fk_name"]);
        server.Answers["SHOW PRIMARY KEYS IN TABLE"] = Rows(["created_on", "database_name", "schema_name", "table_name", "column_name", "key_sequence", "constraint_name"], ["2026-01-01", "SHOP", "PUBLIC", "PRODUCTS", "ID", "1", "PK_PRODUCTS"]);
        server.Answers["CURRENT_SCHEMA()"] = Rows(["CURRENT_SCHEMA()"], ["PUBLIC"]);
        server.Answers["INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME"] = Rows(["TABLE_TYPE"], ["BASE TABLE"]);
        server.Answers["COUNT(*)"] = Rows(["COUNT(*)"], ["3"]);
        server.Answers["LIMIT 0"] = Rows(["ID", "NAME", "PRICE"]);
        server.Answers["SELECT * FROM \"PUBLIC\".\"PRODUCTS\""] = Rows(["ID", "NAME", "PRICE"], ["2", "Earl Grey", "9.50"], ["3", "Espresso", "3.00"]);
        server.Answers["UPDATE"] = Rows(["number of rows updated", "number of multi-joined rows updated"], ["1", "0"]) with { StatementType = 0x3200 };
        server.Answers["EXPLAIN USING JSON"] = Rows(["content"], [
            """{"GlobalStats":{"partitionsTotal":1,"partitionsAssigned":1,"bytesAssigned":1024},"Operations":[[{"id":0,"operation":"Result","expressions":["PRODUCTS.NAME"]},{"id":1,"parentOperators":[0],"operation":"Filter","expressions":["PRODUCTS.PRICE < 10"]},{"id":2,"parentOperators":[1],"operation":"TableScan","objects":["SHOP.PUBLIC.PRODUCTS"],"expressions":["NAME","PRICE"],"partitionsAssigned":1,"partitionsTotal":1,"bytesAssigned":1024}]]}"""]);

        var connectionString = server.ConnectionString("Password=secret");
        var test = await _data.TestAsync(DataEngines.Snowflake, connectionString, Timeout());
        Assert.True(test.Succeeded, test.Error);
        Assert.Equal("9.1.0", test.ServerVersion);
        var login = server.Logins.Last();
        Assert.Equal("codalus", login["LOGIN_NAME"]?.GetValue<string>());
        Assert.Equal("secret", login["PASSWORD"]?.GetValue<string>());

        await _data.SaveAsync(new DataConnection("db", "Snowflake", DataEngines.Snowflake, connectionString), null, Timeout());
        var databases = await _data.DatabasesAsync("db", Timeout());
        Assert.Equal(["ARCHIVE", "SHOP"], databases.Databases);

        var info = await _data.SchemaAsync("db", null, refresh: true, Timeout());
        var products = info.Objects.Single(o => o is { Name: "PRODUCTS", Kind: DbObjectKinds.Table });
        Assert.Equal("PUBLIC", products.Schema);
        Assert.Equal(["ID", "NAME", "PRICE"], products.Columns.Select(c => c.Name));
        Assert.True(products.Columns[0].IsKey);
        Assert.True(products.Columns[0].IsIdentity);
        Assert.Contains("100", products.Columns[1].Type, StringComparison.Ordinal);
        Assert.False(products.Columns[1].Nullable);
        Assert.Contains(products.Keys, k => k is { Kind: "unique", Columns: ["NAME"] });
        Assert.Contains(info.Objects, o => o is { Name: "CHEAP", Kind: DbObjectKinds.View });
        Assert.Contains(info.Objects, o => o is { Name: "PRODUCT_COUNT", Kind: DbObjectKinds.Function });

        var table = new DbTableRef("PUBLIC", "PRODUCTS");
        var page = await _data.ReadAsync(new ReadParams("db", null, table, 1, 2), Timeout());
        Assert.Equal(["ID"], page.KeyColumns);
        Assert.False(page.ReadOnly);
        Assert.Equal(["Earl Grey", "Espresso"], page.Rows.Select(r => r[1]!));
        Assert.Contains(server.Queries, q => q.Text.Contains("LIMIT 2 OFFSET 1", StringComparison.Ordinal));

        await _data.CommitAsync(new CommitParams("db", null, table,
            [new RowChange(RowChangeKinds.Update, new() { ["ID"] = "2" }, new() { ["PRICE"] = "9.75" })]), Timeout());
        var update = server.Queries.Single(q => q.Text.StartsWith("UPDATE", StringComparison.Ordinal));
        Assert.Equal("""UPDATE "PUBLIC"."PRODUCTS" SET "PRICE" = :1 WHERE "ID" = :2""", update.Text);
        Assert.Equal("9.75|2", string.Join("|", update.Bindings));
        Assert.Contains(server.Queries, q => q.Text == "BEGIN" || q.Text.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(server.Queries, q => q.Text.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase));

        var plan = await _data.ExecuteAsync(new ExecuteParams("db", "SELECT name FROM products WHERE price < 10", Plan: PlanKinds.Estimated), Timeout());
        Assert.NotNull(plan.Plan);
        var root = Assert.Single(plan.Plan!.Roots);
        Assert.Equal("Result", root.Operation);
        Assert.Equal("TableScan", root.Children.Single().Children.Single().Operation);

        // An error from the server is the query's message, with Snowflake's code.
        var failed = await _data.ExecuteAsync(new ExecuteParams("db", "SELECT * FROM no_such_table"), Timeout());
        Assert.Contains(failed.Messages, m => m.Kind == "error" && m.Text.Contains("does not exist", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Key_pair_signs_in_with_a_JWT_made_here()
    {
        await using var server = new SnowflakeStandIn();
        using var rsa = RSA.Create(2048);
        var keyFile = Path.Combine(_root, "rsa_key.p8");
        await File.WriteAllTextAsync(keyFile, rsa.ExportPkcs8PrivateKeyPem(), TestContext.Current.CancellationToken);

        var test = await _data.TestAsync(DataEngines.Snowflake, server.ConnectionString($"Authenticator=snowflake_jwt;Private_Key_File={keyFile}"), Timeout());
        Assert.True(test.Succeeded, test.Error);

        var login = server.Logins.Last();
        Assert.Equal("snowflake_jwt", login["AUTHENTICATOR"]?.GetValue<string>(), ignoreCase: true);
        Assert.Null(login["PASSWORD"]);
        var jwt = login["TOKEN"]!.GetValue<string>().Split('.');
        Assert.Equal(3, jwt.Length);
        var claims = JsonNode.Parse(Encoding.UTF8.GetString(Base64Url(jwt[1])))!;
        Assert.StartsWith("CONTOSO.CODALUS", claims["sub"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), Base64Url(jwt[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), "The JWT isn't signed by the key pair's private key.");
    }

    private static byte[] Base64Url(string text) => Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/').PadRight(text.Length + ((4 - (text.Length % 4)) % 4), '='));

    private static SnowflakeStandIn.Answer Rows(string[] columns, params string?[][] rows) => new(columns, rows);
}

/// <summary>A loopback stand-in for Snowflake's REST API, as the connector uses it.</summary>
internal sealed class SnowflakeStandIn : IAsyncDisposable
{
    private readonly MockHttpServer _server;

    public SnowflakeStandIn() => _server = new MockHttpServer(Handle);

    /// <summary>A query's rows: answered for the first key its text contains.</summary>
    /// <param name="StatementType">Snowflake's statement type: 0x1000 a SELECT, 0x3200 an UPDATE (the connector reads the update count only from DML).</param>
    public sealed record Answer(string[] Columns, string?[][] Rows, int StatementType = 0x1000);

    public sealed record Query(string Text, string?[] Bindings);

    public Dictionary<string, Answer> Answers { get; } = new(StringComparer.Ordinal);

    public List<JsonNode> Logins { get; } = [];

    public List<Query> Queries { get; } = [];

    public string ConnectionString(string authentication)
    {
        var url = new Uri(_server.BaseUrl);
        return $"Account=contoso;Host={url.Host};Port={url.Port};Scheme=http;User=codalus;Db=SHOP;Schema=PUBLIC;Warehouse=WH;{authentication}";
    }

    private MockHttpResponse Handle(MockHttpRequest request)
    {
        var body = Body(request);
        lock (Queries)
        {
            if (request.Path.StartsWith("/session/v1/login-request", StringComparison.Ordinal))
            {
                Logins.Add(JsonNode.Parse(body)!["data"]!);
                return MockHttpResponse.Json("""
                    {"data":{"masterToken":"master","token":"session","validityInSeconds":3600,"masterValidityInSeconds":14400,"displayUserName":"CODALUS","serverVersion":"9.1.0","firstLogin":false,"healthCheckInterval":45,"sessionId":1,
                      "parameters":[{"name":"TIMEZONE","value":"UTC"},{"name":"CLIENT_SESSION_KEEP_ALIVE","value":false}],
                      "sessionInfo":{"databaseName":"SHOP","schemaName":"PUBLIC","warehouseName":"WH","roleName":"SYSADMIN"}},
                     "code":null,"message":null,"success":true}
                    """);
            }

            if (request.Path.StartsWith("/queries/v1/query-request", StringComparison.Ordinal))
            {
                var data = JsonNode.Parse(body)!;
                var text = data["sqlText"]!.GetValue<string>();
                var bindings = data["bindings"] is JsonObject bound
                    ? bound.OrderBy(b => int.Parse(b.Key, System.Globalization.CultureInfo.InvariantCulture)).Select(b => b.Value!["value"]?.GetValue<string>()).ToArray()
                    : [];
                Queries.Add(new Query(text, bindings));
                var answer = Answers.FirstOrDefault(a => text.Contains(a.Key, StringComparison.Ordinal)).Value;
                if (answer is null && (text.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) || text.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase) || text.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase) || text.StartsWith("USE ", StringComparison.OrdinalIgnoreCase)))
                {
                    answer = new Answer(["status"], [["Statement executed successfully."]]);
                }

                if (text.StartsWith("SELECT 1", StringComparison.OrdinalIgnoreCase))
                {
                    answer = new Answer(["1"], [["1"]]);
                }

                return answer is null
                    ? MockHttpResponse.Json($$"""{"data":{"queryId":"q-{{Queries.Count}}","sqlState":"42S02","errorCode":"002003"},"code":"002003","message":"SQL compilation error:\nObject '{{JsonEncodedText.Encode(text)}}' does not exist or not authorized.","success":false}""")
                    : MockHttpResponse.Json(Result(answer));
            }

            // Logout, telemetry, heartbeats.
            return MockHttpResponse.Json("""{"data":null,"code":null,"message":null,"success":true}""");
        }
    }

    private string Result(Answer answer)
    {
        var rowType = new JsonArray([.. answer.Columns.Select(c => (JsonNode)new JsonObject
        {
            ["name"] = c, ["database"] = "SHOP", ["schema"] = "PUBLIC", ["table"] = "", ["type"] = "text", ["nullable"] = true, ["length"] = 16777216, ["byteLength"] = 16777216, ["scale"] = null, ["precision"] = null, ["collation"] = null,
        })]);
        var rows = new JsonArray([.. answer.Rows.Select(r => (JsonNode)new JsonArray([.. r.Select(v => (JsonNode?)(v is null ? null : JsonValue.Create(v)))]))]);
        return new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["parameters"] = new JsonArray(), ["rowtype"] = rowType, ["rowset"] = rows, ["total"] = answer.Rows.Length, ["returned"] = answer.Rows.Length,
                ["queryId"] = "q-" + Queries.Count, ["finalDatabaseName"] = "SHOP", ["finalSchemaName"] = "PUBLIC", ["finalWarehouseName"] = "WH", ["finalRoleName"] = "SYSADMIN",
                ["numberOfBinds"] = 0, ["arrayBindSupported"] = false, ["statementTypeId"] = answer.StatementType, ["version"] = 1, ["sendResultTime"] = 0, ["queryResultFormat"] = "json",
            },
            ["code"] = null, ["message"] = "successfully executed", ["success"] = true,
        }.ToJsonString();
    }

    private static string Body(MockHttpRequest request)
    {
        if (request.Header("Content-Encoding") is { } encoding && encoding.Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            using var gzip = new GZipStream(new MemoryStream(request.RawBody), CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        return request.Body;
    }

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}
