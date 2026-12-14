using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Codalus.Debugging.Host.NetFx;
using Codalus.Platform;

namespace Codalus.Debugging.Tests;

/// <summary>
/// M68's spike (D60 (1), ADR 0123): data breakpoints in the Codalus debugger, against the real runtime
/// (<c>samples/Debugging/DataBreakpointsDebuggee</c>). Where the runtime reports them (Windows x64 and x86), a watched
/// field and a watched array element stop the program at each write that changes them: before a compacting collection,
/// after it, and on a thread started after they were set; writes beside them and a write of the same value don't, and
/// the watched object stays pinned where it is through the collection. Everywhere else the debugger refuses, with the
/// reason. Each platform runs one side or the other, never neither: there's no prerequisite to skip without.
/// </summary>
public sealed class DataBreakpointTests(DataBreakpointTests.Fixture fixture) : IClassFixture<DataBreakpointTests.Fixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DapJsonContext s_json = DapJsonContext.Default;

    /// <summary>Whether this machine's runtime reports data breakpoints, as the debugger decides it (its x64 or x86 build on Windows, not emulated).</summary>
    private static bool Supported => DataBreakpoints.Unavailable(OperatingSystem.IsWindows(), RuntimeInformation.ProcessArchitecture, RuntimeInformation.OSArchitecture, desktopClr: false, device: false) is null;

    private static string Platform => $"{RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}";

    private string Program => Path.Combine(fixture.Root, "Debugging", "DataBreakpointsDebuggee", "Program.cs");

    private int Line(string marker) => DebuggeeFixture.Line(Program, marker);

    [Fact]
    public async Task A_watched_field_and_element_stop_the_program_at_each_change_through_a_compacting_gc_and_on_a_later_thread()
    {
        Assert.SkipUnless(Supported, $"The runtime reports data breakpoints only on Windows x64 and x86; on {Platform} the refusal's test runs instead.");
        var (adapter, events, stop) = await StartAsync();
        await using var _ = adapter;
        Assert.True(adapter.Capabilities.SupportsDataBreakpoints);
        var main = stop.ThreadId!.Value;
        var locals = await LocalsAsync(adapter, main);

        var value = await adapter.DataBreakpointInfoAsync(locals["counter"].VariablesReference, "Value", Ct);
        var element = await adapter.DataBreakpointInfoAsync(locals["numbers"].VariablesReference, "[2]", Ct);
        Assert.NotNull(value.DataId);
        Assert.NotNull(element.DataId);
        Assert.Equal(["write"], value.AccessTypes!);
        var set = await adapter.SetDataBreakpointsAsync([new DataBreakpoint(value.DataId!), new DataBreakpoint(element.DataId!)], Ct);
        Assert.All(set, b => Assert.True(b.Verified, b.Message));

        // Each change, in order: where the write was (the stop is just after it), on which thread, and what it says.
        var timings = new List<string>();
        async Task<StoppedEvent> NextHitAsync(string marker, string change)
        {
            var watch = Stopwatch.StartNew();
            await adapter.ContinueAsync(main, Ct);
            var hit = await events.StoppedAsync();
            timings.Add(string.Create(CultureInfo.InvariantCulture, $"{marker}: {watch.Elapsed.TotalMilliseconds:F0} ms from continue to the stop"));
            Assert.Equal("data breakpoint", hit.Reason);
            Assert.Contains(change, hit.Description, StringComparison.Ordinal);
            var top = (await adapter.StackTraceAsync(hit.ThreadId!.Value, 1, Ct)).StackFrames[0];
            Assert.InRange(top.Line, Line(marker), Line(marker) + 1);
            return hit;
        }

        var first = await NextHitAsync("data-write-1", "Value changed from 0 to 1");
        Assert.Equal(new[] { set[0].Id!.Value }, first.HitBreakpointIds);
        var second = await NextHitAsync("data-element", "[2] changed from 0 to 20");
        Assert.Equal(new[] { set[1].Id!.Value }, second.HitBreakpointIds);
        await NextHitAsync("data-write-2", "Value changed from 1 to 2"); // after the compacting collection
        var later = await NextHitAsync("data-write-3", "Value changed from 2 to 3"); // the thread started since
        Assert.NotEqual(main, later.ThreadId);

        // The same value written again isn't a change: the program runs to its end, and the counter, pinned,
        // stayed where it was through the collection.
        await adapter.ContinueAsync(later.ThreadId!.Value, Ct);
        await events.OutputContainsAsync("data done 3 20 5 moved False");
        await events.NextAsync(DapEvents.Terminated);
        Report($"Data breakpoints on {Platform}", timings);
    }

    [Fact]
    public async Task A_fifth_data_breakpoint_is_refused_with_the_cpus_limit()
    {
        Assert.SkipUnless(Supported, $"The runtime reports data breakpoints only on Windows x64 and x86; on {Platform} the refusal's test runs instead.");
        var (adapter, _, stop) = await StartAsync();
        await using var _ = adapter;
        var locals = await LocalsAsync(adapter, stop.ThreadId!.Value);
        var counter = locals["counter"].VariablesReference;
        var numbers = locals["numbers"].VariablesReference;
        var ids = new List<string>();
        foreach (var (reference, name) in new[] { (counter, "Value"), (counter, "Other"), (numbers, "[0]"), (numbers, "[1]"), (numbers, "[2]") })
        {
            ids.Add((await adapter.DataBreakpointInfoAsync(reference, name, Ct)).DataId!);
        }

        var set = await adapter.SetDataBreakpointsAsync([.. ids.Select(id => new DataBreakpoint(id))], Ct);
        Assert.All(set.Take(4), b => Assert.True(b.Verified, b.Message));
        Assert.False(set[4].Verified);
        Assert.Equal("The CPU watches 4 addresses at once, and 4 are watched: remove one first.", set[4].Message);

        // Removing one makes room: the set kept its four, then the fifth is set in its place.
        set = await adapter.SetDataBreakpointsAsync([.. ids.Skip(1).Select(id => new DataBreakpoint(id))], Ct);
        Assert.All(set, b => Assert.True(b.Verified, b.Message));
    }

    [Fact]
    public async Task Where_the_runtime_has_no_data_breakpoints_the_debugger_says_why_instead_of_setting_nothing()
    {
        Assert.SkipWhen(Supported, $"On {Platform} the runtime reports data breakpoints: the breakpoints' tests run instead.");
        var (adapter, events, stop) = await StartAsync();
        await using var _ = adapter;
        Assert.False(adapter.Capabilities.SupportsDataBreakpoints);
        var locals = await LocalsAsync(adapter, stop.ThreadId!.Value);

        var info = await adapter.DataBreakpointInfoAsync(locals["counter"].VariablesReference, "Value", Ct);
        Assert.Null(info.DataId);
        var reason = DataBreakpoints.Unavailable(OperatingSystem.IsWindows(), RuntimeInformation.ProcessArchitecture, RuntimeInformation.OSArchitecture, desktopClr: false, device: false);
        Assert.Equal(reason, info.Description);
        Assert.StartsWith(
            OperatingSystem.IsWindows()
                ? RuntimeInformation.OSArchitecture == Architecture.Arm64 && RuntimeInformation.ProcessArchitecture != Architecture.Arm64 ? "Data breakpoints aren't available for" : "The .NET runtime reports data breakpoints only on Windows x64 and x86: its"
                : "The .NET runtime reports data breakpoints only on Windows x64 and x86: on " + (OperatingSystem.IsMacOS() ? "macOS" : "Linux"),
            info.Description,
            StringComparison.Ordinal);

        // A data ID it never gave is refused with the same reason, and the program runs to its end, unwatched: the
        // collection moved the counter, as nothing pinned it.
        var set = await adapter.SetDataBreakpointsAsync([new DataBreakpoint("1/Value")], Ct);
        Assert.False(Assert.Single(set).Verified);
        Assert.Equal(reason, set[0].Message);
        await adapter.ContinueAsync(stop.ThreadId!.Value, Ct);
        await events.OutputContainsAsync("data done 3 20 5 moved True");
        await events.NextAsync(DapEvents.Terminated);
    }

    [Fact]
    public async Task The_fixture_moves_the_counter_in_its_collection_when_nothing_pins_it()
    {
        // What the pinned run's "moved False" is measured against: without the debugger the collection moves it.
        var output = await RunAsync();
        Assert.Contains("data done 3 20 5 moved True", output, StringComparison.Ordinal);
    }

    private async Task<(DebugAdapter Adapter, EventLog Events, StoppedEvent Stop)> StartAsync()
    {
        var adapter = await DebugAdapter.StartAsync(DebuggeeFixture.CodalusAdapter(), Ct);
        try
        {
            var events = new EventLog(adapter);
            await adapter.LaunchAsync(new NetFxDebugArguments(DebuggeeFixture.DotnetHost, ["exec", fixture.Dll], fixture.Root, Type: "coreclr"), s_json.NetFxDebugArguments, Ct);
            await adapter.Initialized.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            await adapter.SetBreakpointsAsync(Program, [new SourceBreakpoint(Line("data-set"))], Ct);
            await adapter.ConfigurationDoneAsync(Ct);
            var stop = await events.StoppedAsync();
            Assert.Equal("breakpoint", stop.Reason);
            return (adapter, events, stop);
        }
        catch
        {
            await adapter.DisposeAsync();
            throw;
        }
    }

    private static async Task<Dictionary<string, Variable>> LocalsAsync(DebugAdapter adapter, int thread)
    {
        var frames = (await adapter.StackTraceAsync(thread, 1, Ct)).StackFrames;
        var scopes = await adapter.ScopesAsync(frames[0].Id, Ct);
        var locals = (await adapter.VariablesAsync(scopes[0].VariablesReference, Ct)).ToDictionary(v => v.Name);
        Assert.True(locals.ContainsKey("counter"), $"{frames[0].Name} at line {frames[0].Line}: scopes {string.Join(", ", scopes.Select(s => s.Name))}; locals {string.Join(", ", locals.Keys)}");
        return locals;
    }

    private async Task<string> RunAsync()
    {
        using var process = Process.Start(new ProcessStartInfo(DebuggeeFixture.DotnetHost, ["exec", fixture.Dll])
        {
            WorkingDirectory = fixture.Root,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        })!;
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            ProcessTree.Kill(process);
            throw;
        }

        return await output;
    }

    /// <summary>What each hit took, from the continue to the stop: in the test's output and the CI job's summary (orientation, not a budget).</summary>
    private static void Report(string title, List<string> lines)
    {
        var text = $"### {title}\n\n" + string.Join("\n", lines.Select(l => "- " + l)) + "\n";
        TestContext.Current.SendDiagnosticMessage(text);
        Console.WriteLine(text);
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
        {
            File.AppendAllText(summary, text + Environment.NewLine);
        }
    }

    /// <summary><c>samples/Debugging</c>'s <c>DataBreakpoints.slnx</c>, copied to a temp folder and built once for the class.</summary>
    public sealed class Fixture : IAsyncLifetime
    {
        public string Root { get; } = Path.Combine(RealPath.Resolve(Path.GetTempPath()), "codalus-data-breakpoints-" + Guid.NewGuid().ToString("N"));

        public string Dll => Path.Combine(Root, "Debugging", "DataBreakpointsDebuggee", "bin", "Debug", "net11.0", "DataBreakpointsDebuggee.dll");

        public ValueTask InitializeAsync() => DebuggeeFixture.BuildAsync(Root, "DataBreakpoints.slnx");

        public ValueTask DisposeAsync() => DebuggeeFixture.Delete(Root);
    }
}
