using Codalus.Diagnostics.Protocol;
using Codalus.Rpc;

namespace Codalus.Workbench.Diagnostics;

/// <summary>
/// A GC heap snapshot opened in the diagnostics host (ADR 0046): its summary, its types (or their growth against
/// another snapshot) and the paths to roots, a page at a time. Opened again when the host has restarted since, and
/// analyzed again then if it was (M69, ADR 0128): its dominator tree, retained sizes and each object's paths to roots.
/// A <c>.gcdump</c> or a dump opens the same way.
/// </summary>
public sealed class HeapSnapshot : IAsyncDisposable
{
    private readonly DiagnosticsService _service;
    private readonly SemaphoreSlim _opening = new(1, 1);
    private string? _id;
    private int _generation = -1;
    private bool _analyzed;

    /// <summary>The baselines compared with (M69b), with the recording of the moves each was compared through: compared again after a host restart.</summary>
    private readonly Dictionary<HeapSnapshot, string?> _compared = [];

    internal HeapSnapshot(DiagnosticsService service, string path)
    {
        _service = service;
        Path = path;
    }

    public string Path { get; }

    public HeapSummary Summary { get; private set; } = null!;

    private static DiagnosticsJsonContext Json => DiagnosticsService.Json;

    internal async Task OpenAsync(CancellationToken cancellationToken)
    {
        await _opening.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var generation = _service.Generation;
            Summary = await _service.InvokeAsync(DiagnosticsMethods.HeapOpen, new HeapOpenParams(Path), Json.HeapOpenParams, Json.HeapSummary, cancellationToken).ConfigureAwait(false);
            _id = Summary.Snapshot;
            _generation = Math.Max(generation, _service.Generation);
        }
        finally
        {
            _opening.Release();
        }
    }

    private async Task<string> IdAsync(CancellationToken cancellationToken)
    {
        if (_id is null || _generation != _service.Generation)
        {
            await OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        return _id!;
    }

    private async Task<T> RetryAsync<T>(Func<Task<T>> request, CancellationToken cancellationToken)
    {
        try
        {
            return await request().ConfigureAwait(false);
        }
        catch (JsonRpcRemoteException ex) when (ex.Code == DiagnosticsErrorCodes.UnknownTrace || (ex.Code == DiagnosticsErrorCodes.NotAnalyzed && _analyzed))
        {
            // A host that restarted opens the snapshot again, and analyzes it again if it was (the user said yes to its memory once).
            await OpenAsync(cancellationToken).ConfigureAwait(false);
            if (_analyzed)
            {
                await AnalyzeOnceAsync(null, cancellationToken).ConfigureAwait(false);
            }

            return await request().ConfigureAwait(false);
        }
    }

    /// <summary>Whether the dominator tree is computed: the retained sizes and the Dominators view need it.</summary>
    public bool Analyzed => _analyzed;

    /// <summary>
    /// Computes the dominator tree, unless the host would then hold more than <paramref name="memoryLimit"/> for the
    /// snapshot: the answer then says how much it needs, and nothing is computed until it's asked again without a limit.
    /// </summary>
    public Task<HeapAnalysisResult> AnalyzeAsync(long? memoryLimit, CancellationToken cancellationToken) =>
        RetryAsync(() => AnalyzeOnceAsync(memoryLimit, cancellationToken), cancellationToken);

    private async Task<HeapAnalysisResult> AnalyzeOnceAsync(long? memoryLimit, CancellationToken cancellationToken)
    {
        var id = await IdAsync(cancellationToken).ConfigureAwait(false);
        var result = await _service.InvokeAsync(DiagnosticsMethods.HeapAnalyze, new HeapAnalyzeParams(id, memoryLimit), Json.HeapAnalyzeParams, Json.HeapAnalysisResult, cancellationToken).ConfigureAwait(false);
        _analyzed |= result.Done;
        return result;
    }

    /// <summary>The objects <paramref name="objectId"/> keeps alive (null: the tree's first level), the most retained first.</summary>
    public Task<HeapObjectsResult> DominatorsAsync(int? objectId, int offset, int count, CancellationToken cancellationToken) =>
        RetryAsync(
            async () =>
            {
                var id = await IdAsync(cancellationToken).ConfigureAwait(false);
                return await _service.InvokeAsync(DiagnosticsMethods.HeapDominators, new HeapDominatorsParams(id, objectId, offset, count), Json.HeapDominatorsParams, Json.HeapObjectsResult, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>A type's objects, the most retained first.</summary>
    public Task<HeapObjectsResult> InstancesAsync(int type, int offset, int count, CancellationToken cancellationToken) =>
        InstancesAsync(type, offset, count, null, cancellationToken);

    /// <summary>A type's objects (only those created since <paramref name="createdSince"/>, once compared with it), the most retained first.</summary>
    public Task<HeapObjectsResult> InstancesAsync(int type, int offset, int count, HeapSnapshot? createdSince, CancellationToken cancellationToken) =>
        ComparedAsync(
            createdSince,
            async () =>
            {
                var since = createdSince is null ? null : await createdSince.IdAsync(cancellationToken).ConfigureAwait(false);
                var id = await IdAsync(cancellationToken).ConfigureAwait(false);
                return await _service.InvokeAsync(DiagnosticsMethods.HeapInstances, new HeapInstancesParams(id, type, offset, count) { CreatedSince = since }, Json.HeapInstancesParams, Json.HeapObjectsResult, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>
    /// Compares this snapshot with an earlier one object by object (M69b): through the GC's moves in
    /// <paramref name="moves"/> (a recording of <see cref="TraceTools.Moves"/> that covers both) when it can, matched
    /// by type, size and referrers otherwise. The types then list what was created and freed, and
    /// <see cref="HoldersAsync"/> what keeps the created objects alive.
    /// </summary>
    public Task<HeapComparisonResult> CompareAsync(HeapSnapshot baseline, string? moves, CancellationToken cancellationToken) =>
        RetryAsync(() => CompareOnceAsync(baseline, moves, cancellationToken), cancellationToken);

    private async Task<HeapComparisonResult> CompareOnceAsync(HeapSnapshot baseline, string? moves, CancellationToken cancellationToken)
    {
        var baselineId = await baseline.IdAsync(cancellationToken).ConfigureAwait(false);
        var id = await IdAsync(cancellationToken).ConfigureAwait(false);
        var result = await _service.InvokeAsync(DiagnosticsMethods.HeapCompare, new HeapCompareParams(id, baselineId, moves), Json.HeapCompareParams, Json.HeapComparisonResult, cancellationToken).ConfigureAwait(false);
        lock (_compared)
        {
            _compared[baseline] = moves;
        }

        return result;
    }

    /// <summary>What keeps the objects created since <paramref name="baseline"/> alive (compared with it, and analyzed), the most created bytes first.</summary>
    public Task<HeapHoldersResult> HoldersAsync(HeapSnapshot baseline, int offset, int count, CancellationToken cancellationToken) =>
        ComparedAsync(
            baseline,
            async () =>
            {
                var baselineId = await baseline.IdAsync(cancellationToken).ConfigureAwait(false);
                var id = await IdAsync(cancellationToken).ConfigureAwait(false);
                return await _service.InvokeAsync(DiagnosticsMethods.HeapHolders, new HeapHoldersParams(id, baselineId, offset, count), Json.HeapHoldersParams, Json.HeapHoldersResult, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>A request that needs the comparison with <paramref name="baseline"/>: a host that restarted compares the two again first.</summary>
    private Task<T> ComparedAsync<T>(HeapSnapshot? baseline, Func<Task<T>> request, CancellationToken cancellationToken) =>
        RetryAsync(
            async () =>
            {
                try
                {
                    return await request().ConfigureAwait(false);
                }
                catch (JsonRpcRemoteException ex) when (ex.Code == DiagnosticsErrorCodes.NotCompared && baseline is not null)
                {
                    string? moves;
                    lock (_compared)
                    {
                        if (!_compared.TryGetValue(baseline, out moves))
                        {
                            throw;
                        }
                    }

                    await CompareOnceAsync(baseline, moves, cancellationToken).ConfigureAwait(false);
                    return await request().ConfigureAwait(false);
                }
            },
            cancellationToken);

    /// <summary>Up to <paramref name="count"/> of an object's shortest paths to its roots, one through each referrer, the nearest first.</summary>
    public Task<HeapPathsResult> PathsAsync(int objectId, int count, CancellationToken cancellationToken) =>
        RetryAsync(
            async () =>
            {
                var id = await IdAsync(cancellationToken).ConfigureAwait(false);
                return await _service.InvokeAsync(DiagnosticsMethods.HeapPaths, new HeapPathsParams(id, objectId, count), Json.HeapPathsParams, Json.HeapPathsResult, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>Types by size, or by growth since <paramref name="baseline"/>.</summary>
    public Task<HeapTypesResult> TypesAsync(HeapSnapshot? baseline, string? search, int offset, int count, CancellationToken cancellationToken) =>
        TypesAsync(baseline, search, offset, count, sortByRetained: false, cancellationToken);

    /// <summary>Types by size, by what they keep alive once analyzed (<paramref name="sortByRetained"/>), or by growth since <paramref name="baseline"/>.</summary>
    public Task<HeapTypesResult> TypesAsync(HeapSnapshot? baseline, string? search, int offset, int count, bool sortByRetained, CancellationToken cancellationToken) =>
        RetryAsync(
            async () =>
            {
                var baselineId = baseline is null ? null : await baseline.IdAsync(cancellationToken).ConfigureAwait(false);
                var id = await IdAsync(cancellationToken).ConfigureAwait(false);
                return await _service.InvokeAsync(DiagnosticsMethods.HeapTypes, new HeapTypesParams(id, baselineId, search, offset, count) { SortByRetained = sortByRetained }, Json.HeapTypesParams, Json.HeapTypesResult, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    /// <summary>What holds a type's objects: the referrers of <paramref name="path"/> (type ids from the type up).</summary>
    public Task<HeapRootsResult> ReferrersAsync(IReadOnlyList<int> path, int offset, int count, CancellationToken cancellationToken) =>
        RetryAsync(
            async () =>
            {
                var id = await IdAsync(cancellationToken).ConfigureAwait(false);
                return await _service.InvokeAsync(DiagnosticsMethods.HeapRoots, new HeapRootsParams(id, path, offset, count), Json.HeapRootsParams, Json.HeapRootsResult, cancellationToken).ConfigureAwait(false);
            },
            cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_id is { } id && _generation == _service.Generation)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await _service.InvokeAsync(DiagnosticsMethods.HeapClose, new HeapIdParams(id), Json.HeapIdParams, Json.DiagnosticsEmpty, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonRpcRemoteException or JsonRpcConnectionLostException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }

        _id = null;
        _opening.Dispose();
    }
}
