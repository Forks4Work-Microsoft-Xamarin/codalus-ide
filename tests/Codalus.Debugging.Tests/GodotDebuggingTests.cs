using System.Text;
using Codalus.Tests;
using Codalus.Workbench.Debugging;
using Codalus.Workbench.Godot;

namespace Codalus.Debugging.Tests;

/// <summary>
/// A Godot game's C# under the debugger (ADR 0121): Godot's own executable starts, loads CoreCLR through hostfxr for the
/// game's assembly, and the debugger attaches when that runtime starts, as for any native host. The game is
/// <c>samples/Godot</c>, built and imported, run headless by the plan Run and F5 make (<see cref="GodotLaunch"/>). Needs
/// Godot's .NET build (<c>CODALUS_GODOT</c>, <c>eng/get-godot.sh</c>).
/// </summary>
public sealed class GodotDebuggingTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Codalus.Platform.RealPath.Resolve(Path.GetTempPath()), "codalus-godot-" + Guid.NewGuid().ToString("N"));

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => DebuggeeFixture.Delete(_root);

    [Theory]
    [InlineData(DebugService.CodalusAdapter)]
    [InlineData(DebugService.NetcoredbgAdapter)]
    public async Task A_Godot_game_stops_at_a_breakpoint_in_its_CSharp_script_and_runs_to_its_end(string adapter)
    {
        var godot = GodotSample.Executable;
        Assert.SkipWhen(godot is null, GodotSample.SkipReason);
        var netcoredbg = adapter == DebugService.NetcoredbgAdapter ? DebuggeeFixture.Adapter : null;
        Assert.SkipWhen(adapter == DebugService.NetcoredbgAdapter && netcoredbg is null, "netcoredbg is not installed (eng/get-netcoredbg.sh).");
        var game = await GodotSample.CopyAsync(_root, godot, Ct);

        await using var debug = new DebugService(() => netcoredbg)
        {
            AdapterSetting = () => adapter,
            CoreClrAdapter = DebuggeeFixture.CodalusAdapter,
        };
        var output = new StringBuilder();
        debug.Output += (_, o) =>
        {
            lock (output)
            {
                output.Append(o.Text);
            }
        };
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        debug.StateChanged += (_, _) =>
        {
            if (debug.State == DebugState.Stopped)
            {
                stopped.TrySetResult();
            }
            else if (debug.State == DebugState.Idle && stopped.Task.IsCompleted)
            {
                ended.TrySetResult();
            }
        };

        var script = Path.Combine(game, "Main.cs");
        var ready = DebuggeeFixture.Line(script, "main-ready");
        debug.Breakpoints.Set(new BreakpointSpec(script, ready));

        // What Run and F5 start for the game, headless and ending by itself once it has run.
        var plan = GodotLaunch.Plan(godot!, game);
        plan = plan with { ArgumentList = [.. plan.ArgumentList!, "--headless", "--quit-after", "120"] };
        try
        {
            await debug.LaunchAsync(plan, Ct);
            await stopped.Task.WaitAsync(TimeSpan.FromMinutes(2), Ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            Assert.Fail($"The game didn't stop at its breakpoint ({ex.Message}). Debug Console:\n{Text()}");
        }

        for (var i = 0; i < 200 && debug.SelectedFrame is null; i++)
        {
            await Task.Delay(50, Ct);
        }

        Assert.Equal(script, debug.SelectedFrame?.Source?.Path);
        Assert.Equal(ready, debug.SelectedFrame?.Line);
        var ticks = (await debug.EvaluateAsync("_ticks", "watch", Ct)).Result;
        Assert.Equal("0", ticks);

        // Locals the script's lambda captured, which the compiler moved into a closure, read by their names.
        Assert.Equal("\"Score: 0\"", (await debug.EvaluateAsync("start", "watch", Ct)).Result);
        Assert.Equal("{Godot.Sprite2D}", (await debug.EvaluateAsync("player", "watch", Ct)).Result);

        await debug.ContinueAsync();
        try
        {
            await ended.Task.WaitAsync(TimeSpan.FromMinutes(2), Ct);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"The game didn't end after --quit-after. Debug Console:\n{Text()}");
        }

        // Godot's executable is a Windows GUI program, which gets the launcher's output only when it's passed to it: the
        // Codalus debugger's launcher does (GuiProgram); netcoredbg starts it without, so there it writes nowhere
        // (Windows CI, run 48635425969; the user guide's Godot page says so).
        if (!(OperatingSystem.IsWindows() && adapter == DebugService.NetcoredbgAdapter))
        {
            Assert.Contains("Godot sample ready: Main with 4 children", Text(), StringComparison.Ordinal);
        }

        string Text()
        {
            lock (output)
            {
                return output.ToString();
            }
        }
    }
}
