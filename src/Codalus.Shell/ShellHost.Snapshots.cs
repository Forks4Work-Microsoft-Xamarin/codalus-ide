using System.Text.Json;
using Codalus.Shell.Infrastructure;
using Codalus.Shell.ViewModels;
using Codalus.Workbench.Localization;

namespace Codalus.Shell;

/// <summary>Snapshot points' captures (M68b): the Snapshots window's export and import, and its context key.</summary>
public sealed partial class ShellHost
{
    private void InitializeSnapshots() =>
        Debugger.Snapshots.Changed += (_, _) => Ui.Post(() => Workbench.Context.Set("hasSnapshots", Debugger.Snapshots.All.Count > 0));

    public async Task ExportSnapshotsAsync()
    {
        if (Debugger.Snapshots.All.Count == 0)
        {
            StatusBar.ShowMessage(Localizer.Get("msg.snapshots.thereAreNoSnapshotsToExport", "There are no snapshots to export."), TimeSpan.FromSeconds(4));
            return;
        }

        var folder = Solutions.Solution?.Path is { } solution ? Path.GetDirectoryName(solution)! : Environment.CurrentDirectory;
        var export = Localizer.Get("msg.snapshots.export", "Export");
        var target = await Dialogs.ShowAsync(new DialogRequest(
            Localizer.Get("msg.snapshots.exportSnapshots", "Export Snapshots"),
            Localizer.Get("msg.snapshots.saveTheSnapshotsToThisFile", "Save the snapshots to this file (their values are the program's: check what they hold before you share it):"),
            [export, Localizer.Get("msg.snapshots.cancel", "Cancel")])
        {
            Input = Path.Combine(folder, "snapshots.json"),
        }).ConfigureAwait(true);
        if (target.Button != export || string.IsNullOrWhiteSpace(target.Input))
        {
            return;
        }

        var file = target.Input.Trim();
        try
        {
            await File.WriteAllTextAsync(file, Debugger.Snapshots.Export()).ConfigureAwait(true);
            StatusBar.ShowMessage(Localizer.Format("msg.snapshots.exportedTheSnapshotsTo", "Exported the snapshots to {0}.", file), TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportError(Localizer.Format("msg.snapshots.couldNotExportTheSnapshots", "Could not export the snapshots: {0}", ex.Message));
        }
    }

    /// <summary>Opens snapshots exported before: they replace the window's until the next session starts.</summary>
    public async Task ImportSnapshotsAsync()
    {
        var folder = Solutions.Solution?.Path is { } solution ? Path.GetDirectoryName(solution)! : Environment.CurrentDirectory;
        var import = Localizer.Get("msg.snapshots.import", "Import");
        var source = await Dialogs.ShowAsync(new DialogRequest(
            Localizer.Get("msg.snapshots.importSnapshots", "Import Snapshots"),
            Localizer.Get("msg.snapshots.openTheSnapshotsInThisFile", "Open the snapshots in this file (they replace the ones listed):"),
            [import, Localizer.Get("msg.snapshots.cancel", "Cancel")])
        {
            Input = Path.Combine(folder, "snapshots.json"),
        }).ConfigureAwait(true);
        if (source.Button != import || string.IsNullOrWhiteSpace(source.Input))
        {
            return;
        }

        var file = source.Input.Trim();
        try
        {
            Debugger.Snapshots.Import(await File.ReadAllTextAsync(file).ConfigureAwait(true));
            Layout.ShowToolWindow(SnapshotsViewModel.ToolWindowId, focus: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ReportError(Localizer.Format("msg.snapshots.couldNotImportTheSnapshots", "Could not import the snapshots: {0}", ex.Message));
        }
    }
}
