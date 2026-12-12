using Codalus.Workbench.Godot;
using Codalus.Workbench.Projects;

namespace Codalus.Workbench.Tests;

/// <summary>
/// New Project's Godot game (<see cref="GodotTemplates"/>): a game the IDE's own Godot support reads as Godot's editor's
/// would be, on the SDK of the Godot found. Running it in Godot is the smoke test's (<c>godot.newGame</c>).
/// </summary>
public sealed class GodotTemplatesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("codalus-godot-template-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void A_new_game_is_a_godot_game_with_its_script_on_its_main_scene()
    {
        var game = Write("My Game", new Version(4, 6, 1));

        Assert.Equal(game, GodotProject.FindRoot(Path.Combine(game, "Main.cs")));
        Assert.Equal("My Game", GodotProject.ReadName(Path.Combine(game, "project.godot")));
        var project = File.ReadAllText(Path.Combine(game, "project.godot"));
        Assert.Equal("\"res://main.tscn\"", GodotProject.Value(project, "application", "run/main_scene"));
        Assert.Equal("\"My Game\"", GodotProject.Value(project, "dotnet", "project/assembly_name"));
        Assert.Contains("PackedStringArray(\"4.6\", \"C#\"", project, StringComparison.Ordinal);
        Assert.Equal([Path.Combine(game, "main.tscn")], GodotProject.ScenesWithScript(game, Path.Combine(game, "Main.cs"), TestContext.Current.CancellationToken));

        var csproj = File.ReadAllText(Path.Combine(game, "My Game.csproj"));
        Assert.Contains("<Project Sdk=\"Godot.NET.Sdk/4.6.1\">", csproj, StringComparison.Ordinal);
        Assert.Contains("<TargetFramework>net8.0</TargetFramework>", csproj, StringComparison.Ordinal);
        Assert.Contains("<RootNamespace>My_Game</RootNamespace>", csproj, StringComparison.Ordinal);
        Assert.Contains("namespace My_Game;", File.ReadAllText(Path.Combine(game, "Main.cs")), StringComparison.Ordinal);
        Assert.Contains(".godot/", File.ReadAllText(Path.Combine(game, ".gitignore")), StringComparison.Ordinal);
        Assert.All(GodotTemplates.Files("My Game", new Version(4, 6, 1)), f => Assert.DoesNotContain('\r', f.Text));
    }

    [Theory]
    [InlineData(4, 6, 1, "net8.0")]
    [InlineData(4, 7, 2, "net8.0")]
    [InlineData(4, 8, 0, "net10.0")] // Godot 4.8's editor and SDK need .NET 10
    [InlineData(4, 9, 0, "net10.0")]
    public void The_framework_is_the_one_godots_editor_gives_that_release(int major, int minor, int build, string framework)
    {
        Assert.Equal(framework, GodotTemplates.FrameworkOf(new Version(major, minor, build)));
        var csproj = GodotTemplates.Files("Game", new Version(major, minor, build)).Single(f => f.Path == "Game.csproj").Text;
        Assert.Contains($"<TargetFramework>{framework}</TargetFramework>", csproj, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4, 7, 2, "4.7.2")]
    [InlineData(4, 8, -1, "4.8.0")] // Godot 4.8's version says 4.8.stable
    public void The_sdk_is_the_godot_release(int major, int minor, int build, string sdk) =>
        Assert.Equal(sdk, GodotTemplates.Sdk(build < 0 ? new Version(major, minor) : new Version(major, minor, build)));

    [Fact]
    public void A_quote_in_the_name_stays_inside_its_strings()
    {
        // Only the files whose names don't come from the game's: Windows can't name a file with a quote (CI, run
        // 48678636126), and New Project refuses such a name; the strings are escaped all the same.
        var files = GodotTemplates.Files("Say \"Hi\"", GodotTemplates.DefaultRelease).ToDictionary(f => f.Path, f => f.Text);
        var project = Path.Combine(_root, "project.godot");
        File.WriteAllText(project, files["project.godot"]);

        Assert.Equal("Say \"Hi\"", GodotProject.ReadName(project));
        Assert.Equal("\"Say \\\"Hi\\\"\"", GodotProject.Value(files["project.godot"], "dotnet", "project/assembly_name"));
        Assert.Contains("GD.Print(\"Hello from Say \\\"Hi\\\"!\");", files["Main.cs"], StringComparison.Ordinal);
    }

    [Fact]
    public void New_project_lists_it_for_csharp_games_on_the_desktop()
    {
        var row = ProjectTemplateCatalog.BuiltInRows([], new DateOnly(2026, 12, 10)).Single(r => r.Id == GodotTemplates.Id);

        Assert.Equal((ProjectTemplateKind.Godot, "Godot Game", "C#"), (row.Kind, row.Name, row.Language));
        Assert.Equal(["Games"], row.ProjectTypes);
        Assert.Equal(["Windows", "Linux", "macOS"], row.Platforms);
        Assert.False(row.RunsOnlyOnWindows);
        Assert.Equal(("Game1", "net10.0"), (row.Members[0].DefaultName, row.DefaultFramework())); // Godot 4.8's, when none is found
    }

    [Fact]
    public async Task New_project_writes_it_for_the_godot_found_else_for_the_default_and_says_so()
    {
        var row = ProjectTemplateCatalog.BuiltInRows([], new DateOnly(2026, 12, 10)).Single(r => r.Id == GodotTemplates.Id);
        var cli = new RecordedCli { Fallback = args => throw new InvalidOperationException("New Project ran dotnet " + string.Join(' ', args)) };

        var found = await CreateAsync(new NewProjectService(cli) { GodotRelease = _ => Task.FromResult<Version?>(new Version(4, 6, 1)) }, row, "Found");
        Assert.Equal(Path.Combine(_root, "Found", "Found.csproj"), found.ProjectPath);
        Assert.Equal([Path.Combine(_root, "Found", "Main.cs")], found.FilesToOpen);
        Assert.Contains("Godot.NET.Sdk/4.6.1", File.ReadAllText(found.ProjectPath!), StringComparison.Ordinal);
        Assert.Contains("for the Godot found, 4.6.1", found.Log, StringComparison.Ordinal);

        var none = await CreateAsync(new NewProjectService(cli) { GodotRelease = _ => Task.FromResult<Version?>(null) }, row, "None");
        Assert.Contains("Godot.NET.Sdk/4.8.0", File.ReadAllText(none.ProjectPath!), StringComparison.Ordinal);
        Assert.Contains("<TargetFramework>net10.0</TargetFramework>", File.ReadAllText(none.ProjectPath!), StringComparison.Ordinal);
        Assert.Contains("No Godot was found, so its project uses Godot.NET.Sdk 4.8.0", none.Log, StringComparison.Ordinal);
    }

    private Task<NewProjectResult> CreateAsync(NewProjectService service, ProjectTemplateGroup row, string name) =>
        service.CreateAsync(
            NewProjectPlan.Create(new NewProjectRequest
            {
                Group = row,
                Member = row.Members[0],
                ProjectName = name,
                Location = _root,
                SolutionMode = SolutionMode.AddToFolder,
                Framework = row.DefaultFramework(),
            }),
            null,
            TestContext.Current.CancellationToken);

    private string Write(string name, Version release)
    {
        var game = Path.Combine(_root, name);
        Directory.CreateDirectory(game);
        foreach (var (path, text) in GodotTemplates.Files(name, release))
        {
            File.WriteAllText(Path.Combine(game, path), text);
        }

        return game;
    }
}
