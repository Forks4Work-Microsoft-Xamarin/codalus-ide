using Codalus.Workbench.Debugging;

namespace Codalus.Shell.Infrastructure;

/// <summary>
/// A Godot game in C# in the shipped app (ADR 0121): samples/Godot, copied without its <c>.godot</c> cache as a fresh
/// clone is, opens as a Godot game's project, which lists the game's files; F5 builds it, has Godot import its assets first, starts Godot's .NET build
/// under the Codalus debugger, and stops at a breakpoint in the main scene's <c>_Ready</c>, which Godot loaded from bytes;
/// the Debug Console evaluates a field there, and the game runs on to its end. The game runs headless (a launch profile's
/// <c>--headless --quit-after</c>), so the step needs no GPU. Godot is <c>CODALUS_GODOT</c> (CI's setup, and
/// <c>eng/smoke-test.sh</c> from <c>eng/get-godot.sh</c>'s <c>.work/godot</c>): skipped without one locally, failed in CI.
/// Then New Project's Godot Game makes a game in the wizard, on the SDK of that Godot, and F5 runs it in Godot to its end.
/// </summary>
internal sealed partial class SmokeTest
{
    private const string GodotNewGameTitle = "File → New Project → Godot Game: the wizard writes a game for the Godot found, which opens as a Godot game's project with Main.cs, and F5 runs it in Godot under the debugger to its end, printing its greeting";

    private const string GodotRunTitle = "F5 on samples/Godot's C# project (no .godot folder yet): Godot imports the game, runs it under the debugger, which stops in its main scene's _Ready and evaluates a field, and the game runs to its end";

    private async Task GodotStepsAsync()
    {
        var godot = await shell.Godot.FindAsync(CancellationToken.None).ConfigureAwait(true);
        if (godot is not { HasDotnet: true } && Environment.GetEnvironmentVariable("CI") != "true")
        {
            var reason = godot is null
                ? "Godot isn't installed (eng/get-godot.sh, then CODALUS_GODOT, or the setting godot.executablePath)."
                : $"The Godot at {godot.Executable} is its standard build, which can't run C# games.";
            Report("godot.run", "ADR 0121", GodotRunTitle, "skipped", 0, reason);
            Report("godot.newGame", "ADR 0121", GodotNewGameTitle, "skipped", 0, reason);
            return;
        }

        if (godot is not { HasDotnet: true })
        {
            // CI requires Godot's .NET build: without one each step waited its 600 s for a game that never started, F5's
            // "Godot wasn't found" only in a toast (the packages jobs' first nightly with these steps, run 49008974834).
            var missing = godot is null
                ? "CI has no Godot: CODALUS_GODOT isn't set and none was found (the job's setup needs godot: true, eng/get-godot.sh)."
                : $"CI's Godot at {godot.Executable} is its standard build, which can't run C# games (eng/get-godot.sh gets the .NET build).";
            await StepAsync("godot.run", "ADR 0121", GodotRunTitle, () => throw new InvalidOperationException(missing), "build.solution").ConfigureAwait(true);
            await StepAsync("godot.newGame", "ADR 0121", GodotNewGameTitle, () => throw new InvalidOperationException(missing), "build.solution").ConfigureAwait(true);
            return;
        }

        await StepAsync("godot.run", "ADR 0121", GodotRunTitle, GodotRunStepAsync, "build.solution").ConfigureAwait(true);
        await StepAsync("godot.newGame", "ADR 0121", GodotNewGameTitle, GodotNewGameStepAsync, "build.solution").ConfigureAwait(true);
    }

    private async Task GodotNewGameStepAsync()
    {
        await WaitAsync(() => shell.Runs.Running.Count == 0 && !shell.Debugger.IsActive, "the previous programs have stopped", 60).ConfigureAwait(true);
        if (shell.Solutions.IsOpen)
        {
            await shell.CloseSolutionAsync(askToSave: false).ConfigureAwait(true);
        }

        var location = Path.Combine(Work, "godot-new");
        try
        {
            shell.Run("templates.newProject");
            await WaitAsync(() => shell.NewProjectModel is { IsLoading: false, Templates.Count: > 0 } && shell.NewProjectWindowView is { IsVisible: true }, "New Project opens", 120).ConfigureAwait(true);
            var model = shell.NewProjectModel!;
            model.Search = "godot";
            await WaitAsync(() => model.Templates.Any(r => r.Group.Id == Workbench.Projects.GodotTemplates.Id), "the search finds Godot Game").ConfigureAwait(true);
            model.SelectedTemplate = model.Templates.First(r => r.Group.Id == Workbench.Projects.GodotTemplates.Id);
            await model.WaitForTemplateAsync().ConfigureAwait(true);
            await model.GoForwardAsync().ConfigureAwait(true);
            model.ProjectName = "SmokeGame";
            model.Location = location;
            model.TrustLocation = true;
            await WaitAsync(() => model.CanGoNext || model.CanCreate, () => $"Configure checks out ({model.NameError ?? model.LocationError ?? model.TargetError})", 60).ConfigureAwait(true);
            while (model.CanGoNext)
            {
                await model.GoForwardAsync().ConfigureAwait(true);
            }

            await WaitAsync(() => model.CanCreate, "Create is enabled", 60).ConfigureAwait(true);
            await model.GoForwardAsync().ConfigureAwait(true);
            Check(model.CreateError is null, $"Create succeeds ({model.CreateError})");
            await WaitAsync(() => !shell.IsNewProjectOpen, () => $"Create closes the wizard ({model.CreateError})", 180).ConfigureAwait(true);
        }
        finally
        {
            shell.NewProjectModel?.Cancel();
        }

        // The game opens as a Godot game's project, on the SDK of the Godot found, with Main.cs.
        await WaitAsync(() => shell.Solutions.Projects.Values.Any(p => p.IsGodot) && shell.Solutions.Progress is { Completed: true }, "the new game opens as a Godot game's project", 300).ConfigureAwait(true);
        var project = shell.Solutions.Projects.First(p => p.Value.IsGodot).Key;
        var game = Path.GetDirectoryName(project)!;
        await WaitAsync(() => shell.ActiveEditor?.Model.Path == Path.Combine(game, "Main.cs"), "Main.cs opens", 60).ConfigureAwait(true);
        var godot = await shell.Godot.FindAsync(CancellationToken.None).ConfigureAwait(true);
        var sdk = Workbench.Projects.GodotTemplates.Sdk(Workbench.Godot.GodotLocator.ReleaseOf(godot?.Version) ?? Workbench.Projects.GodotTemplates.DefaultRelease);
        Check(File.ReadAllText(project).Contains($"Godot.NET.Sdk/{sdk}", StringComparison.Ordinal), $"the game's project uses Godot.NET.Sdk {sdk}, the Godot found");

        // Headless, and ending by itself, as godot.run.
        Directory.CreateDirectory(Path.Combine(game, "Properties"));
        File.WriteAllText(Path.Combine(game, "Properties", "launchSettings.json"), """
            {
              "profiles": {
                "SmokeGame (headless)": { "commandName": "Project", "commandLineArgs": "--headless --quit-after 120" }
              }
            }
            """);
        shell.SetStartupProject(project);
        shell.Debugger.Breakpoints.Clear();
        shell.Run("debug.start");
        await WaitAsync(() => shell.DebugLog.GetText().Contains("Hello from SmokeGame!", StringComparison.Ordinal),
            () => "F5 builds the game and runs it in Godot, whose greeting reaches the Debug Console:\n" + Tail(shell.DebugLog.GetText(), 2000) + "\nThe build's:\n" + Tail(shell.Builds.Channel.GetText(), 1500), 600).ConfigureAwait(true);
        await WaitAsync(() => shell.Debugger.State == DebugState.Idle, () => "the game runs to its end (--quit-after); the Debug Console:\n" + Tail(shell.DebugLog.GetText(), 2000), 180).ConfigureAwait(true);
        await shell.CloseSolutionAsync(askToSave: false).ConfigureAwait(true);
    }

    private async Task GodotRunStepAsync()
    {
        await WaitAsync(() => shell.Runs.Running.Count == 0 && !shell.Debugger.IsActive, "the previous programs have stopped", 60).ConfigureAwait(true);
        Check(File.Exists(Path.Combine(samples, "Godot", "project.godot")), $"the samples folder {samples} has Godot");

        // The game with the samples' build settings above it, as the tests copy it; without .godot, as a fresh clone.
        var parent = Path.Combine(Work, "GodotGame");
        var game = Path.Combine(parent, "Godot");
        Copy(Path.Combine(samples, "Godot"), game);
        if (Directory.Exists(Path.Combine(game, ".godot")))
        {
            Directory.Delete(Path.Combine(game, ".godot"), recursive: true);
        }

        File.Copy(Path.Combine(samples, "Directory.Build.props"), Path.Combine(parent, "Directory.Build.props"), overwrite: true);
        File.Copy(Path.Combine(samples, "Directory.Packages.props"), Path.Combine(parent, "Directory.Packages.props"), overwrite: true);
        if (File.Exists(Path.Combine(samples, "global.json")))
        {
            File.Copy(Path.Combine(samples, "global.json"), Path.Combine(parent, "global.json"), overwrite: true);
        }

        // Headless, and ending by itself: a launch profile's arguments go to the game after Godot's own.
        Directory.CreateDirectory(Path.Combine(game, "Properties"));
        File.WriteAllText(Path.Combine(game, "Properties", "launchSettings.json"), """
            {
              "profiles": {
                "Godot Sample (headless)": { "commandName": "Project", "commandLineArgs": "--headless --quit-after 300" }
              }
            }
            """);

        shell.Trust.Trust(parent);
        var project = Path.Combine(game, "GodotSample.csproj");
        await shell.OpenFolderAsync(game).ConfigureAwait(true);
        await WaitAsync(() => shell.Solutions.Projects.TryGetValue(project, out var info) && info.IsGodot && shell.Solutions.Progress is { Completed: true },
            "GodotSample.csproj opens as a Godot game's project", 300).ConfigureAwait(true);
        Check(shell.Runs.IsExecutable(project), "a Godot game's C# project can be started (it's a library)");

        // The game's files are in its project, though Godot's SDK turns the default None items off: the scene, the
        // GDScript with its .uid nested under it.
        var files = Workbench.Projects.SolutionTree.Contents(project, shell.Solutions.Projects[project]);
        Check(files.Any(n => n.Name == "main.tscn") && files.Any(n => n.Name == "project.godot"), "the game's project lists its scene and project.godot: " + string.Join(", ", files.Select(n => n.Name)));
        Check(files.FirstOrDefault(n => n.Name == "player.gd") is { } player && player.Children.Any(n => n.Name == "player.gd.uid"), "player.gd.uid is nested under player.gd");
        shell.SetStartupProject(project);

        var script = Path.Combine(game, "Main.cs");
        var ready = MarkerLine(script, "main-ready");
        shell.Debugger.Breakpoints.Clear();
        shell.Debugger.Breakpoints.Toggle(script, ready);
        shell.Run("debug.start");
        await WaitAsync(() => shell.Debugger.State == DebugState.Stopped && shell.Debugger.SelectedFrame?.Source?.Path == script,
            () => "the game stops at its breakpoint in Main._Ready; the Debug Console:\n" + Tail(shell.DebugLog.GetText(), 2000) + "\nThe build's:\n" + Tail(shell.Builds.Channel.GetText(), 1500), 600).ConfigureAwait(true);
        await WaitAsync(() => shell.ActiveEditor is { Controller: { } c } && c.CurrentDebugLine() == ready, $"the editor shows the current line {ready}").ConfigureAwait(true);
        Check(Directory.Exists(Path.Combine(game, ".godot", "imported")), "Godot imported the game before its first run");

        shell.DebugConsole.Input = "_ticks";
        await shell.DebugConsole.SubmitAsync().ConfigureAwait(true);
        await WaitAsync(() => shell.DebugLog.GetText().Contains("> _ticks\n0", StringComparison.Ordinal), () => "the Debug Console evaluates _ticks to 0:\n" + Tail(shell.DebugLog.GetText(), 1000)).ConfigureAwait(true);
        await RenderedAsync().ConfigureAwait(true);
        Screenshot("smoke-test-godot-debug.png");

        shell.Debugger.Breakpoints.Clear();
        await RunWhenEnabledAsync("debug.continue").ConfigureAwait(true);
        await WaitAsync(() => shell.Debugger.State == DebugState.Idle, () => "the game runs to its end (--quit-after); the Debug Console:\n" + Tail(shell.DebugLog.GetText(), 2000), 180).ConfigureAwait(true);
        Check(shell.DebugLog.GetText().Contains("Godot sample ready: Main with 4 children", StringComparison.Ordinal), "the game's output reaches the Debug Console:\n" + Tail(shell.DebugLog.GetText(), 2000));
    }
}
