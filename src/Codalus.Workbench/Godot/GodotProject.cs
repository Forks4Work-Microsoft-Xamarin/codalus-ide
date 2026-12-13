using System.Text;
using Codalus.Workbench.Projects;

namespace Codalus.Workbench.Godot;

/// <summary>
/// A Godot game's folder (ADR 0121): the folder of a <c>project.godot</c> file, with or without a C# project. Reads what
/// the IDE shows of it (the game's name), turns files into the game's <c>res://</c> paths, and finds the scenes a script
/// is attached to. No UI types, and nothing here starts Godot.
/// </summary>
public static class GodotProject
{
    /// <summary>The file that makes a folder a Godot game.</summary>
    public const string FileName = "project.godot";

    /// <summary>The folder Godot keeps its import cache and build output in, below the game's folder.</summary>
    public const string CacheFolder = ".godot";

    /// <summary>Scenes Godot runs: text (<c>.tscn</c>) and binary (<c>.scn</c>).</summary>
    public static bool IsScene(string path) =>
        Path.GetExtension(path).Equals(".tscn", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".scn", StringComparison.OrdinalIgnoreCase);

    /// <summary>Scripts a scene's nodes can have attached: C# and GDScript.</summary>
    public static bool IsScript(string path) =>
        Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase) || Path.GetExtension(path).Equals(".gd", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The game <paramref name="path"/> (a file or a folder) is in: the nearest folder at or above it with a
    /// <c>project.godot</c>, or null. A file inside the game's <c>.godot</c> cache isn't the game's own.
    /// </summary>
    public static string? FindRoot(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var folder = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
        for (; !string.IsNullOrEmpty(folder); folder = Path.GetDirectoryName(folder))
        {
            if (Path.GetFileName(folder).Equals(CacheFolder, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (File.Exists(Path.Combine(folder, FileName)))
            {
                return folder;
            }
        }

        return null;
    }

    /// <summary>Whether <paramref name="path"/> is in a Godot game (<see cref="FindRoot"/>).</summary>
    public static bool IsInGame(string path) => FindRoot(path) is not null;

    /// <summary>
    /// The game's name: <c>config/name</c> of <c>project.godot</c>'s <c>[application]</c> section, as Godot's project
    /// manager shows it; null when it has none or can't be read.
    /// </summary>
    public static string? ReadName(string projectFile)
    {
        try
        {
            return ParseName(File.ReadAllText(projectFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary><see cref="ReadName"/> on the file's text.</summary>
    public static string? ParseName(string text) => Value(text, "application", "config/name") is { } value && Unquote(value) is { Length: > 0 } name ? name : null;

    /// <summary>
    /// The raw value of <paramref name="key"/> in <paramref name="section"/> of a Godot configuration file
    /// (<c>project.godot</c>, <c>export_presets.cfg</c>): the text after <c>=</c> on the key's line, or null. Values that
    /// run over several lines (dictionaries) come back only as their first line.
    /// </summary>
    public static string? Value(string text, string section, string key)
    {
        var current = string.Empty;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is ';' or '#')
            {
                continue;
            }

            if (line[0] == '[' && line[^1] == ']')
            {
                current = line[1..^1].Trim();
                continue;
            }

            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0 && current == section && line[..equals].Trim() == key)
            {
                return line[(equals + 1)..].Trim();
            }
        }

        return null;
    }

    /// <summary>A Godot string value without its quotes and escapes (<c>"My \"Game\""</c> → <c>My "Game"</c>).</summary>
    public static string Unquote(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"')
        {
            return value;
        }

        var text = new StringBuilder(value.Length);
        for (var i = 1; i < value.Length - 1; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length - 1)
            {
                i++;
                text.Append(value[i] switch { 'n' => '\n', 't' => '\t', var c => c });
            }
            else
            {
                text.Append(value[i]);
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// The game's own path of a file in it (<c>res://scenes/main.tscn</c>), as Godot's command line and its resources
    /// name it, or null when the file isn't in <paramref name="root"/>.
    /// </summary>
    public static string? ResPath(string root, string file)
    {
        var relative = Path.GetRelativePath(root, Path.GetFullPath(file));
        return relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)
            ? null
            : "res://" + relative.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
    }

    /// <summary>
    /// The scenes of the game at <paramref name="root"/> a script is attached to: those whose text (<c>.tscn</c>) loads
    /// it as an external resource (<c>[ext_resource type="Script" … path="res://Main.cs"]</c>), in path order. Binary
    /// scenes aren't read. Runs on the caller's thread: call it off the UI thread.
    /// </summary>
    public static IReadOnlyList<string> ScenesWithScript(string root, string script, CancellationToken cancellationToken)
    {
        if (ResPath(root, script) is not { } resPath)
        {
            return [];
        }

        var quoted = "path=\"" + resPath + "\"";
        var scenes = new List<string>();
        foreach (var scene in Files(root, "*.tscn", cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (var line in File.ReadLines(scene))
                {
                    if (line.StartsWith("[ext_resource", StringComparison.Ordinal) && line.Contains("type=\"Script\"", StringComparison.Ordinal)
                        && line.Contains(quoted, StringComparison.Ordinal))
                    {
                        scenes.Add(scene);
                        break;
                    }

                    // External resources come first; the nodes start after them.
                    if (line.StartsWith("[node", StringComparison.Ordinal))
                    {
                        break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        scenes.Sort(SolutionService.PathComparer);
        return scenes;
    }

    /// <summary>
    /// The game's files matching <paramref name="pattern"/>, without its <c>.godot</c> cache, hidden folders, build output
    /// and the folders Godot ignores.
    /// </summary>
    internal static IEnumerable<string> Files(string root, string pattern, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var folder = pending.Pop();
            string[] files, folders;
            try
            {
                files = Directory.GetFiles(folder, pattern);
                folders = Directory.GetDirectories(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }

            foreach (var sub in folders)
            {
                var name = Path.GetFileName(sub);
                // Godot itself skips a folder with a .gdignore file.
                if (!name.StartsWith('.') && !name.Equals("bin", StringComparison.OrdinalIgnoreCase) && !name.Equals("obj", StringComparison.OrdinalIgnoreCase)
                    && !File.Exists(Path.Combine(sub, ".gdignore")))
                {
                    pending.Push(sub);
                }
            }
        }
    }
}
