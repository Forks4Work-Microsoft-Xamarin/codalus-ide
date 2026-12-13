using System.Text.Json;
using Codalus.Workbench.Commands;
using Codalus.Workbench.Context;
using Codalus.Workbench.Settings;

namespace Codalus.Shell;

/// <summary>Godot games (ADR 0121): the setting that finds Godot, and Run and Debug Current Scene.</summary>
internal static partial class BuiltIns
{
    public static IReadOnlyList<SettingDescriptor> GodotSettings() =>
    [
        SettingDescriptor.Create(ShellHost.GodotExecutableSetting, "\"\"", SettingType.String, ContributionSource.Shell) with
        {
            Title = "Godot Executable",
            Category = "Godot",
            Description = "The Godot editor that runs your games (its .NET build for C# games; on macOS the app, or the executable inside it). Empty: the GODOT environment variable, then Godot on the PATH and in the usual install places.",
            Browse = SettingBrowse.File,
        },
    ];

    public static void RegisterGodotCommands(ShellHost shell)
    {
        var commands = shell.Workbench.Commands;
        void Add(string id, string title, Func<string?, Task> handler, string? enablement) =>
            commands.Register(
                new CommandDescriptor(id, title, ContributionSource.Shell) { Category = "Godot", Enablement = WhenClause.Parse(enablement) },
                async (args, _) =>
                {
                    var argument = args.Count > 0 && args[0].ValueKind == JsonValueKind.String ? args[0].GetString() : null;
                    await Infrastructure.Ui.RunAsync(() => handler(argument)).ConfigureAwait(false);
                    return null;
                });

        Add("godot.runCurrentScene", "Run Current Scene", file => shell.RunCurrentSceneAsync(file, debug: false), "godotRunnable && !buildRunning && !programStarting");
        Add("godot.externalEditor", "Use Codalus as Godot's External Editor…", _ => shell.ShowGodotExternalEditorAsync(), null);
        Add("godot.debugCurrentScene", "Debug Current Scene", file => shell.RunCurrentSceneAsync(file, debug: true), "godotRunnable && !debugActive && !buildRunning && !programStarting");
    }
}
