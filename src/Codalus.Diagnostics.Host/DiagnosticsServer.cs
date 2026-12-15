using System.Collections.Concurrent;
using System.Text.Json;
using Codalus.Diagnostics.Host.Cpu;
using Codalus.Diagnostics.Host.Memory;
using Codalus.Diagnostics.Host.Sessions;
using Codalus.Diagnostics.Host.Trace;
using Codalus.Diagnostics.Protocol;
using Codalus.Rpc;

namespace Codalus.Diagnostics.Host;

/// <summary>
/// The diagnostics host's request handlers (ADR 0044, docs/diagnostics-protocol.md): live counter sessions, CPU trace
/// recordings, and opened traces with their views. Work runs on the thread pool, never on the RPC loop; long requests
/// (opening a large trace) are cancellable.
/// </summary>
internal sealed class DiagnosticsServer : IAsyncDisposable
{
    private readonly JsonRpcConnection _connection;
    private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, CounterSession> _counters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TraceRecording> _recordings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, OpenedTrace> _traces = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HeapGraph> _snapshots = new(StringComparer.Ordinal);

    /// <summary>Snapshots compared object by object (M69b), by the later one's id and its baseline's.</summary>
    private readonly ConcurrentDictionary<(string Later, string Earlier), HeapComparison> _comparisons = new();
    private int _shellProcess = -1;

    public DiagnosticsServer(JsonRpcConnection connection) => _connection = connection;

    public Task ExitRequested => _exit.Task;

    private static DiagnosticsJsonContext Json => DiagnosticsJsonContext.Default;

    public void Register()
    {
        var json = Json;
        _connection.OnRequest(DiagnosticsMethods.Initialize, json.DiagnosticsInitializeParams, json.DiagnosticsInitializeResult, (p, _) =>
        {
            _shellProcess = p.ProcessId;
            return Task.FromResult(new DiagnosticsInitializeResult(
                "codalus-diaghost",
                typeof(DiagnosticsServer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
                DiagnosticsMethods.ProtocolVersion));
        });
        _connection.OnRequest(DiagnosticsMethods.Processes, json.DiagnosticsEmpty, json.ProcessesResult, (_, _) => Task.Run(() => new ProcessesResult(DiagnosticsPort.Processes(_shellProcess))));
        _connection.OnRequest(DiagnosticsMethods.Resume, json.ProcessIdParams, json.DiagnosticsEmpty, (p, ct) => Guard(async () =>
        {
            await DiagnosticsPort.ResumeAsync(p.ProcessId, ct).ConfigureAwait(false);
            return new DiagnosticsEmpty();
        }));
        _connection.OnRequest(DiagnosticsMethods.CountersStart, json.CountersStartParams, json.SessionStartResult, (p, ct) => Guard(() => StartCountersAsync(p, ct)));
        _connection.OnRequest(DiagnosticsMethods.CountersStop, json.SessionParams, json.DiagnosticsEmpty, (p, ct) => Guard(() => StopCountersAsync(p.Session, ct)));
        _connection.OnRequest(DiagnosticsMethods.TraceStart, json.TraceStartParams, json.SessionStartResult, (p, ct) => Guard(() => StartTraceAsync(p, ct)));
        _connection.OnRequest(DiagnosticsMethods.TraceStop, json.SessionParams, json.TraceStopResult, (p, ct) => Guard(() => StopTraceAsync(p.Session, ct)));
        _connection.OnRequest(DiagnosticsMethods.TraceOpen, json.TraceOpenParams, json.TraceSummary, (p, ct) => Guard(() => OpenTraceAsync(p.Path, ct)));
        _connection.OnRequest(DiagnosticsMethods.TraceClose, json.TraceIdParams, json.DiagnosticsEmpty, (p, _) => Guard(() =>
        {
            if (_traces.TryRemove(p.Trace, out var trace))
            {
                trace.Dispose();
            }

            return Task.FromResult(new DiagnosticsEmpty());
        }));
        _connection.OnRequest(DiagnosticsMethods.CpuTree, json.CpuTreeParams, json.CpuTreeResult, (p, _) => View(p.Trace, p.Filter, v => v.TopDown(p.Filter, p.Node, p.Offset, p.Count)));
        _connection.OnRequest(DiagnosticsMethods.CpuCallers, json.CpuCallersParams, json.CpuTreeResult, (p, _) => View(p.Trace, p.Filter, v => v.BottomUp(p.Filter, p.Path, p.Offset, p.Count)));
        _connection.OnRequest(DiagnosticsMethods.CpuFunctions, json.CpuFunctionsParams, json.CpuFunctionsResult, (p, _) => View(p.Trace, p.Filter, v => v.Functions(p.Filter, p.Search, p.Offset, p.Count)));
        _connection.OnRequest(DiagnosticsMethods.CpuCallerCallee, json.CpuCallerCalleeParams, json.CpuCallerCalleeResult, (p, _) => View(p.Trace, p.Filter, v => v.CallerCallee(p.Filter, p.Function)));
        _connection.OnRequest(DiagnosticsMethods.CpuFlame, json.CpuFlameParams, json.CpuFlameResult, (p, _) => View(p.Trace, p.Filter, v => v.Flame(p.Filter, p.Root, p.MinFraction, p.MaxFrames)));
        _connection.OnRequest(DiagnosticsMethods.CpuTimeline, json.CpuTimelineParams, json.CpuTimelineResult, (p, _) => View(p.Trace, p.Filter, v => v.Timeline(p.Filter, p.Buckets)));
        _connection.OnRequest(DiagnosticsMethods.CpuCompare, json.CpuCompareParams, json.CpuCompareResult, (p, _) => Guard(() => Task.FromResult(CpuViews.Compare(Trace(p.Baseline).Data.ViewsOf(p.Filter.Profile), Trace(p.Trace).Data.ViewsOf(p.Filter.Profile), p.Filter, p.Count))));
        _connection.OnRequest(DiagnosticsMethods.AsyncTasks, json.AsyncTasksParams, json.AsyncTasksResult, (p, _) => Data(p.Trace, d => d.AsyncTasks(p.Filter, p.Search, p.Offset, p.Count)));
        _connection.OnRequest(DiagnosticsMethods.Threads, json.ThreadsParams, json.ThreadsResult, (p, _) => Data(p.Trace, d => d.Threads(p.Buckets)));
        _connection.OnRequest(DiagnosticsMethods.Exceptions, json.ExceptionsParams, json.ExceptionsResult, (p, ct) => Guard(async () =>
        {
            var trace = Trace(p.Trace);
            await trace.WaitForLinesAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return trace.Data.ExceptionGroups(p.Filter);
        }));
        _connection.OnRequest(DiagnosticsMethods.Activities, json.ActivitiesParams, json.ActivitiesResult, (p, _) => Data(p.Trace, d => d.Activities(p.Kind, p.Filter, p.ByTime, p.Offset, p.Count)));
        _connection.OnRequest(DiagnosticsMethods.FileIo, json.TraceIdParams, json.FileIoResult, (p, _) => Data(p.Trace, d => d.FileIo()));
        _connection.OnRequest(DiagnosticsMethods.EventStats, json.TraceIdParams, json.EventStatsResult, (p, _) => Data(p.Trace, d => d.EventStats()));
        _connection.OnRequest(DiagnosticsMethods.Events, json.EventsParams, json.EventsResult, (p, ct) => Data(p.Trace, d => d.Events(p.Filter, p.Offset, p.Count, ct)));
        _connection.OnRequest(DiagnosticsMethods.Export, json.ExportParams, json.ExportResult, (p, _) => Data(p.Trace, d => new ExportResult(p.OutputPath, TraceExport.Write(d, p.Filter, p.Format, p.OutputPath))));
        _connection.OnRequest(DiagnosticsMethods.HeapSnapshot, json.HeapSnapshotParams, json.HeapSnapshotResult, (p, ct) => Guard(() => HeapSnapshotRecorder.RecordAsync(p, ct)));
        _connection.OnRequest(DiagnosticsMethods.HeapOpen, json.HeapOpenParams, json.HeapSummary, (p, ct) => Guard(() => OpenSnapshotAsync(p.Path, ct)));
        _connection.OnRequest(DiagnosticsMethods.HeapClose, json.HeapIdParams, json.DiagnosticsEmpty, (p, ct) =>
        {
            _snapshots.TryRemove(p.Snapshot, out _);
            foreach (var key in _comparisons.Keys.Where(k => k.Later == p.Snapshot || k.Earlier == p.Snapshot))
            {
                _comparisons.TryRemove(key, out _);
            }

            return Task.FromResult(new DiagnosticsEmpty());
        });
        _connection.OnRequest(DiagnosticsMethods.HeapTypes, json.HeapTypesParams, json.HeapTypesResult, (p, _) => Guard(() => Task.FromResult(Snapshot(p.Snapshot).Types(
            p.Baseline is { } baseline ? Snapshot(baseline) : null,
            p.Search,
            p.Offset,
            p.Count,
            p.SortByRetained,
            p.Baseline is { } compared ? _comparisons.GetValueOrDefault((p.Snapshot, compared)) : null))));
        _connection.OnRequest(DiagnosticsMethods.HeapRoots, json.HeapRootsParams, json.HeapRootsResult, (p, _) => Guard(() => Task.FromResult(Snapshot(p.Snapshot).Referrers(p.Path, p.Offset, p.Count))));
        _connection.OnRequest(DiagnosticsMethods.HeapAnalyze, json.HeapAnalyzeParams, json.HeapAnalysisResult, (p, ct) => Guard(() => Task.FromResult(Analyze(Snapshot(p.Snapshot), p.MemoryLimit, ct))));
        _connection.OnRequest(DiagnosticsMethods.HeapDominators, json.HeapDominatorsParams, json.HeapObjectsResult, (p, _) => Guard(() => Task.FromResult(Analyzed(p.Snapshot).Dominators(p.Object, p.Offset, p.Count))));
        _connection.OnRequest(DiagnosticsMethods.HeapInstances, json.HeapInstancesParams, json.HeapObjectsResult, (p, _) => Guard(() => Task.FromResult(Analyzed(p.Snapshot).Instances(p.Type, p.Offset, p.Count, p.CreatedSince is { } since ? Comparison(p.Snapshot, since) : null))));
        _connection.OnRequest(DiagnosticsMethods.HeapPaths, json.HeapPathsParams, json.HeapPathsResult, (p, _) => Guard(() => Task.FromResult(Snapshot(p.Snapshot).Paths(p.Object, p.Count))));
        _connection.OnRequest(DiagnosticsMethods.HeapCompare, json.HeapCompareParams, json.HeapComparisonResult, (p, ct) => Guard(() => Task.FromResult(Compare(p, ct))));
        _connection.OnRequest(DiagnosticsMethods.HeapHolders, json.HeapHoldersParams, json.HeapHoldersResult, (p, _) => Guard(() => Task.FromResult(Analyzed(p.Snapshot).Holders(Comparison(p.Snapshot, p.Baseline), p.Offset, p.Count))));
        _connection.OnRequest(DiagnosticsMethods.CpuFiles, json.CpuFilesParams, json.CpuFilesResult, (p, ct) => Guard(async () =>
        {
            var trace = Trace(p.Trace);
            await trace.WaitForLinesAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return trace.Data.ViewsOf(p.Filter.Profile).Files(p.Filter);
        }));
        _connection.OnRequest(DiagnosticsMethods.CpuLines, json.CpuLinesParams, json.CpuLinesResult, (p, ct) => Guard(async () =>
        {
            var trace = Trace(p.Trace);
            await trace.WaitForLinesAsync(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return trace.Data.ViewsOf(p.Filter.Profile).Lines(p.Filter, p.File);
        }));
        _connection.OnRequest(DiagnosticsMethods.Shutdown, (_, _) => Task.FromResult<JsonElement?>(null));
        _connection.OnNotification(DiagnosticsMethods.Exit, json.DiagnosticsEmpty, _ => _exit.TrySetResult());
    }

    /// <summary>Runs a handler on the thread pool and maps argument errors to <see cref="DiagnosticsErrorCodes.TraceError"/>.</summary>
    private static async Task<T> Guard<T>(Func<Task<T>> action)
    {
        try
        {
            return await Task.Run(action).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or FormatException or NotSupportedException)
        {
            throw new JsonRpcHandlerException(DiagnosticsErrorCodes.TraceError, ex.Message);
        }
    }

    private Task<T> View<T>(string trace, CpuFilter filter, Func<CpuViews, T> view) => Guard(() => Task.FromResult(view(Trace(trace).Data.ViewsOf(filter.Profile))));

    private Task<T> Data<T>(string trace, Func<TraceData, T> view) => Guard(() => Task.FromResult(view(Trace(trace).Data)));

    private HeapGraph Snapshot(string id) =>
        _snapshots.TryGetValue(id, out var snapshot) ? snapshot : throw new JsonRpcHandlerException(DiagnosticsErrorCodes.UnknownTrace, "The snapshot isn't open. Open it again.");

    /// <summary>A snapshot whose dominator tree is computed, for the views that need it.</summary>
    private HeapGraph Analyzed(string id) =>
        Snapshot(id) is { Analysis: not null } graph ? graph : throw new JsonRpcHandlerException(DiagnosticsErrorCodes.NotAnalyzed, "The snapshot isn't analyzed yet.");

    /// <summary>
    /// The dominator tree, unless the host would then hold more than <paramref name="limit"/> for this snapshot: its
    /// graph, which is already in memory, and the analysis's arrays (M69, the roadmap's limits by memory).
    /// </summary>
    internal static HeapAnalysisResult Analyze(HeapGraph graph, long? limit, CancellationToken cancellationToken)
    {
        var needed = graph.GraphBytes + HeapAnalysis.EstimateBytes(graph.ObjectCount, graph.EdgeCount + graph.RootCount);
        if (graph.Analysis is null && limit is { } most && needed > most)
        {
            return new HeapAnalysisResult(false, needed, most, 0, 0, 0);
        }

        var analysis = graph.Analyze(cancellationToken);
        return new HeapAnalysisResult(true, needed, limit, analysis.ReachableObjects, analysis.ReachableBytes, analysis.Elapsed.TotalMilliseconds);
    }

    private HeapComparison Comparison(string later, string earlier) =>
        _comparisons.TryGetValue((later, earlier), out var comparison)
            ? comparison
            : throw new JsonRpcHandlerException(DiagnosticsErrorCodes.NotCompared, "The snapshots aren't compared yet.");

    /// <summary>Compares two open snapshots object by object (M69b), through the recorded moves when they cover both.</summary>
    private HeapComparisonResult Compare(HeapCompareParams parameters, CancellationToken cancellationToken)
    {
        var later = Snapshot(parameters.Snapshot);
        var earlier = Snapshot(parameters.Baseline);
        var comparison = _comparisons.GetValueOrDefault((parameters.Snapshot, parameters.Baseline));
        if (comparison is null)
        {
            MoveLog? moves = null;
            string? why = null;
            if (parameters.Moves is { } path)
            {
                try
                {
                    moves = MoveLog.Read(path, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    why = $"the recording of the moves could not be read: {ex.Message}";
                }
            }

            comparison = HeapComparison.Compute(earlier, later, moves, why, cancellationToken);
            _comparisons[(parameters.Snapshot, parameters.Baseline)] = comparison;
        }

        return new HeapComparisonResult(comparison.Method, comparison.Reason, comparison.Gcs, comparison.Created, comparison.CreatedBytes, comparison.Freed, comparison.FreedBytes, comparison.Kept, comparison.KeptBytes);
    }

    private async Task<HeapSummary> OpenSnapshotAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new JsonRpcHandlerException(DiagnosticsErrorCodes.TraceError, $"{path} doesn't exist.");
        }

        HeapGraph graph;
        try
        {
            graph = await Task.Run(() => HeapSources.Read(path, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not JsonRpcHandlerException)
        {
            throw new JsonRpcHandlerException(DiagnosticsErrorCodes.TraceError, $"{Path.GetFileName(path)} could not be read: {ex.Message}");
        }

        if (graph.ObjectCount == 0)
        {
            throw new JsonRpcHandlerException(DiagnosticsErrorCodes.TraceError, $"{Path.GetFileName(path)} has no heap snapshot.");
        }

        var id = Guid.NewGuid().ToString("N");
        _snapshots[id] = graph;
        return new HeapSummary(id, path, graph.ObjectCount, graph.Bytes, graph.TypeCount, graph.RootCount)
        {
            Integrity = graph.Integrity,
            Format = graph.Format,
            FieldNames = graph.HasFieldNames,
            References = graph.EdgeCount,
            HostBytes = graph.GraphBytes,
        };
    }

    private OpenedTrace Trace(string id) =>
        _traces.TryGetValue(id, out var trace) ? trace : throw new JsonRpcHandlerException(DiagnosticsErrorCodes.UnknownTrace, "The trace isn't open. Open it again.");

    // ------------------------------------------------------------------ counters

    private async Task<SessionStartResult> StartCountersAsync(CountersStartParams parameters, CancellationToken cancellationToken)
    {
        await StopCountersAsync(parameters.Session, cancellationToken).ConfigureAwait(false);
        var json = Json;
        var session = new CounterSession(
            parameters,
            update => _connection.NotifyAsync(DiagnosticsMethods.CountersUpdate, update, json.CountersUpdate, CancellationToken.None),
            events => _connection.NotifyAsync(DiagnosticsMethods.RuntimeEvents, events, json.RuntimeEventsUpdate, CancellationToken.None),
            async error =>
            {
                _counters.TryRemove(new KeyValuePair<string, CounterSession>(parameters.Session, null!));
                await NotifyEndedAsync(parameters.Session, error).ConfigureAwait(false);
            });
        var name = await session.StartAsync(cancellationToken).ConfigureAwait(false);
        _counters[parameters.Session] = session;
        return new SessionStartResult(name);
    }

    private async Task<DiagnosticsEmpty> StopCountersAsync(string id, CancellationToken cancellationToken)
    {
        if (_counters.TryRemove(id, out var session))
        {
            try
            {
                await session.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // A process held by a debugger answers later; the session is forgotten either way.
            }

            await session.DisposeAsync().ConfigureAwait(false);
        }

        return new DiagnosticsEmpty();
    }

    private async Task NotifyEndedAsync(string session, string? error)
    {
        try
        {
            await _connection.NotifyAsync(DiagnosticsMethods.SessionEnded, new SessionEndedParams(session, error), Json.SessionEndedParams, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or JsonRpcConnectionLostException)
        {
        }
    }

    // ------------------------------------------------------------------ traces

    private async Task<SessionStartResult> StartTraceAsync(TraceStartParams parameters, CancellationToken cancellationToken)
    {
        var recording = new TraceRecording(parameters);
        var name = await recording.StartAsync(cancellationToken).ConfigureAwait(false);
        _recordings[parameters.Session] = recording;
        _ = recording.Completion.ContinueWith(
            _ =>
            {
                // The process exited before Stop: say so (Stop still returns the file).
                if (_recordings.ContainsKey(parameters.Session))
                {
                    _ = NotifyEndedAsync(parameters.Session, null);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.None,
            TaskScheduler.Default);
        return new SessionStartResult(name);
    }

    private async Task<TraceStopResult> StopTraceAsync(string id, CancellationToken cancellationToken)
    {
        if (!_recordings.TryRemove(id, out var recording))
        {
            throw new JsonRpcHandlerException(DiagnosticsErrorCodes.UnknownSession, "No trace is being recorded in that session.");
        }

        try
        {
            return await recording.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await recording.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<TraceSummary> OpenTraceAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            throw new JsonRpcHandlerException(DiagnosticsErrorCodes.TraceError, $"{path} doesn't exist.");
        }

        OpenedTrace trace;
        try
        {
            trace = await Task.Run(() => OpenedTrace.Open(path, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not JsonRpcHandlerException)
        {
            throw new JsonRpcHandlerException(DiagnosticsErrorCodes.TraceError, $"{Path.GetFileName(path)} could not be read: {ex.Message}");
        }

        var id = Guid.NewGuid().ToString("N");
        _traces[id] = trace;
        var data = trace.Data;
        var profile = data.Profile(ProfileKinds.Cpu);
        var managed = profile.Samples.Count(s => !s.External);
        return new TraceSummary(
            id,
            path,
            profile.ProcessName,
            profile.ProcessId,
            profile.Duration,
            managed,
            profile.Samples.Count - managed,
            profile.FunctionCount,
            data.ViewsOf(ProfileKinds.Cpu).Threads(),
            data.ProfileSummaries(),
            data.EventCount,
            data.Tasks.Count,
            data.Requests.Count,
            data.Commands.Count,
            data.Spans.Count,
            data.Pool.Count,
            data.Io is not null);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var session in _counters.Values)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var recording in _recordings.Values)
        {
            await recording.DisposeAsync().ConfigureAwait(false);
        }

        foreach (var trace in _traces.Values)
        {
            trace.Dispose();
        }

        _counters.Clear();
        _recordings.Clear();
        _traces.Clear();
        _snapshots.Clear();
    }
}

/// <summary>An opened trace: its profile and views, and the source lines being resolved in the background.</summary>
internal sealed class OpenedTrace : IDisposable
{
    private readonly NettraceReader _reader;
    private readonly CancellationTokenSource _lifetime = new();

    private OpenedTrace(TraceData data, NettraceReader reader)
    {
        _reader = reader;
        Data = data;
        Lines = Task.Run(() => _reader.ResolveLines(data, _lifetime.Token), _lifetime.Token);
    }

    public TraceData Data { get; }

    public Task Lines { get; }

    public static OpenedTrace Open(string path, CancellationToken cancellationToken)
    {
        var (data, reader) = NettraceReader.ReadAll(path, cancellationToken);
        return new OpenedTrace(data, reader);
    }

    /// <summary>Waits a while for source lines; views answer without them after that (and say they aren't resolved).</summary>
    public async Task WaitForLinesAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await Lines.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Lines that couldn't be read: the views answer without them.
        }
    }

    public void Dispose()
    {
        _lifetime.Cancel();
        try
        {
            Lines.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }

        _reader.Dispose();
        _lifetime.Dispose();
    }
}
