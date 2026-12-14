using System.Diagnostics;
using System.Globalization;
using Codalus.Debugging;

namespace Codalus.Debugging.Host.NetFx;

/// <summary>
/// Snapshot points (M68b, ADR 0125): a hit captures the thread's stack and values and the program goes on, in the order
/// that matters most when the budget runs out: the stack, the top frame's arguments and locals with their fields, the
/// listed expressions, the other frames' values, then property getters while time is left. Fields are read from memory;
/// only expressions and getters run code in the program.
/// </summary>
internal sealed partial class NetFxDebugSession
{
    /// <summary>An array's elements a capture lists at most.</summary>
    private const int SnapshotElements = 10;

    /// <summary>A getter isn't started with less time than this left: a func-eval costs about that much by itself.</summary>
    private static readonly TimeSpan s_getterMinimum = TimeSpan.FromMilliseconds(2);

    private bool _snapshotRuntimeWarmed;

    /// <summary>
    /// Reads, once a session, what a first capture would read for the first time, while the program is held anyway (a
    /// snapshot point binding, at its module's load or when it's set): a stack walk, its frames' modules and symbols,
    /// and a frame's values. A session's first capture took about 50 ms more than the later ones, nearly all of it the
    /// runtime's and the symbols' first reads (M68b); its point's metadata is read for every point.
    /// </summary>
    private void WarmSnapshotPoint(IClrModule module, int method, int offset, int version)
    {
        try
        {
            if (Types.Info(module) is { } info)
            {
                _ = info.MethodDisplayName(method);
                _ = info.Locals(method, offset, version).Count;
                _ = info.LineAt(method, offset, version); // the frame's line, as a capture shows it
                _ = info.IsNonUserCode(method);
                var type = info.DeclaringType(method);
                _ = info.Fields(type).Count;
                _ = info.Properties(type).Count;
            }

            if (_snapshotRuntimeWarmed)
            {
                return;
            }

            _snapshotRuntimeWarmed = true;
            var watch = Stopwatch.StartNew();
            foreach (var thread in Process.Threads().Take(2))
            {
                var frames = VisibleFrames(thread);
                var userFrame = frames.FirstOrDefault(f => f.Module is not null && !DescribeFrame(f).External);
                if (userFrame is not null)
                {
                    _ = ReadFrameValues(userFrame, 1, new SnapshotCapture(Stopwatch.StartNew(), TimeSpan.FromMilliseconds(100)));
                }
            }

            log.WriteLine($"Snapshot points: the first reads took {watch.Elapsed.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture)} ms here, before any capture.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ClrException)
        {
            log.WriteLine("Snapshot points: reading ahead failed: " + ex.Message);
        }
    }

    /// <summary>Captures a hit of <paramref name="state"/>'s snapshot point and sends it; the program goes on after.</summary>
    private void CaptureSnapshot(IClrThread thread, BreakpointState state, SnapshotOptions options)
    {
        var watch = Stopwatch.StartNew();
        var capture = new SnapshotCapture(watch, TimeSpan.FromMilliseconds(options.BudgetMilliseconds));
        state.Captures++;
        var frames = VisibleFrames(thread);

        // The top frame, its values and the listed expressions there; then the frames below, and their values. The
        // stack and the top frame's own arguments and locals are always read, over the budget if need be: a session's
        // first read of a type costs the runtime several milliseconds, and a capture without them shows nothing. The
        // budget limits what's read after them (their members, the other frames, getters, expressions).
        var shown = frames.Select(f => (Frame: f.Module is null ? null : f, Builder: (SnapshotFrameBuilder?)null)).ToList();
        var top = shown.FindIndex(f => f.Frame is not null);
        SnapshotValue[]? expressions = null;
        if (top >= 0)
        {
            var frame = shown[top].Frame!;
            var builder = DescribeFrame(frame);
            shown[top] = (frame, builder);
            builder.Locals = ReadFrameValues(frame, options.Depth, capture, always: true);
            if (options.Expressions is { Length: > 0 } listed)
            {
                expressions = [.. listed.Select(e => CaptureExpression(frame, e, capture))];
            }
        }

        for (var i = 0; i < shown.Count; i++)
        {
            if (i != top)
            {
                shown[i] = (shown[i].Frame, DescribeFrame(frames[i]));
            }
        }

        // Values in the program's own frames only: a library's frames are optimized, and a runtime frame's locals can
        // point anywhere (CallEntryPoint's pException: reading its fields never returned).
        foreach (var (frame, builder) in shown.Where((f, i) => f.Frame is not null && i != top && !f.Builder!.External))
        {
            if (capture.OutOfTime)
            {
                break;
            }

            builder!.Locals = ReadFrameValues(frame!, options.Depth, capture);
        }

        // Property getters, while the budget lasts: each object's own read first (the top frame's), each getter with
        // the time left as its timeout. Windows aborts a getter at its timeout; on Linux and macOS the runtime takes the
        // abort only when the getter returns (it can't redirect a running thread there), so a slow getter holds the
        // program until then, and the capture ends there all the same.
        foreach (var pending in capture.Getters)
        {
            if (capture.Remaining < s_getterMinimum)
            {
                capture.Partial = true;
                break;
            }

            ReadGetters(thread, pending, capture);
        }

        var held = watch.Elapsed.TotalMilliseconds;
        var last = state.Captures >= options.MaxCaptures;
        var path = state.Path ?? string.Empty;
        log.WriteLine($"Snapshot {state.Captures.ToString(CultureInfo.InvariantCulture)} of {Path.GetFileName(path)}:{state.Line.ToString(CultureInfo.InvariantCulture)} held the program {held.ToString("0.0", CultureInfo.InvariantCulture)} ms{(capture.Partial ? " (partial: the budget ran out)" : string.Empty)}.");
        _ = dap.SendEventAsync(
            DapEvents.Snapshot,
            new SnapshotEvent(
                path,
                state.Line,
                state.Captures,
                thread.Id,
                ThreadName(thread),
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Math.Round(held, 2),
                capture.Partial,
                [.. shown.Select(f => f.Builder!.Build())],
                expressions,
                last),
            DapJsonContext.Default.SnapshotEvent);
    }

    /// <summary>A frame's name and line, as the Call Stack shows it, without the handles a stop's frames get.</summary>
    private SnapshotFrameBuilder DescribeFrame(IClrFrame frame)
    {
        if (frame.Module is not { } module)
        {
            return new SnapshotFrameBuilder(frame.Description ?? "[External Code]", null, 0, 0, external: true);
        }

        EnsureModule(module);
        var info = Types.Info(module);
        var name = info?.MethodDisplayName(frame.MethodToken) ?? $"[{Path.GetFileName(module.Path)}]";
        var point = info is null ? null : ShownAt(module, info, frame);
        var file = point?.Document;
        if (file is { Length: > 0 } && !_sourcesOnClient && !OnDisk(file) && info is not null && KeptSource(info, file) is var (kept, _))
        {
            file = kept;
        }

        var hasSource = file is { Length: > 0 } && (_sourcesOnClient || OnDisk(file));
        var userCode = info is { IsUserModule: true } && !info.IsNonUserCode(frame.MethodToken);
        return new SnapshotFrameBuilder(name, hasSource ? file : null, hasSource ? point!.Value.StartLine : 0, hasSource ? Math.Max(1, point!.Value.StartColumn) : 0, external: !userCode);
    }

    /// <summary><c>this</c>, the arguments and the locals, with their fields <paramref name="depth"/> levels deep.</summary>
    private List<SnapshotValueBuilder> ReadFrameValues(IClrFrame frame, int depth, SnapshotCapture capture, bool always = false)
    {
        var context = Context(frame);
        var values = new List<SnapshotValueBuilder>();
        if (context.This is { } self)
        {
            values.Add(ReadValue("this", SafeValue(self), depth, capture));
        }

        foreach (var (name, read) in context.Variables.Where(v => !v.Name.StartsWith('$')))
        {
            if (capture.OutOfTime && !always)
            {
                break;
            }

            values.Add(ReadValue(name, SafeValue(read), depth, capture));
        }

        return values;
    }

    private SnapshotValueBuilder ReadValue(string name, IClrValue? value, int depth, SnapshotCapture capture)
    {
        string text;
        string? type;
        try
        {
            text = Types.Format(value);
            type = value is null ? null : TypeName(value);
        }
        catch (InvalidOperationException ex)
        {
            return new SnapshotValueBuilder(name, "(" + ex.Message + ")", null);
        }

        var built = new SnapshotValueBuilder(name, text, type);
        if (value is null || depth <= 0 || capture.OutOfTime)
        {
            return built;
        }

        switch (value.Kind)
        {
            case ClrValueKind.Array when value.Length > 0:
                built.Children = [];
                var count = Math.Min(value.Length, SnapshotElements);
                for (var i = 0; i < count && !capture.OutOfTime; i++)
                {
                    var at = i;
                    built.Children.Add(ReadValue("[" + at.ToString(CultureInfo.InvariantCulture) + "]", SafeValue(() => value.Element(at)), depth - 1, capture));
                }

                if (value.Length > count)
                {
                    built.Children.Add(new SnapshotValueBuilder("…", (value.Length - count).ToString(CultureInfo.InvariantCulture) + " more", null));
                }

                break;
            case ClrValueKind.Object when HasMembers(value):
                built.Children = [];
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var chain = Types.ChainWithArguments(value.Type).Where(c => c.Info.TypeFullName(c.Token) is not ("System.Object" or "System.ValueType")).ToList();
                foreach (var (module, token, info, _) in chain)
                {
                    foreach (var field in info.Fields(token).Where(f => !f.IsStatic))
                    {
                        if (capture.OutOfTime || built.Children.Count >= MaxChildren)
                        {
                            break;
                        }

                        if (ClrTypeSystem.DisplayFieldName(field.Name) is { } shownName && seen.Add(shownName))
                        {
                            var fieldToken = field.Token;
                            built.Children.Add(ReadValue(shownName, SafeValue(() => value.Field(module, token, fieldToken)), depth - 1, capture));
                        }
                    }
                }

                // Its properties without a field of the same name, read later by their getters if time is left.
                var getters = chain.SelectMany(c => c.Info.Properties(c.Token)
                        .Where(p => !p.IsStatic && p.IndexParameters == 0 && p.GetterToken != 0)
                        .Select(p => (c.Module, p.Name, p.GetterToken, c.TypeArguments)))
                    .Where(p => seen.Add(p.Name))
                    .ToList();
                if (getters.Count > 0)
                {
                    capture.Getters.Add(new PendingGetters(value, getters, built));
                }

                built.Children.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                break;
        }

        return built;
    }

    /// <summary>Whether an object's members are worth listing: not a decimal, a date, a time span, a boxed primitive or an enum.</summary>
    private bool HasMembers(IClrValue value)
    {
        var full = Types.FullName(value.Type);
        return full is not ("System.Decimal" or "System.DateTime" or "System.TimeSpan")
            && Types.Unboxed(value) is null
            && !(Types.Definition(value.Type) is { } d && Types.Info(d.Module) is { } info && info.IsEnum(d.Token));
    }

    private void ReadGetters(IClrThread thread, PendingGetters pending, SnapshotCapture capture)
    {
        var children = pending.Owner.Children ??= [];
        foreach (var (module, name, getter, typeArguments) in pending.Properties)
        {
            if (children.Count >= MaxChildren)
            {
                break;
            }

            if (capture.Remaining < s_getterMinimum)
            {
                capture.Partial = true;
                break;
            }

            try
            {
                var value = Process.Call(thread, module, getter, typeArguments, [pending.Target], capture.Remaining);
                var live = ClrLiveValue.Of(Process, value, () => value);
                children.Add(new SnapshotValueBuilder(name, Types.Format(live), TypeName(live)) { Getter = true });
            }
            catch (ClrEvalException ex)
            {
                children.Add(new SnapshotValueBuilder(name, Types.Format(ex.Exception), TypeName(ex.Exception)) { Getter = true });
            }
            catch (TimeoutException)
            {
                // Its own timeout was the budget's rest: the capture ends here.
                children.Add(new SnapshotValueBuilder(name, "(not read: the snapshot's time ran out)", null) { Getter = true });
                capture.Partial = true;
                break;
            }
            catch (InvalidOperationException ex)
            {
                children.Add(new SnapshotValueBuilder(name, "(" + ex.Message + ")", null) { Getter = true });
            }
        }

        children.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
    }

    /// <summary>A listed expression in the top frame, with the budget's rest as its timeout.</summary>
    private SnapshotValue CaptureExpression(IClrFrame frame, string expression, SnapshotCapture capture)
    {
        if (capture.Remaining < s_getterMinimum)
        {
            capture.Partial = true;
            return new SnapshotValue(expression, "(not read: the snapshot's time ran out)");
        }

        try
        {
            return new ClrEvaluator(Types, Process, Context(frame), capture.Remaining).Evaluate(expression) switch
            {
                LocalValue local => new SnapshotValue(expression, ClrTypeSystem.FormatPrimitive(local.Value)),
                RemoteValue remote => ReadValue(expression, remote.Value, 0, capture).Build(),
                _ => new SnapshotValue(expression, "(not a value)"),
            };
        }
        catch (TimeoutException)
        {
            capture.Partial = true;
            return new SnapshotValue(expression, "(not read: the snapshot's time ran out)");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ExpressionException)
        {
            return new SnapshotValue(expression, "(" + ex.Message + ")");
        }
    }

    /// <summary>A capture in progress: its clock, its budget, and the objects whose getters wait for time left.</summary>
    private sealed class SnapshotCapture(Stopwatch watch, TimeSpan budget)
    {
        public List<PendingGetters> Getters { get; } = [];

        public bool Partial { get; set; }

        public TimeSpan Remaining => budget - watch.Elapsed;

        /// <summary>Whether the budget is spent (the capture is then partial).</summary>
        public bool OutOfTime
        {
            get
            {
                if (watch.Elapsed < budget)
                {
                    return false;
                }

                Partial = true;
                return true;
            }
        }
    }

    private sealed record PendingGetters(IClrValue Target, List<(IClrModule Module, string Name, int Getter, IReadOnlyList<ClrType> TypeArguments)> Properties, SnapshotValueBuilder Owner);

    private sealed class SnapshotFrameBuilder(string name, string? path, int line, int column, bool external)
    {
        public bool External => external;

        public List<SnapshotValueBuilder>? Locals { get; set; }

        public SnapshotFrame Build() => new(name, path, line, column, Locals is null ? null : [.. Locals.Select(l => l.Build())], external);
    }

    private sealed class SnapshotValueBuilder(string name, string value, string? type)
    {
        public string Name => name;

        public List<SnapshotValueBuilder>? Children { get; set; }

        public bool Getter { get; init; }

        public SnapshotValue Build() => new(name, value, type, Children is null ? null : [.. Children.Select(c => c.Build())], Getter);
    }
}
