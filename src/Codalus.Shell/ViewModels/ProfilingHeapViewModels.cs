using System.Collections.ObjectModel;
using System.Windows.Input;
using Codalus.Diagnostics.Protocol;
using Codalus.Rpc;
using Codalus.Shell.Infrastructure;
using Codalus.Workbench.Localization;

namespace Codalus.Shell.ViewModels;

/// <summary>An object of a heap snapshot: its type, address, own size and what it keeps alive (M69, ADR 0128).</summary>
public sealed record HeapObjectRow(HeapObject Object)
{
    public string Name => Object.TypeName;

    public string Address => Object.Address;

    public string Size => DumpHeapRow.Bytes(Object.Size);

    public string Retained => DumpHeapRow.Bytes(Object.Retained);

    public string AccessibleName => Localizer.Format("msg.profilingHeap.objectAccessibleName", "{0} {1}: {2}, keeps {3} alive", Name, Address, Size, Retained);
}

/// <summary>
/// What keeps objects created since the baseline alive (M69b, ADR 0129): an older object above them in the dominator
/// tree, with how many and how much it keeps; no object: the roots themselves, or more than one older object together.
/// </summary>
public sealed record HeapHolderRow(HeapHolder Holder)
{
    public string Name => Holder.Object?.TypeName ?? Localizer.Get("msg.profilingHeap.heldByRoots", "[the roots, or more than one older object]");

    public string Address => Holder.Object?.Address ?? string.Empty;

    public string Created => Localizer.Format("msg.profilingToolViewModels.heapTypeCreated", "{0:N0} new", Holder.Created);

    public string CreatedBytes => DumpHeapRow.Bytes(Holder.CreatedBytes);

    public string AccessibleName => Localizer.Format("msg.profilingHeap.holderAccessibleName", "{0} {1} keeps {2:N0} new objects alive ({3})", Name, Address, Holder.Created, CreatedBytes);
}

/// <summary>A node of the dominator tree: an object and what it alone keeps alive (expandable), or the "more" line.</summary>
public sealed class HeapDominatorNodeViewModel : ObservableObject
{
    private readonly ProfilingReportViewModel _owner;
    private bool _loaded;
    private bool _isExpanded;

    public HeapDominatorNodeViewModel(ProfilingReportViewModel owner, HeapObject? obj, string? text = null)
    {
        _owner = owner;
        Object = obj;
        Text = text;
        if (obj is { HasChildren: true })
        {
            Children.Add(new HeapDominatorNodeViewModel(owner, null, Localizer.Get("msg.profilingToolViewModels.loading", "Loading…")));
        }
    }

    /// <summary>The object; null for the "Loading…" and "… more" lines.</summary>
    public HeapObject? Object { get; }

    public string? Text { get; }

    public string Name => Object?.TypeName ?? Text ?? string.Empty;

    public string Address => Object?.Address ?? string.Empty;

    public string Size => Object is null ? string.Empty : DumpHeapRow.Bytes(Object.Size);

    public string Retained => Object is null ? string.Empty : DumpHeapRow.Bytes(Object.Retained);

    /// <summary>The share of the reachable heap this object keeps alive, 0 to 1 (the bar).</summary>
    public double Share => Object is null || _owner.ReachableBytes <= 0 ? 0 : Math.Clamp((double)Object.Retained / _owner.ReachableBytes, 0, 1);

    public string AccessibleName => Object is null
        ? Name
        : Localizer.Format("msg.profilingHeap.dominatorAccessibleName", "{0} {1}: keeps {2} alive ({3:P0} of the heap), {4} itself", Name, Address, Retained, Share, Size);

    public ObservableCollection<HeapDominatorNodeViewModel> Children { get; } = [];

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetField(ref _isExpanded, value) && value)
            {
                _ = LoadChildrenAsync();
            }
        }
    }

    public async Task LoadChildrenAsync()
    {
        if (_loaded || Object is not { HasChildren: true } obj)
        {
            return;
        }

        _loaded = true;
        var result = await _owner.DominatedAsync(obj.Id).ConfigureAwait(true);
        Children.Clear();
        foreach (var child in _owner.DominatorNodes(result))
        {
            Children.Add(child);
        }
    }
}

/// <summary>One of an object's shortest paths to a root: the object, each referrer up with the field that holds the one below, the root.</summary>
public sealed record HeapPathRow(int Number, HeapPath Path)
{
    public string Title => Path.Steps.Count == 1
        ? Localizer.Format("msg.profilingHeap.pathTitleOneStep", "Path {0}: 1 step to {1}", Number, Path.Root)
        : Localizer.Format("msg.profilingHeap.pathTitle", "Path {0}: {1} steps to {2}", Number, Path.Steps.Count, Path.Root);

    /// <summary>The steps from the object up: each referrer named with the field that holds the object below it (a dump's).</summary>
    public IReadOnlyList<string> Steps =>
    [
        .. Path.Steps.Select((step, i) =>
        {
            var held = i > 0 && Path.Steps[i - 1].Field is { } name ? "." + name : string.Empty;
            var address = step.Object.Address.Length > 0 ? " " + step.Object.Address : string.Empty;
            return (i == 0 ? string.Empty : "↑ ") + step.Object.TypeName + held + address;
        }),
        "↑ " + Path.Root,
    ];

    public string AccessibleName => Localizer.Format("msg.profilingHeap.pathAccessibleName", "{0}: {1}", Title, string.Join(" ← ", Steps.Select(s => s.TrimStart('↑', ' '))));
}

/// <summary>
/// The Memory tab's analysis (M69, ADR 0128): the dominator tree computed in the host when a snapshot is shown (asked
/// first above the memory limit), types by what they keep alive, the tree itself, a type's objects by retained size, and
/// the shortest paths from the selected object to its roots. Against a baseline (M69b, ADR 0129): the snapshots compared
/// object by object, a type's created objects, and what keeps the created objects alive.
/// </summary>
public sealed partial class ProfilingReportViewModel
{
    /// <summary>What the Memory tab's left side shows.</summary>
    private enum HeapView
    {
        Types,
        Dominators,

        /// <summary>What keeps the objects created since the baseline alive (M69b).</summary>
        Holders,
    }

    private HeapView _heapView;
    private HeapHolderRow? _selectedHolder;
    private string? _holdersSummary;
    private bool _sortByRetained = true;
    private string? _analysisStatus;
    private bool _canAnalyzeAnyway;
    private bool _analyzing;
    private long _reachableBytes;
    private HeapObjectRow? _selectedHeapObject;
    private HeapDominatorNodeViewModel? _selectedDominator;
    private string? _pathsSummary;

    /// <summary>The most the diagnostics host may hold for a snapshot's analysis without asking (the setting; a quarter of RAM by default).</summary>
    public Func<long>? HeapMemoryLimit { get; init; }

    public bool ShowTypes
    {
        get => _heapView == HeapView.Types;
        set
        {
            if (value)
            {
                SetHeapView(HeapView.Types);
            }
        }
    }

    /// <summary>The dominator tree in place of the types: what each object alone keeps alive.</summary>
    public bool ShowDominators
    {
        get => _heapView == HeapView.Dominators;
        set
        {
            if (value)
            {
                SetHeapView(HeapView.Dominators);
            }
            else if (_heapView == HeapView.Dominators)
            {
                SetHeapView(HeapView.Types);
            }
        }
    }

    /// <summary>What keeps the objects created since the baseline alive, in place of the types (M69b).</summary>
    public bool ShowHolders
    {
        get => _heapView == HeapView.Holders;
        set
        {
            if (value)
            {
                SetHeapView(HeapView.Holders);
            }
            else if (_heapView == HeapView.Holders)
            {
                SetHeapView(HeapView.Types);
            }
        }
    }

    /// <summary>The holders need a baseline to compare with and the dominator tree.</summary>
    public bool CanShowHolders => HasBaseline && IsAnalyzed;

    private void SetHeapView(HeapView view)
    {
        if (_heapView == view)
        {
            return;
        }

        _heapView = view;
        OnPropertyChanged(nameof(ShowTypes));
        OnPropertyChanged(nameof(ShowDominators));
        OnPropertyChanged(nameof(ShowHolders));
        OnPropertyChanged(nameof(PathsRow));
        OnPropertyChanged(nameof(PathsRowSpan));
        HeapPaths.Clear();
        PathsSummary = null;
        if (view == HeapView.Dominators)
        {
            _ = LoadDominatorTreeAsync();
        }
        else if (view == HeapView.Holders)
        {
            _ = LoadHoldersAsync();
        }
    }

    /// <summary>The paths pane: under the type's referrers and objects, or the whole column beside the dominator tree or the holders.</summary>
    public int PathsRow => _heapView == HeapView.Types ? 4 : 0;

    public int PathsRowSpan => _heapView == HeapView.Types ? 1 : 5;

    /// <summary>The holders of the objects created since the baseline, the most created bytes first.</summary>
    public ObservableCollection<HeapHolderRow> Holders { get; } = [];

    public HeapHolderRow? SelectedHolder
    {
        get => _selectedHolder;
        set
        {
            if (SetField(ref _selectedHolder, value) && value?.Holder.Object is { } obj)
            {
                _ = LoadPathsAsync(obj);
            }
        }
    }

    /// <summary>How many objects were created since the baseline, and what the list shows.</summary>
    public string? HoldersSummary
    {
        get => _holdersSummary;
        private set => SetField(ref _holdersSummary, value);
    }

    /// <summary>The objects list's title: a type's objects, or only those created since the baseline.</summary>
    public string ObjectsTitle => HasBaseline
        ? Localizer.Get("msg.profilingHeap.newObjectsTheMostRetainedFirst", "New objects since the baseline (the most retained first)")
        : Localizer.Get("profilingReport.objectsTheMostRetainedFirst", "Objects (the most retained first)");

    public bool IsAnalyzed => _selectedSnapshot?.Snapshot.Analyzed == true;

    /// <summary>Types by what they keep alive rather than by their own bytes (once analyzed, without a baseline).</summary>
    public bool SortByRetained
    {
        get => _sortByRetained;
        set
        {
            if (SetField(ref _sortByRetained, value))
            {
                _ = LoadHeapTypesAsync();
            }
        }
    }

    /// <summary>The analysis under way, done, or over the limit (with the memory it needs).</summary>
    public string? AnalysisStatus
    {
        get => _analysisStatus;
        private set => SetField(ref _analysisStatus, value);
    }

    public bool CanAnalyzeAnyway
    {
        get => _canAnalyzeAnyway;
        private set => SetField(ref _canAnalyzeAnyway, value);
    }

    public ICommand AnalyzeAnywayCommand => new RelayCommand(() => _ = AnalyzeHeapAsync(force: true));

    /// <summary>The reachable heap's bytes, what the dominator tree's shares are of.</summary>
    public long ReachableBytes => _reachableBytes;

    /// <summary>The selected type's objects, the most retained first.</summary>
    public ObservableCollection<HeapObjectRow> HeapObjects { get; } = [];

    public ObservableCollection<HeapDominatorNodeViewModel> DominatorTree { get; } = [];

    public ObservableCollection<HeapPathRow> HeapPaths { get; } = [];

    public bool HasHeapObjects => HeapObjects.Count > 0;

    public HeapObjectRow? SelectedHeapObject
    {
        get => _selectedHeapObject;
        set
        {
            if (SetField(ref _selectedHeapObject, value) && value is not null)
            {
                _ = LoadPathsAsync(value.Object);
            }
        }
    }

    public HeapDominatorNodeViewModel? SelectedDominator
    {
        get => _selectedDominator;
        set
        {
            if (SetField(ref _selectedDominator, value) && value?.Object is { } obj)
            {
                _ = LoadPathsAsync(obj);
            }
        }
    }

    public string? PathsSummary
    {
        get => _pathsSummary;
        private set => SetField(ref _pathsSummary, value);
    }

    /// <summary>
    /// The snapshot's analysis: computed when it's shown, unless the host would hold more than the limit for it; then
    /// the tab says how much it needs and Analyze Anyway computes it.
    /// </summary>
    public async Task AnalyzeHeapAsync(bool force)
    {
        if (_selectedSnapshot is not { } row || _analyzing)
        {
            return;
        }

        _analyzing = true;
        CanAnalyzeAnyway = false;
        AnalysisStatus = Localizer.Get("msg.profilingHeap.analyzing", "Computing retained sizes and the dominator tree…");
        try
        {
            var limit = force ? (long?)null : HeapMemoryLimit?.Invoke();
            var result = await row.Snapshot.AnalyzeAsync(limit, _refresh.Token).ConfigureAwait(true);
            if (!ReferenceEquals(row, _selectedSnapshot))
            {
                return;
            }

            if (!result.Done)
            {
                AnalysisStatus = Localizer.Format(
                    "msg.profilingHeap.overLimit",
                    "Retained sizes and the dominator tree need about {0} of memory for this snapshot, more than the limit of {1} (the setting profiler.heapAnalysisMemoryLimit).",
                    DumpHeapRow.Bytes(result.NeededBytes),
                    DumpHeapRow.Bytes(result.LimitBytes ?? 0));
                CanAnalyzeAnyway = true;
                return;
            }

            _reachableBytes = result.ReachableBytes;
            AnalysisStatus = Localizer.Format("msg.profilingHeap.analyzed", "{0:N0} objects reachable from a root, {1}", result.ReachableObjects, DumpHeapRow.Bytes(result.ReachableBytes));
            OnPropertyChanged(nameof(IsAnalyzed));
            OnPropertyChanged(nameof(CanShowHolders));
            OnPropertyChanged(nameof(ReachableBytes));
            await LoadHeapTypesAsync().ConfigureAwait(true);
            if (_heapView == HeapView.Dominators)
            {
                await LoadDominatorTreeAsync().ConfigureAwait(true);
            }
            else if (_heapView == HeapView.Holders)
            {
                await LoadHoldersAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonRpcRemoteException or JsonRpcConnectionLostException or OperationCanceledException)
        {
            AnalysisStatus = ex.Message;
        }
        finally
        {
            _analyzing = false;
        }
    }

    private async Task LoadDominatorTreeAsync()
    {
        DominatorTree.Clear();
        if (!IsAnalyzed)
        {
            return;
        }

        var result = await DominatedAsync(null).ConfigureAwait(true);
        DominatorTree.Clear();
        foreach (var node in DominatorNodes(result))
        {
            DominatorTree.Add(node);
        }
    }

    internal async Task<HeapObjectsResult> DominatedAsync(int? objectId)
    {
        try
        {
            return _selectedSnapshot is { } row ? await row.Snapshot.DominatorsAsync(objectId, 0, Page, _refresh.Token).ConfigureAwait(true) : new HeapObjectsResult([], 0, 0);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonRpcRemoteException or JsonRpcConnectionLostException or OperationCanceledException)
        {
            return new HeapObjectsResult([], 0, 0);
        }
    }

    internal IEnumerable<HeapDominatorNodeViewModel> DominatorNodes(HeapObjectsResult result)
    {
        foreach (var obj in result.Objects)
        {
            yield return new HeapDominatorNodeViewModel(this, obj);
        }

        if (result.More > 0)
        {
            yield return new HeapDominatorNodeViewModel(this, null, Localizer.Format("msg.profilingHeap.more", "… {0:N0} more", result.More));
        }
    }

    private async Task LoadHeapObjectsAsync()
    {
        HeapObjects.Clear();
        OnPropertyChanged(nameof(HasHeapObjects));
        OnPropertyChanged(nameof(ObjectsTitle));
        if (_selectedHeapType is not { Type.Id: >= 0 } type || _selectedSnapshot is not { } row || !row.Snapshot.Analyzed)
        {
            return;
        }

        try
        {
            // With a baseline, the type's objects created since (M69b): the ones a leak adds.
            var since = _selectedBaseline?.Snapshot?.Snapshot;
            var result = await row.Snapshot.InstancesAsync(type.Type.Id, 0, Page, since, _refresh.Token).ConfigureAwait(true);
            HeapObjects.Clear();
            foreach (var obj in result.Objects)
            {
                HeapObjects.Add(new HeapObjectRow(obj));
            }

            OnPropertyChanged(nameof(HasHeapObjects));
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonRpcRemoteException or JsonRpcConnectionLostException or OperationCanceledException)
        {
            PathsSummary = ex.Message;
        }
    }

    private async Task LoadPathsAsync(HeapObject obj)
    {
        HeapPaths.Clear();
        if (_selectedSnapshot is not { } row)
        {
            return;
        }

        try
        {
            var result = await row.Snapshot.PathsAsync(obj.Id, 10, _refresh.Token).ConfigureAwait(true);
            HeapPaths.Clear();
            for (var i = 0; i < result.Paths.Count; i++)
            {
                HeapPaths.Add(new HeapPathRow(i + 1, result.Paths[i]));
            }

            // A root may hold the object itself: that path goes through no referrer.
            var throughReferrers = result.Paths.Count(p => p.Steps.Count > 1);
            PathsSummary = result.Paths.Count == 0
                ? Localizer.Format("msg.profilingHeap.noPath", "{0} {1} isn't reachable from a root: the next collection frees it.", obj.TypeName, obj.Address)
                : row.Snapshot.Summary.FieldNames
                    ? Localizer.Format("msg.profilingHeap.pathsSummary", "{0} {1}: its shortest paths to roots, through {2} of its {3} referrers, each referrer with the field that holds the object below it", obj.TypeName, obj.Address, throughReferrers, result.Referrers)
                    : Localizer.Format("msg.profilingHeap.pathsSummaryNoFields", "{0} {1}: its shortest paths to roots, through {2} of its {3} referrers (a dump's paths also name the fields)", obj.TypeName, obj.Address, throughReferrers, result.Referrers);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonRpcRemoteException or JsonRpcConnectionLostException or OperationCanceledException)
        {
            PathsSummary = ex.Message;
        }
    }

    /// <summary>
    /// Compares the snapshot with the baseline object by object (M69b): through the session's recording of the GC's
    /// moves when both are its snapshots, matched otherwise. Null when it couldn't (the summary says why).
    /// </summary>
    private async Task<HeapComparisonResult?> CompareAsync(HeapSnapshotRow row, HeapSnapshotRow baseline)
    {
        var moves = Session.MovesPath is { } path && File.Exists(path) && Session.SnapshotPaths.Contains(row.Path) && Session.SnapshotPaths.Contains(baseline.Path)
            ? path
            : null;
        try
        {
            return await row.Snapshot.CompareAsync(baseline.Snapshot, moves, _refresh.Token).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonRpcRemoteException or JsonRpcConnectionLostException or OperationCanceledException)
        {
            AnalysisStatus = ex.Message;
            return null;
        }
    }

    private static string ComparisonSummary(HeapSnapshotRow row, HeapSnapshotRow baseline, HeapTypesResult types, HeapComparisonResult compared)
    {
        var how = compared.Method == "moves"
            ? Localizer.Format("msg.profilingHeap.comparedThroughMoves", "each object followed through the garbage collections between them ({0:N0})", compared.Gcs)
            : Localizer.Format("msg.profilingHeap.comparedByMatching", "objects matched by type, size and referrers, as {0}", compared.Reason ?? string.Empty);
        return Localizer.Format(
            "msg.profilingHeap.comparisonSummary",
            "Snapshot {0}: {1:N0} objects, {2}. Since snapshot {3}: {4:N0} created and still alive ({5}), {6:N0} freed ({7}), {8:N0} kept; {9}.",
            row.Number,
            types.Objects,
            DumpHeapRow.Bytes(types.Bytes),
            baseline.Number,
            compared.Created,
            DumpHeapRow.Bytes(compared.CreatedBytes),
            compared.Freed,
            DumpHeapRow.Bytes(compared.FreedBytes),
            compared.Kept,
            how);
    }

    /// <summary>What keeps the objects created since the baseline alive (M69b): the holders, the most created bytes first.</summary>
    private async Task LoadHoldersAsync()
    {
        Holders.Clear();
        HoldersSummary = null;
        if (_selectedSnapshot is not { } row || _selectedBaseline?.Snapshot is not { } baseline || !row.Snapshot.Analyzed)
        {
            return;
        }

        try
        {
            var result = await row.Snapshot.HoldersAsync(baseline.Snapshot, 0, Page, _refresh.Token).ConfigureAwait(true);
            if (!ReferenceEquals(row, _selectedSnapshot))
            {
                return;
            }

            Holders.Clear();
            foreach (var holder in result.Holders)
            {
                Holders.Add(new HeapHolderRow(holder));
            }

            HoldersSummary = Localizer.Format(
                "msg.profilingHeap.holdersSummary",
                "{0:N0} objects created since snapshot {1} are reachable ({2}); what keeps them alive: the nearest older object above them in the dominator tree, the most new bytes first",
                result.Created,
                baseline.Number,
                DumpHeapRow.Bytes(result.CreatedBytes));
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonRpcRemoteException or JsonRpcConnectionLostException or OperationCanceledException)
        {
            HoldersSummary = ex.Message;
        }
    }

    /// <summary>The session's full dump can be read as one more heap, with field names on its paths.</summary>
    public bool CanAnalyzeDumpHeap => HasDump && !Snapshots.Any(s => s.Path == Session.DumpPath);

    public ICommand AnalyzeDumpHeapCommand => new RelayCommand(() => _ = AnalyzeDumpHeapAsync());

    private async Task AnalyzeDumpHeapAsync()
    {
        if (Session.DumpPath is not { } dump || !File.Exists(dump) || !CanAnalyzeDumpHeap)
        {
            return;
        }

        HeapSummary = Localizer.Get("msg.profilingHeap.readingDump", "Reading the full dump's heap…");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_refresh.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var snapshot = await _diagnostics.OpenHeapSnapshotAsync(dump, timeout.Token).ConfigureAwait(true);
            var row = new HeapSnapshotRow(Snapshots.Count + 1, dump, snapshot);
            Snapshots.Add(row);
            OnPropertyChanged(nameof(CanAnalyzeDumpHeap));
            SelectedSnapshot = row;
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonRpcRemoteException or JsonRpcConnectionLostException or OperationCanceledException)
        {
            HeapSummary = Localizer.Format("msg.profilingHeap.dumpCouldNotBeRead", "The full dump's heap could not be read: {0}", ex.Message);
        }
    }

    /// <summary>A new snapshot shown: its analysis starts over.</summary>
    private void ResetHeapAnalysis()
    {
        SelectedHeapType = null; // another snapshot's type ids
        _reachableBytes = 0;
        AnalysisStatus = null;
        CanAnalyzeAnyway = false;
        HeapObjects.Clear();
        DominatorTree.Clear();
        Holders.Clear();
        HoldersSummary = null;
        HeapPaths.Clear();
        PathsSummary = null;
        OnPropertyChanged(nameof(IsAnalyzed));
        OnPropertyChanged(nameof(CanShowHolders));
        OnPropertyChanged(nameof(HasHeapObjects));
    }
}
