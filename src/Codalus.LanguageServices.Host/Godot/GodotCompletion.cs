using Codalus.Godot;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using CompletionItemKind = Codalus.LanguageServices.Protocol.CompletionItemKind;
using LspCompletionItem = Codalus.LanguageServices.Protocol.CompletionItem;
using LspCompletionList = Codalus.LanguageServices.Protocol.CompletionList;

namespace Codalus.LanguageServices.Host.Godot;

/// <summary>
/// What a string of a Godot game's C# can name (ADR 0121, M71), offered inside the string as Roslyn offers nothing there:
/// the game's <c>res://</c> files (in a string that starts so, or given to <c>GD.Load</c>, <c>ResourceLoader</c> and
/// <c>ChangeSceneToFile</c>), the nodes under the nodes a class's script is on (<c>GetNode</c>, <c>GetNodeOrNull</c>,
/// <c>HasNode</c> on the object itself) and <c>project.godot</c>'s input actions (<c>Input</c>, <c>InputMap</c> and
/// <c>InputEvent</c>'s <c>StringName</c> parameters). Each item replaces the whole string's text, and no commit character
/// commits one (a path's <c>/</c> and <c>:</c> are typed on). Go to Definition on a <c>res://</c> string opens its file.
/// </summary>
internal static class GodotCompletion
{
    private static readonly HashSet<string> s_nodePathMethods = new(StringComparer.Ordinal) { "GetNode", "GetNodeOrNull", "HasNode" };

    private static readonly HashSet<string> s_inputClasses = new(StringComparer.Ordinal) { "Godot.Input", "Godot.InputMap", "Godot.InputEvent" };

    /// <summary>Methods whose first string is a <c>res://</c> path: <c>GD.Load</c>, <c>ResourceLoader</c>'s and <c>SceneTree.ChangeSceneToFile</c>.</summary>
    private static readonly HashSet<string> s_pathMethods = new(StringComparer.Ordinal)
    {
        "Godot.GD.Load", "Godot.ResourceLoader.Load", "Godot.ResourceLoader.Exists", "Godot.ResourceLoader.LoadThreadedRequest",
        "Godot.ResourceLoader.LoadThreadedGet", "Godot.ResourceLoader.LoadThreadedGetStatus", "Godot.SceneTree.ChangeSceneToFile",
    };

    /// <summary>The items for the string at <paramref name="position"/>, or null when it isn't a string Godot's names go in.</summary>
    public static async Task<LspCompletionList?> CompleteAsync(Document document, int position, GodotGames games, CancellationToken cancellationToken)
    {
        if (document.Project.Language != LanguageNames.CSharp
            || await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root
            || StringAt(root, position) is not { } literal)
        {
            return null;
        }

        document.Project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue("build_property.GodotProjectDir", out var configured);
        if (games.RootOf(configured, document.FilePath) is not { } gameRoot || games.Project(gameRoot) is not { } project
            || await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } model
            || model.Compilation.GetTypeByMetadataName("Godot.Node") is not { } node)
        {
            return null;
        }

        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        var token = literal.Token;
        var start = token.SpanStart + 1;
        var end = token.Span.End - 1 >= start && token.Text.Length >= 2 && token.Text[^1] == '"' ? token.Span.End - 1 : token.Span.End;
        if (position < start || position > end)
        {
            return null;
        }

        var typed = text.ToString(TextSpan.FromBounds(start, position));
        var range = Positions.ToRange(text, TextSpan.FromBounds(start, end));
        var items = Items(literal, typed, project, model, node, document.FilePath, cancellationToken);
        if (items is null)
        {
            return null;
        }

        return new LspCompletionList(false, [.. items.Select(i => i with { TextEdit = new Protocol.TextEdit(range, i.Label), CommitCharacters = [] })])
        {
            InCommentOrString = true,
        };
    }

    /// <summary>
    /// The file a <c>res://</c> string of a Godot game names, at its start (Go to Definition and Ctrl+click), or null when
    /// the string at <paramref name="position"/> isn't one, or names no file of the game.
    /// </summary>
    public static async Task<Protocol.Location[]?> DefinitionAsync(Document document, int position, GodotGames games, CancellationToken cancellationToken)
    {
        if (document.Project.Language != LanguageNames.CSharp || await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root)
        {
            return null;
        }

        var token = root.FindToken(position);
        if (!token.IsKind(SyntaxKind.StringLiteralToken) || token.ValueText is not { } value || !GodotPaths.IsResPath(value)
            || position <= token.SpanStart || position >= token.Span.End)
        {
            return null;
        }

        document.Project.AnalyzerOptions.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue("build_property.GodotProjectDir", out var configured);
        if (games.RootOf(configured, document.FilePath) is not { } gameRoot || games.Project(gameRoot) is not { } project
            || project.ToDiskPath(GodotPaths.WithoutSubresource(value)) is not { } file || !File.Exists(file))
        {
            return null;
        }

        var start = new Protocol.Position(0, 0);
        return [new Protocol.Location(Protocol.DocumentUris.FromPath(file), new Protocol.Range(start, start))];
    }

    /// <summary>A plain string literal whose text has the caret (after its opening quote, up to its closing one).</summary>
    private static LiteralExpressionSyntax? StringAt(SyntaxNode root, int position)
    {
        var token = root.FindToken(Math.Max(0, position - 1));
        return token.IsKind(SyntaxKind.StringLiteralToken) && token.Parent is LiteralExpressionSyntax literal
            && !token.Text.StartsWith('@') && position > token.SpanStart && position <= token.Span.End
            && !(position == token.Span.End && token.Text.Length >= 2 && token.Text[^1] == '"')
            ? literal
            : null;
    }

    private static IEnumerable<LspCompletionItem>? Items(LiteralExpressionSyntax literal, string typed, GodotProject project, SemanticModel model,
        INamedTypeSymbol node, string? filePath, CancellationToken cancellationToken)
    {
        var argument = Argument(literal);
        if (argument is { Parent.Parent: InvocationExpressionSyntax invocation }
            && model.GetSymbolInfo(invocation, cancellationToken) is var info
            && (info.Symbol ?? info.CandidateSymbols.FirstOrDefault()) is IMethodSymbol method)
        {
            var parameter = Parameter(method, invocation.ArgumentList, argument);
            if (s_nodePathMethods.Contains(method.Name) && parameter?.Ordinal == 0 && method.ContainingType.InheritsFromOrEquals(node)
                && invocation.Expression is IdentifierNameSyntax or GenericNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax })
            {
                return NodePaths(project, filePath);
            }

            if (IsInputClass(method.ContainingType) && parameter?.Type.ToDisplayString() == "Godot.StringName"
                && !(method.Name == "AddAction" && method.ContainingType.ToDisplayString() == "Godot.InputMap"))
            {
                return InputActions(project);
            }

            if (parameter?.Ordinal == 0 && s_pathMethods.Contains(method.ContainingType.ToDisplayString() + "." + method.Name))
            {
                var asked = method.IsGenericMethod ? method.TypeArguments[0].ToDisplayString() : null;
                return ResPaths(project, asked);
            }
        }

        return typed.StartsWith("res:", StringComparison.Ordinal) || "res://".StartsWith(typed, StringComparison.Ordinal) && typed.Length >= 2
            ? ResPaths(project, asked: null)
            : null;
    }

    /// <summary>The argument a string is (through parentheses and a <c>new NodePath(…)</c>/<c>new StringName(…)</c>).</summary>
    private static ArgumentSyntax? Argument(ExpressionSyntax expression)
    {
        var parent = expression.Parent;
        while (parent is ParenthesizedExpressionSyntax)
        {
            parent = parent.Parent;
        }

        if (parent is ArgumentSyntax { Parent.Parent: BaseObjectCreationExpressionSyntax creation } && creation.ArgumentList?.Arguments.Count == 1)
        {
            return Argument(creation);
        }

        return parent as ArgumentSyntax;
    }

    private static IParameterSymbol? Parameter(IMethodSymbol method, ArgumentListSyntax arguments, ArgumentSyntax argument)
    {
        if (argument.NameColon is { } named)
        {
            return method.Parameters.FirstOrDefault(p => p.Name == named.Name.Identifier.ValueText);
        }

        var index = arguments.Arguments.IndexOf(argument);
        return index >= 0 && index < method.Parameters.Length ? method.Parameters[index] : null;
    }

    private static bool IsInputClass(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (s_inputClasses.Contains(current.ToDisplayString()))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The game's files, with the folders that hold them; for <c>GD.Load&lt;PackedScene&gt;</c> only scenes.</summary>
    private static IEnumerable<LspCompletionItem> ResPaths(GodotProject project, string? asked)
    {
        var scenesOnly = asked == "Godot.PackedScene";
        var folders = new SortedSet<string>(StringComparer.Ordinal);
        var files = new List<LspCompletionItem>();
        foreach (var file in project.Files.Order(StringComparer.Ordinal))
        {
            if (Path.GetFileName(file).StartsWith('.') || file.EndsWith(".import", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".uid", StringComparison.OrdinalIgnoreCase)
                || (scenesOnly && !(file.EndsWith(".tscn", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".scn", StringComparison.OrdinalIgnoreCase))))
            {
                continue;
            }

            files.Add(new LspCompletionItem(file) { Kind = CompletionItemKind.File, SortText = "1" + file });
            for (var slash = file.LastIndexOf('/'); slash > GodotPaths.ResPrefix.Length; slash = file.LastIndexOf('/', slash - 1))
            {
                folders.Add(file[..(slash + 1)]);
            }
        }

        return files.Concat(folders.Select(f => new LspCompletionItem(f) { Kind = CompletionItemKind.Folder, SortText = "0" + f }));
    }

    /// <summary>The paths of the nodes under the nodes this file's script is on, in every scene: <c>Sprite</c>, <c>Hitbox/Shape</c>, <c>%Health</c>.</summary>
    private static List<LspCompletionItem>? NodePaths(GodotProject project, string? filePath)
    {
        if (filePath is null || project.ToResPath(filePath) is not { } script)
        {
            return null;
        }

        var items = new Dictionary<string, LspCompletionItem>(StringComparer.Ordinal);
        foreach (var attachment in project.Attachments(script))
        {
            var self = attachment.Node;
            foreach (var descendant in self.DescendantsAndSelf())
            {
                if (descendant == self)
                {
                    continue;
                }

                var path = RelativePath(self, descendant);
                items.TryAdd(path, new LspCompletionItem(path) { Kind = CompletionItemKind.Reference, Detail = descendant.Type, SortText = "1" + path });
            }

            // Unique names resolve from any node the same scene owns (as the node itself is owned, or owns them as root).
            var owner = self.Owner ?? self;
            foreach (var unique in owner.DescendantsAndSelf().Where(n => n.IsUniqueInOwner && (n.Owner ?? owner) == owner))
            {
                var path = "%" + unique.Name;
                items.TryAdd(path, new LspCompletionItem(path) { Kind = CompletionItemKind.Reference, Detail = unique.Type, SortText = "0" + path });
            }
        }

        return [.. items.Values];
    }

    private static string RelativePath(GodotSceneNode from, GodotSceneNode to)
    {
        var names = new Stack<string>();
        for (var node = to; node is not null && node != from; node = node.Parent)
        {
            names.Push(node.Name);
        }

        return string.Join('/', names);
    }

    /// <summary><c>project.godot</c>'s input actions, then Godot's built-in <c>ui_*</c> ones.</summary>
    private static IEnumerable<LspCompletionItem> InputActions(GodotProject project)
    {
        var declared = project.Settings.InputActions.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        return declared.Order(StringComparer.Ordinal).Select(a => new LspCompletionItem(a) { Kind = CompletionItemKind.Constant, SortText = "0" + a })
            .Concat(GodotInputMap.BuiltInActions.Where(a => !declared.Contains(a)).Order(StringComparer.Ordinal)
                .Select(a => new LspCompletionItem(a) { Kind = CompletionItemKind.Constant, SortText = "1" + a }));
    }
}
