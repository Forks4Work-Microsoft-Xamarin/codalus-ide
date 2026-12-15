using System.Security.Cryptography;
using System.Text;
using Codalus.Platform;
using Codalus.Remote.Protocol;
using Codalus.Rpc;
using Codalus.Workbench.Commands;
using Codalus.Workbench.Localization;
using Codalus.Workbench.Remote;
using Codalus.Workbench.Settings;
using Codalus.Workbench.Setup;

namespace Codalus.Workbench.Mobile;

/// <summary>Connects to a paired machine's <c>codalus-server</c> (the shell's remote session options; tests' local stand-in).</summary>
public delegate Task<RemoteSession> PairedConnector(RemoteTargetSpec spec, IProgress<string>? progress, CancellationToken cancellationToken);

/// <summary>
/// A machine paired for device runs (M68c, "Pair to Mac"): a Mac whose simulators and devices this machine's apps run
/// and are debugged on, or any machine with Android devices, reached over SSH through its <c>codalus-server</c> (M21).
/// Its tools run there one process per operation through the server, with that machine's own paths; its devices are
/// listed with this machine's, tagged with it (<see cref="MobileDevice.Machine"/>).
/// </summary>
public sealed class PairedMachine : IAsyncDisposable
{
    private static readonly RemoteJsonContext Json = RemoteJsonContext.Default;
    private readonly PairedConnector _connect;
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private RemoteSession? _session;
    private IReadOnlyList<MobileDevice> _devices = [];

    internal PairedMachine(RemoteTargetSpec spec, PairedConnector connect)
    {
        Spec = spec;
        _connect = connect;
    }

    public RemoteTargetSpec Spec { get; }

    /// <summary>What the setting keeps and devices carry (<c>ssh:ada@mac</c>).</summary>
    public string Key => Spec.ToString();

    /// <summary>Its name in labels: the SSH target (<c>ada@mac</c>), or the stand-in's.</summary>
    public string Name => Spec.Kind == RemoteTargetSpec.Local ? Spec.Display : Spec.Name;

    /// <summary>The connection while it's up.</summary>
    public RemoteSession? Session => _session is { Connection.IsConnected: true } session ? session : null;

    /// <summary>Why the last connection or listing failed; null when it worked.</summary>
    public string? Problem { get; private set; }

    /// <summary>Its devices as last listed.</summary>
    public IReadOnlyList<MobileDevice> Devices => Volatile.Read(ref _devices);

    /// <summary>Its OS, once connected: <c>macos</c>, <c>linux</c> or <c>windows</c>.</summary>
    public string? Os => _session?.Connection.Server.Os;

    public PlatformKind? Platform => Os switch
    {
        "macos" => PlatformKind.MacOS,
        "linux" => PlatformKind.Linux,
        "windows" => PlatformKind.Windows,
        _ => null,
    };

    /// <summary>Connects (once; again after the link dropped) and returns the session.</summary>
    public async Task<RemoteSession> ConnectAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        await _connecting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Session is { } live)
            {
                return live;
            }

            if (_session is { } dropped)
            {
                _session = null;
                await dropped.DisposeAsync().ConfigureAwait(false);
            }

            try
            {
                _session = await _connect(Spec, progress, cancellationToken).ConfigureAwait(false);
                Problem = null;
                return _session;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Problem = ex.Message;
                throw;
            }
        }
        finally
        {
            _connecting.Release();
        }
    }

    /// <summary>Starts programs there with its own paths (nothing mapped: the paths given are that machine's).</summary>
    public IProcessLauncher Launcher(RemoteSession session) => new RemoteProcessLauncher(session.Connection, RemotePathMap.Identity, mapJson: false);

    /// <summary>Runs a tool there to its end: its exit code and its output (standard output, then standard error).</summary>
    public async Task<(int ExitCode, string Output)> RunAsync(string program, IReadOnlyList<string> arguments, string? directory, CancellationToken cancellationToken)
    {
        var session = await ConnectAsync(null, cancellationToken).ConfigureAwait(false);
        return await RemoteTools.RunAsync(Launcher(session), session.Connection.Server.Os != "windows", program, arguments, directory, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The folder of the IDE's files there (copies of solutions, the debugger's parts): the user's cache folder of that
    /// machine's kind (<c>~/Library/Caches/Codalus</c> on a Mac).
    /// </summary>
    public string CacheFolder(RemoteSession session)
    {
        var home = session.Connection.Server.Home;
        return session.Connection.Server.Os switch
        {
            "macos" => FolderSync.Join(home, "Library/Caches/Codalus"),
            "windows" => FolderSync.Join(home, "AppData/Local/Codalus"),
            _ => FolderSync.Join(home, ".cache/codalus"),
        };
    }

    /// <summary>
    /// Where a local folder's copy is kept there: under the cache's <c>paired</c> folder, named after the folder and a
    /// hash of its full path, so two checkouts of a repository don't share a copy.
    /// </summary>
    public string CopyFolder(RemoteSession session, string localRoot)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localRoot));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..10];
        var name = new string([.. Path.GetFileName(full).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' ? c : '_')]);
        return FolderSync.Join(CacheFolder(session), "paired/" + (name.Length == 0 ? "root" : name) + "-" + hash);
    }

    /// <summary>
    /// Copies <paramref name="localRoot"/>'s files there (<see cref="FolderSync"/>) and returns the copy's folder: what
    /// a run builds there. <paramref name="progress"/> hears what's sent.
    /// </summary>
    public async Task<(string Copy, FolderSyncResult Result)> SyncAsync(string localRoot, ProcessRunner localTools, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var session = await ConnectAsync(progress, cancellationToken).ConfigureAwait(false);
        var files = await FolderSync.LocalFilesAsync(localRoot, localTools, cancellationToken).ConfigureAwait(false);
        var copy = CopyFolder(session, localRoot);
        var result = await FolderSync.SyncAsync(session.Connection, localRoot, files, copy, progress, cancellationToken).ConfigureAwait(false);
        return (copy, result);
    }

    /// <summary>
    /// Readies a run of <paramref name="project"/> there: <paramref name="folder"/>'s Git repository (or the folder, or
    /// the project's own folder when it's outside them) copied there, and that machine's device service, paths and copy
    /// of the project, whose plans are made with that machine's tools and SDKs.
    /// </summary>
    public async Task<PairedRun> PrepareRunAsync(Codalus.Projects.Protocol.ProjectInfo project, string folder, ProcessRunner localTools, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var session = await ConnectAsync(progress, cancellationToken).ConfigureAwait(false);
        var root = await FolderSync.RootOfAsync(folder, localTools, cancellationToken).ConfigureAwait(false);
        if (!PairedPaths.IsUnder(project.Path, root))
        {
            root = Path.GetDirectoryName(project.Path)!;
        }

        progress?.Report(Localizer.Format("msg.pairedMachines.copying", "Copying {0} to {1}…", Path.GetFileName(Path.TrimEndingDirectorySeparator(root)), Name));
        var (copy, result) = await SyncAsync(root, localTools, progress, cancellationToken).ConfigureAwait(false);
        var service = await MobileServiceAsync(session, cancellationToken).ConfigureAwait(false);
        var paths = new PairedPaths(root, copy, session.Connection.Server.Os != "windows");
        return new PairedRun(this, session, service, paths, project with { Path = paths.ToRemote(project.Path) }, session.Connection.Server.Dotnet ?? "dotnet", result);
    }

    /// <summary>
    /// Copies a file or a folder of this machine (the debugger's parts) to <paramref name="remotePath"/> there, sending
    /// only what differs; returns <paramref name="remotePath"/>.
    /// </summary>
    public async Task<string> CopyAsync(string local, string remotePath, CancellationToken cancellationToken)
    {
        var session = await ConnectAsync(null, cancellationToken).ConfigureAwait(false);
        if (File.Exists(local))
        {
            var content = await File.ReadAllBytesAsync(local, cancellationToken).ConfigureAwait(false);
            await session.Connection.Control.InvokeAsync(RemoteMethods.WriteFile, new WriteFileParams(remotePath, content), Json.WriteFileParams, Json.EmptyResult, cancellationToken).ConfigureAwait(false);
            return remotePath;
        }

        var files = Directory.EnumerateFiles(local, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(local, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToList();
        await FolderSync.SyncAsync(session.Connection, local, files, remotePath, null, cancellationToken).ConfigureAwait(false);
        return remotePath;
    }

    /// <summary>Makes a folder there (and the folders above it).</summary>
    public async Task CreateFolderAsync(string remotePath, CancellationToken cancellationToken)
    {
        var session = await ConnectAsync(null, cancellationToken).ConfigureAwait(false);
        await session.Connection.Control.InvokeAsync(RemoteMethods.CreateDirectory, new PathParams(remotePath), Json.PathParams, Json.EmptyResult, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a file or folder there, while connected (what's left goes with its cache).</summary>
    public async Task DeleteAsync(string remotePath, CancellationToken cancellationToken)
    {
        if (Session is not { } session)
        {
            return;
        }

        try
        {
            await session.Connection.Control.InvokeAsync(RemoteMethods.Delete, new DeleteParams(remotePath, true), Json.DeleteParams, Json.EmptyResult, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonRpcRemoteException or JsonRpcConnectionLostException or IOException)
        {
        }
    }

    /// <summary>
    /// A connection to <paramref name="port"/> on the iPhone or iPad <paramref name="udid"/>, through this Mac's tunnel to
    /// it (ADR 0117), opened by its server (<c>tunnel/open</c>); null while the device has no tunnel address. Throws
    /// <see cref="JsonRpcRemoteException"/> while nothing answers on the port yet.
    /// </summary>
    public async Task<(Stream Stream, IDisposable Owner)?> OpenDeviceTunnelAsync(MobileService service, string udid, int port, CancellationToken cancellationToken)
    {
        if (await service.TunnelAddressAsync(udid, cancellationToken).ConfigureAwait(false) is not { Length: > 0 } address)
        {
            return null;
        }

        var session = await ConnectAsync(null, cancellationToken).ConfigureAwait(false);
        var channel = await session.Connection.OpenTunnelAsync(address, port, cancellationToken).ConfigureAwait(false);
        return (channel.Stream, new ChannelLease(channel));
    }

    private sealed class ChannelLease(Rpc.Multiplexing.MuxChannel channel) : IDisposable
    {
        public void Dispose() => _ = channel.CloseAsync().ContinueWith(static _ => { }, TaskScheduler.Default);
    }

    /// <summary>
    /// Lists its devices: a Mac's simulators and devices (<c>xcrun simctl</c>, <c>devicectl</c>) and Android's
    /// (<c>adb</c> from that machine's SDK), each tagged with this machine. A machine that can't be reached has none,
    /// and says why (<see cref="Problem"/>).
    /// </summary>
    public async Task<IReadOnlyList<MobileDevice>> RefreshAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<MobileDevice> devices;
        try
        {
            var session = await ConnectAsync(null, cancellationToken).ConfigureAwait(false);
            var service = await MobileServiceAsync(session, cancellationToken).ConfigureAwait(false);
            // Its Mac Catalyst target is "Mac Catalyst on ada@mac", not "This Mac".
            devices = [.. (await service.RefreshAsync(cancellationToken).ConfigureAwait(false))
                .Select(d => d with { Machine = Key, MachineName = Name, Name = d.Kind == MobileDeviceKind.ThisMac ? "Mac Catalyst" : d.Name })];
            Problem = null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonRpcRemoteException or JsonRpcConnectionLostException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            Problem = ex.Message;
            devices = [];
        }

        Volatile.Write(ref _devices, devices);
        return devices;
    }

    /// <summary>The device service of that machine: its platform, its Android SDK, its tools run there.</summary>
    public async Task<MobileService> MobileServiceAsync(RemoteSession session, CancellationToken cancellationToken)
    {
        var platform = Platform ?? throw new InvalidOperationException(Localizer.Format("msg.pairedMachines.unknownOs", "{0} runs an operating system Codalus IDE doesn't know ({1}).", Name, Os ?? "?"));
        var toolchain = await RemoteTools.AndroidToolchainAsync(session.Connection, platform, RunAsync, cancellationToken).ConfigureAwait(false);
        var temp = FolderSync.Join(CacheFolder(session), "tmp");
        await session.Connection.Control.InvokeAsync(RemoteMethods.CreateDirectory, new PathParams(temp), Json.PathParams, Json.EmptyResult, cancellationToken).ConfigureAwait(false);
        var files = new ToolFiles(
            temp,
            async (path, ct) =>
            {
                try
                {
                    var file = await session.Connection.Control.InvokeAsync(RemoteMethods.ReadFile, new PathParams(path), Json.PathParams, Json.ReadFileResult, ct).ConfigureAwait(false);
                    return Encoding.UTF8.GetString(file.Content);
                }
                catch (JsonRpcRemoteException)
                {
                    return null; // the tool didn't write it
                }
            },
            async (path, ct) =>
            {
                if (!session.Connection.IsConnected)
                {
                    return;
                }

                try
                {
                    await session.Connection.Control.InvokeAsync(RemoteMethods.Delete, new DeleteParams(path, false), Json.DeleteParams, Json.EmptyResult, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is JsonRpcRemoteException or JsonRpcConnectionLostException)
                {
                    // The tool didn't write it (devicectl failed, or isn't there): the server says it's not found. Thrown
                    // on, it lost the machine's whole list, its Android devices too (macOS CI, run 49303567468).
                }
            });
        var launcher = Launcher(session);
        var unix = platform != PlatformKind.Windows;
        bool StartThere(string program, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment)
        {
            // An emulator, started there and left running: it's that machine's process, ended with the connection at the latest.
            _ = launcher.StartAsync(new ProcessLaunchInfo(unix ? program.Replace('\\', '/') : program, arguments) { Environment = environment, ToolTelemetryOptOut = true }, CancellationToken.None)
                .ContinueWith(static t => t.Exception?.Handle(_ => true), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return true;
        }

        // A paired Mac's Mac Catalyst target too (M68d); a paired PC's Windows target doesn't run there yet.
        return new MobileService(platform, toolchain, RunAsync, StartThere) { IncludesThisMachine = platform == PlatformKind.MacOS, ToolFiles = files };
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _session, null) is { } session)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// The machines paired for device runs (M68c), kept in the user setting <c>mobile.pairedMachines</c> (their SSH targets),
/// several at once: each is connected when it's first needed, and its devices join this machine's in the Devices window
/// and the run target's picker.
/// </summary>
public sealed class PairedMachines : IAsyncDisposable
{
    public const string Setting = "mobile.pairedMachines";

    private readonly SettingsService? _settings;
    private readonly PairedConnector _connect;
    private readonly Func<string?, RemoteTargetSpec?> _parse;
    private readonly Lock _gate = new();
    private readonly List<PairedMachine> _machines = [];

    public PairedMachines(SettingsService? settings, PairedConnector connect, Func<string?, RemoteTargetSpec?>? parse = null)
    {
        _settings = settings;
        _connect = connect;
        _parse = parse ?? (text => RemoteTargetSpec.Parse(text));
        Load();
        if (settings is not null)
        {
            settings.Changed += (_, e) =>
            {
                if (e.Keys.Contains(Setting))
                {
                    Load();
                }
            };
        }
    }

    public static IReadOnlyList<SettingDescriptor> Descriptors(ContributionSource source) =>
    [
        SettingDescriptor.Create(Setting, "[]", SettingType.StringArray, source) with
        {
            Title = "Paired Machines",
            Category = "Mobile",
            Description = "Machines whose devices apps run and are debugged on (a Mac's simulators and iPhones, another machine's Android devices), as SSH targets: user@host or ssh://user@host:port. Each needs Codalus IDE's server, which is copied there on first use.",
            Scope = SettingScope.User,
            Order = 3,
        },
    ];

    public IReadOnlyList<PairedMachine> Machines
    {
        get
        {
            lock (_gate)
            {
                return [.. _machines];
            }
        }
    }

    /// <summary>A machine was paired or unpaired, or its devices or its problem changed (on any thread).</summary>
    public event EventHandler? Changed;

    /// <summary>The paired machine a device is on; null for this machine's (or one no longer paired).</summary>
    public PairedMachine? Of(MobileDevice device) => device.Machine is { } key ? Machines.FirstOrDefault(m => m.Key == key) : null;

    /// <summary>Reads a target as the Pair command takes it: <c>user@host</c>, <c>host</c>, <c>ssh://user@host:port</c> or <c>ssh:…</c>.</summary>
    public RemoteTargetSpec? Parse(string text)
    {
        var value = text.Trim();
        return value.Length == 0 ? null : _parse(value) ?? _parse("ssh:" + value);
    }

    /// <summary>
    /// Pairs the machine <paramref name="target"/> names: connects to it first (copying the server there when it's
    /// missing), so a target that can't be reached isn't kept, then adds it to the setting. Throws with the reason.
    /// </summary>
    public async Task<PairedMachine> PairAsync(string target, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var spec = Parse(target) ?? throw new ArgumentException(Localizer.Format("msg.pairedMachines.notATarget", "\"{0}\" isn't an SSH target: write user@host, or ssh://user@host:port.", target), nameof(target));
        if (Machines.FirstOrDefault(m => m.Key == spec.ToString()) is { } known)
        {
            await known.ConnectAsync(progress, cancellationToken).ConfigureAwait(false);
            return known;
        }

        var machine = new PairedMachine(spec, _connect);
        try
        {
            await machine.ConnectAsync(progress, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await machine.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        lock (_gate)
        {
            _machines.Add(machine);
        }

        await SaveAsync(cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
        return machine;
    }

    /// <summary>Forgets a machine: its connection ends and its devices leave the lists. Its copies there stay (its cache).</summary>
    public async Task UnpairAsync(PairedMachine machine, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _machines.Remove(machine);
        }

        await SaveAsync(cancellationToken).ConfigureAwait(false);
        await machine.DisposeAsync().ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Every paired machine's devices, listed at once; a machine that can't be reached has none, with its problem.</summary>
    public async Task<IReadOnlyList<MobileDevice>> DevicesAsync(CancellationToken cancellationToken)
    {
        var lists = await Task.WhenAll(Machines.Select(m => m.RefreshAsync(cancellationToken))).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
        return [.. lists.SelectMany(l => l)];
    }

    private void Load()
    {
        var keys = (_settings?.GetStrings(Setting) ?? []).Select(t => Parse(t)).OfType<RemoteTargetSpec>().ToList();
        var gone = new List<PairedMachine>();
        lock (_gate)
        {
            foreach (var machine in _machines.Where(m => keys.All(k => k.ToString() != m.Key)).ToList())
            {
                _machines.Remove(machine);
                gone.Add(machine);
            }

            foreach (var spec in keys.Where(k => _machines.All(m => m.Key != k.ToString())))
            {
                _machines.Add(new PairedMachine(spec, _connect));
            }
        }

        foreach (var machine in gone)
        {
            _ = machine.DisposeAsync().AsTask();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private Task SaveAsync(CancellationToken cancellationToken)
    {
        if (_settings is null)
        {
            return Task.CompletedTask;
        }

        var value = System.Text.Json.JsonSerializer.SerializeToElement([.. Machines.Select(m => m.Key)], SettingsJsonContext.Default.StringArray);
        return _settings.SetAsync(Setting, value, SettingScope.User, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var machine in Machines)
        {
            await machine.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>
/// A run on a paired machine (M68c) once the solution is copied there: the machine, its device service, the paths of
/// both copies, the project as it is there, that machine's <c>dotnet</c>, and what the copy sent.
/// </summary>
public sealed record PairedRun(PairedMachine Machine, RemoteSession Session, MobileService Service, PairedPaths Paths, Codalus.Projects.Protocol.ProjectInfo Project, string Dotnet, FolderSyncResult Copied)
{
    /// <summary>Starts programs there with its own paths.</summary>
    public IProcessLauncher Launcher => Machine.Launcher(Session);

    /// <summary>A plan its <see cref="Service"/> made, in that machine's form.</summary>
    public Build.LaunchPlan Remap(Build.LaunchPlan plan) => Paths.Remap(plan);

    /// <summary>
    /// Start with Hot Reload there (M68d): <c>dotnet watch</c> on the copy, with that machine's <c>dotnet</c> and the
    /// device, in that machine's form. Each file saved here goes to the copy (<see cref="SendAsync"/>), where it watches.
    /// </summary>
    public Build.LaunchPlan WatchPlan(Build.RunService runs, string framework, MobileDevice? device, string? configuration) =>
        Remap(Service.WatchPlan(runs, Dotnet, Project, framework, device, configuration) with { FileName = Dotnet });

    /// <summary>Sends a file saved here to the copy there; false when it isn't one of the copy's.</summary>
    public Task<bool> SendAsync(string localFile, CancellationToken cancellationToken) =>
        Remote.FolderSync.SendAsync(Session.Connection, Paths.LocalRoot, localFile, Paths.RemoteRoot, cancellationToken);
}
