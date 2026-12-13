using Codalus.Rpc;

namespace Codalus.Workbench.Languages;

/// <summary>
/// Locates and describes the GDScript language server (ADR 0121): Godot's front end, ported, for <c>.gd</c> scripts. It
/// starts with the first <c>.gd</c> file opened, or with a workspace that is a Godot project (<see cref="IsGodotWorkspace"/>).
/// </summary>
public static class GDScriptHostLaunch
{
    public const string EnvironmentVariable = "CODALUS_GDSCRIPTHOST";

    /// <summary>The language it serves (a <see cref="LanguageRegistry"/> id).</summary>
    public const string LanguageId = "gdscript";

    /// <summary>Godot's text scenes (<c>.tscn</c>, <c>.escn</c>), whose outline the service gives.</summary>
    public const string SceneLanguageId = "gdscene";

    /// <summary>Godot's text resources, <c>project.godot</c> and <c>.import</c> files, whose outline the service gives.</summary>
    public const string ResourceLanguageId = "gdresource";

    /// <summary>The file a Godot project's folder has.</summary>
    public const string ProjectFile = "project.godot";

    /// <summary>
    /// The service, for <see cref="LanguageServiceRegistry"/>: <c>.gd</c> files (and scenes' and resources' outlines), with <paramref name="settings"/> (its
    /// <c>messagesLanguage</c>) as initialization options and settings.
    /// </summary>
    public static LanguageServiceDescriptor Descriptor(Func<System.Text.Json.JsonElement> settings, Func<ProcessLaunchInfo?>? launch = null) =>
        new(LanguageId, "GDScript", [".gd", ".tscn", ".escn", ".tres", ".godot", ".import"], null, launch ?? Resolve)
        {
            // Scenes and resources too, for their outline and folding (never analyzed as scripts).
            Languages = [LanguageId, SceneLanguageId, ResourceLanguageId],
            InitializationOptions = settings(),
            Settings = settings,
        };

    /// <summary>Resolution order: <c>CODALUS_GDSCRIPTHOST</c> (an apphost or a .dll), then <c>gdscripthost/</c> next to the shell.</summary>
    public static ProcessLaunchInfo? Resolve()
    {
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) is { Length: > 0 } fromEnv)
        {
            candidates.Add(fromEnv);
        }

        var exe = OperatingSystem.IsWindows() ? "codalus-gdscripthost.exe" : "codalus-gdscripthost";
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "gdscripthost", exe));
        candidates.Add(Path.Combine(AppContext.BaseDirectory, "gdscripthost", "codalus-gdscripthost.dll"));
        return candidates.FirstOrDefault(File.Exists) is { } path ? ProcessLaunchInfo.Host(path) : null;
    }

    /// <summary>
    /// Whether <paramref name="folder"/> holds a Godot project: its own <c>project.godot</c>, or one up to two folders
    /// below it (hidden folders skipped), as the host looks for them.
    /// </summary>
    public static bool IsGodotWorkspace(string? folder) => folder is not null && HasProject(folder, depth: 2);

    private static bool HasProject(string folder, int depth)
    {
        try
        {
            if (File.Exists(Path.Combine(folder, ProjectFile)))
            {
                return true;
            }

            return depth > 0 && Directory.EnumerateDirectories(folder)
                .Where(d => !Path.GetFileName(d).StartsWith('.'))
                .Any(d => HasProject(d, depth - 1));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
