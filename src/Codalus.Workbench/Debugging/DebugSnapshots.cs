using System.Text.Json;
using Codalus.Debugging;

namespace Codalus.Workbench.Debugging;

/// <summary>
/// A snapshot point's capture (M68b): what the debugger sent, and whether the IDE captured it itself (an adapter that
/// can't, netcoredbg: the program stopped, was read over DAP and continued, so it was held longer).
/// </summary>
public sealed record DebugSnapshot(SnapshotEvent Capture, bool ByIde = false)
{
    /// <summary>Whether it held the program longer than its point's budget (an IDE capture can).</summary>
    public bool OverBudget(int budgetMilliseconds) => Capture.HeldMilliseconds > budgetMilliseconds;
}

/// <summary>
/// The snapshot points' captures (M68b, ADR 0125): kept after the session ends, until the next one starts, and
/// exported to or imported from a JSON file. Nothing is written anywhere else. <see cref="Changed"/> may be raised on
/// any thread.
/// </summary>
public sealed class DebugSnapshots
{
    /// <summary>The captures kept at most: the oldest go first (each point has its own limit too).</summary>
    public const int MaxKept = 1000;

    private readonly Lock _gate = new();
    private readonly List<DebugSnapshot> _all = [];

    public event EventHandler? Changed;

    /// <summary>The captures, oldest first.</summary>
    public IReadOnlyList<DebugSnapshot> All
    {
        get
        {
            lock (_gate)
            {
                return [.. _all];
            }
        }
    }

    /// <summary>Whether the captures were imported from a file rather than taken in this IDE's last session.</summary>
    public bool Imported { get; private set; }

    public void Add(DebugSnapshot snapshot)
    {
        lock (_gate)
        {
            if (Imported)
            {
                _all.Clear();
                Imported = false;
            }

            _all.Add(snapshot);
            if (_all.Count > MaxKept)
            {
                _all.RemoveRange(0, _all.Count - MaxKept);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_all.Count == 0 && !Imported)
            {
                return;
            }

            _all.Clear();
            Imported = false;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Remove(DebugSnapshot snapshot)
    {
        lock (_gate)
        {
            if (!_all.Remove(snapshot))
            {
                return;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The captures as a JSON array of <c>codalus/snapshot</c> events, indented.</summary>
    public string Export()
    {
        var captures = All.Select(s => s.Capture with { ReadByIde = s.ByIde }).ToArray();
        return JsonSerializer.Serialize(captures, SnapshotJson.Indented.SnapshotEventArray);
    }

    /// <summary>Replaces the captures with a file's (<see cref="Export"/>'s format); a file that isn't one throws <see cref="JsonException"/>.</summary>
    public void Import(string json)
    {
        var captures = JsonSerializer.Deserialize(json, SnapshotJson.Indented.SnapshotEventArray) ?? throw new JsonException("The file has no snapshots.");
        if (captures.Any(c => c is null || c.Frames is null || c.Path is null))
        {
            throw new JsonException("The file isn't a snapshot export.");
        }

        lock (_gate)
        {
            _all.Clear();
            _all.AddRange(captures.TakeLast(MaxKept).Select(c => new DebugSnapshot(c with { ReadByIde = false }, c.ReadByIde)));
            Imported = true;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private static class SnapshotJson
    {
        public static DapJsonContext Indented { get; } = new(new JsonSerializerOptions(DapJsonContext.Default.Options) { WriteIndented = true });
    }
}
