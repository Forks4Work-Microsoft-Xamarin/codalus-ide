using Codalus.GDScript.Host.Project;
using Codalus.LanguageServices.Protocol;
using LspSymbolKind = Codalus.LanguageServices.Protocol.SymbolKind;

namespace Codalus.GDScript.Host.Features;

/// <summary>
/// The outline and folding of Godot's text scenes and resources (<c>.tscn</c>, <c>.escn</c>, <c>.tres</c>,
/// <c>project.godot</c>), M71: a scene's nodes as the tree Godot's Scene dock shows (each with its type, or the scene it
/// instances), after its external and internal resources and before its signal connections; a resource's or
/// settings file's sections. Each section folds, from its heading to its last line.
/// </summary>
internal static class SceneOutlineFeature
{
    /// <summary>The files this outline serves, by extension: scenes, resources, <c>project.godot</c> and <c>.import</c> files (the <c>gdscene</c> and <c>gdresource</c> languages).</summary>
    public static bool Serves(string uriOrPath) =>
        Path.GetExtension(uriOrPath).ToLowerInvariant() is ".tscn" or ".escn" or ".tres" or ".godot" or ".import";

    public static DocumentSymbol[] Symbols(SourceText text)
    {
        var sections = Sections(text);
        var symbols = new List<DocumentSymbol>();
        var nodes = new Dictionary<string, NodeBuilder>(StringComparer.Ordinal);
        NodeBuilder? root = null;
        foreach (var (section, range) in sections)
        {
            var heading = HeadingRange(text, section);
            switch (section.Tag)
            {
                case "ext_resource":
                    symbols.Add(new DocumentSymbol(section.Attribute("path") ?? section.Attribute("id") ?? section.Tag, LspSymbolKind.File, range, heading)
                    {
                        Detail = section.Attribute("type"),
                    });
                    break;
                case "sub_resource":
                    symbols.Add(new DocumentSymbol(section.Attribute("id") ?? section.Tag, LspSymbolKind.Struct, range, heading) { Detail = section.Attribute("type") });
                    break;
                case "node" when section.Attribute("name") is { } name:
                {
                    var parent = section.Attribute("parent");
                    var path = parent is null ? "." : parent == "." ? name : parent + "/" + name;
                    var instance = section.Attribute("instance") is { } i ? GodotText.ExtResourceId(i) : null;
                    var node = new NodeBuilder(name, section.Attribute("type") ?? InstancedPath(sections, instance), range, heading);
                    nodes[path] = node;
                    if (parent is null)
                    {
                        root ??= node;
                        symbols.Add(node.Placeholder);
                    }
                    else if (nodes.TryGetValue(parent, out var owner))
                    {
                        owner.Children.Add(node);
                    }
                    else
                    {
                        symbols.Add(node.Placeholder); // a parent this scene doesn't declare (an instanced scene's node it changes)
                    }

                    break;
                }

                case "connection":
                    var signal = section.Attribute("signal") ?? section.Tag;
                    var method = section.Attribute("method");
                    symbols.Add(new DocumentSymbol(method is null ? signal : signal + " → " + method, LspSymbolKind.Event, range, heading)
                    {
                        Detail = section.Attribute("from") is { } from && section.Attribute("to") is { } to ? from + " → " + to : null,
                    });
                    break;
                case "" or "gd_scene" or "gd_resource":
                    break; // the file's own heading, or the settings before the first section
                default:
                    symbols.Add(new DocumentSymbol(section.Tag, LspSymbolKind.Namespace, range, heading)
                    {
                        Detail = section.Attribute("type"),
                    });
                    break;
            }
        }

        return [.. symbols.Select(s => nodes.Values.FirstOrDefault(n => ReferenceEquals(n.Placeholder, s)) is { } node ? node.Build() : s)];
    }

    /// <summary>The file a scene's or resource's <c>res://</c> path at <paramref name="offset"/> names (Ctrl+click), at its start.</summary>
    public static Location[] Definition(SourceText text, int offset, GodotProject project)
    {
        var line = text.PositionAt(offset).Line;
        var start = text.LineStarts[line];
        var content = text.Line(line);
        var column = offset - start;
        var from = column;
        while (from > 0 && !Ends(content[from - 1]))
        {
            from--;
        }

        if (!content.AsSpan(from).StartsWith("res://", StringComparison.Ordinal))
        {
            return [];
        }

        var to = column;
        while (to < content.Length && !Ends(content[to]) && !(content[to] == ':' && to + 1 < content.Length && content[to + 1] == ':'))
        {
            to++;
        }

        return project.FromResPath(content[from..to]) is { } file && File.Exists(file)
            ? [new Location(DocumentUris.FromPath(file), new LanguageServices.Protocol.Range(new Position(0, 0), new Position(0, 0)))]
            : [];

        static bool Ends(char c) => c is '"' or '\'' or '(' or ')' or '[' or ']' or ',' or '=' || char.IsWhiteSpace(c);
    }

    /// <summary>Each section folds from its heading to its last line that isn't blank.</summary>
    public static FoldingRange[] Folding(SourceText text) =>
        [.. Sections(text).Where(s => s.Section.Tag.Length > 0 && s.Range.End.Line > s.Range.Start.Line).Select(s => new FoldingRange(s.Range.Start.Line, s.Range.End.Line))];

    /// <summary>The sections with their ranges: from the heading to the last line before the next one that isn't blank.</summary>
    private static List<(GodotSection Section, LanguageServices.Protocol.Range Range)> Sections(SourceText text)
    {
        var sections = GodotText.Read(text.Text);
        var result = new List<(GodotSection, LanguageServices.Protocol.Range)>(sections.Count);
        for (var i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            var last = (i + 1 < sections.Count ? sections[i + 1].Line : text.LineCount) - 1;
            while (last > section.Line && string.IsNullOrWhiteSpace(text.Line(last)))
            {
                last--;
            }

            last = Math.Max(last, section.Line);
            result.Add((section, new LanguageServices.Protocol.Range(new Position(section.Line, 0), new Position(last, text.Line(last).Length))));
        }

        return result;
    }

    private static LanguageServices.Protocol.Range HeadingRange(SourceText text, GodotSection section) =>
        new(new Position(section.Line, 0), new Position(section.Line, text.Line(section.Line).Length));

    private static string? InstancedPath(List<(GodotSection Section, LanguageServices.Protocol.Range Range)> sections, string? id) =>
        id is null ? null : sections.FirstOrDefault(s => s.Section.Tag == "ext_resource" && s.Section.Attribute("id") == id).Section?.Attribute("path");

    /// <summary>A node whose children come after it; its range reaches its last descendant's, as the scene writes a subtree in a row.</summary>
    private sealed class NodeBuilder(string name, string? detail, LanguageServices.Protocol.Range range, LanguageServices.Protocol.Range heading)
    {
        public DocumentSymbol Placeholder { get; } = new(name, LspSymbolKind.Object, range, heading) { Detail = detail };

        public List<NodeBuilder> Children { get; } = [];

        public DocumentSymbol Build()
        {
            var children = Children.Select(c => c.Build()).ToArray();
            var end = children.Select(c => c.Range.End).Append(Placeholder.Range.End)
                .MaxBy(p => (p.Line, p.Character))!;
            return Placeholder with { Range = Placeholder.Range with { End = end }, Children = children.Length == 0 ? null : children };
        }
    }
}
