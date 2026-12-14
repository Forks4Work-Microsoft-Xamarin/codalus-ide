using System.Net.Sockets;
using Codalus.Rpc;

namespace Codalus.Debugging;

/// <summary>
/// The IDE's end of the in-app debugger's DAP (ADR 0117): a TCP connection to the app on the device, used as a debug
/// adapter's process (<see cref="DebugAdapterStartInfo.Launcher"/>), so the session is the same as with any adapter.
/// The app serves only once it runs, after its build and install, so <see cref="ConnectAsync"/> tries until it answers.
/// </summary>
public sealed class InAppConnection : IHostProcess, IProcessLauncher
{
    private readonly Stream _stream;
    private readonly IDisposable _owner;
    private readonly TaskCompletionSource<int?> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private InAppConnection(Stream stream, IDisposable owner)
    {
        _stream = stream;
        _owner = owner;
    }

    /// <summary>
    /// Connects to <paramref name="port"/> at the address <paramref name="address"/> gives (asked again on each try: a
    /// device's tunnel comes up with the install), every <paramref name="interval"/>, until it answers. Throws
    /// <see cref="OperationCanceledException"/> when <paramref name="cancellationToken"/> is cancelled (the run ended,
    /// the session was stopped), and <see cref="TimeoutException"/> after <paramref name="limit"/>.
    /// </summary>
    public static Task<InAppConnection> ConnectAsync(Func<CancellationToken, Task<string?>> address, int port, TimeSpan interval, TimeSpan limit, CancellationToken cancellationToken) =>
        ConnectAsync(
            async ct =>
            {
                if (await address(ct).ConfigureAwait(false) is not { Length: > 0 } host)
                {
                    return (null, "the device has no tunnel address");
                }

                var client = new TcpClient(System.Net.IPAddress.TryParse(host, out var ip) ? ip.AddressFamily : AddressFamily.InterNetworkV6);
                try
                {
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    attempt.CancelAfter(TimeSpan.FromSeconds(5));
                    await client.ConnectAsync(host, port, attempt.Token).ConfigureAwait(false);
                    client.NoDelay = true;
                    return (new InAppConnection(client.GetStream(), client), null);
                }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                {
                    client.Dispose();
                    return (null, ex.Message);
                }
            },
            port,
            interval,
            limit,
            cancellationToken);

    /// <summary>
    /// Connects through <paramref name="open"/> until it gives a stream (M68c: a paired Mac's tunnel to the device,
    /// opened by its server), every <paramref name="interval"/>: each try answers with the stream and what owns it, or
    /// with why it didn't connect.
    /// </summary>
    public static Task<InAppConnection> ConnectAsync(Func<CancellationToken, Task<(Stream Stream, IDisposable Owner)?>> open, Func<Exception, bool> retry, int port, TimeSpan interval, TimeSpan limit, CancellationToken cancellationToken) =>
        ConnectAsync(
            async ct =>
            {
                try
                {
                    return await open(ct).ConfigureAwait(false) is { } opened ? (new InAppConnection(opened.Stream, opened.Owner), null) : (null, "the device has no tunnel address");
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && retry(ex))
                {
                    return (null, ex.Message);
                }
            },
            port,
            interval,
            limit,
            cancellationToken);

    private static async Task<InAppConnection> ConnectAsync(Func<CancellationToken, Task<(InAppConnection? Connection, string? Problem)>> attempt, int port, TimeSpan interval, TimeSpan limit, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        string? last = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (connection, problem) = await attempt(cancellationToken).ConfigureAwait(false);
            if (connection is not null)
            {
                return connection;
            }

            // Stopped: the stop, whatever this try said. A try refused as the wait was stopped escaped as that try's
            // "Connection refused" (Linux CI, the 1.1.0 release run 46218004754).
            cancellationToken.ThrowIfCancellationRequested();
            last = problem;
            if (started.Elapsed >= limit)
            {
                throw new TimeoutException($"The app's debugger didn't answer on port {port} in {limit.TotalMinutes:0} minutes ({last}).");
            }

            await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
        }
    }

    public Stream Output => _stream;

    public Stream Input => _stream;

    public int? Id => null;

    public Task<int?> Exited => _exited.Task;

    public event Action<string>? ErrorLine
    {
        add { }
        remove { }
    }

    public void BeginErrorRead()
    {
    }

    /// <summary>Closes the connection: the app's debugger waits for the next one, or ends with the app.</summary>
    public void Kill()
    {
        _owner.Dispose();
        _exited.TrySetResult(null);
    }

    public ValueTask DisposeAsync()
    {
        Kill();
        return ValueTask.CompletedTask;
    }

    /// <summary>The connection, as the adapter's "process": it is already there.</summary>
    Task<IHostProcess> IProcessLauncher.StartAsync(ProcessLaunchInfo launch, CancellationToken cancellationToken) =>
        Task.FromResult<IHostProcess>(this);

    /// <summary>The adapter's start info for this connection: the Codalus debugger, in the app on <paramref name="device"/>.</summary>
    public DebugAdapterStartInfo Adapter(string device) =>
        new("codalus-in-app-debugger", [], Transport: device) { Launcher = this, IsCodalus = true };
}
