using Avalonia.Headless.XUnit;
using Codalus.Debugging;
using Codalus.Shell.ViewModels;
using Codalus.Workbench.Debugging;

namespace Codalus.Shell.Tests;

/// <summary>
/// Snapshot points in the shell (M68b, ADR 0125): Insert Snapshot Point makes one on the caret's line (a camera in the
/// margin), the Breakpoints window says what it captures, and the Snapshots window lists captures, their frames and
/// values; captures export to a file and import from one, and Clear All empties the window.
/// </summary>
public sealed class SnapshotsShellTests
{
    private static SnapshotEvent Capture(string path, int number) =>
        new(path, 3, number, 7, "Main Thread", "2026-12-14T08:00:00.0000000+00:00", 3.25, Partial: number == 2,
            [
                new SnapshotFrame("App.Orders.Add", path, 3, 9, [
                    new SnapshotValue("order", "{App.Order}", "App.Order", [new SnapshotValue("Code", "\"A-17\"", "string"), new SnapshotValue("Label", "\"A-17 x3\"", "string", Getter: true)]),
                    new SnapshotValue("round", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "int"),
                ]),
                new SnapshotFrame("App.Program.Main", path, 9, 5, Locals: null),
                new SnapshotFrame("[External Code]", External: true),
            ],
            [new SnapshotValue("round * 2", (number * 2).ToString(System.Globalization.CultureInfo.InvariantCulture), "int")],
            Last: number == 2);

    [AvaloniaFact]
    public async Task Insert_Snapshot_Point_then_captures_import_show_export_and_clear()
    {
        await using var f = ShellFixture.Create();
        var folder = Directory.CreateDirectory(Path.Combine(f.UserData, "snapshots")).FullName;
        var file = Path.Combine(folder, "Orders.cs");
        await File.WriteAllTextAsync(file, "class Orders\n{\n    int Add(int round) => round * 2;\n}\n", TestContext.Current.CancellationToken);
        var editor = await f.Shell.OpenFileAsync(file);
        Assert.NotNull(editor);
        ShellFixture.Pump();
        f.Shell.ActiveEditor!.Controller!.Editor.TextArea.Caret.Line = 3;

        // A snapshot point on the caret's line, with the defaults: the Snapshots window opens beside it.
        await f.RunAsync("debug.insertSnapshotPoint");
        await ShellFixture.PumpUntil(() => f.Shell.Debugger.Breakpoints.At(file, 3) is { IsSnapshotPoint: true });
        Assert.Equal(new SnapshotSettings(), f.Shell.Debugger.Breakpoints.At(file, 3)!.Snapshot);
        Assert.True(f.Shell.Layout.IsVisible(SnapshotsViewModel.ToolWindowId));
        f.Shell.Layout.ShowToolWindow(BreakpointsViewModel.ToolWindowId);
        await ShellFixture.PumpUntil(() => f.Shell.BreakpointList.Rows.Count == 1);
        Assert.Contains("snapshot: depth 1, 10 captures, 20 ms", f.Shell.BreakpointList.Rows[0].Details, StringComparison.Ordinal);

        // Nothing captured yet: no export.
        Assert.NotEqual(true, f.Shell.Workbench.Context.GetValue("hasSnapshots"));

        // Import: the captures replace the window's.
        var export = Path.Combine(folder, "snapshots.json");
        var source = new DebugSnapshots();
        source.Add(new DebugSnapshot(Capture(file, 1)));
        source.Add(new DebugSnapshot(Capture(file, 2), ByIde: true));
        await File.WriteAllTextAsync(export, source.Export(), TestContext.Current.CancellationToken);
        await f.RunAsync("debug.importSnapshots");
        await ShellFixture.PumpUntil(() => f.Shell.Dialogs.IsOpen);
        f.Shell.Dialogs.InputText = export;
        f.Shell.Dialogs.Accept();

        var window = f.Shell.Snapshots;
        await ShellFixture.PumpUntil(() => window.Rows.Count == 2, describe: () => f.Shell.StatusBar.Message ?? string.Empty);
        Assert.True(f.Shell.Debugger.Snapshots.Imported);
        Assert.Equal(true, f.Shell.Workbench.Context.GetValue("hasSnapshots"));
        Assert.Equal("Orders.cs:3", window.Rows[0].Location);
        Assert.Equal("App.Orders.Add", window.Rows[0].Method);
        Assert.Equal("#1", window.Rows[0].Number);
        Assert.Contains("partial", window.Rows[1].Held, StringComparison.Ordinal);
        Assert.Contains("read by the IDE", window.Rows[1].Held, StringComparison.Ordinal);

        // A capture's frames, the top frame's values (a getter's too) and the listed expressions.
        window.Selected = window.Rows[1];
        ShellFixture.Pump();
        Assert.Equal(["App.Orders.Add", "App.Program.Main", "[External Code]"], window.Frames.Select(r => r.Name));
        Assert.Equal(["order", "round"], window.Locals.Select(v => v.Name));
        Assert.Equal("2", window.Locals[1].Value);
        Assert.True(window.Locals[0].Children.Single(c => c.Name == "Label").Getter);
        Assert.Equal("round * 2 = 4", Assert.Single(window.Watch).AccessibleName);

        // A frame whose values weren't read says so.
        window.SelectedFrame = window.Frames[1];
        ShellFixture.Pump();
        Assert.True(window.HasFrameProblem);
        Assert.Empty(window.Locals);

        // Export writes the captures back, as they were.
        File.Delete(export);
        await f.RunAsync("debug.exportSnapshots");
        await ShellFixture.PumpUntil(() => f.Shell.Dialogs.IsOpen);
        f.Shell.Dialogs.InputText = export;
        f.Shell.Dialogs.Accept();
        await ShellFixture.PumpUntil(() => File.Exists(export));
        var again = new DebugSnapshots();
        again.Import(ShellFixture.ReadText(export));
        Assert.Equal(source.All.Select(s => s.Capture.Capture), again.All.Select(s => s.Capture.Capture));
        Assert.Equal("\"A-17\"", again.All[0].Capture.Frames[0].Locals![0].Children![0].Value);

        // Clear All empties the window, and Export has nothing to write.
        await f.RunAsync("debug.clearSnapshots");
        await ShellFixture.PumpUntil(() => window.IsEmpty);
        Assert.Equal(false, f.Shell.Workbench.Context.GetValue("hasSnapshots"));
    }
}
