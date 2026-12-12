using System.Collections.Immutable;
using System.Text;

namespace Codalus.Godot;

/// <summary>
/// <c>res://</c> paths: the game folder's files as Godot names them, always with <c>/</c> and case-sensitive (an exported
/// game's PCK is, whatever the system the game was made on). Ported from Godot 4.8's <c>String::simplify_path</c>,
/// <c>get_base_dir</c> and <c>path_join</c> (<c>core/string/ustring.cpp</c>, MIT).
/// </summary>
public static class GodotPaths
{
    public const string ResPrefix = "res://";
    public const string UidPrefix = "uid://";

    public static bool IsResPath(string? path) => path is not null && path.StartsWith(ResPrefix, StringComparison.Ordinal);

    public static bool IsUid(string? path) => path is not null && path.StartsWith(UidPrefix, StringComparison.Ordinal);

    /// <summary>The path without a sub-resource (<c>res://a.tres::1</c> is <c>res://a.tres</c>).</summary>
    public static string WithoutSubresource(string path)
    {
        var at = path.IndexOf("::", IsResPath(path) ? ResPrefix.Length : 0, StringComparison.Ordinal);
        return at < 0 ? path : path[..at];
    }

    /// <summary>The folder of a path: <c>res://a/b.tscn</c> → <c>res://a</c>, <c>res://b.tscn</c> → <c>res://</c>.</summary>
    public static string BaseDirectory(string path)
    {
        var start = path.IndexOf("://", StringComparison.Ordinal) is var scheme and >= 0 ? scheme + 3 : 0;
        var slash = path.LastIndexOf('/');
        return slash < start ? path[..start] : path[..slash];
    }

    /// <summary>The file name of a path: <c>res://a/b.tscn</c> → <c>b.tscn</c>.</summary>
    public static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>
    /// A path relative to a folder, simplified (<c>..</c> and <c>.</c> resolved), as Godot localizes an
    /// <c>[ext_resource]</c>'s relative path against its file's folder.
    /// </summary>
    public static string Join(string directory, string relative) =>
        Simplify(directory.EndsWith('/') ? directory + relative : directory + "/" + relative);

    /// <summary>Godot's <c>simplify_path</c>: <c>.</c> removed, <c>..</c> applied, repeated slashes merged; the scheme kept.</summary>
    public static string Simplify(string path)
    {
        var drive = string.Empty;
        var scheme = path.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            drive = path[..(scheme + 3)];
            path = path[(scheme + 3)..];
        }
        else if (path.StartsWith('/'))
        {
            drive = "/";
            path = path[1..];
        }

        var parts = new List<string>(path.Replace('\\', '/').Split('/'));
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i] == ".")
            {
                parts.RemoveAt(i--);
            }
            else if (parts[i] == "..")
            {
                if (i > 0 && parts[i - 1] != "..")
                {
                    parts.RemoveAt(i);
                    parts.RemoveAt(i - 1);
                    i -= 2;
                }
            }
            else if (parts[i].Length == 0)
            {
                parts.RemoveAt(i--);
            }
        }

        return drive + string.Join('/', parts);
    }

    /// <summary>The <c>res://</c> path of a file in the game folder <paramref name="root"/>; null outside it.</summary>
    public static string? FromDisk(string root, string diskPath)
    {
        var relative = Path.GetRelativePath(root, diskPath);
        if (relative == ".")
        {
            return ResPrefix;
        }

        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith("../", StringComparison.Ordinal))
        {
            return null;
        }

        return ResPrefix + relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>The file on disk a <c>res://</c> path names in the game folder <paramref name="root"/>; null for another scheme or a path out of it.</summary>
    public static string? ToDisk(string root, string resPath)
    {
        if (!IsResPath(resPath))
        {
            return null;
        }

        var simplified = Simplify(WithoutSubresource(resPath));
        var relative = simplified[ResPrefix.Length..];
        if (relative == ".." || relative.StartsWith("../", StringComparison.Ordinal))
        {
            return null;
        }

        return relative.Length == 0 ? root : Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
    }
}

/// <summary>
/// A node path (<c>core/string/node_path.cpp</c>, Godot 4.8): names separated by <c>/</c>, absolute from <c>/</c>, and
/// after the first <c>:</c> the subnames (properties), which <c>get_node</c> ignores. A name may be <c>.</c>, <c>..</c>
/// or a scene-unique <c>%Name</c>.
/// </summary>
public sealed record GodotNodePath(bool IsAbsolute, ImmutableArray<string> Names, ImmutableArray<string> Subnames)
{
    public bool IsEmpty => !IsAbsolute && Names.IsEmpty && Subnames.IsEmpty;

    public static GodotNodePath Parse(string text)
    {
        if (text.Length == 0)
        {
            return new GodotNodePath(false, [], []);
        }

        var absolute = text[0] == '/';
        var subnames = ImmutableArray<string>.Empty;
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0)
        {
            subnames = [.. text[(colon + 1)..].Split(':').Where(s => s.Length > 0)];
            text = text[..colon];
        }

        return new GodotNodePath(absolute, [.. text.Split('/', StringSplitOptions.RemoveEmptyEntries)], subnames);
    }

    public override string ToString()
    {
        var text = new StringBuilder(IsAbsolute ? "/" : string.Empty).AppendJoin('/', Names);
        foreach (var subname in Subnames)
        {
            text.Append(':').Append(subname);
        }

        return text.ToString();
    }
}

/// <summary>Godot's unique ids of resources (<c>core/io/resource_uid.cpp</c>): where a text file keeps one.</summary>
public static class GodotUids
{
    /// <summary>A <c>.uid</c> file's id (a script's or shader's: <c>Player.cs.uid</c> holds <c>uid://…</c>).</summary>
    public static string? FromUidFile(string text)
    {
        var line = text.AsSpan().TrimStart('﻿').Trim();
        var end = line.IndexOfAny('\r', '\n');
        if (end >= 0)
        {
            line = line[..end].Trim();
        }

        return line.StartsWith(GodotPaths.UidPrefix, StringComparison.Ordinal) && line.Length > GodotPaths.UidPrefix.Length ? line.ToString() : null;
    }

    /// <summary>An <c>.import</c> file's id: <c>[remap]</c>'s <c>uid</c> (an imported texture's, sound's or model's).</summary>
    public static string? FromImportFile(string text) =>
        GodotConfigFile.Parse(text).Get("remap", "uid")?.AsString is { } uid && GodotPaths.IsUid(uid) ? uid : null;
}
