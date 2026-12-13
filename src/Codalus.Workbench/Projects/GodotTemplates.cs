using System.Globalization;
using Codalus.Workbench.Localization;

namespace Codalus.Workbench.Projects;

/// <summary>
/// New Project's Godot game (ADR 0121): a Godot 4 game in C#, written by the IDE itself as Godot's editor would make it
/// (<c>project.godot</c>, a project on Godot's SDK, a main scene with a script), so a game can be created, run and
/// debugged without opening Godot's editor. Its project uses <c>Godot.NET.Sdk</c> at the version of the Godot that runs
/// it, which the shell finds (<see cref="NewProjectService.GodotRelease"/>), else <see cref="DefaultRelease"/>: the SDK
/// and the engine must be the same version. Listed as a row of its own (<see cref="ProjectTemplateKind.Godot"/>).
/// </summary>
public static class GodotTemplates
{
    public const string ShortName = "godot";

    public const string Id = "godot:" + ShortName;

    /// <summary>The Godot the project is made for when none is found: the version Codalus IDE is tested with.</summary>
    public static readonly Version DefaultRelease = new(4, 8, 0);

    /// <summary>The framework of a game for <see cref="DefaultRelease"/>, which New Project lists.</summary>
    public static string Framework => FrameworkOf(DefaultRelease);

    /// <summary>
    /// The framework Godot's own editor gives a new game of <paramref name="release"/>: <c>net10.0</c> since Godot 4.8,
    /// whose SDK needs it, <c>net8.0</c> from 4.4 to 4.7 (<c>ProjectGenerator.GodotMinimumRequiredTfm</c>).
    /// </summary>
    public static string FrameworkOf(Version release) => release >= new Version(4, 8) ? "net10.0" : "net8.0";

    public static string Name => Localizer.Get("templates.godot", "Godot Game");

    public static string Description =>
        Localizer.Get("templates.godot.description", "A Godot 4 game in C#: project.godot, a main scene and its script, on Godot's .NET SDK. F5 runs it in Godot under the debugger; it needs Godot's .NET build.");

    /// <summary>
    /// The files of a new game (paths relative to its folder) with LF line endings: <c>project.godot</c>, the C# project
    /// for <paramref name="release"/>, <c>main.tscn</c>, <c>Main.cs</c>, and the <c>.gitignore</c> and
    /// <c>.gitattributes</c> Godot's editor writes. <c>Main.cs</c> is the file to open.
    /// </summary>
    public static IReadOnlyList<(string Path, string Text)> Files(string name, Version release)
    {
        var ns = NetFrameworkTemplates.Namespace(name);
        var version = Sdk(release);
        var framework = FrameworkOf(release);
        var title = name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        var feature = string.Create(CultureInfo.InvariantCulture, $"{release.Major}.{release.Minor}");
        return
        [
            ("project.godot", $$"""
                ; Engine configuration file.
                ; It's best edited using the editor UI and not directly,
                ; since the parameters that go here are not all obvious.
                ;
                ; Format:
                ;   [section] ; section goes between []
                ;   param=value ; assign values to parameters

                config_version=5

                [application]

                config/name="{{title}}"
                run/main_scene="res://main.tscn"
                config/features=PackedStringArray("{{feature}}", "C#", "GL Compatibility")

                [dotnet]

                project/assembly_name="{{title}}"

                [rendering]

                renderer/rendering_method="gl_compatibility"
                renderer/rendering_method.mobile="gl_compatibility"

                """),
            (name + ".csproj", $$"""
                <Project Sdk="Godot.NET.Sdk/{{version}}">
                  <PropertyGroup>
                    <TargetFramework>{{framework}}</TargetFramework>
                    <EnableDynamicLoading>true</EnableDynamicLoading>
                    <RootNamespace>{{ns}}</RootNamespace>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                </Project>

                """),
            ("Main.cs", $$"""
                using Godot;

                namespace {{ns}};

                public partial class Main : Node2D
                {
                    public override void _Ready()
                    {
                        GD.Print("Hello from {{title}}!");
                    }
                }

                """),
            ("main.tscn", $$"""
                [gd_scene format=3]

                [ext_resource type="Script" path="res://Main.cs" id="1_main"]

                [node name="Main" type="Node2D"]
                script = ExtResource("1_main")

                [node name="Label" type="Label" parent="."]
                offset_left = 16.0
                offset_top = 16.0
                offset_right = 304.0
                offset_bottom = 40.0
                text = "{{title}}"

                """),
            (".gitignore", """
                # Godot 4+ specific ignores
                .godot/
                /android/

                """),
            (".gitattributes", """
                # Normalize EOL for all files that Git considers text files.
                * text=auto eol=lf

                """),
        ];
    }

    /// <summary>The <c>Godot.NET.Sdk</c> version of a Godot release: 4.7.2, or 4.8.0 for Godot 4.8.</summary>
    public static string Sdk(Version release) =>
        string.Create(CultureInfo.InvariantCulture, $"{release.Major}.{release.Minor}.{Math.Max(release.Build, 0)}");
}
