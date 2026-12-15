using Codalus.Platform;
using Codalus.Projects.Protocol;
using Codalus.Workbench.Build;
using Codalus.Workbench.Commands;
using Codalus.Workbench.Localization;
using Codalus.Workbench.Settings;
using Codalus.Workbench.Setup;

namespace Codalus.Workbench.Mobile;

/// <summary>Starts a program without waiting for it (an emulator, the Simulator app); tests use a stand-in.</summary>
public delegate bool DetachedStarter(string program, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment);

/// <summary>
/// Devices, emulators and simulators for .NET MAUI apps (M20a, ADR 0064): the list (adb and the emulator on every OS,
/// <c>simctl</c> and <c>devicectl</c> on macOS, this Mac for Mac Catalyst), the device each platform runs on, starting
/// emulators and booting simulators, the installed workloads, and the run command (<c>dotnet build -t:Run</c>). Tools
/// run through a <see cref="ProcessRunner"/>, so tests replay recorded output.
/// </summary>
public sealed class MobileService(PlatformKind platform, AndroidToolchain android, ProcessRunner run, DetachedStarter start, SettingsService? settings = null)
{
    public const string SdkSetting = "android.sdkDirectory";
    public const string JdkSetting = "android.jdkDirectory";

    private readonly Dictionary<MobilePlatform, string> _selected = [];

    /// <summary>
    /// Lists "This Mac" (Mac Catalyst) on a Mac and the Windows target on Windows. A paired machine's list (M68c) has a
    /// Mac's Mac Catalyst target (M68d) and no PC's Windows target, whose apps don't run there yet.
    /// </summary>
    public bool IncludesThisMachine { get; init; } = true;

    /// <summary>Where the tools write files the service reads back (devicectl's list): this machine's temp folder, or a paired machine's.</summary>
    public ToolFiles ToolFiles { get; init; } = ToolFiles.Local;

    /// <summary>The paired machines' devices, added to this machine's at each refresh (M68c); null for none.</summary>
    public Func<CancellationToken, Task<IReadOnlyList<MobileDevice>>>? PairedDevices { get; set; }
    private readonly object _gate = new();
    private IReadOnlyList<MobileDevice> _devices = [];

    public PlatformKind Platform => platform;

    public AndroidToolchain Toolchain => android;

    /// <summary>The devices as last refreshed.</summary>
    public IReadOnlyList<MobileDevice> Devices
    {
        get
        {
            lock (_gate)
            {
                return _devices;
            }
        }
    }

    /// <summary>The list or a selection changed (on any thread).</summary>
    public event EventHandler? Changed;

    public static IReadOnlyList<SettingDescriptor> Descriptors(ContributionSource source) =>
    [
        SettingDescriptor.Create(SdkSetting, "\"\"", SettingType.String, source) with
        {
            Title = "Android SDK Location",
            Category = "Mobile",
            Description = "The Android SDK's folder. Empty: ANDROID_HOME, then the usual folders (Android Studio's).",
            Scope = SettingScope.User,
            Order = 1,
            Browse = SettingBrowse.Folder,
        },
        SettingDescriptor.Create(JdkSetting, "\"\"", SettingType.String, source) with
        {
            Title = "Java Development Kit Location",
            Category = "Mobile",
            Description = "The JDK's folder for Android builds (JDK 17 or later). Empty: JAVA_HOME, then the usual folders.",
            Scope = SettingScope.User,
            Order = 2,
            Browse = SettingBrowse.Folder,
        },
    ];

    /// <summary>The Android SDK and JDK, with the settings' folders first.</summary>
    public AndroidToolchain.Locations Android() =>
        android.Find(settings?.GetString(SdkSetting, string.Empty), settings?.GetString(JdkSetting, string.Empty));

    // ------------------------------------------------------------------ the list

    /// <summary>Reads every device, emulator and simulator this machine has.</summary>
    public async Task<IReadOnlyList<MobileDevice>> RefreshAsync(CancellationToken cancellationToken)
    {
        // Android's and Apple's lists at once: on an Intel Mac runner the two took over 30 s one after the other
        // (Intel Mac smoke, run 48707428435). How long each took is kept for the log.
        var devices = new List<MobileDevice>();
        var android = Timed(AndroidDevicesAsync(Android(), cancellationToken));
        var apple = platform == PlatformKind.MacOS ? Timed(AppleDevicesAsync(cancellationToken)) : null;
        var (androidDevices, androidTime) = await android.ConfigureAwait(false);
        devices.AddRange(androidDevices);
        LastListingTimes = $"Android {androidTime.TotalSeconds:0.0} s";
        if (apple is not null)
        {
            var (appleDevices, appleTime) = await apple.ConfigureAwait(false);
            devices.AddRange(appleDevices);
            LastListingTimes += $", Apple {appleTime.TotalSeconds:0.0} s ({AppleListingTimes})";
            if (IncludesThisMachine)
            {
                devices.Add(new MobileDevice(MobileTargets.ThisMacId, Localizer.Get("msg.mobileService.thisMac", "This Mac"), MobilePlatform.MacCatalyst, MobileDeviceKind.ThisMac, IsRunning: true));
            }
        }

        if (platform == PlatformKind.Windows && IncludesThisMachine)
        {
            devices.Add(MobileTargets.WindowsMachine); // MAUI's Windows target (M44)
        }

        if (PairedDevices is { } paired)
        {
            // After this machine's: a run goes to a device here first when none is chosen.
            devices.AddRange(await paired(cancellationToken).ConfigureAwait(false));
        }

        lock (_gate)
        {
            _devices = devices;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return devices;
    }

    /// <summary>How long the last refresh's lists took (Android's, and Apple's on a Mac), for the log.</summary>
    public string? LastListingTimes { get; private set; }

    private static async Task<(IReadOnlyList<MobileDevice> Devices, TimeSpan Time)> Timed(Task<IReadOnlyList<MobileDevice>> listing)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var devices = await listing.ConfigureAwait(false);
        return (devices, System.Diagnostics.Stopwatch.GetElapsedTime(started));
    }

    private async Task<IReadOnlyList<MobileDevice>> AndroidDevicesAsync(AndroidToolchain.Locations locations, CancellationToken cancellationToken)
    {
        var result = new List<MobileDevice>();
        var running = new Dictionary<string, string>(StringComparer.Ordinal);
        if (locations.Adb is { } adb)
        {
            var (code, output) = await TryRunAsync(adb, ["devices", "-l"], cancellationToken).ConfigureAwait(false);
            if (code == 0)
            {
                foreach (var device in MobileDevices.ParseAdbDevices(output))
                {
                    if (device.Kind == MobileDeviceKind.Emulator && device.IsUsable)
                    {
                        var (avdCode, avdOutput) = await TryRunAsync(adb, ["-s", device.Id, "emu", "avd", "name"], cancellationToken).ConfigureAwait(false);
                        if (avdCode == 0 && MobileDevices.ParseAvdName(avdOutput) is { } avd)
                        {
                            running[device.Id] = avd;
                            result.Add(device with { Name = MobileDevices.AvdTitle(avd), Avd = avd });
                            continue;
                        }
                    }

                    result.Add(device);
                }
            }
        }

        if (locations.Emulator is { } emulator)
        {
            var (code, output) = await TryRunAsync(emulator, ["-list-avds"], cancellationToken).ConfigureAwait(false);
            if (code == 0)
            {
                result.AddRange(MobileDevices.StoppedEmulators(MobileDevices.ParseAvds(output), running));
            }
        }

        return result;
    }

    private async Task<IReadOnlyList<MobileDevice>> AppleDevicesAsync(CancellationToken cancellationToken)
    {
        // simctl and devicectl at once: Apple's list took 40.6 s on an Intel Mac runner (Intel Mac smoke, run
        // 48721707383); how long each took goes to the log with the rest (LastListingTimes).
        var result = new List<MobileDevice>();
        var file = ToolFiles.PathOf($"codalus-devicectl-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        var simulatorList = TimedRun("xcrun", ["simctl", "list", "devices", "available", "--json"], cancellationToken);
        var physical = TimedRun("xcrun", ["devicectl", "list", "devices", "--quiet", "--json-output", file], cancellationToken);
        var ((code, output), simctlTime) = await simulatorList.ConfigureAwait(false);
        if (code == 0)
        {
            result.AddRange(MobileDevices.ParseSimulators(output));
        }

        try
        {
            var ((deviceCode, _), devicectlTime) = await physical.ConfigureAwait(false);
            AppleListingTimes = $"simctl {simctlTime.TotalSeconds:0.0} s, devicectl {devicectlTime.TotalSeconds:0.0} s";
            if (deviceCode == 0 && await ToolFiles.ReadAsync(file, cancellationToken).ConfigureAwait(false) is { } json)
            {
                var simulators = result.ToList();
                result.Clear();
                result.AddRange(MobileDevices.MergeApple(simulators, MobileDevices.ParseAppleDevices(json)));
            }
        }
        catch (IOException)
        {
        }
        finally
        {
            await ToolFiles.DeleteAsync(file, CancellationToken.None).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>How long Apple's two lists took in the last refresh on a Mac.</summary>
    private string? AppleListingTimes { get; set; }

    private async Task<((int, string) Result, TimeSpan Time)> TimedRun(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var result = await TryRunAsync(program, arguments, cancellationToken).ConfigureAwait(false);
        return (result, System.Diagnostics.Stopwatch.GetElapsedTime(started));
    }

    private async Task<(int, string)> TryRunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            return await run(program, arguments, null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return (-1, ex.Message);
        }
    }

    // ------------------------------------------------------------------ the device each platform runs on

    /// <summary>The device runs of <paramref name="mobilePlatform"/> go to: the chosen one while it's listed, else the first running and usable one, else the first.</summary>
    public MobileDevice? DeviceFor(MobilePlatform mobilePlatform)
    {
        var candidates = Devices.Where(d => d.Platform == mobilePlatform).ToList();
        lock (_gate)
        {
            if (_selected.TryGetValue(mobilePlatform, out var key) && candidates.FirstOrDefault(d => d.SelectionKey == key || (d.Machine is null && d.Id == key)) is { } chosen)
            {
                return chosen;
            }
        }

        return candidates.FirstOrDefault(d => d.IsRunning && d.IsUsable) ?? candidates.FirstOrDefault(d => d.IsUsable);
    }

    /// <summary>Chooses the device runs of its platform go to.</summary>
    public void Select(MobileDevice device)
    {
        lock (_gate)
        {
            // An emulator is remembered by its AVD, so the choice holds when it starts and gets a serial.
            _selected[device.Platform] = device.SelectionKey;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The choices, for the solution's state.</summary>
    public IReadOnlyDictionary<string, string> Selections
    {
        get
        {
            lock (_gate)
            {
                return _selected.ToDictionary(p => p.Key.ToString(), p => p.Value, StringComparer.Ordinal);
            }
        }
    }

    public void LoadSelections(IReadOnlyDictionary<string, string>? selections)
    {
        lock (_gate)
        {
            _selected.Clear();
            foreach (var (key, value) in selections ?? new Dictionary<string, string>())
            {
                if (Enum.TryParse<MobilePlatform>(key, out var parsed))
                {
                    _selected[parsed] = value;
                }
            }
        }
    }

    // ------------------------------------------------------------------ starting

    /// <summary>
    /// Starts an emulator and waits until Android has booted in it (at most <paramref name="timeout"/>, 5 minutes by
    /// default); the running emulator, or null when it didn't come up. <paramref name="coldBoot"/> starts it from its cold
    /// state, not its last snapshot (<c>-no-snapshot-load</c>, the Device Manager's Cold Boot, ADR 0104).
    /// </summary>
    public async Task<MobileDevice?> StartEmulatorAsync(MobileDevice emulator, CancellationToken cancellationToken, TimeSpan? timeout = null, TimeSpan? poll = null, bool coldBoot = false)
    {
        if (emulator.IsRunning)
        {
            return emulator;
        }

        var locations = Android();
        if (locations.Emulator is not { } program || locations.Adb is not { } adb || emulator.Avd is not { } avd)
        {
            throw new InvalidOperationException("The Android emulator isn't installed: install it with the SDK's emulator package (Tools → Android SDK Manager, or sdkmanager \"emulator\").");
        }

        if (!start(program, coldBoot ? ["-avd", avd, "-no-snapshot-load"] : ["-avd", avd], AndroidEnvironment(locations)))
        {
            throw new InvalidOperationException($"The emulator didn't start ({program}).");
        }

        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromMinutes(5));
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(poll ?? TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            var devices = await AndroidDevicesAsync(locations, cancellationToken).ConfigureAwait(false);
            if (devices.FirstOrDefault(d => d.IsRunning && d.Avd == avd && d.IsUsable) is { } started)
            {
                var (code, booted) = await TryRunAsync(adb, ["-s", started.Id, "shell", "getprop", "sys.boot_completed"], cancellationToken).ConfigureAwait(false);
                if (code == 0 && booted.Trim() == "1")
                {
                    await RefreshAsync(cancellationToken).ConfigureAwait(false);
                    return started;
                }
            }
        }

        return null;
    }

    /// <summary>Boots an iOS simulator and opens the Simulator app on it.</summary>
    public async Task BootSimulatorAsync(MobileDevice simulator, CancellationToken cancellationToken)
    {
        if (!simulator.IsRunning)
        {
            var (code, output) = await TryRunAsync("xcrun", ["simctl", "boot", simulator.Id], cancellationToken).ConfigureAwait(false);
            if (code != 0 && !output.Contains("current state: Booted", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"The simulator didn't boot: {output.Trim()}");
            }
        }

        start("open", ["-a", "Simulator", "--args", "-CurrentDeviceUDID", simulator.Id], null);
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ Hot Reload (M68d)

    /// <summary>The first SDK whose <c>dotnet watch</c> runs an app on a device (<c>--device</c>).</summary>
    public const int WatchOnDeviceSdk = 11;

    /// <summary>
    /// The version of the SDK <c>dotnet</c> runs in <paramref name="directory"/> (its <c>global.json</c> picks it), or
    /// null when it can't be read.
    /// </summary>
    public async Task<string?> SdkVersionAsync(string dotnet, string directory, CancellationToken cancellationToken)
    {
        try
        {
            var (code, output) = await run(dotnet, ["--version"], directory, cancellationToken).ConfigureAwait(false);
            return code == 0 && output.Trim() is { Length: > 0 } version ? version : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Why Start with Hot Reload can't run <paramref name="projectName"/> on a device with the SDK
    /// <paramref name="sdkVersion"/>, or null when it can: <c>dotnet watch --device</c> is the .NET 11 SDK's. An
    /// unknown version is left to <c>dotnet watch</c>, which says what it can't do.
    /// </summary>
    public static string? WatchOnDeviceUnsupportedReason(string? sdkVersion, string projectName) =>
        sdkVersion is not null && Version.TryParse(sdkVersion.Split('-')[0], out var version) && version.Major < WatchOnDeviceSdk
            ? Localizer.Format("msg.mobile.watchNeedsSdk11", "Hot Reload on a device needs the .NET 11 SDK (dotnet watch --device), and {0} builds with the SDK {1}. Start Without Debugging (Ctrl+F5) runs it without Hot Reload.", projectName, sdkVersion)
            : null;

    /// <summary>
    /// The plan of Start with Hot Reload on <paramref name="device"/> (M68d): <c>dotnet watch</c> with the device, in
    /// the project's folder and with the Android SDK's and JDK's locations (<see cref="RunPlan"/>'s), to which
    /// <see cref="RunService.HotReloadPlan"/> adds the rest (the solution's <c>dotnet</c>). Mac Catalyst has no device: it runs on this Mac.
    /// </summary>
    public LaunchPlan WatchPlan(RunService runs, string dotnet, ProjectInfo project, string framework, MobileDevice? device, string? configuration) =>
        runs.HotReloadPlan(project.Path, RunPlan(dotnet, project, framework, device, configuration), commandLineArgs: null, framework,
            device: MobileTargets.PlatformOf(framework) == MobilePlatform.MacCatalyst ? null : device?.Id);

    // ------------------------------------------------------------------ workloads

    /// <summary>The workloads <c>dotnet workload list</c> lists, in <paramref name="directory"/> (its <c>global.json</c> picks the SDK).</summary>
    public async Task<IReadOnlyList<string>?> InstalledWorkloadsAsync(string dotnet, string? directory, CancellationToken cancellationToken)
    {
        try
        {
            var (code, output) = await run(dotnet, ["workload", "list"], directory, cancellationToken).ConfigureAwait(false);
            return code == 0 ? ParseWorkloadList(output) : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The ids in <c>dotnet workload list</c>'s table.</summary>
    public static IReadOnlyList<string> ParseWorkloadList(string output)
    {
        var result = new List<string>();
        var inTable = false;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("---", StringComparison.Ordinal))
            {
                inTable = true;
                continue;
            }

            if (!inTable)
            {
                continue;
            }

            if (line.Length == 0 || line.StartsWith("Use `dotnet workload", StringComparison.Ordinal))
            {
                break;
            }

            var id = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
            if (id.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.'))
            {
                result.Add(id);
            }
        }

        return result;
    }

    // ------------------------------------------------------------------ running

    /// <summary>
    /// The plan that builds, deploys and starts <paramref name="project"/>'s <paramref name="framework"/> on
    /// <paramref name="device"/>: <c>dotnet build -t:Run</c>, with the Android SDK and JDK the IDE found.
    /// </summary>
    public LaunchPlan RunPlan(string dotnet, ProjectInfo project, string framework, MobileDevice? device, string? configuration)
    {
        var locations = MobileTargets.PlatformOf(framework) == MobilePlatform.Android ? Android() : null;
        var arguments = MobileTargets.RunArguments(project.Path, framework, device, configuration, locations);
        return new LaunchPlan(dotnet, string.Join(' ', arguments.Select(Quote)), Path.GetDirectoryName(project.Path)!, AndroidEnvironment(locations), null)
        {
            ArgumentList = arguments,
        };
    }

    /// <summary>
    /// The plan that builds, deploys and starts the app for debugging through local port <paramref name="port"/>, and
    /// the Mono debugger adapter's launch arguments (M20b), or null when the device can't be debugged yet.
    /// </summary>
    public (LaunchPlan Run, Codalus.Debugging.MonoDebugArguments Adapter)? DebugPlan(string dotnet, ProjectInfo project, string framework, MobileDevice? device, string? configuration, int port, bool justMyCode = true)
    {
        if (MobileTargets.DebugArguments(framework, device, port, justMyCode) is not { } debug)
        {
            return null;
        }

        var run = RunPlan(dotnet, project, framework, device, configuration);
        var arguments = run.ArgumentList!.Concat(debug.RunArguments).ToList();
        return (run with { Arguments = string.Join(' ', arguments.Select(Quote)), ArgumentList = arguments }, debug.Adapter);
    }

    /// <summary>
    /// The plan that builds, deploys and starts a CoreCLR app in an iOS simulator for the Codalus debugger (ADR 0115),
    /// and the folder its startup hook reports in; null when such an app can't be debugged on the device yet
    /// (<see cref="MobileTargets.DebugsCoreClr"/>). The hook is copied next to that folder, under a new temporary
    /// folder (<c>Folder</c>, the caller's to remove when the session ends): the app reads it from there, and the
    /// path has none of the IDE's own folder's spaces.
    /// </summary>
    /// <param name="hook">The debugger's startup hook (<c>Codalus.Debugging.StartupHook.dll</c>).</param>
    public (LaunchPlan Run, string WaitFolder, string Folder)? CoreClrDebugPlan(string dotnet, ProjectInfo project, string framework, MobileDevice? device, string? configuration, string hook)
    {
        // A simulator's app is a process of this Mac, held by the startup hook; an iPhone's takes the in-app debugger (IosDevicePlan).
        if (MobileTargets.PlatformOf(framework) != MobilePlatform.iOS || device is not { Kind: MobileDeviceKind.Simulator })
        {
            return null;
        }

        var folder = Directory.CreateTempSubdirectory("codalus-debug-app-").FullName;
        var wait = Directory.CreateDirectory(Path.Combine(folder, "wait")).FullName;
        var copy = Path.Combine(folder, Path.GetFileName(hook));
        File.Copy(hook, copy, overwrite: true);
        var run = RunPlan(dotnet, project, framework, device, configuration);
        var arguments = run.ArgumentList!.Concat(MobileTargets.CoreClrDebugArguments(copy, wait)).ToList();
        return (run with { Arguments = string.Join(' ', arguments.Select(Quote)), ArgumentList = arguments }, wait, folder);
    }

    /// <summary>
    /// The plan that builds and starts a CoreCLR Mac Catalyst app held for the Codalus debugger (M68d,
    /// <see cref="MobileTargets.MacCatalystDebugArguments"/>), and the folder its startup hook reports in: the hook is
    /// copied into a new folder of the app's container (<paramref name="bundleId"/>'s, under <paramref name="home"/>),
    /// <c>Folder</c>, the caller's to remove when the session ends.
    /// </summary>
    public (LaunchPlan Run, string WaitFolder, string Folder) MacCatalystDebugPlan(string dotnet, ProjectInfo project, string framework, string? configuration, string hook, string bundleId, string home)
    {
        var folder = Directory.CreateDirectory(Path.Combine(MobileTargets.MacCatalystContainerTemp(home, bundleId), "codalus-debug-" + Guid.NewGuid().ToString("N")[..12])).FullName;
        var wait = Directory.CreateDirectory(Path.Combine(folder, "wait")).FullName;
        var copy = Path.Combine(folder, Path.GetFileName(hook));
        File.Copy(hook, copy, overwrite: true);
        var arguments = MobileTargets.MacCatalystDebugArguments(project.Path, framework, configuration, copy, wait);
        return (new LaunchPlan(dotnet, string.Join(' ', arguments.Select(Quote)), Path.GetDirectoryName(project.Path)!, AndroidEnvironment(null), null) { ArgumentList = arguments }, wait, folder);
    }

    /// <summary>
    /// The plan that builds, deploys and starts a CoreCLR app on a running Android device or emulator, held by the
    /// debugger's startup hook in <paramref name="waitFolder"/> on the device (ADR 0116).
    /// </summary>
    public LaunchPlan AndroidCoreClrDebugPlan(string dotnet, ProjectInfo project, string framework, MobileDevice device, string? configuration, string hook, string waitFolder)
    {
        var locations = Android();
        var arguments = MobileTargets.AndroidHeldRunArguments(project.Path, framework, device, configuration, locations, hook, waitFolder);
        return new LaunchPlan(dotnet, string.Join(' ', arguments.Select(Quote)), Path.GetDirectoryName(project.Path)!, AndroidEnvironment(locations), null)
        {
            ArgumentList = arguments,
        };
    }

    /// <summary>adb of the Android SDK the IDE found, run to its end within a limit; null when there's no adb.</summary>
    public AdbRunner? Adb(Func<string, IReadOnlyList<string>, TimeSpan, CancellationToken, Task<(int, string)>> run)
    {
        if (Android().Adb is not { } adb)
        {
            return null;
        }

        return async (arguments, limit, ct) =>
        {
            try
            {
                return await run(adb, arguments, limit, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
            {
                return (-1, ex.Message);
            }
        };
    }

    /// <summary>
    /// The plan that builds, installs and starts a CoreCLR app on an iPhone or iPad with the in-app debugger in it
    /// (ADR 0117): the device's run with F5's own build folders, the in-app debugger's framework (<paramref name="debugger"/>)
    /// and the app's environment for it, serving on <paramref name="port"/>.
    /// </summary>
    /// <param name="targetsFolder">Where the IDE's targets file for the build is written.</param>
    public LaunchPlan IosDevicePlan(string dotnet, ProjectInfo project, string framework, MobileDevice device, string? configuration, string debugger, string targetsFolder, int port)
    {
        var run = RunPlan(dotnet, project, framework, device, configuration);
        var targets = IosDeviceDebugging.WriteTargets(targetsFolder);
        // The adapter's log, where it is asked for (CODALUS_CLR_DEBUGGER_LOG): on a device, the app's console.
        var trace = !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable(Codalus.Debugging.CoreClrAdapter.LogVariable));
        var arguments = run.ArgumentList!.Concat(IosDeviceDebugging.RunArguments(debugger, targets, port, configuration, trace)).ToList();
        return run with { Arguments = string.Join(' ', arguments.Select(Quote)), ArgumentList = arguments };
    }

    /// <summary>
    /// The address of this Mac's tunnel to the iPhone or iPad <paramref name="udid"/> (ADR 0117), read again from
    /// devicectl (the tunnel comes up with an install); null when it has none, or isn't connected.
    /// </summary>
    public async Task<string?> TunnelAddressAsync(string udid, CancellationToken cancellationToken) =>
        (await AppleDevicesAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(d => d.Id == udid && d.Kind == MobileDeviceKind.Device)?.TunnelAddress;

    /// <summary>The plan that installs the Android SDK (and a JDK when none is found) through the workload's own target.</summary>
    public LaunchPlan InstallAndroidDependenciesPlan(string dotnet, ProjectInfo project)
    {
        var framework = MobileTargets.FrameworkFor(project, MobilePlatform.Android)
                        ?? throw new InvalidOperationException($"{project.Name} has no Android target framework.");
        var locations = Android();
        var arguments = MobileTargets.InstallAndroidDependenciesArguments(project.Path, framework, locations.Sdk ?? android.DefaultSdkDirectory, locations.Jdk ?? android.DefaultJdkDirectory);
        return new LaunchPlan(dotnet, string.Join(' ', arguments.Select(Quote)), Path.GetDirectoryName(project.Path)!, AndroidEnvironment(locations), null)
        {
            ArgumentList = arguments,
        };
    }

    /// <summary>
    /// The same install as a <see cref="ToolCommand"/> (ADR 0104), to run elevated when the SDK's folder isn't writable.
    /// <paramref name="intermediateFolder"/> keeps the restore's files out of the project: run as an administrator (or
    /// root) they would belong to them, and the user's own builds couldn't replace them.
    /// </summary>
    public ToolCommand InstallAndroidDependenciesCommand(string dotnet, ProjectInfo project, string? intermediateFolder = null)
    {
        var plan = InstallAndroidDependenciesPlan(dotnet, project);
        IReadOnlyList<string> arguments = intermediateFolder is null
            ? plan.ArgumentList!
            : [.. plan.ArgumentList!, "-p:BaseIntermediateOutputPath=" + Path.TrimEndingDirectorySeparator(intermediateFolder) + Path.DirectorySeparatorChar];
        return new ToolCommand(dotnet, arguments) { Environment = plan.Environment, WorkingDirectory = plan.WorkingDirectory };
    }

    /// <summary>
    /// The environment of Android tools and builds: the SDK and JDK the IDE found, and <c>USER</c> (the workload's SDK
    /// installer fails without it, as in some containers).
    /// </summary>
    private static Dictionary<string, string> AndroidEnvironment(AndroidToolchain.Locations? locations)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (locations?.Sdk is { } sdk)
        {
            environment["ANDROID_HOME"] = sdk;
        }

        if (locations?.Jdk is { } jdk)
        {
            environment["JAVA_HOME"] = jdk;
        }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("USER")) && !OperatingSystem.IsWindows())
        {
            environment["USER"] = Environment.UserName;
        }

        return environment;
    }

    private static string Quote(string argument) => argument.Contains(' ', StringComparison.Ordinal) ? "\"" + argument + "\"" : argument;
}

/// <summary>
/// A folder the tools write files to, for the service to read back (devicectl's JSON): this machine's temp folder
/// (<see cref="Local"/>), or a paired machine's (M68c), read through its server.
/// </summary>
public sealed record ToolFiles(string Folder, Func<string, CancellationToken, Task<string?>> ReadAsync, Func<string, CancellationToken, Task> DeleteAsync)
{
    public static ToolFiles Local { get; } = new(
        Path.GetTempPath(),
        static async (path, ct) => File.Exists(path) ? await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) : null,
        static (path, _) =>
        {
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }

            return Task.CompletedTask;
        });

    /// <summary>A file named <paramref name="name"/> in the folder, in the folder's own form.</summary>
    public string PathOf(string name) => Remote.FolderSync.Join(Folder, name);
}
