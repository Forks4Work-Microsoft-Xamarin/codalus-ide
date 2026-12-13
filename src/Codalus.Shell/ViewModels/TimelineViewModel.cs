using System.Globalization;
using Codalus.Debugging;
using Codalus.Shell.Infrastructure;
using Codalus.Workbench.Debugging;
using Codalus.Workbench.Localization;

namespace Codalus.Shell.ViewModels;

/// <summary>A recorded call in the Timeline (M67b): its name indented by its depth, its arguments, its result and duration.</summary>
public sealed class TimelineRow(TimelineCall call) : Codalus.Shell.Controls.ISortableRow
{
    public TimelineCall Call { get; } = call;

    /// <summary>The call, indented under the call that made it: <c>Calls.Add(a: 2, b: 3)</c>.</summary>
    public string Text => new string(' ', Math.Min(Call.Depth, 40) * 2) + Call.Name + "(" + Call.Arguments + ")";

    /// <summary>What it returned, the exception that left it, or that it hadn't ended at the stop.</summary>
    public string Result => Call switch
    {
        { Threw: true } => Localizer.Format("msg.timeline.threw", "threw {0}", Call.Result ?? string.Empty),
        { Ended: false } => Localizer.Get("msg.timeline.running", "running"),
        _ => Call.Result ?? string.Empty,
    };

    public string Duration => Call.Milliseconds is { } ms ? FormatDuration(ms) : string.Empty;

    /// <summary>The time it began, to the millisecond, in local time.</summary>
    public string Time => Call.Time is { } time && DateTimeOffset.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
        ? at.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.CurrentCulture)
        : string.Empty;

    public bool IsCurrent => Call.Current;

    public bool Threw => Call.Threw || Call.ThrowPosition is not null;

    public string AccessibleName => Call.Current
        ? Localizer.Format("msg.timeline.currentCall", "{0}, {1}, the call shown", Call.Name, Result)
        : Localizer.Format("msg.timeline.call", "{0}, {1}", Call.Name, Result);

    public object? SortValue(string key) => key switch
    {
        "call" => Call.Name,
        "result" => Result,
        "duration" => Call.Milliseconds,
        "time" => Call.Position,
        _ => null,
    };

    internal static string FormatDuration(double ms) => ms switch
    {
        < 0.001 => "<1 µs",
        < 1 => (ms * 1000).ToString("0", CultureInfo.CurrentCulture) + " µs",
        < 1000 => ms.ToString(ms < 10 ? "0.0" : "0", CultureInfo.CurrentCulture) + " ms",
        _ => (ms / 1000).ToString("0.00", CultureInfo.CurrentCulture) + " s",
    };
}

/// <summary>
/// The Timeline (M67b, Debug → Windows → Timeline): the current thread's recorded calls around the method shown, its
/// earlier calls and the calls they made, or all of them; searchable. Selecting a call enters the recorded history there.
/// At a stop for an exception it opens on the call that threw. Read at a stop only while the window is shown.
/// </summary>
public sealed class TimelineViewModel : ObservableObject, IShownAware
{
    public const string ToolWindowId = "debug.timeline";

    private readonly DebugService _debugger;
    private readonly ShownRefresh _refresh;
    private string _filter = string.Empty;
    private bool _allCalls;
    private string? _problem;
    private string _summary = string.Empty;
    private TimelineRow? _selected;
    private int _generation;
    private int _thread;
    private string? _liveReason;
    private bool _selecting;
    private int _typed;

    public TimelineViewModel(DebugService debugger)
    {
        _debugger = debugger;
        _refresh = new ShownRefresh(() => _ = RefreshAsync());
        debugger.Stopped += (_, stop) => Ui.Post(() =>
        {
            if (!debugger.InRecordedHistory)
            {
                _liveReason = stop.Reason;
            }

            _refresh.Request();
        });
        debugger.FrameChanged += (_, _) => Ui.Post(() =>
        {
            if (debugger.State == DebugState.Stopped && debugger.SelectedThreadId != _thread)
            {
                _refresh.Request();
            }
        });
        debugger.StateChanged += (_, _) => Ui.Post(() =>
        {
            if (debugger.State != DebugState.Stopped)
            {
                _generation++;
                Clear(null);
            }
        });
    }

    public ResettableCollection<TimelineRow> Rows { get; } = [];

    void IShownAware.SetViewShown(object view, bool shown) => _refresh.SetShown(view, shown);

    public bool IsEmpty => Rows.Count == 0;

    /// <summary>Why nothing is listed: not stopped, not recorded, nothing matched.</summary>
    public string? Problem
    {
        get => _problem;
        private set
        {
            if (SetField(ref _problem, value))
            {
                OnPropertyChanged(nameof(HasProblem));
            }
        }
    }

    public bool HasProblem => _problem is not null;

    /// <summary>What's listed: "Calls of Calls.Add and the calls they made (12)", or "All recorded calls (340)".</summary>
    public string Summary
    {
        get => _summary;
        private set => SetField(ref _summary, value);
    }

    /// <summary>Lists every recorded call of the thread, at its depth, instead of the method's.</summary>
    public bool AllCalls
    {
        get => _allCalls;
        set
        {
            if (SetField(ref _allCalls, value))
            {
                _refresh.Request();
            }
        }
    }

    /// <summary>Lists the calls whose name, arguments or result contain it (searched in the companion, the whole recording).</summary>
    public string Filter
    {
        get => _filter;
        set
        {
            if (SetField(ref _filter, value ?? string.Empty))
            {
                // A pause in typing, then one request.
                var typed = ++_typed;
                _ = Task.Delay(250).ContinueWith(_ => Ui.Post(() =>
                {
                    if (typed == _typed)
                    {
                        _refresh.Request();
                    }
                }), TaskScheduler.Default);
            }
        }
    }

    /// <summary>The call selected: selecting one enters the recorded history at it.</summary>
    public TimelineRow? Selected
    {
        get => _selected;
        set
        {
            if (SetField(ref _selected, value) && value is not null && !_selecting && !value.IsCurrent)
            {
                _ = ShowAsync(value);
            }
        }
    }

    /// <summary>Enters the recorded history at the row's call (also Enter on a row that's already selected).</summary>
    public async Task ShowAsync(TimelineRow row)
    {
        if (await _debugger.ShowRecordedCallAsync(row.Call.Position).ConfigureAwait(true) is { } problem)
        {
            Problem = problem;
        }
    }

    public async Task RefreshAsync()
    {
        _refresh.Fresh();
        var generation = ++_generation;
        if (_debugger.State != DebugState.Stopped)
        {
            Clear(null);
            return;
        }

        if (!_debugger.CanShowTimeline)
        {
            Clear(Localizer.Get("msg.timeline.notRecorded", "The program's calls aren't recorded. The Timeline lists them for programs the Codalus debugger starts with recording on (debug.recording)."));
            return;
        }

        _thread = _debugger.SelectedThreadId ?? 0;
        // A search goes through every recorded call of the thread, not only the method's.
        var all = _allCalls || _filter.Length > 0;
        var (timeline, problem) = await _debugger.GetTimelineAsync(all, _filter.Length == 0 ? null : _filter).ConfigureAwait(true);
        if (generation != _generation)
        {
            return; // the program ran on, or a newer refresh started
        }

        if (timeline is null)
        {
            Clear(problem);
            return;
        }

        var rows = timeline.Calls.Select(c => new TimelineRow(c)).ToList();
        _selecting = true;
        try
        {
            Rows.Reset(rows);

            // The call shown; at an exception stop (live), the newest call that threw, as the Timeline opens on the throw.
            Selected = _liveReason == "exception" && !_debugger.InRecordedHistory && rows.LastOrDefault(r => r.Threw) is { } thrower
                ? thrower
                : rows.FirstOrDefault(r => r.IsCurrent);
        }
        finally
        {
            _selecting = false;
        }

        var count = timeline.Total.ToString(CultureInfo.CurrentCulture);
        Summary = timeline.Method is { } method && !all
            ? Localizer.Format("msg.timeline.callsOf", "Calls of {0} and the calls they made ({1})", method, count)
            : Localizer.Format("msg.timeline.allCalls", "All recorded calls ({0})", count);
        if (timeline.Total > rows.Count)
        {
            Summary += " · " + Localizer.Format("msg.timeline.newest", "the newest {0} shown", rows.Count.ToString(CultureInfo.CurrentCulture));
        }

        Problem = rows.Count == 0 ? Localizer.Get("msg.timeline.noCalls", "No recorded call matches.") : null;
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void Clear(string? problem)
    {
        _selecting = true;
        Rows.Reset([]);
        Selected = null;
        _selecting = false;
        Summary = string.Empty;
        Problem = problem;
        OnPropertyChanged(nameof(IsEmpty));
    }
}
