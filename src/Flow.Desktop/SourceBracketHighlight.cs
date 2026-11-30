using System.Windows;
using System.Windows.Media;
using Flow.Model;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace Flow.Desktop;

internal sealed class SourceBracketHighlight : FrameworkElement
{
    private readonly TextArea area;
    private SourceBracketIndex brackets = new([]);
    private SourceTagCaretIndex tags = new([]);
    public (int Offset, int Target)? AtCaret => brackets.AtCaret(area.Caret.Offset);
    private (int First, int Second, int Length)? shown;

    public SourceBracketHighlight(TextArea area)
    {
        this.area = area;
        IsHitTestVisible = false;
        var view = area.TextView;
        view.InsertLayer(this, KnownLayer.Caret, LayerInsertionPosition.Below);
        area.Caret.PositionChanged += (_, _) => Refresh();
        view.VisualLinesChanged += (_, _) => { if (shown.HasValue) InvalidateVisual(); };
        view.ScrollOffsetChanged += (_, _) => { if (shown.HasValue) InvalidateVisual(); };
    }

    public void SetPairs(IReadOnlyList<SourceBracket> bracketPairs, IReadOnlyList<SourceTagPair> tagPairs)
    {
        brackets = new(bracketPairs);
        tags = new(tagPairs);
        Refresh();
    }

    private void Refresh()
    {
        (int, int, int)? pair = tags.AtCaret(area.Caret.Offset) is { } tag ? Ordered(tag.Name, tag.OtherName, tag.Length)
            : AtCaret is { } bracket ? Ordered(bracket.Offset, bracket.Target, 1) : null;
        if (shown == pair) return;
        shown = pair;
        InvalidateVisual();
    }

    private static (int, int, int) Ordered(int first, int second, int length) =>
        first < second ? (first, second, length) : (second, first, length);

    protected override void OnRender(DrawingContext dc)
    {
        var view = area.TextView;
        if (shown is not { } pair || !view.VisualLinesValid || TryFindResource("AccentBrush") is not Brush accent) return;
        var border = new Pen(accent, 1);
        DrawSpan(pair.First, pair.Length);
        DrawSpan(pair.Second, pair.Length);

        void DrawSpan(int offset, int length)
        {
            var doc = view.Document;
            if (offset < 0 || length < 1 || offset > doc.TextLength - length
                || view.GetVisualLine(doc.GetLineByOffset(offset).LineNumber) is not { } line) return;
            var relative = offset - line.FirstDocumentLine.Offset;
            var start = line.GetVisualColumn(relative);
            var end = line.GetVisualColumn(relative + length);
            // Do not paint the placeholder when a matching span is folded away.
            if (end > line.VisualLength || end - start != length || line.GetRelativeOffset(start) != relative
                || line.GetRelativeOffset(end) != relative + length) return;
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(view, new TextSegment { StartOffset = offset, Length = length }))
            {
                dc.PushOpacity(0.12);
                dc.DrawRoundedRectangle(accent, null, rect, 2, 2);
                dc.Pop();
                dc.PushOpacity(0.55);
                dc.DrawRoundedRectangle(null, border, rect, 2, 2);
                dc.Pop();
            }
        }
    }
}
