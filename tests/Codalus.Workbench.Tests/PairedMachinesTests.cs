using Codalus.Platform;
using Codalus.Workbench.Mobile;
using Codalus.Workbench.Remote;

namespace Codalus.Workbench.Tests;

/// <summary>
/// Machines paired for device runs (M68c): <c>codalus-server</c> started on this machine stands in for the Mac, with a
/// home of the test's own, a stand-in Android SDK whose <c>adb</c> answers with recorded output, and a stand-in
/// <c>xcrun</c> first on its PATH, so nothing lists this machine's real devices.
/// </summary>
public sealed class PairedMachinesTests : IDisposable
{
    private readonly string _root;
    private readonly string _home;
    private readonly string _sdk;
    private readonly string _bin;

    public PairedMachinesTests()
    {
        _root = Path.Combine(RealPath.Resolve(Path.GetTempPath()), "paired-" + Guid.NewGuid().ToString("N")[..8]);
        _home = Path.Combine(_root, "home");
        _sdk = Path.Combine(_root, "sdk");
        _bin = Path.Combine(_root, "bin");
        Directory.CreateDirectory(_home);
        Directory.CreateDirectory(_bin);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Script(string path, string body)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\n" + body.ReplaceLineEndings("\n"));
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The stand-in Mac: the local server with this test's home, SDK and tools.</summary>
    private async Task<RemoteSession> ConnectAsync(RemoteTargetSpec spec, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["HOME"] = _home,
            ["ANDROID_HOME"] = _sdk,
            ["PATH"] = _bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
        };
        var connection = await RemoteConnection.StartAsync(
            new RemoteTransport("dotnet", [RemoteServerTests.ServerDll, "--stdio"], "local server") { Environment = environment },
            RemoteServerTests.ServerVersion,
            cancellationToken);
        return RemoteSession.Over(spec, connection);
    }

    private void StandInTools()
    {
        // `adb devices -l` as a real adb wrote it (MobileTests' recording), an iPhone simulator list with none.
        Script(Path.Combine(_sdk, "platform-tools", "adb"), """
            if [ "$1" = devices ]; then
              printf 'List of devices attached\n0a1b2c3d               device usb:1-2 product:husky model:Pixel_8_Pro device:husky transport_id:3\n\n'
              exit 0
            fi
            exit 1
            """);
        Script(Path.Combine(_bin, "xcrun"), """
            if [ "$1" = simctl ]; then printf '{ "devices" : { } }\n'; exit 0; fi
            exit 1
            """);
    }

    /// <summary>
    /// The paired machine's one phone. The stand-in server runs on this machine, so on a Mac the machine also lists
    /// itself for Mac Catalyst (M68d), tagged with the machine and named for the platform (macOS CI, run 49417654063).
    /// </summary>
    private static MobileDevice OnlyPhone(IReadOnlyList<MobileDevice> devices)
    {
        if (OperatingSystem.IsMacOS())
        {
            var mac = Assert.Single(devices, d => d.Platform == MobilePlatform.MacCatalyst);
            Assert.Equal((MobileTargets.ThisMacId, MobileDeviceKind.ThisMac, "local", "Mac Catalyst"), (mac.Id, mac.Kind, mac.Machine, mac.Name));
            Assert.Equal("local|" + MobileTargets.ThisMacId, mac.SelectionKey);
            devices = [.. devices.Where(d => d != mac)];
        }

        return Assert.Single(devices);
    }

    [Fact]
    public async Task A_paired_machines_devices_are_listed_with_this_machines_tagged_with_it()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The stand-in adb and xcrun are shell scripts.");
        StandInTools();
        await using var paired = new PairedMachines(null, ConnectAsync);
        var machine = await paired.PairAsync("local", null, Ct);
        Assert.Same(machine, Assert.Single(paired.Machines));
        Assert.Null(machine.Problem);

        var devices = await paired.DevicesAsync(Ct);
        Assert.True(machine.Problem is null, machine.Problem);
        var phone = OnlyPhone(devices);
        Assert.Equal(("0a1b2c3d", MobilePlatform.Android, "local", machine.Name), (phone.Id, phone.Platform, phone.Machine, phone.MachineName));
        Assert.Equal("local|0a1b2c3d", phone.SelectionKey);
        Assert.Contains(machine.Name, phone.Label, StringComparison.Ordinal);
        Assert.Same(machine, paired.Of(phone));
        Assert.Null(paired.Of(phone with { Machine = null }));

        // Next to this machine's devices, after them; a choice of it is kept by machine and id.
        var here = new MobileService(PlatformKind.Linux, new AndroidToolchain(PlatformKind.Linux, _ => null, _home, _ => false, _ => []), (_, _, _, _) => Task.FromResult((1, "")), (_, _, _) => false)
        {
            PairedDevices = paired.DevicesAsync,
        };
        var listed = await here.RefreshAsync(Ct);
        var listedPhone = OnlyPhone(listed);
        Assert.Equal("local|0a1b2c3d", listedPhone.SelectionKey);
        here.Select(listedPhone);
        Assert.Equal("local|0a1b2c3d", here.Selections[nameof(MobilePlatform.Android)]);
        Assert.Equal(listedPhone, here.DeviceFor(MobilePlatform.Android));
    }

    [Fact]
    public async Task A_tool_file_that_wasnt_written_there_reads_as_none_and_deleting_it_is_nothing()
    {
        // On a Mac, devicectl's JSON file is deleted after each list, written or not: a delete the server answers
        // "not found" lost the machine's whole list, its Android devices too (macOS CI, run 49303567468).
        await using var paired = new PairedMachines(null, ConnectAsync);
        var machine = await paired.PairAsync("local", null, Ct);
        var session = await machine.ConnectAsync(null, Ct);
        var files = (await machine.MobileServiceAsync(session, Ct)).ToolFiles;
        var missing = files.PathOf("codalus-devicectl-never-written.json");
        Assert.Null(await files.ReadAsync(missing, Ct));
        await files.DeleteAsync(missing, Ct);

        File.WriteAllText(missing, "{}");
        Assert.Equal("{}", await files.ReadAsync(missing, Ct));
        await files.DeleteAsync(missing, Ct);
        Assert.False(File.Exists(missing));
    }

    [Fact]
    public async Task A_paired_machines_tools_run_there_and_a_folder_is_copied_under_its_cache()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The stand-in machine's tools are run with sh.");
        await using var paired = new PairedMachines(null, ConnectAsync);
        var machine = await paired.PairAsync("local", null, Ct);

        // Standard output, then standard error, and the exit code, as a tool run here.
        var (code, output) = await machine.RunAsync("sh", ["-c", "echo out; echo err 1>&2; exit 3"], null, Ct);
        Assert.Equal(3, code);
        Assert.Equal("out\nerr\n", output.ReplaceLineEndings("\n"));
        var (_, home) = await machine.RunAsync("sh", ["-c", "echo $HOME"], null, Ct);
        Assert.Equal(_home, home.Trim());

        var local = Path.Combine(_root, "Contoso.App");
        Directory.CreateDirectory(Path.Combine(local, "obj"));
        File.WriteAllText(Path.Combine(local, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(Path.Combine(local, "obj", "project.assets.json"), "{}");
        var (copy, result) = await machine.SyncAsync(local, Setup.EnvironmentCheck.RunProcessAsync, null, Ct);
        var cache = OperatingSystem.IsMacOS() ? Path.Combine(_home, "Library", "Caches", "Codalus", "paired") : Path.Combine(_home, ".cache", "codalus", "paired");
        Assert.Equal(cache, Path.GetDirectoryName(copy));
        Assert.StartsWith("Contoso.App-", Path.GetFileName(copy), StringComparison.Ordinal);
        Assert.Equal(1, result.Sent);
        Assert.True(File.Exists(Path.Combine(copy, "App.csproj")));
        Assert.False(Directory.Exists(Path.Combine(copy, "obj")));

        // Another checkout with the same folder name gets a copy of its own.
        var other = Path.Combine(_root, "elsewhere", "Contoso.App");
        Directory.CreateDirectory(other);
        var session = await machine.ConnectAsync(null, Ct);
        Assert.NotEqual(copy, machine.CopyFolder(session, other));
        Assert.Equal(copy, machine.CopyFolder(session, local + Path.DirectorySeparatorChar));
    }

    [Fact]
    public async Task A_machine_that_cant_be_reached_isnt_paired_and_a_paired_one_says_why_it_has_no_devices()
    {
        var reachable = false;
        Task<RemoteSession> Connect(RemoteTargetSpec spec, IProgress<string>? progress, CancellationToken ct) =>
            reachable ? ConnectAsync(spec, progress, ct) : Task.FromException<RemoteSession>(new IOException("ssh: connect to host mac port 22: No route to host"));

        await using var paired = new PairedMachines(null, Connect);
        var error = await Assert.ThrowsAsync<IOException>(() => paired.PairAsync("ada@mac", null, Ct));
        Assert.Contains("No route to host", error.Message, StringComparison.Ordinal);
        Assert.Empty(paired.Machines);

        reachable = true;
        var machine = await paired.PairAsync("ada@mac", null, Ct);
        Assert.Equal(("ssh:ada@mac", "ada@mac"), (machine.Key, machine.Name));
        await machine.DisposeAsync();
        reachable = false;
        Assert.Empty(await paired.DevicesAsync(Ct));
        Assert.Contains("No route to host", machine.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_without_debugging_on_a_paired_device_copies_the_solution_and_builds_the_copy_there()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The stand-in machine's dotnet, adb and xcrun are shell scripts.");
        StandInTools();

        // That machine's dotnet: says where it ran, with what, and how the run's variables came through.
        Script(Path.Combine(_bin, "dotnet"), """
            echo "cwd=$PWD"
            for a in "$@"; do echo "arg=$a"; done
            echo "android=$ANDROID_HOME" 1>&2
            exit 0
            """);
        var solution = Path.Combine(_root, "Contoso");
        var project = Path.Combine(solution, "src", "Contoso.App", "Contoso.App.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(Path.Combine(solution, "Contoso.slnx"), "<Solution />");
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(project)!, "MainPage.cs"), "class MainPage {}");

        await using var paired = new PairedMachines(null, ConnectAsync);
        var machine = await paired.PairAsync("local", null, Ct);
        var listed = await paired.DevicesAsync(Ct);
        Assert.True(machine.Problem is null, machine.Problem);
        var phone = OnlyPhone(listed);
        var info = new Codalus.Projects.Protocol.ProjectInfo(project, "Contoso.App", Codalus.Projects.Protocol.ProjectStates.Loaded, null, ["net10.0-android"], "Exe", [], [], [], true) { UsesMaui = true };
        var run = await machine.PrepareRunAsync(info, solution, Setup.EnvironmentCheck.RunProcessAsync, null, Ct);
        Assert.Equal(3, run.Copied.Sent);
        Assert.Equal(solution, run.Paths.LocalRoot);
        var remoteProject = run.Paths.ToRemote(project);
        Assert.Equal(remoteProject, run.Project.Path);
        Assert.True(File.Exists(remoteProject));

        // The stand-in dotnet (run.Dotnet is the server's own, the real one here; the server starts "dotnet" as its own too).
        Assert.False(string.IsNullOrEmpty(run.Dotnet));
        var plan = run.Remap(run.Service.RunPlan(Path.Combine(_bin, "dotnet"), run.Project, "net10.0-android", phone, "Debug"));
        var output = new Output.OutputService();
        using var runs = new Build.RunService(null!, output, _ => { });
        var program = await runs.StartPlanOnAsync(project, "Contoso.App", plan, run.Launcher, machine.Name, Ct);
        Assert.Contains(program, runs.Running);
        var code = await program.Exited.WaitAsync(TimeSpan.FromMinutes(1), Ct);
        await WaitUntilAsync(() => !runs.Running.Contains(program));
        var text = program.Channel!.GetText();
        Assert.True(code == 0, text);
        Assert.Contains("cwd=" + Path.GetDirectoryName(remoteProject), text, StringComparison.Ordinal);
        Assert.Contains("arg=" + remoteProject, text, StringComparison.Ordinal);
        Assert.Contains("arg=-t:Run", text, StringComparison.Ordinal);
        Assert.Contains("arg=-p:AdbTarget=-s 0a1b2c3d", text, StringComparison.Ordinal);
        Assert.Contains("arg=-p:AndroidSdkDirectory=" + _sdk, text, StringComparison.Ordinal);
        Assert.Contains("android=" + _sdk, text, StringComparison.Ordinal);
        Assert.Contains("on " + machine.Name + " has exited with code 0", text, StringComparison.Ordinal);
        Assert.Equal(machine.Name, program.Machine);

        // The debugger's map: the copy's sources are this machine's.
        var map = run.Paths.SourceMap();
        Assert.Equal(Path.Combine(Path.GetDirectoryName(project)!, "MainPage.cs"), map.ToLocal(Path.GetDirectoryName(remoteProject) + "/MainPage.cs"));
        Assert.Equal(Path.GetDirectoryName(remoteProject) + "/MainPage.cs", map.ToRemote(Path.Combine(Path.GetDirectoryName(project)!, "MainPage.cs")));
    }

    [Fact]
    public async Task Start_with_Hot_Reload_on_a_paired_device_watches_the_copy_there_and_a_saved_file_goes_to_it()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The stand-in machine's dotnet, adb and xcrun are shell scripts.");
        StandInTools();

        // That machine's dotnet: its SDK's version, and dotnet watch saying where it runs, with what, then watching.
        Script(Path.Combine(_bin, "dotnet"), """
            if [ "$1" = --version ]; then echo 11.0.101; exit 0; fi
            echo "cwd=$PWD"
            for a in "$@"; do echo "arg=$a"; done
            echo "dotnet watch : Waiting for changes"
            exit 0
            """);
        var solution = Path.Combine(_root, "Contoso");
        var project = Path.Combine(solution, "src", "Contoso.App", "Contoso.App.csproj");
        var page = Path.Combine(Path.GetDirectoryName(project)!, "MainPage.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(Path.Combine(solution, "Contoso.slnx"), "<Solution />");
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.WriteAllText(page, "class MainPage {}");

        await using var paired = new PairedMachines(null, ConnectAsync);
        var machine = await paired.PairAsync("local", null, Ct);
        var phone = OnlyPhone(await paired.DevicesAsync(Ct));
        var info = new Codalus.Projects.Protocol.ProjectInfo(project, "Contoso.App", Codalus.Projects.Protocol.ProjectStates.Loaded, null, ["net11.0-android"], "Exe", [], [], [], true) { UsesMaui = true };
        var run = await machine.PrepareRunAsync(info, solution, Setup.EnvironmentCheck.RunProcessAsync, null, Ct);
        var remoteProject = run.Paths.ToRemote(project);
        Assert.Equal("11.0.101", await run.Service.SdkVersionAsync(Path.Combine(_bin, "dotnet"), Path.GetDirectoryName(remoteProject)!, Ct));

        var output = new Output.OutputService();
        using var runs = new Build.RunService(null!, output, _ => { });
        var plan = run.WatchPlan(runs, "net11.0-android", phone with { Machine = null, MachineName = null }, "Debug") with { FileName = Path.Combine(_bin, "dotnet") };
        var program = await runs.StartPlanOnAsync(project, "Contoso.App", plan, run.Launcher, machine.Name, Ct, hotReload: true);
        var session = Assert.IsType<Build.HotReloadSession>(program.HotReload);
        await program.Exited.WaitAsync(TimeSpan.FromMinutes(1), Ct);
        await WaitUntilAsync(() => !runs.Running.Contains(program));
        var text = program.Channel!.GetText();
        Assert.Contains("cwd=" + Path.GetDirectoryName(remoteProject), text, StringComparison.Ordinal);
        Assert.Contains("arg=watch", text, StringComparison.Ordinal);
        Assert.Contains("arg=" + remoteProject, text, StringComparison.Ordinal);
        Assert.Contains("arg=--device", text, StringComparison.Ordinal);
        Assert.Contains("arg=0a1b2c3d", text, StringComparison.Ordinal);
        Assert.Contains("arg=--non-interactive", text, StringComparison.Ordinal);
        Assert.True(session.Started.IsCompleted, text); // its output fed the run's Hot Reload session

        // A file saved here goes to the copy, where dotnet watch sees it; build output and files outside the copy don't.
        File.WriteAllText(page, "class MainPage { int _count; }");
        Assert.True(await run.SendAsync(page, Ct));
        Assert.Equal("class MainPage { int _count; }", File.ReadAllText(run.Paths.ToRemote(page)));
        var built = Path.Combine(Path.GetDirectoryName(project)!, "obj", "x.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(built)!);
        File.WriteAllText(built, "//");
        Assert.False(await run.SendAsync(built, Ct));
        Assert.False(File.Exists(run.Paths.ToRemote(built)));
        Assert.False(await run.SendAsync(Path.Combine(_root, "elsewhere.cs"), Ct));
    }

    [Fact]
    public async Task Stop_ends_a_paired_machines_run_there()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The stand-in machine's tools are run with sh.");
        await using var paired = new PairedMachines(null, ConnectAsync);
        var machine = await paired.PairAsync("local", null, Ct);
        var session = await machine.ConnectAsync(null, Ct);
        var marker = Path.Combine(_root, "ended");
        var plan = new Build.LaunchPlan("sh", "", _root, new Dictionary<string, string>(), null) { ArgumentList = ["-c", "echo started; trap 'touch " + marker + "; exit 9' TERM; while true; do sleep 0.1; done"] };
        var output = new Output.OutputService();
        using var runs = new Build.RunService(null!, output, _ => { });
        var program = await runs.StartPlanOnAsync("key", "Loop", plan, machine.Launcher(session), machine.Name, Ct);
        await WaitUntilAsync(() => program.Channel!.GetText().Contains("started", StringComparison.Ordinal));
        await program.StopAsync();
        await program.Exited.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await WaitUntilAsync(() => !runs.Running.Contains(program));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(30), "The condition didn't hold within 30 s.");
            await Task.Delay(20, Ct);
        }
    }

    [Theory]
    [InlineData("ada@mac", "ssh:ada@mac")]
    [InlineData("  mac  ", "ssh:mac")]
    [InlineData("ssh:ada@mac", "ssh:ada@mac")]
    [InlineData("ssh://ada@mac:2222", "ssh:ada@mac:2222")]
    [InlineData("local", "local")]
    [InlineData("", null)]
    public void A_target_is_read_as_the_pair_command_takes_it(string text, string? key)
    {
        var paired = new PairedMachines(null, (_, _, _) => throw new InvalidOperationException());
        Assert.Equal(key, paired.Parse(text)?.ToString());
    }
}
