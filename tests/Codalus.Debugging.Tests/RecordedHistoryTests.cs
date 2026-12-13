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
