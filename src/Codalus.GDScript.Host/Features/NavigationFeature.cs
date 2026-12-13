using Codalus.GDScript.Host.Project;
using Codalus.GDScript.Host.Semantics;
using Codalus.LanguageServices.Protocol;
using LspRange = Codalus.LanguageServices.Protocol.Range;
using SymbolKind = Codalus.GDScript.Host.Semantics.SymbolKind;

namespace Codalus.GDScript.Host.Features;

/// <summary>A name to rename: where it is, and what it is called now.</summary>
internal sealed record RenameTarget(BoundName Bound, string FamilyKey);

/// <summary>
/// Go to definition, find references and rename. Definitions: the script's members and locals, inner classes, a
/// <c>class_name</c>'s script, an autoload's script or scene, a path in a string (<c>preload("res://…")</c>,
/// <c>extends "res://…"</c>), a <c>$Node</c>'s heading in its scene; the engine's symbols have none. References and
/// rename cover the project's scripts, for what the scripts declare: an override is the same name as what it overrides
/// (Godot calls by name), so renaming a function renames its overrides and the functions it overrides, unless the
/// engine declares it (<c>_ready</c>): the engine's names aren't renamed. A script's own function or signal is also named
/// by the scenes' signal connections (<c>[connection signal="hit" from="Player" to="." method="_on_player_hit"]</c>)
/// whose target node (for a function) or source node (for a signal) has the script: those are references, and rename
/// changes them too.
/// </summary>
internal static class NavigationFeature
{
    private const int MaxDepth = 32;
    private const string EngineFamily = "engine";

    public static Location[] Definition(ScriptAnalysis script, int offset)
    {
        var text = script.Text.Text;
        if (Lexical.StringAt(text, offset) is { } literal)
        {
            return FileOf(script, literal.Value) is { } file ? [new Location(DocumentUris.FromPath(file), Start)] : [];
        }

        if (new Binder(script).At(offset) is { } bound)
        {
            return DefinitionOf(bound.Symbol) is { } location ? [location] : [];
        }

        if (script.Tree is not null && Syntax.PathTo(script.Tree, offset)[^1] is GetNodeNode getNode)
        {
            return
            [
                .. script.Project.NodesWithScript(script)
                    .Select(n => (n.ScenePath, Node: n.Scene.Resolve(n.Node, getNode.FullPath)))
                    .Where(n => n.Node is not null)
                    .Select(n => new Location(DocumentUris.FromPath(n.ScenePath), new LspRange(new Position(n.Node!.Line, 0), new Position(n.Node.Line, 0)))),
            ];
        }

        return [];
    }

    /// <summary>Where <paramref name="symbol"/> is declared, or null (the engine's).</summary>
    public static Location? DefinitionOf(Symbol symbol)
    {
        if (symbol.Autoload is { } autoload && symbol.Project is { } project)
        {
            return project.FromResPath(autoload.ResPath) is { } file && File.Exists(file) ? new Location(DocumentUris.FromPath(file), Start) : null;
        }

        if (symbol.Script is not { } script)
        {
            return null;
        }

        var name = symbol.NameNode;
        var range = name is not null && Syntax.HasOffsets(name)
            ? script.Text.RangeOf(name.StartOffset, name.EndOffset)
            : symbol.Node is { } node && Syntax.HasOffsets(node) && symbol.Kind != SymbolKind.ScriptClass
                ? script.Text.RangeOf(node.StartOffset, node.StartOffset)
                : Start;
        return new Location(DocumentUris.FromPath(script.Path), range);
    }

    /// <summary>What can be renamed at <paramref name="offset"/>, or null: the engine's names, autoloads, a script without <c>class_name</c>…</summary>
    public static RenameTarget? Target(ScriptAnalysis script, int offset)
    {
        if (new Binder(script).At(offset) is not { } bound || !bound.Symbol.IsDeclaredInScript || bound.Symbol.NameNode is null
            || script.Text.Text[bound.Start..bound.End] != bound.Symbol.Name)
        {
            return null;
        }

        var family = FamilyKey(bound.Symbol);
        return family == EngineFamily ? null : new RenameTarget(bound, family);
    }

    /// <summary>Every place in the project that names what <paramref name="target"/> names (each once, in file order).</summary>
    public static List<(ScriptAnalysis Script, BoundName Bound)> Occurrences(ScriptAnalysis script, RenameTarget target, CancellationToken cancellationToken)
    {
        var symbol = target.Bound.Symbol;
        var local = symbol.Kind is SymbolKind.LocalVariable or SymbolKind.LocalConstant or SymbolKind.Parameter or SymbolKind.Iterator or SymbolKind.PatternBind;
        IEnumerable<ScriptAnalysis> scripts = local || script.Project.IsLoose ? [script] : script.Project.Scripts(cancellationToken);
        var result = new List<(ScriptAnalysis, BoundName)>();
        foreach (var candidate in scripts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!candidate.Text.Text.Contains(symbol.Name, StringComparison.Ordinal))
            {
                continue;
            }

            var seen = new HashSet<int>();
            foreach (var bound in new Binder(candidate).All(cancellationToken))
            {
                if (bound.Symbol.Name == symbol.Name && candidate.Text.Text[bound.Start..bound.End] == symbol.Name && seen.Add(bound.Start)
                    && (bound.Symbol.Key == symbol.Key || FamilyKey(bound.Symbol) == target.FamilyKey))
                {
                    result.Add((candidate, bound));
                }
            }
        }

        return result;
    }

    public static Location[] References(ScriptAnalysis script, int offset, bool includeDeclaration, CancellationToken cancellationToken)
    {
        if (new Binder(script).At(offset) is not { } bound || !bound.Symbol.IsDeclaredInScript)
        {
            return [];
        }

        var family = FamilyKey(bound.Symbol);
        var target = new RenameTarget(bound, family == EngineFamily ? bound.Symbol.Key : family);
        var occurrences = Occurrences(script, target, cancellationToken);
        return
        [
            .. occurrences
                .Where(o => includeDeclaration || !o.Bound.IsDeclaration)
                .Select(o => new Location(DocumentUris.FromPath(o.Script.Path), o.Script.Text.RangeOf(o.Bound.Start, o.Bound.End))),
            .. SceneConnections(bound.Symbol, occurrences, cancellationToken).Select(c => new Location(DocumentUris.FromPath(c.ScenePath), c.Range)),
        ];
    }

    /// <summary>
    /// The scenes' connections that name a script's own function (their <c>method</c>, on a node that has a script
    /// declaring it) or signal (their <c>signal</c>, from such a node): each name's place in its scene's text.
    /// </summary>
    internal static List<(string ScenePath, LspRange Range)> SceneConnections(Symbol symbol, List<(ScriptAnalysis Script, BoundName Bound)> occurrences, CancellationToken cancellationToken)
    {
        var found = new List<(string, LspRange)>();
        if (symbol.Kind is not (SymbolKind.Function or SymbolKind.Signal) || symbol.Script is not { } own || !ReferenceEquals(symbol.Owner, own.Tree)
            || own.Project.IsLoose)
        {
            return found;
        }

        var attribute = symbol.Kind == SymbolKind.Function ? "method" : "signal";
        var end = symbol.Kind == SymbolKind.Function ? "to" : "from";
        var declaring = occurrences.Where(o => o.Bound.IsDeclaration && o.Bound.Symbol.Kind == symbol.Kind && ReferenceEquals(o.Bound.Symbol.Owner, o.Script.Tree))
            .Select(o => o.Script).Append(own).DistinctBy(s => s.Path, Paths.Comparer);
        var nodes = declaring.SelectMany(own.Project.NodesWithScript).GroupBy(n => n.ScenePath, Paths.Comparer);
        foreach (var scene in nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text;
            try
            {
                text = File.ReadAllText(scene.Key);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            var paths = scene.Select(n => n.Node.Path).ToHashSet(StringComparer.Ordinal);
            var source = new SourceText(text);
            foreach (var section in GodotText.Read(text))
            {
                if (section.Tag != "connection" || section.Attribute(attribute) != symbol.Name || section.Attribute(end) is not { } path
                    || !paths.Contains(path.Length == 0 ? "." : path))
                {
                    continue;
                }

                var written = attribute + "=\"" + symbol.Name + "\"";
                var at = text.IndexOf(written, section.Offset, StringComparison.Ordinal);
                if (at >= 0)
                {
                    var start = at + attribute.Length + 2;
                    found.Add((scene.Key, source.RangeOf(start, start + symbol.Name.Length)));
                }
            }
        }

        return found;
    }

    /// <summary>The edits that rename <paramref name="target"/> to <paramref name="newName"/> in every script that names it.</summary>
    public static WorkspaceEdit Rename(ScriptAnalysis script, RenameTarget target, string newName, OpenDocuments documents, CancellationToken cancellationToken)
    {
        var occurrences = Occurrences(script, target, cancellationToken);
        var changes = occurrences
            .GroupBy(o => o.Script.Path, Paths.Comparer)
            .Select(g =>
            {
                var first = g.First().Script;
                var version = documents.ByPath(first.Path)?.Version;
                return new TextDocumentEdit(
                    new OptionalVersionedTextDocumentIdentifier(DocumentUris.FromPath(first.Path), version),
                    [.. g.Select(o => new TextEdit(o.Script.Text.RangeOf(o.Bound.Start, o.Bound.End), newName))]);
            });
        var scenes = SceneConnections(target.Bound.Symbol, occurrences, cancellationToken)
            .GroupBy(c => c.ScenePath, Paths.Comparer)
            .Select(g => new TextDocumentEdit(new OptionalVersionedTextDocumentIdentifier(DocumentUris.FromPath(g.Key), null), [.. g.Select(c => new TextEdit(c.Range, newName))]));
        return new WorkspaceEdit([.. changes, .. scenes]);
    }

    /// <summary>
    /// What a symbol is the same name as, for references and rename: a function, the topmost script function it
    /// overrides (or <c>engine</c> when the engine declares it); anything else, itself.
    /// </summary>
    public static string FamilyKey(Symbol symbol)
    {
        if (symbol.Kind != SymbolKind.Function || symbol.Script is not { } script || symbol.Owner is not { } owner)
        {
            return symbol.Key;
        }

        var resolver = new Resolver(script);
        var root = symbol;
        GDType? current = resolver.BaseOf(script, owner);
        for (var depth = 0; current is not null && depth < MaxDepth; depth++)
        {
            switch (current)
            {
                case ScriptType s:
                    if (s.Class.MembersIndices.TryGetValue(symbol.Name, out var index) && index < s.Class.Members.Count
                        && s.Class.Members[index].Type == ClassNode.Member.MemberType.Function
                        && Resolver.MemberSymbol(s.Script, s.Class, s.Class.Members[index]) is { } overridden)
                    {
                        root = overridden;
                    }

                    current = resolver.BaseOf(s.Script, s.Class);
                    break;
                case EngineType e:
                    return e.Class.FindMethod(symbol.Name) is not null ? EngineFamily : root.Key;
                default:
                    current = null;
                    break;
            }
        }

        return root.Key;
    }

    private static readonly LspRange Start = new(new Position(0, 0), new Position(0, 0));

    private static string? FileOf(ScriptAnalysis script, string value)
    {
        if (value.StartsWith("res://", StringComparison.Ordinal) || value.StartsWith("uid://", StringComparison.Ordinal))
        {
            return script.Project.FromResPath(value) is { } path && File.Exists(path) ? path : null;
        }

        if (value.Length == 0 || value.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.HasExtension(value))
        {
            return null;
        }

        var relative = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(script.Path)!, value));
        return File.Exists(relative) ? relative : null;
    }
}
