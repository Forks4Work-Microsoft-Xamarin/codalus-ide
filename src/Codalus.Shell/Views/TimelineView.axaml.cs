using Avalonia.Controls;
using Avalonia.Input;
using Codalus.Shell.Controls;

namespace Codalus.Shell.Views;

/// <summary>The Timeline (M67b): the recorded calls around the method shown; selecting one enters the recording there.</summary>
public sealed partial class TimelineView : UserControl, IPaneView
{
    public TimelineView()
    {
        InitializeComponent();
        ShownTracker.Track(this); // read at a stop only while shown

        // Enter on the selected call shows it again (after Step Forward moved away from it, say).
        List.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && DataContext is ViewModels.TimelineViewModel model && List.SelectedItem is ViewModels.TimelineRow row)
            {
                _ = model.ShowAsync(row);
                e.Handled = true;
            }
        };
    }

    public void FocusPrimary() => Search.Focus();
}
