using Codalus.Debugging.Recording;

namespace Codalus.Debugging.Tests;

/// <summary>
/// M67a (ADR 0122): Step Back in the Codalus debugger. A program launched with recording on loads the call recorder; at a
/// breakpoint, <c>stepBack</c> shows the stopped thread's newest recorded call, its stack rebuilt from the recording,
/// each frame where it was (a caller at its call) and its arguments and returned value as they were; stepping back and
/// forward walks the calls, Step Out goes to where a call returns, and Return to Live (or a step past the newest) shows
/// the live program again, which then runs on. The recorder comes from <c>eng/build-recorder.sh</c>: the test skips
/// without it locally and fails without it in CI.
/// </summary>
public sealed class RecordedHistoryTests(RecorderTests.Fixture fixture) : IClassFixture<RecorderTests.Fixture>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DapJsonContext s_json = DapJsonContext.Default;

    private string Program => Path.Combine(fixture.Root, "Debugging", "RecorderDebuggee", "Program.cs");

    [Fact]
    public async Task Step_back_shows_the_recorded_calls_before_a_stop_with_their_values_and_return_to_live_runs_on()
    {
        var library = RecorderTests.Library;
        Assert.SkipWhen(library is null, RecorderTests.SkipReason);

        var host = Path.Combine(AppContext.BaseDirectory, "codalus-debughost.dll");
        await using var adapter = await DebugAdapter.StartAsync(
            new DebugAdapterStartInfo(DebuggeeFixture.DotnetHost, [host, CoreClrAdapter.AdapterArgument], AppContext.BaseDirectory) { Environment = new Dictionary<string, string> { ["CODALUS_RECORDER"] = library! } },
            Ct);
        Assert.False(adapter.Capabilities.SupportsStepBack); // until a launch is recorded: the capabilities event says it is
        var events = new EventLog(adapter);
        await adapter.LaunchAsync(
            new NetFxDebugArguments(DebuggeeFixture.DotnetHost, ["exec", fixture.Dll, "history"], fixture.Root, Type: "coreclr") { Recording = new RecordingOptions() },
            s_json.NetFxDebugArguments,
            Ct);
        await adapter.Initialized.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await adapter.SetBreakpointsAsync(Program, [new SourceBreakpoint(DebuggeeFixture.Line(Program, "history"))], Ct);
        await adapter.ConfigurationDoneAsync(Ct);
        var stop = await events.StoppedAsync();
        Assert.True(adapter.Capabilities.SupportsStepBack);
        Assert.True(adapter.Capabilities.SupportsRecordedHistory);
        Assert.True(adapter.Capabilities.SupportsConfigurationDoneRequest); // the others stay as initialize said
        var thread = stop.ThreadId!.Value;
        await events.OutputContainsAsync("Recording the calls of RecorderDebuggee");

        // The newest call: Catches returned, at its last line, with its value; Main below it, at its call of Catches.
        var (top, frames, locals) = await StepAsync(adapter, events, thread, HistoryStep.Back, recorded: true);
        Assert.Equal("Calls.Catches", top.Name);
        Assert.Equal(Lines("public static string Catches()").Last(l => l.Text.Trim() == "}").Number, top.Line);
        Assert.Equal("\"code 7\"", locals["Catches returned"].Value);
        Assert.Equal(Lines("Calls.Catches();").First().Number, frames[1].Line);

        // Back through the exception: the frame that threw, with the exception.
        while (top.Name != "Calls.Throws" || !locals.ContainsKey("$exception"))
        {
            (top, frames, locals) = await StepAsync(adapter, events, thread, HistoryStep.Back, recorded: true);
        }

        Assert.StartsWith("{System.InvalidOperationException} #", locals["$exception"].Value, StringComparison.Ordinal);
        Assert.Equal("7", locals["code"].Value);
        Assert.Equal(["Calls.Throws", "Calls.Catches"], frames.Take(2).Select(f => f.Name));

        // Back to Counter.Next's call: this and its argument, and the same object as the counter Main made.
        while (top.Name != "Counter.Next" || locals.ContainsKey("Next returned"))
        {
            (top, frames, locals) = await StepAsync(adapter, events, thread, HistoryStep.Back, recorded: true);
        }

        Assert.Equal("5", locals["step"].Value);
        Assert.Matches(@"^\{Counter\} #\d+$", locals["this"].Value);
        var evaluated = await adapter.EvaluateAsync("step", top.Id, "hover", Ct);
        Assert.Equal("5", evaluated.Result);
        await Assert.ThrowsAsync<DapException>(() => adapter.EvaluateAsync("step + 1", top.Id, "watch", Ct));

        // Step Out: where Next returned, with its value.
        (top, _, locals) = await StepAsync(adapter, events, thread, HistoryStep.Out, recorded: true);
        Assert.Equal("Counter.Next", top.Name);
        Assert.Equal("5", locals["Next returned"].Value);

        // A struct's fields, an enum… not in this program; Add's arguments by their names.
        while (top.Name != "Calls.Add")
        {
            (top, _, locals) = await StepAsync(adapter, events, thread, HistoryStep.Back, recorded: true);
        }

        Assert.Equal("5", locals["Add returned"].Value);
        Assert.Equal(("2", "3"), (locals["a"].Value, locals["b"].Value));

        // Return to Live: the breakpoint's line again, and the program runs on to its end.
        (top, _, _) = await StepAsync(adapter, events, thread, HistoryStep.Live, recorded: false);
        Assert.Equal(DebuggeeFixture.Line(Program, "history"), top.Line);
        await adapter.ContinueAsync(thread, Ct);
        await events.OutputContainsAsync("history hello Ada");
        await events.NextAsync(DapEvents.Terminated);
    }

    [Fact]
    public async Task The_timeline_lists_the_methods_calls_with_their_values_and_enters_the_history_at_one()
    {
        var library = RecorderTests.Library;
        Assert.SkipWhen(library is null, RecorderTests.SkipReason);

        var host = Path.Combine(AppContext.BaseDirectory, "codalus-debughost.dll");
        await using var adapter = await DebugAdapter.StartAsync(
            new DebugAdapterStartInfo(DebuggeeFixture.DotnetHost, [host, CoreClrAdapter.AdapterArgument], AppContext.BaseDirectory) { Environment = new Dictionary<string, string> { ["CODALUS_RECORDER"] = library! } },
            Ct);
        var events = new EventLog(adapter);
        await adapter.LaunchAsync(
            new NetFxDebugArguments(DebuggeeFixture.DotnetHost, ["exec", fixture.Dll, "history"], fixture.Root, Type: "coreclr") { Recording = new RecordingOptions() },
            s_json.NetFxDebugArguments,
            Ct);
        await adapter.Initialized.WaitAsync(TimeSpan.FromSeconds(60), Ct);
        await adapter.SetBreakpointsAsync(Program, [new SourceBreakpoint(DebuggeeFixture.Line(Program, "history"))], Ct);
        await adapter.ConfigurationDoneAsync(Ct);
        var thread = (await events.StoppedAsync()).ThreadId!.Value;

        // Around the stopped method (Main): its own call, still running and shown, then the calls it made, in order.
        var timeline = await adapter.TimelineAsync(new TimelineArguments(thread), Ct);
        Assert.True(timeline.Method?.Contains("Main", StringComparison.Ordinal), $"{timeline.Method}: {string.Join(" | ", timeline.Calls.Select(c => $"{c.Depth} {c.Name}({c.Arguments}) = {c.Result} {c.Current}"))}");
        var main = timeline.Calls[0];
        Assert.Equal((0, true, false), (main.Depth, main.Current, main.Ended));
        var made = timeline.Calls.Skip(1).ToList();
        Assert.All(made, c => Assert.Equal(1, c.Depth));
        var add = made.Single(c => c.Name == "Calls.Add");
        Assert.Equal(("a: 2, b: 3", "5"), (add.Arguments, add.Result));
        Assert.True(add.Milliseconds >= 0);
        Assert.Matches(@"^this: \{Counter\} #\d+, step: 5$", made.Single(c => c.Name == "Counter.Next").Arguments);
        var catches = made.Single(c => c.Name == "Calls.Catches");
        Assert.Equal("\"code 7\"", catches.Result);
        Assert.False(catches.Threw); // it caught what Throws threw
        Assert.True(made.IndexOf(add) < made.IndexOf(catches));
        Assert.DoesNotContain(made, c => c.Name == "Calls.Throws"); // called by Catches, not by Main

        // All the calls: Throws too, with the exception that left it; and a filter on the arguments.
        var all = await adapter.TimelineAsync(new TimelineArguments(thread, AllCalls: true), Ct);
        Assert.Null(all.Method);
        var throws = all.Calls.Single(c => c.Name == "Calls.Throws");
        Assert.True(throws.Threw);
        Assert.NotNull(throws.ThrowPosition);
        Assert.StartsWith("{System.InvalidOperationException} #", throws.Result, StringComparison.Ordinal);
        Assert.True(throws.Depth > catches.Depth);
        var filtered = await adapter.TimelineAsync(new TimelineArguments(thread, AllCalls: true, Filter: "b: 3"), Ct);
        Assert.Equal(["Calls.Add"], filtered.Calls.Select(c => c.Name));
        Assert.Equal(1, filtered.Total);

        // Selecting Add enters the history at its call: its first line, its arguments.
        await adapter.ShowRecordedAsync(thread, add.Position, Ct);
        var position = DebugAdapter.Read((await events.NextAsync(DapEvents.RecordedPosition)).Body, s_json.RecordedPositionEvent)!;
        Assert.Equal((true, add.Position + 1), (position.Recorded, position.Position));
        await events.StoppedAsync();
        var frames = (await adapter.StackTraceAsync(thread, 20, Ct)).StackFrames;
        Assert.Equal("Calls.Add", frames[0].Name);
        var locals = (await adapter.VariablesAsync((await adapter.ScopesAsync(frames[0].Id, Ct))[0].VariablesReference, Ct)).ToDictionary(v => v.Name);
        Assert.Equal(("2", "3"), (locals["a"].Value, locals["b"].Value));

        // In the history, the Timeline is around Add, the call shown.
        var around = await adapter.TimelineAsync(new TimelineArguments(thread), Ct);
        Assert.Equal("Calls.Add", Assert.Single(around.Calls, c => c.Current).Name);

        await adapter.HistoryStepAsync(thread, HistoryStep.Live, Ct);
        await events.NextAsync(DapEvents.RecordedPosition);
        await events.StoppedAsync();
        await adapter.ContinueAsync(thread, Ct);
        await events.NextAsync(DapEvents.Terminated);
    }

    /// <summary>A move in the history: the position event, the stop, and the top frame, the frames and the top frame's values.</summary>
    private static async Task<(StackFrame Top, StackFrame[] Frames, Dictionary<string, Variable> Locals)> StepAsync(DebugAdapter adapter, EventLog events, int thread, HistoryStep move, bool recorded)
    {
        await adapter.HistoryStepAsync(thread, move, Ct);
        var position = await events.NextAsync(DapEvents.RecordedPosition);
        Assert.Equal(recorded, DebugAdapter.Read(position.Body, s_json.RecordedPositionEvent)!.Recorded);
        var stop = await events.StoppedAsync();
        Assert.Equal(thread, stop.ThreadId);
        var frames = (await adapter.StackTraceAsync(thread, 20, Ct)).StackFrames;
        var scopes = await adapter.ScopesAsync(frames[0].Id, Ct);
        var locals = (await adapter.VariablesAsync(scopes[0].VariablesReference, Ct)).ToDictionary(v => v.Name);
        return (frames[0], frames, locals);
    }

    /// <summary>The program's lines from the one containing <paramref name="start"/> on, with their numbers.</summary>
    private IEnumerable<(int Number, string Text)> Lines(string start)
    {
        var lines = File.ReadAllLines(Program);
        var from = Array.FindIndex(lines, l => l.Contains(start, StringComparison.Ordinal));
        Assert.True(from >= 0, start);
        var end = Array.FindIndex(lines, from + 1, l => l.Length > 4 && l.StartsWith("    [", StringComparison.Ordinal));
        return lines[from..(end < 0 ? lines.Length : end)].Select((text, i) => (from + i + 1, text));
    }
}
