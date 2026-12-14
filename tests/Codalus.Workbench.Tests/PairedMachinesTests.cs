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
        var phone = Assert.Single(devices);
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
        Assert.Equal("local|0a1b2c3d", Assert.Single(listed).SelectionKey);
        here.Select(listed[0]);
        Assert.Equal("local|0a1b2c3d", here.Selections[nameof(MobilePlatform.Android)]);
        Assert.Equal(listed[0], here.DeviceFor(MobilePlatform.Android));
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
