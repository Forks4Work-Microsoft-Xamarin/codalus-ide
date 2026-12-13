using Codalus.Debugging.Recording;

namespace Codalus.Debugging.Tests;

/// <summary>The Timeline's calls (M67b), read from a thread's recorded events in one pass.</summary>
public sealed class RecordedCallsTests
{
    private static readonly RecordedFunction s_main = new(1, "App.dll", 0x06000001, 0, false);
    private static readonly RecordedFunction s_add = new(2, "App.dll", 0x06000002, 2, true);
    private static readonly RecordedFunction s_parse = new(3, "App.dll", 0x06000003, 1, true);

    private static RecordedEvent E(RecordedEventKind kind, RecordedFunction? function, ulong ticks = 0) =>
        new(kind, function, ticks, [], ValuesAsBytes: false, ValuesCut: false);

    private static RecordedHistory History(int startDepth, params RecordedEvent[] events)
    {
        var thread = new RecordedThread(7, startDepth, events);
        var snapshot = new RecordingSnapshot(new Dictionary<ulong, RecordedThread> { [7] = thread }, [s_main, s_add, s_parse], [], 1, 0, 0, (0, 0), (0, 0));
        return new RecordedHistory(snapshot, thread);
    }

    [Fact]
    public void Each_call_has_its_start_its_end_and_its_caller()
    {
        var history = History(
            0,
            E(RecordedEventKind.Enter, s_main, 1),
            E(RecordedEventKind.Enter, s_add, 2),
            E(RecordedEventKind.Leave, s_add, 3),
            E(RecordedEventKind.Enter, s_add, 4),
            E(RecordedEventKind.Leave, s_add, 5));

        var calls = history.Calls;
        Assert.Equal(3, calls.Count);
        Assert.Equal((0, (int?)null, 0, (int?)null), (calls[0].Enter, calls[0].End, calls[0].Depth, calls[0].Caller)); // Main hasn't returned
        Assert.Equal((1, (int?)2, 1, (int?)0), (calls[1].Enter, calls[1].End, calls[1].Depth, calls[1].Caller));
        Assert.Equal((3, (int?)4, 1, (int?)0), (calls[2].Enter, calls[2].End, calls[2].Depth, calls[2].Caller));
        Assert.All(calls, c => Assert.False(c.Threw));
        Assert.Equal(2, history.CallAt(4)); // at Add's second return, that call is shown
        Assert.Equal(0, history.CallAt(0));
        Assert.Equal(0, history.Running); // the live stop is in Main, whose callees all returned
    }

    [Fact]
    public void A_call_an_exception_left_has_its_throw_and_ended_by_it()
    {
        var history = History(
            0,
            E(RecordedEventKind.Enter, s_main),
            E(RecordedEventKind.Enter, s_parse),
            E(RecordedEventKind.Throw, s_parse),
            E(RecordedEventKind.Unwind, s_parse),
            E(RecordedEventKind.Catch, s_main));

        var parse = history.Calls[1];
        Assert.True(parse.Threw);
        Assert.Equal(2, parse.Throw);
        Assert.Equal(3, parse.End);
        Assert.Null(history.Calls[0].Throw); // Main caught it: the throw is Parse's
    }

    [Fact]
    public void Calls_that_began_before_the_recording_are_not_listed_and_their_callees_have_no_caller()
    {
        // Main began before the recording (start depth 1): its return ends no listed call.
        var history = History(
            1,
            E(RecordedEventKind.Enter, s_add),
            E(RecordedEventKind.Leave, s_add),
            E(RecordedEventKind.Leave, s_main),
            E(RecordedEventKind.Enter, s_parse));

        var calls = history.Calls;
        Assert.Equal([s_add, s_parse], calls.Select(c => c.Function));
        Assert.Null(calls[0].Caller);
        Assert.Equal(0, calls[1].Depth);
    }

    [Fact]
    public void A_tail_call_ends_its_caller_without_a_return_and_an_unnamed_call_is_still_a_level()
    {
        var history = History(
            0,
            E(RecordedEventKind.Enter, s_main),
            E(RecordedEventKind.Enter, null), // a function the recording can't name
            E(RecordedEventKind.Enter, s_add),
            E(RecordedEventKind.Tailcall, s_add),
            E(RecordedEventKind.Leave, null));

        var calls = history.Calls;
        Assert.Equal([s_main, s_add], calls.Select(c => c.Function));
        Assert.Equal(2, calls[1].Depth);
        Assert.Null(calls[1].Caller); // its caller isn't listed
        Assert.Null(calls[1].End); // replaced by its tail call: no return to show
        Assert.True(calls[1].Replaced);
        Assert.Equal(0, history.Running); // Main is still running; Add isn't, though it has no end
    }
}
