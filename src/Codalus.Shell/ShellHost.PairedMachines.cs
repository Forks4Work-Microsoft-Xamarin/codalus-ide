using Codalus.Debugging;
using Codalus.Projects.Protocol;
using Codalus.Rpc;
using Codalus.Shell.Infrastructure;
using Codalus.Shell.ViewModels;
using Codalus.Workbench.Build;
using Codalus.Workbench.Commands;
using Codalus.Workbench.Debugging;
using Codalus.Workbench.Localization;
using Codalus.Workbench.Mobile;
using Codalus.Workbench.Remote;
using Codalus.Workbench.Setup;

namespace Codalus.Shell;

/// <summary>
/// Machines paired for device runs (M68c, "Pair to Mac"): a Mac whose simulators, iPhones and iPads, or any machine whose
/// Android devices, this machine's apps run and are debugged on, reached over SSH through its <c>codalus-server</c>.
/// The solution stays here; a run copies it there (<see cref="FolderSync"/>, only what changed), builds and deploys it
/// with that machine's SDKs, and its debugger runs there, its DAP over the server's channel, with the copy's paths mapped
/// to this machine's (<see cref="PairedPaths.SourceMap"/>), so breakpoints, the call stack and the sources are this machine's.
/// </summary>
public sealed partial class ShellHost
{
    public PairedMachines Paired { get; private set; } = null!;

    private void InitializePairedMachines()
    {
        Workbench.Settings.Register(PairedMachines.Descriptors(ContributionSource.Shell));
        Paired = new PairedMachines(Workbench.Settings, ConnectPairedAsync, text => RemoteTargetSpec.Parse(text));
        Paired.Changed += (_, _) => Ui.Post(() => DevicesWindow?.Refresh());
    }

    /// <summary>A paired machine's connection: its server copied there or updated first, as a remote window's is.</summary>
    private Task<RemoteSession> ConnectPairedAsync(RemoteTargetSpec spec, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        UseAskpassForSsh();
        var options = new RemoteSessionOptions(spec, ShellInfo.Version, Paths.Cache) { Downloads = Downloads, MapLocalPaths = false };
        return Task.Run(() => RemoteSession.ConnectAsync(options, null, progress, cancellationToken), cancellationToken);
    }

    /// <summary>Pair Machine…: asks for the SSH target, connects (copying the server), keeps it, and lists its devices.</summary>
    public async Task PairMachineAsync()
    {
        var target = await Dialogs.InputAsync(
            Localizer.Get("msg.pairedMachines.pairMachine", "Pair Machine"),
            Localizer.Get("msg.pairedMachines.pairPrompt", "The Mac (or another machine with Android devices) to run and debug apps on, as for ssh: user@host, user@host:port, or a Host of ~/.ssh/config. Keys and agents only; a password prompt can't appear."),
            string.Empty,
            text => Paired.Parse(text) is null ? Localizer.Get("msg.remote.notAnSshHost", "That isn't a host ssh takes.") : null).ConfigureAwait(true);
        if (target is null)
        {
            return;
        }

        var progress = new Progress<string>(line =>
        {
            RemoteLog.AppendLine(line);
            StatusBar.ShowMessage(line);
        });
        try
        {
            var machine = await Paired.PairAsync(target, progress, CancellationToken.None).ConfigureAwait(true);
            StatusBar.ClearMessage();
            await RefreshDevicesAsync().ConfigureAwait(true);
            Workbench.Notifications.Info(Localizer.Format("msg.pairedMachines.paired", "Paired with {0}: its devices are in the Devices window, and runs on them copy the solution there first.", machine.Name));
            ShowDevices();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or InvalidDataException or System.ComponentModel.Win32Exception or JsonRpcRemoteException or JsonRpcConnectionLostException or UnauthorizedAccessException or OperationCanceledException)
        {
            StatusBar.ClearMessage();
            RemoteLog.AppendLine($"[error] pairing {target}: {ex}");
            Workbench.Notifications.Error(Localizer.Format("msg.pairedMachines.couldNotPair", "Couldn't pair with {0}: {1}", target.Trim(), ex.Message));
        }
    }

    /// <summary>Unpair Machine…: forgets a paired machine (its copies there stay, in its cache folder).</summary>
    public async Task UnpairMachineAsync()
    {
        var machines = Paired.Machines;
        if (machines.Count == 0)
        {
            Workbench.Notifications.Info(Localizer.Get("msg.pairedMachines.none", "No machine is paired. The Devices window's Pair Machine… pairs a Mac or another machine with devices."));
            return;
        }

        var items = machines.Select(m => new QuickPickItem(m.Name) { Tag = m, Icon = "remote", Detail = m.Problem }).ToList();
        if (await Palette.ShowAsync(items, Localizer.Get("msg.pairedMachines.unpairWhich", "Unpair which machine?")).ConfigureAwait(true) is not { Tag: PairedMachine machine })
        {
            return;
        }

        await Paired.UnpairAsync(machine, CancellationToken.None).ConfigureAwait(true);
        await RefreshDevicesAsync().ConfigureAwait(true);
    }

    /// <summary>Whether a run of <paramref name="platform"/> can go to a paired machine's device (one is listed).</summary>
    internal bool PairedRuns(MobilePlatform platform) => Mobile.Devices.Any(d => d.Machine is not null && d.Platform == platform);

    /// <summary>
    /// Runs or debugs <paramref name="project"/> on a paired machine's <paramref name="device"/>: the solution's folder (its
    /// Git repository's, when it has one) is copied there, then the platform SDK builds, deploys and starts it there.
    /// </summary>
    private async Task StartOnPairedDeviceAsync(ProjectInfo project, string framework, MobileDevice device, bool debug, bool hotReload = false)
    {
        if (Paired.Of(device) is not { } machine)
        {
            Workbench.Notifications.Warning(Localizer.Format("msg.pairedMachines.notPaired", "{0} is on a machine that's no longer paired.", device.Name));
            return;
        }

        var progress = new Progress<string>(line => StatusBar.ShowMessage(line));
        PairedRun run;
        try
        {
            run = await PreparePairedRunAsync(machine, project, progress).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or System.ComponentModel.Win32Exception or JsonRpcRemoteException or JsonRpcConnectionLostException or UnauthorizedAccessException)
        {
            StatusBar.ClearMessage();
            Workbench.Notifications.Error(Localizer.Format("msg.pairedMachines.couldNotCopy", "Couldn't copy {0} to {1}: {2}", project.Name, machine.Name, ex.Message));
            return;
        }

        StatusBar.ClearMessage();
        if (!device.IsRunning)
        {
            // A shut-down simulator or an emulator that isn't running: started there first, then known by its new id.
            if (await StartPairedDeviceAsync(run, device).ConfigureAwait(true) is not { } started)
            {
                return;
            }

            device = started with { Machine = device.Machine, MachineName = device.MachineName };
        }

        if (hotReload && !debug)
        {
            await StartPairedWithHotReloadAsync(run, project, framework, device).ConfigureAwait(true);
            return;
        }

        if (!debug)
        {
            var plan = run.Remap(run.Service.RunPlan(run.Dotnet, run.Project, framework, device, Solutions.Solution?.Active?.Configuration));
            await StartPairedPlanAsync(run, project, plan, Localizer.Format("msg.mobile.running", "Building and deploying {0} ({1}) to {2}…", project.Name, framework, device.Label)).ConfigureAwait(true);
            return;
        }

        var platform = MobileTargets.PlatformOf(framework);
        if (!MobileTargets.RunsOnCoreClr(project, framework) || !MobileTargets.DebugsCoreClr(framework, device))
        {
            // TODO(issue): Mono apps on a paired machine (the Mono debugger's port through the server).
            Workbench.Notifications.Info(Localizer.Format("msg.pairedMachines.noMonoDebugging", "{0} runs on Mono, which can't be debugged on a paired machine yet: debug a CoreCLR build (.NET 11's default), or run it without debugging (Ctrl+F5).", project.Name));
            return;
        }

        switch (platform, device.Kind)
        {
            case (MobilePlatform.iOS, MobileDeviceKind.Simulator):
                await DebugOnPairedSimulatorAsync(run, project, framework, device).ConfigureAwait(true);
                break;
            case (MobilePlatform.iOS, MobileDeviceKind.Device):
                await DebugOnPairedIosDeviceAsync(run, project, framework, device).ConfigureAwait(true);
                break;
            case (MobilePlatform.Android, _):
                await DebugOnPairedAndroidAsync(run, project, framework, device).ConfigureAwait(true);
                break;
            case (MobilePlatform.MacCatalyst, _):
                await DebugOnPairedMacCatalystAsync(run, project, framework, device).ConfigureAwait(true);
                break;
            default:
                Workbench.Notifications.Info(Localizer.Format("msg.mobile.noCoreClrDebugging", "{0} runs on CoreCLR (.NET 11's default), which can't be debugged on {1} yet. Set <UseMonoRuntime>true</UseMonoRuntime> in the project to debug it on Mono, or run it without debugging (Ctrl+F5).", project.Name, MobileTargets.Title(platform)));
                break;
        }
    }

    /// <summary>The paired runs under <c>dotnet watch</c> (M68d), by program: a file saved here goes to their copies.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<RunningProgram, PairedRun> _pairedWatches = new();

    /// <summary>
    /// Start with Hot Reload on a paired machine's device (M68d): <c>dotnet watch --device</c> runs there on the copy,
    /// with that machine's SDK, and each file saved here while it runs goes to the copy, where it applies the edit.
    /// </summary>
    private async Task StartPairedWithHotReloadAsync(PairedRun run, ProjectInfo project, string framework, MobileDevice device)
    {
        var there = device with { Machine = null, MachineName = null };
        var sdk = await run.Service.SdkVersionAsync(run.Dotnet, Path.GetDirectoryName(run.Project.Path)!, CancellationToken.None).ConfigureAwait(true);
        if (MobileService.WatchOnDeviceUnsupportedReason(sdk, project.Name) is { } reason)
        {
            Workbench.Notifications.Warning(reason);
            return;
        }

        var plan = run.WatchPlan(Runs, framework, MobileTargets.PlatformOf(framework) == MobilePlatform.MacCatalyst ? null : there, Solutions.Solution?.Active?.Configuration);
        try
        {
            var program = await Runs.StartPlanOnAsync(project.Path, project.Name, plan, run.Launcher, run.Machine.Name, CancellationToken.None, hotReload: true).ConfigureAwait(true);
            _pairedWatches[program] = run;
            _ = program.Exited.ContinueWith(_ => _pairedWatches.TryRemove(program, out PairedRun? _), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            OnHotReloadStarted(program);
            program.Channel?.AppendLine(Localizer.Format("msg.mobile.runningWithHotReload", "Building and deploying {0} ({1}) to {2} with Hot Reload…", project.Name, framework, device.Label));
            if (program.Channel is { } channel)
            {
                Workbench.Output.Show(channel);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonRpcRemoteException or JsonRpcConnectionLostException)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.build.couldNotStart", "Could not start {0}: {1}", project.Name, ex.Message));
        }
    }

    /// <summary>A file saved here goes to the copy of each paired run under <c>dotnet watch</c> that has it (M68d).</summary>
    private void OnSavedForPairedWatch(string path)
    {
        foreach (var (program, run) in _pairedWatches)
        {
            if (program.HasExited)
            {
                continue;
            }

            _ = SendToPairedWatchAsync(run, path);
        }
    }

    private async Task SendToPairedWatchAsync(PairedRun run, string path)
    {
        try
        {
            await run.SendAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonRpcRemoteException or JsonRpcConnectionLostException or InvalidOperationException)
        {
            Ui.Post(() => Workbench.Notifications.Warning(Localizer.Format("msg.pairedMachines.couldNotSend", "Couldn't copy {0} to {1}, so Hot Reload there didn't get the change: {2}", Path.GetFileName(path), run.Machine.Name, ex.Message)));
        }
    }

    private async Task<PairedRun> PreparePairedRunAsync(PairedMachine machine, ProjectInfo project, IProgress<string> progress)
    {
        var folder = Solutions.Solution?.Path is { } solution ? Path.GetDirectoryName(solution)! : Path.GetDirectoryName(project.Path)!;
        var run = await machine.PrepareRunAsync(project, folder, EnvironmentCheck.RunProcessAsync, progress, CancellationToken.None).ConfigureAwait(true);
        Workbench.Log.AppendLine($"[mobile] {run.Paths.LocalRoot} → {machine.Name}:{run.Paths.RemoteRoot}: {run.Copied.Sent} sent ({run.Copied.Bytes} bytes), {run.Copied.Deleted} deleted, {run.Copied.Unchanged} unchanged.");
        return run;
    }

    /// <summary>Boots a paired machine's simulator, or starts its emulator, through its own tools.</summary>
    private async Task<MobileDevice?> StartPairedDeviceAsync(PairedRun run, MobileDevice device)
    {
        try
        {
            await run.Service.RefreshAsync(CancellationToken.None).ConfigureAwait(true);
            var local = device with { Machine = null, MachineName = null };
            var key = local.SelectionKey;
            var there = run.Service.Devices.FirstOrDefault(d => d.SelectionKey == key) ?? local;
            if (device.Kind == MobileDeviceKind.Simulator)
            {
                await run.Service.BootSimulatorAsync(there, CancellationToken.None).ConfigureAwait(true);
                return there;
            }

            StatusBar.ShowMessage(Localizer.Format("msg.mobile.starting", "Starting {0}…", device.Name), TimeSpan.FromSeconds(10));
            var started = await run.Service.StartEmulatorAsync(there, CancellationToken.None, coldBoot: false).ConfigureAwait(true);
            if (started is null)
            {
                Workbench.Notifications.Warning(Localizer.Format("msg.mobile.didNotStart", "{0} didn't finish starting within 5 minutes.", device.Name));
            }

            return started;
        }
        catch (InvalidOperationException ex)
        {
            Workbench.Notifications.Error(ex.Message);
            return null;
        }
    }

    private async Task<RunningProgram?> StartPairedPlanAsync(PairedRun run, ProjectInfo project, LaunchPlan plan, string note)
    {
        try
        {
            var program = await Runs.StartPlanOnAsync(project.Path, project.Name, plan, run.Launcher, run.Machine.Name, CancellationToken.None).ConfigureAwait(true);
            program.Channel?.AppendLine(note);
            if (program.Channel is { } channel)
            {
                Workbench.Output.Show(channel);
            }

            return program;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonRpcRemoteException or JsonRpcConnectionLostException)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.build.couldNotStart", "Could not start {0}: {1}", project.Name, ex.Message));
            return null;
        }
    }

    /// <summary>
    /// The Codalus debugger on the paired machine, started through its server: the bundle for that machine's platform,
    /// copied there on first use (as for a remote target, M58b); this machine's own for the local stand-in.
    /// </summary>
    private async Task<DebugAdapterStartInfo?> PairedDebuggerAsync(PairedRun run)
    {
        string program;
        IReadOnlyList<string> arguments;
        if (run.Machine.Spec.Target is { } target)
        {
            UseAskpassForSsh();
            try
            {
                var debugger = await RemoteDebuggers.EnsureAsync(
                    target,
                    codalus: true,
                    question => Dialogs.ConfirmAsync(Localizer.Get("msg.debugSessions.copyTheDebugger", "Copy the Debugger"), question, Localizer.Get("msg.debugSessions.copy", "Copy")),
                    new Progress<string>(line => DebugLog.AppendLine(line)),
                    CancellationToken.None).ConfigureAwait(true);
                if (!debugger.IsCodalus)
                {
                    Workbench.Notifications.Error(Localizer.Format("msg.pairedMachines.noCodalusDebugger", "The Codalus debugger isn't available for {0}, which debugging its devices needs.", run.Machine.Name));
                    return null;
                }

                (program, arguments) = (debugger.Path, []);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or HttpRequestException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                Workbench.Notifications.Error(Localizer.Format("msg.debugSessions.theDebuggerCouldntBeSetUp", "The debugger couldn't be set up on {0}: {1}", target.Display, ex.Message));
                return null;
            }
        }
        else if (DebugCompanion.Resolve() is { } host)
        {
            (program, arguments) = (host.FileName, host.Arguments);
        }
        else
        {
            Workbench.Notifications.Error(Localizer.Get("msg.remote.theDebuggerWasNotFound", "The debugger (codalus-debughost) was not found."));
            return null;
        }

        return new DebugAdapterStartInfo(program, [.. arguments, CoreClrAdapter.AdapterArgument], null, null, run.Machine.Name) { Launcher = run.Launcher, IsCodalus = true };
    }

    /// <summary>
    /// A CoreCLR app in a paired Mac's iOS simulator (ADR 0115 there): the debugger's startup hook copied to the Mac, the
    /// app started holding in a folder there, and the Codalus debugger, on the Mac, attaching once it reports.
    /// </summary>
    private async Task DebugOnPairedSimulatorAsync(PairedRun run, ProjectInfo project, string framework, MobileDevice device)
    {
        if (Debugger.StartupHook is not { } hook || !File.Exists(hook))
        {
            Workbench.Notifications.Error(Localizer.Get("msg.mobile.noHook", "The debugger's startup hook (Codalus.Debugging.StartupHook.dll) wasn't found next to Codalus IDE."));
            return;
        }

        if (await PairedDebuggerAsync(run).ConfigureAwait(true) is not { } adapter)
        {
            return;
        }

        string folder;
        LaunchPlan plan;
        try
        {
            folder = FolderSync.Join(run.Machine.CacheFolder(run.Session), "debug/" + Guid.NewGuid().ToString("N")[..12]);
            var wait = FolderSync.Join(folder, "wait");
            await run.Machine.CreateFolderAsync(wait, CancellationToken.None).ConfigureAwait(true);
            var remoteHook = await run.Machine.CopyAsync(hook, FolderSync.Join(folder, Path.GetFileName(hook)), CancellationToken.None).ConfigureAwait(true);
            var runPlan = run.Remap(run.Service.RunPlan(run.Dotnet, run.Project, framework, device, Solutions.Solution?.Active?.Configuration));
            plan = PairedPaths.WithArguments(runPlan, [.. runPlan.ArgumentList!, .. MobileTargets.CoreClrDebugArguments(remoteHook, wait)]);
            await DebugPairedWaitingAsync(run, project, framework, device, plan, wait, adapter, folder).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonRpcRemoteException or JsonRpcConnectionLostException)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.mobile.couldNotDebug", "Could not debug {0}: {1}", project.Name, ex.Message));
        }
    }

    /// <summary>
    /// A CoreCLR Mac Catalyst app on a paired Mac (M68d): F5's own untrimmed build there, the startup hook copied into
    /// the app's container on the Mac (its user's home), and the Codalus debugger, on the Mac, attaching once it reports.
    /// </summary>
    private async Task DebugOnPairedMacCatalystAsync(PairedRun run, ProjectInfo project, string framework, MobileDevice device)
    {
        if (Debugger.StartupHook is not { } hook || !File.Exists(hook))
        {
            Workbench.Notifications.Error(Localizer.Get("msg.mobile.noHook", "The debugger's startup hook (Codalus.Debugging.StartupHook.dll) wasn't found next to Codalus IDE."));
            return;
        }

        if (await ApplicationIdAsync(project).ConfigureAwait(true) is not { } bundleId)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.mobile.noBundleId", "{0} has no ApplicationId, the app's bundle id, which debugging on Mac Catalyst needs: it names the app's container.", project.Name));
            return;
        }

        if (await PairedDebuggerAsync(run).ConfigureAwait(true) is not { } adapter)
        {
            return;
        }

        try
        {
            var container = FolderSync.Join(run.Session.Connection.Server.Home, $"Library/Containers/{bundleId}/Data/tmp");
            var folder = FolderSync.Join(container, "codalus-debug-" + Guid.NewGuid().ToString("N")[..12]);
            var wait = FolderSync.Join(folder, "wait");
            await run.Machine.CreateFolderAsync(wait, CancellationToken.None).ConfigureAwait(true);
            var remoteHook = await run.Machine.CopyAsync(hook, FolderSync.Join(folder, Path.GetFileName(hook)), CancellationToken.None).ConfigureAwait(true);
            var arguments = MobileTargets.MacCatalystDebugArguments(run.Project.Path, framework, Solutions.Solution?.Active?.Configuration, remoteHook, wait);
            var plan = PairedPaths.WithArguments(run.Remap(new LaunchPlan(run.Dotnet, string.Empty, Path.GetDirectoryName(run.Project.Path)!, new Dictionary<string, string>(StringComparer.Ordinal), null)), arguments);
            await DebugPairedWaitingAsync(run, project, framework, device, plan, wait, adapter, folder).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonRpcRemoteException or JsonRpcConnectionLostException)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.mobile.couldNotDebug", "Could not debug {0}: {1}", project.Name, ex.Message));
        }
    }

    private async Task DebugPairedWaitingAsync(PairedRun run, ProjectInfo project, string framework, MobileDevice device, LaunchPlan plan, string wait, DebugAdapterStartInfo adapter, string folder)
    {
        if (await StartPairedPlanAsync(run, project, plan, Localizer.Format("msg.mobile.debugging", "Building and deploying {0} ({1}) to {2} for debugging…", project.Name, framework, device.Label)).ConfigureAwait(true) is not { } program)
        {
            return;
        }

        var name = $"{project.Name} ({device.Name})";
        using var failed = new CancellationTokenSource();
        var reported = false;
        _ = program.Exited.ContinueWith(_ => { if (!Volatile.Read(ref reported)) { failed.Cancel(); } }, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        ClearDebugLogForNewSession();
        DebugLog.AppendLine($"> {name}: the Codalus debugger on {run.Machine.Name}");
        try
        {
            await Debugger.LaunchWaitingAsync(name, wait, adapter, failed.Token, run.Paths.SourceMap()).ConfigureAwait(true);
            Volatile.Write(ref reported, true);
        }
        catch (OperationCanceledException) when (failed.IsCancellationRequested)
        {
            Workbench.Notifications.Warning(Localizer.Format("msg.mobile.runFailed", "{0} didn't start, so debugging didn't either. Its Run output has the details.", project.Name));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or DapException or DapConnectionLostException)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.mobile.couldNotDebug", "Could not debug {0}: {1}", project.Name, ex.Message));
            program.Stop();
        }
        finally
        {
            // The hook's copy and the wait folder go when the run ends.
            _ = program.Exited.ContinueWith(_ => run.Machine.DeleteAsync(folder, CancellationToken.None), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        }
    }

    /// <summary>
    /// A CoreCLR app on an iPhone or iPad connected to a paired Mac (ADR 0117 there): the in-app debugger's framework
    /// copied to the Mac and built into the app, and its port reached through the Mac's tunnel to the device, opened by
    /// the Mac's server.
    /// </summary>
    private async Task DebugOnPairedIosDeviceAsync(PairedRun run, ProjectInfo project, string framework, MobileDevice device)
    {
        var cache = Path.Combine(Path.GetTempPath(), "codalus-in-app-debugger");
        if (await InAppDebuggerAsync(device, cache).ConfigureAwait(true) is not { } debugger)
        {
            return;
        }

        var port = IosDeviceDebugging.PickPort();
        LaunchPlan plan;
        try
        {
            var folder = FolderSync.Join(run.Machine.CacheFolder(run.Session), "in-app-debugger");
            var remoteDebugger = await run.Machine.CopyAsync(debugger, FolderSync.Join(folder, Path.GetFileName(Path.TrimEndingDirectorySeparator(debugger))), CancellationToken.None).ConfigureAwait(true);
            var targets = IosDeviceDebugging.WriteTargets(cache);
            var remoteTargets = await run.Machine.CopyAsync(targets, FolderSync.Join(folder, Path.GetFileName(targets)), CancellationToken.None).ConfigureAwait(true);
            var runPlan = run.Remap(run.Service.RunPlan(run.Dotnet, run.Project, framework, device, Solutions.Solution?.Active?.Configuration));
            var trace = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(CoreClrAdapter.LogVariable));
            plan = PairedPaths.WithArguments(runPlan, [.. runPlan.ArgumentList!, .. IosDeviceDebugging.RunArguments(remoteDebugger, remoteTargets, port, Solutions.Solution?.Active?.Configuration, trace)]);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or JsonRpcRemoteException or JsonRpcConnectionLostException)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.build.couldNotStart", "Could not start {0}: {1}", project.Name, ex.Message));
            return;
        }

        if (await StartPairedPlanAsync(run, project, plan, Localizer.Format("msg.mobile.debugging", "Building and deploying {0} ({1}) to {2} for debugging…", project.Name, framework, device.Label)).ConfigureAwait(true) is not { } program)
        {
            return;
        }

        var name = $"{project.Name} ({device.Name})";
        using var failed = new CancellationTokenSource();
        var connected = false;
        _ = program.Exited.ContinueWith(_ => { if (!Volatile.Read(ref connected)) { failed.Cancel(); } }, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        DebugLog.Clear();
        DebugLog.AppendLine($"> {name}: the Codalus debugger, in the app (port {port.ToString(System.Globalization.CultureInfo.InvariantCulture)}, through {run.Machine.Name})");
        DebugLog.AppendLine(Localizer.Get("msg.mobile.waitingForApp", "Waiting for the app to start…"));
        try
        {
            var connection = await InAppConnection.ConnectAsync(
                ct => run.Machine.OpenDeviceTunnelAsync(run.Service, device.Id, port, ct),
                static ex => ex is JsonRpcRemoteException or IOException,
                port,
                TimeSpan.FromSeconds(1),
                s_iosConnectWait,
                failed.Token).ConfigureAwait(true);
            Volatile.Write(ref connected, true);
            await Debugger.LaunchInAppAsync(name, connection, device.Name, failed.Token, run.Paths.SourceMap()).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (failed.IsCancellationRequested)
        {
            Workbench.Notifications.Warning(Localizer.Format("msg.mobile.runFailed", "{0} didn't start, so debugging didn't either. Its Run output has the details.", project.Name));
        }
        catch (Exception ex) when (device.IsWireless && ex is TimeoutException)
        {
            // Over Wi-Fi only (M68d): the Mac's tunnel to it, which a locked or sleeping device, or another network, drops.
            Workbench.Notifications.Error(Localizer.Format("msg.mobile.wifiTunnel", "{0} is connected over Wi-Fi, and the Mac's tunnel to it didn't answer: keep it unlocked, awake and on the Mac's network, or connect it with a cable. ({1})", device.Name, ex.Message));
            program.Stop();
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or IOException or JsonRpcRemoteException or JsonRpcConnectionLostException or DapException or DapConnectionLostException)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.mobile.couldNotDebug", "Could not debug {0}: {1}", project.Name, ex.Message));
            program.Stop();
        }
    }

    /// <summary>
    /// A CoreCLR app on a paired machine's Android device or emulator (ADR 0116 there): that machine's adb holds the app,
    /// copies the debugger in (its bundle copied to that machine first) and starts it, as from this machine.
    /// </summary>
    private async Task DebugOnPairedAndroidAsync(PairedRun run, ProjectInfo project, string framework, MobileDevice device)
    {
        if (Debugger.StartupHook is not { } hook || !File.Exists(hook))
        {
            Workbench.Notifications.Error(Localizer.Get("msg.mobile.noHook", "The debugger's startup hook (Codalus.Debugging.StartupHook.dll) wasn't found next to Codalus IDE."));
            return;
        }

        if (run.Service.Android().Adb is not { } adbPath || run.Service.Adb((program, arguments, _, ct) => run.Machine.RunAsync(program, arguments, null, ct)) is not { } adb)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.pairedMachines.noAdb", "adb wasn't found in the Android SDK on {0}, so the app can't be debugged.", run.Machine.Name));
            return;
        }

        var cacheFolder = run.Machine.CacheFolder(run.Session);
        var android = new AndroidDebugging(adb, Paths.Cache)
        {
            PushFrom = (folder, ct) => run.Machine.CopyAsync(folder, FolderSync.Join(cacheFolder, "android-debugger/" + Path.GetFileName(Path.GetDirectoryName(folder)) + "/codalus-debugger"), ct),
        };
        var bundlePlatform = await android.PlatformAsync(device.Id, CancellationToken.None).ConfigureAwait(true);
        if (bundlePlatform is null)
        {
            Workbench.Notifications.Info(Localizer.Format("msg.mobile.androidAbi", "The Codalus debugger runs on 64-bit Android (arm64 and x86_64), and {0} isn't: run the app without debugging (Ctrl+F5), or set <UseMonoRuntime>true</UseMonoRuntime> to debug it on Mono.", device.Name));
            return;
        }

        var bundle = Codalus.Workbench.Debugging.Remote.RemoteDebuggers.CodalusBundle(bundlePlatform, Downloads);
        var bundleComponent = Codalus.Workbench.Components.ComponentIds.Debugger(bundlePlatform);
        if (bundle is null && Downloads.Offers(bundleComponent))
        {
            await Downloads.EnsureAsync([bundleComponent], Localizer.Format("msg.mobile.debuggingOn", "Debugging on {0}", device.Name), new Progress<string>(line => StatusBar.ShowMessage(line)), CancellationToken.None).ConfigureAwait(true);
            bundle = Codalus.Workbench.Debugging.Remote.RemoteDebuggers.CodalusBundle(bundlePlatform, Downloads);
        }

        if (bundle is null)
        {
            Workbench.Notifications.Error(Downloads.Offers(bundleComponent)
                ? Localizer.Format("msg.mobile.androidDebuggerNotDownloaded", "The Codalus debugger for {0} isn't downloaded, so the app can't be debugged on CoreCLR: Tools → Components downloads or imports it.", bundlePlatform)
                : Localizer.Format("msg.mobile.noAndroidDebugger", "The Codalus debugger for {0} isn't installed with Codalus IDE (in a source checkout: eng/get-codalus-debugger.sh {0}).", bundlePlatform));
            return;
        }

        if (await ApplicationIdAsync(project).ConfigureAwait(true) is not { } package)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.mobile.noPackage", "{0} has no ApplicationId, the app's package name, which debugging on Android needs.", project.Name));
            return;
        }

        var wait = AndroidDebugging.WaitFolder(package, Guid.NewGuid().ToString("N")[..12]);
        await android.MarkDebuggedAsync(device.Id, package, CancellationToken.None).ConfigureAwait(true);
        LaunchPlan plan;
        string remoteHook;
        try
        {
            var folder = FolderSync.Join(cacheFolder, "android-hook");
            remoteHook = await run.Machine.CopyAsync(hook, FolderSync.Join(folder, Path.GetFileName(hook)), CancellationToken.None).ConfigureAwait(true);
            plan = run.Remap(run.Service.AndroidCoreClrDebugPlan(run.Dotnet, run.Project, framework, device, Solutions.Solution?.Active?.Configuration, remoteHook, wait));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonRpcRemoteException or JsonRpcConnectionLostException)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.build.couldNotStart", "Could not start {0}: {1}", project.Name, ex.Message));
            _ = android.ClearDebuggedAsync(device.Id, CancellationToken.None);
            return;
        }

        if (await StartPairedPlanAsync(run, project, plan, Localizer.Format("msg.mobile.debugging", "Building and deploying {0} ({1}) to {2} for debugging…", project.Name, framework, device.Label)).ConfigureAwait(true) is not { } program)
        {
            _ = android.ClearDebuggedAsync(device.Id, CancellationToken.None);
            return;
        }

        var name = $"{project.Name} ({device.Name})";
        using var failed = new CancellationTokenSource();
        var reported = false;
        _ = program.Exited.ContinueWith(_ => { if (!Volatile.Read(ref reported)) { failed.Cancel(); } }, CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        try
        {
            if (await WaitForAndroidAppAsync(android, device.Id, package, wait, failed.Token).ConfigureAwait(true) is not { } reason)
            {
                await android.EnsureDebuggerAsync(device.Id, package, bundle, () => program.Channel?.AppendLine(Localizer.Get("msg.mobile.copyingDebugger", "Copying the Codalus debugger to the device (once per version of Codalus IDE)…")), failed.Token).ConfigureAwait(true);
                ClearDebugLogForNewSession();
                DebugLog.AppendLine($"> {name}: the Codalus debugger on the device, through {run.Machine.Name}");
                var adapter = AndroidDebugging.Adapter(adbPath.Replace('\\', run.Paths.Unix ? '/' : '\\'), device.Id, package, bundle.Id, log: Environment.GetEnvironmentVariable(CoreClrAdapter.LogVariable) is { Length: > 0 }, windows: !run.Paths.Unix) with { Launcher = run.Launcher };
                await Debugger.LaunchWaitingAsync(name, wait, adapter, failed.Token, run.Paths.SourceMap()).ConfigureAwait(true);
                Volatile.Write(ref reported, true);
                return;
            }

            Workbench.Notifications.Warning(reason);
        }
        catch (OperationCanceledException) when (failed.IsCancellationRequested)
        {
            Workbench.Notifications.Warning(Localizer.Format("msg.mobile.runFailed", "{0} didn't start, so debugging didn't either. Its Run output has the details.", project.Name));
            _ = android.ClearDebuggedAsync(device.Id, CancellationToken.None);
            return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException or JsonRpcRemoteException or JsonRpcConnectionLostException or DapException or DapConnectionLostException)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.mobile.couldNotDebug", "Could not debug {0}: {1}", project.Name, ex.Message));
        }

        program.Stop();
        _ = android.RemoveWaitFolderAsync(device.Id, package, wait, CancellationToken.None);
        _ = android.ClearDebuggedAsync(device.Id, CancellationToken.None);
    }
}
