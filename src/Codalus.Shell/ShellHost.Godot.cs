using Codalus.Rpc;
using Codalus.Shell.Infrastructure;
using Codalus.Shell.ViewModels;
using Codalus.Workbench.Build;
using Codalus.Workbench.Debugging;
using Codalus.Workbench.Godot;
using Codalus.Workbench.Localization;
using Codalus.Workbench.Projects;

namespace Codalus.Shell;

/// <summary>
/// Godot games (ADR 0121): finding the user's Godot, running a game without a C# project (GDScript only), and Run
/// Current Scene. A C# game's project runs like any startup project (<see cref="RunService"/> plans Godot's command line).
/// </summary>
public sealed partial class ShellHost
{
    /// <summary>The setting that names Godot's executable (or its macOS app bundle).</summary>
    public const string GodotExecutableSetting = GodotLocator.ExecutablePathSetting;

    /// <summary>The startup list's value for a Godot game without a C# project.</summary>
    private const string GodotChoicePrefix = "godot:";

    private GodotLocator? _godot;

    /// <summary>The workspace's own Godot game without a C# project (its folder and name), or null; read off the UI thread.</summary>
    private (string Root, string Name)? _godotGame;

    /// <summary>Finds the user's Godot: the setting, <c>CODALUS_GODOT</c>, <c>GODOT</c>, the PATH, the usual install places.</summary>
    public GodotLocator Godot => _godot ??= new GodotLocator(Workbench.Platform, Environment.GetEnvironmentVariable, () => Workbench.Settings.GetString(GodotExecutableSetting, string.Empty));

    private void InitializeGodot()
    {
        Runs.Godot = Godot;
        Solutions.SolutionChanged += (_, _) => RefreshGodotGame();
        Solutions.ProjectChanged += (_, _) => RefreshGodotGame();
        Solutions.Moved += moves => Ui.Post(() => _ = OfferGodotPathUpdatesAsync(moves));
    }

    /// <summary>The arguments Godot's editor passes to Codalus to open a script at its line and column.</summary>
    public const string GodotExternalEditorFlags = "{file}:{line}:{col}";

    /// <summary>
    /// The values to paste into Godot's Editor Settings so that Godot's editor opens scripts in Codalus at their line
    /// (<c>codalus file:line:col</c> opens in the running window): GDScript's external editor and C#'s.
    /// </summary>
    public async Task ShowGodotExternalEditorAsync()
    {
        var path = Environment.ProcessPath ?? "codalus";
        var copyPath = Localizer.Get("msg.godot.copyPath", "Copy Path");
        var copyFlags = Localizer.Get("msg.godot.copyArguments", "Copy Arguments");
        var choice = await Dialogs.ShowAsync(new DialogRequest(
            Localizer.Get("msg.godot.externalEditorTitle", "Godot's External Editor"),
            Localizer.Get("msg.godot.externalEditorMessage", "To open scripts from Godot's editor in Codalus at their line, set these in Godot's Editor Settings (Editor → Editor Settings…, with Advanced Settings on):"),
            [copyPath, copyFlags, Localizer.Get("msg.godot.close", "Close")])
        {
            Details =
            [
                new DetailLine(Localizer.Get("msg.godot.externalEditorGdscript", "GDScript: Text Editor → External"), "header"),
                new DetailLine(Localizer.Get("msg.godot.externalEditorUse", "Use External Editor: On")),
                new DetailLine(Localizer.Format("msg.godot.externalEditorExecPath", "Exec Path: {0}", path)),
                new DetailLine(Localizer.Format("msg.godot.externalEditorExecFlags", "Exec Flags: {0}", GodotExternalEditorFlags)),
                new DetailLine(Localizer.Get("msg.godot.externalEditorDotnet", "C#: Dotnet → Editor"), "header"),
                new DetailLine(Localizer.Get("msg.godot.externalEditorCustom", "External Editor: Custom")),
                new DetailLine(Localizer.Format("msg.godot.externalEditorCustomPath", "Custom Exec Path: {0}", path)),
                new DetailLine(Localizer.Format("msg.godot.externalEditorCustomArgs", "Custom Exec Path Args: {0}", GodotExternalEditorFlags)),
            ],
        }).ConfigureAwait(true);
        var text = choice.Button == copyPath ? path : choice.Button == copyFlags ? GodotExternalEditorFlags : null;
        if (text is not null && Window?.Clipboard is { } clipboard)
        {
            await SafeClipboard.TrySetTextAsync(clipboard, text).ConfigureAwait(true);
            StatusBar.ShowMessage(Localizer.Format("msg.godot.copied", "Copied {0}", text), TimeSpan.FromSeconds(4));
        }
    }

    /// <summary>
    /// After a rename or move inside a Godot game: the <c>res://</c> paths that named the old place, in the game's scenes,
    /// resources, <c>project.godot</c>, GDScript and C# (<see cref="GodotPathUpdates"/>), offered in the preview of changes.
    /// </summary>
    private async Task OfferGodotPathUpdatesAsync(IReadOnlyList<(string From, string To)> moves)
    {
        try
        {
            if (!await Task.Run(() => moves.Any(m => Path.GetDirectoryName(m.To) is { } folder && GodotProject.FindRoot(folder) is not null)).ConfigureAwait(true))
            {
                return;
            }

            // Open documents are searched as the editor has them: read here, on the UI thread.
            var open = _models.Keys.ToDictionary(path => path, path => OpenTextOf(path), _models.Comparer);
            var edit = await Task.Run(() => GodotPathUpdates.Find(moves, path => open.GetValueOrDefault(path))).ConfigureAwait(true);
            if (edit.DocumentChanges.Length > 0)
            {
                await PreviewAndApplyAsync(Localizer.Get("msg.godot.updateResPaths", "Update res:// paths"), edit).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LanguageLog.AppendLine($"[godot] res:// paths after a move: {ex.Message}");
        }
    }

    /// <summary>
    /// Reads whether the workspace's folder is a Godot game that has no C# project (a GDScript game): Start runs it with
    /// Godot itself, and the startup list names it.
    /// </summary>
    private void RefreshGodotGame()
    {
        var solution = Solutions.Solution;
        var projects = Solutions.Projects;
        _ = Task.Run(() =>
        {
            (string, string)? game = null;
            if (solution is not null && !solution.Projects.Any(p => projects.TryGetValue(p.Path, out var info) && info.IsGodot))
            {
                var file = Path.Combine(solution.Directory, GodotProject.FileName);
                if (File.Exists(file))
                {
                    game = (solution.Directory, GodotProject.ReadName(file) ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(solution.Directory)));
                }
            }

            Ui.Post(() =>
            {
                if (_godotGame != game)
                {
                    _godotGame = game;
                    UpdateToolbarStartup();
                }
            });
        });
    }

    /// <summary>The startup list of a Godot game without a C# project: the game, by its name; false when the workspace isn't one.</summary>
    private bool SetGodotGameStartup()
    {
        if (_godotGame is not { } game || Solutions.Solution is not { } solution || solution.Projects.Any(p => Runs.IsExecutable(p.Path)))
        {
            return false;
        }

        Toolbar.SetStartup([new StartupProjectChoice(game.Name, GodotChoicePrefix + game.Root)], GodotChoicePrefix + game.Root, null);
        ClearLaunchMenu();
        return true;
    }

    /// <summary>
    /// F5 and Ctrl+F5 when the workspace is a Godot game without a C# project: Godot runs it (GDScript isn't debugged yet:
    /// F5 says so and runs it). False when the workspace isn't one.
    /// </summary>
    private async Task<bool> StartGodotGameAsync(Launch launch)
    {
        if (_godotGame is not { } game)
        {
            return false;
        }

        if (RequireTrustedSolution(Localizer.Get("msg.godot.runningGamesFeature", "Running Godot games")))
        {
            await RunGodotAsync(game.Root, scene: null, project: null, launch).ConfigureAwait(true);
        }

        return true;
    }

    /// <summary>
    /// Run Current Scene and Debug Current Scene (<c>godot.runCurrentScene</c>, <c>godot.debugCurrentScene</c>): the open
    /// scene (or the scene the open script is attached to; a pick when it's in several), run by Godot after its game's C#
    /// project is built.
    /// </summary>
    public async Task RunCurrentSceneAsync(string? argument, bool debug)
    {
        var file = argument is { Length: > 0 } ? Path.GetFullPath(argument) : ActiveEditor?.Model.Path;
        if (file is null || !(GodotProject.IsScene(file) || GodotProject.IsScript(file)))
        {
            StatusBar.ShowMessage(Localizer.Get("msg.godot.openAScene", "Open a Godot scene (.tscn), or a script attached to one, to run it."), TimeSpan.FromSeconds(5));
            return;
        }

        if (await Task.Run(() => GodotProject.FindRoot(file)).ConfigureAwait(true) is not { } root)
        {
            Workbench.Notifications.Warning(Localizer.Format("msg.godot.notInAGame", "{0} isn't in a Godot game: no folder above it has a project.godot.", Path.GetFileName(file)));
            return;
        }

        var scene = file;
        if (!GodotProject.IsScene(file))
        {
            var scenes = await Task.Run(() => GodotProject.ScenesWithScript(root, file, CancellationToken.None)).ConfigureAwait(true);
            if (scenes.Count == 0)
            {
                Workbench.Notifications.Warning(Localizer.Format("msg.godot.scriptInNoScene", "{0} isn't attached to a node of any scene. Open the scene to run it.", Path.GetFileName(file)));
                return;
            }

            if (scenes.Count == 1)
            {
                scene = scenes[0];
            }
            else
            {
                var items = scenes.Select(s => new QuickPickItem(Path.GetFileName(s)) { Tag = s, Detail = GodotProject.ResPath(root, s) }).ToList();
                if (await Palette.ShowAsync(items, Localizer.Format("msg.godot.pickScene", "{0} is in several scenes: pick the one to run", Path.GetFileName(file))).ConfigureAwait(true) is not { Tag: string picked })
                {
                    return;
                }

                scene = picked;
            }
        }

        // The game's C# project, built first; a game without one (GDScript) has nothing to build.
        var project = Solutions.Solution?.Projects.Select(p => p.Path).FirstOrDefault(p => Solutions.Projects.TryGetValue(p, out var info)
            && info.GodotProjectDir is { } dir && SolutionService.PathComparer.Equals(Path.TrimEndingDirectorySeparator(dir), root));
        if (!RequireTrustedSolution(Localizer.Get("msg.godot.runningGamesFeature", "Running Godot games")))
        {
            return;
        }

        if (debug && Debugger.IsActive)
        {
            StatusBar.ShowMessage(Localizer.Get("msg.debug.aDebugSessionIsAlreadyRunning", "A debug session is already running."), TimeSpan.FromSeconds(4));
            return;
        }

        if (BeginLaunch(project ?? root, debug) is not { } launch)
        {
            return;
        }

        using (launch)
        {
            await RunGodotAsync(root, scene, project, launch).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Runs a Godot game (<paramref name="scene"/> first, or its main scene): saves, builds <paramref name="project"/> (its
    /// C#, when it has a project), then starts Godot, under the debugger for F5 when the game has C#.
    /// </summary>
    private async Task RunGodotAsync(string root, string? scene, string? project, Launch launch)
    {
        if (project is not null)
        {
            if (!await BuildBeforeRunAsync(project).ConfigureAwait(true) || launch.IsCanceled)
            {
                if (!launch.IsCanceled && Builds.LastBuild is { Result: { Canceled: false, Errors: > 0 } })
                {
                    StatusBar.ShowMessage(Localizer.Get("msg.build.theBuildFailedSoTheProgram", "The build failed, so the program was not started."), TimeSpan.FromSeconds(6));
                }

                return;
            }
        }
        else if (Workbench.Settings.GetBoolean(SaveAllBeforeBuildSetting, true))
        {
            await SaveAllAsync().ConfigureAwait(true); // the GDScript and scenes Godot reads from the disk
        }

        var name = project is not null ? Path.GetFileNameWithoutExtension(project) : _godotGame?.Name ?? Path.GetFileName(root);
        try
        {
            var plan = await Runs.GodotPlanAsync(root, scene, profile: null, csharp: project is not null, CancellationToken.None).ConfigureAwait(true);
            plan = await Runs.ImportGodotGameAsync(plan, root, launch.Token).ConfigureAwait(true);
            if (launch.IsCanceled)
            {
                return;
            }

            if (launch.Debug && project is not null)
            {
                ClearDebugLogForNewSession();
                DebugLog.AppendLine($"> {plan.FileName} {plan.Arguments}".TrimEnd());
                foreach (var note in plan.Notes)
                {
                    DebugLog.AppendLine(note);
                }

                Debugger.JustMyCode = Workbench.Settings.GetBoolean(JustMyCodeSetting, true);
                Debugger.StepFiltering = Workbench.Settings.GetBoolean(StepFilteringSetting, true);
                Layout.ShowToolWindow(DebugConsoleViewModel.ToolWindowId, focus: false);
                await Debugger.LaunchAsync([new DebugLaunch(name, plan) { Project = project }], CancellationToken.None, joinable: true).ConfigureAwait(true);
                return;
            }

            var program = Runs.StartPlan(project ?? root, name, plan);
            if (launch.Debug)
            {
                // TODO(issue): debugging GDScript (Godot's own debugger protocol, ADR 0121) comes later.
                program.Channel?.AppendLine(Localizer.Get("msg.godot.gdscriptNotDebugged", "GDScript isn't debugged yet: the game runs without the debugger."));
            }

            if (program.Channel is { } channel)
            {
                Workbench.Output.Show(channel);
            }
        }
        catch (OperationCanceledException) when (launch.IsCanceled)
        {
            // Stopped while Godot imported the game: Stop says so.
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or JsonRpcRemoteException or JsonRpcConnectionLostException or IOException)
        {
            Workbench.Notifications.Error(Localizer.Format("msg.godot.couldNotStart", "Could not start {0}: {1}", name, ex.Message));
        }
    }

    /// <summary>
    /// Sets <c>godotRunnable</c> for the active file (a scene, or a script, in a Godot game: Run Current Scene shows) and
    /// <c>godotScene</c> (a scene), looking for the game off the UI thread.
    /// </summary>
    private void UpdateGodotFileKeys(string? path)
    {
        if (path is null || !(GodotProject.IsScene(path) || GodotProject.IsScript(path)))
        {
            Workbench.Context.Set("godotRunnable", false);
            Workbench.Context.Set("godotScene", false);
            return;
        }

        _ = Task.Run(() =>
        {
            var inGame = GodotProject.IsInGame(path);
            Ui.Post(() =>
            {
                if (ActiveEditor?.Model.Path == path)
                {
                    Workbench.Context.Set("godotRunnable", inGame);
                    Workbench.Context.Set("godotScene", inGame && GodotProject.IsScene(path));
                }
            });
        });
    }
}
