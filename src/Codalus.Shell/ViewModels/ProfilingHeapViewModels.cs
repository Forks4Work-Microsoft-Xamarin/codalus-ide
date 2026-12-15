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
/// the shortest paths from the selected object to its roots.
/// </summary>
public sealed partial class ProfilingReportViewModel
{
    private bool _showDominators;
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
        get => !_showDominators;
        set
        {
            if (value)
            {
                ShowDominators = false;
            }
        }
    }

    /// <summary>The dominator tree in place of the types: what each object alone keeps alive.</summary>
    public bool ShowDominators
    {
        get => _showDominators;
        set
        {
            if (SetField(ref _showDominators, value))
            {
                OnPropertyChanged(nameof(ShowTypes));
                OnPropertyChanged(nameof(PathsRow));
                OnPropertyChanged(nameof(PathsRowSpan));
                HeapPaths.Clear();
                PathsSummary = null;
                if (value)
                {
                    _ = LoadDominatorTreeAsync();
                }
            }
        }
    }

    /// <summary>The paths pane: under the type's referrers and objects, or the whole column beside the dominator tree.</summary>
    public int PathsRow => _showDominators ? 0 : 4;

    public int PathsRowSpan => _showDominators ? 5 : 1;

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
            OnPropertyChanged(nameof(ReachableBytes));
            await LoadHeapTypesAsync().ConfigureAwait(true);
            if (_showDominators)
            {
                await LoadDominatorTreeAsync().ConfigureAwait(true);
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
        if (_selectedHeapType is not { Type.Id: >= 0 } type || _selectedSnapshot is not { } row || !row.Snapshot.Analyzed || _selectedBaseline?.Snapshot is not null)
        {
            return;
        }

        try
        {
            var result = await row.Snapshot.InstancesAsync(type.Type.Id, 0, Page, _refresh.Token).ConfigureAwait(true);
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
        HeapPaths.Clear();
        PathsSummary = null;
        OnPropertyChanged(nameof(IsAnalyzed));
        OnPropertyChanged(nameof(HasHeapObjects));
    }
}
