using Avalonia.Controls;
using Avalonia.Input;
using Codalus.Shell.Controls;
using Codalus.Shell.ViewModels;

namespace Codalus.Shell.Views;

/// <summary>The Snapshots window (M68b): the snapshot points' captures, each a read-only stop over its values.</summary>
public sealed partial class SnapshotsView : UserControl, IPaneView
{
    public SnapshotsView()
    {
        InitializeComponent();
        Export.Click += (_, _) => BreakpointsView.RunCommand?.Invoke("debug.exportSnapshots");
        Import.Click += (_, _) => BreakpointsView.RunCommand?.Invoke("debug.importSnapshots");
        ClearAll.Click += (_, _) => BreakpointsView.RunCommand?.Invoke("debug.clearSnapshots");
        List.DoubleTapped += (_, _) => _ = Model?.OpenCaptureAsync(List.SelectedItem as SnapshotRow);
        Frames.DoubleTapped += (_, _) => _ = Model?.OpenFrameAsync(Frames.SelectedItem as SnapshotFrameRow);
        List.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                _ = Model?.OpenCaptureAsync(List.SelectedItem as SnapshotRow);
                e.Handled = true;
            }
        };
        Frames.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                _ = Model?.OpenFrameAsync(Frames.SelectedItem as SnapshotFrameRow);
                e.Handled = true;
            }
        };
    }

    private SnapshotsViewModel? Model => DataContext as SnapshotsViewModel;

    public void FocusPrimary() => List.Focus();
}
