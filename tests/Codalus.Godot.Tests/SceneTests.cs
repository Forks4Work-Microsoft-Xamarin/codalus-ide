namespace Codalus.Godot.Tests;

/// <summary>Text scenes and resources (scene/resources/resource_format_text.cpp), node paths, and scene trees with what they instance.</summary>
public sealed class SceneTests
{
    private const string Level = """
        [gd_scene load_steps=4 format=3 uid="uid://level"]

        [ext_resource type="Script" uid="uid://levelcs" path="res://Level.cs" id="1_lv"]
        [ext_resource type="PackedScene" path="enemy.tscn" id="2_en"]

        [sub_resource type="RectangleShape2D" id="Shape_1"]
        size = Vector2(10, 4)

        [node name="Level" type="Node2D"]
        script = ExtResource("1_lv")

        [node name="Hud" type="CanvasLayer" parent="."]

        [node name="Score" type="Label" parent="Hud"]
        unique_name_in_owner = true
        text = "0"

        [node name="Enemy" parent="." groups=["enemies", "hurts"] instance=ExtResource("2_en")]
        position = Vector2(4, 2)

        [node name="Sprite" parent="Enemy"]
        modulate = Color(1, 0, 0, 1)

        [node name="Marker" type="Marker2D" parent="Enemy/Sprite"]

        [editable path="Enemy"]

        [connection signal="died" from="Enemy" to="." method="OnEnemyDied" flags=3]
        """;

    private const string Enemy = """
        [gd_scene format=3 uid="uid://enemy"]

        [ext_resource type="Script" path="res://Enemy.cs" id="1"]

        [node name="Enemy" type="CharacterBody2D"]
        script = ExtResource("1")

        [node name="Sprite" type="Sprite2D" parent="."]

        [node name="Eyes" type="Node2D" parent="Sprite"]
        unique_name_in_owner = true
        """;

    [Fact]
    public void A_scene_reads_whole()
    {
        var scene = GodotTextResource.Parse(Level);
        Assert.Null(scene.Error);
        Assert.Equal(GodotTextResourceKind.Scene, scene.Kind);
        Assert.Equal((3, 4, "uid://level"), (scene.Format, scene.LoadSteps, scene.Uid));
        Assert.Equal([new GodotExtResource("1_lv", "Script", "res://Level.cs", "uid://levelcs", 3), new GodotExtResource("2_en", "PackedScene", "enemy.tscn", null, 4)], scene.ExtResources);

        var shape = Assert.Single(scene.SubResources);
        Assert.Equal(("Shape_1", "RectangleShape2D", "size"), (shape.Id, shape.Type, Assert.Single(shape.Properties).Name));

        Assert.Equal(["Level", "Hud", "Score", "Enemy", "Sprite", "Marker"], scene.Nodes.Select(n => n.Name));
        var root = scene.Nodes[0];
        Assert.Equal(("Node2D", null, "1_lv", 9), (root.Type, root.Parent, root.ScriptId, root.Line));
        Assert.True(scene.Nodes[2].UniqueNameInOwner);
        var enemy = scene.Nodes[3];
        Assert.Equal((null, ".", "2_en"), (enemy.Type, enemy.Parent, enemy.InstanceId));
        Assert.Equal(["enemies", "hurts"], enemy.Groups);
        Assert.Equal(["Enemy"], scene.Editables);
        Assert.Equal(new GodotConnection("died", "Enemy", ".", "OnEnemyDied", 3, 28), Assert.Single(scene.Connections));
    }

    [Fact]
    public void A_resource_has_its_type_class_and_properties()
    {
        var resource = GodotTextResource.Parse("""
            [gd_resource type="Resource" script_class="Stats" format=3 uid="uid://stats"]

            [ext_resource type="Script" path="res://Stats.cs" id="1"]

            [resource]
            script = ExtResource("1")
            health = 10
            """);
        Assert.Equal((GodotTextResourceKind.Resource, "Resource", "Stats", "uid://stats"), (resource.Kind, resource.ResourceType, resource.ScriptClass, resource.Uid));
        Assert.Equal(["script", "health"], resource.ResourceProperties.Select(p => p.Name));

        var header = GodotTextResource.ParseHeader("[gd_resource type=\"Theme\" format=3 uid=\"uid://t\"]\n[resource]\nbroken = [");
        Assert.Equal(("Theme", "uid://t"), (header.ResourceType, header.Uid));
        Assert.Null(header.Error);
    }

    [Theory]
    [InlineData("[gd_thing format=3]", 1, "Unrecognized file type 'gd_thing'")]
    [InlineData("[gd_resource format=3]", 1, "Missing 'type' field in 'gd_resource' tag")]
    [InlineData("[gd_scene format=3]\n\n[ext_resource type=\"Script\" id=\"1\"]", 3, "Missing 'path' in external resource tag")]
    [InlineData("[gd_scene format=3]\n[node name=\"A\" type=\"Node\"]\nx = Vector2(1,\n", 4, "Expected value, got EOF.")]
    [InlineData("[gd_scene format=3]\n\n[node name=\"A\" type=\"Node\"]\n\n[node type=\"Node\" parent=\".\"]", 5, "Missing 'name' field from node tag")] // since 4.8
    [InlineData("[gd_scene format=3]\n[node name=\"A\" type=\"Node\"]\n[connection signal=\"s\" to=\".\"]", 3, "Missing 'from' field from connection tag")]
    [InlineData("[gd_scene format=3]\n[node name=\"A\" type=\"Node\"]\n[connection from=\".\" to=\".\" method=\"m\"]", 3, "Missing 'signal' field from connection tag")]
    [InlineData("[gd_scene format=3]\n[node name=\"A\" type=\"Node\"]\n[editable]", 3, "Missing 'path' field from editable tag")]
    public void A_broken_file_says_where_as_godot_does(string text, int line, string message)
    {
        var resource = GodotTextResource.Parse(text);
        Assert.Equal(new GodotTextError(line, message), resource.Error);
    }

    [Fact]
    public void The_demos_scenes_read_whole()
    {
        foreach (var name in new[] { "Main.tscn", "Player.tscn", "Mob.tscn", "HUD.tscn" })
        {
            var scene = GodotTextResource.Parse(File.ReadAllText(Fixture.Path(name)));
            Assert.True(scene.Error is null, $"{name}: {scene.Error}");
            Assert.NotEmpty(scene.Nodes);
        }

        var main = GodotTextResource.Parse(File.ReadAllText(Fixture.Path("Main.tscn")));
        Assert.Equal("uid://jdug5q02vuny", main.Uid);
        Assert.Equal(12, main.Nodes.Length);
        Assert.Equal(5, main.Connections.Length);
        Assert.Equal("res://Main.cs", main.ExtResource(main.Nodes[0].ScriptId)!.Path);
    }

    [Theory]
    [InlineData("Sprite/Eyes", false, new[] { "Sprite", "Eyes" }, new string[0])]
    [InlineData("/root/Main", true, new[] { "root", "Main" }, new string[0])]
    [InlineData("../Target:position:x", false, new[] { "..", "Target" }, new[] { "position", "x" })]
    [InlineData("%Score", false, new[] { "%Score" }, new string[0])]
    [InlineData("a//b/", false, new[] { "a", "b" }, new string[0])]
    public void Node_paths_parse_as_godots(string text, bool absolute, string[] names, string[] subnames)
    {
        var path = GodotNodePath.Parse(text);
        Assert.Equal(absolute, path.IsAbsolute);
        Assert.Equal(names, path.Names);
        Assert.Equal(subnames, path.Subnames);
    }

    private static GodotSceneTree Tree(string path, params (string Path, string Text)[] scenes) =>
        GodotSceneTree.Compose(path, p => scenes.FirstOrDefault(s => s.Path == p).Text is { } text ? GodotTextResource.Parse(text) : null,
            (from, ext) => ext.Path.StartsWith("res://", StringComparison.Ordinal) ? ext.Path : GodotPaths.Join(GodotPaths.BaseDirectory(from), ext.Path));

    [Fact]
    public void A_tree_has_its_instances_children_and_the_changes_it_makes_to_them()
    {
        var tree = Tree("res://level.tscn", ("res://level.tscn", Level), ("res://enemy.tscn", Enemy));
        var root = tree.Root!;
        Assert.Equal(["Level", "Hud", "Score", "Enemy", "Sprite", "Eyes", "Marker"], tree.Nodes.Select(n => n.Name));

        var enemy = root.Child("Enemy")!;
        Assert.Equal(("CharacterBody2D", "res://Enemy.cs", "res://enemy.tscn", "Enemy"), (enemy.Type, enemy.Script, enemy.InstanceOf, enemy.Path));
        Assert.Equal(["enemies", "hurts"], enemy.Groups);
        Assert.Same(root, enemy.Owner);

        // The instance's own nodes are owned by it; the level's change to its sprite applies, its marker is the level's.
        var sprite = enemy.Child("Sprite")!;
        Assert.Same(enemy, sprite.Owner);
        Assert.Equal("res://enemy.tscn", sprite.DeclaredIn);
        Assert.True(sprite.Properties.ContainsKey("modulate"));
        Assert.Same(root, sprite.Child("Marker")!.Owner);
        Assert.Equal("res://Level.cs", root.Script);
    }

    [Fact]
    public void Paths_resolve_as_get_node_walks_them()
    {
        var root = Tree("res://level.tscn", ("res://level.tscn", Level), ("res://enemy.tscn", Enemy)).Root!;
        GodotNodeLookupResult Result(GodotSceneNode from, string path) => from.Resolve(GodotNodePath.Parse(path)).Result;

        Assert.Equal("Enemy/Sprite/Marker", root.Resolve(GodotNodePath.Parse("Enemy/Sprite/Marker")).Node!.Path);
        Assert.Equal(GodotNodeLookupResult.Found, Result(root, "./Hud/../Enemy"));
        Assert.Equal(GodotNodeLookupResult.Found, Result(root, "%Score"));

        var missing = root.Resolve(GodotNodePath.Parse("Hud/Scor"));
        Assert.Equal((GodotNodeLookupResult.NotFound, 1, "Hud"), (missing.Result, missing.FailedAt, missing.FailedUnder!.Name));

        // A unique name is its owner's: the enemy's eyes from the enemy, not from the level.
        var enemy = root.Child("Enemy")!;
        Assert.Equal(GodotNodeLookupResult.Found, Result(enemy, "%Eyes"));
        Assert.Equal(GodotNodeLookupResult.Found, Result(enemy.Child("Sprite")!, "%Eyes"));
        Assert.Equal(GodotNodeLookupResult.NotFound, Result(root, "%Eyes"));
        Assert.Equal(GodotNodeLookupResult.Found, Result(enemy, "%Score")); // the enemy's owner is the level

        // Above the scene's root, and absolute paths: where the game puts the scene.
        Assert.Equal(GodotNodeLookupResult.Unknown, Result(root, "../Other"));
        Assert.Equal(GodotNodeLookupResult.Unknown, Result(root, "/root/Level"));
        Assert.Equal(GodotNodeLookupResult.Found, Result(root, ""));
    }

    [Fact]
    public void An_instance_that_cant_be_read_has_unknown_children()
    {
        var root = Tree("res://level.tscn", ("res://level.tscn", Level)).Root!;
        var enemy = root.Child("Enemy")!;
        Assert.True(enemy.ChildrenUnknown);
        Assert.Null(enemy.Type);
        Assert.Equal(GodotNodeLookupResult.Unknown, root.Resolve(GodotNodePath.Parse("Enemy/Body")).Result);
        Assert.Equal(GodotNodeLookupResult.NotFound, root.Resolve(GodotNodePath.Parse("Hud/Sprite")).Result);
    }

    [Fact]
    public void An_inherited_scene_has_its_bases_nodes_owned_by_its_root()
    {
        const string Boss = """
            [gd_scene format=3]

            [ext_resource type="PackedScene" path="res://enemy.tscn" id="1"]
            [ext_resource type="Script" path="res://Boss.cs" id="2"]

            [node name="Boss" instance=ExtResource("1")]
            script = ExtResource("2")

            [node name="Crown" type="Sprite2D" parent="Sprite"]
            """;
        var root = Tree("res://boss.tscn", ("res://boss.tscn", Boss), ("res://enemy.tscn", Enemy)).Root!;
        Assert.Equal(("Boss", "CharacterBody2D", "res://Boss.cs"), (root.Name, root.Type, root.Script));
        Assert.Equal("Sprite/Crown", root.Resolve(GodotNodePath.Parse("Sprite/Crown")).Node!.Path);
        Assert.Equal(GodotNodeLookupResult.Found, root.Resolve(GodotNodePath.Parse("%Eyes")).Result);
    }

    [Fact]
    public void A_scene_that_instances_itself_stops()
    {
        const string Loop = """
            [gd_scene format=3]

            [ext_resource type="PackedScene" path="res://loop.tscn" id="1"]

            [node name="Loop" type="Node"]

            [node name="Again" parent="." instance=ExtResource("1")]
            """;
        var root = Tree("res://loop.tscn", ("res://loop.tscn", Loop)).Root!;
        Assert.True(root.Child("Again")!.ChildrenUnknown);
    }
}
