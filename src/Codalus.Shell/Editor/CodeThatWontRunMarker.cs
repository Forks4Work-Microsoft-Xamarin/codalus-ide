using Avalonia.Media;
using Avalonia.Media.Immutable;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;

namespace Codalus.Shell.Editor;

/// <summary>
/// The code the stopped program can't reach any more from the current statement (M67b), faded as unnecessary code is:
/// each range a line's code, from <c>codalus/debug/codeThatWontRun</c>. Cleared when the program goes on.
/// </summary>
public sealed class CodeThatWontRunMarker : DocumentColorizingTransformer
{
    private IReadOnlyList<(int Line, int Start, int End)> _ranges = [];
    private readonly HashSet<int> _lines = [];

    /// <summary>The faded lines (1-based), for tests.</summary>
    public IReadOnlyCollection<int> Lines => _lines;

    /// <summary>Fades <paramref name="ranges"/> (1-based lines, 0-based columns); an empty list fades nothing.</summary>
    public void Set(IReadOnlyList<(int Line, int Start, int End)> ranges)
    {
        _ranges = ranges;
        _lines.Clear();
        _lines.UnionWith(ranges.Select(r => r.Line));
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        if (!_lines.Contains(line.LineNumber))
        {
            return;
        }

        foreach (var (_, start, end) in _ranges.Where(r => r.Line == line.LineNumber))
        {
            var from = line.Offset + Math.Min(start, line.Length);
            var to = line.Offset + Math.Min(end, line.Length);
            if (to > from)
            {
                ChangeLinePart(from, to, element =>
                {
                    var color = element.TextRunProperties.ForegroundBrush is ISolidColorBrush solid ? solid.Color : Colors.Gray;
                    element.TextRunProperties.SetForegroundBrush(new ImmutableSolidColorBrush(color, 0.5));
                });
            }
        }
    }
}
