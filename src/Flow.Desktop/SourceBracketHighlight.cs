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
    private SourceBracketIndex index = new([]);
    public (int Offset, int Target)? AtCaret => index.AtCaret(area.Caret.Offset);
    private (int Offset, int Target)? shown;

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

    public void SetBrackets(IReadOnlyList<SourceBracket> brackets)
    {
        index = new(brackets);
        Refresh();
    }

    private void Refresh()
    {
        var pair = AtCaret;
        if (shown == pair) return;
        shown = pair;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var view = area.TextView;
        if (shown is not { } pair || !view.VisualLinesValid || TryFindResource("AccentBrush") is not Brush accent) return;
        var border = new Pen(accent, 1);
        DrawGlyph(pair.Offset);
        DrawGlyph(pair.Target);

        void DrawGlyph(int offset)
        {
            var doc = view.Document;
            if (offset < 0 || offset >= doc.TextLength
                || view.GetVisualLine(doc.GetLineByOffset(offset).LineNumber) is not { } line) return;
            var relative = offset - line.FirstDocumentLine.Offset;
            var column = line.GetVisualColumn(relative);
            // Never paint the placeholder for a bracket hidden inside a folded section.
            if (column >= line.VisualLength || line.GetRelativeOffset(column) != relative
                || line.GetRelativeOffset(column + 1) != relative + 1) return;
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(view, new TextSegment { StartOffset = offset, Length = 1 }))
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
