using Codalus.LanguageServices.Host.Features;
using Microsoft.CodeAnalysis;

namespace Codalus.LanguageServices.Host.Tests;

/// <summary>
/// Hot Reload's baseline when the program runs a build of its own (M68d: F5's build for an iPhone, in
/// <c>bin/Debug/codalus-device</c>): each project's assembly found there, of its target framework, with its PDB.
/// </summary>
public sealed class HotReloadOutputFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "codalus-hr-output-" + Guid.NewGuid().ToString("N"));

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

    private string Built(params string[] parts)
    {
        var path = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        File.WriteAllText(Path.ChangeExtension(path, ".pdb"), "");
        return path;
    }

    private Solution Solution(AdhocWorkspace workspace)
    {
        var solution = workspace.CurrentSolution;
        foreach (var name in new[] { "App", "App.Core" })
        {
            var id = ProjectId.CreateNewId();
            solution = solution
                .AddProject(ProjectInfo.Create(id, VersionStamp.Default, name, name, LanguageNames.CSharp, filePath: Path.Combine(_root, name, name + ".csproj")))
                .WithProjectCompilationOutputInfo(id, default(CompilationOutputInfo).WithAssemblyPath(Path.Combine(_root, name, "bin", "Debug", "net11.0-ios", "iossimulator-arm64", name + ".dll")));
        }

        return solution;
    }

    private static string? AssemblyOf(Solution solution, string name) =>
        solution.Projects.Single(p => p.Name == name).CompilationOutputInfo.AssemblyPath;

    [Fact]
    public void Each_project_is_compiled_to_its_assembly_in_the_folder_of_its_target_framework()
    {
        using var workspace = new AdhocWorkspace();
        var app = Built("App", "bin", "Debug", "codalus-device", "net11.0-ios", "ios-arm64", "App.dll");
        Built("App", "bin", "Debug", "codalus-device", "net11.0-android", "App.dll"); // another framework's, newer
        var core = Built("App.Core", "bin", "Debug", "codalus-device", "net11.0-ios", "App.Core.dll");

        var solution = HotReloadFeature.WithOutputFolder(Solution(workspace), "bin/Debug/codalus-device");

        Assert.Equal(app, AssemblyOf(solution, "App"));
        Assert.Equal(core, AssemblyOf(solution, "App.Core"));
    }

    [Fact]
    public void A_project_without_a_build_there_keeps_its_output_and_an_assembly_without_its_PDB_isnt_one()
    {
        using var workspace = new AdhocWorkspace();
        var app = Built("App", "bin", "Debug", "codalus-device", "net11.0-ios", "ios-arm64", "App.dll");
        Directory.CreateDirectory(Path.Combine(_root, "App.Core", "bin", "Debug", "codalus-device", "net11.0-ios"));
        File.WriteAllText(Path.Combine(_root, "App.Core", "bin", "Debug", "codalus-device", "net11.0-ios", "App.Core.dll"), "");
        var start = Solution(workspace);

        var solution = HotReloadFeature.WithOutputFolder(start, "bin/Debug/codalus-device");

        Assert.Equal(app, AssemblyOf(solution, "App"));
        Assert.Equal(AssemblyOf(start, "App.Core"), AssemblyOf(solution, "App.Core"));
        Assert.Same(start, HotReloadFeature.WithOutputFolder(start, null));
    }
}
