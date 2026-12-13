namespace Codalus.Godot.Tests;

/// <summary>Godot's Variant text, ConfigFile and project.godot, read as Godot 4.8 reads them (core/variant/variant_parser.cpp, core/io/config_file.cpp).</summary>
public sealed class TextFormatTests
{
    private static GodotValue Value(string text) => new VariantText(text).ParseValue();

    [Fact]
    public void Scalars_read_as_godot_writes_them()
    {
        Assert.Equal(new GodotInteger(-12), Value("-12"));
        Assert.Equal(new GodotReal(0.5), Value("0.5"));
        Assert.Equal(new GodotReal(1e-5), Value("1e-05"));
        Assert.Equal(new GodotReal(double.NegativeInfinity), Value("-inf"));
        Assert.Equal(new GodotReal(double.NegativeInfinity), Value("inf_neg"));
        Assert.True(Value("nan") is GodotReal { Value: double.NaN });
        Assert.Equal(new GodotBool(true), Value("true"));
        Assert.Same(GodotValue.Null, Value("null"));
        Assert.Same(GodotValue.Null, Value("nil"));
        Assert.Equal(new GodotString("a \"b\"\n\tcé\U0001F600"), Value("\"a \\\"b\\\"\\n\\tc\\u00e9\\ud83d\\ude00\""));
        Assert.Equal(new GodotString("walk", IsStringName: true), Value("&\"walk\""));
        Assert.Equal(new GodotHtmlColor("#ff8800"), Value("#ff8800\n")); // a color at the very end is EOF to Godot
    }

    [Fact]
    public void Constructors_arrays_and_dictionaries_keep_their_shape()
    {
        var vector = Assert.IsType<GodotConstruct>(Value("Vector2(240, 450.5)"));
        Assert.Equal("Vector2", vector.Name);
        Assert.Equal([new GodotInteger(240), new GodotReal(450.5)], vector.Arguments);

        Assert.Equal("1_t4q5g", Assert.IsType<GodotConstruct>(Value("ExtResource(\"1_t4q5g\")")).ExtResourceId);
        Assert.Equal("Sub_1", Assert.IsType<GodotConstruct>(Value("SubResource(\"Sub_1\")")).SubResourceId);
        Assert.Equal("../Target:position", Value("NodePath(\"../Target:position\")").AsString);

        var typed = Assert.IsType<GodotConstruct>(Value("Array[ExtResource(\"2\")]([ExtResource(\"3\")])"));
        Assert.Equal("Array", typed.Name);
        Assert.Equal("2", Assert.IsType<GodotConstruct>(Assert.Single(typed.TypeArguments)).ExtResourceId);
        Assert.Single(Assert.IsType<GodotArray>(Assert.Single(typed.Arguments)).Items);

        var dictionary = Assert.IsType<GodotConstruct>(Value("Dictionary[String, int]({\n\"a\": 1,\n})"));
        Assert.Equal([new GodotIdentifier("String"), new GodotIdentifier("int")], dictionary.TypeArguments);

        var map = Assert.IsType<GodotDictionary>(Value("{ \"deadzone\": 0.5, \"events\": [], }"));
        Assert.Equal(new GodotReal(0.5), map["deadzone"]);
        Assert.Empty(Assert.IsType<GodotArray>(map["events"]).Items);

        var key = Assert.IsType<GodotConstruct>(Value("Object(InputEventKey,\"device\":-1,\"physical_keycode\":65,\"script\":null)"));
        Assert.Equal(new GodotIdentifier("InputEventKey"), key.Arguments[0]);
        Assert.Equal(new GodotPair(new GodotString("device"), new GodotInteger(-1)), key.Arguments[1]);

        Assert.Equal("PackedStringArray(\"2d\", \"demo\")", Value("PackedStringArray(\"2d\", \"demo\")").ToString());
    }

    [Theory]
    [InlineData("\"open", "Unterminated string")]
    [InlineData("[1 2]", "Expected ','")]
    [InlineData("{\"a\" 1}", "Expected ':'")]
    [InlineData("Vector2(1 2)", "Expected ',' or ')' in constructor")]
    [InlineData("Sprite", "Unexpected identifier 'Sprite'.")]
    [InlineData("&x", "Expected '\"' after '&'")]
    public void Errors_carry_godots_messages(string text, string message)
    {
        var error = Assert.Throws<GodotFormatException>(() => Value(text));
        Assert.Equal(message, error.Message);
    }

    [Fact]
    public void A_config_file_has_sections_keys_comments_and_values_over_lines()
    {
        const string Text = """
            ; Engine configuration file.
            top=1

            [application]

            config/name="Two
            lines" ; a comment after a value
            "quoted key"=&"n"
            spaced key = 3

            [a\]b]
            list=[1,
             2]
            """;
        var file = GodotConfigFile.Parse(Text);
        Assert.Null(file.Error);
        Assert.Equal(new GodotInteger(1), file.Get(string.Empty, "top"));
        Assert.Equal("Two\nlines", file.Get("application", "config/name")?.AsString);
        Assert.Equal(6, file.Find("application", "config/name")!.Line);
        Assert.Equal("n", file.Get("application", "quoted key")?.AsString);
        Assert.Equal(new GodotInteger(3), file.Get("application", "spacedkey")); // Godot drops the spaces of a key
        Assert.Equal(["application", "a]b"], file.Sections);
        Assert.Equal(2, Assert.IsType<GodotArray>(file.Get("a]b", "list")).Items.Length);
    }

    [Fact]
    public void A_config_file_that_stops_parsing_keeps_what_came_before()
    {
        var file = GodotConfigFile.Parse("[s]\na=1\nb=[1 2]\nc=3\n");
        Assert.Equal(new GodotInteger(1), file.Get("s", "a"));
        Assert.Null(file.Get("s", "c"));
        Assert.Equal(new GodotTextError(3, "Expected ','"), file.Error);
    }

    [Fact]
    public void Project_settings_of_a_real_game()
    {
        var settings = GodotProjectSettings.Parse(File.ReadAllText(Fixture.Path("project.godot")));
        Assert.Null(settings.Error);
        Assert.Equal(5, settings.ConfigVersion);
        Assert.Equal("Dodge the Creeps with C#", settings.Name);
        Assert.Equal("res://Main.tscn", settings.MainScene);
        Assert.Equal("Dodge the Creeps with C#", settings.AssemblyName);
        Assert.Equal(["move_left", "move_right", "move_up", "move_down", "start_game"], settings.InputActions.Select(a => a.Name));
        Assert.StartsWith("This is a simple game", settings["application/config/description"]?.AsString, StringComparison.Ordinal);
        Assert.Equal("gl_compatibility", settings["rendering/renderer/rendering_method.mobile"]?.AsString);
        var events = Assert.IsType<GodotArray>(Assert.IsType<GodotDictionary>(settings["input/move_left"])["events"]);
        Assert.Equal(4, events.Items.Length);
    }

    [Fact]
    public void Input_events_godot_4_8_writes_over_lines_read_as_the_one_line_form()
    {
        // Godot 4.8's VariantWriter pretty-prints Object(…): a line per property, ": " between name and value.
        const string Text = "[input]\n\n"
            + "jump={\n\"deadzone\": 0.2,\n\"events\": [Object(InputEventKey,\n\"device\": -1,\n\"physical_keycode\": 32,\n\"script\": null\n)]\n}\n"
            + "fire={\n\"deadzone\": 0.2,\n\"events\": [Object(InputEventKey,\"device\":-1,\"physical_keycode\":32,\"script\":null)\n]\n}\n";
        var settings = GodotProjectSettings.Parse(Text);
        Assert.Null(settings.Error);
        Assert.Equal([("jump", 3), ("fire", 11)], settings.InputActions.Select(a => (a.Name, a.Line)));

        GodotConstruct Event(string action) =>
            Assert.IsType<GodotConstruct>(Assert.Single(Assert.IsType<GodotArray>(Assert.IsType<GodotDictionary>(settings["input/" + action])["events"]).Items));
        var pretty = Event("jump");
        Assert.Equal("Object", pretty.Name);
        Assert.Equal(new GodotIdentifier("InputEventKey"), pretty.Arguments[0]);
        Assert.Equal(new GodotPair(new GodotString("physical_keycode"), new GodotInteger(32)), pretty.Arguments[2]);
        Assert.Equal(Event("fire").Arguments, pretty.Arguments);
    }

    [Fact]
    public void Project_settings_name_autoloads_layers_and_global_groups()
    {
        const string Text = """
            config_version=5

            [autoload]

            Global="*res://autoload/global.gd"
            Music="uid://c3k2music"

            [global_group]

            enemies="Things that hurt"

            [layer_names]

            2d_physics/layer_1="Player"
            2d_physics/layer_3="Walls"
            """;
        var settings = GodotProjectSettings.Parse(Text);
        Assert.Equal([new GodotAutoload("Global", "res://autoload/global.gd", true, 5), new GodotAutoload("Music", "uid://c3k2music", false, 6)], settings.Autoloads);
        Assert.Equal([new GodotGlobalGroup("enemies", "Things that hurt", 10)], settings.GlobalGroups);
        Assert.Equal("Walls", settings.LayerName("2d_physics", 3));
        Assert.Null(settings.LayerName("2d_physics", 2));
        Assert.Equal(2, settings.LayerNames.Count);
        Assert.Empty(settings.InputActions);
    }

    [Fact]
    public void Built_in_actions_are_godots_without_platform_variants()
    {
        Assert.Contains("ui_accept", GodotInputMap.BuiltInActions);
        Assert.Contains("ui_text_delete_word", GodotInputMap.BuiltInActions);
        Assert.Contains("ui_toggle_fullscreen", GodotInputMap.BuiltInActions); // new in 4.8
        Assert.DoesNotContain(GodotInputMap.BuiltInActions, a => a.Contains('.', StringComparison.Ordinal));
        Assert.DoesNotContain("jump", GodotInputMap.BuiltInActions);
    }
}
