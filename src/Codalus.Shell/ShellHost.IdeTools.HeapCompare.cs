using System.Globalization;
using System.Text;
using System.Text.Json;
using Codalus.Diagnostics.Protocol;
using Codalus.Workbench.Ai.Ide;
using Codalus.Workbench.Diagnostics;
using Codalus.Rpc;

namespace Codalus.Shell;

/// <summary>
/// M69b's leak hunt for agents (ADR 0129): memory_snapshot keeps its snapshot as a baseline and records the garbage
/// collector's moves from then on; memory_compare takes another snapshot and compares the two object by object, then
/// makes it the next baseline.
/// </summary>
public sealed partial class ShellHost
{
    /// <summary>How long a baseline's moves are recorded: a busy program's GCs fill the file as it waits.</summary>
    private static readonly TimeSpan s_agentMovesCap = TimeSpan.FromMinutes(30);

    /// <summary>The last memory_snapshot (or memory_compare): its snapshot, and the moves recorded since.</summary>
    private AgentHeapBaseline? _agentHeapBaseline;

    private sealed record AgentHeapTarget(DiagnosticsTarget Target, string Name, int ProcessId, string Key);

    /// <summary>A snapshot an agent took, kept in a folder of its own with the recording of the moves that follow it.</summary>
    private sealed class AgentHeapBaseline(AgentHeapTarget target, string folder) : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cap = new();
        private Task<TraceStopResult?>? _stopped;

        public AgentHeapTarget Target { get; } = target;

        public string Folder { get; } = folder;

        public string Snapshot => Path.Combine(Folder, "heap.nettrace");

        public string MovesFile => Path.Combine(Folder, MovesFile0);

        public TraceRecordingHandle? Moves { get; set; }

        /// <summary>Why the moves aren't recorded, when they aren't.</summary>
        public string? MovesError { get; set; }

        public DateTimeOffset Taken { get; } = DateTimeOffset.Now;

        private const string MovesFile0 = "moves.nettrace";

        /// <summary>Stops the moves' recording after the cap, so it doesn't grow while nobody compares.</summary>
        public void StopAfterCap()
        {
            if (Moves is null)
            {
                return;
            }

            _ = Task.Delay(s_agentMovesCap, _cap.Token).ContinueWith(_ => StopMovesAsync(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }

        /// <summary>Stops the moves' recording once, however often it's asked.</summary>
        public Task<TraceStopResult?> StopMovesAsync()
        {
            lock (_cap)
            {
                return _stopped ??= Moves is { } moves ? ShellHost.StopMovesAsync(moves) : Task.FromResult<TraceStopResult?>(null);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cap.CancelAsync().ConfigureAwait(false);
            await StopMovesAsync().ConfigureAwait(false);
            _cap.Dispose();
            TryDeleteFolder(Folder);
        }
    }

    /// <summary>
    /// Starts the moves' recording, then takes the snapshot: the recording covers every GC after the snapshot's own.
    /// </summary>
    private async Task<AgentHeapBaseline> TakeAgentBaselineAsync(AgentHeapTarget target, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(Path.GetTempPath(), "codalus-heap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var baseline = new AgentHeapBaseline(target, folder);
        try
        {
            try
            {
                baseline.Moves = await Profiling.StartTraceAsync(target.Target, baseline.MovesFile, [TraceTools.Moves], null, cancellationToken).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or JsonRpcRemoteException or JsonRpcConnectionLostException)
            {
                baseline.MovesError = ex.Message;
            }

            await Profiling.TakeHeapSnapshotAsync(target.Target, baseline.Snapshot, cancellationToken).ConfigureAwait(true);
            return baseline;
        }
        catch
        {
            await baseline.DisposeAsync().ConfigureAwait(true);
            throw;
        }
    }

    private async Task ReplaceAgentBaselineAsync(AgentHeapBaseline baseline)
    {
        var previous = _agentHeapBaseline;
        _agentHeapBaseline = baseline;
        baseline.StopAfterCap();
        if (previous is not null)
        {
            await previous.DisposeAsync().ConfigureAwait(true);
        }
    }

    private static string BaselineNote(AgentHeapBaseline baseline, string which = "This snapshot is the baseline for memory_compare") => baseline.Moves is not null
        ? $"{which}: the garbage collector's moves are recorded from now on (for up to {s_agentMovesCap.TotalMinutes:0} minutes), so memory_compare can tell the objects created since from those that were already here."
        : $"{which}. The garbage collector's moves aren't recorded ({baseline.MovesError}), so memory_compare will match the objects by type, size and referrers.";

    private async Task<IdeToolResult> MemoryCompareToolAsync(JsonElement args, CancellationToken cancellationToken)
    {
        if (!Profiling.IsAvailable)
        {
            return IdeToolResult.Error("The diagnostics host (codalus-diaghost) isn't installed with this IDE, so it can't take a heap snapshot.");
        }

        var (target, unreachable) = HeapToolTarget(args);
        if (target is null)
        {
            return IdeToolResult.Error(unreachable!);
        }

        if (_agentHeapBaseline is not { } baseline || baseline.Target.Key != target.Key)
        {
            return IdeToolResult.Error("There's no baseline for this program: take one with memory_snapshot, make the program do the work suspected of leaking, then memory_compare.");
        }

        var top = Math.Clamp(Int(args, "top") ?? 20, 1, 100);
        AgentHeapBaseline? taken = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));

            // The next baseline's recording starts before this snapshot; the baseline's stops after it, so it has every
            // GC from the baseline's snapshot to this one.
            taken = await TakeAgentBaselineAsync(target, timeout.Token).ConfigureAwait(true);
            var stopped = await baseline.StopMovesAsync().ConfigureAwait(true);
            var moves = stopped is not null && File.Exists(baseline.MovesFile) ? baseline.MovesFile : null;
            string text;
            var later = await Profiling.OpenHeapSnapshotAsync(taken.Snapshot, timeout.Token).ConfigureAwait(true);
            await using (later.ConfigureAwait(true))
            {
                var earlier = await Profiling.OpenHeapSnapshotAsync(baseline.Snapshot, timeout.Token).ConfigureAwait(true);
                await using (earlier.ConfigureAwait(true))
                {
                    text = await HeapComparisonTextAsync(later, earlier, moves, baseline, target, top, timeout.Token).ConfigureAwait(true);
                }
            }

            await ReplaceAgentBaselineAsync(taken).ConfigureAwait(true);
            taken = null;
            return new(text + "\n\n" + BaselineNote(_agentHeapBaseline!, "The new snapshot is the baseline for the next memory_compare"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return IdeToolResult.Error("The heap snapshot or the comparison took more than 5 minutes; it was abandoned.");
        }
        finally
        {
            if (taken is not null)
            {
                await taken.DisposeAsync().ConfigureAwait(true);
            }
        }
    }

    /// <summary>The comparison for an agent: how, the types that grew object by object, and what keeps the new objects.</summary>
    private async Task<string> HeapComparisonTextAsync(HeapSnapshot later, HeapSnapshot earlier, string? moves, AgentHeapBaseline baseline, AgentHeapTarget target, int top, CancellationToken cancellationToken)
    {
        var compared = await later.CompareAsync(earlier, moves, cancellationToken).ConfigureAwait(true);
        var sb = new StringBuilder();
        var minutes = (DateTimeOffset.Now - baseline.Taken).TotalMinutes;
        sb.Append(CultureInfo.InvariantCulture, $"Heap of {target.Name} compared with the baseline taken {minutes:0.#} minutes ago, each after a full garbage collection: {later.Summary.Objects} objects, {HeapBytes(later.Summary.Bytes)} now.").AppendLine();
        sb.Append(CultureInfo.InvariantCulture, $"Since the baseline: {compared.Created} objects created and still alive ({HeapBytes(compared.CreatedBytes)}), {compared.Freed} freed ({HeapBytes(compared.FreedBytes)}), {compared.Kept} kept ({HeapBytes(compared.KeptBytes)}).").AppendLine();
        sb.AppendLine(compared.Method == "moves"
            ? $"Each object was followed through the garbage collector's moves (garbage collections between the snapshots: {compared.Gcs}), so these are the same objects, not lookalikes."
            : $"The objects were matched by type, size and referrers, because {compared.Reason}: a match is a likely pairing, not proof that it's the same object.");

        var types = await later.TypesAsync(earlier, null, 0, top, cancellationToken).ConfigureAwait(true);
        var grown = types.Types.Where(t => (t.Created ?? 0) > 0 || (t.Freed ?? 0) > 0).ToList();
        sb.AppendLine().AppendLine("Types with objects created or freed since the baseline (the most new bytes first):");
        if (grown.Count == 0)
        {
            sb.AppendLine("  (none)");
        }

        foreach (var type in grown)
        {
            sb.Append(CultureInfo.InvariantCulture, $"  {type.Created ?? 0,8} new ({HeapBytes(type.CreatedBytes ?? 0),9})  {type.Freed ?? 0,8} freed ({HeapBytes(type.FreedBytes ?? 0),9})  {type.Count,9} now  {type.Name}").AppendLine();
        }

        var limit = HeapAnalysisLimit();
        var analysis = await later.AnalyzeAsync(limit, cancellationToken).ConfigureAwait(true);
        if (!analysis.Done)
        {
            sb.AppendLine().Append(CultureInfo.InvariantCulture, $"What keeps the new objects alive wasn't computed: the dominator tree needs about {HeapBytes(analysis.NeededBytes)} of memory, more than the limit of {HeapBytes(limit)} (the setting {HeapAnalysisLimitSetting}).");
            return sb.ToString().TrimEnd();
        }

        var holders = await later.HoldersAsync(earlier, 0, Math.Min(top, 5), cancellationToken).ConfigureAwait(true);
        sb.AppendLine().Append(CultureInfo.InvariantCulture, $"What keeps the {holders.Created} reachable new objects ({HeapBytes(holders.CreatedBytes)}) alive: the nearest object above them in the dominator tree that was already in the baseline, the most new bytes first, each with its shortest path to a GC root:").AppendLine();
        foreach (var holder in holders.Holders)
        {
            if (holder.Object is not { } obj)
            {
                sb.Append(CultureInfo.InvariantCulture, $"  {HeapBytes(holder.CreatedBytes),10}  {holder.Created,8} new  held by the roots themselves, or by more than one older object together").AppendLine();
                continue;
            }

            sb.Append(CultureInfo.InvariantCulture, $"  {HeapBytes(holder.CreatedBytes),10}  {holder.Created,8} new  held by {obj.TypeName} {obj.Address}").AppendLine();
            var paths = await later.PathsAsync(obj.Id, 1, cancellationToken).ConfigureAwait(true);
            if (paths.Paths.Count > 0 && paths.Paths[0] is { } path)
            {
                var steps = path.Steps.Select((step, i) => step.Object.TypeName + (i > 0 && path.Steps[i - 1].Field is { } field ? "." + field : string.Empty));
                sb.Append("    path: ").Append(string.Join(" ← ", steps)).Append(" ← ").AppendLine(path.Root);
            }
        }

        return sb.ToString().TrimEnd();
    }
}
