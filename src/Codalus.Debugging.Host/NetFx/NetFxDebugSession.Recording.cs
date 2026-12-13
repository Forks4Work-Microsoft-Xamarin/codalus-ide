using System.Globalization;
using System.Text.Json;
using Codalus.Debugging.Host.CoreClr;
using Codalus.Debugging.Host.Mono;
using Codalus.Debugging.Recording;

namespace Codalus.Debugging.Host.NetFx;

/// <summary>
/// The recorded history (M67a, ADR 0122): a program the debugger launched with <see cref="NetFxDebugArguments.Recording"/>
/// loads the call recorder, which writes its calls into a file. At a stop, <c>stepBack</c> shows the stopped thread's
/// newest recorded event instead of the live program: its stack rebuilt from the recording, each frame's arguments
/// (and, where a call returned, its value) as they were. <c>stepBack</c> and <c>next</c> (or <c>stepIn</c>) walk the
/// events, <c>stepOut</c> goes to where the call returns, <c>reverseContinue</c> to the oldest, and
/// <c>codalus/returnToLive</c> (or a step past the newest) back to the live program; <c>continue</c> goes back and runs.
/// The recorded frames' values can't be changed or evaluated beyond their names: the program isn't there any more.
/// </summary>
internal sealed partial class NetFxDebugSession
{
    /// <summary>Leaves the recorded history for the live program (M67a).</summary>
    public const string ReturnToLiveCommand = "codalus/returnToLive";

    /// <summary>The recording's file, while the program is recorded.</summary>
    private string? _recording;

    /// <summary>The Timeline's request (M67b).</summary>
    public const string TimelineCommand = "codalus/timeline";

    /// <summary>Enters the recorded history at a position the Timeline lists (M67b).</summary>
    public const string ShowRecordedCommand = "codalus/showRecorded";

    /// <summary>The most calls the Timeline is sent at once, the newest.</summary>
    private const int TimelineLimit = 2000;

    /// <summary>The thread's history being shown, null while the live program is.</summary>
    private RecordedHistory? _history;

    /// <summary>The recording as it was at this stop, read once (null until asked), and each thread's history in it.</summary>
    private RecordingSnapshot? _stopRecording;
    private readonly Dictionary<int, RecordedHistory?> _stopHistories = [];
    private int _position;
    private RecordedValues? _recordedValues;
    private readonly Dictionary<int, (RecordedPosition Position, int Frame)> _recordedFrames = [];

    /// <summary>The modules recorded frames name that the program no longer has loaded, opened for their names and lines.</summary>
    private readonly Dictionary<string, ClrModuleInfo?> _unloadedModules = new(s_paths);

    /// <summary>The recorded variables of the frames handed out, by frame id, for <c>evaluate</c>.</summary>
    private readonly Dictionary<int, List<Variable>> _recordedLocals = [];

    private string RecordingsFolder => Path.Combine(Path.GetTempPath(), "codalus-recordings");

    /// <summary>
    /// Asks the launch's program to load the call recorder (<see cref="Recorder"/>): the modules it records, where its
    /// recording goes and how big it gets. A launch that can't be recorded runs as it is, and the Debug Console says why.
    /// </summary>
    private NetFxDebugArguments PrepareRecording(NetFxDebugArguments arguments)
    {
        if (arguments.Recording is not { } options || arguments.InProcess || arguments.WaitFolder is { Length: > 0 } || string.IsNullOrEmpty(arguments.Program))
        {
            return arguments;
        }

        void Note(string text) => _ = dap.SendEventAsync(DapEvents.Output, new OutputEvent(text + "\n", "console"), DapJsonContext.Default.OutputEvent);

        if (debugger.RecorderLibrary is not { } library)
        {
            log.WriteLine("The program isn't recorded: this build of the debugger has no call recorder.");
            return arguments;
        }

        if (arguments.Env?.ContainsKey("CORECLR_PROFILER") == true || arguments.Env?.ContainsKey("DOTNET_PROFILER") == true
            || Environment.GetEnvironmentVariable("CORECLR_PROFILER") is { Length: > 0 })
        {
            Note("The program's calls aren't recorded for Step Back: it has a profiler of its own (CORECLR_PROFILER).");
            return arguments;
        }

        var program = Recorder.ProgramFile(arguments.Program, arguments.Args ?? []);
        var modules = Recorder.UserModules(Path.IsPathRooted(program) || string.IsNullOrEmpty(arguments.Cwd) ? program : Path.Combine(arguments.Cwd, program));
        if (modules.Count == 0)
        {
            Note($"The program's calls aren't recorded for Step Back: no assembly next to {Path.GetFileName(program)} has symbols and isn't optimized (a Debug build has both).");
            return arguments;
        }

        var folder = Directory.CreateDirectory(RecordingsFolder).FullName;
        RemoveOldRecordings(folder);
        var path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".recording");
        var environment = new Dictionary<string, string>(arguments.Env ?? [], StringComparer.Ordinal)
        {
            [Recorder.ProfilerVariable] = library,
            ["CODALUS_RECORDER_LOG"] = path,
            ["CODALUS_RECORDER_MODULES"] = string.Join(';', modules),
            ["CODALUS_RECORDER_SIZE_MB"] = Math.Clamp(options.SizeMegabytes, 1, 4096).ToString(CultureInfo.InvariantCulture),
            ["CODALUS_RECORDER_STRING_CHARS"] = Math.Clamp(options.StringCharacters, 0, 1024).ToString(CultureInfo.InvariantCulture),
        };

        // A program with a profiler doesn't take the debugger's Edit and Continue flags (the runtime's CanSetEnCBits), so
        // its debug-built modules take edits (Hot Reload, Edit and Continue) by the runtime's own setting, read as they load.
        environment.TryAdd("DOTNET_MODIFIABLE_ASSEMBLIES", "debug");
        _recording = path;
        log.WriteLine($"Recording the calls of {string.Join(", ", modules)} into {path}.");
        Note($"Recording the calls of {string.Join(", ", modules)} for Step Back (the debug.recording setting turns it off).");
        return arguments with { Env = environment };
    }

    /// <summary>Recordings a session that ended abruptly left behind, a day old or more.</summary>
    private static void RemoveOldRecordings(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*.recording"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-1))
                {
                    File.Delete(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still mapped by a program that runs on.
            }
        }
    }

    /// <summary>Removes this session's recording (a program that runs on detached keeps it, where its OS won't let it go).</summary>
    private void RemoveRecording()
    {
        if (_recording is { } path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        foreach (var info in _unloadedModules.Values)
        {
            info?.Dispose();
        }

        _unloadedModules.Clear();
    }

    /// <summary>The requests the recorded history answers, or changes; the rest go on to the live program's.</summary>
    private async Task<(bool Handled, JsonElement? Result)> HandleRecordedAsync(string command, JsonElement arguments)
    {
        var json = DapJsonContext.Default;
        switch (command)
        {
            case "stepBack":
                await StepBackAsync(Read(arguments, json.ThreadArguments)!.ThreadId, oldest: false).ConfigureAwait(false);
                return (true, null);
            case "reverseContinue":
                await StepBackAsync(Read(arguments, json.ThreadArguments)!.ThreadId, oldest: true).ConfigureAwait(false);
                return (true, null);
            case ReturnToLiveCommand:
                await ReturnToLiveAsync().ConfigureAwait(false);
                return (true, null);
            case TimelineCommand:
                return (true, JsonSerializer.SerializeToElement(Timeline(Read(arguments, json.TimelineArguments)!), json.TimelineResponse));
            case ShowRecordedCommand:
                var show = Read(arguments, json.ShowRecordedArguments)!;
                await ShowRecordedAsync(show.ThreadId, show.Position).ConfigureAwait(false);
                return (true, null);
        }

        if (_history is not { } history)
        {
            return (false, null);
        }

        switch (command)
        {
            case "next" or "stepIn":
                await MoveAsync(_position + 1 < history.Count ? _position + 1 : null).ConfigureAwait(false);
                return (true, null);
            case "stepOut":
                await MoveAsync(history.AfterReturn(_position)).ConfigureAwait(false);
                return (true, null);
            case "continue":
                // Back to the live program, which runs on.
                lock (_gate)
                {
                    LeaveHistory();
                }

                return (false, null);
            case "stackTrace":
                var stack = Read(arguments, json.StackTraceArguments)!;
                if (stack.ThreadId != (int)history.ThreadId)
                {
                    return (false, null);
                }

                return (true, JsonSerializer.SerializeToElement(RecordedStackTrace(stack.StartFrame ?? 0, stack.Levels ?? 0), json.StackTraceResponse));
            case "scopes":
                var frameId = Read(arguments, json.ScopesArguments)!.FrameId;
                return _recordedFrames.ContainsKey(frameId)
                    ? (true, JsonSerializer.SerializeToElement(new ScopesResponse(RecordedScopes(frameId)), json.ScopesResponse))
                    : (false, null);
            case "evaluate":
                var evaluate = Read(arguments, json.EvaluateArguments)!;
                if (evaluate.FrameId is { } id && !_recordedFrames.ContainsKey(id))
                {
                    return (false, null);
                }

                return (true, JsonSerializer.SerializeToElement(RecordedEvaluate(evaluate.Expression, evaluate.FrameId), json.EvaluateResponse));
            case "setVariable" or "setExpression" or "goto" or "gotoTargets" or "stepInTargets" or MakeObjectIdCommand or RegistersCommand or "disassemble":
                throw new DapRequestException("The program is shown as it was at a recorded call: Return to Live to change or inspect it.");
            default:
                return (false, null);
        }
    }

    /// <summary>Step Back (or Reverse Continue, to the oldest): into the thread's recorded history, or further back in it.</summary>
    private async Task StepBackAsync(int threadId, bool oldest)
    {
        lock (_gate)
        {
            RequireStopped();
            if (_history is { } shown && (int)shown.ThreadId == threadId)
            {
                if (_position == 0)
                {
                    throw new DapRequestException("This is the oldest call the recording has.");
                }

                _position = oldest ? 0 : _position - 1;
            }
            else
            {
                var history = HistoryOf(threadId);
                _history = history;
                _recordedValues ??= new RecordedValues(Types, mt => Process.TypeOfMethodTable(mt));
                _position = oldest ? 0 : history.Count - 1;
            }
        }

        await ShowPositionAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The thread's recorded history at this stop (under the gate), read from the recording once a stop; why it can't
    /// be shown, as a request's failure.
    /// </summary>
    private RecordedHistory HistoryOf(int threadId)
    {
        if (_recording is not { } path)
        {
            throw new DapRequestException("The program's calls aren't recorded: Step Back needs a program the debugger started with recording on (debug.recording).");
        }

        if (_stopRecording is null)
        {
            try
            {
                _stopRecording = RecordingReader.Read(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                throw new DapRequestException($"The recording can't be read: {ex.Message}");
            }

            if (_stopRecording is null)
            {
                throw new DapRequestException("Nothing is recorded yet: the program's runtime didn't load the recorder.");
            }

            foreach (var note in _stopRecording.Notes)
            {
                log.WriteLine("The recorder noted: " + note);
            }
        }

        if (!_stopHistories.TryGetValue(threadId, out var history))
        {
            history = _stopRecording.Threads.TryGetValue((ulong)threadId, out var thread) ? new RecordedHistory(_stopRecording, thread) : null;
            _stopHistories[threadId] = history;
        }

        return history is { Count: > 0 } ? history : throw new DapRequestException("No call of your code is recorded on this thread.");
    }

    /// <summary>The Timeline at a position the Timeline listed: into the thread's history there, or to it in the history shown.</summary>
    private async Task ShowRecordedAsync(int threadId, int position)
    {
        lock (_gate)
        {
            RequireStopped();
            var history = _history is { } shown && (int)shown.ThreadId == threadId ? shown : HistoryOf(threadId);
            if (position < 0 || position >= history.Count)
            {
                throw new DapRequestException("That call isn't in the recording any more.");
            }

            _history = history;
            _recordedValues ??= new RecordedValues(Types, mt => Process.TypeOfMethodTable(mt));
            _position = position;
        }

        await ShowPositionAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The Timeline (M67b): the thread's recorded calls of the method shown (the recorded call's, or the live stop's
    /// innermost recorded call's) with the calls each made, or all of them; the newest that match the filter.
    /// </summary>
    private TimelineResponse Timeline(TimelineArguments arguments)
    {
        lock (_gate)
        {
            RequireStopped();
            var history = HistoryOf(arguments.ThreadId);
            var calls = history.Calls;
            // The call shown: in the history, the one at the position; live, the innermost still running (the stop's
            // method, or the user's code nearest it).
            var current = _history == history ? history.CallAt(_position) : history.Running;
            var function = current is { } c ? calls[c].Function : null;
            _recordedValues ??= new RecordedValues(Types, mt => Process.TypeOfMethodTable(mt));

            // The method's own calls (depth 0) and the calls each made (depth 1); or every call, at its depth.
            var listed = new List<(int Call, int Depth)>();
            if (arguments.AllCalls || function is null)
            {
                for (var i = 0; i < calls.Count; i++)
                {
                    listed.Add((i, calls[i].Depth));
                }
            }
            else
            {
                for (var i = 0; i < calls.Count; i++)
                {
                    if (calls[i].Function.Index == function.Index)
                    {
                        listed.Add((i, 0));
                    }
                    else if (calls[i].Caller is { } caller && calls[caller].Function.Index == function.Index)
                    {
                        listed.Add((i, 1));
                    }
                }
            }

            var filter = arguments.Filter?.Trim();
            var limit = arguments.Count is > 0 and var count ? Math.Min(count, TimelineLimit) : TimelineLimit;
            var result = new List<TimelineCall>();
            var total = 0;
            for (var i = listed.Count - 1; i >= 0; i--)
            {
                var call = TimelineEntry(history, listed[i].Call, listed[i].Depth, listed[i].Call == current);
                if (!string.IsNullOrEmpty(filter) && !Matches(call, filter))
                {
                    continue;
                }

                total++;
                if (result.Count < limit)
                {
                    result.Add(call);
                }
            }

            result.Reverse();
            var method = arguments.AllCalls || function is null ? null : Method(function) is var (info, token) && info is not null ? info.MethodDisplayName(token) : null;
            return new TimelineResponse([.. result], total, method);
        }

        static bool Matches(TimelineCall call, string filter) =>
            call.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || call.Arguments.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || call.Result?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>A recorded call as the Timeline shows it, its values as Locals show them.</summary>
    private TimelineCall TimelineEntry(RecordedHistory history, int index, int depth, bool current)
    {
        var call = history.Calls[index];
        var (info, token) = Method(call.Function);
        var name = info?.MethodDisplayName(token) ?? $"[{Path.GetFileName(call.Function.Module)}]";
        var method = info?.Method(token);
        var signature = info is null ? null : RecordedValues.Signature(info, token);

        var names = new List<string>();
        if (method is { IsStatic: false })
        {
            names.Add("this");
        }

        names.AddRange(method?.ParameterNames ?? []);
        var enter = call.EnterEvent;
        var arguments = new System.Text.StringBuilder();
        for (var i = 0; i < enter.Values.Count; i++)
        {
            if (i > 0)
            {
                arguments.Append(", ");
            }

            var argument = i < names.Count && !enter.ValuesAsBytes ? names[i] : "arg" + i.ToString(CultureInfo.InvariantCulture);
            var type = !enter.ValuesAsBytes && signature?.Parameters is { } parameters && i < parameters.Count ? parameters[i] : null;
            arguments.Append(argument).Append(": ").Append(_recordedValues!.Format(enter.Values[i], type).Text);
        }

        if (enter.ValuesCut)
        {
            arguments.Append(", …");
        }

        string? result = null;
        if (call.Threw)
        {
            result = call.ThrowEvent?.Values is [var exception, ..] ? _recordedValues!.Format(exception, null).Text : "an exception";
        }
        else if (call.EndEvent?.Values is [var returned, ..] && call.Function.Returns)
        {
            result = _recordedValues!.Format(returned, signature?.Returned).Text;
        }

        var duration = call.EndEvent is { } end ? history.Recording.Between(enter.Ticks, end.Ticks)?.TotalMilliseconds : null;
        var time = history.Recording.TimeOf(enter.Ticks)?.ToString("O", CultureInfo.InvariantCulture);
        return new TimelineCall(call.Enter, depth, name, arguments.ToString(), result, call.Threw, call.End is not null, duration, time, current, call.Throw);
    }

    /// <summary>Step Forward (or Step Out) in the history: to <paramref name="position"/>, or back to the live program when there's none.</summary>
    private async Task MoveAsync(int? position)
    {
        if (position is not { } next)
        {
            await ReturnToLiveAsync().ConfigureAwait(false);
            return;
        }

        lock (_gate)
        {
            _position = next;
        }

        await ShowPositionAsync().ConfigureAwait(false);
    }

    private async Task ShowPositionAsync()
    {
        RecordedPositionEvent shown;
        string description;
        lock (_gate)
        {
            var history = _history!;
            ClearHandles();
            var position = history[_position];
            var time = history.Recording.TimeOf(position.Event.Ticks)?.ToString("O", CultureInfo.InvariantCulture);
            shown = new RecordedPositionEvent((int)history.ThreadId, Recorded: true, _position + 1, history.Count, time);
            description = "Recorded: " + Describe(position);
        }

        await dap.SendEventAsync(DapEvents.RecordedPosition, shown, DapJsonContext.Default.RecordedPositionEvent).ConfigureAwait(false);
        await dap.SendEventAsync(DapEvents.Stopped, new StoppedEvent("step", description, shown.ThreadId, AllThreadsStopped: true), DapJsonContext.Default.StoppedEvent).ConfigureAwait(false);
    }

    /// <summary>Back to the live program, as it is stopped.</summary>
    private async Task ReturnToLiveAsync()
    {
        int threadId;
        lock (_gate)
        {
            if (_history is not { } history)
            {
                return;
            }

            threadId = (int)history.ThreadId;
            LeaveHistory();
        }

        await dap.SendEventAsync(DapEvents.RecordedPosition, new RecordedPositionEvent(threadId, Recorded: false), DapJsonContext.Default.RecordedPositionEvent).ConfigureAwait(false);
        await dap.SendEventAsync(DapEvents.Stopped, new StoppedEvent("step", ThreadId: threadId, AllThreadsStopped: true), DapJsonContext.Default.StoppedEvent).ConfigureAwait(false);
    }

    /// <summary>Forgets the history shown (under the gate): the program's own stop is shown again.</summary>
    private void LeaveHistory()
    {
        _history = null;
        _recordedValues = null;
        _recordedFrames.Clear();
        _recordedLocals.Clear();
        ClearHandles();
    }

    private string Describe(RecordedPosition position)
    {
        var name = Method(position.Stack[0].Function) is var (info, token) && info is not null ? info.MethodDisplayName(token) : "a call";
        return position.Event.Kind switch
        {
            RecordedEventKind.Enter => name + " was called",
            RecordedEventKind.Leave => name + " returned",
            RecordedEventKind.Throw => name + " threw an exception",
            RecordedEventKind.Unwind => "an exception left " + name,
            RecordedEventKind.Catch => name + " caught an exception",
            _ => name,
        };
    }

    // ------------------------------------------------------------------ frames

    /// <summary>A recorded function's module (loaded, or opened for its names and lines) and method token.</summary>
    private (ClrModuleInfo? Info, int Token) Method(RecordedFunction function)
    {
        var loaded = _modules.FirstOrDefault(m => s_paths.Equals(m.Module.Path, function.Module)).Info;
        if (loaded is null && !_unloadedModules.TryGetValue(function.Module, out loaded))
        {
            try
            {
                loaded = File.Exists(function.Module) ? ClrModuleInfo.Open(function.Module) : null;
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                loaded = null;
            }

            _unloadedModules[function.Module] = loaded;
        }

        return (loaded, function.Token);
    }

    private StackTraceResponse RecordedStackTrace(int start, int levels)
    {
        lock (_gate)
        {
            var position = _history![_position];
            var result = new List<StackFrame>();
            for (var i = 0; i < position.Stack.Count; i++)
            {
                var id = _nextHandle++;
                _recordedFrames[id] = (position, i);
                var (info, token) = Method(position.Stack[i].Function);
                var name = info?.MethodDisplayName(token) ?? $"[{Path.GetFileName(position.Stack[i].Function.Module)}]";
                var point = info is null ? null : RecordedLine(position, i, info, token);
                var file = point?.Document;
                var hasSource = file is { Length: > 0 } && (_sourcesOnClient || File.Exists(file));
                result.Add(new StackFrame(
                    id,
                    name,
                    hasSource ? new Source(Path.GetFileName(file), file) : null,
                    hasSource ? point!.Value.StartLine : 0,
                    hasSource ? Math.Max(1, point!.Value.StartColumn) : 0,
                    hasSource ? point!.Value.EndLine : null,
                    hasSource ? point!.Value.EndColumn : null));
            }

            if (position.EarlierCalls > 0 || position.Stack[^1].Enter is null)
            {
                result.Add(new StackFrame(_nextHandle++, "[Earlier calls aren't in the recording]", null, 0, 0, PresentationHint: "label"));
            }

            var total = result.Count;
            return new StackTraceResponse([.. result.Skip(start).Take(levels > 0 ? levels : int.MaxValue)], total);
        }
    }

    /// <summary>
    /// Where a recorded frame is shown: the innermost at its method's first line when the call began (or threw, or
    /// caught), at its last when it returned or was left; a caller at its call of the frame inside it, when its IL has
    /// one, else at its first line.
    /// </summary>
    private ClrSequencePoint? RecordedLine(RecordedPosition position, int frame, ClrModuleInfo info, int token)
    {
        var points = info.SequencePoints(token).Where(p => !p.IsHidden).OrderBy(p => p.Offset).ToList();
        if (points.Count == 0)
        {
            return null;
        }

        if (frame == 0)
        {
            return position.Event.Kind is RecordedEventKind.Leave or RecordedEventKind.Unwind ? points[^1] : points[0];
        }

        var (calleeInfo, calleeToken) = Method(position.Stack[frame - 1].Function);
        if (info.MethodIl(token) is { } il && calleeInfo is not null)
        {
            var type = calleeInfo.TypeDisplayName(calleeInfo.DeclaringType(calleeToken));
            var name = calleeInfo.Method(calleeToken).Name;
            foreach (var call in IlCalls.Of(il))
            {
                if (info.CallTarget(call.Token) is { } target && target.Name == name && target.TypeName == type)
                {
                    return info.LineAt(token, call.Offset) ?? points[0];
                }
            }
        }

        return points[0];
    }

    private Scope[] RecordedScopes(int frameId)
    {
        lock (_gate)
        {
            var locals = RecordedLocals(frameId);
            return [new Scope("Locals", Handle(() => locals), PresentationHint: "locals")];
        }
    }

    /// <summary>A recorded frame's values: what the call returned or threw (the innermost frame's, at that event), <c>this</c> and the arguments.</summary>
    private List<Variable> RecordedLocals(int frameId)
    {
        if (_recordedLocals.TryGetValue(frameId, out var cached))
        {
            return cached;
        }

        var (position, index) = _recordedFrames[frameId];
        var frame = position.Stack[index];
        var (info, token) = Method(frame.Function);
        var method = info?.Method(token);
        var signature = info is null ? null : RecordedValues.Signature(info, token);
        var result = new List<Variable>();

        if (index == 0 && position.Event.Kind == RecordedEventKind.Leave && position.Event.Values is [var returned, ..])
        {
            var name = info?.MethodDisplayName(token) is { } display ? display[(display.LastIndexOf('.') + 1)..] : "The method";
            result.Add(RecordedVariable(name + " returned", returned, signature?.Returned, ReturnValueName));
        }

        if (index == 0 && position.Event.Kind == RecordedEventKind.Throw && position.Event.Values is [var exception, ..])
        {
            result.Add(RecordedVariable("$exception", exception, null, "$exception"));
        }

        if (frame.Enter is not { } enter)
        {
            result.Add(new Variable("(arguments)", "not recorded: the call began before the recording"));
        }
        else
        {
            var names = new List<string>();
            if (method is { IsStatic: false })
            {
                names.Add("this");
            }

            names.AddRange(method?.ParameterNames ?? []);
            for (var i = 0; i < enter.Values.Count; i++)
            {
                var name = i < names.Count && !enter.ValuesAsBytes ? names[i] : "arg" + i.ToString(CultureInfo.InvariantCulture);
                var type = !enter.ValuesAsBytes && signature?.Parameters is { } parameters && i < parameters.Count ? parameters[i] : null;
                result.Add(RecordedVariable(name, enter.Values[i], type, name));
            }

            if (enter.ValuesCut)
            {
                result.Add(new Variable("…", "the rest of the arguments didn't fit in the recording"));
            }
        }

        _recordedLocals[frameId] = result;
        return result;
    }

    private Variable RecordedVariable(string name, RecordedValue value, RecordedType? type, string evaluateName)
    {
        var (text, typeName, fields) = _recordedValues!.Format(value, type);
        return new Variable(name, text, typeName, fields is null ? 0 : Handle(fields), evaluateName);
    }

    /// <summary>Evaluation in the history: a recorded frame's value by its name; nothing else can run.</summary>
    private EvaluateResponse RecordedEvaluate(string expression, int? frameId)
    {
        lock (_gate)
        {
            var id = frameId ?? _recordedFrames.Where(f => f.Value.Frame == 0).Select(f => f.Key).DefaultIfEmpty(0).Max();
            if (!_recordedFrames.ContainsKey(id))
            {
                throw new DapRequestException("The program is shown as it was at a recorded call: Return to Live to evaluate.");
            }

            var name = expression.Trim();
            if (RecordedLocals(id).FirstOrDefault(v => v.EvaluateName == name || v.Name == name) is { } found)
            {
                return new EvaluateResponse(found.Value, found.Type, found.VariablesReference);
            }

            throw new DapRequestException($"Only the recorded arguments and returned values are known here, not {name}: Return to Live to evaluate it.");
        }
    }
}
