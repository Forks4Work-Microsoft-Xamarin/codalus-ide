using Stopwatch = System.Diagnostics.Stopwatch;
using System.Globalization;
using Codalus.Debugging;

namespace Codalus.Workbench.Debugging;

/// <summary>
/// Snapshot points under an adapter that can't capture them (M68b, D60 (2)): netcoredbg stops at the hit, and the IDE
/// reads the stack, the frames' values and the listed expressions over DAP, then continues. It keeps to the point's
/// budget as the Codalus debugger does (the stack and the top frame's own values always, then the expressions and the
/// frames below, cut short and marked partial when the time is up), but the round trips hold the program longer, which
/// the capture says.
/// </summary>
public sealed partial class DebugService
{
    /// <summary>The children of one value an IDE capture lists at most.</summary>
    private const int SnapshotChildren = 100;

    private async Task CaptureOnClientAsync(IDebugAdapter adapter, BreakpointSpec breakpoint, SnapshotSettings settings, StackFrame[] frames, int threadId, long stoppedAt)
    {
        var options = settings.ToOptions();
        int capture;
        lock (_gate)
        {
            capture = _captures.GetValueOrDefault(breakpoint);
            if (capture >= options.MaxCaptures)
            {
                return;
            }

            capture = _captures[breakpoint] = capture + 1;
        }

        RecordHit(breakpoint.Location);
        var budget = TimeSpan.FromMilliseconds(options.BudgetMilliseconds);
        var partial = false;
        bool OutOfTime()
        {
            if (Stopwatch.GetElapsedTime(stoppedAt) < budget)
            {
                return false;
            }

            partial = true;
            return true;
        }

        var token = _session.Token;
        var locals = new SnapshotValue[]?[frames.Length];
        SnapshotValue[]? expressions = null;
        try
        {
            for (var i = 0; i < frames.Length; i++)
            {
                if (i > 0 && (frames[i].Source?.Path is null || frames[i].PresentationHint is "subtle" or "label"))
                {
                    continue; // a library's or the runtime's frame: its values aren't the program's own (as the debugger's captures)
                }

                // The top frame's own arguments and locals whatever the time, as the Codalus debugger reads them: a
                // capture without them says little (netcoredbg on a loaded Windows runner took the whole second to get
                // there, CI run 49263669775).
                if (i > 0 && OutOfTime())
                {
                    break;
                }

                locals[i] = await ReadScopesAsync(adapter, frames[i], options.Depth, OutOfTime, token, always: i == 0).ConfigureAwait(false);
                if (i == 0 && options.Expressions is { Length: > 0 } listed)
                {
                    var read = new List<SnapshotValue>();
                    foreach (var expression in listed)
                    {
                        if (OutOfTime())
                        {
                            read.Add(new SnapshotValue(expression, "(not read: the snapshot's time ran out)"));
                            continue;
                        }

                        try
                        {
                            var result = await adapter.EvaluateAsync(expression, frames[0].Id, "watch", token).ConfigureAwait(false);
                            read.Add(new SnapshotValue(expression, result.Result, result.Type));
                        }
                        catch (DapException ex)
                        {
                            read.Add(new SnapshotValue(expression, "(" + ex.Message + ")"));
                        }
                    }

                    expressions = [.. read];
                }
            }
        }
        catch (Exception ex) when (ex is DapException or DapConnectionLostException)
        {
            partial = true;
            Output?.Invoke(this, DebugOutput.Diagnostic($"A snapshot couldn't be read in full: {ex.Message}\n"));
        }

        var held = Stopwatch.GetElapsedTime(stoppedAt).TotalMilliseconds;
        var thread = Threads.FirstOrDefault(t => t.Id == threadId)?.Name;
        Snapshots.Add(new DebugSnapshot(
            new SnapshotEvent(
                breakpoint.Path,
                breakpoint.Line,
                capture,
                adapter.DisplayThreadId(threadId),
                thread,
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Math.Round(held, 2),
                partial,
                [.. frames.Select((f, i) => new SnapshotFrame(f.Name, f.Source?.Path, f.Line, f.Column, locals[i], External: f.PresentationHint is "subtle" or "label"))],
                expressions,
                capture >= options.MaxCaptures),
            ByIde: true));
    }

    /// <summary>A frame's values; with <paramref name="always"/> its own are read whatever the time, their members while it lasts.</summary>
    private static async Task<SnapshotValue[]> ReadScopesAsync(IDebugAdapter adapter, StackFrame frame, int depth, Func<bool> outOfTime, CancellationToken cancellationToken, bool always = false)
    {
        var values = new List<SnapshotValue>();
        foreach (var scope in await adapter.ScopesAsync(frame.Id, cancellationToken).ConfigureAwait(false))
        {
            if (scope.Expensive || (!always && outOfTime()))
            {
                continue;
            }

            values.AddRange(await ReadVariablesAsync(adapter, scope.VariablesReference, depth, outOfTime, cancellationToken).ConfigureAwait(false));
        }

        return [.. values];
    }

    private static async Task<SnapshotValue[]> ReadVariablesAsync(IDebugAdapter adapter, int reference, int depth, Func<bool> outOfTime, CancellationToken cancellationToken)
    {
        var values = new List<SnapshotValue>();
        foreach (var variable in (await adapter.VariablesAsync(reference, cancellationToken).ConfigureAwait(false)).Take(SnapshotChildren))
        {
            // A lazy value (a Results View) runs the program's code to be read: never in a capture.
            var children = depth > 0 && variable.VariablesReference > 0 && variable.PresentationHint?.Lazy != true && !outOfTime()
                ? await ReadVariablesAsync(adapter, variable.VariablesReference, depth - 1, outOfTime, cancellationToken).ConfigureAwait(false)
                : null;
            values.Add(new SnapshotValue(variable.Name, variable.Value, variable.Type, children));
        }

        return [.. values];
    }
}
