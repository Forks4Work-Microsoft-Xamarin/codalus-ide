using Codalus.LanguageServices.Protocol;
using Codalus.Platform;
using Codalus.Projects.Protocol;
using Codalus.Workbench.Build;
using Codalus.Workbench.Godot;
using Codalus.Workbench.Projects;
using Codalus.Workbench.Setup;

namespace Codalus.Workbench.Tests;

/// <summary>
/// Godot games (ADR 0121): finding a game and its scenes, finding the user's Godot, the command line that runs a game,
/// and the companion files (<c>.uid</c>, <c>.import</c>) that go with their file.
/// </summary>
public sealed class GodotTests : IDisposable
{
    private readonly string _root = Path.Combine(Codalus.Platform.RealPath.Resolve(Path.GetTempPath()), "codalus-godot-" + Guid.NewGuid().ToString("N"));

    public GodotTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string P(string relative) => Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));

    private string Write(string relative, string text = "")
    {
        var path = P(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    // ------------------------------------------------------------------ the game

    [Fact]
    public void A_game_is_the_nearest_folder_with_a_project_godot_but_not_its_cache()
    {
        Write("game/project.godot", "config_version=5\n");
        var script = Write("game/scripts/player/Player.cs");
        Write("game/.godot/mono/temp/obj/Generated.cs");

        Assert.Equal(P("game"), GodotProject.FindRoot(script));
        Assert.Equal(P("game"), GodotProject.FindRoot(P("game")));
        Assert.Null(GodotProject.FindRoot(P("game/.godot/mono/temp/obj/Generated.cs")));
        Assert.False(GodotProject.IsInGame(Write("elsewhere/Program.cs")));
    }

    [Fact]
    public void The_games_name_is_its_config_name()
    {
        const string Text = """
            ; Engine configuration file.
            config_version=5

            [dotnet]

            project/assembly_name="Contoso"

            [application]

            config/name="Contoso \"Space\" Game"
            run/main_scene="res://main.tscn"
            """;

        Assert.Equal("Contoso \"Space\" Game", GodotProject.ParseName(Text));
        Assert.Equal("\"res://main.tscn\"", GodotProject.Value(Text, "application", "run/main_scene"));
        Assert.Null(GodotProject.Value(Text, "application", "project/assembly_name")); // another section's key
        Assert.Null(GodotProject.ParseName("config_version=5\n"));
    }

    [Fact]
    public void A_files_res_path_is_its_path_in_the_game()
    {
        Assert.Equal("res://scenes/level 1.tscn", GodotProject.ResPath(P("game"), P("game/scenes/level 1.tscn")));
        Assert.Null(GodotProject.ResPath(P("game"), P("other/main.tscn")));
        Assert.Null(GodotProject.ResPath(P("game"), P("game")));
    }

    [Fact]
    public void A_scripts_scenes_are_those_that_load_it_as_a_script()
    {
        Write("game/project.godot");
        var script = Write("game/Main.cs");
        static string Scene(string script) => $"""
            [gd_scene load_steps=2 format=3 uid="uid://b7x3"]

            [ext_resource type="Script" uid="uid://c1" path="{script}" id="1_main"]

            [node name="Main" type="Node2D"]
            script = ExtResource("1_main")
            """;
        var main = Write("game/main.tscn", Scene("res://Main.cs"));
        var level = Write("game/levels/level.tscn", Scene("res://Main.cs"));
        Write("game/other.tscn", Scene("res://Other.cs"));
        Write("game/.godot/editor/main.tscn", Scene("res://Main.cs")); // the editor's cache
        Write("game/addons/ignored/.gdignore");
        Write("game/addons/ignored/copy.tscn", Scene("res://Main.cs"));
        Write("game/texture.tscn", "[gd_scene format=3]\n\n[node name=\"Root\" type=\"Node\"]\n[ext_resource type=\"Script\" path=\"res://Main.cs\" id=\"1\"]\n"); // after the nodes: not read

        Assert.Equal([level, main], GodotProject.ScenesWithScript(P("game"), script, TestContext.Current.CancellationToken));
        Assert.Empty(GodotProject.ScenesWithScript(P("game"), P("elsewhere/Main.cs"), TestContext.Current.CancellationToken));
    }

    // ------------------------------------------------------------------ companions

    [Fact]
    public void A_files_companions_are_its_uid_and_import_files_in_a_game()
    {
        Write("game/project.godot");
        var script = Write("game/Player.cs");
        var uid = Write("game/Player.cs.uid");
        var icon = Write("game/icon.svg");
        var import = Write("game/icon.svg.import");
        Write("game/Enemy.gd");

        Assert.Equal([uid], GodotCompanions.Of(script));
        Assert.Equal([import], GodotCompanions.Of(icon));
        Assert.Empty(GodotCompanions.Of(P("game/Enemy.gd"))); // none on disk
        Assert.Empty(GodotCompanions.Of(uid)); // a companion has none
        Assert.Empty(GodotCompanions.Of(P("game"))); // a folder's go with it

        // Outside a game, Foo.txt.uid is nobody's.
        var notes = Write("plain/notes.txt");
        Write("plain/notes.txt.uid");
        Assert.Empty(GodotCompanions.Of(notes));

        Assert.True(GodotCompanions.IsCompanionName("Player.cs.uid"));
        Assert.True(GodotCompanions.IsCompanionName("icon.svg.import"));
        Assert.False(GodotCompanions.IsCompanionName(".import"));
        Assert.False(GodotCompanions.IsCompanionName("player.uid"));
    }

    [Fact]
    public void A_move_or_delete_takes_the_companions_once_and_a_rename_renames_them()
    {
        Write("game/project.godot");
        var script = Write("game/Player.cs");
        var uid = Write("game/Player.cs.uid");
        var icon = Write("game/icon.svg");
        var import = Write("game/icon.svg.import");

        Assert.Equal([script, icon, uid, import], GodotCompanions.With([script, icon]));
        Assert.Equal([script, uid], GodotCompanions.With([script, uid])); // asked for already

        Assert.Equal([(uid, P("game/Hero.cs.uid"))], GodotCompanions.Renames(script, P("game/Hero.cs")));
        Write("game/Hero.cs.uid");
        Assert.Empty(GodotCompanions.Renames(script, P("game/Hero.cs"))); // never over another file's
    }

    [Fact]
    public void A_rename_updates_the_res_paths_that_named_the_file_in_scenes_settings_and_code()
    {
        Write("game/project.godot", "config_version=5\n[application]\nrun/main_scene=\"res://scenes/Level.tscn\"\n");
        Write("game/scenes/Main.tscn", "[gd_scene format=3]\n\n[ext_resource type=\"PackedScene\" path=\"res://scenes/Level.tscn\" id=\"1\"]\n[ext_resource type=\"Texture2D\" path=\"res://scenes/Level.tscn.png\" id=\"2\"]\n");
        Write("game/Player.cs", "var level = GD.Load<PackedScene>(\"res://scenes/Level.tscn\");\nvar part = \"res://scenes/Level.tscn::Mesh_1\";\n");
        Write("game/player.gd", "const LEVEL = preload('res://scenes/Level.tscn')\n");
        Write("game/notes.txt", "res://scenes/Level.tscn\n");
        var moved = Write("game/levels/First.tscn", "[gd_scene format=3]\n");

        var edit = GodotPathUpdates.Find([(P("game/scenes/Level.tscn"), moved)], cancellationToken: TestContext.Current.CancellationToken);

        var changed = edit.DocumentChanges.ToDictionary(c => Path.GetFileName(DocumentUris.ToPath(c.TextDocument.Uri)!), c => c.Edits);
        Assert.Equal(["Main.tscn", "Player.cs", "player.gd", "project.godot"], changed.Keys.Order(StringComparer.Ordinal));
        Assert.All(changed.Values.SelectMany(e => e), e => Assert.Equal("res://levels/First.tscn", e.NewText));
        Assert.Single(changed["Main.tscn"]); // not the .png whose name starts the same
        Assert.Equal(2, changed["Player.cs"].Length); // a subresource's path too
        Assert.Equal(new Position(1, 12), changed["Player.cs"][1].Range.Start);
        Assert.Equal(new Position(1, 35), changed["Player.cs"][1].Range.End);
        Assert.Equal(new Position(0, 23), changed["player.gd"][0].Range.Start);
    }

    [Fact]
    public void A_folder_move_updates_every_path_under_it_and_open_documents_are_read_as_edited()
    {
        Write("game/project.godot", "config_version=5\n");
        var player = Write("game/Player.cs", "GD.Load(\"res://art/hero.png\"); GD.Load(\"res://artwork/x.png\");\n");
        Write("game/sprites/hero.png");

        var edit = GodotPathUpdates.Find([(P("game/art"), P("game/sprites"))],
            path => path == player ? "\n// res://art/hero.png\n" : null, TestContext.Current.CancellationToken);

        var change = Assert.Single(edit.DocumentChanges);
        var replaced = Assert.Single(change.Edits);
        Assert.Equal("res://sprites/", replaced.NewText);
        Assert.Equal(new Position(1, 3), replaced.Range.Start);

        // Out of the game, into another one, or a companion: nothing to offer.
        Write("other/project.godot", "config_version=5\n");
        Assert.Empty(GodotPathUpdates.Find([(P("game/hero.png"), Write("other/hero.png"))], cancellationToken: TestContext.Current.CancellationToken).DocumentChanges);
        Assert.Empty(GodotPathUpdates.Find([(P("game/hero.png.import"), Write("game/sprites/hero2.png.import"))], cancellationToken: TestContext.Current.CancellationToken).DocumentChanges);
        Assert.Empty(GodotPathUpdates.Find([(P("loose/a.png"), Write("loose/b.png"))], cancellationToken: TestContext.Current.CancellationToken).DocumentChanges);
    }

    [Fact]
    public void The_folder_view_nests_companions_under_their_file_only_in_a_game()
    {
        var entries = new List<DirectoryEntry>();
        void File(string relative) => entries.Add(new DirectoryEntry(P(relative), false));
        entries.Add(new DirectoryEntry(P("ws/game"), true));
        entries.Add(new DirectoryEntry(P("ws/plain"), true));
        File("ws/game/project.godot");
        File("ws/game/Main.cs");
        File("ws/game/Main.cs.uid");
        File("ws/game/icon.svg");
        File("ws/game/icon.svg.import");
        File("ws/game/orphan.gd.uid");
        File("ws/plain/notes.txt");
        File("ws/plain/notes.txt.uid");
        var solution = new SolutionInfo(P("ws"), SolutionFormats.Folder, [], [], [new("Debug", "Any CPU")], new("Debug", "Any CPU"), true);

        var root = SolutionTree.FolderView(solution, FolderListing.FromTree(P("ws"), entries, truncated: false));

        var game = root.Children.Single(n => n.Name == "game");
        Assert.Equal(["icon.svg", "Main.cs", "orphan.gd.uid", "project.godot"], game.Children.Select(n => n.Name));
        Assert.Equal(["Main.cs.uid"], game.Children.Single(n => n.Name == "Main.cs").Children.Select(n => n.Name));
        Assert.Equal(["icon.svg.import"], game.Children.Single(n => n.Name == "icon.svg").Children.Select(n => n.Name));
        var plain = root.Children.Single(n => n.Name == "plain");
        Assert.Equal(["notes.txt", "notes.txt.uid"], plain.Children.Select(n => n.Name));
    }

    // ------------------------------------------------------------------ finding Godot

    /// <summary>
    /// The OS these tests run on, for the tests that put the temporary folder on a PATH: a Linux PATH splits at <c>:</c>,
    /// so it can't hold <c>C:\Users\…</c> (Windows CI, run 48635425969).
    /// </summary>
    private static readonly PlatformKind s_host = OperatingSystem.IsWindows() ? PlatformKind.Windows : PlatformKind.Linux;

    /// <summary>The name Godot's .NET build is downloaded as, on the OS these tests run on.</summary>
    private static readonly string s_download = OperatingSystem.IsWindows() ? "Godot_v4.7.2-stable_mono_win64.exe" : "Godot_v4.7.2-stable_mono_linux.x86_64";

    /// <summary>A program's name on the OS these tests run on: <c>godot</c>, or <c>godot.exe</c> on Windows.</summary>
    private static string Exe(string relative) => OperatingSystem.IsWindows() ? relative + ".exe" : relative;

    /// <summary>
    /// A locator that sees only <paramref name="environment"/>, with Windows' install places in the temporary folder unless
    /// it names them, so that a Godot installed on the machine isn't found.
    /// </summary>
    private GodotLocator Locator(Dictionary<string, string?> environment, string? setting = null, PlatformKind platform = PlatformKind.Linux, ProcessRunner? run = null) =>
        new(platform, name => environment.TryGetValue(name, out var value) ? value : name is "LOCALAPPDATA" or "ProgramFiles" or "ProgramFiles(x86)" ? P("machine/" + name) : null, () => setting, run);

    /// <summary>A stand-in Godot: an empty file, with a GodotSharp folder beside it for the .NET build.</summary>
    private string FakeGodot(string relative, bool dotnet)
    {
        var path = Write(relative);
        if (dotnet)
        {
            Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "GodotSharp"));
        }

        return path;
    }

    [Fact]
    public void The_setting_then_CODALUS_GODOT_then_GODOT_win_over_the_PATH()
    {
        var setting = FakeGodot(Exe("setting/godot"), dotnet: false);
        var test = FakeGodot(Exe("test/godot"), dotnet: true);
        var engine = FakeGodot(Exe("engine/godot"), dotnet: true);
        FakeGodot(Exe("bin/godot"), dotnet: true);
        var environment = new Dictionary<string, string?> { ["PATH"] = P("bin"), ["CODALUS_GODOT"] = test, ["GODOT"] = engine, ["HOME"] = P("home") };

        Assert.Equal(new GodotInstallation(setting, "setting") { HasDotnet = false }, Locator(environment, setting, s_host).Find());
        Assert.Equal(new GodotInstallation(test, "CODALUS_GODOT") { HasDotnet = true }, Locator(environment, platform: s_host).Find());
        environment.Remove("CODALUS_GODOT");
        Assert.Equal(new GodotInstallation(engine, "GODOT") { HasDotnet = true }, Locator(environment, platform: s_host).Find());
        environment.Remove("GODOT");
        Assert.Equal(new GodotInstallation(P(Exe("bin/godot")), "PATH") { HasDotnet = true }, Locator(environment, platform: s_host).Find());
    }

    [Fact]
    public async Task A_configured_godot_that_isnt_there_is_said_not_passed_over()
    {
        FakeGodot(Exe("bin/godot"), dotnet: true);
        var environment = new Dictionary<string, string?> { ["PATH"] = P("bin"), ["HOME"] = P("home") };
        var locator = Locator(environment, P("gone/godot"), s_host, run: (_, _, _, _) => Task.FromResult((0, "4.7.2.stable.official.test")));

        Assert.Equal(P("gone/godot"), locator.MissingConfigured());
        Assert.Equal(P(Exe("bin/godot")), locator.Find()?.Executable); // what Options' check shows as found
        Assert.Null(await locator.FindAsync(TestContext.Current.CancellationToken)); // a run says the setting is wrong
        Assert.Null(Locator(environment, platform: s_host).MissingConfigured());
        Assert.Equal(Path.Combine(P("home"), "godot"), Locator(environment, platform: s_host, setting: "~" + Path.DirectorySeparatorChar + "godot").MissingConfigured());

        // A path pasted with its quotes.
        var setting = FakeGodot(Exe("setting/godot"), dotnet: false);
        Assert.Equal(setting, Locator(environment, $"\"{setting}\"", s_host).Find()?.Executable);
    }

    [Fact]
    public void On_the_PATH_and_in_install_places_a_dotnet_build_comes_first()
    {
        FakeGodot(Exe("bin/godot"), dotnet: false);
        var mono = FakeGodot($"home/Godot/{Path.GetFileNameWithoutExtension(s_download)}_x86_64/{s_download}", dotnet: true);
        Write($"home/Godot/{Path.GetFileNameWithoutExtension(s_download)}_x86_64.zip");
        var environment = new Dictionary<string, string?> { ["PATH"] = P("bin"), ["HOME"] = P("home") };

        Assert.Equal(new GodotInstallation(mono, "installed") { HasDotnet = true }, Locator(environment, platform: s_host).Find());

        Directory.Delete(Path.GetDirectoryName(mono)!, recursive: true);
        Assert.Equal(new GodotInstallation(P(Exe("bin/godot")), "PATH") { HasDotnet = false }, Locator(environment, platform: s_host).Find());
        Assert.Null(Locator(new Dictionary<string, string?> { ["HOME"] = P("nobody") }, platform: s_host).Find());
    }

    [Fact]
    public void A_downloaded_godot_on_the_PATH_is_found_by_its_name()
    {
        var download = FakeGodot("tools/" + s_download, dotnet: true);
        Write($"tools/{s_download}.zip");
        var environment = new Dictionary<string, string?> { ["PATH"] = P("tools"), ["HOME"] = P("home") };

        Assert.Equal(download, Locator(environment, platform: s_host).Find()?.Executable);
    }

    [Fact]
    public void A_macOS_app_bundle_runs_its_executable_and_its_resources_say_dotnet()
    {
        var executable = Write("Applications/Godot_mono.app/Contents/MacOS/Godot");
        Directory.CreateDirectory(P("Applications/Godot_mono.app/Contents/Resources/GodotSharp"));
        var environment = new Dictionary<string, string?> { ["HOME"] = P("home") };

        Assert.Equal(new GodotInstallation(executable, "setting") { HasDotnet = true }, Locator(environment, P("Applications/Godot_mono.app"), PlatformKind.MacOS).Find());
        Assert.True(GodotLocator.HasDotnet(executable));
        Assert.True(GodotLocator.HasDotnet("/var/lib/flatpak/exports/bin/org.godotengine.GodotSharp"));
        Assert.False(GodotLocator.HasDotnet(Write("standard/godot")));
    }

    [Fact]
    public void The_version_is_godots_first_version_line()
    {
        Assert.Equal("4.7.2.stable.mono.official.ed1daf0bf", GodotLocator.ParseVersion("4.7.2.stable.mono.official.ed1daf0bf\n"));
        Assert.Equal("4.3.stable.official.77dcf97d8", GodotLocator.ParseVersion("WARNING: some warning here\r\n4.3.stable.official.77dcf97d8\r\n"));
        Assert.Null(GodotLocator.ParseVersion("Godot Engine v4.7.2 - https://godotengine.org\n"));
        Assert.Equal(new Version(4, 7, 2), GodotLocator.ReleaseOf("4.7.2.stable.mono.official.ed1daf0bf"));
        Assert.Equal(new Version(4, 3), GodotLocator.ReleaseOf("4.3.stable.official"));
        Assert.Null(GodotLocator.ReleaseOf("stable"));
    }

    [Fact]
    public async Task The_version_is_asked_once_per_executable()
    {
        var godot = FakeGodot("bin/godot", dotnet: true);
        var calls = 0;
        var locator = Locator(new Dictionary<string, string?> { ["CODALUS_GODOT"] = godot }, run: (program, arguments, _, _) =>
        {
            Interlocked.Increment(ref calls);
            Assert.Equal((godot, "--version"), (program, Assert.Single(arguments)));
            return Task.FromResult((0, "4.7.2.stable.mono.official.ed1daf0bf\n"));
        });

        Assert.Equal("4.7.2.stable.mono.official.ed1daf0bf", (await locator.FindAsync(TestContext.Current.CancellationToken))?.Version);
        Assert.Equal("4.7.2.stable.mono.official.ed1daf0bf", await locator.VersionAsync(godot, TestContext.Current.CancellationToken));
        Assert.Equal(1, calls);

        File.SetLastWriteTimeUtc(godot, DateTime.UtcNow.AddMinutes(1)); // another Godot there now
        await locator.VersionAsync(godot, TestContext.Current.CancellationToken);
        Assert.Equal(2, calls);
    }

    // ------------------------------------------------------------------ running a game

    [Fact]
    public void A_game_runs_with_its_path_from_its_folder_and_its_scene_first()
    {
        Write("game/project.godot");
        var plan = GodotLaunch.Plan("/opt/godot/godot", P("game") + Path.DirectorySeparatorChar, P("game/levels/level 1.tscn"));

        Assert.Equal("/opt/godot/godot", plan.FileName);
        Assert.Equal(["--path", P("game"), "res://levels/level 1.tscn"], plan.ArgumentList);
        Assert.Equal(P("game"), plan.WorkingDirectory);
        Assert.Contains("\"res://levels/level 1.tscn\"", plan.Arguments, StringComparison.Ordinal);
        Assert.Equal(["--path", P("game")], GodotLaunch.Plan("godot", P("game")).ArgumentList);
        Assert.Throws<InvalidOperationException>(() => GodotLaunch.Plan("godot", P("game"), P("other/main.tscn")));
    }

    [Fact]
    public void A_Project_profile_adds_its_arguments_and_variables_and_an_Executable_one_wins()
    {
        var profile = new LaunchProfile("Game", "Project", CommandLineArgs: "--verbose --resolution 800x600", EnvironmentVariables: new Dictionary<string, string> { ["GAME_MODE"] = "test" });
        var plan = GodotLaunch.Plan("godot", P("game"), "res://main.tscn", profile);

        Assert.Equal(["--path", P("game"), "res://main.tscn", "--verbose", "--resolution", "800x600"], plan.ArgumentList);
        Assert.Equal("test", plan.Environment["GAME_MODE"]);
        Assert.True(GodotLaunch.Applies(P("game"), null));
        Assert.True(GodotLaunch.Applies(P("game"), profile));
        Assert.False(GodotLaunch.Applies(P("game"), new LaunchProfile("Editor", "Executable", ExecutablePath: "godot")));
        Assert.False(GodotLaunch.Applies(null, null));
    }

    [Fact]
    public async Task A_game_without_its_cache_is_imported_before_its_first_run_and_a_failure_is_noted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "The stand-in Godot is a shell script.");
        Write("game/project.godot");
        Write("game/.godot/mono/temp/bin/Debug/Game.dll"); // the C# build's output: Godot's editor still never opened it
        Write("broken/project.godot");
        var godot = P("godot/godot");
        Directory.CreateDirectory(Path.GetDirectoryName(godot)!);
        Codalus.Tests.StandInScript.Write(godot, """
            #!/bin/sh
            echo "$*" >> "$(dirname "$0")/calls.txt"
            case "$4" in *broken) echo "ERROR: the import broke"; exit 3;; esac
            mkdir -p "$4/.godot/editor"

            """);
        var runs = new RunService(null!, new Output.OutputService(), _ => { });
        var plan = GodotLaunch.Plan(godot, P("game")) with { Notes = ["Godot 4.7.2"] };
        var ct = TestContext.Current.CancellationToken;

        var imported = await runs.ImportGodotGameAsync(plan, P("game"), ct);
        Assert.Equal(["Godot 4.7.2", "Godot imported the game's assets: its editor hadn't opened it yet."], imported.Notes);
        Assert.Equal(plan.ArgumentList, imported.ArgumentList);
        Assert.Same(plan, await runs.ImportGodotGameAsync(plan, P("game"), ct)); // it has its .godot folder now

        var failed = await runs.ImportGodotGameAsync(GodotLaunch.Plan(godot, P("broken")), P("broken"), ct);
        Assert.Contains(failed.Notes, n => n.Contains("exit code 3", StringComparison.Ordinal) && n.Contains("the import broke", StringComparison.Ordinal));
        Assert.Equal([$"--headless --import --path {P("game")}", $"--headless --import --path {P("broken")}"], File.ReadAllLines(P("godot/calls.txt")));
    }
}
