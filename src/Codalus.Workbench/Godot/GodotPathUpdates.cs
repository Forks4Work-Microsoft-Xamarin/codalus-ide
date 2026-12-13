using Codalus.LanguageServices.Protocol;
using Range = Codalus.LanguageServices.Protocol.Range;

namespace Codalus.Workbench.Godot;

/// <summary>
/// The <c>res://</c> paths a rename or move inside a Godot game leaves pointing at nothing (ADR 0121, M71): in scenes,
/// resources, <c>project.godot</c>, GDScript, shaders and C#, each <c>res://Old.tscn</c> (and <c>res://Old.tscn::1</c>)
/// becomes <c>res://New.tscn</c>, and for a folder each path under it moves with it. The IDE offers them through the
/// preview of changes after the rename; nothing is changed until it's applied. A path whose text isn't the file's
/// exact <c>res://</c> path (built at run time, or in another case) isn't found.
/// </summary>
public static class GodotPathUpdates
{
    /// <summary>The files whose text can hold <c>res://</c> paths.</summary>
    private static readonly HashSet<string> s_extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".tscn", ".tres", ".godot", ".gd", ".cs", ".gdshader", ".gdshaderinc", ".cfg", ".escn",
    };

    /// <summary>Text files larger than this aren't searched (meshes and animations saved as text).</summary>
    private const long MaxSize = 4 * 1024 * 1024;

    /// <summary>
    /// The edits that follow <paramref name="moves"/> (full paths on disk, already done: <c>From</c> is gone, <c>To</c>
    /// exists), each pair within one game; empty when none is in a game or nothing names them.
    /// </summary>
    /// <param name="readText">A file's text as the editor has it (an open document), else null to read it from disk.</param>
    public static WorkspaceEdit Find(IReadOnlyList<(string From, string To)> moves, Func<string, string?>? readText = null, CancellationToken cancellationToken = default)
    {
        var byRoot = new Dictionary<string, List<(string Old, string New, bool Folder)>>(Projects.SolutionService.PathComparer);
        foreach (var (from, to) in moves)
        {
            var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(from));
            var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(to));
            if (GodotProject.FindRoot(target) is not { } root || Path.GetDirectoryName(source) is not { } sourceFolder
                || GodotProject.FindRoot(sourceFolder) is not { } sourceRoot || !Projects.SolutionService.PathComparer.Equals(root, sourceRoot)
                || GodotCompanions.IsCompanionName(source) || GodotProject.ResPath(root, source) is not { } oldRes || GodotProject.ResPath(root, target) is not { } newRes
                || oldRes == newRes)
            {
                continue;
            }

            if (!byRoot.TryGetValue(root, out var list))
            {
                byRoot[root] = list = [];
            }

            list.Add((oldRes, newRes, Directory.Exists(target)));
        }

        var changes = new List<TextDocumentEdit>();
        foreach (var (root, renames) in byRoot)
        {
            foreach (var disk in GodotProject.Files(root, "*", cancellationToken).Order(Projects.SolutionService.PathComparer))
            {
                if (!s_extensions.Contains(Path.GetExtension(disk)) || (readText?.Invoke(disk) ?? Read(disk)) is not { } text)
                {
                    continue;
                }

                var edits = Edits(text, renames);
                if (edits.Count > 0)
                {
                    changes.Add(new TextDocumentEdit(new OptionalVersionedTextDocumentIdentifier(DocumentUris.FromPath(disk), null), [.. edits]));
                }
            }
        }

        return new WorkspaceEdit([.. changes]);
    }

    /// <summary>The replacements in one file's text: a file's path where it ends (a quote, <c>::</c>, a space…), a folder's before its <c>/</c>.</summary>
    internal static List<TextEdit> Edits(string text, IReadOnlyList<(string Old, string New, bool Folder)> renames)
    {
        var found = new SortedDictionary<int, (int Length, string New)>();
        foreach (var (old, renamed, folder) in renames)
        {
            var sought = folder ? old + "/" : old;
            for (var at = text.IndexOf(sought, StringComparison.Ordinal); at >= 0; at = text.IndexOf(sought, at + sought.Length, StringComparison.Ordinal))
            {
                var end = at + sought.Length;
                if (!folder && end < text.Length && !EndsPath(text[end], text, end))
                {
                    continue; // res://Main.tscn in res://Main.tscn.bak, or res://art in res://artwork
                }

                found.TryAdd(at, (sought.Length, folder ? renamed + "/" : renamed));
            }
        }

        var edits = new List<TextEdit>();
        if (found.Count == 0)
        {
            return edits;
        }

        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lineStarts.Add(i + 1);
            }
        }

        Position PositionOf(int offset)
        {
            var line = lineStarts.BinarySearch(offset);
            line = line >= 0 ? line : ~line - 1;
            return new Position(line, offset - lineStarts[line]);
        }

        var last = -1;
        foreach (var (at, (length, replacement)) in found)
        {
            if (at < last)
            {
                continue; // overlaps an earlier, longer match
            }

            edits.Add(new TextEdit(new Range(PositionOf(at), PositionOf(at + length)), replacement));
            last = at + length;
        }

        return edits;
    }

    /// <summary>What may follow a file's whole path: the end of the string, a subresource's <c>::</c>, or anything that isn't part of a name.</summary>
    private static bool EndsPath(char next, string text, int at) =>
        next is '"' or '\'' or ')' or ']' or ',' or ' ' or '\t' or '\r' or '\n' or '`' or '\\'
        || (next == ':' && at + 1 < text.Length && text[at + 1] == ':');

    private static string? Read(string path)
    {
        try
        {
            return new FileInfo(path).Length > MaxSize ? null : File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
