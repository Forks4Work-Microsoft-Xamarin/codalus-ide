using System.Globalization;
using Codalus.Debugging;
using Codalus.Shell.Infrastructure;
using Codalus.Workbench.Commands;
using Codalus.Workbench.Debugging;
using Codalus.Workbench.Localization;
using Codalus.Workbench.StatusBar;

namespace Codalus.Shell;

/// <summary>
/// Step Back (M67a, ADR 0122): the Codalus debugger records the calls of your code in the programs it launches, and
/// the session can show the ones before a stop, with their arguments and the values they returned.
/// </summary>
public sealed partial class ShellHost
{
    /// <summary>Record the calls of your code in the programs the Codalus debugger launches, for Step Back; on by default.</summary>
    public const string RecordingSetting = "debug.recording";

    /// <summary>The recording's size in megabytes: the newest calls that fit are kept.</summary>
    public const string RecordingSizeSetting = "debug.recording.sizeMegabytes";

    /// <summary>How many characters of each recorded string are kept.</summary>
    public const string RecordingStringsSetting = "debug.recording.stringCharacters";

    private void InitializeDebugRecording()
    {
        Debugger.Recording = RecordingFromSettings;
        Debugger.RecordedPositionChanged += (_, _) => Ui.Post(OnRecordedPositionChanged);
    }

    /// <summary>The recorder's options from the settings at a launch, or null when recording is off.</summary>
    internal RecordingOptions? RecordingFromSettings()
    {
        var settings = Workbench.Settings;
        return settings.GetBoolean(RecordingSetting, true)
            ? new RecordingOptions(
                Math.Clamp(settings.GetInt32(RecordingSizeSetting, 64), 1, 1024),
                Math.Clamp(settings.GetInt32(RecordingStringsSetting, 256), 0, 1024))
            : null;
    }

    private void OnRecordedPositionChanged()
    {
        Workbench.Context.Set("debugInRecordedHistory", Debugger.InRecordedHistory);
        Workbench.Context.Set("debugCanStepBack", Debugger.CanStepBack);
        Toolbar.SetRecordedHistory(Debugger.InRecordedHistory);
        if (Debugger.RecordedPosition is not { } position)
        {
            OnDebugStateChanged();
            return;
        }

        Workbench.StatusBar.Set(new StatusBarItem(DebugStatusItem,
            Localizer.Format("msg.debug.statusRecorded", "$(history) Recorded call {0} of {1}", position.Position.ToString(CultureInfo.CurrentCulture), position.Count.ToString(CultureInfo.CurrentCulture)),
            StatusBarAlignment.Left, 47, ContributionSource.Shell.Id)
        {
            Command = "debug.returnToLive",
            Tooltip = Localizer.Get("msg.debug.clickToReturnToLive", "Showing a call the recorder saved, not the live program. Click to return to the live program."),
        });
    }

    /// <summary>Step Back (Alt+[): the recorded call before the one shown, or the newest one; why it can't, in the status bar.</summary>
    public Task StepBackAsync() => ShowHistoryProblemAsync(Debugger.StepBackAsync());

    /// <summary>Step Forward (Alt+]): the recorded call after the one shown; past the newest, the live program.</summary>
    public Task StepForwardAsync() => ShowHistoryProblemAsync(Debugger.StepForwardAsync());

    /// <summary>Return to Live: the live program again, stopped where it was.</summary>
    public Task ReturnToLiveAsync() => ShowHistoryProblemAsync(Debugger.ReturnToLiveAsync());

    private async Task ShowHistoryProblemAsync(Task<string?> move)
    {
        if (await move.ConfigureAwait(true) is { } problem)
        {
            StatusBar.ShowMessage(problem, TimeSpan.FromSeconds(6));
        }
    }
}
