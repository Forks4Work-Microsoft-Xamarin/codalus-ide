using Avalonia.Headless.XUnit;
using Codalus.Workbench.Debugging;
using Codalus.Workbench.Settings;

namespace Codalus.Shell.Tests;

/// <summary>
/// Library frames in the shell (M68a, ADR 0124): with Just My Code off, Step Into goes into a library built without a
/// PDB; the shell has the C# language host decompile it, and the frame opens in a read-only tab labeled decompiled,
/// under the user's cache, where F9 sets a breakpoint and the Call Stack opens it again.
/// </summary>
public sealed class LibrarySourcesShellTests
{
    private static int Line(string file, string marker) =>
        Array.FindIndex(File.ReadAllLines(file), l => l.Contains($"// [{marker}]", StringComparison.Ordinal)) + 1;

    [AvaloniaFact]
    public async Task Step_Into_a_library_without_a_pdb_opens_it_decompiled_and_F9_sets_a_breakpoint_there()
    {
        Assert.SkipWhen(Environment.GetEnvironmentVariable(DebugService.AdapterVariable) == DebugService.NetcoredbgAdapter, "CODALUS_DEBUG_ADAPTER chooses netcoredbg, which shows no library code without its source.");
        await using var f = ShellFixture.Create();
        var folder = f.CopySample("Debugging");
        f.Shell.Trust.Trust(Path.GetDirectoryName(folder)!);
        await f.Shell.OpenSolutionAsync(Path.Combine(folder, "LibrarySources.slnx"));
        await ShellFixture.PumpUntil(() => f.Shell.Solutions.Projects.Count == 4 && f.Shell.Solutions.Progress is { Completed: true }, seconds: 180);
        await f.Shell.Workbench.Settings.SetAsync(ShellHost.DebugAdapterSetting, DebugService.CodalusAdapter, SettingScope.User, CancellationToken.None);
        await f.Shell.Workbench.Settings.SetAsync(ShellHost.JustMyCodeSetting, false, SettingScope.User, CancellationToken.None);
        var program = Path.Combine(folder, "LibrarySourcesDebuggee", "Program.cs");
        f.Shell.Debugger.Breakpoints.Toggle(program, Line(program, "plain"));

        await f.RunAsync("debug.start");
        await ShellFixture.PumpUntil(() => f.Shell.Debugger is { State: DebugState.Stopped, SelectedFrame.Line: var line } && line == Line(program, "plain"), seconds: 300,
            describe: () => $"the stop at [plain] ({f.Shell.Debugger.State}, build: {f.Shell.Builds.LastBuild?.Result}); Debug Console:\n{f.Shell.DebugLog.GetText()}");
        Assert.False(f.Shell.Debugger.JustMyCode);

        await f.RunAsync("debug.stepInto");
        await ShellFixture.PumpUntil(() => f.Shell.ActiveEditor?.Model.ReadOnlyLabel == "decompiled", seconds: 180,
            describe: () => $"the decompiled tab (active: {f.Shell.ActiveEditor?.Model.Path}, frame: {f.Shell.Debugger.SelectedFrame?.Name}); status: {f.Shell.StatusBar.Message}");
        var editor = f.Shell.ActiveEditor!;
        Assert.True(f.Shell.IsLibrarySource(editor.Model.Path), editor.Model.Path);
        Assert.StartsWith(f.Shell.Debugger.LibrarySources!, editor.Model.Path, StringComparison.Ordinal);
        Assert.True(editor.Model.IsReadOnly);
        Assert.Contains("Square", editor.Model.Text.Text, StringComparison.Ordinal);

        // The frames were read again: the library's frame has the file and line the tab shows.
        Assert.Equal(editor.Model.Path, f.Shell.Debugger.SelectedFrame?.Source?.Path);
        var controller = editor.Controller!;
        await ShellFixture.PumpUntil(() => controller.CurrentDebugLine() == f.Shell.Debugger.SelectedFrame?.Line);

        // F9 in the read-only tab: a breakpoint on the caret's line.
        var caret = controller.Editor.TextArea.Caret.Line;
        f.Shell.ToggleBreakpoint();
        Assert.NotNull(f.Shell.Debugger.Breakpoints.At(editor.Model.Path, caret));
        f.Shell.ToggleBreakpoint();
        Assert.Null(f.Shell.Debugger.Breakpoints.At(editor.Model.Path, caret));

        await f.RunAsync("debug.stop");
        await ShellFixture.PumpUntil(() => f.Shell.Debugger.State == DebugState.Idle, seconds: 60);
    }
}
