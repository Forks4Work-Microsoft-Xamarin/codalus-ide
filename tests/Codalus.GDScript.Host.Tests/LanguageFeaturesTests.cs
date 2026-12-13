using Codalus.LanguageServices.Protocol;
using Codalus.Rpc;
using LspCompletionContext = Codalus.LanguageServices.Protocol.CompletionContext;
using SymbolKind = Codalus.LanguageServices.Protocol.SymbolKind;
using static Codalus.GDScript.Host.Tests.HostSession;

namespace Codalus.GDScript.Host.Tests;

/// <summary>The GDScript host over LSP (ADR 0121), on the fixture project: every feature it offers.</summary>
public sealed class LanguageFeaturesTests
{
    [Fact]
    public async Task Diagnostics_are_the_parsers_errors_and_warnings_with_warning_ignore_and_project_settings()
    {
        await using var session = await StartAsync();

        // A syntax error, positioned, in English.
        var broken = await session.OpenAsync("scripts/broken.gd", "extends Node\n\nfunc f(:\n\tpass\n");
        var errors = await session.DiagnosticsAsync(broken, d => d.Length > 0);
        Assert.Contains(errors, d => d.Severity == DiagnosticSeverity.Error && d.Range.Start.Line == 2 && d.Source == "GDScript");

        // A warning, with Godot's name for it, faded as unnecessary.
        var text = "extends Node\n\n\nfunc f() -> void:\n\treturn\n\tprint(1)\n";
        var unreachable = await session.OpenAsync("scripts/unreachable.gd", text);
        var warning = Assert.Single(await session.DiagnosticsAsync(unreachable, d => d.Length > 0));
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Equal("UNREACHABLE_CODE", warning.Code);
        Assert.Equal(5, warning.Range.Start.Line);
        Assert.Contains(DiagnosticTag.Unnecessary, warning.Tags ?? []);

        // @warning_ignore on the statement silences it (on a function it covers only the declaration, as in Godot 4.3+).
        var ignored = await session.OpenAsync("scripts/ignored.gd", "extends Node\n\n\nfunc f() -> void:\n\treturn\n\t@warning_ignore(\"unreachable_code\")\n\tprint(1)\n");
        Assert.Empty(await session.DiagnosticsAsync(ignored, _ => true));

        // project.godot's level: standalone expressions are off in the fixture.
        var standalone = await session.OpenAsync("scripts/standalone.gd", "extends Node\n\n\nfunc f() -> void:\n\t1 + 1\n");
        Assert.Empty(await session.DiagnosticsAsync(standalone, _ => true));

        // Godot's messages stay English in every language.
        await session.ConfigureAsync("de");
        var again = await session.OpenAsync("scripts/unreachable2.gd", text);
        Assert.Contains("unreachable", Assert.Single(await session.DiagnosticsAsync(again, d => d.Length > 0)).Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Diagnostics_include_the_analyzers_type_checks_across_scripts()
    {
        await using var session = await StartAsync();

        // Player's health is an int (another script, by class_name); Game is an autoload; the engine's API is typed.
        var text = "extends Node\n\n\nfunc f(player: Player) -> void:\n\tvar label: String = player.health\n\tGame.score += 1\n\tplayer.velocity = 3\n\tvar unused := 1\n";
        var uri = await session.OpenAsync("scripts/checks.gd", text);
        var diagnostics = await session.DiagnosticsAsync(uri, d => d.Length >= 3);

        var assignment = Assert.Single(diagnostics, d => d.Range.Start.Line == 4 && d.Severity == DiagnosticSeverity.Error);
        Assert.Equal("Cannot assign a value of type int to variable \"label\" with specified type String.", assignment.Message);
        Assert.Equal(
            ["Cannot assign a value of type \"int\" as \"Vector2\".", "Value of type \"int\" cannot be assigned to a variable of type \"Vector2\"."],
            diagnostics.Where(d => d.Range.Start.Line == 6).Select(d => d.Message)); // both, as Godot reports them
        var unused = Assert.Single(diagnostics, d => d.Range.Start.Line == 7);
        Assert.Equal("UNUSED_VARIABLE", unused.Code);
        Assert.DoesNotContain(diagnostics, d => d.Range.Start.Line == 5); // the autoload's member is known
    }

    [Fact]
    public async Task A_script_outside_any_project_is_still_checked()
    {
        await using var session = await StartAsync(fixture: false);
        var uri = await session.OpenAsync("loose.gd", "extends Node\nvar x = \n");
        Assert.Contains(await session.DiagnosticsAsync(uri, d => d.Length > 0), d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task Completion_offers_names_in_scope_members_and_the_projects_globals()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var player = await File.ReadAllTextAsync(session.PathOf("scripts/player.gd"), ct);

        // A name in a function: locals, the class's and its bases' members, class_names, autoloads, the engine's, keywords.
        var text = player.Replace("\tmove_and_slide()\n", "\tvar speed := 2.0\n\tsp\n\tmove_and_slide()\n", StringComparison.Ordinal);
        var uri = await session.OpenAsync("scripts/player.gd", text);
        var names = await session.Client.CompletionAsync(uri, After(text, "\tsp"), null, ct);
        Assert.Equal(At(text, "\tsp", 1), names.ItemDefaults!.EditRange!.Start);
        foreach (var expected in new[] { "speed", "delta", "health", "take_damage", "died", "SPEED", "State", "Inventory", "velocity", "move_and_slide", "Player", "BaseEnemy", "Game", "Input", "Vector2", "print", "PI", "while", "KEY_SPACE" })
        {
            Assert.Contains(names.Items, i => i.Label == expected);
        }

        Assert.DoesNotContain(names.Items, i => i.Label == "Settings"); // not a global autoload
        Assert.DoesNotContain(names.Items, i => i.Label == "Stale"); // under .godot/
        Assert.True(string.CompareOrdinal(names.Items.First(i => i.Label == "speed").SortText, names.Items.First(i => i.Label == "Vector2").SortText) < 0);

        // The documentation comes with resolve: the script's doc comments, the class reference's.
        var takeDamage = await session.Client.ResolveCompletionAsync(names.Items.First(i => i.Label == "take_damage"), ct);
        Assert.Equal("func take_damage(amount: int) -> void", takeDamage.Detail);
        Assert.Contains("Hurts the player by `amount`.", takeDamage.Documentation!.Value, StringComparison.Ordinal);
        var slide = await session.Client.ResolveCompletionAsync(names.Items.First(i => i.Label == "move_and_slide"), ct);
        Assert.Contains("From the class reference of Godot 4.7", slide.Documentation!.Value, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\tself.", "take_damage", "velocity")]
    [InlineData("\tsprite.", "texture", "position")]
    [InlineData("\tVector2.", "ZERO", "from_angle")]
    [InlineData("\t\"text\".", "length", "to_upper")]
    [InlineData("\tGame.", "score", "get_tree")]
    [InlineData("\tState.", "IDLE", "RUNNING")]
    [InlineData("\tInput.", "is_action_pressed", "MOUSE_MODE_VISIBLE")]
    [InlineData("\tvar inventory := Inventory.new()\n\tinventory.", "add", "items")]
    [InlineData("\tvar step := velocity * delta\n\tstep.", "normalized", "x")] // inferred by Godot's analyzer
    [InlineData("\tvar first := Inventory.new().items[0]\n\tfirst.", "to_upper", "length")] // an Array[String]'s element
    [InlineData("\t(velocity * delta).", "normalized", "y")]
    public async Task Completion_after_a_dot_offers_the_members_of_its_type(string line, string first, string second)
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var player = await File.ReadAllTextAsync(session.PathOf("scripts/player.gd"), ct);
        var text = player.Replace("\tmove_and_slide()\n", line + "\n\tmove_and_slide()\n", StringComparison.Ordinal);
        var uri = await session.OpenAsync("scripts/player.gd", text);
        var members = await session.Client.CompletionAsync(uri, After(text, line), new LspCompletionContext(CompletionTriggerKind.TriggerCharacter, "."), ct);
        Assert.Contains(members.Items, i => i.Label == first);
        Assert.Contains(members.Items, i => i.Label == second);
        Assert.DoesNotContain(members.Items, i => i.Label == "while");
    }

    [Fact]
    public async Task Completion_offers_typed_parameters_members_in_other_scripts()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var text = "class_name BaseEnemy\nextends Node2D\n\nvar damage := 1\n\n\nfunc attack(target: Player) -> void:\n\ttarget.\n";
        var uri = await session.OpenAsync("scripts/base_enemy.gd", text);
        var members = await session.Client.CompletionAsync(uri, After(text, "target."), null, ct);
        Assert.Contains(members.Items, i => i.Label == "take_damage");
        Assert.Contains(members.Items, i => i.Label == "health");
        Assert.Contains(members.Items, i => i.Label == "move_and_slide");
    }

    [Fact]
    public async Task Completion_in_strings_offers_node_paths_input_actions_and_resource_paths()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var player = await File.ReadAllTextAsync(session.PathOf("scripts/player.gd"), ct);
        var text = player.Replace(
            "\tmove_and_slide()\n",
            "\tget_node(\"\")\n\tInput.is_action_pressed(\"\")\n\tpreload(\"\")\n\t$\n\t%\n\tget_node()\n\tmove_and_slide()\n",
            StringComparison.Ordinal);
        var uri = await session.OpenAsync("scripts/player.gd", text);

        var nodes = await session.Client.CompletionAsync(uri, After(text, "get_node(\""), null, ct);
        Assert.Equal(["HealthBar", "HealthBar/Label", "Sprite2D"], nodes.Items.Select(i => i.Label).Order(StringComparer.Ordinal));
        Assert.Equal(After(text, "get_node(\""), nodes.ItemDefaults!.EditRange!.Start);
        Assert.Equal("Sprite2D", nodes.Items.Single(i => i.Label == "Sprite2D").Detail);

        var actions = await session.Client.CompletionAsync(uri, After(text, "is_action_pressed(\""), null, ct);
        Assert.Contains(actions.Items, i => i.Label == "jump");
        Assert.Contains(actions.Items, i => i.Label == "move_left");
        Assert.Contains(actions.Items, i => i.Label == "ui_accept");
        Assert.True(string.CompareOrdinal(actions.Items.First(i => i.Label == "jump").SortText, actions.Items.First(i => i.Label == "ui_accept").SortText) < 0);

        var resources = await session.Client.CompletionAsync(uri, After(text, "preload(\""), null, ct);
        Assert.Contains(resources.Items, i => i.Label == "res://scripts/enemy.gd");
        Assert.Contains(resources.Items, i => i.Label == "res://scenes/player.tscn");
        Assert.DoesNotContain(resources.Items, i => i.Label.Contains(".godot", StringComparison.Ordinal));

        var dollar = await session.Client.CompletionAsync(uri, After(text, "\t$"), new LspCompletionContext(CompletionTriggerKind.TriggerCharacter, "$"), ct);
        Assert.Contains(dollar.Items, i => i.Label == "HealthBar/Label");
        var unique = await session.Client.CompletionAsync(uri, After(text, "\t%"), new LspCompletionContext(CompletionTriggerKind.TriggerCharacter, "%"), ct);
        Assert.Equal("HealthBar", Assert.Single(unique.Items).Label);

        // An argument not yet quoted: the paths come quoted.
        var quoted = await session.Client.CompletionAsync(uri, After(text, "\tget_node("), null, ct);
        Assert.Contains(quoted.Items, i => i.Label == "Sprite2D" && i.InsertText == "\"Sprite2D\"");

        // Comments complete nothing.
        var comment = "extends Node\n# pri\n";
        var commented = await session.OpenAsync("scripts/comment.gd", comment);
        var none = await session.Client.CompletionAsync(commented, After(comment, "# pri"), null, ct);
        Assert.Empty(none.Items);
        Assert.True(none.InCommentOrString);
    }

    [Fact]
    public async Task Completion_offers_types_annotations_and_methods_to_override()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var text = "extends Node2D\n\nvar a: \n@exp\nfunc _rea\n";
        var uri = await session.OpenAsync("scripts/new.gd", text);

        var types = await session.Client.CompletionAsync(uri, After(text, "var a: "), null, ct);
        foreach (var expected in new[] { "int", "Vector2", "Node2D", "Player", "BaseEnemy" })
        {
            Assert.Contains(types.Items, i => i.Label == expected);
        }

        Assert.DoesNotContain(types.Items, i => i.Label == "print");

        var annotations = await session.Client.CompletionAsync(uri, After(text, "@exp"), null, ct);
        Assert.Contains(annotations.Items, i => i.Label == "export");
        Assert.Contains(annotations.Items, i => i.Label == "export_range");

        var overrides = await session.Client.CompletionAsync(uri, After(text, "func _rea"), null, ct);
        Assert.Contains(overrides.Items, i => i.Label == "_ready");
        Assert.Contains(overrides.Items, i => i.Label == "_process");
    }

    [Fact]
    public async Task Completion_sees_new_scripts_open_or_saved()
    {
        await using var session = await StartAsync();
        var ct = Timeout();

        // An open document's class_name, before it's saved.
        await session.OpenAsync("scripts/coin.gd", "class_name Coin\nextends Area2D\n");
        var text = "extends Node\n\nvar c: Co\n";
        var uri = await session.OpenAsync("scripts/uses.gd", text);
        Assert.Contains((await session.Client.CompletionAsync(uri, After(text, ": Co"), null, ct)).Items, i => i.Label == "Coin");

        // A file written on disk, then saved (or seen by the watcher).
        await File.WriteAllTextAsync(session.PathOf("scripts/gem.gd"), "class_name Gem\nextends Area2D\n", ct);
        await session.Client.DidSaveAsync(session.UriOf("scripts/gem.gd"), ct);
        Assert.Contains((await session.Client.CompletionAsync(uri, After(text, ": Co"), null, ct)).Items, i => i.Label == "Gem");
    }

    [Fact]
    public async Task Hover_describes_the_engines_and_the_scripts_symbols()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var player = await File.ReadAllTextAsync(session.PathOf("scripts/player.gd"), ct);
        var uri = await session.OpenAsync("scripts/player.gd", player);

        var engine = await session.Client.HoverAsync(uri, At(player, "move_and_slide", 3), ct);
        Assert.Contains("func CharacterBody2D.move_and_slide() -> bool", engine!.Contents.Value, StringComparison.Ordinal);
        Assert.Contains("From the class reference of Godot 4.7.2.", engine.Contents.Value, StringComparison.Ordinal);
        Assert.Contains("docs.godotengine.org", engine.Contents.Value, StringComparison.Ordinal);
        Assert.Equal(At(player, "move_and_slide"), engine.Range!.Start);

        var own = await session.Client.HoverAsync(uri, At(player, "health -= amount", 2), ct);
        Assert.Contains("var health: int = 3", own!.Contents.Value, StringComparison.Ordinal);
        Assert.Contains("How many hits the player takes.", own.Contents.Value, StringComparison.Ordinal);
        Assert.Contains("res://scripts/player.gd", own.Contents.Value, StringComparison.Ordinal);

        var parameter = await session.Client.HoverAsync(uri, At(player, "amount\n", 1), ct);
        Assert.Contains("amount: int", parameter!.Contents.Value, StringComparison.Ordinal);
        Assert.Contains("Parameter", parameter.Contents.Value, StringComparison.Ordinal);

        var node = await session.Client.HoverAsync(uri, At(player, "$Sprite2D", 2), ct);
        Assert.Contains("Sprite2D: Sprite2D", node!.Contents.Value, StringComparison.Ordinal);

        var annotation = await session.Client.HoverAsync(uri, At(player, "@export", 2), ct);
        Assert.Contains("@export", annotation!.Contents.Value, StringComparison.Ordinal);

        Assert.Null(await session.Client.HoverAsync(uri, new Position(2, 2), ct)); // a comment

        // The host's own words in the IDE's language; Godot's in English.
        await session.ConfigureAsync("de");
        var german = await session.Client.HoverAsync(uri, At(player, "move_and_slide", 3), ct);
        Assert.Contains("Aus der Klassenreferenz von Godot 4.7.2.", german!.Contents.Value, StringComparison.Ordinal);
        var germanParameter = await session.Client.HoverAsync(uri, At(player, "amount\n", 1), ct);
        Assert.Contains("Parameter", germanParameter!.Contents.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hover_shows_the_type_Godot_infers()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var player = await File.ReadAllTextAsync(session.PathOf("scripts/player.gd"), ct);
        var text = player.Replace("\tmove_and_slide()\n", "\tvar step := velocity * delta\n\tfor i in 3:\n\t\tstep += Vector2.ONE * i\n\tmove_and_slide()\n", StringComparison.Ordinal);
        var uri = await session.OpenAsync("scripts/player.gd", text);

        var step = await session.Client.HoverAsync(uri, At(text, "step += ", 1), ct);
        Assert.Contains("var step: Vector2 = velocity * delta", step!.Contents.Value, StringComparison.Ordinal);
        var loop = await session.Client.HoverAsync(uri, At(text, "* i\n", 2), ct);
        Assert.Contains("for i: int", loop!.Contents.Value, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Signature_help_shows_the_called_function_and_the_argument()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var player = await File.ReadAllTextAsync(session.PathOf("scripts/player.gd"), ct);
        var text = player.Replace("\tmove_and_slide()\n", "\ttake_damage()\n\tVector2(1, )\n\tsprite.look_at()\n\tprint(1, 2, )\n\tmove_and_slide()\n", StringComparison.Ordinal);
        var uri = await session.OpenAsync("scripts/player.gd", text);

        var own = await session.Client.SignatureHelpAsync(uri, After(text, "take_damage("), null, ct);
        Assert.Equal("take_damage(amount: int) -> void", Assert.Single(own!.Signatures).Label);
        Assert.Equal("amount: int", own.Signatures[0].Parameters[0].Label);
        Assert.Contains("Hurts the player", own.Signatures[0].Documentation!.Value, StringComparison.Ordinal);

        var constructor = await session.Client.SignatureHelpAsync(uri, After(text, "Vector2(1, "), null, ct);
        Assert.Equal(1, constructor!.ActiveParameter);
        Assert.True(constructor.Signatures.Length > 1);
        Assert.Contains("y: float", constructor.Signatures[constructor.ActiveSignature].Label, StringComparison.Ordinal);

        var engine = await session.Client.SignatureHelpAsync(uri, After(text, "look_at("), null, ct);
        Assert.Equal("look_at(point: Vector2) -> void", Assert.Single(engine!.Signatures).Label);

        var global = await session.Client.SignatureHelpAsync(uri, After(text, "print(1, 2, "), null, ct);
        Assert.Equal(2, global!.ActiveParameter);
        Assert.StartsWith("print(", global.Signatures[0].Label, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Go_to_definition_finds_scripts_members_classes_paths_autoloads_and_nodes()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var enemy = await File.ReadAllTextAsync(session.PathOf("scripts/enemy.gd"), ct);
        var enemyUri = await session.OpenAsync("scripts/enemy.gd", enemy);
        var player = await File.ReadAllTextAsync(session.PathOf("scripts/player.gd"), ct);
        var baseEnemy = await File.ReadAllTextAsync(session.PathOf("scripts/base_enemy.gd"), ct);

        var className = Assert.Single(await session.Client.DefinitionAsync(enemyUri, At(enemy, "Player", 2), ct));
        Assert.Equal(session.UriOf("scripts/player.gd"), className.Uri);
        Assert.Equal(new Position(0, 11), className.Range.Start);

        var path = Assert.Single(await session.Client.DefinitionAsync(enemyUri, At(enemy, "base_enemy", 2), ct));
        Assert.Equal(session.UriOf("scripts/base_enemy.gd"), path.Uri);

        var super = Assert.Single(await session.Client.DefinitionAsync(enemyUri, At(enemy, "attack(target)", 2), ct));
        Assert.Equal(session.UriOf("scripts/base_enemy.gd"), super.Uri);
        Assert.Equal(At(baseEnemy, "attack"), super.Range.Start);

        var autoload = Assert.Single(await session.Client.DefinitionAsync(enemyUri, At(enemy, "Game", 1), ct));
        Assert.Equal(session.UriOf("autoload/game.gd"), autoload.Uri);

        var member = Assert.Single(await session.Client.DefinitionAsync(enemyUri, At(enemy, "score", 1), ct));
        Assert.Equal(session.UriOf("autoload/game.gd"), member.Uri);

        var baseUri = await session.OpenAsync("scripts/base_enemy.gd", baseEnemy);
        var method = Assert.Single(await session.Client.DefinitionAsync(baseUri, At(baseEnemy, "take_damage", 2), ct));
        Assert.Equal(session.UriOf("scripts/player.gd"), method.Uri);
        Assert.Equal(At(player, "take_damage"), method.Range.Start);

        var playerUri = await session.OpenAsync("scripts/player.gd", player);
        var inner = Assert.Single(await session.Client.DefinitionAsync(playerUri, At(player, "State.IDLE", 1), ct));
        Assert.Equal(At(player, "State {"), inner.Range.Start);
        var node = Assert.Single(await session.Client.DefinitionAsync(playerUri, At(player, "$Sprite2D", 2), ct));
        Assert.Equal(session.UriOf("scenes/player.tscn"), node.Uri);
        Assert.Equal(7, node.Range.Start.Line);

        Assert.Empty(await session.Client.DefinitionAsync(playerUri, At(player, "move_and_slide", 2), ct)); // the engine's
    }

    [Fact]
    public async Task References_and_rename_cover_the_project_and_overrides_but_not_the_engine()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var player = await File.ReadAllTextAsync(session.PathOf("scripts/player.gd"), ct);
        var playerUri = await session.OpenAsync("scripts/player.gd", player);

        var references = await session.Client.ReferencesAsync(playerUri, At(player, "take_damage", 1), includeDeclaration: true, ct);
        Assert.Equal(2, references.Length);
        Assert.Contains(references, r => r.Uri == session.UriOf("scripts/base_enemy.gd"));
        Assert.Single(await session.Client.ReferencesAsync(playerUri, At(player, "take_damage", 1), includeDeclaration: false, ct));

        // A function and its override are one name.
        var baseEnemy = await File.ReadAllTextAsync(session.PathOf("scripts/base_enemy.gd"), ct);
        var baseUri = await session.OpenAsync("scripts/base_enemy.gd", baseEnemy);
        var attack = await session.Client.ReferencesAsync(baseUri, At(baseEnemy, "attack", 1), includeDeclaration: true, ct);
        Assert.Equal(3, attack.Length); // its declaration, the override, super.attack()

        var prepare = await session.Client.PrepareRenameAsync(playerUri, At(player, "take_damage", 1), ct);
        Assert.Equal("take_damage", prepare!.Placeholder);
        var edit = await session.Client.RenameAsync(playerUri, At(player, "take_damage", 1), "hurt", ct);
        Assert.Equal(2, edit!.DocumentChanges.Length);
        Assert.All(edit.DocumentChanges.SelectMany(c => c.Edits), e => Assert.Equal("hurt", e.NewText));
        Assert.All(edit.DocumentChanges, c => Assert.NotNull(c.TextDocument.Version)); // both open

        // A class_name: its declaration and every use; a file that isn't open has no version.
        var classRename = await session.Client.RenameAsync(playerUri, At(player, "Player", 1), "Hero", ct);
        Assert.Equal(3, classRename!.DocumentChanges.Length);
        Assert.Null(classRename.DocumentChanges.Single(c => c.TextDocument.Uri == session.UriOf("scripts/enemy.gd")).TextDocument.Version);

        // The engine's names (and overrides of them) aren't renamed.
        Assert.Null(await session.Client.PrepareRenameAsync(playerUri, At(player, "move_and_slide", 1), ct));
        Assert.Null(await session.Client.PrepareRenameAsync(playerUri, At(player, "_physics_process", 1), ct));
        Assert.Null(await session.Client.PrepareRenameAsync(playerUri, At(player, "velocity", 1), ct));

        // A name GDScript can't take.
        var error = await Assert.ThrowsAsync<JsonRpcRemoteException>(() => session.Client.RenameAsync(playerUri, At(player, "take_damage", 1), "func", ct));
        Assert.Contains("func", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scenes_signal_connections_are_references_and_rename_changes_them()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        const string Level = """
            [gd_scene load_steps=2 format=3]

            [ext_resource type="Script" path="res://scripts/player.gd" id="1_pl"]

            [node name="Hero" type="CharacterBody2D"]
            script = ExtResource("1_pl")

            [node name="Sprite2D" type="Sprite2D" parent="."]

            [connection signal="died" from="." to="." method="take_damage"]
            [connection signal="died" from="Sprite2D" to="." method="take_damage_later"]
            [connection signal="texture_changed" from="Sprite2D" to="." method="take_damage"]
            [connection signal="died" from="Sprite2D" to="Sprite2D" method="take_damage"]

            """;
        await File.WriteAllTextAsync(session.PathOf("scenes/level.tscn"), Level, ct);
        var player = await File.ReadAllTextAsync(session.PathOf("scripts/player.gd"), ct);
        var playerUri = await session.OpenAsync("scripts/player.gd", player);
        var levelUri = session.UriOf("scenes/level.tscn");

        // The method of the connections to the node with the script; not those to another node.
        var references = await session.Client.ReferencesAsync(playerUri, At(player, "take_damage", 1), includeDeclaration: true, ct);
        var inScene = references.Where(r => r.Uri == levelUri).Select(r => r.Range.Start).ToArray();
        Assert.Equal([After(Level, "to=\".\" method=\""), After(Level, "to=\".\" method=\"", 2)], inScene);

        // The signal of the connections from the node with the script.
        var died = await session.Client.ReferencesAsync(playerUri, At(player, "died", 1), includeDeclaration: true, ct);
        Assert.Equal([After(Level, "signal=\"")], died.Where(r => r.Uri == levelUri).Select(r => r.Range.Start));

        var edit = await session.Client.RenameAsync(playerUri, At(player, "take_damage", 1), "hurt", ct);
        var scene = Assert.Single(edit!.DocumentChanges, c => c.TextDocument.Uri == levelUri);
        Assert.Equal(2, scene.Edits.Length);
        Assert.All(scene.Edits, e => Assert.Equal("hurt", e.NewText));
        Assert.All(scene.Edits, e => Assert.Equal("take_damage".Length, e.Range.End.Character - e.Range.Start.Character));
    }

    [Fact]
    public async Task Symbols_outline_the_script_and_search_the_project()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var player = await File.ReadAllTextAsync(session.PathOf("scripts/player.gd"), ct);
        var uri = await session.OpenAsync("scripts/player.gd", player);

        var outline = await session.Client.DocumentSymbolsAsync(uri, ct);
        Assert.Equal(["died", "SPEED", "health", "State", "state", "sprite", "_physics_process", "take_damage", "Inventory"], outline.Select(s => s.Name));
        Assert.Equal(SymbolKind.Event, outline[0].Kind);
        Assert.Equal(["IDLE", "RUNNING"], outline.Single(s => s.Name == "State").Children!.Select(s => s.Name));
        Assert.Equal(["items", "add"], outline.Single(s => s.Name == "Inventory").Children!.Select(s => s.Name));
        Assert.Equal("(amount: int) -> void", outline.Single(s => s.Name == "take_damage").Detail);

        var found = await session.Client.WorkspaceSymbolsAsync("takedam", ct);
        Assert.Equal(session.UriOf("scripts/player.gd"), Assert.Single(found).Location.Uri);
        Assert.Contains(await session.Client.WorkspaceSymbolsAsync("BaseEnemy", ct), s => s.Kind == SymbolKind.Class);
        Assert.Empty(await session.Client.WorkspaceSymbolsAsync("Stale", ct)); // under .godot/
    }

    [Fact]
    public async Task Folding_follows_indentation_regions_and_comments()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var text = "extends Node\n\n#region Movement\n## One.\n## Two.\nfunc a() -> void:\n\tif true:\n\t\tpass\n\tvar s := \"\"\"\nx\n\"\"\"\n#endregion\n";
        var uri = await session.OpenAsync("scripts/folds.gd", text);
        var ranges = await session.Client.FoldingRangesAsync(uri, ct);
        Assert.Contains(ranges, r => r is { StartLine: 2, EndLine: 11, Kind: FoldingKinds.Region, CollapsedText: "Movement" });
        Assert.Contains(ranges, r => r is { StartLine: 3, EndLine: 4, Kind: FoldingKinds.Comment });
        Assert.Contains(ranges, r => r is { StartLine: 5, EndLine: 10, Kind: FoldingKinds.Member }); // to the string's end
        Assert.Contains(ranges, r => r is { StartLine: 6, EndLine: 7, Kind: null });
    }

    [Fact]
    public async Task A_scene_is_outlined_as_its_node_tree_and_folds_by_section_but_is_never_analyzed()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        const string Text = """
            [gd_scene load_steps=3 format=3]

            [ext_resource type="Script" path="res://scripts/player.gd" id="1_pl"]
            [ext_resource type="PackedScene" path="res://enemy.tscn" id="2_en"]

            [sub_resource type="CircleShape2D" id="Circle_1"]
            radius = 8.0

            [node name="Main" type="Node2D"]

            [node name="Player" type="CharacterBody2D" parent="."]
            script = ExtResource("1_pl")

            [node name="Shape" type="CollisionShape2D" parent="Player"]
            shape = SubResource("Circle_1")

            [node name="Enemy" parent="." instance=ExtResource("2_en")]

            [connection signal="died" from="Player" to="." method="_on_player_died"]

            """;
        var path = session.PathOf("main.tscn");
        await File.WriteAllTextAsync(path, Text, ct);
        var uri = DocumentUris.FromPath(path);
        await session.Client.DidOpenAsync(new Codalus.LanguageServices.Client.OpenDocumentState(uri, "gdscene", 1, Text), ct);

        var outline = await session.Client.DocumentSymbolsAsync(uri, ct);
        Assert.Equal(["res://scripts/player.gd", "res://enemy.tscn", "Circle_1", "Main", "died → _on_player_died"], outline.Select(s => s.Name));
        Assert.Equal(["Script", "PackedScene", "CircleShape2D", "Node2D", "Player → ."], outline.Select(s => s.Detail));
        var main = outline[3];
        Assert.Equal(SymbolKind.Object, main.Kind);
        Assert.Equal(["Player", "Enemy"], main.Children!.Select(c => c.Name));
        Assert.Equal("res://enemy.tscn", main.Children![1].Detail);
        Assert.Equal(["Shape"], main.Children![0].Children!.Select(c => c.Name));
        Assert.Equal(8, main.Range.Start.Line);
        Assert.Equal(16, main.Range.End.Line); // to its last descendant's section
        Assert.Equal(SymbolKind.Event, outline[4].Kind);

        // Ctrl+click on a path: its file.
        var definition = Assert.Single(await session.Client.DefinitionAsync(uri, After(Text, "path=\"res://scripts/pl"), ct));
        Assert.Equal(session.UriOf("scripts/player.gd"), definition.Uri);
        Assert.Empty(await session.Client.DefinitionAsync(uri, After(Text, "path=\"res://enemy"), ct)); // no such file

        var folds = await session.Client.FoldingRangesAsync(uri, ct);
        Assert.Contains(folds, f => f is { StartLine: 5, EndLine: 6 });
        Assert.Contains(folds, f => f is { StartLine: 10, EndLine: 11 });

        // Nothing of GDScript: no diagnostics, completion, hover or formatting.
        Assert.Empty((await session.Client.CompletionAsync(uri, new Position(11, 3), null, ct)).Items);
        Assert.Empty(await session.Client.FormatAsync(uri, null, new FormattingOptions(4, false), ct));
        Assert.Null(await session.Client.HoverAsync(uri, new Position(11, 3), ct));

        // A script opened after it has its diagnostics published: the scene, opened first, has none.
        var script = await session.OpenAsync("scripts/after_scene.gd", "extends Node\nvar x = undefined_name\n");
        await session.DiagnosticsAsync(script, d => d.Length > 0);
        Assert.False(session.Published(uri));
    }

    [Fact]
    public async Task Formatting_changes_only_whitespace()
    {
        await using var session = await StartAsync();
        var ct = Timeout();
        var text = "extends Node   \n\nfunc a() -> void:\n    if true:\n\t\tpass\t\n\tvar s := \"\"\"\n    keep   \n\"\"\"\n\n\n";
        var uri = await session.OpenAsync("scripts/format.gd", text);
        var edits = await session.Client.FormatAsync(uri, null, new FormattingOptions(4, false), ct);
        var formatted = Apply(text, edits);
        Assert.Equal("extends Node\n\nfunc a() -> void:\n\tif true:\n\t\tpass\n\tvar s := \"\"\"\n    keep   \n\"\"\"\n", formatted);
        // Already formatted: nothing to do.
        var clean = await session.OpenAsync("scripts/clean.gd", formatted);
        Assert.Empty(await session.Client.FormatAsync(clean, null, new FormattingOptions(4, false), ct));

        // A file indented with spaces stays so; indentation that isn't whole tabs in a tab file is left alone.
        var spaces = "func a() -> void:\n    if true:   \n        pass";
        var spaced = await session.OpenAsync("scripts/spaces.gd", spaces);
        Assert.Equal("func a() -> void:\n    if true:\n        pass\n", Apply(spaces, await session.Client.FormatAsync(spaced, null, new FormattingOptions(4, false), ct)));
        var odd = "func a() -> void:\n\tvar x := [\n\t\t  1,\n\t]\n\tpass\n";
        var oddUri = await session.OpenAsync("scripts/odd.gd", odd);
        Assert.Empty(await session.Client.FormatAsync(oddUri, null, new FormattingOptions(4, false), ct));
    }

    private static string Apply(string text, TextEdit[] edits)
    {
        var lines = text.Split('\n');
        int Offset(Position p) => lines.Take(p.Line).Sum(l => l.Length + 1) + p.Character;
        foreach (var edit in edits.OrderByDescending(e => Offset(e.Range.Start)))
        {
            text = text[..Offset(edit.Range.Start)] + edit.NewText + text[Offset(edit.Range.End)..];
        }

        return text;
    }
}
