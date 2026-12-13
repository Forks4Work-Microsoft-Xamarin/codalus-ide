namespace Codalus.Debugging.Recording;

/// <summary>
/// A recorded call on a rebuilt stack: its function, the event that entered it (null when it began before the
/// recording), and the event that index points at.
/// </summary>
/// <param name="Enter">The call's Enter event, with its arguments; null when the call began before its thread's oldest
/// recorded event.</param>
public sealed record RecordedFrame(RecordedFunction Function, RecordedEvent? Enter);

/// <summary>A place in a thread's recorded history: one of its events, and the calls the thread was in there.</summary>
/// <param name="Index">The position's number, 0 for the oldest.</param>
/// <param name="Event">What happened there: a call began (its arguments), returned (its value), threw, was left by an
/// exception or caught one.</param>
/// <param name="Stack">The calls the thread was in, innermost first: the one the event happened in first.</param>
/// <param name="EarlierCalls">How many calls the thread was in below <paramref name="Stack"/> whose start isn't in the
/// recording (they began before it, or dropped out of it).</param>
public sealed record RecordedPosition(int Index, RecordedEvent Event, IReadOnlyList<RecordedFrame> Stack, int EarlierCalls);

/// <summary>
/// A thread's recorded history (M67a, ADR 0122), as Step Back and Step Forward walk it: its events that are a place to
/// stop at, oldest first. A position's stack is rebuilt from the events before it.
/// </summary>
public sealed class RecordedHistory
{
    private readonly RecordedThread _thread;

    /// <summary>The index in the thread's events of each position.</summary>
    private readonly List<int> _events = [];

    /// <summary>The depth (calls the thread was in, counted from the recording's start) before each event.</summary>
    private readonly int[] _depths;

    public RecordedHistory(RecordingSnapshot recording, RecordedThread thread)
    {
        Recording = recording;
        _thread = thread;
        _depths = new int[thread.Events.Count];
        var depth = 0;
        for (var i = 0; i < thread.Events.Count; i++)
        {
            _depths[i] = depth;
            var recorded = thread.Events[i];
            switch (recorded.Kind)
            {
                case RecordedEventKind.Enter:
                    depth++;
                    break;
                case RecordedEventKind.Leave or RecordedEventKind.Unwind or RecordedEventKind.Tailcall:
                    depth--;
                    break;
            }

            // A tail call's frame is replaced, not stopped at; an event of no known function has nothing to show.
            if (recorded.Kind != RecordedEventKind.Tailcall && recorded.Function is not null)
            {
                _events.Add(i);
            }
        }
    }

    /// <summary>The recording the history is read from.</summary>
    public RecordingSnapshot Recording { get; }

    /// <summary>The thread's id.</summary>
    public ulong ThreadId => _thread.Id;

    /// <summary>How many positions there are.</summary>
    public int Count => _events.Count;

    /// <summary>The position at <paramref name="index"/> (0 is the oldest), with its stack.</summary>
    public RecordedPosition this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            var at = _events[index];
            var recorded = _thread.Events[at];

            // The calls open before the event, then the one it enters (an Enter's own frame is on its stack).
            var open = new List<(RecordedFunction Function, RecordedEvent? Enter)>();
            var unmatched = 0;
            for (var i = 0; i < at; i++)
            {
                var e = _thread.Events[i];
                switch (e.Kind)
                {
                    case RecordedEventKind.Enter when e.Function is not null:
                        open.Add((e.Function, e));
                        break;
                    case RecordedEventKind.Enter:
                        open.Add((new RecordedFunction(0, "?", 0, 0, false), e));
                        break;
                    case RecordedEventKind.Leave or RecordedEventKind.Unwind or RecordedEventKind.Tailcall:
                        if (open.Count > 0)
                        {
                            open.RemoveAt(open.Count - 1);
                        }
                        else
                        {
                            // A call that began before the recording returned.
                            unmatched++;
                        }

                        break;
                }
            }

            if (recorded.Kind == RecordedEventKind.Enter)
            {
                open.Add((recorded.Function!, recorded));
            }

            // The calls that began before the recording and are still open: the thread's start depth, less those that
            // returned since. The innermost of them is the event's own when nothing recorded is open.
            var earlier = Math.Max(0, _thread.StartDepth - unmatched);
            if (open.Count == 0 && recorded.Kind != RecordedEventKind.Enter)
            {
                open.Add((recorded.Function!, null));
                earlier = Math.Max(0, earlier - 1);
            }

            var stack = open.Select(o => new RecordedFrame(o.Function, o.Enter)).Reverse().ToList();
            return new RecordedPosition(index, recorded, stack, earlier);
        }
    }

    /// <summary>
    /// Step Out in the recording: the position after <paramref name="index"/> where the innermost call there returns
    /// or is left by an exception (at a call's return, its caller's); null when that's after the newest position.
    /// </summary>
    public int? AfterReturn(int index)
    {
        var at = _events[index];
        // How many calls are open, the one to step out of included (depths count from the recording's start).
        var depth = _thread.Events[at].Kind switch
        {
            RecordedEventKind.Enter => _depths[at] + 1,
            RecordedEventKind.Leave or RecordedEventKind.Unwind => _depths[at] - 1,
            _ => _depths[at],
        };
        for (var next = index + 1; next < Count; next++)
        {
            var e = _events[next];
            var kind = _thread.Events[e].Kind;
            if (_depths[e] < depth || (_depths[e] == depth && kind is RecordedEventKind.Leave or RecordedEventKind.Unwind))
            {
                return next;
            }
        }

        return null;
    }
}
