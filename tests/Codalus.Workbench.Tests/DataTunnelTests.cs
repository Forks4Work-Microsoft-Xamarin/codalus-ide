using System.Net;
using System.Net.Sockets;
using System.Text;
using Codalus.Data.Protocol;
using Codalus.Platform.Credentials;
using Codalus.Rpc;
using Codalus.Tests;
using Codalus.Workbench.Data;
using Codalus.Workbench.Secrets;

namespace Codalus.Workbench.Tests;

/// <summary>
/// Database connections through an SSH or Kubernetes tunnel (ADR 0121, #676): the connection string's server read and
/// pointed at the tunnel; the user's ssh and kubectl as stand-in scripts that record their arguments and print what the
/// real tools print when they listen (or fail); and a connection through the real data host reaching a stand-in
/// database, a listener that reads the client's first message. Nothing reaches an SSH host or a cluster.
/// </summary>
public sealed class DataTunnelTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codalus-tunnel-" + Guid.NewGuid().ToString("N"));
    private readonly TcpListener _database = new(IPAddress.Loopback, 0);

    private int DatabasePort => ((IPEndPoint)_database.LocalEndpoint).Port;

    private string Arguments => Path.Combine(_root, "arguments.txt");

    private string Stop => Path.Combine(_root, "stop");

    private static CancellationToken Timeout(int seconds = 60) =>
        CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken, new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token).Token;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _database.Start();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _database.Stop();
        _database.Dispose();
        File.WriteAllText(Stop, string.Empty);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------ connection strings

    [Fact]
    public void A_connection_strings_server_is_read_for_each_engine()
    {
        Assert.Equal(new DatabaseEndpoint("db.internal", 1433), DatabaseEndpoints.Read(DatabaseEngines.SqlServer, "Server=db.internal;Database=Shop;User ID=sa"));
        Assert.Equal(new DatabaseEndpoint("db.internal", 14330), DatabaseEndpoints.Read(DatabaseEngines.SqlServer, "Data Source=tcp:db.internal,14330;Initial Catalog=Shop"));
        Assert.Equal(new DatabaseEndpoint("db.internal", 50123), DatabaseEndpoints.Read(DatabaseEngines.SqlServer, @"Server=db.internal\SQLEXPRESS,50123"));
        Assert.Equal(new DatabaseEndpoint("localhost", 1433), DatabaseEndpoints.Read(DatabaseEngines.SqlServer, "Server=(local);Integrated Security=true"));
        Assert.Contains("SQL Browser", Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.SqlServer, @"Server=db.internal\SQLEXPRESS")).Message, StringComparison.Ordinal);
        Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.SqlServer, @"Server=np:\\db\pipe\sql\query"));
        Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.SqlServer, @"Server=(localdb)\MSSQLLocalDB"));

        Assert.Equal(new DatabaseEndpoint("10.0.4.7", 5432), DatabaseEndpoints.Read(DatabaseEngines.PostgreSql, "Host=10.0.4.7;Database=shop;Username=app"));
        Assert.Equal(new DatabaseEndpoint("db.internal", 5433), DatabaseEndpoints.Read(DatabaseEngines.PostgreSql, "Host=db.internal:5433;Database=shop"));
        Assert.Equal(new DatabaseEndpoint("::1", 6432), DatabaseEndpoints.Read(DatabaseEngines.PostgreSql, "Host=::1;Port=6432"));
        Assert.Equal(new DatabaseEndpoint("localhost", 5432), DatabaseEndpoints.Read(DatabaseEngines.PostgreSql, "Database=shop;Username=app"));
        Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.PostgreSql, "Host=a.internal,b.internal;Database=shop"));
        Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.PostgreSql, "Host=/var/run/postgresql;Database=shop"));
        Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.PostgreSql, "Host=db;Port=lots"));

        Assert.Equal(new DatabaseEndpoint("mysql.internal", 3307), DatabaseEndpoints.Read(DatabaseEngines.MySql, "Server=mysql.internal;Port=3307;Database=shop;User ID=app"));
        Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.MySql, "Server=db;Protocol=Unix"));
        Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.Sqlite, "Data Source=shop.db"));

        Assert.Equal(new DatabaseEndpoint("shop.abc.redshift.amazonaws.com", 5439), DatabaseEndpoints.Read(DatabaseEngines.Redshift, "Host=shop.abc.redshift.amazonaws.com;Database=dev;Username=app"));
        Assert.Equal(new DatabaseEndpoint("ch.internal", 8123), DatabaseEndpoints.Read(DatabaseEngines.ClickHouse, "Host=ch.internal;Database=shop"));
        Assert.Equal(new DatabaseEndpoint("cass.internal", 9142), DatabaseEndpoints.Read(DatabaseEngines.Cassandra, "Contact Points=cass.internal;Port=9142;Keyspace=shop"));
        Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.Cassandra, "Contact Points=a.internal,b.internal"));
        Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.DuckDb, "Data Source=shop.duckdb"));
        Assert.Contains("HTTPS", Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.Snowflake, "Account=contoso-main;User=app")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_connection_string_is_pointed_at_the_tunnel()
    {
        static Dictionary<string, string> Keys(string text) => DatabaseEngines.Parse(text);

        var sql = Keys(DatabaseEndpoints.Through(DatabaseEngines.SqlServer, "Server=tcp:db.internal,1433;Database=Shop;User ID=sa;Encrypt=true", 20123, new DatabaseEndpoint("db.internal", 1433)));
        Assert.Equal("tcp:127.0.0.1,20123", sql["data source"]);
        Assert.False(sql.ContainsKey("server"));
        Assert.Equal("Shop", sql["database"]);
        // The certificate is still checked against the server's own name.
        Assert.Equal("db.internal", sql["hostnameincertificate"]);
        Assert.False(Keys(DatabaseEndpoints.Through(DatabaseEngines.SqlServer, "Server=db.internal;TrustServerCertificate=true", 20123, new DatabaseEndpoint("db.internal", 1433))).ContainsKey("hostnameincertificate"));
        Assert.Equal("sql.example.com", Keys(DatabaseEndpoints.Through(DatabaseEngines.SqlServer, "Server=db.internal;HostNameInCertificate=sql.example.com", 20123, new DatabaseEndpoint("db.internal", 1433)))["hostnameincertificate"]);

        var pg = Keys(DatabaseEndpoints.Through(DatabaseEngines.PostgreSql, "Server=db.internal;Port=5433;Database=shop;Username=app", 20124, new DatabaseEndpoint("db.internal", 5433)));
        Assert.Equal("127.0.0.1", pg["host"]);
        Assert.Equal("20124", pg["port"]);
        Assert.False(pg.ContainsKey("server"));
        Assert.Equal("shop", pg["database"]);

        var my = Keys(DatabaseEndpoints.Through(DatabaseEngines.MySql, "Host=mysql.internal;Database=shop;Uid=app", 20125, new DatabaseEndpoint("mysql.internal", 3306)));
        Assert.Equal("127.0.0.1", my["server"]);
        Assert.Equal("20125", my["port"]);
        Assert.False(my.ContainsKey("host"));

        var cassandra = Keys(DatabaseEndpoints.Through(DatabaseEngines.Cassandra, "Contact Points=cass.internal;Keyspace=shop", 20126, new DatabaseEndpoint("cass.internal", 9042)));
        Assert.Equal("127.0.0.1", cassandra["contact points"]);
        Assert.Equal("20126", cassandra["port"]);
        Assert.Equal("shop", cassandra["keyspace"]);

        // A MongoDB URL's server, its user and options kept, talks to the one server at the tunnel's end.
        Assert.Equal(new DatabaseEndpoint("mongo.internal", 27018), DatabaseEndpoints.Read(DatabaseEngines.MongoDb, "mongodb://app@mongo.internal:27018/shop?authSource=admin"));
        Assert.Equal(new DatabaseEndpoint("mongo.internal", 27017), DatabaseEndpoints.Read(DatabaseEngines.MongoDb, "mongodb://mongo.internal"));
        Assert.Equal("mongodb://app@127.0.0.1:20127/shop?authSource=admin&directConnection=true",
            DatabaseEndpoints.Through(DatabaseEngines.MongoDb, "mongodb://app@mongo.internal:27018/shop?authSource=admin", 20127, new DatabaseEndpoint("mongo.internal", 27018)));
        Assert.Equal("mongodb://127.0.0.1:20127/?directConnection=true", DatabaseEndpoints.Through(DatabaseEngines.MongoDb, "mongodb://mongo.internal", 20127, new DatabaseEndpoint("mongo.internal", 27017)));
        Assert.Contains("DNS", Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.MongoDb, "mongodb+srv://cluster0.example.net/shop")).Message, StringComparison.Ordinal);
        Assert.Throws<DataTunnelException>(() => DatabaseEndpoints.Read(DatabaseEngines.MongoDb, "mongodb://a.internal,b.internal/shop?replicaSet=rs0"));

        // Redis: the form's keywords, or a URL.
        Assert.Equal(new DatabaseEndpoint("cache.internal", 6379), DatabaseEndpoints.Read(DatabaseEngines.Redis, "Host=cache.internal;User=default"));
        var redis = Keys(DatabaseEndpoints.Through(DatabaseEngines.Redis, "Host=cache.internal;Port=6380;Database=2", 20128, new DatabaseEndpoint("cache.internal", 6380)));
        Assert.Equal("127.0.0.1", redis["host"]);
        Assert.Equal("20128", redis["port"]);
        Assert.Equal("2", redis["database"]);
        Assert.Equal("rediss://default@127.0.0.1:20128/2", DatabaseEndpoints.Through(DatabaseEngines.Redis, "rediss://default@cache.internal:6380/2", 20128, new DatabaseEndpoint("cache.internal", 6380)));
    }

    [Fact]
    public void The_ssh_and_kubectl_command_lines()
    {
        var ssh = DataTunnels.SshArguments(new DataTunnel(DataTunnel.Ssh, SshHost: "deploy@bastion.example.com:2222"), new DatabaseEndpoint("db.internal", 5432), 20200);
        Assert.Equal(["-N", "-T", "-n", "-v"], ssh.Take(4));
        Assert.Contains("ExitOnForwardFailure=yes", ssh);
        Assert.Contains("ControlPath=none", ssh);
        Assert.Equal("127.0.0.1:20200:db.internal:5432", ssh[ssh.ToList().IndexOf("-L") + 1]);
        Assert.Equal(["-p", "2222", "deploy@bastion.example.com"], ssh.TakeLast(3));
        // A name from ~/.ssh/config, and an IPv6 database address.
        var alias = DataTunnels.SshArguments(new DataTunnel(DataTunnel.Ssh, SshHost: "prod-bastion"), new DatabaseEndpoint("fd00::7", 5432), 20201);
        Assert.Equal("127.0.0.1:20201:[fd00::7]:5432", alias[alias.ToList().IndexOf("-L") + 1]);
        Assert.Equal("prod-bastion", alias[^1]);
        Assert.DoesNotContain("-p", alias);

        Assert.Equal(["--context", "staging", "--namespace", "shop", "port-forward", "--address", "127.0.0.1", "svc/postgres", ":5432"],
            DataTunnels.KubectlArguments(new DataTunnel(DataTunnel.Kubernetes, Context: "staging", Namespace: "shop", Resource: "svc/postgres"), 5432));
        Assert.Equal(["port-forward", "--address", "127.0.0.1", "pod/db-0", ":3306"], DataTunnels.KubectlArguments(new DataTunnel(DataTunnel.Kubernetes, Resource: "pod/db-0"), 3306));

        // A key file of the tunnel's own, offered alone; a fixed local port.
        var keyed = DataTunnels.SshArguments(new DataTunnel(DataTunnel.Ssh, SshHost: "bastion", KeyFile: "~/.ssh/db_ed25519"), new DatabaseEndpoint("localhost", 5432), 15432);
        var i = keyed.ToList().IndexOf("-i");
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh/db_ed25519"), keyed[i + 1]);
        Assert.Equal(["-o", "IdentitiesOnly=yes"], keyed.Skip(i + 2).Take(2));
        Assert.Equal("127.0.0.1:15432:localhost:5432", keyed[keyed.ToList().IndexOf("-L") + 1]);
        Assert.DoesNotContain("-i", ssh);
        Assert.Equal(["port-forward", "--address", "127.0.0.1", "svc/postgres", "15432:5432"],
            DataTunnels.KubectlArguments(new DataTunnel(DataTunnel.Kubernetes, Resource: "svc/postgres", LocalPort: 15432), 5432));
        Assert.Equal("/srv/keys/db", DataTunnels.ExpandHome("/srv/keys/db"));
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), DataTunnels.ExpandHome("~"));
        Assert.Equal("~other/key", DataTunnels.ExpandHome("~other/key"));
        Assert.NotNull(new DataTunnel(DataTunnel.Ssh, SshHost: "bastion", LocalPort: 0).Validate());
        Assert.NotNull(new DataTunnel(DataTunnel.Kubernetes, Resource: "svc/db", LocalPort: 70000).Validate());
        Assert.Null(new DataTunnel(DataTunnel.Ssh, SshHost: "bastion", LocalPort: 15432).Validate());

        Assert.NotNull(new DataTunnel(DataTunnel.Ssh, SshHost: "-oProxyCommand=evil").Validate());
        Assert.NotNull(new DataTunnel(DataTunnel.Kubernetes, Resource: "--kubeconfig=/tmp/x").Validate());
        Assert.NotNull(new DataTunnel(DataTunnel.Kubernetes, Resource: "svc/db", Namespace: "-n x").Validate());
        Assert.Null(new DataTunnel(DataTunnel.Kubernetes, Resource: "svc/db").Validate());
    }

    [Fact]
    public void Services_and_pods_are_read_from_kubectl()
    {
        var targets = DataTunnels.ParseKubernetesTargets(KubectlGetJson);
        Assert.Equal(["svc/kubernetes", "svc/postgres", "pod/postgres-0", "pod/web-6d4cf56db6-x2x7q"], targets.Select(t => t.Resource));
        Assert.Equal([5432], targets.Single(t => t.Resource == "svc/postgres").Ports);
        Assert.Equal("Running", targets.Single(t => t.Resource == "pod/postgres-0").Status);
        Assert.Equal([5432, 9187], targets.Single(t => t.Resource == "pod/postgres-0").Ports);
        // A UDP port isn't forwarded.
        Assert.Equal([8080], targets.Single(t => t.Resource.StartsWith("pod/web", StringComparison.Ordinal)).Ports);
    }

    [Fact]
    public async Task The_cluster_is_listed_through_kubectl()
    {
        File.WriteAllText(Path.Combine(_root, "get.json"), KubectlGetJson);
        await using var tunnels = new DataTunnels { KubectlProgram = StandIn("kubectl", RecordArguments + Print("get.json")) };
        var targets = await tunnels.ListKubernetesTargetsAsync("staging", "shop", Timeout());
        Assert.Contains(targets, t => t.Resource == "svc/postgres");
        Assert.Equal("--context staging --namespace shop get services,pods --output json", File.ReadAllText(Arguments).Trim());
    }

    // ------------------------------------------------------------------ tunnels

    [Fact]
    public async Task A_postgres_connection_goes_through_an_ssh_tunnel()
    {
        await using var data = Data();
        data.Tunnels.SshProgram = StandIn("ssh", RecordArguments + Stderr("debug1: Local forwarding listening on 127.0.0.1 port " + DatabasePort + ".") + WaitForStop);
        data.Tunnels.PickPort = () => DatabasePort;
        var tunnel = new DataTunnel(DataTunnel.Ssh, SshHost: "deploy@bastion.example.com:2222");

        var received = ReceiveAsync();
        var result = await data.TestAsync(DataEngines.PostgreSql, "Host=db.internal;Port=5432;Database=shop;Username=app;Password=secret;SSL Mode=Disable;Timeout=10", Timeout(), tunnel);

        // The data host's driver reached this listener, the tunnel's end, with the connection's database and user.
        var startup = await received.WaitAsync(Timeout());
        Assert.Contains("shop", startup, StringComparison.Ordinal);
        Assert.Contains("app", startup, StringComparison.Ordinal);
        Assert.False(result.Succeeded);
        var arguments = File.ReadAllText(Arguments);
        Assert.Contains("-L 127.0.0.1:" + DatabasePort + ":db.internal:5432", arguments, StringComparison.Ordinal);
        Assert.Contains("-p 2222 deploy@bastion.example.com", arguments, StringComparison.Ordinal);
        // A test's tunnel ends with it.
        await AssertEndedAsync();
    }

    [Fact]
    public async Task A_mysql_connection_goes_through_kubectl_port_forward_and_closes_with_it()
    {
        await using var data = Data();
        data.Tunnels.KubectlProgram = StandIn("kubectl", RecordArguments + Stdout("Forwarding from 127.0.0.1:" + DatabasePort + " -> 3306") + WaitForStop);
        var connection = new DataConnection("shop", "Shop", DataEngines.MySql, "Server=ignored;Database=shop;User ID=app;Password=secret;SslMode=None;Connection Timeout=10",
            Tunnel: new DataTunnel(DataTunnel.Kubernetes, Context: "staging", Namespace: "shop", Resource: "svc/mysql"));
        await data.SaveAsync(connection, null, Timeout());

        // The stand-in database answers nothing and closes: the connection fails, and its tunnel is closed.
        var received = ReceiveAsync(speaksFirst: false);
        await Assert.ThrowsAsync<JsonRpcRemoteException>(() => data.ConnectAsync(connection, Timeout()));
        await received.WaitAsync(Timeout());
        Assert.False(data.Tunnels.IsOpen("shop"));
        Assert.Equal("--context staging --namespace shop port-forward --address 127.0.0.1 svc/mysql :3306", File.ReadAllText(Arguments).Trim());
        await AssertEndedAsync();
        Assert.Contains("kubectl svc/mysql (shop, staging)", data.Find("shop")!.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tunnel_is_reused_and_reports_when_it_ends()
    {
        await using var tunnels = new DataTunnels { KubectlProgram = StandIn("kubectl", RecordArguments + Stdout("Forwarding from 127.0.0.1:" + DatabasePort + " -> 5432") + WaitForStop + Stderr("error: lost connection to pod") + Exit(1)) };
        var closed = new TaskCompletionSource<DataTunnelClosedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        tunnels.Closed += (_, e) => closed.TrySetResult(e);
        var tunnel = new DataTunnel(DataTunnel.Kubernetes, Resource: "svc/postgres");
        var target = new DatabaseEndpoint("localhost", 5432);
        Assert.Equal(DatabasePort, await tunnels.OpenAsync("db", tunnel, target, Timeout()));
        Assert.Equal(DatabasePort, await tunnels.OpenAsync("db", tunnel, target, Timeout()));
        Assert.Single(File.ReadAllLines(Arguments), l => l.Trim().Length > 0);

        File.WriteAllText(Stop, string.Empty);
        var e = await closed.Task.WaitAsync(Timeout());
        Assert.Equal("db", e.Id);
        Assert.Equal("kubectl: error: lost connection to pod", e.Message);
        Assert.False(tunnels.IsOpen("db"));
    }

    [Fact]
    public async Task A_tunnel_that_fails_says_why_and_a_taken_port_is_tried_again()
    {
        await using var tunnels = new DataTunnels
        {
            SshProgram = StandIn("ssh", RecordArguments + Stderr("ssh: Could not resolve hostname nowhere.invalid: Name or service not known") + Exit(255)),
        };
        var error = await Assert.ThrowsAsync<DataTunnelException>(() => tunnels.OpenAsync("db", new DataTunnel(DataTunnel.Ssh, SshHost: "nowhere.invalid"), new DatabaseEndpoint("localhost", 5432), Timeout()));
        Assert.Equal("ssh: Could not resolve hostname nowhere.invalid: Name or service not known", error.Message);
        Assert.False(tunnels.IsOpen("db"));

        // ssh couldn't listen on the port picked (taken since): the next one is tried.
        File.Delete(Arguments);
        var marker = Path.Combine(_root, "tried");
        var ports = new Queue<int>([20311, DatabasePort]);
        tunnels.PickPort = ports.Dequeue;
        tunnels.SshProgram = StandIn("ssh2", RecordArguments + FirstTime(marker,
            Stderr("bind [127.0.0.1]:20311: Address already in use") + Stderr("channel_setup_fwd_listener_tcpip: cannot listen to port: 20311") + Stderr("Could not request local forwarding.") + Exit(255))
            + Stderr("debug1: Local forwarding listening on 127.0.0.1 port " + DatabasePort + ".") + WaitForStop);
        Assert.Equal(DatabasePort, await tunnels.OpenAsync("db", new DataTunnel(DataTunnel.Ssh, SshHost: "bastion"), new DatabaseEndpoint("localhost", 5432), Timeout()));
        Assert.Equal(2, File.ReadAllLines(Arguments).Count(l => l.Contains("-L", StringComparison.Ordinal)));
        await tunnels.CloseAsync("db");
        Assert.False(tunnels.IsOpen("db"));
    }

    [Fact]
    public async Task An_ssh_that_doesnt_say_it_listens_is_ready_once_its_port_answers()
    {
        // Signed in, then nothing more (no "Local forwarding listening" line): the port is tried, and it answers.
        await using var tunnels = new DataTunnels
        {
            SshProgram = StandIn("ssh", RecordArguments + Stderr("Authenticated to bastion ([127.0.0.1]:22) using \"publickey\".") + WaitForStop),
            PickPort = () => DatabasePort,
        };
        Assert.Equal(DatabasePort, await tunnels.OpenAsync("db", new DataTunnel(DataTunnel.Ssh, SshHost: "bastion"), new DatabaseEndpoint("localhost", 5432), Timeout()));
        await tunnels.CloseAsync("db");
        await AssertEndedAsync();
    }

    [Fact]
    public async Task A_fixed_local_port_is_used_as_it_is_and_says_when_it_is_taken()
    {
        await using var tunnels = new DataTunnels
        {
            SshProgram = StandIn("ssh", RecordArguments + Stderr("debug1: Local forwarding listening on 127.0.0.1 port " + DatabasePort + ".") + WaitForStop),
            PickPort = () => throw new InvalidOperationException("A fixed local port isn't picked."),
        };
        var key = Path.Combine(_root, "db_ed25519");
        File.WriteAllText(key, "not a real key");
        Assert.Equal(DatabasePort, await tunnels.OpenAsync("db", new DataTunnel(DataTunnel.Ssh, SshHost: "bastion", KeyFile: key, LocalPort: DatabasePort), new DatabaseEndpoint("localhost", 5432), Timeout()));
        var line = File.ReadAllText(Arguments);
        Assert.Contains("-L 127.0.0.1:" + DatabasePort + ":localhost:5432 -i " + key + " -o IdentitiesOnly=yes", line, StringComparison.Ordinal);
        await tunnels.CloseAsync("db");
        await AssertEndedAsync();

        // A key file that isn't there is named before ssh runs.
        File.Delete(Arguments);
        var missing = Path.Combine(_root, "no-such-key");
        var error = await Assert.ThrowsAsync<DataTunnelException>(() => tunnels.OpenAsync("db", new DataTunnel(DataTunnel.Ssh, SshHost: "bastion", KeyFile: missing), new DatabaseEndpoint("localhost", 5432), Timeout()));
        Assert.Equal($"The SSH key file {missing} doesn't exist.", error.Message);
        Assert.False(File.Exists(Arguments));

        // A fixed port that's taken isn't swapped for another: the user chose it.
        tunnels.SshProgram = StandIn("ssh2", RecordArguments
            + Stderr("bind [127.0.0.1]:15432: Address already in use") + Stderr("channel_setup_fwd_listener_tcpip: cannot listen to port: 15432") + Stderr("Could not request local forwarding.") + Exit(255));
        error = await Assert.ThrowsAsync<DataTunnelException>(() => tunnels.OpenAsync("db", new DataTunnel(DataTunnel.Ssh, SshHost: "bastion", LocalPort: 15432), new DatabaseEndpoint("localhost", 5432), Timeout()));
        Assert.StartsWith("The tunnel couldn't listen on local port 15432: choose another one", error.Message, StringComparison.Ordinal);
        Assert.Single(File.ReadAllLines(Arguments), l => l.Trim().Length > 0);

        tunnels.KubectlProgram = StandIn("kubectl", RecordArguments
            + Stderr("Unable to listen on port 15432: Listeners failed to create with the following errors: [unable to create listener: Error listen tcp4 127.0.0.1:15432: bind: address already in use]")
            + Stderr("error: unable to listen on any of the requested ports: [{15432 5432}]") + Exit(1));
        error = await Assert.ThrowsAsync<DataTunnelException>(() => tunnels.OpenAsync("db", new DataTunnel(DataTunnel.Kubernetes, Resource: "svc/postgres", LocalPort: 15432), new DatabaseEndpoint("localhost", 5432), Timeout()));
        Assert.StartsWith("The tunnel couldn't listen on local port 15432", error.Message, StringComparison.Ordinal);
        Assert.Contains("port-forward --address 127.0.0.1 svc/postgres 15432:5432", File.ReadAllText(Arguments), StringComparison.Ordinal);
        Assert.False(tunnels.IsOpen("db"));
    }

    [Fact]
    public async Task A_missing_tool_is_named()
    {
        await using var tunnels = new DataTunnels { KubectlProgram = Path.Combine(_root, "no-such-kubectl") };
        var error = await Assert.ThrowsAsync<DataTunnelException>(() => tunnels.OpenAsync("db", new DataTunnel(DataTunnel.Kubernetes, Resource: "svc/db"), new DatabaseEndpoint("localhost", 5432), Timeout()));
        Assert.StartsWith("kubectl wasn't found", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_tunnel_is_kept_with_the_connection_without_its_password()
    {
        await using (var data = Data())
        {
            await data.SaveAsync(new DataConnection("shop", "Shop", DataEngines.PostgreSql, "Host=db.internal;Database=shop;Username=app;Password=secret", Tunnel: new DataTunnel(DataTunnel.Ssh, SshHost: "deploy@bastion")), null, Timeout());
        }

        var file = File.ReadAllText(Path.Combine(_root, "data-connections.json"));
        Assert.DoesNotContain("secret", file, StringComparison.Ordinal);
        await using var again = Data();
        Assert.Equal(new DataTunnel(DataTunnel.Ssh, SshHost: "deploy@bastion"), again.Find("shop")!.Tunnel);
        await again.SaveAsync(again.Find("shop")! with { Tunnel = new DataTunnel(DataTunnel.Ssh, SshHost: "deploy@bastion", KeyFile: "~/.ssh/db_ed25519", LocalPort: 15432) }, null, Timeout());
        await using var third = Data();
        Assert.Equal(new DataTunnel(DataTunnel.Ssh, SshHost: "deploy@bastion", KeyFile: "~/.ssh/db_ed25519", LocalPort: 15432), third.Find("shop")!.Tunnel);
    }

    // ------------------------------------------------------------------ helpers

    private DataService Data() =>
        new(() => ProcessLaunchInfo.FromPath(DataHostTests.HostPath), _root, new SecretStorage(new InMemoryCredentialStore(), "Codalus IDE (tests)"));

    /// <summary>
    /// Accepts one connection on the stand-in database, reads the client's startup message when the client
    /// <paramref name="speaksFirst"/> (PostgreSQL; MySQL waits for the server's greeting), and closes it.
    /// </summary>
    private async Task<string> ReceiveAsync(bool speaksFirst = true)
    {
        using var client = await _database.AcceptTcpClientAsync(Timeout());
        if (!speaksFirst)
        {
            return string.Empty;
        }

        var stream = client.GetStream();
        var buffer = new byte[4096];
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), Timeout(15));
            if (n == 0)
            {
                break;
            }

            total += n;
            // A PostgreSQL startup message is length-prefixed: once it is all here, answer by closing.
            if (total >= 4 && total >= ((buffer[0] << 24) | (buffer[1] << 16) | (buffer[2] << 8) | buffer[3]))
            {
                break;
            }
        }

        return Encoding.UTF8.GetString(buffer, 0, total);
    }

    /// <summary>The stand-in tunnel's process ended (it waits for the stop file, which no test writes before this): on Linux and macOS, by its pid.</summary>
    private async Task AssertEndedAsync()
    {
        if (s_windows)
        {
            return;
        }

        var id = int.Parse(File.ReadAllText(Pid).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Running(id))
        {
            Assert.True(DateTime.UtcNow < deadline, $"The tunnel's process {id} still runs.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        static bool Running(int id)
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById(id);
                return !process.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }

    private string Pid => Path.Combine(_root, "pid");

    private static readonly bool s_windows = OperatingSystem.IsWindows();

    private string RecordArguments => s_windows ? $"echo %*>>\"{Arguments}\"\r\n" : $"echo $$ > '{Pid}'\nprintf '%s ' \"$@\" >> '{Arguments}'\necho >> '{Arguments}'\n";

    private string Print(string file) => s_windows ? $"type \"{Path.Combine(_root, file)}\"\r\n" : $"cat '{Path.Combine(_root, file)}'\n";

    private static string Stdout(string line) => s_windows ? $"echo {line.Replace(">", "^>", StringComparison.Ordinal)}\r\n" : $"echo '{line}'\n";

    private static string Stderr(string line) => s_windows ? $"echo {line.Replace(">", "^>", StringComparison.Ordinal)} 1>&2\r\n" : $"echo '{line}' >&2\n";

    private static string Exit(int code) => s_windows ? $"exit /b {code}\r\n" : $"exit {code}\n";

    private string WaitForStop => s_windows
        ? $":wait\r\nif exist \"{Stop}\" goto stopped\r\nping -n 2 127.0.0.1 >nul\r\ngoto wait\r\n:stopped\r\n"
        : $"while [ ! -f '{Stop}' ]; do sleep 0.1; done\n";

    /// <summary>Runs <paramref name="script"/> only the first time (a marker file says it ran).</summary>
    private static string FirstTime(string marker, string script) => s_windows
        ? $"if exist \"{marker}\" goto again\r\necho.>\"{marker}\"\r\n{script}:again\r\n"
        : $"if [ ! -f '{marker}' ]; then\ntouch '{marker}'\n{script}fi\n";

    private string StandIn(string name, string body)
    {
        var path = Path.Combine(_root, s_windows ? name + ".cmd" : name);
        StandInScript.Write(path, s_windows ? "@echo off\r\n" + body : "#!/bin/sh\n" + body);
        return path;
    }

    /// <summary><c>kubectl get services,pods -o json</c>, trimmed to what is read.</summary>
    private const string KubectlGetJson = """
        {
          "apiVersion": "v1",
          "kind": "List",
          "items": [
            { "apiVersion": "v1", "kind": "Service", "metadata": { "name": "postgres", "namespace": "shop" },
              "spec": { "clusterIP": "10.96.12.4", "ports": [ { "name": "postgres", "port": 5432, "protocol": "TCP", "targetPort": 5432 } ], "type": "ClusterIP" } },
            { "apiVersion": "v1", "kind": "Service", "metadata": { "name": "kubernetes", "namespace": "shop" },
              "spec": { "ports": [ { "name": "https", "port": 443, "protocol": "TCP", "targetPort": 6443 } ] } },
            { "apiVersion": "v1", "kind": "Pod", "metadata": { "name": "postgres-0", "namespace": "shop" },
              "spec": { "containers": [ { "name": "postgres", "image": "postgres:17", "ports": [ { "containerPort": 5432, "protocol": "TCP" } ] },
                                        { "name": "exporter", "ports": [ { "containerPort": 9187 } ] } ] },
              "status": { "phase": "Running" } },
            { "apiVersion": "v1", "kind": "Pod", "metadata": { "name": "web-6d4cf56db6-x2x7q", "namespace": "shop" },
              "spec": { "containers": [ { "name": "web", "ports": [ { "containerPort": 8080, "protocol": "TCP" }, { "containerPort": 8125, "protocol": "UDP" } ] } ] },
              "status": { "phase": "Pending" } }
          ]
        }
        """;
}
