using System.Globalization;
using Codalus.Debugging;
using Codalus.Shell.Infrastructure;
using Codalus.Workbench.Debugging;
using Codalus.Workbench.Localization;

namespace Codalus.Shell.ViewModels;

/// <summary>A snapshot point's capture in the Snapshots window (M68b): where, which of the point's, how long it held the program.</summary>
public sealed class SnapshotRow(DebugSnapshot snapshot) : Codalus.Shell.Controls.ISortableRow
{
    public DebugSnapshot Snapshot { get; } = snapshot;

    private SnapshotEvent Capture => Snapshot.Capture;

    /// <summary><c>Program.cs:12</c>, and the top frame's method.</summary>
    public string Location => Path.GetFileName(Capture.Path) + ":" + Capture.Line.ToString(CultureInfo.InvariantCulture);

    public string Method => Capture.Frames.FirstOrDefault(f => !f.External)?.Name ?? Capture.Frames.FirstOrDefault()?.Name ?? string.Empty;

    public string Number => "#" + Capture.Capture.ToString(CultureInfo.CurrentCulture);

    public string Thread => Capture.ThreadName is { Length: > 0 } name
        ? name + " (" + Capture.ThreadId.ToString(CultureInfo.CurrentCulture) + ")"
        : Capture.ThreadId.ToString(CultureInfo.CurrentCulture);

    /// <summary>How long it held the program, and whether it was cut short or read by the IDE.</summary>
    public string Held
    {
        get
        {
            var held = TimelineRow.FormatDuration(Capture.HeldMilliseconds);
            if (Capture.Partial)
            {
                held += " · " + Localizer.Get("msg.snapshots.partial", "partial");
            }

            if (Snapshot.ByIde)
            {
                held += " · " + Localizer.Get("msg.snapshots.readByTheIde", "read by the IDE");
            }

            return held;
        }
    }

    public string HeldTip => Snapshot.ByIde
        ? Localizer.Get("msg.snapshots.byIdeTip", "The debugger can't capture by itself (netcoredbg): the program stopped, the IDE read the values and let it go on, which holds it longer.")
        : Capture.Partial
            ? Localizer.Get("msg.snapshots.partialTip", "The capture reached its time budget and was cut short: values that weren't read yet are missing.")
            : Localizer.Get("msg.snapshots.heldTip", "How long the capture held the program.");

    public bool Partial => Capture.Partial;

    public string Time => DateTimeOffset.TryParse(Capture.Time, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
        ? at.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.CurrentCulture)
        : string.Empty;

    public string AccessibleName => Localizer.Format("msg.snapshots.row", "{0} {1}, {2}, held {3}", Location, Number, Method, Held);

    public object? SortValue(string key) => key switch
    {
        "location" => Location,
        "number" => Capture.Capture,
        "thread" => Thread,
        "held" => Capture.HeldMilliseconds,
        "time" => Capture.Time,
        _ => null,
    };
}

/// <summary>A captured frame: its method and line; external code is muted.</summary>
public sealed class SnapshotFrameRow(SnapshotFrame frame)
{
    public SnapshotFrame Frame { get; } = frame;

    public string Name => Frame.Name;

    public string Location => Frame.Path is { } path ? Path.GetFileName(path) + ":" + Frame.Line.ToString(CultureInfo.InvariantCulture) : string.Empty;

    public bool External => Frame.External;

    /// <summary>Whether its values were read (the budget can run out before a frame's are).</summary>
    public bool HasValues => Frame.Locals is not null;
}

/// <summary>A captured value in Locals or Watch, its members below it when the capture went that deep.</summary>
public sealed class SnapshotValueNode(SnapshotValue value)
{
    public string Name => value.Name;

    public string Value => value.Value;

    public string Type => value.Type ?? string.Empty;

    /// <summary>Read by running its property getter in the program (when the budget had time left).</summary>
    public bool Getter => value.Getter;

    public IReadOnlyList<SnapshotValueNode> Children { get; } = value.Children is { } children ? [.. children.Select(c => new SnapshotValueNode(c))] : [];

    public string AccessibleName => Name + " = " + Value;
}

/// <summary>
/// The Snapshots window (M68b, Debug → Windows → Snapshots): the snapshot points' captures, kept until the next session
/// starts. Each opens as a read-only stop over the captured values only: its Call Stack, the selected frame's Locals,
/// and the expressions the point lists (Watch). Export and Import keep them in a JSON file.
/// </summary>
public sealed class SnapshotsViewModel : ObservableObject
{
    public const string ToolWindowId = "debug.snapshots";

    private readonly DebugService _debugger;
    private readonly Func<string, int, Task> _open;
    private SnapshotRow? _selected;
    private SnapshotFrameRow? _selectedFrame;
    private string _summary = string.Empty;

    /// <param name="open">Opens a file at a line (a frame's source).</param>
    public SnapshotsViewModel(DebugService debugger, Func<string, int, Task> open)
    {
        _debugger = debugger;
        _open = open;
        debugger.Snapshots.Changed += (_, _) => Ui.Post(Refresh);
        Refresh();
    }

    public ResettableCollection<SnapshotRow> Rows { get; } = [];

    public ResettableCollection<SnapshotFrameRow> Frames { get; } = [];

    public ResettableCollection<SnapshotValueNode> Locals { get; } = [];

    public ResettableCollection<SnapshotValueNode> Watch { get; } = [];

    public bool IsEmpty => Rows.Count == 0;

    public bool HasWatch => Watch.Count > 0;

    /// <summary>"12 captures", and where they come from when imported.</summary>
    public string Summary
    {
        get => _summary;
        private set => SetField(ref _summary, value);
    }

    /// <summary>Why the selected frame shows no values: the capture's time ran out before it.</summary>
    public string? FrameProblem => _selectedFrame is { HasValues: false } frame && !frame.External
        ? Localizer.Get("msg.snapshots.frameNotRead", "Not read: the capture's time ran out before this frame.")
        : null;

    public bool HasFrameProblem => FrameProblem is not null;

    public SnapshotRow? Selected
    {
        get => _selected;
        set
        {
            if (SetField(ref _selected, value))
            {
                Frames.Reset(value is null ? [] : value.Snapshot.Capture.Frames.Select(f => new SnapshotFrameRow(f)));
                Watch.Reset(value?.Snapshot.Capture.Expressions is { } expressions ? expressions.Select(e => new SnapshotValueNode(e)) : []);
                OnPropertyChanged(nameof(HasWatch));
                SelectedFrame = Frames.FirstOrDefault(f => f.HasValues) ?? Frames.FirstOrDefault();
            }
        }
    }

    public SnapshotFrameRow? SelectedFrame
    {
        get => _selectedFrame;
        set
        {
            if (SetField(ref _selectedFrame, value))
            {
                Locals.Reset(value?.Frame.Locals is { } locals ? locals.Select(l => new SnapshotValueNode(l)) : []);
                OnPropertyChanged(nameof(FrameProblem));
                OnPropertyChanged(nameof(HasFrameProblem));
            }
        }
    }

    /// <summary>Opens a frame's source at its line (double-click or Enter in the capture's Call Stack).</summary>
    public Task OpenFrameAsync(SnapshotFrameRow? frame) =>
        frame?.Frame is { Path: { } path, Line: > 0 } f ? _open(path, f.Line) : Task.CompletedTask;

    /// <summary>Opens a capture's line (double-click or Enter on a capture).</summary>
    public Task OpenCaptureAsync(SnapshotRow? row) =>
        row?.Snapshot.Capture is { } capture ? _open(capture.Path, capture.Line) : Task.CompletedTask;

    public void Clear() => _debugger.Snapshots.Clear();

    private void Refresh()
    {
        var all = _debugger.Snapshots.All;
        var previous = _selected?.Snapshot;
        Rows.Reset(all.Select(s => new SnapshotRow(s)));
        Selected = Rows.FirstOrDefault(r => ReferenceEquals(r.Snapshot, previous)) ?? Rows.LastOrDefault();
        var count = all.Count.ToString(CultureInfo.CurrentCulture);
        Summary = all.Count switch
        {
            0 => string.Empty,
            1 when _debugger.Snapshots.Imported => Localizer.Get("msg.snapshots.oneImported", "1 capture, imported"),
            1 => Localizer.Get("msg.snapshots.one", "1 capture"),
            _ when _debugger.Snapshots.Imported => Localizer.Format("msg.snapshots.importedCount", "{0} captures, imported", count),
            _ => Localizer.Format("msg.snapshots.count", "{0} captures", count),
        };
        OnPropertyChanged(nameof(IsEmpty));
    }
}
