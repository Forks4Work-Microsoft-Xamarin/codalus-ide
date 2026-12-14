using System.Globalization;
using System.Runtime.InteropServices;
using Codalus.Debugging.Host.Mono;

namespace Codalus.Debugging.Host.NetFx;

/// <summary>
/// Data breakpoints (M68's spike, ADR 0123): DAP's <c>dataBreakpointInfo</c> on a field of an object or an element of an
/// array, by its row in Locals or Watch (a variables reference and the child's name), then <c>setDataBreakpoints</c>.
/// The program stops after a write that changed the value (reason <c>data breakpoint</c>), on any thread, those started
/// later too, wherever the GC has moved the object since. Where the runtime can't, <c>dataBreakpointInfo</c> answers
/// with no data ID and says why (<see cref="IClrProcess.DataBreakpointsUnavailable"/>).
/// </summary>
internal sealed partial class NetFxDebugSession
{
    /// <summary>The objects and arrays behind the variables references handed out since the stop: a watched value's container.</summary>
    private readonly Dictionary<int, IClrValue> _containers = [];

    /// <summary>What <c>dataBreakpointInfo</c> offered since the stop, by data ID, for <c>setDataBreakpoints</c>.</summary>
    private readonly Dictionary<string, DataCandidate> _dataCandidates = new(StringComparer.Ordinal);

    /// <summary>The data breakpoints set, by data ID.</summary>
    private readonly Dictionary<string, WatchedData> _watchedData = new(StringComparer.Ordinal);

    private sealed record DataCandidate(IClrValue Container, IClrValue Location, string Name, object? Sample);

    private sealed class WatchedData(int id, string name, IClrDataBreakpoint watch, byte[] value, object? sample)
    {
        public int Id { get; } = id;

        public string Name { get; } = name;

        public IClrDataBreakpoint Watch { get; } = watch;

        /// <summary>The value's bytes when it was watched, then at each stop: a write of the same value isn't a change.</summary>
        public byte[] Value { get; set; } = value;

        public object? Sample { get; } = sample;
    }

    /// <summary>Whether this machine's runtime reports data breakpoints at all (the program can still be one that doesn't: .NET Framework's).</summary>
    private static bool DataBreakpointsSupported =>
        DataBreakpoints.Unavailable(OperatingSystem.IsWindows(), RuntimeInformation.ProcessArchitecture, RuntimeInformation.OSArchitecture, desktopClr: false, device: false) is null;

    private DataBreakpointInfoResponse DataBreakpointInfo(DataBreakpointInfoArguments arguments)
    {
        lock (_gate)
        {
            if (_process is null)
            {
                return new(null, "The debugger isn't attached to a program.");
            }

            if (Process.DataBreakpointsUnavailable is { } unavailable)
            {
                return new(null, unavailable);
            }

            if (arguments.AsAddress == true || arguments.VariablesReference is not { } reference)
            {
                return new(null, "Only a field of an object or an element of an array can be watched, by its row in Locals or Watch.");
            }

            if (!_containers.TryGetValue(reference, out var container))
            {
                return new(null, "Only a field of an object or an element of an array can be watched.");
            }

            var location = ChildOf(reference, container, arguments.Name);
            // A reference's own slot isn't what the values here hold (they're opened: the object it points at), so the
            // spike watches numbers, characters and Booleans. TODO(issue): references, and a struct's fields in an object.
            if (location is not { Kind: ClrValueKind.Primitive })
            {
                return new(null, $"{arguments.Name} can't be watched: only a number, a character or a Boolean can be, for now.");
            }

            var dataId = string.Create(CultureInfo.InvariantCulture, $"{reference}/{arguments.Name}");
            _dataCandidates[dataId] = new DataCandidate(container, location, arguments.Name, location.Primitive);
            return new(dataId, $"When {arguments.Name} changes", AccessTypes: ["write"], CanPersist: false);
        }
    }

    /// <summary>A child of a variables reference by its name: an object's field, or an array's element (<c>[2]</c>).</summary>
    private IClrValue? ChildOf(int reference, IClrValue container, string name)
    {
        if (container.Kind == ClrValueKind.Array)
        {
            var index = name.Trim('[', ']');
            return container.Dimensions.Count == 1 && int.TryParse(index, NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at < container.Length
                ? SafeValue(() => container.Element(at))
                : null;
        }

        return _childValues.TryGetValue(reference, out var values) ? values.Value.GetValueOrDefault(name) : null;
    }

    private SetBreakpointsResponse SetDataBreakpoints(DataBreakpoint[] breakpoints)
    {
        lock (_gate)
        {
            var wanted = breakpoints.Select(b => b.DataId).ToHashSet(StringComparer.Ordinal);
            foreach (var (dataId, gone) in _watchedData.Where(w => !wanted.Contains(w.Key)).ToList())
            {
                _watchedData.Remove(dataId);
                Forget(gone);
            }

            var answers = new List<Breakpoint>();
            foreach (var breakpoint in breakpoints)
            {
                if (_watchedData.TryGetValue(breakpoint.DataId, out var kept))
                {
                    answers.Add(new Breakpoint(kept.Id, Verified: true));
                    continue;
                }

                var id = _nextBreakpoint++;
                if (breakpoint.AccessType is { } access && access != "write")
                {
                    answers.Add(new Breakpoint(id, Message: "Only writes can be watched."));
                    continue;
                }

                if (!_dataCandidates.TryGetValue(breakpoint.DataId, out var candidate))
                {
                    answers.Add(new Breakpoint(id, Message: _process is not null && Process.DataBreakpointsUnavailable is { } unavailable
                        ? unavailable
                        : "Set the data breakpoint again while the program is stopped: the value it named has moved on."));
                    continue;
                }

                try
                {
                    var watch = Process.WatchData(candidate.Container, candidate.Location);
                    _watchedData[breakpoint.DataId] = new WatchedData(id, candidate.Name, watch, Process.ReadMemory(watch.Address, watch.Size), candidate.Sample);
                    answers.Add(new Breakpoint(id, Verified: true));
                }
                catch (InvalidOperationException ex)
                {
                    answers.Add(new Breakpoint(id, Message: ex.Message));
                }
            }

            return new SetBreakpointsResponse([.. answers]);
        }
    }

    private void Forget(WatchedData watched)
    {
        try
        {
            watched.Watch.Remove();
        }
        catch (InvalidOperationException ex)
        {
            log.WriteLine("Removing a data breakpoint: " + ex.Message);
        }
    }

    /// <summary>
    /// A watched value was written: a stop that says what changed, from what to what, when its bytes did; a write of the
    /// value it had goes on (the breakpoint breaks when the value changes).
    /// </summary>
    private bool DataBreakpointHit(ClrDataBreakpointHit hit)
    {
        var changed = new List<(WatchedData Watched, string From, string To)>();
        foreach (var watched in _watchedData.Values.Where(w => hit.Breakpoints.Any(b => ReferenceEquals(b, w.Watch))))
        {
            var now = Process.ReadMemory(watched.Watch.Address, watched.Watch.Size);
            if (!now.AsSpan().SequenceEqual(watched.Value))
            {
                changed.Add((watched, DataBreakpoints.Format(watched.Value, watched.Sample), DataBreakpoints.Format(now, watched.Sample)));
                watched.Value = now;
            }
        }

        if (changed.Count == 0)
        {
            return false;
        }

        Process.CancelStep();
        _step = null;
        var text = string.Join("; ", changed.Select(c => $"{c.Watched.Name} changed from {c.From} to {c.To}"));
        _ = dap.SendEventAsync(DapEvents.Output, new OutputEvent(text + "\n", "console"), DapJsonContext.Default.OutputEvent);
        Stop("data breakpoint", hit.Thread, [.. changed.Select(c => c.Watched.Id)], text: text, description: text);
        return true;
    }
}
