using System.Windows;
using System.Windows.Media;
using Flow.Model;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace Flow.Desktop;

internal sealed class SourceBracketGuides : IBackgroundRenderer
{
    private sealed class Guide : TextSegment
    {
        public required SourceGuideRange Range { get; init; }
    }

    private static readonly Pen[] LightPens = Pens("#9261A9", "#337C85", "#9B7240", "#5B6CBA");
    private static readonly Pen[] DarkPens = Pens("#A587E6", "#69BCAB", "#CAA56D", "#7799EA");
    private readonly TextSegmentCollection<Guide> guides = new();

    public bool Dark { private get; set; }
    public IEnumerable<SourceBracket> WebBrackets { private get; set; } = [];
    public KnownLayer Layer => KnownLayer.Background;

    public void Set(TextDocument document, IReadOnlyList<SourceBracket> brackets)
    {
        guides.Clear();
        foreach (var range in SourceGuideRange.Create(brackets.Concat(WebBrackets), document.TextLength,
                     offset => document.GetLineByOffset(offset).LineNumber, LeadingIndentationAt))
            guides.Add(new Guide { StartOffset = range.Bracket.Open, Length = range.Bracket.Close - range.Bracket.Open, Range = range });

        string? LeadingIndentationAt(int offset)
        {
            var line = document.GetLineByOffset(offset);
            var whitespace = TextUtilities.GetLeadingWhitespace(document, line);
            return offset == whitespace.EndOffset ? document.GetText(whitespace) : null;
        }
    }

    public void Draw(TextView view, DrawingContext drawing)
    {
        if (!view.VisualLinesValid || view.VisualLines.Count == 0 || guides.Count == 0 || view.Document is not { } document)
            return;
        var lines = view.VisualLines;
        var start = lines[0].FirstDocumentLine.Offset;
        var end = lines[^1].LastDocumentLine.EndOffset;
        var visible = guides.FindOverlappingSegments(start, end - start);
        if (visible.Count == 0) return;

        var tabSize = view.Options.IndentationSize;
        var rows = new List<(int First, int Last, double Indent, double Top, double Bottom)>();
        foreach (var line in lines)
        {
            var documentLine = line.FirstDocumentLine;
            var indent = TextUtilities.GetLeadingWhitespace(document, documentLine).Length;
            var firstCodeColumn = indent == documentLine.Length ? int.MaxValue : line.GetVisualColumn(indent);
            var top = line.VisualTop - view.VerticalOffset;
            var column = 0;
            foreach (var textLine in line.TextLines)
            {
                if (top >= view.ActualHeight) break;
                var bottom = top + textLine.Height;
                var nextColumn = column + textLine.Length;
                if (bottom > 0)
                {
                    var indentX = firstCodeColumn >= nextColumn ? double.PositiveInfinity
                        : line.GetTextLineVisualXPosition(textLine, Math.Max(firstCodeColumn, column));
                    rows.Add((documentLine.LineNumber, line.LastDocumentLine.LineNumber, indentX,
                        Math.Max(0, top), Math.Min(view.ActualHeight, bottom)));
                }
                top = bottom;
                column = nextColumn;
            }
        }

        var pens = Dark ? DarkPens : LightPens;
        foreach (var guide in visible)
        {
            var range = guide.Range;
            var x = range.IndentationColumn(tabSize) * view.WideSpaceWidth;
            var screenX = x - view.HorizontalOffset + .5;
            if (screenX < 0 || screenX >= view.ActualWidth) continue;

            foreach (var (first, last, indent, top, bottom) in rows)
                if (first > range.OpenLine && last < range.CloseLine && x + 1 <= indent && bottom > top)
                    drawing.DrawLine(pens[range.Depth % pens.Length], new Point(screenX, top), new Point(screenX, bottom));
        }
    }

    private static Pen[] Pens(params string[] colors) => colors.Select(color =>
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)) { Opacity = .45 };
        var pen = new Pen(brush, 1);
        pen.Freeze();
        return pen;
    }).ToArray();
}
