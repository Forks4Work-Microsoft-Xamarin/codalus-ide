using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Codalus.Data.Protocol;
using Codalus.Rpc;
using Codalus.Workbench.Secrets;

namespace Codalus.Workbench.Data;

/// <summary>Locates the data host (ADR 0037).</summary>
public static class DataHostLaunch
{
    public const string EnvironmentVariable = "CODALUS_DATAHOST";

    /// <summary>Resolution order: <c>CODALUS_DATAHOST</c> (an apphost or a .dll), then <c>datahost/</c> next to the shell.</summary>
    public static ProcessLaunchInfo? Resolve(params string[] arguments) =>
        HostPath() is { } path ? ProcessLaunchInfo.Host(path, arguments) : null;

    /// <summary>The data host's file (an apphost or a .dll), or null when there's none.</summary>
    public static string? HostPath()
    {
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } fromEnv)
        {
            candidates.Add(fromEnv);
        }

        var exe = OperatingSystem.IsWindows() ? "codalus-datahost.exe" : "codalus-datahost";
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "datahost", exe));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "datahost", "codalus-datahost.dll"));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>DuckDB's engine's file name on this OS.</summary>
    public static string DuckDbFile => OperatingSystem.IsWindows() ? "duckdb.dll" : OperatingSystem.IsMacOS() ? "libduckdb.dylib" : "libduckdb.so";

    /// <summary>The platform of DuckDB's part for this machine (ADR 0130): <c>osx</c> (one universal library), <c>linux-x64</c>, <c>win-arm64</c>.</summary>
    public static string DuckDbPlatform =>
        OperatingSystem.IsMacOS() ? "osx"
        : (OperatingSystem.IsWindows() ? "win-" : "linux-") + (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64");

    /// <summary>
    /// Whether the data host carries DuckDB's engine itself (a source build, or a package built with its parts), so
    /// nothing is downloaded: the file anywhere under the host's folder (<c>runtimes/&lt;rid&gt;/native/</c> in a build).
    /// </summary>
    public static bool CarriesDuckDb() =>
        HostPath() is { } path && Path.GetDirectoryName(path) is { } folder
        && Directory.EnumerateFiles(folder, DuckDbFile, SearchOption.AllDirectories).Any();

    /// <summary>The SQL language server: the same executable with <c>--lsp</c> (ADR 0038).</summary>
    public static ProcessLaunchInfo? ResolveLanguageServer() => Resolve("--lsp");
}

/// <summary>
/// A database connection. The user's own are kept in the state folder without their password (<see cref="SavePassword"/>:
/// it is in the OS credential store); the solution's (<see cref="Source"/> set: an appsettings file, user secrets or an
/// Aspire AppHost) are read from where they are each time and never stored. A user connection can go through a
/// <see cref="Tunnel"/> (SSH or Kubernetes, ADR 0121).
/// </summary>
public sealed record DataConnection(string Id, string Name, string Engine, string ConnectionString, bool SavePassword = false, string? Source = null, string? Project = null, DataTunnel? Tunnel = null)
{
    [JsonIgnore]
    public bool IsDiscovered => Source is not null;

    [JsonIgnore]
    public string Label => Source is null ? Name : $"{Name} ({Source})";

    [JsonIgnore]
    public string Description => DatabaseEngines.DisplayName(Engine) + " · " + ConnectionDiscovery.Mask(ConnectionString) + (Tunnel is { } tunnel ? " · " + tunnel.Display : string.Empty);
}

/// <summary>A query run from a query editor, for the history.</summary>
public sealed record QueryHistoryEntry(DateTimeOffset At, string Connection, string Text, double ElapsedMilliseconds, bool Succeeded, int ResultSets);

/// <summary>The connection needs a password that isn't saved; ask the user and call <see cref="DataService.RememberPassword"/>.</summary>
public sealed class DataPasswordRequiredException(DataConnection connection) : Exception($"Enter the password for {connection.Label}.")
{
    public DataConnection Connection { get; } = connection;
}

/// <summary>
/// The database explorer's model (ADR 0037): the connections, and the data host, started on the first request and
/// supervised (after a crash it restarts and the open connections are registered again). Schemas are cached per
/// connection and database until refreshed. UI-agnostic; events arrive on any thread.
/// </summary>
public sealed class DataService : IAsyncDisposable
{
    public const string SecretsOwner = "codalus.data";
    public const int MaxHistory = 200;

    private static readonly SupervisionPolicy s_policy = new() { MaxRestarts = 5 };
    private static DataJsonContext Json => DataJsonContext.Default;

    private readonly Func<ProcessLaunchInfo?> _launch;
    private readonly string _connectionsFile;
    private readonly string _historyFile;
    private readonly SecretStorage _secrets;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _sessionPasswords = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Engine, string ConnectionString, string? Library)> _connected = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Id, string? Database), SchemaResult> _schemas = new();
    private readonly List<DataConnection> _connections;
    private List<DataConnection> _discovered = [];
    private readonly List<QueryHistoryEntry> _history;
    private SupervisedProcess? _process;

    public DataService(Func<ProcessLaunchInfo?> launch, string stateFolder, SecretStorage secrets)
    {
        _launch = launch;
        _secrets = secrets;
        Tunnels.Log += (_, line) => Log?.Invoke(this, line);
        Tunnels.Closed += (_, e) => _ = OnTunnelClosedAsync(e);
        _connectionsFile = Path.Combine(stateFolder, "data-connections.json");
        _historyFile = Path.Combine(stateFolder, "query-history.json");
        _connections = Load(_connectionsFile, DataStateJsonContext.Default.ListDataConnection) ?? [];
        _history = Load(_historyFile, DataStateJsonContext.Default.ListQueryHistoryEntry) ?? [];
    }

    /// <summary>The connections or their state changed (added, removed, connected, a schema loaded).</summary>
    public event EventHandler? Changed;

    /// <summary>The host restarted after a crash (true) or gave up (false).</summary>
    public event EventHandler<bool>? HostCrashed;

    public event EventHandler<string>? Log;

    /// <summary>A connected connection's tunnel ended by itself; the connection opens a new one when it is next used.</summary>
    public event EventHandler<DataTunnelClosedEventArgs>? TunnelClosed;

    /// <summary>The tunnels of the connections that have one (ADR 0121).</summary>
    public DataTunnels Tunnels { get; } = new();

    public bool IsAvailable => _launch() is not null;

    public int? HostProcessId => _process?.ProcessId;

    /// <summary>The user's connections, then the solution's.</summary>
    public IReadOnlyList<DataConnection> Connections => [.. _connections, .. _discovered];

    public IReadOnlyList<DataConnection> UserConnections => [.. _connections];

    public IReadOnlyList<DataConnection> DiscoveredConnections => [.. _discovered];

    public IReadOnlyList<QueryHistoryEntry> History
    {
        get
        {
            lock (_history)
            {
                return [.. _history];
            }
        }
    }

    public DataConnection? Find(string id) => Connections.FirstOrDefault(c => c.Id == id);

    public bool IsConnected(string id) => _connected.ContainsKey(id);

    public SchemaResult? CachedSchema(string id, string? database = null) => _schemas.GetValueOrDefault((id, database));

    // ------------------------------------------------------------------ the connection list

    /// <summary>The solution's connections (appsettings, user secrets, Aspire), replacing the previous solution's.</summary>
    public void SetDiscovered(IEnumerable<DataConnection> connections)
    {
        _discovered = [.. connections];
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Adds or replaces a user connection. The password is removed from the stored connection string; when
    /// <see cref="DataConnection.SavePassword"/> it goes to the OS credential store, else it is kept for the session.
    /// <paramref name="password"/> null keeps the connection's password, and empty removes it (unless the connection
    /// string has one).
    /// </summary>
    public async Task SaveAsync(DataConnection connection, string? password, CancellationToken cancellationToken)
    {
        var (stripped, embedded) = SplitPassword(connection.ConnectionString);
        password = password is { Length: > 0 } ? password : embedded ?? password;
        if (password is { Length: 0 })
        {
            _sessionPasswords.TryRemove(connection.Id, out _);
            await _secrets.DeleteAsync(SecretsOwner, "connection/" + connection.Id, cancellationToken).ConfigureAwait(false);
        }

        var stored = connection with { ConnectionString = stripped };
        lock (_connections)
        {
            _connections.RemoveAll(c => c.Id == stored.Id);
            _connections.Add(stored);
        }

        if (password is { Length: > 0 })
        {
            _sessionPasswords[stored.Id] = password;
            if (stored.SavePassword)
            {
                await _secrets.StoreAsync(SecretsOwner, "connection/" + stored.Id, password, cancellationToken).ConfigureAwait(false);
            }
        }

        if (!stored.SavePassword)
        {
            await _secrets.DeleteAsync(SecretsOwner, "connection/" + stored.Id, cancellationToken).ConfigureAwait(false);
        }

        SaveConnections();
        await DisconnectAsync(stored.Id).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RemoveAsync(string id, CancellationToken cancellationToken)
    {
        lock (_connections)
        {
            _connections.RemoveAll(c => c.Id == id);
        }

        _sessionPasswords.TryRemove(id, out _);
        await _secrets.DeleteAsync(SecretsOwner, "connection/" + id, cancellationToken).ConfigureAwait(false);
        SaveConnections();
        await DisconnectAsync(id).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A password the user typed, kept for the session only.</summary>
    public void RememberPassword(string id, string password) => _sessionPasswords[id] = password;

    /// <summary>
    /// The password of one of the user's connections that is known without asking: given this session, or saved in the
    /// credential store when the connection saves it; null otherwise.
    /// </summary>
    public async Task<string?> KnownPasswordAsync(string id, CancellationToken cancellationToken) =>
        _sessionPasswords.GetValueOrDefault(id)
        ?? (Find(id) is { IsDiscovered: false, SavePassword: true }
            ? await _secrets.GetAsync(SecretsOwner, "connection/" + id, cancellationToken).ConfigureAwait(false)
            : null);

    /// <summary>
    /// The connection string with its password: the solution's as they are; the user's with the saved or remembered
    /// password. Throws <see cref="DataPasswordRequiredException"/> when one is needed and unknown.
    /// </summary>
    public async Task<string> ConnectionStringAsync(DataConnection connection, CancellationToken cancellationToken)
    {
        if (connection.IsDiscovered || !NeedsPassword(connection))
        {
            return connection.ConnectionString;
        }

        var password = _sessionPasswords.GetValueOrDefault(connection.Id)
                       ?? (connection.SavePassword ? await _secrets.GetAsync(SecretsOwner, "connection/" + connection.Id, cancellationToken).ConfigureAwait(false) : null);
        if (password is null)
        {
            throw new DataPasswordRequiredException(connection);
        }

        _sessionPasswords[connection.Id] = password;
        return WithPassword(connection.ConnectionString, password);
    }

    /// <summary>
    /// Whether the connection authenticates with a password: a user name without integrated security (SQLite and
    /// DuckDB files have none, unless they set one), or Snowflake's key pair whose private key is encrypted (its
    /// passphrase).
    /// </summary>
    public static bool NeedsPassword(DataConnection connection)
    {
        if (DatabaseEngines.IsUrl(connection.ConnectionString))
        {
            // mongodb://user@host, redis://default@host; MongoDB's certificate, AWS and OIDC sign-ins take no password.
            var mechanism = UrlQuery(connection.ConnectionString, "authMechanism");
            return UrlUser(connection.ConnectionString) is { Length: > 0 } && mechanism?.ToUpperInvariant() is not ("MONGODB-X509" or "MONGODB-AWS" or "MONGODB-OIDC");
        }

        var keys = DatabaseEngines.Parse(connection.ConnectionString);
        if (DatabaseEngines.IsFile(connection.Engine))
        {
            return false;
        }

        if (KeyPair(connection.ConnectionString))
        {
            return keys.TryGetValue("private_key_file", out var file) && EncryptedKey(file);
        }

        var integrated = keys.TryGetValue("integrated security", out var i) && i is "true" or "sspi" or "yes" || keys.TryGetValue("trusted_connection", out var t) && t is "true" or "yes";
        var user = keys.ContainsKey("user id") || keys.ContainsKey("uid") || keys.ContainsKey("username") || keys.ContainsKey("user");
        return user && !integrated;
    }

    /// <summary>Snowflake's key pair (<c>Authenticator=snowflake_jwt</c>): its secret is the private key's passphrase.</summary>
    private static bool KeyPair(string connectionString) =>
        DatabaseEngines.Parse(connectionString).TryGetValue("authenticator", out var authenticator) && authenticator.Equals("snowflake_jwt", StringComparison.OrdinalIgnoreCase);

    /// <summary>A PKCS#8 key encrypted with a passphrase (<c>BEGIN ENCRYPTED PRIVATE KEY</c>); a key that can't be read asks for none.</summary>
    private static bool EncryptedKey(string path)
    {
        try
        {
            using var reader = new StreamReader(path);
            return reader.ReadLine()?.Contains("ENCRYPTED", StringComparison.Ordinal) == true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The connection string without its password, and the password; a string without one is returned as it is.</summary>
    public static (string ConnectionString, string? Password) SplitPassword(string connectionString)
    {
        if (DatabaseEngines.IsUrl(connectionString))
        {
            // scheme://user:password@host…: the password comes out of the user's part. Redis's password-only
            // redis://:secret@host keeps its user, Redis's own "default", so the connection still knows it needs one.
            if (UserInfo(connectionString) is not { } info || info.Text.IndexOf(':', StringComparison.Ordinal) is not (>= 0 and var colon))
            {
                return (connectionString, null);
            }

            var user = info.Text[..colon];
            if (user.Length == 0)
            {
                user = "default";
            }

            return (connectionString[..info.Start] + user + connectionString[(info.Start + info.Text.Length)..], Uri.UnescapeDataString(info.Text[(colon + 1)..]));
        }

        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            string? password = null;
            foreach (var key in new[] { "password", "pwd", "private_key_pwd" })
            {
                if (builder.TryGetValue(key, out var value))
                {
                    password = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
                    builder.Remove(key);
                }
            }

            // Rewritten only when a password came out: the builder lower-cases every keyword.
            return password is null ? (connectionString, null) : (builder.ConnectionString, password);
        }
        catch (ArgumentException)
        {
            return (connectionString, null);
        }
    }

    public static string WithPassword(string connectionString, string password)
    {
        if (DatabaseEngines.IsUrl(connectionString))
        {
            var (stripped, _) = SplitPassword(connectionString);
            var info = UserInfo(stripped);
            var at = info?.Start ?? stripped.IndexOf("://", StringComparison.Ordinal) + 3;
            var user = info?.Text ?? "default";
            return stripped[..at] + user + ":" + Uri.EscapeDataString(password) + (info is null ? "@" : string.Empty) + stripped[(at + (info?.Text.Length ?? 0))..];
        }

        var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
        builder[KeyPair(connectionString) ? "Private_Key_Pwd" : "Password"] = password;
        return builder.ConnectionString;
    }

    /// <summary>A URL's user part (<c>user:password</c> in <c>scheme://user:password@host</c>) and where it starts.</summary>
    private static (int Start, string Text)? UserInfo(string url)
    {
        var start = url.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = url.IndexOfAny(['/', '?', '#'], start);
        var authority = end < 0 ? url[start..] : url[start..end];
        var at = authority.LastIndexOf('@');
        return at < 0 ? null : (start, authority[..at]);
    }

    private static string? UrlUser(string url) => UserInfo(url)?.Text.Split(':')[0] is { Length: > 0 } user ? Uri.UnescapeDataString(user) : null;

    private static string? UrlQuery(string url, string name)
    {
        var query = url.IndexOf('?', StringComparison.Ordinal);
        return query < 0 ? null : url[(query + 1)..].Split('&').Select(p => p.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0].Equals(name, StringComparison.OrdinalIgnoreCase)) is { } pair ? Uri.UnescapeDataString(pair[1]) : null;
    }

    private void SaveConnections()
    {
        lock (_connections)
        {
            Store(_connectionsFile, [.. _connections], DataStateJsonContext.Default.ListDataConnection);
        }
    }

    // ------------------------------------------------------------------ connecting

    /// <summary>
    /// The native library an engine needs that the host doesn't carry, as a path, or null where the host has it: DuckDB's
    /// engine, a part packages download on first use (ADR 0119, ADR 0130). The shell asks before it downloads; a declined
    /// download leaves it null, and the host says the engine is missing.
    /// </summary>
    public Func<string, CancellationToken, Task<string?>>? Library { get; set; }

    private async Task<string?> LibraryAsync(string engine, CancellationToken cancellationToken) =>
        DatabaseEngines.NeedsLibrary(engine) && Library is { } library ? await library(engine, cancellationToken).ConfigureAwait(false) : null;

    /// <summary>Opens the connection in the host (testing it); the server's version and the database.</summary>
    public async Task<ConnectResult> ConnectAsync(DataConnection connection, CancellationToken cancellationToken)
    {
        var connectionString = await ConnectionStringAsync(connection, cancellationToken).ConfigureAwait(false);
        var host = await ConnectionToHostAsync(cancellationToken).ConfigureAwait(false);
        if (connection.Tunnel is { } tunnel)
        {
            connectionString = await ThroughTunnelAsync(connection.Id, connection.Engine, connectionString, tunnel, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var native = await LibraryAsync(connection.Engine, cancellationToken).ConfigureAwait(false);
            var result = await host.InvokeAsync(DataMethods.Connect, new ConnectParams(connection.Id, connection.Engine, connectionString, native), Json.ConnectParams, Json.ConnectResult, cancellationToken).ConfigureAwait(false);
            _connected[connection.Id] = (connection.Engine, connectionString, native);
            Changed?.Invoke(this, EventArgs.Empty);
            return result;
        }
        catch when (connection.Tunnel is not null)
        {
            await Tunnels.CloseAsync(connection.Id).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Opens (or reuses) <paramref name="id"/>'s tunnel to the database <paramref name="connectionString"/> names, and
    /// returns the string pointed at the tunnel's end here.
    /// </summary>
    private async Task<string> ThroughTunnelAsync(string id, string engine, string connectionString, DataTunnel tunnel, CancellationToken cancellationToken)
    {
        var target = DatabaseEndpoints.Read(engine, connectionString);
        var port = await Tunnels.OpenAsync(id, tunnel, target, cancellationToken).ConfigureAwait(false);
        return DatabaseEndpoints.Through(engine, connectionString, port, target);
    }

    /// <summary>A tunnel ended by itself: its connection is disconnected, and connects (through a new one) when next used.</summary>
    private async Task OnTunnelClosedAsync(DataTunnelClosedEventArgs e)
    {
        if (e.Id.StartsWith(TestTunnelPrefix, StringComparison.Ordinal))
        {
            return;
        }

        await ForgetAsync(e.Id).ConfigureAwait(false);
        TunnelClosed?.Invoke(this, e);
    }

    public async Task DisconnectAsync(string id)
    {
        await Tunnels.CloseAsync(id).ConfigureAwait(false);
        await ForgetAsync(id).ConfigureAwait(false);
    }

    /// <summary>Drops the connection's schemas and its session in the host.</summary>
    private async Task ForgetAsync(string id)
    {
        foreach (var key in _schemas.Keys.Where(k => k.Id == id).ToList())
        {
            _schemas.TryRemove(key, out _);
        }

        if (_connected.TryRemove(id, out _) && _process is { IsRunning: true } process)
        {
            try
            {
                await process.Connection.InvokeAsync(DataMethods.Disconnect, new ConnectionIdParams(id), Json.ConnectionIdParams, Json.DataEmpty, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonRpcConnectionLostException or JsonRpcRemoteException or ObjectDisposedException)
            {
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Tries a connection string (through a tunnel of its own when <paramref name="tunnel"/> is given, closed afterwards).</summary>
    public async Task<TestResult> TestAsync(string engine, string connectionString, CancellationToken cancellationToken, DataTunnel? tunnel = null)
    {
        var host = await ConnectionToHostAsync(cancellationToken).ConfigureAwait(false);
        var native = await LibraryAsync(engine, cancellationToken).ConfigureAwait(false);
        if (tunnel is null)
        {
            return await host.InvokeAsync(DataMethods.Test, new TestParams(engine, connectionString, native), Json.TestParams, Json.TestResult, cancellationToken).ConfigureAwait(false);
        }

        var id = TestTunnelPrefix + Guid.NewGuid().ToString("N");
        try
        {
            var through = await ThroughTunnelAsync(id, engine, connectionString, tunnel, cancellationToken).ConfigureAwait(false);
            return await host.InvokeAsync(DataMethods.Test, new TestParams(engine, through, native), Json.TestParams, Json.TestResult, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await Tunnels.CloseAsync(id).ConfigureAwait(false);
        }
    }

    private const string TestTunnelPrefix = "test:";

    // ------------------------------------------------------------------ requests

    public Task<DatabasesResult> DatabasesAsync(string id, CancellationToken cancellationToken) =>
        RequestAsync(id, DataMethods.Databases, new ConnectionIdParams(id), Json.ConnectionIdParams, Json.DatabasesResult, cancellationToken);

    /// <summary>A database's objects, cached until <paramref name="refresh"/>.</summary>
    public async Task<SchemaResult> SchemaAsync(string id, string? database, bool refresh, CancellationToken cancellationToken)
    {
        if (!refresh && _schemas.TryGetValue((id, database), out var cached))
        {
            return cached;
        }

        var schema = await RequestAsync(id, DataMethods.Schema, new SchemaParams(id, database), Json.SchemaParams, Json.SchemaResult, cancellationToken).ConfigureAwait(false);
        _schemas[(id, database)] = schema;
        Changed?.Invoke(this, EventArgs.Empty);
        return schema;
    }

    public Task<ReadResult> ReadAsync(ReadParams parameters, CancellationToken cancellationToken) =>
        RequestAsync(parameters.Id, DataMethods.Read, parameters, Json.ReadParams, Json.ReadResult, cancellationToken);

    public Task<CountResult> CountAsync(CountParams parameters, CancellationToken cancellationToken) =>
        RequestAsync(parameters.Id, DataMethods.Count, parameters, Json.CountParams, Json.CountResult, cancellationToken);

    /// <summary>A page of a Redis database's keys that match a pattern (ADR 0131).</summary>
    public Task<KeysResult> KeysAsync(KeysParams parameters, CancellationToken cancellationToken) =>
        RequestAsync(parameters.Id, DataMethods.Keys, parameters, Json.KeysParams, Json.KeysResult, cancellationToken);

    /// <summary>A Redis key's value, by its type.</summary>
    public Task<KeyValueResult> KeyValueAsync(KeyValueParams parameters, CancellationToken cancellationToken) =>
        RequestAsync(parameters.Id, DataMethods.KeyValue, parameters, Json.KeyValueParams, Json.KeyValueResult, cancellationToken);

    /// <summary>Edits to Redis keys, sent in one MULTI/EXEC.</summary>
    public Task<KeyCommitResult> KeyCommitAsync(KeyCommitParams parameters, CancellationToken cancellationToken) =>
        RequestAsync(parameters.Id, DataMethods.KeyCommit, parameters, Json.KeyCommitParams, Json.KeyCommitResult, cancellationToken);

    /// <summary>The commands <see cref="KeyCommitAsync"/> would send.</summary>
    public Task<KeyCommitResult> KeyCommitPreviewAsync(KeyCommitParams parameters, CancellationToken cancellationToken) =>
        RequestAsync(parameters.Id, DataMethods.KeyCommitPreview, parameters, Json.KeyCommitParams, Json.KeyCommitResult, cancellationToken);

    public Task<CommitResult> CommitAsync(CommitParams parameters, CancellationToken cancellationToken) =>
        RequestAsync(parameters.Id, DataMethods.Commit, parameters, Json.CommitParams, Json.CommitResult, cancellationToken);

    /// <summary>The statements a commit would run, values inlined, and whether they run in one transaction (D62).</summary>
    public Task<CommitPreviewResult> CommitPreviewAsync(CommitParams parameters, CancellationToken cancellationToken) =>
        RequestAsync(parameters.Id, DataMethods.CommitPreview, parameters, Json.CommitParams, Json.CommitPreviewResult, cancellationToken);

    public Task<TransferResult> ExportAsync(ExportParams parameters, CancellationToken cancellationToken) =>
        RequestAsync(parameters.Id, DataMethods.Export, parameters, Json.ExportParams, Json.TransferResult, cancellationToken);

    public Task<TransferResult> ImportAsync(ImportParams parameters, CancellationToken cancellationToken) =>
        RequestAsync(parameters.Id, DataMethods.Import, parameters, Json.ImportParams, Json.TransferResult, cancellationToken);

    /// <summary>Runs a query; cancelling the token cancels it in the database. The run goes to the history.</summary>
    public async Task<ExecuteResult> ExecuteAsync(ExecuteParams parameters, CancellationToken cancellationToken)
    {
        var label = Find(parameters.Id)?.Label ?? parameters.Id;
        try
        {
            var result = await RequestAsync(parameters.Id, DataMethods.Execute, parameters, Json.ExecuteParams, Json.ExecuteResult, cancellationToken).ConfigureAwait(false);
            AddHistory(new QueryHistoryEntry(DateTimeOffset.Now, label, parameters.Text, result.ElapsedMilliseconds, !result.Messages.Any(m => m.Kind == "error"), result.ResultSets.Length));
            return result;
        }
        catch (Exception ex) when (ex is JsonRpcRemoteException or OperationCanceledException)
        {
            AddHistory(new QueryHistoryEntry(DateTimeOffset.Now, label, parameters.Text, 0, false, 0));
            throw;
        }
    }

    public async Task CloseSessionAsync(string id, string session)
    {
        if (_process is { IsRunning: true } process && _connected.ContainsKey(id))
        {
            try
            {
                await process.Connection.InvokeAsync(DataMethods.CloseSession, new SessionParams(id, session), Json.SessionParams, Json.DataEmpty, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonRpcConnectionLostException or JsonRpcRemoteException or ObjectDisposedException)
            {
            }
        }
    }

    private void AddHistory(QueryHistoryEntry entry)
    {
        lock (_history)
        {
            _history.Insert(0, entry);
            if (_history.Count > MaxHistory)
            {
                _history.RemoveRange(MaxHistory, _history.Count - MaxHistory);
            }

            Store(_historyFile, [.. _history], DataStateJsonContext.Default.ListQueryHistoryEntry);
        }
    }

    public void ClearHistory()
    {
        lock (_history)
        {
            _history.Clear();
            Store(_historyFile, [], DataStateJsonContext.Default.ListQueryHistoryEntry);
        }
    }

    /// <summary>Sends a request for a connection, connecting it first when it isn't (or when the host restarted).</summary>
    private async Task<TResult> RequestAsync<TParams, TResult>(string id, string method, TParams parameters, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TParams> parametersInfo, System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResult> resultInfo, CancellationToken cancellationToken)
    {
        if (!_connected.ContainsKey(id))
        {
            var connection = Find(id) ?? throw new InvalidOperationException("The connection no longer exists.");
            await ConnectAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        var host = await ConnectionToHostAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await host.InvokeAsync(method, parameters, parametersInfo, resultInfo, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcRemoteException ex) when (ex.Code == DataErrorCodes.UnknownConnection && Find(id) is { } connection)
        {
            await ConnectAsync(connection, cancellationToken).ConfigureAwait(false);
            return await host.InvokeAsync(method, parameters, parametersInfo, resultInfo, cancellationToken).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ the host

    private async Task<JsonRpcConnection> ConnectionToHostAsync(CancellationToken cancellationToken)
    {
        if (_process is { IsRunning: true } running)
        {
            return running.Connection;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_process is null)
            {
                var launch = _launch() ?? throw new InvalidOperationException("The data host (codalus-datahost) was not found.");
                var process = new SupervisedProcess("data host", launch, s_policy) { Initialize = InitializeAsync };
                process.Crashed += (_, e) =>
                {
                    Log?.Invoke(this, $"The data host exited (code {e.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?"}); {(e.WillRestart ? "restarting" : "giving up")}.");
                    if (e is not { DuringStartup: true, IsRestart: false })
                    {
                        // Not a first start that failed (M49): StartAsync's caller reports that one, and it isn't a crash loop.
                        HostCrashed?.Invoke(this, e.WillRestart);
                    }
                };
                process.Log += (_, line) => Log?.Invoke(this, line);
                _process = process;
            }

            await _process.StartAsync(cancellationToken).ConfigureAwait(false);
            return _process.Connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>After every (re)start: the handshake, then the open connections again (their sessions are gone).</summary>
    private async Task InitializeAsync(JsonRpcConnection connection, bool isRestart, CancellationToken cancellationToken)
    {
        await connection.InvokeAsync(DataMethods.Initialize, new DataInitializeParams(Environment.ProcessId, DataMethods.ProtocolVersion), Json.DataInitializeParams, Json.DataInitializeResult, cancellationToken).ConfigureAwait(false);
        if (!isRestart)
        {
            return;
        }

        foreach (var (id, (engine, connectionString, native)) in _connected.ToArray())
        {
            try
            {
                await connection.InvokeAsync(DataMethods.Connect, new ConnectParams(id, engine, connectionString, native), Json.ConnectParams, Json.ConnectResult, cancellationToken).ConfigureAwait(false);
            }
            catch (JsonRpcRemoteException)
            {
                _connected.TryRemove(id, out _);
            }
        }
    }

    // ------------------------------------------------------------------ files

    private static T? Load<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
        where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), info) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Store<T>(string path, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(value, info));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _process, null) is { } process)
        {
            await process.DisposeAsync().ConfigureAwait(false);
        }

        await Tunnels.DisposeAsync().ConfigureAwait(false);

        _gate.Dispose();
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, WriteIndented = true)]
[JsonSerializable(typeof(List<DataConnection>))]
[JsonSerializable(typeof(List<QueryHistoryEntry>))]
internal sealed partial class DataStateJsonContext : JsonSerializerContext;
