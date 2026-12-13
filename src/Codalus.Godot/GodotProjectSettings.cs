using System.Collections.Immutable;
using System.Globalization;

namespace Codalus.Godot;

/// <summary>An autoload: its node's name under <c>/root</c>, the scene or script it loads (<c>res://</c> or <c>uid://</c>, as written) and whether it is a global variable (<c>*</c>).</summary>
public sealed record GodotAutoload(string Name, string Path, bool IsSingleton, int Line);

/// <summary>An input action declared in <c>[input]</c>, at its line.</summary>
public sealed record GodotInputAction(string Name, int Line);

/// <summary>A global group of <c>[global_group]</c>, with its description.</summary>
public sealed record GodotGlobalGroup(string Name, string Description, int Line);

/// <summary>
/// A game's <c>project.godot</c>: ConfigFile text (<see cref="GodotConfigFile"/>) whose settings are
/// <c>section/key</c> (<c>application/config/name</c>), read as Godot's <c>ProjectSettings::_load_settings_text</c>
/// does. Feature-tagged overrides (<c>run/main_scene.mobile</c>) are settings of their own.
/// </summary>
public sealed class GodotProjectSettings
{
    private GodotProjectSettings(GodotConfigFile file) => File = file;

    public GodotConfigFile File { get; }

    public GodotTextError? Error => File.Error;

    public static GodotProjectSettings Parse(string text) => new(GodotConfigFile.Parse(text));

    /// <summary>A setting by its full name, <c>section/key</c> (a key before any section is its own name).</summary>
    public GodotValue? this[string setting]
    {
        get
        {
            var slash = setting.IndexOf('/', StringComparison.Ordinal);
            return slash < 0 ? File.Get(string.Empty, setting) : File.Get(setting[..slash], setting[(slash + 1)..]);
        }
    }

    /// <summary><c>config_version</c>: 5 for Godot 4.</summary>
    public int? ConfigVersion => File.Get(string.Empty, "config_version")?.AsInteger is { } version ? (int)version : null;

    /// <summary><c>application/config/name</c>.</summary>
    public string? Name => this["application/config/name"]?.AsString;

    /// <summary><c>application/run/main_scene</c>: a <c>res://</c> or <c>uid://</c> path.</summary>
    public string? MainScene => this["application/run/main_scene"]?.AsString;

    /// <summary><c>dotnet/project/assembly_name</c>: the C# project's assembly.</summary>
    public string? AssemblyName => this["dotnet/project/assembly_name"]?.AsString;

    /// <summary><c>[autoload]</c>, in order: <c>Name="*res://path"</c>, the star for a global variable.</summary>
    public ImmutableArray<GodotAutoload> Autoloads
    {
        get
        {
            var autoloads = ImmutableArray.CreateBuilder<GodotAutoload>();
            foreach (var entry in File.InSection("autoload"))
            {
                if (entry.Value.AsString is { Length: > 0 } path)
                {
                    autoloads.Add(path[0] == '*' ? new GodotAutoload(entry.Key, path[1..], true, entry.Line) : new GodotAutoload(entry.Key, path, false, entry.Line));
                }
            }

            return autoloads.ToImmutable();
        }
    }

    /// <summary>The actions of <c>[input]</c>, in order (the built-in <c>ui_*</c> ones only where the game changes them).</summary>
    public ImmutableArray<GodotInputAction> InputActions => [.. File.InSection("input").Select(e => new GodotInputAction(e.Key, e.Line))];

    /// <summary>
    /// The names of <c>[layer_names]</c>: <c>2d_physics/layer_1</c> → <c>"Player"</c>, keyed by the setting's key under
    /// the section.
    /// </summary>
    public ImmutableDictionary<string, string> LayerNames =>
        File.InSection("layer_names").Where(e => e.Value.AsString is not null).ToImmutableDictionary(e => e.Key, e => e.Value.AsString!, StringComparer.Ordinal);

    /// <summary>The name of layer <paramref name="index"/> (from 1) of a kind (<c>2d_physics</c>, <c>3d_render</c>, <c>avoidance</c>…), or null.</summary>
    public string? LayerName(string kind, int index) =>
        File.Get("layer_names", kind + "/layer_" + index.ToString(CultureInfo.InvariantCulture))?.AsString is { Length: > 0 } name ? name : null;

    /// <summary><c>[global_group]</c>: each group with its description.</summary>
    public ImmutableArray<GodotGlobalGroup> GlobalGroups =>
        [.. File.InSection("global_group").Select(e => new GodotGlobalGroup(e.Key, e.Value.AsString ?? string.Empty, e.Line))];
}

/// <summary>Godot's input map (<c>core/input/input_map.cpp</c>, Godot 4.8).</summary>
public static class GodotInputMap
{
    /// <summary>
    /// The actions every game has without declaring them (<c>InputMap::get_builtins</c>), without the platform variants'
    /// suffixes (<c>ui_text_delete_word.macos</c> is <c>ui_text_delete_word</c> on macOS).
    /// </summary>
    public static ImmutableHashSet<string> BuiltInActions { get; } = ImmutableHashSet.Create(StringComparer.Ordinal,
        "ui_accept", "ui_select", "ui_cancel", "ui_close_dialog", "ui_focus_next", "ui_focus_prev", "ui_left", "ui_right", "ui_up", "ui_down",
        "ui_page_up", "ui_page_down", "ui_home", "ui_end", "ui_accessibility_drag_and_drop", "ui_cut", "ui_copy", "ui_focus_mode", "ui_paste",
        "ui_undo", "ui_redo", "ui_text_completion_query", "ui_text_completion_accept", "ui_text_completion_replace", "ui_text_newline",
        "ui_text_newline_blank", "ui_text_newline_above", "ui_text_indent", "ui_text_dedent", "ui_text_backspace", "ui_text_backspace_word",
        "ui_text_backspace_all_to_left", "ui_text_delete", "ui_text_delete_word", "ui_text_delete_all_to_right", "ui_text_caret_left",
        "ui_text_caret_word_left", "ui_text_caret_right", "ui_text_caret_word_right", "ui_text_caret_up", "ui_text_caret_down",
        "ui_text_caret_line_start", "ui_text_caret_line_end", "ui_text_caret_page_up", "ui_text_caret_page_down", "ui_text_caret_document_start",
        "ui_text_caret_document_end", "ui_text_caret_add_below", "ui_text_caret_add_above", "ui_text_scroll_up", "ui_text_scroll_down",
        "ui_text_select_all", "ui_text_select_word_under_caret", "ui_text_add_selection_for_next_occurrence",
        "ui_text_skip_selection_for_next_occurrence", "ui_text_clear_carets_and_selection", "ui_text_toggle_insert_mode", "ui_menu",
        "ui_text_submit", "ui_unicode_start", "ui_graph_duplicate", "ui_graph_delete", "ui_graph_follow_left", "ui_graph_follow_right",
        "ui_filedialog_delete", "ui_filedialog_up_one_level", "ui_filedialog_refresh", "ui_filedialog_show_hidden", "ui_filedialog_find",
        "ui_filedialog_focus_path", "ui_swap_input_direction", "ui_colorpicker_delete_preset", "ui_toggle_fullscreen");
}
