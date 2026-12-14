using System.Diagnostics;
using System.Reflection;
using System.Threading.Channels;
using Codalus.Platform;

namespace Codalus.Debugging.Tests;

/// <summary>samples/Debugging, copied to a temp folder and built once for the test class.</summary>
public sealed class DebuggeeFixture : IAsyncLifetime
{
    // The real path: on macOS the temp folder is behind a symbolic link, and breakpoints bind by the path the PDB records.
    private readonly string _root = Path.Combine(Codalus.Platform.RealPath.Resolve(Path.GetTempPath()), "codalus-debug-" + Guid.NewGuid().ToString("N"));

    public string Folder => Path.Combine(_root, "Debugging", "Debuggee");

    public string Dll => Path.Combine(Folder, "bin", "Debug", "net11.0", "Debuggee.dll");

    public string Program => Path.Combine(Folder, "Program.cs");

    public string Types => Path.Combine(Folder, "Types.cs");

    public static string RepoRoot =>
        typeof(DebuggeeFixture).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "CodalusRepoRoot").Value!;

    /// <summary>netcoredbg, or null (tests are skipped locally; CI fetches it with eng/get-netcoredbg.sh and fails without it).</summary>
    public static string? Adapter => DebugAdapterLocator.Resolve() ?? (Environment.GetEnvironmentVariable("CI") == "true" ? throw new InvalidOperationException("netcoredbg was not found (run eng/get-netcoredbg.sh).") : null);

    /// <summary>Codalus IDE's CoreCLR adapter (<c>codalus-debughost --clr-dap</c>, M54), the one built with the tests.</summary>
    public static DebugAdapterStartInfo CodalusAdapter() =>
        new(DotnetHost, [Path.Combine(AppContext.BaseDirectory, "codalus-debughost.dll"), CoreClrAdapter.AdapterArgument], AppContext.BaseDirectory);

    /// <summary>The <c>dotnet</c> that runs the tests, by its full path (a bare name is looked up by netcoredbg's process).</summary>
    public static string DotnetHost =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host
            ? host
            : (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
                .Select(d => Path.Combine(d, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
                .First(File.Exists);

    /// <summary>
    /// Runs a freshly built program once without the debugger, and returns how long it took. The Visual Basic and F#
    /// programs are this suite's only net10.0 ones, among the first on a CI runner to start the .NET 10 runtime that
    /// setup installed minutes before. Under netcoredbg, which waits a fixed 5 seconds for the runtime of the program it
    /// started, those cold first starts on a loaded Windows runner ran out all three of the session's starts in 4 of
    /// the last 12 runs (in two of them the F# program, in the same test process, started fine), while of the ~95
    /// sessions of net11.0 programs, on the runtime the test processes themselves run on, one start timed out once.
    /// Started once before, the program's runtime is warm when the debugger starts it.
    /// </summary>
    public static async Task<TimeSpan> RunOnceAsync(string dll, string workingDirectory)
    {
        var watch = Stopwatch.StartNew();
        using var process = Process.Start(new ProcessStartInfo(DotnetHost, ["exec", dll])
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            ProcessTree.Kill(process);
            Assert.Fail($"{dll} didn't end within 2 minutes.");
        }

        Assert.True(process.ExitCode == 0, $"{dll} exited with {process.ExitCode}: {await output}{await error}");
        return watch.Elapsed;
    }

    /// <summary>
    /// netcoredbg on macOS reports every exit code as 0 (a known gap, ADR 0007); elsewhere it is exact. A wrong code says
    /// what the program wrote (<paramref name="output"/>): whether it ran to its end (Linux arm64 CI, run 41547730079,
    /// reported 0 where the program returns 15, and the log couldn't say).
    /// </summary>
    public static void AssertExitCode(int expected, int? actual, string? output = null)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.True(expected == actual, $"The program's exit code was {actual?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "not reported"}, not {expected}. Its output:\n{output ?? "(not captured)"}");
        }
    }

    /// <summary>The 1-based line of the <c>// [name]</c> marker in <paramref name="file"/>.</summary>
    public static int Line(string file, string marker) =>
        Array.FindIndex(File.ReadAllLines(file), l => l.Contains($"// [{marker}]", StringComparison.Ordinal)) + 1 is > 0 and var line
            ? line
            : throw new InvalidOperationException($"No [{marker}] marker in {file}.");

    public ValueTask InitializeAsync() => BuildAsync(_root, "Debugging.slnx");

    /// <summary>
    /// Copies samples/Debugging into <paramref name="root"/> (with the samples' build files and the SDK pin) and builds
    /// <paramref name="solution"/> there; <paramref name="prepare"/> changes the copy first.
    /// </summary>
    internal static async ValueTask BuildAsync(string root, string solution, Action<string>? prepare = null)
    {
        Copy(Path.Combine(RepoRoot, "samples", "Debugging"), Path.Combine(root, "Debugging"));
        File.Copy(Path.Combine(RepoRoot, "samples", "Directory.Build.props"), Path.Combine(root, "Directory.Build.props"));
        Codalus.Tests.FixtureSdk.Pin(root);
        File.Copy(Path.Combine(RepoRoot, "samples", "Directory.Packages.props"), Path.Combine(root, "Directory.Packages.props"));
        prepare?.Invoke(Path.Combine(root, "Debugging"));
        var start = new ProcessStartInfo("dotnet", ["build", Path.Combine(root, "Debugging", solution), "-nologo", "-v", "quiet"])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await output);
    }

    public ValueTask DisposeAsync() => Delete(_root);

    internal static ValueTask Delete(string root)
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return ValueTask.CompletedTask;
    }

    private static void Copy(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.EnumerateDirectories(source).Where(d => Path.GetFileName(d) is not ("bin" or "obj")))
        {
            Copy(directory, Path.Combine(target, Path.GetFileName(directory)));
        }
    }
}

/// <summary>Collects an adapter's events so tests can wait for them.</summary>
internal sealed class EventLog
{
    private readonly Channel<DapEvent> _events = Channel.CreateUnbounded<DapEvent>();
    private readonly List<DapEvent> _all = [];
    private readonly DebugAdapter _adapter;

    public EventLog(DebugAdapter adapter)
    {
        _adapter = adapter;
        adapter.EventReceived += Received;
    }

    private Task Received(DapEvent e)
    {
        lock (_all)
        {
            _all.Add(e);
        }

        _events.Writer.TryWrite(e);
        return Task.CompletedTask;
    }

    /// <summary>
    /// The adapter's state when an event didn't come: whether its process still runs (on Linux, where each of its threads
    /// waits) or ended (its exit code, signal and stderr). On Linux CI (run 48168362068) the CLR adapter's log ended at the
    /// runtime's <c>ExitProcess</c>, with no line from any thread after it, though its end's waits are bounded and a timer
    /// was due to write 10 s later: a crashed adapter and a stuck one looked the same.
    /// </summary>
    private string AdapterState() => " The adapter: " + _adapter.Describe() + AdapterLogTail();

    /// <summary>
    /// The last lines of the Codalus debugger's own log (<c>CODALUS_CLR_DEBUGGER_LOG</c>, which CI sets), when there is one:
    /// what it did last, in the failure itself. On Linux CI (run 49124134337, <c>ClassConstructorEvalTests</c>) the
    /// adapter ended by signal 11 after the program's last output, and its log, the only record of which continue or
    /// callback came last, was only in the shard's artifact, which was gone by the time the failure was read.
    /// </summary>
    private string AdapterLogTail()
    {
        if (Environment.GetEnvironmentVariable("CODALUS_CLR_DEBUGGER_LOG") is not { Length: > 0 } folder || _adapter.ProcessId is not { } id)
        {
            return string.Empty;
        }

        try
        {
            if (Directory.GetFiles(folder, $"clr-dap-*-{id.ToString(System.Globalization.CultureInfo.InvariantCulture)}.log") is not [var file])
            {
                return string.Empty;
            }

            // Shared for writing: the adapter may still have it open.
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var lines = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).TakeLast(30)
                .Select(l => l.Length > 300 ? l[..300] + "…" : l);
            return $" Its log's last lines ({Path.GetFileName(file)}):\n" + string.Join("\n", lines);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $" Its log couldn't be read: {ex.Message}";
        }
    }

    public IReadOnlyList<DapEvent> All
    {
        get
        {
            lock (_all)
            {
                return [.. _all];
            }
        }
    }

    public string Output => string.Concat(All.Where(e => e.Name == DapEvents.Output).Select(e => DebugAdapter.Read(e.Body, DapJsonContext.Default.OutputEvent)?.Output));

    /// <summary>
    /// Waits until the output holds <paramref name="text"/>. What the program writes reaches the adapter through its own
    /// reader of the program's stdout, not in order with the debugger's events, so a stop can be reported before a line
    /// the program wrote just before it (macOS CI, run 43388676941). The adapter's own output (a logpoint's) is in order.
    /// </summary>
    public async Task OutputContainsAsync(string text, int seconds = 30)
    {
        var waited = Stopwatch.StartNew();
        while (!Output.Contains(text, StringComparison.Ordinal))
        {
            if (waited.Elapsed > TimeSpan.FromSeconds(seconds))
            {
                throw new TimeoutException($"No '{text}' in the output after {seconds} s. The output: {Output}");
            }

            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Waits for the next event named one of <paramref name="names"/> (skipping others): its name, and the stop when it's
    /// a <c>stopped</c> event.
    /// </summary>
    public async Task<(string Event, StoppedEvent? Stopped)> NextOfAsync(IReadOnlyList<string> names, int seconds = 60)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (true)
        {
            DapEvent e;
            try
            {
                e = await _events.Reader.ReadAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"None of [{string.Join(", ", names)}]. Events so far: {string.Join(", ", All.Select(x => x.Name + " " + x.Body))}.{AdapterState()}");
            }

            if (names.Contains(e.Name))
            {
                return (e.Name, e.Name == DapEvents.Stopped ? DebugAdapter.Read(e.Body, DapJsonContext.Default.StoppedEvent) : null);
            }
        }
    }

    /// <summary>Waits for the next event named <paramref name="name"/> (skipping others).</summary>
    public async Task<DapEvent> NextAsync(string name, int seconds = 60)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        while (true)
        {
            DapEvent e;
            try
            {
                e = await _events.Reader.ReadAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException($"No '{name}' event. Events so far: {string.Join(", ", All.Select(x => x.Name + " " + x.Body))}.{AdapterState()}");
            }

            if (e.Name == name)
            {
                return e;
            }
        }
    }

    public async Task<StoppedEvent> StoppedAsync(int seconds = 60) =>
        DebugAdapter.Read((await NextAsync(DapEvents.Stopped, seconds)).Body, DapJsonContext.Default.StoppedEvent)!;
}
