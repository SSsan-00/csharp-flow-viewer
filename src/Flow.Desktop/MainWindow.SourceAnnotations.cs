using Flow.Model;

namespace Flow.Desktop;

public partial class MainWindow
{
    private sealed record SourceAnnotationGroup(HashSet<string> Marks, HashSet<string> GrayRoots, SourceAnnotationRange[] Ranges);
    private readonly Dictionary<string, SourceAnnotationGroup> sourceAnnotationGroups = [];
    private int sourceAnnotationVersion;
    private int annotationDiagramSourceVersion;

    private void ResetSourceAnnotations()
    {
        ++sourceAnnotationVersion;
        ResetSourceReview();
        sourceAnnotationGroups.Clear();
        RefreshSourceAnnotations();
    }

    private void RefreshSourceAnnotations()
    {
        using var timing = FlowTiming.Log.Measure("source-redraw-request");
        editorAnnotations.SetRanges(sourceAnnotationGroups.Values.SelectMany(group => group.Ranges));
        Editor.TextArea.TextView.Redraw();
    }

    private bool AnnotationRootsMatch(string key, HashSet<string> marks, HashSet<string> grayRoots) =>
        annotationHistory.TryGetValue(key, out var current)
            ? marks.SetEquals(current.Marked) && grayRoots.SetEquals(current.GrayRoots)
            : marks.Count == 0 && grayRoots.Count == 0;

    private bool SetSourceAnnotationGroup(string key, FlowDiagram graph, HashSet<string> explicitMarks,
        HashSet<string> grayRoots, IReadOnlySet<string> marks, IReadOnlySet<string> gray)
    {
        if (!AnnotationRootsMatch(key, explicitMarks, grayRoots)) return false;
        if (explicitMarks.Count == 0 && grayRoots.Count == 0) return sourceAnnotationGroups.Remove(key);
        if (sourceAnnotationGroups.TryGetValue(key, out var prior)
            && explicitMarks.SetEquals(prior.Marks) && grayRoots.SetEquals(prior.GrayRoots)) return false;

        using var timing = FlowTiming.Log.Measure("source-range-resolve");
        var document = Editor.Document;
        Func<int, int> lineEnd = offset => document.GetLineByOffset(offset).EndOffset;
        var ranges = new List<SourceAnnotationRange>();
        foreach (var node in graph.Nodes)
            if (node.Source is { } range && IsCurrentSource(range)
                && SourceAnnotationRange.ForNode(node, explicitMarks.Contains(node.Id), marks.Contains(node.Id),
                    gray.Contains(node.Id), document.TextLength, lineEnd) is { } span)
                ranges.Add(span);
        sourceAnnotationGroups[key] = new(explicitMarks, grayRoots, ranges.ToArray());
        return true;
    }

}
