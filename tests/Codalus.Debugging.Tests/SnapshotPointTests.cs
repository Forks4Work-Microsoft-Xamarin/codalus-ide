namespace Codalus.Debugging.Tests;

/// <summary>
/// M68b (ADR 0125), on every OS: snapshot points in the Codalus debugger against the real runtime
/// (<c>samples/Debugging/Debuggee --snapshots</c>). A hit is captured in the adapter and the program goes on: the stack,
/// each frame's values with their fields, the listed expressions, then getters while the budget lasts; at most the
/// point's captures; a getter slower than the budget cuts the capture short. Each capture says how long it held the
/// program, which these tests measure against the budget.
/// </summary>
public sealed class SnapshotPointTests(DebuggeeFixture fixture) : IClassFixture<DebuggeeFixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DapJsonContext s_json = DapJsonContext.Default;

    private string Source => Path.Combine(fixture.Folder, "Snapshots.cs");

    private int Line(string marker) => DebuggeeFixture.Line(Source, marker);

    private async Task<(DebugAdapter Adapter, EventLog Events)> StartAsync(params SourceBreakpoint[] breakpoints)
    {
        var adapter = await DebugAdapter.StartAsync(DebuggeeFixture.CodalusAdapter(), Ct);
        try
        {
            var events = new EventLog(adapter);
            await adapter.LaunchAsync(new NetFxDebugArguments(DebuggeeFixture.DotnetHost, ["exec", fixture.Dll, "--snapshots"], fixture.Folder, Type: "coreclr"), s_json.NetFxDebugArguments, Ct);
            await adapter.Initialized.WaitAsync(TimeSpan.FromSeconds(60), Ct);
            await adapter.SetBreakpointsAsync(Source, breakpoints, Ct); // bound once the program's module loads
            await adapter.ConfigurationDoneAsync(Ct);
            return (adapter, events);
        }
        catch
        {
            await adapter.DisposeAsync();
            throw;
        }
    }

    private static List<SnapshotEvent> Snapshots(EventLog events)
    {
        List<SnapshotEvent> list = [.. events.All.Where(e => e.Name == DapEvents.Snapshot).Select(e => DebugAdapter.Read(e.Body, s_json.SnapshotEvent)!)];
        return list;
    }

    private static SnapshotValue Value(IEnumerable<SnapshotValue>? values, string name) =>
        values?.FirstOrDefault(v => v.Name == name) ?? throw new Xunit.Sdk.XunitException($"No value '{name}' in: {string.Join(", ", values?.Select(v => v.Name) ?? [])}");

    [Fact]
    public async Task The_adapter_captures_snapshot_points_itself()
    {
        await using var adapter = await DebugAdapter.StartAsync(DebuggeeFixture.CodalusAdapter(), Ct);
        Assert.True(adapter.Capabilities.SupportsSnapshotPoints);
        Assert.True(((IDebugAdapter)adapter).CapturesSnapshots(1));
    }

    [Fact]
    public async Task A_snapshot_point_captures_the_stack_and_values_and_the_program_goes_on()
    {
        var (adapter, events) = await StartAsync(
            // The largest budget, room for a loaded runner: what's read is the test, not how fast (a session's first
            // capture took 1089 ms at a load of 40 on Linux CI's 4 cores, run 49263669775).
            new SourceBreakpoint(Line("snapshots-add"), Snapshot: new SnapshotOptions(Depth: 1, MaxCaptures: 3, BudgetMilliseconds: SnapshotOptions.MaxBudgetMilliseconds, Expressions: ["line * 2", "order.Code"])),
            new SourceBreakpoint(Line("snapshots-end")));
        await using var _ = adapter;

        // The only stop is the breakpoint after the loop: the snapshot point's five hits didn't stop the program.
        var end = await events.StoppedAsync();
        Assert.Equal("breakpoint", end.Reason);
        Assert.Single(events.All, e => e.Name == DapEvents.Stopped);

        // Three captures (its limit) of the five hits, in order.
        var captures = Snapshots(events);
        Assert.Equal([1, 2, 3], captures.Select(c => c.Capture));
        Assert.Equal([false, false, true], captures.Select(c => c.Last));
        Assert.All(captures, c =>
        {
            Assert.Equal(Line("snapshots-add"), c.Line);
            Assert.Equal(Path.GetFullPath(Source), c.Path, ignoreCase: OperatingSystem.IsWindows());
            Assert.Equal(end.ThreadId, c.ThreadId);
            Assert.False(c.Partial, "a 10 s budget is plenty for this stack");
            Assert.InRange(c.HeldMilliseconds, 0, SnapshotOptions.MaxBudgetMilliseconds);
        });

        // The stack: Add, called by Run, called by Main; each frame's line.
        var second = captures[1];
        Assert.StartsWith("Debuggee.Snapshots.Add", second.Frames[0].Name, StringComparison.Ordinal);
        Assert.Equal(Line("snapshots-add"), second.Frames[0].Line);
        Assert.Contains(second.Frames, f => f.Name.StartsWith("Debuggee.Snapshots.Run", StringComparison.Ordinal) && f.Line == Line("snapshots-loop"));

        // The top frame's arguments and locals: round 1, so line = 3 * 1; the order one level deep, its fields by
        // their properties' names, and the property without a field read by its getter.
        var top = second.Frames[0].Locals;
        Assert.Equal("1", Value(top, "round").Value);
        Assert.Equal("3", Value(top, "line").Value);
        var order = Value(top, "order");
        Assert.Equal("\"A-17\"", Value(order.Children, "Code").Value);
        Assert.Equal("3", Value(order.Children, "Quantity").Value);
        var label = Value(order.Children, "Label");
        Assert.True(label.Getter);
        Assert.Equal("\"A-17 x3\"", label.Value);
        Assert.Null(Value(order.Children, "Code").Children); // one level deep: the string's own members aren't read

        // The caller's values too: total after round 0 (3 * 0 + 4).
        var run = second.Frames.First(f => f.Name.StartsWith("Debuggee.Snapshots.Run", StringComparison.Ordinal));
        Assert.Equal("4", Value(run.Locals, "total").Value);

        // The listed expressions, in the top frame.
        Assert.Equal("6", Value(second.Expressions, "line * 2").Value);
        Assert.Equal("\"A-17\"", Value(second.Expressions, "order.Code").Value);

        await adapter.DisconnectAsync(terminateDebuggee: true, Ct);
    }

    [Fact]
    public async Task A_getter_slower_than_the_budget_cuts_the_capture_short_when_it_returns()
    {
        // A capture at [snapshots-add] first: a session's first capture also pays for the runtime's and the symbols'
        // first reads (about 20 to 50 ms, a second at a load of 40), which isn't what this test measures. The slow
        // point's budget leaves the fields room on a loaded runner (50 ms didn't: no getter was started at a load of 28
        // on Linux CI's 4 cores, run 49258295815), and the getter (3 s) outlasts it whatever the load.
        var (adapter, events) = await StartAsync(
            new SourceBreakpoint(Line("snapshots-add"), Snapshot: new SnapshotOptions(Depth: 1, MaxCaptures: 1, BudgetMilliseconds: SnapshotOptions.MaxBudgetMilliseconds)),
            new SourceBreakpoint(Line("snapshots-slow"), Snapshot: new SnapshotOptions(Depth: 1, MaxCaptures: 1, BudgetMilliseconds: 1000)),
            new SourceBreakpoint(Line("snapshots-end")));
        await using var _ = adapter;

        await events.StoppedAsync();
        var capture = Assert.Single(Snapshots(events), s => s.Line == Line("snapshots-slow"));
        Assert.True(capture.Partial);

        // The fields were read before any getter ran; the slow getter (3 s) was given the budget's rest and stopped.
        var slow = Value(capture.Frames[0].Locals, "slow");
        Assert.Equal("50", Value(slow.Children, "Total").Value); // 3 x (0 + 1 + 2 + 3 + 4) + 5 x 4
        Assert.Contains("time ran out", Value(slow.Children, "Late").Value, StringComparison.Ordinal);

        // The runtime takes the func-eval's abort only when the getter returns, on Windows as on Linux (CI run
        // 49254000820 held a 500 ms getter's capture 799 ms on a loaded Windows runner): the program is held past the
        // budget until then, and then goes on.
        Assert.InRange(capture.HeldMilliseconds, 1000, 10_000);

        await adapter.DisconnectAsync(terminateDebuggee: true, Ct);
    }

    [Fact]
    public async Task A_getter_that_outlasts_the_abort_doesnt_leave_the_program_stopped_when_it_returns()
    {
        // The capture gives up on a getter still running after both aborts (10 s, past the budget and the aborts' 3 s
        // waits; a 3 s getter did that at a load of 57 on Windows CI, run 49500745771), and the program runs on. The
        // getter's late return stopped the program in a callback nobody continued, so it never reached the next line.
        var (adapter, events) = await StartAsync(
            new SourceBreakpoint(Line("snapshots-add"), Snapshot: new SnapshotOptions(Depth: 1, MaxCaptures: 1, BudgetMilliseconds: SnapshotOptions.MaxBudgetMilliseconds)),
            new SourceBreakpoint(Line("snapshots-stubborn"), Snapshot: new SnapshotOptions(Depth: 1, MaxCaptures: 1, BudgetMilliseconds: 1000)),
            new SourceBreakpoint(Line("snapshots-after")));
        await using var _ = adapter;

        var stopped = await events.StoppedAsync(seconds: 90);
        Assert.Equal("breakpoint", stopped.Reason);
        var capture = Assert.Single(Snapshots(events), s => s.Line == Line("snapshots-stubborn"));
        Assert.True(capture.Partial);
        Assert.Contains("time ran out", Value(Value(capture.Frames[0].Locals, "stubborn").Children, "Late").Value, StringComparison.Ordinal);

        await adapter.DisconnectAsync(terminateDebuggee: true, Ct);
    }

    [Fact]
    public async Task A_snapshot_point_with_a_condition_captures_only_the_hits_it_matches()
    {
        var (adapter, events) = await StartAsync(
            new SourceBreakpoint(Line("snapshots-add"), Condition: "round % 2 == 0", Snapshot: new SnapshotOptions(Depth: 0)),
            new SourceBreakpoint(Line("snapshots-end")));
        await using var _ = adapter;

        await events.StoppedAsync();
        var captures = Snapshots(events);
        Assert.Equal(["0", "2", "4"], captures.Select(c => Value(c.Frames[0].Locals, "round").Value));

        // Depth 0: the values without their members.
        Assert.All(captures, c => Assert.Null(Value(c.Frames[0].Locals, "order").Children));

        await adapter.DisconnectAsync(terminateDebuggee: true, Ct);
    }
}
