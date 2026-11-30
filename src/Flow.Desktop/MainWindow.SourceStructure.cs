using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using Flow.Model;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Rendering;

namespace Flow.Desktop;

public partial class MainWindow
{
    private const int MinSourceZoom = 70;
    private const int MaxSourceZoom = 200;
    private readonly SourceBracketGuides sourceGuides = new();
    private double sourceBaseFontSize;
    private int sourceZoom = 100;
    private FoldingManager? sourceFolding;
    private IReadOnlyList<SourceBracket> sourceBrackets = [];
    private string? sourceFoldHash;
    private SourceBracketHighlight? bracketHighlight;

    private void InstallSourceFolding()
    {
        sourceBaseFontSize = Editor.FontSize;
        var area = Editor.TextArea;
        area.TextView.BackgroundRenderers.Add(sourceGuides);
        UpdateSourceZoom(100);
        sourceFolding = FoldingManager.Install(area);
        area.LeftMargins[^1] = new SourceFoldingMargin { FoldingManager = sourceFolding };
        Editor.SetResourceReference(FoldingMargin.FoldingMarkerBrushProperty, "MutedBrush");
        Editor.SetResourceReference(FoldingMargin.FoldingMarkerBackgroundBrushProperty, "CanvasBrush");
        Editor.SetResourceReference(FoldingMargin.SelectedFoldingMarkerBrushProperty, "AccentBrush");
        Editor.SetResourceReference(FoldingMargin.SelectedFoldingMarkerBackgroundBrushProperty, "CanvasBrush");
        bracketHighlight = new SourceBracketHighlight(area);
    }

    private void SourceZoomClick(object sender, RoutedEventArgs args) =>
        UpdateSourceZoom(sender == SourceZoomReset ? 100 : sourceZoom + (sender == SourceZoomIn ? 10 : -10));

    private void SourceZoomWheel(object sender, System.Windows.Input.MouseWheelEventArgs args)
    {
        if (System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Control || args.Delta == 0) return;
        UpdateSourceZoom(sourceZoom + 10 * Math.Sign(args.Delta));
        args.Handled = true;
    }

    private void UpdateSourceZoom(int zoom)
    {
        sourceZoom = Math.Clamp(zoom, MinSourceZoom, MaxSourceZoom);
        Editor.FontSize = sourceBaseFontSize * sourceZoom / 100;
        SourceZoomReset.Content = $"{sourceZoom}%";
        SourceZoomOut.IsEnabled = sourceZoom > MinSourceZoom;
        SourceZoomIn.IsEnabled = sourceZoom < MaxSourceZoom;
    }

    private sealed class SourceFoldingMargin : FoldingMargin
    {
        protected override void OnRender(DrawingContext drawingContext)
        {
            // The fold buttons are child visuals; filter only the margin's own guide strokes.
            var guides = new DrawingGroup();
            using (var buffer = guides.Open())
                base.OnRender(buffer);
            foreach (var drawing in guides.Children)
                if (drawing is not GeometryDrawing { Geometry: LineGeometry line } || line.StartPoint.Y != line.EndPoint.Y)
                    drawingContext.DrawDrawing(drawing);
        }
    }

    private void SetSourceBrackets(IReadOnlyList<SourceBracket> brackets, IReadOnlyList<SourceTagPair> tags, FoldViewState? saved)
    {
        sourceBrackets = brackets;
        bracketHighlight?.SetPairs(brackets, tags);
        sourceFoldHash = null;
        if (sourceFolding is not { } folding) return;
        var document = Editor.Document;
        sourceGuides.Set(document, brackets);
        Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
        var sections = brackets.Where(pair => pair.CanFold && pair.Open >= 0 && pair.Close < document.TextLength
                && pair.Close > pair.Open + 1 && document.GetLineByOffset(pair.Open).LineNumber
                    != document.GetLineByOffset(pair.Close).LineNumber)
            .DistinctBy(pair => pair.Open).OrderBy(pair => pair.Open)
            .Select(pair => new NewFolding(pair.Open + 1, pair.Close) { Name = "…" });
        folding.UpdateFoldings(sections, -1);
        if (saved is not { Starts.Length: > 0 } || saved.ContentHash != SourceFoldHash()) return;
        var starts = saved.Starts.ToHashSet();
        foreach (var section in folding.AllFoldings)
            section.IsFolded = starts.Contains(section.StartOffset);
    }

    private FoldViewState? SavedSourceFolds()
    {
        var starts = sourceFolding?.AllFoldings.Where(section => section.IsFolded)
            .Select(section => section.StartOffset).ToArray();
        return starts is { Length: > 0 } ? new FoldViewState(SourceFoldHash(), starts) : null;
    }

    private string SourceFoldHash() => sourceFoldHash ??=
        Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(Editor.Text.AsSpan())));

    private void RevealSourceOffset(int offset)
    {
        if (sourceFolding is not { } folding) return;
        foreach (var section in folding.GetFoldingsContaining(offset))
            if (section.IsFolded) section.IsFolded = false;
    }

    private void JumpBracket(object sender, RoutedEventArgs args) => JumpToMatchingBracket();

    private void JumpToMatchingBracket()
    {
        if (busy || !HasSource) return;
        Editor.Focus();
        if (bracketHighlight?.AtCaret is not { Target: var target })
        {
            SetStatus("カーソルを対応する括弧の上か直後に置いてください。");
            return;
        }
        var line = Editor.Document.GetLineByOffset(target).LineNumber;
        NavigateSource(new SourceRange(target, 1, line));
        Editor.CaretOffset = target;
        SetStatus($"対応する括弧へ移動しました（L{line}）。");
    }
}
