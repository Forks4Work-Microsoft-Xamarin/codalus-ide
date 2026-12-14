using Codalus.Debugging;
using Codalus.Workbench.Build;
using Codalus.Workbench.Remote;

namespace Codalus.Workbench.Mobile;

/// <summary>
/// A solution's folder here (<see cref="LocalRoot"/>) and its copy on a paired machine (<see cref="RemoteRoot"/>, M68c):
/// a path of the one in the other's terms, a plan made with the copy's project in that machine's form, and the debugger's
/// map between them (its breakpoints go there with the copy's paths, its frames come back with this machine's).
/// </summary>
/// <param name="Unix">The paired machine isn't Windows: its paths take <c>/</c> only.</param>
public sealed record PairedPaths(string LocalRoot, string RemoteRoot, bool Unix)
{
    /// <summary>Whether <paramref name="path"/> is in <paramref name="root"/> (or is it).</summary>
    public static bool IsUnder(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    /// <summary>The copy's path of a file or folder under <see cref="LocalRoot"/>.</summary>
    public string ToRemote(string localPath)
    {
        var relative = Path.GetRelativePath(LocalRoot, localPath).Replace('\\', '/');
        return relative == "." ? RemoteRoot : FolderSync.Join(RemoteRoot, relative);
    }

    /// <summary>A path in the paired machine's form: this machine's <see cref="Path.Combine(string, string)"/> wrote <c>\</c> on Windows.</summary>
    public string There(string path) => Unix ? path.Replace('\\', '/') : path;

    /// <summary>A plan the paired machine's <see cref="MobileService"/> made, its folder and variables in that machine's form.</summary>
    public LaunchPlan Remap(LaunchPlan plan) => plan with
    {
        WorkingDirectory = There(plan.WorkingDirectory),
        Environment = plan.Environment.ToDictionary(e => e.Key, e => There(e.Value), StringComparer.Ordinal),
    };

    /// <summary>The debugger's map: the copy's sources are this machine's.</summary>
    public SourceMap SourceMap() => new([new KeyValuePair<string, string>(RemoteRoot, LocalRoot)]);

    /// <summary><paramref name="plan"/> with <paramref name="arguments"/> as its arguments.</summary>
    public static LaunchPlan WithArguments(LaunchPlan plan, IReadOnlyList<string> arguments) =>
        plan with { Arguments = string.Join(' ', arguments.Select(Quote)), ArgumentList = arguments };

    private static string Quote(string argument) =>
        argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"') ? argument : "\"" + argument.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
}
