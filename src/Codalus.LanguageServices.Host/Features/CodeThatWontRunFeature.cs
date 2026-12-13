using Codalus.LanguageServices.Protocol;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Codalus.LanguageServices.Host.Features;

/// <summary>
/// <c>codalus/debug/codeThatWontRun</c> (M67b, D59): at a stop, the lines of the stopped method the program can't reach
/// any more from the current statement, by the method's control-flow graph alone (no value decides a branch): the
/// statements before it outside the loops around it, and those after a return or throw it can't get past. A lambda or
/// local function the statement is in is its own method. Each range is a whole line, from its first character.
/// </summary>
internal static class CodeThatWontRunFeature
{
    public static async Task<Protocol.Range[]> LinesAsync(Document document, int offset, CancellationToken cancellationToken)
    {
        if (document.Project.Language != LanguageNames.CSharp
            || await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false) is not { } root
            || await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false) is not { } model)
        {
            return [];
        }

        var text = await document.GetTextAsync(cancellationToken).ConfigureAwait(false);
        if (offset < 0 || offset > text.Length)
        {
            return [];
        }

        // The statement at the stop: the innermost one that starts on the stopped line, or else the one around it.
        var line = text.Lines.GetLineFromPosition(offset);
        var start = FirstNonBlank(text, line);
        var token = root.FindToken(start);
        if (token.Parent?.AncestorsAndSelf().OfType<StatementSyntax>().FirstOrDefault() is not { } statement)
        {
            return [];
        }

        // A stop on the closing brace of the method's body: the method returns from there, and none of it runs again.
        var atEnd = token.IsKind(SyntaxKind.CloseBraceToken) && token.Parent is BlockSyntax { Parent: BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax };
        var graph = GraphOf(statement, model, cancellationToken);
        if (graph is null)
        {
            return [];
        }

        // The blocks the current statement is in, from its first operation (a block holds a run of statements, and those
        // before the stop's don't run again unless a branch comes back to the block), and every block reachable from them.
        var blocks = graph.Blocks;
        var reachable = new bool[blocks.Length];
        var from = new int?[blocks.Length];
        var explored = new bool[blocks.Length];
        var queue = new Queue<BasicBlock>();
        foreach (var block in atEnd ? [blocks[^1]] : blocks)
        {
            var first = atEnd ? 0 : Operations(block).ToList().FindIndex(o => o.Syntax.Span.Start >= statement.SpanStart && o.Syntax.Span.End <= statement.Span.End);
            if (first >= 0)
            {
                from[block.Ordinal] = first;
                explored[block.Ordinal] = true;
                queue.Enqueue(block);
            }
        }

        if (queue.Count == 0)
        {
            return [];
        }

        while (queue.TryDequeue(out var block))
        {
            foreach (var branch in new[] { block.FallThroughSuccessor, block.ConditionalSuccessor })
            {
                if (branch is null)
                {
                    continue;
                }

                if (branch.Destination is { } destination)
                {
                    Reach(destination);
                }

                foreach (var region in branch.FinallyRegions)
                {
                    Reach(blocks[region.FirstBlockOrdinal]);
                }
            }

            // An exception can leave a try anywhere: its catches, filters and finally are reachable from each of its blocks.
            for (var region = block.EnclosingRegion; region is not null; region = region.EnclosingRegion)
            {
                if (region.Kind == ControlFlowRegionKind.Try && region.EnclosingRegion is { } handled)
                {
                    foreach (var handler in handled.NestedRegions.Where(r => r != region))
                    {
                        Reach(blocks[handler.FirstBlockOrdinal]);
                    }

                    // A try-catch inside a try-finally: the finally too.
                    if (handled.Kind == ControlFlowRegionKind.TryAndCatch && handled.EnclosingRegion is { Kind: ControlFlowRegionKind.Try, EnclosingRegion: { } outer })
                    {
                        foreach (var handler in outer.NestedRegions.Where(r => r.Kind == ControlFlowRegionKind.Finally))
                        {
                            Reach(blocks[handler.FirstBlockOrdinal]);
                        }
                    }
                }
            }
        }

        // The lines of the code in blocks it can't reach, less those that share a line with code it can.
        var wontRun = new SortedSet<int>();
        var mayRun = new HashSet<int>();
        for (var i = 0; i < blocks.Length; i++)
        {
            var index = 0;
            foreach (var operation in Operations(blocks[i]))
            {
                var lines = reachable[i] || index++ >= from[i] ? mayRun : (ISet<int>)wontRun;
                var span = text.Lines.GetLinePositionSpan(operation.Syntax.Span);
                for (var l = span.Start.Line; l <= span.End.Line; l++)
                {
                    lines.Add(l);
                }
            }
        }

        var statementLines = text.Lines.GetLinePositionSpan(atEnd ? token.Span : statement.Span);
        wontRun.RemoveWhere(l => mayRun.Contains(l) || (l >= statementLines.Start.Line && l <= statementLines.End.Line));
        return [.. wontRun.Select(l => text.Lines[l]).Where(l => !string.IsNullOrWhiteSpace(text.ToString(l.Span))).Select(l =>
        {
            var first = text.Lines.GetLinePosition(FirstNonBlank(text, l));
            return new Protocol.Range(new Position(l.LineNumber, first.Character), new Position(l.LineNumber, l.End - l.Start));
        })];

        void Reach(BasicBlock block)
        {
            reachable[block.Ordinal] = true;
            if (!explored[block.Ordinal])
            {
                explored[block.Ordinal] = true;
                queue.Enqueue(block);
            }
        }
    }

    /// <summary>The block's operations and its branch's value (a condition, a returned value).</summary>
    private static IEnumerable<IOperation> Operations(BasicBlock block) =>
        block.BranchValue is { } value ? block.Operations.Append(value) : block.Operations;

    private static int FirstNonBlank(SourceText text, TextLine line)
    {
        var position = line.Start;
        while (position < line.End && char.IsWhiteSpace(text[position]))
        {
            position++;
        }

        return position;
    }

    /// <summary>
    /// The control-flow graph of the method the statement is in: the member's (a method, constructor, accessor, operator, or
    /// the top-level statements), then down the lambdas and local functions it's in.
    /// </summary>
    private static ControlFlowGraph? GraphOf(StatementSyntax statement, SemanticModel model, CancellationToken cancellationToken)
    {
        var functions = new List<SyntaxNode>();
        SyntaxNode? member = null;
        foreach (var node in statement.Ancestors())
        {
            if (node is LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax)
            {
                functions.Add(node);
            }
            else if (node is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax)
            {
                member = node;
                break;
            }
            else if (node is GlobalStatementSyntax)
            {
                member = node.Parent;
                break;
            }
            else if (node is MemberDeclarationSyntax)
            {
                return null;
            }
        }

        if (member is null)
        {
            return null;
        }

        ControlFlowGraph graph;
        try
        {
            graph = ControlFlowGraph.Create(member, model, cancellationToken) ?? throw new ArgumentException("No graph.", nameof(statement));
        }
        catch (ArgumentException)
        {
            return null; // a member the graph doesn't take, or code with errors it can't read
        }

        // Down the lambdas and local functions, outermost first.
        for (var i = functions.Count - 1; i >= 0; i--)
        {
            var function = functions[i];
            ControlFlowGraph? nested = null;
            if (function is LocalFunctionStatementSyntax && model.GetDeclaredSymbol(function, cancellationToken) is IMethodSymbol local)
            {
                nested = graph.LocalFunctions.Contains(local, SymbolEqualityComparer.Default) ? graph.GetLocalFunctionControlFlowGraph(local, cancellationToken) : null;
            }
            else if (graph.Blocks.SelectMany(Operations).SelectMany(o => o.DescendantsAndSelf()).OfType<IFlowAnonymousFunctionOperation>()
                         .FirstOrDefault(o => o.Syntax == function) is { } lambda)
            {
                nested = graph.GetAnonymousFunctionControlFlowGraph(lambda, cancellationToken);
            }

            if (nested is null)
            {
                return null;
            }

            graph = nested;
        }

        return graph;
    }
}
