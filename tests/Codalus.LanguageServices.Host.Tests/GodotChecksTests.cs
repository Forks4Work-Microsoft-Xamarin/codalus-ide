using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using Codalus.LanguageServices.Host.Godot;
using Codalus.LanguageServices.Protocol;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using CodeAction = Microsoft.CodeAnalysis.CodeActions.CodeAction;
using Diagnostic = Microsoft.CodeAnalysis.Diagnostic;

namespace Codalus.LanguageServices.Host.Tests;

/// <summary>
/// A Godot game's C# checked against its scenes and <c>project.godot</c> (ADR 0121): res:// paths (GODOT0001), node
/// paths (GODOT0002), the type <c>GetNode&lt;T&gt;</c> asks for (GODOT0003) and input actions (GODOT0004). The games are
/// written to a temp folder and compiled against Godot's own C# API (GodotSharp from nuget.org).
/// </summary>
public sealed class GodotChecksTests : IDisposable
{
    private const string ProjectGodot = """
        ; Engine configuration file.

        config_version=5

        [application]

        config/name="Contoso"
        run/main_scene="res://Main.tscn"

        [autoload]

        Global="*res://Global.tscn"
        Settings="*res://Settings.cs"

        [dotnet]

        project/assembly_name="Contoso"

        [input]

        jump={
        "deadzone": 0.2,
        "events": []
        }
        """;

    private const string GlobalScene = """
        [gd_scene format=3]

        [node name="Global" type="Node"]

        [node name="Music" type="AudioStreamPlayer" parent="."]
        """;

    private const string PlayerScene = """
        [gd_scene load_steps=2 format=3]

        [ext_resource type="Script" path="res://Player.cs" id="1_pl"]

        [node name="Player" type="CharacterBody2D"]
        script = ExtResource("1_pl")
        Aim = NodePath("Sprite")

        [node name="Sprite" type="Sprite2D" parent="."]

        [node name="Hitbox" type="Area2D" parent="."]

        [node name="Shape" type="CollisionShape2D" parent="Hitbox"]

        [node name="Health" type="Label" parent="Hitbox"]
        unique_name_in_owner = true
        """;

    private const string MainScene = """
        [gd_scene load_steps=3 format=3]

        [ext_resource type="Script" path="res://Main.cs" id="1_mn"]
        [ext_resource type="PackedScene" path="res://Player.tscn" id="2_pl"]

        [node name="Main" type="Node2D"]
        script = ExtResource("1_mn")

        [node name="Player" parent="." instance=ExtResource("2_pl")]

        [node name="Spawn" type="Marker2D" parent="."]
        """;

    private const string MainScript = """
        using Godot;

        public partial class Main : Node2D
        {
            public override void _Ready()
            {
                GetNode<Player>("Player").Show();
                GetNode<Marker2D>("Spawn");
                GetNode<Sprite2D>("Player/Sprite");
            }
        }
        """;

    private const string SettingsScript = """
        using Godot;

        public partial class Settings : Node
        {
        }
        """;

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);

    private readonly string _root = Path.Combine(Codalus.Platform.RealPath.Resolve(Path.GetTempPath()), "codalus-godot-" + Guid.NewGuid().ToString("N"));
    private readonly GodotGames _games = new(watch: false);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Godot's C# API, from the GodotSharp package.</summary>
    internal static string GodotSharp { get; } =
        typeof(GodotChecksTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "GodotSharpAssembly").Value!;

    /// <summary>The framework and Godot's C# API, the references a game compiles against.</summary>
    private static readonly MetadataReference[] s_references =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is var name && (name.StartsWith("System.", StringComparison.Ordinal) || name is "netstandard.dll" or "mscorlib.dll"))
            .Select(p => MetadataReference.CreateFromFile(p)),
        MetadataReference.CreateFromFile(GodotSharp),
    ];

    public void Dispose()
    {
        _games.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>The language service's analyzer is made in static initialization, after its descriptors.</summary>
    [Fact]
    public void The_service_analyzer_describes_every_diagnostic()
    {
        Assert.All(GodotAnalyzer.Instance.SupportedDiagnostics, d => Assert.NotNull(d));
        Assert.Equal(["GODOT0001", "GODOT0002", "GODOT0003", "GODOT0004", "GODOT0005", "GODOT0006"], GodotAnalyzer.Instance.SupportedDiagnostics.Select(d => d.Id).Distinct());
    }

    [Fact]
    public async Task Res_paths_name_files_of_the_game()
    {
        WriteGame(("Player.cs", Player("""
            GD.Load<PackedScene>("res://Main.tscn");
            GD.Load<PackedScene>("res://main.tscn");
            GD.Load<Texture2D>("res://art/player.png");
            GD.Load<Texture2D>("res://sprites/player.png");
            GD.Load<Texture2D>("res://nowhere/ghost.png");
            GD.Load<Resource>("res://Player.tscn::RectangleShape2D_1");
            GD.Load<PackedScene>("res://levels/" + "one.tscn");
            GD.Load<PackedScene>($"res://levels/{1}.tscn");
            GD.Load<PackedScene>("res://levels/*.tscn");
            """)), ("sprites/player.png", string.Empty));

        var found = await AnalyzeAsync();
        Assert.Equal(
            [
                "GODOT0001 'res://main.tscn' names 'res://Main.tscn' in another case: Windows and macOS find it, an exported game doesn't.",
                "GODOT0001 'res://art/player.png' names no file of the Godot game.",
                "GODOT0001 'res://nowhere/ghost.png' names no file of the Godot game.",
            ],
            Messages(found));

        // The file of that name elsewhere is the fix's candidate.
        Assert.Equal("res://sprites/player.png", found.Single(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("art/", StringComparison.Ordinal)).Properties[GodotAnalyzer.CandidatesProperty]);
        Assert.Equal("res://Main.tscn", found.Single(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("main.tscn", StringComparison.Ordinal)).Properties[GodotAnalyzer.CandidatesProperty]);
        Assert.False(found.Single(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains("ghost", StringComparison.Ordinal)).Properties.ContainsKey(GodotAnalyzer.CandidatesProperty));
    }

    [Fact]
    public async Task Node_paths_name_nodes_of_the_scenes_the_script_is_in()
    {
        WriteGame(("Player.cs", Player("""
            GetNode<Sprite2D>("Sprite");
            GetNode("Hitbox/Shape");
            GetNode("Hitbox/Shap");
            GetNodeOrNull<Label>("%Health");
            HasNode("%Mana");
            GetNode("..");
            GetNode("../Spawn");
            GetNode(new NodePath("Hitbox/Health"));
            GetNode<Node2D>("Hitbox/Shape:position");
            """)));

        Assert.Equal(
            [
                "GODOT0002 'Hitbox/Shap' names no node in res://Main.tscn, res://Player.tscn.",
                "GODOT0002 '%Mana' names no node in res://Main.tscn, res://Player.tscn.",
            ],
            Messages(await AnalyzeAsync()));
    }

    [Fact]
    public async Task A_path_that_one_scene_has_is_not_reported()
    {
        const string Arena = """
            [gd_scene format=3]

            [ext_resource type="Script" path="res://Enemy.cs" id="1"]

            [node name="Arena" type="Node2D"]

            [node name="Enemy" type="Node2D" parent="."]
            script = ExtResource("1")

            [node name="Gun" type="Node2D" parent="Enemy"]
            """;
        const string Forest = """
            [gd_scene format=3]

            [ext_resource type="Script" path="res://Enemy.cs" id="1"]

            [node name="Forest" type="Node2D"]

            [node name="Enemy" type="Node2D" parent="."]
            script = ExtResource("1")
            """;
        WriteGame(("Arena.tscn", Arena), ("Forest.tscn", Forest), ("Enemy.cs", """
            using Godot;

            public partial class Enemy : Node2D
            {
                public override void _Ready()
                {
                    GetNode("Gun");
                    GetNode("Wings");
                    GetNode("../../Arena");
                }
            }
            """));

        Assert.Equal(["GODOT0002 'Wings' names no node in res://Arena.tscn, res://Forest.tscn."], Messages(await AnalyzeAsync()));
    }

    [Fact]
    public async Task Absolute_paths_start_at_autoloads_and_scene_roots()
    {
        WriteGame(("Player.cs", Player("""
            GetNode<AudioStreamPlayer>("/root/Global/Music");
            GetNode("/root/Global/Radio");
            GetNode("/root/Settings/Anything");
            GetNode("/root/Main/Spawn");
            GetNode("/root/Nobody/Here");
            GetTree().Root.GetNode<AudioStreamPlayer>("Global/Music");
            GetTree().Root.GetNode("Global/Drums");
            GetNode<Node2D>("Hitbox").GetNode("Anything/At/All");
            GetNode<Node2D>("Hitbox").GetNode("/root/Global/Radio");
            """)));

        Assert.Equal(
            [
                "GODOT0002 '/root/Global/Radio' names no node in res://Global.tscn.",
                "GODOT0002 '/root/Nobody/Here' names no node: 'Nobody' is neither an autoload nor the root of a scene.",
                "GODOT0002 'Global/Drums' names no node in res://Global.tscn.",
                "GODOT0002 '/root/Global/Radio' names no node in res://Global.tscn.",
            ],
            Messages(await AnalyzeAsync()));
    }

    [Fact]
    public async Task GetNode_asks_for_a_type_the_node_has()
    {
        WriteGame(("Player.cs", Player("""
            GetNode<Sprite2D>("Hitbox/Shape");
            GetNode<Node2D>("Hitbox/Shape");
            GetNode<CollisionShape2D>("Hitbox/Shape");
            GetNode<GodotObject>("Hitbox/Shape");
            GetNode<Main>("/root/Main");
            GetNode<Player>("/root/Main");
            GetNode<Node>("/root/Settings");
            Shape<CollisionShape2D>();
            """, extra: """
            private T Shape<T>() where T : Node => GetNode<T>("Hitbox/Shape");
            """)));

        Assert.Equal(
            [
                "GODOT0003 The node at 'Hitbox/Shape' is a CollisionShape2D in res://Main.tscn, res://Player.tscn, not a Sprite2D.",
                "GODOT0003 The node at '/root/Main' is a Main in res://Main.tscn, not a Player.",
            ],
            Messages(await AnalyzeAsync()));
    }

    [Fact]
    public async Task An_exported_node_path_is_checked_where_the_scene_leaves_it_as_it_is()
    {
        WriteGame(("Player.cs", Player(string.Empty, extra: """
            [Export] public NodePath Target { get; set; } = "Sprite";
            [Export] public NodePath Missing { get; set; } = "Hitbox/Nowhere";
            [Export] public NodePath Aim { get; set; } = "Nowhere";
            [Export] private NodePath _field = new("Wings");
            public NodePath NotExported { get; set; } = "Nowhere";
            """)));

        Assert.Equal(
            [
                "GODOT0002 'Hitbox/Nowhere' names no node in res://Main.tscn, res://Player.tscn.",
                "GODOT0002 'Wings' names no node in res://Main.tscn, res://Player.tscn.",
            ],
            Messages(await AnalyzeAsync()));
    }

    [Fact]
    public async Task Input_actions_are_declared_built_in_or_added_by_the_file()
    {
        WriteGame(("Player.cs", Player("""
            Input.IsActionPressed("jump");
            Input.IsActionJustPressed("ui_accept");
            Input.GetVector("ui_left", "ui_right", "move_up", "ui_down");
            Input.IsActionPressed("dash");
            InputMap.HasAction("dash");
            InputMap.AddAction("fly");
            Input.IsActionPressed("fly");
            Input.IsKeyPressed(Key.Space);
            """)));

        Assert.Equal(
            [
                "GODOT0004 The input action 'move_up' isn't declared in project.godot.",
                "GODOT0004 The input action 'dash' isn't declared in project.godot.",
                "GODOT0004 The input action 'dash' isn't declared in project.godot.",
            ],
            Messages(await AnalyzeAsync()));
    }

    [Fact]
    public async Task The_Godot_SDK_names_the_game_folder()
    {
        // A file the C# project takes from outside the game (shared code): only GodotProjectDir finds the game.
        WriteGame();
        var shared = Path.Combine(Path.GetDirectoryName(_root)!, Path.GetFileName(_root) + "-shared");
        var code = Path.Combine(shared, "Sounds.cs");
        try
        {
            Directory.CreateDirectory(shared);
            File.WriteAllText(code, """
                using Godot;

                public static class Sounds
                {
                    public static AudioStream Jump(Node any) => any.GetNode<AudioStreamPlayer>("/root/Global/Radio").Stream ?? GD.Load<AudioStream>("res://sounds/jump.wav");

                    public static bool Dashing() => Input.IsActionPressed("dash");
                }
                """);
            Assert.Empty(await AnalyzeAsync(null, [code]));
            Assert.Empty(await AnalyzeAsync(shared, [code])); // not a game: no project.godot
            Assert.Equal(
                [
                    "GODOT0002 '/root/Global/Radio' names no node in res://Global.tscn.",
                    "GODOT0001 'res://sounds/jump.wav' names no file of the Godot game.",
                    "GODOT0004 The input action 'dash' isn't declared in project.godot.",
                ],
                Messages(await AnalyzeAsync(_root + Path.DirectorySeparatorChar, [code])));
        }
        finally
        {
            Directory.Delete(shared, recursive: true);
        }
    }

    [Fact]
    public async Task A_project_without_Godot_is_not_checked()
    {
        WriteGame(("Player.cs", """
            public class Player
            {
                public void Load() => System.Console.WriteLine("res://nowhere.png");
            }
            """));
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(_root, "Player.cs")), path: Path.Combine(_root, "Player.cs"), cancellationToken: Ct);
        var compilation = CSharpCompilation.Create("Plain", [tree], s_references.SkipLast(1), new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(await compilation.WithAnalyzers([new GodotAnalyzer(_games)]).GetAnalyzerDiagnosticsAsync(Ct));
    }

    [Fact]
    public async Task The_fix_changes_a_path_to_the_file_of_that_name()
    {
        WriteGame(("Player.cs", Player("""
            GD.Load<Texture2D>("res://art/player.png");
            GD.Load<PackedScene>("res://main.tscn");
            """)), ("sprites/player.png", string.Empty), ("old/player.png", string.Empty));

        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "Contoso", "Contoso", LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary), metadataReferences: s_references));
        var path = Path.Combine(_root, "Player.cs");
        var document = workspace.AddDocument(DocumentInfo.Create(DocumentId.CreateNewId(project.Id), "Player.cs",
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(File.ReadAllText(path)), VersionStamp.Create())), filePath: path));
        var compilation = (await document.Project.GetCompilationAsync(Ct))!;
        var found = await compilation.WithAnalyzers([new GodotAnalyzer(_games)]).GetAnalyzerDiagnosticsAsync(Ct);

        async Task<List<(string Title, string Text)>> FixesAsync(string written)
        {
            var diagnostic = found.Single(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).StartsWith($"'{written}'", StringComparison.Ordinal));
            var actions = new List<CodeAction>();
            await GodotCodeFixes.Instance.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), Ct));
            var fixes = new List<(string, string)>();
            foreach (var action in actions)
            {
                var changed = (await action.GetOperationsAsync(Ct)).OfType<ApplyChangesOperation>().Single().ChangedSolution;
                fixes.Add((action.Title, (await changed.GetDocument(document.Id)!.GetTextAsync(Ct)).ToString()));
            }

            return fixes;
        }

        var fixes = await FixesAsync("res://art/player.png");
        Assert.Equal(["Change to res://old/player.png", "Change to res://sprites/player.png"], fixes.Select(f => f.Title));
        Assert.Contains("GD.Load<Texture2D>(\"res://old/player.png\");", fixes[0].Text, StringComparison.Ordinal);

        var cased = Assert.Single(await FixesAsync("res://main.tscn"));
        Assert.Equal("Change to res://Main.tscn", cased.Title);
        Assert.Contains("GD.Load<PackedScene>(\"res://Main.tscn\");", cased.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scene_changed_on_disk_is_read_again()
    {
        WriteGame(("Player.cs", Player("""GetNode("Hitbox/Shield");""")), ("notes.txt", "todo"));
        Assert.Single(await AnalyzeAsync());

        var changed = new List<string>();
        _games.Changed += changed.Add;

        // Nothing the index holds changed (a file that was there is edited): no new checks.
        var notes = Path.Combine(_root, "notes.txt");
        File.WriteAllText(notes, "done");
        _games.Refresh(_root, [notes]);
        Assert.Empty(changed);

        var scene = Path.Combine(_root, "Player.tscn");
        File.AppendAllText(scene, "\n[node name=\"Shield\" type=\"Node2D\" parent=\"Hitbox\"]\n");
        _games.Refresh(_root, [scene]);
        Assert.Equal([_root], changed);
        Assert.Empty(await AnalyzeAsync());
    }

    [Fact]
    public async Task The_game_folder_is_watched()
    {
        WriteGame(("Player.cs", Player("""GetNode("Hitbox/Shield");""")));
        using var games = new GodotGames();
        Assert.NotNull(games.Project(_root));
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        games.Changed += root => changed.TrySetResult(root);

        // The editor's own cache isn't the game's.
        Directory.CreateDirectory(Path.Combine(_root, ".godot"));
        File.WriteAllText(Path.Combine(_root, ".godot", "uid_cache.bin"), "x");

        File.AppendAllText(Path.Combine(_root, "Player.tscn"), "\n[node name=\"Shield\" type=\"Node2D\" parent=\"Hitbox\"]\n");
        Assert.Equal(_root, await changed.Task.WaitAsync(s_timeout, Ct));
        Assert.NotNull(games.Project(_root)!.SceneTree("res://Player.tscn").Root!.Resolve(Codalus.Godot.GodotNodePath.Parse("Hitbox/Shield")).Node);
    }

    [Fact]
    public async Task Signal_names_are_signals_of_the_object()
    {
        WriteGame(("Player.cs", Player("""
            var done = Callable.From(() => { });
            EmitSignal("Hit", 1);
            EmitSignal("Hti", 1);
            Connect("ready", done);
            Connect("tree_exited", done);
            Connect("Ready", done);
            IsConnected("velocity_changed", done);
            EmitSignal(SignalName.Ready);
            AddUserSignal("dash");
            EmitSignal("dash");
            EmitSignal("Spawned");
            GetNode<Sprite2D>("Sprite").Connect("anything", done);
            GetNode<Player>("/root/Main/Player").Disconnect("Hut", done);
            _ = ToSignal(this, "hit");
            _ = ToSignal(this, "landed");
            """, extra: """
            [Signal] public delegate void HitEventHandler(int damage);
            """)), ("Boss.cs", """
            using Godot;

            public partial class Boss : Player
            {
                [Signal] public delegate void SpawnedEventHandler();
            }
            """));

        var found = await AnalyzeAsync();
        Assert.Equal(
            [
                "GODOT0005 Player has no signal 'Hti'.",
                "GODOT0005 Player has no signal 'velocity_changed'.",
                "GODOT0005 Player has no signal 'Hut'.",
                "GODOT0005 Player has no signal 'landed'.",
            ],
            Messages(found));
        Assert.Equal("Hit", found[0].Properties[GodotAnalyzer.CandidatesProperty]);
        Assert.Equal("Hit", found[2].Properties[GodotAnalyzer.CandidatesProperty]);
    }

    [Fact]
    public async Task A_scenes_connections_name_methods_of_the_script()
    {
        WriteGame(("Player.tscn", PlayerScene + """

            [connection signal="body_entered" from="Hitbox" to="." method="OnHitboxBodyEntered"]
            [connection signal="Hit" from="." to="." method="OnHit"]
            [connection signal="ready" from="Sprite" to="." method="_on_sprite_ready"]
            [connection signal="body_exited" from="Hitbox" to="Sprite" method="Anything"]
            """), ("Player.cs", Player(string.Empty, extra: """
            [Signal] public delegate void HitEventHandler(int damage);

            private void OnHit(int damage) { }
            """)));

        var found = await AnalyzeAsync();
        Assert.Equal(
            [
                "GODOT0006 res://Player.tscn connects 'body_entered' of Hitbox to 'OnHitboxBodyEntered', which Player doesn't have.",
                "GODOT0006 res://Player.tscn connects 'ready' of Sprite to '_on_sprite_ready', which Player doesn't have.",
            ],
            Messages(found));
        Assert.Equal("Node2D body", found[0].Properties[GodotAnalyzer.ParametersProperty]);
        Assert.Equal(string.Empty, found[1].Properties[GodotAnalyzer.ParametersProperty]);
    }

    [Fact]
    public async Task The_fixes_change_a_signal_name_and_generate_a_connected_method()
    {
        WriteGame(("Player.tscn", PlayerScene + """

            [connection signal="body_entered" from="Hitbox" to="." method="OnHitboxBodyEntered"]
            """), ("Player.cs", Player("""EmitSignal("Hti", 1);""", extra: """
            [Signal] public delegate void HitEventHandler(int damage);
            """)));

        var fixes = await FixesAsync("Player.cs");
        // In the file's order: the class's name (GODOT0006), then the call in _Ready (GODOT0005).
        Assert.Equal(["Generate method 'OnHitboxBodyEntered'", "Change to Hit"], fixes.Select(f => f.Title));
        Assert.Contains("private void OnHitboxBodyEntered(Node2D body)", fixes[0].Text, StringComparison.Ordinal);
        Assert.EndsWith("    }\n}\n", fixes[0].Text.ReplaceLineEndings("\n").TrimEnd() + "\n", StringComparison.Ordinal);
        Assert.Contains("EmitSignal(\"Hit\", 1);", fixes[1].Text, StringComparison.Ordinal);
    }

    /// <summary>The engine's signal names, read back from GodotSharp's <c>SignalName</c> fields, are its documented ones.</summary>
    [Fact]
    public void Engine_signal_names_are_read_back_from_their_fields()
    {
        var docs = System.Xml.Linq.XDocument.Load(Path.ChangeExtension(GodotSharp, ".xml"));
        var signals = docs.Descendants("member")
            .Select(m => (Name: (string)m.Attribute("name")!, Summary: m.Element("summary")?.Value ?? string.Empty))
            .Where(m => m.Name.StartsWith("F:Godot.", StringComparison.Ordinal) && m.Name.Contains(".SignalName.", StringComparison.Ordinal))
            .Select(m => (Field: m.Name[(m.Name.LastIndexOf('.') + 1)..], Signal: System.Text.RegularExpressions.Regex.Match(m.Summary, "'([^']+)' signal").Groups[1].Value))
            .Where(m => m.Signal.Length > 0)
            .Distinct()
            .ToList();
        Assert.True(signals.Count > 300, $"{signals.Count} signals in GodotSharp's docs");

        // Compared without case and underscores (as GODOT0005 compares), every one; exactly, all but a couple of irregular names.
        Assert.All(signals, s => Assert.Equal(s.Signal.Replace("_", string.Empty, StringComparison.Ordinal), GodotSignals.SnakeCase(s.Field).Replace("_", string.Empty, StringComparison.Ordinal)));
        Assert.True(signals.Count(s => GodotSignals.SnakeCase(s.Field) != s.Signal) <= 3, string.Join(", ", signals.Where(s => GodotSignals.SnakeCase(s.Field) != s.Signal)));
    }

    /// <summary>Godot's own demo, "Dodge the Creeps with C#": its C# is right, so nothing is reported; a node renamed in a scene is.</summary>
    [Fact]
    public async Task A_real_game_has_no_false_alarms()
    {
        var demo = Path.Combine(RepoPaths.Root, "tests", "Codalus.Godot.Tests", "Fixtures", "DodgeTheCreeps");
        Directory.CreateDirectory(_root);
        foreach (var file in Directory.EnumerateFiles(demo))
        {
            File.Copy(file, Path.Combine(_root, Path.GetFileName(file)));
        }

        var scripts = Directory.GetFiles(_root, "*.cs");
        Assert.Equal(4, scripts.Length);
        Assert.Empty(Messages(await AnalyzeAsync(null, scripts)));

        var hud = Path.Combine(_root, "HUD.tscn");
        File.WriteAllText(hud, File.ReadAllText(hud).Replace("name=\"ScoreLabel\"", "name=\"Score\"", StringComparison.Ordinal));
        _games.Refresh(_root, [hud]);
        Assert.Equal(["GODOT0002 'ScoreLabel' names no node in res://HUD.tscn, res://Main.tscn."], Messages(await AnalyzeAsync(null, scripts)));
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Player.cs: <paramref name="ready"/> in <c>_Ready</c>, <paramref name="extra"/> among its members.</summary>
    [Fact]
    public async Task Strings_complete_the_games_files_nodes_and_input_actions()
    {
        WriteGame(("Player.cs", Player("""
            GD.Load<PackedScene>("res://|");
            GD.Load<Texture2D>("|");
            var name = "res://sp|";
            GetNode<Node>("|");
            Input.IsActionPressed("|");
            InputMap.AddAction("|");
            var plain = "|";
            var scene = "res://Main.tscn::Node_1";
            """)), ("sprites/player.png", string.Empty), ("sprites/player.png.import", string.Empty));

        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "Contoso", "Contoso", LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary), metadataReferences: s_references));
        var path = Path.Combine(_root, "Player.cs");
        var written = File.ReadAllText(path);
        var carets = new List<int>();
        for (var at = written.IndexOf('|', StringComparison.Ordinal); at >= 0; at = written.IndexOf('|', at, StringComparison.Ordinal))
        {
            carets.Add(at);
            written = written.Remove(at, 1);
        }

        var document = workspace.AddDocument(DocumentInfo.Create(DocumentId.CreateNewId(project.Id), "Player.cs",
            loader: TextLoader.From(TextAndVersion.Create(SourceText.From(written), VersionStamp.Create())), filePath: path));

        async Task<string[]?> LabelsAsync(int caret) =>
            (await GodotCompletion.CompleteAsync(document, carets[caret], _games, Ct))?.Items.OrderBy(i => i.SortText, StringComparer.Ordinal).Select(i => i.Label).ToArray();

        // GD.Load<PackedScene>: the scenes; the edit replaces the whole string and nothing typed commits it.
        Assert.Equal(["res://Global.tscn", "res://Main.tscn", "res://Player.tscn"], (await LabelsAsync(0))!);
        var scenes = (await GodotCompletion.CompleteAsync(document, carets[0], _games, Ct))!;
        Assert.True(scenes.InCommentOrString);
        Assert.All(scenes.Items, i => Assert.Empty(i.CommitCharacters!));
        Assert.Equal(carets[0] - "res://".Length, Positions.ToOffset(await document.GetTextAsync(Ct), scenes.Items[0].TextEdit!.Range.Start));

        // Any other load: every file and the folders, without Godot's .import files.
        var loads = await LabelsAsync(1);
        Assert.Equal("res://sprites/", loads![0]);
        Assert.Contains("res://sprites/player.png", loads);
        Assert.Contains("res://project.godot", loads);
        Assert.DoesNotContain("res://sprites/player.png.import", loads);
        Assert.Contains("res://sprites/player.png", (await LabelsAsync(2))!);

        // GetNode on the object itself: the nodes under the Player node, unique names first.
        Assert.Equal(["%Health", "Hitbox", "Hitbox/Health", "Hitbox/Shape", "Sprite"], (await LabelsAsync(3))!);

        // Go to Definition on a path: its file; on a path to no file, or a string that isn't a path, nothing.
        var main = Assert.Single((await GodotCompletion.DefinitionAsync(document, written.IndexOf("Main.tscn::", StringComparison.Ordinal), _games, Ct))!);
        Assert.Equal(Codalus.LanguageServices.Protocol.DocumentUris.FromPath(Path.Combine(_root, "Main.tscn")), main.Uri);
        Assert.Null(await GodotCompletion.DefinitionAsync(document, carets[2], _games, Ct)); // res://sp names no file
        Assert.Null(await GodotCompletion.DefinitionAsync(document, carets[6], _games, Ct));

        // Input actions: the game's, then Godot's built-in ones; AddAction makes a new one, and a plain string has none.
        var actions = await LabelsAsync(4);
        Assert.Equal("jump", actions![0]);
        Assert.Contains("ui_accept", actions);
        Assert.Null(await LabelsAsync(5));
        Assert.Null(await LabelsAsync(6));
    }

    private static string Player(string ready, string extra = "") => $$"""
        using Godot;

        public partial class Player : CharacterBody2D
        {
        {{Indent(extra, 4)}}

            public override void _Ready()
            {
        {{Indent(ready, 8)}}
            }
        }
        """;

    private static string Indent(string text, int spaces) => string.Join('\n', text.Split('\n').Select(l => l.Length == 0 ? l : new string(' ', spaces) + l));

    /// <summary>The game (project.godot, the autoload and two scenes, Main.cs and Settings.cs) with <paramref name="files"/> added or replaced.</summary>
    private void WriteGame(params (string Path, string Text)[] files)
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["project.godot"] = ProjectGodot,
            ["Global.tscn"] = GlobalScene,
            ["Player.tscn"] = PlayerScene,
            ["Main.tscn"] = MainScene,
            ["Main.cs"] = MainScript,
            ["Settings.cs"] = SettingsScript,
            ["Player.cs"] = Player(string.Empty),
        };
        foreach (var (path, text) in files)
        {
            all[path] = text;
        }

        foreach (var (path, text) in all)
        {
            var full = Path.Combine(_root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text.ReplaceLineEndings("\n"));
        }
    }

    private Task<ImmutableArray<Diagnostic>> AnalyzeAsync() => AnalyzeAsync(null, Directory.GetFiles(_root, "*.cs"));

    /// <summary>The game's C# compiled, and the Godot checks' diagnostics in it, in the order they are in each file.</summary>
    private async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string? godotProjectDir, IEnumerable<string> files)
    {
        var trees = files.Order(StringComparer.Ordinal).Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), path: f, cancellationToken: Ct)).ToList();
        var compilation = CSharpCompilation.Create("Contoso", trees, s_references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var options = new AnalyzerOptions([], new BuildProperties(godotProjectDir is null ? [] : new() { ["build_property.GodotProjectDir"] = godotProjectDir }));
        var found = await compilation.WithAnalyzers([new GodotAnalyzer(_games)], options).GetAnalyzerDiagnosticsAsync(Ct);
        return [.. found.OrderBy(d => d.Location.SourceTree?.FilePath, StringComparer.Ordinal).ThenBy(d => d.Location.SourceSpan.Start)];
    }

    /// <summary>Every Godot fix offered for <paramref name="file"/>'s diagnostics, with the file's text after each.</summary>
    private async Task<List<(string Title, string Text)>> FixesAsync(string file)
    {
        using var workspace = new AdhocWorkspace();
        var project = workspace.AddProject(ProjectInfo.Create(ProjectId.CreateNewId(), VersionStamp.Create(), "Contoso", "Contoso", LanguageNames.CSharp,
            compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary), metadataReferences: s_references));
        DocumentId? id = null;
        foreach (var path in Directory.GetFiles(_root, "*.cs").Order(StringComparer.Ordinal))
        {
            var added = workspace.AddDocument(DocumentInfo.Create(DocumentId.CreateNewId(project.Id), Path.GetFileName(path),
                loader: TextLoader.From(TextAndVersion.Create(SourceText.From(File.ReadAllText(path)), VersionStamp.Create())), filePath: path));
            if (Path.GetFileName(path) == file)
            {
                id = added.Id;
            }
        }

        var document = workspace.CurrentSolution.GetDocument(id!)!;
        var compilation = (await document.Project.GetCompilationAsync(Ct))!;
        var found = await compilation.WithAnalyzers([new GodotAnalyzer(_games)]).GetAnalyzerDiagnosticsAsync(Ct);
        var fixes = new List<(string, string)>();
        foreach (var diagnostic in found.Where(d => d.Location.SourceTree?.FilePath == document.FilePath).OrderBy(d => d.Location.SourceSpan.Start))
        {
            var actions = new List<CodeAction>();
            await GodotCodeFixes.Instance.RegisterCodeFixesAsync(new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), Ct));
            foreach (var action in actions)
            {
                var changed = (await action.GetOperationsAsync(Ct)).OfType<ApplyChangesOperation>().Single().ChangedSolution;
                var text = await Microsoft.CodeAnalysis.Formatting.Formatter.FormatAsync(changed.GetDocument(document.Id)!, Microsoft.CodeAnalysis.Formatting.Formatter.Annotation, cancellationToken: Ct);
                fixes.Add((action.Title, (await text.GetTextAsync(Ct)).ToString()));
            }
        }

        return fixes;
    }

    private static string[] Messages(IEnumerable<Diagnostic> found) =>
        [.. found.Select(d => $"{d.Id} {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}")];

    /// <summary>The build's properties, as the Godot .NET SDK passes them to analyzers.</summary>
    private sealed class BuildProperties(Dictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        private readonly Options _options = new(values);

        public override AnalyzerConfigOptions GlobalOptions => _options;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => Options.Empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => Options.Empty;

        private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
        {
            public static Options Empty { get; } = new([]);

            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
        }
    }
}

/// <summary>
/// The Godot checks in the language service: an open C# file of a game gets them, and they come again when a scene
/// changes (<see cref="GodotChecks"/>), with no edit of the file.
/// </summary>
public sealed class GodotChecksServiceTests : IDisposable
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(60);

    private readonly string _root = Path.Combine(Codalus.Platform.RealPath.Resolve(Path.GetTempPath()), "codalus-godot-service-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentDictionary<string, PublishDiagnosticsParams> _published = new(StringComparer.Ordinal);
    private readonly List<string> _log = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task An_open_file_is_checked_again_when_its_scene_changes()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, "project.godot"), "config_version=5\n\n[application]\n\nconfig/name=\"Contoso\"\n");
        var scene = Path.Combine(_root, "Player.tscn");
        File.WriteAllText(scene, """
            [gd_scene format=3]

            [ext_resource type="Script" path="res://Player.cs" id="1"]

            [node name="Player" type="Node2D"]
            script = ExtResource("1")

            """.ReplaceLineEndings("\n"));
        const string Code = """
            using Godot;

            public partial class Player : Node2D
            {
                public override void _Ready() => GetNode<Sprite2D>("Sprite").Show();
            }
            """;
        var path = Path.Combine(_root, "Player.cs");
        File.WriteAllText(path, Code);

        var framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is "System.Private.CoreLib.dll" or "System.Runtime.dll");
        var godot = GodotChecksTests.GodotSharp;
        var output = Path.Combine(_root, ".godot", "mono", "temp", "obj", "Contoso.dll");
        var data = new ProjectData(Path.Combine(_root, "Contoso.csproj"), "Contoso", "C#", "net8.0",
            ["/target:library", $"/out:{output}", .. framework.Select(p => $"/reference:{p}"), $"/reference:{godot}", "Player.cs"], output, null);

        using var workspace = new WorkspaceManager();
        workspace.UpdateProjects([data]);
        void Log(string line)
        {
            lock (_log)
            {
                _log.Add(line);
            }
        }

        using var diagnostics = new DiagnosticsService(workspace, new AnalysisSolution(workspace, Log), p =>
        {
            _published[p.Uri] = p;
            return Task.CompletedTask;
        }, Log);
        using var checks = new GodotChecks(workspace, diagnostics, GodotGames.Shared);

        workspace.Open(path, Code, 1);
        diagnostics.DocumentOpened(path);
        var missing = await PublishedAsync(path, p => p.Diagnostics.Any(d => d.Code == GodotAnalyzer.MissingNodeId));
        Assert.Equal("'Sprite' names no node in res://Player.tscn.", missing.Diagnostics.Single(d => d.Code == GodotAnalyzer.MissingNodeId).Message);

        // The node added in the scene (as Godot's editor saves it): the file's checks come again, with no edit of it.
        File.AppendAllText(scene, "[node name=\"Sprite\" type=\"Sprite2D\" parent=\".\"]\n");
        GodotGames.Shared.Refresh(_root, [scene]);
        await PublishedAsync(path, p => p.Version == 1 && p.Diagnostics.All(d => !d.Code!.StartsWith("GODOT", StringComparison.Ordinal)));

        // A node of another type: GODOT0003.
        File.WriteAllText(scene, File.ReadAllText(scene).Replace("type=\"Sprite2D\"", "type=\"Label\"", StringComparison.Ordinal));
        GodotGames.Shared.Refresh(_root, [scene]);
        var type = await PublishedAsync(path, p => p.Diagnostics.Any(d => d.Code == GodotAnalyzer.NodeTypeId));
        Assert.Equal("The node at 'Sprite' is a Label in res://Player.tscn, not a Sprite2D.", type.Diagnostics.Single(d => d.Code == GodotAnalyzer.NodeTypeId).Message);
    }

    private async Task<PublishDiagnosticsParams> PublishedAsync(string path, Func<PublishDiagnosticsParams, bool> condition)
    {
        var uri = DocumentUris.FromPath(path);
        var deadline = DateTime.UtcNow + s_timeout;
        while (!(_published.TryGetValue(uri, out var published) && condition(published)))
        {
            Assert.True(DateTime.UtcNow < deadline, $"Not published for {path}: {(_published.TryGetValue(uri, out var last) ? string.Join("; ", last.Diagnostics.Select(d => $"{d.Code} {d.Message}")) : "nothing")}. Log:\n{string.Join('\n', _log)}");
            await Task.Delay(50, Ct);
        }

        return _published[uri];
    }
}
