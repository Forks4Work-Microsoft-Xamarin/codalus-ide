using System.Collections.Immutable;
using Codalus.Workbench.Localization.Internal;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Codalus.LanguageServices.Host.Godot;

/// <summary>
/// The Godot checks' fixes (ADR 0121): a <c>res://</c> path that names no file changes to the file of the same name
/// elsewhere in the game, or to the file it names in another case (GODOT0001), and a signal name to a near one the object
/// has (GODOT0005), each from the analyzer's list (<see cref="GodotAnalyzer.CandidatesProperty"/>); a scene's connection
/// to a missing method generates the method, with the signal's parameters (GODOT0006).
/// </summary>
internal sealed class GodotCodeFixes : CodeFixProvider
{
    public static GodotCodeFixes Instance { get; } = new();

    public override ImmutableArray<string> FixableDiagnosticIds { get; } = [GodotAnalyzer.MissingFileId, GodotAnalyzer.MissingSignalId, GodotAnalyzer.MissingMethodId];

    public override FixAllProvider? GetFixAllProvider() => null;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        if (await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false) is not { } root)
        {
            return;
        }

        foreach (var diagnostic in context.Diagnostics)
        {
            if (diagnostic.Id == GodotAnalyzer.MissingMethodId)
            {
                RegisterGenerateMethod(context, root, diagnostic);
                continue;
            }

            if (!diagnostic.Properties.TryGetValue(GodotAnalyzer.CandidatesProperty, out var candidates) || string.IsNullOrEmpty(candidates)
                || root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true) is not LiteralExpressionSyntax literal)
            {
                continue;
            }

            foreach (var candidate in candidates.Split('\n'))
            {
                var title = Localizer.Format("godot.fix.changePath", "Change to {0}", candidate);
                context.RegisterCodeFix(CodeAction.Create(title, _ =>
                {
                    var replacement = SyntaxFactory.LiteralExpression(SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal(candidate)).WithTriviaFrom(literal);
                    return Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(literal, replacement)));
                }, diagnostic.Id + ":" + candidate), diagnostic);
            }
        }
    }

    /// <summary>GODOT0006: <c>private void OnHit(long damage) { }</c> at the end of the class, as Godot's editor makes one.</summary>
    private static void RegisterGenerateMethod(CodeFixContext context, SyntaxNode root, Diagnostic diagnostic)
    {
        if (!diagnostic.Properties.TryGetValue(GodotAnalyzer.MethodProperty, out var method) || string.IsNullOrEmpty(method)
            || !SyntaxFacts.IsValidIdentifier(method)
            || root.FindToken(diagnostic.Location.SourceSpan.Start).Parent?.FirstAncestorOrSelf<ClassDeclarationSyntax>() is not { } declaration)
        {
            return;
        }

        var parameters = diagnostic.Properties.GetValueOrDefault(GodotAnalyzer.ParametersProperty) ?? string.Empty;
        if (SyntaxFactory.ParseMemberDeclaration($"private void {method}({parameters})\n{{\n}}\n") is not MethodDeclarationSyntax generated || generated.ContainsDiagnostics)
        {
            return;
        }

        var title = Localizer.Format("godot.fix.generateMethod", "Generate method '{0}'", method);
        context.RegisterCodeFix(CodeAction.Create(title, _ =>
        {
            var added = declaration.AddMembers(generated.WithAdditionalAnnotations(Microsoft.CodeAnalysis.Formatting.Formatter.Annotation, Microsoft.CodeAnalysis.Simplification.Simplifier.Annotation));
            return Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(declaration, added)));
        }, GodotAnalyzer.MissingMethodId + ":" + method), diagnostic);
    }
}
